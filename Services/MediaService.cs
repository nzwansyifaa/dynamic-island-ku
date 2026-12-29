using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DynamicIsland.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace DynamicIsland.Services;

public sealed class MediaService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private readonly DispatcherTimer _timelineTimer;
    private string _lastMediaSignature = string.Empty;
    private bool _disposed;
    private int _refreshGate;

    public MediaInfo CurrentMedia { get; } = new();
    public event EventHandler? MediaUpdated;

    public MediaService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timelineTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timelineTimer.Tick += (_, _) => UpdateTimeline();
    }

    public async Task InitializeAsync()
    {
        try
        {
            _sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _sessionManager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachSession(_sessionManager.GetCurrentSession());
            await RefreshMediaAsync(forceThumbnail: true);
            _timelineTimer.Start();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"MediaService init failed: {ex.Message}");
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        AttachSession(sender.GetCurrentSession());
        _ = RefreshMediaAsync(forceThumbnail: true);
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        _ = RefreshMediaAsync(forceThumbnail: true);
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        _ = RefreshMediaAsync(forceThumbnail: false);
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        _dispatcher.BeginInvoke(UpdateTimeline);
    }

    private void UpdateTimeline()
    {
        if (_disposed || _currentSession is null) return;
        try
        {
            var timeline = _currentSession.GetTimelineProperties();
            var start = timeline.StartTime;
            var end = timeline.EndTime;
            var duration = end > start ? end - start : TimeSpan.Zero;

            var pos = timeline.Position - start;
            if (CurrentMedia.IsPlaying && timeline.LastUpdatedTime != DateTimeOffset.MinValue)
            {
                var elapsed = DateTimeOffset.Now - timeline.LastUpdatedTime;
                if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(1))
                {
                    pos += elapsed;
                }
            }

            if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
            if (duration > TimeSpan.Zero && pos > duration) pos = duration;

            CurrentMedia.Duration = duration;
            CurrentMedia.Position = pos;
        }
        catch
        {
            // Ignore transient WinRT timeline exceptions
        }
    }

    public async Task RefreshMediaAsync(bool forceThumbnail)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _refreshGate, 1) == 1) return;

        try
        {
            var session = _currentSession;
            if (session is null)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    CurrentMedia.HasSession = false;
                    CurrentMedia.IsPlaying = false;
                    CurrentMedia.Title = "Tidak ada media diputar";
                    CurrentMedia.Artist = "Putar musik di Spotify, Chrome, dll.";
                    CurrentMedia.Album = string.Empty;
                    CurrentMedia.SourceApp = string.Empty;
                    CurrentMedia.Thumbnail = null;
                    CurrentMedia.Position = TimeSpan.Zero;
                    CurrentMedia.Duration = TimeSpan.Zero;
                    _lastMediaSignature = string.Empty;
                    MediaUpdated?.Invoke(this, EventArgs.Empty);
                });
                return;
            }

            var playbackInfo = session.GetPlaybackInfo();
            bool isPlaying = playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            string sourceApp = FormatSourceApp(session.SourceAppUserModelId);

            string title = "Media";
            string artist = sourceApp;
            string album = string.Empty;
            BitmapImage? thumbnail = null;
            bool shouldUpdateThumbnail = false;

            try
            {
                var props = await session.TryGetMediaPropertiesAsync();
                if (props is not null)
                {
                    title = string.IsNullOrWhiteSpace(props.Title) ? "Tanpa Judul" : props.Title.Trim();
                    artist = string.IsNullOrWhiteSpace(props.Artist) ? sourceApp : props.Artist.Trim();
                    album = props.AlbumTitle?.Trim() ?? string.Empty;

                    string signature = $"{sourceApp}|{title}|{artist}|{album}";
                    shouldUpdateThumbnail = forceThumbnail || signature != _lastMediaSignature;
                    _lastMediaSignature = signature;

                    if (shouldUpdateThumbnail && props.Thumbnail is not null)
                    {
                        thumbnail = await LoadThumbnailAsync(props.Thumbnail);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Media properties fetch failed: {ex.Message}");
            }

            await _dispatcher.InvokeAsync(() =>
            {
                CurrentMedia.HasSession = true;
                CurrentMedia.IsPlaying = isPlaying;
                CurrentMedia.Title = title;
                CurrentMedia.Artist = artist;
                CurrentMedia.Album = album;
                CurrentMedia.SourceApp = sourceApp;
                if (shouldUpdateThumbnail)
                {
                    CurrentMedia.Thumbnail = thumbnail;
                }
                UpdateTimeline();
                MediaUpdated?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RefreshMediaAsync failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshGate, 0);
        }
    }

    private static async Task<BitmapImage?> LoadThumbnailAsync(IRandomAccessStreamReference streamRef)
    {
        try
        {
            using var winrtStream = await streamRef.OpenReadAsync();
            using var netStream = winrtStream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            if (ms.Length == 0) return null;

            ms.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 160;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSourceApp(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return "Media";
        string raw = appId.Trim();
        if (raw.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (raw.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (raw.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (raw.Contains("Firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (raw.Contains("Brave", StringComparison.OrdinalIgnoreCase)) return "Brave";
        if (raw.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)) return "Apple Music";
        if (raw.Contains("ZuneMusic", StringComparison.OrdinalIgnoreCase)) return "Media Player";
        if (raw.Contains("VLC", StringComparison.OrdinalIgnoreCase)) return "VLC";

        int bang = raw.IndexOf('!');
        if (bang >= 0 && bang + 1 < raw.Length) raw = raw[(bang + 1)..];
        int dot = raw.LastIndexOf('.');
        if (dot > 0 && raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) raw = raw[..dot];
        return raw.Length > 18 ? raw[..18] : raw;
    }

    public async Task PlayPauseAsync()
    {
        var session = _currentSession;
        if (session is null) return;
        try
        {
            await session.TryTogglePlayPauseAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"PlayPause failed: {ex.Message}");
        }
    }

    public async Task NextAsync()
    {
        var session = _currentSession;
        if (session is null) return;
        try
        {
            await session.TrySkipNextAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Next failed: {ex.Message}");
        }
    }

    public async Task PreviousAsync()
    {
        var session = _currentSession;
        if (session is null) return;
        try
        {
            await session.TrySkipPreviousAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Previous failed: {ex.Message}");
        }
    }

    public async Task SeekAsync(double progressPercent)
    {
        var session = _currentSession;
        if (session is null || CurrentMedia.Duration <= TimeSpan.Zero) return;
        try
        {
            var timeline = session.GetTimelineProperties();
            var target = timeline.StartTime + TimeSpan.FromSeconds(
                CurrentMedia.Duration.TotalSeconds * Math.Clamp(progressPercent, 0, 100) / 100.0);
            await session.TryChangePlaybackPositionAsync(target.Ticks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Seek failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timelineTimer.Stop();
        AttachSession(null);
        if (_sessionManager is not null)
        {
            _sessionManager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _sessionManager = null;
        }
    }
}
