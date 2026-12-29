using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DynamicIsland.Services;

public sealed class HardwareHudService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _brightnessTimer;
    private readonly string _logPath;
    private readonly bool _wmiBrightnessSupported;
    private readonly object? _wmiService;

    private string _activeBrightnessSource = "none";
    private int _lastBrightness = -1;
    private bool _lastCapsLock;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private LowLevelKeyboardProc? _keyboardProc;

    private IMMDeviceEnumerator? _micEnumerator;
    private IAudioEndpointVolume? _micVolume;
    private MicVolumeCallback? _micCallback;
    private bool? _lastMicMuted;
    private bool _disposed;

    public event EventHandler<int>? BrightnessChanged;
    public event EventHandler<bool>? CapsLockChanged;
    public event EventHandler<bool>? MicMuteChanged;

    public HardwareHudService(Dispatcher dispatcher, string appDataFolder)
    {
        _dispatcher = dispatcher;
        Directory.CreateDirectory(appDataFolder);
        _logPath = Path.Combine(appDataFolder, "brightness.log");
        Log($"--- HardwareHudService init ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ---");

        // 1. Caps Lock + brightness key trigger via low-level keyboard hook
        _lastCapsLock = IsCapsLockOn();
        InstallKeyboardHook();

        // 2. Mic mute/unmute via Core Audio capture endpoint
        InitMicEndpoint();

        // 3. Screen brightness: WMI -> PowerCfg (powrprof.dll) -> DXVA2
        (_wmiBrightnessSupported, _wmiService) = InitWmiBrightness();
        _lastBrightness = ReadBrightness(logSource: true);
        Log($"Initial brightness: {_lastBrightness} (source={_activeBrightnessSource})");

        _brightnessTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _brightnessTimer.Tick += (_, _) => PollBrightness();
        _brightnessTimer.Start();
    }

    private void Log(string message)
    {
        try
        {
            // Keep log file compact (~64KB max)
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 65536)
            {
                File.WriteAllText(_logPath, string.Empty);
            }
            File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    #region Keyboard Hook (Caps Lock + Brightness Key Trigger)
    private void InstallKeyboardHook()
    {
        try
        {
            _keyboardProc = KeyboardHookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            IntPtr modHandle = curModule is not null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, modHandle, 0);
            if (_keyboardHook == IntPtr.Zero)
                Log($"Keyboard hook returned Zero (err={Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex)
        {
            Log($"Keyboard hook error: {ex.Message}");
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WmKeyDown || wParam == (IntPtr)WmSysKeyDown))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            if (vkCode == VkCapital)
            {
                ScheduleCheck(25, () =>
                {
                    bool isOn = IsCapsLockOn();
                    if (isOn != _lastCapsLock)
                    {
                        _lastCapsLock = isOn;
                        CapsLockChanged?.Invoke(this, isOn);
                    }
                });
            }
            // OEM / hardware brightness keys (if emitted by driver)
            else if (vkCode is 0xA0 or 0xFF or 0x07 or 0xB8 or 0xB9)
            {
                ScheduleCheck(80, PollBrightness);
                ScheduleCheck(260, PollBrightness);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void ScheduleCheck(int delayMs, Action action)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            var timer = new DispatcherTimer(DispatcherPriority.Input, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_disposed) action();
            };
            timer.Start();
        });
    }

    private static bool IsCapsLockOn() => (GetKeyState(VkCapital) & 0x0001) != 0;
    #endregion

    #region Brightness Monitor (WMI -> PowerCfg -> DXVA2)
    private (bool supported, object? service) InitWmiBrightness()
    {
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null)
            {
                Log("WMI SWbemLocator ProgID not found");
                return (false, null);
            }
            dynamic? locator = Activator.CreateInstance(locatorType);
            if (locator is null)
            {
                Log("WMI SWbemLocator CreateInstance returned null");
                return (false, null);
            }
            object service = locator.ConnectServer(".", @"root\WMI");
            Log("WMI root\\WMI connected");
            return (true, service);
        }
        catch (Exception ex)
        {
            Log($"WMI init failed: {ex.Message}");
            return (false, null);
        }
    }

    private bool _wmiLoggedError;
    private bool _powerCfgLoggedError;
    private bool _dxvaLoggedError;

    private int ReadBrightness(bool logSource = false)
    {
        // 1. WMI WmiMonitorBrightness (laptop internal panels)
        if (_wmiBrightnessSupported && _wmiService is not null)
        {
            try
            {
                dynamic svc = _wmiService;
                dynamic items = svc.ExecQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness");
                foreach (dynamic item in items)
                {
                    int val = Math.Clamp(Convert.ToInt32(item.CurrentBrightness), 0, 100);
                    if (logSource || _activeBrightnessSource != "WMI")
                    {
                        _activeBrightnessSource = "WMI";
                        Log($"Brightness source switched to WMI ({val}%)");
                    }
                    return val;
                }
            }
            catch (Exception ex)
            {
                if (!_wmiLoggedError)
                {
                    _wmiLoggedError = true;
                    Log($"WMI read failed: {ex.Message}");
                }
            }
        }

        // 2. Win32 PowerCfg active display brightness (works reliably when WMI is blocked/unsupported)
        try
        {
            int pwrVal = ReadPowerSchemeBrightness();
            if (pwrVal >= 0)
            {
                if (logSource || _activeBrightnessSource != "PowerCfg")
                {
                    _activeBrightnessSource = "PowerCfg";
                    Log($"Brightness source switched to PowerCfg ({pwrVal}%)");
                }
                return pwrVal;
            }
        }
        catch (Exception ex)
        {
            if (!_powerCfgLoggedError)
            {
                _powerCfgLoggedError = true;
                Log($"PowerCfg read failed: {ex.Message}");
            }
        }

        // 3. DXVA2 DDC/CI physical monitor (external desktop displays)
        try
        {
            IntPtr hMon = MonitorFromPoint(new WinPoint { X = 1, Y = 1 }, MonitorDefaultToPrimary);
            if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var mons = new PhysicalMonitor[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, mons))
                {
                    try
                    {
                        if (GetMonitorBrightness(mons[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                        {
                            int val = Math.Clamp((int)Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                            if (logSource || _activeBrightnessSource != "DXVA2")
                            {
                                _activeBrightnessSource = "DXVA2";
                                Log($"Brightness source switched to DXVA2 ({val}%)");
                            }
                            return val;
                        }
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, mons);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_dxvaLoggedError)
            {
                _dxvaLoggedError = true;
                Log($"DXVA2 read failed: {ex.Message}");
            }
        }

        return -1;
    }

    private static int ReadPowerSchemeBrightness()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemePtr) != 0 || schemePtr == IntPtr.Zero)
            return -1;

        try
        {
            Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            Guid videoSubgroup = new("7516b95f-f776-4464-8c53-06167f40cc99");
            Guid brightnessSetting = new("aded5e82-b909-4619-9949-f5d71bc0bcb8");

            bool onAc = true;
            if (GetSystemPowerStatus(out var sps))
            {
                onAc = sps.ACLineStatus == 1;
            }

            uint val = 0;
            uint res = onAc
                ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref videoSubgroup, ref brightnessSetting, out val)
                : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref videoSubgroup, ref brightnessSetting, out val);

            if (res == 0 && val <= 100)
                return (int)val;

            return -1;
        }
        finally
        {
            LocalFree(schemePtr);
        }
    }

    private void PollBrightness()
    {
        if (_disposed) return;
        int current = ReadBrightness();
        if (current < 0) return;

        if (_lastBrightness >= 0 && current != _lastBrightness)
        {
            Log($"Brightness changed: {_lastBrightness}% -> {current}% ({_activeBrightnessSource})");
            _lastBrightness = current;
            BrightnessChanged?.Invoke(this, current);
        }
        else if (_lastBrightness < 0)
        {
            _lastBrightness = current;
        }
    }
    #endregion

    #region Mic Mute Monitor (Core Audio eCapture)
    private void InitMicEndpoint()
    {
        try
        {
            var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (enumeratorType is null) return;

            _micEnumerator = Activator.CreateInstance(enumeratorType) as IMMDeviceEnumerator;
            if (_micEnumerator is null) return;

            int hr = _micEnumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eCommunications, out var device);
            if (hr != 0 || device is null) return;

            var iidVolume = typeof(IAudioEndpointVolume).GUID;
            hr = device.Activate(ref iidVolume, ClsCtx.ALL, IntPtr.Zero, out var volumeObj);
            Marshal.ReleaseComObject(device);
            if (hr != 0 || volumeObj is null) return;

            _micVolume = (IAudioEndpointVolume)volumeObj;
            if (_micVolume.GetMute(out bool muted) == 0)
            {
                _lastMicMuted = muted;
            }

            _micCallback = new MicVolumeCallback(OnMicNotify);
            _micVolume.RegisterControlChangeNotify(_micCallback);
        }
        catch (Exception ex)
        {
            Log($"Mic endpoint init failed: {ex.Message}");
            CleanupMicEndpoint();
        }
    }

    private void OnMicNotify(bool isMuted)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (_lastMicMuted.HasValue && _lastMicMuted.Value != isMuted)
            {
                _lastMicMuted = isMuted;
                MicMuteChanged?.Invoke(this, isMuted);
            }
            else
            {
                _lastMicMuted = isMuted;
            }
        });
    }

    private void CleanupMicEndpoint()
    {
        try
        {
            if (_micVolume is not null && _micCallback is not null)
                _micVolume.UnregisterControlChangeNotify(_micCallback);
        }
        catch { }

        if (_micVolume is not null)
        {
            try { Marshal.ReleaseComObject(_micVolume); } catch { }
            _micVolume = null;
        }
        _micCallback = null;

        if (_micEnumerator is not null)
        {
            try { Marshal.ReleaseComObject(_micEnumerator); } catch { }
            _micEnumerator = null;
        }
    }
    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _brightnessTimer.Stop();

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        CleanupMicEndpoint();
    }

    #region Win32 & COM Interop
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int VkCapital = 0x14;
    private const uint MonitorDefaultToPrimary = 1;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint dcValueIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PhysicalMonitor
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(WinPoint pt, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [Flags]
    private enum ClsCtx : uint { ALL = 0x17 }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, ClsCtx dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr pNotifyData);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioVolumeNotificationData
    {
        public Guid EventContext;
        [MarshalAs(UnmanagedType.Bool)] public bool bMuted;
        public float fMasterVolume;
        public uint nChannels;
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class MicVolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly Action<bool> _onChanged;
        public MicVolumeCallback(Action<bool> onChanged) => _onChanged = onChanged;

        public int OnNotify(IntPtr pNotifyData)
        {
            if (pNotifyData == IntPtr.Zero) return 0;
            try
            {
                var data = Marshal.PtrToStructure<AudioVolumeNotificationData>(pNotifyData);
                _onChanged(data.bMuted);
            }
            catch { }
            return 0;
        }
    }
    #endregion
}
