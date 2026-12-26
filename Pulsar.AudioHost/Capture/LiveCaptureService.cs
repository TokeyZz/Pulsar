using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using Concentus;
using Concentus.Enums;
using Pulsar.Common.Api;
using Serilog;

namespace Pulsar.AudioHost.Capture;

/// <summary>
/// Captures audio from a target Windows process (or system loopback), encodes it into 20ms Opus frames,
/// batches them into LiveStreamProtocol binary packets, and pushes them to either a remote WebSocket relay
/// (e.g. Cloudflare Workers Durable Object) or an embedded DirectRelayServer.
/// </summary>
internal sealed class LiveCaptureService : IAsyncDisposable
{
    private const int SampleRate = LiveStreamProtocol.DefaultSampleRate;
    private const int Channels = LiveStreamProtocol.DefaultChannels;
    private const int FrameSamplesPerChannel = LiveStreamProtocol.FrameSamplesPerChannel; // 960
    private const int FrameShorts = FrameSamplesPerChannel * Channels; // 1920

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HostSmtcReader smtcReader = new();
    private readonly object proxyReconnectLock = new();

    private CancellationTokenSource? sessionCts;
    private CancellationTokenSource? relayAttemptCts;
    private Task? publishTask;
    private ProcessLoopbackCapture? capture;
    private DirectRelayServer? directServer;
    private LiveLyricTracker? lyricTracker;
    private Channel<byte[]>? outboundQueue;
    private volatile string? captureError;
    private volatile LiveProxyConfig liveProxy = new();
    private volatile byte[]? lastMetadataPacket;
    private volatile bool silenceHibernating;
    private long lastAudibleUtcTicks;

    private volatile LiveCaptureStatus status = new(false, "Idle", null, 0, null, 128, 0, 0, 0f);

    private bool IsAudioAudible =>
        (DateTimeOffset.UtcNow.Ticks - Interlocked.Read(ref lastAudibleUtcTicks)) < TimeSpan.FromSeconds(3.5).Ticks;

    public void SetLyricOffset(int offsetMs) => lyricTracker?.SetOffsetMs(offsetMs);

    public void ResetLyricClock(long positionMs) => lyricTracker?.ResetClock(positionMs);

    public void SetLiveProxy(LiveProxyConfig proxy)
    {
        var prev = liveProxy;
        liveProxy = proxy;
        if (prev != proxy)
        {
            Log.Information("Updated LiveCapture publisher proxy to {proxy}", LiveProxyHelper.DescribeForLog(proxy));
            lock (proxyReconnectLock)
            {
                try { relayAttemptCts?.Cancel(); } catch { /* ignore */ }
            }
        }
    }

    public LiveCaptureStatus Status
    {
        get
        {
            var cur = status;
            var smtc = smtcReader.Current;
            var lyric = lyricTracker?.CurrentSnapshot;
            return smtc is null
                       ? cur with { CurrentLyric = lyric }
                       : cur with
                       {
                           SmtcTitle = smtc.Title,
                           SmtcArtist = smtc.Artist,
                           SmtcAlbum = smtc.Album,
                           SmtcIsPlaying = smtc.IsPlaying,
                           CurrentLyric = lyric,
                           SmtcCoverPath = smtc.LocalCoverPath,
                       };
        }
    }

    public async Task StartAsync(LiveCaptureConfig config, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await StopLockedAsync();

            if (config.Proxy is not null)
                liveProxy = config.Proxy;

            var bitrateKbps = Math.Clamp(config.BitrateKbps, 32, 510);
            var framesPerBatch = Math.Clamp(config.FramesPerBatch, 1, 20);
            var enableAutoGain = config.EnableAutoGain;

            var pid = config.TargetProcessId;
            if (pid <= 0 && !string.IsNullOrWhiteSpace(config.TargetProcessName))
            {
                pid = AudioProcessEnumerator.ResolveProcessIdByName(config.TargetProcessName) ?? 0;
            }

            smtcReader.SetTargetProcess(pid > 0 ? config.TargetProcessName : null);

            sessionCts = new CancellationTokenSource();
            var token = sessionCts.Token;

            outboundQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });

            if (config.TransportMode == LiveTransportMode.DirectHost)
            {
                directServer = new DirectRelayServer(config.DirectListenPort, config.RoomId);
            }

            var encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            encoder.Bitrate = bitrateKbps * 1000;
            encoder.Complexity = 10;                                   // Max psychoacoustic precision
            encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;         // Lock pure CELT music mode
            encoder.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_FULLBAND; // Full 20 Hz - 20 kHz
            encoder.UseVBR = true;                                     // True unconstrained VBR
            encoder.UseConstrainedVBR = false;

            var pcmAccum = new float[FrameShorts];
            var pcmCount = 0;
            const int maxOpusFrameBytes = 4000;
            var batchScratch = new byte[LiveStreamProtocol.HeaderSize + (framesPerBatch * (2 + maxOpusFrameBytes))];
            var batchFrameCount = 0;
            var batchWritePos = LiveStreamProtocol.HeaderSize;
            uint seq = 0;
            var peakHold = 0f;

            // Optional gentle Auto Gain Control (AGC) + transparent C1-continuous soft-knee limiter.
            // When enableAutoGain is false (Pure Pass-Through), agcGain stays 1.0f to preserve full studio dynamics.
            const float targetRms = 0.16f;        // ~ -16 dBFS (matches ReplayGain -18 LUFS)
            const float noiseGateRms = 0.0008f;   // ignore digital silence / low-level dither
            const float maxGain = 24.0f;          // up to +27.6 dB boost when player volume is very low
            const int silenceHangoverFrames = 1500; // 30.0s continuous silence -> pause upload & let CF DO hibernate
            var agcGain = 1.0f;
            var silentFrames = 0;
            var idleMetricCounter = 0;
            silenceHibernating = false;

            static float SoftLimitC1(float x)
            {
                const float knee = 0.92f;
                const float headroom = 0.075f; // asymptotes cleanly at 0.995 with exact C1 slope=1 at knee
                var abs = MathF.Abs(x);
                if (abs <= knee) return x;
                var limited = knee + (headroom * MathF.Tanh((abs - knee) / headroom));
                return MathF.CopySign(limited, x);
            }

            void OnPcm(ReadOnlySpan<float> samples)
            {
                var offset = 0;
                while (offset < samples.Length)
                {
                    var take = Math.Min(FrameShorts - pcmCount, samples.Length - offset);
                    samples.Slice(offset, take).CopyTo(pcmAccum.AsSpan(pcmCount, take));
                    pcmCount += take;
                    offset += take;

                    if (pcmCount < FrameShorts) continue;

                    // Compute input RMS & peak (20ms float frame).
                    double sumSq = 0;
                    float rawPeak = 0f;
                    for (var i = 0; i < FrameShorts; i++)
                    {
                        var norm = pcmAccum[i];
                        var abs = MathF.Abs(norm);
                        if (abs > rawPeak) rawPeak = abs;
                        sumSq += norm * norm;
                    }

                    var rms = MathF.Sqrt((float)(sumSq / FrameShorts));
                    if (rms > noiseGateRms)
                    {
                        silentFrames = 0;
                        idleMetricCounter = 0;
                        if (silenceHibernating)
                        {
                            silenceHibernating = false;
                            batchFrameCount = 0;
                            batchWritePos = LiveStreamProtocol.HeaderSize;
                            if (status.State == "Hibernating")
                                status = status with { State = "Streaming" };
                        }

                        Interlocked.Exchange(ref lastAudibleUtcTicks, DateTimeOffset.UtcNow.Ticks);
                        if (enableAutoGain)
                        {
                            var desiredGain = Math.Clamp(targetRms / rms, 1.0f, maxGain);
                            if (rawPeak > 0.0001f)
                                desiredGain = Math.Min(desiredGain, 0.90f / rawPeak);
                            desiredGain = Math.Clamp(desiredGain, 1.0f, maxGain);

                            // Smooth, non-pumping gain envelope
                            var alpha = desiredGain < agcGain ? 0.16f : 0.015f;
                            agcGain += (desiredGain - agcGain) * alpha;
                        }
                        else
                        {
                            agcGain = 1.0f;
                        }
                    }
                    else
                    {
                        silentFrames++;
                        if (silentFrames >= silenceHangoverFrames)
                        {
                            if (!silenceHibernating)
                            {
                                silenceHibernating = true;
                                batchFrameCount = 0;
                                batchWritePos = LiveStreamProtocol.HeaderSize;
                                peakHold = 0f;
                                if (status.State == "Streaming")
                                    status = status with { State = "Hibernating", PeakLevel = 0f };
                                else
                                    UpdateMetrics(0f, agcGain);
                            }
                            else if (++idleMetricCounter >= framesPerBatch)
                            {
                                idleMetricCounter = 0;
                                var subs = directServer?.SubscriberCount ?? 0;
                                var curSt = status;
                                if (curSt.PeakLevel != 0f || curSt.DirectSubscribers != subs)
                                    UpdateMetrics(0f, agcGain);
                            }

                            pcmCount = 0;
                            continue;
                        }
                    }

                    // Apply optional gain + transparent C1 soft-knee limiter in pure 32-bit float before Opus encoding.
                    // Fast path: when unity gain (Pure Pass-Through) and peak is below the 0.92f soft-knee threshold,
                    // SoftLimitC1 is an exact identity transform — skip the entire second 1920-sample pass!
                    float outPeak;
                    if (agcGain == 1.0f && rawPeak <= 0.92f)
                    {
                        outPeak = rawPeak;
                    }
                    else
                    {
                        outPeak = 0f;
                        for (var i = 0; i < FrameShorts; i++)
                        {
                            var scaled = SoftLimitC1(pcmAccum[i] * agcGain);
                            var abs = MathF.Abs(scaled);
                            if (abs > outPeak) outPeak = abs;
                            pcmAccum[i] = scaled;
                        }
                    }

                    peakHold = Math.Max(outPeak, peakHold * 0.85f);

                    var encodedLen = encoder.Encode(pcmAccum.AsSpan(0, FrameShorts), FrameSamplesPerChannel,
                                                    batchScratch.AsSpan(batchWritePos + 2, maxOpusFrameBytes), maxOpusFrameBytes);
                    if (encodedLen > 0)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(batchScratch.AsSpan(batchWritePos, 2), (ushort)encodedLen);
                        batchWritePos += 2 + encodedLen;
                        batchFrameCount++;
                    }

                    pcmCount = 0;

                    if (batchFrameCount >= framesPerBatch)
                    {
                        batchScratch[0] = LiveStreamProtocol.PacketTypeAudioBatch;
                        batchScratch[1] = 0;
                        BinaryPrimitives.WriteUInt32LittleEndian(batchScratch.AsSpan(2, 4), ++seq);
                        BinaryPrimitives.WriteUInt16LittleEndian(batchScratch.AsSpan(6, 2), (ushort)(SampleRate / 100));
                        batchScratch[8] = Channels;
                        batchScratch[9] = (byte)batchFrameCount;

                        var packet = new byte[batchWritePos];
                        Buffer.BlockCopy(batchScratch, 0, packet, 0, batchWritePos);
                        batchFrameCount = 0;
                        batchWritePos = LiveStreamProtocol.HeaderSize;
                        outboundQueue.Writer.TryWrite(packet);
                        UpdateMetrics(peakHold, agcGain);
                    }
                }
            }

            void OnCaptureError(Exception ex)
            {
                Log.Error(ex, "LiveCapture audio capture error");
                captureError = ex.Message;
                status = status with { State = "Error", Error = ex.Message };
            }

            captureError = null;
            status = new LiveCaptureStatus(
                true,
                config.TransportMode == LiveTransportMode.DirectHost ? "Streaming" : "Connecting",
                null,
                pid,
                config.TargetProcessName,
                bitrateKbps,
                0,
                0,
                0f);

            capture = new ProcessLoopbackCapture(pid, OnPcm, OnCaptureError);
            capture.Start();

            if (config.EnableLyrics)
            {
                var queue = outboundQueue;
                lyricTracker = new LiveLyricTracker(
                    smtcReader,
                    () => IsAudioAudible,
                    () => liveProxy,
                    snap =>
                    {
                        var pkt = LiveStreamProtocol.EncodeLyricMetadata(snap);
                        lastMetadataPacket = pkt;
                        queue.Writer.TryWrite(pkt);
                    },
                    config.LyricOffsetMs);
            }

            publishTask = config.TransportMode == LiveTransportMode.DirectHost
                              ? RunDirectPublishLoopAsync(directServer!, outboundQueue.Reader, token)
                              : RunRelayPublishLoopAsync(config.PublishUrl, outboundQueue.Reader, token);

            Log.Information("LiveCapture started (mode={mode}, pid={pid}, name={name}, bitrate={bitrate}kbps)",
                            config.TransportMode, pid, config.TargetProcessName ?? "(system)", bitrateKbps);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await StopLockedAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    private void UpdateMetrics(float peak, float gain)
    {
        var cur = status;
        var subs = directServer?.SubscriberCount ?? 0;
        status = cur with { PeakLevel = peak, DirectSubscribers = subs, AppliedGain = gain };
    }

    private async Task RunDirectPublishLoopAsync(
        DirectRelayServer server, ChannelReader<byte[]> reader, CancellationToken ct)
    {
        long sent = 0;
        try
        {
            await foreach (var packet in reader.ReadAllAsync(ct))
            {
                await server.BroadcastAsync(packet, ct);
                sent++;
                status = status with
                {
                    State = silenceHibernating ? "Hibernating" : "Streaming",
                    Error = null,
                    PacketsSent = sent,
                    DirectSubscribers = server.SubscriberCount,
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Direct publish loop failed");
            status = status with { State = "Error", Error = ex.Message };
        }
    }

    private async Task RunRelayPublishLoopAsync(
        string publishUrl, ChannelReader<byte[]> reader, CancellationToken ct)
    {
        long sent = 0;
        var backoffMs = 1000;

        while (!ct.IsCancellationRequested)
        {
            var proxy = liveProxy;
            using var localAttempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (proxyReconnectLock)
            {
                relayAttemptCts = localAttempt;
            }
            var attemptToken = localAttempt.Token;

            ClientWebSocket? ws = null;
            try
            {
                status = status with { State = sent == 0 ? "Connecting" : "Reconnecting" };
                var (connectedWs, usedDirectFallback) = await LiveProxyHelper.ConnectWebSocketAsync(
                    new Uri(publishUrl), proxy, TimeSpan.FromSeconds(10), attemptToken);
                ws = connectedWs;

                Log.Information("Connected publisher WebSocket to {url} via proxy={proxy}",
                                SanitizeUrlForLog(publishUrl),
                                usedDirectFallback ? "Direct(fallback)" : LiveProxyHelper.DescribeForLog(proxy));
                backoffMs = 1000;
                status = captureError is { } capErr
                             ? status with { State = "Error", Error = capErr }
                             : status with { State = silenceHibernating ? "Hibernating" : "Streaming", Error = null };

                // Drain stale packets buffered while disconnected.
                while (reader.TryRead(out _)) { }

                if (lastMetadataPacket is { } meta && ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(meta, WebSocketMessageType.Binary, true, attemptToken);
                }

                // Background receive task to detect clean server close promptly.
                using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                var recvTask = ReceiveCloseLoopAsync(ws, loopCts.Token);

                try
                {
                    await foreach (var packet in reader.ReadAllAsync(loopCts.Token))
                    {
                        if (ws.State != WebSocketState.Open) break;
                        await ws.SendAsync(packet, WebSocketMessageType.Binary, true, loopCts.Token);
                        sent++;
                        status = status with { PacketsSent = sent };
                    }
                }
                finally
                {
                    loopCts.Cancel();
                    try { await recvTask; } catch { /* ignore */ }
                }

                if (ws.State == WebSocketState.Open && ct.IsCancellationRequested)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopped", closeCts.Token);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (attemptToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Log.Information("Publisher WebSocket proxy updated; reconnecting immediately");
                backoffMs = 1000;
            }
            catch (Exception ex)
            {
                if (IsRoomConflictError(ex))
                {
                    Log.Warning("Relay room conflict (409) for {url}: {msg}", SanitizeUrlForLog(publishUrl), ex.Message);
                    status = status with { State = "Conflict", Error = ex.Message };
                    return;
                }

                Log.Warning(ex, "Relay publisher WebSocket error (proxy={proxy}); retrying in {ms}ms",
                            LiveProxyHelper.DescribeForLog(proxy), backoffMs);
                status = status with { State = "Reconnecting", Error = ex.Message };
                try
                {
                    await Task.Delay(backoffMs, attemptToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    backoffMs = 1000;
                    continue;
                }

                backoffMs = Math.Min(backoffMs * 2, 10000);
            }
            finally
            {
                ws?.Dispose();
                lock (proxyReconnectLock)
                {
                    if (ReferenceEquals(relayAttemptCts, localAttempt))
                        relayAttemptCts = null;
                }
            }
        }
    }

    private static async Task ReceiveCloseLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[128];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(buf, ct);
                if (res.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch
        {
            // socket closed or cancelled
        }
    }

    private static bool IsRoomConflictError(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException hre && hre.StatusCode == HttpStatusCode.Conflict)
                return true;
            if (cur is WebSocketException &&
                (cur.Message.Contains("409", StringComparison.Ordinal) ||
                 cur.Message.Contains("Conflict", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    private static string SanitizeUrlForLog(string url) => LiveStreamProtocol.SanitizeUrlForLog(url);

    private async Task StopLockedAsync()
    {
        if (sessionCts is not null)
        {
            sessionCts.Cancel();
        }

        outboundQueue?.Writer.TryComplete();

        capture?.Dispose();
        capture = null;

        if (lyricTracker is not null)
        {
            await lyricTracker.DisposeAsync();
            lyricTracker = null;
        }
        lastMetadataPacket = null;
        silenceHibernating = false;

        if (publishTask is not null)
        {
            try
            {
                await publishTask.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // best effort
            }

            publishTask = null;
        }

        if (directServer is not null)
        {
            await directServer.DisposeAsync();
            directServer = null;
        }

        sessionCts?.Dispose();
        sessionCts = null;
        outboundQueue = null;

        status = new LiveCaptureStatus(false, "Idle", null, 0, null, 128, 0, 0, 0f);
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            await StopLockedAsync();
            await smtcReader.DisposeAsync();
        }
        finally
        {
            gate.Release();
            gate.Dispose();
        }
    }
}
