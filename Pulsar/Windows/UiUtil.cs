using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Pulsar.Windows;

internal readonly record struct FaderResult(bool Changed, bool Committed, bool MuteToggled);

internal static class UiUtil
{
    // Lazily populated 0..59:59 per-second cache so live timers allocate at most once per second instead of 144x/sec.
    private static readonly string?[] SecCache = new string?[3600];
    private static int lastPairCurSec = int.MinValue;
    private static int lastPairTotSec = int.MinValue;
    private static string lastPairText = "0:00 / 0:00";

    internal static string FormatTime(TimeSpan t)
    {
        if (t >= TimeSpan.Zero)
        {
            var totalSec = (int)t.TotalSeconds;
            if ((uint)totalSec < (uint)SecCache.Length)
                return SecCache[totalSec] ??= $"{totalSec / 60}:{totalSec % 60:D2}";
            return $"{totalSec / 60}:{totalSec % 60:D2}";
        }

        var neg = t.Negate();
        return $"-{(int)neg.TotalMinutes}:{neg.Seconds:D2}";
    }

    internal static string FormatTimeSeconds(int totalSec)
    {
        if ((uint)totalSec < (uint)SecCache.Length)
            return SecCache[totalSec] ??= $"{totalSec / 60}:{totalSec % 60:D2}";
        if (totalSec < 0)
        {
            var abs = -totalSec;
            return $"-{abs / 60}:{abs % 60:D2}";
        }
        return $"{totalSec / 60}:{totalSec % 60:D2}";
    }

    internal static string FormatTimePair(TimeSpan cur, TimeSpan total)
    {
        var curSec = Math.Max(0, (int)cur.TotalSeconds);
        var totSec = Math.Max(0, (int)total.TotalSeconds);
        if (curSec == lastPairCurSec && totSec == lastPairTotSec)
            return lastPairText;
        lastPairCurSec = curSec;
        lastPairTotSec = totSec;
        lastPairText = $"{FormatTimeSeconds(curSec)} / {FormatTimeSeconds(totSec)}";
        return lastPairText;
    }

    internal static string FormatTimePairMs(long curMs, long totalMs)
    {
        var curSec = (int)Math.Max(0L, curMs / 1000L);
        var totSec = (int)Math.Max(0L, totalMs / 1000L);
        if (curSec == lastPairCurSec && totSec == lastPairTotSec)
            return lastPairText;
        lastPairCurSec = curSec;
        lastPairTotSec = totSec;
        lastPairText = $"{FormatTimeSeconds(curSec)} / {FormatTimeSeconds(totSec)}";
        return lastPairText;
    }

    internal static void IconColored(FontAwesomeIcon icon, Vector4 color)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            ImGui.TextColored(color, icon.ToIconString());
        }
    }

    internal static void NowPlaying(UiTheme theme, FontAwesomeIcon icon, string text)
    {
        using (theme.MediumFont.Push())
        {
            var iconStr = icon.ToIconString();
            var iconW = ImGui.CalcTextSize(iconStr).X;
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var avail = UiWidgets.AvailX();

            var y0 = ImGui.GetCursorPosY();
            var nudge = 6;
            ImGui.SetCursorPosY(y0 + nudge);
            ImGui.TextUnformatted(iconStr);
            ImGui.SameLine();
            ImGui.SetCursorPosY(y0);
            ImGui.TextUnformatted(Ellipsize(text, avail - iconW - spacing));
        }
    }

    // Thin, full-width progress bar, used for showing how far we are into a track.
    // Has an optional time readout on the right.
    internal static void ProgressMeter(UiTheme theme, float fraction, bool playing, string? trailing = null)
    {
        var (origin, barW, rowH) = MeterLayout(trailing);
        DrawMeterBar(theme, origin, barW, rowH, fraction, playing, false);
        ImGui.Dummy(new Vector2(barW, rowH));
        MeterTrailing(trailing);
    }

    internal readonly record struct ScrubResult(bool Activated, bool Deactivated);

    // An interactive ProgressMeter. Has a draggable knob.
    internal static ScrubResult Scrubber(
        UiTheme theme, string id, ref float value, float max, bool playing, string? trailing = null)
    {
        var (origin, barW, rowH) = MeterLayout(trailing);

        ImGui.InvisibleButton(id, new Vector2(barW, rowH));
        var activated = ImGui.IsItemActivated();
        var deactivated = ImGui.IsItemDeactivated();
        if (ImGui.IsItemActive() && max > 0f)
            value = Math.Clamp((ImGui.GetMousePos().X - origin.X) / barW, 0f, 1f) * max;
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        DrawMeterBar(theme, origin, barW, rowH, max > 0f ? value / max : 0f, playing, true);
        MeterTrailing(trailing);
        return new ScrubResult(activated, deactivated);
    }

    // Frame-height rounded-corner box that fills left to right as the track plays, with the track name
    // inside and an optional readout on the right. When seekable, click or drag to set value.
    internal static ScrubResult TrackBox(
        UiTheme theme, string id, float width, string text, string? trailing, ref float value, float max, bool playing,
        bool seekable)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(MathF.Max(1f, width), ImGui.GetFrameHeight());
        var min = ImGui.GetCursorScreenPos();
        var end = min + size;

        var activated = false;
        var deactivated = false;
        if (seekable)
        {
            ImGui.InvisibleButton(id, size);
            activated = ImGui.IsItemActivated();
            deactivated = ImGui.IsItemDeactivated();
            if (ImGui.IsItemActive() && max > 0f)
                value = Math.Clamp((ImGui.GetMousePos().X - min.X) / size.X, 0f, 1f) * max;
        }
        else
            ImGui.Dummy(size); // not a button, so the window can still be dragged by it

        var hovered = ImGui.IsItemHovered();
        if (hovered && seekable) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var frac = max > 0f ? Math.Clamp(value / max, 0f, 1f) : 0f;
        var rounding = 7f * scale;
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(min, end, UiWidgets.Col(theme.CardBgAlt with { W = 0.85f }), rounding);
        dl.AddRect(min, end, UiWidgets.Col(theme.CardBorder), rounding, ImDrawFlags.None, 1f);

        var fillEnd = new Vector2(min.X + (size.X * frac), end.Y);
        if (frac > 0f)
        {
            // Clip a full-size rounded rect, so the left corners stay round at any fill level.
            dl.PushClipRect(min, fillEnd, true);
            var fillAlpha = playing ? 0.28f : 0.16f;
            dl.AddRectFilled(min, end, UiWidgets.Col(theme.Accent with { W = fillAlpha }), rounding);
            // Crisp glowing progress hairline along the bottom edge
            var lineH = 2f * scale;
            dl.AddRectFilled(new Vector2(min.X, end.Y - lineH), end,
                             UiWidgets.Col(playing ? theme.AccentBright : theme.Accent with { W = 0.65f }), rounding);
            dl.PopClipRect();
        }

        var pad = 9f * scale;
        var textY = min.Y + ((size.Y - ImGui.GetTextLineHeight()) * 0.5f);
        var trailingW = 0f;
        if (!string.IsNullOrEmpty(trailing))
        {
            var w = ImGui.CalcTextSize(trailing).X;
            trailingW = w + pad;
            var trailingPos = new Vector2(end.X - pad - w, textY);
            dl.AddText(trailingPos, UiWidgets.Col(theme.TextSecondary), trailing);
            if (fillEnd.X > trailingPos.X)
            {
                dl.PushClipRect(min, fillEnd, true);
                dl.AddText(trailingPos, UiWidgets.Col(theme.TextPrimary), trailing);
                dl.PopClipRect();
            }
        }

        var shown = Ellipsize(text, size.X - (pad * 2f) - trailingW);
        dl.AddText(new Vector2(min.X + pad, textY), UiWidgets.Col(theme.TextPrimary), shown);
        if (hovered && shown != text) ImGui.SetTooltip(text);

        return new ScrubResult(activated, deactivated);
    }

    private static (Vector2 Origin, float BarW, float RowH) MeterLayout(string? trailing)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var avail = UiWidgets.AvailX();
        var trailingW = string.IsNullOrEmpty(trailing) ? 0f : ImGui.CalcTextSize(trailing).X + spacing;
        var barW = MathF.Max(1f, avail - trailingW);
        return (ImGui.GetCursorScreenPos(), barW, ImGui.GetTextLineHeight());
    }

    private static void MeterTrailing(string? trailing)
    {
        if (string.IsNullOrEmpty(trailing)) return;
        ImGui.SameLine();
        ImGui.TextUnformatted(trailing);
    }

    // Meter bar used for progress
    private static void DrawMeterBar(
        UiTheme theme, Vector2 origin, float barW, float rowH, float fraction, bool playing, bool knob)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var h = 3f * scale;
        var rounding = h * 0.5f;
        var top = origin.Y + ((rowH - h) * 0.5f) + (2f * scale); // nudge by 2px for better alignment
        var frac = Math.Clamp(fraction, 0f, 1f);

        var dl = ImGui.GetWindowDrawList();
        var fillCol = playing ? theme.Accent : theme.Accent with { W = 0.5f };
        dl.AddRectFilled(new Vector2(origin.X, top), new Vector2(origin.X + barW, top + h),
                         ImGui.GetColorU32(theme.Neutral with { W = 0.25f }), rounding);
        if (frac > 0f)
        {
            dl.AddRectFilled(new Vector2(origin.X, top), new Vector2(origin.X + (barW * frac), top + h),
                             ImGui.GetColorU32(fillCol), rounding);
        }

        if (knob)
        {
            var c = new Vector2(origin.X + (barW * frac), top + (h * 0.5f));
            var r = 5f * scale;
            dl.AddCircleFilled(c, r, ImGui.GetColorU32(fillCol));
            dl.AddCircle(c, r, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f)), 0, 1.5f * scale);
        }
    }

    // "Label: [combo]" on one row. Returns the newly picked index, or null if unchanged.
    internal static int? LabeledCombo(string label, string id, string[] options, int current)
    {
        int? picked = null;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        if (!ImGui.BeginCombo(id, options[current])) return null;
        for (var i = 0; i < options.Length; i++)
        {
            var selected = i == current;
            if (ImGui.Selectable(options[i], selected) && !selected)
                picked = i;
        }

        ImGui.EndCombo();
        return picked;
    }

    // Icon button with a hover tooltip
    internal static bool IconButton(string id, FontAwesomeIcon icon, string tooltip)
    {
        var pressed = ImGuiComponents.IconButton(id, icon);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        return pressed;
    }

    private static readonly Lazy<string> LogoPath = new(() => Path.Combine(
                                                                Plugin.PluginInterface.AssemblyLocation.DirectoryName!,
                                                                "images", "icon-small.png"));

    // Frame-height button showing the Pulsar logo. Falls back to an icon until the texture loads.
    internal static bool LogoButton(string id, string tooltip)
    {
        using var idScope = ImRaii.PushId(id);
        bool pressed;
        if (Plugin.TextureProvider.GetFromFile(LogoPath.Value).GetWrapOrDefault() is { } logo)
        {
            var pad = MathF.Round(2f * ImGuiHelpers.GlobalScale);
            var side = ImGui.GetFrameHeight() - (pad * 2f);
            pressed = ImGui.ImageButton(logo.Handle, new Vector2(side), Vector2.Zero, Vector2.One, (int)pad);
        }
        else
            pressed = ImGuiComponents.IconButton("logo", FontAwesomeIcon.ExternalLinkAlt);

        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        return pressed;
    }

    internal static string Ellipsize(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || ImGui.CalcTextSize(text).X <= maxWidth)
            return text;

        const string ellipsis = "...";
        var ellipsisW = ImGui.CalcTextSize(ellipsis).X;
        var limit = maxWidth - ellipsisW;
        if (limit <= 0f) return ellipsis;

        // Binary search the longest fitting prefix (O(log N) CalcTextSize calls instead of O(N))
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >> 1;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid)).X <= limit)
                lo = mid;
            else
                hi = mid - 1;
        }

        // Avoid splitting a UTF-16 surrogate pair in half
        if (lo > 0 && char.IsHighSurrogate(text[lo - 1]))
            lo--;

        return lo <= 0 ? ellipsis : string.Concat(text.AsSpan(0, lo), ellipsis);
    }

    // Centered header flanked by HRs (e.g. "---- SOURCE ----").
    internal static void SectionHeader(UiTheme theme, string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(3f);

        Vector2 size;
        using (theme.HeaderFont.Push())
        {
            size = ImGui.CalcTextSize(text);
        }

        var origin = ImGui.GetCursorScreenPos();
        var avail = UiWidgets.AvailX();
        var midY = origin.Y + (size.Y * 0.5f);
        var centerX = origin.X + (avail * 0.5f);
        var half = (size.X * 0.5f) + (10f * scale);
        var col = ImGui.GetColorU32(theme.Neutral with { W = 0.35f });
        var dl = ImGui.GetWindowDrawList();
        dl.AddLine(new Vector2(origin.X, midY), new Vector2(centerX - half, midY), col, 1f * scale);
        dl.AddLine(new Vector2(centerX + half, midY), new Vector2(origin.X + avail, midY), col, 1f * scale);

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ((avail - size.X) * 0.5f));
        using (theme.HeaderFont.Push())
        {
            ImGui.TextUnformatted(text);
        }

        ImGuiHelpers.ScaledDummy(2f);
    }

    // Use a cubic taper (same as PulseAudio on Linux, fwiw) for the volume slider.
    internal static float SliderToAmplitude(float pos) => pos * pos * pos;

    // We use linear amplitude in the app itself; the cubic taper is only UI-side.
    internal static float AmplitudeToSlider(float amp) => MathF.Cbrt(amp);

    internal static FaderResult Fader(
        UiTheme theme, string id, string label, ref float value, bool muted, bool enabled = true, float? labelWidth = null,
        string? sliderTooltip = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var idScope = ImRaii.PushId(id);
        using var disabled = ImRaii.Disabled(!enabled);

        var rowY = ImGui.GetCursorPosY();
        var labelW = labelWidth ?? 96f * scale;
        var pctW = 38f * scale;
        var muteW = ImGui.GetFrameHeight();
        var sp = ImGui.GetStyle().ItemSpacing.X;
        var avail = UiWidgets.AvailX();
        var sliderW = MathF.Max(60f * scale, avail - labelW - pctW - muteW - (sp * 2f));

        ImGui.SetCursorPosY(rowY + (2f * scale));
        ImGui.TextColored(enabled ? theme.TextSecondary : theme.TextMuted, Ellipsize(label, labelW - (6f * scale)));

        ImGui.SameLine(labelW);
        ImGui.SetCursorPosY(rowY);
        var pos = AmplitudeToSlider(value);
        var fillOverride = muted ? theme.TextMuted : (Vector4?)null;
        var sl = UiWidgets.SlimSlider(theme, $"fader_{id}", ref pos, 0f, 1f, sliderW, enabled, fillOverride);
        if (sl.Changed) value = SliderToAmplitude(pos);
        if (sliderTooltip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(sliderTooltip);

        ImGui.SameLine(0f, sp * 0.75f);
        ImGui.SetCursorPosY(rowY + (2f * scale));
        var pctText = muted ? L.T("Mute", "静音") : $"{pos * 100f:0}%";
        var pctTextW = ImGui.CalcTextSize(pctText).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, pctW - pctTextW - (4f * scale)));
        ImGui.TextColored(muted ? theme.Danger : theme.TextPrimary, pctText);

        ImGui.SameLine(0f, sp * 0.75f);
        ImGui.SetCursorPosY(rowY - (1f * scale));
        var muteToggled = IconButton("mute", muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp,
                                     muted ? L.T("Unmute", "取消静音") : L.T("Mute", "静音"));

        return new FaderResult(sl.Changed, sl.Deactivated, muteToggled);
    }
}
