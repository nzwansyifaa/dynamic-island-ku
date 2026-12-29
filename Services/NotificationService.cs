using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace DynamicIsland.Services;

public sealed class IslandNotification
{
    public uint Id { get; init; }
    public string AppName { get; init; } = "Notifikasi";
    public string Title { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public DateTime ReceivedAt { get; init; } = DateTime.Now;
}

public sealed class NotificationService : IDisposable
{
    private const string PushNotifRegPath = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    private const string ToastEnabledValueName = "ToastEnabled";

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pollTimer;
    private readonly HashSet<uint> _seenIds = new();
    private UserNotificationListener? _listener;
    private bool _primed;
    private bool _disposed;
    private int _pollGate;

    public string AccessStatusText { get; private set; } = "Belum diminta";
    public bool IsAllowed { get; private set; }
    public bool IsBannerTakeoverActive { get; private set; }

    public event EventHandler<IslandNotification>? NotificationReceived;
    public event EventHandler<string>? StatusChanged;

    public NotificationService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _pollTimer.Tick += async (_, _) => await PollNotificationsAsync();
    }

    public async Task InitializeAsync()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            var status = await _listener.RequestAccessAsync();
            UpdateAccessStatus(status);

            if (status == UserNotificationListenerAccessStatus.Allowed)
            {
                await PollNotificationsAsync(primeOnly: true);
                _pollTimer.Start();
            }
        }
        catch (Exception ex)
        {
            IsAllowed = false;
            AccessStatusText = "Tidak tersedia pada environment ini";
            StatusChanged?.Invoke(this, AccessStatusText);
            Debug.WriteLine($"NotificationListener init error: {ex.Message}");
        }
    }

    private void UpdateAccessStatus(UserNotificationListenerAccessStatus status)
    {
        IsAllowed = status == UserNotificationListenerAccessStatus.Allowed;
        AccessStatusText = status switch
        {
            UserNotificationListenerAccessStatus.Allowed => "Diizinkan",
            UserNotificationListenerAccessStatus.Denied => "Izin ditolak (aktifkan di Pengaturan Windows)",
            _ => "Menunggu izin notifikasi Windows"
        };
        StatusChanged?.Invoke(this, AccessStatusText);
    }

    private async Task PollNotificationsAsync(bool primeOnly = false)
    {
        if (_disposed || _listener is null || !IsAllowed) return;
        if (Interlocked.Exchange(ref _pollGate, 1) == 1) return;

        try
        {
            var notifications = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var activeIds = new HashSet<uint>();

            foreach (var n in notifications)
            {
                activeIds.Add(n.Id);
                if (_seenIds.Contains(n.Id)) continue;
                _seenIds.Add(n.Id);

                if (!_primed || primeOnly) continue;

                var item = ParseNotification(n);
                if (!string.IsNullOrWhiteSpace(item.Title) || !string.IsNullOrWhiteSpace(item.Body))
                {
                    await _dispatcher.InvokeAsync(() => NotificationReceived?.Invoke(this, item));
                }
            }

            _seenIds.IntersectWith(activeIds);
            _primed = true;
        }
        catch (UnauthorizedAccessException)
        {
            IsAllowed = false;
            _pollTimer.Stop();
            AccessStatusText = "Izin ditolak (aktifkan di Pengaturan Windows)";
            StatusChanged?.Invoke(this, AccessStatusText);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"PollNotificationsAsync error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollGate, 0);
        }
    }

    private static IslandNotification ParseNotification(UserNotification n)
    {
        string appName = "Sistem";
        try
        {
            if (!string.IsNullOrWhiteSpace(n.AppInfo?.DisplayInfo?.DisplayName))
                appName = n.AppInfo.DisplayInfo.DisplayName.Trim();
        }
        catch { }

        string title = string.Empty;
        string body = string.Empty;
        try
        {
            var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
            var texts = binding?.GetTextElements().ToList();
            if (texts is { Count: > 0 })
            {
                title = texts[0].Text?.Trim() ?? string.Empty;
                if (texts.Count > 1)
                {
                    body = string.Join(" ", texts.Skip(1).Select(t => t.Text?.Trim()).Where(s => !string.IsNullOrEmpty(s)));
                }
            }
        }
        catch { }

        return new IslandNotification
        {
            Id = n.Id,
            AppName = appName,
            Title = title,
            Body = body,
            ReceivedAt = DateTime.Now
        };
    }

    public static void OpenWindowsNotificationSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// Turns Windows toast banner pop-ups off (ToastEnabled = 0) while preserving prior value.
    /// Returns the original ToastEnabled value if captured.
    /// </summary>
    public int? SetBannerTakeover(bool enable, int? savedPreviousValue)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PushNotifRegPath, true);
            if (key is null) return savedPreviousValue;

            if (enable)
            {
                int previous = savedPreviousValue ?? (key.GetValue(ToastEnabledValueName) is int v ? v : 1);
                key.SetValue(ToastEnabledValueName, 0, RegistryValueKind.DWord);
                IsBannerTakeoverActive = true;
                return previous;
            }
            else
            {
                int restore = savedPreviousValue ?? 1;
                key.SetValue(ToastEnabledValueName, restore, RegistryValueKind.DWord);
                IsBannerTakeoverActive = false;
                return null;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SetBannerTakeover failed: {ex.Message}");
            return savedPreviousValue;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
    }
}
