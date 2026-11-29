using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace Pulsar.Broadcast.LiveCapture;

public sealed record SmtcTrackInfo(
    string AppId,
    string Title,
    string Artist,
    string Album,
    bool IsPlaying)
{
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Artist) && !string.IsNullOrWhiteSpace(Title))
                return $"{Artist} - {Title}";
            if (!string.IsNullOrWhiteSpace(Title))
                return Title;
            return string.Empty;
        }
    }
}

/// <summary>
/// Reads now-playing track metadata (title, artist, album, playing state) from Windows SMTC
/// (GlobalSystemMediaTransportControls), which QQ Music, NetEase Cloud Music, Spotify, browsers,
/// and modern desktop music apps natively publish.
/// </summary>
internal sealed class SmtcWatcher : IAsyncDisposable
{
    private readonly CancellationTokenSource cts = new();
    private readonly Task pollTask;
    private readonly Lock stateLock = new();

    private string? preferredProcessHint;
    private SmtcTrackInfo? current;

    public SmtcTrackInfo? Current
    {
        get
        {
            lock (stateLock) return current;
        }
    }

    public event Action<SmtcTrackInfo?>? OnTrackChanged;

    public SmtcWatcher(string? preferredProcessHint = null)
    {
        this.preferredProcessHint = preferredProcessHint;
        pollTask = Task.Run(() => RunAsync(cts.Token));
    }

    public void SetPreferredProcess(string? processName)
    {
        lock (stateLock)
        {
            preferredProcessHint = processName;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Windows SMTC unavailable; live capture will stream without automatic song titles");
            return;
        }

        // Poll every 1.2s — lightweight and reliable even for players (like older QQ/NetEase builds)
        // that occasionally omit MediaPropertiesChanged notifications on track changes.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var next = await QueryBestSessionAsync(manager, ct);
                var changed = false;
                lock (stateLock)
                {
                    if (!Equals(current, next))
                    {
                        current = next;
                        changed = true;
                    }
                }

                if (changed) OnTrackChanged?.Invoke(next);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Plugin.Log.Verbose("SMTC poll skipped: {msg}", ex.Message);
            }

            try
            {
                await Task.Delay(1200, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<SmtcTrackInfo?> QueryBestSessionAsync(
        GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken ct)
    {
        string? hint;
        lock (stateLock) hint = preferredProcessHint;

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch
        {
            return null;
        }

        if (sessions.Count == 0) return null;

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

                var score = 0;
                if (isPlaying) score += 100;
                else if (isPaused) score += 20;

                if (!string.IsNullOrWhiteSpace(hint))
                {
                    if (!MatchesProcessHint(appId, hint)) continue;
                    score += 500;
                }
                else
                {
                    // In Auto music-player mode, only track dedicated music players (not random browser tabs).
                    if (!IsPreferredCnMusicPlayer(appId)) continue;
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
                // session may have closed mid-enumeration
            }
        }

        if (best is null) return null;

        try
        {
            var props = await best.TryGetMediaPropertiesAsync().AsTask(ct);
            var playback = best.GetPlaybackInfo();
            var isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            return new SmtcTrackInfo(
                best.SourceAppUserModelId ?? "",
                props?.Title?.Trim() ?? "",
                props?.Artist?.Trim() ?? "",
                props?.AlbumTitle?.Trim() ?? "",
                isPlaying);
        }
        catch
        {
            return null;
        }
    }

    internal static bool MatchesProcessHint(string appId, string processName)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(processName)) return false;
        var normApp = appId.ToLowerInvariant();
        var normProc = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (normApp.Contains(normProc)) return true;

        // Handle known UWP / installer AUMID aliases for QQ Music and NetEase Cloud Music.
        if (normProc == "cloudmusic" && (normApp.Contains("netease") || normApp.Contains("163"))) return true;
        if (normProc == "qqmusic" && (normApp.Contains("tencent") && normApp.Contains("music"))) return true;
        return false;
    }

    internal static bool IsPreferredCnMusicPlayer(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        var norm = appId.ToLowerInvariant();
        return norm.Contains("qqmusic") ||
               norm.Contains("cloudmusic") ||
               norm.Contains("netease") ||
               norm.Contains("kugou") ||
               norm.Contains("kuwo") ||
               norm.Contains("lx-music") ||
               norm.Contains("yesplaymusic") ||
               norm.Contains("spotify");
    }

    /// <summary>Maps an SMTC SourceAppUserModelId back to a Windows process name hint when in Auto mode.</summary>
    internal static string? InferProcessNameFromAppId(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        var norm = appId.ToLowerInvariant();
        if (norm.Contains("qqmusic")) return "QQMusic";
        if (norm.Contains("cloudmusic") || norm.Contains("netease")) return "cloudmusic";
        if (norm.Contains("spotify")) return "Spotify";
        if (norm.Contains("kugou")) return "Kugou";
        if (norm.Contains("kuwo")) return "Kuwo";
        if (norm.Contains("lx-music")) return "lx-music-desktop";
        if (norm.Contains("yesplaymusic")) return "YesPlayMusic";
        if (norm.Contains("foobar2000")) return "foobar2000";
        if (norm.Contains("chrome")) return "chrome";
        if (norm.Contains("msedge") || norm.Contains("edge")) return "msedge";
        if (norm.Contains("firefox")) return "firefox";

        // Standard Win32 AUMIDs often end with "xxx.exe"
        if (norm.EndsWith(".exe"))
        {
            var fileName = System.IO.Path.GetFileNameWithoutExtension(appId);
            if (!string.IsNullOrWhiteSpace(fileName)) return fileName;
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try
        {
            await pollTask;
        }
        catch
        {
            // ignore
        }

        cts.Dispose();
    }
}
