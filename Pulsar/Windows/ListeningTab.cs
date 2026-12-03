using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Pulsar.Listening;

namespace Pulsar.Windows;

internal sealed class ListeningTab(Plugin plugin, UiTheme theme)
{
    private static string[] GetBarModeLabels() =>
    [
        L.T("While anyone is playing", "附近有人播歌时"),
        L.T("While listening", "正在收听时"),
        L.T("Never", "从不显示"),
    ];

    // Reused across frames to avoid allocations
    private readonly List<CardOption> options = [];
    private readonly List<Action> actions = [];

    public void Draw()
    {
        var listening = plugin.Listening;
        if (listening is null) // this shouldn't happen unless something went horribly wrong during loading
            return;

        var sources = listening.View ?? []; // lock-free snapshot
        var active = ListeningUi.ActiveSource(sources);

        // An unknown saved value behaves as the default, so show it as that.
        var barMode = plugin.Configuration.ListeningBarVisibility;
        if (!Enum.IsDefined(barMode)) barMode = ListeningBarMode.WhileAnyonePlaying;
        if (UiUtil.LabeledCombo(L.T("Show control bar:", "显示悬浮收听条："), "##showbar", GetBarModeLabels(),
                                (int)barMode) is { } picked)
        {
            plugin.Configuration.ListeningBarVisibility = (ListeningBarMode)picked;
            plugin.Configuration.Save();
        }

        UiUtil.SectionHeader(theme, L.T("VOLUME", "音量控制"));
        ListeningUi.DrawMixer(plugin, theme, listening, active);

        UiUtil.SectionHeader(theme, L.T("SOURCE", "收听来源"));
        DrawSourceCards(listening, sources);
    }

    private void DrawSourceCards(ListeningManager listening, IReadOnlyList<PairView> sources)
    {
        options.Clear();
        actions.Clear();

        options.Add(new CardOption(
            L.T("Off", "关闭"),
            L.T("Silence. Ignore nearby broadcasters.", "静音，忽略附近所有播主。"),
            theme.Silent));
        actions.Add(() => ListeningUi.SetAmbient(plugin, false));

        options.Add(new CardOption(
            L.T("Autoplay nearby", "自动收听附近"),
            L.T("Play whoever's nearby, one at a time.", "自动播放附近正在播歌的玩家。"),
            theme.Accent));
        actions.Add(() => ListeningUi.SetAmbient(plugin, true));

        var selected = listening.HasPin ? -1 : listening.AutoPlay ? 1 : 0;

        foreach (var p in sources)
        {
            options.Add(new CardOption(
                p.NameOrFallback,
                ListeningUi.DescribeTrack(p),
                theme.Accent,
                ListeningUi.StatusText(p, listening),
                p.Pinned ? null : ListeningUi.PinTooltip(p),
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
}
