using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Serilog;

namespace Pulsar.AudioHost.Capture;

/// <summary>
/// Captures 48 kHz 32-bit IEEE float stereo PCM audio using NAudio 3's WasapiRecorderBuilder
/// (matching Windows' native float audio mixer with zero 16-bit quantization loss; falls back to
/// 16-bit PCM if a driver rejects float):
/// - When targetProcessId > 0: per-process loopback (ProcessLoopbackMode.IncludeTargetProcessTree)
/// - When targetProcessId == 0: system-wide default render device loopback
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;

    private readonly int targetProcessId;
    private readonly Action<ReadOnlySpan<float>> onPcmSamples;
    private readonly Action<Exception> onError;

    private CancellationTokenSource? cts;
    private Task? workerTask;
    private bool disposed;

    public ProcessLoopbackCapture(
        int targetProcessId,
        Action<ReadOnlySpan<float>> onPcmSamples,
        Action<Exception> onError)
    {
        this.targetProcessId = targetProcessId;
        this.onPcmSamples = onPcmSamples;
        this.onError = onError;
    }

    public void Start()
    {
        if (workerTask is not null) return;
        cts = new CancellationTokenSource();
        var token = cts.Token;
        workerTask = Task.Run(() => RunAsync(token), token);
    }

    private async Task<WasapiRecorder> BuildRecorderAsync(WaveFormat format)
    {
        var builder = new WasapiRecorderBuilder()
                      .WithBufferLength(100)
                      .WithFormat(format)
                      .WithMmcssThreadPriority("Audio");

        if (targetProcessId > 0)
            builder = builder.WithProcessLoopback((uint)targetProcessId, ProcessLoopbackMode.IncludeTargetProcessTree);
        else
            builder = builder.WithLoopbackCapture();

        return await builder.BuildAsync();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        WasapiRecorder? recorder = null;
        try
        {
            var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(TargetSampleRate, TargetChannels);
            try
            {
                recorder = await BuildRecorderAsync(floatFormat);
            }
            catch (Exception floatEx)
            {
                Log.Warning(floatEx, "32-bit float loopback unsupported on this endpoint; falling back to 16-bit PCM");
                var pcm16Format = new WaveFormat(TargetSampleRate, 16, TargetChannels);
                recorder = await BuildRecorderAsync(pcm16Format);
            }

            var actualFormat = recorder.WaveFormat;
            Log.Information(
                "Started NAudio WasapiRecorder ({mode}, pid={pid}, format={enc} {rate}Hz {bits}bit {ch}ch)",
                targetProcessId > 0 ? "ProcessLoopback" : "SystemLoopback",
                targetProcessId,
                actualFormat.Encoding,
                actualFormat.SampleRate,
                actualFormat.BitsPerSample,
                actualFormat.Channels);

            var stopTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastCallbackTicks = Environment.TickCount64;
            long totalCallbacks = 0;
            long nonSilentCallbacks = 0;
            var loggedFirstAudio = false;
            var diagLogged = false;
            var floatScratch = Array.Empty<float>();
            var callbackLock = new object();

            recorder.DataAvailable += (buffer, flags, _, _) =>
            {
                if (ct.IsCancellationRequested || buffer.IsEmpty) return;

                Interlocked.Exchange(ref lastCallbackTicks, Environment.TickCount64);
                var cbCount = Interlocked.Increment(ref totalCallbacks);

                var isSilent = (flags & AudioClientBufferFlags.Silent) != 0;
                lock (callbackLock)
                {
                    if (actualFormat.Encoding == WaveFormatEncoding.IeeeFloat && actualFormat.BitsPerSample == 32)
                    {
                        var floats = MemoryMarshal.Cast<byte, float>(buffer);
                        if (isSilent)
                        {
                            if (floatScratch.Length < floats.Length) floatScratch = new float[floats.Length];
                            Array.Clear(floatScratch, 0, floats.Length);
                            onPcmSamples(floatScratch.AsSpan(0, floats.Length));
                        }
                        else
                        {
                            if (!Volatile.Read(ref diagLogged) || !loggedFirstAudio)
                                CheckNonZero(floats, ref nonSilentCallbacks, ref loggedFirstAudio, cbCount);
                            onPcmSamples(floats);
                        }
                    }
                    else if (actualFormat.Encoding == WaveFormatEncoding.Pcm && actualFormat.BitsPerSample == 16)
                    {
                        var shorts = MemoryMarshal.Cast<byte, short>(buffer);
                        if (floatScratch.Length < shorts.Length) floatScratch = new float[shorts.Length];
                        if (isSilent)
                        {
                            Array.Clear(floatScratch, 0, shorts.Length);
                        }
                        else
                        {
                            const float invShort = 1f / 32768f;
                            for (var i = 0; i < shorts.Length; i++)
                                floatScratch[i] = shorts[i] * invShort;
                        }

                        var span = floatScratch.AsSpan(0, shorts.Length);
                        if (!isSilent && (!Volatile.Read(ref diagLogged) || !loggedFirstAudio))
                            CheckNonZero(span, ref nonSilentCallbacks, ref loggedFirstAudio, cbCount);
                        onPcmSamples(span);
                    }
                }
            };

            recorder.RecordingStopped += (_, e) => stopTcs.TrySetResult(e.Exception);
            recorder.StartRecording();

            // Keep the Opus stream alive with 20ms silence frames whenever the target app is paused/silent.
            var silenceFrame = new float[TargetSampleRate * TargetChannels / 50];
            var startTicks = Environment.TickCount64;

            while (!ct.IsCancellationRequested && !stopTcs.Task.IsCompleted)
            {
                try
                {
                    await Task.Delay(20, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref lastCallbackTicks) >= 40)
                {
                    lock (callbackLock)
                    {
                        onPcmSamples(silenceFrame);
                    }
                }

                if (!diagLogged && now - startTicks >= 3000)
                {
                    Volatile.Write(ref diagLogged, true);
                    Log.Information(
                        "LiveCapture 3s diagnostic (pid={pid}): callbacks={cb}, nonSilent={nonSilent}",
                        targetProcessId,
                        Interlocked.Read(ref totalCallbacks),
                        Interlocked.Read(ref nonSilentCallbacks));
                }
            }

            if (stopTcs.Task.IsCompleted)
            {
                var stopErr = await stopTcs.Task;
                if (stopErr is not null && !ct.IsCancellationRequested)
                {
                    Log.Error(stopErr, "WasapiRecorder stopped with error for PID {pid}", targetProcessId);
                    onError(stopErr);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Live capture failed for PID {pid}", targetProcessId);
            onError(ex);
        }
        finally
        {
            if (recorder is not null)
            {
                try
                {
                    recorder.StopRecording();
                }
                catch
                {
                    // best effort
                }

                try
                {
                    await recorder.DisposeAsync();
                }
                catch
                {
                    // best effort
                }
            }
        }
    }

    private void CheckNonZero(
        ReadOnlySpan<float> samples, ref long nonSilentCallbacks, ref bool loggedFirstAudio, long cbCount)
    {
        float maxAbs = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var abs = MathF.Abs(samples[i]);
            if (abs > maxAbs) maxAbs = abs;
        }

        if (maxAbs > 0.00001f)
        {
            Interlocked.Increment(ref nonSilentCallbacks);
            if (!loggedFirstAudio)
            {
                loggedFirstAudio = true;
                Log.Information("LiveCapture received first audible audio for PID {pid} (callback #{cb}, peak={peak:F4})",
                                targetProcessId, cbCount, maxAbs);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cts?.Cancel();
        try
        {
            workerTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // best effort
        }

        cts?.Dispose();
    }
}
