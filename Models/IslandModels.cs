using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace DynamicIsland.Models;

public sealed class MediaInfo : INotifyPropertyChanged
{
    private string _title = "Tidak ada media diputar";
    private string _artist = "Putar musik di Spotify, Chrome, dll.";
    private string _album = string.Empty;
    private string _sourceApp = string.Empty;
    private bool _isPlaying;
    private bool _hasSession;
    private ImageSource? _thumbnail;
    private TimeSpan _position = TimeSpan.Zero;
    private TimeSpan _duration = TimeSpan.Zero;

    public string Title { get => _title; set => SetField(ref _title, value); }
    public string Artist { get => _artist; set => SetField(ref _artist, value); }
    public string Album { get => _album; set => SetField(ref _album, value); }
    public string SourceApp { get => _sourceApp; set => SetField(ref _sourceApp, value); }
    public bool IsPlaying { get => _isPlaying; set => SetField(ref _isPlaying, value); }
    public bool HasSession { get => _hasSession; set => SetField(ref _hasSession, value); }
    public ImageSource? Thumbnail { get => _thumbnail; set => SetField(ref _thumbnail, value); }
    public TimeSpan Position { get => _position; set => SetField(ref _position, value); }
    public TimeSpan Duration { get => _duration; set => SetField(ref _duration, value); }

    public double ProgressPercent => Duration.TotalSeconds > 0
        ? Math.Clamp(Position.TotalSeconds / Duration.TotalSeconds * 100.0, 0, 100)
        : 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(Position) or nameof(Duration))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressPercent)));
        }
    }
}

public sealed class TodoItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N");
    private string _title = string.Empty;
    private bool _isCompleted;
    private DateTime? _reminderAt;
    private bool _reminderFired;
    private DateTime _createdAt = DateTime.Now;

    public string Id { get => _id; set => SetField(ref _id, value); }
    public string Title { get => _title; set => SetField(ref _title, value); }
    public bool IsCompleted
    {
        get => _isCompleted;
        set
        {
            if (SetField(ref _isCompleted, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOverdue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReminderLabel)));
            }
        }
    }

    public DateTime? ReminderAt
    {
        get => _reminderAt;
        set
        {
            if (SetField(ref _reminderAt, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasReminder)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReminderLabel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOverdue)));
            }
        }
    }

    public bool ReminderFired
    {
        get => _reminderFired;
        set
        {
            if (SetField(ref _reminderFired, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOverdue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReminderLabel)));
            }
        }
    }

    public DateTime CreatedAt { get => _createdAt; set => SetField(ref _createdAt, value); }

    public bool HasReminder => ReminderAt.HasValue;

    public bool IsOverdue => !IsCompleted && ReminderAt.HasValue && ReminderAt.Value <= DateTime.Now;

    public string ReminderLabel
    {
        get
        {
            if (!ReminderAt.HasValue) return string.Empty;
            var r = ReminderAt.Value;
            if (r.Date == DateTime.Today)
                return r.ToString("HH:mm");
            if (r.Date == DateTime.Today.AddDays(1))
                return $"Besok {r:HH:mm}";
            return r.ToString("dd MMM HH:mm");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class ChatMessage : INotifyPropertyChanged
{
    private string _role = "user"; // "user" | "assistant" | "error"
    private string _text = string.Empty;
    private DateTime _timestamp = DateTime.Now;

    public string Role { get => _role; set => SetField(ref _role, value); }
    public string Text { get => _text; set => SetField(ref _text, value); }
    public DateTime Timestamp { get => _timestamp; set => SetField(ref _timestamp, value); }

    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
    public bool IsError => Role == "error";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class AppSettings
{
    public string EncryptedGeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public bool ExpandOnHover { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = true;
    public bool ShowVolumeHud { get; set; } = true;
    public bool ShowPowerHud { get; set; } = true;
    public bool ShowLyrics { get; set; } = true;
    public bool PlayReminderSound { get; set; } = true;
    public bool HideWindowsOsd { get; set; } = false;
    public bool TakeoverNotifications { get; set; } = false;
    public int? PreviousToastEnabled { get; set; }
    public double TopOffset { get; set; } = 10.0;
}

public sealed class SystemStatusSnapshot
{
    public bool HasBattery { get; init; }
    public int BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public bool IsPluggedIn { get; init; }
    public int? BatteryLifeMinutes { get; init; }
    public int VolumePercent { get; init; }
    public bool IsMuted { get; init; }
    public bool VolumeAvailable { get; init; }
}
