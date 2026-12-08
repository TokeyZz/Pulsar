using NAudio.Wave;
using PolyType;
using StreamJsonRpc;

namespace Pulsar.Common.Api;

public static class PipeNames
{
    /// <summary>Default if --pipe isn't provided (though in our case it currently always is)</summary>
    public const string AudioHost = "Pulsar.AudioHost";

    public const string AudioListening = "Pulsar.AudioHost.Listening";
    public const string AudioBroadcast = "Pulsar.AudioHost.Broadcast";

    public const string TranscodeHost = "Pulsar.TranscodeHost";
}

/// <summary>
/// API implemented by the AudioHost. Basically just a simple file player.
/// </summary>
[JsonRpcContract]
[GenerateShape(IncludeMethods = MethodShapeFlags.AllPublic)]
public partial interface IRemoteEngine
{
    Task LoadAsync(string path, TimeSpan position, bool startPlaying, long playbackId, CancellationToken ct);

    Task LoadBytesAsync(
        string displayPath, byte[] audioData, TimeSpan position, bool startPlaying, long playbackId, CancellationToken ct);

    Task StopAsync(CancellationToken ct);
    Task PauseAsync(CancellationToken ct);
    Task ResumeAsync(CancellationToken ct);

    Task SetVolumeAsync(float volume, CancellationToken ct);

    Task SeekAsync(TimeSpan position, CancellationToken ct);

    Task<EngineSnapshot> GetStateAsync(CancellationToken ct);

    /// <summary>Lists running Windows audio/music processes suitable for per-process loopback capture.</summary>
    Task<IReadOnlyList<AudioProcessInfo>> ListAudioProcessesAsync(CancellationToken ct);

    /// <summary>Starts capturing a target process (or system loopback) and streaming Opus frames.</summary>
    Task StartLiveCaptureAsync(LiveCaptureConfig config, CancellationToken ct);

    /// <summary>Stops any active live capture / streaming session.</summary>
    Task StopLiveCaptureAsync(CancellationToken ct);

    /// <summary>Returns the current status of the live capture &amp; streaming pipeline.</summary>
    Task<LiveCaptureStatus> GetLiveCaptureStatusAsync(CancellationToken ct);

    /// <summary>Configures the proxy used for outbound live WebSocket connections (publisher and listener).</summary>
    Task SetLiveProxyAsync(LiveProxyConfig proxy, CancellationToken ct);

    /// <summary>Adjusts the live lyric timing offset in milliseconds.</summary>
    Task SetLiveLyricOffsetAsync(int offsetMs, CancellationToken ct);

    /// <summary>Resets the fallback lyric clock to a specific position in milliseconds.</summary>
    Task ResetLiveLyricClockAsync(long positionMs, CancellationToken ct);

    /// <summary>
    /// Ordered engine updates. Sequence increases for the lifetime of an audio host.
    /// Natural ends and failures include the stopped state and reason in one update.
    /// </summary>
    event EventHandler<EngineSnapshot> OnUpdated;
}

public enum LiveTransportMode
{
    Relay,
    DirectHost,
}

public enum LiveProxyMode
{
    System = 0,
    Custom = 1,
    Direct = 2,
}

[GenerateShape]
public partial record LiveProxyConfig(
    LiveProxyMode Mode = LiveProxyMode.System,
    string? ProxyUrl = null,
    string? Username = null,
    string? Password = null);

[GenerateShape]
public partial record AudioProcessInfo(
    int ProcessId,
    string ProcessName,
    string DisplayName,
    bool HasActiveAudioSession,
    bool IsKnownMusicPlayer);

[GenerateShape]
public partial record LiveCaptureConfig(
    int TargetProcessId,
    string? TargetProcessName,
    LiveTransportMode TransportMode,
    string PublishUrl,
    int DirectListenPort,
    string RoomId,
    int BitrateKbps = 256,
    int FramesPerBatch = 5,
    LiveProxyConfig? Proxy = null,
    bool EnableLyrics = true,
    int LyricOffsetMs = 0,
    bool EnableAutoGain = false);

[GenerateShape]
public partial record LiveCaptureStatus(
    bool Active,
    string State,
    string? Error,
    int CapturedProcessId,
    string? CapturedProcessName,
    int BitrateKbps,
    long PacketsSent,
    int DirectSubscribers,
    float PeakLevel,
    string? SmtcTitle = null,
    string? SmtcArtist = null,
    string? SmtcAlbum = null,
    bool SmtcIsPlaying = false,
    float AppliedGain = 1f,
    LiveLyricSnapshot? CurrentLyric = null,
    string? SmtcCoverPath = null);

[GenerateShape]
public partial record EngineSnapshot(
    PlaybackState State,
    string? Path,
    string? LastError,
    PlaybackPosition? Position,
    DateTimeOffset ObservedAt,
    long PlaybackId = 0,
    long Sequence = 0,
    EndReason? TerminalReason = null,
    LiveLyricSnapshot? LiveLyric = null);

[GenerateShape]
public partial record PlaybackPosition(TimeSpan Current, TimeSpan Total);

public enum EndReason
{
    Finished,     // the track played to its natural end
    Failed,       // a load or playback error tore it down
    Disconnected, // the audio host disappeared; the caller may restore playback after reconnect
}
