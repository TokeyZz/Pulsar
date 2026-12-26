using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Pulsar.Common.Api;
using Pulsar.Listening;

namespace Pulsar.Windows;

internal sealed class OverheadLyricsOverlay(Plugin plugin, UiTheme theme)
{
    private const float FadeInDurationMs = 180f;

    private ulong lastTargetAddr;
    private long lastLineStartMs;
    private string lastPrimaryRaw = string.Empty;
    private string lastTransRaw = string.Empty;
    private long lastChangeTickMs;

    // Input reference caches to eliminate per-frame Trim() and idle-header string allocations.
    private string? cachedInputLineRef;
    private string cachedInputLineTrimmed = string.Empty;
    private string? cachedInputTransRef;
    private string cachedInputTransTrimmed = string.Empty;
    private string? cachedIdleArtist;
    private string? cachedIdleTitle;
    private string cachedIdleHeader = string.Empty;

    private readonly record struct WordTimingEntry(long StartMs, long DurMs, int CharLen);
    private static string? cachedWordTimingsRaw;
    private static WordTimingEntry[] cachedWordTimings = [];

    private sealed record CachedHorizLine(string Text, float Width, float[] PrefixWidths);

    private sealed class HorizontalLayoutCache
    {
        public string PrimaryRaw = string.Empty;
        public string TransRaw = string.Empty;
        public float PrimarySize;
        public float TransSize;
        public float BaseSize;
        public float MaxLineWidth;
        public CachedHorizLine[] PrimaryLines = [];
        public CachedHorizLine[] TransLines = [];
        public float MaxTextWidth;
        public int TotalWrappedChars;
    }

    private sealed class VerticalLayoutCache
    {
        public string PrimaryRaw = string.Empty;
        public string TransRaw = string.Empty;
        public OverheadLyricLayout Layout;
        public float PrimarySize;
        public float TransSize;
        public float BaseSize;
        public int MaxPrimaryPerCol;
        public int MaxTransPerCol;
        public List<VerticalColumn> LeftPanelCols = [];
        public List<VerticalColumn> RightPanelCols = [];
        public int TotalPrimaryChars;
    }

    private readonly HorizontalLayoutCache horizCache = new();
    private readonly VerticalLayoutCache vertCache = new();

    private sealed record VerticalColumn(
        string Text,
        bool IsTranslation,
        int StartCharIndex,
        float FontSize,
        float StepY,
        float SpaceStepY,
        float ColWidth,
        float TotalHeight,
        float[] CharOffsetsY,
        float[] CharHeights,
        string?[] CharStrings,
        float[] CharWidths);

    public void Draw()
    {
        var cfg = plugin.Configuration;
        if (!cfg.ShowOverheadLyrics) return;
        if (cfg.HideOverheadLyricsInGpose && Plugin.ClientState?.IsGPosing == true) return;

        var localPlayer = Plugin.ObjectTable.LocalPlayer;
        if (localPlayer is null) return;

        if (Plugin.Condition[ConditionFlag.BetweenAreas] ||
            Plugin.Condition[ConditionFlag.BetweenAreas51] ||
            Plugin.Condition[ConditionFlag.WatchingCutscene] ||
            Plugin.Condition[ConditionFlag.WatchingCutscene78] ||
            Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent])
            return;

        var (target, lyric) = ResolveTargetAndLyric(cfg, localPlayer);
        if (target is null || lyric is null) return;

        if (cfg.OverheadLyricsHideWhenPaused && !lyric.IsPlaying)
            return;

        var rawLine = lyric.Line;
        string primaryRaw;
        if (string.IsNullOrEmpty(rawLine))
        {
            primaryRaw = string.Empty;
        }
        else if (ReferenceEquals(rawLine, cachedInputLineRef))
        {
            primaryRaw = cachedInputLineTrimmed;
        }
        else
        {
            cachedInputLineRef = rawLine;
            cachedInputLineTrimmed = rawLine.Trim();
            primaryRaw = cachedInputLineTrimmed;
        }

        string transRaw;
        var rawTrans = cfg.OverheadLyricsShowTranslation ? lyric.Translation : null;
        if (string.IsNullOrEmpty(rawTrans))
        {
            transRaw = string.Empty;
        }
        else if (ReferenceEquals(rawTrans, cachedInputTransRef))
        {
            transRaw = cachedInputTransTrimmed;
        }
        else
        {
            cachedInputTransRef = rawTrans;
            cachedInputTransTrimmed = rawTrans.Trim();
            transRaw = cachedInputTransTrimmed;
        }

        if (string.Equals(transRaw, primaryRaw, StringComparison.Ordinal))
            transRaw = string.Empty;

        var isIdleTrackHeader = false;
        if (string.IsNullOrEmpty(primaryRaw))
        {
            if (!cfg.OverheadLyricsShowTrackWhenIdle || string.IsNullOrWhiteSpace(lyric.TrackTitle))
                return;

            if (!ReferenceEquals(lyric.TrackArtist, cachedIdleArtist) ||
                !ReferenceEquals(lyric.TrackTitle, cachedIdleTitle))
            {
                cachedIdleArtist = lyric.TrackArtist;
                cachedIdleTitle = lyric.TrackTitle;
                cachedIdleHeader = !string.IsNullOrWhiteSpace(lyric.TrackArtist)
                                       ? $"♪ {lyric.TrackArtist} - {lyric.TrackTitle}"
                                       : $"♪ {lyric.TrackTitle}";
            }
            primaryRaw = cachedIdleHeader;
            transRaw = string.Empty;
            isIdleTrackHeader = true;
        }

        var maxDist = cfg.OverheadLyricsMaxDistance;
        if (target.Address != localPlayer.Address &&
            Vector3.DistanceSquared(localPlayer.Position, target.Position) > maxDist * maxDist)
            return;

        var worldAnchor = cfg.OverheadLyricsLayout == OverheadLyricLayout.Overhead
            ? GetNameplateBaseWorldPosition(target)
            : GetBodyCenterWorldPosition(target);

        if (!Plugin.GameGui.WorldToScreen(worldAnchor, out var screenPos))
            return;

        var nowTick = Environment.TickCount64;
        var targetAddr = (ulong)target.Address;
        if (targetAddr != lastTargetAddr ||
            lyric.LineStartMs != lastLineStartMs ||
            !string.Equals(primaryRaw, lastPrimaryRaw, StringComparison.Ordinal) ||
            !string.Equals(transRaw, lastTransRaw, StringComparison.Ordinal))
        {
            lastTargetAddr = targetAddr;
            lastLineStartMs = lyric.LineStartMs;
            lastPrimaryRaw = primaryRaw;
            lastTransRaw = transRaw;
            lastChangeTickMs = nowTick;
        }

        var fade = Math.Clamp((nowTick - lastChangeTickMs) / FadeInDurationMs, 0f, 1f);
        var totalAlpha = Math.Clamp(cfg.OverheadLyricsOpacity, 0.1f, 1f) * fade * (isIdleTrackHeader ? 0.85f : 1f);
        if (totalAlpha <= 0.01f) return;

        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        var drawList = ImGui.GetBackgroundDrawList(viewport);

        using (theme.LyricFont.Push())
        {
            var font = ImGui.GetFont();
            var baseSize = ImGui.GetFontSize();
            if (baseSize <= 0f) return;

            var defaultScaled = baseSize / 2.2f;
            var primarySize = MathF.Max(10f, MathF.Round(defaultScaled * 1.2f * Math.Clamp(cfg.OverheadLyricsFontScale, 0.7f, 2.2f)));
            var transSize = MathF.Max(9f, MathF.Round(primarySize * 0.82f));

            if (cfg.OverheadLyricsLayout == OverheadLyricLayout.Overhead)
            {
                var anchorX = MathF.Round(viewport.Pos.X + screenPos.X);
                var anchorY = MathF.Round(viewport.Pos.Y + screenPos.Y - (cfg.OverheadLyricsScreenOffsetY * scale));
                DrawHorizontalOverhead(drawList, font, baseSize, scale, primarySize, transSize,
                                       anchorX, anchorY, primaryRaw, transRaw, isIdleTrackHeader, lyric, cfg, totalAlpha);
            }
            else
            {
                var centerX = MathF.Round(viewport.Pos.X + screenPos.X);
                var centerY = MathF.Round(viewport.Pos.Y + screenPos.Y - (cfg.OverheadLyricsSideOffsetY * scale));
                DrawVerticalSides(drawList, font, baseSize, scale, viewport.Size.Y, primarySize, transSize,
                                  centerX, centerY, primaryRaw, transRaw, isIdleTrackHeader, lyric, cfg, totalAlpha);
            }
        }
    }

    private void DrawHorizontalOverhead(
        ImDrawListPtr drawList,
        ImFontPtr font,
        float baseSize,
        float scale,
        float primarySize,
        float transSize,
        float anchorX,
        float anchorY,
        string primaryRaw,
        string transRaw,
        bool isIdleTrackHeader,
        LiveLyricSnapshot lyric,
        Configuration cfg,
        float totalAlpha)
    {
        var maxLineWidth = MathF.Round(540f * scale);
        if (!string.Equals(horizCache.PrimaryRaw, primaryRaw, StringComparison.Ordinal) ||
            !string.Equals(horizCache.TransRaw, transRaw, StringComparison.Ordinal) ||
            MathF.Abs(horizCache.PrimarySize - primarySize) > 0.05f ||
            MathF.Abs(horizCache.TransSize - transSize) > 0.05f ||
            MathF.Abs(horizCache.BaseSize - baseSize) > 0.05f ||
            MathF.Abs(horizCache.MaxLineWidth - maxLineWidth) > 0.5f)
        {
            var pWrapped = WrapToLines(primaryRaw, primarySize, baseSize, maxLineWidth, 2);
            var tWrapped = string.IsNullOrEmpty(transRaw)
                ? []
                : WrapToLines(transRaw, transSize, baseSize, maxLineWidth, 2);

            var pCached = new CachedHorizLine[pWrapped.Count];
            var maxW = 0f;
            var totalChars = 0;
            for (var i = 0; i < pWrapped.Count; i++)
            {
                var line = pWrapped[i];
                var prefix = new float[line.Length + 1];
                for (var c = 1; c <= line.Length; c++)
                    prefix[c] = MeasureWidth(line.AsSpan(0, c), primarySize, baseSize);
                var w = prefix[line.Length];
                pCached[i] = new CachedHorizLine(line, w, prefix);
                if (w > maxW) maxW = w;
                totalChars += line.Length;
            }

            var tCached = new CachedHorizLine[tWrapped.Count];
            for (var i = 0; i < tWrapped.Count; i++)
            {
                var line = tWrapped[i];
                var w = MeasureWidth(line.AsSpan(), transSize, baseSize);
                tCached[i] = new CachedHorizLine(line, w, []);
                if (w > maxW) maxW = w;
            }

            horizCache.PrimaryRaw = primaryRaw;
            horizCache.TransRaw = transRaw;
            horizCache.PrimarySize = primarySize;
            horizCache.TransSize = transSize;
            horizCache.BaseSize = baseSize;
            horizCache.MaxLineWidth = maxLineWidth;
            horizCache.PrimaryLines = pCached;
            horizCache.TransLines = tCached;
            horizCache.MaxTextWidth = maxW;
            horizCache.TotalWrappedChars = totalChars;
        }

        var primaryLines = horizCache.PrimaryLines;
        var transLines = horizCache.TransLines;
        if (primaryLines.Length == 0) return;

        var primaryLineH = MathF.Round(primarySize * 1.18f);
        var transLineH = MathF.Round(transSize * 1.18f);
        var gapBetweenBlocks = transLines.Length > 0 ? MathF.Round(3f * scale) : 0f;

        var maxTextWidth = horizCache.MaxTextWidth;
        var totalWrappedChars = horizCache.TotalWrappedChars;

        var totalTextHeight = (primaryLines.Length * primaryLineH) +
                              gapBetweenBlocks +
                              (transLines.Length * transLineH);

        var padX = MathF.Round(14f * scale);
        var padY = MathF.Round(7f * scale);
        var boxWidth = MathF.Round(maxTextWidth + (padX * 2f));
        var boxHeight = MathF.Round(totalTextHeight + (padY * 2f));

        // Bottom-anchored and snapped to integer pixels so running/jumping never jitters text.
        var boxMin = new Vector2(MathF.Round(anchorX - (boxWidth * 0.5f)), MathF.Round(anchorY - boxHeight));
        var boxMax = new Vector2(boxMin.X + boxWidth, boxMin.Y + boxHeight);

        if (cfg.OverheadLyricsShowBackground)
        {
            var rounding = MathF.Round(8f * scale);
            var bgCol = ImGui.GetColorU32(new Vector4(0.05f, 0.06f, 0.09f, 0.52f * totalAlpha));
            var borderCol = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.14f * totalAlpha));
            drawList.AddRectFilled(boxMin, boxMax, bgCol, rounding);
            drawList.AddRect(boxMin, boxMax, borderCol, rounding, ImDrawFlags.None, MathF.Max(1f, MathF.Round(scale)));
        }

        var (hiRgb, unhiRgb, transRgb) = ResolveColors(cfg);
        var outlineCol = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.88f * totalAlpha));
        var highlightCol = ImGui.GetColorU32(new Vector4(hiRgb, totalAlpha));
        var unhighlightCol = ImGui.GetColorU32(new Vector4(unhiRgb, totalAlpha));
        var transCol = ImGui.GetColorU32(new Vector4(transRgb, 0.95f * totalAlpha));
        var outlineOffset = MathF.Max(1f, MathF.Round(1.25f * scale));

        var useKaraoke = cfg.OverheadLyricsKaraokeEnabled && !isIdleTrackHeader && lyric.HasSyncedLyrics;
        var highlightCharProgress = useKaraoke
            ? ComputeHighlightCharProgress(lyric, primaryRaw.Length, totalWrappedChars)
            : totalWrappedChars;

        var curY = boxMin.Y + padY;
        var consumedChars = 0;

        for (var i = 0; i < primaryLines.Length; i++)
        {
            var entry = primaryLines[i];
            var l = entry.Text;
            var pos = new Vector2(MathF.Round(anchorX - (entry.Width * 0.5f)), curY);

            if (!useKaraoke || highlightCharProgress >= consumedChars + l.Length)
            {
                DrawOutlinedText(drawList, font, primarySize, pos, highlightCol, outlineCol, outlineOffset, l);
            }
            else if (highlightCharProgress <= consumedChars)
            {
                DrawOutlinedText(drawList, font, primarySize, pos, unhighlightCol, outlineCol, outlineOffset, l);
            }
            else
            {
                DrawOutlinedText(drawList, font, primarySize, pos, unhighlightCol, outlineCol, outlineOffset, l);

                var localChars = highlightCharProgress - consumedChars;
                int whole = Math.Clamp((int)MathF.Floor(localChars), 0, l.Length);
                float frac = localChars - whole;
                float wBefore = entry.PrefixWidths[whole];
                float wNext = whole < l.Length ? entry.PrefixWidths[whole + 1] : wBefore;
                float clipW = MathF.Round(wBefore + ((wNext - wBefore) * frac));

                if (clipW > 0f)
                {
                    var clipMin = new Vector2(pos.X - outlineOffset - 1f, pos.Y - outlineOffset - 1f);
                    var clipMax = new Vector2(pos.X + clipW, pos.Y + primaryLineH + outlineOffset + 1f);
                    drawList.PushClipRect(clipMin, clipMax, true);
                    drawList.AddText(font, primarySize, pos, highlightCol, l);
                    drawList.PopClipRect();
                }
            }

            consumedChars += l.Length;
            curY += primaryLineH;
        }

        if (transLines.Length > 0)
        {
            curY += gapBetweenBlocks;
            for (var i = 0; i < transLines.Length; i++)
            {
                var entry = transLines[i];
                var pos = new Vector2(MathF.Round(anchorX - (entry.Width * 0.5f)), curY);
                DrawOutlinedText(drawList, font, transSize, pos, transCol, outlineCol, outlineOffset, entry.Text);
                curY += transLineH;
            }
        }
    }

    private void DrawVerticalSides(
        ImDrawListPtr drawList,
        ImFontPtr font,
        float baseSize,
        float scale,
        float viewportHeight,
        float primarySize,
        float transSize,
        float centerX,
        float centerY,
        string primaryRaw,
        string transRaw,
        bool isIdleTrackHeader,
        LiveLyricSnapshot lyric,
        Configuration cfg,
        float totalAlpha)
    {
        var primaryStepY = MathF.Round(primarySize * 1.08f);
        var primarySpaceY = MathF.Round(primarySize * 0.45f);
        var transStepY = MathF.Round(transSize * 1.08f);
        var transSpaceY = MathF.Round(transSize * 0.45f);

        var maxColHeight = MathF.Max(160f * scale, viewportHeight * 0.62f);
        var maxPrimaryPerCol = Math.Clamp((int)(maxColHeight / MathF.Max(1f, primaryStepY)), 6, 18);
        var maxTransPerCol = Math.Clamp((int)(maxColHeight / MathF.Max(1f, transStepY)), 8, 22);

        if (!string.Equals(vertCache.PrimaryRaw, primaryRaw, StringComparison.Ordinal) ||
            !string.Equals(vertCache.TransRaw, transRaw, StringComparison.Ordinal) ||
            vertCache.Layout != cfg.OverheadLyricsLayout ||
            MathF.Abs(vertCache.PrimarySize - primarySize) > 0.05f ||
            MathF.Abs(vertCache.TransSize - transSize) > 0.05f ||
            MathF.Abs(vertCache.BaseSize - baseSize) > 0.05f ||
            vertCache.MaxPrimaryPerCol != maxPrimaryPerCol ||
            vertCache.MaxTransPerCol != maxTransPerCol)
        {
            var hasTrans = !string.IsNullOrWhiteSpace(transRaw);
            var preferBalanced = cfg.OverheadLyricsLayout == OverheadLyricLayout.SideBoth && !hasTrans;
            var primaryTextCols = SplitVerticalColumns(primaryRaw, maxPrimaryPerCol, 2, preferBalanced);
            var transTextCols = hasTrans ? SplitVerticalColumns(transRaw, maxTransPerCol, 2, false) : [];

            var primaryCols = new List<VerticalColumn>(primaryTextCols.Count);
            var totalChars = 0;
            foreach (var text in primaryTextCols)
            {
                primaryCols.Add(BuildVerticalColumn(text, false, totalChars, primarySize, primaryStepY, primarySpaceY, baseSize));
                totalChars += text.Length;
            }

            var transCols = new List<VerticalColumn>(transTextCols.Count);
            foreach (var text in transTextCols)
            {
                transCols.Add(BuildVerticalColumn(text, true, 0, transSize, transStepY, transSpaceY, baseSize));
            }

            var leftCols = new List<VerticalColumn>(2);
            var rightCols = new List<VerticalColumn>(2);

            if (primaryCols.Count > 0)
            {
                switch (cfg.OverheadLyricsLayout)
                {
                    case OverheadLyricLayout.SideBoth:
                        if (hasTrans)
                        {
                            for (int i = primaryCols.Count - 1; i >= 0; i--) rightCols.Add(primaryCols[i]);
                            for (int i = transCols.Count - 1; i >= 0; i--) leftCols.Add(transCols[i]);
                        }
                        else if (primaryCols.Count >= 2)
                        {
                            rightCols.Add(primaryCols[0]);
                            leftCols.Add(primaryCols[1]);
                        }
                        else
                        {
                            rightCols.Add(primaryCols[0]);
                        }
                        break;

                    case OverheadLyricLayout.SideRight:
                        for (int i = transCols.Count - 1; i >= 0; i--) rightCols.Add(transCols[i]);
                        for (int i = primaryCols.Count - 1; i >= 0; i--) rightCols.Add(primaryCols[i]);
                        break;

                    case OverheadLyricLayout.SideLeft:
                        for (int i = transCols.Count - 1; i >= 0; i--) leftCols.Add(transCols[i]);
                        for (int i = primaryCols.Count - 1; i >= 0; i--) leftCols.Add(primaryCols[i]);
                        break;
                }
            }

            vertCache.PrimaryRaw = primaryRaw;
            vertCache.TransRaw = transRaw;
            vertCache.Layout = cfg.OverheadLyricsLayout;
            vertCache.PrimarySize = primarySize;
            vertCache.TransSize = transSize;
            vertCache.BaseSize = baseSize;
            vertCache.MaxPrimaryPerCol = maxPrimaryPerCol;
            vertCache.MaxTransPerCol = maxTransPerCol;
            vertCache.LeftPanelCols = leftCols;
            vertCache.RightPanelCols = rightCols;
            vertCache.TotalPrimaryChars = totalChars;
        }

        var leftPanelCols = vertCache.LeftPanelCols;
        var rightPanelCols = vertCache.RightPanelCols;
        var totalPrimaryChars = vertCache.TotalPrimaryChars;
        if (leftPanelCols.Count == 0 && rightPanelCols.Count == 0) return;

        var (hiRgb, unhiRgb, transRgb) = ResolveColors(cfg);
        var outlineCol = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.88f * totalAlpha));
        var highlightCol = ImGui.GetColorU32(new Vector4(hiRgb, totalAlpha));
        var unhighlightCol = ImGui.GetColorU32(new Vector4(unhiRgb, totalAlpha));
        var transCol = ImGui.GetColorU32(new Vector4(transRgb, 0.95f * totalAlpha));
        var outlineOffset = MathF.Max(1f, MathF.Round(1.25f * scale));

        var useKaraoke = cfg.OverheadLyricsKaraokeEnabled && !isIdleTrackHeader && lyric.HasSyncedLyrics;
        var highlightCharProgress = useKaraoke
            ? ComputeHighlightCharProgress(lyric, primaryRaw.Length, totalPrimaryChars)
            : totalPrimaryChars;

        var sideGap = MathF.Round(Math.Clamp(cfg.OverheadLyricsSideOffsetX, 20f, 320f) * scale);

        if (rightPanelCols.Count > 0)
        {
            DrawVerticalPanel(drawList, font, scale, rightPanelCols,
                              anchorX: centerX + sideGap, centerY: centerY, alignLeftEdge: true,
                              cfg.OverheadLyricsShowBackground, totalAlpha,
                              useKaraoke, highlightCharProgress,
                              highlightCol, unhighlightCol, transCol, outlineCol, outlineOffset);
        }

        if (leftPanelCols.Count > 0)
        {
            DrawVerticalPanel(drawList, font, scale, leftPanelCols,
                              anchorX: centerX - sideGap, centerY: centerY, alignLeftEdge: false,
                              cfg.OverheadLyricsShowBackground, totalAlpha,
                              useKaraoke, highlightCharProgress,
                              highlightCol, unhighlightCol, transCol, outlineCol, outlineOffset);
        }
    }

    private static void DrawVerticalPanel(
        ImDrawListPtr drawList,
        ImFontPtr font,
        float scale,
        List<VerticalColumn> columns,
        float anchorX,
        float centerY,
        bool alignLeftEdge,
        bool showBackground,
        float totalAlpha,
        bool useKaraoke,
        float highlightCharProgress,
        uint highlightCol,
        uint unhighlightCol,
        uint transCol,
        uint outlineCol,
        float outlineOffset)
    {
        var padX = MathF.Round(10f * scale);
        var padY = MathF.Round(12f * scale);
        var colGap = MathF.Round(8f * scale);

        float contentW = 0f;
        float contentH = 0f;
        for (int i = 0; i < columns.Count; i++)
        {
            contentW += columns[i].ColWidth;
            if (i > 0) contentW += colGap;
            contentH = MathF.Max(contentH, columns[i].TotalHeight);
        }

        var boxWidth = MathF.Round(contentW + (padX * 2f));
        var boxHeight = MathF.Round(contentH + (padY * 2f));
        var boxX = alignLeftEdge ? anchorX : MathF.Round(anchorX - boxWidth);
        var boxY = MathF.Round(centerY - (boxHeight * 0.5f));

        var boxMin = new Vector2(boxX, boxY);
        var boxMax = new Vector2(boxX + boxWidth, boxY + boxHeight);

        if (showBackground)
        {
            var rounding = MathF.Round(8f * scale);
            var bgCol = ImGui.GetColorU32(new Vector4(0.05f, 0.06f, 0.09f, 0.52f * totalAlpha));
            var borderCol = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.14f * totalAlpha));
            drawList.AddRectFilled(boxMin, boxMax, bgCol, rounding);
            drawList.AddRect(boxMin, boxMax, borderCol, rounding, ImDrawFlags.None, MathF.Max(1f, MathF.Round(scale)));
        }

        var curColX = boxX + padX;
        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var colTopY = MathF.Round(boxY + padY + ((contentH - col.TotalHeight) * 0.5f));

            if (col.IsTranslation)
            {
                DrawVerticalColumnText(drawList, font, col, curColX, colTopY, transCol, outlineCol, outlineOffset);
            }
            else if (!useKaraoke || highlightCharProgress >= col.StartCharIndex + col.Text.Length)
            {
                DrawVerticalColumnText(drawList, font, col, curColX, colTopY, highlightCol, outlineCol, outlineOffset);
            }
            else if (highlightCharProgress <= col.StartCharIndex)
            {
                DrawVerticalColumnText(drawList, font, col, curColX, colTopY, unhighlightCol, outlineCol, outlineOffset);
            }
            else
            {
                DrawVerticalColumnText(drawList, font, col, curColX, colTopY, unhighlightCol, outlineCol, outlineOffset);

                var localChars = highlightCharProgress - col.StartCharIndex;
                int whole = Math.Clamp((int)MathF.Floor(localChars), 0, col.Text.Length);
                float frac = localChars - whole;

                float clipBottomLocalY = whole >= col.Text.Length
                    ? col.TotalHeight
                    : col.CharOffsetsY[whole] + (col.CharHeights[whole] * frac);

                if (clipBottomLocalY > 0f)
                {
                    var clipMin = new Vector2(curColX - outlineOffset - 1f, colTopY - outlineOffset - 1f);
                    var clipMax = new Vector2(curColX + col.ColWidth + outlineOffset + 1f, MathF.Round(colTopY + clipBottomLocalY));
                    drawList.PushClipRect(clipMin, clipMax, true);
                    DrawVerticalColumnNoOutline(drawList, font, col, curColX, colTopY, highlightCol);
                    drawList.PopClipRect();
                }
            }

            curColX += col.ColWidth + colGap;
        }
    }

    private static void DrawVerticalColumnText(
        ImDrawListPtr dl,
        ImFontPtr font,
        VerticalColumn col,
        float colX,
        float colTopY,
        uint textCol,
        uint outlineCol,
        float outlineOffset)
    {
        for (int i = 0; i < col.CharStrings.Length; i++)
        {
            var s = col.CharStrings[i];
            if (s is null) continue;
            var pos = new Vector2(MathF.Round(colX + ((col.ColWidth - col.CharWidths[i]) * 0.5f)), MathF.Round(colTopY + col.CharOffsetsY[i]));
            DrawOutlinedText(dl, font, col.FontSize, pos, textCol, outlineCol, outlineOffset, s);
        }
    }

    private static void DrawVerticalColumnNoOutline(
        ImDrawListPtr dl,
        ImFontPtr font,
        VerticalColumn col,
        float colX,
        float colTopY,
        uint textCol)
    {
        for (int i = 0; i < col.CharStrings.Length; i++)
        {
            var s = col.CharStrings[i];
            if (s is null) continue;
            var pos = new Vector2(MathF.Round(colX + ((col.ColWidth - col.CharWidths[i]) * 0.5f)), MathF.Round(colTopY + col.CharOffsetsY[i]));
            dl.AddText(font, col.FontSize, pos, textCol, s);
        }
    }

    private static VerticalColumn BuildVerticalColumn(
        string text,
        bool isTranslation,
        int startCharIndex,
        float fontSize,
        float stepY,
        float spaceStepY,
        float baseSize)
    {
        var offsetsY = new float[text.Length];
        var heights = new float[text.Length];
        var charStrings = new string?[text.Length];
        var charWidths = new float[text.Length];
        float curY = 0f;
        float maxW = fontSize;

        for (int i = 0; i < text.Length; i++)
        {
            offsetsY[i] = curY;
            var isSpace = char.IsWhiteSpace(text[i]);
            var h = isSpace ? spaceStepY : stepY;
            heights[i] = h;
            curY += h;

            if (!isSpace)
            {
                var s = text.Substring(i, 1);
                var cw = MeasureWidth(s, fontSize, baseSize);
                charStrings[i] = s;
                charWidths[i] = cw;
                maxW = MathF.Max(maxW, cw);
            }
        }

        return new VerticalColumn(
            text,
            isTranslation,
            startCharIndex,
            fontSize,
            stepY,
            spaceStepY,
            MathF.Round(maxW),
            MathF.Round(curY),
            offsetsY,
            heights,
            charStrings,
            charWidths);
    }

    private static List<string> SplitVerticalColumns(string text, int maxPerCol, int maxCols, bool preferBalancedSplit)
    {
        var result = new List<string>(maxCols);
        var clean = text.Trim();
        if (string.IsNullOrEmpty(clean)) return result;

        var needsTwoCols = (preferBalancedSplit && clean.Length > 8) || clean.Length > maxPerCol;
        if (!needsTwoCols || maxCols <= 1)
        {
            result.Add(clean.Length > maxPerCol ? clean[..(maxPerCol - 1)] + "…" : clean);
            return result;
        }

        int split = clean.Length / 2;
        if (clean.Length > maxPerCol * 2)
            split = maxPerCol;

        // Prefer splitting on a space near the midpoint if one exists.
        int searchStart = Math.Max(1, split - 4);
        int searchEnd = Math.Min(clean.Length - 1, split + 4);
        int bestSpace = -1;
        int bestDist = int.MaxValue;
        for (int i = searchStart; i <= searchEnd; i++)
        {
            if (clean[i] == ' ' && Math.Abs(i - split) < bestDist)
            {
                bestDist = Math.Abs(i - split);
                bestSpace = i;
            }
        }
        if (bestSpace > 0) split = bestSpace;

        var part1 = clean[..split].Trim();
        var part2 = clean[split..].Trim();

        if (part1.Length > maxPerCol) part1 = part1[..(maxPerCol - 1)] + "…";
        if (part2.Length > maxPerCol) part2 = part2[..(maxPerCol - 1)] + "…";

        if (!string.IsNullOrEmpty(part1)) result.Add(part1);
        if (!string.IsNullOrEmpty(part2)) result.Add(part2);
        return result;
    }

    private static unsafe Vector3 GetNameplateBaseWorldPosition(IGameObject target)
    {
        var go = (GameObject*)target.Address;
        if (go == null)
            return target.Position + new Vector3(0f, 1.85f, 0f);

        FFXIVClientStructs.FFXIV.Common.Math.Vector3 npWorld;
        go->GetNamePlateWorldPosition(&npWorld);
        var npPos = (Vector3)npWorld;

        if (npPos == Vector3.Zero || float.IsNaN(npPos.Y))
            return (go->DrawObject != null ? (Vector3)go->DrawObject->Position : target.Position) + new Vector3(0f, 1.85f, 0f);

        if (go->DrawObject != null)
        {
            // Combine exact engine nameplate offset (handles race height, sitting, mounts, emotes)
            // with render-interpolated DrawObject position (eliminates sim-vs-render jitter when running/jumping).
            var delta = npPos - (Vector3)go->Position;
            return (Vector3)go->DrawObject->Position + delta;
        }

        return npPos;
    }

    private static unsafe Vector3 GetBodyCenterWorldPosition(IGameObject target)
    {
        var go = (GameObject*)target.Address;
        if (go == null)
            return target.Position + new Vector3(0f, 1.0f, 0f);

        FFXIVClientStructs.FFXIV.Common.Math.Vector3 npWorld;
        go->GetNamePlateWorldPosition(&npWorld);
        var npPos = (Vector3)npWorld;

        var drawPos = go->DrawObject != null ? (Vector3)go->DrawObject->Position : target.Position;
        if (npPos == Vector3.Zero || float.IsNaN(npPos.Y))
            return drawPos + new Vector3(0f, 1.0f, 0f);

        var delta = npPos - (Vector3)go->Position;
        return drawPos + (delta * 0.55f);
    }

    internal static (Vector3 Highlight, Vector3 Unhighlight, Vector3 Translation) ResolveColors(Configuration cfg) =>
        cfg.OverheadLyricsColorPreset switch
        {
            OverheadLyricColorPreset.WarmGold => (
                new Vector3(1.00f, 0.886f, 0.439f),
                new Vector3(0.847f, 0.863f, 0.902f),
                new Vector3(0.749f, 0.851f, 1.00f)),
            OverheadLyricColorPreset.SkyCyan => (
                new Vector3(0.380f, 0.890f, 1.00f),
                new Vector3(0.835f, 0.875f, 0.922f),
                new Vector3(0.820f, 0.941f, 1.00f)),
            OverheadLyricColorPreset.SakuraPink => (
                new Vector3(1.00f, 0.561f, 0.769f),
                new Vector3(0.922f, 0.867f, 0.902f),
                new Vector3(1.00f, 0.839f, 0.918f)),
            OverheadLyricColorPreset.MintGreen => (
                new Vector3(0.420f, 0.941f, 0.678f),
                new Vector3(0.839f, 0.890f, 0.867f),
                new Vector3(0.784f, 0.969f, 0.886f)),
            OverheadLyricColorPreset.VioletGlow => (
                new Vector3(0.769f, 0.588f, 1.00f),
                new Vector3(0.867f, 0.847f, 0.922f),
                new Vector3(0.886f, 0.820f, 1.00f)),
            OverheadLyricColorPreset.PureWhite => (
                new Vector3(1.00f, 1.00f, 1.00f),
                new Vector3(0.627f, 0.655f, 0.706f),
                new Vector3(0.847f, 0.875f, 0.918f)),
            OverheadLyricColorPreset.Custom => (
                cfg.OverheadLyricsHighlightColor,
                cfg.OverheadLyricsUnhighlightColor,
                cfg.OverheadLyricsTranslationColor),
            _ => (
                new Vector3(1.00f, 0.886f, 0.439f),
                new Vector3(0.847f, 0.863f, 0.902f),
                new Vector3(0.749f, 0.851f, 1.00f)),
        };

    /// <summary>
    /// Computes normalized singing progress [0..1] within the current lyric line using exact WordTimings
    /// when available, falling back to LineStartMs..LineEndMs. Returns -1 when no timed lyric is active.
    /// </summary>
    internal static float ComputeLineProgressNormalized(LiveLyricSnapshot? lyric)
    {
        if (lyric is null || string.IsNullOrWhiteSpace(lyric.Line)) return -1f;
        var raw = lyric.Line.Trim();
        if (raw.Length == 0) return -1f;
        if (string.IsNullOrEmpty(lyric.WordTimings) && lyric.LineEndMs <= lyric.LineStartMs)
            return -1f;
        var chars = ComputeHighlightCharProgress(lyric, raw.Length, raw.Length);
        return Math.Clamp(chars / raw.Length, 0f, 1f);
    }

    private static WordTimingEntry[] GetParsedWordTimings(string raw)
    {
        if (string.Equals(raw, cachedWordTimingsRaw, StringComparison.Ordinal))
            return cachedWordTimings;

        var list = new List<WordTimingEntry>(32);
        var span = raw.AsSpan();
        while (span.Length > 0)
        {
            var sep = span.IndexOf('|');
            var entry = sep >= 0 ? span[..sep] : span;
            span = sep >= 0 ? span[(sep + 1)..] : ReadOnlySpan<char>.Empty;

            var c1 = entry.IndexOf(':');
            if (c1 <= 0) continue;
            var rest1 = entry[(c1 + 1)..];
            var c2 = rest1.IndexOf(':');
            if (c2 <= 0) continue;

            if (long.TryParse(entry[..c1], out var wStart) &&
                long.TryParse(rest1[..c2], out var wDur) &&
                int.TryParse(rest1[(c2 + 1)..], out var wLen))
            {
                list.Add(new WordTimingEntry(wStart, wDur, wLen));
            }
        }

        var parsed = list.ToArray();
        cachedWordTimingsRaw = raw;
        cachedWordTimings = parsed;
        return parsed;
    }

    private static float ComputeHighlightCharProgress(LiveLyricSnapshot lyric, int rawCharLen, int wrappedCharLen)
    {
        if (wrappedCharLen <= 0) return 0f;

        var nowPosMs = lyric.PositionMs +
                       (lyric.IsPlaying ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lyric.TimestampUnixMs) : 0);

        if (!string.IsNullOrEmpty(lyric.WordTimings))
        {
            var relMs = nowPosMs - lyric.LineStartMs;
            if (relMs <= 0) return 0f;

            float chars = 0f;
            var entries = GetParsedWordTimings(lyric.WordTimings);
            for (var i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                if (relMs >= e.StartMs + e.DurMs)
                {
                    chars += e.CharLen;
                }
                else if (relMs > e.StartMs)
                {
                    chars += e.CharLen * Math.Clamp((float)(relMs - e.StartMs) / Math.Max(1f, e.DurMs), 0f, 1f);
                    break;
                }
                else
                {
                    break;
                }
            }

            if (rawCharLen > 0 && wrappedCharLen != rawCharLen)
                chars *= (float)wrappedCharLen / rawCharLen;

            return Math.Clamp(chars, 0f, wrappedCharLen);
        }

        if (lyric.LineEndMs > lyric.LineStartMs)
        {
            var dur = Math.Max(300f, lyric.LineEndMs - lyric.LineStartMs);
            var t = Math.Clamp((float)(nowPosMs - lyric.LineStartMs) / dur, 0f, 1f);
            return t * wrappedCharLen;
        }

        return wrappedCharLen;
    }

    private (IGameObject? Target, LiveLyricSnapshot? Lyric) ResolveTargetAndLyric(
        Configuration cfg,
        IGameObject localPlayer)
    {
        if (plugin.Listening is { } listening)
        {
            var active = ListeningUi.ActiveSource(listening.View);
            if (active is { } pair && listening.Playback.LiveLyric is { } listenLyric)
            {
                if (cfg.OverheadLyricsHideWhenPaused && listening.Playback.Status == ListenerPlaybackStatus.Paused)
                    return (null, null);

                if (pair.Ident == ulong.MaxValue)
                    return (localPlayer, listenLyric);

                var target = FindPlayerObject(pair.Ident, pair.DisplayName);
                if (target is not null)
                    return (target, listenLyric);
            }
        }

        if (cfg.ShowOwnOverheadLyrics &&
            plugin.Broadcast is { OnAir: true, ActiveLiveCapture.HostStatus: { Active: true, CurrentLyric: { } ownLyric } })
        {
            return (localPlayer, ownLyric);
        }

        return (null, null);
    }

    private static IGameObject? FindPlayerObject(ulong ident, string? displayName)
    {
        IGameObject? byName = null;
        foreach (var obj in Plugin.ObjectTable)
        {
            if ((ulong)obj.Address == ident)
                return obj;

            if (byName is null &&
                !string.IsNullOrEmpty(displayName) &&
                string.Equals(obj.Name.TextValue, displayName, StringComparison.Ordinal))
            {
                byName = obj;
            }
        }

        return byName;
    }

    private static float MeasureWidth(string text, float fontSize, float baseSize) =>
        ImGui.CalcTextSize(text).X * (fontSize / baseSize);

    private static float MeasureWidth(ReadOnlySpan<char> text, float fontSize, float baseSize) =>
        ImGui.CalcTextSize(text).X * (fontSize / baseSize);

    private static List<string> WrapToLines(string text, float fontSize, float baseSize, float maxWidth, int maxLines)
    {
        var result = new List<string>(maxLines);
        if (string.IsNullOrWhiteSpace(text)) return result;

        if (MeasureWidth(text, fontSize, baseSize) <= maxWidth)
        {
            result.Add(text);
            return result;
        }

        var remaining = text.AsSpan().Trim();
        while (remaining.Length > 0 && result.Count < maxLines)
        {
            if (result.Count == maxLines - 1)
            {
                result.Add(EllipsizeScaled(remaining.ToString(), fontSize, baseSize, maxWidth));
                break;
            }

            int split = FindSplitIndex(remaining, fontSize, baseSize, maxWidth);
            if (split <= 0) split = 1;

            result.Add(remaining[..split].Trim().ToString());
            remaining = remaining[split..].Trim();
        }

        return result;
    }

    private static int FindSplitIndex(ReadOnlySpan<char> text, float fontSize, float baseSize, float maxWidth)
    {
        int lo = 1;
        int hi = text.Length;
        int best = 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            var sub = text[..mid].ToString();
            if (MeasureWidth(sub, fontSize, baseSize) <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (best < text.Length)
        {
            var lastSpace = text[..best].LastIndexOf(' ');
            if (lastSpace > best / 2)
                return lastSpace + 1;
        }

        return best;
    }

    private static string EllipsizeScaled(string text, float fontSize, float baseSize, float maxWidth)
    {
        if (MeasureWidth(text, fontSize, baseSize) <= maxWidth) return text;
        const string ellipsis = "...";
        int lo = 0;
        int hi = text.Length;
        int best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (MeasureWidth(text[..mid] + ellipsis, fontSize, baseSize) <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return text[..best].TrimEnd() + ellipsis;
    }

    private static void DrawOutlinedText(
        ImDrawListPtr dl,
        ImFontPtr font,
        float fontSize,
        Vector2 pos,
        uint textCol,
        uint outlineCol,
        float offset,
        string text)
    {
        dl.AddText(font, fontSize, new Vector2(pos.X - offset, pos.Y), outlineCol, text);
        dl.AddText(font, fontSize, new Vector2(pos.X + offset, pos.Y), outlineCol, text);
        dl.AddText(font, fontSize, new Vector2(pos.X, pos.Y - offset), outlineCol, text);
        dl.AddText(font, fontSize, new Vector2(pos.X, pos.Y + offset), outlineCol, text);
        dl.AddText(font, fontSize, pos, textCol, text);
    }
}
