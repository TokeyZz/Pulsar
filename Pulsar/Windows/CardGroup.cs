using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Pulsar.Windows;

/// <summary>
/// One option in a CardGroup. Accent is used if it's the current selection. Trailing is a right-aligned
/// label. Note is a short tag drawn after the label.
/// </summary>
internal readonly record struct CardOption(
    string Label,
    string Description,
    Vector4 Accent,
    string? Trailing = null,
    string? Tooltip = null,
    string? Note = null);

/// <summary>
/// Vertical stack of radio card buttons styled with the active <see cref="UiTheme"/>.
/// </summary>
internal static class CardGroup
{
    /// <summary>Draws the stack. Returns the newly-clicked index, or -1 if nothing changed this frame.</summary>
    public static int Draw(UiTheme theme, string id, ReadOnlySpan<CardOption> options, int selectedIndex, float width)
    {
        const float padX = 14f, padY = 10f, gap = 7f, rounding = 9f, dotRadius = 5f, dotGap = 10f, labelDescGap = 3f;

        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var startX = ImGui.GetCursorPosX();
        var result = -1;

        using var idScope = ImRaii.PushId(id);

        for (var i = 0; i < options.Length; i++)
        {
            if (i > 0) ImGui.Dummy(new Vector2(0f, gap * scale));
            ImGui.SetCursorPosX(startX);

            var opt = options[i];
            var selected = i == selectedIndex;

            var pX = padX * scale;
            var pY = padY * scale;
            var dotR = dotRadius * scale;
            var textStartX = (dotR * 2f) + (dotGap * scale);
            var contentW = MathF.Max(1f, width - (pX * 2f) - textStartX);
            var lineH = ImGui.GetTextLineHeight();

            var trailing = opt.Trailing ?? string.Empty;
            var trailingW = trailing.Length > 0 ? ImGui.CalcTextSize(trailing).X : 0f;
            var note = opt.Note ?? string.Empty;
            var noteW = note.Length > 0 ? ImGui.CalcTextSize(note).X + (gap * scale) : 0f;
            var labelMaxW = MathF.Max(1f, contentW - (trailingW > 0f ? trailingW + (gap * scale) : 0f));
            var label = UiUtil.Ellipsize(opt.Label, MathF.Max(1f, labelMaxW - noteW));
            var desc = UiUtil.Ellipsize(opt.Description, contentW);

            var cardH = (pY * 2f) + lineH + (labelDescGap * scale) + lineH;

            if (ImGui.InvisibleButton($"##card{i}", new Vector2(width, cardH)) && !selected)
                result = i;

            var hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (hovered && opt.Tooltip is { Length: > 0 } tip)
                ImGui.SetTooltip(tip);

            var hovT = UiWidgets.Smooth($"cg_hov_{id}_{i}", hovered ? 1f : 0f, 16f);
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var afterCursor = ImGui.GetCursorPos();
            var round = rounding * scale;

            // Surface
            var bg = selected
                         ? UiWidgets.Lerp(theme.CardBgAlt, opt.Accent, 0.11f)
                         : UiWidgets.Lerp(theme.CardBgAlt, theme.ControlHover, 0.35f * hovT);
            drawList.AddRectFilled(min, max, UiWidgets.Col(bg), round);

            // Subtle left accent indicator bar when selected
            if (selected)
            {
                drawList.AddRectFilled(
                    new Vector2(min.X + (3f * scale), min.Y + (9f * scale)),
                    new Vector2(min.X + (6f * scale), max.Y - (9f * scale)),
                    UiWidgets.Col(opt.Accent),
                    2f * scale);
            }

            var border = selected
                             ? opt.Accent with { W = 0.65f + (0.25f * hovT) }
                             : UiWidgets.Lerp(theme.CardBorder, theme.CardBorderHover, hovT);
            drawList.AddRect(min, max, UiWidgets.Col(border), round, ImDrawFlags.None, selected ? 1.25f * scale : 1f);

            var dotCenter = new Vector2(min.X + pX + dotR, min.Y + pY + (lineH * 0.5f));
            if (selected)
            {
                drawList.AddCircleFilled(dotCenter, dotR + (2.5f * scale), UiWidgets.Col(opt.Accent with { W = 0.22f }), 16);
                drawList.AddCircleFilled(dotCenter, dotR, UiWidgets.Col(opt.Accent), 16);
            }
            else
            {
                drawList.AddCircle(dotCenter, dotR, UiWidgets.Col(theme.TextMuted with { W = 0.55f + (0.25f * hovT) }), 16, 1.5f * scale);
            }

            var labelPos = new Vector2(min.X + pX + textStartX, min.Y + pY);
            drawList.AddText(labelPos, UiWidgets.Col(selected ? theme.TextPrimary : theme.TextSecondary), label);

            if (note.Length > 0)
            {
                var notePos = new Vector2(labelPos.X + ImGui.CalcTextSize(label).X + (gap * scale), labelPos.Y);
                drawList.AddText(notePos, UiWidgets.Col(opt.Accent), note);
            }

            if (trailingW > 0f)
            {
                var trailPos = new Vector2(max.X - pX - trailingW, labelPos.Y);
                drawList.AddText(trailPos, UiWidgets.Col(selected ? theme.TextSecondary : theme.TextMuted), trailing);
            }

            var descPos = new Vector2(labelPos.X, labelPos.Y + lineH + (labelDescGap * scale));
            drawList.AddText(descPos, UiWidgets.Col(selected ? theme.TextSecondary : theme.TextMuted), desc);

            ImGui.SetCursorPos(afterCursor);
        }

        return result;
    }
}
