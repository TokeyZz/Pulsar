using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using Pulsar.Common.Api;

namespace Pulsar.Windows;

internal readonly record struct CoverArtSnapshot(IDalamudTextureWrap? Texture, Vector4? AmbientColor);

/// <summary>
/// Async LRU cache for album cover textures (remote CoverUrl or local SMTC thumbnail path)
/// with fast hue-bucketed dominant color extraction via native Windows GDI+ (zero WinRT/NuGet deps,
/// works reliably inside Dalamud's isolated plugin load context).
/// Enforces a strict music-CDN allowlist for remote URLs (preventing SSRF / IP-tracking pixels)
/// and restricts local reads strictly to %TEMP%\PulsarCoverCache.
/// Owned by <see cref="UiTheme"/> and disposed cleanly on plugin unload.
/// </summary>
internal sealed class CoverArtManager : IDisposable
{
    private const int MaxCacheEntries = 28;
    private const int MaxBytes = 2_500_000;
    private const uint GmemMoveable = 0x0002;

    // Trusted album-cover CDN host suffixes (exact domain or *.suffix).
    // Prevents malicious broadcasters from triggering SSRF or third-party IP-tracking requests on listeners.
    private static readonly string[] AllowedRemoteHostSuffixes =
    [
        "gtimg.cn",
        "qpic.cn",
        "qqmusic.qq.com",
        "music.126.net",
        "126.net",
        "kuwo.cn",
        "mzstatic.com",
        "scdn.co",
        "kugou.com",
        "kgimg.com",
    ];

    private static readonly string AllowedLocalCacheDir = NormalizeDirPrefix(Path.Combine(Path.GetTempPath(), "PulsarCoverCache"));

    private sealed class CacheEntry(bool isLocal)
    {
        public readonly bool IsLocal = isLocal;
        public volatile bool Done;
        public IDalamudTextureWrap? Texture;
        public Vector4? AmbientColor;
        public long LastUsedTicks;
    }

    private readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<IDalamudTextureWrap> retiredTextures = new();
    private readonly CancellationTokenSource cts = new();
    private readonly HttpClient httpClient;
    private readonly object gdiLock = new();
    private nuint gdiToken;
    private bool gdiStarted;
    private bool disposed;

    // UI-thread fast-path caches: eliminate per-frame Uri.TryCreate / Path.GetFullPath / dictionary hashing.
    private string? lastRemoteKey;
    private CacheEntry? lastRemoteEntry;
    private string? lastRejectedRemote;
    private string? lastLocalKey;
    private CacheEntry? lastLocalEntry;
    private string? lastRejectedLocal;

    public CoverArtManager()
    {
        httpClient = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false, // Validate redirect targets against allowlist manually
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    /// <summary>
    /// Non-blocking remote-only lookup for listeners (never touches local filesystem).
    /// </summary>
    public CoverArtSnapshot GetOrFetchRemote(string? remoteCoverUrl)
    {
        if (!retiredTextures.IsEmpty) DrainRetiredTextures();
        if (disposed || string.IsNullOrWhiteSpace(remoteCoverUrl)) return default;

        if (TryGetCachedFast(remoteCoverUrl, isLocal: false, out var fastSnap))
            return fastSnap;

        if (ReferenceEquals(remoteCoverUrl, lastRejectedRemote) ||
            string.Equals(remoteCoverUrl, lastRejectedRemote, StringComparison.Ordinal))
            return default;

        var remote = NormalizeKey(remoteCoverUrl);
        if (remote is null) return default;

        if (TryGetCachedFast(remote, isLocal: false, out fastSnap))
            return fastSnap;

        if (!IsAllowedRemoteUrl(remote, out _))
        {
            lastRejectedRemote = remoteCoverUrl;
            return default;
        }

        return TouchAndEnsure(remote, isLocal: false);
    }

    /// <summary>
    /// Non-blocking lookup for the broadcaster UI thread. Prefers local SMTC cover (sandboxed to
    /// %TEMP%\PulsarCoverCache), falling back to allowlisted remote <paramref name="remoteCoverUrl"/>.
    /// </summary>
    public CoverArtSnapshot GetOrFetch(string? localCoverPath, string? remoteCoverUrl = null)
    {
        if (!retiredTextures.IsEmpty) DrainRetiredTextures();
        if (disposed) return default;

        // 1. Local SMTC cover fast path (0 alloc on cache hit)
        if (!string.IsNullOrWhiteSpace(localCoverPath))
        {
            if (TryGetCachedFast(localCoverPath, isLocal: true, out var localSnap))
            {
                if (localSnap.Texture is not null) return localSnap;
                if (!string.IsNullOrWhiteSpace(remoteCoverUrl))
                {
                    var fb = GetOrFetchRemote(remoteCoverUrl);
                    if (fb.Texture is not null) return fb;
                }
                return localSnap;
            }

            if (!ReferenceEquals(localCoverPath, lastRejectedLocal) &&
                !string.Equals(localCoverPath, lastRejectedLocal, StringComparison.Ordinal))
            {
                var local = NormalizeKey(localCoverPath);
                if (local is not null && IsAllowedLocalCacheFile(local))
                {
                    var snap = TouchAndEnsure(local, isLocal: true);
                    if (snap.Texture is not null) return snap;
                    if (!string.IsNullOrWhiteSpace(remoteCoverUrl))
                    {
                        var fb = GetOrFetchRemote(remoteCoverUrl);
                        if (fb.Texture is not null) return fb;
                    }
                    return snap;
                }
                lastRejectedLocal = localCoverPath;
            }
        }

        // 2. Fallback to allowlisted remote cover URL
        if (!string.IsNullOrWhiteSpace(remoteCoverUrl))
            return GetOrFetchRemote(remoteCoverUrl);

        return default;
    }

    private bool TryGetCachedFast(string key, bool isLocal, out CoverArtSnapshot snapshot)
    {
        var now = Environment.TickCount64;
        if (isLocal)
        {
            if (lastLocalEntry is { } le &&
                (ReferenceEquals(lastLocalKey, key) || string.Equals(lastLocalKey, key, StringComparison.Ordinal)) &&
                cache.ContainsKey(key))
            {
                le.LastUsedTicks = now;
                snapshot = new CoverArtSnapshot(le.Texture, le.AmbientColor);
                return true;
            }
        }
        else
        {
            if (lastRemoteEntry is { } re &&
                (ReferenceEquals(lastRemoteKey, key) || string.Equals(lastRemoteKey, key, StringComparison.Ordinal)) &&
                cache.ContainsKey(key))
            {
                re.LastUsedTicks = now;
                snapshot = new CoverArtSnapshot(re.Texture, re.AmbientColor);
                return true;
            }
        }

        if (cache.TryGetValue(key, out var existing) && existing.IsLocal == isLocal)
        {
            existing.LastUsedTicks = now;
            if (isLocal)
            {
                lastLocalKey = key;
                lastLocalEntry = existing;
            }
            else
            {
                lastRemoteKey = key;
                lastRemoteEntry = existing;
            }
            snapshot = new CoverArtSnapshot(existing.Texture, existing.AmbientColor);
            return true;
        }

        snapshot = default;
        return false;
    }

    private CoverArtSnapshot TouchAndEnsure(string key, bool isLocal)
    {
        var now = Environment.TickCount64;
        if (cache.TryGetValue(key, out var existing))
        {
            if (existing.IsLocal != isLocal) return default;
            existing.LastUsedTicks = now;
            if (isLocal) { lastLocalKey = key; lastLocalEntry = existing; }
            else { lastRemoteKey = key; lastRemoteEntry = existing; }
            return new CoverArtSnapshot(existing.Texture, existing.AmbientColor);
        }

        var entry = new CacheEntry(isLocal) { LastUsedTicks = now };
        if (cache.TryAdd(key, entry))
        {
            if (isLocal) { lastLocalKey = key; lastLocalEntry = entry; }
            else { lastRemoteKey = key; lastRemoteEntry = entry; }
            TrimCacheIfNeeded();
            _ = LoadEntryAsync(key, isLocal, entry, cts.Token);
        }

        return default;
    }

    private async Task LoadEntryAsync(string key, bool isLocal, CacheEntry entry, CancellationToken ct)
    {
        try
        {
            byte[]? bytes;
            if (!isLocal)
            {
                if (!IsAllowedRemoteUrl(key, out var uri) || uri is null) return;
                bytes = await DownloadAllowlistedAsync(uri, ct).ConfigureAwait(false);
            }
            else
            {
                if (!IsAllowedLocalCacheFile(key) || !File.Exists(key)) return;
                var info = new FileInfo(key);
                if (info.Length <= 0 || info.Length > MaxBytes) return;
                bytes = await File.ReadAllBytesAsync(key, ct).ConfigureAwait(false);
            }

            if (bytes is null || bytes.Length < 32 || ct.IsCancellationRequested) return;

            var ambient = ExtractAmbientColorGdiPlus(bytes);
            if (ct.IsCancellationRequested) return;

            var wrap = await Plugin.TextureProvider.CreateFromImageAsync(bytes, debugName: null, cancellationToken: ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || disposed)
            {
                wrap.Dispose();
                return;
            }

            entry.AmbientColor = ambient;
            entry.Texture = wrap;

            if (ambient is { } c)
                Plugin.Log?.Debug("CoverArt extracted ambient RGB({r:F2},{g:F2},{b:F2}) for {src}",
                                  c.X, c.Y, c.Z, DescribeKeyForLog(key, isLocal));
        }
        catch (Exception ex)
        {
            Plugin.Log?.Debug("CoverArt load failed for {src}: {msg}", DescribeKeyForLog(key, isLocal), ex.Message);
        }
        finally
        {
            entry.Done = true;
        }
    }

    private async Task<byte[]?> DownloadAllowlistedAsync(Uri initialUri, CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var hop = 0; hop < 2; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var host = currentUri.Host;
            if (MatchesHostSuffix(host, "gtimg.cn") || MatchesHostSuffix(host, "qq.com"))
                req.Headers.Referrer = new Uri("https://y.qq.com/");
            else if (MatchesHostSuffix(host, "126.net"))
                req.Headers.Referrer = new Uri("https://music.163.com/");

            using var res = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var loc = res.Headers.Location;
                if (loc is null) return null;
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                if (!IsAllowedRemoteUri(nextUri)) return null;
                currentUri = nextUri;
                continue;
            }

            if (!res.IsSuccessStatusCode) return null;
            if (res.Content.Headers.ContentLength is > MaxBytes) return null;

            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await ReadStreamWithLimitAsync(stream, MaxBytes, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<byte[]?> ReadStreamWithLimitAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(16 * 1024);
        var buf = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    private static bool IsAllowedRemoteUrl(string raw, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed)) return false;
        if (!IsAllowedRemoteUri(parsed)) return false;
        uri = parsed;
        return true;
    }

    private static bool IsAllowedRemoteUri(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http")) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.HostNameType != UriHostNameType.Dns) return false;
        if (uri.IsLoopback) return false;

        var host = uri.Host;
        for (var i = 0; i < AllowedRemoteHostSuffixes.Length; i++)
        {
            if (MatchesHostSuffix(host, AllowedRemoteHostSuffixes[i]))
                return true;
        }
        return false;
    }

    private static bool MatchesHostSuffix(string host, string suffix)
    {
        if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        return host.Length > suffix.Length &&
               host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
               host[host.Length - suffix.Length - 1] == '.';
    }

    private static bool IsAllowedLocalCacheFile(string rawPath)
    {
        try
        {
            var full = Path.GetFullPath(rawPath);
            if (!full.StartsWith(AllowedLocalCacheDir, StringComparison.OrdinalIgnoreCase))
                return false;
            var name = Path.GetFileName(full);
            return name.StartsWith("smtc_", StringComparison.OrdinalIgnoreCase) &&
                   name.EndsWith(".img", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeDirPrefix(string dir)
    {
        var full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static string DescribeKeyForLog(string key, bool isLocal) =>
        isLocal ? $"local:{Path.GetFileName(key)}" : LiveStreamProtocol.SanitizeUrlForLog(key);

    private Vector4? ExtractAmbientColorGdiPlus(byte[] imageBytes)
    {
        lock (gdiLock)
        {
            if (disposed) return null;
            if (!gdiStarted)
            {
                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                var status = GdiplusStartup(out gdiToken, ref input, nint.Zero);
                if (status != 0)
                {
                    Plugin.Log?.Warning("GdiplusStartup failed with status {status}", status);
                    return null;
                }
                gdiStarted = true;
            }

            nint hMem = nint.Zero;
            nint stream = nint.Zero;
            nint bitmap = nint.Zero;

            try
            {
                hMem = GlobalAlloc(GmemMoveable, (nuint)imageBytes.Length);
                if (hMem == nint.Zero) return null;

                var ptr = GlobalLock(hMem);
                if (ptr == nint.Zero)
                {
                    GlobalFree(hMem);
                    hMem = nint.Zero;
                    return null;
                }

                try
                {
                    Marshal.Copy(imageBytes, 0, ptr, imageBytes.Length);
                }
                finally
                {
                    GlobalUnlock(hMem);
                }

                // fDeleteOnRelease = true transfers ownership of hMem to the COM IStream
                var hr = CreateStreamOnHGlobal(hMem, true, out stream);
                if (hr != 0 || stream == nint.Zero)
                {
                    GlobalFree(hMem);
                    hMem = nint.Zero;
                    return null;
                }
                hMem = nint.Zero; // owned by stream now

                var st = GdipCreateBitmapFromStream(stream, out bitmap);
                if (st != 0 || bitmap == nint.Zero)
                    return null;

                if (GdipGetImageWidth(bitmap, out var width) != 0 ||
                    GdipGetImageHeight(bitmap, out var height) != 0 ||
                    width == 0 || height == 0)
                    return null;

                // Sample a 16x16 grid across the image (fast: 256 pixel lookups, <1ms)
                const int grid = 16;
                const int bucketCount = 12;
                Span<double> bucketW = stackalloc double[bucketCount];
                Span<double> bucketR = stackalloc double[bucketCount];
                Span<double> bucketG = stackalloc double[bucketCount];
                Span<double> bucketB = stackalloc double[bucketCount];
                double fallbackR = 0, fallbackG = 0, fallbackB = 0, fallbackW = 0;

                for (var gy = 0; gy < grid; gy++)
                {
                    var py = (int)(((gy + 0.5f) / grid) * height);
                    if (py >= height) py = (int)height - 1;

                    for (var gx = 0; gx < grid; gx++)
                    {
                        var px = (int)(((gx + 0.5f) / grid) * width);
                        if (px >= width) px = (int)width - 1;

                        if (GdipBitmapGetPixel(bitmap, px, py, out var argb) != 0)
                            continue;

                        var a = ((argb >> 24) & 0xFF) / 255f;
                        if (a < 0.5f) continue;

                        var r = ((argb >> 16) & 0xFF) / 255f;
                        var g = ((argb >> 8) & 0xFF) / 255f;
                        var b = (argb & 0xFF) / 255f;

                        RgbToHsl(r, g, b, out var ph, out var ps, out var pl);
                        if (pl < 0.08f || pl > 0.93f) continue;

                        fallbackR += r;
                        fallbackG += g;
                        fallbackB += b;
                        fallbackW += 1.0;

                        if (ps < 0.14f) continue;

                        var idx = Math.Clamp((int)(ph * bucketCount) % bucketCount, 0, bucketCount - 1);
                        var midTone = 1.0 - Math.Abs(pl - 0.5) * 1.4;
                        var weight = (0.20 + (ps * ps * 3.0)) * Math.Max(0.15, midTone);
                        bucketW[idx] += weight;
                        bucketR[idx] += r * weight;
                        bucketG[idx] += g * weight;
                        bucketB[idx] += b * weight;
                    }
                }

                var bestIdx = -1;
                var bestScore = 0.0;
                for (var k = 0; k < bucketCount; k++)
                {
                    if (bucketW[k] > bestScore)
                    {
                        bestScore = bucketW[k];
                        bestIdx = k;
                    }
                }

                float avgR, avgG, avgB;
                if (bestIdx >= 0 && bestScore > 0.01)
                {
                    avgR = (float)(bucketR[bestIdx] / bucketW[bestIdx]);
                    avgG = (float)(bucketG[bestIdx] / bucketW[bestIdx]);
                    avgB = (float)(bucketB[bestIdx] / bucketW[bestIdx]);
                }
                else if (fallbackW > 0.5)
                {
                    avgR = (float)(fallbackR / fallbackW);
                    avgG = (float)(fallbackG / fallbackW);
                    avgB = (float)(fallbackB / fallbackW);
                }
                else
                {
                    return null;
                }

                RgbToHsl(avgR, avgG, avgB, out var h, out var s, out var l);
                s = bestIdx >= 0 ? Math.Clamp(s * 1.15f, 0.52f, 0.90f) : Math.Clamp(s, 0.15f, 0.45f);
                l = Math.Clamp(l, 0.50f, 0.66f);
                HslToRgb(h, s, l, out var rr, out var gg, out var bb);
                return new Vector4(rr, gg, bb, 1f);
            }
            catch (Exception ex)
            {
                Plugin.Log?.Debug("GDI+ ambient color extraction failed: {msg}", ex.Message);
                return null;
            }
            finally
            {
                if (bitmap != nint.Zero) GdipDisposeImage(bitmap);
                if (stream != nint.Zero) Marshal.Release(stream);
                if (hMem != nint.Zero) GlobalFree(hMem);
            }
        }
    }

    private static void RgbToHsl(float r, float g, float b, out float h, out float s, out float l)
    {
        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        l = (max + min) * 0.5f;
        var d = max - min;
        if (d < 0.0001f)
        {
            h = 0f;
            s = 0f;
            return;
        }

        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        if (max == r) h = ((g - b) / d) + (g < b ? 6f : 0f);
        else if (max == g) h = ((b - r) / d) + 2f;
        else h = ((r - g) / d) + 4f;
        h /= 6f;
    }

    private static void HslToRgb(float h, float s, float l, out float r, out float g, out float b)
    {
        if (s < 0.0001f)
        {
            r = g = b = l;
            return;
        }

        static float Hue2Rgb(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + ((q - p) * 6f * t);
            if (t < 0.5f) return q;
            if (t < 2f / 3f) return p + ((q - p) * ((2f / 3f) - t) * 6f);
            return p;
        }

        var q = l < 0.5f ? l * (1f + s) : l + s - (l * s);
        var p = (2f * l) - q;
        r = Hue2Rgb(p, q, h + (1f / 3f));
        g = Hue2Rgb(p, q, h);
        b = Hue2Rgb(p, q, h - (1f / 3f));
    }

    private void TrimCacheIfNeeded()
    {
        if (cache.Count <= MaxCacheEntries) return;
        var list = new List<KeyValuePair<string, CacheEntry>>(cache);
        list.Sort((a, b) => a.Value.LastUsedTicks.CompareTo(b.Value.LastUsedTicks));
        var toRemove = list.Count - MaxCacheEntries + 4;
        for (var i = 0; i < toRemove && i < list.Count; i++)
        {
            if (cache.TryRemove(list[i].Key, out var removed) && removed.Texture is { } tex)
                retiredTextures.Enqueue(tex);
        }
    }

    private void DrainRetiredTextures()
    {
        while (retiredTextures.TryDequeue(out var tex))
        {
            try { tex.Dispose(); } catch { /* ignore */ }
        }
    }

    private static string? NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]) ? raw.Trim() : raw;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cts.Cancel();
        cts.Dispose();
        httpClient.Dispose();

        foreach (var kv in cache)
        {
            if (kv.Value.Texture is { } tex)
            {
                try { tex.Dispose(); } catch { /* ignore */ }
                kv.Value.Texture = null;
            }
        }
        cache.Clear();
        DrainRetiredTextures();

        lock (gdiLock)
        {
            if (gdiStarted)
            {
                try { GdiplusShutdown(gdiToken); } catch { /* ignore */ }
                gdiStarted = false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out nuint token, ref GdiplusStartupInput input, nint output);

    [DllImport("gdiplus.dll")]
    private static extern void GdiplusShutdown(nuint token);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromStream(nint stream, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(nint image);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageWidth(nint image, out uint width);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageHeight(nint image, out uint height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipBitmapGetPixel(nint bitmap, int x, int y, out uint argb);

    [DllImport("ole32.dll")]
    private static extern int CreateStreamOnHGlobal(nint hGlobal, [MarshalAs(UnmanagedType.Bool)] bool fDeleteOnRelease, out nint ppstm);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint hMem);
}
