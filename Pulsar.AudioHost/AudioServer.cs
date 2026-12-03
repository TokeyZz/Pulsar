using Pulsar.AudioHost.Capture;
using Pulsar.AudioHost.Playback;
using Pulsar.Common.Api;

namespace Pulsar.AudioHost;

/// <summary>
/// Implementation of the IRemoteEngine JSON-RPC API.
///
/// Note, the weird usage of Task for these simple methods is to allow the client to use
/// the strongly-typed RPC invocation method in JSON-RPC, while also enforcing that the server
/// uses the same construct.
///
/// See https://microsoft.github.io/vs-streamjsonrpc/docs/proxies.html#server-side-concerns
/// </summary>
public class AudioServer : IRemoteEngine, IAsyncDisposable
{
    private readonly FilePlayer filePlayer = new();
    private readonly LiveCaptureService liveCapture = new();

    public AudioServer()
    {
        // Forward through a lambda so handlers added to AudioServer later are used.
        filePlayer.OnUpdated += (_, snapshot) => OnUpdated?.Invoke(this, snapshot);
    }

    public Task LoadAsync(string path, TimeSpan position, bool startPlaying, long playbackId, CancellationToken ct)
    {
        filePlayer.Load(path, position, startPlaying, playbackId);
        return Task.CompletedTask;
    }

    public Task LoadBytesAsync(
        string displayPath, byte[] audioData, TimeSpan position, bool startPlaying, long playbackId, CancellationToken ct)
    {
        filePlayer.LoadBytes(displayPath, audioData, position, startPlaying, playbackId);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        filePlayer.Stop();
        return Task.CompletedTask;
    }

    public Task PauseAsync(CancellationToken ct)
    {
        filePlayer.Pause();
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken ct)
    {
        filePlayer.Resume();
        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(float volume, CancellationToken ct)
    {
        filePlayer.Volume(volume);
        return Task.CompletedTask;
    }

    public Task SeekAsync(TimeSpan position, CancellationToken ct)
    {
        filePlayer.Seek(position);
        return Task.CompletedTask;
    }

    public Task<EngineSnapshot> GetStateAsync(CancellationToken ct) =>
        Task.FromResult(filePlayer.Snapshot with
        {
            ObservedAt = DateTimeOffset.UtcNow,
        });

    public Task<IReadOnlyList<AudioProcessInfo>> ListAudioProcessesAsync(CancellationToken ct) =>
        Task.Run(() => AudioProcessEnumerator.ListAudioProcesses(), ct);

    public Task StartLiveCaptureAsync(LiveCaptureConfig config, CancellationToken ct) =>
        liveCapture.StartAsync(config, ct);

    public Task StopLiveCaptureAsync(CancellationToken ct) =>
        liveCapture.StopAsync(ct);

    public Task<LiveCaptureStatus> GetLiveCaptureStatusAsync(CancellationToken ct) =>
        Task.FromResult(liveCapture.Status);

    public Task SetLiveProxyAsync(LiveProxyConfig proxy, CancellationToken ct)
    {
        filePlayer.SetLiveProxy(proxy);
        liveCapture.SetLiveProxy(proxy);
        return Task.CompletedTask;
    }

    public Task SetLiveLyricOffsetAsync(int offsetMs, CancellationToken ct)
    {
        liveCapture.SetLyricOffset(offsetMs);
        return Task.CompletedTask;
    }

    public Task ResetLiveLyricClockAsync(long positionMs, CancellationToken ct)
    {
        liveCapture.ResetLyricClock(positionMs);
        return Task.CompletedTask;
    }

    public event EventHandler<EngineSnapshot>? OnUpdated;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await liveCapture.DisposeAsync();
        await filePlayer.DisposeAsync();
    }
}
