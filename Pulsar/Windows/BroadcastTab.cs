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

internal sealed class BroadcastTab(Plugin plugin, FileDialogManager fileDialogManager, UiTheme theme) : IDisposable
{
    private static string[] GetModeLabels() =>
    [
        L.T("Play a folder", "播放本地文件夹"),
        L.T("Play files from a Penumbra mod", "播放 Penumbra Mod 音频"),
        L.T("Local player (Foobar2000 or DeaDBeeF via beefweb API)", "本地播放器（Foobar2000 / DeaDBeeF · Beefweb）"),
        L.T("Live App Capture (QQ Music / NetEase / Apple Music / Bodian / Process)", "实时内录（QQ 音乐 / 网易云 / Apple Music / 波点 / 任意进程）"),
    ];

    private static string[] GetLiveTargetModeLabels() =>
    [
        L.T("Auto (QQ Music / NetEase / Apple Music / Bodian)", "自动识别（QQ 音乐 / 网易云 / Apple Music / 波点等）"),
        L.T("Specific Process (Per-App Loopback)", "指定进程（单软件精准内录）"),
        L.T("System Loopback (All PC Audio)", "系统全局内录（包含全部电脑声音）"),
    ];

    private static string[] GetLiveTransportModeLabels() =>
    [
        L.T("Relay Server (Cloudflare Worker / VPS)", "中继服务器（Cloudflare Worker / VPS）"),
        L.T("Direct Host (LAN / IPv6 / Tailscale / cloudflared)", "本机直连（局域网 / IPv6 / Tailscale / cloudflared）"),
    ];

    private static readonly int[] LiveBitrateOptions = [96, 128, 160, 192];

    private static readonly string RelayGuideUrl =
        "https://github.com/TokeyZz/Pulsar#" + Uri.EscapeDataString("自建免费-cloudflare-workers-中继部署教程含完整源码");

    private static string[] GetBarModeLabels() =>
    [
        L.T("While broadcasting", "播歌时显示"),
        L.T("Always", "始终显示"),
        L.T("Never", "从不显示"),
    ];

    private BroadcastMode mode = plugin.Configuration.BroadcastMode;

    private readonly SeekDrag seek = new();
    private readonly RelayQuotaClient quotaClient = new();
    private int lastScrolledIndex = -1;

    public void Dispose() => quotaClient.Dispose();
    private int selectedLibraryIndex = -1;
    private QueueEntryId? selectedQueueId;

    // search filter. note: doesn't affect playlist, just the results table in UI
    private string libFilter = "";
    private IReadOnlyList<LocalTrack>? lastTracks;

    private string lastLibFilter = "";

    // Name = catalog display name; Dir = folder relative to the catalog root ("" for root-level
    // files); Rel = the two joined, used for filtering and the hover tooltip.
    private readonly List<(int Index, string Name, string Dir, string Rel)> filteredTracks = [];

    private IReadOnlyList<ModEntry>? mods;
    private readonly FilterCombo<ModEntry> modCombo = new(m => m.Name);

    public void Draw()
    {
        var barMode = plugin.Configuration.BroadcastBarVisibility;
        if (!Enum.IsDefined(barMode)) barMode = BroadcastBarMode.WhileBroadcasting;
        if (UiUtil.LabeledCombo(L.T("Show control bar:", "显示悬浮播歌条："), "##showbar", GetBarModeLabels(),
                                (int)barMode) is { } picked)
        {
            plugin.Configuration.BroadcastBarVisibility = (BroadcastBarMode)picked;
            plugin.Configuration.Save();
        }

        UiUtil.SectionHeader(theme, L.T("SOURCE", "播歌来源"));

        var modeLabels = GetModeLabels();
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.BeginCombo("##source", modeLabels[(int)mode]))
        {
            for (var i = 0; i < modeLabels.Length; i++)
            {
                var selected = i == (int)mode;
                if (ImGui.Selectable($"{modeLabels[i]}##mode{i}", selected) && !selected)
                {
                    mode = (BroadcastMode)i;
                    plugin.Configuration.BroadcastMode = mode;
                    plugin.Configuration.Save();
                    OnModeChanged();
                }
            }

            ImGui.EndCombo();
        }

        DrawOnAir();

        switch (mode)
        {
            case BroadcastMode.Folder:
                DrawFolder();
                break;
            case BroadcastMode.Mod:
                DrawMod();
                break;
            case BroadcastMode.Beefweb:
                DrawBeefweb();
                break;
            case BroadcastMode.LiveCapture:
                DrawLiveCapture();
                break;
        }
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

    private void DrawOnAir()
    {
        UiUtil.SectionHeader(theme, L.T("BROADCAST", "播歌状态"));
        var broadcast = plugin.Broadcast;
        var onAir = broadcast?.OnAir ?? false;
        if (ImGui.Checkbox($"{L.T("On Air", "开启播歌")}##onAir", ref onAir)) broadcast?.SetOnAir(onAir);

        ImGui.SameLine();
        var status = broadcast?.BroadcastStatus;
        ImGui.TextDisabled(StatusText(status));
        if (status is { Phase: BroadcastPhase.Failed })
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"{L.T("Retry", "重试")}##broadcast-handoff"))
                broadcast?.RetryHandoff();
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

    private void DrawLiveCapture()
    {
        using var scroll = ImRaii.Child("##live-capture-scroll");
        if (!scroll) return;

        var cfg = plugin.Configuration;
        var source = plugin.Broadcast?.ActiveLiveCapture;
        var dirty = false;

        UiUtil.SectionHeader(theme, L.T("CAPTURE TARGET", "音频采集目标"));

        var targetLabels = GetLiveTargetModeLabels();
        var targetModeIdx = (int)cfg.LiveTargetMode;
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.Combo("##liveTargetMode", ref targetModeIdx, targetLabels, targetLabels.Length))
        {
            cfg.LiveTargetMode = (LiveTargetMode)targetModeIdx;
            dirty = true;
        }

        if (cfg.LiveTargetMode == LiveTargetMode.SpecificProcess)
        {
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
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - refreshWidth);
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
                        var isSel = string.Equals(p.ProcessName, cfg.LiveTargetProcessName,
                                                  StringComparison.OrdinalIgnoreCase);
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
            ImGui.TextWrapped(L.T(
                "Automatically captures QQ Music / NetEase / Apple Music (and other music players) and follows song titles & timelines via Windows SMTC.",
                "自动内录 QQ 音乐 / 网易云 / Apple Music 等音乐软件声音（不混入游戏音效和语音），并通过 Windows SMTC 自动同步歌名与歌词时间轴。"));
        }
        else
        {
            ImGui.TextWrapped(L.T(
                "Captures all default Windows playback audio (includes game sound and voice chat).",
                "录制系统默认输出设备的全部声音（会包含游戏声音和语音聊天，建议仅作兜底）。"));
        }

        UiUtil.SectionHeader(theme, L.T("STREAM TRANSPORT", "实时流传输"));

        using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
        {
            ImGui.TextWrapped(L.T("Broadcasters must enter a server URL.", "播放端需要填写服务器连接"));
        }

        var transportLabels = GetLiveTransportModeLabels();
        var transportIdx = (int)cfg.LiveTransportMode;
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.Combo("##liveTransportMode", ref transportIdx, transportLabels, transportLabels.Length))
        {
            cfg.LiveTransportMode = (LiveTransportMode)transportIdx;
            dirty = true;
        }

        if (cfg.LiveTransportMode == LiveTransportMode.Relay)
        {
            var relayUrl = cfg.LiveRelayBaseUrl ?? "";
            var guideLabel = L.T("Free Relay Guide", "白嫖服务器教程");
            var guideBtnW = ImGui.CalcTextSize(guideLabel).X + (ImGui.GetStyle().FramePadding.X * 2f);
            ImGui.SetNextItemWidth(MathF.Max(80f * ImGuiHelpers.GlobalScale,
                                             ImGui.GetContentRegionAvail().X - guideBtnW - ImGui.GetStyle().ItemSpacing.X));
            if (ImGui.InputTextWithHint("##liveRelayUrl", "wss://your-worker.workers.dev", ref relayUrl, 256))
            {
                cfg.LiveRelayBaseUrl = relayUrl;
                cfg.Save();
            }

            ImGui.SameLine();
            if (ImGui.Button($"{guideLabel}##liveRelayGuide", new Vector2(guideBtnW, 0)))
                Dalamud.Utility.Util.OpenLink(RelayGuideUrl);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T(
                    "Open the GitHub tutorial for deploying a free Cloudflare Workers relay",
                    "在浏览器打开 GitHub 免费 Cloudflare Workers 中继部署教程"));

            var relayToken = cfg.LiveRelayToken ?? "";
            ImGui.SetNextItemWidth(-1f);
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
            ImGui.SetNextItemWidth(120f * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt($"{L.T("Listen Port", "本机监听端口")}##liveDirectPort", ref port))
            {
                cfg.LiveDirectListenPort = Math.Clamp(port, 1024, 65535);
                cfg.Save();
            }

            var pubUrl = cfg.LiveDirectPublicUrl ?? "";
            ImGui.SetNextItemWidth(-1f);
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

        var bitrateIdx = Array.IndexOf(LiveBitrateOptions, cfg.LiveBitrateKbps);
        if (bitrateIdx < 0) bitrateIdx = 1;
        var bitrateLabels = new[]
        {
            "96 kbps",
            L.T("128 kbps (Recommended)", "128 kbps（推荐）"),
            "160 kbps",
            "192 kbps",
        };
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo($"{L.T("Opus Bitrate", "Opus 码率")}##liveBitrate", ref bitrateIdx, bitrateLabels, bitrateLabels.Length))
        {
            cfg.LiveBitrateKbps = LiveBitrateOptions[bitrateIdx];
            dirty = true;
        }

        ImGui.SameLine();
        if (ImGui.Button($"{L.T("Apply Settings", "应用配置")}##liveApply"))
            dirty = true;

        if (dirty)
        {
            cfg.Save();
            plugin.ApplyLiveProxy();
            ReloadLiveCapture();
            if (cfg.LiveTransportMode == LiveTransportMode.Relay && !string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl))
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
        }

        UiUtil.SectionHeader(theme, L.T("LIVE STATUS", "实时状态"));

        if (source is null)
        {
            ImGui.TextDisabled(L.T("Live Capture source not initialized.", "实时内录模块尚未初始化。"));
            return;
        }

        var st = source.HostStatus;
        var stateColor = st.State switch
        {
            "Streaming" => new Vector4(0.3f, 0.85f, 0.45f, 1f),
            "Hibernating" => new Vector4(0.42f, 0.78f, 0.98f, 1f),
            "Connecting" or "Reconnecting" or "Conflict" => new Vector4(0.95f, 0.75f, 0.25f, 1f),
            "Error" => new Vector4(0.95f, 0.35f, 0.35f, 1f),
            _ => new Vector4(0.65f, 0.65f, 0.65f, 1f),
        };
        var stateLabel = st.State switch
        {
            "Streaming" => L.T("Streaming", "正在推流"),
            "Hibernating" => L.T("Hibernating (Silence · Saving quota)", "静音休眠中（已省流/省额度）"),
            "Connecting" => L.T("Connecting", "正在连接"),
            "Reconnecting" => L.T("Reconnecting", "重连中"),
            "Conflict" => L.T("Switching room...", "房间冲突，正在自动切换..."),
            "Error" => L.T("Error", "出错"),
            _ => L.T("Idle", "未启动"),
        };

        ImGui.TextColored(stateColor, $"{L.T("Status", "状态")}: {stateLabel}");
        if (!string.IsNullOrEmpty(st.CapturedProcessName))
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"| {L.T("App", "采集应用")}: {st.CapturedProcessName} (PID {st.CapturedProcessId})");
        }

        if (st.Active)
        {
            var extra = cfg.LiveTransportMode == LiveTransportMode.DirectHost
                            ? $" | {L.T("Direct Listeners", "直连听众")}: {st.DirectSubscribers}"
                            : "";
            var gainText = st.AppliedGain > 1.05f ? $" | {L.T("AutoGain", "自动增益")}: x{st.AppliedGain:F1}" : "";
            ImGui.TextDisabled($"Opus {st.BitrateKbps} kbps | {L.T("Packets Sent", "已发送包数")}: {st.PacketsSent}{gainText}{extra}");
            var meter = st.PeakLevel > 0.0002f ? Math.Clamp(MathF.Pow(st.PeakLevel, 0.45f), 0f, 1f) : 0f;
            ImGui.ProgressBar(meter, new Vector2(-1f, 8f * ImGuiHelpers.GlobalScale), "");
        }

        if (source.CurrentSmtcTrack is { } smtcTrack && !string.IsNullOrWhiteSpace(smtcTrack.DisplayName))
        {
            var playTag = smtcTrack.IsPlaying ? L.T("Playing", "播放中") : L.T("Paused", "已暂停");
            ImGui.TextWrapped($"{L.T("SMTC", "当前曲目")} ({playTag}): {smtcTrack.DisplayName}");
        }
        else
        {
            ImGui.TextDisabled(L.T("SMTC: No media title detected yet (audio still streams).",
                                   "尚未检测到曲目标题（不影响音频正常推流）。"));
        }

        var err = source.LastError ?? st.Error;
        if (!string.IsNullOrWhiteSpace(err))
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), $"{L.T("Error", "错误")}: {err}");

        if (cfg.DebugMode && !string.IsNullOrWhiteSpace(source.ActiveSubscribeUrl))
        {
            ImGui.TextDisabled($"{L.T("Stream URL", "听众流地址")}: {source.ActiveSubscribeUrl}");
            if (ImGui.SmallButton($"{L.T("Copy Stream URL", "复制流地址")}##liveCopyUrl"))
                ImGui.SetClipboardText(source.ActiveSubscribeUrl);
        }

        if (cfg.LiveTransportMode == LiveTransportMode.Relay && !string.IsNullOrWhiteSpace(cfg.LiveRelayBaseUrl))
            DrawCloudflareQuotaSection(cfg);

        DrawLiveLyricsSection(cfg, source);
    }

    private void DrawCloudflareQuotaSection(Configuration cfg)
    {
        quotaClient.MaybeAutoRefresh(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());

        UiUtil.SectionHeader(theme, L.T("CLOUDFLARE DAILY QUOTA", "Cloudflare 今日官方额度"));

        var loading = quotaClient.IsLoading;
        var snap = quotaClient.Current;

        if (snap is null && loading)
        {
            ImGui.TextDisabled(L.T("Fetching official daily quota from relay...", "正在向中继查询 Cloudflare 官方今日额度..."));
            return;
        }

        if (snap is null) return;

        if (!snap.Ok)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.95f, 0.45f, 0.45f, 1f)))
            {
                ImGui.TextWrapped($"{L.T("Quota query failed", "额度查询失败")}: {snap.Error ?? "Unknown error"}");
            }
            if (ImGui.SmallButton($"{(loading ? L.T("Refreshing...", "刷新中...") : L.T("Retry", "重试"))}##quotaRetry") && !loading)
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
            return;
        }

        if (!snap.Configured)
        {
            var hint = snap.IsLegacyRelay
                           ? L.T("Relay does not have /quota yet. Redeploy the latest Worker and set CF_ACCOUNT_ID + CF_API_TOKEN (see Free Relay Guide).",
                                 "当前中继版本暂不支持额度查询，请更新中继源码并配置只读 CF_ACCOUNT_ID / CF_API_TOKEN（详见「白嫖服务器教程」）。")
                           : L.T("Official quota display is not enabled on this relay (set read-only CF_ACCOUNT_ID & CF_API_TOKEN secrets on Worker; see Free Relay Guide).",
                                 "中继尚未配置官方额度查询（在中继设置只读 CF_ACCOUNT_ID 与 CF_API_TOKEN 即可显示，详见「白嫖服务器教程」）。");
            using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
            {
                ImGui.TextWrapped(hint);
            }
            if (ImGui.SmallButton($"{(loading ? L.T("Refreshing...", "刷新中...") : L.T("Refresh Quota", "刷新额度"))}##quotaRefreshUncfg") && !loading)
                quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());
            return;
        }

        var barH = 16f * ImGuiHelpers.GlobalScale;

        if (snap.DoDurationGbSeconds is { } dur)
        {
            var remGbs = Math.Max(0d, dur.Limit - dur.Used);
            var remHours = remGbs / 450d; // 128 MB * 3600s = 450 GB-s per active broadcaster hour
            var overlay = L.T(
                $"DO Duration: {dur.Used:N1} / {dur.Limit:N0} GB-s ({dur.Percent:F1}%) · ~{remHours:F1}h left",
                $"DO 时长: {dur.Used:N1} / {dur.Limit:N0} GB-s ({dur.Percent:F1}%) · 约剩 {remHours:F1} 小时");
            DrawQuotaBar(dur.Ratio, barH, overlay);
        }

        if (snap.DoRequests is { } doReq)
        {
            var overlay = L.T(
                $"DO Requests: {doReq.Used:N0} / {doReq.Limit:N0} ({doReq.Percent:F1}%)",
                $"DO 请求: {doReq.Used:N0} / {doReq.Limit:N0} ({doReq.Percent:F1}%)");
            DrawQuotaBar(doReq.Ratio, barH, overlay);
        }

        var parts = new List<string>(2);
        if (snap.WorkersRequests is { } wReq)
        {
            parts.Add(L.T(
                $"Workers: {wReq.Used:N0} / {wReq.Limit:N0} ({wReq.Percent:F1}%)",
                $"Worker 请求: {wReq.Used:N0} / {wReq.Limit:N0} ({wReq.Percent:F1}%)"));
        }

        if (snap.ResetsAtUtc is { } resetUtc)
        {
            var rem = resetUtc - DateTimeOffset.UtcNow;
            if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
            parts.Add(L.T(
                $"Resets in {(int)rem.TotalHours}h {rem.Minutes}m (00:00 UTC)",
                $"距重置 {(int)rem.TotalHours}小时{rem.Minutes}分（每天 08:00）"));
        }

        if (parts.Count > 0)
            ImGui.TextDisabled(string.Join("  |  ", parts));

        var refreshLabel = loading ? L.T("Refreshing...", "刷新中...") : L.T("Refresh Quota", "刷新额度");
        if (ImGui.SmallButton($"{refreshLabel}##quotaRefresh") && !loading)
            quotaClient.RefreshNow(cfg.LiveRelayBaseUrl, cfg.LiveRelayToken, cfg.BuildLiveProxyConfig());

        if (snap.FetchedAtUtc is { } fetched)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(L.T(
                $"Updated {fetched.ToLocalTime():HH:mm:ss} (CF stats may lag 1-3 min)",
                $"更新于 {fetched.ToLocalTime():HH:mm:ss}（CF 官方统计约有 1~3 分钟延迟）"));
        }
    }

    private static void DrawQuotaBar(double ratio, float height, string overlay)
    {
        var fillColor = ratio switch
        {
            >= 0.90d => new Vector4(0.86f, 0.28f, 0.28f, 1f),
            >= 0.70d => new Vector4(0.88f, 0.65f, 0.20f, 1f),
            _ => new Vector4(0.24f, 0.68f, 0.42f, 1f),
        };
        using var col = ImRaii.PushColor(ImGuiCol.PlotHistogram, fillColor);
        ImGui.ProgressBar((float)ratio, new Vector2(-1f, height), overlay);
    }

    private void DrawLiveLyricsSection(Configuration cfg, Broadcast.LiveCapture.LiveCaptureSource source)
    {
        UiUtil.SectionHeader(theme, L.T("LIVE LYRICS", "实时歌词同步"));

        var lyricsEnabled = cfg.LiveLyricsEnabled;
        if (ImGui.Checkbox($"{L.T("Enable Live Lyrics (Overhead 3D projection)", "启用实时歌词（头顶投影同步）")}##liveLyricsEnabled", ref lyricsEnabled))
        {
            cfg.LiveLyricsEnabled = lyricsEnabled;
            cfg.Save();
            ReloadLiveCapture();
        }

        if (!cfg.LiveLyricsEnabled) return;

        var lyric = source.HostStatus.CurrentLyric;
        if (lyric is null || string.IsNullOrWhiteSpace(lyric.TrackTitle))
        {
            ImGui.TextDisabled(L.T(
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
                ? new Vector4(0.35f, 0.85f, 0.50f, 1f)
                : lyric.Source == "Loading"
                    ? new Vector4(0.95f, 0.78f, 0.30f, 1f)
                    : new Vector4(0.75f, 0.65f, 0.65f, 1f);

            ImGui.TextColored(srcCol, $"{L.T("Source", "词库")}: {srcBadge}");
            ImGui.SameLine();
            ImGui.TextDisabled($"| {timelineBadge}");

            if (!string.IsNullOrWhiteSpace(lyric.Line))
            {
                ImGui.TextWrapped(lyric.Line);
                if (!string.IsNullOrWhiteSpace(lyric.Translation))
                    ImGui.TextDisabled(lyric.Translation);
            }
            else if (lyric.HasSyncedLyrics)
            {
                ImGui.TextDisabled(L.T("(Intro / Instrumental)", "（前奏 / 间奏中）"));
            }
        }

        ImGui.TextDisabled($"{L.T("Timing Offset", "时间偏移")}: {cfg.LiveLyricOffsetMs / 1000.0:+0.0;-0.0;0.0}s");
        ImGui.SameLine();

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

    private void DrawFolder()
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
        ImGui.TextDisabled(savedFolder ?? L.T("(no folder)", "（未选择文件夹）"));

        DrawBrowserStatus();
        DrawPlayer();
    }

    private void DrawMod()
    {
        if (plugin.Penumbra?.IsAvailable is false or null)
        {
            ImGui.TextDisabled(L.T("Penumbra isn't installed or hasn't finished loading.",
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
        ImGui.SetNextItemWidth(-1f);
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
        DrawPlayer();
    }

    private void DrawBrowserStatus()
    {
        var status = plugin.Broadcast?.BrowserLoad;
        if (status is { Loading: true }) ImGui.TextDisabled(L.T("Loading library...", "正在扫描曲库..."));
        else if (status?.Error is { } error)
            ImGui.TextColored(new Vector4(0.85f, 0.25f, 0.25f, 1f),
                              L.T($"Library load failed: {error}", $"曲库加载失败：{error}"));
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
            ImGui.SetNextItemWidth(-1f);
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
        UiUtil.SectionHeader(theme, L.T("CONFIG", "连接配置"));

        var c = plugin.Configuration;
        var status = plugin.Broadcast?.ActiveBeefweb?.Status;
        var connected = status?.Connected ?? false;

        var col = connected ? theme.Accent : new Vector4(0.85f, 0.25f, 0.25f, 1f);
        UiUtil.IconColored(FontAwesomeIcon.Circle, col);
        ImGui.SameLine();
        if (connected)
            ImGui.TextUnformatted(L.T($"Connected to localhost:{c.BeefwebPort}", $"已连接到 localhost:{c.BeefwebPort}"));
        else
        {
            ImGui.TextUnformatted(L.T("Not detected.", "未检测到播放器。"));
            ImGui.TextDisabled(L.T($"Is foobar2000/DeaDBeeF running on localhost:{c.BeefwebPort}?",
                                   $"请确认 foobar2000/DeaDBeeF 是否运行在 localhost:{c.BeefwebPort}？"));
            ImGui.TextDisabled(L.T("(Reminder: beefweb component must be installed. See setup guide.)",
                                   "（提示：需先在播放器中安装 beefweb 插件）"));
        }

        var port = c.BeefwebPort;
        ImGui.SetNextItemWidth(50f * ImGuiHelpers.GlobalScale);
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
            if (ImGui.Checkbox($"{L.T("Use SSE (recommended)", "使用 SSE 推送（推荐）")}##bwSse", ref sse))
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

        UiUtil.SectionHeader(theme, L.T("CONTROLS", "播放控制"));

        var snap = plugin.Broadcast?.ActiveBeefweb?.Current;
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
            UiUtil.NowPlaying(theme, FontAwesomeIcon.ExclamationTriangle,
                              L.T($"Can't sync '{uns.Track}' ({reason})", $"无法同步“{uns.Track}”（{reason}）"));
        }
        else
            DrawNowPlaying(snap);

        ImGuiHelpers.ScaledDummy(2f);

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

    private void DrawNowPlaying(SourceSnapshot? snap)
    {
        if (snap is null)
        {
            UiUtil.NowPlaying(theme, FontAwesomeIcon.Music, L.T("Not playing", "未在播放"));
            return;
        }

        var label = !string.IsNullOrEmpty(snap.Meta.DisplayName) ? snap.Meta.DisplayName : Path.GetFileName(snap.FilePath);
        UiUtil.NowPlaying(theme, FontAwesomeIcon.Music,
                          $"{(snap.IsPlaying ? L.T("Playing", "播放中") : L.T("Paused", "已暂停"))}: {label}");

        var total = TimeSpan.FromMilliseconds(snap.Meta.DurationMs);
        if (total > TimeSpan.Zero)
        {
            var elapsed = snap.Position + (snap.IsPlaying ? DateTimeOffset.UtcNow - snap.AsOf : TimeSpan.Zero);
            if (elapsed > total) elapsed = total;
            UiUtil.ProgressMeter(theme, (float)(elapsed / total), snap.IsPlaying,
                                 $"{UiUtil.FormatTime(elapsed)} / {UiUtil.FormatTime(total)}");
        }
    }

    // Shared transport + library controls for whatever local source is active (folder or mod).
    private void DrawPlayer()
    {
        var player = plugin.Broadcast?.ActiveLocalSource;

        plugin.Monitor.Sync(player);

        if (player is null)
        {
            ImGui.TextDisabled(L.T("Nothing loaded.", "未加载曲库。"));
            return;
        }

        UiUtil.SectionHeader(theme, L.T("PLAYER", "播放器"));

        DrawControls(player);
        DrawSeek(player);
        DrawUpNext(player);

        UiUtil.SectionHeader(theme, L.T("LIBRARY", "曲库"));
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
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Random, L.T("Shuffle upcoming", "随机打乱待播")))
                player.ShuffleUpcoming();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Shuffle source tracks (doesn't affect manual queue)", "随机打乱来源曲目（不影响手动插播队列）"));
        ImGui.SameLine();
        using (ImRaii.Disabled(queue.Count == 0))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Ban, L.T("Clear", "清空队列")))
            {
                player.ClearQueue();
                selectedQueueId = null;
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Clear manual queue (source playback continues)", "清空手动插播队列（不影响当前播放）"));

        var upNextHeight = (6f * ImGui.GetTextLineHeightWithSpacing()) + (2f * ImGui.GetStyle().FramePadding.Y);
        using var queueChild = ImRaii.Child("upnext", new Vector2(0, upNextHeight), true);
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

        if (upcoming.Count == 0)
            return;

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
        DrawMonitorVolume(plugin.Monitor, player);
    }

    internal static void DrawMonitorVolume(MonitorVolume monitor, LocalSource player)
    {
        var muteWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        var avail = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(MathF.Max(60f * ImGuiHelpers.GlobalScale, avail - muteWidth));
        var sliderPos = UiUtil.AmplitudeToSlider(monitor.Volume);
        if (ImGui.SliderFloat("##bcastvol", ref sliderPos, 0f, 1f, $"{sliderPos * 100f:0}%%"))
            monitor.Set(player, UiUtil.SliderToAmplitude(sliderPos));
        if (ImGui.IsItemDeactivatedAfterEdit())
            monitor.Save();

        ImGui.SameLine();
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
        ImGui.InputTextWithHint("##libfilter", L.T("Search...", "搜索曲目..."), ref libFilter, 256);

        var queueIndexes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < player.Queue.Count; i++)
        {
            var path = player.Queue[i].Track.FilePath;
            if (!queueIndexes.TryGetValue(path, out var indexes))
                queueIndexes[path] = indexes = [];
            indexes.Add(i + 1);
        }

        if (selectedLibraryIndex >= tracks.Count) selectedLibraryIndex = -1;
        var setActiveText = L.T("Set as Active", "设为当前来源");
        var setActiveWidth = ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Check, setActiveText);
        var setActiveX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - setActiveWidth;
        using (ImRaii.Disabled(selectedLibraryIndex < 0))
        {
            var selected = selectedLibraryIndex >= 0 ? tracks[selectedLibraryIndex] : null;
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plus, L.T("Add to queue", "加入队列")) &&
                selected is not null)
                player.AddToEnd(selected);
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.StepForward, L.T("Play next", "下一首播放")) &&
                selected is not null)
                player.AddNext(selected);
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Play, L.T("Play now", "立即播放")) &&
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

        using var hover = ImRaii.PushColor(ImGuiCol.HeaderHovered, theme.Accent with { W = 0.15f })
                                .Push(ImGuiCol.HeaderActive, theme.Accent with { W = 0.25f });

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
                {
                    markerWidth = MathF.Max(markerWidth, ImGui.CalcTextSize($"{playingIcon} {currentQueued}").X);
                }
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
