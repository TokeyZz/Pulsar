using System;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace Pulsar.Windows;

internal enum MainTab
{
    Listening,
    Broadcast,
}

public class MainWindow : Window, IDisposable
{
    private static readonly string[] NavLabelsEn =
    [
        $"{FontAwesomeIcon.Headphones.ToIconString()} Listening",
        $"{FontAwesomeIcon.BroadcastTower.ToIconString()} Broadcast",
        $"{FontAwesomeIcon.SlidersH.ToIconString()} Settings",
    ];

    private static readonly string[] NavLabelsZh =
    [
        $"{FontAwesomeIcon.Headphones.ToIconString()} 收听",
        $"{FontAwesomeIcon.BroadcastTower.ToIconString()} 播歌",
        $"{FontAwesomeIcon.SlidersH.ToIconString()} 设置",
    ];

    private static readonly string[] NavLabelsDebugEn =
    [
        $"{FontAwesomeIcon.Headphones.ToIconString()} Listen",
        $"{FontAwesomeIcon.BroadcastTower.ToIconString()} Broadcast",
        $"{FontAwesomeIcon.SlidersH.ToIconString()} Settings",
        $"{FontAwesomeIcon.Wrench.ToIconString()} Debug",
    ];

    private static readonly string[] NavLabelsDebugZh =
    [
        $"{FontAwesomeIcon.Headphones.ToIconString()} 收听",
        $"{FontAwesomeIcon.BroadcastTower.ToIconString()} 播歌",
        $"{FontAwesomeIcon.SlidersH.ToIconString()} 设置",
        $"{FontAwesomeIcon.Wrench.ToIconString()} 调试",
    ];

    private readonly Plugin plugin;

    private readonly FileDialogManager fileDialogManager;

    private readonly ListeningTab listeningTab;
    private readonly BroadcastTab broadcastTab;
    private readonly ConfigTab configTab;
    private readonly DebugTab debugTab;

    private int activeNavIndex; // 0=Listening, 1=Broadcast, 2=Config, 3=Debug
    private UiTheme.StyleToken? activeStyle;

    internal UiTheme Theme { get; }

    private MainTab? CurrentMainTab => activeNavIndex switch
    {
        0 => MainTab.Listening,
        1 => MainTab.Broadcast,
        _ => null,
    };

    /// <summary>Closes the window if it's already showing this tab; otherwise opens it there.</summary>
    internal void Toggle(MainTab tab)
    {
        if (IsOpen && CurrentMainTab == tab)
        {
            IsOpen = false;
            return;
        }

        activeNavIndex = tab == MainTab.Listening ? 0 : 1;
        IsOpen = true;
        BringToFront();
    }

    public MainWindow(Plugin plugin) : base(GetWindowName(),
                                            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        Size = new Vector2(520, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460, 440),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };

        this.plugin = plugin;
        fileDialogManager = new FileDialogManager();
        Theme = new UiTheme(Plugin.PluginInterface, plugin.Configuration.UiTheme);

        listeningTab = new ListeningTab(plugin, Theme);
        broadcastTab = new BroadcastTab(plugin, fileDialogManager, Theme);
        configTab = new ConfigTab(plugin, fileDialogManager, Theme);
        debugTab = new DebugTab(plugin, fileDialogManager);
    }

    private static string GetWindowName()
    {
#if DEBUG
        return $"Pulsar(EXTRA) Dev Build ({GetTitlebarBuildVersion()})###pulsar";
#else
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version is null
            ? "Pulsar(EXTRA)###pulsar"
            : $"Pulsar(EXTRA) {version.Major}.{version.Minor}.{version.Build}.{version.Revision}###pulsar";
#endif
    }

    private static string GetTitlebarBuildVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informationalVersion =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion)) return FormatTitlebarBuildVersion(informationalVersion);

        var version = assembly.GetName().Version;
        return version is null ? "unknown" : $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
    }

    private static string FormatTitlebarBuildVersion(string informationalVersion)
    {
        const string dirtySuffix = "-dirty";

        var isDirty = informationalVersion.EndsWith(dirtySuffix, StringComparison.Ordinal);
        if (isDirty) informationalVersion = informationalVersion[..^dirtySuffix.Length];

        var metadataIndex = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        if (metadataIndex < 0 || metadataIndex >= informationalVersion.Length - 1)
            return isDirty ? informationalVersion + "*" : informationalVersion;

        var version = informationalVersion[..metadataIndex];
        var sourceRevision = informationalVersion[(metadataIndex + 1)..];
        var hashIndex = sourceRevision.LastIndexOf("-g", StringComparison.Ordinal);
        var countIndex = hashIndex > 0 ? sourceRevision.LastIndexOf('-', hashIndex - 1) : -1;
        var displayVersion =
            countIndex >= 0 &&
            int.TryParse(sourceRevision[(countIndex + 1)..hashIndex], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                ? $"{version}-{sourceRevision[(countIndex + 1)..]}"
                : $"{version}+{sourceRevision}";

        return isDirty ? displayVersion + "*" : displayVersion;
    }

    public void Dispose()
    {
        fileDialogManager.Reset();
        broadcastTab.Dispose();
        configTab.Dispose();
        Theme.Dispose();
    }

    public Task WaitFontsReadyAsync(CancellationToken ct) => Theme.WaitFontsReadyAsync(ct);

    public override void PreDraw()
    {
        if (Theme.Preset != plugin.Configuration.UiTheme)
            Theme.SetPreset(plugin.Configuration.UiTheme);
        FestiveTheme.SyncFrame(plugin, Theme);
        activeStyle = Theme.PushMainWindowStyle();
    }

    public override void PostDraw()
    {
        activeStyle?.Pop();
        activeStyle = null;
    }

    public override void Draw()
    {
        var winMin = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        FestiveTheme.DrawMainWindowBackdrop(winMin, winSize);

        var debug = plugin.Configuration.DebugMode;
        if (!debug && activeNavIndex > 2) activeNavIndex = 0;

        var navLabels = debug
                            ? (L.IsChinese ? NavLabelsDebugZh : NavLabelsDebugEn)
                            : (L.IsChinese ? NavLabelsZh : NavLabelsEn);

        var picked = UiWidgets.SegmentedControl(
            Theme, "main_nav", navLabels, activeNavIndex,
            useIconFont: true, height: 34f * ImGuiHelpers.GlobalScale);
        if (picked >= 0) activeNavIndex = picked;

        ImGuiHelpers.ScaledDummy(6f);

        switch (activeNavIndex)
        {
            case 0:
                listeningTab.Draw();
                break;
            case 1:
                broadcastTab.Draw();
                break;
            case 2:
                configTab.Draw();
                break;
            case 3 when debug:
                debugTab.Draw();
                break;
        }

        fileDialogManager.Draw();
        FestiveTheme.DrawMainWindowOrnaments(Theme, winMin, winSize);
    }
}
