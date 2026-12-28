using System;
using System.Diagnostics;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Pulsar.Common.Api;
using Pulsar.Playback;

namespace Pulsar.Windows;

internal sealed class ConfigTab(Plugin plugin, FileDialogManager fileDialogManager, UiTheme theme) : IDisposable
{
    private static readonly string[] SubLabelsEn = ["General", "Lyrics", "Proxy", "Tools"];
    private static readonly string[] SubLabelsZh = ["外观与常规", "角色歌词", "网络代理", "高级工具"];
    private static readonly string[] ListenBarLabelsEn = ["Nearby", "Playing", "Always", "Never"];
    private static readonly string[] ListenBarLabelsZh = ["有人时", "收听时", "始终", "隐藏"];
    private static readonly string[] BcastBarLabelsEn = ["Live", "Always", "Never"];
    private static readonly string[] BcastBarLabelsZh = ["播歌时", "始终", "隐藏"];
    private static readonly string[] LangLabelsEn = ["Auto", "简体中文", "English"];
    private static readonly string[] LangLabelsZh = ["跟随系统", "简体中文", "English"];
    private static readonly string[] LayoutLabelsEn = ["Overhead", "Both Sides", "Right", "Left"];
    private static readonly string[] LayoutLabelsZh = ["头顶横向", "双侧竖排", "右侧竖排", "左侧竖排"];
    private static readonly string[] ProxyModeLabelsEn = ["System (Auto-Direct)", "Custom Proxy", "Direct"];
    private static readonly string[] ProxyModeLabelsZh = ["系统代理·自动回退", "自定义代理", "直接连接"];

    private int subTab; // 0=Appearance & General, 1=Lyrics, 2=Proxy, 3=Tools
    private bool notifyOpen;

    private string inputFolder = "";
    private string outputFolder = "";
    private Task? conversion;
    private CancellationTokenSource? cancellation;
    private ScdConversionProgress progress = new();

    private CancellationTokenSource? proxyTestCts;
    private volatile bool proxyTesting;
    private volatile string? proxyTestResult;
    private volatile bool proxyTestOk;

    public void Dispose()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        proxyTestCts?.Cancel();
        proxyTestCts?.Dispose();
    }

    public void Draw()
    {
        var s = ImGuiHelpers.GlobalScale;
        var subLabels = L.IsChinese ? SubLabelsZh : SubLabelsEn;

        var picked = UiWidgets.SegmentedControl(theme, "cfg_subtabs", subLabels, subTab, height: 28f * s);
        if (picked >= 0) subTab = picked;
        ImGuiHelpers.ScaledDummy(6f);

        using var child = ImRaii.Child("##config-scroll");
        if (!child) return;

        switch (subTab)
        {
            case 0:
                DrawAppearanceAndGeneral();
                break;
            case 1:
                DrawOverheadLyricsSubTab();
                break;
            case 2:
                DrawLiveProxySubTab();
                break;
            case 3:
                DrawAdvancedToolsSubTab();
                break;
        }
    }

    // =========================================================================
    // Sub-tab 0: Appearance & General
    // =========================================================================

    private void DrawAppearanceAndGeneral()
    {
        var cfg = plugin.Configuration;
        var s = ImGuiHelpers.GlobalScale;

        // 1. UI Theme Swatches
        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.Palette, L.T("UI Theme", "界面主题配色"),
                                UiTheme.GetThemeName(cfg.UiTheme));
            ImGuiHelpers.ScaledDummy(4f);

            var currentTheme = cfg.UiTheme;
            if (UiWidgets.ThemeSwatchGrid(theme, ref currentTheme))
            {
                cfg.UiTheme = currentTheme;
                theme.SetPreset(currentTheme);
                cfg.Save();
            }

            if (FestiveTheme.ShouldShowConfigToggle())
            {
                UiWidgets.SubtleDivider(theme, 4f);
                DrawSwitch("seasonalTheme",
                           L.T("Enable Spring Festival limited theme", "开启春节限定主题（瑞雪迎春）"),
                           cfg.EnableSeasonalTheme,
                           v => cfg.EnableSeasonalTheme = v,
                           L.T("Seasonal theme active Lunar Dec 28 – Jan 15. Turn off to restore your regular theme.",
                               "农历腊月廿八至正月十五限时生效，关闭后恢复上方所选的常规主题。"));
            }
        }

        // 2. Floating Control Bars Style & Behavior
        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.WindowRestore, L.T("Floating Control Bars", "悬浮控制条样式"),
                                UiTheme.GetBarStyleName(cfg.ControlBarStyle));
            ImGuiHelpers.ScaledDummy(4f);

            var barStyle = cfg.ControlBarStyle;
            if (UiWidgets.BarStyleSelector(theme, ref barStyle))
            {
                cfg.ControlBarStyle = barStyle;
                cfg.Save();
            }

            UiWidgets.SubtleDivider(theme, 4f);

            // Listening & Broadcast bar visibility selectors
            var availRow = UiWidgets.AvailX();
            var segW = MathF.Min(260f * s, availRow * 0.64f);

            var listenBarLabels = L.IsChinese ? ListenBarLabelsZh : ListenBarLabelsEn;
            var listenBarIdx = Math.Max(0, Array.IndexOf(ListeningBar.BarModes, cfg.ListeningBarVisibility));
            var lRowPos = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(new Vector2(lRowPos.X, lRowPos.Y + (3f * s)));
            ImGui.TextColored(theme.TextSecondary, L.T("Listening bar", "收听悬浮条"));
            ImGui.SetCursorScreenPos(new Vector2(lRowPos.X + availRow - segW, lRowPos.Y));
            var lPicked = UiWidgets.SegmentedControl(theme, "cfg_listen_bar_mode", listenBarLabels, listenBarIdx,
                                                     width: segW, height: 24f * s);
            ImGui.SetCursorScreenPos(new Vector2(lRowPos.X, lRowPos.Y + (28f * s)));
            ImGui.Dummy(new Vector2(availRow, 0f));
            if (lPicked >= 0)
            {
                cfg.ListeningBarVisibility = ListeningBar.BarModes[lPicked];
                cfg.Save();
            }

            var bcastBarLabels = L.IsChinese ? BcastBarLabelsZh : BcastBarLabelsEn;
            var bcastBarMode = Enum.IsDefined(cfg.BroadcastBarVisibility)
                                   ? cfg.BroadcastBarVisibility
                                   : BroadcastBarMode.WhileBroadcasting;
            var bRowPos = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(new Vector2(bRowPos.X, bRowPos.Y + (3f * s)));
            ImGui.TextColored(theme.TextSecondary, L.T("Broadcast bar", "播歌悬浮条"));
            ImGui.SetCursorScreenPos(new Vector2(bRowPos.X + availRow - segW, bRowPos.Y));
            var bPicked = UiWidgets.SegmentedControl(theme, "cfg_bcast_bar_mode", bcastBarLabels, (int)bcastBarMode,
                                                     width: segW, height: 24f * s);
            ImGui.SetCursorScreenPos(new Vector2(bRowPos.X, bRowPos.Y + (28f * s)));
            ImGui.Dummy(new Vector2(availRow, 0f));
            if (bPicked >= 0)
            {
                cfg.BroadcastBarVisibility = (BroadcastBarMode)bPicked;
                cfg.Save();
            }

            UiWidgets.SubtleDivider(theme, 4f);

            var opacity = Math.Clamp(cfg.ControlBarOpacity, ControlBar.MinOpacity, 1f);
            var opRes = UiWidgets.LabeledSlimSlider(theme, "bar_opacity",
                                                    L.T("Idle Opacity", "静置不透明度"),
                                                    $"{opacity * 100f:0}%",
                                                    ref opacity, ControlBar.MinOpacity, 1f);
            if (opRes.Changed)
                cfg.ControlBarOpacity = MathF.Max(ControlBar.MinOpacity, MathF.Round(opacity, 2));
            if (opRes.Deactivated)
                cfg.Save();

            DrawSwitch("barHoverOpaque",
                       L.T("Full opacity on hover", "鼠标悬停时平滑恢复不透明"),
                       cfg.ControlBarOpaqueOnHover,
                       v => cfg.ControlBarOpaqueOnHover = v);
            DrawSwitch("barLock",
                       L.T("Lock bar position & width", "锁定悬浮控制条位置与宽度"),
                       cfg.LockControlBars,
                       v => cfg.LockControlBars = v);
            DrawSwitch("barHideGpose",
                       L.T("Hide control bars in GPose", "在集体动作（GPose）中自动隐藏"),
                       cfg.HideControlBarsInGpose,
                       v => cfg.HideControlBarsInGpose = v);
        }

        // 3. Language & In-Game BGM
        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.Globe, L.T("Language & Audio", "语言与游戏音效"));
            ImGuiHelpers.ScaledDummy(4f);

            var langLabels = L.IsChinese ? LangLabelsZh : LangLabelsEn;
            var langPicked = UiWidgets.SegmentedControl(theme, "ui_lang_seg", langLabels, (int)cfg.Language, height: 26f * s);
            if (langPicked >= 0)
            {
                cfg.Language = (UiLanguage)langPicked;
                L.SetLanguage(cfg.Language);
                cfg.Save();
            }

            UiWidgets.SubtleDivider(theme, 4f);
            ImGui.TextColored(theme.TextSecondary, L.T("Auto-mute in-game BGM", "自动静音游戏背景音乐（BGM）"));

            DrawSwitch("bgmListen",
                       L.T("While listening to someone else", "正在收听他人播歌时"),
                       cfg.MuteGameBgmWhileListening,
                       v =>
                       {
                           cfg.MuteGameBgmWhileListening = v;
                           plugin.RefreshBgmMute();
                       });
            DrawSwitch("bgmBroadcast",
                       L.T("While broadcasting or monitoring locally", "正在播歌或本地监听时"),
                       cfg.MuteGameBgmWhileBroadcasting,
                       v =>
                       {
                           cfg.MuteGameBgmWhileBroadcasting = v;
                           plugin.RefreshBgmMute();
                       });
        }

        // 4. Chat Notifications (Collapsible Card)
        var enabledCount =
            (cfg.NotifyNearbyBroadcaster ? 1 : 0) +
            (cfg.NotifyNearbyBroadcasterAutoPlayOff ? 1 : 0) +
            (cfg.NotifyNearbyBroadcasterWhileBroadcasting ? 1 : 0) +
            (cfg.NotifyMutedPlayback ? 1 : 0) +
            (cfg.NotifyListeningTrackChanged ? 1 : 0) +
            (cfg.NotifyUnsyncableBroadcast ? 1 : 0);

        using (UiWidgets.BeginCard(theme))
        {
            if (UiWidgets.CollapsibleHeader(theme, "cfg_notify", FontAwesomeIcon.Bell,
                                            L.T("Notifications", "消息提醒"), ref notifyOpen,
                                            L.T($"{enabledCount} / 6 active", $"已开启 {enabledCount} / 6")))
            {
                UiWidgets.SubtleDivider(theme, 3f);
                DrawSwitch("notifyCornerToast",
                           L.T("Show bottom-right notification popups", "在屏幕右下角弹出主题通知弹窗"),
                           cfg.ShowCornerNotifications,
                           v => cfg.ShowCornerNotifications = v,
                           L.T("Displays themed toast popups in the bottom-right corner alongside chat alerts.",
                               "同步在屏幕右下角以当前主题样式弹出提醒，不抢占游戏焦点，点击可关闭。"));

                UiWidgets.SubtleDivider(theme, 3f);
                ImGui.TextColored(theme.TextMuted, L.T("Notify when a nearby broadcaster is detected:", "检测到附近有人播歌时提醒："));

                DrawSwitch("notifyNormal", L.T("Normally", "正常情况"),
                           cfg.NotifyNearbyBroadcaster, v => cfg.NotifyNearbyBroadcaster = v);
                DrawSwitch("notifyAutoOff", L.T("When Auto-play is Off", "当「自动收听」关闭时"),
                           cfg.NotifyNearbyBroadcasterAutoPlayOff, v => cfg.NotifyNearbyBroadcasterAutoPlayOff = v);
                DrawSwitch("notifyWhileBcast", L.T("While you are broadcasting", "当你自己正在播歌时"),
                           cfg.NotifyNearbyBroadcasterWhileBroadcasting, v => cfg.NotifyNearbyBroadcasterWhileBroadcasting = v);

                UiWidgets.SubtleDivider(theme, 3f);

                DrawSwitch("notifyMuted", L.T("Playback starts while volume is muted / 0", "开始收听但音量静音或为 0 时提醒"),
                           cfg.NotifyMutedPlayback, v => cfg.NotifyMutedPlayback = v);
                DrawSwitch("notifyTrack", L.T("When the song changes", "切换歌曲时提醒"),
                           cfg.NotifyListeningTrackChanged, v => cfg.NotifyListeningTrackChanged = v);
                DrawSwitch("notifyUnsync", L.T("When a Beefweb track cannot sync", "Beefweb 音源无法同步时提醒"),
                           cfg.NotifyUnsyncableBroadcast, v => cfg.NotifyUnsyncableBroadcast = v);
            }
        }
    }

    // =========================================================================
    // Sub-tab 1: Overhead / Projected 3D Lyrics
    // =========================================================================

    private void DrawOverheadLyricsSubTab()
    {
        var cfg = plugin.Configuration;
        var s = ImGuiHelpers.GlobalScale;

        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.CommentDots, L.T("Projected Character Lyrics", "角色投影歌词"));
            ImGuiHelpers.ScaledDummy(3f);

            DrawSwitch("overheadLyricsEnabled",
                       L.T("Show projected lyrics on character", "显示角色投影歌词"),
                       cfg.ShowOverheadLyrics,
                       v => cfg.ShowOverheadLyrics = v,
                       L.T("Projects synced karaoke lyrics above or beside broadcasting characters.",
                           "在正在播歌的角色头顶或身体两侧实时投影逐字卡拉 OK 歌词。"));

            if (!cfg.ShowOverheadLyrics) return;

            UiWidgets.SubtleDivider(theme, 3f);

            DrawSwitch("overheadOwn", L.T("Show on own character while broadcasting", "播歌时在自己角色上显示歌词"),
                       cfg.ShowOwnOverheadLyrics, v => cfg.ShowOwnOverheadLyrics = v);
            DrawSwitch("overheadHidePaused", L.T("Hide lyrics when song is paused", "歌曲暂停时自动隐藏歌词"),
                       cfg.OverheadLyricsHideWhenPaused, v => cfg.OverheadLyricsHideWhenPaused = v);
            DrawSwitch("overheadHideGpose", L.T("Hide lyrics in GPose", "在集体动作（GPose）中自动隐藏歌词"),
                       cfg.HideOverheadLyricsInGpose, v => cfg.HideOverheadLyricsInGpose = v);
            DrawSwitch("overheadKaraoke", L.T("Karaoke per-character sweep highlight", "启用逐字卡拉 OK 扫光高亮"),
                       cfg.OverheadLyricsKaraokeEnabled, v => cfg.OverheadLyricsKaraokeEnabled = v);
            DrawSwitch("overheadTrans", L.T("Show translation line", "显示双行翻译歌词"),
                       cfg.OverheadLyricsShowTranslation, v => cfg.OverheadLyricsShowTranslation = v);
            DrawSwitch("overheadIdleTitle", L.T("Show track title during intro / instrumental", "前奏 / 间奏或无歌词时显示歌名"),
                       cfg.OverheadLyricsShowTrackWhenIdle, v => cfg.OverheadLyricsShowTrackWhenIdle = v);
            DrawSwitch("overheadBg", L.T("Show translucent dark pill backdrop", "显示半透明深色底框"),
                       cfg.OverheadLyricsShowBackground, v => cfg.OverheadLyricsShowBackground = v);
        }

        // Layout + Visual Color Theme Preview Card
        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.Brush, L.T("Layout & Color Theme", "排版方式与配色预览"));
            ImGuiHelpers.ScaledDummy(4f);

            var layoutLabels = L.IsChinese ? LayoutLabelsZh : LayoutLabelsEn;
            var layoutIdx = Math.Clamp((int)cfg.OverheadLyricsLayout, 0, layoutLabels.Length - 1);
            var pickedLayout = UiWidgets.SegmentedControl(theme, "lyric_layout_seg", layoutLabels, layoutIdx, height: 26f * s);
            if (pickedLayout >= 0)
            {
                cfg.OverheadLyricsLayout = (OverheadLyricLayout)pickedLayout;
                cfg.Save();
            }

            ImGuiHelpers.ScaledDummy(5f);

            // Live visual lyric preview box
            DrawLyricLivePreview(cfg);

            ImGuiHelpers.ScaledDummy(5f);

            // Visual color theme swatch cards
            DrawLyricColorGrid(cfg);

            if (cfg.OverheadLyricsColorPreset == OverheadLyricColorPreset.Custom)
            {
                UiWidgets.SubtleDivider(theme, 4f);
                var customHi = cfg.OverheadLyricsHighlightColor;
                if (ImGui.ColorEdit3($"{L.T("Highlighted Color", "已高亮歌词颜色")}##overheadColHi", ref customHi))
                {
                    cfg.OverheadLyricsHighlightColor = customHi;
                    cfg.Save();
                }

                var customUnhi = cfg.OverheadLyricsUnhighlightColor;
                if (ImGui.ColorEdit3($"{L.T("Unhighlighted Color", "未高亮歌词颜色")}##overheadColUnhi", ref customUnhi))
                {
                    cfg.OverheadLyricsUnhighlightColor = customUnhi;
                    cfg.Save();
                }

                var customTrans = cfg.OverheadLyricsTranslationColor;
                if (ImGui.ColorEdit3($"{L.T("Translation Color", "翻译歌词颜色")}##overheadColTrans", ref customTrans))
                {
                    cfg.OverheadLyricsTranslationColor = customTrans;
                    cfg.Save();
                }
            }
        }

        // Positioning & Scaling Card
        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.ArrowsAlt, L.T("Position & Scaling", "位置与视觉微调"));
            ImGuiHelpers.ScaledDummy(3f);

            if (cfg.OverheadLyricsLayout == OverheadLyricLayout.Overhead)
            {
                var screenOffset = Math.Clamp(cfg.OverheadLyricsScreenOffsetY, -60f, 240f);
                var r = UiWidgets.LabeledSlimSlider(
                    theme, "overheadScreenOffset",
                    L.T("Vertical Offset (Screen)", "头顶垂直偏移（屏幕像素）"),
                    $"{screenOffset:0} px",
                    ref screenOffset, -60f, 240f,
                    L.T("0 px = Nameplate base; ~50-60 px = just above Name + Title (zoom-invariant).",
                        "0 px 为角色名牌底部；约 50~60 px 位于角色名牌/称号正上方，不受镜头缩放影响。"));
                if (r.Changed) cfg.OverheadLyricsScreenOffsetY = screenOffset;
                if (r.Deactivated) cfg.Save();
            }
            else
            {
                var sideX = Math.Clamp(cfg.OverheadLyricsSideOffsetX, 20f, 320f);
                var rx = UiWidgets.LabeledSlimSlider(theme, "overheadSideX",
                                                     L.T("Horizontal Spacing", "身体左右间距"),
                                                     $"{sideX:0} px", ref sideX, 20f, 320f);
                if (rx.Changed) cfg.OverheadLyricsSideOffsetX = sideX;
                if (rx.Deactivated) cfg.Save();

                var sideY = Math.Clamp(cfg.OverheadLyricsSideOffsetY, -180f, 180f);
                var ry = UiWidgets.LabeledSlimSlider(theme, "overheadSideY",
                                                     L.T("Vertical Offset", "垂直上下微调"),
                                                     $"{sideY:0} px", ref sideY, -180f, 180f);
                if (ry.Changed) cfg.OverheadLyricsSideOffsetY = sideY;
                if (ry.Deactivated) cfg.Save();
            }

            var fontScale = Math.Clamp(cfg.OverheadLyricsFontScale, 0.8f, 2.0f);
            var rf = UiWidgets.LabeledSlimSlider(theme, "overheadFontScale",
                                                 L.T("Font Scale", "字体大小倍率"),
                                                 $"{fontScale:0.00}x", ref fontScale, 0.8f, 2.0f);
            if (rf.Changed) cfg.OverheadLyricsFontScale = fontScale;
            if (rf.Deactivated) cfg.Save();

            var opacity = Math.Clamp(cfg.OverheadLyricsOpacity, 0.3f, 1.0f);
            var ro = UiWidgets.LabeledSlimSlider(theme, "overheadOpacity",
                                                 L.T("Lyrics Opacity", "歌词不透明度"),
                                                 $"{opacity * 100f:0}%", ref opacity, 0.3f, 1.0f);
            if (ro.Changed) cfg.OverheadLyricsOpacity = opacity;
            if (ro.Deactivated) cfg.Save();

            var maxDist = Math.Clamp(cfg.OverheadLyricsMaxDistance, 10f, 80f);
            var rd = UiWidgets.LabeledSlimSlider(theme, "overheadDist",
                                                 L.T("Max Visible Distance", "最大可见距离"),
                                                 $"{maxDist:0} m", ref maxDist, 10f, 80f);
            if (rd.Changed) cfg.OverheadLyricsMaxDistance = maxDist;
            if (rd.Deactivated) cfg.Save();
        }
    }

    private void DrawLyricLivePreview(Configuration cfg)
    {
        var s = ImGuiHelpers.GlobalScale;
        var (hiCol, unhiCol, transCol) = OverheadLyricsOverlay.ResolveColors(cfg);
        var avail = UiWidgets.AvailX();
        var boxH = cfg.OverheadLyricsShowTranslation ? 66f * s : 46f * s;
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(avail, boxH);
        ImGui.Dummy(new Vector2(avail, boxH));

        var dl = ImGui.GetWindowDrawList();
        var round = 9f * s;
        dl.AddRectFilled(min, max, UiWidgets.Col(theme.CardBgAlt), round);
        dl.AddRect(min, max, UiWidgets.Col(theme.CardBorder), round);

        var sampleMain = L.T("Sharing the starlit melody together", "星海之下，与你共听此刻旋律");
        var sampleTrans = L.T("Preview · Karaoke sweep effect", "实时预览 · 逐字卡拉 OK 高亮效果");

        var mainSz = ImGui.CalcTextSize(sampleMain);
        var transSz = cfg.OverheadLyricsShowTranslation ? ImGui.CalcTextSize(sampleTrans) : Vector2.Zero;
        var pillW = MathF.Min(avail - (20f * s), MathF.Max(mainSz.X, transSz.X) + (24f * s));
        var pillH = mainSz.Y + (cfg.OverheadLyricsShowTranslation ? transSz.Y + (4f * s) : 0f) + (12f * s);
        var pillMin = new Vector2(min.X + ((avail - pillW) * 0.5f), min.Y + ((boxH - pillH) * 0.5f));
        var pillMax = pillMin + new Vector2(pillW, pillH);

        var op = Math.Clamp(cfg.OverheadLyricsOpacity, 0.3f, 1f);
        if (cfg.OverheadLyricsShowBackground)
            dl.AddRectFilled(pillMin, pillMax, UiWidgets.Col(new Vector4(0.05f, 0.06f, 0.09f, 0.68f * op)), 8f * s);

        var mainPos = new Vector2(min.X + ((avail - mainSz.X) * 0.5f), pillMin.Y + (6f * s));
        if (cfg.OverheadLyricsKaraokeEnabled)
        {
            var sweep = ((float)ImGui.GetTime() * 0.35f) % 1f;
            var splitX = mainPos.X + (mainSz.X * sweep);
            dl.AddText(mainPos, UiWidgets.Col(new Vector4(unhiCol, op)), sampleMain);
            dl.PushClipRect(new Vector2(mainPos.X, mainPos.Y - 2f), new Vector2(splitX, mainPos.Y + mainSz.Y + 2f), true);
            dl.AddText(mainPos, UiWidgets.Col(new Vector4(hiCol, op)), sampleMain);
            dl.PopClipRect();
        }
        else
        {
            dl.AddText(mainPos, UiWidgets.Col(new Vector4(hiCol, op)), sampleMain);
        }

        if (cfg.OverheadLyricsShowTranslation)
        {
            var transPos = new Vector2(min.X + ((avail - transSz.X) * 0.5f), mainPos.Y + mainSz.Y + (4f * s));
            dl.AddText(transPos, UiWidgets.Col(new Vector4(transCol, 0.9f * op)), sampleTrans);
        }
    }

    private void DrawLyricColorGrid(Configuration cfg)
    {
        var s = ImGuiHelpers.GlobalScale;
        var presets = new (OverheadLyricColorPreset Preset, string Name)[]
        {
            (OverheadLyricColorPreset.WarmGold, L.T("Warm Gold", "暖金暮色")),
            (OverheadLyricColorPreset.SkyCyan, L.T("Sky Cyan", "晴空青蓝")),
            (OverheadLyricColorPreset.SakuraPink, L.T("Sakura Pink", "樱花粉")),
            (OverheadLyricColorPreset.MintGreen, L.T("Mint Green", "薄荷绿")),
            (OverheadLyricColorPreset.VioletGlow, L.T("Violet Glow", "星夜紫")),
            (OverheadLyricColorPreset.PureWhite, L.T("Pure White", "纯白对比")),
            (OverheadLyricColorPreset.Custom, L.T("Custom", "自定义配色")),
        };

        var avail = UiWidgets.AvailX();
        const int cols = 2;
        var gap = 7f * s;
        var cardW = MathF.Max(100f * s, (avail - (gap * (cols - 1))) / cols);
        var cardH = 34f * s;

        for (var i = 0; i < presets.Length; i++)
        {
            var (preset, name) = presets[i];
            if (i % cols != 0) ImGui.SameLine(0f, gap);

            var isSel = cfg.OverheadLyricsColorPreset == preset;
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(cardW, cardH);

            if (ImGui.InvisibleButton($"##lyric_col_{i}", new Vector2(cardW, cardH)) && !isSel)
            {
                cfg.OverheadLyricsColorPreset = preset;
                cfg.Save();
            }

            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            // Resolve preset colors
            var saved = cfg.OverheadLyricsColorPreset;
            cfg.OverheadLyricsColorPreset = preset;
            var (hi, unhi, trans) = OverheadLyricsOverlay.ResolveColors(cfg);
            cfg.OverheadLyricsColorPreset = saved;

            var dl = ImGui.GetWindowDrawList();
            var round = 7f * s;
            dl.AddRectFilled(min, max, UiWidgets.Col(isSel ? UiWidgets.Lerp(theme.CardBgAlt, new Vector4(hi, 1f), 0.14f) : theme.CardBgAlt), round);
            dl.AddRect(min, max, UiWidgets.Col(isSel ? new Vector4(hi, 0.85f) : hovered ? theme.CardBorderHover : theme.CardBorder),
                       round, ImDrawFlags.None, isSel ? 1.4f * s : 1f);

            // 3 tiny color dots
            var cy = min.Y + (cardH * 0.5f);
            var r = 4.2f * s;
            var dx = min.X + (12f * s);
            dl.AddCircleFilled(new Vector2(dx, cy), r, UiWidgets.Col(new Vector4(hi, 1f)), 14);
            dl.AddCircleFilled(new Vector2(dx + (11f * s), cy), r, UiWidgets.Col(new Vector4(unhi, 1f)), 14);
            dl.AddCircleFilled(new Vector2(dx + (22f * s), cy), r, UiWidgets.Col(new Vector4(trans, 1f)), 14);

            var txtX = dx + (34f * s);
            var shown = UiUtil.Ellipsize(name, cardW - (txtX - min.X) - (6f * s));
            dl.AddText(new Vector2(txtX, cy - (ImGui.GetTextLineHeight() * 0.5f)),
                       UiWidgets.Col(isSel ? theme.TextPrimary : theme.TextSecondary), shown);
        }
    }

    // =========================================================================
    // Sub-tab 2: Live Stream Proxy
    // =========================================================================

    private void DrawLiveProxySubTab()
    {
        var cfg = plugin.Configuration;
        var s = ImGuiHelpers.GlobalScale;

        using var card = UiWidgets.BeginCard(theme);
        UiWidgets.CardTitle(theme, FontAwesomeIcon.NetworkWired, L.T("Live Stream Proxy", "实时流网络代理"));
        ImGuiHelpers.ScaledDummy(2f);

        ImGui.TextColored(theme.TextMuted, L.T(
            "Applies to both broadcasting (upload) and listening (download) for live streams (e.g. Cloudflare Workers relay).",
            "同时作用于实时流的播主推流与听众收听连接，用于在无法直连 Cloudflare 中继服务器时通过代理稳定传输。"));

        ImGuiHelpers.ScaledDummy(4f);

        var modeLabels = L.IsChinese ? ProxyModeLabelsZh : ProxyModeLabelsEn;
        var picked = UiWidgets.SegmentedControl(theme, "proxy_mode_seg", modeLabels, (int)cfg.LiveProxyMode, height: 28f * s);
        if (picked >= 0)
        {
            cfg.LiveProxyMode = (LiveProxyMode)picked;
            cfg.Save();
            plugin.ApplyLiveProxy();
            proxyTestResult = null;
        }

        if (cfg.LiveProxyMode == LiveProxyMode.Custom)
        {
            ImGuiHelpers.ScaledDummy(4f);
            var proxyUrl = cfg.LiveProxyUrl ?? "";
            ImGui.SetNextItemWidth(UiWidgets.AvailX());
            if (ImGui.InputTextWithHint("##liveProxyUrl",
                                        "http://127.0.0.1:7890  /  socks5://127.0.0.1:10808",
                                        ref proxyUrl, 256))
            {
                cfg.LiveProxyUrl = proxyUrl;
                cfg.Save();
            }

            if (!string.IsNullOrWhiteSpace(cfg.LiveProxyUrl) &&
                !LiveProxyHelper.TryNormalizeProxyUrl(cfg.LiveProxyUrl, out _, out var err) &&
                err is not null)
            {
                ImGui.TextColored(theme.Danger, err);
            }
            else
            {
                ImGui.TextColored(theme.TextMuted, L.T(
                    "Common local ports: Clash 7890 / 7897, v2rayN 10808 (socks5) / 10809 (http).",
                    "常见本地端口：Clash 为 7890 / 7897，v2rayN 为 10808 (socks5) / 10809 (http)。"));
            }

            var sp = ImGui.GetStyle().ItemSpacing.X;
            var halfW = MathF.Max(80f * s, (UiWidgets.AvailX() - sp) * 0.5f);
            var user = cfg.LiveProxyUsername ?? "";
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.InputTextWithHint("##liveProxyUser", L.T("Username (optional)", "用户名（可选）"), ref user, 128))
            {
                cfg.LiveProxyUsername = user;
                cfg.Save();
            }

            ImGui.SameLine();
            var pass = cfg.LiveProxyPassword ?? "";
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.InputTextWithHint("##liveProxyPass", L.T("Password (optional)", "密码（可选）"), ref pass, 128,
                                        ImGuiInputTextFlags.Password))
            {
                cfg.LiveProxyPassword = pass;
                cfg.Save();
            }
        }

        ImGuiHelpers.ScaledDummy(5f);

        if (UiWidgets.AccentButton(theme, "apply_proxy", L.T("Apply Proxy", "应用代理"), theme.Accent,
                                   FontAwesomeIcon.Check, filled: true))
        {
            cfg.Save();
            plugin.ApplyLiveProxy();
        }

        ImGui.SameLine(0f, 8f * s);
        using (ImRaii.Disabled(proxyTesting))
        {
            if (UiWidgets.AccentButton(theme, "test_proxy",
                                       proxyTesting ? L.T("Testing...", "测试中...") : L.T("Test Connection", "测试连通性"),
                                       theme.Info, FontAwesomeIcon.Bolt, filled: false))
            {
                cfg.Save();
                plugin.ApplyLiveProxy();
                StartProxyConnectivityTest();
            }
        }

        if (!string.IsNullOrWhiteSpace(proxyTestResult))
        {
            ImGuiHelpers.ScaledDummy(4f);
            UiWidgets.StatusPill(theme,
                                 proxyTestOk ? L.T("Connected", "连接正常") : L.T("Failed", "连接失败"),
                                 proxyTestOk ? theme.Success : theme.Danger);
            ImGuiHelpers.ScaledDummy(2f);
            ImGui.TextColored(proxyTestOk ? theme.Success : theme.Danger, proxyTestResult);
        }
    }

    // =========================================================================
    // Sub-tab 3: Advanced & SCD Converter
    // =========================================================================

    private void DrawAdvancedToolsSubTab()
    {
        var cfg = plugin.Configuration;

        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.Wrench, L.T("Developer & Debug", "调试与诊断"));
            ImGuiHelpers.ScaledDummy(3f);

            DrawSwitch("debugMode",
                       L.T("Debug Mode (Show Debug tab & raw stream URL)", "调试模式（显示 Debug 页与原始流地址）"),
                       cfg.DebugMode,
                       v => cfg.DebugMode = v);
        }

        using (UiWidgets.BeginCard(theme))
        {
            UiWidgets.CardTitle(theme, FontAwesomeIcon.FileAudio, L.T("SCD to OGG Converter", "SCD 转 OGG 工具"));
            ImGuiHelpers.ScaledDummy(2f);

            ImGui.TextColored(theme.TextMuted, L.T(
                "Extract Ogg audio from all Vorbis SCD files (including subfolders), preserving folder structure and skipping existing files.",
                "批量将文件夹（含子目录）中的 Vorbis SCD 文件提取为 Ogg 音频，保留原目录结构并自动跳过已存在文件。"));

            ImGuiHelpers.ScaledDummy(4f);

            var running = conversion is { IsCompleted: false };
            using (ImRaii.Disabled(running))
            {
                DrawFolderInput("input", L.T("Input folder", "输入文件夹"), ref inputFolder, path => inputFolder = path);
                DrawFolderInput("output", L.T("Output folder", "输出文件夹"), ref outputFolder, path => outputFolder = path);

                ImGuiHelpers.ScaledDummy(3f);
                using (ImRaii.Disabled(string.IsNullOrWhiteSpace(inputFolder) || string.IsNullOrWhiteSpace(outputFolder)))
                {
                    if (UiWidgets.AccentButton(theme, "convert_scd", L.T("Convert SCD Files", "开始转换 SCD"),
                                               theme.Accent, FontAwesomeIcon.Play, filled: true))
                    {
                        cancellation?.Dispose();
                        cancellation = new CancellationTokenSource();
                        var ct = cancellation.Token;
                        var input = inputFolder;
                        var output = outputFolder;
                        var gameData = Plugin.DataManager.GameData;
                        Volatile.Write(ref progress, new ScdConversionProgress());
                        conversion = Task.Run(() => ScdFolderConverter.Convert(input, output,
                            path => ScdReader.ExtractAudio(path, gameData),
                            value => Volatile.Write(ref progress, value), ct), ct);
                    }
                }
            }

            if (conversion is null) return;
            var completed = conversion.IsCompleted;
            var snapshot = Volatile.Read(ref progress);
            var status = !completed ? L.T("Converting...", "正在转换...") :
                         conversion.IsCanceled ? L.T("Cancelled.", "已取消。") :
                         conversion.IsFaulted ? L.T("Stopped.", "已停止。") :
                         L.T("Finished.", "转换完成。");

            ImGuiHelpers.ScaledDummy(3f);
            ImGui.TextColored(theme.TextPrimary, L.T(
                $"{status} {snapshot.Converted} converted, {snapshot.Skipped} skipped, {snapshot.Failed} failed.",
                $"{status} 已转换 {snapshot.Converted} 个，跳过 {snapshot.Skipped} 个，失败 {snapshot.Failed} 个。"));
            if (!completed)
            {
                using var disabled = ImRaii.Disabled(cancellation!.IsCancellationRequested);
                if (UiWidgets.AccentButton(theme, "cancel_scd", L.T("Cancel", "取消转换"), theme.Danger, FontAwesomeIcon.Stop, filled: false))
                    cancellation.Cancel();
            }
            if (snapshot.LastError is { } error)
                ImGui.TextColored(theme.Danger, L.T($"Last file error: {error}", $"最近文件错误：{error}"));
            if (conversion.Exception is { } exception)
                ImGui.TextColored(theme.Danger, L.T($"Conversion error: {exception.GetBaseException().Message}",
                                                    $"转换出错：{exception.GetBaseException().Message}"));
        }
    }

    private void DrawFolderInput(string idKey, string label, ref string folder, Action<string> selected)
    {
        var s = ImGuiHelpers.GlobalScale;
        ImGui.TextColored(theme.TextSecondary, label);
        var btnW = 76f * s;
        ImGui.SetNextItemWidth(MathF.Max(100f * s, UiWidgets.AvailX() - btnW - ImGui.GetStyle().ItemSpacing.X));
        ImGui.InputText($"##scd-{idKey}", ref folder, 4096);
        ImGui.SameLine();
        if (UiWidgets.AccentButton(theme, $"scd_browse_{idKey}", L.T("Browse", "浏览"), theme.Accent,
                                   FontAwesomeIcon.FolderOpen, new Vector2(btnW, ImGui.GetFrameHeight()), filled: false))
        {
            fileDialogManager.OpenFolderDialog(L.T($"Select SCD {idKey} folder", $"选择 SCD {label}"), (success, path) =>
            {
                if (success) selected(path);
            });
        }
    }

    private void StartProxyConnectivityTest()
    {
        proxyTestCts?.Cancel();
        proxyTestCts?.Dispose();
        proxyTestCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = proxyTestCts.Token;

        var cfg = plugin.Configuration;
        var proxyCfg = cfg.BuildLiveProxyConfig();
        var relayRaw = cfg.LiveRelayBaseUrl?.Trim() ?? "";

        string targetUrl;
        string targetLabel;
        if (!string.IsNullOrWhiteSpace(relayRaw))
        {
            var norm = LiveStreamProtocol.NormalizeBaseUrl(relayRaw);
            targetUrl = norm.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)
                            ? "https://" + norm["wss://".Length..]
                            : norm.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
                                ? "http://" + norm["ws://".Length..]
                                : norm;
            targetLabel = L.T("relay server", "中继服务器");
        }
        else
        {
            targetUrl = "https://www.cloudflare.com/cdn-cgi/trace";
            targetLabel = "Cloudflare";
        }

        proxyTesting = true;
        proxyTestResult = null;

        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (proxyCfg.Mode == LiveProxyMode.Custom &&
                    !LiveProxyHelper.TryNormalizeProxyUrl(proxyCfg.ProxyUrl, out _, out var err))
                {
                    proxyTestOk = false;
                    proxyTestResult = L.T($"Invalid proxy: {err}", $"代理地址无效：{err}");
                    return;
                }

                var usedDirectFallback = false;
                HttpResponseMessage resp;
                try
                {
                    using var handler = new SocketsHttpHandler
                    {
                        UseProxy = proxyCfg.Mode != LiveProxyMode.Direct,
                        Proxy = LiveProxyHelper.CreateWebProxy(proxyCfg),
                        ConnectTimeout = TimeSpan.FromSeconds(8),
                    };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                    resp = await http.GetAsync(targetUrl, ct);
                }
                catch when (proxyCfg.Mode == LiveProxyMode.System &&
                            Uri.TryCreate(targetUrl, UriKind.Absolute, out var parsedTarget) &&
                            LiveProxyHelper.HasNonDirectSystemProxy(parsedTarget))
                {
                    using var directHandler = new SocketsHttpHandler
                    {
                        UseProxy = false,
                        ConnectTimeout = TimeSpan.FromSeconds(8),
                    };
                    using var directHttp = new HttpClient(directHandler) { Timeout = TimeSpan.FromSeconds(10) };
                    resp = await directHttp.GetAsync(targetUrl, ct);
                    usedDirectFallback = true;
                }

                using (resp)
                {
                    sw.Stop();
                    var suffix = usedDirectFallback
                                     ? L.T(" [Direct fallback]", " [已自动回退直连]")
                                     : "";
                    proxyTestOk = (int)resp.StatusCode < 500;
                    proxyTestResult = proxyTestOk
                                          ? L.T(
                                              $"OK: Connected to {targetLabel} (HTTP {(int)resp.StatusCode}, {sw.ElapsedMilliseconds}ms){suffix}",
                                              $"连接成功：已连通{targetLabel}（HTTP {(int)resp.StatusCode}，延迟 {sw.ElapsedMilliseconds}ms）{suffix}")
                                          : L.T(
                                              $"Failed: {targetLabel} returned HTTP {(int)resp.StatusCode}{suffix}",
                                              $"连接异常：{targetLabel} 返回 HTTP {(int)resp.StatusCode}{suffix}");
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                var msg = ex.GetBaseException().Message;
                proxyTestOk = false;
                proxyTestResult = L.T($"Failed ({sw.ElapsedMilliseconds}ms): {msg}", $"连接失败（{sw.ElapsedMilliseconds}ms）：{msg}");
            }
            finally
            {
                proxyTesting = false;
            }
        }, ct);
    }

    private void DrawSwitch(string id, string label, bool value, Action<bool> set, string? subtitle = null)
    {
        if (!UiWidgets.ToggleSwitch(theme, id, label, ref value, subtitle)) return;
        set(value);
        plugin.Configuration.Save();
    }
}
