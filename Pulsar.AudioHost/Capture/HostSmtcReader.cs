using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Serilog;
using Windows.Media.Control;

namespace Pulsar.AudioHost.Capture;

internal sealed record HostSmtcSnapshot(
    string Title,
    string Artist,
    string Album,
    bool IsPlaying,
    long PositionMs = -1,
    long DurationMs = 0,
    DateTimeOffset? TimelineUpdatedAt = null,
    string? SourceApp = null,
    bool IsFromSmtc = true,
    string? ExternalTrackId = null,
    long TrackInstanceId = 0,
    string? LocalCoverPath = null);

/// <summary>
/// Reads currently playing track metadata directly inside the standalone Pulsar.AudioHost process.
/// Primary source: Windows SMTC (GlobalSystemMediaTransportControls).
/// Fallback source: Win32 window title enumeration (essential for NetEase Cloud Music 2.x/3.x,
/// which updates its OrpheusBrowserHost window title with "Song - Artist" even when minimized to tray
/// or when SMTC is not enabled).
/// </summary>
internal sealed class HostSmtcReader : IAsyncDisposable
{
    private readonly CancellationTokenSource cts = new();
    private readonly Task pollTask;
    private readonly object hintLock = new();
    private readonly BodianTrackReader bodianReader = new();

    private string? targetProcessHint;
    private volatile HostSmtcSnapshot? current;
    private static string? lastThumbKey;
    private static string? lastThumbPath;

    public HostSmtcSnapshot? Current => current;

    public HostSmtcReader()
    {
        pollTask = Task.Run(() => RunAsync(cts.Token));
    }

    public void SetTargetProcess(string? processName)
    {
        lock (hintLock)
        {
            targetProcessHint = processName;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct);
            Log.Information("HostSmtcReader initialized successfully");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Keep running so window-title fallback (e.g. NetEase Cloud Music) still works even without SMTC.
            Log.Warning(ex, "HostSmtcReader SMTC unavailable; falling back to window title detection");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? hint;
                lock (hintLock) hint = targetProcessHint;

                HostSmtcSnapshot? snap = null;
                if (manager is not null)
                    snap = await QuerySmtcAsync(manager, hint, ct);

                var isBodianHint = !string.IsNullOrWhiteSpace(hint) &&
                                   hint.Contains("bodian", StringComparison.OrdinalIgnoreCase);

                if (snap is null || (string.IsNullOrWhiteSpace(snap.Title) && string.IsNullOrWhiteSpace(snap.Artist)))
                {
                    if (isBodianHint)
                    {
                        snap = QueryBodianFallback();
                    }
                    else
                    {
                        snap = QueryWindowTitleFallback(hint);
                        if (snap is null && string.IsNullOrWhiteSpace(hint))
                            snap = QueryBodianFallback();
                    }
                }
                else if (!snap.IsPlaying && string.IsNullOrWhiteSpace(hint))
                {
                    // In System Loopback mode (no hint), don't let a paused SMTC session (e.g. QQ Music)
                    // shadow a recently started Bodian Music track.
                    var bodianSnap = QueryBodianFallback();
                    if (bodianSnap is not null && bodianSnap.TrackInstanceId > 0)
                    {
                        var startedUtc = new DateTimeOffset(bodianSnap.TrackInstanceId, TimeSpan.Zero);
                        var ageMs = (DateTimeOffset.UtcNow - startedUtc).TotalMilliseconds;
                        var maxAgeMs = bodianSnap.DurationMs > 0 ? bodianSnap.DurationMs + 30_000 : 600_000;
                        if (ageMs >= -5_000 && ageMs <= maxAgeMs)
                            snap = bodianSnap;
                    }
                }

                current = snap;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Verbose("HostSmtcReader poll failed: {msg}", ex.Message);
            }

            try
            {
                await Task.Delay(500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<HostSmtcSnapshot?> QuerySmtcAsync(
        GlobalSystemMediaTransportControlsSessionManager manager, string? hint, CancellationToken ct)
    {
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch
        {
            return null;
        }

        GlobalSystemMediaTransportControlsSession? best = null;
        var bestScore = int.MinValue;

        foreach (var session in sessions)
        {
            try
            {
                var appId = session.SourceAppUserModelId ?? "";
                var info = session.GetPlaybackInfo();
                var isPlaying = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var isPaused = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;

                var score = isPlaying ? 100 : isPaused ? 20 : 0;

                if (!string.IsNullOrWhiteSpace(hint))
                {
                    if (!MatchesProcessHint(appId, hint)) continue;
                    score += 500;
                }
                else
                {
                    if (!IsMusicPlayerApp(appId)) continue;
                    score += 200;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = session;
                }
            }
            catch
            {
                // session closed mid-read
            }
        }

        if (best is null) return null;

        try
        {
            var props = await best.TryGetMediaPropertiesAsync().AsTask(ct);
            var title = props?.Title?.Trim() ?? "";
            var rawArtist = props?.Artist?.Trim() ?? "";
            var rawAlbum = props?.AlbumTitle?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(rawArtist))
                return null;

            var (artist, album) = NormalizeSmtcArtistAlbum(best.SourceAppUserModelId, rawArtist, rawAlbum);

            var playback = best.GetPlaybackInfo();
            var isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            long posMs = -1;
            long durMs = 0;
            DateTimeOffset? updatedAt = null;
            try
            {
                var timeline = best.GetTimelineProperties();
                var durSpan = timeline is null ? TimeSpan.Zero : timeline.EndTime - timeline.StartTime;
                if (timeline is not null && durSpan > TimeSpan.Zero && timeline.LastUpdatedTime.Year > 2000)
                {
                    posMs = (long)Math.Max(0, (timeline.Position - timeline.StartTime).TotalMilliseconds);
                    durMs = (long)Math.Max(0, durSpan.TotalMilliseconds);
                    updatedAt = timeline.LastUpdatedTime;
                }
            }
            catch
            {
                // Some players don't expose timeline properties.
            }

            string? localCoverPath = null;
            var thumbKey = $"{best.SourceAppUserModelId}||{artist}||{title}||{album}";
            if (string.Equals(thumbKey, lastThumbKey, StringComparison.Ordinal))
            {
                localCoverPath = lastThumbPath;
            }
            else if (props?.Thumbnail is { } thumbRef)
            {
                localCoverPath = await SaveSmtcThumbnailAsync(thumbRef, thumbKey, ct);
                lastThumbKey = thumbKey;
                lastThumbPath = localCoverPath;
            }
            else
            {
                lastThumbKey = thumbKey;
                lastThumbPath = null;
            }

            return new HostSmtcSnapshot(
                title,
                artist,
                album,
                isPlaying,
                posMs,
                durMs,
                updatedAt,
                best.SourceAppUserModelId,
                IsFromSmtc: true,
                LocalCoverPath: localCoverPath);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> SaveSmtcThumbnailAsync(
        Windows.Storage.Streams.IRandomAccessStreamReference thumbRef, string key, CancellationToken ct)
    {
        try
        {
            using var stream = await thumbRef.OpenReadAsync().AsTask(ct);
            if (stream.Size == 0 || stream.Size > 2_000_000) return null;
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream((int)stream.Size);
            await netStream.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            if (bytes.Length < 32) return null;

            var dir = Path.Combine(Path.GetTempPath(), "PulsarCoverCache");
            Directory.CreateDirectory(dir);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
            var path = Path.Combine(dir, $"smtc_{hash}.img");
            if (!File.Exists(path))
            {
                await File.WriteAllBytesAsync(path, bytes, ct);
                // Best-effort trim old cached thumbnails
                try
                {
                    var files = Directory.GetFiles(dir, "smtc_*.img");
                    if (files.Length > 24)
                    {
                        Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));
                        for (var i = 0; i < files.Length - 16; i++)
                            File.Delete(files[i]);
                    }
                }
                catch { /* ignore */ }
            }

            return path;
        }
        catch
        {
            return null;
        }
    }

    private static (string Artist, string Album) NormalizeSmtcArtistAlbum(string? appId, string artist, string album)
    {
        // Apple Music on Windows packs "Artist — Album" (em-dash U+2014) into Artist while leaving AlbumTitle empty.
        if (!string.IsNullOrWhiteSpace(appId) &&
            appId.Contains("applemusic", StringComparison.OrdinalIgnoreCase))
        {
            var dashIdx = artist.IndexOf('\u2014');
            if (dashIdx > 0)
            {
                var left = artist[..dashIdx].Trim();
                var right = artist[(dashIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(left))
                {
                    artist = left;
                    if (string.IsNullOrEmpty(album) && !string.IsNullOrEmpty(right))
                        album = right;
                }
            }
        }

        return (artist, album);
    }

    private static bool MatchesProcessHint(string appId, string processName)
    {
        var normApp = appId.ToLowerInvariant();
        var normProc = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (normApp.Contains(normProc)) return true;
        if (normProc == "cloudmusic" &&
            (normApp.Contains("netease") || normApp.Contains("163") || normApp.Contains("orpheus")))
            return true;
        if (normProc == "qqmusic" && normApp.Contains("tencent") && normApp.Contains("music"))
            return true;
        if (normProc == "applemusic" && normApp.Contains("apple") && normApp.Contains("music"))
            return true;
        if (normProc.Contains("bodian") && normApp.Contains("bodian"))
            return true;
        return false;
    }

    private static bool IsMusicPlayerApp(string appId)
    {
        var norm = appId.ToLowerInvariant();
        return norm.Contains("qqmusic") ||
               norm.Contains("cloudmusic") ||
               norm.Contains("netease") ||
               norm.Contains("orpheus") ||
               norm.Contains("applemusic") ||
               norm.Contains("appleinc.applemusic") ||
               norm.Contains("bodian") ||
               norm.Contains("kugou") ||
               norm.Contains("kuwo") ||
               norm.Contains("lx-music") ||
               norm.Contains("yesplaymusic") ||
               norm.Contains("spotify") ||
               norm.Contains("foobar2000") ||
               norm.Contains("musicbee");
    }

    private HostSmtcSnapshot? QueryBodianFallback()
    {
        var track = bodianReader.TryReadLatestTrack();
        if (track is null || string.IsNullOrWhiteSpace(track.Title)) return null;

        long initialPosMs = 0;
        var elapsedMs = (long)(DateTime.Now - track.StartedAtLocal).TotalMilliseconds;
        if (elapsedMs >= 0 && (track.DurationMs <= 0 || elapsedMs < track.DurationMs))
            initialPosMs = elapsedMs;

        return new HostSmtcSnapshot(
            track.Title,
            track.Artist,
            track.Album,
            IsPlaying: true,
            PositionMs: initialPosMs,
            DurationMs: track.DurationMs,
            TimelineUpdatedAt: null,
            SourceApp: "bodian_pc",
            IsFromSmtc: false,
            ExternalTrackId: track.SongId > 0 ? $"kuwo:{track.SongId}" : null,
            TrackInstanceId: track.StartedAtLocal.ToUniversalTime().Ticks);
    }

    /// <summary>
    /// Fallback metadata reader via Win32 EnumWindows (includes hidden/minimized-to-tray top-level windows).
    /// NetEase Cloud Music keeps its OrpheusBrowserHost window title updated with "Title - Artist" at all times.
    /// </summary>
    private static HostSmtcSnapshot? QueryWindowTitleFallback(string? hint)
    {
        try
        {
            var targetProcNames = GetFallbackTargetProcessNames(hint);
            var pidToName = new Dictionary<uint, string>();

            foreach (var procName in targetProcNames)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            pidToName[(uint)p.Id] = procName;
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }
                }
                catch
                {
                    // ignore inaccessible processes
                }
            }

            if (pidToName.Count == 0) return null;

            string? bestTitle = null;
            string? bestProcName = null;
            var bestScore = int.MinValue;
            var titleBuf = new StringBuilder(512);
            var classBuf = new StringBuilder(256);

            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out var pid);
                if (!pidToName.TryGetValue(pid, out var procName)) return true;

                var len = GetWindowTextLength(hWnd);
                if (len <= 0 || len > 500) return true;

                titleBuf.Clear();
                if (GetWindowText(hWnd, titleBuf, titleBuf.Capacity) <= 0) return true;
                var rawTitle = titleBuf.ToString().Trim();
                if (string.IsNullOrWhiteSpace(rawTitle)) return true;

                classBuf.Clear();
                GetClassName(hWnd, classBuf, classBuf.Capacity);
                var className = classBuf.ToString();

                if (IsIgnoredWindow(className, rawTitle)) return true;

                var score = ScoreWindowCandidate(procName, className, rawTitle);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestTitle = rawTitle;
                    bestProcName = procName;
                }

                return true;
            }, IntPtr.Zero);

            if (bestTitle is null || bestScore <= 0) return null;

            var (title, artist) = ParseWindowTrackTitle(bestTitle);
            if (string.IsNullOrWhiteSpace(title)) return null;

            return new HostSmtcSnapshot(title, artist, "", IsPlaying: true, SourceApp: bestProcName, IsFromSmtc: false);
        }
        catch (Exception ex)
        {
            Log.Verbose("Window title metadata fallback failed: {msg}", ex.Message);
            return null;
        }
    }

    private static string[] GetFallbackTargetProcessNames(string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var norm = hint.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (!string.IsNullOrEmpty(norm) && !string.Equals(norm, "System Loopback", StringComparison.OrdinalIgnoreCase))
                return [norm];
        }

        return ["cloudmusic", "QQMusic", "KuGou", "kwmusic", "lx-music-desktop", "Spotify"];
    }

    private static bool IsIgnoredWindow(string className, string title)
    {
        // Ignore system / IME / desktop lyrics / tooltip windows
        if (className.Contains("IME", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("GDI+", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("Tooltip", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("DesktopLyrics", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("CicMarshalWndClass", StringComparison.OrdinalIgnoreCase))
            return true;

        // Ignore generic idle app titles (player open but no song playing)
        return title.Equals("网易云音乐", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("NetEase Cloud Music", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("CloudMusic", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("QQ音乐", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("QQMusic", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("Apple Music", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("酷狗音乐", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("酷我音乐", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("Default IME", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("迷你模式", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("桌面歌词", StringComparison.OrdinalIgnoreCase) ||
               title.Equals("歌词", StringComparison.OrdinalIgnoreCase);
    }

    private static int ScoreWindowCandidate(string procName, string className, string title)
    {
        var score = 0;

        // NetEase Cloud Music main window class is OrpheusBrowserHost (works even when minimized to tray)
        if (string.Equals(procName, "cloudmusic", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(className, "OrpheusBrowserHost", StringComparison.OrdinalIgnoreCase))
                score += 1000;
            else if (title.Contains(" - ", StringComparison.Ordinal))
                score += 300;
            else
                return 0;
        }
        else if (string.Equals(procName, "QQMusic", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(className, "TXGuiFoundation", StringComparison.OrdinalIgnoreCase) &&
                title.Contains(" - ", StringComparison.Ordinal))
                score += 800;
            else if (title.Contains(" - ", StringComparison.Ordinal))
                score += 200;
            else
                return 0;
        }
        else
        {
            // For arbitrary players, require "Title - Artist" pattern to avoid picking utility/dialog titles.
            if (!title.Contains(" - ", StringComparison.Ordinal))
                return 0;
            score += 200;
        }

        if (title.Contains(" - ", StringComparison.Ordinal))
            score += 100;

        return score;
    }

    private static (string Title, string Artist) ParseWindowTrackTitle(string rawTitle)
    {
        // Strip common player suffixes like " - 网易云音乐" or " - QQ音乐"
        var cleaned = rawTitle.Trim();
        string[] suffixes = [" - 网易云音乐", " - NetEase Cloud Music", " - QQ音乐", " - Apple Music", " - 酷狗音乐", " - 酷我音乐", " - Spotify"];
        foreach (var suffix in suffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^suffix.Length].Trim();
                break;
            }
        }

        // Split on the LAST " - " so song titles containing " - " stay intact (e.g. "Song - Remix - Artist").
        var idx = cleaned.LastIndexOf(" - ", StringComparison.Ordinal);
        if (idx > 0 && idx + 3 < cleaned.Length)
        {
            var title = cleaned[..idx].Trim();
            var artist = cleaned[(idx + 3)..].Trim();
            return (title, artist);
        }

        return (cleaned, "");
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { await pollTask; } catch { /* ignore */ }
        cts.Dispose();
    }
}
