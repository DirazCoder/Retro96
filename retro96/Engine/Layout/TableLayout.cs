using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

/// <summary>
/// Implements the 1996 auto table layout algorithm (pre-CSS2.1 table-layout)
/// alongside CSS2 table-layout: fixed, border-collapse, and caption-side.
/// </summary>
public static class TableLayout
{
    private static readonly string? TableDbg = Environment.GetEnvironmentVariable("TABLEDBG");

    // ─────────────────────────────────────────────────────────────────────────
    // Entry point
    // ─────────────────────────────────────────────────────────────────────────

    public static void Layout(
        LayoutBox tableBox,
        float availableWidth,
        FloatContext? inheritedFloats = null)
    {
        if (tableBox?.Element == null) return;
        using var timing = Retro96.DebugLog.Time("table-layout");

        // Clone inherited floats so nested cell floats do not leak out into
        // the surrounding block formatting context.
        var floats = inheritedFloats?.Clone() ?? new FloatContext();

        var tableElem = tableBox.Element;
        tableBox.TableGridTopInset = 0f;
        tableBox.TableGridBottomInset = 0f;
        var tableStyle = tableElem.Style;
        bool isCssTable = !tableElem.TagName.Equals("table", StringComparison.OrdinalIgnoreCase);

        float avail = Math.Max(0f, availableWidth - tableBox.MarginLeft - tableBox.MarginRight);

        // ── Table-level attributes ────────────────────────────────────────────
        float? cssWidthPx = tableStyle?.Width is > 0f ? tableStyle.Width : null;
        float? cssWidthPercent = tableStyle?.WidthPercent;

        // ── CSS2 border-collapse / border-spacing ─────────────────────────────
        bool collapsed = tableStyle?.BorderCollapse == BorderCollapseValue.Collapse;
        float attrSpacing = isCssTable
            ? 0f
            : Math.Max(0f, GetPx(tableElem, "cellspacing", 2f));   // NN default 2

        float cellSpacingX, cellSpacingY;
        if (collapsed)
        {
            cellSpacingX = 0f;
            cellSpacingY = 0f;
        }
        else if ((tableStyle?.BorderSpacingX ?? 0f) > 0f ||
                 (tableStyle?.BorderSpacingY ?? 0f) > 0f)
        {
            cellSpacingX = Math.Max(0f, tableStyle!.BorderSpacingX);
            cellSpacingY = Math.Max(0f, tableStyle.BorderSpacingY);
        }
        else
        {
            cellSpacingX = cellSpacingY = attrSpacing;
        }

        float cellPadding = isCssTable
            ? 0f
            : Math.Max(0f, GetPx(tableElem, "cellpadding", 1f));   // NN default 1
        // With RULES the frame comes from the computed style, which may be hidden.
        bool hasRules = StyleResolver.HasTableRules(tableElem);
        float borderWidth = isCssTable || hasRules ? 0f : ResolveBorderWidth(tableElem);
        float tableFrameLeft = tableBox.BorderLeft > 0f ? tableBox.BorderLeft : borderWidth;
        float tableFrameRight = tableBox.BorderRight > 0f ? tableBox.BorderRight : borderWidth;
        float tableFrameTop = tableBox.BorderTop > 0f ? tableBox.BorderTop : borderWidth;
        float tableFrameBottom = tableBox.BorderBottom > 0f ? tableBox.BorderBottom : borderWidth;
        float tableFrameWidth = tableFrameLeft + tableFrameRight;
        float tableFrameHeight = tableFrameTop + tableFrameBottom;

        // ── Build the logical cell grid ───────────────────────────────────────
        var rows = BuildRowList(tableBox);

        // ── Caption partitioning ──────────────────────────────────────────────
        var captions = tableBox.Children.Where(c => c.BoxType == BoxType.TableCaption).ToList();
        var topCaptions = captions.Where(c => GetCaptionSide(c) == CaptionSideValue.Top).ToList();
        var bottomCaptions = captions.Where(c => GetCaptionSide(c) == CaptionSideValue.Bottom).ToList();
        var leftCaptions = captions.Where(c => GetCaptionSide(c) == CaptionSideValue.Left).ToList();
        var rightCaptions = captions.Where(c => GetCaptionSide(c) == CaptionSideValue.Right).ToList();

        float SideCaptionContentWidth(LayoutBox captionBox) =>
            captionBox.Element?.Style?.Width is { } authoredWidth && authoredWidth > 0f
                ? authoredWidth
                : MeasureCellPref(captionBox,
                    captionBox.PaddingLeft + captionBox.PaddingRight +
                    captionBox.BorderLeft + captionBox.BorderRight, 0f);

        float SideCaptionOuterWidth(LayoutBox captionBox) =>
            Math.Max(1f, SideCaptionContentWidth(captionBox)) +
            captionBox.PaddingLeft + captionBox.PaddingRight +
            captionBox.BorderLeft + captionBox.BorderRight +
            captionBox.MarginLeft + captionBox.MarginRight;

        float leftCaptionWidth = leftCaptions.Sum(SideCaptionOuterWidth);
        float rightCaptionWidth = rightCaptions.Sum(SideCaptionOuterWidth);
        float tableAvail = Math.Max(0f, avail - leftCaptionWidth - rightCaptionWidth);
        float? tableWidthAttr = ResolveWidth(tableElem, "width", tableAvail);

        bool fixedLayout = tableStyle?.TableLayout == TableLayoutValue.Fixed &&
                           (tableWidthAttr.HasValue || cssWidthPx.HasValue || cssWidthPercent.HasValue);

        int colCount = 0;
        foreach (var row in rows)
            foreach (var cell in row.Cells)
                colCount = Math.Max(colCount, cell.ColEnd);

        // Handle tables that contain captions but zero cells/columns.
        if (colCount == 0)
        {
            if (captions.Count > 0)
            {
                float captionY = tableBox.Y;
                float emptyCapOuterW = Math.Max(1f, avail);
                foreach (var caption in captions)
                {
                    caption.X = tableBox.X;
                    caption.Y = captionY;
                    caption.Width = Math.Max(0f, emptyCapOuterW
                        - caption.PaddingLeft - caption.PaddingRight
                        - caption.BorderLeft - caption.BorderRight);
                    LayoutCellContent(caption, emptyCapOuterW, null, floats);
                    AlignCaptionBox(caption, tableBox.X, emptyCapOuterW, 0f, 0f);
                    captionY += CaptionOuterHeight(caption);
                }
                tableBox.Height = Math.Max(0f, captionY - tableBox.Y);
                tableBox.TableGridTopInset = tableBox.Height +
                    tableBox.PaddingTop + tableBox.PaddingBottom +
                    tableBox.BorderTop + tableBox.BorderBottom;
                tableBox.TableGridBottomInset = 0f;
            }
            else
            {
                tableBox.Height = 0f;
            }
            return;
        }

        // ════════════════════════════════════════════════════════════════════
        // WIDTH PASS
        // ════════════════════════════════════════════════════════════════════

        var minW = new float[colCount];
        var prefW = new float[colCount];
        var hasAuthoredWidth = new bool[colCount];
        // What content alone needs, ignoring authored cell widths.
        var contentMinW = new float[colCount];

        float spacing0 = cellSpacingX * (colCount + 1);
        float chrome0 = tableFrameWidth;
        float specifiedTableWidth = tableWidthAttr
            ?? (cssWidthPercent is { } specifiedPercent
                ? Math.Max(0f, tableAvail * specifiedPercent / 100f)
                : cssWidthPx ?? float.NaN);
        float percentBase = float.IsFinite(specifiedTableWidth)
            ? Math.Max(0f, specifiedTableWidth - spacing0 - chrome0)
            : tableAvail;

        // Pass 1 — single-column cells
        foreach (var row in rows)
        {
            foreach (var cell in row.Cells)
            {
                if (cell.ColEnd - cell.Col > 1) continue;

                int col = cell.Col;
                var padding = ResolveCellPadding(cell.Box, cellPadding);
                float horizontalPadding = padding.Left + padding.Right;
                var cellBorders = ResolveCellBorderWidths(cell.Box, borderWidth);
                float horizontalBorders = cellBorders.Left + cellBorders.Right;
                float minC = CachedCellMin(cell.Box, horizontalPadding, horizontalBorders);
                float prefC = CachedCellPref(cell.Box, horizontalPadding, horizontalBorders);

                float? expl = ResolveCellWidth(cell.Box.Element, percentBase,
                    horizontalPadding, horizontalBorders);
                float contentMinC = minC;
                if (expl.HasValue)
                {
                    minC = Math.Max(minC, expl.Value);
                    prefC = minC;
                }

                if (col < colCount)
                {
                    contentMinW[col] = Math.Max(contentMinW[col], contentMinC);
                    hasAuthoredWidth[col] |= expl.HasValue;
                    minW[col] = Math.Max(minW[col], minC);
                    prefW[col] = Math.Max(prefW[col], prefC);
                }
            }
        }

        // Pass 2 — colspan cells add only their deficit across spanned columns
        foreach (var row in rows)
        {
            foreach (var cell in row.Cells)
            {
                int span = cell.ColEnd - cell.Col;
                if (span <= 1 || cell.Col >= colCount) continue;

                var padding = ResolveCellPadding(cell.Box, cellPadding);
                float horizontalPadding = padding.Left + padding.Right;
                var cellBorders = ResolveCellBorderWidths(cell.Box, borderWidth);
                float horizontalBorders = cellBorders.Left + cellBorders.Right;
                float minC = CachedCellMin(cell.Box, horizontalPadding, horizontalBorders);
                float prefC = CachedCellPref(cell.Box, horizontalPadding, horizontalBorders);

                float? expl = ResolveCellWidth(cell.Box.Element, percentBase,
                    horizontalPadding, horizontalBorders);
                float contentMinC = minC;
                if (expl.HasValue)
                {
                    // In a table with its own width="", a spanning cell's width
                    // is only a preference; content alone sets the minimum.
                    prefC = Math.Max(minC, expl.Value);
                    if (!tableWidthAttr.HasValue) minC = prefC;
                }

                int end = Math.Min(cell.ColEnd, colCount);
                int eff = end - cell.Col;
                if (eff <= 0) continue;

                float interColumnSpacing = cellSpacingX * (eff - 1);

                float minSum = 0f;
                float prefSum = 0f;
                for (int c = cell.Col; c < end; c++)
                {
                    minSum += minW[c];
                    prefSum += prefW[c];
                }

                float contentDeficit = contentMinC - interColumnSpacing;
                for (int c = cell.Col; c < end; c++)
                    contentDeficit -= contentMinW[c];
                if (contentDeficit > 0.5f)
                    DistributeColspanDeficit(contentMinW, hasAuthoredWidth, cell.Col, end, contentDeficit);

                float minDeficit = minC - minSum - interColumnSpacing;
                if (minDeficit > 0.5f)
                    DistributeColspanDeficit(minW, hasAuthoredWidth, cell.Col, end, minDeficit);

                float prefDeficit = prefC - prefSum - interColumnSpacing;
                if (prefDeficit > 0.5f)
                    DistributeColspanDeficit(prefW, hasAuthoredWidth, cell.Col, end, prefDeficit);
            }
        }

        ApplyAutoColumnWidthHints(tableElem, minW, prefW, hasAuthoredWidth, percentBase);
        var columnAligns = ColumnAligns(tableElem);

        static void DistributeColspanDeficit(
            float[] widths, bool[] hasAuthoredWidth, int start, int end, float deficit)
        {
            // A spanning cell widens auto columns first, so authored ones don't
            // change size with whatever their neighbours contain.
            bool hasAutoColumn = false;
            for (int c = start; c < end; c++)
                hasAutoColumn |= !hasAuthoredWidth[c];
            bool Grows(int c) => !hasAutoColumn || !hasAuthoredWidth[c];

            float sum = 0f;
            int first = -1;
            for (int c = start; c < end; c++)
            {
                if (!Grows(c)) continue;
                if (first < 0) first = c;
                sum += widths[c];
            }

            if (sum <= 0.01f)
            {
                widths[first] += deficit;
                return;
            }

            for (int c = start; c < end; c++)
                if (Grows(c))
                    widths[c] += deficit * (widths[c] / sum);
        }

        for (int c = 0; c < colCount; c++)
            prefW[c] = Math.Max(prefW[c], minW[c]);

        // ── Table width (border-box target) ──────────────────────────────────
        float spacing = cellSpacingX * (colCount + 1);
        float chromeW = tableFrameWidth;
        float totalMin = minW.Sum() + spacing + chromeW;
        float totalPref = prefW.Sum() + spacing + chromeW;
        for (int c = 0; c < colCount; c++)
            contentMinW[c] = Math.Min(contentMinW[c], minW[c]);
        float totalContentMin = contentMinW.Sum() + spacing + chromeW;

        float tableW;
        if (tableWidthAttr.HasValue)
            // As in old browsers, width="" never squeezes columns below their
            // minimum (e.g. width="1" around a 649px cell). Fixed layout is exempt.
            tableW = Math.Max(Math.Max(1f, tableWidthAttr.Value), fixedLayout ? 0f : totalContentMin);
        else if (cssWidthPercent is { } cssPct)
            tableW = Math.Max(1f, tableAvail * cssPct / 100f);
        else if (cssWidthPx is { } cssPx)
            tableW = Math.Max(Math.Max(1f, cssPx), totalMin);
        else
        {
            tableW = Math.Min(totalPref, tableAvail);
            tableW = Math.Max(tableW, totalMin);
        }

        // A table is never narrower than a top or bottom caption's longest word.
        foreach (var caption in topCaptions.Concat(bottomCaptions))
        {
            float captionMin = MeasureCellMin(caption,
                caption.PaddingLeft + caption.PaddingRight +
                caption.BorderLeft + caption.BorderRight, 0f)
                + caption.MarginLeft + caption.MarginRight;
            tableW = Math.Max(tableW, captionMin + tableFrameWidth);
        }

        if ((TableDbg == "1" && tableW > tableAvail + 4f) || TableDbg == "2")
        {
            Console.WriteLine(
                $"[tabledbg] table@({tableBox.X:0.#},{tableBox.Y:0.#}) attr={(tableWidthAttr.HasValue ? tableWidthAttr.Value.ToString("0.#") : "auto")} " +
                $"avail={tableAvail:0.#} totalMin={totalMin:0.#} totalPref={totalPref:0.#} tableW={tableW:0.#} cols={colCount}");
            for (int c = 0; c < colCount; c++)
                Console.WriteLine($"[tabledbg]   col {c}: min={minW[c]:0.#} pref={prefW[c]:0.#}");
        }

        float innerW = Math.Max(0f, tableW - spacing - chromeW);

        float[] colW;
        if (fixedLayout)
        {
            colW = BuildFixedColumns(tableElem, rows, colCount, innerW);
            float fixedSum = colW.Sum();
            if (fixedSum > innerW + 0.5f)
            {
                innerW = fixedSum;
                tableW = innerW + spacing + chromeW;
            }
        }
        else if (tableW <= totalMin + 0.5f)
        {
            colW = (float[])minW.Clone();
            float availableColumns = innerW;
            float minimumColumns = colW.Sum();
            float contentColumns = contentMinW.Sum();
            if (tableWidthAttr.HasValue && minimumColumns > availableColumns + 0.5f &&
                minimumColumns > contentColumns && availableColumns >= contentColumns - 0.5f)
            {
                // Authored cell widths give way first; content keeps its room.
                float keep = Math.Clamp((availableColumns - contentColumns)
                                        / (minimumColumns - contentColumns), 0f, 1f);
                for (int c = 0; c < colW.Length; c++)
                    colW[c] = contentMinW[c] + (colW[c] - contentMinW[c]) * keep;
            }
            else if (minimumColumns > availableColumns + 0.5f && minimumColumns > 0f)
            {
                float scale = availableColumns / minimumColumns;
                for (int c = 0; c < colW.Length; c++)
                    colW[c] *= scale;
            }
        }
        else if (tableW >= totalPref - 0.5f)
        {
            colW = (float[])prefW.Clone();
            float surplus = innerW - prefW.Sum();
            // Authored widths hold while any auto column can take the slack;
            // otherwise their size would follow the other columns' content.
            bool hasAutoColumn = hasAuthoredWidth.Contains(false);
            bool Grows(int c) => !hasAutoColumn || !hasAuthoredWidth[c];
            float totalP = prefW.Where((_, c) => Grows(c)).Sum();
            if (surplus > 0f && totalP > 0f)
                for (int c = 0; c < colCount; c++)
                    if (Grows(c))
                        colW[c] += surplus * (prefW[c] / totalP);
        }
        else
        {
            float leftover = Math.Max(0f, tableW - totalMin);
            float totalSpread = 0f;
            for (int c = 0; c < colCount; c++)
                totalSpread += Math.Max(0f, prefW[c] - minW[c]);

            colW = new float[colCount];
            for (int c = 0; c < colCount; c++)
            {
                float spread = Math.Max(0f, prefW[c] - minW[c]);
                float share = totalSpread > 0.5f ? leftover * (spread / totalSpread) : 0f;
                colW[c] = minW[c] + Math.Min(share, spread);
            }
        }

        tableBox.X += leftCaptionWidth;
        tableBox.Width = Math.Max(0f, tableW - chromeW);

        var colX = new float[colCount];
        {
            float x = tableFrameLeft + cellSpacingX;
            for (int c = 0; c < colCount; c++)
            {
                colX[c] = x;
                float next = x + colW[c] + cellSpacingX;
                // Mid-pixel edges make backgrounds and 1px borders round apart.
                // Only fixed layout: shaving an auto column could wrap its text.
                if (fixedLayout)
                {
                    colX[c] = MathF.Round(x);
                    colW[c] = MathF.Round(x + colW[c]) - colX[c];
                }
                x = next;
            }
        }

        // ════════════════════════════════════════════════════════════════════
        // HEIGHT PASS A — natural row heights (provisional Y positions)
        // ════════════════════════════════════════════════════════════════════

        int nRows = rows.Count;
        var rowH = new float[nRows];
        var rowSpanCells = new List<(int StartRow, int RowSpan, float OuterHeight)>();

        float topCaptionH = 0f, bottomCaptionH = 0f;
        float capOuterW = Math.Max(1f, tableW - tableFrameWidth);
        foreach (var captionBox in topCaptions)
        {
            captionBox.X = tableBox.X + tableFrameLeft;
            captionBox.Y = tableBox.Y + topCaptionH;
            captionBox.Width = Math.Max(0f, capOuterW
                - captionBox.PaddingLeft - captionBox.PaddingRight
                - captionBox.BorderLeft - captionBox.BorderRight);
            LayoutCellContent(captionBox, capOuterW, null);
            topCaptionH += CaptionOuterHeight(captionBox);
        }
        foreach (var captionBox in bottomCaptions)
        {
            captionBox.X = tableBox.X + tableFrameLeft;
            captionBox.Y = tableBox.Y;
            captionBox.Width = Math.Max(0f, capOuterW
                - captionBox.PaddingLeft - captionBox.PaddingRight
                - captionBox.BorderLeft - captionBox.BorderRight);
            LayoutCellContent(captionBox, capOuterW, null);
            bottomCaptionH += CaptionOuterHeight(captionBox);
        }
        foreach (var captionBox in leftCaptions.Concat(rightCaptions))
        {
            float sideContentW = Math.Max(1f, SideCaptionContentWidth(captionBox));
            float sideOuterW = sideContentW
                + captionBox.PaddingLeft + captionBox.PaddingRight
                + captionBox.BorderLeft + captionBox.BorderRight;
            captionBox.Width = sideContentW;
            captionBox.Y = tableBox.Y;
            LayoutCellContent(captionBox, sideOuterW, null);
        }

        float gridTop = tableBox.Y + topCaptionH + tableFrameTop + cellSpacingY;
        float provisionalY = gridTop;

        for (int r = 0; r < nRows; r++)
        {
            var row = rows[r];

            foreach (var cell in row.Cells)
            {
                var box = cell.Box;
                int end = Math.Min(cell.ColEnd, colCount);
                if (cell.Col >= colCount) continue;

                float cellW = 0f;
                for (int c = cell.Col; c < end; c++)
                    cellW += colW[c];
                cellW += cellSpacingX * (end - cell.Col - 1);

                var cellPaddingSides = ResolveCellPadding(box, cellPadding);
                var cellBorders = ResolveCellBorderWidths(box, borderWidth);
                float cellBorderLeft = cellBorders.Left;
                float cellBorderRight = cellBorders.Right;
                float cellBorderTop = cellBorders.Top;
                float cellBorderBottom = cellBorders.Bottom;

                if (collapsed)
                {
                    // Deduplicate shared edges in collapsed border mode:
                    // keep leading (left/top) borders on first row/column and
                    // suppress interior right/top borders to prevent double-thick lines.
                    bool atRightGridEdge = cell.ColEnd >= colCount;
                    if (!atRightGridEdge) cellBorderRight = 0f;
                    if (r > 0) cellBorderTop = 0f;

                    // The table's FRAME alone draws the outer edge.
                    if (hasRules)
                    {
                        if (cell.Col == 0) cellBorderLeft = 0f;
                        if (atRightGridEdge) cellBorderRight = 0f;
                        if (r == 0) cellBorderTop = 0f;
                        if (r + cell.RowSpan >= nRows) cellBorderBottom = 0f;
                    }
                }

                box.X = tableBox.X + colX[cell.Col];
                box.Y = provisionalY;
                box.Width = Math.Max(0f, cellW - cellPaddingSides.Left - cellPaddingSides.Right
                                                   - cellBorderLeft - cellBorderRight);
                box.PaddingLeft = cellPaddingSides.Left;
                box.PaddingRight = cellPaddingSides.Right;
                box.PaddingTop = cellPaddingSides.Top;
                box.PaddingBottom = cellPaddingSides.Bottom;
                box.BorderLeft = cellBorderLeft;
                box.BorderRight = cellBorderRight;
                box.BorderTop = cellBorderTop;
                box.BorderBottom = cellBorderBottom;

                var styleOverride = InheritCellAlign(box, row.RowBox?.Element,
                    columnAligns.ElementAtOrDefault(cell.Col));

                LayoutCellContent(box, cellW, styleOverride, floats);

                float hAttr = GetPx(box.Element, "height", 0f);
                float cssHeight = box.Element?.Style?.Height ?? 0f;
                float authoredH = Math.Max(hAttr, cssHeight);
                // Quirks mode counts padding and borders inside a cell's height.
                if (box.Element?.OwnerDocument()?.UsesModernQuirks == true)
                    authoredH -= box.PaddingTop + box.PaddingBottom
                                 + cellBorderTop + cellBorderBottom;

                // box.Height stays at the content height until pass B, which
                // needs it to know how much room there is for valign.
                float outerCellH = Math.Max(box.Height, authoredH) + box.PaddingTop + box.PaddingBottom
                                             + cellBorderTop + cellBorderBottom;

                if (cell.RowSpan > 1)
                    rowSpanCells.Add((cell.RowIndex, cell.RowSpan, outerCellH));
                else
                    rowH[r] = Math.Max(rowH[r], outerCellH);
            }

            float trH = GetPx(row.RowBox?.Element, "height", 0f);
            if (trH > 0f) rowH[r] = Math.Max(rowH[r], trH);
            float trCssH = row.RowBox?.Element?.Style?.Height ?? 0f;
            if (trCssH > 0f) rowH[r] = Math.Max(rowH[r], trCssH);

            provisionalY += rowH[r] + cellSpacingY;
        }

        // Distribute rowspan cell heights across their spanned rows
        foreach (var (startRow, rowSpan, outerH) in rowSpanCells)
        {
            int end = Math.Min(startRow + rowSpan, nRows) - 1;
            if (end < startRow) continue;

            float spanned = cellSpacingY * (end - startRow);
            for (int k = startRow; k <= end; k++)
                spanned += rowH[k];

            if (outerH > spanned + 0.5f)
            {
                float add = (outerH - spanned) / (end - startRow + 1);
                for (int k = startRow; k <= end; k++)
                    rowH[k] += add;
            }
        }

        // Table HEIGHT attribute: taller rows take more of the surplus, as in other browsers.
        float naturalGrid = nRows > 0
            ? rowH.Sum() + cellSpacingY * (nRows - 1)
            : 0f;
        float tableHAttr = GetPx(tableElem, "height", 0f);
        if (tableHAttr > naturalGrid + tableFrameHeight + 2f * cellSpacingY && nRows > 0)
        {
            float surplus = tableHAttr - naturalGrid - tableFrameHeight - 2f * cellSpacingY;
            float contentH = rowH.Sum();
            for (int r = 0; r < nRows; r++)
                rowH[r] += contentH > 0f ? surplus * (rowH[r] / contentH) : surplus / nRows;
        }

        if (fixedLayout)
            for (int r = 0; r < nRows; r++)
                rowH[r] = MathF.Ceiling(rowH[r]);

        // ════════════════════════════════════════════════════════════════════
        // HEIGHT PASS B — final placement, rowspan, VALIGN
        // ════════════════════════════════════════════════════════════════════

        float y = gridTop;

        for (int r = 0; r < nRows; r++)
        {
            var row = rows[r];
            if (row.RowBox != null)
            {
                // Inside the frame, or a row background paints over the table border.
                row.RowBox.X = tableBox.X + tableFrameLeft;
                row.RowBox.Y = y;
                row.RowBox.Width = tableBox.Width;
                row.RowBox.Height = rowH[r];
            }

            foreach (var cell in row.Cells)
            {
                var box = cell.Box;
                if (cell.Col >= colCount) continue;

                float dy = y - box.Y;
                if (Math.Abs(dy) > 0.5f)
                    OffsetChildren(box, 0f, dy);
                box.Y = y;

                int endRow = Math.Min(cell.RowIndex + cell.RowSpan, nRows) - 1;
                float spanH = 0f;
                for (int k = cell.RowIndex; k <= endRow; k++)
                    spanH += rowH[k];
                spanH += cellSpacingY * (endRow - cell.RowIndex);
                float outerH = Math.Max(rowH[r], spanH);

                float contentH = Math.Max(0f, outerH - box.PaddingTop - box.PaddingBottom
                                                    - box.BorderTop - box.BorderBottom);

                float contentExtent = box.Height;
                if (box.Height < contentH)
                    box.Height = contentH;

                string vAlign = ResolveVAlign(box.Element, row.RowBox?.Element);
                if (vAlign != "top")
                {
                    float slack = Math.Max(0f, contentH - contentExtent);
                    float shift = vAlign switch
                    {
                        "bottom" => slack,
                        "baseline" => 0f,
                        _ => slack / 2f
                    };
                    if (shift > 0.5f)
                        OffsetChildren(box, 0f, shift);
                }
            }

            y += rowH[r] + cellSpacingY;
        }

        float bottomCaptionY = y + cellSpacingY;
        foreach (var captionBox in bottomCaptions)
        {
            float dy = bottomCaptionY - captionBox.Y;
            if (Math.Abs(dy) > 0.5f)
                OffsetChildren(captionBox, 0f, dy);
            captionBox.Y = bottomCaptionY;
            bottomCaptionY += CaptionOuterHeight(captionBox);
        }

        foreach (var captionBox in topCaptions.Concat(bottomCaptions))
            AlignCaptionBox(captionBox, tableBox.X, tableW, tableFrameLeft, tableFrameRight);

        float gridTopY = tableBox.Y + topCaptionH + tableFrameTop + cellSpacingY;
        float gridHeight = Math.Max(0f, y - gridTopY);
        foreach (var (sideCaptions, isLeft) in new[] { (leftCaptions, true), (rightCaptions, false) })
        {
            foreach (var captionBox in sideCaptions)
            {
                float outerW = captionBox.Width + captionBox.PaddingLeft + captionBox.PaddingRight
                    + captionBox.BorderLeft + captionBox.BorderRight;
                float outerH = CaptionOuterHeight(captionBox);
                float targetX = isLeft
                    ? tableBox.X - captionBox.MarginRight - outerW
                    : tableBox.X + tableW + captionBox.MarginLeft;
                float targetY = gridTopY + Math.Max(0f, (gridHeight - outerH) / 2f);
                float dx = targetX - captionBox.X;
                float dy = targetY - captionBox.Y;
                if (Math.Abs(dx) > 0.5f || Math.Abs(dy) > 0.5f)
                    OffsetChildren(captionBox, dx, dy);
                captionBox.X = targetX;
                captionBox.Y = targetY;
            }
        }

        float borderBoxH = (y + (nRows == 0 || bottomCaptions.Count > 0 ? cellSpacingY : 0f)
                            + bottomCaptionH) - tableBox.Y + tableFrameBottom;
        tableBox.Height = Math.Max(0f, borderBoxH - tableFrameHeight);
        tableBox.TableGridTopInset = topCaptionH;
        tableBox.TableGridBottomInset = bottomCaptions.Count > 0
            ? cellSpacingY + bottomCaptionH + tableFrameBottom
            : 0f;
    }

    private static void AlignCaptionBox(
        LayoutBox captionBox, float tableX, float tableW,
        float tableFrameLeft, float tableFrameRight)
    {
        string capAlign = captionBox.Element?.GetAttrOrDefault("align", "").Trim().ToLowerInvariant() ?? "";
        float outerW = captionBox.Width + captionBox.PaddingLeft + captionBox.PaddingRight
            + captionBox.BorderLeft + captionBox.BorderRight;
        float newX = capAlign switch
        {
            "left" => tableX + tableFrameLeft,
            "right" => tableX + tableW - tableFrameRight - outerW,
            _ => tableX + (tableW - outerW) / 2f
        };
        float dx = newX - captionBox.X;
        if (Math.Abs(dx) > 0.5f)
            OffsetChildren(captionBox, dx, 0f);
        captionBox.X = newX;
    }

    /// <summary>
    /// table-layout: fixed column distribution (CSS 2.1 §17.5.2.1).
    /// </summary>
    private static float[] BuildFixedColumns(DomElement tableElem, List<RowEntry> rows,
        int colCount, float innerWidth)
    {
        var colW = new float[colCount];
        var specified = new bool[colCount];
        int nextColumn = 0;

        float? ResolveColSpecWidth(DomElement el)
        {
            var style = el.Style;
            if (style?.Width is { } cssW && cssW > 0f) return cssW;
            if (style?.WidthPercent is { } cssPct && cssPct > 0f)
                return Math.Max(0f, innerWidth * cssPct / 100f);
            return ResolveWidth(el, "width", innerWidth);
        }

        void ApplyColWidth(DomElement col)
        {
            if (nextColumn >= colCount) return;
            int span = Math.Clamp(col.GetAttrInt("span", 1), 1, colCount - nextColumn);
            float? w = ResolveColSpecWidth(col);
            if (w.HasValue)
            {
                float per = Math.Max(0f, w.Value / span);
                for (int c = nextColumn; c < Math.Min(nextColumn + span, colCount); c++)
                {
                    colW[c] = Math.Max(colW[c], per);
                    specified[c] = true;
                }
            }
            nextColumn = Math.Min(colCount, nextColumn + span);
        }

        void ApplyColumnGroup(DomElement group)
        {
            var columns = group.Children.OfType<DomElement>()
                .Where(child => child.TagName == "col").ToList();
            if (columns.Count > 0)
            {
                foreach (var col in columns)
                    ApplyColWidth(col);
            }
            else
            {
                ApplyColWidth(group);
            }
        }

        foreach (var node in tableElem.Children)
        {
            if (node is not DomElement e) continue;
            if (e.TagName == "colgroup") ApplyColumnGroup(e);
            else if (e.TagName == "col") ApplyColWidth(e);
        }

        if (rows.Count > 0)
        {
            foreach (var cell in rows[0].Cells)
            {
                if (cell.Col >= colCount) continue;
                int end = Math.Min(cell.ColEnd, colCount);
                if (end <= cell.Col) continue;

                float? w = ResolveColSpecWidth(cell.Box.Element!);
                if (w.HasValue)
                {
                    float per = Math.Max(0f, w.Value / (end - cell.Col));
                    for (int c = cell.Col; c < end; c++)
                    {
                        colW[c] = Math.Max(colW[c], per);
                        specified[c] = true;
                    }
                }
            }
        }

        float used = 0f;
        int free = 0;
        for (int c = 0; c < colCount; c++)
        {
            if (specified[c]) used += colW[c];
            else free++;
        }

        if (free > 0)
        {
            float share = Math.Max(0f, (innerWidth - used) / free);
            for (int c = 0; c < colCount; c++)
                if (!specified[c]) colW[c] = share;
        }
        else if (used > 0f && used < innerWidth - 0.5f)
        {
            float scale = innerWidth / used;
            for (int c = 0; c < colCount; c++)
                colW[c] *= scale;
        }

        return colW;
    }

    private static void ApplyAutoColumnWidthHints(
        DomElement tableElem, float[] minWidths, float[] preferredWidths,
        bool[] hasAuthoredWidth, float available)
    {
        int column = 0;

        float? ResolveColHintWidth(DomElement el)
        {
            var style = el.Style;
            if (style?.Width is { } cssW && cssW > 0f) return cssW;
            if (style?.WidthPercent is { } cssPct && cssPct > 0f && available > 0f)
                return available * cssPct / 100f;
            return ResolveWidth(el, "width", available);
        }

        void ApplyHint(DomElement element)
        {
            if (column >= preferredWidths.Length) return;
            int span = Math.Clamp(element.GetAttrInt("span", 1), 1,
                preferredWidths.Length - column);
            float? width = ResolveColHintWidth(element);
            if (width.HasValue)
            {
                float perCol = width.Value / span;
                for (int i = 0; i < span && column + i < preferredWidths.Length; i++)
                {
                    preferredWidths[column + i] =
                        Math.Max(preferredWidths[column + i], perCol);
                    hasAuthoredWidth[column + i] = true;
                }
            }
            column += span;
        }

        foreach (var node in tableElem.Children)
        {
            if (node is not DomElement element) continue;
            if (element.TagName == "colgroup")
            {
                var columns = element.Children.OfType<DomElement>()
                    .Where(child => child.TagName == "col").ToList();
                if (columns.Count > 0)
                {
                    foreach (var col in columns)
                        ApplyHint(col);
                }
                else
                {
                    ApplyHint(element);
                }
            }
            else if (element.TagName == "col")
            {
                ApplyHint(element);
            }
        }

        for (int i = 0; i < minWidths.Length; i++)
            preferredWidths[i] = Math.Max(preferredWidths[i], minWidths[i]);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Cell content layout (mini block formatter for inside a cell)
    // ─────────────────────────────────────────────────────────────────────────

    private static void LayoutCellContent(
        LayoutBox cell, float cellOuterWidth, ComputedStyle? styleOverride,
        FloatContext? inheritedFloats = null)
    {
        float contentW = Math.Max(0f,
            cellOuterWidth
            - cell.PaddingLeft - cell.PaddingRight
            - cell.BorderLeft - cell.BorderRight);

        float contentX = cell.X + cell.BorderLeft + cell.PaddingLeft;
        float contentY = cell.Y + cell.BorderTop + cell.PaddingTop;
        float currentY = contentY;

        var floats = inheritedFloats ?? new FloatContext();
        var pendingInline = new List<LayoutBox>();
        var cellStyle = styleOverride
                     ?? cell.Element?.Style
                     ?? cell.Parent?.Element?.Style
                     ?? new ComputedStyle();

        if (TableDbg == "2")
        {
            Console.WriteLine($"[aligndbg] tag={cell.Element?.TagName} " +
                $"align_attr={cell.Element?.GetAttr("align") ?? "(none)"} " +
                $"cellStyle.TextAlign={cellStyle.TextAlign} OwnTextAlign={cellStyle.OwnTextAlign}");
        }

        if (styleOverride == null && cell.Element != null && cell.Element.TagName is not ("th" or "caption") &&
            !cell.Element.HasAttr("align") && !cellStyle.OwnTextAlign)
        {
            cellStyle = cellStyle.Clone();
            cellStyle.TextAlign = TextAlign.Left;
        }

        // Bottom margin of the previous block, already included in currentY.
        float prevMargin = 0f;
        bool hasContent = false;
        bool trailingQuirkP = false;
        const bool isCell = true;

        void FlushInlineRun()
        {
            if (pendingInline.Count == 0) return;
            if (!IsWhitespaceRun(pendingInline)) { prevMargin = 0f; hasContent = true; }

            if (!IsWhitespaceRun(pendingInline))
            {
                foreach (var inlineBox in pendingInline)
                {
                    if (!IsAutoButton(inlineBox)) continue;

                    float maxWidth = Math.Max(0f,
                        contentW - inlineBox.MarginLeft - inlineBox.MarginRight
                                 - inlineBox.BorderLeft - inlineBox.BorderRight
                                 - inlineBox.PaddingLeft - inlineBox.PaddingRight);
                    if (inlineBox.Width > maxWidth)
                    {
                        inlineBox.Width = maxWidth;
                        inlineBox.ShrinkToFitCell = true;
                    }
                }

                float inlineH = LayoutEngine.LayoutInlineRun(
                    pendingInline, contentW, contentX, currentY, cellStyle, floats, 0f);
                currentY += inlineH;
            }
            pendingInline.Clear();
        }

        foreach (var child in cell.Children)
        {
            if (child.IsAbsolutelyPositioned) continue;

            if (child.IsFloated)
            {
                PlaceCellFloat(child, contentX, currentY, contentW, cellStyle, floats);
                floats.AddFloat(child);
                continue;
            }

            bool isBlockLevel = child.Element?.TagName == "hr"
                              || child.BoxType is BoxType.Block or BoxType.ListItem
                                                   or BoxType.Anonymous or BoxType.Table;

            if (!isBlockLevel)
            {
                pendingInline.Add(child);
                continue;
            }

            FlushInlineRun();

            child.X = contentX + child.MarginLeft;
            // Old documents: a <p> opening a cell has no top margin.
            bool quirkP = child.Element?.TagName == "p" &&
                          child.Element.OwnerDocument()?.UsesModernQuirks == true;
            float marginTop = quirkP && isCell && !hasContent ? 0f : child.MarginTop;
            // Adjacent vertical margins overlap rather than add up.
            float overlap = Math.Max(0f, Math.Min(prevMargin, marginTop));
            child.Y = currentY + marginTop - overlap;

            ResolveChildPercentageWidth(child, contentW);

            if (child.Width <= 0f)
                child.Width = Math.Max(0f,
                    contentW - child.MarginLeft - child.MarginRight
                             - child.BorderLeft - child.BorderRight
                             - child.PaddingLeft - child.PaddingRight);

            if (child.BoxType is BoxType.Block or BoxType.ListItem or BoxType.Anonymous)
                LayoutInnerBlock(child, child.Width + child.PaddingLeft + child.PaddingRight
                                        + child.BorderLeft + child.BorderRight,
                                 cellStyle, floats);
            else if (child.BoxType == BoxType.Table)
                Layout(child, contentW, floats);

            AlignBlockChild(cell, child, contentX, contentW, cellStyle);

            float borderH = child.BorderTop + child.PaddingTop + child.Height
                          + child.PaddingBottom + child.BorderBottom;
            if (borderH <= 0.01f)
            {
                // An empty block's margins fold into the neighbouring ones.
                float folded = Math.Max(prevMargin, Math.Max(marginTop, child.MarginBottom));
                currentY += folded - prevMargin;
                prevMargin = folded;
            }
            else
            {
                currentY = child.Y + borderH + child.MarginBottom;
                prevMargin = child.MarginBottom;
                hasContent = true;
            }
            trailingQuirkP = quirkP;
        }

        FlushInlineRun();

        if (trailingQuirkP && prevMargin > 0f) currentY -= prevMargin;

        float floatBottom = currentY;
        foreach (var cf in cell.Children)
        {
            if (!cf.IsFloated || cf.IsAbsolutelyPositioned) continue;
            float b = cf.Y + cf.BorderTop + cf.PaddingTop + cf.Height
                    + cf.PaddingBottom + cf.BorderBottom + cf.MarginBottom;
            if (b > floatBottom) floatBottom = b;
        }

        cell.Height = Math.Max(0f, floatBottom - contentY);
        LayoutEngine.LayoutPositionedChildren(cell, contentX, currentY);
    }

    private static void ResolveChildPercentageWidth(LayoutBox child, float contentW)
    {
        if (child.StyleWidthPercent is { } cssPct)
        {
            child.Width = Math.Max(0f, contentW * cssPct / 100f);
            return;
        }

        if (child.Element?.GetAttr("width") is { } htmlWidth &&
            htmlWidth.TrimEnd().EndsWith('%') &&
            float.TryParse(htmlWidth.TrimEnd().TrimEnd('%'),
                NumberStyles.Float, CultureInfo.InvariantCulture, out float htmlPct))
        {
            float resolved = contentW * htmlPct / 100f
                           - child.MarginLeft - child.MarginRight
                           - child.BorderLeft - child.BorderRight
                           - child.PaddingLeft - child.PaddingRight;
            if (resolved > 0f) child.Width = resolved;
        }
    }

    private static void LayoutInnerBlock(
        LayoutBox box, float outerWidth, ComputedStyle containerStyle,
        FloatContext? inheritedFloats = null)
    {
        var blockStyle = box.Element?.Style ?? containerStyle;
        if (containerStyle.TextAlign == TextAlign.Left && box.Element != null &&
            box.Element.TagName != "center" && !box.Element.HasAttr("align") &&
            !blockStyle.OwnTextAlign)
        {
            blockStyle = blockStyle.Clone();
            blockStyle.TextAlign = containerStyle.TextAlign;
        }

        float contentW = Math.Max(0f,
            outerWidth - box.BorderLeft - box.BorderRight
                       - box.PaddingLeft - box.PaddingRight);
        float contentX = box.X + box.BorderLeft + box.PaddingLeft;
        float contentY = box.Y + box.BorderTop + box.PaddingTop;
        float currentY = contentY;

        if (box.ListMarkerInside)
        {
            contentX += 20f;
            contentW = Math.Max(0f, contentW - 20f);
        }

        var floats = inheritedFloats ?? new FloatContext();
        var pendingInline = new List<LayoutBox>();

        // Bottom margin of the previous block, already included in currentY.
        float prevMargin = 0f;
        bool hasContent = false;
        bool trailingQuirkP = false;
        const bool isCell = false;

        void FlushInlineRun()
        {
            if (pendingInline.Count == 0) return;
            if (!IsWhitespaceRun(pendingInline)) { prevMargin = 0f; hasContent = true; }
            if (!IsWhitespaceRun(pendingInline))
            {
                float inlineH = LayoutEngine.LayoutInlineRun(
                    pendingInline, contentW, contentX, currentY, blockStyle, floats, 0f);
                currentY += inlineH;
            }
            pendingInline.Clear();
        }

        foreach (var child in box.Children)
        {
            if (child.IsAbsolutelyPositioned) continue;

            if (child.IsFloated)
            {
                PlaceCellFloat(child, contentX, currentY, contentW, blockStyle, floats);
                floats.AddFloat(child);
                continue;
            }

            bool isBlockLevel = child.Element?.TagName == "hr"
                              || child.BoxType is BoxType.Block or BoxType.ListItem
                                                   or BoxType.Anonymous or BoxType.Table;

            if (!isBlockLevel)
            {
                pendingInline.Add(child);
                continue;
            }

            FlushInlineRun();

            child.X = contentX + child.MarginLeft;
            // Old documents: a <p> opening a cell has no top margin.
            bool quirkP = child.Element?.TagName == "p" &&
                          child.Element.OwnerDocument()?.UsesModernQuirks == true;
            float marginTop = quirkP && isCell && !hasContent ? 0f : child.MarginTop;
            // Adjacent vertical margins overlap rather than add up.
            float overlap = Math.Max(0f, Math.Min(prevMargin, marginTop));
            child.Y = currentY + marginTop - overlap;

            ResolveChildPercentageWidth(child, contentW);

            if (child.Width <= 0f)
                child.Width = Math.Max(0f,
                    contentW - child.MarginLeft - child.MarginRight
                             - child.BorderLeft - child.BorderRight
                             - child.PaddingLeft - child.PaddingRight);

            if (child.BoxType is BoxType.Block or BoxType.ListItem or BoxType.Anonymous)
                LayoutInnerBlock(child, child.Width + child.PaddingLeft + child.PaddingRight
                                        + child.BorderLeft + child.BorderRight,
                                 blockStyle, floats);
            else if (child.BoxType == BoxType.Table)
                Layout(child, contentW, floats);

            AlignBlockChild(box, child, contentX, contentW, blockStyle);

            float borderH = child.BorderTop + child.PaddingTop + child.Height
                          + child.PaddingBottom + child.BorderBottom;
            if (borderH <= 0.01f)
            {
                // An empty block's margins fold into the neighbouring ones.
                float folded = Math.Max(prevMargin, Math.Max(marginTop, child.MarginBottom));
                currentY += folded - prevMargin;
                prevMargin = folded;
            }
            else
            {
                currentY = child.Y + borderH + child.MarginBottom;
                prevMargin = child.MarginBottom;
                hasContent = true;
            }
            trailingQuirkP = quirkP;
        }

        FlushInlineRun();

        if (box.Height <= 0f)
            box.Height = Math.Max(0f, currentY - contentY);
        LayoutEngine.LayoutPositionedChildren(box, contentX, currentY);
    }

    private static void AlignBlockChild(
        LayoutBox parent, LayoutBox child, float contentX, float contentW,
        ComputedStyle parentStyle)
    {
        if (child.Width <= 0f) return;

        string? selfAlign = child.Element?.GetAttr("align")?.Trim().ToLowerInvariant();
        bool centerParent = parent.Element?.TagName == "center"
                         || parentStyle.TextAlign == TextAlign.Center;
        bool centerChild = selfAlign == "center"
                        || (selfAlign == null && child.Element?.TagName == "hr");

        float outerW = child.MarginLeft
                     + child.BorderLeft + child.PaddingLeft
                     + child.Width
                     + child.PaddingRight + child.BorderRight
                     + child.MarginRight;

        float newX = child.X;
        if (child.MarginLeftAuto && child.MarginRightAuto)
        {
            if (outerW < contentW - 1f)
                newX = contentX + (contentW - outerW) / 2f + child.MarginLeft;
        }
        else if (child.MarginLeftAuto)
        {
            if (outerW < contentW - 1f)
                newX = contentX + contentW - outerW + child.MarginLeft;
        }
        else if (!child.MarginRightAuto && (centerParent || centerChild))
        {
            if (outerW < contentW - 1f)
                newX = contentX + (contentW - outerW) / 2f + child.MarginLeft;
        }
        else if (!child.MarginRightAuto && selfAlign == "right")
        {
            if (outerW < contentW - 1f)
                newX = contentX + contentW - outerW + child.MarginLeft;
        }

        float dx = newX - child.X;
        if (Math.Abs(dx) > 0.5f)
            OffsetTree(child, dx, 0f);
    }

    private static void PlaceCellFloat(
        LayoutBox box, float contentX, float currentY,
        float contentW, ComputedStyle containerStyle, FloatContext floats)
    {
        float provX = contentX;
        float provY = currentY;
        box.X = provX;
        box.Y = provY;

        if (box.BoxType == BoxType.Table)
        {
            Layout(box, contentW);
        }
        else
        {
            if (box.Width <= 0f)
                box.Width = Math.Max(20f, contentW / 3f);
            float outerW = box.Width + box.MarginLeft + box.MarginRight
                                 + box.BorderLeft + box.BorderRight
                                 + box.PaddingLeft + box.PaddingRight;
            LayoutInnerBlock(box, outerW, containerStyle);
        }

        float boxW = box.BorderLeft + box.BorderRight
                   + box.PaddingLeft + box.PaddingRight
                   + box.Width;

        float fitW = boxW + box.MarginLeft + box.MarginRight;

        float top = currentY + box.MarginTop;
        float y = top;
        if (floats.HasFloats)
        {
            var candidates = new List<float> { top };
            foreach (float bottom in floats.FloatBottoms())
                if (bottom > top + 0.5f)
                    candidates.Add(bottom);
            candidates.Sort();

            bool placed = false;
            foreach (float cand in candidates)
            {
                float leftEdge = Math.Max(contentX, floats.GetLeftEdge(cand));
                float rightEdge = floats.GetRightEdge(cand);
                if (rightEdge == float.MaxValue)
                    rightEdge = contentX + contentW;
                rightEdge = Math.Min(rightEdge, contentX + contentW);
                if (rightEdge - leftEdge >= fitW) { y = cand; placed = true; break; }
            }
            if (!placed && candidates.Count > 0)
                y = candidates[^1];
        }

        float newX;
        if (box.FloatSide == FloatValue.Right)
        {
            float boundary = contentX + contentW;
            float re = floats.GetRightEdge(y);
            if (re != float.MaxValue)
                boundary = Math.Min(boundary, re);
            newX = boundary - boxW - box.MarginRight;
        }
        else
        {
            newX = Math.Max(contentX, floats.GetLeftEdge(y)) + box.MarginLeft;
        }

        float dx = newX - provX;
        float dy = y - provY;
        box.X = newX;
        box.Y = y;
        if (Math.Abs(dx) > 0.01f || Math.Abs(dy) > 0.01f)
            foreach (var child in box.Children)
                OffsetTree(child, dx, dy);
    }

    private static bool IsWhitespaceRun(List<LayoutBox> run) =>
        run.Count > 0 && run.All(b =>
            b.TextRun != null && LayoutEngine.IsAsciiWhitespaceOnly(b.TextRun));

    private static void OffsetChildren(LayoutBox box, float dx, float dy)
    {
        foreach (var child in box.Children)
            OffsetTree(child, dx, dy);
    }

    private static void OffsetTree(LayoutBox box, float dx, float dy)
    {
        box.X += dx;
        box.Y += dy;

        if (dy != 0f && !string.IsNullOrEmpty(box.TextRun) &&
            box.BoxType == BoxType.Inline)
        {
            box.Y = MathF.Round(box.Y);
        }

        foreach (var child in box.Children)
            OffsetTree(child, dx, dy);
    }

    // One entry per column declared by <col>/<colgroup>; null where neither sets align.
    private static List<string?> ColumnAligns(DomElement tableElem)
    {
        var aligns = new List<string?>();

        void Add(DomElement column, string? groupAlign)
        {
            string? align = column.GetAttr("align") ?? groupAlign;
            // The cap matches no real table; it stops a hostile span from eating memory.
            int span = Math.Clamp(column.GetAttrInt("span", 1), 1, 1000);
            for (int i = 0; i < span; i++) aligns.Add(align);
        }

        foreach (var element in tableElem.Children.OfType<DomElement>())
        {
            if (element.TagName == "col")
                Add(element, null);
            else if (element.TagName == "colgroup")
            {
                var columns = element.Children.OfType<DomElement>()
                    .Where(child => child.TagName == "col").ToList();
                if (columns.Count == 0) Add(element, null);
                else foreach (var column in columns) Add(column, element.GetAttr("align"));
            }
        }
        return aligns;
    }

    // HTML 4.01 order: the cell, then its column, then its row, then its row group.
    private static ComputedStyle? InheritCellAlign(LayoutBox cell, DomElement? rowElem, string? columnAlign)
    {
        if (rowElem == null || cell.Element == null) return null;
        if (cell.Element.HasAttr("align") || cell.Element.Style?.OwnTextAlign == true) return null;

        var section = rowElem.Parent as DomElement;
        string? inherited = (columnAlign ?? rowElem.GetAttr("align") ??
            (section?.TagName is "tbody" or "thead" or "tfoot" ? section.GetAttr("align") : null))
            ?.Trim().ToLowerInvariant();
        if (inherited is not ("center" or "right" or "justify" or "left"))
            return null;

        var style = cell.Element.Style;
        if (style == null) return null;

        var clone = style.Clone();
        clone.TextAlign = inherited switch
        {
            "center" => TextAlign.Center,
            "right" => TextAlign.Right,
            "justify" => TextAlign.Justify,
            _ => TextAlign.Left
        };
        return clone;
    }

    private static string ResolveVAlign(DomElement? cellElem, DomElement? rowElem)
    {
        if (cellElem?.Style is { OwnVerticalAlign: true } css)
            return css.VerticalAlign switch
            {
                VerticalAlign.Top => "top",
                VerticalAlign.Bottom => "bottom",
                VerticalAlign.Middle => "middle",
                _ => "baseline"
            };

        string? v = cellElem?.GetAttr("valign")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(v))
            v = rowElem?.GetAttr("valign")?.Trim().ToLowerInvariant();
        return v switch
        {
            "top" => "top",
            "bottom" => "bottom",
            "baseline" => "baseline",
            "middle" or "center" => "middle",
            _ => "middle"
        };
    }

    private static CaptionSideValue GetCaptionSide(LayoutBox captionBox)
    {
        var tableStyle = captionBox.Parent?.Element?.Style;
        if (tableStyle?.OwnCaptionSide == true)
            return tableStyle.CaptionSide;

        var captionStyle = captionBox.Element?.Style;
        if (captionStyle?.OwnCaptionSide == true)
            return captionStyle.CaptionSide;

        string align = captionBox.Element?.GetAttrOrDefault("align", "").Trim().ToLowerInvariant() ?? "";
        return align == "bottom" ? CaptionSideValue.Bottom : CaptionSideValue.Top;
    }

    private static float CaptionOuterHeight(LayoutBox captionBox) =>
        captionBox.Height + captionBox.PaddingTop + captionBox.BorderTop
        + captionBox.PaddingBottom + captionBox.BorderBottom;

    // ─────────────────────────────────────────────────────────────────────────
    // Cell grid construction (handles tbody/thead/tfoot nesting + tag soup)
    // ─────────────────────────────────────────────────────────────────────────

    private sealed record CellEntry(
        LayoutBox Box, int Col, int ColEnd, int RowSpan, int RowIndex);

    private sealed record RowEntry(LayoutBox? RowBox, List<CellEntry> Cells);

    private static List<RowEntry> BuildRowList(LayoutBox tableBox)
    {
        var theadRows = new List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)>();
        var bodyRows = new List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)>();
        var tfootRows = new List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)>();
        int nextGroupId = 1;

        List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)> CurrentBucket(LayoutBox? group)
        {
            string? tag = group?.Element?.TagName;
            var display = group?.Element?.Style?.Display;
            return tag == "thead" || display == DisplayValue.TableHeaderGroup
                ? theadRows
                : tag == "tfoot" || display == DisplayValue.TableFooterGroup
                    ? tfootRows
                    : bodyRows;
        }

        void AddRow(List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)> bucket,
            LayoutBox? trBox, IEnumerable<LayoutBox> cellBoxes, int groupId)
        {
            bucket.Add((trBox, cellBoxes.ToList(), groupId));
        }

        List<LayoutBox>? strayCells = null;
        int looseGroupId = nextGroupId++;

        void FlushStray()
        {
            if (strayCells != null)
            {
                AddRow(bodyRows, null, strayCells, looseGroupId);
                strayCells = null;
            }
        }

        foreach (var child in tableBox.Children)
        {
            if (IsRowGroup(child))
            {
                FlushStray();
                int groupId = nextGroupId++;
                var bucket = CurrentBucket(child);
                foreach (var trBox in child.Children)
                    if (IsRow(trBox))
                        AddRow(bucket, trBox, trBox.Children, groupId);
                looseGroupId = nextGroupId++;
            }
            else if (IsRow(child))
            {
                FlushStray();
                AddRow(bodyRows, child, child.Children, looseGroupId);
            }
            else if (IsCell(child))
            {
                strayCells ??= new List<LayoutBox>();
                strayCells.Add(child);
            }
            else
            {
                FlushStray();
            }
        }
        FlushStray();

        var sourceRows = new List<(LayoutBox? RowBox, List<LayoutBox> Cells, int GroupId)>(
            theadRows.Count + bodyRows.Count + tfootRows.Count);
        sourceRows.AddRange(theadRows);
        sourceRows.AddRange(bodyRows);
        sourceRows.AddRange(tfootRows);

        var result = new List<RowEntry>(sourceRows.Count);
        var occupiedThrough = new Dictionary<int, int>();
        int prevGroupId = -1;

        for (int rowIndex = 0; rowIndex < sourceRows.Count; rowIndex++)
        {
            var (rowBox, cells, groupId) = sourceRows[rowIndex];
            if (groupId != prevGroupId)
            {
                // Rowspans cannot cross row-group boundaries (HTML/CSS spec).
                occupiedThrough.Clear();
                prevGroupId = groupId;
            }

            result.Add(new RowEntry(rowBox,
                BuildRowCells(cells, occupiedThrough, rowIndex)));
        }

        return result;
    }

    private static List<CellEntry> BuildRowCells(
        IEnumerable<LayoutBox> cellBoxes,
        Dictionary<int, int> occupiedThrough,
        int rowIndex)
    {
        var row = new List<CellEntry>();

        int col = 0;
        foreach (var cellBox in cellBoxes)
        {
            if (!IsCell(cellBox)) continue;

            while (occupiedThrough.TryGetValue(col, out int until) && until >= rowIndex)
                col++;

            int colSpan = GetColSpan(cellBox.Element);
            int rowSpan = GetRowSpan(cellBox.Element);

            row.Add(new CellEntry(cellBox, col, col + colSpan, rowSpan, rowIndex));

            int lastOccupied = rowIndex + rowSpan - 1;
            for (int c = col; c < col + colSpan; c++)
                occupiedThrough[c] = lastOccupied;

            col += colSpan;
        }

        return row;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Column width measurement
    // ─────────────────────────────────────────────────────────────────────────

    private static float MeasureCellMin(LayoutBox cell, float cellPadding, float horizontalBorderWidth)
    {
        float v = Math.Max(1f, MeasureMin(cell, includeOwnWidth: IsCaption(cell)))
            + cellPadding + horizontalBorderWidth;
        if (TableDbg == "1" && v > 200f)
        {
            Console.WriteLine($"[cellmin] cell <{cell.Element?.TagName} width={cell.Element?.GetAttr("width")}> = {v:0.#}");
            foreach (var ch in cell.Children)
                Console.WriteLine($"[cellmin]   child <{ch.Element?.TagName ?? "text"}> type={ch.BoxType} text='{(ch.TextRun ?? "").TruncD(40)}' -> {MeasureMin(ch):0.#}");
        }
        return v;
    }

    private const float MinimumAutoButtonWidth = 32f;

    private static bool IsAutoButton(LayoutBox box)
    {
        var element = box.Element;
        if (element == null || box.BoxType != BoxType.Replaced ||
            !string.IsNullOrEmpty(element.GetAttr("width")) ||
            element.Style?.Width.HasValue == true ||
            element.Style?.WidthPercent.HasValue == true)
            return false;

        if (element.TagName == "button") return true;
        if (element.TagName != "input") return false;

        string type = element.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
        return type is "submit" or "reset" or "button";
    }

    private static string TruncD(this string s, int n) =>
        s.Length <= n ? s : s[..n] + "…";

    private const float PrefWidthSlack = 0.5f;

    private static float MeasureCellPref(LayoutBox cell, float cellPadding, float horizontalBorderWidth) =>
        Math.Max(1f, MeasurePref(cell, includeOwnWidth: IsCaption(cell)))
        + PrefWidthSlack + cellPadding + horizontalBorderWidth;

    // ─────────────────────────────────────────────────────────────────────────
    // Cached cell measurement (incremental layout)
    //
    // MeasureCellMin/Pref are pure functions of a cell's box subtree.  When
    // the engine is re-laying a table incrementally, clean cells (nothing
    // dirty beneath them) produce identical measures to the previous pass,
    // so the values are cached per element and reused instead of walking
    // every text run and nested table again.  The cache is invalidated the
    // same way box adoption is: any mutation marks the element's state
    // cleared (LayoutInvalidation.ForgetInputs), and GetCellMetrics refuses
    // dirty subtrees, so a stale value can never be served.
    // ─────────────────────────────────────────────────────────────────────────

    private static float CachedCellMin(LayoutBox cell, float cellPadding, float horizontalBorderWidth)
    {
        if (cell.Element != null &&
            LayoutInvalidation.GetCellMetrics(cell.Element) is { } m &&
            m.MinWidth > 0f)
            return m.MinWidth;
        float v = MeasureCellMin(cell, cellPadding, horizontalBorderWidth);
        if (cell.Element != null)
            LayoutInvalidation.SetCellMetrics(cell.Element, new CellMetrics(
                v, 0f, 0f, 0f, 0f));
        return v;
    }

    private static float CachedCellPref(LayoutBox cell, float cellPadding, float horizontalBorderWidth)
    {
        if (cell.Element != null &&
            LayoutInvalidation.GetCellMetrics(cell.Element) is { } m &&
            m.PrefWidth > 0f)
            return m.PrefWidth;
        float v = MeasureCellPref(cell, cellPadding, horizontalBorderWidth);
        if (cell.Element != null)
            LayoutInvalidation.SetCellMetrics(cell.Element, new CellMetrics(
                0f, v, 0f, 0f, 0f));
        return v;
    }

    // A cell's authored width is applied by ResolveCellWidth; measuring it here
    // too counts padding and border twice. Captions have no such second step.
    private static bool IsCaption(LayoutBox box) => box.Element?.TagName == "caption";

    private static (float Top, float Right, float Bottom, float Left)
        ResolveCellBorderWidths(LayoutBox cell, float tableBorderWidth)
    {
        var style = cell.Element?.Style;
        return (
            Resolve(style?.OwnBorderTopStyle, style?.BorderTopStyle, cell.BorderTop),
            Resolve(style?.OwnBorderRightStyle, style?.BorderRightStyle, cell.BorderRight),
            Resolve(style?.OwnBorderBottomStyle, style?.BorderBottomStyle, cell.BorderBottom),
            Resolve(style?.OwnBorderLeftStyle, style?.BorderLeftStyle, cell.BorderLeft));

        float Resolve(bool? ownsStyle, BorderStyleValue? borderStyle, float layoutWidth) =>
            ownsStyle == true && borderStyle is BorderStyleValue.None or BorderStyleValue.Hidden
                ? 0f
                // border="N" sizes the outer frame only; cells get at most 1px.
                : layoutWidth > 0f ? layoutWidth : Math.Min(tableBorderWidth, 1f);
    }

    private static (float Top, float Right, float Bottom, float Left) ResolveCellPadding(
        LayoutBox cell, float tablePadding)
    {
        var style = cell.Element?.Style;
        return (
            style?.OwnPaddingTop == true ? Math.Max(0f, style.PaddingTop) : tablePadding,
            style?.OwnPaddingRight == true ? Math.Max(0f, style.PaddingRight) : tablePadding,
            style?.OwnPaddingBottom == true ? Math.Max(0f, style.PaddingBottom) : tablePadding,
            style?.OwnPaddingLeft == true ? Math.Max(0f, style.PaddingLeft) : tablePadding);
    }

    internal static float MeasureInlineCellPreferredWidth(LayoutBox cell) =>
        Math.Max(1f, MeasurePref(cell)) + cell.PaddingLeft + cell.PaddingRight
        + cell.BorderLeft + cell.BorderRight;

    internal static float MeasureShrinkToFitContentWidth(LayoutBox box, float availableWidth)
    {
        float minimum = MeasureMin(box, includePercentageWidth: true);
        float preferred = MeasurePref(box, includePercentageWidth: true);
        return Math.Min(Math.Max(minimum, Math.Max(0f, availableWidth)), preferred);
    }

    // A ruby pair is as wide as its wider half, not the two added together.
    private struct RubyRun
    {
        private DomElement? _ruby;
        private float _base, _annotation;

        // Returns how much the line grows by adding this piece.
        public float Add(DomElement ruby, bool isAnnotation, float width)
        {
            if (ruby != _ruby || (!isAnnotation && _annotation > 0f))
                this = new RubyRun { _ruby = ruby };

            float before = Math.Max(_base, _annotation);
            if (isAnnotation) _annotation += width;
            else _base += width;
            return Math.Max(_base, _annotation) - before;
        }
    }

    private static float MeasureMin(LayoutBox box, bool includePercentageWidth = false,
        bool includeOwnWidth = true)
    {
        // A sideways marquee scrolls its content inside whatever width it gets, so the
        // text must not stretch the table around it even though it never wraps.
        if (box.Element?.TagName == "marquee" &&
            box.Element.GetAttrOrDefault("direction", "left").Trim().ToLowerInvariant()
                is not ("up" or "down"))
            return includeOwnWidth ? MeasureSpecifiedOuterWidth(box, includePercentageWidth) : 0f;

        // Nowrap content has no break points, so its narrowest is its unwrapped width.
        if (box.BoxType != BoxType.Table && box.Element?.Style?.WhiteSpace == WhiteSpaceValue.Nowrap)
            return MeasurePref(box, includePercentageWidth, includeOwnWidth);

        float m = 0f;
        if (includeOwnWidth)
            m = Math.Max(m, MeasureSpecifiedOuterWidth(box, includePercentageWidth));

        if (!string.IsNullOrEmpty(box.TextRun))
        {
            var style = box.Element?.Style;
            if (style != null)
            {
                if (style.WhiteSpace == WhiteSpaceValue.Pre)
                {
                    foreach (var line in box.TextRun.Split('\n'))
                        m = Math.Max(m, InlineLayout.MeasureTextWidth(line, style));
                }
                else
                {
                    bool wraps = style.WhiteSpace != WhiteSpaceValue.Nowrap;
                    foreach (var word in box.TextRun.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int from = 0, cut;
                        while (wraps && (cut = InlineLayout.HyphenBreak(word, from)) >= 0)
                        {
                            string piece = word[from..cut];
                            if (piece[^1] == InlineLayout.SoftHyphen) piece += "-";
                            m = Math.Max(m, InlineLayout.MeasureTextWidth(piece, style));
                            from = cut;
                        }
                        m = Math.Max(m, InlineLayout.MeasureTextWidth(word[from..], style));
                    }
                }
            }
            else
            {
                float charW = 16f * 0.55f;
                foreach (var word in box.TextRun.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    m = Math.Max(m, word.Length * charW);
            }
        }
        else if (box.BoxType is BoxType.Replaced or BoxType.InlineBlock or BoxType.Frame)
        {
            m = Math.Max(1f, box.Width
                + box.MarginLeft + box.MarginRight
                + box.BorderLeft + box.BorderRight
                + box.PaddingLeft + box.PaddingRight);
            if (IsAutoButton(box))
                m = Math.Min(m, MinimumAutoButtonWidth
                    + box.MarginLeft + box.MarginRight
                    + box.BorderLeft + box.BorderRight
                    + box.PaddingLeft + box.PaddingRight);
        }

        if (box.BoxType == BoxType.Table)
            return Math.Max(m, EstimateTableWidth(box, min: true));

        float run = 0f;
        var rubyRun = new RubyRun();
        string? previousText = null;
        foreach (var child in box.Children)
        {
            if (IsOutOfFlowChild(box, child)) continue;

            // An earlier layout pass may already have split a hyphenated word
            // into sibling fragments; don't glue them back into one run.
            if (previousText is [.., var letter, '-'] && char.IsLetter(letter) &&
                EdgeText(child, leading: true) is [var first, ..] && char.IsLetter(first) &&
                child.Element?.Style?.WhiteSpace != WhiteSpaceValue.Nowrap)
            {
                m = Math.Max(m, run);
                run = 0f;
                rubyRun = default;
            }
            previousText = EdgeText(child, leading: false);

            if (IsBlockLevelBox(child))
            {
                m = Math.Max(m, run);
                run = 0f;
                rubyRun = default;
                m = Math.Max(m, MeasureBlockChild(child, MeasureMin));
            }
            else if (child.Element?.TagName is "br" or "wbr")
            {
                m = Math.Max(m, run);
                run = 0f;
                rubyRun = default;
            }
            else if (!string.IsNullOrEmpty(child.TextRun) &&
                     LayoutEngine.IsAsciiWhitespaceOnly(child.TextRun))
            {
                m = Math.Max(m, run);
                run = 0f;
                rubyRun = default;
            }
            else
            {
                if (StartsEdgeWhitespace(child)) { m = Math.Max(m, run); run = 0f; rubyRun = default; }
                float childMin = MeasureMin(child);
                run += InlineLayout.FindRuby(child, out bool isAnnotation) is { } ruby
                    ? rubyRun.Add(ruby, isAnnotation, childMin)
                    : childMin;
                if (EndsEdgeWhitespace(child)) { m = Math.Max(m, run); run = 0f; rubyRun = default; }
            }
        }

        if (box.Element?.TagName is "ul" or "ol" or "menu" or "dir")
        {
            m = Math.Max(m, run);
            m += box.PaddingLeft + box.PaddingRight
               + box.BorderLeft + box.BorderRight
               + box.MarginLeft + box.MarginRight;
            return m;
        }

        return Math.Max(m, run);
    }

    // Absolute and fixed boxes take no room in their parent. Text inside one shares
    // its element, and must still count when that box itself is being measured.
    private static bool IsOutOfFlowChild(LayoutBox parent, LayoutBox child) =>
        child.IsAbsolutelyPositioned && child.TextRun == null && child.Element != parent.Element;

    private static string? EdgeText(LayoutBox b, bool leading)
    {
        if (!string.IsNullOrEmpty(b.TextRun)) return b.TextRun;
        var kids = b.Children;
        if (kids == null || kids.Count == 0) return null;
        return EdgeText(leading ? kids[0] : kids[kids.Count - 1], leading);
    }

    private static bool StartsEdgeWhitespace(LayoutBox b)
    {
        var t = EdgeText(b, leading: true);
        return t != null && t.Length > 0 && LayoutEngine.IsAsciiWhitespace(t[0]);
    }

    private static bool EndsEdgeWhitespace(LayoutBox b)
    {
        var t = EdgeText(b, leading: false);
        return t != null && t.Length > 0 && LayoutEngine.IsAsciiWhitespace(t[^1]);
    }

    private static float MeasureFragmentedTextWidth(string text, ComputedStyle style)
    {
        float maxLine = 0f;
        foreach (var line in text.Split('\n'))
        {
            float total = 0f;
            int i = 0, n = line.Length;
            while (i < n)
            {
                int sp = line.IndexOf(' ', i);
                int end = sp < 0 ? n : sp;
                if (end > i)
                    total += InlineLayout.MeasureTextWidth(line[i..end], style);
                if (sp < 0) break;
                total += InlineLayout.MeasureTextWidth(" ", style);
                i = sp + 1;
            }
            for (int j = 1; j < n; j++)
                if (line[j] == ' ' || line[j - 1] == ' ')
                    total += style.LetterSpacing;
            if (total > maxLine) maxLine = total;
        }
        return maxLine;
    }

    private static float MeasurePref(LayoutBox box, bool includePercentageWidth = false,
        bool includeOwnWidth = true)
    {
        float p = 0f;
        if (includeOwnWidth)
            p = Math.Max(p, MeasureSpecifiedOuterWidth(box, includePercentageWidth));

        if (!string.IsNullOrEmpty(box.TextRun))
        {
            var style = box.Element?.Style;
            if (style != null)
                p = Math.Max(p, MeasureFragmentedTextWidth(box.TextRun, style));
            else
                p = Math.Max(p, box.TextRun.Length * (16f * 0.55f));
        }
        else if (box.BoxType is BoxType.Replaced or BoxType.InlineBlock or BoxType.Frame)
        {
            p = Math.Max(1f, box.Width
                + box.MarginLeft + box.MarginRight
                + box.BorderLeft + box.BorderRight
                + box.PaddingLeft + box.PaddingRight);
        }
        if (box.BoxType == BoxType.Table)
            return Math.Max(p, EstimateTableWidth(box, min: false));

        float run = 0f;
        bool runHasContent = false;
        float pendingSpace = 0f;
        var rubyRun = new RubyRun();

        foreach (var child in box.Children)
        {
            if (IsOutOfFlowChild(box, child)) continue;

            if (IsBlockLevelBox(child))
            {
                p = Math.Max(p, run);
                run = 0f;
                rubyRun = default;
                runHasContent = false;
                pendingSpace = 0f;
                p = Math.Max(p, MeasureBlockChild(child, MeasurePref));
                continue;
            }

            if (child.Element?.TagName is "br" or "wbr")
            {
                p = Math.Max(p, run);
                run = 0f;
                rubyRun = default;
                runHasContent = false;
                pendingSpace = 0f;
                continue;
            }

            if (child.TextRun != null && LayoutEngine.IsAsciiWhitespaceOnly(child.TextRun))
            {
                // Spaces inside a pair count towards their own half.
                if (InlineLayout.FindRuby(child, out bool spaceInRt) is { } spacedRuby)
                {
                    if (child.Element?.Style is { } spaceStyle)
                        run += rubyRun.Add(spacedRuby, spaceInRt,
                            InlineLayout.MeasureTextWidth(" ", spaceStyle));
                    continue;
                }

                if (runHasContent)
                {
                    var style = child.Element?.Style;
                    pendingSpace = style != null
                        ? Math.Max(pendingSpace, InlineLayout.MeasureTextWidth(" ", style))
                        : Math.Max(pendingSpace, 16f * 0.55f);
                }
                continue;
            }

            float childWidth = MeasurePref(child);

            // The child is measured without its edge spaces. Hand them back as
            // pending spaces, or "a</a> | <a>b" sizes the cell too narrow.
            var edgeStyle = child.Element?.Style;
            float edgeSpace = edgeStyle != null
                ? InlineLayout.MeasureTextWidth(" ", edgeStyle)
                : 16f * 0.55f;
            if (runHasContent && StartsEdgeWhitespace(child))
                pendingSpace = Math.Max(pendingSpace, edgeSpace);

            if (pendingSpace > 0f && runHasContent)
                run += pendingSpace;
            pendingSpace = 0f;

            if (child.TextRun != null && child.TextRun.Length > 0 &&
                !LayoutEngine.IsAsciiWhitespaceOnly(child.TextRun))
            {
                var trimmed = TrimAsciiEdgeWhitespace(child.TextRun);
                if (trimmed != child.TextRun)
                {
                    var style = child.Element?.Style;
                    if (style != null)
                        childWidth = MeasureFragmentedTextWidth(trimmed, style);
                    else
                        childWidth = trimmed.Length * (16f * 0.55f);
                }
            }

            run += InlineLayout.FindRuby(child, out bool inRt) is { } owner
                ? rubyRun.Add(owner, inRt, childWidth)
                : childWidth;
            runHasContent = childWidth > 0.01f || child.Height > 0.01f;
            if (runHasContent && EndsEdgeWhitespace(child))
                pendingSpace = edgeSpace;
        }

        if (box.Element?.TagName is "ul" or "ol" or "menu" or "dir")
        {
            p = Math.Max(p, run);
            p += box.PaddingLeft + box.PaddingRight
               + box.BorderLeft + box.BorderRight
               + box.MarginLeft + box.MarginRight;
            return p;
        }

        return Math.Max(p, run);
    }

    private static float MeasureSpecifiedOuterWidth(LayoutBox box, bool includePercentageWidth)
    {
        var element = box.Element;
        var style = element?.Style;
        bool hasFixedHtmlWidth =
            element?.GetAttr("width") is { } widthAttr &&
            float.TryParse(widthAttr.Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out _);
        bool hasPercentageHtmlWidth =
            element?.GetAttr("width")?.Trim().EndsWith('%') == true;
        bool hasPercentageWidth = style?.WidthPercent != null || hasPercentageHtmlWidth;
        if (box.Width <= 0f || (style?.Width == null && !hasFixedHtmlWidth &&
            !(includePercentageWidth && hasPercentageWidth)))
            return 0f;

        return box.Width + box.MarginLeft + box.MarginRight +
            box.BorderLeft + box.BorderRight +
            box.PaddingLeft + box.PaddingRight;
    }

    // A block child needs room for its own margin, border and padding, or a
    // float around a padded display:block link wraps its text.
    private static float MeasureBlockChild(
        LayoutBox child, Func<LayoutBox, bool, bool, float> measure)
    {
        // Tables and lists already account for their own box.
        if (child.BoxType is not (BoxType.Block or BoxType.ListItem) ||
            child.Element?.TagName is "ul" or "ol" or "menu" or "dir")
            return measure(child, false, true);

        float chrome = child.MarginLeft + child.MarginRight
            + child.BorderLeft + child.BorderRight
            + child.PaddingLeft + child.PaddingRight;
        return Math.Max(MeasureSpecifiedOuterWidth(child, false),
            measure(child, false, false) + chrome);
    }

    private static string TrimAsciiEdgeWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        int start = 0, end = text.Length;
        while (start < end && LayoutEngine.IsAsciiWhitespace(text[start])) start++;
        while (end > start && LayoutEngine.IsAsciiWhitespace(text[end - 1])) end--;
        return start == 0 && end == text.Length ? text : text[start..end];
    }

    private static bool IsBlockLevelBox(LayoutBox b) =>
        b.Element?.TagName == "hr"
        || b.BoxType is
            BoxType.Block or BoxType.Table or BoxType.ListItem
            or BoxType.Anonymous or BoxType.TableRow or BoxType.TableCell
            or BoxType.TableCaption;

    /// <summary>
    /// Width estimate for a nested table while measuring an outer cell.
    /// </summary>
    private static float EstimateTableWidth(LayoutBox tableBox, bool min)
    {
        var elem = tableBox.Element;
        float? attrPx = ResolveWidth(elem, "width", 0f);
        float? explicitPx = attrPx
            ?? (elem?.Style?.Width is > 0f ? elem.Style.Width : null);
        // A CSS or fixed-layout width is final; a width="" attribute is only a
        // floor, so the content still has to be measured.
        if (explicitPx is > 0f &&
            (attrPx == null || elem?.Style?.TableLayout == TableLayoutValue.Fixed))
            return explicitPx.Value;

        var rows = BuildRowList(tableBox);
        int colCount = 0;
        foreach (var row in rows)
            foreach (var cell in row.Cells)
                colCount = Math.Max(colCount, cell.ColEnd);
        if (colCount == 0) return Math.Max(0f, explicitPx ?? 0f);

        bool isCssTable = elem != null && !elem.TagName.Equals("table", StringComparison.OrdinalIgnoreCase);
        bool collapsed = elem?.Style?.BorderCollapse == BorderCollapseValue.Collapse;
        float spacingX = collapsed
            ? 0f
            : (elem?.Style?.BorderSpacingX ?? 0f) > 0f
                ? elem!.Style!.BorderSpacingX
                : isCssTable ? 0f : Math.Max(0f, GetPx(elem, "cellspacing", 2f));
        float cellPadding = isCssTable ? 0f : Math.Max(0f, GetPx(elem, "cellpadding", 1f));
        float borderWidth = elem == null || isCssTable || StyleResolver.HasTableRules(elem)
            ? 0f : ResolveBorderWidth(elem);
        float frameW = (tableBox.BorderLeft > 0f ? tableBox.BorderLeft : borderWidth) +
                       (tableBox.BorderRight > 0f ? tableBox.BorderRight : borderWidth);

        var colW = new float[colCount];
        foreach (var row in rows)
        {
            foreach (var entry in row.Cells)
            {
                if (entry.ColEnd - entry.Col > 1 || entry.Col >= colCount) continue;
                var pad = ResolveCellPadding(entry.Box, cellPadding);
                var brd = ResolveCellBorderWidths(entry.Box, borderWidth);
                float hChrome = pad.Left + pad.Right + brd.Left + brd.Right;
                float cellW = min
                    ? CachedCellMin(entry.Box, pad.Left + pad.Right, brd.Left + brd.Right)
                    : CachedCellPref(entry.Box, pad.Left + pad.Right, brd.Left + brd.Right);
                float? expl = ResolveCellWidth(entry.Box.Element, 0f, pad.Left + pad.Right, brd.Left + brd.Right);
                if (expl.HasValue && !(min && attrPx.HasValue))
                    cellW = Math.Max(cellW, expl.Value);
                colW[entry.Col] = Math.Max(colW[entry.Col], cellW);
            }
        }

        foreach (var row in rows)
        {
            foreach (var entry in row.Cells)
            {
                int span = entry.ColEnd - entry.Col;
                if (span <= 1 || entry.Col >= colCount) continue;
                int end = Math.Min(entry.ColEnd, colCount);
                int eff = end - entry.Col;
                if (eff <= 0) continue;

                var pad = ResolveCellPadding(entry.Box, cellPadding);
                var brd = ResolveCellBorderWidths(entry.Box, borderWidth);
                float cellW = min
                    ? CachedCellMin(entry.Box, pad.Left + pad.Right, brd.Left + brd.Right)
                    : CachedCellPref(entry.Box, pad.Left + pad.Right, brd.Left + brd.Right);
                float? expl = ResolveCellWidth(entry.Box.Element, 0f, pad.Left + pad.Right, brd.Left + brd.Right);
                if (expl.HasValue && !(min && attrPx.HasValue))
                    cellW = Math.Max(cellW, expl.Value);

                float sum = 0f;
                for (int c = entry.Col; c < end; c++) sum += colW[c];
                float deficit = cellW - sum - spacingX * (eff - 1);
                if (deficit > 0.5f)
                {
                    if (sum <= 0.01f) colW[entry.Col] += deficit;
                    else
                        for (int c = entry.Col; c < end; c++)
                            colW[c] += deficit * (colW[c] / sum);
                }
            }
        }

        return Math.Max(explicitPx ?? 0f, colW.Sum() + spacingX * (colCount + 1) + frameW);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Structural predicates
    // ─────────────────────────────────────────────────────────────────────────

    private static bool IsRowGroup(LayoutBox b) =>
        b.Element?.TagName is "tbody" or "thead" or "tfoot" ||
        b.Element?.Style?.Display is DisplayValue.TableRowGroup or
            DisplayValue.TableHeaderGroup or DisplayValue.TableFooterGroup;

    private static bool IsRow(LayoutBox b) =>
        b.BoxType == BoxType.TableRow || b.Element?.TagName == "tr";

    private static bool IsCell(LayoutBox b) =>
        b.BoxType == BoxType.TableCell || b.Element?.TagName is "td" or "th";

    // ─────────────────────────────────────────────────────────────────────────
    // Attribute helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static int GetColSpan(DomElement? e) =>
        Math.Max(1, e?.GetAttrInt("colspan", 1) ?? 1);

    private static int GetRowSpan(DomElement? e)
    {
        int v = e?.GetAttrInt("rowspan", 1) ?? 1;
        if (v == 0) return 1_000_000;
        return Math.Max(1, v);
    }

    private static float GetPx(DomElement? e, string attr, float def)
    {
        var v = e?.GetAttr(attr);
        if (string.IsNullOrWhiteSpace(v)) return def;
        return float.TryParse(v.Trim(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out float r) ? r : def;
    }

    private static float ResolveBorderWidth(DomElement e)
    {
        if (!e.HasAttr("border")) return 0f;
        var v = e.GetAttr("border");
        if (string.IsNullOrWhiteSpace(v)) return 1f;
        return float.TryParse(v.Trim(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out float b) ? Math.Max(0f, b) : 1f;
    }

    private static float? ResolveWidth(DomElement? e, string attr, float available)
    {
        if (e == null) return null;
        string? v = e.GetAttr(attr);
        if (string.IsNullOrEmpty(v)) return null;

        string t = v.Trim();
        if (t.EndsWith('%'))
        {
            if (float.TryParse(t[..^1], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out float pct) && available > 0)
                return available * pct / 100f;
            return null;
        }

        return float.TryParse(t, NumberStyles.Float,
            CultureInfo.InvariantCulture, out float px) ? px : null;
    }

    private static float? ResolveCellWidth(
        DomElement? element, float available, float horizontalPadding,
        float horizontalBorderWidth)
    {
        var style = element?.Style;
        if (style?.Width is { } cssWidth)
            return Math.Max(0f, cssWidth) + horizontalPadding + horizontalBorderWidth;
        if (style?.WidthPercent is { } cssPercent)
            return Math.Max(0f, available * cssPercent / 100f)
                + horizontalPadding + horizontalBorderWidth;
        return ResolveWidth(element, "width", available);
    }
}