using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Pulsar.Common.Api;
using Pulsar.Listening;

namespace Pulsar.Windows;

internal sealed class ListeningTab(Plugin plugin, UiTheme theme)
{
    private static readonly string[] BarModeLabelsEn = ["Nearby", "Listening", "Always", "Never"];
    private static readonly string[] BarModeLabelsZh = ["有人时", "收听时", "始终", "隐藏"];

    private static readonly string[] AmbientModeLabelsEn =
    [
        $"{FontAwesomeIcon.VolumeMute.ToIconString()} Off",
        $"{FontAwesomeIcon.Magic.ToIconString()} Autoplay Nearby",
    ];

    private static readonly string[] AmbientModeLabelsZh =
    [
        $"{FontAwesomeIcon.VolumeMute.ToIconString()} 关闭收听",
        $"{FontAwesomeIcon.Magic.ToIconString()} 自动收听附近",
    ];

    private static string[] GetBarModeLabels() => L.IsChinese ? BarModeLabelsZh : BarModeLabelsEn;

    // Reused across frames to avoid allocations
    private readonly List<CardOption> options = [];
    private readonly List<Action> actions = [];

    public void Draw()
    {
        var listening = plugin.Listening;
        if (listening is null) return;

        using var scroll = ImRaii.Child("##listening-scroll");
        if (!scroll) return;

        var sources = listening.View ?? [];
        var active = ListeningUi.ActiveSource(sources);

        DrawHeroCard(listening, sources, active);
        DrawVolumeCard(listening, active);
        DrawSourcesCard(listening, sources);
    }

    private void DrawHeroCard(ListeningManager listening, IReadOnlyList<PairView> sources, PairView? active)
    {
        var s = ImGuiHelpers.GlobalScale;
        var playback = listening.Playback;
        var isPlaying = active is not null && playback.Status == ListenerPlaybackStatus.Playing;
        var isLoading = active is not null && playback.Status == ListenerPlaybackStatus.Loading;
        var isFailed = active is not null && playback.Status == ListenerPlaybackStatus.Failed;

        var cover = active is not null ? theme.Covers.GetOrFetchRemote(playback.LiveLyric?.CoverUrl) : default;
        var hasCoverAccent = cover.AmbientColor.HasValue;
        var heroAmbient = UiWidgets.SmoothColor("listen_hero_amb", cover.AmbientColor ?? theme.Accent, 3.8f);
        var heroAccent = hasCoverAccent ? heroAmbient : theme.Accent;

        Vector4? heroGlow = isPlaying ? heroAccent with { W = hasCoverAccent ? 0.36f : 0.26f }
            : hasCoverAccent ? heroAmbient with { W = 0.24f }
            : isLoading ? theme.Warning with { W = 0.18f }
            : isFailed ? theme.Danger with { W = 0.18f }
            : null;

        using var card = UiWidgets.BeginCard(theme, heroGlow: heroGlow);

        // Top row: status pill + right-aligned visualizer
        var (pillText, pillCol, pulsing) = active is not { } activePair
            ? (listening.AutoPlay
                   ? (L.T("Standby · Autoplay", "待机 · 自动收听"), theme.Neutral, false)
                   : (L.T("Off · Silent", "已关闭收听"), theme.Silent, false))
            : isPlaying
                ? (LiveStreamProtocol.IsLiveStreamUrl(activePair.FilePath)
                       ? (L.T("LIVE", "直播收听中"), hasCoverAccent ? heroAmbient : theme.Success, true)
                       : (L.T("PLAYING", "正在收听"), heroAccent, true))
                : isLoading
                    ? (L.T("Connecting...", "连接中..."), theme.Warning, true)
                    : isFailed
                        ? (L.T("Stream Error", "连接失败"), theme.Danger, false)
                        : (L.T("Paused", "已暂停"), theme.Info, false);

        var topOrigin = ImGui.GetCursorScreenPos();
        var avail = UiWidgets.AvailX();
        UiWidgets.StatusPill(theme, pillText, pillCol, pulsing);

        if (active is { Pinned: true })
        {
            ImGui.SameLine(0f, 6f * s);
            UiWidgets.MetaChip(theme, L.T("Pinned", "已固定播主"), heroAccent);
        }

        // Right-aligned smooth audio visualizer
        var vizSz = new Vector2(28f * s, 18f * s);
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(topOrigin.X + avail - vizSz.X, topOrigin.Y + (2f * s)));
        UiWidgets.AudioVisualizer(theme, "listen_hero_viz", 0f, isPlaying && !ListeningUi.MasterMuted(listening),
                                  vizSz, cover.AmbientColor ?? pillCol, barCount: 5);

        ImGuiHelpers.ScaledDummy(6f);

        // Main album cover + track title & broadcaster subtitle
        var headline = active is { } aTrack
            ? ListeningUi.DescribeTrack(aTrack)
            : sources.Count > 0
                ? (sources.Count == 1
                       ? L.T($"{sources[0].NameOrFallback} is broadcasting nearby", $"{sources[0].NameOrFallback} 正在附近播歌")
                       : L.T($"{sources.Count} broadcasters nearby", $"附近有 {sources.Count} 位玩家正在播歌"))
                : L.T("No music playing nearby", "附近暂时没有人在播歌");

        if (active is { } a)
        {
            var mediaOrigin = ImGui.GetCursorScreenPos();
            var coverSz = 48f * s;
            UiWidgets.DrawAlbumCover(theme, cover.Texture, mediaOrigin, coverSz, 9f * s, isPlaying, heroAmbient);

            var textX = mediaOrigin.X + coverSz + (12f * s);
            var textMaxW = MathF.Max(60f * s, (mediaOrigin.X + avail) - textX);
            using (theme.TitleFont.Push())
            {
                UiWidgets.DrawMarqueeText("listen_hero_title", headline,
                                          new Vector2(textX, mediaOrigin.Y + (2f * s)),
                                          textMaxW, theme.TextPrimary);
            }

            var subtitle = L.T($"Broadcaster: {a.NameOrFallback}", $"播主：{a.NameOrFallback}");
            var statusTag = ListeningUi.StatusText(a, listening);
            UiWidgets.DrawMarqueeText("listen_hero_sub", $"{subtitle}  ·  {statusTag}",
                                      new Vector2(textX, mediaOrigin.Y + (28f * s)),
                                      textMaxW, theme.TextSecondary);

            ImGui.SetCursorScreenPos(new Vector2(mediaOrigin.X, mediaOrigin.Y + coverSz));
            ImGui.Dummy(new Vector2(avail, 2f * s));

            // Sleek timeline progress bar if duration known
            float frac = 0f;
            string? leftTime = null;
            string? rightTime = null;
            if (LiveStreamProtocol.IsLiveStreamUrl(a.FilePath))
            {
                if (ListeningUi.GetLiveTimeline(playback) is { } tl)
                {
                    frac = Math.Clamp((float)(tl.CurrentMs / (double)tl.DurationMs), 0f, 1f);
                    leftTime = UiUtil.FormatTime(TimeSpan.FromMilliseconds(tl.CurrentMs));
                    rightTime = UiUtil.FormatTime(TimeSpan.FromMilliseconds(tl.DurationMs));
                }
            }
            else if (playback.Position is { } pos && pos.Total > TimeSpan.Zero)
            {
                frac = Math.Clamp((float)(pos.Current.TotalSeconds / pos.Total.TotalSeconds), 0f, 1f);
                leftTime = UiUtil.FormatTime(pos.Current);
                rightTime = UiUtil.FormatTime(pos.Total);
            }

            if (leftTime is not null && rightTime is not null)
            {
                ImGuiHelpers.ScaledDummy(3f);
                UiWidgets.SleekProgressBar(theme, frac, isPlaying ? heroAmbient : theme.TextMuted, height: 5f, glowing: isPlaying);
                var tPos = ImGui.GetCursorScreenPos();
                var tAvail = UiWidgets.AvailX();
                ImGui.TextColored(theme.TextMuted, leftTime);
                var rW = ImGui.CalcTextSize(rightTime).X;
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(tPos.X + tAvail - rW, tPos.Y));
                ImGui.TextColored(theme.TextMuted, rightTime);
            }
        }
        else
        {
            using (theme.TitleFont.Push())
            {
                ImGui.TextColored(theme.TextSecondary, UiUtil.Ellipsize(headline, UiWidgets.AvailX()));
            }
            ImGui.TextColored(theme.TextMuted, L.T(
                "Turn on Autoplay to hear synchronized music from players around you.",
                "开启自动收听后，靠近正在播歌的玩家即可自动同步听歌。"));
        }

        UiWidgets.SubtleDivider(theme, 4f);

        // Quick ambient mode segmented control
        var modeLabels = L.IsChinese ? AmbientModeLabelsZh : AmbientModeLabelsEn;
        var ambientIdx = listening.HasPin ? -1 : listening.AutoPlay ? 1 : 0;
        var modePicked = UiWidgets.SegmentedControl(theme, "listen_ambient", modeLabels, ambientIdx,
                                                    useIconFont: true, height: 28f * s, accentOverride: heroAccent);
        if (modePicked == 0) ListeningUi.SetAmbient(plugin, false);
        else if (modePicked == 1) ListeningUi.SetAmbient(plugin, true);

        ImGuiHelpers.ScaledDummy(4f);

        // Compact floating bar visibility selector
        var barIdx = Math.Max(0, Array.IndexOf(ListeningBar.BarModes, plugin.Configuration.ListeningBarVisibility));
        var rowPos = ImGui.GetCursorScreenPos();
        var rowAvail = UiWidgets.AvailX();
        ImGui.SetCursorScreenPos(new Vector2(rowPos.X, rowPos.Y + (3f * s)));
        ImGui.TextColored(theme.TextMuted, L.T("Floating Bar", "悬浮收听条"));
        var segW = MathF.Min(260f * s, rowAvail * 0.68f);
        ImGui.SetCursorScreenPos(new Vector2(rowPos.X + rowAvail - segW, rowPos.Y));
        var barPicked = UiWidgets.SegmentedControl(theme, "listen_barmode", GetBarModeLabels(), barIdx,
                                                   width: segW, height: 24f * s, accentOverride: heroAccent);
        ImGui.SetCursorScreenPos(new Vector2(rowPos.X, rowPos.Y + (24f * s)));
        ImGui.Dummy(new Vector2(rowAvail, 0f));
        if (barPicked >= 0)
        {
            plugin.Configuration.ListeningBarVisibility = ListeningBar.BarModes[barPicked];
            plugin.Configuration.Save();
        }
    }

    private void DrawVolumeCard(ListeningManager listening, PairView? active)
    {
        using var card = UiWidgets.BeginCard(theme);
        UiWidgets.CardTitle(theme, FontAwesomeIcon.VolumeUp, L.T("Volume Mixer", "音量混音"));
        ImGuiHelpers.ScaledDummy(3f);
        ListeningUi.DrawMixer(plugin, theme, listening, active);
    }

    private void DrawSourcesCard(ListeningManager listening, IReadOnlyList<PairView> sources)
    {
        using var card = UiWidgets.BeginCard(theme);
        UiWidgets.CardTitle(
            theme,
            FontAwesomeIcon.Users,
            L.T("Nearby Broadcasters", "附近播主"),
            sources.Count > 0 ? L.T($"{sources.Count} online", $"{sources.Count} 位播歌中") : null);
        ImGuiHelpers.ScaledDummy(4f);

        if (sources.Count == 0)
        {
            ImGui.TextColored(theme.TextMuted, L.T(
                "No one nearby is currently broadcasting. When someone nearby starts playing, they'll appear here.",
                "附近暂时没有人在播歌。当周围玩家开始播歌时，会实时显示在这里。"));
            return;
        }

        options.Clear();
        actions.Clear();

        var selected = -1;
        foreach (var p in sources)
        {
            options.Add(new CardOption(
                p.NameOrFallback,
                ListeningUi.DescribeTrack(p),
                theme.Accent,
                ListeningUi.StatusText(p, listening),
                p.Pinned ? L.T("Currently pinned broadcaster", "当前已固定收听该播主") : ListeningUi.PinTooltip(p),
                p is { Active: true, Pinned: false }
                    ? L.T("(autoplaying)", "(自动收听中)")
                    : p.Pinned
                        ? L.T("(pinned)", "(已固定)")
                        : null));
            var ident = p.Ident;
            actions.Add(() => listening.SetActive(ident));
            if (p.Pinned || p.Active) selected = options.Count - 1;
        }

        var clicked = CardGroup.Draw(theme, "##sources",
                                     System.Runtime.InteropServices.CollectionsMarshal.AsSpan(options),
                                     selected, UiWidgets.AvailX());
        if (clicked >= 0)
            actions[clicked]();
    }
}
