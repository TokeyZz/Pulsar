using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility;

namespace Pulsar.Windows;

/// <summary>
/// Hidden Spring Festival (Chinese New Year) seasonal theme.
/// Activates automatically during Lunar Dec 28 – Jan 15 when <see cref="Configuration.EnableSeasonalTheme"/>
/// is enabled (its toggle in Settings is also only visible during that window).
/// </summary>
internal static class FestiveTheme
{
    private static readonly ChineseLunisolarCalendar LunarCalendar = new();

    // Cached per-day lunar window check (computed at most once per calendar day).
    private static long cachedDayTicks = long.MinValue;
    private static bool cachedInWindow;
    private static int cachedFestivalYear;

    // Frame-level cached evaluation so MainWindow + ListeningBar + BroadcastBar share 1 check per frame.
    private static int lastEvalFrame = -1;
    private static bool lastEvalActive;
    private static float blend;

    // Precomputed lookup tables & geometry caches to eliminate per-frame Sin/Cos/Pow/FindGlyph overhead.
    private readonly record struct SnowFlakeSeed(float BaseX, float BaseY, float Speed, float SwayFreq, float SwayPhase, float SwayAmp, float Radius, float Alpha);
    private sealed class SnowCapMesh
    {
        public float Width;
        public float Thickness;
        public float LobeSpan;
        public float[] RelX = [];
        public float[] TopRelY = [];
        public float[] BotRelY = [];
        public int[] DropIndices = [];
        public float[] DropRadii = [];
    }

    private static readonly Vector2[] UnitCircle18 = BuildUnitCircle(18);
    private static readonly float[] PillowSin8 = BuildHalfSinTable(8);
    private static readonly SnowFlakeSeed[] SnowSeeds = BuildSnowSeeds(32);
    private static readonly Dictionary<int, SnowCapMesh> SnowCapCache = new(8);
    private static nint cachedFuFontAddr;
    private static float cachedFuBaseSize;
    private static Vector2 cachedFuGlyphCenter;

    internal static float Blend => blend;

    internal static void ResetSessionState()
    {
        lastEvalFrame = -1;
        lastEvalActive = false;
        blend = 0f;
        cachedFuFontAddr = 0;
        cachedFuBaseSize = 0f;
        SnowCapCache.Clear();
    }

    /// <summary>
    /// Imperial crimson-and-gold studio palette ("朱砂鎏金 · 瑞雪迎春").
    /// </summary>
    internal static readonly UiPalette Palette = new(
        FollowDalamud: false,
        WindowBg: Hex(0x1D0A0E, 0.97f),
        TitleBg: Hex(0x280D12, 0.98f),
        CardBg: Hex(0x2B1015, 0.96f),
        CardBgAlt: Hex(0x200B0F, 0.95f),
        CardBorder: new Vector4(0.96f, 0.78f, 0.38f, 0.25f),
        CardBorderHover: new Vector4(0.99f, 0.84f, 0.46f, 0.54f),
        ControlBg: Hex(0x3B171D, 1f),
        ControlHover: Hex(0x4B1E25, 1f),
        ControlActive: Hex(0x5E262E, 1f),
        TextPrimary: Hex(0xFFF6EA, 1f),
        TextSecondary: Hex(0xE2C4B0, 1f),
        TextMuted: Hex(0xA68077, 1f),
        Accent: Hex(0xF2BE4F, 1f),
        AccentBright: Hex(0xFFDA7A, 1f),
        Success: Hex(0x4CD495, 1f),
        Warning: Hex(0xF6A640, 1f),
        Danger: Hex(0xE6453E, 1f),
        Info: Hex(0x8CD4FA, 1f),
        QueueAccent: Hex(0xF29F67, 1f),
        BarBg: Hex(0x200A0E, 0.94f));

    internal static readonly Vector4 ImperialRed = Hex(0xC91F24, 1f);
    internal static readonly Vector4 ImperialRedDeep = Hex(0x8F1218, 1f);
    internal static readonly Vector4 ImperialGold = Hex(0xF6C95E, 1f);
    internal static readonly Vector4 ImperialGoldBright = Hex(0xFFE69A, 1f);
    internal static readonly Vector4 SnowPure = new(0.98f, 0.99f, 1.00f, 1f);
    internal static readonly Vector4 SnowShadow = new(0.76f, 0.86f, 0.96f, 1f);

    /// <summary>
    /// Returns true if today falls within Lunar Dec 28 – Lunar Jan 15 (inclusive),
    /// automatically handling 12/13-month lunar leap years and 29/30-day twelfth months.
    /// </summary>
    internal static bool IsInSpringFestivalWindow()
    {
        var today = DateTime.Today;
        if (today.Ticks == cachedDayTicks)
            return cachedInWindow;

        var inWindow = false;
        var festivalYear = 0;
        try
        {
            if (today >= LunarCalendar.MinSupportedDateTime && today <= LunarCalendar.MaxSupportedDateTime)
            {
                var lunarYear = LunarCalendar.GetYear(today);
                var lunarMonth = LunarCalendar.GetMonth(today);
                var lunarDay = LunarCalendar.GetDayOfMonth(today);
                var leapMonth = LunarCalendar.GetLeapMonth(lunarYear);
                var lastMonth = LunarCalendar.GetMonthsInYear(lunarYear);

                // Month 1 is always 正月; lastMonth is always 腊月 (even in leap years where lastMonth == 13).
                var isLeapMonth = leapMonth > 0 && lunarMonth == leapMonth;
                var inNewYearStart = !isLeapMonth && lunarMonth == 1 && lunarDay <= 15;
                var inEveWindow = !isLeapMonth && lunarMonth == lastMonth && lunarDay >= 28;
                inWindow = inNewYearStart || inEveWindow;
                if (inNewYearStart) festivalYear = lunarYear;
                else if (inEveWindow) festivalYear = lunarYear + 1;
            }
        }
        catch
        {
            inWindow = false;
            festivalYear = 0;
        }

        cachedDayTicks = today.Ticks;
        cachedInWindow = inWindow;
        cachedFestivalYear = festivalYear;
        return inWindow;
    }

    /// <summary>
    /// Whether the seasonal theme toggle should be shown in Settings (strictly only during the Spring Festival window).
    /// </summary>
    internal static bool ShouldShowConfigToggle() => IsInSpringFestivalWindow();

    /// <summary>
    /// Evaluates once per ImGui frame whether the Spring Festival theme should be active,
    /// advances its smooth fade weight, and synchronizes <paramref name="theme"/>.
    /// </summary>
    internal static void SyncFrame(Plugin plugin, UiTheme theme)
    {
        var frame = ImGui.GetFrameCount();
        if (frame != lastEvalFrame)
        {
            lastEvalFrame = frame;
            lastEvalActive = plugin.Configuration.EnableSeasonalTheme && IsInSpringFestivalWindow();

            var target = lastEvalActive ? 1f : 0f;
            if (blend != target)
            {
                var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.05f);
                blend += (target - blend) * (1f - MathF.Exp(-3.4f * dt));
                if (MathF.Abs(target - blend) < 0.002f) blend = target;
            }
        }

        theme.SetFestiveOverride(blend > 0.02f, blend);
    }

    /// <summary>
    /// Fires the one-time-per-Spring-Festival greeting toast the very first time the seasonal theme
    /// takes effect in-game (waiting until the player is logged in and not in a loading/cutscene screen).
    /// </summary>
    internal static void TryTriggerFirstGreeting(Plugin plugin, UiTheme theme)
    {
        var cfg = plugin.Configuration;
        if (!cfg.EnableSeasonalTheme || !IsInSpringFestivalWindow())
            return;

        var festivalYear = cachedFestivalYear;
        if (festivalYear <= 0 || cfg.LastSeasonalGreetingYear == festivalYear)
            return;

        // Wait until the character is actually in-world and not on a loading/cutscene/GPose screen.
        if (Plugin.ObjectTable?.LocalPlayer is null) return;
        if (Plugin.Condition is { } cond &&
            (cond[ConditionFlag.BetweenAreas] ||
             cond[ConditionFlag.BetweenAreas51] ||
             cond[ConditionFlag.WatchingCutscene] ||
             cond[ConditionFlag.WatchingCutscene78] ||
             cond[ConditionFlag.OccupiedInCutSceneEvent]))
            return;
        if (cfg.HideControlBarsInGpose && Plugin.ClientState?.IsGPosing == true)
            return;

        cfg.LastSeasonalGreetingYear = festivalYear;
        cfg.Save();

        // Prime festive blend so the greeting toast enters already dressed in the Spring Festival theme.
        blend = 1f;
        lastEvalActive = true;
        theme.SetFestiveOverride(true, 1f);
        plugin.ToastOverlay.Enqueue(
            ToastKind.Info,
            L.T("Happy Lunar New Year", "新春快乐"),
            L.T("Spring Festival theme is now active", "春节主题已生效"),
            durationSec: 6.5f);
    }

    // =========================================================================
    // Main Window Festive Overlays (Snowy Eaves, Gentle Snowfall, Lantern & 福)
    // =========================================================================

    /// <summary>
    /// Paints ambient warm crimson-gold glow and gently drifting snowflakes behind/within the MainWindow.
    /// Call early inside MainWindow.Draw().
    /// </summary>
    internal static void DrawMainWindowBackdrop(Vector2 winMin, Vector2 winSize)
    {
        var a = blend;
        if (a <= 0.01f) return;

        var dl = ImGui.GetWindowDrawList();
        var s = ImGuiHelpers.GlobalScale;
        var winMax = winMin + winSize;
        var rounding = 12f * s;

        // Warm festive crimson-gold top wash inside window
        var washH = MathF.Min(winSize.Y * 0.42f, 210f * s);
        UiWidgets.AddRoundedRectGradient(
            dl,
            winMin,
            new Vector2(winMax.X, winMin.Y + washH),
            ImperialRed with { W = 0.24f * a },
            ImperialGold with { W = 0.14f * a },
            Vector4.Zero,
            Vector4.Zero,
            rounding,
            ImDrawFlags.RoundCornersTop);

        // Gentle falling snowflakes clipped strictly to the window bounds
        DrawFallingSnow(dl, winMin, winMax, count: 26, alpha: 0.72f * a, speedScale: 1.0f, seedOffset: 11);
    }

    /// <summary>
    /// Paints lush snowdrifts along the top edge, a golden festive rim, a hanging Chinese lantern (top-left),
    /// and a traditional crimson-and-gold diamond「福」medallion with swaying tassel (top-right).
    /// Uses PushClipRectFullScreen on the window's own DrawList so ornaments slightly drape over the eaves
    /// while still respecting normal window z-ordering.
    /// </summary>
    internal static void DrawMainWindowOrnaments(UiTheme theme, Vector2 winMin, Vector2 winSize)
    {
        var a = blend;
        if (a <= 0.01f) return;

        var dl = ImGui.GetWindowDrawList();
        var s = ImGuiHelpers.GlobalScale;
        var winMax = winMin + winSize;
        var time = (float)ImGui.GetTime();

        dl.PushClipRectFullScreen();
        try
        {
            // 1. Subtle gold festive outer border shimmer
            dl.AddRect(winMin, winMax,
                       UiWidgets.Col(ImperialGold with { W = 0.42f * a }),
                       12f * s, ImDrawFlags.None, 1.3f * s);

            // 2. Plush snowcap draped across the top roofline of the window
            DrawSnowCap(dl, winMin.X + (10f * s), winMax.X - (10f * s), winMin.Y + (0.5f * s),
                        thickness: 8.5f * s, lobeSpan: 44f * s, alpha: a, seed: 3, drawIcicles: true);

            // 3. Soft miniature snow pillows resting on the bottom corners
            DrawCornerSnowPillow(dl, new Vector2(winMin.X + (26f * s), winMax.Y - (1f * s)), 24f * s, 4.5f * s, a * 0.78f);
            DrawCornerSnowPillow(dl, new Vector2(winMax.X - (26f * s), winMax.Y - (1f * s)), 24f * s, 4.5f * s, a * 0.78f);

            // 4. Hanging miniature red lantern gracefully swaying on the upper-left outer eave
            var leftAnchor = new Vector2(winMin.X - (1f * s), winMin.Y + (22f * s));
            DrawLantern(dl, leftAnchor, radius: 11.5f * s, time: time, phase: 0.4f, alpha: a);

            // 5. Traditional Chinese diamond「福」medallion hanging on the upper-right outer eave
            var rightAnchor = new Vector2(winMax.X + (1f * s), winMin.Y + (24f * s));
            DrawFuMedallion(dl, theme, rightAnchor, halfDiag: 17f * s, time: time, alpha: a, withTassel: true);
        }
        finally
        {
            dl.PopClipRect();
        }
    }

    // =========================================================================
    // Floating Control Bar Festive Overlays (all 4 archetypes supported!)
    // =========================================================================

    /// <summary>
    /// Paints warm crimson-gold festive wash & gentle snow inside the floating bar vessel.
    /// </summary>
    internal static void DrawControlBarBackdrop(
        ImDrawListPtr dl, Vector2 min, Vector2 max, float rounding, float vesselAlpha)
    {
        var a = blend * vesselAlpha;
        if (a <= 0.01f) return;

        // Soft festive red-to-gold rim glow following exact capsule rounding
        UiWidgets.AddRoundedRectGradient(
            dl,
            min,
            max,
            ImperialRed with { W = 0.28f * a },
            ImperialGold with { W = 0.16f * a },
            ImperialRedDeep with { W = 0.18f * a },
            ImperialRed with { W = 0.22f * a },
            rounding);

        // Soft drifting snow clipped inside the bar
        DrawFallingSnow(dl, min, max, count: 14, alpha: 0.65f * a, speedScale: 0.78f, seedOffset: 73);
    }

    /// <summary>
    /// Paints crisp miniature snowcap along the top of the floating bar + outer-edge lantern &「福」badge.
    /// Never obscures album art, song title, lyrics, or action buttons!
    /// </summary>
    internal static void DrawControlBarOrnaments(
        UiTheme theme, Vector2 winMin, Vector2 winSize, float rounding, ControlBarStyle style, float vesselAlpha)
    {
        var a = blend * (style == ControlBarStyle.UltraCompact ? MathF.Max(0.42f, vesselAlpha) : 1f);
        if (a <= 0.01f) return;

        var dl = ImGui.GetWindowDrawList();
        var s = ImGuiHelpers.GlobalScale;
        var winMax = winMin + winSize;
        var time = (float)ImGui.GetTime();

        dl.PushClipRectFullScreen();
        try
        {
            // Snowcap along the flat top segment of the bar (respects pill rounding)
            var inset = MathF.Min(rounding * 0.72f + (4f * s), winSize.X * 0.18f);
            if (winSize.X - (inset * 2f) > 36f * s)
            {
                var thick = style == ControlBarStyle.UltraCompact ? 4.5f * s : 6.2f * s;
                DrawSnowCap(dl, winMin.X + inset, winMax.X - inset, winMin.Y + (0.5f * s),
                            thickness: thick, lobeSpan: 34f * s, alpha: a * 0.96f, seed: 19, drawIcicles: false);
            }

            // Compact diamond「福」charm hanging gently off the right outer edge
            var fuDiag = style == ControlBarStyle.MiniPlayer ? 13.5f * s : 11.5f * s;
            var fuAnchor = new Vector2(winMax.X + (fuDiag * 0.55f), winMin.Y + (winSize.Y * 0.34f));
            DrawFuMedallion(dl, theme, fuAnchor, halfDiag: fuDiag, time: time, alpha: a, withTassel: style == ControlBarStyle.MiniPlayer);

            // Compact glowing red lantern hanging off the left outer edge (for framed archetypes)
            if (style != ControlBarStyle.UltraCompact)
            {
                var lRad = style == ControlBarStyle.MiniPlayer ? 8.2f * s : 6.8f * s;
                var lAnchor = new Vector2(winMin.X - (lRad * 0.72f), winMin.Y + (winSize.Y * 0.24f));
                DrawLantern(dl, lAnchor, radius: lRad, time: time, phase: 1.7f, alpha: a);
            }
        }
        finally
        {
            dl.PopClipRect();
        }
    }

    // =========================================================================
    // Corner Toast Notification Festive Overlays
    // =========================================================================

    /// <summary>
    /// Paints festive crimson-gold wash & drifting snowflakes inside a bottom-right toast card.
    /// </summary>
    internal static void DrawToastBackdrop(
        ImDrawListPtr dl, Vector2 min, Vector2 max, float rounding, float toastAlpha, int seed)
    {
        var a = blend * toastAlpha;
        if (a <= 0.01f) return;

        UiWidgets.AddRoundedRectGradient(
            dl,
            min,
            max,
            ImperialRed with { W = 0.30f * a },
            ImperialGold with { W = 0.16f * a },
            ImperialRedDeep with { W = 0.14f * a },
            ImperialRed with { W = 0.22f * a },
            rounding);

        DrawFallingSnow(dl, min, max, count: 10, alpha: 0.65f * a, speedScale: 0.72f, seedOffset: 131 + (seed * 17));
    }

    /// <summary>
    /// Paints a plush miniature snowcap along the top edge and a swaying diamond「福」charm on the top-right corner
    /// of a bottom-right toast card.
    /// </summary>
    internal static void DrawToastOrnaments(
        ImDrawListPtr dl, UiTheme theme, Vector2 min, Vector2 max, float rounding, float toastAlpha, int seed)
    {
        var a = blend * toastAlpha;
        if (a <= 0.01f) return;

        var s = ImGuiHelpers.GlobalScale;
        var time = (float)ImGui.GetTime();

        // Gilded outer rim shimmer
        dl.AddRect(min, max, UiWidgets.Col(ImperialGold with { W = 0.56f * a }), rounding, ImDrawFlags.None, 1.25f * s);

        // Plush miniature snowcap along the top edge (leaves room for the top-right「福」medallion)
        var snowX0 = min.X + (8f * s);
        var snowX1 = max.X - (24f * s);
        if (snowX1 - snowX0 > 32f * s)
        {
            DrawSnowCap(dl, snowX0, snowX1, min.Y + (0.5f * s),
                        thickness: 5.8f * s, lobeSpan: 34f * s, alpha: a * 0.96f, seed: 41 + (seed & 3), drawIcicles: false);
        }

        // Miniature diamond「福」charm nestled on the upper-right corner of the toast
        var fuCenter = new Vector2(max.X - (4f * s), min.Y + (4f * s));
        DrawFuMedallion(dl, theme, fuCenter, halfDiag: 11.5f * s, time: time + (seed * 0.7f), alpha: a, withTassel: false);
    }

    // =========================================================================
    // Procedural Vector Snow, Lantern &「福」Medallion Primitives (Zero Heap Alloc)
    // =========================================================================

    private static void DrawSnowCap(
        ImDrawListPtr dl,
        float x0,
        float x1,
        float topY,
        float thickness,
        float lobeSpan,
        float alpha,
        int seed,
        bool drawIcicles)
    {
        var width = x1 - x0;
        if (width <= 12f) return;

        var s = ImGuiHelpers.GlobalScale;
        var mesh = GetOrBuildSnowCapMesh(seed, width, thickness, lobeSpan, s, drawIcicles);
        var count = mesh.RelX.Length;
        if (count < 2) return;

        var styleAlpha = ImGui.GetStyle().Alpha;
        var shadowCol = UiWidgets.PackColorU32(SnowShadow, 0.52f * alpha * styleAlpha);
        var snowCol = UiWidgets.PackColorU32(SnowPure, 0.95f * alpha * styleAlpha);
        var highlightCol = UiWidgets.PackColorU32(Vector4.One, 0.98f * alpha * styleAlpha);
        var shadowDy = 1.4f * s;

        Span<Vector2> topPts = stackalloc Vector2[count];
        var relX = mesh.RelX;
        var topRelY = mesh.TopRelY;
        var botRelY = mesh.BotRelY;

        var prevTop = new Vector2(x0 + relX[0], topY + topRelY[0]);
        var prevBot = new Vector2(x0 + relX[0], topY + botRelY[0]);
        topPts[0] = prevTop;

        for (var i = 1; i < count; i++)
        {
            var curX = x0 + relX[i];
            var curTop = new Vector2(curX, topY + topRelY[i]);
            var curBot = new Vector2(curX, topY + botRelY[i]);
            topPts[i] = curTop;

            dl.AddQuadFilled(prevTop, curTop,
                             new Vector2(curBot.X, curBot.Y + shadowDy),
                             new Vector2(prevBot.X, prevBot.Y + shadowDy), shadowCol);
            dl.AddQuadFilled(prevTop, curTop, curBot, prevBot, snowCol);

            prevTop = curTop;
            prevBot = curBot;
        }

        // Crisp sunlit snow crest highlight along the upper ridge
        dl.AddPolyline(ref topPts[0], count, highlightCol, ImDrawFlags.None, 1.1f * s);

        // Delicate snow-beads / frost droplets hanging softly along a few crests
        if (drawIcicles && mesh.DropIndices.Length > 0)
        {
            var indices = mesh.DropIndices;
            var radii = mesh.DropRadii;
            for (var k = 0; k < indices.Length; k++)
            {
                var idx = indices[k];
                var r = radii[k];
                dl.AddCircleFilled(new Vector2(x0 + relX[idx], topY + botRelY[idx] + (r * 0.55f)), r, snowCol, 8);
            }
        }
    }

    private static SnowCapMesh GetOrBuildSnowCapMesh(
        int seed, float width, float thickness, float lobeSpan, float scale, bool drawIcicles)
    {
        if (SnowCapCache.TryGetValue(seed, out var mesh) &&
            MathF.Abs(mesh.Width - width) < 0.75f &&
            MathF.Abs(mesh.Thickness - thickness) < 0.25f &&
            MathF.Abs(mesh.LobeSpan - lobeSpan) < 0.5f)
        {
            return mesh;
        }

        if (SnowCapCache.Count > 16) SnowCapCache.Clear();

        var steps = Math.Clamp((int)MathF.Ceiling(width / (14f * scale)), 8, 30);
        var invSteps = 1f / steps;
        var count = steps + 1;

        var relX = new float[count];
        var topRelY = new float[count];
        var botRelY = new float[count];
        var invLobe = (MathF.PI * 2f) / MathF.Max(8f, lobeSpan);
        var seedPhase = seed * 1.13f;

        for (var i = 0; i <= steps; i++)
        {
            var u = i * invSteps;
            var rx = width * u;
            var edgeTaper = MathF.Pow(MathF.Sin(Math.Clamp(u, 0f, 1f) * MathF.PI), 0.42f);

            var phase = (rx * invLobe) + seedPhase;
            var mound = 0.56f + (0.28f * MathF.Sin(phase)) + (0.16f * MathF.Cos((phase * 1.85f) + 0.7f));
            var droop = 0.35f + (0.40f * MathF.Sin((phase * 1.35f) + 2.1f)) + (0.25f * MathF.Sin((phase * 2.7f) + 0.4f));

            relX[i] = rx;
            topRelY[i] = -(thickness * 0.78f * mound * edgeTaper);
            botRelY[i] = thickness * 0.52f * MathF.Max(0.12f, droop) * edgeTaper;
        }

        int[] dropIdx = [];
        float[] dropRad = [];
        if (drawIcicles && width > 120f * scale)
        {
            var dropCount = Math.Clamp((int)(width / (85f * scale)), 3, 6);
            dropIdx = new int[dropCount];
            dropRad = new float[dropCount];
            for (var k = 0; k < dropCount; k++)
            {
                var u = (k + 0.65f) / (dropCount + 0.3f);
                dropIdx[k] = Math.Clamp((int)(u * steps), 1, steps - 1);
                dropRad[k] = (1.6f + ((k % 3) * 0.55f)) * scale;
            }
        }

        mesh = new SnowCapMesh
        {
            Width = width,
            Thickness = thickness,
            LobeSpan = lobeSpan,
            RelX = relX,
            TopRelY = topRelY,
            BotRelY = botRelY,
            DropIndices = dropIdx,
            DropRadii = dropRad,
        };
        SnowCapCache[seed] = mesh;
        return mesh;
    }

    private static void DrawCornerSnowPillow(ImDrawListPtr dl, Vector2 center, float halfW, float height, float alpha)
    {
        var styleAlpha = ImGui.GetStyle().Alpha;
        var shadow = UiWidgets.PackColorU32(SnowShadow, 0.45f * alpha * styleAlpha);
        var snow = UiWidgets.PackColorU32(SnowPure, 0.90f * alpha * styleAlpha);
        var segs = PillowSin8.Length - 1;
        var xStart = center.X - halfW;
        var stepX = (halfW * 2f) / segs;

        var prevTop = new Vector2(xStart, center.Y - (PillowSin8[0] * height));
        for (var i = 1; i <= segs; i++)
        {
            var x = xStart + (i * stepX);
            var curTop = new Vector2(x, center.Y - (PillowSin8[i] * height));
            dl.AddQuadFilled(prevTop, curTop, new Vector2(x, center.Y + 0.8f), new Vector2(prevTop.X, center.Y + 0.8f), shadow);
            dl.AddQuadFilled(prevTop, curTop, new Vector2(x, center.Y), new Vector2(prevTop.X, center.Y), snow);
            prevTop = curTop;
        }
    }

    private static void DrawFallingSnow(
        ImDrawListPtr dl, Vector2 min, Vector2 max, int count, float alpha, float speedScale, int seedOffset)
    {
        var w = max.X - min.X;
        var h = max.Y - min.Y;
        if (w <= 8f || h <= 8f || alpha <= 0.01f) return;

        var s = ImGuiHelpers.GlobalScale;
        var time = (float)ImGui.GetTime();
        var styleAlpha = ImGui.GetStyle().Alpha * alpha;
        var n = Math.Min(count, SnowSeeds.Length);
        var startIdx = Math.Abs(seedOffset) % SnowSeeds.Length;

        dl.PushClipRect(min, max, true);
        for (var i = 0; i < n; i++)
        {
            ref readonly var fl = ref SnowSeeds[(startIdx + i) % SnowSeeds.Length];
            var y = min.Y + (((fl.BaseY * h) + (time * fl.Speed * s * speedScale)) % h);
            var sway = MathF.Sin((time * fl.SwayFreq) + fl.SwayPhase) * fl.SwayAmp * s;
            var x = min.X + (((fl.BaseX * w) + sway + w) % w);
            dl.AddCircleFilled(new Vector2(x, y), fl.Radius * s, UiWidgets.PackColorU32(SnowPure, fl.Alpha * styleAlpha), 6);
        }
        dl.PopClipRect();
    }

    private static void DrawLantern(
        ImDrawListPtr dl, Vector2 anchor, float radius, float time, float phase, float alpha)
    {
        var s = ImGuiHelpers.GlobalScale;
        var styleAlpha = ImGui.GetStyle().Alpha * alpha;
        var sway = MathF.Sin((time * 1.65f) + phase) * 0.09f;
        var (sinSway, cosSway) = MathF.SinCos(sway);
        var stringLen = radius * 0.72f;
        var topCapPos = anchor + new Vector2(sinSway * stringLen, cosSway * stringLen);
        var center = topCapPos + new Vector2(sinSway * radius, cosSway * radius);

        var rx = radius * 1.06f;
        var ry = radius * 0.92f;

        // 1. Hanging gold cord
        dl.AddLine(anchor, topCapPos, UiWidgets.PackColorU32(ImperialGold, 0.85f * styleAlpha), 1.2f * s);

        // 2. Soft warm lantern halo
        var pulse = 0.86f + (0.14f * MathF.Sin((time * 2.8f) + phase));
        dl.AddCircleFilled(center, radius * 1.65f,
                           UiWidgets.PackColorU32(new Vector4(1.0f, 0.36f, 0.16f, 0.22f * pulse), styleAlpha), 16);

        // 3. Plump traditional crimson lantern body (zero-trig precomputed unit-circle ellipses)
        AddEllipseFilled(dl, center, rx, ry, UiWidgets.PackColorU32(ImperialRed, 0.97f * styleAlpha));
        AddEllipseFilled(dl, center, rx * 0.62f, ry * 0.84f,
                         UiWidgets.PackColorU32(new Vector4(0.95f, 0.25f, 0.16f, 0.65f), styleAlpha));
        // Warm golden candle core glow
        dl.AddCircleFilled(center, radius * 0.40f, UiWidgets.PackColorU32(ImperialGoldBright, 0.42f * pulse * styleAlpha), 12);
        // Subtle vertical lantern gold ribs
        AddEllipseStroke(dl, center, rx * 0.56f, ry, UiWidgets.PackColorU32(ImperialGold, 0.42f * styleAlpha), 1f);
        AddEllipseStroke(dl, center, rx, ry, UiWidgets.PackColorU32(ImperialGold, 0.68f * styleAlpha), 1.1f * s);

        // 4. Top & bottom gilt caps
        var capW = radius * 0.56f;
        var capH = MathF.Max(2.2f * s, radius * 0.22f);
        var goldCol = UiWidgets.PackColorU32(ImperialGold, 0.96f * styleAlpha);
        dl.AddRectFilled(
            new Vector2(center.X - capW, center.Y - ry - (capH * 0.55f)),
            new Vector2(center.X + capW, center.Y - ry + (capH * 0.45f)),
            goldCol, 1.5f * s);
        dl.AddRectFilled(
            new Vector2(center.X - capW, center.Y + ry - (capH * 0.45f)),
            new Vector2(center.X + capW, center.Y + ry + (capH * 0.55f)),
            goldCol, 1.5f * s);

        // 5. Tiny delicate snow tuft resting on top of the lantern cap
        dl.AddCircleFilled(new Vector2(center.X, center.Y - ry - (capH * 0.6f)), capW * 0.52f,
                           UiWidgets.PackColorU32(SnowPure, 0.88f * styleAlpha), 8);

        // 6. Swaying golden silk tassel underneath
        var tasselTop = new Vector2(center.X, center.Y + ry + (capH * 0.55f));
        var tasselLen = radius * 0.95f;
        var tSway = MathF.Sin((time * 2.1f) + phase - 0.6f) * (radius * 0.26f);
        var brightGold = UiWidgets.PackColorU32(ImperialGoldBright, 0.72f * styleAlpha);
        dl.AddCircleFilled(tasselTop + new Vector2(0f, 1.5f * s), 1.6f * s, goldCol, 8);
        dl.AddLine(tasselTop, tasselTop + new Vector2(tSway, tasselLen), goldCol, 1.5f * s);
        dl.AddLine(tasselTop + new Vector2(-1f * s, 1.5f * s), tasselTop + new Vector2(tSway - (1.8f * s), tasselLen * 0.92f),
                   brightGold, 1.0f * s);
        dl.AddLine(tasselTop + new Vector2(1f * s, 1.5f * s), tasselTop + new Vector2(tSway + (1.8f * s), tasselLen * 0.92f),
                   brightGold, 1.0f * s);
    }

    /// <summary>
    /// Draws a traditional Chinese crimson-and-gold 45° diamond「福」doufang medallion
    /// with double gilded borders, corner studs, centered gilded calligraphy「福」, and optional swaying tassel.
    /// </summary>
    private static unsafe void DrawFuMedallion(
        ImDrawListPtr dl, UiTheme theme, Vector2 center, float halfDiag, float time, float alpha, bool withTassel)
    {
        var s = ImGuiHelpers.GlobalScale;
        var styleAlpha = ImGui.GetStyle().Alpha * alpha;
        var swayX = MathF.Sin(time * 1.45f) * (1.2f * s);
        var c = new Vector2(center.X + swayX, center.Y);

        var top = new Vector2(c.X, c.Y - halfDiag);
        var right = new Vector2(c.X + halfDiag, c.Y);
        var bottom = new Vector2(c.X, c.Y + halfDiag);
        var left = new Vector2(c.X - halfDiag, c.Y);

        // 1. Subtle golden glow halo behind the「福」plaque
        dl.AddCircleFilled(c, halfDiag * 1.18f, UiWidgets.PackColorU32(ImperialGold, 0.16f * styleAlpha), 16);

        // 2. Drop shadow for tactile floating elevation
        var shadowOff = new Vector2(1.2f * s, 2.0f * s);
        dl.AddQuadFilled(top + shadowOff, right + shadowOff, bottom + shadowOff, left + shadowOff,
                         UiWidgets.PackColorU32(new Vector4(0f, 0f, 0f, 0.42f), styleAlpha));

        // 3. Outer gilt diamond frame + rich imperial crimson lacquer body
        var redBody = UiWidgets.PackColorU32(ImperialRed, 0.98f * styleAlpha);
        dl.AddQuadFilled(top, right, bottom, left, redBody);

        var innerD = halfDiag * 0.80f;
        var iTop = new Vector2(c.X, c.Y - innerD);
        var iRight = new Vector2(c.X + innerD, c.Y);
        var iBottom = new Vector2(c.X, c.Y + innerD);
        var iLeft = new Vector2(c.X - innerD, c.Y);

        var goldEdge = UiWidgets.PackColorU32(ImperialGold, 0.96f * styleAlpha);
        var goldInner = UiWidgets.PackColorU32(ImperialGoldBright, 0.62f * styleAlpha);
        dl.AddQuad(top, right, bottom, left, goldEdge, 1.5f * s);
        dl.AddQuad(iTop, iRight, iBottom, iLeft, goldInner, 1.0f * s);

        // Tiny ornamental gold corner beads
        var studR = MathF.Max(1.2f * s, halfDiag * 0.08f);
        dl.AddCircleFilled(top, studR, goldEdge, 6);
        dl.AddCircleFilled(right, studR, goldEdge, 6);
        dl.AddCircleFilled(bottom, studR, goldEdge, 6);
        dl.AddCircleFilled(left, studR, goldEdge, 6);

        // 4. Crisp gilded「福」character visually dead-centered using LyricFont (cached glyph center)
        var targetFontSize = MathF.Max(10f, MathF.Round(halfDiag * 1.06f));
        using (theme.LyricFont.Push())
        {
            var font = ImGui.GetFont();
            var baseSize = MathF.Max(1f, ImGui.GetFontSize());
            var ratio = targetFontSize / baseSize;
            var fontAddr = (nint)font.Handle;

            const string fuChar = "福";
            if (fontAddr != cachedFuFontAddr || MathF.Abs(baseSize - cachedFuBaseSize) > 0.1f)
            {
                cachedFuFontAddr = fontAddr;
                cachedFuBaseSize = baseSize;
                var glyph = font.FindGlyph((ushort)'福');
                cachedFuGlyphCenter = glyph != null
                                          ? new Vector2((glyph->X0 + glyph->X1) * 0.5f, (glyph->Y0 + glyph->Y1) * 0.5f)
                                          : ImGui.CalcTextSize(fuChar) * 0.5f;
            }

            var textPos = new Vector2(
                MathF.Round(c.X - (cachedFuGlyphCenter.X * ratio)),
                MathF.Round(c.Y - (cachedFuGlyphCenter.Y * ratio)));

            // Embossed dark crimson shadow + gleaming gold foreground
            dl.AddText(font, targetFontSize, textPos + new Vector2(0.8f * s, 1.0f * s),
                       UiWidgets.PackColorU32(ImperialRedDeep, 0.90f * styleAlpha), fuChar);
            dl.AddText(font, targetFontSize, textPos,
                       UiWidgets.PackColorU32(ImperialGoldBright, 0.98f * styleAlpha), fuChar);
        }

        // 5. Miniature snow speck resting on the top point of the diamond
        dl.AddCircleFilled(top - new Vector2(0f, 0.8f * s), MathF.Max(1.8f * s, halfDiag * 0.14f),
                           UiWidgets.PackColorU32(SnowPure, 0.90f * styleAlpha), 6);

        // 6. Optional swaying red-and-gold silk tassel below the「福」medallion
        if (withTassel)
        {
            var tasselLen = halfDiag * 0.95f;
            var tSway = MathF.Sin((time * 2.0f) + 0.5f) * (halfDiag * 0.20f);
            dl.AddCircleFilled(bottom + new Vector2(0f, 1.6f * s), 2.0f * s, goldEdge, 8);
            dl.AddLine(bottom + new Vector2(0f, 2f * s), bottom + new Vector2(tSway, tasselLen),
                       UiWidgets.PackColorU32(ImperialRed, 0.95f * styleAlpha), 1.8f * s);
            dl.AddLine(bottom + new Vector2(-1.2f * s, 2.5f * s), bottom + new Vector2(tSway - (2.2f * s), tasselLen * 0.92f),
                       goldInner, 1.0f * s);
            dl.AddLine(bottom + new Vector2(1.2f * s, 2.5f * s), bottom + new Vector2(tSway + (2.2f * s), tasselLen * 0.92f),
                       goldInner, 1.0f * s);
        }
    }

    private static void AddEllipseFilled(ImDrawListPtr dl, Vector2 center, float rx, float ry, uint col)
    {
        var unit = UnitCircle18;
        Span<Vector2> pts = stackalloc Vector2[unit.Length];
        for (var i = 0; i < unit.Length; i++)
            pts[i] = new Vector2(center.X + (unit[i].X * rx), center.Y + (unit[i].Y * ry));
        dl.AddConvexPolyFilled(ref pts[0], unit.Length, col);
    }

    private static void AddEllipseStroke(ImDrawListPtr dl, Vector2 center, float rx, float ry, uint col, float thickness)
    {
        var unit = UnitCircle18;
        Span<Vector2> pts = stackalloc Vector2[unit.Length];
        for (var i = 0; i < unit.Length; i++)
            pts[i] = new Vector2(center.X + (unit[i].X * rx), center.Y + (unit[i].Y * ry));
        dl.AddPolyline(ref pts[0], unit.Length, col, ImDrawFlags.Closed, thickness);
    }

    private static Vector2[] BuildUnitCircle(int segs)
    {
        var arr = new Vector2[segs];
        var step = (MathF.PI * 2f) / segs;
        for (var i = 0; i < segs; i++)
        {
            var (sin, cos) = MathF.SinCos(i * step);
            arr[i] = new Vector2(cos, sin);
        }
        return arr;
    }

    private static float[] BuildHalfSinTable(int segs)
    {
        var arr = new float[segs + 1];
        for (var i = 0; i <= segs; i++)
            arr[i] = MathF.Sin(((float)i / segs) * MathF.PI);
        return arr;
    }

    private static SnowFlakeSeed[] BuildSnowSeeds(int count)
    {
        var arr = new SnowFlakeSeed[count];
        for (var i = 0; i < count; i++)
        {
            var h1 = Hash01(i * 37 + 11);
            var h2 = Hash01(i * 73 + 16);
            var h3 = Hash01(i * 109 + 24);
            arr[i] = new SnowFlakeSeed(
                BaseX: h3,
                BaseY: h2,
                Speed: 12f + (h1 * 18f),
                SwayFreq: 0.9f + (h3 * 1.1f),
                SwayPhase: i * 2.3f,
                SwayAmp: 6f + (h1 * 8f),
                Radius: 0.95f + (h1 * 1.55f),
                Alpha: 0.28f + (h2 * 0.56f));
        }
        return arr;
    }

    private static float Hash01(int n)
    {
        unchecked
        {
            uint x = (uint)n;
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return (x & 0x00FFFFFFu) / 16777216f;
        }
    }

    private static Vector4 Hex(uint rgb, float alpha) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);
}
