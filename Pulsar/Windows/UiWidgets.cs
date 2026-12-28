using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Pulsar.Windows;

/// <summary>
/// Custom high-craft ImGui controls & micro-animations for Pulsar(EXTRA):
/// elevated cards, smooth animated toggle switches, slim sliders, segmented pill bars,
/// status badges, equalizer visualizer, and visual theme/bar-style selectors.
/// </summary>
internal static class UiWidgets
{
    private sealed class KaraokeLineCache
    {
        public string Text = string.Empty;
        public float FontSize;
        public float TotalW;
        public float LineH;
        public float[] PrefixW = [];
        public float ScrollX;
    }

    private sealed class MarqueeCache
    {
        public string Text = string.Empty;
        public float FontSize;
        public float TextW;
        public float LineH;
        public double StartTime;
    }

    private static readonly UiThemePreset[] AllThemes = Enum.GetValues<UiThemePreset>();
    private static readonly ControlBarStyle[] AllBarStyles = Enum.GetValues<ControlBarStyle>();
    private static readonly Dictionary<FontAwesomeIcon, string> IconStrings = new(32);
    private static readonly Dictionary<uint, float> AnimState = new(128);
    private static readonly Dictionary<uint, Vector4> ColorAnimState = new(32);
    private static readonly Dictionary<uint, float[]> VizState = new(32);
    private static readonly Dictionary<uint, MarqueeCache> MarqueeState = new(32);
    private static readonly Dictionary<uint, KaraokeLineCache> LyricScrollState = new(16);
    private static readonly Dictionary<uint, (float Angle, float Speed)> VinylState = new(16);
    private static float currentPadRight;

    internal static string IconStr(FontAwesomeIcon icon)
    {
        if (!IconStrings.TryGetValue(icon, out var s))
        {
            s = icon.ToIconString();
            IconStrings[icon] = s;
        }
        return s;
    }

    internal static Vector4 SmoothColor(string id, Vector4 target, float speed = 4.5f) =>
        SmoothColorKey(ImGui.GetID(id), target, speed);

    private static Vector4 SmoothColorKey(uint key, Vector4 target, float speed)
    {
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        if (!ColorAnimState.TryGetValue(key, out var cur))
        {
            if (ColorAnimState.Count > 128) ColorAnimState.Clear();
            ColorAnimState[key] = target;
            return target;
        }

        var t = 1f - MathF.Exp(-speed * dt);
        cur = Lerp(cur, target, t);
        ColorAnimState[key] = cur;
        return cur;
    }

    /// <summary>
    /// Available width from the current cursor to the inner right edge of the active card
    /// (or window content region if not inside a card). Guarantees exact left/right symmetry.
    /// </summary>
    internal static float AvailX() => MathF.Max(1f, ImGui.GetContentRegionAvail().X - currentPadRight);

    internal static float Smooth(string id, float target, float speed = 14f) =>
        SmoothKey(ImGui.GetID(id), target, speed);

    private static float SmoothKey(uint key, float target, float speed = 14f)
    {
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        if (!AnimState.TryGetValue(key, out var cur))
        {
            if (AnimState.Count > 512) AnimState.Clear();
            AnimState[key] = target;
            return target;
        }

        var t = 1f - MathF.Exp(-speed * dt);
        cur += (target - cur) * t;
        if (MathF.Abs(target - cur) < 0.0005f) cur = target;
        AnimState[key] = cur;
        return cur;
    }

    internal static uint PackColorU32(Vector4 c, float alphaMul = 1f)
    {
        var r = (uint)(Math.Clamp(c.X, 0f, 1f) * 255f + 0.5f);
        var g = (uint)(Math.Clamp(c.Y, 0f, 1f) * 255f + 0.5f);
        var b = (uint)(Math.Clamp(c.Z, 0f, 1f) * 255f + 0.5f);
        var a = (uint)(Math.Clamp(c.W * alphaMul, 0f, 1f) * 255f + 0.5f);
        return (a << 24) | (b << 16) | (g << 8) | r;
    }

    internal static uint Col(Vector4 c) => PackColorU32(c, ImGui.GetStyle().Alpha);

    internal static Vector4 Lerp(Vector4 a, Vector4 b, float t) =>
        new(a.X + ((b.X - a.X) * t),
            a.Y + ((b.Y - a.Y) * t),
            a.Z + ((b.Z - a.Z) * t),
            a.W + ((b.W - a.W) * t));

    /// <summary>
    /// Draws a rounded rectangle with smooth per-vertex gradient coloring (zero square-corner bleed!).
    /// Reads style alpha once outside the vertex loop and packs ABGR inline (zero per-vertex P/Invoke).
    /// </summary>
    internal static unsafe void AddRoundedRectGradient(
        ImDrawListPtr dl,
        Vector2 min,
        Vector2 max,
        Vector4 colTL,
        Vector4 colTR,
        Vector4 colBR,
        Vector4 colBL,
        float rounding,
        ImDrawFlags flags = ImDrawFlags.RoundCornersAll)
    {
        var w = max.X - min.X;
        var h = max.Y - min.Y;
        if (w <= 0.5f || h <= 0.5f) return;

        var vtxStart = dl.VtxBuffer.Size;
        dl.AddRectFilled(min, max, 0xFFFFFFFFu, rounding, flags);
        var vtxEnd = dl.VtxBuffer.Size;

        var vtxData = dl.VtxBuffer.Data;
        var invW = 1f / w;
        var invH = 1f / h;
        var styleAlpha = ImGui.GetStyle().Alpha;
        var minX = min.X;
        var minY = min.Y;

        for (var i = vtxStart; i < vtxEnd; i++)
        {
            var p = vtxData[i].Pos;
            var u = Math.Clamp((p.X - minX) * invW, 0f, 1f);
            var v = Math.Clamp((p.Y - minY) * invH, 0f, 1f);
            var top = Lerp(colTL, colTR, u);
            var bot = Lerp(colBL, colBR, u);
            vtxData[i].Col = PackColorU32(Lerp(top, bot, v), styleAlpha);
        }
    }

    // =========================================================================
    // Elevated Card Container (ChannelsSplit background -> auto-height)
    // =========================================================================

    internal readonly struct CardScope : IDisposable
    {
        private readonly UiTheme theme;
        private readonly ImDrawListPtr dl;
        private readonly Vector2 cardOrigin;
        private readonly float cardWidth;
        private readonly float padX;
        private readonly float padY;
        private readonly float rounding;
        private readonly Vector4? heroGlow;
        private readonly Vector4? leftBar;
        private readonly float bottomGap;
        private readonly float prevPadRight;

        public CardScope(
            UiTheme theme,
            float padX,
            float padY,
            float rounding,
            Vector4? heroGlow,
            Vector4? leftBar,
            float bottomGap)
        {
            this.theme = theme;
            this.padX = padX;
            this.padY = padY;
            this.rounding = rounding;
            this.heroGlow = heroGlow;
            this.leftBar = leftBar;
            this.bottomGap = bottomGap;

            var s = ImGuiHelpers.GlobalScale;
            var rightGutter = ImGui.GetScrollMaxY() > 0.5f ? 4f * s : 0f;

            dl = ImGui.GetWindowDrawList();
            cardOrigin = ImGui.GetCursorScreenPos();
            var rawAvail = MathF.Max(1f, ImGui.GetContentRegionAvail().X - currentPadRight);
            cardWidth = MathF.Max(1f, rawAvail - rightGutter);

            prevPadRight = currentPadRight;
            currentPadRight = prevPadRight + rightGutter + padX;

            dl.ChannelsSplit(2);
            dl.ChannelsSetCurrent(1);

            ImGui.SetCursorScreenPos(new Vector2(cardOrigin.X + padX, cardOrigin.Y + padY));
            ImGui.BeginGroup();
            ImGui.PushTextWrapPos(cardOrigin.X + cardWidth - padX);
            // Guarantee inner width so right-aligned elements inside the card know the inner edge.
            ImGui.Dummy(new Vector2(MathF.Max(1f, cardWidth - (padX * 2f)), 0f));
            // Pull cursor back up so the invisible width-forcer adds zero top space.
            ImGui.SetCursorScreenPos(new Vector2(cardOrigin.X + padX, cardOrigin.Y + padY));
        }

        public void Dispose()
        {
            currentPadRight = prevPadRight;
            ImGui.PopTextWrapPos();
            ImGui.EndGroup();

            var contentMax = ImGui.GetItemRectMax();
            var min = cardOrigin;
            var max = new Vector2(cardOrigin.X + cardWidth, MathF.Max(cardOrigin.Y + (padY * 2f), contentMax.Y + padY));
            var s = ImGuiHelpers.GlobalScale;

            dl.ChannelsSetCurrent(0);

            // Base elevated card surface
            dl.AddRectFilled(min, max, Col(theme.CardBg), rounding);

            // Optional rich top gradient wash (for Hero / cover-themed cards — exact rounded top corners)
            if (heroGlow is { } glow && glow.W > 0.001f)
            {
                var gradH = MathF.Min(max.Y - min.Y, 190f * s);
                var zero = glow with { W = 0f };
                AddRoundedRectGradient(dl, min, new Vector2(max.X, min.Y + gradH),
                                       glow, glow with { W = glow.W * 0.72f }, zero, zero, rounding, ImDrawFlags.RoundCornersTop);
            }

            // Subtle top-edge highlight reflection
            dl.PushClipRect(min, new Vector2(max.X, min.Y + (2f * s)), true);
            dl.AddRect(min, max, Col(new Vector4(1f, 1f, 1f, 0.09f)), rounding, ImDrawFlags.None, 1f * s);
            dl.PopClipRect();

            // Hairline card border (strongly reflects Hero / Cover ambient hue when active)
            var borderCol = heroGlow is { W: > 0.05f } g
                                ? Lerp(theme.CardBorder, g with { W = 0.56f }, 0.80f)
                                : theme.CardBorder;
            dl.AddRect(min, max, Col(borderCol), rounding, ImDrawFlags.None, 1f * s);

            // Optional left vertical accent bar
            if (leftBar is { } bar)
            {
                var barInset = 10f * s;
                if ((max.Y - min.Y) > barInset * 2.5f)
                {
                    dl.AddRectFilled(
                        new Vector2(min.X + (3f * s), min.Y + barInset),
                        new Vector2(min.X + (6f * s), max.Y - barInset),
                        Col(bar),
                        2f * s);
                }
            }

            dl.ChannelsMerge();

            // Advance layout cursor cleanly below card
            ImGui.SetCursorScreenPos(new Vector2(cardOrigin.X, max.Y));
            ImGui.Dummy(new Vector2(cardWidth, bottomGap));
        }
    }

    internal static CardScope BeginCard(
        UiTheme theme,
        Vector4? heroGlow = null,
        Vector4? leftBar = null,
        float? padX = null,
        float? padY = null,
        float? bottomGap = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        return new CardScope(
            theme,
            padX ?? (14f * s),
            padY ?? (12f * s),
            10f * s,
            heroGlow,
            leftBar,
            bottomGap ?? (4f * s));
    }

    internal static float CardInnerWidth(float padX = 14f) =>
        MathF.Max(1f, ImGui.GetContentRegionAvail().X - (padX * ImGuiHelpers.GlobalScale));

    // =========================================================================
    // Card Title & Collapsible Header
    // =========================================================================

    internal static void CardTitle(UiTheme theme, FontAwesomeIcon icon, string title, string? rightHint = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        var avail = AvailX();

        using (theme.IconTextFont.Push())
        {
            ImGui.TextColored(theme.Accent, IconStr(icon));
        }

        ImGui.SameLine(0f, 7f * s);
        using (theme.HeaderFont.Push())
        {
            ImGui.TextColored(theme.TextPrimary, title);
        }

        if (!string.IsNullOrEmpty(rightHint))
        {
            var hintW = ImGui.CalcTextSize(rightHint).X;
            ImGui.SameLine();
            var rightX = origin.X + avail - hintW;
            if (rightX > ImGui.GetCursorScreenPos().X + (8f * s))
            {
                ImGui.SetCursorScreenPos(new Vector2(rightX, origin.Y + (1f * s)));
                ImGui.TextColored(theme.TextMuted, rightHint);
            }
        }
    }

    /// <summary>
    /// Clickable full-width collapsible card header with icon, title, right-aligned summary & chevron.
    /// </summary>
    internal static bool CollapsibleHeader(
        UiTheme theme, string id, FontAwesomeIcon icon, string title, ref bool open, string? summary = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var avail = AvailX();
        var rowH = ImGui.GetTextLineHeight() + (8f * s);
        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + avail, min.Y + rowH);

        ImGui.PushID(id);
        var clicked = ImGui.InvisibleButton("##chdr", new Vector2(avail, rowH));
        ImGui.PopID();
        if (clicked)
            open = !open;

        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var hoverT = SmoothKey(ImGui.GetID(id) ^ 0x13579BDFu, hovered ? 1f : 0f, 16f);
        var dl = ImGui.GetWindowDrawList();
        if (hoverT > 0.01f)
        {
            dl.AddRectFilled(
                new Vector2(min.X - (6f * s), min.Y - (2f * s)),
                new Vector2(max.X + (6f * s), max.Y + (2f * s)),
                Col(new Vector4(1f, 1f, 1f, 0.045f * hoverT)),
                7f * s);
        }

        var x = min.X;
        var midY = min.Y + (rowH * 0.5f);

        using (theme.IconTextFont.Push())
        {
            var iconStr = IconStr(icon);
            var iconSz = ImGui.CalcTextSize(iconStr);
            dl.AddText(new Vector2(x, midY - (iconSz.Y * 0.5f)), Col(theme.Accent), iconStr);
            x += iconSz.X + (7f * s);
        }

        float titleW;
        using (theme.HeaderFont.Push())
        {
            var titleSz = ImGui.CalcTextSize(title);
            titleW = titleSz.X;
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(x, midY - (titleSz.Y * 0.5f)),
                       Col(theme.TextPrimary), title);
        }

        var chevron = IconStr(open ? FontAwesomeIcon.ChevronUp : FontAwesomeIcon.ChevronDown);
        float chevW;
        using (theme.IconTextFont.Push())
        {
            var chevSz = ImGui.CalcTextSize(chevron);
            chevW = chevSz.X;
            dl.AddText(new Vector2(max.X - chevW, midY - (chevSz.Y * 0.5f)),
                       Col(hovered ? theme.TextPrimary : theme.TextMuted), chevron);
        }

        if (!string.IsNullOrEmpty(summary))
        {
            var sumMaxW = MathF.Max(1f, max.X - chevW - (12f * s) - (x + titleW + (10f * s)));
            if (sumMaxW > 24f * s)
            {
                var shown = UiUtil.Ellipsize(summary, sumMaxW);
                var sumSz = ImGui.CalcTextSize(shown);
                dl.AddText(new Vector2(max.X - chevW - (10f * s) - sumSz.X, midY - (sumSz.Y * 0.5f)),
                           Col(theme.TextSecondary), shown);
            }
        }

        return open;
    }

    internal static void SubtleDivider(UiTheme theme, float padY = 4f)
    {
        var s = ImGuiHelpers.GlobalScale;
        ImGui.Dummy(new Vector2(0f, padY * s));
        var pos = ImGui.GetCursorScreenPos();
        var avail = AvailX();
        ImGui.GetWindowDrawList().AddLine(pos, new Vector2(pos.X + avail, pos.Y), Col(theme.CardBorder), 1f);
        ImGui.Dummy(new Vector2(0f, padY * s));
    }

    // =========================================================================
    // Smooth Animated Toggle Switch (replaces raw ImGui.Checkbox)
    // =========================================================================

    internal static bool ToggleSwitch(
        UiTheme theme, string id, string label, ref bool value, string? subtitle = null, bool enabled = true)
    {
        var s = ImGuiHelpers.GlobalScale;
        using var disabledScope = ImRaii.Disabled(!enabled);

        var avail = AvailX();
        var swW = 36f * s;
        var swH = 19f * s;
        var lineH = ImGui.GetTextLineHeight();
        var hasSub = !string.IsNullOrEmpty(subtitle);
        var textMaxW = MathF.Max(40f * s, avail - swW - (12f * s));
        var subH = hasSub ? ImGui.CalcTextSize(subtitle, false, textMaxW).Y + (2f * s) : 0f;
        var rowH = MathF.Max(swH + (4f * s), lineH + subH + (4f * s));

        var min = ImGui.GetCursorScreenPos();
        var changed = false;
        ImGui.PushID(id);
        var swClicked = ImGui.InvisibleButton("##sw", new Vector2(avail, rowH));
        ImGui.PopID();
        if (swClicked && enabled)
        {
            value = !value;
            changed = true;
        }

        var hovered = ImGui.IsItemHovered() && enabled;
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var baseKey = ImGui.GetID(id);
        var t = SmoothKey(baseKey ^ 0x2468ACE0u, value ? 1f : 0f, 16f);
        var hov = SmoothKey(baseKey ^ 0x2468ACE1u, hovered ? 1f : 0f, 16f);
        var dl = ImGui.GetWindowDrawList();

        if (hov > 0.01f)
        {
            dl.AddRectFilled(
                new Vector2(min.X - (5f * s), min.Y - (1f * s)),
                new Vector2(min.X + avail + (5f * s), min.Y + rowH + (1f * s)),
                Col(new Vector4(1f, 1f, 1f, 0.035f * hov)),
                6f * s);
        }

        // Left label & optional subtitle
        var textY = hasSub ? min.Y + (2f * s) : min.Y + ((rowH - lineH) * 0.5f);
        var labelShown = UiUtil.Ellipsize(label, textMaxW);
        dl.AddText(new Vector2(min.X, textY), Col(enabled ? theme.TextPrimary : theme.TextMuted), labelShown);
        if (hovered && labelShown != label) ImGui.SetTooltip(label);

        if (hasSub)
        {
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(min.X, textY + lineH + (2f * s)),
                       Col(theme.TextMuted), subtitle!, textMaxW);
        }

        // Right pill track
        var swMin = new Vector2(min.X + avail - swW, min.Y + ((rowH - swH) * 0.5f));
        var swMax = swMin + new Vector2(swW, swH);
        var offBg = Lerp(theme.ControlBg, theme.ControlHover, hov * 0.5f);
        var onBg = Lerp(theme.Accent, theme.AccentBright, hov * 0.4f);
        var trackCol = Lerp(offBg, onBg, t);

        dl.AddRectFilled(swMin, swMax, Col(trackCol), swH * 0.5f);
        dl.AddRect(swMin, swMax, Col(Lerp(theme.CardBorder, theme.AccentBright with { W = 0.55f }, t)),
                   swH * 0.5f, ImDrawFlags.None, 1f);

        // Sliding circular thumb
        var pad = 2.5f * s;
        var radius = (swH * 0.5f) - pad;
        var knobX = swMin.X + pad + radius + ((swW - (pad * 2f) - (radius * 2f)) * t);
        var knobY = swMin.Y + (swH * 0.5f);
        var knobCol = t > 0.5f
                          ? UiTheme.ContrastText(theme.Accent)
                          : new Vector4(0.86f, 0.89f, 0.94f, 0.95f);
        dl.AddCircleFilled(new Vector2(knobX, knobY), radius, Col(knobCol), 20);

        return changed;
    }

    // =========================================================================
    // Sleek Slim Slider (replaces raw ImGui.SliderFloat)
    // =========================================================================

    internal readonly record struct SlimSliderResult(bool Changed, bool Deactivated);

    internal static SlimSliderResult SlimSlider(
        UiTheme theme,
        string id,
        ref float value,
        float minVal,
        float maxVal,
        float width = -1f,
        bool enabled = true,
        Vector4? fillOverride = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var avail = width > 0f ? width : AvailX();
        var rowH = 22f * s;
        var origin = ImGui.GetCursorScreenPos();

        var changed = false;
        var deactivated = false;
        var hovered = false;
        var active = false;

        if (enabled)
        {
            ImGui.PushID(id);
            ImGui.InvisibleButton("##sl", new Vector2(avail, rowH));
            ImGui.PopID();
            hovered = ImGui.IsItemHovered();
            active = ImGui.IsItemActive();
            deactivated = ImGui.IsItemDeactivatedAfterEdit() || ImGui.IsItemDeactivated();

            if (active && maxVal > minVal)
            {
                var norm = Math.Clamp((ImGui.GetMousePos().X - origin.X) / MathF.Max(1f, avail), 0f, 1f);
                var next = minVal + (norm * (maxVal - minVal));
                if (MathF.Abs(next - value) > 0.00001f)
                {
                    value = next;
                    changed = true;
                }
            }

            if (hovered || active) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        else
        {
            ImGui.Dummy(new Vector2(avail, rowH));
        }

        var frac = maxVal > minVal ? Math.Clamp((value - minVal) / (maxVal - minVal), 0f, 1f) : 0f;
        var hotT = SmoothKey(ImGui.GetID(id) ^ 0x369CF258u, (hovered || active) ? 1f : 0f, 18f);

        var trackH = (4f + (1f * hotT)) * s;
        var trackY = origin.Y + ((rowH - trackH) * 0.5f);
        var dl = ImGui.GetWindowDrawList();
        var fillCol = fillOverride ?? theme.Accent;

        // Track background
        dl.AddRectFilled(
            new Vector2(origin.X, trackY),
            new Vector2(origin.X + avail, trackY + trackH),
            Col(theme.ControlBg),
            trackH * 0.5f);

        // Filled portion
        var fillW = avail * frac;
        if (fillW > 1f)
        {
            var colL = Col(fillCol with { W = enabled ? 0.78f : 0.35f });
            var colR = Col((fillOverride ?? theme.AccentBright) with { W = enabled ? 1f : 0.4f });
            dl.PushClipRect(new Vector2(origin.X, trackY), new Vector2(origin.X + fillW, trackY + trackH), true);
            dl.AddRectFilled(
                new Vector2(origin.X, trackY),
                new Vector2(origin.X + avail, trackY + trackH),
                colR,
                trackH * 0.5f);
            dl.PopClipRect();
            _ = colL;
        }

        // Circular thumb with subtle halo on hover/active
        var knobX = origin.X + fillW;
        var knobY = origin.Y + (rowH * 0.5f);
        var knobR = (5.5f + (1.6f * hotT)) * s;

        if (hotT > 0.02f && enabled)
            dl.AddCircleFilled(new Vector2(knobX, knobY), knobR + (3.5f * s * hotT), Col(fillCol with { W = 0.22f * hotT }), 20);

        dl.AddCircleFilled(new Vector2(knobX, knobY), knobR, Col(enabled ? theme.TextPrimary : theme.TextMuted), 20);
        dl.AddCircle(new Vector2(knobX, knobY), knobR, Col(fillCol with { W = enabled ? 0.9f : 0.35f }), 20, 1.5f * s);

        return new SlimSliderResult(changed, deactivated);
    }

    internal static SlimSliderResult LabeledSlimSlider(
        UiTheme theme,
        string id,
        string label,
        string valueText,
        ref float value,
        float minVal,
        float maxVal,
        string? tooltip = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        var avail = AvailX();

        ImGui.TextColored(theme.TextSecondary, label);
        var valW = ImGui.CalcTextSize(valueText).X;
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(origin.X + avail - valW, origin.Y));
        ImGui.TextColored(theme.TextPrimary, valueText);

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (3f * s));
        var res = SlimSlider(theme, id, ref value, minVal, maxVal);
        if (!string.IsNullOrEmpty(tooltip) && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        return res;
    }

    // =========================================================================
    // Segmented Pill Control (Navigation, Sub-tabs, Mode Selectors)
    // =========================================================================

    internal static int SegmentedControl(
        UiTheme theme,
        string id,
        ReadOnlySpan<string> labels,
        int selectedIndex,
        float width = -1f,
        bool useIconFont = false,
        float? height = null,
        Vector4? accentOverride = null)
    {
        if (labels.Length == 0) return -1;

        var s = ImGuiHelpers.GlobalScale;
        var totalW = width > 0f ? width : AvailX();
        var h = height ?? (30f * s);
        var pad = 3f * s;
        var segW = MathF.Max(1f, (totalW - (pad * 2f)) / labels.Length);
        var origin = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        var accent = accentOverride ?? theme.Accent;

        // Recessed pill container
        dl.AddRectFilled(origin, origin + new Vector2(totalW, h), Col(theme.CardBgAlt), 9f * s);
        dl.AddRect(origin, origin + new Vector2(totalW, h), Col(theme.CardBorder), 9f * s, ImDrawFlags.None, 1f);

        // Smoothly animated active pill indicator (omitted when selectedIndex < 0)
        if (selectedIndex >= 0 && selectedIndex < labels.Length)
        {
            var animIdx = SmoothKey(ImGui.GetID(id) ^ 0x48C1059Au, selectedIndex, 18f);
            var pillMin = new Vector2(origin.X + pad + (animIdx * segW), origin.Y + pad);
            var pillMax = new Vector2(pillMin.X + segW, origin.Y + h - pad);

            dl.AddRectFilled(pillMin, pillMax, Col(Lerp(theme.CardBg, accent, 0.28f)), 7f * s);
            dl.AddRect(pillMin, pillMax, Col(accent with { W = 0.58f }), 7f * s, ImDrawFlags.None, 1f);
        }

        var clicked = -1;
        using var fontScope = useIconFont ? theme.IconTextFont.Push() : null;
        ImGui.PushID(id);

        for (var i = 0; i < labels.Length; i++)
        {
            var segMin = new Vector2(origin.X + pad + (i * segW), origin.Y + pad);
            ImGui.SetCursorScreenPos(segMin);
            ImGui.PushID(i);
            var segClicked = ImGui.InvisibleButton("##seg", new Vector2(segW, h - (pad * 2f)));
            ImGui.PopID();
            if (segClicked)
                if (i != selectedIndex)
                    clicked = i;

            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            if (hovered && i != selectedIndex)
            {
                dl.AddRectFilled(segMin, segMin + new Vector2(segW, h - (pad * 2f)),
                                 Col(new Vector4(1f, 1f, 1f, 0.04f)), 7f * s);
            }

            var shown = UiUtil.Ellipsize(labels[i], segW - (10f * s));
            var txtSz = ImGui.CalcTextSize(shown);
            var txtPos = new Vector2(
                segMin.X + ((segW - txtSz.X) * 0.5f),
                segMin.Y + (((h - (pad * 2f)) - txtSz.Y) * 0.5f));
            var txtCol = i == selectedIndex ? theme.TextPrimary : hovered ? theme.TextSecondary : theme.TextMuted;
            dl.AddText(txtPos, Col(txtCol), shown);
        }

        ImGui.PopID();

        // Restore cursor below the segmented control
        ImGui.SetCursorScreenPos(new Vector2(origin.X, origin.Y + h));
        ImGui.Dummy(new Vector2(totalW, 0f));
        return clicked;
    }

    // =========================================================================
    // Status Pill Badge & Meta Chip
    // =========================================================================

    internal static void StatusPill(
        UiTheme theme, string text, Vector4 tint, bool pulsing = false, FontAwesomeIcon? icon = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var padX = 9f * s;
        var padY = 3.5f * s;
        var lineH = ImGui.GetTextLineHeight();
        var textSz = ImGui.CalcTextSize(text);

        var leadW = icon is not null ? 13f * s : 7f * s;
        var gap = 5f * s;
        var w = (padX * 2f) + leadW + gap + textSz.X;
        var h = lineH + (padY * 2f);

        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(w, h);
        ImGui.Dummy(new Vector2(w, h));

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(min, max, Col(tint with { W = 0.16f }), h * 0.5f);
        dl.AddRect(min, max, Col(tint with { W = 0.42f }), h * 0.5f, ImDrawFlags.None, 1f);

        var midY = min.Y + (h * 0.5f);
        if (icon is { } ic)
        {
            using (theme.IconTextFont.Push())
            {
                var icStr = IconStr(ic);
                var icSz = ImGui.CalcTextSize(icStr);
                dl.AddText(new Vector2(min.X + padX, midY - (icSz.Y * 0.5f)), Col(tint), icStr);
            }
        }
        else
        {
            var center = new Vector2(min.X + padX + (3.5f * s), midY);
            if (pulsing)
            {
                var pulse = (MathF.Sin((float)ImGui.GetTime() * 4.2f) * 0.5f) + 0.5f;
                dl.AddCircleFilled(center, (3.2f + (2.6f * pulse)) * s, Col(tint with { W = 0.30f * (1f - pulse) }), 16);
            }

            dl.AddCircleFilled(center, 3.2f * s, Col(tint), 16);
        }

        dl.AddText(new Vector2(min.X + padX + leadW + gap, midY - (textSz.Y * 0.5f)),
                   Col(Lerp(tint, theme.TextPrimary, 0.35f)), text);
    }

    internal static void MetaChip(UiTheme theme, string text, Vector4? tint = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var padX = 7f * s;
        var padY = 2.5f * s;
        var textSz = ImGui.CalcTextSize(text);
        var w = textSz.X + (padX * 2f);
        var h = textSz.Y + (padY * 2f);

        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(w, h));

        var dl = ImGui.GetWindowDrawList();
        var bg = tint is { } c ? c with { W = 0.14f } : theme.ControlBg with { W = 0.85f };
        var border = tint is { } cb ? cb with { W = 0.35f } : theme.CardBorder;
        var txtCol = tint is { } ct ? Lerp(ct, theme.TextPrimary, 0.45f) : theme.TextSecondary;

        dl.AddRectFilled(min, min + new Vector2(w, h), Col(bg), 6f * s);
        dl.AddRect(min, min + new Vector2(w, h), Col(border), 6f * s, ImDrawFlags.None, 1f);
        dl.AddText(new Vector2(min.X + padX, min.Y + padY), Col(txtCol), text);
    }

    // =========================================================================
    // Tactile Accent / Secondary Pill Button
    // =========================================================================

    internal static bool AccentButton(
        UiTheme theme,
        string id,
        string label,
        Vector4? color = null,
        FontAwesomeIcon? icon = null,
        Vector2? size = null,
        bool filled = true)
    {
        var s = ImGuiHelpers.GlobalScale;
        var baseCol = color ?? theme.Accent;

        using (theme.IconTextFont.Push())
        {
            var iconStr = icon is { } ic ? IconStr(ic) : null;
            var labelSz = ImGui.CalcTextSize(label);
            var iconSz = iconStr is not null ? ImGui.CalcTextSize(iconStr) : Vector2.Zero;
            var iconGap = iconStr is not null ? 5f * s : 0f;
            var contentW = iconSz.X + iconGap + labelSz.X;
            var contentH = MathF.Max(iconSz.Y, labelSz.Y);
            var btnSz = size ?? new Vector2(contentW + (22f * s), MathF.Max(28f * s, contentH + (10f * s)));
            var min = ImGui.GetCursorScreenPos();
            var max = min + btnSz;

            ImGui.PushID(id);
            var clicked = ImGui.InvisibleButton("##abtn", btnSz);
            ImGui.PopID();
            var hovered = ImGui.IsItemHovered();
            var active = ImGui.IsItemActive();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            var hovT = SmoothKey(ImGui.GetID(id) ^ 0x5AD216ABu, hovered ? 1f : 0f, 18f);
            var dl = ImGui.GetWindowDrawList();
            var round = MathF.Min(btnSz.Y * 0.5f, 9f * s);

            Vector4 txtCol;
            if (filled)
            {
                var bg = active
                             ? baseCol with { W = 0.85f }
                             : Lerp(baseCol, new Vector4(1f, 1f, 1f, 1f), 0.12f * hovT);
                dl.AddRectFilled(min, max, Col(bg), round);
                if (hovT > 0.02f)
                    dl.AddRect(min, max, Col(new Vector4(1f, 1f, 1f, 0.25f * hovT)), round, ImDrawFlags.None, 1f);

                txtCol = UiTheme.ContrastText(baseCol);
            }
            else
            {
                var bg = active
                             ? theme.ControlActive
                             : Lerp(theme.ControlBg, theme.ControlHover, hovT);
                dl.AddRectFilled(min, max, Col(bg), round);
                var border = Lerp(theme.CardBorder, baseCol with { W = 0.55f }, hovT);
                dl.AddRect(min, max, Col(border), round, ImDrawFlags.None, 1f);
                txtCol = Lerp(theme.TextPrimary, baseCol, 0.25f * hovT);
            }

            var textColU32 = Col(txtCol);
            var startX = min.X + ((btnSz.X - contentW) * 0.5f);
            var midY = min.Y + (btnSz.Y * 0.5f);
            if (iconStr is not null)
            {
                dl.AddText(new Vector2(startX, midY - (iconSz.Y * 0.5f)), textColU32, iconStr);
                startX += iconSz.X + iconGap;
            }
            dl.AddText(new Vector2(startX, midY - (labelSz.Y * 0.5f)), textColU32, label);

            return clicked;
        }
    }

    // =========================================================================
    // Smooth Animated Multi-Bar Audio Visualizer (Equalizer / VU)
    // =========================================================================

    internal static void AudioVisualizer(
        UiTheme theme,
        string id,
        float level,
        bool active,
        Vector2 size,
        Vector4? color = null,
        int barCount = 5)
    {
        var s = ImGuiHelpers.GlobalScale;
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);

        var key = ImGui.GetID(id) ^ 0x6BE327BCu;
        if (!VizState.TryGetValue(key, out var bars) || bars.Length != barCount)
        {
            if (VizState.Count > 64) VizState.Clear();
            bars = new float[barCount];
            VizState[key] = bars;
        }

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        var time = (float)ImGui.GetTime();
        var dl = ImGui.GetWindowDrawList();
        var gap = MathF.Max(2f * s, size.X * 0.09f);
        var barW = MathF.Max(2f * s, (size.X - (gap * (barCount - 1))) / barCount);
        var minH = MathF.Max(2.5f * s, size.Y * 0.14f);
        var baseCol = color ?? theme.Accent;

        for (var i = 0; i < barCount; i++)
        {
            float target;
            if (active)
            {
                var phase = (time * (5.2f + (i * 1.15f))) + (i * 1.37f);
                var wave = 0.55f + (0.45f * MathF.Sin(phase));
                var secondary = 0.72f + (0.28f * MathF.Cos((time * (3.1f + (i * 0.7f))) - i));
                var shaped = level > 0.001f
                                 ? Math.Clamp((level * 0.85f) + (level * 0.35f * wave), 0.08f, 1f)
                                 : Math.Clamp(0.28f + (0.62f * wave * secondary), 0.14f, 0.95f);
                // Center bars slightly taller for a musical silhouette
                var arch = 1f - (MathF.Abs(i - ((barCount - 1) * 0.5f)) / MathF.Max(1f, barCount * 0.65f)) * 0.25f;
                target = Math.Clamp(shaped * arch, 0.10f, 1f);
            }
            else
            {
                target = 0.10f;
            }

            var speed = target > bars[i] ? 22f : 9f;
            bars[i] += (target - bars[i]) * (1f - MathF.Exp(-speed * dt));

            var h = MathF.Max(minH, size.Y * bars[i]);
            var x0 = min.X + (i * (barW + gap));
            var y0 = min.Y + size.Y - h;
            var col = active
                          ? Lerp(baseCol with { W = 0.75f }, theme.AccentBright, bars[i] * 0.6f)
                          : theme.TextMuted with { W = 0.38f };
            dl.AddRectFilled(new Vector2(x0, y0), new Vector2(x0 + barW, min.Y + size.Y), Col(col), barW * 0.45f);
        }
    }

    // =========================================================================
    // Sleek Progress / Quota Bar
    // =========================================================================

    internal static void SleekProgressBar(
        UiTheme theme, float fraction, Vector4? fillColor = null, float height = 6f, bool glowing = false)
    {
        var s = ImGuiHelpers.GlobalScale;
        var avail = AvailX();
        var h = height * s;
        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + avail, min.Y + h);
        ImGui.Dummy(new Vector2(avail, h));

        var frac = Math.Clamp(fraction, 0f, 1f);
        var dl = ImGui.GetWindowDrawList();
        var round = h * 0.5f;
        var col = fillColor ?? theme.Accent;

        dl.AddRectFilled(min, max, Col(theme.ControlBg), round);
        if (frac > 0.002f)
        {
            var fillEndX = min.X + MathF.Max(h, avail * frac);
            fillEndX = MathF.Min(max.X, fillEndX);
            dl.PushClipRect(min, new Vector2(fillEndX, max.Y), true);
            dl.AddRectFilled(min, max, Col(col), round);
            dl.PopClipRect();

            if (glowing)
            {
                var dotC = new Vector2(fillEndX - (h * 0.5f), min.Y + (h * 0.5f));
                dl.AddCircleFilled(dotC, h * 0.85f, Col(col with { W = 0.28f }), 12);
            }
        }
    }

    // =========================================================================
    // Visual Theme Swatch Grid & Bar Style Selector (for ConfigTab)
    // =========================================================================

    internal static bool ThemeSwatchGrid(UiTheme theme, ref UiThemePreset selected)
    {
        var s = ImGuiHelpers.GlobalScale;
        var presets = AllThemes;
        var avail = AvailX();
        const int cols = 2;
        var gap = 8f * s;
        var cardW = MathF.Max(100f * s, (avail - (gap * (cols - 1))) / cols);
        var cardH = 44f * s;
        var changed = false;

        for (var i = 0; i < presets.Length; i++)
        {
            var p = presets[i];
            if (i % cols != 0) ImGui.SameLine(0f, gap);

            var pal = UiTheme.GetPalette(p);
            var isSel = p == selected;
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(cardW, cardH);

            ImGui.PushID(i);
            var cardClicked = ImGui.InvisibleButton("##theme_card", new Vector2(cardW, cardH));
            ImGui.PopID();
            if (cardClicked && !isSel)
            {
                selected = p;
                changed = true;
            }

            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            var dl = ImGui.GetWindowDrawList();
            var round = 8f * s;

            // Card background
            dl.AddRectFilled(min, max, Col(isSel ? Lerp(theme.CardBgAlt, pal.Accent, 0.12f) : theme.CardBgAlt), round);
            if (hovered && !isSel)
                dl.AddRectFilled(min, max, Col(new Vector4(1f, 1f, 1f, 0.04f)), round);

            var border = isSel
                             ? pal.Accent with { W = 0.85f }
                             : hovered
                                 ? theme.CardBorderHover
                                 : theme.CardBorder;
            dl.AddRect(min, max, Col(border), round, ImDrawFlags.None, isSel ? 1.5f * s : 1f);

            // Mini preview swatch (bg + elevated chip + accent dot)
            var swMin = new Vector2(min.X + (9f * s), min.Y + (9f * s));
            var swSz = new Vector2(28f * s, cardH - (18f * s));
            var swMax = swMin + swSz;
            dl.AddRectFilled(swMin, swMax, Col(pal.WindowBg with { W = 1f }), 5f * s);
            dl.AddRectFilled(new Vector2(swMin.X + (3f * s), swMin.Y + (3f * s)),
                             new Vector2(swMax.X - (3f * s), swMin.Y + (swSz.Y * 0.52f)),
                             Col(pal.CardBg with { W = 1f }), 3f * s);
            dl.AddCircleFilled(new Vector2(swMax.X - (6.5f * s), swMax.Y - (6.5f * s)), 3.6f * s, Col(pal.Accent), 14);
            dl.AddRect(swMin, swMax, Col(new Vector4(1f, 1f, 1f, 0.16f)), 5f * s);

            // Theme label
            var name = UiTheme.GetThemeName(p);
            var textX = swMax.X + (9f * s);
            var maxTxtW = cardW - (textX - min.X) - (8f * s);
            var shown = UiUtil.Ellipsize(name, maxTxtW);
            var lineH = ImGui.GetTextLineHeight();
            dl.AddText(new Vector2(textX, min.Y + ((cardH - lineH) * 0.5f)),
                       Col(isSel ? theme.TextPrimary : theme.TextSecondary), shown);
        }

        return changed;
    }

    internal static bool BarStyleSelector(UiTheme theme, ref ControlBarStyle selected)
    {
        var s = ImGuiHelpers.GlobalScale;
        var styles = AllBarStyles;
        var avail = AvailX();
        const int cols = 2;
        var gap = 8f * s;
        var cardW = MathF.Max(120f * s, (avail - (gap * (cols - 1))) / cols);
        var cardH = 74f * s;
        var changed = false;

        for (var i = 0; i < styles.Length; i++)
        {
            var st = styles[i];
            if (i % cols != 0) ImGui.SameLine(0f, gap);

            var isSel = st == selected;
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(cardW, cardH);

            ImGui.PushID(i);
            var styleClicked = ImGui.InvisibleButton("##barstyle", new Vector2(cardW, cardH));
            ImGui.PopID();
            if (styleClicked && !isSel)
            {
                selected = st;
                changed = true;
            }

            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            var dl = ImGui.GetWindowDrawList();
            var round = 9f * s;
            dl.AddRectFilled(min, max, Col(isSel ? Lerp(theme.CardBgAlt, theme.Accent, 0.12f) : theme.CardBgAlt), round);
            if (hovered && !isSel)
                dl.AddRectFilled(min, max, Col(new Vector4(1f, 1f, 1f, 0.04f)), round);
            dl.AddRect(min, max, Col(isSel ? theme.Accent with { W = 0.85f } : hovered ? theme.CardBorderHover : theme.CardBorder),
                       round, ImDrawFlags.None, isSel ? 1.5f * s : 1f);

            // Schematic mini preview at top of card
            var prevMin = new Vector2(min.X + (10f * s), min.Y + (9f * s));
            var prevW = cardW - (20f * s);
            var prevH = st switch
            {
                ControlBarStyle.MiniPlayer => 24f * s,
                ControlBarStyle.UltraCompact => 13f * s,
                _ => 18f * s,
            };
            var prevY = prevMin.Y + (((24f * s) - prevH) * 0.5f);
            var pMin = new Vector2(prevMin.X, prevY);
            var pMax = new Vector2(prevMin.X + prevW, prevY + prevH);
            var pRound = st switch
            {
                ControlBarStyle.SleekPill => prevH * 0.5f,
                ControlBarStyle.UltraCompact => 3f * s,
                _ => 6f * s,
            };

            if (st != ControlBarStyle.UltraCompact)
            {
                dl.AddRectFilled(pMin, pMax, Col(theme.BarBg with { W = 0.95f }), pRound);
                if (st == ControlBarStyle.AccentGlow)
                {
                    AddRoundedRectGradient(dl, pMin, pMax,
                                           theme.Accent with { W = 0.42f }, theme.Accent with { W = 0.05f },
                                           theme.Accent with { W = 0.05f }, theme.Accent with { W = 0.42f },
                                           pRound);
                }
                dl.AddRect(pMin, pMax, Col(st == ControlBarStyle.AccentGlow ? theme.Accent with { W = 0.65f } : theme.CardBorderHover),
                           pRound, ImDrawFlags.None, 1f);
            }

            // Mini decorative elements matching each real archetype
            if (st == ControlBarStyle.MiniPlayer)
            {
                // Mini vinyl disc on left + 2 text bars + bottom progress
                var vc = new Vector2(pMin.X + (11f * s), pMin.Y + (prevH * 0.5f));
                dl.AddCircleFilled(vc, 7.5f * s, Col(new Vector4(0.06f, 0.06f, 0.08f, 1f)), 18);
                dl.AddCircleFilled(vc, 4.4f * s, Col(theme.Accent), 14);
                dl.AddCircleFilled(vc, 1.2f * s, Col(new Vector4(0.06f, 0.06f, 0.08f, 1f)), 8);
                dl.AddRectFilled(new Vector2(pMin.X + (23f * s), pMin.Y + (5f * s)),
                                 new Vector2(pMin.X + (prevW * 0.72f), pMin.Y + (8f * s)),
                                 Col(theme.TextPrimary with { W = 0.78f }), 1.5f * s);
                dl.AddRectFilled(new Vector2(pMin.X + (23f * s), pMin.Y + (11.5f * s)),
                                 new Vector2(pMin.X + (prevW * 0.54f), pMin.Y + (14f * s)),
                                 Col(theme.TextMuted with { W = 0.70f }), 1.2f * s);
                dl.AddRectFilled(new Vector2(pMin.X + (23f * s), pMax.Y - (4.5f * s)),
                                 new Vector2(pMin.X + (prevW * 0.68f), pMax.Y - (2.5f * s)),
                                 Col(theme.Accent), 1f * s);
            }
            else if (st == ControlBarStyle.UltraCompact)
            {
                // Frameless HUD: mini equalizer bars + floating text line + whisper bottom hairline
                for (var b = 0; b < 3; b++)
                {
                    var bh = (4f + ((b == 1 ? 4f : 1.5f))) * s;
                    var bx = pMin.X + (3f * s) + (b * 3f * s);
                    dl.AddRectFilled(new Vector2(bx, pMin.Y + prevH - (4f * s) - bh),
                                     new Vector2(bx + (1.8f * s), pMin.Y + prevH - (4f * s)),
                                     Col(theme.Accent), 1f);
                }
                dl.AddRectFilled(new Vector2(pMin.X + (15f * s), pMin.Y + (prevH * 0.5f) - (2.5f * s)),
                                 new Vector2(pMin.X + (prevW * 0.68f), pMin.Y + (prevH * 0.5f) + (0.5f * s)),
                                 Col(theme.TextPrimary with { W = 0.80f }), 1.5f * s);
                dl.AddRectFilled(new Vector2(pMin.X + (2f * s), pMax.Y - (2f * s)),
                                 new Vector2(pMin.X + (prevW * 0.62f), pMax.Y - (0.5f * s)),
                                 Col(theme.Accent), 1f);
            }
            else
            {
                // SleekPill & Aurora Glass: cover + title bar + 360° clockwise orbital progress ring
                var covMin = new Vector2(pMin.X + (4.5f * s), pMin.Y + (3.5f * s));
                var covSz = prevH - (7f * s);
                dl.AddRectFilled(covMin, covMin + new Vector2(covSz, covSz), Col(theme.Accent with { W = 0.85f }),
                                 st == ControlBarStyle.SleekPill ? covSz * 0.5f : 3f * s);
                dl.AddRectFilled(new Vector2(covMin.X + covSz + (5f * s), pMin.Y + (prevH * 0.5f) - (1.5f * s)),
                                 new Vector2(pMin.X + (prevW * 0.68f), pMin.Y + (prevH * 0.5f) + (1.5f * s)),
                                 Col(theme.TextPrimary with { W = 0.78f }), 1.5f * s);
                var pr = pRound;
                var midTop = new Vector2((pMin.X + pMax.X) * 0.5f, pMin.Y);
                dl.PathClear();
                dl.PathLineTo(midTop);
                dl.PathArcTo(new Vector2(pMax.X - pr, pMin.Y + pr), pr, -MathF.PI * 0.5f, 0f, 6);
                dl.PathArcTo(new Vector2(pMax.X - pr, pMax.Y - pr), pr, 0f, MathF.PI * 0.5f, 6);
                dl.PathLineTo(new Vector2(pMin.X + (prevW * 0.35f), pMax.Y));
                dl.PathStroke(Col(theme.Accent), ImDrawFlags.None, 1.8f * s);
            }

            // Title & short description
            var titleY = min.Y + (38f * s);
            var title = UiUtil.Ellipsize(UiTheme.GetBarStyleName(st), cardW - (18f * s));
            dl.AddText(new Vector2(min.X + (9f * s), titleY), Col(isSel ? theme.TextPrimary : theme.TextSecondary), title);

            var desc = UiUtil.Ellipsize(UiTheme.GetBarStyleDesc(st), cardW - (18f * s));
            dl.AddText(new Vector2(min.X + (9f * s), titleY + ImGui.GetTextLineHeight() + (1f * s)),
                       Col(theme.TextMuted), desc);
        }

        return changed;
    }

    // =========================================================================
    // Next-Level Floating Bar Primitives: Marquee, Ghost Buttons, Album Cover, Spinning Vinyl
    // =========================================================================

    /// <summary>
    /// Draws single-line text clipped cleanly to <paramref name="maxWidth"/>.
    /// If the text overflows, calmly pauses at both ends and glides horizontally (smooth ping-pong marquee).
    /// </summary>
    internal static void DrawMarqueeText(
        string id,
        string text,
        Vector2 pos,
        float maxWidth,
        Vector4 color,
        bool dropShadow = false)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 2f) return;

        var dl = ImGui.GetWindowDrawList();
        var fontSize = ImGui.GetFontSize();
        var key = ImGui.GetID(id) ^ 0x7CF438CDu;
        var now = ImGui.GetTime();

        if (!MarqueeState.TryGetValue(key, out var st))
        {
            if (MarqueeState.Count > 96) MarqueeState.Clear();
            st = new MarqueeCache();
            MarqueeState[key] = st;
        }

        if (!ReferenceEquals(st.Text, text) && !string.Equals(st.Text, text, StringComparison.Ordinal))
        {
            var txtSz = ImGui.CalcTextSize(text);
            st.Text = text;
            st.FontSize = fontSize;
            st.TextW = txtSz.X;
            st.LineH = txtSz.Y;
            st.StartTime = now;
        }
        else if (MathF.Abs(st.FontSize - fontSize) > 0.1f)
        {
            var txtSz = ImGui.CalcTextSize(text);
            st.FontSize = fontSize;
            st.TextW = txtSz.X;
            st.LineH = txtSz.Y;
        }

        var lineH = st.LineH;
        var clipMin = new Vector2(pos.X, pos.Y - 2f);
        var clipMax = new Vector2(pos.X + maxWidth, pos.Y + lineH + 3f);

        float offsetX = 0f;
        var overflow = st.TextW - maxWidth;
        if (overflow > 3f)
        {
            const float holdStart = 1.9f;
            const float holdEnd = 1.6f;
            var pxPerSec = 28f * ImGuiHelpers.GlobalScale;
            var scrollDur = MathF.Max(0.8f, overflow / pxPerSec);
            var returnDur = MathF.Max(0.45f, overflow / (pxPerSec * 2.4f));
            var cycle = holdStart + scrollDur + holdEnd + returnDur;
            var elapsed = (float)((now - st.StartTime) % cycle);

            if (elapsed < holdStart)
                offsetX = 0f;
            else if (elapsed < holdStart + scrollDur)
            {
                var u = (elapsed - holdStart) / scrollDur;
                // Gentle ease-in-out at the very start & end of glide
                var eased = u < 0.1f ? (u / 0.1f) * (u / 0.1f) * 0.1f
                          : u > 0.9f ? 1f - (((1f - u) / 0.1f) * ((1f - u) / 0.1f) * 0.1f)
                          : u;
                offsetX = overflow * eased;
            }
            else if (elapsed < holdStart + scrollDur + holdEnd)
                offsetX = overflow;
            else
            {
                var u = (elapsed - holdStart - scrollDur - holdEnd) / returnDur;
                var smooth = u * u * (3f - (2f * u));
                offsetX = overflow * (1f - smooth);
            }
        }

        dl.PushClipRect(clipMin, clipMax, true);
        var drawPos = new Vector2(pos.X - offsetX, pos.Y);
        if (dropShadow)
        {
            dl.AddText(drawPos + new Vector2(1f, 1.2f), Col(new Vector4(0f, 0f, 0f, 0.78f * color.W)), text);
        }
        dl.AddText(drawPos, Col(color), text);
        dl.PopClipRect();
    }

    /// <summary>
    /// Draws a live karaoke lyric line that smoothly auto-scrolls to follow the currently sung word
    /// when the line overflows <paramref name="maxWidth"/>, with a subtle real-time highlight sweep.
    /// </summary>
    internal static void DrawKaraokeLyricText(
        string id,
        string text,
        Vector2 pos,
        float maxWidth,
        float progress,
        Vector4 sungColor,
        Vector4 unsungColor)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 2f) return;

        var p = Math.Clamp(progress, 0f, 1f);
        var dl = ImGui.GetWindowDrawList();
        var fontSize = ImGui.GetFontSize();
        var key = ImGui.GetID(id) ^ 0x8D0549DEu;

        if (!LyricScrollState.TryGetValue(key, out var st))
        {
            if (LyricScrollState.Count > 48) LyricScrollState.Clear();
            st = new KaraokeLineCache();
            LyricScrollState[key] = st;
        }

        // Build per-character cumulative width table ONLY when lyric text or font size changes (0 allocs per frame!)
        var lineChanged = !string.Equals(st.Text, text, StringComparison.Ordinal) || MathF.Abs(st.FontSize - fontSize) > 0.1f;
        if (lineChanged)
        {
            var sz = ImGui.CalcTextSize(text);
            st.Text = text;
            st.FontSize = fontSize;
            st.TotalW = sz.X;
            st.LineH = sz.Y;
            var prefix = new float[text.Length + 1];
            for (var i = 1; i <= text.Length; i++)
                prefix[i] = ImGui.CalcTextSize(text.AsSpan(0, i)).X;
            st.PrefixW = prefix;
        }

        var totalW = st.TotalW;
        var lineH = st.LineH;

        // O(1) exact pixel X lookup of the currently sung character
        float singPx;
        var exactChar = p * text.Length;
        var idx = Math.Clamp((int)MathF.Floor(exactChar), 0, text.Length);
        var sub = exactChar - idx;
        if (idx >= text.Length)
        {
            singPx = totalW;
        }
        else
        {
            var w0 = st.PrefixW[idx];
            var w1 = st.PrefixW[idx + 1];
            singPx = w0 + ((w1 - w0) * sub);
        }

        // Smooth camera-follow horizontal scroll when the lyric overflows the bar
        var overflow = MathF.Max(0f, totalW - maxWidth);
        var targetScroll = overflow > 2f
                               ? Math.Clamp(singPx - (maxWidth * 0.48f), 0f, overflow)
                               : 0f;

        if (lineChanged)
        {
            st.ScrollX = targetScroll;
        }
        else
        {
            var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
            st.ScrollX += (targetScroll - st.ScrollX) * (1f - MathF.Exp(-10f * dt));
        }

        var clipMin = new Vector2(pos.X, pos.Y - 2f);
        var clipMax = new Vector2(pos.X + maxWidth, pos.Y + lineH + 3f);
        var drawPos = new Vector2(pos.X - st.ScrollX, pos.Y);

        // Pass 1: unsung base lyric
        dl.PushClipRect(clipMin, clipMax, true);
        dl.AddText(drawPos, Col(unsungColor), text);
        dl.PopClipRect();

        // Pass 2: sung karaoke highlight up to singPx
        var highlightEndX = Math.Clamp(drawPos.X + singPx, pos.X, pos.X + maxWidth);
        if (highlightEndX > pos.X + 0.5f)
        {
            dl.PushClipRect(clipMin, new Vector2(highlightEndX, clipMax.Y), true);
            dl.AddText(drawPos, Col(sungColor), text);
            dl.PopClipRect();
        }
    }

    /// <summary>
    /// Borderless circular/pill ghost icon button that smoothly reveals a soft hover halo.
    /// </summary>
    internal static bool GhostIconButton(
        UiTheme theme,
        string id,
        FontAwesomeIcon icon,
        string tooltip,
        Vector2 pos,
        float diameter,
        Vector4? iconTint = null,
        float opacity = 1f,
        bool filledPill = false)
    {
        if (opacity <= 0.02f) return false;

        var prevCursor = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(pos);
        ImGui.PushID(id);
        var clicked = ImGui.InvisibleButton("##ghost", new Vector2(diameter, diameter));
        ImGui.PopID();
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (!string.IsNullOrEmpty(tooltip)) ImGui.SetTooltip(tooltip);
        }

        var hovT = SmoothKey(ImGui.GetID(id) ^ 0x9E165AEFu, hovered ? 1f : 0f, 18f);
        var dl = ImGui.GetWindowDrawList();
        var center = pos + new Vector2(diameter * 0.5f, diameter * 0.5f);
        var radius = diameter * 0.5f;

        if (filledPill)
        {
            var bgCol = (iconTint ?? theme.Accent) with { W = (active ? 0.95f : 0.80f + (0.15f * hovT)) * opacity };
            dl.AddCircleFilled(center, radius, Col(bgCol), 24);
        }
        else if (hovT > 0.01f || active)
        {
            var halo = active ? theme.ControlActive : theme.ControlHover;
            dl.AddCircleFilled(center, radius, Col(halo with { W = (0.68f * hovT + (active ? 0.25f : 0f)) * opacity }), 24);
            dl.AddCircle(center, radius, Col(theme.CardBorderHover with { W = 0.45f * hovT * opacity }), 24, 1f);
        }

        var icCol = filledPill
                        ? UiTheme.ContrastText(iconTint ?? theme.Accent) with { W = opacity }
                        : Lerp(iconTint ?? theme.TextSecondary, iconTint ?? theme.TextPrimary, hovT) with { W = opacity };
        DrawCenteredIcon(dl, icon, center, MathF.Max(10f, MathF.Round(diameter * 0.52f)), Col(icCol));

        ImGui.SetCursorScreenPos(prevCursor);
        return clicked;
    }

    /// <summary>
    /// Crisp rounded square album cover art with ambient shadow glow and a tasteful procedural music fallback.
    /// </summary>
    internal static void DrawAlbumCover(
        UiTheme theme,
        IDalamudTextureWrap? texture,
        Vector2 min,
        float size,
        float rounding,
        bool active,
        Vector4? ambientColor = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var max = min + new Vector2(size, size);
        var dl = ImGui.GetWindowDrawList();
        var glow = ambientColor ?? theme.Accent;

        if (active)
        {
            // Rich outer ambient halo behind cover art
            var pad = 4f * s;
            dl.AddRectFilled(min - new Vector2(pad, pad), max + new Vector2(pad, pad),
                             Col(glow with { W = 0.34f }), rounding + pad);
        }

        if (texture is not null)
        {
            dl.AddImageRounded(texture.Handle, min, max, Vector2.Zero, Vector2.One,
                               Col(Vector4.One), rounding);
            dl.AddRect(min, max, Col(new Vector4(1f, 1f, 1f, active ? 0.24f : 0.14f)), rounding, ImDrawFlags.None, 1f);
            return;
        }

        // Refined procedural fallback tile (exact rounded gradient)
        dl.AddRectFilled(min, max, Col(theme.CardBgAlt), rounding);
        AddRoundedRectGradient(dl, min, max,
                               glow with { W = active ? 0.30f : 0.14f },
                               glow with { W = 0.04f },
                               glow with { W = 0.02f },
                               glow with { W = active ? 0.16f : 0.06f },
                               rounding);
        dl.AddRect(min, max, Col(glow with { W = active ? 0.45f : 0.20f }), rounding, ImDrawFlags.None, 1f);

        DrawCenteredIcon(dl, FontAwesomeIcon.Music, min + new Vector2(size * 0.5f, size * 0.5f),
                         MathF.Max(11f, MathF.Round(size * 0.44f)), Col(active ? glow : theme.TextMuted));
    }

    /// <summary>
    /// Draws a standalone FontAwesome icon with its exact visual glyph bounding box dead-centered on <paramref name="center"/>.
    /// Avoids trailing advance offset from merged IconTextFont.
    /// </summary>
    internal static unsafe void DrawCenteredIcon(
        ImDrawListPtr dl, FontAwesomeIcon icon, Vector2 center, float targetSize, uint color)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var font = ImGui.GetFont();
            var icStr = IconStr(icon);
            var baseSize = MathF.Max(1f, ImGui.GetFontSize());
            var scaleRatio = targetSize / baseSize;

            Vector2 textPos;
            var glyph = font.FindGlyph((ushort)icon);
            if (glyph != null)
            {
                var cx = (glyph->X0 + glyph->X1) * 0.5f * scaleRatio;
                var cy = (glyph->Y0 + glyph->Y1) * 0.5f * scaleRatio;
                textPos = new Vector2(MathF.Round(center.X - cx), MathF.Round(center.Y - cy));
            }
            else
            {
                var icSz = ImGui.CalcTextSize(icStr) * scaleRatio;
                textPos = new Vector2(MathF.Round(center.X - (icSz.X * 0.5f)), MathF.Round(center.Y - (icSz.Y * 0.5f)));
            }

            dl.AddText(font, targetSize, textPos, color, icStr);
        }
    }

    /// <summary>
    /// Flagship spinning circular Vinyl Disc with real album art smoothly rotating inside the center label
    /// via ImDrawList UV vertex rotation (crisp antialiased circle, zero corners poking out!).
    /// </summary>
    internal static unsafe void DrawSpinningVinyl(
        UiTheme theme,
        string id,
        IDalamudTextureWrap? texture,
        Vector2 center,
        float radius,
        bool playing,
        Vector4? ambientColor = null)
    {
        var s = ImGuiHelpers.GlobalScale;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        var key = ImGui.GetID(id) ^ 0xAF276BF0u;
        if (!VinylState.TryGetValue(key, out var vst))
        {
            if (VinylState.Count > 32) VinylState.Clear();
            vst = (0f, 0f);
        }

        var targetSpeed = playing ? 0.72f : 0f;
        var nextSpeed = vst.Speed + ((targetSpeed - vst.Speed) * (1f - MathF.Exp(-4.5f * dt)));
        var nextAngle = (vst.Angle + (nextSpeed * dt)) % (MathF.PI * 2f);
        VinylState[key] = (nextAngle, nextSpeed);

        var dl = ImGui.GetWindowDrawList();
        var glow = ambientColor ?? theme.Accent;

        // 1. Rich ambient glow ring when playing
        if (nextSpeed > 0.03f)
        {
            var glowAlpha = Math.Clamp(nextSpeed / 0.72f, 0f, 1f);
            dl.AddCircleFilled(center, radius + (4.5f * s), Col(glow with { W = 0.34f * glowAlpha }), 32);
        }

        // 2. Vinyl obsidian disc body + subtle record grooves
        dl.AddCircleFilled(center, radius, Col(new Vector4(0.055f, 0.060f, 0.075f, 0.98f)), 36);
        dl.AddCircle(center, radius * 0.90f, Col(new Vector4(1f, 1f, 1f, 0.05f)), 32, 1f);
        dl.AddCircle(center, radius * 0.80f, Col(new Vector4(1f, 1f, 1f, 0.04f)), 32, 1f);
        dl.AddCircle(center, radius * 0.71f, Col(new Vector4(1f, 1f, 1f, 0.05f)), 32, 1f);

        // 3. Subtle specular light sheen rotating gently across the vinyl grooves
        var sheenA = nextAngle * 0.35f;
        var sheenP1 = center + (new Vector2(MathF.Cos(sheenA), MathF.Sin(sheenA)) * (radius * 0.84f));
        var sheenP2 = center + (new Vector2(MathF.Cos(sheenA + 0.55f), MathF.Sin(sheenA + 0.55f)) * (radius * 0.84f));
        dl.AddLine(sheenP1, sheenP2, Col(new Vector4(1f, 1f, 1f, 0.14f)), 1.6f * s);
        var sheenP3 = center + (new Vector2(MathF.Cos(sheenA + MathF.PI), MathF.Sin(sheenA + MathF.PI)) * (radius * 0.84f));
        var sheenP4 = center + (new Vector2(MathF.Cos(sheenA + MathF.PI + 0.55f), MathF.Sin(sheenA + MathF.PI + 0.55f)) * (radius * 0.84f));
        dl.AddLine(sheenP3, sheenP4, Col(new Vector4(1f, 1f, 1f, 0.12f)), 1.6f * s);

        // 4. Inner spinning circular album cover art (or themed vinyl center label)
        var innerR = radius * 0.64f;
        if (texture is not null)
        {
            var imgMin = center - new Vector2(innerR, innerR);
            var imgMax = center + new Vector2(innerR, innerR);
            var vtxStart = dl.VtxBuffer.Size;
            dl.AddImageRounded(texture.Handle, imgMin, imgMax, Vector2.Zero, Vector2.One, Col(Vector4.One), innerR);
            var vtxEnd = dl.VtxBuffer.Size;

            // Rotate UV coordinates smoothly around (0.5, 0.5) so the circular cover art truly spins!
            var cos = MathF.Cos(nextAngle);
            var sin = MathF.Sin(nextAngle);
            var vtxData = dl.VtxBuffer.Data;
            for (var i = vtxStart; i < vtxEnd; i++)
            {
                var uv = vtxData[i].Uv;
                var dx = uv.X - 0.5f;
                var dy = uv.Y - 0.5f;
                vtxData[i].Uv = new Vector2(0.5f + (dx * cos) - (dy * sin), 0.5f + (dx * sin) + (dy * cos));
            }

            dl.AddCircle(center, innerR, Col(new Vector4(1f, 1f, 1f, 0.22f)), 28, 1f);
        }
        else
        {
            // Rich themed vinyl label when no cover art is available
            dl.AddCircleFilled(center, innerR, Col(glow with { W = 0.85f }), 28);
            var dotOffset = new Vector2(MathF.Cos(nextAngle), MathF.Sin(nextAngle)) * (innerR * 0.55f);
            dl.AddCircleFilled(center + dotOffset, 1.8f * s, Col(UiTheme.ContrastText(glow) with { W = 0.7f }), 10);
            dl.AddCircle(center, innerR, Col(new Vector4(1f, 1f, 1f, 0.20f)), 28, 1f);
        }

        // 5. Center spindle hole + outer metallic rim
        var holeR = MathF.Max(2.2f * s, radius * 0.13f);
        dl.AddCircleFilled(center, holeR, Col(new Vector4(0.06f, 0.065f, 0.08f, 1f)), 14);
        dl.AddCircle(center, holeR, Col(new Vector4(1f, 1f, 1f, 0.35f)), 14, 1f);
        dl.AddCircle(center, radius, Col(new Vector4(1f, 1f, 1f, 0.18f)), 36, 1f);
    }
}
