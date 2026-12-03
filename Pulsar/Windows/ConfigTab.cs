using System;
using System.Diagnostics;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Pulsar.Common.Api;
using Pulsar.Playback;

namespace Pulsar.Windows;

internal sealed class ConfigTab(Plugin plugin, FileDialogManager fileDialogManager, UiTheme theme) : IDisposable
{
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
        using var child = ImRaii.Child("##config-scroll");
        if (!child) return;

        UiUtil.SectionHeader(theme, L.T("LANGUAGE", "语言 / LANGUAGE"));
        var langLabels = new[]
        {
            L.T("Auto (System Language)", "自动（跟随系统语言）"),
            "简体中文",
            "English",
        };
        var langIdx = (int)plugin.Configuration.Language;
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo($"{L.T("Display Language", "界面语言")}##uiLanguage", ref langIdx, langLabels, langLabels.Length))
        {
            plugin.Configuration.Language = (UiLanguage)langIdx;
            L.SetLanguage(plugin.Configuration.Language);
            plugin.Configuration.Save();
        }

        DrawLiveProxySection();

        UiUtil.SectionHeader(theme, L.T("VOLUME", "音量与背景音乐"));
        ImGui.TextDisabled(L.T("Mute in-game BGM:", "自动静音游戏背景音乐（BGM）："));
        DrawCheckbox($"{L.T("While listening to someone else", "正在收听他人播歌时")}##bgmListen",
                     plugin.Configuration.MuteGameBgmWhileListening, value =>
        {
            plugin.Configuration.MuteGameBgmWhileListening = value;
            plugin.RefreshBgmMute();
        });
        DrawCheckbox($"{L.T("While broadcasting or monitoring locally", "正在播歌或本地监听时")}##bgmBroadcast",
                     plugin.Configuration.MuteGameBgmWhileBroadcasting, value =>
        {
            plugin.Configuration.MuteGameBgmWhileBroadcasting = value;
            plugin.RefreshBgmMute();
        });

        UiUtil.SectionHeader(theme, L.T("CONTROL BARS", "悬浮控制条"));
        var opacity = Math.Clamp(plugin.Configuration.ControlBarOpacity, ControlBar.MinOpacity, 1f);
        var r = UiUtil.TrackBox(theme, "##bar-opacity", ImGui.GetContentRegionAvail().X,
                                L.T("Opacity", "不透明度"), $"{opacity * 100f:0}%",
                                ref opacity, 1f, true, true);
        plugin.Configuration.ControlBarOpacity = MathF.Max(ControlBar.MinOpacity, MathF.Round(opacity, 2));
        if (r.Deactivated) plugin.Configuration.Save();
        DrawCheckbox($"{L.T("Make bar fully opaque on mouseover", "鼠标悬停在控制条上时恢复完全不透明")}##barHoverOpaque",
                     plugin.Configuration.ControlBarOpaqueOnHover,
                     value => plugin.Configuration.ControlBarOpaqueOnHover = value);
        DrawCheckbox($"{L.T("Lock control bars position & size", "锁定悬浮控制条位置与大小")}##barLock",
                     plugin.Configuration.LockControlBars,
                     value => plugin.Configuration.LockControlBars = value);

        DrawOverheadLyricsSection();

        UiUtil.SectionHeader(theme, L.T("NOTIFICATIONS", "聊天栏提醒"));
        ImGui.TextDisabled(L.T("Notify when nearby broadcaster is detected:", "检测到附近有人播歌时提醒："));
        DrawCheckbox($"{L.T("Normally", "正常情况")}##notifyNormal", plugin.Configuration.NotifyNearbyBroadcaster,
                     value => plugin.Configuration.NotifyNearbyBroadcaster = value);
        DrawCheckbox($"{L.T("When Auto-play is Off", "当“自动收听”关闭时")}##notifyAutoOff",
                     plugin.Configuration.NotifyNearbyBroadcasterAutoPlayOff,
                     value => plugin.Configuration.NotifyNearbyBroadcasterAutoPlayOff = value);
        DrawCheckbox($"{L.T("While you are broadcasting", "当你自己正在播歌时")}##notifyWhileBcast",
                     plugin.Configuration.NotifyNearbyBroadcasterWhileBroadcasting,
                     value => plugin.Configuration.NotifyNearbyBroadcasterWhileBroadcasting = value);

        ImGuiHelpers.ScaledDummy(5f);

        DrawCheckbox($"{L.T("Playback starts while listening volume is muted or zero", "开始收听但音量处于静音或为 0 时提醒")}##notifyMuted",
                     plugin.Configuration.NotifyMutedPlayback,
                     value => plugin.Configuration.NotifyMutedPlayback = value);
        DrawCheckbox($"{L.T("When the song changes", "切换歌曲时提醒")}##notifyTrack",
                     plugin.Configuration.NotifyListeningTrackChanged,
                     value => plugin.Configuration.NotifyListeningTrackChanged = value);

        ImGuiHelpers.ScaledDummy(5f);

        DrawCheckbox($"{L.T("A Beefweb source cannot be synchronized", "Beefweb 音源无法同步时提醒")}##notifyUnsync",
                     plugin.Configuration.NotifyUnsyncableBroadcast,
                     value => plugin.Configuration.NotifyUnsyncableBroadcast = value);

        UiUtil.SectionHeader(theme, L.T("DEBUG", "调试"));

        var debug = plugin.Configuration.DebugMode;
        if (ImGui.Checkbox($"{L.T("Debug Mode", "调试模式（显示 Debug 页）")}##debugMode", ref debug))
        {
            plugin.Configuration.DebugMode = debug;
            plugin.Configuration.Save();
        }

        DrawScdConverter();
    }

    private void DrawOverheadLyricsSection()
    {
        UiUtil.SectionHeader(theme, L.T("PROJECTED LYRICS", "角色投影歌词"));
        var cfg = plugin.Configuration;

        DrawCheckbox($"{L.T("Show projected lyrics on character", "显示角色投影歌词")}##overheadLyricsEnabled",
                     cfg.ShowOverheadLyrics,
                     value => cfg.ShowOverheadLyrics = value);

        if (!cfg.ShowOverheadLyrics) return;

        using var indent = ImRaii.PushIndent(16f * ImGuiHelpers.GlobalScale);

        DrawCheckbox($"{L.T("Show above own character while broadcasting", "播歌时在自己头顶显示歌词")}##overheadOwn",
                     cfg.ShowOwnOverheadLyrics,
                     value => cfg.ShowOwnOverheadLyrics = value);

        DrawCheckbox($"{L.T("Hide lyrics when song is paused", "歌曲暂停时自动隐藏歌词")}##overheadHidePaused",
                     cfg.OverheadLyricsHideWhenPaused,
                     value => cfg.OverheadLyricsHideWhenPaused = value);

        DrawCheckbox($"{L.T("Enable karaoke highlight (per-character sweep)", "启用逐字高亮进度效果")}##overheadKaraoke",
                     cfg.OverheadLyricsKaraokeEnabled,
                     value => cfg.OverheadLyricsKaraokeEnabled = value);

        DrawCheckbox($"{L.T("Show translation line", "显示翻译歌词（双行）")}##overheadTrans",
                     cfg.OverheadLyricsShowTranslation,
                     value => cfg.OverheadLyricsShowTranslation = value);

        DrawCheckbox($"{L.T("Show track title during intro/instrumental", "前奏/间奏或无歌词时显示歌名")}##overheadIdleTitle",
                     cfg.OverheadLyricsShowTrackWhenIdle,
                     value => cfg.OverheadLyricsShowTrackWhenIdle = value);

        DrawCheckbox($"{L.T("Show translucent background pill", "显示半透明深色底框")}##overheadBg",
                     cfg.OverheadLyricsShowBackground,
                     value => cfg.OverheadLyricsShowBackground = value);

        var scale = ImGuiHelpers.GlobalScale;
        var sliderW = 240f * scale;

        var layoutLabels = new[]
        {
            L.T("Overhead (Horizontal)", "头顶横向"),
            L.T("Both Sides (Vertical)", "身体左右双侧竖排"),
            L.T("Right Side (Vertical)", "身体右侧竖排"),
            L.T("Left Side (Vertical)", "身体左侧竖排"),
        };
        var layoutIdx = (int)cfg.OverheadLyricsLayout;
        if (layoutIdx < 0 || layoutIdx >= layoutLabels.Length) layoutIdx = 0;
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.Combo($"{L.T("Display Layout", "歌词排列方式")}##overheadLayout", ref layoutIdx, layoutLabels, layoutLabels.Length))
        {
            cfg.OverheadLyricsLayout = (OverheadLyricLayout)layoutIdx;
            cfg.Save();
        }

        var presetLabels = new[]
        {
            L.T("Warm Gold (Classic)", "暖金暮色（默认）"),
            L.T("Sky Cyan", "晴空青蓝"),
            L.T("Sakura Pink", "樱花粉"),
            L.T("Mint Green", "薄荷绿"),
            L.T("Violet Glow", "星夜紫"),
            L.T("Pure White", "纯白对比"),
            L.T("Custom", "自定义颜色"),
        };
        var presetIdx = (int)cfg.OverheadLyricsColorPreset;
        if (presetIdx < 0 || presetIdx >= presetLabels.Length) presetIdx = 0;
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.Combo($"{L.T("Color Theme", "歌词配色方案")}##overheadColorPreset", ref presetIdx, presetLabels, presetLabels.Length))
        {
            cfg.OverheadLyricsColorPreset = (OverheadLyricColorPreset)presetIdx;
            cfg.Save();
        }

        var (hiCol, unhiCol, transCol) = OverheadLyricsOverlay.ResolveColors(cfg);
        if (cfg.OverheadLyricsColorPreset == OverheadLyricColorPreset.Custom)
        {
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
        else
        {
            ImGui.SameLine();
            ImGui.ColorButton("##previewHi", new Vector4(hiCol, 1f), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Highlighted", "已高亮"));
            ImGui.SameLine();
            ImGui.ColorButton("##previewUnhi", new Vector4(unhiCol, 1f), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Unhighlighted", "未高亮"));
            ImGui.SameLine();
            ImGui.ColorButton("##previewTrans", new Vector4(transCol, 1f), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Translation", "翻译"));
        }

        if (cfg.OverheadLyricsLayout == OverheadLyricLayout.Overhead)
        {
            var screenOffset = Math.Clamp(cfg.OverheadLyricsScreenOffsetY, -60f, 240f);
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat($"{L.T("Vertical Offset (Screen)", "头顶垂直偏移（屏幕像素）")}##overheadScreenOffset", ref screenOffset, -60f, 240f, "%.0f px"))
                cfg.OverheadLyricsScreenOffsetY = screenOffset;
            if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T(
                    "0 px = Nameplate base; ~50-60 px = just above Name + Title (zoom-invariant).",
                    "0 px 为角色名牌底部；约 50~60 px 位于角色名牌/称号正上方，不受镜头缩放影响。"));
        }
        else
        {
            var sideX = Math.Clamp(cfg.OverheadLyricsSideOffsetX, 20f, 320f);
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat($"{L.T("Horizontal Spacing (Screen)", "身体左右间距（屏幕像素）")}##overheadSideX", ref sideX, 20f, 320f, "%.0f px"))
                cfg.OverheadLyricsSideOffsetX = sideX;
            if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();

            var sideY = Math.Clamp(cfg.OverheadLyricsSideOffsetY, -180f, 180f);
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat($"{L.T("Vertical Offset (Screen)", "垂直上下微调（屏幕像素）")}##overheadSideY", ref sideY, -180f, 180f, "%.0f px"))
                cfg.OverheadLyricsSideOffsetY = sideY;
            if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();
        }

        var fontScale = Math.Clamp(cfg.OverheadLyricsFontScale, 0.8f, 2.0f);
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.SliderFloat($"{L.T("Font Scale", "字体大小倍率")}##overheadFontScale", ref fontScale, 0.8f, 2.0f, "%.2fx"))
            cfg.OverheadLyricsFontScale = fontScale;
        if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();

        var opacity = Math.Clamp(cfg.OverheadLyricsOpacity, 0.3f, 1.0f);
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.SliderFloat($"{L.T("Opacity", "不透明度")}##overheadOpacity", ref opacity, 0.3f, 1.0f, "%.2f"))
            cfg.OverheadLyricsOpacity = opacity;
        if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();

        var maxDist = Math.Clamp(cfg.OverheadLyricsMaxDistance, 10f, 80f);
        ImGui.SetNextItemWidth(sliderW);
        if (ImGui.SliderFloat($"{L.T("Max Visible Distance", "最大可见距离")}##overheadDist", ref maxDist, 10f, 80f, "%.0f m"))
            cfg.OverheadLyricsMaxDistance = maxDist;
        if (ImGui.IsItemDeactivatedAfterEdit()) cfg.Save();
    }

    private void DrawScdConverter()
    {
        UiUtil.SectionHeader(theme, L.T("SCD TO OGG", "SCD 转 OGG 工具"));
        ImGui.TextWrapped(L.T(
            "Extract Ogg audio from all SCD files, including subfolders. The output keeps the same folder structure. Existing files are skipped.",
            "批量将文件夹（含子目录）中的 SCD 文件提取为 Ogg 音频，输出保留原目录结构并自动跳过已存在文件。"));
        ImGui.TextWrapped(L.T(
            "Only Vorbis SCDs are supported. (This is what most plugins use, except for sound effects.)",
            "仅支持 Vorbis 编码的 SCD 文件（绝大多数音乐 Mod 均为此格式，音效除外）。"));

        var running = conversion is { IsCompleted: false };
        using (ImRaii.Disabled(running))
        {
            DrawFolderInput("input", L.T("Input folder", "输入文件夹"), ref inputFolder, path => inputFolder = path);
            DrawFolderInput("output", L.T("Output folder", "输出文件夹"), ref outputFolder, path => outputFolder = path);

            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(inputFolder) || string.IsNullOrWhiteSpace(outputFolder)))
            {
                if (ImGui.Button($"{L.T("Convert SCD files", "开始转换 SCD")}##convertScd"))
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
        ImGui.TextWrapped(L.T(
            $"{status} {snapshot.Converted} converted, {snapshot.Skipped} skipped, {snapshot.Failed} failed.",
            $"{status} 已转换 {snapshot.Converted} 个，跳过 {snapshot.Skipped} 个，失败 {snapshot.Failed} 个。"));
        if (!completed)
        {
            using var disabled = ImRaii.Disabled(cancellation!.IsCancellationRequested);
            if (ImGui.Button($"{L.T("Cancel conversion", "取消转换")}##cancelScd")) cancellation.Cancel();
        }
        if (snapshot.LastError is { } error)
            ImGui.TextWrapped(L.T($"Last file error: {error}", $"最近文件错误：{error}"));
        if (conversion.Exception is { } exception)
            ImGui.TextWrapped(L.T($"Conversion error: {exception.GetBaseException().Message}",
                                  $"转换出错：{exception.GetBaseException().Message}"));
    }

    private void DrawFolderInput(string idKey, string label, ref string folder, Action<string> selected)
    {
        ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(Math.Max(100f, ImGui.GetContentRegionAvail().X - 85f * ImGuiHelpers.GlobalScale));
        ImGui.InputText($"##scd-{idKey}", ref folder, 4096);
        ImGui.SameLine();
        if (ImGui.Button($"{L.T("Browse", "浏览")}##scd-{idKey}"))
            fileDialogManager.OpenFolderDialog(L.T($"Select SCD {idKey} folder", $"选择 SCD {label}"), (success, path) =>
            {
                if (success) selected(path);
            });
    }

    private void DrawLiveProxySection()
    {
        UiUtil.SectionHeader(theme, L.T("LIVE STREAM PROXY", "实时流网络代理"));
        ImGui.TextWrapped(L.T(
            "Applies to both broadcasting (upload) and listening (download) for live streams (e.g. Cloudflare Workers relay).",
            "同时作用于实时流的播主推流与听众收听连接，用于在无法直连 Cloudflare 中继服务器时通过代理稳定传输。"));

        var cfg = plugin.Configuration;
        var modeLabels = new[]
        {
            L.T("Follow System Proxy (Auto-Direct Fallback)", "跟随系统代理（无代理/失效时自动直连）"),
            L.T("Custom Proxy (HTTP / SOCKS5)", "自定义代理（HTTP / SOCKS5）"),
            L.T("Direct (No Proxy)", "直连（不使用代理）"),
        };

        var modeIdx = (int)cfg.LiveProxyMode;
        ImGui.SetNextItemWidth(340f * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo($"{L.T("Proxy Mode", "代理模式")}##liveProxyMode", ref modeIdx, modeLabels, modeLabels.Length))
        {
            cfg.LiveProxyMode = (LiveProxyMode)modeIdx;
            cfg.Save();
            plugin.ApplyLiveProxy();
            proxyTestResult = null;
        }

        if (cfg.LiveProxyMode == LiveProxyMode.Custom)
        {
            var proxyUrl = cfg.LiveProxyUrl ?? "";
            ImGui.SetNextItemWidth(340f * ImGuiHelpers.GlobalScale);
            if (ImGui.InputTextWithHint(
                    $"{L.T("Proxy Address", "代理地址")}##liveProxyUrl",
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
                ImGui.TextColored(new Vector4(0.95f, 0.35f, 0.35f, 1f), err);
            }
            else
            {
                ImGui.TextDisabled(L.T(
                    "Common local ports: Clash 7890 / 7897, v2rayN 10808 (socks5) / 10809 (http).",
                    "常见本地端口：Clash 为 7890 / 7897，v2rayN 为 10808 (socks5) / 10809 (http)。"));
            }

            var halfW = 165f * ImGuiHelpers.GlobalScale;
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

        if (ImGui.Button($"{L.T("Apply Proxy", "应用代理")}##applyLiveProxy"))
        {
            cfg.Save();
            plugin.ApplyLiveProxy();
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(proxyTesting))
        {
            if (ImGui.Button($"{L.T(proxyTesting ? "Testing..." : "Test Connection", proxyTesting ? "测试中..." : "测试连通性")}##testLiveProxy"))
            {
                cfg.Save();
                plugin.ApplyLiveProxy();
                StartProxyConnectivityTest();
            }
        }

        if (!string.IsNullOrWhiteSpace(proxyTestResult))
        {
            var col = proxyTestOk
                          ? new Vector4(0.3f, 0.85f, 0.45f, 1f)
                          : new Vector4(0.95f, 0.35f, 0.35f, 1f);
            ImGui.TextColored(col, proxyTestResult);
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

    private void DrawCheckbox(string label, bool value, System.Action<bool> set)
    {
        if (!ImGui.Checkbox(label, ref value)) return;
        set(value);
        plugin.Configuration.Save();
    }
}
