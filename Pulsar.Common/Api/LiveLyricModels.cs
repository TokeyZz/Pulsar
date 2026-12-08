using PolyType;

namespace Pulsar.Common.Api;

[GenerateShape]
public partial record LiveLyricSnapshot(
    string? TrackTitle,
    string? TrackArtist,
    string? Line,
    string? Translation,
    string? NextLine,
    long PositionMs,
    long DurationMs,
    bool IsPlaying,
    long TimestampUnixMs,
    string? Source = null,
    bool HasSyncedLyrics = false,
    bool HasTimeline = false,
    int OffsetMs = 0,
    long LineStartMs = 0,
    long LineEndMs = 0,
    string? WordTimings = null,
    string? CoverUrl = null);
