using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Pulsar.Common.Api;
using Pulsar.Listening;

namespace Pulsar.Windows;

/// <summary>
/// Floating bar for whoever you're listening to. When it shows is up to
/// <see cref="Configuration.ListeningBarVisibility"/>.
/// </summary>
internal sealed class ListeningBar(Plugin plugin, UiTheme theme)
    : ControlBar("Pulsar Listening###pulsar-listening-bar", plugin, theme, MainTab.Listening)
{
    internal static readonly ListeningBarMode[] BarModes =
    [
        ListeningBarMode.WhileAnyonePlaying,
        ListeningBarMode.WhileListening,
        ListeningBarMode.Always,
        ListeningBarMode.Never,
    ];

    protected override bool ShouldShow()
    {
        if (Plugin.Listening is not { } listening) return false;
        return Plugin.Configuration.ListeningBarVisibility switch
        {
            ListeningBarMode.Never => false,
            ListeningBarMode.Always => true,
            ListeningBarMode.WhileListening => ListeningUi.ActiveSource(listening.View) is not null,
            _ => listening.View.Count > 0,
        };
    }

    protected override ControlBarModel BuildModel()
    {
        if (Plugin.Listening is not { } listening)
            return new ControlBarModel(L.T("Not listening", "未在收听"), null, null, 0f, false, false, 0f, Theme.Neutral, default);

        var sources = listening.View;
        if (ListeningUi.ActiveSource(sources) is not { } source)
        {
            var nearby = sources.Count switch
            {
                0 => L.T("No one nearby is broadcasting", "附近暂时没有人在播歌"),
                1 => L.T($"{sources[0].NameOrFallback} is broadcasting nearby", $"{sources[0].NameOrFallback} 正在附近播歌"),
                _ => L.T($"{sources.Count} broadcasters nearby", $"附近有 {sources.Count} 位玩家正在播歌"),
            };
            var idleSub = sources.Count == 0
                              ? L.T("Waiting for nearby broadcasters", "等待附近玩家开播")
                              : L.T("Hover to choose broadcaster", "悬停切换收听播主");
            return new ControlBarModel(nearby, idleSub,
                                       null, 0f, false, false, 0f, Theme.Neutral, default);
        }

        var playback = listening.Playback;
        var muted = ListeningUi.MasterMuted(listening) || source.Muted;
        var playing = playback.Status == ListenerPlaybackStatus.Playing && !muted;
        var isLive = LiveStreamProtocol.IsLiveStreamUrl(source.FilePath);
        var lyric = playback.LiveLyric;

        var title = ListeningUi.DescribeTrack(source);
        var hasLyricLine = !string.IsNullOrWhiteSpace(lyric?.Line);
        var subtitle = hasLyricLine
                           ? lyric!.Line!.Trim()
                           : L.T($"From {source.NameOrFallback}", $"来自 {source.NameOrFallback}");
        var lyricProgress = hasLyricLine ? OverheadLyricsOverlay.ComputeLineProgressNormalized(lyric) : -1f;

        var frac = 0f;
        string? trailing;
        if (isLive && ListeningUi.GetLiveTimeline(playback) is { } tl)
        {
            frac = Math.Clamp((float)(tl.CurrentMs / (double)tl.DurationMs), 0f, 1f);
            trailing = $"{UiUtil.FormatTime(TimeSpan.FromMilliseconds(tl.CurrentMs))} / {UiUtil.FormatTime(TimeSpan.FromMilliseconds(tl.DurationMs))}";
        }
        else if (!isLive && playback.Position is { } pos && pos.Total > TimeSpan.Zero)
        {
            frac = Math.Clamp((float)(pos.Current / pos.Total), 0f, 1f);
            trailing = $"{UiUtil.FormatTime(pos.Current)} / {UiUtil.FormatTime(pos.Total)}";
        }
        else
        {
            frac = playing ? 1f : 0f;
            trailing = ListeningUi.StatusText(source, listening);
        }

        var stateCol = muted ? Theme.Danger
            : playback.Status == ListenerPlaybackStatus.Playing ? Theme.Accent
            : playback.Status == ListenerPlaybackStatus.Loading ? Theme.Warning
            : playback.Status == ListenerPlaybackStatus.Failed ? Theme.Danger
            : Theme.Neutral;

        var cover = Theme.Covers.GetOrFetchRemote(lyric?.CoverUrl);
        return new ControlBarModel(title, subtitle, trailing, frac, playing, true, playing ? 0.55f : 0f, stateCol, cover,
                                   LyricProgress: lyricProgress);
    }

    protected override float DrawActionControls(float rightX, float centerY, float btnSize, float hoverAlpha, ControlBarModel model)
    {
        if (Plugin.Listening is not { } listening) return 0f;

        var s = ImGuiHelpers.GlobalScale;
        var gap = 4f * s;
        var cursorX = rightX;
        var topY = centerY - (btnSize * 0.5f);

        var active = ListeningUi.ActiveSource(listening.View);
        var masterMuted = ListeningUi.MasterMuted(listening);
        var silent = masterMuted || active is { Muted: true };

        // 1. Volume ghost button (always visible subtly if muted so user notices, otherwise reveals smoothly on hover)
        var volAlpha = silent
                           ? MathF.Max(BarStyle == ControlBarStyle.UltraCompact ? 0.75f : 0.90f, hoverAlpha)
                           : (BarStyle == ControlBarStyle.UltraCompact ? hoverAlpha : 0.25f + (0.75f * hoverAlpha));

        if (volAlpha > 0.03f)
        {
            cursorX -= btnSize;
            var volTip = L.T(
                $"Volume\nRight-click to {(masterMuted ? "unmute" : "mute")} master",
                $"音量控制\n右键点击{(masterMuted ? "取消静音" : "一键静音")}");
            if (UiWidgets.GhostIconButton(Theme, "lbar_vol",
                                          silent ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                                          volTip, new Vector2(cursorX, topY), btnSize,
                                          silent ? Theme.Danger : null, volAlpha))
                ImGui.OpenPopup("volume");
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                ListeningUi.ToggleMasterMuted(listening);
            cursorX -= gap;
        }

        // 2. Broadcaster switcher ghost button (reveals smoothly on hover)
        var srcAlpha = BarStyle == ControlBarStyle.UltraCompact ? hoverAlpha : (0.18f + (0.82f * hoverAlpha));
        if (srcAlpha > 0.04f)
        {
            cursorX -= btnSize;
            var tip = active is { } a
                          ? L.T($"Listening to {a.NameOrFallback}\nClick to switch broadcaster", $"正在收听：{a.NameOrFallback}\n点击切换播主")
                          : L.T("Choose who to listen to", "选择要收听的播主");
            if (UiWidgets.GhostIconButton(Theme, "lbar_src", FontAwesomeIcon.Users, tip,
                                          new Vector2(cursorX, topY), btnSize,
                                          active is { Pinned: true } ? Theme.Accent : null, srcAlpha))
                ImGui.OpenPopup("sources");
            cursorX -= gap;
        }

        return MathF.Max(0f, rightX - cursorX);
    }

    protected override void DrawPopups()
    {
        if (Plugin.Listening is not { } listening) return;
        var sources = listening.View;
        var active = ListeningUi.ActiveSource(sources);

        using (Opaque())
        {
            if (ImGui.BeginPopup("sources"))
            {
                var ambient = !listening.HasPin;
                if (ImGui.Selectable(L.T("Off", "关闭"), ambient && !listening.AutoPlay))
                    ListeningUi.SetAmbient(Plugin, false);
                if (ImGui.Selectable(L.T("Autoplay nearby", "自动收听附近"), ambient && listening.AutoPlay))
                    ListeningUi.SetAmbient(Plugin, true);

                ImGui.Separator();
                foreach (var p in sources)
                {
                    if (ImGui.Selectable($"{p.NameOrFallback}###{p.Ident:X}", p.Pinned))
                        listening.SetActive(p.Ident);
                    if (!p.Pinned && ImGui.IsItemHovered()) ImGui.SetTooltip(ListeningUi.PinTooltip(p));
                    ImGui.SameLine();
                    ImGui.TextDisabled(ListeningUi.DescribeTrack(p) +
                                       (p is { Active: true, Pinned: false } ? L.T(" (autoplaying)", " (自动收听中)") : ""));
                }

                ImGui.EndPopup();
            }
        }

        using (Opaque())
        {
            ImGui.SetNextWindowSize(new Vector2(340f * ImGuiHelpers.GlobalScale, 0f));
            if (ImGui.BeginPopup("volume"))
            {
                ListeningUi.DrawMixer(Plugin, Theme, listening, active);
                ImGui.EndPopup();
            }
        }
    }
}
