using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace DynamicIsland.Services;

/// <summary>
/// Experimental suppressor for native Windows volume/brightness OSD (NativeHWNDHost/DirectUIHWND).
/// Always restores hidden windows when disabled or on app exit.
/// </summary>
public sealed class WindowsOsdService : IDisposable
{
    private readonly HashSet<IntPtr> _hiddenWindows = new();
    private readonly DispatcherTimer _watchTimer;
    private bool _enabled;

    public bool IsEnabled => _enabled;

    public WindowsOsdService(Dispatcher dispatcher)
    {
        _watchTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _watchTimer.Tick += (_, _) => SuppressMatchingOsdWindows();
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;

        if (enabled)
        {
            SuppressMatchingOsdWindows();
            _watchTimer.Start();
        }
        else
        {
            _watchTimer.Stop();
            RestoreAll();
        }
    }

    private void SuppressMatchingOsdWindows()
    {
        if (!_enabled) return;

        foreach (var hwnd in FindNativeOsdHosts())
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

    private static List<IntPtr> FindNativeOsdHosts()
    {
        var results = new List<IntPtr>();
        try
        {
            IntPtr hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, "NativeHWNDHost", null)) != IntPtr.Zero)
            {
                // Verify it hosts DirectUIHWND and has an empty title (classic Win10/11 volume/brightness OSD)
                if (GetWindowTextLength(hwnd) != 0) continue;
                IntPtr child = FindWindowEx(hwnd, IntPtr.Zero, "DirectUIHWND", null);
                if (child == IntPtr.Zero) continue;

                // Ensure it belongs to explorer.exe to avoid touching unrelated apps
                GetWindowThreadProcessId(hwnd, out uint pid);
                try
                {
                    var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                    if (!proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch
                {
                    continue;
                }

                var classSb = new StringBuilder(64);
                GetClassName(hwnd, classSb, classSb.Capacity);
                if (classSb.ToString() == "NativeHWNDHost")
                {
                    results.Add(hwnd);
                }
            }
        }
        catch { }

        return results;
    }

    public void Dispose()
    {
        _watchTimer.Stop();
        RestoreAll();
    }

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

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
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
