using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;

namespace Pulsar.Windows;

internal readonly record struct UiPalette(
    bool FollowDalamud,
    Vector4 WindowBg,
    Vector4 TitleBg,
    Vector4 CardBg,
    Vector4 CardBgAlt,
    Vector4 CardBorder,
    Vector4 CardBorderHover,
    Vector4 ControlBg,
    Vector4 ControlHover,
    Vector4 ControlActive,
    Vector4 TextPrimary,
    Vector4 TextSecondary,
    Vector4 TextMuted,
    Vector4 Accent,
    Vector4 AccentBright,
    Vector4 Success,
    Vector4 Warning,
    Vector4 Danger,
    Vector4 Info,
    Vector4 QueueAccent,
    Vector4 BarBg);

/// <summary>
/// Shared visual language, curated multi-theme studio palettes, font handles, and scoped ImGui styling
/// for Pulsar(EXTRA). Constructed by <see cref="MainWindow"/> and handed to tabs and floating bars.
/// </summary>
internal sealed class UiTheme : IDisposable
{
    private UiThemePreset preset;
    private UiPalette basePalette;
    private UiPalette palette;
    private float festiveBlend;

    public UiThemePreset Preset => preset;
    public UiPalette Palette => palette;

    // Semantic colors consumed across existing and redesigned UI
    public Vector4 Accent => palette.Accent;
    public Vector4 AccentBright => palette.AccentBright;
    public Vector4 AccentSoft => palette.Accent with { W = 0.15f };
    public Vector4 AccentGlow => palette.Accent with { W = 0.22f };
    public Vector4 QueueAccent => palette.QueueAccent;
    public Vector4 Silent => palette.Danger;
    public Vector4 Success => palette.Success;
    public Vector4 Warning => palette.Warning;
    public Vector4 Danger => palette.Danger;
    public Vector4 Info => palette.Info;
    public Vector4 Neutral => palette.TextMuted;

    public Vector4 CardBg => palette.FollowDalamud ? DeriveDalamudCardBg(0.045f) : palette.CardBg;
    public Vector4 CardBgAlt => palette.FollowDalamud ? DeriveDalamudCardBg(-0.025f) : palette.CardBgAlt;
    public Vector4 CardBorder => palette.CardBorder;
    public Vector4 CardBorderHover => palette.CardBorderHover;
    public Vector4 ControlBg => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg] : palette.ControlBg;
    public Vector4 ControlHover => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBgHovered] : palette.ControlHover;
    public Vector4 ControlActive => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBgActive] : palette.ControlActive;
    public Vector4 TextPrimary => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] : palette.TextPrimary;
    public Vector4 TextSecondary => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] with { W = 0.72f } : palette.TextSecondary;
    public Vector4 TextMuted => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled] : palette.TextMuted;
    public Vector4 BarBg => palette.FollowDalamud ? ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg] : palette.BarBg;

    public CoverArtManager Covers { get; } = new();

    /// <summary>Larger crisp font (1.32x) for Hero song titles.</summary>
    public IFontHandle TitleFont { get; }

    /// <summary>1.12x default font for card headers and section titles.</summary>
    public IFontHandle HeaderFont { get; }

    /// <summary>1.2x default font with FontAwesome merged in.</summary>
    public IFontHandle MediumFont { get; }

    /// <summary>Default font with FontAwesome merged in.</summary>
    public IFontHandle IconTextFont { get; }

    /// <summary>High-resolution font (2.2x default) for crisp overhead lyrics scaling.</summary>
    public IFontHandle LyricFont { get; }

    public UiTheme(IDalamudPluginInterface pi, UiThemePreset initialPreset = UiThemePreset.ObsidianJade)
    {
        SetPreset(initialPreset);

        TitleFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            tk.AddDalamudDefaultFont(-1.32f);
        }));

        HeaderFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            tk.AddDalamudDefaultFont(-1.12f);
        }));

        MediumFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var font = tk.AddDalamudDefaultFont(-1.2f);
            tk.AddFontAwesomeIconFont(new SafeFontConfig
            {
                SizePx = UiBuilder.DefaultFontSizePx * 1.2f,
                MergeFont = font,
            });
        }));

        IconTextFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var font = tk.AddDalamudDefaultFont(-1f);
            tk.AddFontAwesomeIconFont(new SafeFontConfig
            {
                SizePx = UiBuilder.DefaultFontSizePx * 0.80f,
                MergeFont = font,
                GlyphExtraSpacing = new Vector2(UiBuilder.DefaultFontSizePx * 0.25f, 0f),
            });
        }));

        LyricFont = pi.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            tk.AddDalamudDefaultFont(-2.2f);
        }));
    }

    public void SetPreset(UiThemePreset next)
    {
        if (!Enum.IsDefined(next)) next = UiThemePreset.ObsidianJade;
        preset = next;
        basePalette = GetPalette(next);
        ApplyEffectivePalette();
    }

    internal void SetFestiveOverride(bool active, float blendAmount)
    {
        var next = active ? Math.Clamp(blendAmount, 0f, 1f) : 0f;
        if (MathF.Abs(next - festiveBlend) < 0.001f) return;
        festiveBlend = next;
        ApplyEffectivePalette();
    }

    private void ApplyEffectivePalette()
    {
        if (festiveBlend <= 0.002f)
        {
            palette = basePalette;
            return;
        }

        if (festiveBlend >= 0.998f || basePalette.FollowDalamud)
        {
            palette = FestiveTheme.Palette;
            return;
        }

        var a = basePalette;
        var b = FestiveTheme.Palette;
        var t = festiveBlend;
        palette = new UiPalette(
            FollowDalamud: false,
            WindowBg: UiWidgets.Lerp(a.WindowBg, b.WindowBg, t),
            TitleBg: UiWidgets.Lerp(a.TitleBg, b.TitleBg, t),
            CardBg: UiWidgets.Lerp(a.CardBg, b.CardBg, t),
            CardBgAlt: UiWidgets.Lerp(a.CardBgAlt, b.CardBgAlt, t),
            CardBorder: UiWidgets.Lerp(a.CardBorder, b.CardBorder, t),
            CardBorderHover: UiWidgets.Lerp(a.CardBorderHover, b.CardBorderHover, t),
            ControlBg: UiWidgets.Lerp(a.ControlBg, b.ControlBg, t),
            ControlHover: UiWidgets.Lerp(a.ControlHover, b.ControlHover, t),
            ControlActive: UiWidgets.Lerp(a.ControlActive, b.ControlActive, t),
            TextPrimary: UiWidgets.Lerp(a.TextPrimary, b.TextPrimary, t),
            TextSecondary: UiWidgets.Lerp(a.TextSecondary, b.TextSecondary, t),
            TextMuted: UiWidgets.Lerp(a.TextMuted, b.TextMuted, t),
            Accent: UiWidgets.Lerp(a.Accent, b.Accent, t),
            AccentBright: UiWidgets.Lerp(a.AccentBright, b.AccentBright, t),
            Success: UiWidgets.Lerp(a.Success, b.Success, t),
            Warning: UiWidgets.Lerp(a.Warning, b.Warning, t),
            Danger: UiWidgets.Lerp(a.Danger, b.Danger, t),
            Info: UiWidgets.Lerp(a.Info, b.Info, t),
            QueueAccent: UiWidgets.Lerp(a.QueueAccent, b.QueueAccent, t),
            BarBg: UiWidgets.Lerp(a.BarBg, b.BarBg, t));
    }

    public static UiPalette GetPalette(UiThemePreset p) => p switch
    {
        UiThemePreset.NoirGold => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x101012, 0.97f),
            TitleBg: Hex(0x131215, 0.98f),
            CardBg: Hex(0x19181C, 0.96f),
            CardBgAlt: Hex(0x131216, 0.95f),
            CardBorder: new Vector4(0.86f, 0.72f, 0.45f, 0.14f),
            CardBorderHover: new Vector4(0.88f, 0.75f, 0.48f, 0.34f),
            ControlBg: Hex(0x211F24, 1f),
            ControlHover: Hex(0x2B282F, 1f),
            ControlActive: Hex(0x36313B, 1f),
            TextPrimary: Hex(0xF6F1E7, 1f),
            TextSecondary: Hex(0xB8AFA0, 1f),
            TextMuted: Hex(0x7B7366, 1f),
            Accent: Hex(0xD8B064, 1f),
            AccentBright: Hex(0xE8C884, 1f),
            Success: Hex(0x4CC38A, 1f),
            Warning: Hex(0xE8A848, 1f),
            Danger: Hex(0xDC5A5A, 1f),
            Info: Hex(0x63B3ED, 1f),
            QueueAccent: Hex(0x88AEE0, 1f),
            BarBg: Hex(0x121114, 0.94f)),

        UiThemePreset.MidnightCyan => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x0C1119, 0.97f),
            TitleBg: Hex(0x0E1520, 0.98f),
            CardBg: Hex(0x131C29, 0.96f),
            CardBgAlt: Hex(0x0E1520, 0.95f),
            CardBorder: new Vector4(0.45f, 0.78f, 0.98f, 0.13f),
            CardBorderHover: new Vector4(0.45f, 0.78f, 0.98f, 0.32f),
            ControlBg: Hex(0x1A2637, 1f),
            ControlHover: Hex(0x223247, 1f),
            ControlActive: Hex(0x2B3E58, 1f),
            TextPrimary: Hex(0xEEF6FF, 1f),
            TextSecondary: Hex(0x9BB0C9, 1f),
            TextMuted: Hex(0x647992, 1f),
            Accent: Hex(0x45B6E8, 1f),
            AccentBright: Hex(0x6BCEFA, 1f),
            Success: Hex(0x3CD093, 1f),
            Warning: Hex(0xF0AE4A, 1f),
            Danger: Hex(0xE05A66, 1f),
            Info: Hex(0x68C8FF, 1f),
            QueueAccent: Hex(0x7FA8F8, 1f),
            BarBg: Hex(0x0E1520, 0.94f)),

        UiThemePreset.VelvetSakura => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x141015, 0.97f),
            TitleBg: Hex(0x18131A, 0.98f),
            CardBg: Hex(0x1E1821, 0.96f),
            CardBgAlt: Hex(0x17121A, 0.95f),
            CardBorder: new Vector4(0.92f, 0.62f, 0.75f, 0.14f),
            CardBorderHover: new Vector4(0.94f, 0.66f, 0.78f, 0.34f),
            ControlBg: Hex(0x28202C, 1f),
            ControlHover: Hex(0x332838, 1f),
            ControlActive: Hex(0x403146, 1f),
            TextPrimary: Hex(0xFAF2F6, 1f),
            TextSecondary: Hex(0xBBA7B4, 1f),
            TextMuted: Hex(0x7F6C79, 1f),
            Accent: Hex(0xE084A6, 1f),
            AccentBright: Hex(0xF0A0BE, 1f),
            Success: Hex(0x52C99A, 1f),
            Warning: Hex(0xEDB25C, 1f),
            Danger: Hex(0xE05E68, 1f),
            Info: Hex(0x7ABCF2, 1f),
            QueueAccent: Hex(0xA49CE8, 1f),
            BarBg: Hex(0x171219, 0.94f)),

        UiThemePreset.NebulaViolet => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x10101A, 0.97f),
            TitleBg: Hex(0x131320, 0.98f),
            CardBg: Hex(0x181928, 0.96f),
            CardBgAlt: Hex(0x121320, 0.95f),
            CardBorder: new Vector4(0.66f, 0.56f, 0.98f, 0.14f),
            CardBorderHover: new Vector4(0.68f, 0.58f, 0.98f, 0.34f),
            ControlBg: Hex(0x212337, 1f),
            ControlHover: Hex(0x2B2D46, 1f),
            ControlActive: Hex(0x353856, 1f),
            TextPrimary: Hex(0xF2F2FF, 1f),
            TextSecondary: Hex(0xA7A8C8, 1f),
            TextMuted: Hex(0x6D6F8F, 1f),
            Accent: Hex(0x9A7FF2, 1f),
            AccentBright: Hex(0xB49EFF, 1f),
            Success: Hex(0x46CE96, 1f),
            Warning: Hex(0xEFAE52, 1f),
            Danger: Hex(0xE05B6B, 1f),
            Info: Hex(0x65C2F5, 1f),
            QueueAccent: Hex(0x72A6F2, 1f),
            BarBg: Hex(0x131320, 0.94f)),

        UiThemePreset.StudioMono => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x111214, 0.97f),
            TitleBg: Hex(0x141518, 0.98f),
            CardBg: Hex(0x1A1C1F, 0.96f),
            CardBgAlt: Hex(0x141518, 0.95f),
            CardBorder: new Vector4(1f, 1f, 1f, 0.09f),
            CardBorderHover: new Vector4(1f, 1f, 1f, 0.24f),
            ControlBg: Hex(0x23252A, 1f),
            ControlHover: Hex(0x2D3036, 1f),
            ControlActive: Hex(0x383C44, 1f),
            TextPrimary: Hex(0xF5F6F8, 1f),
            TextSecondary: Hex(0xA7ACB5, 1f),
            TextMuted: Hex(0x6E747E, 1f),
            Accent: Hex(0xD2D8E2, 1f),
            AccentBright: Hex(0xECEFF5, 1f),
            Success: Hex(0x47C98F, 1f),
            Warning: Hex(0xEBB050, 1f),
            Danger: Hex(0xDC5C5C, 1f),
            Info: Hex(0x6BBCE8, 1f),
            QueueAccent: Hex(0x8EADE0, 1f),
            BarBg: Hex(0x131417, 0.94f)),

        UiThemePreset.FollowDalamud => new UiPalette(
            FollowDalamud: true,
            WindowBg: Hex(0x14161B, 0.96f),
            TitleBg: Hex(0x14161B, 0.96f),
            CardBg: Hex(0x1C1F26, 0.96f),
            CardBgAlt: Hex(0x14161B, 0.95f),
            CardBorder: new Vector4(1f, 1f, 1f, 0.10f),
            CardBorderHover: new Vector4(1f, 1f, 1f, 0.24f),
            ControlBg: Hex(0x232730, 1f),
            ControlHover: Hex(0x2D323E, 1f),
            ControlActive: Hex(0x373E4C, 1f),
            TextPrimary: Hex(0xF2F5F8, 1f),
            TextSecondary: Hex(0xA3AEBD, 1f),
            TextMuted: Hex(0x707B8B, 1f),
            Accent: Hex(0x3DBD86, 1f),
            AccentBright: Hex(0x57D6A0, 1f),
            Success: Hex(0x3DBD86, 1f),
            Warning: Hex(0xEBAE4E, 1f),
            Danger: Hex(0xDC5A5A, 1f),
            Info: Hex(0x58B8EC, 1f),
            QueueAccent: Hex(0x6E9FE2, 1f),
            BarBg: Hex(0x14161B, 0.94f)),

        // ObsidianJade (default)
        _ => new UiPalette(
            FollowDalamud: false,
            WindowBg: Hex(0x0E1217, 0.97f),
            TitleBg: Hex(0x11161C, 0.98f),
            CardBg: Hex(0x161B23, 0.96f),
            CardBgAlt: Hex(0x11151C, 0.95f),
            CardBorder: new Vector4(1f, 1f, 1f, 0.08f),
            CardBorderHover: new Vector4(0.32f, 0.80f, 0.58f, 0.34f),
            ControlBg: Hex(0x1E2530, 1f),
            ControlHover: Hex(0x26303E, 1f),
            ControlActive: Hex(0x2F3B4D, 1f),
            TextPrimary: Hex(0xF1F5F9, 1f),
            TextSecondary: Hex(0x9AA8BC, 1f),
            TextMuted: Hex(0x64748B, 1f),
            Accent: Hex(0x38B882, 1f),
            AccentBright: Hex(0x52D49C, 1f),
            Success: Hex(0x38C688, 1f),
            Warning: Hex(0xEDAE49, 1f),
            Danger: Hex(0xDF5B5B, 1f),
            Info: Hex(0x54B8EB, 1f),
            QueueAccent: Hex(0x6C9CE0, 1f),
            BarBg: Hex(0x10141A, 0.94f)),
    };

    public static string GetThemeName(UiThemePreset p) => p switch
    {
        UiThemePreset.ObsidianJade => L.T("Obsidian Jade", "曜石青翡"),
        UiThemePreset.NoirGold => L.T("Noir Gold", "暗金殿堂"),
        UiThemePreset.MidnightCyan => L.T("Midnight Cyan", "极光深蓝"),
        UiThemePreset.VelvetSakura => L.T("Velvet Sakura", "暮樱丝绒"),
        UiThemePreset.NebulaViolet => L.T("Nebula Violet", "星云紫境"),
        UiThemePreset.StudioMono => L.T("Studio Mono", "极简银灰"),
        UiThemePreset.FollowDalamud => L.T("Follow Dalamud", "跟随 Dalamud"),
        _ => p.ToString(),
    };

    public static string GetBarStyleName(ControlBarStyle style) => style switch
    {
        ControlBarStyle.SleekPill => L.T("Sleek Pill", "灵动胶囊"),
        ControlBarStyle.MiniPlayer => L.T("Vinyl Studio", "黑胶唱片台"),
        ControlBarStyle.UltraCompact => L.T("Frameless HUD", "无框原生 HUD"),
        ControlBarStyle.AccentGlow => L.T("Aurora Glass", "极光流光玻璃"),
        _ => style.ToString(),
    };

    public static string GetBarStyleDesc(ControlBarStyle style) => style switch
    {
        ControlBarStyle.SleekPill => L.T("Single-row glass pill with cover art, marquee & 360° orbital progress ring", "单行大圆角玻璃胶囊 · 专辑封面 + 跑马灯 + 环绕胶囊 360° 进度环"),
        ControlBarStyle.MiniPlayer => L.T("2-row studio widget with spinning vinyl cover & live lyrics", "双行黑胶小组件 · 真实封面旋转唱片 + 实时歌词进度"),
        ControlBarStyle.UltraCompact => L.T("Borderless floating HUD when idle; glass deck fades in on hover", "静置去底框融入画面 · 悬停浮现磨砂控制与微光进度"),
        ControlBarStyle.AccentGlow => L.T("Cover-tinted aurora gradient with 360° orbital progress ring", "封面主色双层呼吸极光底光 · 环绕玻璃 360° 进度光环"),
        _ => string.Empty,
    };

    /// <summary>
    /// Pushes rounded studio geometry and palette colors for the MainWindow.
    /// Must be disposed via <c>using</c> or popped symmetrically in PostDraw.
    /// </summary>
    public StyleToken PushMainWindowStyle()
    {
        var s = ImGuiHelpers.GlobalScale;
        var vars = 0;
        var cols = 0;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 12f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 9f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 7f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 9f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 6f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 8f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14f * s, 12f * s)); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9f * s, 5f * s)); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f * s, 7f * s)); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 8f * s); vars++;

        if (!palette.FollowDalamud)
        {
            ImGui.PushStyleColor(ImGuiCol.WindowBg, palette.WindowBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.TitleBg, palette.TitleBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.TitleBgActive, palette.TitleBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.TitleBgCollapsed, palette.TitleBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero); cols++;
            ImGui.PushStyleColor(ImGuiCol.PopupBg, palette.CardBg with { W = 0.98f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.Border, palette.CardBorder); cols++;
            ImGui.PushStyleColor(ImGuiCol.Separator, palette.CardBorder); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBg, palette.ControlBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, palette.ControlHover); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, palette.ControlActive); cols++;
            ImGui.PushStyleColor(ImGuiCol.Button, palette.ControlBg); cols++;
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, palette.ControlHover); cols++;
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, palette.ControlActive); cols++;
            ImGui.PushStyleColor(ImGuiCol.Header, palette.Accent with { W = 0.22f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, palette.Accent with { W = 0.30f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.HeaderActive, palette.Accent with { W = 0.40f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.Text, palette.TextPrimary); cols++;
            ImGui.PushStyleColor(ImGuiCol.TextDisabled, palette.TextMuted); cols++;
            ImGui.PushStyleColor(ImGuiCol.CheckMark, palette.Accent); cols++;
            ImGui.PushStyleColor(ImGuiCol.SliderGrab, palette.Accent); cols++;
            ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, palette.AccentBright); cols++;
            ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, new Vector4(0f, 0f, 0f, 0f)); cols++;
            ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, new Vector4(1f, 1f, 1f, 0.14f)); cols++;
            ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabHovered, new Vector4(1f, 1f, 1f, 0.24f)); cols++;
            ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabActive, palette.Accent with { W = 0.65f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.ResizeGrip, new Vector4(1f, 1f, 1f, 0.08f)); cols++;
            ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, palette.Accent with { W = 0.45f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, palette.Accent with { W = 0.75f }); cols++;
        }

        return new StyleToken(vars, cols);
    }

    public StyleToken PushControlBarStyle(ControlBarStyle barStyle, float opacity)
    {
        var s = ImGuiHelpers.GlobalScale;
        var vars = 0;
        var cols = 0;

        var winRound = barStyle switch
        {
            ControlBarStyle.SleekPill => 22f * s,
            ControlBarStyle.MiniPlayer => 16f * s,
            ControlBarStyle.UltraCompact => 11f * s,
            ControlBarStyle.AccentGlow => 15f * s,
            _ => 16f * s,
        };

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * opacity); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, winRound); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 10f * s); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(7f * s, 4f * s)); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f * s, 5f * s)); vars++;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f); vars++;

        // Transparent ImGui window backdrop — ControlBar paints its own glass / frameless HUD vessel
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero); cols++;
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero); cols++;

        if (!palette.FollowDalamud)
        {
            ImGui.PushStyleColor(ImGuiCol.PopupBg, palette.CardBg with { W = 0.98f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBg, palette.ControlBg with { W = 0.88f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, palette.ControlHover); cols++;
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, palette.ControlActive); cols++;
            ImGui.PushStyleColor(ImGuiCol.Button, palette.ControlBg with { W = 0.82f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, palette.ControlHover); cols++;
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, palette.ControlActive); cols++;
            ImGui.PushStyleColor(ImGuiCol.Header, palette.Accent with { W = 0.22f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, palette.Accent with { W = 0.30f }); cols++;
            ImGui.PushStyleColor(ImGuiCol.Text, palette.TextPrimary); cols++;
            ImGui.PushStyleColor(ImGuiCol.TextDisabled, palette.TextMuted); cols++;
        }

        return new StyleToken(vars, cols);
    }

    public static Vector4 ContrastText(Vector4 bg)
    {
        var luma = (0.299f * bg.X) + (0.587f * bg.Y) + (0.114f * bg.Z);
        return luma > 0.58f
                   ? new Vector4(0.08f, 0.09f, 0.11f, 1f)
                   : new Vector4(0.97f, 0.98f, 0.99f, 1f);
    }

    private static Vector4 DeriveDalamudCardBg(float delta)
    {
        var win = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
        return new Vector4(
            Math.Clamp(win.X + delta, 0f, 1f),
            Math.Clamp(win.Y + delta, 0f, 1f),
            Math.Clamp(win.Z + delta, 0f, 1f),
            Math.Clamp(win.W, 0.85f, 0.98f));
    }

    private static Vector4 Hex(uint rgb, float alpha) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

    /// <summary>Completes once every font handle has finished building.</summary>
    public Task WaitFontsReadyAsync(CancellationToken ct) =>
        Task.WhenAll(TitleFont.WaitAsync(ct), HeaderFont.WaitAsync(ct), MediumFont.WaitAsync(ct),
                     IconTextFont.WaitAsync(ct), LyricFont.WaitAsync(ct));

    public void Dispose()
    {
        Covers.Dispose();
        TitleFont.Dispose();
        HeaderFont.Dispose();
        MediumFont.Dispose();
        IconTextFont.Dispose();
        LyricFont.Dispose();
    }

    internal readonly struct StyleToken(int varCount, int colorCount) : IDisposable
    {
        public void Pop()
        {
            if (colorCount > 0) ImGui.PopStyleColor(colorCount);
            if (varCount > 0) ImGui.PopStyleVar(varCount);
        }

        public void Dispose() => Pop();
    }
}
