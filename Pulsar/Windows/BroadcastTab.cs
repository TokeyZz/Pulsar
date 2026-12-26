using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using NAudio.Wave;
using Pulsar.Broadcast;
using Pulsar.Broadcast.Beefweb;
using Pulsar.Broadcast.LiveCapture;
using Pulsar.Broadcast.Local;
using Pulsar.Common.Api;
using Pulsar.Playback;

namespace Pulsar.Windows;

internal sealed class BroadcastTab : IDisposable
{
    private readonly Plugin plugin;
    private readonly FileDialogManager fileDialogManager;
    private readonly UiTheme theme;

    private static readonly int[] LiveBitrateOptions = [128, 192, 256, 384, 510];

    private static readonly string RelayGuideUrl =
        "https://github.com/TokeyZz/Pulsar#" + Uri.EscapeDataString("自建免费-cloudflare-workers-中继部署教程含完整源码");

    private static readonly string[] ModeShortLabelsEn = ["Folder", "Mod", "Beefweb", "Live"];
    private static readonly string[] ModeShortLabelsZh = ["本地目录", "Mod音频", "Beefweb", "实时内录"];
    private static readonly string[] LiveTargetShortLabelsEn = ["Auto", "Process", "System"];
    private static readonly string[] LiveTargetShortLabelsZh = ["自动识别", "指定进程", "系统全局"];
    private static readonly string[] LiveTransportShortLabelsEn = ["Relay (CF / VPS)", "Direct Host"];
    private static readonly string[] LiveTransportShortLabelsZh = ["中继服务器 (CF / VPS)", "本机直连"];
    private static readonly string[] BarModeShortLabelsEn = ["Live", "Always", "Never"];
    private static readonly string[] BarModeShortLabelsZh = ["播歌时", "始终", "隐藏"];
    private static readonly string[] BitrateLabelsEn = ["128k", "192k", "256k ★", "384k", "510k"];
    private static readonly string[] BitrateLabelsZh = ["128k", "192k", "256k 推荐", "384k", "510k 极限"];

    private static string[] GetModeShortLabels() => L.IsChinese ? ModeShortLabelsZh : ModeShortLabelsEn;
    private static string[] GetLiveTargetShortLabels() => L.IsChinese ? LiveTargetShortLabelsZh : LiveTargetShortLabelsEn;
    private static string[] GetLiveTransportShortLabels() => L.IsChinese ? LiveTransportShortLabelsZh : LiveTransportShortLabelsEn;
    private static string[] GetBarModeShortLabels() => L.IsChinese ? BarModeShortLabelsZh : BarModeShortLabelsEn;

    private BroadcastMode mode;
    private bool liveConfigOpen;
    private bool liveLyricsOpen = true;
    private bool quotaCardOpen = true;

    private readonly SeekDrag seek = new();
    private readonly RelayQuotaClient quotaClient = new();
    private int lastScrolledIndex = -1;

    private int selectedLibraryIndex = -1;
    private QueueEntryId? selectedQueueId;

    // search filter. note: doesn't affect playlist, just the results table in UI
    private string libFilter = "";
    private IReadOnlyList<LocalTrack>? lastTracks;
    private string lastLibFilter = "";
    private readonly List<(int Index, string Name, string Dir, string Rel)> filteredTracks = [];

    private IReadOnlyList<ModEntry>? mods;
    private readonly FilterCombo<ModEntry> modCombo = new(m => m.Name);

    public BroadcastTab(Plugin plugin, FileDialogManager fileDialogManager, UiTheme theme)
    {
        this.plugin = plugin;
        this.fileDialogManager = fileDialogManager;
        this.theme = theme;
        mode = plugin.Configuration.BroadcastMode;

        // Smart default: auto-collapse server setup card once a relay/direct URL is already configured.
        var cfg = plugin.Configuration;
        var configured = cfg.LiveTransportMode == LiveTransportMode.Relay
                             ? !string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl)
                             : !string.IsNullOrWhiteSpace(cfg.LiveDirectPublicUrl);
        liveConfigOpen = !configured;
    }

    public void Dispose() => quotaClient.Dispose();

    public void Draw()
    {
        // LiveCapture uses a unified vertical scroll for hero + cards; Folder/Mod keep a pinned hero + flexing library below.
        if (mode == BroadcastMode.LiveCapture)
        {
            using var scroll = ImRaii.Child("##broadcast-live-scroll");
            if (!scroll) return;

            DrawHeroConsole();
            DrawLiveCaptureCards();
            return;
        }

        if (mode == BroadcastMode.Beefweb)
        {
            using var scroll = ImRaii.Child("##broadcast-bw-scroll");
            if (!scroll) return;

            DrawHeroConsole();
            DrawBeefweb();
            return;
        }

        // Folder / Mod modes have a scrollable library list that claims remaining window height.
        DrawHeroConsole();
        if (mode == BroadcastMode.Folder) DrawFolder();
        else DrawMod();
    }

    // =========================================================================
    // Hero Broadcast Console (Pinned at top — primary daily controls)
    // =========================================================================

    private void DrawHeroConsole()
    {
        var s = ImGuiHelpers.GlobalScale;
        var broadcast = plugin.Broadcast;
        var onAir = broadcast?.OnAir ?? false;
        var status = broadcast?.BroadcastStatus;
        var liveSource = mode == BroadcastMode.LiveCapture ? broadcast?.ActiveLiveCapture : null;
        var liveSt = liveSource?.HostStatus;

        // Resolve semantic glow & status pill
        Vector4? heroGlow = null;
        string pillText;
        Vector4 pillColor;
        bool pulsing = false;

        if (!onAir)
        {
            pillText = L.T("Off Air", "未开播");
            pillColor = theme.Neutral;
        }
        else if (mode == BroadcastMode.LiveCapture && liveSt is not null)
        {
            switch (liveSt.State)
            {
                case "Streaming":
                    pillText = L.T("LIVE · Streaming", "直播推流中");
                    pillColor = theme.Success;
                    heroGlow = theme.AccentGlow;
                    pulsing = true;
                    break;
                case "Hibernating":
                    pillText = L.T("Hibernating · Saving Quota", "静音休眠 · 已省额度");
                    pillColor = theme.Info;
                    heroGlow = theme.Info with { W = 0.16f };
                    break;
                case "Connecting":
                case "Reconnecting":
                case "Conflict":
                    pillText = liveSt.State == "Conflict"
                                   ? L.T("Switching Room...", "切换房间中...")
                                   : L.T("Connecting...", "连接中...");
                    pillColor = theme.Warning;
                    heroGlow = theme.Warning with { W = 0.16f };
                    pulsing = true;
                    break;
                case "Error":
                    pillText = L.T("Stream Error", "推流异常");
                    pillColor = theme.Danger;
                    heroGlow = theme.Danger with { W = 0.18f };
                    break;
                default:
                    pillText = L.T("Starting...", "启动中...");
                    pillColor = theme.Warning;
                    heroGlow = theme.Warning with { W = 0.14f };
                    pulsing = true;
                    break;
            }
        }
        else if (status is { Phase: BroadcastPhase.Live })
        {
            pillText = L.T("ON AIR", "正在播歌");
            pillColor = theme.Success;
            heroGlow = theme.AccentGlow;
            pulsing = true;
        }
        else if (status is { Phase: BroadcastPhase.Failed })
        {
            pillText = L.T("Broadcast Error", "播歌异常");
            pillColor = theme.Danger;
            heroGlow = theme.Danger with { W = 0.18f };
        }
        else
        {
            pillText = L.T("Preparing...", "准备中...");
            pillColor = theme.Warning;
            heroGlow = theme.Warning with { W = 0.14f };
            pulsing = true;
        }

        var liveCover = mode == BroadcastMode.LiveCapture && liveSt is not null
                            ? theme.Covers.GetOrFetch(liveSt.SmtcCoverPath, liveSt.CurrentLyric?.CoverUrl)
                            : default;
        var hasCoverAccent = liveCover.AmbientColor.HasValue;
        var heroAmbient = UiWidgets.SmoothColor("bcast_hero_amb", liveCover.AmbientColor ?? theme.Accent, 3.8f);

        // Let the Hero card dynamically adopt the album cover's color theme whenever a cover is loaded
        if (hasCoverAccent)
        {
            var glowStrength = onAir && liveSt?.State == "Streaming" ? 0.36f : 0.24f;
            heroGlow = heroAmbient with { W = glowStrength };
            if (onAir && liveSt?.State == "Streaming")
                pillColor = heroAmbient;
        }
        else if (heroGlow is not null)
        {
            heroGlow = heroGlow.Value with { W = MathF.Max(heroGlow.Value.W, 0.26f) };
        }

        var heroAccent = hasCoverAccent ? heroAmbient : theme.Accent;

        using var card = UiWidgets.BeginCard(theme, heroGlow: heroGlow);

        // Top row: Status Pill + Right-aligned large ON AIR / STOP pill button
        var topPos = ImGui.GetCursorScreenPos();
        var avail = UiWidgets.AvailX();
        UiWidgets.StatusPill(theme, pillText, pillColor, pulsing);

        if (status is { Phase: BroadcastPhase.Failed })
        {
            ImGui.SameLine(0f, 6f * s);
            if (UiWidgets.AccentButton(theme, "hero_retry", L.T("Retry", "重试"), theme.Warning,
                                       FontAwesomeIcon.Sync, new Vector2(68f * s, 26f * s), filled: false))
                broadcast?.RetryHandoff();
        }

        var onAirLabel = onAir ? L.T("Stop", "停止播歌") : L.T("Go Live", "开始播歌");
        var onAirIcon = onAir ? FontAwesomeIcon.StopCircle : FontAwesomeIcon.BroadcastTower;
        var onAirColor = onAir ? theme.Danger : heroAccent;
        var btnW = 104f * s;
        var btnH = 30f * s;
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(topPos.X + avail - btnW, topPos.Y - (2f * s)));
        if (UiWidgets.AccentButton(theme, "hero_onair", onAirLabel, onAirColor, onAirIcon, new Vector2(btnW, btnH), filled: true))
            broadcast?.SetOnAir(!onAir);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T(
                $"{StatusText(status)}\nClick to go {(onAir ? "off" : "on")} air.",
                $"{StatusText(status)}\n点击{(onAir ? "停止" : "开始")}播歌。"));

        ImGuiHelpers.ScaledDummy(6f);

        // Middle: Album Cover Art + Current track title + Live multi-bar audio visualizer
        var (trackTitle, trackSub, vizActive, vizLevel, progressFrac, timeLeft, timeRight) = ResolveHeroTrack();

        var mediaOrigin = ImGui.GetCursorScreenPos();
        var coverSz = 48f * s;
        var showCover = mode == BroadcastMode.LiveCapture;
        var textX = mediaOrigin.X;
        if (showCover)
        {
            UiWidgets.DrawAlbumCover(theme, liveCover.Texture, mediaOrigin, coverSz, 9f * s, vizActive, heroAmbient);
            textX = mediaOrigin.X + coverSz + (12f * s);
        }

        var vizSz = new Vector2(34f * s, 20f * s);
        var titleMaxW = MathF.Max(80f * s, (mediaOrigin.X + avail) - textX - vizSz.X - (10f * s));

        using (theme.TitleFont.Push())
        {
            UiWidgets.DrawMarqueeText("bcast_hero_title", trackTitle,
                                      new Vector2(textX, mediaOrigin.Y + (showCover ? 2f * s : 0f)),
                                      titleMaxW, onAir || vizActive ? theme.TextPrimary : theme.TextSecondary);
        }

        ImGui.SetCursorScreenPos(new Vector2(mediaOrigin.X + avail - vizSz.X, mediaOrigin.Y + (showCover ? 5f * s : 1f * s)));
        UiWidgets.AudioVisualizer(theme, "bcast_hero_viz", vizLevel, vizActive, vizSz,
                                  liveSt?.State == "Hibernating" ? theme.Info : heroAmbient, barCount: 6);

        var subY = mediaOrigin.Y + (showCover ? 28f * s : 24f * s);
        if (!string.IsNullOrEmpty(trackSub))
        {
            UiWidgets.DrawMarqueeText("bcast_hero_sub", trackSub,
                                      new Vector2(textX, subY),
                                      MathF.Max(60f * s, (mediaOrigin.X + avail) - textX),
                                      theme.TextSecondary);
        }

        var blockH = showCover ? coverSz : (string.IsNullOrEmpty(trackSub) ? 26f * s : 44f * s);
        ImGui.SetCursorScreenPos(new Vector2(mediaOrigin.X, mediaOrigin.Y + blockH));
        ImGui.Dummy(new Vector2(avail, 2f * s));

        // Compact metadata chips for LiveCapture
        if (mode == BroadcastMode.LiveCapture && liveSt is not null)
        {
            var hasChip = false;
            if (!string.IsNullOrEmpty(liveSt.CapturedProcessName))
            {
                UiWidgets.MetaChip(theme, liveSt.CapturedProcessName, heroAccent);
                hasChip = true;
            }

            if (liveSt.Active)
            {
                if (hasChip) ImGui.SameLine(0f, 5f * s);
                UiWidgets.MetaChip(theme, $"Opus {liveSt.BitrateKbps}k · 32f");
                hasChip = true;

                if (liveSt.AppliedGain > 1.05f)
                {
                    ImGui.SameLine(0f, 5f * s);
                    UiWidgets.MetaChip(theme, $"Gain x{liveSt.AppliedGain:F1}", theme.Info);
                }

                if (plugin.Configuration.LiveTransportMode == LiveTransportMode.DirectHost)
                {
                    ImGui.SameLine(0f, 5f * s);
                    UiWidgets.MetaChip(theme, L.T($"Listeners: {liveSt.DirectSubscribers}", $"直连听众: {liveSt.DirectSubscribers}"), theme.Success);
                }
            }

            var err = liveSource?.LastError ?? liveSt.Error;
            if (!string.IsNullOrWhiteSpace(err))
            {
                ImGuiHelpers.ScaledDummy(2f);
                ImGui.TextColored(theme.Danger, $"{L.T("Error", "错误")}: {err}");
            }
        }

        // Sleek progress timeline (when timeline available)
        if (timeLeft is not null && timeRight is not null)
        {
            ImGuiHelpers.ScaledDummy(3f);
            UiWidgets.SleekProgressBar(theme, progressFrac, vizActive ? heroAccent : theme.TextMuted, height: 5f, glowing: vizActive);
            var tPos = ImGui.GetCursorScreenPos();
            var tAvail = UiWidgets.AvailX();
            ImGui.TextColored(theme.TextMuted, timeLeft);
            var rW = ImGui.CalcTextSize(timeRight).X;
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(tPos.X + tAvail - rW, tPos.Y));
            ImGui.TextColored(theme.TextMuted, timeRight);
        }

        UiWidgets.SubtleDivider(theme, 4f);

        // Source Mode 4-way segmented selector (adopts cover accent when active!)
        var pickedMode = UiWidgets.SegmentedControl(theme, "bcast_mode_seg", GetModeShortLabels(), (int)mode,
                                                    height: 27f * s, accentOverride: heroAccent);
        if (pickedMode >= 0)
        {
            mode = (BroadcastMode)pickedMode;
            plugin.Configuration.BroadcastMode = mode;
            plugin.Configuration.Save();
            OnModeChanged();
        }

        ImGuiHelpers.ScaledDummy(4f);

        // Compact floating bar visibility selector
        var barMode = plugin.Configuration.BroadcastBarVisibility;
        if (!Enum.IsDefined(barMode)) barMode = BroadcastBarMode.WhileBroadcasting;
        var barRowPos = ImGui.GetCursorScreenPos();
        var barRowAvail = UiWidgets.AvailX();
        ImGui.SetCursorScreenPos(new Vector2(barRowPos.X, barRowPos.Y + (3f * s)));
        ImGui.TextColored(theme.TextMuted, L.T("Floating Bar", "悬浮播歌条"));
        var segW = MathF.Min(210f * s, barRowAvail * 0.58f);
        ImGui.SetCursorScreenPos(new Vector2(barRowPos.X + barRowAvail - segW, barRowPos.Y));
        var pickedBar = UiWidgets.SegmentedControl(theme, "bcast_barmode", GetBarModeShortLabels(), (int)barMode,
                                                   width: segW, height: 23f * s, accentOverride: heroAccent);
        ImGui.SetCursorScreenPos(new Vector2(barRowPos.X, barRowPos.Y + (23f * s)));
        ImGui.Dummy(new Vector2(barRowAvail, 0f));
        if (pickedBar >= 0)
        {
            plugin.Configuration.BroadcastBarVisibility = (BroadcastBarMode)pickedBar;
            plugin.Configuration.Save();
        }
    }

    private (string Title, string Sub, bool VizActive, float VizLevel, float ProgressFrac, string? LeftTime, string? RightTime) ResolveHeroTrack()
    {
        var broadcast = plugin.Broadcast;
        if (mode == BroadcastMode.LiveCapture)
        {
            var src = broadcast?.ActiveLiveCapture;
            if (src is null)
                return (L.T("Live Capture Ready", "实时内录就绪"),
                        L.T("Click Go Live to stream QQ Music, NetEase, Apple Music, or any app.", "点击右上角「开始播歌」，自动内录音乐软件并同步给附近玩家。"),
                        false, 0f, 0f, null, null);

            var st = src.HostStatus;
            var smtc = src.CurrentSmtcTrack;
            var title = !string.IsNullOrWhiteSpace(smtc?.DisplayName)
                            ? smtc.DisplayName
                            : !string.IsNullOrEmpty(st.CapturedProcessName)
                                ? st.CapturedProcessName
                                : L.T("Waiting for music playback...", "等待音乐播放器开始播放...");

            var sub = smtc is not null && !string.IsNullOrWhiteSpace(smtc.DisplayName)
                          ? (smtc.IsPlaying ? L.T("SMTC · Playing", "SMTC · 播放中") : L.T("SMTC · Paused", "SMTC · 已暂停"))
                          : (st.Active
                                 ? L.T("Streaming audio (no SMTC title detected)", "音频推流中（暂未检测到曲目标题）")
                                 : StatusText(broadcast?.BroadcastStatus));

            var level = st.Active && st.PeakLevel > 0.0002f ? Math.Clamp(MathF.Pow(st.PeakLevel, 0.42f), 0f, 1f) : 0f;
            var active = st.State == "Streaming" && (level > 0.01f || smtc is { IsPlaying: true });

            var lyric = st.CurrentLyric;
            if (st.Active && lyric is { DurationMs: > 0 })
            {
                var curMs = Math.Clamp(
                    lyric.PositionMs + (lyric.IsPlaying ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lyric.TimestampUnixMs) : 0),
                    0,
                    lyric.DurationMs);
                var frac = (float)(curMs / (double)lyric.DurationMs);
                return (title, sub, active, level, frac,
                        UiUtil.FormatTime(TimeSpan.FromMilliseconds(curMs)),
                        UiUtil.FormatTime(TimeSpan.FromMilliseconds(lyric.DurationMs)));
            }

            return (title, sub, active, level, 0f, null, null);
        }

        if (mode == BroadcastMode.Beefweb)
        {
            var snap = broadcast?.ActiveBeefweb?.Current;
            if (snap is null)
                return (L.T("Beefweb Standby", "Beefweb 未播放"), StatusText(broadcast?.BroadcastStatus), false, 0f, 0f, null, null);

            var label = !string.IsNullOrEmpty(snap.Meta.DisplayName) ? snap.Meta.DisplayName : Path.GetFileName(snap.FilePath);
            var total = TimeSpan.FromMilliseconds(snap.Meta.DurationMs);
            if (total > TimeSpan.Zero)
            {
                var elapsed = snap.Position + (snap.IsPlaying ? DateTimeOffset.UtcNow - snap.AsOf : TimeSpan.Zero);
                if (elapsed > total) elapsed = total;
                return (label, snap.IsPlaying ? L.T("Beefweb · Playing", "Beefweb · 播放中") : L.T("Beefweb · Paused", "Beefweb · 已暂停"),
                        snap.IsPlaying, 0f, (float)(elapsed / total), UiUtil.FormatTime(elapsed), UiUtil.FormatTime(total));
            }

            return (label, snap.IsPlaying ? L.T("Playing", "播放中") : L.T("Paused", "已暂停"), snap.IsPlaying, 0f, 0f, null, null);
        }

        var player = broadcast?.ActiveLocalSource;
        if (player?.CurrentTrack is { } tr && player.State is PlaybackState.Playing or PlaybackState.Paused)
        {
            var playing = player.State == PlaybackState.Playing;
            if (player.Position is { } pos && pos.Total > TimeSpan.Zero)
                return (tr.DisplayName, playing ? L.T("Local Queue · Playing", "本地队列 · 播放中") : L.T("Local Queue · Paused", "本地队列 · 已暂停"),
                        playing, 0f, (float)(pos.Current / pos.Total), UiUtil.FormatTime(pos.Current), UiUtil.FormatTime(pos.Total));

            return (tr.DisplayName, playing ? L.T("Playing", "播放中") : L.T("Paused", "已暂停"), playing, 0f, 0f, null, null);
        }

        return (L.T("No Track Selected", "未播放曲目"), StatusText(broadcast?.BroadcastStatus), false, 0f, 0f, null, null);
    }

    private void OnModeChanged()
    {
        switch (mode)
        {
            case BroadcastMode.Folder:
                plugin.Broadcast?.SetProvider(BroadcastProvider.Local);
                var folders = plugin.Configuration.BroadcastFolders;
                if (folders.Count > 0) _ = plugin.Broadcast?.LoadFolder(folders[0]);
                break;
            case BroadcastMode.Mod:
                plugin.Broadcast?.SetProvider(BroadcastProvider.Local);
                if (plugin.Configuration.BroadcastMod is { } mod)
                    _ = plugin.Broadcast?.LoadMod(mod, plugin.Configuration.BroadcastModGroup);
                break;
            case BroadcastMode.Beefweb:
                ReloadBeefweb();
                break;
            case BroadcastMode.LiveCapture:
                ReloadLiveCapture();
                break;
        }
    }

    internal static string StatusText(BroadcastStatusView? status) =>
        status switch
        {
            null => L.T("Not ready.", "尚未就绪。"),
            { Phase: BroadcastPhase.OffAir } => L.T("Not currently broadcasting", "当前未开启播歌"),
            { Phase: BroadcastPhase.Failed, LiveProvider: { } live } => L.T(
                $"Couldn't prepare {ProviderLabel(status.DesiredProvider)}; still broadcasting from {ProviderLabel(live)}.",
                $"无法准备 {ProviderLabel(status.DesiredProvider)}，仍在播送 {ProviderLabel(live)}。"),
            { Phase: BroadcastPhase.Failed } => L.T(
                $"Track preparation for {ProviderLabel(status.DesiredProvider)} failed.",
                $"{ProviderLabel(status.DesiredProvider)} 音频准备失败。"),
            { Phase: BroadcastPhase.Retrying, LiveProvider: { } live } => L.T(
                $"Retrying {ProviderLabel(status.DesiredProvider)}; still broadcasting from {ProviderLabel(live)}.",
                $"正在重试 {ProviderLabel(status.DesiredProvider)}，仍在播送 {ProviderLabel(live)}。"),
            { Phase: BroadcastPhase.Retrying } => L.T(
                $"Retrying {ProviderLabel(status.DesiredProvider)}...",
                $"正在重试 {ProviderLabel(status.DesiredProvider)}..."),
            { Phase: BroadcastPhase.Switching, LiveProvider: { } live } => L.T(
                $"Broadcasting from {ProviderLabel(live)}; switching to {ProviderLabel(status.DesiredProvider)}...",
                $"正在播送 {ProviderLabel(live)}，切换到 {ProviderLabel(status.DesiredProvider)} 中..."),
            { Phase: BroadcastPhase.Live, LiveProvider: { } live } => L.T(
                $"Broadcasting from {ProviderLabel(live)}.",
                $"正在播歌：{ProviderLabel(live)}"),
            { Phase: BroadcastPhase.Starting, LiveProvider: null } => L.T(
                "Starting... (make sure you're playing something below)",
                "启动中...（请确保音乐播放器正在播放）"),
            _ => L.T("Enabling...", "正在启用..."),
        };

    private static string ProviderLabel(BroadcastProvider provider) =>
        provider switch
        {
            BroadcastProvider.Local => L.T("Pulsar queue", "本地队列"),
            BroadcastProvider.Beefweb => "Beefweb",
            BroadcastProvider.LiveCapture => L.T("Live Capture", "实时内录"),
            _ => provider.ToString(),
        };

    private void ReloadLiveCapture()
    {
        var cfg = plugin.Configuration;
        _ = plugin.Broadcast?.LoadLiveCapture(cfg.BuildLiveCaptureSettings());
    }

    // =========================================================================
    // Live Capture Cards (Smart Folding Setup + CF Quota + Live Lyrics)
    // =========================================================================

    private void DrawLiveCaptureCards()
    {
        var cfg = plugin.Configuration;
        var source = plugin.Broadcast?.ActiveLiveCapture;

        DrawLiveConfigCard(cfg, source);

        if (cfg.LiveTransportMode == LiveTransportMode.Relay && !string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl))
            DrawCloudflareQuotaCard(cfg);

        if (source is not null)
            DrawLiveLyricsCard(cfg, source);
    }

    private void DrawLiveConfigCard(Configuration cfg, LiveCaptureSource? source)
    {
        var s = ImGuiHelpers.GlobalScale;
        var dirty = false;

        var transportTag = cfg.LiveTransportMode == LiveTransportMode.Relay
                               ? (!string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl)
                                      ? L.T("Relay Ready", "中继已配置")
                                      : L.T("Relay Needed", "待填中继"))
                               : L.T("Direct", "本机直连");
        var targetTag = cfg.LiveTargetMode switch
        {
            LiveTargetMode.AutoMusicPlayer => L.T("Auto", "自动识别"),
            LiveTargetMode.SpecificProcess => string.IsNullOrWhiteSpace(cfg.LiveTargetProcessName)
                                                  ? L.T("Process", "指定进程")
                                                  : cfg.LiveTargetProcessName,
            _ => L.T("System", "系统全局"),
        };
        var summary = $"{transportTag} · {targetTag} · {cfg.LiveBitrateKbps}k";

        using var card = UiWidgets.BeginCard(theme);
        if (!UiWidgets.CollapsibleHeader(theme, "live_cfg", FontAwesomeIcon.Server,
                                         L.T("Capture & Relay Setup", "采集与服务器配置"), ref liveConfigOpen, summary))
            return;

        UiWidgets.SubtleDivider(theme, 3f);

        // Capture Target segmented control
        ImGui.TextColored(theme.TextSecondary, L.T("Audio Capture Target", "音频采集目标"));
        var targetPicked = UiWidgets.SegmentedControl(theme, "live_target_seg", GetLiveTargetShortLabels(),
                                                      (int)cfg.LiveTargetMode, height: 26f * s);
        if (targetPicked >= 0)
        {
            cfg.LiveTargetMode = (LiveTargetMode)targetPicked;
            dirty = true;
        }

        if (cfg.LiveTargetMode == LiveTargetMode.SpecificProcess)
        {
            ImGuiHelpers.ScaledDummy(2f);
            var procs = source?.Processes ?? [];
            var currentLabel = cfg.LiveTargetProcessName;
            foreach (var p in procs)
            {
                if (string.Equals(p.ProcessName, cfg.LiveTargetProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    currentLabel = p.HasActiveAudioSession
                                       ? $"{p.DisplayName} {L.T("[Audio]", "[有声音]")}"
                                       : p.DisplayName;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(currentLabel)) currentLabel = L.T("(Select a process)", "（请选择进程）");

            var refreshWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SetNextItemWidth(UiWidgets.AvailX() - refreshWidth);
            if (ImGui.BeginCombo("##liveProcess", currentLabel))
            {
                if (procs.Count == 0)
                {
                    ImGui.TextDisabled(L.T("No audio processes detected. Click refresh.", "未检测到发声进程，请点击右侧刷新。"));
                }
                else
                {
                    foreach (var p in procs)
                    {
                        var label = p.HasActiveAudioSession
                                        ? $"{p.DisplayName} {L.T("[Audio]", "[有声音]")} (PID {p.ProcessId})"
                                        : $"{p.DisplayName} (PID {p.ProcessId})";
                        var isSel = string.Equals(p.ProcessName, cfg.LiveTargetProcessName, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.Selectable($"{label}##pid{p.ProcessId}", isSel))
                        {
                            cfg.LiveTargetProcessName = p.ProcessName;
                            dirty = true;
                        }
                    }
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (UiUtil.IconButton("liveRefreshProcs", FontAwesomeIcon.Sync, L.T("Refresh process list", "刷新进程列表")))
                if (source is not null)
                    _ = source.RefreshProcessesAsync();
        }
        else if (cfg.LiveTargetMode == LiveTargetMode.AutoMusicPlayer)
        {
            ImGui.TextColored(theme.TextMuted, L.T(
                "Captures QQ Music / NetEase / Apple Music / Bodian without game audio, with SMTC title & lyrics.",
                "自动内录 QQ 音乐 / 网易云 / Apple Music / 波点等（不混入游戏音效和语音），并自动同步歌名与歌词。"));
        }
        else
        {
            ImGui.TextColored(theme.TextMuted, L.T(
                "Captures all default Windows playback audio (includes game sound and voice chat).",
                "录制系统默认输出设备的全部声音（会包含游戏声音和语音聊天，建议仅作兜底）。"));
        }

        UiWidgets.SubtleDivider(theme, 4f);

        // Transport mode
        ImGui.TextColored(theme.TextSecondary, L.T("Stream Transport", "实时流传输"));
        var transPicked = UiWidgets.SegmentedControl(theme, "live_trans_seg", GetLiveTransportShortLabels(),
                                                     (int)cfg.LiveTransportMode, height: 26f * s);
        if (transPicked >= 0)
        {
            cfg.LiveTransportMode = (LiveTransportMode)transPicked;
            dirty = true;
        }

        ImGuiHelpers.ScaledDummy(2f);

        if (cfg.LiveTransportMode == LiveTransportMode.Relay)
        {
            var relayUrl = cfg.LiveRelayBaseUrl ?? "";
            var guideLabel = L.T("Free Guide", "白嫖教程");
            var guideBtnW = 92f * s;
            ImGui.SetNextItemWidth(MathF.Max(80f * s, UiWidgets.AvailX() - guideBtnW - ImGui.GetStyle().ItemSpacing.X));
            if (ImGui.InputTextWithHint("##liveRelayUrl", "wss://your-worker.workers.dev", ref relayUrl, 256))
            {
                cfg.LiveRelayBaseUrl = relayUrl;
                cfg.Save();
            }

            ImGui.SameLine();
            if (UiWidgets.AccentButton(theme, "relay_guide", guideLabel, theme.Accent, FontAwesomeIcon.BookOpen,
                                       new Vector2(guideBtnW, ImGui.GetFrameHeight()), filled: false))
                Dalamud.Utility.Util.OpenLink(RelayGuideUrl);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T(
                    "Open the GitHub tutorial for deploying a free Cloudflare Workers relay",
                    "在浏览器打开 GitHub 免费 Cloudflare Workers 中继部署教程"));

            var relayToken = cfg.LiveRelayToken ?? "";
            ImGui.SetNextItemWidth(UiWidgets.AvailX());
            if (ImGui.InputTextWithHint(
                    "##liveRelayToken",
                    L.T("Optional Relay Token (if RELAY_TOKEN secret is set)", "可选：推流密码（若中继设置了 RELAY_TOKEN）"),
                    ref relayToken, 128, ImGuiInputTextFlags.Password))
            {
                cfg.LiveRelayToken = relayToken;
                cfg.Save();
            }
        }
        else
        {
            var port = cfg.LiveDirectListenPort;
            ImGui.SetNextItemWidth(120f * s);
            if (ImGui.InputInt($"{L.T("Listen Port", "本机监听端口")}##liveDirectPort", ref port))
            {
                cfg.LiveDirectListenPort = Math.Clamp(port, 1024, 65535);
                cfg.Save();
            }

            var pubUrl = cfg.LiveDirectPublicUrl ?? "";
            ImGui.SetNextItemWidth(UiWidgets.AvailX());
            if (ImGui.InputTextWithHint(
                    "##liveDirectPubUrl",
                    L.T("Public base URL for listeners (e.g. wss://xxx.trycloudflare.com or ws://[ipv6]:17890)",
                        "听众可访问的地址（例如 wss://xxx.trycloudflare.com 或 ws://[IPv6]:17890）"),
                    ref pubUrl, 256))
            {
                cfg.LiveDirectPublicUrl = pubUrl;
                cfg.Save();
            }
        }

        ImGuiHelpers.ScaledDummy(3f);

        // Opus Bitrate segmented pills (up to 510 kbps Opus protocol max) + Apply button
        ImGui.TextColored(theme.TextSecondary, L.T("Opus Bitrate (32-bit Float Hi-Fi)", "Opus 音质码率（全链路 32-bit 浮点）"));
        var bitrateIdx = Array.IndexOf(LiveBitrateOptions, cfg.LiveBitrateKbps);
        if (bitrateIdx < 0) bitrateIdx = 2; // default highlight 256k
        var bitrateLabels = L.IsChinese ? BitrateLabelsZh : BitrateLabelsEn;

        var applyW = 76f * s;
        var sp = ImGui.GetStyle().ItemSpacing.X;
        var segW = MathF.Max(180f * s, UiWidgets.AvailX() - applyW - sp);
        var brRowPos = ImGui.GetCursorScreenPos();
        var brPicked = UiWidgets.SegmentedControl(theme, "live_bitrate_seg", bitrateLabels, bitrateIdx, width: segW, height: 27f * s);
        if (brPicked >= 0)
        {
            cfg.LiveBitrateKbps = LiveBitrateOptions[brPicked];
            dirty = true;
        }

        ImGui.SetCursorScreenPos(new Vector2(brRowPos.X + segW + sp, brRowPos.Y));
        if (UiWidgets.AccentButton(theme, "live_apply", L.T("Apply", "应用"), theme.Accent, FontAwesomeIcon.Check,
                                   new Vector2(applyW, 27f * s), filled: true))
            dirty = true;
        ImGui.SetCursorScreenPos(new Vector2(brRowPos.X, brRowPos.Y + (27f * s)));
        ImGui.Dummy(new Vector2(segW + sp + applyW, 0f));

        ImGuiHelpers.ScaledDummy(2f);
        var autoGain = cfg.LiveAutoGainEnabled;
        if (UiWidgets.ToggleSwitch(
                theme, "liveAutoGain",
                L.T("Auto Volume Boost (AGC)", "自动音量补偿（AGC）"),
                ref autoGain,
                L.T("Off = Pure Studio Pass-Through (full dynamics). Enable only if your player volume is very low.",
                    "关闭时为原音直通（100% 保留母带动态）；仅在把播放器音量调极低怕听众听不清时开启。")))
        {
            cfg.LiveAutoGainEnabled = autoGain;
            dirty = true;
        }

        if (dirty)
        {
            cfg.Save();
            plugin.ApplyLiveProxy();
            ReloadLiveCapture();
            if (cfg.LiveTransportMode == LiveTransportMode.Relay && !string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl))
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
        }

        if (cfg.DebugMode && source is not null && !string.IsNullOrWhiteSpace(source.ActiveSubscribeUrl))
        {
            UiWidgets.SubtleDivider(theme, 3f);
            ImGui.TextColored(theme.TextMuted, $"{L.T("Stream URL", "听众流地址")}: {source.ActiveSubscribeUrl}");
            if (UiWidgets.AccentButton(theme, "copy_stream_url", L.T("Copy Stream URL", "复制流地址"), theme.Accent,
                                       FontAwesomeIcon.Copy, filled: false))
                ImGui.SetClipboardText(source.ActiveSubscribeUrl);
        }
    }

    private void DrawCloudflareQuotaCard(Configuration cfg)
    {
        quotaClient.MaybeAutoRefresh(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());

        var s = ImGuiHelpers.GlobalScale;
        var loading = quotaClient.IsLoading;
        var snap = quotaClient.Current;

        string? summary = null;
        if (snap is { Ok: true, Configured: true })
        {
            var pct = snap.DoRequests is { } dr ? $"{dr.Percent:F1}%" : "";
            summary = snap.ResetsAtUtc is { } resetUtc
                          ? L.T($"DO {pct} · Resets {(int)Math.Max(0, (resetUtc - DateTimeOffset.UtcNow).TotalHours)}h",
                                $"请求 {pct} · 约 {(int)Math.Max(0, (resetUtc - DateTimeOffset.UtcNow).TotalHours)}h 重置")
                          : $"DO {pct}";
        }
        else if (loading)
        {
            summary = L.T("Fetching...", "查询中...");
        }

        using var card = UiWidgets.BeginCard(theme);
        if (!UiWidgets.CollapsibleHeader(theme, "cf_quota", FontAwesomeIcon.Cloud,
                                         L.T("Cloudflare Daily Quota", "Cloudflare 今日官方额度"), ref quotaCardOpen, summary))
            return;

        UiWidgets.SubtleDivider(theme, 3f);

        if (snap is null && loading)
        {
            ImGui.TextColored(theme.TextMuted, L.T("Fetching official daily quota from relay...", "正在向中继查询 Cloudflare 官方今日额度..."));
            return;
        }

        if (snap is null) return;

        if (!snap.Ok)
        {
            ImGui.TextColored(theme.Danger, $"{L.T("Quota query failed", "额度查询失败")}: {snap.Error ?? "Unknown error"}");
            if (UiWidgets.AccentButton(theme, "quota_retry", loading ? L.T("Refreshing...", "刷新中...") : L.T("Retry", "重试"),
                                       theme.Warning, FontAwesomeIcon.Sync, filled: false) && !loading)
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
            return;
        }

        if (!snap.Configured)
        {
            var hint = snap.IsLegacyRelay
                           ? L.T("Relay does not have /quota yet. Redeploy the latest Worker and set CF_ACCOUNT_ID + CF_API_TOKEN (see Free Guide).",
                                 "当前中继版本暂不支持额度查询，请更新中继源码并配置只读 CF_ACCOUNT_ID / CF_API_TOKEN（详见「白嫖教程」）。")
                           : L.T("Official quota display is not enabled on this relay (set read-only CF_ACCOUNT_ID & CF_API_TOKEN secrets on Worker; see Free Guide).",
                                 "中继尚未配置官方额度查询（在中继设置只读 CF_ACCOUNT_ID 与 CF_API_TOKEN 即可显示，详见「白嫖教程」）。");
            ImGui.TextColored(theme.TextMuted, hint);
            if (UiWidgets.AccentButton(theme, "quota_refresh_uncfg", loading ? L.T("Refreshing...", "刷新中...") : L.T("Refresh Quota", "刷新额度"),
                                       theme.Accent, FontAwesomeIcon.Sync, filled: false) && !loading)
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
            return;
        }

        if (snap.DoRequests is { } doReq)
        {
            DrawQuotaMetricRow(
                L.T("DO Requests", "DO 请求额度"),
                $"{doReq.Used:N0} / {doReq.Limit:N0} ({doReq.Percent:F1}%)",
                doReq.Ratio);
        }

        if (snap.DoDurationGbSeconds is { } dur)
        {
            ImGuiHelpers.ScaledDummy(4f);
            var remGbs = Math.Max(0d, dur.Limit - dur.Used);
            var remHours = remGbs / 450d;
            DrawQuotaMetricRow(
                L.T("DO Duration", "DO 计算时长"),
                L.T($"{dur.Used:N2} / {dur.Limit:N0} GB-s · ~{remHours:F0}h left",
                    $"{dur.Used:N2} / {dur.Limit:N0} GB-s · 约剩 {remHours:F0} 小时"),
                dur.Ratio);
        }

        ImGuiHelpers.ScaledDummy(4f);

        // Footer stats + refresh button
        var footerParts = new List<string>(2);
        if (snap.WorkersRequests is { } wReq)
            footerParts.Add(L.T($"Workers: {wReq.Used:N0}/{wReq.Limit:N0}", $"Worker: {wReq.Used:N0}/{wReq.Limit:N0}"));
        if (snap.ResetsAtUtc is { } reset)
        {
            var rem = reset - DateTimeOffset.UtcNow;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            footerParts.Add(L.T($"Resets {(int)rem.TotalHours}h {rem.Minutes}m",
                                $"距重置 {(int)rem.TotalHours}时{rem.Minutes}分（08:00）"));
        }

        var footPos = ImGui.GetCursorScreenPos();
        var avail = UiWidgets.AvailX();
        var refBtnW = 76f * s;

        ImGui.PushTextWrapPos(footPos.X + MathF.Max(80f * s, avail - refBtnW - (8f * s)));
        if (footerParts.Count > 0)
            ImGui.TextColored(theme.TextMuted, string.Join("  ·  ", footerParts));

        if (snap.FetchedAtUtc is { } fetched)
        {
            ImGui.TextColored(theme.TextMuted, L.T(
                $"Updated {fetched.ToLocalTime():HH:mm:ss} (CF stats lag ~1-3m)",
                $"更新于 {fetched.ToLocalTime():HH:mm:ss}（CF 官方约延迟 1~3 分钟）"));
        }
        ImGui.PopTextWrapPos();

        var afterY = ImGui.GetCursorScreenPos().Y;
        ImGui.SetCursorScreenPos(new Vector2(footPos.X + avail - refBtnW, footPos.Y));
        if (UiWidgets.AccentButton(theme, "quota_refresh", loading ? "..." : L.T("Refresh", "刷新"),
                                   theme.Accent, FontAwesomeIcon.Sync, new Vector2(refBtnW, 25f * s), filled: false) && !loading)
            quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
        ImGui.SetCursorScreenPos(new Vector2(footPos.X, MathF.Max(afterY, footPos.Y + (26f * s))));
    }

    private void DrawQuotaMetricRow(string label, string readout, double ratio)
    {
        var origin = ImGui.GetCursorScreenPos();
        var avail = UiWidgets.AvailX();
        var fillCol = ratio switch
        {
            >= 0.90d => theme.Danger,
            >= 0.70d => theme.Warning,
            _ => theme.Accent,
        };

        ImGui.TextColored(theme.TextSecondary, label);
        var rW = ImGui.CalcTextSize(readout).X;
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(origin.X + avail - rW, origin.Y));
        ImGui.TextColored(ratio >= 0.70d ? fillCol : theme.TextPrimary, readout);

        UiWidgets.SleekProgressBar(theme, (float)ratio, fillCol, height: 6f, glowing: ratio > 0.01d);
    }

    private void DrawLiveLyricsCard(Configuration cfg, LiveCaptureSource source)
    {
        var s = ImGuiHelpers.GlobalScale;
        var lyric = source.HostStatus.CurrentLyric;
        var summary = !cfg.LiveLyricsEnabled
                          ? L.T("Disabled", "已关闭")
                          : lyric is { HasSyncedLyrics: true }
                              ? $"{lyric.Source} · {cfg.LiveLyricOffsetMs / 1000.0:+0.0;-0.0;0.0}s"
                              : L.T("Enabled", "已开启");

        using var card = UiWidgets.BeginCard(theme);
        if (!UiWidgets.CollapsibleHeader(theme, "live_lyrics", FontAwesomeIcon.Music,
                                         L.T("Live Lyrics Sync", "实时歌词同步"), ref liveLyricsOpen, summary))
            return;

        UiWidgets.SubtleDivider(theme, 3f);

        var lyricsEnabled = cfg.LiveLyricsEnabled;
        if (UiWidgets.ToggleSwitch(theme, "liveLyricsEnabled",
                                   L.T("Enable Live Lyrics (3D Projection)", "启用实时歌词（角色投影同步）"),
                                   ref lyricsEnabled))
        {
            cfg.LiveLyricsEnabled = lyricsEnabled;
            cfg.Save();
            ReloadLiveCapture();
        }

        if (!cfg.LiveLyricsEnabled) return;

        ImGuiHelpers.ScaledDummy(3f);

        if (lyric is null || string.IsNullOrWhiteSpace(lyric.TrackTitle))
        {
            ImGui.TextColored(theme.TextMuted, L.T(
                "Waiting for a music player (QQ Music / NetEase / Apple Music, etc.) to start playing...",
                "等待音乐播放器（QQ 音乐 / 网易云 / Apple Music 等）开始播放歌曲..."));
        }
        else
        {
            var srcBadge = lyric.Source switch
            {
                "QQMusic" => L.T("QQ Music", "QQ音乐"),
                "NetEase" => L.T("NetEase", "网易云"),
                "Kuwo" => L.T("Kuwo / Bodian", "酷我 / 波点"),
                "LRCLIB" => "LRCLIB",
                "Loading" => L.T("Searching...", "搜索中..."),
                _ => L.T("No synced lyrics", "未匹配到滚动歌词"),
            };
            var timelineBadge = lyric.HasTimeline
                                    ? L.T("SMTC Timeline", "SMTC 精确时间轴")
                                    : L.T("Local Clock", "本地估算时间轴");
            var srcCol = lyric.HasSyncedLyrics
                             ? theme.Success
                             : lyric.Source == "Loading"
                                 ? theme.Warning
                                 : theme.Neutral;

            UiWidgets.MetaChip(theme, $"{L.T("Source", "词库")}: {srcBadge}", srcCol);
            ImGui.SameLine(0f, 6f * s);
            UiWidgets.MetaChip(theme, timelineBadge);

            // Recessed lyric preview well
            ImGuiHelpers.ScaledDummy(3f);
            var wellPos = ImGui.GetCursorScreenPos();
            var wellW = UiWidgets.AvailX();
            var mainLine = !string.IsNullOrWhiteSpace(lyric.Line)
                               ? lyric.Line
                               : lyric.HasSyncedLyrics
                                   ? L.T("(Intro / Instrumental)", "（前奏 / 间奏中）")
                                   : L.T("(No timed lyric line)", "（暂无滚动歌词）");
            var transLine = !string.IsNullOrWhiteSpace(lyric.Translation) ? lyric.Translation : null;

            var padX = 10f * s;
            var padY = 7f * s;
            var innerW = MathF.Max(40f * s, wellW - (padX * 2f));
            var mainSz = ImGui.CalcTextSize(mainLine, false, innerW);
            var transSz = transLine is not null ? ImGui.CalcTextSize(transLine, false, innerW) : Vector2.Zero;
            var wellH = (padY * 2f) + mainSz.Y + (transLine is not null ? transSz.Y + (3f * s) : 0f);

            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(wellPos, wellPos + new Vector2(wellW, wellH), UiWidgets.Col(theme.CardBgAlt), 7f * s);
            dl.AddRect(wellPos, wellPos + new Vector2(wellW, wellH), UiWidgets.Col(theme.CardBorder), 7f * s);
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(wellPos.X + padX, wellPos.Y + padY),
                       UiWidgets.Col(theme.TextPrimary), mainLine, innerW);
            if (transLine is not null)
            {
                dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(),
                           new Vector2(wellPos.X + padX, wellPos.Y + padY + mainSz.Y + (3f * s)),
                           UiWidgets.Col(theme.TextMuted), transLine, innerW);
            }

            ImGui.Dummy(new Vector2(wellW, wellH));
        }

        ImGuiHelpers.ScaledDummy(4f);

        // Timing offset controls
        ImGui.TextColored(theme.TextSecondary, $"{L.T("Timing Offset", "时间轴偏移")}: {cfg.LiveLyricOffsetMs / 1000.0:+0.0;-0.0;0.0}s");

        void NudgeOffset(int deltaMs)
        {
            cfg.LiveLyricOffsetMs = Math.Clamp(cfg.LiveLyricOffsetMs + deltaMs, -30_000, 30_000);
            cfg.Save();
            _ = source.SetLyricOffsetAsync(cfg.LiveLyricOffsetMs);
        }

        if (ImGui.SmallButton("-1s##lyricOffM1")) NudgeOffset(-1000);
        ImGui.SameLine();
        if (ImGui.SmallButton("-0.2s##lyricOffM02")) NudgeOffset(-200);
        ImGui.SameLine();
        if (ImGui.SmallButton("0##lyricOff0"))
        {
            cfg.LiveLyricOffsetMs = 0;
            cfg.Save();
            _ = source.SetLyricOffsetAsync(0);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("+0.2s##lyricOffP02")) NudgeOffset(200);
        ImGui.SameLine();
        if (ImGui.SmallButton("+1s##lyricOffP1")) NudgeOffset(1000);
        ImGui.SameLine();
        if (ImGui.SmallButton($"{L.T("Align 0:00", "归零重对齐")}##lyricResetClock"))
            _ = source.ResetLyricClockAsync(0);
    }

    // =========================================================================
    // Folder / Mod / Beefweb Sources (Preserved 100% + Theme Card Wrapped)
    // =========================================================================

    private void DrawFolder()
    {
        using (UiWidgets.BeginCard(theme, padY: 9f * ImGuiHelpers.GlobalScale))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.FolderOpen, L.T("Select Folder", "选择文件夹")))
            {
                fileDialogManager.OpenFolderDialog(L.T("Select a music folder", "选择音乐文件夹"), (success, dir) =>
                {
                    if (!success) return;
                    plugin.Configuration.BroadcastFolders = [dir];
                    plugin.Configuration.Save();
                    _ = plugin.Broadcast?.LoadFolder(dir);
                });
            }

            ImGui.SameLine();
            if (UiUtil.IconButton("folderrefresh", FontAwesomeIcon.Sync, L.T("Refresh", "刷新")))
                if (plugin.Broadcast?.ActiveLocalSource is { } source)
                    _ = source.Rescan();

            var savedFolder = plugin.Configuration.BroadcastFolders.Count > 0 ? plugin.Configuration.BroadcastFolders[0] : null;
            ImGui.SameLine();
            ImGui.TextColored(theme.TextMuted, UiUtil.Ellipsize(savedFolder ?? L.T("(no folder)", "（未选择文件夹）"), UiWidgets.AvailX()));

            DrawBrowserStatus();
        }

        DrawPlayer();
    }

    private void DrawMod()
    {
        using (UiWidgets.BeginCard(theme, padY: 9f * ImGuiHelpers.GlobalScale))
        {
            if (plugin.Penumbra?.IsAvailable is false or null)
            {
                ImGui.TextColored(theme.TextMuted, L.T("Penumbra isn't installed or hasn't finished loading.",
                                                       "未安装 Penumbra 或尚未加载完成。"));
                mods = null;
                return;
            }

            mods ??= plugin.Penumbra.GetMods();

            var selectedDir = plugin.Configuration.BroadcastMod;
            var current = selectedDir is null ? null : mods.FirstOrDefault(m => m.DirectoryName == selectedDir);
            var preview = current?.Name ?? selectedDir ?? L.T("(no mod selected)", "（未选择 Mod）");

            if (UiUtil.IconButton("modrefresh", FontAwesomeIcon.Sync, L.T("Refresh", "刷新")))
            {
                mods = plugin.Penumbra.GetMods();
                if (plugin.Broadcast?.ActiveLocalSource is { ModDirectoryName: not null } source)
                    _ = source.Rescan();
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(UiWidgets.AvailX());
            if (modCombo.Draw("##mod", preview, mods, current, out var picked))
            {
                selectedDir = picked!.DirectoryName;
                plugin.Configuration.BroadcastMod = selectedDir;
                plugin.Configuration.BroadcastModGroup = null;
                plugin.Configuration.Save();
                _ = plugin.Broadcast?.LoadMod(selectedDir, null);
            }

            DrawModGroup(selectedDir);
            DrawBrowserStatus();
        }

        DrawPlayer();
    }

    private void DrawBrowserStatus()
    {
        var status = plugin.Broadcast?.BrowserLoad;
        if (status is { Loading: true }) ImGui.TextColored(theme.TextMuted, L.T("Loading library...", "正在扫描曲库..."));
        else if (status?.Error is { } error)
            ImGui.TextColored(theme.Danger, L.T($"Library load failed: {error}", $"曲库加载失败：{error}"));
    }

    private void DrawModGroup(string? selectedMod)
    {
        var source = plugin.Broadcast?.ActiveLocalSource;
        if (source?.ModDirectoryName != selectedMod) source = null;

        var sourceView = source?.View;
        var selected = sourceView?.Browser.SelectedGroup;
        var preview = selected?.Name ?? TrackCatalog.AllFilesName;
        using (ImRaii.Disabled(sourceView is null))
        {
            ImGui.SetNextItemWidth(UiWidgets.AvailX());
            if (ImGui.BeginCombo("##modgroup", preview))
            {
                if (sourceView is not null)
                {
                    foreach (var group in sourceView.Browser.Catalog.Groups)
                    {
                        var isSelected = group.Id == selected!.Id;
                        if (ImGui.Selectable($"{group.Name} ({group.Tracks.Count})", isSelected) && !isSelected)
                        {
                            _ = source!.SelectGroup(group.Id);
                            selected = group;
                        }

                        if (isSelected) ImGui.SetItemDefaultFocus();
                    }
                }

                ImGui.EndCombo();
            }
        }

        if (sourceView is not null)
        {
            var selectedId = sourceView.Browser.SelectedGroup.Id;
            var actual = selectedId == TrackCatalog.AllFilesId ? null : selectedId;
            if (plugin.Configuration.BroadcastModGroup != actual)
            {
                plugin.Configuration.BroadcastModGroup = actual;
                plugin.Configuration.Save();
            }
        }
    }

    private void ReloadBeefweb()
    {
        var c = plugin.Configuration;
        _ = plugin.Broadcast?.LoadBeefweb(c.BeefwebPort, c.BeefwebUsername, c.BeefwebPassword, c.BeefwebTransport);
    }

    private void DrawBeefweb()
    {
        DrawBeefwebConfig();
        DrawBeefwebControls();
    }

    private void DrawBeefwebConfig()
    {
        using var card = UiWidgets.BeginCard(theme);
        UiWidgets.CardTitle(theme, FontAwesomeIcon.Plug, L.T("Beefweb Connection", "Beefweb 连接配置"));
        ImGuiHelpers.ScaledDummy(3f);

        var c = plugin.Configuration;
        var status = plugin.Broadcast?.ActiveBeefweb?.Status;
        var connected = status?.Connected ?? false;

        UiWidgets.StatusPill(theme,
                             connected
                                 ? L.T($"Connected · localhost:{c.BeefwebPort}", $"已连接 · localhost:{c.BeefwebPort}")
                                 : L.T("Not Detected", "未检测到播放器"),
                             connected ? theme.Success : theme.Danger,
                             pulsing: connected);

        if (!connected)
        {
            ImGuiHelpers.ScaledDummy(2f);
            ImGui.TextColored(theme.TextMuted, L.T(
                $"Ensure foobar2000/DeaDBeeF is running with the beefweb plugin on localhost:{c.BeefwebPort}.",
                $"请确认 foobar2000 / DeaDBeeF 已安装 beefweb 插件并监听 localhost:{c.BeefwebPort}。"));
        }

        ImGuiHelpers.ScaledDummy(3f);

        var port = c.BeefwebPort;
        ImGui.SetNextItemWidth(90f * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt($"{L.T("Port", "端口")}##bwPort", ref port))
            c.BeefwebPort = Math.Clamp(port, 1, 65535);
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            c.Save();
            ReloadBeefweb();
        }

        if (ImGui.TreeNode($"{L.T("Advanced", "高级选项")}##bwAdv"))
        {
            var user = c.BeefwebUsername ?? "";
            var pass = c.BeefwebPassword ?? "";
            var reload = false;
            ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
            if (ImGui.InputText($"{L.T("Username", "用户名")}##bwUser", ref user, 128))
                c.BeefwebUsername = user.Length == 0 ? null : user;
            if (ImGui.IsItemDeactivatedAfterEdit()) reload = true;
            ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
            if (ImGui.InputText($"{L.T("Password", "密码")}##bwPass", ref pass, 128, ImGuiInputTextFlags.Password))
                c.BeefwebPassword = pass.Length == 0 ? null : pass;
            if (ImGui.IsItemDeactivatedAfterEdit()) reload = true;

            var sse = c.BeefwebTransport == BeefwebTransport.Sse;
            if (UiWidgets.ToggleSwitch(theme, "bwSse", L.T("Use SSE push (recommended)", "使用 SSE 推送（推荐）"), ref sse))
            {
                c.BeefwebTransport = sse ? BeefwebTransport.Sse : BeefwebTransport.Polling;
                reload = true;
            }

            if (reload)
            {
                c.Save();
                ReloadBeefweb();
            }

            ImGui.TreePop();
        }
    }

    private void DrawBeefwebControls()
    {
        if (plugin.Broadcast?.ActiveBeefweb?.Status.Connected != true) return;

        using var card = UiWidgets.BeginCard(theme);
        UiWidgets.CardTitle(theme, FontAwesomeIcon.PlayCircle, L.T("Playback Controls", "播放控制"));
        ImGuiHelpers.ScaledDummy(3f);

        var uns = plugin.Broadcast?.ActiveBeefweb?.Status.Unsyncable;
        if (uns != null)
        {
            var reason = uns.Reason switch
            {
                UnsyncableReason.InternetRadio => L.T("internet radio", "网络电台"),
                UnsyncableReason.CdAudio => L.T("CD audio", "CD 音轨"),
                UnsyncableReason.Archive => L.T("inside an archive", "压缩包内文件"),
                _ => L.T("not a local file", "非本地文件"),
            };
            ImGui.TextColored(theme.Warning,
                              L.T($"Can't sync '{uns.Track}' ({reason})", $"无法同步“{uns.Track}”（{reason}）"));
            ImGuiHelpers.ScaledDummy(3f);
        }

        if (plugin.Broadcast?.ActiveBeefweb is { } watcher)
            DrawTransport(watcher);
    }

    internal static void DrawTransport(Watcher watcher)
    {
        using var disabled = ImRaii.Disabled(!watcher.Status.Connected);
        var playing = watcher.Current is { IsPlaying: true };
        if (UiUtil.IconButton("bwplay", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                              playing ? L.T("Pause", "暂停") : L.T("Play", "播放")))
            watcher.TogglePlay();
        ImGui.SameLine();
        if (UiUtil.IconButton("bwstop", FontAwesomeIcon.Stop, L.T("Stop", "停止"))) watcher.StopPlayback();
        ImGui.SameLine();
        if (UiUtil.IconButton("bwprev", FontAwesomeIcon.Backward, L.T("Previous", "上一首"))) watcher.Previous();
        ImGui.SameLine();
        if (UiUtil.IconButton("bwnext", FontAwesomeIcon.Forward, L.T("Next", "下一首"))) watcher.Next();
    }

    internal static void DrawTransport(LocalSource player)
    {
        var playing = player.State == PlaybackState.Playing;
        if (UiUtil.IconButton("playpause", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                              playing ? L.T("Pause", "暂停") :
                              player.State == PlaybackState.Paused ? L.T("Resume", "继续") : L.T("Play", "播放")))
        {
            if (playing) player.Pause();
            else if (player.State == PlaybackState.Paused) player.Resume();
            else player.Play();
        }

        ImGui.SameLine();
        if (UiUtil.IconButton("stop", FontAwesomeIcon.Stop, L.T("Stop", "停止"))) player.Stop();
        ImGui.SameLine();
        if (UiUtil.IconButton("prev", FontAwesomeIcon.Backward, L.T("Previous", "上一首"))) player.Prev();
        ImGui.SameLine();
        if (UiUtil.IconButton("next", FontAwesomeIcon.Forward, L.T("Next", "下一首"))) player.Next();
    }

    private void DrawPlayer()
    {
        var player = plugin.Broadcast?.ActiveLocalSource;
        plugin.Monitor.Sync(player);

        if (player is null)
        {
            ImGui.TextColored(theme.TextMuted, L.T("Nothing loaded.", "未加载曲库。"));
            return;
        }

        using (UiWidgets.BeginCard(theme, padY: 10f * ImGuiHelpers.GlobalScale))
        {
            DrawControls(player);
            DrawSeek(player);
            DrawUpNext(player);
        }

        DrawLibrary(player);
    }

    private void DrawUpNext(LocalSource player)
    {
        var queue = player.Queue;
        var upcoming = player.UpNext;
        var selectedIndex = selectedQueueId is { } selected
                                ? Enumerable.Range(0, queue.Count).FirstOrDefault(i => queue[i].Id == selected, -1)
                                : -1;
        if (selectedIndex < 0) selectedQueueId = null;

        using (ImRaii.Disabled(selectedQueueId is null))
        {
            using (ImRaii.Disabled(selectedIndex <= 0))
            {
                if (UiUtil.IconButton("queueup", FontAwesomeIcon.ArrowUp, L.T("Move up", "上移")) &&
                    selectedQueueId is { } moveUp)
                    player.Move(moveUp, -1);
            }

            ImGui.SameLine();
            using (ImRaii.Disabled(selectedIndex < 0 || selectedIndex + 1 >= queue.Count))
            {
                if (UiUtil.IconButton("queuedown", FontAwesomeIcon.ArrowDown, L.T("Move down", "下移")) &&
                    selectedQueueId is { } moveDown)
                    player.Move(moveDown, 1);
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(selectedQueueId is null))
        {
            if (UiUtil.IconButton("queueremove", FontAwesomeIcon.Trash, L.T("Remove from manual queue", "从插播队列移除")) &&
                selectedQueueId is { } remove)
            {
                player.Remove(remove);
                selectedQueueId = null;
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(upcoming.Count(item => !item.IsQueued) < 2))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Random, L.T("Shuffle", "随机打乱")))
                player.ShuffleUpcoming();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Shuffle source tracks (doesn't affect manual queue)", "随机打乱来源曲目（不影响手动插播队列）"));
        ImGui.SameLine();
        using (ImRaii.Disabled(queue.Count == 0))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Ban, L.T("Clear", "清空")))
            {
                player.ClearQueue();
                selectedQueueId = null;
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Clear manual queue (source playback continues)", "清空手动插播队列（不影响当前播放）"));

        var upNextHeight = (4.5f * ImGui.GetTextLineHeightWithSpacing()) + (2f * ImGui.GetStyle().FramePadding.Y);
        using var childBg = ImRaii.PushColor(ImGuiCol.ChildBg, theme.CardBgAlt);
        using var queueChild = ImRaii.Child("upnext", new Vector2(UiWidgets.AvailX(), upNextHeight), true);
        if (!queueChild.Success) return;

        var current = player.State is PlaybackState.Playing or PlaybackState.Paused ? player.CurrentTrack : null;
        if (current is not null)
        {
            var rowY = ImGui.GetCursorPosY();
            DrawPlaybackIcon(FontAwesomeIcon.Music, theme.Accent, rowY);
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY);
            ImGui.TextColored(theme.Accent, current.DisplayName);
        }
        else
        {
            var rowY = ImGui.GetCursorPosY();
            DrawPlaybackIcon(FontAwesomeIcon.Stop, theme.Neutral, rowY);
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY);
            ImGui.TextDisabled(L.T("Not playing", "未在播放"));
        }

        if (upcoming.Count == 0) return;

        for (var i = 0; i < upcoming.Count; i++)
        {
            var item = upcoming[i];
            var track = item.Track;
            var prefix = $"{i + 1}.";
            if (item.QueueEntryId is { } id)
            {
                var label = $"{prefix} {track.DisplayName}";
                var labelPos = ImGui.GetCursorScreenPos();
                if (ImGui.Selectable($"{label}  ##q{id.Value}", selectedQueueId == id))
                    selectedQueueId = id;
                var queuedTagX = labelPos.X + ImGui.CalcTextSize($"{label}  ").X;
                ImGui.GetWindowDrawList()
                     .AddText(new Vector2(queuedTagX, labelPos.Y), ImGui.GetColorU32(theme.QueueAccent),
                              L.T("[queued]", "[已排队]"));
                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                {
                    player.Play(id);
                    selectedQueueId = null;
                }

                if (ImGui.BeginPopupContextItem($"upnextctx{id.Value}"))
                {
                    if (ImGui.MenuItem(L.T("Play now", "立即播放")))
                    {
                        player.Play(id);
                        selectedQueueId = null;
                    }

                    if (ImGui.MenuItem(L.T("Remove from queue", "移出队列")))
                    {
                        player.Remove(id);
                        selectedQueueId = null;
                    }

                    ImGui.EndPopup();
                }
            }
            else
            {
                ImGui.TextDisabled($"{prefix} {track.DisplayName}");
                if (ImGui.BeginPopupContextItem($"upnextsource{i}"))
                {
                    if (ImGui.MenuItem(L.T("Play now", "立即播放"))) player.PlayFromActiveSource(track);
                    if (ImGui.MenuItem(L.T("Play next", "下一首播放"))) player.AddNext(track);
                    ImGui.EndPopup();
                }
            }
        }
    }

    private void DrawControls(LocalSource player)
    {
        DrawTransport(player);
        ImGui.SameLine();
        DrawMonitorVolume(theme, plugin.Monitor, player);
    }

    internal static void DrawMonitorVolume(UiTheme theme, MonitorVolume monitor, LocalSource player)
    {
        var s = ImGuiHelpers.GlobalScale;
        var rowY = ImGui.GetCursorPosY();
        var muteWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        var pctW = 36f * s;
        var avail = UiWidgets.AvailX();
        var sliderW = MathF.Max(50f * s, avail - muteWidth - pctW - (4f * s));

        var sliderPos = UiUtil.AmplitudeToSlider(monitor.Volume);
        var sl = UiWidgets.SlimSlider(theme, "bcastvol", ref sliderPos, 0f, 1f, sliderW, true,
                                      monitor.Muted ? theme.TextMuted : null);
        if (sl.Changed) monitor.Set(player, UiUtil.SliderToAmplitude(sliderPos));
        if (sl.Deactivated) monitor.Save();

        ImGui.SameLine(0f, 4f * s);
        ImGui.SetCursorPosY(rowY + (2f * s));
        var pctText = monitor.Muted ? L.T("Mute", "静音") : $"{sliderPos * 100f:0}%";
        ImGui.TextColored(monitor.Muted ? theme.Danger : theme.TextSecondary, pctText);

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY);
        if (UiUtil.IconButton("bcastmute", monitor.Muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                              monitor.Muted ? L.T("Unmute", "取消静音") : L.T("Mute", "静音")))
            monitor.ToggleMute(player);
    }

    private void DrawSeek(LocalSource player)
    {
        var pos = player.Position;
        if (pos is null || pos.Total <= TimeSpan.Zero)
        {
            seek.Reset();
            var empty = 0f;
            using var disabled = ImRaii.Disabled();
            UiUtil.Scrubber(theme, "##seek", ref empty, 1f, false, "0:00 / 0:00");
            return;
        }

        var total = (float)pos.Total.TotalSeconds;
        var shown = TimeSpan.FromSeconds(seek.Track((float)pos.Current.TotalSeconds));
        var trailing = $"{UiUtil.FormatTime(shown)} / {UiUtil.FormatTime(pos.Total)}";
        var r = UiUtil.Scrubber(theme, "##seek", ref seek.Value, total, player.State == PlaybackState.Playing, trailing);

        if (seek.Apply(r) is { } target)
            player.Seek(TimeSpan.FromSeconds(target));
    }

    private void DrawLibrary(LocalSource player)
    {
        var tracks = player.Library;
        var currentPath = player.State is PlaybackState.Playing or PlaybackState.Paused
                              ? player.CurrentTrack?.FilePath
                              : null;

        var tracksChanged = !ReferenceEquals(tracks, lastTracks);
        if (tracksChanged || libFilter != lastLibFilter)
        {
            if (tracksChanged)
            {
                lastScrolledIndex = -1;
                selectedLibraryIndex = -1;
            }

            lastTracks = tracks;
            lastLibFilter = libFilter;
            filteredTracks.Clear();
            for (var i = 0; i < tracks.Count; i++)
            {
                var rel = tracks[i].RelativePath;
                if (libFilter.Length != 0 &&
                    !rel.Contains(libFilter, StringComparison.OrdinalIgnoreCase) &&
                    !tracks[i].DisplayName.Contains(libFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                var slash = rel.LastIndexOf('/');
                var name = tracks[i].DisplayName;
                var dir = slash < 0 ? "" : rel[..slash];
                filteredTracks.Add((i, name, dir, rel));
            }
        }

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##libfilter", L.T("Search library...", "搜索曲库..."), ref libFilter, 256);

        var queueIndexes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < player.Queue.Count; i++)
        {
            var path = player.Queue[i].Track.FilePath;
            if (!queueIndexes.TryGetValue(path, out var indexes))
                queueIndexes[path] = indexes = [];
            indexes.Add(i + 1);
        }

        if (selectedLibraryIndex >= tracks.Count) selectedLibraryIndex = -1;
        var setActiveText = L.T("Set Active", "设为来源");
        var setActiveWidth = ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Check, setActiveText);
        var setActiveX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - setActiveWidth;
        using (ImRaii.Disabled(selectedLibraryIndex < 0))
        {
            var selected = selectedLibraryIndex >= 0 ? tracks[selectedLibraryIndex] : null;
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plus, L.T("Queue", "队列")) &&
                selected is not null)
                player.AddToEnd(selected);
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.StepForward, L.T("Next", "下一首")) &&
                selected is not null)
                player.AddNext(selected);
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Play, L.T("Play", "播放")) &&
                selected is not null)
                player.PlayNow(selected);
        }

        if (!player.View.Browser.SelectedGroupIsActive)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), setActiveX));
            using (ImRaii.Disabled(tracks.Count == 0))
            {
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Check, setActiveText))
                    player.SetActiveSource();
            }
        }

        var currentIndex = currentPath is null
                               ? -1
                               : Enumerable.Range(0, tracks.Count)
                                           .FirstOrDefault(
                                               i => string.Equals(tracks[i].FilePath, currentPath,
                                                                  StringComparison.OrdinalIgnoreCase), -1);
        var scrollToCurrent = currentIndex != lastScrolledIndex;
        var currentDisplay = -1;
        if (scrollToCurrent && currentIndex >= 0)
        {
            for (var d = 0; d < filteredTracks.Count; d++)
                if (filteredTracks[d].Index == currentIndex)
                {
                    currentDisplay = d;
                    break;
                }
        }

        using var hover = ImRaii.PushColor(ImGuiCol.HeaderHovered, theme.Accent with { W = 0.16f })
                                .Push(ImGuiCol.HeaderActive, theme.Accent with { W = 0.28f })
                                .Push(ImGuiCol.ChildBg, theme.CardBg);

        using var lib = ImRaii.Child("library", Vector2.Zero, true);
        if (!lib.Success || filteredTracks.Count == 0)
            return;

        var playingIcon = FontAwesomeIcon.Music.ToIconString();
        ImFontPtr playingIconFont;
        float playingIconFontSize;
        using (theme.IconTextFont.Push())
        {
            playingIconFont = ImGui.GetFont();
            playingIconFontSize = ImGui.GetFontSize();
        }

        float markerWidth;
        float queueAfterIcon;
        using (theme.IconTextFont.Push())
        {
            markerWidth = ImGui.CalcTextSize(playingIcon).X;
            queueAfterIcon = ImGui.CalcTextSize($"{playingIcon} ").X;
            foreach (var positions in queueIndexes.Values)
                markerWidth = MathF.Max(markerWidth, ImGui.CalcTextSize(QueuePositionsLabel(positions)).X);
            if (currentIndex >= 0)
            {
                var currentQueued = QueuePositionsLabel(queueIndexes.GetValueOrDefault(tracks[currentIndex].FilePath));
                if (currentQueued.Length > 0)
                    markerWidth = MathF.Max(markerWidth, ImGui.CalcTextSize($"{playingIcon} {currentQueued}").X);
            }
        }

        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(filteredTracks.Count);
        if (currentDisplay >= 0)
            clipper.ForceDisplayRangeByIndices(currentDisplay, currentDisplay + 1);
        while (clipper.Step())
            for (var d = clipper.DisplayStart; d < clipper.DisplayEnd; d++)
            {
                var (index, name, dir, rel) = filteredTracks[d];
                var isCurrent = index == currentIndex;

                if (isCurrent)
                {
                    ImGui.PushStyleColor(ImGuiCol.Header, theme.Accent with { W = 0.25f });
                    ImGui.PushStyleColor(ImGuiCol.Text, theme.Accent);
                }

                var rowX = ImGui.GetCursorPosX();
                var markerX = ImGui.GetCursorScreenPos().X;
                var queued = QueuePositionsLabel(queueIndexes.GetValueOrDefault(tracks[index].FilePath));
                ImGui.SetCursorPosX(rowX + markerWidth + ImGui.GetStyle().ItemSpacing.X);
                var textY = ImGui.GetCursorScreenPos().Y;
                if (ImGui.Selectable($"{name}##t{index}", selectedLibraryIndex == index))
                    selectedLibraryIndex = index;
                var drawList = ImGui.GetWindowDrawList();
                if (isCurrent)
                {
                    drawList.AddText(playingIconFont, playingIconFontSize, new Vector2(markerX, textY),
                                     ImGui.GetColorU32(theme.Accent), playingIcon);
                }

                if (queued.Length > 0)
                {
                    drawList.AddText(playingIconFont, playingIconFontSize,
                                     new Vector2(markerX + (isCurrent ? queueAfterIcon : 0f), textY),
                                     ImGui.GetColorU32(theme.QueueAccent), queued);
                }

                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    player.PlayNow(tracks[index]);
                if (ImGui.BeginPopupContextItem($"trackctx{index}"))
                {
                    if (ImGui.MenuItem(L.T("Add to queue", "加入队列"))) player.AddToEnd(tracks[index]);
                    if (ImGui.MenuItem(L.T("Play next", "下一首播放"))) player.AddNext(tracks[index]);
                    if (ImGui.MenuItem(L.T("Play now", "立即播放"))) player.PlayNow(tracks[index]);
                    ImGui.EndPopup();
                }

                if (isCurrent)
                    ImGui.PopStyleColor(2);

                if (dir.Length > 0)
                {
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(rel);
                    ImGui.SameLine();
                    ImGui.TextDisabled(dir);
                }

                if (scrollToCurrent && d == currentDisplay)
                    ImGui.SetScrollHereY(0.5f);
            }

        clipper.End();
        clipper.Destroy();
        if (scrollToCurrent) lastScrolledIndex = currentIndex;
    }

    internal static string QueuePositionsLabel(IReadOnlyList<int>? queuePositions) =>
        queuePositions is { Count: > 0 } ? $"[{string.Join(",", queuePositions)}]" : "";

    private void DrawPlaybackIcon(FontAwesomeIcon icon, Vector4 color, float rowY)
    {
        var rowHeight = ImGui.GetTextLineHeight();
        using (theme.IconTextFont.Push())
        {
            var iconHeight = ImGui.GetTextLineHeight();
            ImGui.SetCursorPosY(rowY + MathF.Max(0f, (rowHeight - iconHeight) * 0.5f));
            ImGui.TextColored(color, icon.ToIconString());
        }
    }
}
