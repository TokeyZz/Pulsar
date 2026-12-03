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
    bool IsFromSmtc = true);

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

    private string? targetProcessHint;
    private volatile HostSmtcSnapshot? current;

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

                if (snap is null || (string.IsNullOrWhiteSpace(snap.Title) && string.IsNullOrWhiteSpace(snap.Artist)))
                    snap = QueryWindowTitleFallback(hint);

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
            var artist = props?.Artist?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
                return null;

            var playback = best.GetPlaybackInfo();
            var isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            long posMs = -1;
            long durMs = 0;
            DateTimeOffset? updatedAt = null;
            try
            {
                var timeline = best.GetTimelineProperties();
                if (timeline is not null && timeline.EndTime > TimeSpan.Zero && timeline.LastUpdatedTime.Year > 2000)
                {
                    posMs = (long)Math.Max(0, timeline.Position.TotalMilliseconds);
                    durMs = (long)Math.Max(0, timeline.EndTime.TotalMilliseconds);
                    updatedAt = timeline.LastUpdatedTime;
                }
            }
            catch
            {
                // Some players don't expose timeline properties.
            }

            return new HostSmtcSnapshot(
                title,
                artist,
                props?.AlbumTitle?.Trim() ?? "",
                isPlaying,
                posMs,
                durMs,
                updatedAt,
                best.SourceAppUserModelId,
                IsFromSmtc: true);
        }
        catch
        {
            return null;
        }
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
        return false;
    }

    private static bool IsMusicPlayerApp(string appId)
    {
        var norm = appId.ToLowerInvariant();
        return norm.Contains("qqmusic") ||
               norm.Contains("cloudmusic") ||
               norm.Contains("netease") ||
               norm.Contains("orpheus") ||
               norm.Contains("kugou") ||
               norm.Contains("kuwo") ||
               norm.Contains("lx-music") ||
               norm.Contains("yesplaymusic") ||
               norm.Contains("spotify") ||
               norm.Contains("foobar2000") ||
               norm.Contains("musicbee");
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
        string[] suffixes = [" - 网易云音乐", " - NetEase Cloud Music", " - QQ音乐", " - 酷狗音乐", " - 酷我音乐", " - Spotify"];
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
