using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Pulsar.Common.Api;

public static class LiveStreamProtocol
{
    public const byte PacketTypeAudioBatch = 0x01;
    public const byte PacketTypeHeartbeat = 0x02;
    public const byte PacketTypeMetadata = 0x03;

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public const int DefaultSampleRate = 48000;
    public const int DefaultChannels = 2;
    public const int FrameDurationMs = 20;
    public const int FrameSamplesPerChannel = DefaultSampleRate * FrameDurationMs / 1000; // 960
    public const int HeaderSize = 10;

    public static bool IsLiveStreamUrl(string? path) =>
        !string.IsNullOrEmpty(path) &&
        (path.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith("wss://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Normalizes a user-supplied relay base URL (e.g. "your-worker.workers.dev",
    /// "https://...", or "wss://...") into a clean ws:// or wss:// base URI without trailing slash.
    /// </summary>
    public static string NormalizeBaseUrl(string raw)
    {
        var trimmed = raw.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;

        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "wss://" + trimmed["https://".Length..];
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "ws://" + trimmed["http://".Length..];
        if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        return "wss://" + trimmed;
    }

    public static string BuildPublishUrl(string baseUrl, string roomId, string? roomKey = null, string? relayToken = null)
    {
        var norm = NormalizeBaseUrl(baseUrl);
        var url = $"{norm}/pub/{Uri.EscapeDataString(roomId)}";
        var query = new List<string>(2);
        if (!string.IsNullOrEmpty(roomKey)) query.Add($"key={Uri.EscapeDataString(roomKey)}");
        if (!string.IsNullOrEmpty(relayToken)) query.Add($"token={Uri.EscapeDataString(relayToken)}");
        return query.Count > 0 ? $"{url}?{string.Join("&", query)}" : url;
    }

    public static string BuildSubscribeUrl(string baseUrl, string roomId)
    {
        var norm = NormalizeBaseUrl(baseUrl);
        return $"{norm}/sub/{Uri.EscapeDataString(roomId)}";
    }

    public static byte[] EncodeAudioBatch(
        uint sequence, int sampleRate, byte channels, IReadOnlyList<byte[]> frames)
    {
        var totalPayload = HeaderSize;
        for (var i = 0; i < frames.Count; i++) totalPayload += 2 + frames[i].Length;

        var buf = new byte[totalPayload];
        buf[0] = PacketTypeAudioBatch;
        buf[1] = 0; // flags
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(2, 4), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), (ushort)(sampleRate / 100));
        buf[8] = channels;
        buf[9] = (byte)frames.Count;

        var offset = HeaderSize;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)frame.Length);
            offset += 2;
            Buffer.BlockCopy(frame, 0, buf, offset, frame.Length);
            offset += frame.Length;
        }

        return buf;
    }

    public static string SanitizeUrlForLog(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        var cut = url.IndexOfAny(['?', '#']);
        var clean = cut >= 0 ? url[..cut] + "?..." : url;
        var schemeEnd = clean.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var authStart = schemeEnd + 3;
            var slash = clean.IndexOf('/', authStart);
            var at = clean.IndexOf('@', authStart);
            if (at >= 0 && (slash < 0 || at < slash))
                clean = string.Concat(clean.AsSpan(0, authStart), "***@", clean.AsSpan(at + 1));
        }
        return clean;
    }

    public static bool TryDecodeAudioBatch(
        ReadOnlySpan<byte> data,
        out uint sequence,
        out int sampleRate,
        out byte channels,
        Span<Range> frameRanges,
        out int frameCount)
    {
        sequence = 0;
        sampleRate = DefaultSampleRate;
        channels = DefaultChannels;
        frameCount = 0;

        if (data.Length < HeaderSize || data[0] != PacketTypeAudioBatch) return false;

        sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(2, 4));
        sampleRate = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)) * 100;
        channels = data[8];
        int count = data[9];
        if (sampleRate <= 0 || channels == 0 || count == 0 || count > frameRanges.Length) return false;

        var offset = HeaderSize;
        for (var i = 0; i < count; i++)
        {
            if (offset + 2 > data.Length) return false;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;
            if (offset + len > data.Length) return false;
            frameRanges[i] = new Range(offset, offset + len);
            offset += len;
        }

        frameCount = count;
        return true;
    }

    public static bool TryDecodeAudioBatch(
        ReadOnlySpan<byte> data,
        out uint sequence,
        out int sampleRate,
        out byte channels,
        out List<byte[]> frames)
    {
        sequence = 0;
        sampleRate = DefaultSampleRate;
        channels = DefaultChannels;
        frames = [];

        if (data.Length < HeaderSize || data[0] != PacketTypeAudioBatch) return false;

        sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(2, 4));
        sampleRate = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)) * 100;
        channels = data[8];
        int count = data[9];
        if (sampleRate <= 0 || channels == 0 || count == 0) return false;

        var offset = HeaderSize;
        frames = new List<byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            if (offset + 2 > data.Length) return false;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;
            if (offset + len > data.Length) return false;
            frames.Add(data.Slice(offset, len).ToArray());
            offset += len;
        }

        return true;
    }

    public static byte[] EncodeHeartbeat() => [PacketTypeHeartbeat];

    public static byte[] EncodeMetadata(string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        var buf = new byte[1 + utf8.Length];
        buf[0] = PacketTypeMetadata;
        Buffer.BlockCopy(utf8, 0, buf, 1, utf8.Length);
        return buf;
    }

    public static bool TryDecodeMetadata(ReadOnlySpan<byte> data, out string json)
    {
        json = string.Empty;
        if (data.Length <= 1 || data[0] != PacketTypeMetadata) return false;
        json = Encoding.UTF8.GetString(data[1..]);
        return true;
    }

    public static byte[] EncodeLyricMetadata(LiveLyricSnapshot snapshot) =>
        EncodeMetadata(JsonSerializer.Serialize(snapshot, MetadataJsonOptions));

    public static bool TryDecodeLyricMetadata(ReadOnlySpan<byte> data, out LiveLyricSnapshot? snapshot)
    {
        snapshot = null;
        if (!TryDecodeMetadata(data, out var json)) return false;
        try
        {
            snapshot = JsonSerializer.Deserialize<LiveLyricSnapshot>(json, MetadataJsonOptions);
            return snapshot is not null;
        }
        catch
        {
            return false;
        }
    }
}
