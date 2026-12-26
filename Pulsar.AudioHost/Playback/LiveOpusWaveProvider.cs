using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;
using Pulsar.Common.Api;
using Serilog;

namespace Pulsar.AudioHost.Playback;

/// <summary>
/// Connects to a Pulsar live WebSocket Opus stream (ws:// or wss://), decodes incoming Opus frames
/// directly into 48 kHz 32-bit IEEE float stereo PCM, and exposes a continuous IWaveProvider with
/// jitter buffering, de-click fade-in on resume/trim, and automatic drift trimming.
/// </summary>
internal sealed class LiveOpusWaveProvider : IWaveProvider, IDisposable
{
    private const int SampleRate = LiveStreamProtocol.DefaultSampleRate;
    private const int Channels = LiveStreamProtocol.DefaultChannels;
    private const int FrameSamplesPerChannel = LiveStreamProtocol.FrameSamplesPerChannel; // 960
    private const int BytesPerSampleFrame = Channels * sizeof(float);                     // 8 bytes (stereo float32)
    private const int BytesPerSecond = SampleRate * BytesPerSampleFrame;                  // 384,000
    private const int FadeInFrames = 240;                                                 // 5ms smooth de-click ramp

    // Pre-buffer ~160ms before unmuting output to absorb network jitter; trim if backlog exceeds 700ms.
    private const int PrebufferBytes = BytesPerSecond * 160 / 1000;
    private const int MaxBufferedBytes = BytesPerSecond * 700 / 1000;
    private const int TargetAfterTrimBytes = BytesPerSecond * 240 / 1000;

    private readonly string streamUrl;
    private readonly Func<LiveProxyConfig> proxyProvider;
    private readonly Action<LiveLyricSnapshot?>? onLyricMetadata;
    private readonly BufferedWaveProvider jitterBuffer;
    private readonly CancellationTokenSource cts = new();
    private readonly Task receiveTask;
    private readonly object bufferLock = new();
    private readonly object reconnectLock = new();
    private readonly byte[] discardScratch = new byte[8192];
    private CancellationTokenSource? attemptCts;

    private volatile bool prebuffered;
    private int fadeInRemaining;
    private bool disposed;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

    public LiveOpusWaveProvider(
        string streamUrl,
        Func<LiveProxyConfig>? proxyProvider = null,
        Action<LiveLyricSnapshot?>? onLyricMetadata = null)
    {
        this.streamUrl = streamUrl;
        this.proxyProvider = proxyProvider ?? (() => new LiveProxyConfig());
        this.onLyricMetadata = onLyricMetadata;
        jitterBuffer = new BufferedWaveProvider(WaveFormat)
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
        receiveTask = Task.Run(() => ReceiveLoopAsync(cts.Token));
    }

    public void TriggerReconnect()
    {
        lock (reconnectLock)
        {
            try { attemptCts?.Cancel(); } catch { /* ignore */ }
        }
    }

    public int Read(Span<byte> buffer)
    {
        lock (bufferLock)
        {
            if (!prebuffered)
            {
                if (jitterBuffer.BufferedBytes < PrebufferBytes)
                {
                    buffer.Clear();
                    return buffer.Length;
                }

                prebuffered = true;
                fadeInRemaining = FadeInFrames;
            }

            if (jitterBuffer.BufferedBytes == 0)
            {
                prebuffered = false;
                buffer.Clear();
                return buffer.Length;
            }

            // If network burst pushed latency too high, skip ahead cleanly to stay close to live.
            if (jitterBuffer.BufferedBytes > MaxBufferedBytes)
            {
                var toDrop = jitterBuffer.BufferedBytes - TargetAfterTrimBytes;
                toDrop -= toDrop % BytesPerSampleFrame;
                if (toDrop > 0)
                {
                    var remaining = toDrop;
                    while (remaining > 0)
                    {
                        var chunk = Math.Min(remaining, discardScratch.Length);
                        var skipped = jitterBuffer.Read(discardScratch.AsSpan(0, chunk));
                        if (skipped <= 0) break;
                        remaining -= skipped;
                    }
                    fadeInRemaining = FadeInFrames;
                }
            }

            var read = jitterBuffer.Read(buffer);
            if (fadeInRemaining > 0 && read >= BytesPerSampleFrame)
            {
                var floats = MemoryMarshal.Cast<byte, float>(buffer[..read]);
                var frames = floats.Length / Channels;
                for (var f = 0; f < frames && fadeInRemaining > 0; f++)
                {
                    var gain = 1f - ((float)fadeInRemaining / FadeInFrames);
                    var baseIdx = f * Channels;
                    for (var ch = 0; ch < Channels; ch++)
                        floats[baseIdx + ch] *= gain;
                    fadeInRemaining--;
                }
            }

            return read;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
        var pcmFloats = new float[FrameSamplesPerChannel * Channels * 3]; // up to 60ms frame safety margin
        var batchPcmScratch = new byte[FrameSamplesPerChannel * BytesPerSampleFrame * 8];
        var frameRanges = new Range[32];
        var recvBuffer = new byte[64 * 1024];
        using var messageStream = new MemoryStream();
        var backoffMs = 1000;

        while (!ct.IsCancellationRequested)
        {
            var proxy = proxyProvider();
            using var localAttempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (reconnectLock)
            {
                attemptCts = localAttempt;
            }
            var attemptToken = localAttempt.Token;

            ClientWebSocket? ws = null;
            try
            {
                var (connectedWs, usedDirectFallback) = await LiveProxyHelper.ConnectWebSocketAsync(
                    new Uri(streamUrl), proxy, TimeSpan.FromSeconds(10), attemptToken);
                ws = connectedWs;
                Log.Information("Connected listener WebSocket to {url} via proxy={proxy}",
                                LiveStreamProtocol.SanitizeUrlForLog(streamUrl),
                                usedDirectFallback ? "Direct(fallback)" : LiveProxyHelper.DescribeForLog(proxy));
                backoffMs = 1000;

                while (ws.State == WebSocketState.Open && !attemptToken.IsCancellationRequested)
                {
                    messageStream.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(recvBuffer, attemptToken);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (result.Count > 0)
                            messageStream.Write(recvBuffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    if (result.MessageType != WebSocketMessageType.Binary || messageStream.Length == 0) continue;

                    if (!messageStream.TryGetBuffer(out var seg)) continue;
                    var span = seg.AsSpan();
                    if (span.Length > 0 && span[0] == LiveStreamProtocol.PacketTypeMetadata)
                    {
                        if (LiveStreamProtocol.TryDecodeLyricMetadata(span, out var meta))
                            onLyricMetadata?.Invoke(meta);
                        continue;
                    }
                    if (!LiveStreamProtocol.TryDecodeAudioBatch(span, out _, out _, out _, frameRanges, out var frameCount))
                        continue;

                    var batchBytesWritten = 0;
                    for (var i = 0; i < frameCount; i++)
                    {
                        try
                        {
                            var frameSpan = span[frameRanges[i]];
                            var samplesPerCh = decoder.Decode(frameSpan, pcmFloats.AsSpan(), FrameSamplesPerChannel, false);
                            if (samplesPerCh <= 0) continue;
                            var byteLen = samplesPerCh * BytesPerSampleFrame;
                            if (batchBytesWritten + byteLen > batchPcmScratch.Length)
                            {
                                Array.Resize(ref batchPcmScratch, Math.Max(batchPcmScratch.Length * 2, batchBytesWritten + byteLen));
                            }
                            var pcmBytes = MemoryMarshal.AsBytes(pcmFloats.AsSpan(0, samplesPerCh * Channels));
                            pcmBytes.CopyTo(batchPcmScratch.AsSpan(batchBytesWritten, byteLen));
                            batchBytesWritten += byteLen;
                        }
                        catch (Exception decodeEx)
                        {
                            Log.Verbose("Opus frame decode skipped: {msg}", decodeEx.Message);
                        }
                    }

                    if (batchBytesWritten > 0)
                    {
                        lock (bufferLock)
                        {
                            jitterBuffer.AddSamples(batchPcmScratch, 0, batchBytesWritten);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (attemptToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Log.Information("Listener WebSocket proxy updated; reconnecting immediately");
                backoffMs = 1000;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "LiveOpus listener WebSocket error for {url} (proxy={proxy}); reconnecting in {ms}ms",
                            LiveStreamProtocol.SanitizeUrlForLog(streamUrl), LiveProxyHelper.DescribeForLog(proxy), backoffMs);
                lock (bufferLock)
                {
                    jitterBuffer.ClearBuffer();
                    prebuffered = false;
                }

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
                lock (reconnectLock)
                {
                    if (ReferenceEquals(attemptCts, localAttempt))
                        attemptCts = null;
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cts.Cancel();
        try
        {
            receiveTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // best effort
        }

        cts.Dispose();
    }
}
