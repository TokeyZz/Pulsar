using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using NAudio.Wave;
using Pulsar.Broadcast;
using Pulsar.Broadcast.Beefweb;
using Pulsar.Broadcast.LiveCapture;
using Pulsar.Broadcast.Local;

namespace Pulsar.Windows;

internal sealed class BroadcastBar(Plugin plugin, UiTheme theme)
    : ControlBar("Pulsar Broadcast###pulsar-broadcast-bar", plugin, theme, MainTab.Broadcast)
{
    private BroadcastMode Mode => Plugin.Configuration.BroadcastMode;

    // Small per-bar string caches to avoid 60~144Hz per-frame string allocations.
    private string? cachedRawLyricLine;
    private string cachedTrimmedLyricLine = string.Empty;
    private string? cachedProcName;
    private int cachedBitrate;
    private string cachedProcSubtitle = string.Empty;
    private string? cachedSleepTimeStr;
    private string? cachedSleepTag;
    private string cachedSleepTrailing = string.Empty;
    private string? cachedOnAirStatus;
    private bool cachedOnAirFlag;
    private bool cachedOnAirZh;
    private string cachedOnAirTip = string.Empty;

    protected override bool ShouldShow()
    {
        var mode = Plugin.Configuration.BroadcastBarVisibility;
        if (mode == BroadcastBarMode.Never || Plugin.Broadcast is not { } broadcast) return false;
        if (mode == BroadcastBarMode.Always || broadcast.OnAir) return true;
        return Mode switch
        {
            BroadcastMode.Beefweb => broadcast.ActiveBeefweb is { Status.Connected: true, Current: not null },
            BroadcastMode.LiveCapture => broadcast.ActiveLiveCapture is { HostStatus.Active: true },
            _ => broadcast.ActiveLocalSource?.State is PlaybackState.Playing or PlaybackState.Paused,
        };
    }

    protected override ControlBarModel BuildModel()
    {
        if (Plugin.Broadcast is not { } broadcast)
            return new ControlBarModel(L.T("Broadcast idle", "播歌未就绪"), null, null, 0f, false, false, 0f, Theme.Neutral, default);

        var onAir = broadcast.OnAir;
        var status = broadcast.BroadcastStatus;

        if (Mode == BroadcastMode.LiveCapture)
        {
            var src = broadcast.ActiveLiveCapture;
            if (src is null)
                return new ControlBarModel(L.T("Live Capture idle", "实时内录待机"), L.T("Click to start broadcasting", "点击右侧开播"),
                                           null, 0f, false, onAir, 0f, Theme.Neutral, default);

            var st = src.HostStatus;
            var smtc = src.CurrentSmtcTrack;
            var lyric = st.CurrentLyric;
            var title = !string.IsNullOrWhiteSpace(smtc?.DisplayName)
                            ? smtc.DisplayName
                            : !string.IsNullOrEmpty(st.CapturedProcessName)
                                ? st.CapturedProcessName
                                : L.T("Live Capture", "实时内录");

            var stateTag = st.State switch
            {
                "Streaming" => L.T("LIVE", "直播中"),
                "Hibernating" => L.T("Sleep", "静音休眠"),
                "Connecting" => L.T("Connecting", "连接中"),
                "Reconnecting" => L.T("Reconnecting", "重连中"),
                "Conflict" => L.T("Switching", "切房中"),
                "Error" => L.T("Error", "出错"),
                _ => L.T("Idle", "未启动"),
            };

            var stateCol = !onAir ? Theme.Neutral
                : st.State == "Hibernating" ? Theme.Info
                : st.State == "Streaming" ? Theme.Accent
                : st.State == "Error" ? Theme.Danger
                : Theme.Warning;

            var level = st.Active && st.PeakLevel > 0.0002f ? Math.Clamp(MathF.Pow(st.PeakLevel, 0.45f), 0f, 1f) : 0f;
            var playing = st.State == "Streaming" && (level > 0.01f || smtc is { IsPlaying: true });

            var progress = level;
            var trailing = stateTag;
            if (st.Active && lyric is { DurationMs: > 0 })
            {
                var curMs = Math.Clamp(
                    lyric.PositionMs + (lyric.IsPlaying ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lyric.TimestampUnixMs) : 0),
                    0, lyric.DurationMs);
                progress = (float)(curMs / (double)lyric.DurationMs);
                var timeStr = UiUtil.FormatTimePairMs(curMs, lyric.DurationMs);
                if (st.State == "Hibernating")
                {
                    if (!ReferenceEquals(timeStr, cachedSleepTimeStr) || !ReferenceEquals(stateTag, cachedSleepTag))
                    {
                        cachedSleepTimeStr = timeStr;
                        cachedSleepTag = stateTag;
                        cachedSleepTrailing = $"{timeStr} · {stateTag}";
                    }
                    trailing = cachedSleepTrailing;
                }
                else
                {
                    trailing = timeStr;
                }
                playing = st.State == "Streaming" && lyric.IsPlaying;
            }

            var rawLine = lyric?.Line;
            var hasLyricLine = !string.IsNullOrWhiteSpace(rawLine);
            string subtitle;
            if (hasLyricLine)
            {
                if (!ReferenceEquals(rawLine, cachedRawLyricLine))
                {
                    cachedRawLyricLine = rawLine;
                    cachedTrimmedLyricLine = rawLine!.Trim();
                }
                subtitle = cachedTrimmedLyricLine;
            }
            else if (!string.IsNullOrEmpty(st.CapturedProcessName))
            {
                if (!string.Equals(st.CapturedProcessName, cachedProcName, StringComparison.Ordinal) || st.BitrateKbps != cachedBitrate)
                {
                    cachedProcName = st.CapturedProcessName;
                    cachedBitrate = st.BitrateKbps;
                    cachedProcSubtitle = $"{st.CapturedProcessName} · Opus {st.BitrateKbps}k";
                }
                subtitle = cachedProcSubtitle;
            }
            else
            {
                subtitle = stateTag;
            }
            var lyricProgress = hasLyricLine ? OverheadLyricsOverlay.ComputeLineProgressNormalized(lyric) : -1f;

            var cover = Theme.Covers.GetOrFetch(st.SmtcCoverPath, lyric?.CoverUrl);
            return new ControlBarModel(title, subtitle, trailing, progress, playing, onAir, level, stateCol, cover,
                                       LyricProgress: lyricProgress);
        }

        if (Mode == BroadcastMode.Beefweb)
        {
            var watcher = broadcast.ActiveBeefweb;
            if (watcher?.Status.Unsyncable is { } uns)
                return new ControlBarModel(L.T($"Can't sync '{uns.Track}'", $"无法同步“{uns.Track}”"), "Beefweb",
                                           L.T("Unsyncable", "不可同步"), 0f, false, onAir, 0f, Theme.Warning, default);

            if (watcher?.Current is not { } snap)
                return new ControlBarModel(L.T("Beefweb standby", "Beefweb 未播放"), "Beefweb",
                                           null, 0f, false, onAir, 0f, Theme.Neutral, default);

            var name = !string.IsNullOrEmpty(snap.Meta.DisplayName) ? snap.Meta.DisplayName : Path.GetFileName(snap.FilePath);
            var total = TimeSpan.FromMilliseconds(snap.Meta.DurationMs);
            var frac = 0f;
            string? trailing = null;
            if (total > TimeSpan.Zero)
            {
                var elapsed = snap.Position + (snap.IsPlaying ? DateTimeOffset.UtcNow - snap.AsOf : TimeSpan.Zero);
                if (elapsed > total) elapsed = total;
                frac = (float)(elapsed / total);
                trailing = UiUtil.FormatTimePair(elapsed, total);
            }

            var col = onAir ? Theme.Accent : Theme.Neutral;
            return new ControlBarModel(name, snap.IsPlaying ? "Beefweb · Playing" : "Beefweb · Paused",
                                       trailing, frac, snap.IsPlaying, onAir, snap.IsPlaying ? 0.5f : 0f, col, default);
        }

        var player = broadcast.ActiveLocalSource;
        var loaded = player?.State is PlaybackState.Playing or PlaybackState.Paused;
        var trackName = loaded && player!.CurrentTrack is { } track ? track.DisplayName : L.T("Not playing", "未在播放");
        var localPlaying = player?.State == PlaybackState.Playing;
        var localFrac = 0f;
        string? localTime = null;
        Action<float>? onSeek = null;

        if (loaded && player!.Position is { } pos && pos.Total > TimeSpan.Zero)
        {
            localFrac = Math.Clamp((float)(pos.Current / pos.Total), 0f, 1f);
            localTime = UiUtil.FormatTimePair(pos.Current, pos.Total);
            var totalSec = pos.Total.TotalSeconds;
            onSeek = f => player.Seek(TimeSpan.FromSeconds(f * totalSec));
        }

        var localCol = onAir ? (status.Phase == BroadcastPhase.Live ? Theme.Accent : Theme.Warning) : Theme.Neutral;
        return new ControlBarModel(trackName, localPlaying ? L.T("Local Queue · Playing", "本地队列 · 播放中") : L.T("Local Queue", "本地队列"),
                                   localTime, localFrac, localPlaying, onAir, localPlaying ? 0.5f : 0f, localCol, default,
                                   Seekable: onSeek is not null, OnSeek: onSeek);
    }

    protected override float DrawActionControls(float rightX, float centerY, float btnSize, float hoverAlpha, ControlBarModel model)
    {
        if (Plugin.Broadcast is not { } broadcast) return 0f;

        var s = ImGuiHelpers.GlobalScale;
        var gap = 4f * s;
        var cursorX = rightX;
        var topY = centerY - (btnSize * 0.5f);

        // 1. Always-reachable ON AIR toggle ghost/pill button (subtle live dot when idle, full circular toggle on hover)
        var onAir = broadcast.OnAir;
        var liveSt = Mode == BroadcastMode.LiveCapture ? broadcast.ActiveLiveCapture?.HostStatus : null;
        var btnCol = !onAir ? Theme.TextSecondary
            : liveSt?.State == "Hibernating" ? Theme.Info
            : broadcast.BroadcastStatus.Phase == BroadcastPhase.Live ? Theme.Danger
            : Theme.Warning;
        var onAirAlpha = BarStyle == ControlBarStyle.UltraCompact
                             ? hoverAlpha
                             : (onAir ? 0.65f + (0.35f * hoverAlpha) : 0.38f + (0.62f * hoverAlpha));

        if (onAirAlpha > 0.03f)
        {
            cursorX -= btnSize;
            var statusStr = BroadcastTab.StatusText(broadcast.BroadcastStatus);
            var isZh = L.IsChinese;
            if (!string.Equals(statusStr, cachedOnAirStatus, StringComparison.Ordinal) ||
                onAir != cachedOnAirFlag || isZh != cachedOnAirZh)
            {
                cachedOnAirStatus = statusStr;
                cachedOnAirFlag = onAir;
                cachedOnAirZh = isZh;
                cachedOnAirTip = isZh
                                     ? $"{statusStr}\n点击{(onAir ? "停止" : "开始")}播歌。"
                                     : $"{statusStr}\nClick to go {(onAir ? "off" : "on")} air.";
            }
            if (UiWidgets.GhostIconButton(Theme, "bbar_onair",
                                          onAir ? FontAwesomeIcon.BroadcastTower : FontAwesomeIcon.PowerOff,
                                          cachedOnAirTip, new Vector2(cursorX, topY), btnSize,
                                          btnCol, onAirAlpha, filledPill: onAir && hoverAlpha > 0.25f))
                broadcast.SetOnAir(!onAir);
            cursorX -= gap;
        }

        // 2. Hover-reveal transport & monitor buttons for Local / Beefweb
        if (hoverAlpha > 0.05f)
        {
            if (Mode == BroadcastMode.Beefweb && broadcast.ActiveBeefweb is { Status.Connected: true } watcher)
            {
                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_bwnext", FontAwesomeIcon.Forward, L.T("Next", "下一首"),
                                              new Vector2(cursorX, topY), btnSize, opacity: hoverAlpha))
                    watcher.Next();
                cursorX -= gap;

                var playing = watcher.Current is { IsPlaying: true };
                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_bwplay", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                                              playing ? L.T("Pause", "暂停") : L.T("Play", "播放"),
                                              new Vector2(cursorX, topY), btnSize, Theme.TextPrimary, hoverAlpha))
                    watcher.TogglePlay();
                cursorX -= gap;

                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_bwprev", FontAwesomeIcon.Backward, L.T("Previous", "上一首"),
                                              new Vector2(cursorX, topY), btnSize, opacity: hoverAlpha))
                    watcher.Previous();
                cursorX -= gap;
            }
            else if (Mode is BroadcastMode.Folder or BroadcastMode.Mod && broadcast.ActiveLocalSource is { } player)
            {
                var monitor = Plugin.Monitor;
                monitor.Sync(player);

                cursorX -= btnSize;
                var monTip = monitor.Muted
                                 ? L.T("Monitor volume\nRight-click to unmute", "监听音量\n右键点击取消静音")
                                 : L.T("Monitor volume\nRight-click to mute", "监听音量\n右键点击静音");
                if (UiWidgets.GhostIconButton(Theme, "bbar_mon",
                                              monitor.Muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                                              monTip,
                                              new Vector2(cursorX, topY), btnSize,
                                              monitor.Muted ? Theme.Danger : null, hoverAlpha))
                    ImGui.OpenPopup("monitor-volume");
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    monitor.ToggleMute(player);
                cursorX -= gap;

                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_next", FontAwesomeIcon.Forward, L.T("Next", "下一首"),
                                              new Vector2(cursorX, topY), btnSize, opacity: hoverAlpha))
                    player.Next();
                cursorX -= gap;

                var playing = player.State == PlaybackState.Playing;
                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_play", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                                              playing ? L.T("Pause", "暂停") : L.T("Play", "播放"),
                                              new Vector2(cursorX, topY), btnSize, Theme.TextPrimary, hoverAlpha))
                {
                    if (playing) player.Pause();
                    else if (player.State == PlaybackState.Paused) player.Resume();
                    else player.Play();
                }
                cursorX -= gap;

                cursorX -= btnSize;
                if (UiWidgets.GhostIconButton(Theme, "bbar_prev", FontAwesomeIcon.Backward, L.T("Previous", "上一首"),
                                              new Vector2(cursorX, topY), btnSize, opacity: hoverAlpha))
                    player.Prev();
                cursorX -= gap;
            }
        }

        return MathF.Max(0f, rightX - cursorX);
    }

    protected override void DrawPopups()
    {
        if (Plugin.Broadcast?.ActiveLocalSource is not { } player) return;
        using var opaque = Opaque();
        ImGui.SetNextWindowSize(new Vector2(260f * ImGuiHelpers.GlobalScale, 0f));
        if (!ImGui.BeginPopup("monitor-volume")) return;
        BroadcastTab.DrawMonitorVolume(Theme, Plugin.Monitor, player);
        ImGui.EndPopup();
    }
}
