using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pulsar.Common.Api;
using Serilog;

namespace Pulsar.AudioHost.Capture;

internal sealed partial class LyricFetcher : IDisposable
{
    private const int MaxCacheEntries = 100;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    private readonly Func<LiveProxyConfig> proxyProvider;
    private readonly HttpClient directClient;
    private readonly object proxyClientLock = new();
    private readonly object cacheLock = new();
    private readonly Dictionary<string, ParsedLyrics?> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> cacheOrder = new();

    private LiveProxyConfig? lastProxyConfig;
    private HttpClient? lrclibClient;

    public LyricFetcher(Func<LiveProxyConfig> proxyProvider)
    {
        this.proxyProvider = proxyProvider;
        directClient = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = RequestTimeout,
        };
        directClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    public async Task<ParsedLyrics?> FetchAsync(
        string title,
        string artist,
        long durationMs,
        string? sourceAppHint,
        string? externalTrackId = null,
        CancellationToken ct = default)
    {
        var normTitle = title.Trim();
        var normArtist = artist.Trim();
        if (string.IsNullOrWhiteSpace(normTitle)) return null;

        var cacheKey = $"{normArtist}||{normTitle}||{externalTrackId ?? ""}";
        lock (cacheLock)
        {
            if (cache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var providers = GetProviderOrder(sourceAppHint, externalTrackId);
        var strippedTitle = StripParenthetical(normTitle);
        var hasStripped = !string.IsNullOrEmpty(strippedTitle) &&
                          !string.Equals(strippedTitle, normTitle, StringComparison.OrdinalIgnoreCase);

        ParsedLyrics? result = await TryAllProvidersAsync(providers, normTitle, normArtist, durationMs, externalTrackId, ct).ConfigureAwait(false);
        if (result is null && hasStripped && !ct.IsCancellationRequested)
        {
            result = await TryAllProvidersAsync(providers, strippedTitle, normArtist, durationMs, externalTrackId, ct).ConfigureAwait(false);
        }

        if (!ct.IsCancellationRequested)
        {
            lock (cacheLock)
            {
                if (!cache.ContainsKey(cacheKey))
                {
                    if (cacheOrder.Count >= MaxCacheEntries)
                    {
                        var oldest = cacheOrder.Dequeue();
                        cache.Remove(oldest);
                    }
                    cacheOrder.Enqueue(cacheKey);
                }
                cache[cacheKey] = result;
            }
        }

        return result;
    }

    private async Task<ParsedLyrics?> TryAllProvidersAsync(
        IReadOnlyList<string> providers,
        string title,
        string artist,
        long durationMs,
        string? externalTrackId,
        CancellationToken ct)
    {
        string? fallbackCoverUrl = null;
        foreach (var provider in providers)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                ParsedLyrics? found = provider switch
                {
                    "NetEase" => await FetchNetEaseAsync(title, artist, durationMs, ct).ConfigureAwait(false),
                    "QQMusic" => await FetchQqMusicAsync(title, artist, durationMs, ct).ConfigureAwait(false),
                    "Kuwo" when !string.IsNullOrWhiteSpace(externalTrackId) &&
                                externalTrackId.StartsWith("kuwo:", StringComparison.OrdinalIgnoreCase) =>
                        await FetchKuwoByIdAsync(externalTrackId[5..], ct).ConfigureAwait(false),
                    "LRCLIB" => await FetchLrcLibAsync(title, artist, durationMs, ct).ConfigureAwait(false),
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(found?.CoverUrl) && string.IsNullOrWhiteSpace(fallbackCoverUrl))
                    fallbackCoverUrl = found.CoverUrl;

                if (found is { HasSyncedLines: true })
                {
                    if (string.IsNullOrWhiteSpace(found.CoverUrl) && !string.IsNullOrWhiteSpace(fallbackCoverUrl))
                        found.CoverUrl = fallbackCoverUrl;
                    return found;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug("Lyric provider {provider} failed for '{title}': {msg}", provider, title, ex.Message);
            }
        }

        return !string.IsNullOrWhiteSpace(fallbackCoverUrl)
                   ? new ParsedLyrics([], "CoverOnly") { CoverUrl = fallbackCoverUrl }
                   : null;
    }

    private static string[] GetProviderOrder(string? sourceAppHint, string? externalTrackId)
    {
        var hint = sourceAppHint?.ToLowerInvariant() ?? string.Empty;
        if (hint.Contains("cloudmusic") || hint.Contains("netease") || hint.Contains("orpheus"))
            return ["NetEase", "QQMusic", "LRCLIB"];
        if (hint.Contains("bodian") || hint.Contains("kuwo") ||
            (!string.IsNullOrEmpty(externalTrackId) && externalTrackId.StartsWith("kuwo:", StringComparison.OrdinalIgnoreCase)))
            return ["QQMusic", "NetEase", "Kuwo", "LRCLIB"];
        if (hint.Contains("qqmusic") || hint.Contains("tencent"))
            return ["QQMusic", "NetEase", "LRCLIB"];
        return ["QQMusic", "NetEase", "LRCLIB"];
    }

    private async Task<ParsedLyrics?> FetchQqMusicAsync(string title, string artist, long durationMs, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        int minThreshold = string.IsNullOrWhiteSpace(artist) ? 30 : 40;

        long bestSongId = 0;
        string? bestMid = null;
        string? bestAlbumMid = null;
        string bestSongName = title;
        int bestScore = int.MinValue;

        // 1. Primary search: client_search_cp (provides songid, songmid, interval)
        try
        {
            var searchUrl = $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?w={Uri.EscapeDataString(query)}&p=1&n=5&format=json";
            using var searchReq = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            searchReq.Headers.Referrer = new Uri("https://y.qq.com/");
            using var searchRes = await directClient.SendAsync(searchReq, ct).ConfigureAwait(false);
            if (searchRes.IsSuccessStatusCode)
            {
                var searchJson = await searchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(searchJson))
                {
                    using var doc = JsonDocument.Parse(searchJson);
                    if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
                        dataEl.TryGetProperty("song", out var songEl) &&
                        songEl.TryGetProperty("list", out var listEl) &&
                        listEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in listEl.EnumerateArray())
                        {
                            var sid = item.TryGetProperty("songid", out var idEl) && idEl.TryGetInt64(out var idVal) ? idVal : 0;
                            var mid = item.TryGetProperty("songmid", out var midEl) ? midEl.GetString() : null;
                            if (sid <= 0 && string.IsNullOrWhiteSpace(mid)) continue;

                            var candTitle = item.TryGetProperty("songname", out var nameEl) ? nameEl.GetString() ?? "" : "";
                            var candDurMs = item.TryGetProperty("interval", out var intEl) && intEl.TryGetInt64(out var sec)
                                ? sec * 1000
                                : 0;

                            var candArtist = "";
                            if (item.TryGetProperty("singer", out var singerEl) && singerEl.ValueKind == JsonValueKind.Array)
                            {
                                var names = new List<string>();
                                foreach (var s in singerEl.EnumerateArray())
                                {
                                    if (s.TryGetProperty("name", out var sn) && sn.GetString() is { } sname)
                                        names.Add(sname);
                                }
                                candArtist = string.Join(" / ", names);
                            }

                            var score = ScoreCandidate(title, artist, durationMs, candTitle, candArtist, candDurMs);
                            if (score >= minThreshold && score > bestScore)
                            {
                                bestScore = score;
                                bestSongId = sid;
                                bestMid = mid;
                                bestAlbumMid = item.TryGetProperty("albummid", out var amEl) ? amEl.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(candTitle)) bestSongName = candTitle;
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* fall through to smartbox */ }

        // 2. Fallback search: smartbox_new.fcg (works even when client_search_cp returns empty)
        if (bestSongId <= 0 && string.IsNullOrWhiteSpace(bestMid))
        {
            try
            {
                var sbUrl = $"https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key={Uri.EscapeDataString(query)}&format=json";
                using var sbReq = new HttpRequestMessage(HttpMethod.Get, sbUrl);
                sbReq.Headers.Referrer = new Uri("https://y.qq.com/");
                using var sbRes = await directClient.SendAsync(sbReq, ct).ConfigureAwait(false);
                if (sbRes.IsSuccessStatusCode)
                {
                    var sbJson = await sbRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(sbJson))
                    {
                        using var sbDoc = JsonDocument.Parse(sbJson);
                        if (sbDoc.RootElement.TryGetProperty("data", out var dataEl) &&
                            dataEl.TryGetProperty("song", out var songEl) &&
                            songEl.TryGetProperty("itemlist", out var listEl) &&
                            listEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in listEl.EnumerateArray())
                            {
                                long sid = 0;
                                if (item.TryGetProperty("id", out var idEl))
                                {
                                    if (idEl.ValueKind == JsonValueKind.String)
                                        long.TryParse(idEl.GetString(), out sid);
                                    else if (idEl.ValueKind == JsonValueKind.Number)
                                        idEl.TryGetInt64(out sid);
                                }
                                var mid = item.TryGetProperty("mid", out var midEl) ? midEl.GetString() : null;
                                if (sid <= 0 && string.IsNullOrWhiteSpace(mid)) continue;

                                var candTitle = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                                var candArtist = item.TryGetProperty("singer", out var singerEl) ? singerEl.GetString() ?? "" : "";

                                var score = ScoreCandidate(title, artist, durationMs, candTitle, candArtist, 0);
                                if (score >= minThreshold && score > bestScore)
                                {
                                    bestScore = score;
                                    bestSongId = sid;
                                    bestMid = mid;
                                    if (!string.IsNullOrWhiteSpace(candTitle)) bestSongName = candTitle;
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* ignore */ }
        }

        var coverUrl = !string.IsNullOrWhiteSpace(bestAlbumMid)
                           ? $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{Uri.EscapeDataString(bestAlbumMid)}.jpg"
                           : null;

        // 3. Try encrypted QRC (word-by-word karaoke) via u.y.qq.com/cgi-bin/musicu.fcg
        if (bestSongId > 0)
        {
            try
            {
                var qrcBody = JsonSerializer.Serialize(new
                {
                    comm = new { ct = "19", cv = "1859", uin = "0" },
                    req = new
                    {
                        method = "GetPlayLyricInfo",
                        module = "music.musichallSong.PlayLyricInfo",
                        param = new
                        {
                            crypt = 1,
                            ct = 19,
                            cv = 1942,
                            lrc_t = 0,
                            qrc = 1,
                            qrc_t = 0,
                            roma = 0,
                            roma_t = 0,
                            songID = bestSongId,
                            songName = Convert.ToBase64String(Encoding.UTF8.GetBytes(bestSongName)),
                            trans = 1,
                            trans_t = 0,
                            type = 0,
                        },
                    },
                });
                using var qrcReq = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg")
                {
                    Content = new StringContent(qrcBody, Encoding.UTF8, "application/json"),
                };
                qrcReq.Headers.Referrer = new Uri("https://y.qq.com/");
                using var qrcRes = await directClient.SendAsync(qrcReq, ct).ConfigureAwait(false);
                if (qrcRes.IsSuccessStatusCode)
                {
                    var qrcJson = await qrcRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var qrcDoc = JsonDocument.Parse(qrcJson);
                    if (qrcDoc.RootElement.TryGetProperty("req", out var reqEl) &&
                        reqEl.TryGetProperty("data", out var qrcData))
                    {
                        var hexLyric = qrcData.TryGetProperty("lyric", out var hl) ? hl.GetString() : null;
                        var hexTrans = qrcData.TryGetProperty("trans", out var ht) ? ht.GetString() : null;

                        var rawDec = QrcDecryptor.DecryptHex(hexLyric);
                        if (!string.IsNullOrWhiteSpace(rawDec))
                        {
                            var qrcContent = QrcDecryptor.ExtractLyricContent(rawDec);
                            var transDec = QrcDecryptor.DecryptHex(hexTrans);
                            var transContent = string.IsNullOrWhiteSpace(transDec)
                                ? null
                                : QrcDecryptor.ExtractLyricContent(transDec);

                            var parsedQrc = ParsedLyrics.ParseQrc(qrcContent, transContent, "QQMusic");
                            if (parsedQrc is { HasSyncedLines: true })
                            {
                                parsedQrc.CoverUrl = coverUrl;
                                return parsedQrc;
                            }

                            var parsedLrcFromQrc = ParsedLyrics.Parse(qrcContent, transContent, "QQMusic");
                            if (parsedLrcFromQrc is { HasSyncedLines: true })
                            {
                                parsedLrcFromQrc.CoverUrl = coverUrl;
                                return parsedLrcFromQrc;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Debug("QQMusic QRC fetch failed for songId={id}: {msg}", bestSongId, ex.Message);
            }
        }

        // 4. Fallback to plain LRC via fcg_query_lyric_new.fcg
        if (string.IsNullOrWhiteSpace(bestMid))
            return !string.IsNullOrWhiteSpace(coverUrl) ? new ParsedLyrics([], "QQMusic") { CoverUrl = coverUrl } : null;

        var lyricUrl = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(bestMid)}&format=json&nobase64=1";
        using var lyricReq = new HttpRequestMessage(HttpMethod.Get, lyricUrl);
        lyricReq.Headers.Referrer = new Uri("https://y.qq.com/");
        using var lyricRes = await directClient.SendAsync(lyricReq, ct).ConfigureAwait(false);
        if (!lyricRes.IsSuccessStatusCode)
            return !string.IsNullOrWhiteSpace(coverUrl) ? new ParsedLyrics([], "QQMusic") { CoverUrl = coverUrl } : null;

        var lyricJson = await lyricRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var lyricDoc = JsonDocument.Parse(lyricJson);
        var lrc = lyricDoc.RootElement.TryGetProperty("lyric", out var lEl) ? lEl.GetString() : null;
        var trans = lyricDoc.RootElement.TryGetProperty("trans", out var tEl) ? tEl.GetString() : null;

        var parsed = ParsedLyrics.Parse(lrc, trans, "QQMusic");
        if (parsed is not null)
        {
            parsed.CoverUrl = coverUrl;
            return parsed;
        }
        return !string.IsNullOrWhiteSpace(coverUrl) ? new ParsedLyrics([], "QQMusic") { CoverUrl = coverUrl } : null;
    }

    private async Task<ParsedLyrics?> FetchNetEaseAsync(string title, string artist, long durationMs, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        var searchUrl = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&limit=5";

        using var searchReq = new HttpRequestMessage(HttpMethod.Get, searchUrl);
        searchReq.Headers.Referrer = new Uri("https://music.163.com/");
        using var searchRes = await directClient.SendAsync(searchReq, ct).ConfigureAwait(false);
        if (!searchRes.IsSuccessStatusCode) return null;

        var searchJson = await searchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(searchJson);
        if (!doc.RootElement.TryGetProperty("result", out var resultEl) ||
            !resultEl.TryGetProperty("songs", out var songsEl) ||
            songsEl.ValueKind != JsonValueKind.Array)
            return null;

        long bestId = 0;
        string? bestCoverUrl = null;
        int bestScore = int.MinValue;
        int minThreshold = string.IsNullOrWhiteSpace(artist) ? 30 : 40;

        foreach (var item in songsEl.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
            var candTitle = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var candDurMs = item.TryGetProperty("duration", out var durEl) && durEl.TryGetInt64(out var d) ? d : 0;

            var candArtist = "";
            if (item.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in artistsEl.EnumerateArray())
                {
                    if (a.TryGetProperty("name", out var an) && an.GetString() is { } aname)
                        names.Add(aname);
                }
                candArtist = string.Join(" / ", names);
            }

            var score = ScoreCandidate(title, artist, durationMs, candTitle, candArtist, candDurMs);
            if (score >= minThreshold && score > bestScore)
            {
                bestScore = score;
                bestId = id;
                bestCoverUrl = ExtractNetEaseCoverUrl(item);
            }
        }

        if (bestId == 0) return null;

        if (string.IsNullOrWhiteSpace(bestCoverUrl))
            bestCoverUrl = await FetchNetEaseDetailCoverAsync(bestId, ct).ConfigureAwait(false);

        var lyricUrl = $"https://music.163.com/api/song/lyric?id={bestId}&lv=1&tv=1&yv=1";
        using var lyricReq = new HttpRequestMessage(HttpMethod.Get, lyricUrl);
        lyricReq.Headers.Referrer = new Uri("https://music.163.com/");
        using var lyricRes = await directClient.SendAsync(lyricReq, ct).ConfigureAwait(false);
        if (!lyricRes.IsSuccessStatusCode) return null;

        var lyricJson = await lyricRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var lyricDoc = JsonDocument.Parse(lyricJson);

        string? lrc = null;
        if (lyricDoc.RootElement.TryGetProperty("lrc", out var lrcEl) &&
            lrcEl.ValueKind == JsonValueKind.Object &&
            lrcEl.TryGetProperty("lyric", out var lText))
        {
            lrc = lText.GetString();
        }

        string? tlyric = null;
        if (lyricDoc.RootElement.TryGetProperty("tlyric", out var tEl) &&
            tEl.ValueKind == JsonValueKind.Object &&
            tEl.TryGetProperty("lyric", out var tText))
        {
            tlyric = tText.GetString();
        }

        string? yrc = null;
        if (lyricDoc.RootElement.TryGetProperty("yrc", out var yEl) &&
            yEl.ValueKind == JsonValueKind.Object &&
            yEl.TryGetProperty("lyric", out var yText))
        {
            yrc = yText.GetString();
        }

        var parsedYrc = ParsedLyrics.ParseYrc(yrc, tlyric, "NetEase");
        if (parsedYrc is { HasSyncedLines: true })
        {
            parsedYrc.CoverUrl = bestCoverUrl;
            return parsedYrc;
        }

        var parsedNetEase = ParsedLyrics.Parse(lrc, tlyric, "NetEase");
        if (parsedNetEase is not null)
        {
            parsedNetEase.CoverUrl = bestCoverUrl;
            return parsedNetEase;
        }

        return !string.IsNullOrWhiteSpace(bestCoverUrl) ? new ParsedLyrics([], "NetEase") { CoverUrl = bestCoverUrl } : null;
    }

    private static string? ExtractNetEaseCoverUrl(JsonElement item)
    {
        string? raw = null;
        if (item.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
        {
            if (alb.TryGetProperty("picUrl", out var p1)) raw = p1.GetString();
            if (string.IsNullOrWhiteSpace(raw) && alb.TryGetProperty("artist", out var art) && art.TryGetProperty("img1v1Url", out var p2))
                raw = p2.GetString();
        }
        else if (item.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object && al.TryGetProperty("picUrl", out var p3))
        {
            raw = p3.GetString();
        }

        return NormalizeCoverUrl(raw, isNetEase: true);
    }

    private async Task<string?> FetchNetEaseDetailCoverAsync(long songId, CancellationToken ct)
    {
        try
        {
            var detailUrl = $"https://music.163.com/api/song/detail/?ids=[{songId}]";
            using var req = new HttpRequestMessage(HttpMethod.Get, detailUrl);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            using var res = await directClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;

            var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("songs", out var songs) &&
                songs.ValueKind == JsonValueKind.Array &&
                songs.GetArrayLength() > 0)
            {
                return ExtractNetEaseCoverUrl(songs[0]);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* ignore */ }
        return null;
    }

    private static string? NormalizeCoverUrl(string? raw, bool isNetEase = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        // Skip NetEase's default blank placeholder image
        if (isNetEase && raw.Contains("5639395138885805", StringComparison.Ordinal)) return null;
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw["http://".Length..];
        if (!raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (isNetEase && !raw.Contains("param=", StringComparison.OrdinalIgnoreCase))
            raw += raw.Contains('?') ? "&param=300y300" : "?param=300y300";
        return raw;
    }

    private async Task<ParsedLyrics?> FetchLrcLibAsync(string title, string artist, long durationMs, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        var url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
        var client = GetLrcLibClient();

        string json;
        try
        {
            using var res = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch when (!ct.IsCancellationRequested)
        {
            // Fallback to direct if proxy failed.
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var res = await directClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        string? bestSynced = null;
        int bestScore = int.MinValue;
        int minThreshold = string.IsNullOrWhiteSpace(artist) ? 30 : 40;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var synced = item.TryGetProperty("syncedLyrics", out var sEl) ? sEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(synced)) continue;

            var candTitle = item.TryGetProperty("trackName", out var tEl) ? tEl.GetString() ?? "" : "";
            var candArtist = item.TryGetProperty("artistName", out var aEl) ? aEl.GetString() ?? "" : "";
            var candDurMs = item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dSec)
                ? (long)(dSec * 1000)
                : 0;

            var score = ScoreCandidate(title, artist, durationMs, candTitle, candArtist, candDurMs);
            if (score >= minThreshold && score > bestScore)
            {
                bestScore = score;
                bestSynced = synced;
            }
        }

        return ParsedLyrics.Parse(bestSynced, null, "LRCLIB");
    }

    private async Task<ParsedLyrics?> FetchKuwoByIdAsync(string musicId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(musicId)) return null;

        var url = $"https://m.kuwo.cn/newh5/singles/songinfoandlrc?musicId={Uri.EscapeDataString(musicId)}&httpsStatus=1";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://m.kuwo.cn/");
        using var res = await directClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return null;

        var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataEl))
            return null;

        string? kuwoCover = null;
        if (dataEl.TryGetProperty("songinfo", out var songInfo) && songInfo.ValueKind == JsonValueKind.Object)
        {
            if (songInfo.TryGetProperty("pic", out var picEl)) kuwoCover = NormalizeCoverUrl(picEl.GetString());
            if (string.IsNullOrWhiteSpace(kuwoCover) && songInfo.TryGetProperty("albumpic", out var apEl))
                kuwoCover = NormalizeCoverUrl(apEl.GetString());
        }

        if (!dataEl.TryGetProperty("lrclist", out var listEl) ||
            listEl.ValueKind != JsonValueKind.Array)
            return !string.IsNullOrWhiteSpace(kuwoCover) ? new ParsedLyrics([], "Kuwo") { CoverUrl = kuwoCover } : null;

        var rawLines = new List<(long TimeMs, string Text)>();
        foreach (var item in listEl.EnumerateArray())
        {
            var text = item.TryGetProperty("lineLyric", out var txtEl) ? txtEl.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(text) || text == "//") continue;

            var timeStr = item.TryGetProperty("time", out var tEl) ? tEl.GetString() : null;
            if (!double.TryParse(timeStr, CultureInfo.InvariantCulture, out var sec) || sec < 0) continue;

            rawLines.Add(((long)Math.Round(sec * 1000.0), text));
        }

        if (rawLines.Count == 0) return null;

        rawLines.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));

        // Merge duplicate/near-identical timestamps (typically original + translation)
        var merged = new List<(long TimeMs, string Text, string? Translation)>(rawLines.Count);
        foreach (var (timeMs, text) in rawLines)
        {
            if (merged.Count > 0 && Math.Abs(merged[^1].TimeMs - timeMs) <= 150 && merged[^1].Translation is null)
            {
                merged[^1] = merged[^1] with { Translation = text };
            }
            else
            {
                merged.Add((timeMs, text, null));
            }
        }

        if (merged.Count == 0) return null;

        var lines = new List<LyricLine>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            var cur = merged[i];
            long endMs = i + 1 < merged.Count ? merged[i + 1].TimeMs : cur.TimeMs + 5000;
            if (endMs <= cur.TimeMs) endMs = cur.TimeMs + 3000;
            lines.Add(new LyricLine(cur.TimeMs, endMs, cur.Text, cur.Translation, null));
        }

        return new ParsedLyrics(lines, "Kuwo") { CoverUrl = kuwoCover };
    }

    private HttpClient GetLrcLibClient()
    {
        var cfg = proxyProvider();
        lock (proxyClientLock)
        {
            if (lrclibClient is not null && Equals(lastProxyConfig, cfg))
                return lrclibClient;

            lrclibClient?.Dispose();
            var proxy = LiveProxyHelper.CreateWebProxy(cfg);
            var handler = new SocketsHttpHandler
            {
                UseProxy = proxy is not null,
                Proxy = proxy,
            };
            var client = new HttpClient(handler) { Timeout = RequestTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Pulsar-EXTRA/1.3");
            lrclibClient = client;
            lastProxyConfig = cfg;
            return lrclibClient;
        }
    }

    internal static int ScoreCandidate(
        string queryTitle,
        string queryArtist,
        long expectedDurationMs,
        string candTitle,
        string candArtist,
        long candDurationMs)
    {
        var qTitle = NormalizeText(queryTitle);
        var cTitle = NormalizeText(candTitle);
        if (string.IsNullOrEmpty(qTitle) || string.IsNullOrEmpty(cTitle))
            return int.MinValue;

        int score = 0;
        var qStripped = NormalizeText(StripParenthetical(queryTitle));
        var cStripped = NormalizeText(StripParenthetical(candTitle));

        if (qTitle == cTitle) score += 100;
        else if (!string.IsNullOrEmpty(qStripped) && qStripped == cStripped) score += 85;
        else if (cTitle.Contains(qTitle, StringComparison.Ordinal) || qTitle.Contains(cTitle, StringComparison.Ordinal))
            score += 40;
        else if (!string.IsNullOrEmpty(qStripped) && (cStripped.Contains(qStripped, StringComparison.Ordinal) || qStripped.Contains(cStripped, StringComparison.Ordinal)))
            score += 30;
        else
            score -= 40;

        var qArtist = NormalizeText(queryArtist);
        var cArtist = NormalizeText(candArtist);
        if (!string.IsNullOrEmpty(qArtist) && !string.IsNullOrEmpty(cArtist))
        {
            if (qArtist == cArtist) score += 100;
            else if (cArtist.Contains(qArtist, StringComparison.Ordinal) || qArtist.Contains(cArtist, StringComparison.Ordinal))
                score += 50;
            else
                score -= 20;
        }

        if (expectedDurationMs > 0 && candDurationMs > 0)
        {
            var diff = Math.Abs(expectedDurationMs - candDurationMs);
            if (diff <= 3000) score += 60;
            else if (diff <= 8000) score += 25;
            else if (diff > 20000) score -= 40;
        }

        string[] noiseTags = ["原唱", "翻唱", "dj", "伴奏", "remix", "live"];
        foreach (var tag in noiseTags)
        {
            if (cTitle.Contains(tag, StringComparison.Ordinal) && !qTitle.Contains(tag, StringComparison.Ordinal))
                score -= 50;
        }

        return score;
    }

    private static string NormalizeText(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return MultiSpaceRegex().Replace(s.Trim().ToLowerInvariant(), " ");
    }

    private static string StripParenthetical(string s) =>
        ParentheticalRegex().Replace(s, string.Empty).Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\s*[\(\（][^\)\）]*[\)\）]")]
    private static partial Regex ParentheticalRegex();

    public void Dispose()
    {
        directClient.Dispose();
        lock (proxyClientLock)
        {
            lrclibClient?.Dispose();
            lrclibClient = null;
        }
    }
}
