using System;
using System.IO;

namespace Pulsar.Listening;

/// <summary>
/// Receives listening outputs from ApplicationCoordinator, then (possibly)
/// notifies users things have happened via in-game chat, if enabled in config.
/// </summary>
internal sealed class ListeningNotifier(Configuration config)
{
    internal void Notify(ListeningOutput output)
    {
        switch (output)
        {
            case ListeningOutput.NearbyBroadcastDetected(var track, var context):
                NotifyNearbyBroadcast(track, context);
                break;
            case ListeningOutput.SilentPlaybackStarted(var name, var reason):
                if (config.NotifyMutedPlayback)
                {
                    ChatNotifier.Information(
                        L.T("Muted Playback: ", "静音播放提醒："),
                        L.T($"{name} started playing, but {SilenceReason(reason)}.",
                            $"{name} 已开始播歌，但{SilenceReason(reason)}。"));
                }

                break;
            case ListeningOutput.TrackChanged(var track):
                if (config.NotifyListeningTrackChanged)
                {
                    ChatNotifier.Information(
                        L.T("Now Playing: ", "正在播放："),
                        L.T($"{track.SourceName} is now playing {TrackLabel(track)}.",
                            $"{track.SourceName} 正在播放 {TrackLabel(track)}。"));
                }

                break;
        }
    }

    private void NotifyNearbyBroadcast(ListeningTrack track, NearbyBroadcastContext context)
    {
        var label = TrackLabel(track);
        var (enabled, message) = context switch
        {
            NearbyBroadcastContext.CurrentlyBroadcasting => (
                config.NotifyNearbyBroadcasterWhileBroadcasting,
                L.T($"{track.SourceName} is playing {label} nearby, but you're currently broadcasting.",
                    $"附近的 {track.SourceName} 正在播放 {label}，但你当前正在播歌。")),
            NearbyBroadcastContext.AutoPlayOff => (
                config.NotifyNearbyBroadcasterAutoPlayOff,
                L.T($"{track.SourceName} is playing {label} nearby, but Auto-play is Off.",
                    $"附近的 {track.SourceName} 正在播放 {label}，但“自动收听”已关闭。")),
            NearbyBroadcastContext.Normal => (
                config.NotifyNearbyBroadcaster,
                L.T($"{track.SourceName} is playing {label}.",
                    $"附近的 {track.SourceName} 正在播放 {label}。")),
            _ => throw new ArgumentOutOfRangeException(nameof(context)),
        };

        if (enabled) ChatNotifier.Information(L.T("Nearby Broadcast: ", "附近播歌："), message);
    }

    private static string TrackLabel(ListeningTrack track)
    {
        if (track.Meta?.DisplayName is { Length: > 0 } displayName) return displayName;
        if (track.Meta?.OriginalFileName is { Length: > 0 } original) return original;
        return Path.GetFileName(track.FilePath);
    }

    private static string SilenceReason(ListeningSilenceReason reason) =>
        reason switch
        {
            ListeningSilenceReason.MasterMuted => L.T("your master listening volume is muted", "你的收听总音量已静音"),
            ListeningSilenceReason.PairMuted => L.T("their listening volume is muted", "该播主的独立音量已静音"),
            ListeningSilenceReason.MasterVolumeZero => L.T("your master listening volume is set to zero", "你的收听总音量为 0"),
            ListeningSilenceReason.PairVolumeZero => L.T("their listening volume is set to zero", "该播主的独立音量为 0"),
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
}
