using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Pulsar.Playback;

namespace Pulsar.Windows;

internal sealed class ConfigTab(Plugin plugin, FileDialogManager fileDialogManager, UiTheme theme) : IDisposable
{
    private string inputFolder = "";
    private string outputFolder = "";
    private Task? conversion;
    private CancellationTokenSource? cancellation;
    private ScdConversionProgress progress = new();

    public void Dispose()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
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

    private void DrawCheckbox(string label, bool value, System.Action<bool> set)
    {
        if (!ImGui.Checkbox(label, ref value)) return;
        set(value);
        plugin.Configuration.Save();
    }
}
