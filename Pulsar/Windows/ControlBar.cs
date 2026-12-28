using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Pulsar.Windows;

internal readonly record struct ControlBarModel(
    string Title,
    string? Subtitle,
    string? StatusTag,
    float Progress,
    bool IsPlaying,
    bool IsActive,
    float PeakLevel,
    Vector4 StateColor,
    CoverArtSnapshot Cover,
    bool Seekable = false,
    Action<float>? OnSeek = null,
    float LyricProgress = -1f);

/// <summary>
/// Next-generation frameless floating music widget base for <see cref="BroadcastBar"/> and <see cref="ListeningBar"/>.
/// Renders 4 distinct studio archetypes (Sleek Pill, Vinyl Studio, Frameless HUD, Aurora Glass) with
/// cover-art ambient lighting, spinning vinyl cover, marquee text, and hover-reveal ghost controls.
/// </summary>
internal abstract class ControlBar : Window
{
    private const float MinWidth = 280f;
    internal const float MinOpacity = 0.2f;

    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar |
                                               ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoCollapse |
                                               ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoResize;

    protected readonly Plugin Plugin;
    protected readonly UiTheme Theme;
    private readonly MainTab tab;
    private float resizeStartWidth;
    private bool hovered;
    private float smoothedOpacity = 1f;
    private float hoverT;
    private float smoothedPeak;
    private UiTheme.StyleToken? activeStyle;

    // Cached relative orbital progress polyline to avoid recomputing 48+ trig calls when progress/size are steady.
    private readonly Vector2[] orbitalRelPts = new Vector2[80];
    private int orbitalPtCount;
    private Vector2 orbitalTipRel;
    private Vector2 orbitalCachedSize;
    private float orbitalCachedRounding;
    private float orbitalCachedFrac = -1f;
    private float orbitalCachedScale;

    private readonly string ambientId;
    private readonly string vizId;
    private readonly string titleId;
    private readonly string vinylId;
    private readonly string vinylVizId;
    private readonly string vinylTitleId;
    private readonly string vinylSubId;
    private readonly string hudVizId;
    private readonly string hudTitleId;
    private readonly string openBtnId;
    private readonly string seekRailId;
    private readonly string resizeBtnId;

    protected ControlBar(string name, Plugin plugin, UiTheme theme, MainTab tab) : base(name, BaseFlags)
    {
        Plugin = plugin;
        Theme = theme;
        this.tab = tab;
        ambientId = $"bar_ambient_{WindowName}";
        vizId = $"bar_viz_{WindowName}";
        titleId = $"bar_title_{WindowName}";
        vinylId = $"bar_vinyl_{WindowName}";
        vinylVizId = $"vinyl_viz_{WindowName}";
        vinylTitleId = $"vinyl_title_{WindowName}";
        vinylSubId = $"vinyl_sub_{WindowName}";
        hudVizId = $"hud_viz_{WindowName}";
        hudTitleId = $"hud_title_{WindowName}";
        openBtnId = $"##open_{WindowName}";
        seekRailId = $"##seekrail_{WindowName}";
        resizeBtnId = $"##resize_{WindowName}";
        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        Size = new Vector2(440f, 46f);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    private bool Locked => Plugin.Configuration.LockControlBars;

    public sealed override bool DrawConditions()
        => !(Plugin.Configuration.HideControlBarsInGpose && Plugin.ClientState?.IsGPosing == true) && ShouldShow();

    protected abstract bool ShouldShow();

    protected ControlBarStyle BarStyle =>
        Enum.IsDefined(Plugin.Configuration.ControlBarStyle)
            ? Plugin.Configuration.ControlBarStyle
            : ControlBarStyle.SleekPill;

    public override void PreDraw()
    {
        if (Theme.Preset != Plugin.Configuration.UiTheme)
            Theme.SetPreset(Plugin.Configuration.UiTheme);
        FestiveTheme.SyncFrame(Plugin, Theme);

        Flags = Locked ? BaseFlags | ImGuiWindowFlags.NoMove : BaseFlags;

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        var opaque = hovered && Plugin.Configuration.ControlBarOpaqueOnHover;
        var targetOpacity = opaque ? 1f : Math.Clamp(Plugin.Configuration.ControlBarOpacity, MinOpacity, 1f);
        smoothedOpacity += (targetOpacity - smoothedOpacity) * (1f - MathF.Exp(-13f * dt));
        if (MathF.Abs(targetOpacity - smoothedOpacity) < 0.002f) smoothedOpacity = targetOpacity;

        var targetHover = hovered ? 1f : 0f;
        hoverT += (targetHover - hoverT) * (1f - MathF.Exp(-11f * dt));
        if (MathF.Abs(targetHover - hoverT) < 0.002f) hoverT = targetHover;

        var style = BarStyle;
        activeStyle = Theme.PushControlBarStyle(style, smoothedOpacity);

        var scale = ImGuiHelpers.GlobalScale;
        var height = style switch
        {
            ControlBarStyle.MiniPlayer => 68f * scale,    // Vinyl Studio (2-row)
            ControlBarStyle.AccentGlow => 48f * scale,    // Aurora Glass
            ControlBarStyle.UltraCompact => 36f * scale,  // Frameless HUD
            _ => 44f * scale,                             // Sleek Pill
        };

        ImGui.SetNextWindowSizeConstraints(new Vector2(MinWidth * scale, height),
                                           new Vector2(float.MaxValue, height));
    }

    public override void PostDraw()
    {
        activeStyle?.Pop();
        activeStyle = null;
    }

    /// <summary>Wrap popups in this, so they remain opaque.</summary>
    protected static IDisposable Opaque() => ImRaii.PushStyle(ImGuiStyleVar.Alpha, 1f);

    /// <summary>Provides the live state & cover art snapshot for the bar.</summary>
    protected abstract ControlBarModel BuildModel();

    /// <summary>
    /// Draws subclass-specific ghost action controls aligned right-to-left ending at <paramref name="rightX"/>,
    /// centered vertically at <paramref name="centerY"/>. Returns the total width consumed (including spacing).
    /// </summary>
    protected abstract float DrawActionControls(float rightX, float centerY, float btnSize, float hoverAlpha, ControlBarModel model);

    /// <summary>Draws any popups opened by <see cref="DrawActionControls"/>.</summary>
    protected virtual void DrawPopups()
    {
    }

    public sealed override void Draw()
    {
        var model = BuildModel();
        var s = ImGuiHelpers.GlobalScale;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        var style = BarStyle;

        // Smooth audio amplitude for gentle aurora breathing
        var targetPeak = model.IsPlaying ? (model.PeakLevel > 0.001f ? model.PeakLevel : 0.45f) : 0f;
        smoothedPeak += (targetPeak - smoothedPeak) * (1f - MathF.Exp(-8f * dt));

        // Smooth ambient cover-art color transition (harmonized with imperial gold when festive egg is active)
        var baseAmbient = model.Cover.AmbientColor ?? model.StateColor;
        var targetAmbient = FestiveTheme.Blend > 0.01f
                                ? UiWidgets.Lerp(baseAmbient, FestiveTheme.ImperialGold, FestiveTheme.Blend * 0.78f)
                                : baseAmbient;
        var ambient = UiWidgets.SmoothColor(ambientId, targetAmbient, 3.6f);

        var winMin = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var winMax = winMin + winSize;
        var dl = ImGui.GetWindowDrawList();

        // 1. Paint bespoke floating glass vessel
        DrawVessel(dl, winMin, winMax, winSize, style, ambient, model);

        // 2. Layout & render the chosen archetype
        if (style == ControlBarStyle.MiniPlayer)
            DrawVinylStudioLayout(winMin, winSize, ambient, model);
        else if (style == ControlBarStyle.UltraCompact)
            DrawFramelessHudLayout(winMin, winSize, ambient, model);
        else
            DrawSingleRowGlassLayout(winMin, winSize, style, ambient, model);

        // 3. Draw popups, subtle hover resize handle & seasonal ornaments
        DrawPopups();
        if (!Locked) DrawResizeHandle(winMin, winSize, ambient);

        var barVesselAlpha = style == ControlBarStyle.UltraCompact ? (hoverT * 0.90f) : 1f;
        FestiveTheme.DrawControlBarOrnaments(Theme, winMin, winSize, GetVesselRounding(style, winSize, s), style, barVesselAlpha);

        hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows |
                                        ImGuiHoveredFlags.AllowWhenBlockedByActiveItem |
                                        ImGuiHoveredFlags.AllowWhenBlockedByPopup) ||
                  ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId);
    }

    private static float GetVesselRounding(ControlBarStyle style, Vector2 size, float s) => style switch
    {
        ControlBarStyle.SleekPill => MathF.Min(size.Y * 0.5f, 22f * s),
        ControlBarStyle.MiniPlayer => 16f * s,
        ControlBarStyle.UltraCompact => 11f * s,
        ControlBarStyle.AccentGlow => 15f * s,
        _ => 14f * s,
    };

    private void DrawVessel(
        ImDrawListPtr dl, Vector2 min, Vector2 max, Vector2 size, ControlBarStyle style, Vector4 ambient, ControlBarModel model)
    {
        var s = ImGuiHelpers.GlobalScale;
        var rounding = GetVesselRounding(style, size, s);

        // Frameless HUD fades its glass vessel completely away when idle and reveals it smoothly on hover!
        var vesselAlpha = style == ControlBarStyle.UltraCompact ? (hoverT * 0.90f) : 1f;
        if (vesselAlpha <= 0.01f) return;

        var baseBg = Theme.BarBg with { W = (style == ControlBarStyle.AccentGlow ? 0.90f : 0.92f) * vesselAlpha };
        dl.AddRectFilled(min, max, UiWidgets.Col(baseBg), rounding);
        FestiveTheme.DrawControlBarBackdrop(dl, min, max, rounding, vesselAlpha);

        // Ambient cover-color gradient wash following the exact rounded capsule silhouette (zero square corners!)
        if (style == ControlBarStyle.AccentGlow)
        {
            var breath = model.IsPlaying ? (0.40f + (0.18f * smoothedPeak)) : (model.IsActive ? 0.26f : 0.16f);
            var colL = ambient with { W = breath * vesselAlpha };
            var colR = ambient with { W = (breath * 0.26f) * vesselAlpha };
            var colTR = UiWidgets.Lerp(ambient, Vector4.One, 0.22f) with { W = (breath * 0.42f) * vesselAlpha };
            UiWidgets.AddRoundedRectGradient(dl, min, max, colL, colTR, colR, colL, rounding);
        }
        else if (style == ControlBarStyle.MiniPlayer)
        {
            var glowW = MathF.Min(size.X * 0.78f, 290f * s);
            var intensity = model.IsPlaying ? 0.38f : (model.IsActive ? 0.22f : 0.14f);
            var colL = ambient with { W = intensity * vesselAlpha };
            var colR = ambient with { W = 0f };
            UiWidgets.AddRoundedRectGradient(dl, min, new Vector2(min.X + glowW, max.Y),
                                             colL, colR, colR, colL, rounding, ImDrawFlags.RoundCornersLeft);
        }
        else if (style == ControlBarStyle.SleekPill)
        {
            var glowW = MathF.Min(size.X * 0.65f, 240f * s);
            var intensity = model.IsPlaying ? 0.34f : (model.IsActive ? 0.20f : 0.12f);
            var colL = ambient with { W = intensity * vesselAlpha };
            var colR = ambient with { W = 0f };
            UiWidgets.AddRoundedRectGradient(dl, min, new Vector2(min.X + glowW, max.Y),
                                             colL, colR, colR, colL, rounding, ImDrawFlags.RoundCornersLeft);
        }

        // Top specular glass sheen hairline
        dl.PushClipRect(min, new Vector2(max.X, min.Y + (2f * s)), true);
        dl.AddRect(min, max, UiWidgets.Col(new Vector4(1f, 1f, 1f, 0.13f * vesselAlpha)), rounding, ImDrawFlags.None, 1f);
        dl.PopClipRect();

        // Outer rim tinted by cover ambient hue
        var borderCol = style == ControlBarStyle.AccentGlow
                            ? ambient with { W = (0.34f + (0.18f * hoverT)) * vesselAlpha }
                            : ambient with { W = ((model.IsPlaying ? 0.36f : 0.20f) + (0.16f * hoverT)) * vesselAlpha };
        dl.AddRect(min, max, UiWidgets.Col(borderCol), rounding, ImDrawFlags.None, 1f);
    }

    // =========================================================================
    // Archetype 1 & 4: Sleek Pill & Aurora Glass (Single-row unified glass deck)
    // =========================================================================

    private void DrawSingleRowGlassLayout(
        Vector2 winMin, Vector2 winSize, ControlBarStyle style, Vector4 ambient, ControlBarModel model)
    {
        var s = ImGuiHelpers.GlobalScale;
        var isPill = style == ControlBarStyle.SleekPill;
        var padLeft = isPill ? 8f * s : 10f * s;
        var padRight = isPill ? 15f * s : 10f * s;
        var midY = winMin.Y + (winSize.Y * 0.5f);

        // Subtle hover-reveal drag handle dots on far left (only when unlocked & hovered)
        var leftX = winMin.X + padLeft;
        if (!Locked && hoverT > 0.04f)
        {
            DrawSubtleDragDots(new Vector2(leftX + (1f * s), midY), hoverT);
            leftX += 8f * s * hoverT;
        }

        // Album cover / logo anchor on the left (concentric circle inside SleekPill; rounded square inside Aurora Glass)
        var coverSz = style == ControlBarStyle.AccentGlow ? 32f * s : 28f * s;
        var coverPos = new Vector2(leftX, midY - (coverSz * 0.5f));
        var coverRound = isPill ? coverSz * 0.5f : 7f * s;
        UiWidgets.DrawAlbumCover(Theme, model.Cover.Texture, coverPos, coverSz, coverRound, model.IsPlaying, ambient);
        DrawCoverHitbox(coverPos, coverSz);

        var textStartX = coverPos.X + coverSz + (10f * s);

        // Right-side elements: live equalizer bars + hover-reveal ghost buttons
        var rightEdge = winMin.X + winSize.X - padRight;
        var vizW = 18f * s;
        var vizH = 14f * s;
        var vizPos = new Vector2(rightEdge - vizW, midY - (vizH * 0.5f));
        ImGui.SetCursorScreenPos(vizPos);
        UiWidgets.AudioVisualizer(Theme, vizId, model.PeakLevel, model.IsPlaying,
                                  new Vector2(vizW, vizH), ambient, barCount: 4);

        var actionsRightX = vizPos.X - (8f * s);
        var btnSize = 24f * s;
        var usedActionsW = DrawActionControls(actionsRightX, midY, btnSize, hoverT, model);
        var textEndX = actionsRightX - usedActionsW - (6f * s);

        // Optional subtle status/time tag on the right side of the text lane
        if (!string.IsNullOrEmpty(model.StatusTag) && (textEndX - textStartX) > 130f * s)
        {
            var tagW = ImGui.CalcTextSize(model.StatusTag).X;
            var tagPos = new Vector2(textEndX - tagW, midY - (ImGui.GetTextLineHeight() * 0.5f));
            ImGui.GetWindowDrawList().AddText(tagPos, UiWidgets.Col(Theme.TextSecondary), model.StatusTag);
            textEndX = tagPos.X - (10f * s);
        }

        // Smooth marquee song title in the center
        var titleMaxW = MathF.Max(20f * s, textEndX - textStartX);
        var lineH = ImGui.GetTextLineHeight();
        UiWidgets.DrawMarqueeText(titleId, model.Title,
                                  new Vector2(textStartX, midY - (lineH * 0.5f)),
                                  titleMaxW, model.IsActive ? Theme.TextPrimary : Theme.TextSecondary);

        // Both SleekPill and Aurora Glass use the 360° clockwise orbital progress ring starting at 12 o'clock.
        DrawOrbitalPillProgress(winMin, winSize, GetVesselRounding(style, winSize, s), ambient, model);
    }

    // =========================================================================
    // Archetype 2: Vinyl Studio (Flagship 2-row widget with spinning vinyl cover)
    // =========================================================================

    private void DrawVinylStudioLayout(Vector2 winMin, Vector2 winSize, Vector4 ambient, ControlBarModel model)
    {
        var s = ImGuiHelpers.GlobalScale;
        var padX = 12f * s;
        var midY = winMin.Y + (winSize.Y * 0.5f);

        var leftX = winMin.X + padX;
        if (!Locked && hoverT > 0.04f)
        {
            DrawSubtleDragDots(new Vector2(leftX - (3f * s), midY), hoverT);
            leftX += 7f * s * hoverT;
        }

        // Left: 46px Spinning Vinyl Disc with real rotating circular album cover!
        var vinylR = 23f * s;
        var vinylCenter = new Vector2(leftX + vinylR, midY);
        UiWidgets.DrawSpinningVinyl(Theme, vinylId, model.Cover.Texture, vinylCenter, vinylR, model.IsPlaying, ambient);
        DrawCoverHitbox(vinylCenter - new Vector2(vinylR, vinylR), vinylR * 2f);

        var contentX = vinylCenter.X + vinylR + (12f * s);
        var rightEdge = winMin.X + winSize.X - padX;

        // Top row (Y ~ top + 10px): HeaderFont Marquee Title + Right-aligned Ghost Controls + Visualizer
        var row1Y = winMin.Y + (11f * s);
        var row1MidY = row1Y + (ImGui.GetTextLineHeight() * 0.5f);

        var vizW = 18f * s;
        var vizH = 13f * s;
        var vizPos = new Vector2(rightEdge - vizW, row1MidY - (vizH * 0.5f));
        ImGui.SetCursorScreenPos(vizPos);
        UiWidgets.AudioVisualizer(Theme, vinylVizId, model.PeakLevel, model.IsPlaying,
                                  new Vector2(vizW, vizH), ambient, barCount: 4);

        var actionsRightX = vizPos.X - (7f * s);
        var btnSize = 23f * s;
        var usedActionsW = DrawActionControls(actionsRightX, row1MidY, btnSize, hoverT, model);
        var titleMaxW = MathF.Max(30f * s, actionsRightX - usedActionsW - contentX - (6f * s));

        using (Theme.HeaderFont.Push())
        {
            UiWidgets.DrawMarqueeText(vinylTitleId, model.Title,
                                      new Vector2(contentX, row1Y - (1f * s)),
                                      titleMaxW, model.IsActive ? Theme.TextPrimary : Theme.TextSecondary);
        }

        // Row 2: Live Lyric / Subtitle (marquee) + right-aligned Time / Status
        var row2Y = winMin.Y + (34f * s);
        var subMaxW = MathF.Max(30f * s, rightEdge - contentX);
        if (!string.IsNullOrEmpty(model.StatusTag))
        {
            var tagW = ImGui.CalcTextSize(model.StatusTag).X;
            ImGui.GetWindowDrawList().AddText(
                new Vector2(rightEdge - tagW, row2Y),
                UiWidgets.Col(Theme.TextMuted),
                model.StatusTag);
            subMaxW = MathF.Max(20f * s, rightEdge - tagW - contentX - (10f * s));
        }

        var subText = !string.IsNullOrEmpty(model.Subtitle) ? model.Subtitle : "";
        if (model.LyricProgress >= 0f && !string.IsNullOrEmpty(subText))
        {
            var sungCol = UiWidgets.Lerp(Theme.TextPrimary, ambient, 0.42f);
            UiWidgets.DrawKaraokeLyricText(vinylSubId, subText,
                                           new Vector2(contentX, row2Y),
                                           subMaxW, model.LyricProgress, sungCol, Theme.TextMuted);
        }
        else
        {
            UiWidgets.DrawMarqueeText(vinylSubId, subText,
                                      new Vector2(contentX, row2Y),
                                      subMaxW, Theme.TextSecondary);
        }

        // Row 3 (bottom): Sleek glowing progress track (seekable if supported)
        var barY = winMin.Y + winSize.Y - (10.5f * s);
        var barW = MathF.Max(30f * s, rightEdge - contentX);
        DrawInteractiveMiniProgress(new Vector2(contentX, barY), barW, 3.5f * s, ambient, model);
    }

    // =========================================================================
    // Archetype 3: Frameless HUD (Zero box idle, frosted glass smoothly reveals on hover)
    // =========================================================================

    private void DrawFramelessHudLayout(Vector2 winMin, Vector2 winSize, Vector4 ambient, ControlBarModel model)
    {
        var s = ImGuiHelpers.GlobalScale;
        var padX = 10f * s;
        var midY = winMin.Y + (winSize.Y * 0.5f) - (1f * s);
        var leftX = winMin.X + padX;

        if (!Locked && hoverT > 0.04f)
        {
            DrawSubtleDragDots(new Vector2(leftX - (3f * s), midY), hoverT);
            leftX += 7f * s * hoverT;
        }

        // Left: Minimal glowing 4-bar equalizer (clickable to open MainWindow, right-click to lock!)
        var vizW = 18f * s;
        var vizH = 14f * s;
        var vizPos = new Vector2(leftX, midY - (vizH * 0.5f));
        ImGui.SetCursorScreenPos(vizPos);
        UiWidgets.AudioVisualizer(Theme, hudVizId, model.PeakLevel, model.IsPlaying,
                                  new Vector2(vizW, vizH), ambient, barCount: 4);
        DrawCoverHitbox(vizPos - new Vector2(3f * s, 3f * s), vizW + (6f * s));

        var textStartX = vizPos.X + vizW + (9f * s);
        var rightEdge = winMin.X + winSize.X - padX;

        // Hover-reveal controls on right (invisible when idle so HUD stays razor clean)
        var usedActionsW = DrawActionControls(rightEdge, midY, 22f * s, hoverT, model);
        var textEndX = rightEdge - usedActionsW - (usedActionsW > 1f ? 6f * s : 0f);

        // Compact shadowed status/time on right when idle or wide enough
        if (!string.IsNullOrEmpty(model.StatusTag) && (textEndX - textStartX) > 120f * s)
        {
            var tagW = ImGui.CalcTextSize(model.StatusTag).X;
            var tagPos = new Vector2(textEndX - tagW, midY - (ImGui.GetTextLineHeight() * 0.5f));
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(tagPos + new Vector2(1f, 1.2f), UiWidgets.Col(new Vector4(0f, 0f, 0f, 0.72f)), model.StatusTag);
            dl.AddText(tagPos, UiWidgets.Col(Theme.TextSecondary), model.StatusTag);
            textEndX = tagPos.X - (9f * s);
        }

        // Crisp drop-shadowed marquee title
        var lineH = ImGui.GetTextLineHeight();
        UiWidgets.DrawMarqueeText(hudTitleId, model.Title,
                                  new Vector2(textStartX, midY - (lineH * 0.5f)),
                                  MathF.Max(20f * s, textEndX - textStartX),
                                  model.IsActive ? Theme.TextPrimary : Theme.TextSecondary,
                                  dropShadow: true);

        // Whisper-thin bottom glowing progress hairline
        var lineW = MathF.Max(20f * s, winSize.X - (padX * 2f));
        DrawInteractiveMiniProgress(new Vector2(winMin.X + padX, winMin.Y + winSize.Y - (4.5f * s)),
                                    lineW, 2f * s, ambient, model, subtleTrack: true);
    }

    // =========================================================================
    // Shared Hitboxes & Progress Rails
    // =========================================================================

    private void DrawCoverHitbox(Vector2 pos, float size)
    {
        var prev = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(pos);
        if (ImGui.InvisibleButton(openBtnId, new Vector2(size, size)))
            Plugin.ToggleMainUi(tab);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip(L.T(
                $"Click to open Pulsar(EXTRA)\nRight-click to {(Locked ? "unlock" : "lock")} this bar",
                $"点击打开/关闭 Pulsar(EXTRA)\n右键点击{(Locked ? "解锁" : "锁定")}悬浮条"));
        }
        ToggleLockOnRightClick();
        ImGui.SetCursorScreenPos(prev);
    }

    /// <summary>
    /// Draws a true arc-length parameterized 360° clockwise orbital progress ring around the entire
    /// SleekPill capsule perimeter, starting from exact top-center (12 o'clock) and completing one full lap at 100%.
    /// </summary>
    private void DrawOrbitalPillProgress(
        Vector2 winMin, Vector2 winSize, float rounding, Vector4 ambient, ControlBarModel model)
    {
        var s = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        var frac = Math.Clamp(model.Progress, 0f, 1f);
        var inset = 1.4f * s;
        var thick = 2.2f * s;

        var x0 = winMin.X + inset;
        var y0 = winMin.Y + inset;
        var x1 = winMin.X + winSize.X - inset;
        var y1 = winMin.Y + winSize.Y - inset;
        var w = MathF.Max(2f, x1 - x0);
        var h = MathF.Max(2f, y1 - y0);
        var r = MathF.Min(MathF.Max(1f, rounding - inset), MathF.Min(w, h) * 0.5f);

        // Subtle base orbital bezel track
        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1),
                   UiWidgets.Col(new Vector4(1f, 1f, 1f, 0.09f)), r, ImDrawFlags.RoundCornersAll, thick);

        if (frac <= 0.001f) return;

        var fullLap = frac >= 0.999f;

        // Rebuild relative orbital polyline ONLY when size, rounding, scale, or progress meaningfully changes.
        if (MathF.Abs(orbitalCachedFrac - frac) > 0.0004f ||
            MathF.Abs(orbitalCachedSize.X - winSize.X) > 0.25f ||
            MathF.Abs(orbitalCachedSize.Y - winSize.Y) > 0.25f ||
            MathF.Abs(orbitalCachedRounding - rounding) > 0.1f ||
            MathF.Abs(orbitalCachedScale - s) > 0.01f)
        {
            orbitalCachedFrac = frac;
            orbitalCachedSize = winSize;
            orbitalCachedRounding = rounding;
            orbitalCachedScale = s;

            var rx0 = inset;
            var ry0 = inset;
            var rx1 = winSize.X - inset;
            var ry1 = winSize.Y - inset;
            var rMidX = (rx0 + rx1) * 0.5f;
            var arcLen = r * (MathF.PI * 0.5f);
            var seg1 = MathF.Max(0f, (rx1 - r) - rMidX);       // top-right straight
            var seg2 = arcLen;                                  // TR arc (-pi/2 -> 0)
            var seg3 = MathF.Max(0f, (ry1 - r) - (ry0 + r));   // right vertical
            var seg4 = arcLen;                                  // BR arc (0 -> pi/2)
            var seg5 = MathF.Max(0f, (rx1 - r) - (rx0 + r));   // bottom straight
            var seg6 = arcLen;                                  // BL arc (pi/2 -> pi)
            var seg7 = seg3;                                    // left vertical
            var seg8 = arcLen;                                  // TL arc (pi -> 3pi/2)
            var seg9 = MathF.Max(0f, rMidX - (rx0 + r));       // top-left straight
            var perimeter = seg1 + seg2 + seg3 + seg4 + seg5 + seg6 + seg7 + seg8 + seg9;
            if (perimeter <= 1f)
            {
                orbitalPtCount = 0;
                return;
            }

            var targetLen = perimeter * frac;
            var rcTR = new Vector2(rx1 - r, ry0 + r);
            var rcBR = new Vector2(rx1 - r, ry1 - r);
            var rcBL = new Vector2(rx0 + r, ry1 - r);
            var rcTL = new Vector2(rx0 + r, ry0 + r);

            var count = 0;
            var start = new Vector2(rMidX, ry0);
            orbitalRelPts[count++] = start;
            var tipRel = start;
            var rem = targetLen;

            static bool StepLine(Vector2 a, Vector2 b, float len, Vector2[] buf, ref int n, ref Vector2 tip, ref float rLeft)
            {
                if (len <= 0.001f) return true;
                if (rLeft >= len)
                {
                    if (n < buf.Length) buf[n++] = b;
                    tip = b;
                    rLeft -= len;
                    return true;
                }
                var u = Math.Clamp(rLeft / len, 0f, 1f);
                tip = Vector2.Lerp(a, b, u);
                if (n < buf.Length) buf[n++] = tip;
                rLeft = 0f;
                return false;
            }

            static bool StepArc(Vector2 center, float aStart, float aEnd, float len, float rad, Vector2[] buf, ref int n, ref Vector2 tip, ref float rLeft)
            {
                if (len <= 0.001f) return true;
                var complete = rLeft >= len;
                var u = complete ? 1f : Math.Clamp(rLeft / len, 0f, 1f);
                var aStop = complete ? aEnd : aStart + ((aEnd - aStart) * u);
                var segs = complete ? 10 : Math.Max(2, (int)MathF.Ceiling(10f * u));
                var step = (aStop - aStart) / segs;
                for (var k = 1; k <= segs && n < buf.Length; k++)
                {
                    var (sin, cos) = MathF.SinCos(aStart + (step * k));
                    var p = center + (new Vector2(cos, sin) * rad);
                    buf[n++] = p;
                    tip = p;
                }
                rLeft = complete ? rLeft - len : 0f;
                return complete;
            }

            if (StepLine(new Vector2(rMidX, ry0), new Vector2(rx1 - r, ry0), seg1, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepArc(rcTR, -MathF.PI * 0.5f, 0f, seg2, r, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepLine(new Vector2(rx1, ry0 + r), new Vector2(rx1, ry1 - r), seg3, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepArc(rcBR, 0f, MathF.PI * 0.5f, seg4, r, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepLine(new Vector2(rx1 - r, ry1), new Vector2(rx0 + r, ry1), seg5, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepArc(rcBL, MathF.PI * 0.5f, MathF.PI, seg6, r, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepLine(new Vector2(rx0, ry1 - r), new Vector2(rx0, ry0 + r), seg7, orbitalRelPts, ref count, ref tipRel, ref rem) &&
                StepArc(rcTL, MathF.PI, MathF.PI * 1.5f, seg8, r, orbitalRelPts, ref count, ref tipRel, ref rem))
            {
                StepLine(new Vector2(rx0 + r, ry0), new Vector2(rMidX, ry0), seg9, orbitalRelPts, ref count, ref tipRel, ref rem);
            }

            orbitalPtCount = count;
            orbitalTipRel = tipRel;
        }

        var ptCount = orbitalPtCount;
        if (ptCount < 2) return;

        Span<Vector2> pts = stackalloc Vector2[ptCount];
        for (var i = 0; i < ptCount; i++)
            pts[i] = winMin + orbitalRelPts[i];
        var tipPos = winMin + orbitalTipRel;

        var strokeFlags = fullLap ? ImDrawFlags.Closed : ImDrawFlags.None;
        if (model.IsPlaying)
            dl.AddPolyline(ref pts[0], ptCount, UiWidgets.Col(ambient with { W = 0.26f }), strokeFlags, thick + (2.4f * s));

        var beamCol = model.IsPlaying
                          ? UiWidgets.Lerp(ambient, Vector4.One, 0.22f) with { W = 0.98f }
                          : ambient with { W = 0.58f };
        dl.AddPolyline(ref pts[0], ptCount, UiWidgets.Col(beamCol), strokeFlags, thick);

        // Subtle luminous leading spark gliding along the rim while playing
        if (model.IsPlaying && !fullLap)
        {
            dl.AddCircleFilled(tipPos, 4.4f * s, UiWidgets.Col(ambient with { W = 0.30f }), 14);
            dl.AddCircleFilled(tipPos, 2.0f * s, UiWidgets.Col(UiWidgets.Lerp(ambient, Vector4.One, 0.55f)), 12);
        }
    }

    private void DrawInteractiveMiniProgress(
        Vector2 pos, float width, float height, Vector4 ambient, ControlBarModel model, bool subtleTrack = false)
    {
        var s = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        var frac = Math.Clamp(model.Progress, 0f, 1f);
        var round = height * 0.5f;

        if (model.Seekable && model.OnSeek is not null)
        {
            var prev = ImGui.GetCursorScreenPos();
            var hitPad = 4f * s;
            ImGui.SetCursorScreenPos(new Vector2(pos.X, pos.Y - hitPad));
            ImGui.InvisibleButton(seekRailId, new Vector2(width, height + (hitPad * 2f)));
            if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsItemActive())
            {
                frac = Math.Clamp((ImGui.GetMousePos().X - pos.X) / MathF.Max(1f, width), 0f, 1f);
                model.OnSeek(frac);
            }
            ImGui.SetCursorScreenPos(prev);
        }

        var trackCol = subtleTrack
                           ? new Vector4(1f, 1f, 1f, 0.08f)
                           : Theme.ControlBg with { W = 0.85f };
        dl.AddRectFilled(pos, pos + new Vector2(width, height), UiWidgets.Col(trackCol), round);

        if (frac > 0.002f)
        {
            var fillW = MathF.Max(height, width * frac);
            var fillEnd = new Vector2(pos.X + MathF.Min(width, fillW), pos.Y + height);
            var colL = ambient with { W = model.IsPlaying ? 0.80f : 0.45f };
            var colR = UiWidgets.Lerp(ambient, Vector4.One, 0.25f) with { W = model.IsPlaying ? 1f : 0.55f };
            dl.PushClipRect(pos, fillEnd, true);
            UiWidgets.AddRoundedRectGradient(dl, pos, pos + new Vector2(width, height), colL, colR, colR, colL, round);
            dl.PopClipRect();

            if (model.IsPlaying)
            {
                var dotC = new Vector2(fillEnd.X - (height * 0.5f), pos.Y + (height * 0.5f));
                dl.AddCircleFilled(dotC, height * 1.15f, UiWidgets.Col(ambient with { W = 0.35f }), 12);
            }
        }
    }

    private void DrawSubtleDragDots(Vector2 leftCenter, float alpha)
    {
        var s = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        var col = UiWidgets.Col(Theme.TextMuted with { W = 0.55f * alpha });
        for (var i = -1; i <= 1; i++)
        {
            dl.AddCircleFilled(new Vector2(leftCenter.X, leftCenter.Y + (i * 4.2f * s)), 1.2f * s, col, 8);
        }
    }

    private void DrawResizeHandle(Vector2 winMin, Vector2 winSize, Vector4 ambient)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = 7f * scale;
        var min = new Vector2(winMin.X + winSize.X - width, winMin.Y);

        ImGui.PushClipRect(winMin, winMin + winSize, false);
        ImGui.SetCursorScreenPos(min);
        ImGui.InvisibleButton(resizeBtnId, new Vector2(width, winSize.Y));
        if (ImGui.IsItemActivated()) resizeStartWidth = winSize.X;
        var active = ImGui.IsItemActive();
        var hot = active || ImGui.IsItemHovered();
        if (active)
        {
            var target = resizeStartWidth + ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f).X;
            ImGui.SetWindowSize(new Vector2(MathF.Max(MinWidth * scale, target), winSize.Y));
        }

        if (hot)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
            var x = winMin.X + winSize.X - (3f * scale);
            var inset = winSize.Y * 0.28f;
            ImGui.GetWindowDrawList().AddLine(new Vector2(x, winMin.Y + inset), new Vector2(x, winMin.Y + winSize.Y - inset),
                                              UiWidgets.Col(ambient), 2f * scale);
        }

        ImGui.PopClipRect();
    }

    private void ToggleLockOnRightClick()
    {
        if (!ImGui.IsItemClicked(ImGuiMouseButton.Right)) return;
        Plugin.Configuration.LockControlBars = !Locked;
        Plugin.Configuration.Save();
    }
}
