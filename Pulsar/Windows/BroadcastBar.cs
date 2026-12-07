using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using NAudio.Wave;
using Pulsar.Broadcast;
using Pulsar.Broadcast.Beefweb;
using Pulsar.Broadcast.LiveCapture;
using Pulsar.Broadcast.Local;

namespace Pulsar.Windows;

internal sealed class BroadcastBar(Plugin plugin, UiTheme theme)
    : ControlBar("Pulsar Broadcast###pulsar-broadcast-bar", plugin, MainTab.Broadcast)
{
    private static readonly Vector4 LiveColor = new(0.78f, 0.22f, 0.22f, 1f);
    private static readonly Vector4 PendingColor = new(0.75f, 0.55f, 0.15f, 1f);

    private readonly SeekDrag seek = new();

    private BroadcastMode Mode => Plugin.Configuration.BroadcastMode;

    public override bool DrawConditions()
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

    protected override void DrawBar()
    {
        if (Plugin.Broadcast is not { } broadcast) return;

        if (Mode == BroadcastMode.LiveCapture)
        {
            DrawOnAir(broadcast);
            ImGui.SameLine();
            DrawLiveCaptureTrack(broadcast.ActiveLiveCapture);
        }
        else if (Mode == BroadcastMode.Beefweb)
        {
            var watcher = broadcast.ActiveBeefweb;
            if (watcher is not null)
            {
                BroadcastTab.DrawTransport(watcher);
                ImGui.SameLine();
            }

            DrawOnAir(broadcast);
            ImGui.SameLine();
            DrawBeefwebTrack(watcher);
        }
        else
        {
            var player = broadcast.ActiveLocalSource;
            if (player is not null)
            {
                BroadcastTab.DrawTransport(player);
                ImGui.SameLine();
                DrawMonitor(player);
                ImGui.SameLine();
            }

            DrawOnAir(broadcast);
            ImGui.SameLine();
            DrawLocalTrack(player);
        }
    }

    private void DrawMonitor(LocalSource player)
    {
        var monitor = Plugin.Monitor;
        monitor.Sync(player);

        if (UiUtil.IconButton("monitor", monitor.Muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                              L.T(
                                  $"Monitor volume\nRight-click to {(monitor.Muted ? "unmute" : "mute")}",
                                  $"监听音量\n右键点击{(monitor.Muted ? "取消静音" : "静音")}")))
            ImGui.OpenPopup("monitor-volume");
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) // right click mute! yay convenience
            monitor.ToggleMute(player);

        using var opaque = Opaque();
        ImGui.SetNextWindowSize(new Vector2(260f * ImGuiHelpers.GlobalScale, 0f));
        if (!ImGui.BeginPopup("monitor-volume")) return;
        BroadcastTab.DrawMonitorVolume(monitor, player);
        ImGui.EndPopup();
    }

    private static void DrawOnAir(BroadcastManager broadcast)
    {
        var status = broadcast.BroadcastStatus;
        var onAir = broadcast.OnAir;
        Vector4? color = status.Phase switch
        {
            BroadcastPhase.OffAir => null,
            BroadcastPhase.Live => LiveColor,
            _ => PendingColor,
        };

        var label = L.T("ON AIR", onAir ? "播歌中" : "开播");
        bool pressed;
        if (color is { } c)
        {
            using var colors = ImRaii.PushColor(ImGuiCol.Button, c)
                                     .Push(ImGuiCol.ButtonHovered, c with { W = 0.85f })
                                     .Push(ImGuiCol.ButtonActive, c with { W = 0.7f });
            pressed = ImGui.Button($"{label}##onair");
        }
        else
        {
            using var dim = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
            pressed = ImGui.Button($"{label}##onair");
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T(
                $"{BroadcastTab.StatusText(status)}\nClick to go {(onAir ? "off" : "on")} air.",
                $"{BroadcastTab.StatusText(status)}\n点击{(onAir ? "停止" : "开始")}播歌。"));
        if (pressed) broadcast.SetOnAir(!onAir);
    }

    private void DrawLiveCaptureTrack(LiveCaptureSource? source)
    {
        var width = ImGui.GetContentRegionAvail().X;
        if (source is null)
        {
            var empty = 0f;
            UiUtil.TrackBox(theme, "##track", width, L.T("Live Capture idle", "实时内录未启动"), null, ref empty, 0f, false, false);
            return;
        }

        var st = source.HostStatus;
        var smtc = source.CurrentSmtcTrack;
        var title = !string.IsNullOrWhiteSpace(smtc?.DisplayName)
                        ? smtc.DisplayName
                        : !string.IsNullOrEmpty(st.CapturedProcessName)
                            ? st.CapturedProcessName
                            : L.T("Live Capture", "实时内录");

        var trailing = st.State switch
        {
            "Streaming" => L.T("LIVE", "直播中"),
            "Hibernating" => L.T("Hibernating", "静音休眠"),
            "Connecting" => L.T("Connecting...", "连接中..."),
            "Reconnecting" => L.T("Reconnecting...", "重连中..."),
            "Conflict" => L.T("Switching...", "切换中..."),
            "Error" => L.T("Error", "出错"),
            _ => L.T("Idle", "未启动"),
        };

        var lyric = st.CurrentLyric;
        if (st.Active && lyric is { DurationMs: > 0 })
        {
            var curMs = Math.Clamp(
                lyric.PositionMs + (lyric.IsPlaying ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lyric.TimestampUnixMs) : 0),
                0,
                lyric.DurationMs);
            var curSec = (float)(curMs / 1000.0);
            var totalSec = (float)(lyric.DurationMs / 1000.0);
            var timeStr = $"{UiUtil.FormatTime(TimeSpan.FromMilliseconds(curMs))} / {UiUtil.FormatTime(TimeSpan.FromMilliseconds(lyric.DurationMs))}";
            var liveTrailing = st.State == "Streaming"
                                   ? $"{timeStr} · {(lyric.IsPlaying ? trailing : L.T("Paused", "已暂停"))}"
                                   : $"{timeStr} · {trailing}";
            UiUtil.TrackBox(theme, "##track", width, title, liveTrailing, ref curSec, totalSec, st.State == "Streaming" && lyric.IsPlaying, false);
            return;
        }

        var meter = st.Active && st.PeakLevel > 0.0002f ? Math.Clamp(MathF.Pow(st.PeakLevel, 0.45f), 0f, 1f) : 0f;
        UiUtil.TrackBox(theme, "##track", width, title, trailing, ref meter, 1f, st.State == "Streaming", false);
    }

    private void DrawLocalTrack(LocalSource? player)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var loaded = player?.State is PlaybackState.Playing or PlaybackState.Paused;
        var name = loaded && player!.CurrentTrack is { } track ? track.DisplayName : L.T("Not playing", "未在播放");

        if (!loaded || player!.Position is not { } pos || pos.Total <= TimeSpan.Zero)
        {
            seek.Reset();
            var empty = 0f;
            UiUtil.TrackBox(theme, "##track", width, name, null, ref empty, 0f, false, false);
            return;
        }

        var shown = TimeSpan.FromSeconds(seek.Track((float)pos.Current.TotalSeconds));
        var r = UiUtil.TrackBox(theme, "##track", width, name,
                                $"{UiUtil.FormatTime(shown)} / {UiUtil.FormatTime(pos.Total)}", ref seek.Value,
                                (float)pos.Total.TotalSeconds, player.State == PlaybackState.Playing, true);
        if (seek.Apply(r) is { } target)
            player.Seek(TimeSpan.FromSeconds(target));
    }

    private void DrawBeefwebTrack(Watcher? watcher)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var value = 0f;
        var max = 0f;

        if (watcher?.Status.Unsyncable is { } uns)
        {
            UiUtil.TrackBox(theme, "##track", width,
                            L.T($"Can't sync '{uns.Track}'", $"无法同步“{uns.Track}”"), null, ref value, max, false, false);
            return;
        }

        if (watcher?.Current is not { } snap)
        {
            UiUtil.TrackBox(theme, "##track", width, L.T("Not playing", "未在播放"), null, ref value, max, false, false);
            return;
        }

        var name = !string.IsNullOrEmpty(snap.Meta.DisplayName) ? snap.Meta.DisplayName : Path.GetFileName(snap.FilePath);
        string? trailing = null;
        var total = TimeSpan.FromMilliseconds(snap.Meta.DurationMs);
        if (total > TimeSpan.Zero)
        {
            var elapsed = snap.Position + (snap.IsPlaying ? DateTimeOffset.UtcNow - snap.AsOf : TimeSpan.Zero);
            if (elapsed > total) elapsed = total;
            value = (float)elapsed.TotalSeconds;
            max = (float)total.TotalSeconds;
            trailing = $"{UiUtil.FormatTime(elapsed)} / {UiUtil.FormatTime(total)}";
        }

        UiUtil.TrackBox(theme, "##track", width, name, trailing, ref value, max, snap.IsPlaying, false);
    }
}
