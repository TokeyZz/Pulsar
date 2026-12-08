using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Pulsar.AudioHost.Capture;

internal sealed record LyricLine(
    long TimeMs,
    long EndTimeMs,
    string Text,
    string? Translation = null,
    string? WordTimings = null);

internal sealed partial class ParsedLyrics
{
    private readonly List<LyricLine> lines;

    public string Source { get; }
    public bool HasSyncedLines => lines.Count > 0;
    public IReadOnlyList<LyricLine> Lines => lines;
    public string? CoverUrl { get; set; }

    public ParsedLyrics(IReadOnlyList<LyricLine> lines, string source)
    {
        this.lines = lines as List<LyricLine> ?? [.. lines];
        Source = source;
    }

    public (string? Line, string? Translation, string? NextLine, long LineStartMs, long LineEndMs, string? WordTimings) GetLineAt(long positionMs)
    {
        if (lines.Count == 0)
            return (null, null, null, 0, 0, null);

        var idx = FindLastIndexAtOrBefore(positionMs);
        if (idx < 0)
        {
            var firstNonEmpty = FindNextNonEmpty(0);
            return (null, null, firstNonEmpty?.Text, 0, 0, null);
        }

        var current = lines[idx];
        var next = FindNextNonEmpty(idx + 1);
        if (string.IsNullOrWhiteSpace(current.Text))
            return (null, null, next?.Text, 0, 0, null);

        return (current.Text, current.Translation, next?.Text, current.TimeMs, current.EndTimeMs, current.WordTimings);
    }

    private int FindLastIndexAtOrBefore(long positionMs)
    {
        int lo = 0;
        int hi = lines.Count - 1;
        int best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (lines[mid].TimeMs <= positionMs)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    private LyricLine? FindNextNonEmpty(int startIndex)
    {
        for (int i = startIndex; i < lines.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(lines[i].Text))
                return lines[i];
        }
        return null;
    }

    public static ParsedLyrics? Parse(string? rawLrc, string? rawTranslation, string source)
    {
        if (string.IsNullOrWhiteSpace(rawLrc)) return null;

        var primary = ParseRawLrc(rawLrc, filterSlashPlaceholder: false);
        if (primary.Count == 0) return null;

        var trans = string.IsNullOrWhiteSpace(rawTranslation)
            ? []
            : ParseRawLrc(rawTranslation, filterSlashPlaceholder: true);

        return BuildParsedLyrics(primary, trans, source);
    }

    public static ParsedLyrics? ParseYrc(string? rawYrc, string? rawTranslation, string source)
    {
        if (string.IsNullOrWhiteSpace(rawYrc)) return null;

        var primary = new List<LyricLine>();
        var rawLines = rawYrc.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var textSb = new StringBuilder();
        var timingSb = new StringBuilder();

        foreach (var rawLine in rawLines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('{')) continue;

            var lineMatch = YrcLineRegex().Match(line);
            if (!lineMatch.Success) continue;

            if (!long.TryParse(lineMatch.Groups[1].Value, out var lineStart) ||
                !long.TryParse(lineMatch.Groups[2].Value, out var lineDur))
                continue;

            if (lineStart == 0 && lineDur == 0) continue;

            var body = lineMatch.Groups[3].Value;
            var wordMatches = YrcWordRegex().Matches(body);
            if (wordMatches.Count == 0) continue;

            textSb.Clear();
            timingSb.Clear();

            foreach (Match wm in wordMatches)
            {
                if (!long.TryParse(wm.Groups[1].Value, out var wordStart) ||
                    !long.TryParse(wm.Groups[2].Value, out var wordDur))
                    continue;

                var tokenText = WebUtility.HtmlDecode(wm.Groups[3].Value);
                if (string.IsNullOrEmpty(tokenText)) continue;

                var relStart = Math.Max(0, wordStart - lineStart);
                var dur = Math.Max(1, wordDur);
                if (timingSb.Length > 0) timingSb.Append('|');
                timingSb.Append(relStart).Append(':').Append(dur).Append(':').Append(tokenText.Length);
                textSb.Append(tokenText);
            }

            var fullText = textSb.ToString();
            if (string.IsNullOrWhiteSpace(fullText)) continue;

            var endMs = lineStart + Math.Max(300, lineDur);
            primary.Add(new LyricLine(lineStart, endMs, fullText, WordTimings: timingSb.ToString()));
        }

        if (primary.Count == 0) return null;

        primary.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        var trans = string.IsNullOrWhiteSpace(rawTranslation)
            ? []
            : ParseRawLrc(rawTranslation, filterSlashPlaceholder: true);

        return BuildParsedLyrics(primary, trans, source, computeEndTimesFromGaps: false);
    }

    public static ParsedLyrics? ParseQrc(string? rawQrc, string? rawTranslation, string source)
    {
        if (string.IsNullOrWhiteSpace(rawQrc)) return null;

        var primary = new List<LyricLine>();
        var rawLines = rawQrc.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var textSb = new StringBuilder();
        var timingSb = new StringBuilder();

        foreach (var rawLine in rawLines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var lineMatch = YrcLineRegex().Match(line);
            if (!lineMatch.Success) continue;

            if (!long.TryParse(lineMatch.Groups[1].Value, out var lineStart) ||
                !long.TryParse(lineMatch.Groups[2].Value, out var lineDur))
                continue;

            if (lineStart == 0 && lineDur == 0) continue;

            var body = lineMatch.Groups[3].Value;
            var wordMatches = QrcWordRegex().Matches(body);
            if (wordMatches.Count == 0) continue;

            textSb.Clear();
            timingSb.Clear();

            foreach (Match wm in wordMatches)
            {
                var tokenText = WebUtility.HtmlDecode(wm.Groups[1].Value);
                if (string.IsNullOrEmpty(tokenText)) continue;

                if (!long.TryParse(wm.Groups[2].Value, out var wordStart) ||
                    !long.TryParse(wm.Groups[3].Value, out var wordDur))
                    continue;

                var relStart = Math.Max(0, wordStart - lineStart);
                var dur = Math.Max(1, wordDur);
                if (timingSb.Length > 0) timingSb.Append('|');
                timingSb.Append(relStart).Append(':').Append(dur).Append(':').Append(tokenText.Length);
                textSb.Append(tokenText);
            }

            var fullText = textSb.ToString();
            if (string.IsNullOrWhiteSpace(fullText)) continue;

            var endMs = lineStart + Math.Max(300, lineDur);
            primary.Add(new LyricLine(lineStart, endMs, fullText, WordTimings: timingSb.ToString()));
        }

        if (primary.Count == 0) return null;

        primary.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        var trans = string.IsNullOrWhiteSpace(rawTranslation)
            ? []
            : ParseRawLrc(rawTranslation, filterSlashPlaceholder: true);

        return BuildParsedLyrics(primary, trans, source, computeEndTimesFromGaps: false);
    }

    private static ParsedLyrics BuildParsedLyrics(
        List<LyricLine> primary,
        List<LyricLine> trans,
        string source,
        bool computeEndTimesFromGaps = true)
    {
        var result = new List<LyricLine>(primary.Count);
        for (int i = 0; i < primary.Count; i++)
        {
            var item = primary[i];
            var endMs = item.EndTimeMs;

            if (computeEndTimesFromGaps)
            {
                if (i + 1 < primary.Count)
                {
                    var gap = primary[i + 1].TimeMs - item.TimeMs;
                    endMs = gap <= 15_000 ? primary[i + 1].TimeMs : item.TimeMs + 8_000;
                    endMs = Math.Max(endMs, item.TimeMs + 300);
                }
                else
                {
                    endMs = item.TimeMs + 5_000;
                }
            }

            string? matchedTrans = null;
            if (trans.Count > 0 && !string.IsNullOrWhiteSpace(item.Text))
                matchedTrans = FindClosestTranslation(trans, item.TimeMs);

            result.Add(item with { EndTimeMs = endMs, Translation = matchedTrans });
        }

        return new ParsedLyrics(result, source);
    }

    private static string? FindClosestTranslation(List<LyricLine> trans, long targetMs)
    {
        int lo = 0;
        int hi = trans.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (trans[mid].TimeMs < targetMs) lo = mid + 1;
            else hi = mid - 1;
        }

        LyricLine? best = null;
        long bestDiff = 251; // +/- 250ms window

        for (int i = Math.Max(0, lo - 1); i <= Math.Min(trans.Count - 1, lo); i++)
        {
            if (string.IsNullOrWhiteSpace(trans[i].Text)) continue;
            var diff = Math.Abs(trans[i].TimeMs - targetMs);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = trans[i];
            }
        }

        return best?.Text;
    }

    private static List<LyricLine> ParseRawLrc(string raw, bool filterSlashPlaceholder)
    {
        var result = new List<LyricLine>();
        long globalOffsetMs = 0;

        var rawLines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var rawLine in rawLines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var offsetMatch = OffsetTagRegex().Match(line);
            if (offsetMatch.Success && long.TryParse(offsetMatch.Groups[1].Value, out var parsedOffset))
            {
                globalOffsetMs = parsedOffset;
                continue;
            }

            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0) continue;

            var text = TimestampRegex().Replace(line, string.Empty).Trim();
            text = WebUtility.HtmlDecode(text).Trim();

            if (filterSlashPlaceholder && (text == "//" || string.IsNullOrWhiteSpace(text)))
                continue;

            foreach (Match m in matches)
            {
                if (!long.TryParse(m.Groups[1].Value, out var minutes) ||
                    !long.TryParse(m.Groups[2].Value, out var seconds))
                    continue;

                long msPart = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].Value;
                    if (long.TryParse(frac, out var rawFrac))
                    {
                        msPart = frac.Length switch
                        {
                            1 => rawFrac * 100,
                            2 => rawFrac * 10,
                            _ => long.Parse(frac[..Math.Min(3, frac.Length)]),
                        };
                    }
                }

                var timeMs = Math.Max(0, (minutes * 60_000) + (seconds * 1000) + msPart - globalOffsetMs);
                result.Add(new LyricLine(timeMs, timeMs + 3000, text));
            }
        }

        if (result.Count == 0) return result;

        result.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));

        // Deduplicate identical timestamps: keep the latest non-empty text (or latest if all empty).
        var deduped = new List<LyricLine>(result.Count);
        foreach (var item in result)
        {
            if (deduped.Count > 0 && deduped[^1].TimeMs == item.TimeMs)
            {
                if (!string.IsNullOrWhiteSpace(item.Text) || string.IsNullOrWhiteSpace(deduped[^1].Text))
                    deduped[^1] = item;
            }
            else
            {
                deduped.Add(item);
            }
        }

        return deduped;
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"^\[offset:\s*([+-]?\d+)\s*\]$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTagRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex YrcLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+),\d+\)([^\(]*)")]
    private static partial Regex YrcWordRegex();

    [GeneratedRegex(@"(.+?)\((\d+),(\d+)\)")]
    private static partial Regex QrcWordRegex();
}
