using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DynamicIsland.Services;

public sealed class LyricLine
{
    public TimeSpan Time { get; set; }
    public string Text { get; set; } = string.Empty;
}

public sealed class LyricsCacheEntry
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public bool Found { get; set; }
    public List<LyricLine> Lines { get; set; } = new();
    public DateTime CachedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed partial class LyricsService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly Dictionary<string, List<LyricLine>?> _memoryCache = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _fetchCts;
    private string _currentKey = string.Empty;
    private List<LyricLine>? _currentLines;
    private bool _enabled = true;

    public bool IsEnabled => _enabled;
    public string CurrentTrackTitle { get; private set; } = string.Empty;
    public string CurrentLine { get; private set; } = string.Empty;
    public bool HasSyncedLyrics => _currentLines is { Count: > 0 };

    public event EventHandler<string>? CurrentLineChanged;

    public LyricsService(string appDataFolder)
    {
        _cacheDir = Path.Combine(appDataFolder, "lyrics_cache");
        Directory.CreateDirectory(_cacheDir);

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DynamicIslandWindows/1.0 (https://github.com/nzwansyifaa/dynamic-island-ku)");
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (!enabled)
        {
            _fetchCts?.Cancel();
            _currentKey = string.Empty;
            _currentLines = null;
            SetCurrentLine(string.Empty);
        }
    }

    public void UpdateTrack(string title, string artist, TimeSpan duration, bool hasSession)
    {
        if (!_enabled || !hasSession || string.IsNullOrWhiteSpace(title))
        {
            _fetchCts?.Cancel();
            _currentKey = string.Empty;
            _currentLines = null;
            CurrentTrackTitle = _enabled ? string.Empty : (hasSession ? title?.Trim() ?? string.Empty : string.Empty);
            SetCurrentLine(string.Empty);
            return;
        }

        string cleanTitle = title.Trim();
        string cleanArtist = artist?.Trim() ?? string.Empty;
        string key = $"{cleanArtist.ToLowerInvariant()}|{cleanTitle.ToLowerInvariant()}";

        CurrentTrackTitle = cleanTitle;
        if (key == _currentKey) return;

        _currentKey = key;
        _currentLines = null;
        SetCurrentLine(cleanTitle); // Immediate non-blocking fallback

        _fetchCts?.Cancel();
        _fetchCts = new CancellationTokenSource();
        var token = _fetchCts.Token;

        _ = LoadLyricsAsync(key, cleanTitle, cleanArtist, duration, token);
    }

    public void UpdatePosition(TimeSpan position)
    {
        if (!_enabled)
        {
            SetCurrentLine(string.Empty);
            return;
        }

        if (_currentLines is not { Count: > 0 })
        {
            SetCurrentLine(CurrentTrackTitle);
            return;
        }

        // Binary search last line whose Time <= position + 0.25s lead
        var target = position + TimeSpan.FromMilliseconds(250);
        int lo = 0, hi = _currentLines.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_currentLines[mid].Time <= target)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        string line = idx >= 0 && !string.IsNullOrWhiteSpace(_currentLines[idx].Text)
            ? _currentLines[idx].Text
            : CurrentTrackTitle;

        SetCurrentLine(line);
    }

    private void SetCurrentLine(string line)
    {
        if (CurrentLine == line) return;
        CurrentLine = line;
        CurrentLineChanged?.Invoke(this, line);
    }

    private async Task LoadLyricsAsync(string key, string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        try
        {
            // 1. Memory cache
            if (_memoryCache.TryGetValue(key, out var cachedMem))
            {
                if (!ct.IsCancellationRequested && _currentKey == key)
                    _currentLines = cachedMem;
                return;
            }

            // 2. Disk cache
            string cachePath = GetCachePath(key);
            if (File.Exists(cachePath))
            {
                try
                {
                    var diskJson = await File.ReadAllTextAsync(cachePath, ct);
                    var entry = JsonSerializer.Deserialize<LyricsCacheEntry>(diskJson, JsonOptions);
                    if (entry is not null)
                    {
                        var maxAge = entry.Found ? TimeSpan.FromDays(30) : TimeSpan.FromDays(2);
                        if (DateTime.UtcNow - entry.CachedAtUtc < maxAge)
                        {
                            var lines = entry.Found && entry.Lines.Count > 0 ? entry.Lines : null;
                            _memoryCache[key] = lines;
                            if (!ct.IsCancellationRequested && _currentKey == key)
                                _currentLines = lines;
                            return;
                        }
                    }
                }
                catch { }
            }

            // 3. LRCLIB network fetch (exact match then search fallback)
            string? syncedLrc = await FetchExactAsync(title, artist, duration, ct);
            if (string.IsNullOrWhiteSpace(syncedLrc) && !ct.IsCancellationRequested)
            {
                syncedLrc = await FetchSearchAsync(title, artist, ct);
            }

            if (ct.IsCancellationRequested || _currentKey != key) return;

            List<LyricLine>? parsed = !string.IsNullOrWhiteSpace(syncedLrc)
                ? ParseLrc(syncedLrc)
                : null;
            if (parsed is { Count: 0 }) parsed = null;

            _memoryCache[key] = parsed;
            _currentLines = parsed;

            // Save to disk cache
            try
            {
                var entry = new LyricsCacheEntry
                {
                    Title = title,
                    Artist = artist,
                    Found = parsed is { Count: > 0 },
                    Lines = parsed ?? new List<LyricLine>(),
                    CachedAtUtc = DateTime.UtcNow
                };
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(entry, JsonOptions), ct);
            }
            catch { }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Lyrics fetch error: {ex.Message}");
        }
    }

    private async Task<string?> FetchExactAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        try
        {
            var url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (duration.TotalSeconds > 10 && duration.TotalSeconds < 1800)
            {
                url += $"&duration={(int)Math.Round(duration.TotalSeconds)}";
            }

            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("syncedLyrics", out var synced) &&
                synced.ValueKind == JsonValueKind.String)
            {
                return synced.GetString();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return null;
    }

    private async Task<string?> FetchSearchAsync(string title, string artist, CancellationToken ct)
    {
        try
        {
            string query = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
            var url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("syncedLyrics", out var synced) &&
                    synced.ValueKind == JsonValueKind.String)
                {
                    string? lrc = synced.GetString();
                    if (!string.IsNullOrWhiteSpace(lrc))
                        return lrc;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return null;
    }

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var list = new List<LyricLine>();
        var regex = LrcLineRegex();

        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var matches = regex.Matches(line);
            if (matches.Count == 0) continue;

            var lastMatch = matches[^1];
            string text = line[(lastMatch.Index + lastMatch.Length)..].Trim();
            if (string.IsNullOrEmpty(text)) continue;

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int min)) continue;
                if (!int.TryParse(m.Groups[2].Value, out int sec)) continue;
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value;
                    ms = frac.Length switch
                    {
                        1 => int.Parse(frac) * 100,
                        2 => int.Parse(frac) * 10,
                        _ => int.Parse(frac[..3])
                    };
                }

                list.Add(new LyricLine
                {
                    Time = new TimeSpan(0, 0, min, sec, ms),
                    Text = text
                });
            }
        }

        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    private string GetCachePath(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string name = Convert.ToHexString(hash)[..24];
        return Path.Combine(_cacheDir, $"{name}.json");
    }

    public void Dispose()
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _httpClient.Dispose();
    }

    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]")]
    private static partial Regex LrcLineRegex();
}
