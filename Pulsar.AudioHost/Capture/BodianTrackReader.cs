using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Serilog;

namespace Pulsar.AudioHost.Capture;

internal sealed record BodianTrackSnapshot(
    long SongId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    DateTime StartedAtLocal);

/// <summary>
/// Read-only zero-dependency SQLite reader for Bodian Music PC (bodian_pc.exe).
/// Bodian PC (Flutter + libmpv) does not expose Windows SMTC or track titles in Win32 windows,
/// so we read the latest played track directly from %LOCALAPPDATA%\cn.wenyu.bodian\bodian_pc\database\songDB.db.
/// </summary>
internal sealed class BodianTrackReader
{
    private const int MaxDbFileBytes = 32 * 1024 * 1024;
    private const int MaxBtreePages = 2048;

    private readonly string dbPath;
    private readonly object syncLock = new();

    private DateTime lastWriteUtc;
    private long lastLength = -1;
    private BodianTrackSnapshot? cachedSnapshot;

    public BodianTrackReader(string? customDbPath = null)
    {
        dbPath = customDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "cn.wenyu.bodian",
            "bodian_pc",
            "database",
            "songDB.db");
    }

    public BodianTrackSnapshot? TryReadLatestTrack()
    {
        if (!IsBodianRunning())
            return null;

        lock (syncLock)
        {
            try
            {
                if (!File.Exists(dbPath))
                    return null;

                var info = new FileInfo(dbPath);
                if (info.Length <= 100 || info.Length > MaxDbFileBytes)
                    return cachedSnapshot;

                if (info.LastWriteTimeUtc == lastWriteUtc && info.Length == lastLength)
                    return cachedSnapshot;

                byte[] data;
                using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    data = new byte[(int)fs.Length];
                    fs.ReadExactly(data);
                }

                var parsed = ParseLatestHistSong(data);
                lastWriteUtc = info.LastWriteTimeUtc;
                lastLength = info.Length;
                if (parsed is not null)
                    cachedSnapshot = parsed;

                return cachedSnapshot;
            }
            catch (Exception ex)
            {
                Log.Verbose("BodianTrackReader read error: {msg}", ex.Message);
                return cachedSnapshot;
            }
        }
    }

    private static bool IsBodianRunning()
    {
        var procs = Process.GetProcessesByName("bodian_pc");
        try
        {
            return procs.Length > 0;
        }
        finally
        {
            foreach (var p in procs)
                p.Dispose();
        }
    }

    internal static BodianTrackSnapshot? ParseLatestHistSong(byte[] data)
    {
        if (data.Length < 100)
            return null;

        // Verify "SQLite format 3\0"
        if (!data.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
            return null;

        int pageSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(16, 2));
        if (pageSize == 1) pageSize = 65536;
        if (pageSize < 512 || pageSize > 65536 || data.Length < pageSize)
            return null;

        int reserved = data[20];
        int usableSize = pageSize - reserved;
        if (usableSize < 480)
            return null;

        // Page 1 holds sqlite_master: [type, name, tbl_name, rootpage, sql]
        int histSongRootPage = 0;
        foreach (var (_, cols) in ReadTableRows(data, pageSize, usableSize, rootPage: 1))
        {
            if (cols.Length >= 4 &&
                cols[0] is string objType &&
                string.Equals(objType, "table", StringComparison.OrdinalIgnoreCase) &&
                cols[1] is string tblName &&
                string.Equals(tblName, "hist_song", StringComparison.OrdinalIgnoreCase))
            {
                histSongRootPage = cols[3] switch
                {
                    long l => (int)l,
                    int i => i,
                    _ => 0,
                };
                break;
            }
        }

        if (histSongRootPage <= 1)
            return null;

        long bestRowId = long.MinValue;
        DateTime bestTime = DateTime.MinValue;
        long bestSongId = 0;
        string? bestJson = null;

        foreach (var (rowId, cols) in ReadTableRows(data, pageSize, usableSize, histSongRootPage))
        {
            // hist_song: [ord, id, path, json, time]
            if (cols.Length < 5) continue;
            if (cols[3] is not string json || string.IsNullOrWhiteSpace(json)) continue;

            var startedLocal = DateTime.MinValue;
            if (cols[4] is string timeStr &&
                DateTime.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsedTime))
            {
                startedLocal = parsedTime;
            }

            if (startedLocal > bestTime || (startedLocal == bestTime && rowId > bestRowId))
            {
                bestTime = startedLocal;
                bestRowId = rowId;
                bestJson = json;
                bestSongId = cols[1] switch
                {
                    long l => l,
                    int i => i,
                    _ => 0,
                };
            }
        }

        if (string.IsNullOrWhiteSpace(bestJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(bestJson);
            var root = doc.RootElement;

            var songId = root.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var idVal) && idVal > 0
                ? idVal
                : bestSongId;

            var title = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() ?? "" : "";
            if (string.IsNullOrWhiteSpace(title) && root.TryGetProperty("songName", out var snEl))
                title = snEl.GetString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(title))
                return null;

            var artist = root.TryGetProperty("artist", out var artEl) ? artEl.GetString()?.Trim() ?? "" : "";
            if (string.IsNullOrWhiteSpace(artist) &&
                root.TryGetProperty("artists", out var artistsEl) &&
                artistsEl.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in artistsEl.EnumerateArray())
                {
                    if (a.TryGetProperty("name", out var an) && an.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                        names.Add(s.Trim());
                }
                artist = string.Join(" / ", names);
            }

            var album = root.TryGetProperty("album", out var albEl) ? albEl.GetString()?.Trim() ?? "" : "";
            long durationMs = 0;
            if (root.TryGetProperty("duration", out var durEl) && durEl.TryGetInt64(out var durSec) && durSec > 0)
                durationMs = durSec * 1000;

            return new BodianTrackSnapshot(songId, title, artist, album, durationMs, bestTime);
        }
        catch
        {
            return null;
        }
    }

    private static List<(long RowId, object?[] Columns)> ReadTableRows(byte[] data, int pageSize, int usableSize, int rootPage)
    {
        var results = new List<(long, object?[])>();
        var visited = new HashSet<int>();
        TraverseBTree(data, pageSize, usableSize, rootPage, visited, results);
        return results;
    }

    private static void TraverseBTree(
        byte[] data,
        int pageSize,
        int usableSize,
        int pageNum,
        HashSet<int> visited,
        List<(long, object?[])> results)
    {
        if (pageNum <= 0 || visited.Count >= MaxBtreePages || !visited.Add(pageNum))
            return;

        int pageOffset = (pageNum - 1) * pageSize;
        if (pageOffset < 0 || pageOffset + pageSize > data.Length)
            return;

        int headerOffset = pageNum == 1 ? pageOffset + 100 : pageOffset;
        byte pageType = data[headerOffset];
        int cellCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(headerOffset + 3, 2));

        if (pageType == 0x05)
        {
            // Interior table B-tree page (12-byte header)
            int rightMostChild = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(headerOffset + 8, 4));
            int ptrBase = headerOffset + 12;

            for (int i = 0; i < cellCount; i++)
            {
                int ptrPos = ptrBase + (i * 2);
                if (ptrPos + 2 > pageOffset + usableSize) break;
                int cellRel = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ptrPos, 2));
                int cellAbs = pageOffset + cellRel;
                if (cellAbs + 4 > pageOffset + usableSize) continue;

                int leftChild = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cellAbs, 4));
                TraverseBTree(data, pageSize, usableSize, leftChild, visited, results);
            }

            TraverseBTree(data, pageSize, usableSize, rightMostChild, visited, results);
        }
        else if (pageType == 0x0d)
        {
            // Leaf table B-tree page (8-byte header)
            int ptrBase = headerOffset + 8;
            int maxLocal = usableSize - 35;
            int minLocal = ((usableSize - 12) * 32 / 255) - 23;

            for (int i = 0; i < cellCount; i++)
            {
                int ptrPos = ptrBase + (i * 2);
                if (ptrPos + 2 > pageOffset + usableSize) break;
                int cellRel = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ptrPos, 2));
                int pos = pageOffset + cellRel;
                int pageEnd = pageOffset + usableSize;
                if (pos >= pageEnd) continue;

                if (!TryReadVarint(data, ref pos, pageEnd, out long payloadSizeLong) || payloadSizeLong <= 0 || payloadSizeLong > MaxDbFileBytes)
                    continue;
                if (!TryReadVarint(data, ref pos, pageEnd, out long rowId))
                    continue;

                int payloadSize = (int)payloadSizeLong;
                byte[] payload;

                if (payloadSize <= maxLocal)
                {
                    if (pos + payloadSize > pageEnd) continue;
                    payload = data.AsSpan(pos, payloadSize).ToArray();
                }
                else
                {
                    int k = minLocal + ((payloadSize - minLocal) % (usableSize - 4));
                    int localLen = k <= maxLocal ? k : minLocal;
                    if (pos + localLen + 4 > pageEnd) continue;

                    payload = new byte[payloadSize];
                    Buffer.BlockCopy(data, pos, payload, 0, localLen);
                    int copied = localLen;
                    int nextOverflow = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + localLen, 4));

                    var overflowGuard = 0;
                    while (copied < payloadSize && nextOverflow > 0 && overflowGuard++ < MaxBtreePages)
                    {
                        int ovOffset = (nextOverflow - 1) * pageSize;
                        if (ovOffset < 0 || ovOffset + usableSize > data.Length) break;

                        nextOverflow = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(ovOffset, 4));
                        int chunk = Math.Min(usableSize - 4, payloadSize - copied);
                        Buffer.BlockCopy(data, ovOffset + 4, payload, copied, chunk);
                        copied += chunk;
                    }

                    if (copied < payloadSize) continue;
                }

                if (TryDecodeRecord(payload, out var cols))
                    results.Add((rowId, cols));
            }
        }
    }

    private static bool TryDecodeRecord(byte[] payload, out object?[] columns)
    {
        columns = [];
        int pos = 0;
        if (!TryReadVarint(payload, ref pos, payload.Length, out long headerSizeLong))
            return false;

        int headerEnd = (int)Math.Min(headerSizeLong, payload.Length);
        var serialTypes = new List<long>();
        while (pos < headerEnd)
        {
            if (!TryReadVarint(payload, ref pos, headerEnd, out long st))
                return false;
            serialTypes.Add(st);
        }

        columns = new object?[serialTypes.Count];
        int dataPos = headerEnd;
        for (int i = 0; i < serialTypes.Count; i++)
        {
            long st = serialTypes[i];
            switch (st)
            {
                case 0:
                    columns[i] = null;
                    break;
                case 1:
                    if (dataPos + 1 > payload.Length) return false;
                    columns[i] = (long)(sbyte)payload[dataPos];
                    dataPos += 1;
                    break;
                case 2:
                    if (dataPos + 2 > payload.Length) return false;
                    columns[i] = (long)BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(dataPos, 2));
                    dataPos += 2;
                    break;
                case 3:
                    if (dataPos + 3 > payload.Length) return false;
                    int v3 = (payload[dataPos] << 16) | (payload[dataPos + 1] << 8) | payload[dataPos + 2];
                    if ((v3 & 0x800000) != 0) v3 |= unchecked((int)0xFF000000);
                    columns[i] = (long)v3;
                    dataPos += 3;
                    break;
                case 4:
                    if (dataPos + 4 > payload.Length) return false;
                    columns[i] = (long)BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(dataPos, 4));
                    dataPos += 4;
                    break;
                case 5:
                    if (dataPos + 6 > payload.Length) return false;
                    long v6 = ((long)payload[dataPos] << 40) |
                              ((long)payload[dataPos + 1] << 32) |
                              ((long)payload[dataPos + 2] << 24) |
                              ((long)payload[dataPos + 3] << 16) |
                              ((long)payload[dataPos + 4] << 8) |
                              payload[dataPos + 5];
                    if ((v6 & 0x800000000000L) != 0) v6 |= unchecked((long)0xFFFF000000000000L);
                    columns[i] = v6;
                    dataPos += 6;
                    break;
                case 6:
                    if (dataPos + 8 > payload.Length) return false;
                    columns[i] = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(dataPos, 8));
                    dataPos += 8;
                    break;
                case 7:
                    if (dataPos + 8 > payload.Length) return false;
                    columns[i] = BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(dataPos, 8));
                    dataPos += 8;
                    break;
                case 8:
                    columns[i] = 0L;
                    break;
                case 9:
                    columns[i] = 1L;
                    break;
                default:
                    if (st >= 12)
                    {
                        int len = (int)((st - 12) / 2);
                        if (len < 0 || dataPos + len > payload.Length) return false;
                        if ((st & 1) == 0)
                            columns[i] = payload.AsSpan(dataPos, len).ToArray();
                        else
                            columns[i] = Encoding.UTF8.GetString(payload, dataPos, len);
                        dataPos += len;
                    }
                    break;
            }
        }

        return true;
    }

    private static bool TryReadVarint(byte[] buf, ref int offset, int end, out long value)
    {
        value = 0;
        for (int i = 0; i < 8; i++)
        {
            if (offset >= end) return false;
            byte b = buf[offset++];
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
                return true;
        }

        if (offset >= end) return false;
        value = (value << 8) | buf[offset++];
        return true;
    }
}
