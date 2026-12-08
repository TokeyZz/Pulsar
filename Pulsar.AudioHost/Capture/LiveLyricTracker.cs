using Pulsar.Common.Api;

namespace Pulsar.AudioHost.Capture;

internal sealed class LiveLyricTracker : IAsyncDisposable
{
    private readonly HostSmtcReader smtcReader;
    private readonly Func<bool> isAudioAudible;
    private readonly LyricFetcher fetcher;
    private readonly Action<LiveLyricSnapshot> onSnapshotPublished;
    private readonly CancellationTokenSource cts = new();
    private readonly Task loopTask;
    private readonly object stateLock = new();

    private CancellationTokenSource? fetchCts;
    private string currentTrackKey = string.Empty;
    private ParsedLyrics? currentLyrics;
    private string currentSourceState = "None";

    // Timeline tracking
    private long lastSmtcPosMs = -1;
    private DateTimeOffset? lastSmtcUpdatedAt;
    private long lastTrackInstanceId;
    private double trackedPosMs;
    private double fallbackPosMs;
    private DateTimeOffset lastTickUtc = DateTimeOffset.UtcNow;
    private int offsetMs;

    private volatile LiveLyricSnapshot? currentSnapshot;
    private PublishKey? lastPublishedKey;
    private long lastPublishedPosMs;
    private DateTimeOffset lastPublishedUtc = DateTimeOffset.MinValue;
    private bool lastPublishedPlaying;

    private sealed record PublishKey(
        string? TrackTitle,
        string? TrackArtist,
        string? Line,
        string? Translation,
        bool IsPlaying,
        bool HasSyncedLyrics,
        string? Source,
        long LineStartMs,
        string? CoverUrl);

    public LiveLyricSnapshot? CurrentSnapshot => currentSnapshot;

    public LiveLyricTracker(
        HostSmtcReader smtcReader,
        Func<bool> isAudioAudible,
        Func<LiveProxyConfig> proxyProvider,
        Action<LiveLyricSnapshot> onSnapshotPublished,
        int initialOffsetMs = 0)
    {
        this.smtcReader = smtcReader;
        this.isAudioAudible = isAudioAudible;
        this.onSnapshotPublished = onSnapshotPublished;
        offsetMs = Math.Clamp(initialOffsetMs, -30_000, 30_000);
        fetcher = new LyricFetcher(proxyProvider);
        loopTask = Task.Run(() => RunLoopAsync(cts.Token));
    }

    public void SetOffsetMs(int nextOffsetMs)
    {
        lock (stateLock)
        {
            offsetMs = Math.Clamp(nextOffsetMs, -30_000, 30_000);
        }
        EvaluateTick(forcePublish: true);
    }

    public void ResetClock(long positionMs)
    {
        lock (stateLock)
        {
            fallbackPosMs = Math.Max(0, positionMs);
            lastTickUtc = DateTimeOffset.UtcNow;
        }
        EvaluateTick(forcePublish: true);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                EvaluateTick(forcePublish: false);
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // keep ticking
            }
        }
    }

    private void EvaluateTick(bool forcePublish)
    {
        var smtc = smtcReader.Current;
        var now = DateTimeOffset.UtcNow;

        if (smtc is null || string.IsNullOrWhiteSpace(smtc.Title))
        {
            LiveLyricSnapshot? cleared = null;
            bool shouldPublish = false;
            lock (stateLock)
            {
                if (!string.IsNullOrEmpty(currentTrackKey))
                {
                    currentTrackKey = string.Empty;
                    currentLyrics = null;
                    currentSourceState = "None";
                    lastTrackInstanceId = 0;
                    fetchCts?.Cancel();
                    cleared = new LiveLyricSnapshot(
                        null, null, null, null, null, 0, 0, false, now.ToUnixTimeMilliseconds(),
                        Source: "None", HasSyncedLyrics: false, HasTimeline: false, OffsetMs: offsetMs);
                    currentSnapshot = cleared;
                    shouldPublish = true;
                    lastPublishedKey = new PublishKey(null, null, null, null, false, false, "None", 0, null);
                    lastPublishedPosMs = 0;
                    lastPublishedUtc = DateTimeOffset.MinValue;
                    lastPublishedPlaying = false;
                }
                lastTickUtc = now;
            }
            if (shouldPublish && cleared is not null)
                onSnapshotPublished(cleared);
            return;
        }

        var trackKey = $"{smtc.Artist.Trim()}||{smtc.Title.Trim()}";
        CancellationTokenSource? newFetchCts = null;
        string? fetchTitle = null;
        string? fetchArtist = null;
        long fetchDuration = 0;
        string? fetchApp = null;
        string? fetchExternalId = null;

        LiveLyricSnapshot snapshotToPublish;
        bool publish;

        lock (stateLock)
        {
            var dtMs = Math.Clamp((now - lastTickUtc).TotalMilliseconds, 0, 2000);
            lastTickUtc = now;

            bool hasTimeline = smtc.PositionMs >= 0 && smtc.DurationMs > 0 && smtc.TimelineUpdatedAt is not null;
            long initialFallbackPos = (!hasTimeline && smtc.PositionMs >= 0) ? smtc.PositionMs : 0;
            if (smtc.DurationMs > 0)
                initialFallbackPos = Math.Clamp(initialFallbackPos, 0, smtc.DurationMs);

            if (!string.Equals(trackKey, currentTrackKey, StringComparison.OrdinalIgnoreCase))
            {
                currentTrackKey = trackKey;
                currentLyrics = null;
                currentSourceState = "Loading";
                lastSmtcPosMs = -1;
                lastSmtcUpdatedAt = null;
                lastTrackInstanceId = smtc.TrackInstanceId;
                trackedPosMs = 0;
                fallbackPosMs = initialFallbackPos;
                lastPublishedUtc = DateTimeOffset.MinValue;

                fetchCts?.Cancel();
                fetchCts?.Dispose();
                fetchCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                newFetchCts = fetchCts;
                fetchTitle = smtc.Title.Trim();
                fetchArtist = smtc.Artist.Trim();
                fetchDuration = smtc.DurationMs;
                fetchApp = smtc.SourceApp;
                fetchExternalId = smtc.ExternalTrackId;
            }
            else if (smtc.TrackInstanceId != 0 && smtc.TrackInstanceId != lastTrackInstanceId)
            {
                lastTrackInstanceId = smtc.TrackInstanceId;
                fallbackPosMs = initialFallbackPos;
            }

            bool effectivePlaying = smtc.IsFromSmtc ? smtc.IsPlaying : isAudioAudible();
            long rawPosMs;

            if (hasTimeline)
            {
                var ts = smtc.TimelineUpdatedAt!.Value;
                if (smtc.PositionMs != lastSmtcPosMs || lastSmtcUpdatedAt != ts)
                {
                    lastSmtcPosMs = smtc.PositionMs;
                    lastSmtcUpdatedAt = ts;
                    trackedPosMs = smtc.PositionMs + (effectivePlaying ? Math.Max(0, (now - ts).TotalMilliseconds) : 0);
                }
                else if (effectivePlaying)
                {
                    trackedPosMs += dtMs;
                }

                trackedPosMs = Math.Clamp(trackedPosMs, 0, smtc.DurationMs);
                rawPosMs = (long)trackedPosMs;
            }
            else
            {
                if (effectivePlaying && isAudioAudible())
                    fallbackPosMs += dtMs;
                if (smtc.DurationMs > 0)
                    fallbackPosMs = Math.Clamp(fallbackPosMs, 0, smtc.DurationMs);
                rawPosMs = (long)fallbackPosMs;
            }

            var effectivePosMs = Math.Max(0, rawPosMs + offsetMs);
            string? line = null;
            string? translation = null;
            string? nextLine = null;
            long lineStartMs = 0;
            long lineEndMs = 0;
            string? wordTimings = null;
            bool hasSynced = currentLyrics is { HasSyncedLines: true };
            if (hasSynced && currentLyrics is not null)
            {
                (line, translation, nextLine, lineStartMs, lineEndMs, wordTimings) = currentLyrics.GetLineAt(effectivePosMs);
            }

            var snap = new LiveLyricSnapshot(
                smtc.Title,
                smtc.Artist,
                line,
                translation,
                nextLine,
                effectivePosMs,
                smtc.DurationMs,
                effectivePlaying,
                now.ToUnixTimeMilliseconds(),
                Source: currentSourceState,
                HasSyncedLyrics: hasSynced,
                HasTimeline: hasTimeline,
                OffsetMs: offsetMs,
                LineStartMs: lineStartMs,
                LineEndMs: lineEndMs,
                WordTimings: wordTimings,
                CoverUrl: currentLyrics?.CoverUrl);

            currentSnapshot = snap;

            var key = new PublishKey(
                snap.TrackTitle,
                snap.TrackArtist,
                snap.Line,
                snap.Translation,
                snap.IsPlaying,
                snap.HasSyncedLyrics,
                snap.Source,
                snap.LineStartMs,
                snap.CoverUrl);

            var positionJumped = false;
            if (lastPublishedUtc != DateTimeOffset.MinValue)
            {
                var expectedPosMs = lastPublishedPosMs +
                                    (lastPublishedPlaying ? Math.Max(0, (now - lastPublishedUtc).TotalMilliseconds) : 0);
                if (Math.Abs(effectivePosMs - expectedPosMs) > 900)
                    positionJumped = true;
            }

            publish = forcePublish || !Equals(key, lastPublishedKey) || positionJumped;
            if (publish)
            {
                lastPublishedKey = key;
                lastPublishedPosMs = effectivePosMs;
                lastPublishedUtc = now;
                lastPublishedPlaying = effectivePlaying;
            }
            snapshotToPublish = snap;
        }

        if (newFetchCts is not null && fetchTitle is not null)
        {
            var token = newFetchCts.Token;
            var expectedKey = trackKey;
            _ = Task.Run(async () =>
            {
                var fetched = await fetcher.FetchAsync(fetchTitle, fetchArtist ?? "", fetchDuration, fetchApp, fetchExternalId, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                lock (stateLock)
                {
                    if (!string.Equals(currentTrackKey, expectedKey, StringComparison.OrdinalIgnoreCase))
                        return;

                    currentLyrics = fetched;
                    currentSourceState = fetched is { HasSyncedLines: true } ? fetched.Source : "None";
                }
                EvaluateTick(forcePublish: true);
            }, token);
        }

        if (publish)
            onSnapshotPublished(snapshotToPublish);
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { await loopTask.ConfigureAwait(false); } catch { /* ignore */ }
        lock (stateLock)
        {
            fetchCts?.Cancel();
            fetchCts?.Dispose();
            fetchCts = null;
        }
        fetcher.Dispose();
        cts.Dispose();
    }
}
