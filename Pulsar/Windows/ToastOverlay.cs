using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Pulsar.Windows;

internal enum ToastKind
{
    Info,
    Warning,
}

/// <summary>
/// Non-intrusive bottom-right corner toast notification overlay.
/// Automatically inherits the active <see cref="UiTheme"/> studio styling, and seamlessly transforms
/// into the Spring Festival limited look (crimson-gold lacquer, top snowcap, falling snow & diamond「福」charm)
/// whenever <see cref="FestiveTheme"/> is active.
/// Drawn on the viewport foreground DrawList so it never steals game keyboard/mouse focus.
/// </summary>
internal sealed class ToastOverlay(Plugin plugin, UiTheme theme)
{
    private const int MaxVisibleToasts = 3;
    private const float DefaultDurationSec = 4.8f;

    private const ImGuiWindowFlags HitboxFlags =
        ImGuiWindowFlags.NoTitleBar |
        ImGuiWindowFlags.NoResize |
        ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoScrollbar |
        ImGuiWindowFlags.NoScrollWithMouse |
        ImGuiWindowFlags.NoCollapse |
        ImGuiWindowFlags.NoBackground |
        ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoFocusOnAppearing |
        ImGuiWindowFlags.NoBringToFrontOnFocus |
        ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoDocking;

    private sealed class ToastEntry
    {
        public int Seed;
        public string HitWindowName = string.Empty;
        public ToastKind Kind;
        public string Title = string.Empty;
        public string Message = string.Empty;
        public float ElapsedSec;
        public float DurationSec;
        public float EnterT;
        public float CurrentBottomY;
        public bool BottomYInitialized;
        public bool Dismissed;

        // Cached per-toast layout metrics (recomputed only when DPI scale or festive width changes).
        public float CachedScale;
        public bool CachedFestiveTight;
        public float CachedCardH;
        public float CachedTitleH;
        public string CachedTitleShown = string.Empty;
    }

    private readonly ConcurrentQueue<(ToastKind Kind, string Title, string Message, float DurationSec)> pending = new();
    private readonly List<ToastEntry> active = new(4);
    private int nextSeed = 1;

    public void Enqueue(ToastKind kind, string heading, string message, float durationSec = DefaultDurationSec)
    {
        if (!plugin.Configuration.ShowCornerNotifications) return;

        var title = CleanHeading(heading);
        var body = (message ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(body)) return;
        if (string.IsNullOrEmpty(title))
            title = kind == ToastKind.Warning ? L.T("Warning", "提醒") : "Pulsar(EXTRA)";

        pending.Enqueue((kind, title, body, Math.Clamp(durationSec, 2f, 12f)));
    }

    public void Draw()
    {
        FestiveTheme.TryTriggerFirstGreeting(plugin, theme);
        DrainPending();
        if (active.Count == 0) return;

        // Keep theme & seasonal festive state fresh even when MainWindow and ControlBars are closed.
        if (theme.Preset != plugin.Configuration.UiTheme)
            theme.SetPreset(plugin.Configuration.UiTheme);
        FestiveTheme.SyncFrame(plugin, theme);

        // Respect GPose hide setting so screenshots stay completely clean.
        if (plugin.Configuration.HideControlBarsInGpose && Plugin.ClientState?.IsGPosing == true)
            return;

        var s = ImGuiHelpers.GlobalScale;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
        var viewport = ImGui.GetMainViewport();
        var dl = ImGui.GetForegroundDrawList(viewport);

        var cardW = MathF.Round(316f * s);
        var marginR = MathF.Round(22f * s);
        var marginB = MathF.Round(24f * s);
        var gapY = MathF.Round(10f * s);
        var padX = MathF.Round(13f * s);
        var padY = MathF.Round(11f * s);
        var rounding = MathF.Round(11f * s);
        var iconAreaW = MathF.Round(30f * s);
        var textWrapW = MathF.Max(80f * s, cardW - (padX * 2f) - iconAreaW - (8f * s));
        var baseRightX = viewport.Pos.X + viewport.Size.X - marginR;
        var stackBottomY = viewport.Pos.Y + viewport.Size.Y - marginB;
        var festiveBlend = FestiveTheme.Blend;

        // Draw newest toast at the bottom, older toasts smoothly stacked upward.
        for (var i = active.Count - 1; i >= 0; i--)
        {
            var toast = active[i];

            // Cached content height & ellipsized title (0 per-frame text wrapping / string allocations!)
            var festiveTight = festiveBlend > 0.2f;
            if (MathF.Abs(toast.CachedScale - s) > 0.01f || toast.CachedFestiveTight != festiveTight || toast.CachedCardH <= 0f)
            {
                float titleH;
                string titleShown;
                using (theme.HeaderFont.Push())
                {
                    titleH = ImGui.GetTextLineHeight();
                    titleShown = UiUtil.Ellipsize(toast.Title, textWrapW - (festiveTight ? 14f * s : 0f));
                }
                var bodyH = string.IsNullOrEmpty(toast.Message)
                                ? 0f
                                : ImGui.CalcTextSize(toast.Message, false, textWrapW).Y;
                var contentH = titleH + (bodyH > 0f ? (4f * s) + bodyH : 0f);
                toast.CachedScale = s;
                toast.CachedFestiveTight = festiveTight;
                toast.CachedTitleH = titleH;
                toast.CachedTitleShown = titleShown;
                toast.CachedCardH = MathF.Round(MathF.Max(58f * s, contentH + (padY * 2f) + (4f * s)));
            }
            var cardH = toast.CachedCardH;

            if (!toast.BottomYInitialized)
            {
                toast.CurrentBottomY = stackBottomY + (16f * s);
                toast.BottomYInitialized = true;
            }
            else
            {
                toast.CurrentBottomY += (stackBottomY - toast.CurrentBottomY) * (1f - MathF.Exp(-14f * dt));
                if (MathF.Abs(stackBottomY - toast.CurrentBottomY) < 0.25f)
                    toast.CurrentBottomY = stackBottomY;
            }

            // Compute smooth enter / exit envelope
            var remaining = toast.DurationSec - toast.ElapsedSec;
            var exiting = toast.Dismissed || remaining <= 0f;
            var targetEnter = exiting ? 0f : 1f;
            toast.EnterT += (targetEnter - toast.EnterT) * (1f - MathF.Exp(-(exiting ? 14f : 11f) * dt));
            if (MathF.Abs(targetEnter - toast.EnterT) < 0.005f) toast.EnterT = targetEnter;

            var alpha = Math.Clamp(toast.EnterT, 0f, 1f);
            var slideX = (1f - EaseOutCubic(alpha)) * (26f * s);
            var min = new Vector2(MathF.Round(baseRightX - cardW + slideX), MathF.Round(toast.CurrentBottomY - cardH));
            var max = new Vector2(min.X + cardW, min.Y + cardH);

            var hovered = false;
            if (!exiting && alpha > 0.1f)
            {
                var cardSize = max - min;
                ImGui.SetNextWindowPos(min, ImGuiCond.Always);
                ImGui.SetNextWindowSize(cardSize, ImGuiCond.Always);
                using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
                using (ImRaii.PushStyle(ImGuiStyleVar.WindowBorderSize, 0f))
                using (ImRaii.PushStyle(ImGuiStyleVar.WindowMinSize, Vector2.One))
                {
                    if (ImGui.Begin(toast.HitWindowName, HitboxFlags))
                    {
                        if (ImGui.InvisibleButton("##dismiss", cardSize))
                            toast.Dismissed = true;
                        hovered = ImGui.IsItemHovered() || ImGui.IsWindowHovered();
                        if (hovered)
                            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    }
                    ImGui.End();
                }
            }

            if (!hovered && !exiting)
            {
                toast.ElapsedSec += dt;
            }

            if (alpha > 0.01f)
            {
                DrawToastCard(dl, toast, min, max, rounding, padX, padY, iconAreaW, textWrapW, alpha, hovered, festiveBlend);
            }

            stackBottomY -= cardH + gapY;
        }

        // Remove fully faded-out toasts
        for (var i = active.Count - 1; i >= 0; i--)
        {
            var t = active[i];
            if ((t.Dismissed || t.ElapsedSec >= t.DurationSec) && t.EnterT <= 0.01f)
                active.RemoveAt(i);
        }
    }

    private void DrawToastCard(
        ImDrawListPtr dl,
        ToastEntry toast,
        Vector2 min,
        Vector2 max,
        float rounding,
        float padX,
        float padY,
        float iconAreaW,
        float textWrapW,
        float alpha,
        bool hovered,
        float festiveBlend)
    {
        var s = ImGuiHelpers.GlobalScale;
        var accent = toast.Kind == ToastKind.Warning
                         ? theme.Warning
                         : (festiveBlend > 0.05f ? UiWidgets.Lerp(theme.Accent, FestiveTheme.ImperialGold, festiveBlend) : theme.Accent);

        // 1. Soft drop shadow beneath toast card
        dl.AddRectFilled(
            min + new Vector2(0f, 4f * s),
            max + new Vector2(0f, 5f * s),
            ColA(new Vector4(0f, 0f, 0f, 0.40f), alpha),
            rounding + (1f * s));

        // 2. Elevated studio card base matching current UiTheme (or festive crimson-gold palette!)
        var bg = theme.CardBg with { W = MathF.Max(theme.CardBg.W, 0.94f) };
        dl.AddRectFilled(min, max, ColA(bg, alpha), rounding);

        // 3. Soft directional theme wash (or full festive red-gold + drifting snow when seasonal active)
        if (festiveBlend > 0.01f)
        {
            FestiveTheme.DrawToastBackdrop(dl, min, max, rounding, alpha, toast.Seed);
        }

        if (festiveBlend < 0.98f)
        {
            var washA = (1f - festiveBlend) * alpha;
            var washW = MathF.Min((max.X - min.X) * 0.72f, 220f * s);
            UiWidgets.AddRoundedRectGradient(
                dl,
                min,
                new Vector2(min.X + washW, max.Y),
                accent with { W = 0.22f * washA },
                accent with { W = 0f },
                accent with { W = 0f },
                accent with { W = 0.08f * washA },
                rounding,
                ImDrawFlags.RoundCornersLeft);
        }

        // Top specular glass highlight
        dl.PushClipRect(min, new Vector2(max.X, min.Y + (2f * s)), true);
        dl.AddRect(min, max, ColA(new Vector4(1f, 1f, 1f, 0.13f), alpha), rounding, ImDrawFlags.None, 1f * s);
        dl.PopClipRect();

        // Outer border tinted by active theme / hover state
        var borderCol = hovered
                            ? accent with { W = 0.62f }
                            : UiWidgets.Lerp(theme.CardBorder, accent with { W = 0.42f }, 0.55f);
        dl.AddRect(min, max, ColA(borderCol, alpha), rounding, ImDrawFlags.None, 1f * s);

        // Left vertical accent pill bar
        var barInset = 10f * s;
        if ((max.Y - min.Y) > barInset * 2.2f)
        {
            dl.AddRectFilled(
                new Vector2(min.X + (3f * s), min.Y + barInset),
                new Vector2(min.X + (6f * s), max.Y - barInset),
                ColA(accent, alpha),
                2f * s);
        }

        // 4. Left circular icon medallion
        var iconR = 13f * s;
        var iconCenter = new Vector2(min.X + padX + (iconAreaW * 0.5f), min.Y + ((max.Y - min.Y) * 0.5f) - (1f * s));
        dl.AddCircleFilled(iconCenter, iconR, ColA(accent with { W = 0.18f }, alpha), 22);
        dl.AddCircle(iconCenter, iconR, ColA(accent with { W = 0.45f }, alpha), 22, 1f * s);
        var icon = toast.Kind == ToastKind.Warning ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.Music;
        UiWidgets.DrawCenteredIcon(dl, icon, iconCenter, MathF.Round(12.5f * s), ColA(accent, alpha));

        // 5. Title + subtle brand/dismiss hint + wrapped message body
        var textX = min.X + padX + iconAreaW + (8f * s);
        var textY = min.Y + padY;

        using (theme.HeaderFont.Push())
        {
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(textX, textY),
                       ColA(theme.TextPrimary, alpha), toast.CachedTitleShown);
            textY += toast.CachedTitleH + (3f * s);
        }

        if (!string.IsNullOrEmpty(toast.Message))
        {
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(textX, textY),
                       ColA(theme.TextSecondary, alpha), toast.Message, textWrapW);
        }

        // Subtle dismiss cue on hover (leaves room for the top-right「福」medallion when festive is active)
        if (hovered)
        {
            var hint = L.T("Click to dismiss", "点击关闭");
            var hintSz = ImGui.CalcTextSize(hint);
            var rightPad = padX + (festiveBlend > 0.2f ? 16f * s : 0f);
            dl.AddText(new Vector2(max.X - rightPad - hintSz.X, min.Y + padY + (1f * s)),
                       ColA(theme.TextMuted, alpha * 0.85f), hint);
        }

        // 6. Smooth bottom countdown bar
        var frac = Math.Clamp(1f - (toast.ElapsedSec / MathF.Max(0.1f, toast.DurationSec)), 0f, 1f);
        var barH = 2.6f * s;
        var barY = max.Y - barH - (1.5f * s);
        var barX0 = min.X + (rounding * 0.65f);
        var barX1 = max.X - (rounding * 0.65f);
        var barW = MathF.Max(1f, barX1 - barX0);
        dl.AddRectFilled(new Vector2(barX0, barY), new Vector2(barX1, barY + barH),
                         ColA(new Vector4(1f, 1f, 1f, 0.08f), alpha), barH * 0.5f);
        if (frac > 0.005f)
        {
            var fillEnd = barX0 + (barW * frac);
            var barCol = festiveBlend > 0.05f
                             ? UiWidgets.Lerp(accent, FestiveTheme.ImperialGoldBright, festiveBlend * 0.85f)
                             : accent;
            dl.AddRectFilled(new Vector2(barX0, barY), new Vector2(fillEnd, barY + barH),
                             ColA(barCol, alpha * 0.92f), barH * 0.5f);
        }

        // 7. Festive seasonal snowcap & top-right diamond「福」charm when active!
        if (festiveBlend > 0.01f)
        {
            FestiveTheme.DrawToastOrnaments(dl, theme, min, max, rounding, alpha, toast.Seed);
        }
    }

    private void DrainPending()
    {
        while (pending.TryDequeue(out var item))
        {
            // Keep the stack concise; gently dismiss oldest non-dismissed toast if over cap.
            var liveCount = 0;
            for (var i = 0; i < active.Count; i++)
                if (!active[i].Dismissed) liveCount++;
            if (liveCount >= MaxVisibleToasts)
            {
                for (var i = 0; i < active.Count; i++)
                {
                    if (!active[i].Dismissed)
                    {
                        active[i].Dismissed = true;
                        break;
                    }
                }
            }

            var seed = nextSeed++;
            active.Add(new ToastEntry
            {
                Seed = seed,
                HitWindowName = $"##pulsar_toast_hit_{seed}",
                Kind = item.Kind,
                Title = item.Title,
                Message = item.Message,
                DurationSec = item.DurationSec,
            });
        }
    }

    private static string CleanHeading(string? heading)
    {
        if (string.IsNullOrWhiteSpace(heading)) return string.Empty;
        return heading.Trim().TrimEnd(':', '：').Trim();
    }

    private static float EaseOutCubic(float t)
    {
        var inv = 1f - t;
        return 1f - (inv * inv * inv);
    }

    private static uint ColA(Vector4 col, float alpha) =>
        UiWidgets.PackColorU32(col, alpha);
}
