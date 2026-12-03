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
    : ControlBar("Pulsar Listening###pulsar-listening-bar", plugin, MainTab.Listening)
{
    public override bool DrawConditions()
    {
        if (Plugin.Listening is not { } listening) return false;
        return Plugin.Configuration.ListeningBarVisibility switch
        {
            ListeningBarMode.Never => false,
            ListeningBarMode.WhileListening => ListeningUi.ActiveSource(listening.View) is not null,
            _ => listening.View.Count > 0,
        };
    }

    protected override void DrawBar()
    {
        if (Plugin.Listening is not { } listening) return;
        var sources = listening.View;
        var active = ListeningUi.ActiveSource(sources);

        var scale = ImGuiHelpers.GlobalScale;

        using (theme.IconTextFont.Push())
        {
            var name = UiUtil.Ellipsize(active?.NameOrFallback ?? L.T("Not listening", "未在收听"), 150f * scale);
            if (ImGui.Button($"{name} {FontAwesomeIcon.CaretDown.ToIconString()}###source"))
                ImGui.OpenPopup("sources");
        }

        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Choose who to listen to", "选择要收听的播主"));
        DrawSourcePopup(listening, sources);

        ImGui.SameLine();
        var masterMuted = ListeningUi.MasterMuted(listening);
        var silent = masterMuted || active is { Muted: true };
        if (UiUtil.IconButton("volume", silent ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                              L.T(
                                  $"Volume\nRight-click to {(masterMuted ? "unmute" : "mute")} master",
                                  $"音量控制\n右键点击{(masterMuted ? "取消静音" : "一键静音")}")))
            ImGui.OpenPopup("volume");
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            ListeningUi.ToggleMasterMuted(listening);
        using (Opaque())
        {
            ImGui.SetNextWindowSize(new Vector2(340f * scale, 0f));
            if (ImGui.BeginPopup("volume"))
            {
                ListeningUi.DrawMixer(Plugin, theme, listening, active);
                ImGui.EndPopup();
            }
        }

        ImGui.SameLine();
        if (active is not { } source)
        {
            // Someone's broadcasting nearby, but nothing is selected to play.
            var none = 0f;
            var nearby = sources.Count == 1
                             ? L.T($"{sources[0].NameOrFallback} is broadcasting nearby",
                                   $"{sources[0].NameOrFallback} 正在附近播歌")
                             : L.T($"{sources.Count} broadcasters nearby",
                                   $"附近有 {sources.Count} 位玩家正在播歌");
            UiUtil.TrackBox(theme, "##track", ImGui.GetContentRegionAvail().X, nearby, null, ref none, 0f, false, false);
            return;
        }

        var playback = listening.Playback;
        var isLive = LiveStreamProtocol.IsLiveStreamUrl(source.FilePath);
        var value = 0f;
        var max = 0f;
        if (isLive)
        {
            if (ListeningUi.GetLiveTimeline(playback) is { } tl)
            {
                value = (float)(tl.CurrentMs / 1000.0);
                max = (float)(tl.DurationMs / 1000.0);
            }
            else
            {
                value = playback.Status == ListenerPlaybackStatus.Playing ? 1f : 0f;
                max = 1f;
            }
        }
        else if (playback.Position is { } pos)
        {
            value = (float)pos.Current.TotalSeconds;
            max = (float)pos.Total.TotalSeconds;
        }

        UiUtil.TrackBox(theme, "##track", ImGui.GetContentRegionAvail().X, ListeningUi.DescribeTrack(source),
                        ListeningUi.StatusText(source, listening), ref value, max,
                        playback.Status == ListenerPlaybackStatus.Playing, false);
    }

    private void DrawSourcePopup(ListeningManager listening, IReadOnlyList<PairView> sources)
    {
        using var opaque = Opaque();
        if (!ImGui.BeginPopup("sources")) return;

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
