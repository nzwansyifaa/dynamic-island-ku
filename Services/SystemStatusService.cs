using System.Runtime.InteropServices;
using System.Windows.Threading;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

public sealed class SystemStatusService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pollTimer;
    private IMMDeviceEnumerator? _deviceEnumerator;
    private IAudioEndpointVolume? _endpointVolume;
    private AudioEndpointVolumeCallback? _volumeCallback;
    private bool _disposed;

    private bool? _lastPluggedIn;
    private int _lastVolumePercent = -1;
    private bool _lastMuted;
    private bool _suppressVolumeEvent;

    public SystemStatusSnapshot Current { get; private set; } = new();

    public event EventHandler<SystemStatusSnapshot>? StatusUpdated;
    public event EventHandler<SystemStatusSnapshot>? VolumeHudRequested;
    public event EventHandler<SystemStatusSnapshot>? PowerHudRequested;

    public SystemStatusService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        InitAudioEndpoint();
        Refresh(fireHudEvents: false);

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _pollTimer.Tick += (_, _) => Refresh(fireHudEvents: true);
        _pollTimer.Start();
    }

    private void InitAudioEndpoint()
    {
        try
        {
            var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (enumeratorType is null) return;

            _deviceEnumerator = Activator.CreateInstance(enumeratorType) as IMMDeviceEnumerator;
            if (_deviceEnumerator is null) return;

            int hr = _deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var device);
            if (hr != 0 || device is null) return;

            var iidVolume = typeof(IAudioEndpointVolume).GUID;
            hr = device.Activate(ref iidVolume, ClsCtx.ALL, IntPtr.Zero, out var volumeObj);
            Marshal.ReleaseComObject(device);

            if (hr != 0 || volumeObj is null) return;

            _endpointVolume = (IAudioEndpointVolume)volumeObj;
            _volumeCallback = new AudioEndpointVolumeCallback(OnCoreAudioVolumeNotify);
            _endpointVolume.RegisterControlChangeNotify(_volumeCallback);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Core Audio init failed: {ex.Message}");
            CleanupAudioEndpoint();
        }
    }

    private void CleanupAudioEndpoint()
    {
        try
        {
            if (_endpointVolume is not null && _volumeCallback is not null)
            {
                _endpointVolume.UnregisterControlChangeNotify(_volumeCallback);
            }
        }
        catch { }

        if (_endpointVolume is not null)
        {
            try { Marshal.ReleaseComObject(_endpointVolume); } catch { }
            _endpointVolume = null;
        }
        _volumeCallback = null;

        if (_deviceEnumerator is not null)
        {
            try { Marshal.ReleaseComObject(_deviceEnumerator); } catch { }
            _deviceEnumerator = null;
        }
    }

    private void OnCoreAudioVolumeNotify(int volumePercent, bool isMuted)
    {
        if (_disposed) return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            bool changed = volumePercent != _lastVolumePercent || isMuted != _lastMuted;
            _lastVolumePercent = volumePercent;
            _lastMuted = isMuted;

            Current = new SystemStatusSnapshot
            {
                HasBattery = Current.HasBattery,
                BatteryPercent = Current.BatteryPercent,
                IsCharging = Current.IsCharging,
                IsPluggedIn = Current.IsPluggedIn,
                BatteryLifeMinutes = Current.BatteryLifeMinutes,
                VolumePercent = volumePercent,
                IsMuted = isMuted,
                VolumeAvailable = true
            };

            StatusUpdated?.Invoke(this, Current);
            if (changed && !_suppressVolumeEvent)
            {
                VolumeHudRequested?.Invoke(this, Current);
            }
        });
    }

    public void Refresh(bool fireHudEvents)
    {
        if (_disposed) return;

        // Battery via Win32
        bool hasBattery = false;
        int batteryPercent = 100;
        bool isCharging = false;
        bool isPluggedIn = false;
        int? remainingMinutes = null;

        if (GetSystemPowerStatus(out var pwr))
        {
            bool noBattery = (pwr.BatteryFlag & 128) != 0 || pwr.BatteryLifePercent == 255;
            hasBattery = !noBattery;
            if (hasBattery)
            {
                batteryPercent = Math.Clamp((int)pwr.BatteryLifePercent, 0, 100);
                isPluggedIn = pwr.ACLineStatus == 1;
                isCharging = (pwr.BatteryFlag & 8) != 0 || (isPluggedIn && batteryPercent < 100);
                if (pwr.BatteryLifeTime != -1 && pwr.BatteryLifeTime > 0)
                {
                    remainingMinutes = pwr.BatteryLifeTime / 60;
                }
            }
            else
            {
                isPluggedIn = true;
            }
        }

        // Volume via Core Audio
        bool volumeAvailable = false;
        int volumePercent = Current.VolumePercent;
        bool isMuted = Current.IsMuted;

        if (_endpointVolume is not null)
        {
            try
            {
                if (_endpointVolume.GetMasterVolumeLevelScalar(out float scalar) == 0 &&
                    _endpointVolume.GetMute(out bool muted) == 0)
                {
                    volumePercent = (int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f);
                    isMuted = muted;
                    volumeAvailable = true;
                }
            }
            catch
            {
                CleanupAudioEndpoint();
                InitAudioEndpoint();
            }
        }
        else
        {
            InitAudioEndpoint();
        }

        bool powerChanged = fireHudEvents && hasBattery && _lastPluggedIn.HasValue && _lastPluggedIn.Value != isPluggedIn;
        bool volumeChanged = fireHudEvents && volumeAvailable && _lastVolumePercent >= 0 &&
                             (volumePercent != _lastVolumePercent || isMuted != _lastMuted);

        _lastPluggedIn = hasBattery ? isPluggedIn : null;
        if (volumeAvailable)
        {
            _lastVolumePercent = volumePercent;
            _lastMuted = isMuted;
        }

        Current = new SystemStatusSnapshot
        {
            HasBattery = hasBattery,
            BatteryPercent = batteryPercent,
            IsCharging = isCharging,
            IsPluggedIn = isPluggedIn,
            BatteryLifeMinutes = remainingMinutes,
            VolumePercent = volumePercent,
            IsMuted = isMuted,
            VolumeAvailable = volumeAvailable
        };

        StatusUpdated?.Invoke(this, Current);

        if (powerChanged)
        {
            PowerHudRequested?.Invoke(this, Current);
        }
        else if (volumeChanged && !_suppressVolumeEvent)
        {
            VolumeHudRequested?.Invoke(this, Current);
        }
    }

    public void SetVolumePercent(int percent, bool suppressHud = true)
    {
        if (_endpointVolume is null) return;
        float scalar = Math.Clamp(percent, 0, 100) / 100f;
        try
        {
            _suppressVolumeEvent = suppressHud;
            _endpointVolume.SetMasterVolumeLevelScalar(scalar, Guid.Empty);
            if (percent > 0 && Current.IsMuted)
            {
                _endpointVolume.SetMute(false, Guid.Empty);
            }
            _lastVolumePercent = Math.Clamp(percent, 0, 100);
            _lastMuted = percent > 0 ? false : Current.IsMuted;
            Current = new SystemStatusSnapshot
            {
                HasBattery = Current.HasBattery,
                BatteryPercent = Current.BatteryPercent,
                IsCharging = Current.IsCharging,
                IsPluggedIn = Current.IsPluggedIn,
                BatteryLifeMinutes = Current.BatteryLifeMinutes,
                VolumePercent = _lastVolumePercent,
                IsMuted = _lastMuted,
                VolumeAvailable = true
            };
            StatusUpdated?.Invoke(this, Current);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SetVolumePercent failed: {ex.Message}");
        }
        finally
        {
            _suppressVolumeEvent = false;
        }
    }

    public void ToggleMute(bool suppressHud = true)
    {
        if (_endpointVolume is null) return;
        try
        {
            bool nextMute = !Current.IsMuted;
            _suppressVolumeEvent = suppressHud;
            _endpointVolume.SetMute(nextMute, Guid.Empty);
            _lastMuted = nextMute;
            Current = new SystemStatusSnapshot
            {
                HasBattery = Current.HasBattery,
                BatteryPercent = Current.BatteryPercent,
                IsCharging = Current.IsCharging,
                IsPluggedIn = Current.IsPluggedIn,
                BatteryLifeMinutes = Current.BatteryLifeMinutes,
                VolumePercent = Current.VolumePercent,
                IsMuted = nextMute,
                VolumeAvailable = true
            };
            StatusUpdated?.Invoke(this, Current);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ToggleMute failed: {ex.Message}");
        }
        finally
        {
            _suppressVolumeEvent = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        CleanupAudioEndpoint();
    }

    #region Win32 Power Status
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
    #endregion

    #region Core Audio COM Interop
    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [Flags]
    private enum ClsCtx : uint
    {
        ALL = 0x17
    }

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
    private sealed class AudioEndpointVolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly Action<int, bool> _onChanged;

        public AudioEndpointVolumeCallback(Action<int, bool> onChanged)
        {
            _onChanged = onChanged;
        }

        public int OnNotify(IntPtr pNotifyData)
        {
            if (pNotifyData == IntPtr.Zero) return 0;
            try
            {
                var data = Marshal.PtrToStructure<AudioVolumeNotificationData>(pNotifyData);
                int percent = (int)Math.Round(Math.Clamp(data.fMasterVolume, 0f, 1f) * 100f);
                _onChanged(percent, data.bMuted);
            }
            catch { }
            return 0;
        }
    }
    #endregion
}
