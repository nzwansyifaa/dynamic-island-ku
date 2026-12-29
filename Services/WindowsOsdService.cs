using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace DynamicIsland.Services;

/// <summary>
/// Experimental Windows 11 OSD suppressor targeting Explorer's XamlExplorerHostIslandWindow
/// (with NativeHWNDHost/DirectUIHWND fallback for Windows 10).
/// Hides only while the island HUD is actively shown, and always restores when disabled or exiting.
/// </summary>
public sealed class WindowsOsdService : IDisposable
{
    private readonly HashSet<IntPtr> _hiddenWindows = new();
    private readonly DispatcherTimer _watchTimer;
    private bool _enabled;
    private bool _hudActive;

    public bool IsEnabled => _enabled;

    public WindowsOsdService(Dispatcher dispatcher)
    {
        _watchTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _watchTimer.Tick += (_, _) =>
        {
            if (_enabled && _hudActive)
            {
                SuppressExplorerOsdWindows();
            }
        };
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;

        if (!enabled)
        {
            _hudActive = false;
            _watchTimer.Stop();
            RestoreAll();
        }
    }

    public void SetHudActive(bool active)
    {
        _hudActive = active;
        if (!_enabled) return;

        if (active)
        {
            SuppressExplorerOsdWindows();
            _watchTimer.Start();
        }
        else
        {
            _watchTimer.Stop();
            RestoreAll();
        }
    }

    private void SuppressExplorerOsdWindows()
    {
        foreach (var hwnd in FindWindows11OsdHosts())
        {
            if (IsWindowVisible(hwnd))
            {
                ShowWindow(hwnd, SwHide);
                _hiddenWindows.Add(hwnd);
            }
        }
    }

    private void RestoreAll()
    {
        foreach (var hwnd in _hiddenWindows.ToList())
        {
            if (IsWindow(hwnd))
            {
                ShowWindow(hwnd, SwShowNoActivate);
            }
        }
        _hiddenWindows.Clear();
    }

    private static List<IntPtr> FindWindows11OsdHosts()
    {
        var results = new List<IntPtr>();
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;

                var classSb = new StringBuilder(128);
                GetClassName(hwnd, classSb, classSb.Capacity);
                string cls = classSb.ToString();

                bool isWin11Island = cls == "XamlExplorerHostIslandWindow";
                bool isWin10Osd = cls == "NativeHWNDHost" &&
                                  GetWindowTextLength(hwnd) == 0 &&
                                  FindWindowEx(hwnd, IntPtr.Zero, "DirectUIHWND", null) != IntPtr.Zero;

                if (!isWin11Island && !isWin10Osd) return true;

                if (!IsExplorerProcess(hwnd)) return true;

                if (isWin11Island)
                {
                    // Guard: target only compact OSD indicator flyouts (never fullscreen Alt+Tab / desktop overlays)
                    if (!GetWindowRect(hwnd, out var rect)) return true;
                    int w = rect.Right - rect.Left;
                    int h = rect.Bottom - rect.Top;
                    if (w <= 0 || h <= 0 || w > 640 || h > 240) return true;
                }

                results.Add(hwnd);
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        return results;
    }

    private static bool IsExplorerProcess(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _hudActive = false;
        _watchTimer.Stop();
        RestoreAll();
    }

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string? windowTitle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
