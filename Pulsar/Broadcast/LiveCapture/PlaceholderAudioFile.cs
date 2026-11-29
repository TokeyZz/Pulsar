using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Pulsar.Broadcast.LiveCapture;

/// <summary>
/// Produces a tiny, deterministic 1-second silent WAV file (8 kHz mono 16-bit PCM = ~16 KB).
/// Used as the static placeholder file sent through Mare/Lightless IPC so unmodified sync plugins
/// relay our opaque PulsarCursor (containing LiveStreamUrl) with near-zero storage/bandwidth cost
/// and global hash deduplication.
/// </summary>
internal static class PlaceholderAudioFile
{
    public static string EnsureCreated(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "pulsar-live-placeholder.wav");
        var bytes = BuildSilentWavBytes();

        if (File.Exists(path) && new FileInfo(path).Length == bytes.Length)
            return path;

        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] BuildSilentWavBytes()
    {
        const int sampleRate = 8000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const int dataSize = sampleRate * channels * (bitsPerSample / 8); // 1 second = 16,000 bytes
        const int headerSize = 44;

        var wav = new byte[headerSize + dataSize];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataSize);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16); // PCM fmt chunk size
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM format
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataSize);
        // Remaining 16,000 bytes are zero (digital silence).
        return wav;
    }
}
