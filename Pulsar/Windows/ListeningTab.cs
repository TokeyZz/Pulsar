using System;
using System.Collections.Generic;
using System.IO;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Pulsar.Common.Api;
using Pulsar.Listening;

namespace Pulsar.Windows;

internal sealed class ListeningTab(Plugin plugin, UiTheme theme)
{
    private float listenMasterVolume = plugin.Configuration.ListeningMasterVolume;
    private bool listenMasterMuted;

    // Reused across frames to avoid allocations
    private readonly List<CardOption> options = [];
    private readonly List<Action> actions = [];

    public void Draw()
    {
        var listening = plugin.Listening;
        if (listening is null) // this shouldn't happen unless something went horribly wrong during loading
            return;

        var sources = listening.View ?? []; // lock-free snapshot

        PairView? active = null;
        foreach (var p in sources)
            if (p.Active)
            {
                active = p;
                break;
            }

        UiUtil.SectionHeader(theme, L.T("VOLUME", "音量控制"));
        DrawMixer(listening, active);

        UiUtil.SectionHeader(theme, L.T("SOURCE", "收听来源"));
        DrawSourceCards(listening, sources);
    }

    private void DrawMixer(ListeningManager listening, PairView? active)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var masterLabel = L.T("Master", "总音量");
        var notPlayingLabel = L.T("Not playing", "未在播放");
        var activeName = active is { } a0 ? a0.DisplayName ?? $"{a0.Ident:X}" : notPlayingLabel;

        var muteWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        var avail = ImGui.GetContentRegionAvail().X;
        var maxCol = avail - (64f * scale) - muteWidth;
        var col = MathF.Max(ImGui.CalcTextSize(masterLabel).X, ImGui.CalcTextSize(activeName).X) + (12f * scale);
        col = MathF.Min(col, MathF.Max(60f * scale, maxCol));

        var master = UiUtil.Fader(theme, "master", masterLabel, ref listenMasterVolume, listenMasterMuted, labelWidth: col);
        if (master.Changed)
            listening.SetMasterVolume(listenMasterVolume);
        if (master.Committed)
        {
            plugin.Configuration.ListeningMasterVolume = listenMasterVolume;
            plugin.Configuration.Save();
        }

        if (master.MuteToggled)
        {
            listenMasterMuted = !listenMasterMuted;
            listening.SetMasterMuted(listenMasterMuted);
        }

        if (active is { } a)
        {
            var vol = a.Volume;
            var r = UiUtil.Fader(theme, "active", activeName, ref vol, a.Muted, labelWidth: col,
                                 sliderTooltip: L.T(
                                     $"Volume control just for {a.NameOrFallback}. Stacks with master (ex: 50% master + 50% here == 25% volume).",
                                     $"仅控制 {a.NameOrFallback} 的独立音量，会与总音量相乘（例如总音量 50% × 此处 50% = 25%）。"));
            if (r.Changed)
                listening.SetPairVolume(a.Ident, vol);
            if (r.Committed && a.DisplayName is { } persistName)
            {
                plugin.Configuration.ListeningPairVolumes[persistName] = vol;
                plugin.Configuration.Save();
            }

            if (r.MuteToggled)
                listening.SetPairMuted(a.Ident, !a.Muted);
        }
        else
        {
            var zero = 0f;
            UiUtil.Fader(theme, "active", notPlayingLabel, ref zero, false, false, col);
        }
    }

    private void DrawSourceCards(ListeningManager listening, IReadOnlyList<PairView> sources)
    {
        options.Clear();
        actions.Clear();

        options.Add(new CardOption(
            L.T("Off", "关闭"),
            L.T("Silence. Ignore nearby broadcasters.", "静音，忽略附近所有播主。"),
            theme.Silent));
        actions.Add(() => SetAmbient(false));

        options.Add(new CardOption(
            L.T("Autoplay nearby", "自动收听附近"),
            L.T("Play whoever's nearby, one at a time.", "自动播放附近正在播歌的玩家。"),
            theme.Accent));
        actions.Add(() => SetAmbient(true));

        var selected = listening.HasPin ? -1 : listening.AutoPlay ? 1 : 0;

        foreach (var p in sources)
        {
            options.Add(new CardOption(
                p.NameOrFallback, DescribeTrack(p), theme.Accent, StatusText(p, listening),
                p.Pinned
                    ? null
                    : L.T(
                        $"Override Autoplay: play {p.NameOrFallback} or no one (until you re-log).",
                        $"固定收听 {p.NameOrFallback}（覆盖自动收听，直到重新登录或取消）。"),
                p is { Active: true, Pinned: false } ? L.T("(autoplaying)", "(自动收听中)") : null));
            var ident = p.Ident;
            actions.Add(() => listening.SetActive(ident));
            if (p.Pinned) selected = options.Count - 1;
        }

        if (sources.Count == 0)
        {
            ImGui.TextDisabled(L.T("No one nearby is broadcasting.", "附近暂时没有人在播歌。"));
            ImGuiHelpers.ScaledDummy(15f);
        }

        var width = ImGui.GetContentRegionAvail().X;
        var clicked = CardGroup.Draw("##sources", System.Runtime.InteropServices.CollectionsMarshal.AsSpan(options),
                                     selected, width);
        if (clicked >= 0)
            actions[clicked]();
    }

    private void SetAmbient(bool auto)
    {
        plugin.Listening?.Unpin();
        plugin.Listening?.SetAutoPlay(auto);
        plugin.Configuration.ListeningAutoPlay = auto;
        plugin.Configuration.Save();
    }

    private static string StatusText(in PairView p, ListeningManager listening)
    {
        if (!p.Active)
            return L.T("(in range)", "(在范围内)");
        var playback = listening.Playback;
        if (LiveStreamProtocol.IsLiveStreamUrl(p.FilePath))
        {
            return playback.Status switch
            {
                ListenerPlaybackStatus.Playing => L.T("(LIVE)", "(直播中)"),
                ListenerPlaybackStatus.Loading => L.T("(connecting...)", "(连接中...)"),
                ListenerPlaybackStatus.Paused => L.T("(paused)", "(已暂停)"),
                ListenerPlaybackStatus.Failed => L.T("(stream failed)", "(流连接失败)"),
                _ => L.T("(live idle)", "(等待流)"),
            };
        }

        if (playback.Position is { } pos &&
            pos.Total > TimeSpan.Zero &&
            playback.Status is ListenerPlaybackStatus.Playing or ListenerPlaybackStatus.Paused)
        {
            return $"{UiUtil.FormatTime(pos.Current)} / {UiUtil.FormatTime(pos.Total)}" +
                   (playback.Status == ListenerPlaybackStatus.Paused ? L.T(" (paused)", " (已暂停)") : "");
        }

        return playback.Status switch
        {
            ListenerPlaybackStatus.Loading => L.T("(loading...)", "(加载中...)"),
            ListenerPlaybackStatus.Paused => L.T("(paused)", "(已暂停)"),
            ListenerPlaybackStatus.Ended => L.T("(ended)", "(已结束)"),
            ListenerPlaybackStatus.Failed => L.T("(failed)", "(加载失败)"),
            _ => L.T("(not playing)", "(未播放)"),
        };
    }

    /// <summary>
    /// Human-readable description of what's playing.
    /// </summary>
    private static string DescribeTrack(in PairView p)
    {
        if (p.Meta?.DisplayName is { Length: > 0 } displayName)
            return displayName;
        if (p.Meta?.OriginalFileName is { Length: > 0 } name)
            return name;
        return p.FilePath is { } fp ? Path.GetFileName(fp) : L.T("(no track)", "(无曲目)");
    }
}
