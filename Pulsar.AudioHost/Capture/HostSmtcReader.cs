using Serilog;
using Windows.Media.Control;

namespace Pulsar.AudioHost.Capture;

internal sealed record HostSmtcSnapshot(string Title, string Artist, string Album, bool IsPlaying);

/// <summary>
/// Reads Windows SMTC (GlobalSystemMediaTransportControls) directly inside the standalone
/// Pulsar.AudioHost process, avoiding Dalamud's isolated AssemblyLoadContext WinRT issues.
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
        GlobalSystemMediaTransportControlsSessionManager? manager;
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
            Log.Warning(ex, "HostSmtcReader unavailable");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                current = await QueryAsync(manager, ct);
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
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<HostSmtcSnapshot?> QueryAsync(
        GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken ct)
    {
        string? hint;
        lock (hintLock) hint = targetProcessHint;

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
            var playback = best.GetPlaybackInfo();
            var isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            return new HostSmtcSnapshot(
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

    private static bool MatchesProcessHint(string appId, string processName)
    {
        var normApp = appId.ToLowerInvariant();
        var normProc = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (normApp.Contains(normProc)) return true;
        if (normProc == "cloudmusic" && (normApp.Contains("netease") || normApp.Contains("163"))) return true;
        if (normProc == "qqmusic" && normApp.Contains("tencent") && normApp.Contains("music")) return true;
        return false;
    }

    private static bool IsMusicPlayerApp(string appId)
    {
        var norm = appId.ToLowerInvariant();
        return norm.Contains("qqmusic") ||
               norm.Contains("cloudmusic") ||
               norm.Contains("netease") ||
               norm.Contains("kugou") ||
               norm.Contains("kuwo") ||
               norm.Contains("lx-music") ||
               norm.Contains("yesplaymusic") ||
               norm.Contains("spotify") ||
               norm.Contains("foobar2000") ||
               norm.Contains("musicbee");
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { await pollTask; } catch { /* ignore */ }
        cts.Dispose();
    }
}
