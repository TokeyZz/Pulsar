using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pulsar.Common.Api;
using Pulsar.Listening;

namespace Pulsar.Broadcast.LiveCapture;

public enum LiveTargetMode
{
    AutoMusicPlayer,
    SpecificProcess,
    SystemLoopback,
}

public sealed record LiveCaptureSettings(
    LiveTargetMode TargetMode,
    string? TargetProcessName,
    LiveTransportMode TransportMode,
    string RelayBaseUrl,
    string? RelayToken,
    string RoomId,
    string RoomKey,
    string DirectPublicUrl,
    int DirectListenPort,
    int BitrateKbps,
    LiveProxyConfig? Proxy = null,
    bool EnableLyrics = true,
    int LyricOffsetMs = 0,
    string? RoomSalt = null,
    bool EnableAutoGain = false);

/// <summary>
/// IMusicSource backed by out-of-process WASAPI Process Loopback capture + Opus WebSocket streaming
/// + Windows SMTC metadata tracking (for QQ Music, NetEase Cloud Music, and arbitrary desktop apps).
///
/// Crucially, track changes from SMTC keep the same SourceCursor instance so BroadcastManager updates
/// TrackMeta.DisplayName via RefreshProjection without restarting SyncPrep or interrupting listener streams.
/// </summary>
public sealed class LiveCaptureSource : IMusicSource
{
    private readonly IRemoteEngine audioHost;
    private readonly string placeholderPath;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource cts = new();
    private readonly Task statusPollTask;

    private const int MaxConflictRetries = 5;

    private LiveCaptureSettings settings;
    private bool broadcastActive;
    private string? activeSubscribeUrl;
    private string? activeProcessName;
    private int activeProcessId;
    private int conflictNonce;
    private bool conflictExhausted;
    private SourceCursor? liveCursor;
    private SmtcTrackInfo? lastHostSmtc;

    private volatile SourceFrame? frame;
    private volatile LiveCaptureStatus hostStatus = new(false, "Idle", null, 0, null, 128, 0, 0, 0f);
    private volatile IReadOnlyList<AudioProcessInfo> processes = [];
    private volatile string? lastError;

    public SourceFrame? Frame => frame;
    public LiveCaptureStatus HostStatus => hostStatus;
    public IReadOnlyList<AudioProcessInfo> Processes => processes;
    public SmtcTrackInfo? CurrentSmtcTrack => lastHostSmtc;
    public string? ActiveSubscribeUrl => activeSubscribeUrl;
    public string? LastError => lastError;
    public LiveCaptureSettings Settings => settings;

    public event Action? OnChanged;

    public LiveCaptureSource(IRemoteEngine audioHost, string configDirectory, LiveCaptureSettings initialSettings)
    {
        this.audioHost = audioHost;
        placeholderPath = PlaceholderAudioFile.EnsureCreated(configDirectory);
        settings = initialSettings;
        statusPollTask = Task.Run(() => PollLoopAsync(cts.Token));
    }

    public async Task SetLyricOffsetAsync(int offsetMs)
    {
        settings = settings with { LyricOffsetMs = offsetMs };
        try
        {
            await audioHost.SetLiveLyricOffsetAsync(offsetMs, cts.Token);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug("SetLiveLyricOffsetAsync failed: {msg}", ex.Message);
        }
    }

    public async Task ResetLyricClockAsync(long positionMs = 0)
    {
        try
        {
            await audioHost.ResetLiveLyricClockAsync(positionMs, cts.Token);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug("ResetLiveLyricClockAsync failed: {msg}", ex.Message);
        }
    }

    public async Task RefreshProcessesAsync(CancellationToken ct = default)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
            processes = await audioHost.ListAudioProcessesAsync(linked.Token);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug("Failed to list audio processes: {msg}", ex.Message);
        }
    }

    public async Task UpdateSettingsAsync(LiveCaptureSettings next)
    {
        await gate.WaitAsync(cts.Token);
        try
        {
            settings = next;
            if (broadcastActive)
            {
                await StartCaptureLockedAsync(newCursor: true);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task SetBroadcastActiveAsync(bool active)
    {
        await gate.WaitAsync(cts.Token);
        try
        {
            if (broadcastActive == active) return;
            broadcastActive = active;
            if (active)
                await StartCaptureLockedAsync(newCursor: true);
            else
                await StopCaptureLockedAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task OnEngineReconnectedAsync()
    {
        await RefreshProcessesAsync();
        await gate.WaitAsync(cts.Token);
        try
        {
            if (broadcastActive)
                await StartCaptureLockedAsync(newCursor: false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task StartCaptureLockedAsync(bool newCursor)
    {
        lastError = null;
        conflictExhausted = false;

        var charIdentity = await Plugin.ResolveLocalCharacterIdentityAsync(cts.Token);
        var (roomId, roomKey) = !string.IsNullOrWhiteSpace(settings.RoomSalt)
                                    ? Configuration.DeriveAutoRoomCredentials(settings.RoomSalt, charIdentity, conflictNonce)
                                    : (string.IsNullOrWhiteSpace(settings.RoomId) ? "default" : settings.RoomId.Trim(),
                                       settings.RoomKey);

        string publishUrl;
        string subscribeUrl;

        if (settings.TransportMode == LiveTransportMode.Relay)
        {
            if (string.IsNullOrWhiteSpace(settings.RelayBaseUrl))
            {
                lastError = L.T(
                    "Please enter a relay server URL (e.g. wss://your-worker.workers.dev).",
                    "请先填写中继服务地址（如 wss://your-worker.workers.dev）");
                frame = null;
                OnChanged?.Invoke();
                return;
            }

            publishUrl = LiveStreamProtocol.BuildPublishUrl(settings.RelayBaseUrl, roomId, roomKey, settings.RelayToken);
            subscribeUrl = LiveStreamProtocol.BuildSubscribeUrl(settings.RelayBaseUrl, roomId);
        }
        else
        {
            var publicBase = string.IsNullOrWhiteSpace(settings.DirectPublicUrl)
                                 ? $"ws://127.0.0.1:{settings.DirectListenPort}"
                                 : settings.DirectPublicUrl;
            publishUrl = "";
            subscribeUrl = LiveStreamProtocol.BuildSubscribeUrl(publicBase, roomId);
        }

        // Refresh process list so PID resolution is accurate.
        try
        {
            processes = await audioHost.ListAudioProcessesAsync(cts.Token);
        }
        catch
        {
            // use last known list
        }

        var (pid, procName) = ResolveTargetProcess();
        if (settings.TargetMode != LiveTargetMode.SystemLoopback && pid <= 0)
        {
            lastError = settings.TargetMode == LiveTargetMode.AutoMusicPlayer
                            ? L.T(
                                "No running QQ Music / NetEase Cloud Music process detected. Please open your player first.",
                                "未检测到正在运行的 QQ 音乐 / 网易云音乐，请先打开播放器")
                            : L.T(
                                $"Target process not found: {settings.TargetProcessName}",
                                $"未检测到目标进程：{settings.TargetProcessName}");
            // Keep polling in PollLoopAsync so capture auto-starts the moment the user opens QQ/NetEase!
            activeProcessId = 0;
            activeProcessName = procName;
            activeSubscribeUrl = null;
            frame = null;
            OnChanged?.Invoke();
            return;
        }

        var rpcConfig = new LiveCaptureConfig(
            pid,
            procName,
            settings.TransportMode,
            publishUrl,
            settings.DirectListenPort,
            roomId,
            settings.BitrateKbps,
            FramesPerBatch: 5,
            Proxy: settings.Proxy,
            EnableLyrics: settings.EnableLyrics,
            LyricOffsetMs: settings.LyricOffsetMs,
            EnableAutoGain: settings.EnableAutoGain);

        try
        {
            await audioHost.StartLiveCaptureAsync(rpcConfig, cts.Token);
            hostStatus = hostStatus with { State = "Connecting", Error = null };
            activeProcessId = pid;
            activeProcessName = procName;
            activeSubscribeUrl = subscribeUrl;
            if (newCursor || liveCursor is null)
                liveCursor = new SourceCursor();

            PublishFrame();
            OnChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to start live capture on audio host");
            lastError = ex.Message;
            frame = null;
            OnChanged?.Invoke();
        }
    }

    private async Task StopCaptureLockedAsync()
    {
        activeSubscribeUrl = null;
        activeProcessId = 0;
        activeProcessName = null;
        conflictNonce = 0;
        conflictExhausted = false;
        liveCursor = null;
        frame = null;
        lastError = null;
        try
        {
            await audioHost.StopLiveCaptureAsync(cts.Token);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug("StopLiveCaptureAsync failed during stop: {msg}", ex.Message);
        }

        hostStatus = new LiveCaptureStatus(false, "Idle", null, 0, null, settings.BitrateKbps, 0, 0, 0f);
        OnChanged?.Invoke();
    }

    private (int Pid, string? ProcessName) ResolveTargetProcess()
    {
        if (settings.TargetMode == LiveTargetMode.SystemLoopback)
            return (0, "System Loopback");

        var list = processes;

        if (settings.TargetMode == LiveTargetMode.SpecificProcess &&
            !string.IsNullOrWhiteSpace(settings.TargetProcessName))
        {
            var matched = list.FirstOrDefault(p =>
                                                  string.Equals(p.ProcessName, settings.TargetProcessName,
                                                                StringComparison.OrdinalIgnoreCase));
            return matched is not null ? (matched.ProcessId, matched.ProcessName) : (0, settings.TargetProcessName);
        }

        // AutoMusicPlayer:
        var dedicatedPlayers = list.Where(p => p.IsKnownMusicPlayer && !IsBrowser(p.ProcessName)).ToList();

        // 1. Sticky: if the currently captured dedicated player is still actively playing audio, stay on it.
        if (activeProcessId > 0)
        {
            var currentActive = dedicatedPlayers.FirstOrDefault(p => p.ProcessId == activeProcessId && p.HasActiveAudioSession);
            if (currentActive is not null)
                return (currentActive.ProcessId, currentActive.ProcessName);
        }

        // 2. Any actively playing dedicated player (prefer primary players QQMusic / cloudmusic / AppleMusic if multiple play at once).
        var activePrimary = dedicatedPlayers.FirstOrDefault(p => IsPrimaryMusicPlayer(p.ProcessName) && p.HasActiveAudioSession);
        if (activePrimary is not null) return (activePrimary.ProcessId, activePrimary.ProcessName);

        var activeOther = dedicatedPlayers.FirstOrDefault(p => p.HasActiveAudioSession);
        if (activeOther is not null) return (activeOther.ProcessId, activeOther.ProcessName);

        // 3. All dedicated players paused/idle: keep the currently attached player if still running; otherwise pick a running primary/other player.
        if (activeProcessId > 0)
        {
            var currentRunning = dedicatedPlayers.FirstOrDefault(p => p.ProcessId == activeProcessId);
            if (currentRunning is not null)
                return (currentRunning.ProcessId, currentRunning.ProcessName);
        }

        var anyPrimary = dedicatedPlayers.FirstOrDefault(p => IsPrimaryMusicPlayer(p.ProcessName));
        if (anyPrimary is not null) return (anyPrimary.ProcessId, anyPrimary.ProcessName);

        var anyOther = dedicatedPlayers.FirstOrDefault();
        return anyOther is not null ? (anyOther.ProcessId, anyOther.ProcessName) : (0, null);
    }

    private static bool IsPrimaryMusicPlayer(string name) =>
        string.Equals(name, "QQMusic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "cloudmusic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "bodian_pc", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "AppleMusic", StringComparison.OrdinalIgnoreCase);

    private static bool IsBrowser(string name) =>
        string.Equals(name, "msedge", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "chrome", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "firefox", StringComparison.OrdinalIgnoreCase);

    private void PublishFrame()
    {
        if (activeSubscribeUrl is null || liveCursor is null)
        {
            frame = null;
            return;
        }

        var track = lastHostSmtc;
        var title = track?.DisplayName;
        var label = !string.IsNullOrWhiteSpace(title)
                        ? (track!.IsPlaying ? $"[Live] {title}" : $"[Live · Paused] {title}")
                        : $"[Live] {activeProcessName ?? "Live Audio"}";

        var snapshot = new SourceSnapshot(
            placeholderPath,
            NextFilePath: null,
            IsPlaying: true,
            Position: TimeSpan.Zero,
            AsOf: DateTimeOffset.UtcNow,
            Meta: new TrackMeta
            {
                DisplayName = label,
                Album = track?.Album ?? "",
                OriginalFileName = activeProcessName ?? "Live Stream",
                DurationMs = 0,
            },
            LiveStreamUrl: activeSubscribeUrl);

        frame = new SourceFrame(liveCursor, snapshot);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(broadcastActive ? 200 : 500, ct);
                tick++;

                try
                {
                    var st = await audioHost.GetLiveCaptureStatusAsync(ct);
                    hostStatus = st;
                    var nextSmtc = !string.IsNullOrWhiteSpace(st.SmtcTitle) || !string.IsNullOrWhiteSpace(st.SmtcArtist)
                                       ? new SmtcTrackInfo(st.CapturedProcessName ?? "", st.SmtcTitle ?? "",
                                                           st.SmtcArtist ?? "", st.SmtcAlbum ?? "", st.SmtcIsPlaying)
                                       : null;
                    if (!Equals(lastHostSmtc, nextSmtc))
                    {
                        lastHostSmtc = nextSmtc;
                        if (broadcastActive && activeSubscribeUrl is not null && liveCursor is not null)
                        {
                            PublishFrame();
                            OnChanged?.Invoke();
                        }
                    }
                }
                catch
                {
                    // audio host might be reconnecting
                }

                if (broadcastActive)
                {
                    // Auto-avoid 409 room conflict by hopping to the next deterministic hashed fallback room.
                    if (string.Equals(hostStatus.State, "Conflict", StringComparison.Ordinal) && !conflictExhausted)
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            if (broadcastActive && string.Equals(hostStatus.State, "Conflict", StringComparison.Ordinal))
                            {
                                if (conflictNonce < MaxConflictRetries)
                                {
                                    conflictNonce++;
                                    Plugin.Log.Warning(
                                        "LiveCapture relay room conflict (409); switching automatically to fallback slot #{slot}",
                                        conflictNonce);
                                    await StartCaptureLockedAsync(newCursor: true);
                                }
                                else
                                {
                                    conflictExhausted = true;
                                    lastError = L.T(
                                        "Relay room conflict persisted after automatic retries.",
                                        "中继房间持续冲突，多次自动避让后仍失败，请稍后重试。");
                                    OnChanged?.Invoke();
                                }
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }

                    // Continuously watch target process: auto-attach if player opens later, or re-attach if player restarts with a new PID.
                    if (tick % 15 == 0)
                    {
                        await RefreshProcessesAsync(ct);
                        await gate.WaitAsync(ct);
                        try
                        {
                            if (broadcastActive)
                            {
                                if (activeSubscribeUrl is null)
                                {
                                    await StartCaptureLockedAsync(newCursor: true);
                                }
                                else if (settings.TargetMode != LiveTargetMode.SystemLoopback && activeProcessId > 0)
                                {
                                    var (resolvedPid, resolvedName) = ResolveTargetProcess();
                                    if (resolvedPid > 0 && resolvedPid != activeProcessId)
                                    {
                                        Plugin.Log.Information(
                                            "LiveCapture re-attaching to updated target process {name} (PID {old} -> {next})",
                                            resolvedName ?? "(unknown)", activeProcessId, resolvedPid);
                                        await StartCaptureLockedAsync(newCursor: false);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                }
                else if (tick % 10 == 0)
                {
                    await RefreshProcessesAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Plugin.Log.Verbose("LiveCapture poll error: {msg}", ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try { await statusPollTask; } catch { /* ignore */ }
        try
        {
            if (broadcastActive)
                await audioHost.StopLiveCaptureAsync(CancellationToken.None);
        }
        catch
        {
            // ignore on teardown
        }

        gate.Dispose();
        cts.Dispose();
    }
}
