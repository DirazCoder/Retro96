using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

/// <summary>
/// Float band tracking + the inline formatting context. Text runs are
/// fragmented into word and space boxes so line wrapping and box hit-testing
/// remain stable across layout passes.
/// </summary>
public class FloatContext
{
    private readonly List<(float Y, float LeftEdge, float RightEdge)> _bands = new();
    private readonly List<LayoutBox> _floats = new();

    public FloatContext()
    {
        _bands.Add((0f, 0f, float.MaxValue));
    }

    public FloatContext Clone()
    {
        var clone = new FloatContext();
        clone._bands.Clear();
        foreach (var band in _bands)
            clone._bands.Add(band);
        foreach (var f in _floats)
            clone._floats.Add(f);
        return clone;
    }

    public void AddFloat(LayoutBox floatBox)
    {
        _floats.Add(floatBox);

        float top = floatBox.Y;
        float bottom = OuterBottom(floatBox);

        if (floatBox.FloatSide == FloatValue.Left)
        {
            float edge = floatBox.X + floatBox.BorderLeft + floatBox.PaddingLeft
                       + floatBox.Width + floatBox.PaddingRight + floatBox.BorderRight
                       + floatBox.MarginRight;
            UpdateBands(top, bottom, edge, isLeft: true);
            if (LayoutTrace.Enabled)
                LayoutTrace.Log($"AddFloat LEFT  tag={floatBox.Element?.TagName} " +
                    $"X={floatBox.X:F1} Y={floatBox.Y:F1} W={floatBox.Width:F1} " +
                    $"top={top:F1} bottom={bottom:F1} rightEdgeOfFloat={edge:F1} " +
                    $"(_floats.Count now {_floats.Count})");
        }
        else
        {
            float edge = floatBox.X - floatBox.MarginLeft;
            UpdateBands(top, bottom, edge, isLeft: false);
            if (LayoutTrace.Enabled)
                LayoutTrace.Log($"AddFloat RIGHT tag={floatBox.Element?.TagName} " +
                    $"X={floatBox.X:F1} Y={floatBox.Y:F1} W={floatBox.Width:F1} " +
                    $"top={top:F1} bottom={bottom:F1} leftEdgeOfFloat={edge:F1} " +
                    $"(_floats.Count now {_floats.Count})");
        }
    }

    private void UpdateBands(float top, float bottom, float edge, bool isLeft)
    {
        if (bottom <= top) return;
        EnsureBandAt(top);
        EnsureBandAt(bottom);

        for (int i = 0; i < _bands.Count; i++)
        {
            var b = _bands[i];
            if (b.Y < top || b.Y >= bottom) continue;
            float newL = isLeft ? Math.Max(b.LeftEdge, edge) : b.LeftEdge;
            float newR = !isLeft ? Math.Min(b.RightEdge, edge) : b.RightEdge;
            _bands[i] = (b.Y, newL, newR);
        }
    }

    private void EnsureBandAt(float y)
    {
        int idx = BandIndexAt(y);
        if (idx >= 0 && _bands[idx].Y == y) return;

        var (_, l, r) = _bands[Math.Max(idx, 0)];
        _bands.Insert(idx >= 0 ? idx + 1 : 0, (y, l, r));
    }

    private int BandIndexAt(float y)
    {
        int best = -1;
        for (int i = 0; i < _bands.Count; i++)
        {
            if (_bands[i].Y <= y) best = i;
            else break;
        }
        return best;
    }

    public void ResetBandsBelow(float y)
    {
        _floats.RemoveAll(f => OuterBottom(f) <= y);
        RebuildBands();
    }

    private static float OuterBottom(LayoutBox f) =>
        f.Y + f.BorderTop + f.PaddingTop + f.Height + f.PaddingBottom + f.BorderBottom
          + f.MarginBottom;

    private void RebuildBands()
    {
        _bands.Clear();
        _bands.Add((0f, 0f, float.MaxValue));
        foreach (var f in _floats)
        {
            float top = f.Y;
            float bottom = OuterBottom(f);
            if (bottom <= top) continue;
            if (f.FloatSide == FloatValue.Left)
            {
                float edge = f.X + f.BorderLeft + f.PaddingLeft + f.Width
                           + f.PaddingRight + f.BorderRight + f.MarginRight;
                UpdateBands(top, bottom, edge, isLeft: true);
            }
            else
            {
                UpdateBands(top, bottom, f.X - f.MarginLeft, isLeft: false);
            }
        }
    }

    public float GetLeftEdge(float y)
    {
        float edge = 0f;
        foreach (var f in _floats)
        {
            bool inBand = !(y < f.Y || y >= OuterBottom(f));
            if (LayoutTrace.Enabled)
                LayoutTrace.Log($"  GetLeftEdge(y={y:F1}) checking float tag={f.Element?.TagName} " +
                    $"Y={f.Y:F1} OuterBottom={OuterBottom(f):F1} side={f.FloatSide} inBand={inBand}");
            if (!inBand) continue;
            if (f.FloatSide == FloatValue.Left)
                edge = Math.Max(edge, f.X + f.BorderLeft + f.PaddingLeft
                    + f.Width + f.PaddingRight + f.BorderRight + f.MarginRight);
        }
        if (LayoutTrace.Enabled)
            LayoutTrace.Log($"  GetLeftEdge(y={y:F1}) => {edge:F1}");
        return edge;
    }

    public float GetRightEdge(float y)
    {
        float edge = float.MaxValue;
        foreach (var f in _floats)
        {
            if (y < f.Y || y >= OuterBottom(f)) continue;
            if (f.FloatSide == FloatValue.Right)
                edge = Math.Min(edge, f.X - f.MarginLeft);
        }
        return edge;
    }

    public bool HasFloats => _floats.Count > 0;
    public int FloatCount => _floats.Count;

    public IEnumerable<float> FloatBottomsFrom(int firstFloatIndex)
    {
        for (int i = Math.Max(0, firstFloatIndex); i < _floats.Count; i++)
            yield return OuterBottom(_floats[i]);
    }

    public string DebugDumpFloats()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var f in _floats)
            sb.AppendLine($"    float tag={f.Element?.TagName} side={f.FloatSide} " +
                $"X={f.X:F1} Y={f.Y:F1} W={f.Width:F1} H={f.Height:F1} " +
                $"MarginL={f.MarginLeft:F1} MarginR={f.MarginRight:F1} " +
                $"OuterBottom={OuterBottom(f):F1}");
        return sb.ToString();
    }

    public IEnumerable<float> FloatBottoms()
    {
        foreach (var f in _floats)
            yield return OuterBottom(f);
    }

    public float GetNextBlockingFloatBottom(float fromY)
    {
        float next = float.MaxValue;
        foreach (var f in _floats)
        {
            float bottom = OuterBottom(f);
            if (f.Y <= fromY + 0.01f && bottom > fromY + 0.01f)
                next = Math.Min(next, bottom);
        }
        return next;
    }

    public float GetClearY(float fromY, ClearValue clear)
    {
        float y = fromY;
        foreach (var f in _floats)
        {
            bool side = clear switch
            {
                ClearValue.Left => f.FloatSide == FloatValue.Left,
                ClearValue.Right => f.FloatSide == FloatValue.Right,
                ClearValue.Both => true,
                _ => false
            };
            if (!side) continue;
            y = Math.Max(y, OuterBottom(f));
        }
        return y;
    }
}

/// <summary>
/// The inline formatting context: fragments + line boxes using the shared SkiaSharp font metrics,
/// baseline alignment, HTML 4.01 ALIGN vertical modes, CSS2 vertical-align, bidi, and float reflow.
/// </summary>
public static class InlineLayout
{
    private static readonly List<string> DefaultFontFamily = ["Times New Roman", "serif"];

    private static Render.FontCache? _fontCache;
    private static readonly Graphics _measureG;
    private const int MaxCachedTextWidths = 32768;
    private const int TextWidthCacheEvictionBatch = 4096;
    private static readonly Dictionary<TextWidthKey, float> _textWidthCache =
        new(new TextWidthKeyComparer());
    private static readonly Queue<TextWidthKey> _textWidthCacheOrder = new();

    private readonly record struct TextWidthKey(
        string Text, Font Font, float LetterSpacing, float WordSpacing, FontVariantValue Variant);

    private sealed class TextWidthKeyComparer : IEqualityComparer<TextWidthKey>
    {
        public bool Equals(TextWidthKey x, TextWidthKey y) =>
            ReferenceEquals(x.Font, y.Font) &&
            x.LetterSpacing.Equals(y.LetterSpacing) &&
            x.WordSpacing.Equals(y.WordSpacing) &&
            x.Variant == y.Variant &&
            string.Equals(x.Text, y.Text, StringComparison.Ordinal);

        public int GetHashCode(TextWidthKey key) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(key.Text),
                RuntimeHelpers.GetHashCode(key.Font),
                key.LetterSpacing,
                key.WordSpacing,
                key.Variant);
    }

    static InlineLayout()
    {
        _measureG = Graphics.CreateMeasurementContext();
        _measureG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    public static void SetFontCache(Render.FontCache fc)
    {
        if (ReferenceEquals(_fontCache, fc))
            return;

        _fontCache = fc;
        _textWidthCache.Clear();
        _textWidthCacheOrder.Clear();
    }

    private static readonly StringFormat _sf = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces,
        Trimming = StringTrimming.None
    };

    internal static float MeasureTextWidth(string text, ComputedStyle style)
    {
        if (string.IsNullOrEmpty(text) || _fontCache == null)
            return text is null ? 0f : text.Length * 8f;

        var font = ResolveRunFont(style, text);
        var key = new TextWidthKey(
            text, font, style.LetterSpacing, style.WordSpacing, style.FontVariant);
        if (_textWidthCache.TryGetValue(key, out float cachedWidth))
            return cachedWidth;

        float width;
        if (style.FontVariant == FontVariantValue.SmallCaps)
        {
            width = MeasureSmallCapsWidth(text, style);
        }
        else if (Math.Abs(style.LetterSpacing) <= 0.001f &&
                 Math.Abs(style.WordSpacing) <= 0.001f)
        {
            var measured = _measureG.MeasureString(text, font, int.MaxValue, _sf);
            width = Math.Max(0f, measured.Width);
        }
        else
        {
            width = 0f;
            Span<char> singleChar = stackalloc char[1];
            for (int i = 0; i < text.Length; i++)
            {
                singleChar[0] = text[i];
                width += _measureG.MeasureString(new string(singleChar), font, int.MaxValue, _sf).Width;
                if (i + 1 < text.Length) width += style.LetterSpacing;
                if (char.IsWhiteSpace(text[i])) width += style.WordSpacing;
            }
            width = Math.Max(0f, width);
        }

        if (_textWidthCache.Count >= MaxCachedTextWidths)
        {
            for (int i = 0; i < TextWidthCacheEvictionBatch && _textWidthCacheOrder.Count > 0; i++)
                _textWidthCache.Remove(_textWidthCacheOrder.Dequeue());
        }
        _textWidthCache[key] = width;
        _textWidthCacheOrder.Enqueue(key);
        return width;
    }

    private static float MeasureSmallCapsWidth(string text, ComputedStyle style)
    {
        var fullFont = ResolveRunFont(style);
        float smallSize = Math.Max(1f, style.FontSize * 0.80f);
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;

        float width = 0f;
        int i = 0;
        while (i < text.Length)
        {
            bool lower = char.IsLetter(text[i]) && char.IsLower(text[i]);
            int start = i++;
            while (i < text.Length)
            {
                bool nextLower = char.IsLetter(text[i]) && char.IsLower(text[i]);
                if (nextLower != lower) break;
                i++;
            }

            string run = text[start..i];
            string draw = lower ? run.ToUpperInvariant() : run;
            var runFont = lower
                ? _fontCache!.ResolveForCss(family, smallSize, (int)style.FontWeight,
                    italic, oblique, style.FontSizeAdjust, style.FontStretch, draw)
                : fullFont;
            width += _measureG.MeasureString(draw, runFont, int.MaxValue, _sf).Width;
        }

        if (text.Length > 1) width += Math.Max(0f, text.Length - 1) * style.LetterSpacing;
        width += text.Count(c => char.IsWhiteSpace(c)) * style.WordSpacing;
        return Math.Max(0f, width);
    }

    private static Font ResolveRunFont(ComputedStyle style)
    {
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        float size = style.FontSize > 0f ? style.FontSize : 16f;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;
        return _fontCache!.ResolveForCss(family, size, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch);
    }

    private static Font ResolveRunFont(ComputedStyle style, string text)
    {
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        float size = style.FontSize > 0f ? style.FontSize : 16f;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;
        return _fontCache!.ResolveForCss(family, size, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch, text);
    }

    private static void ApplyBdoOverrides(List<LayoutBox> source)
    {
        int index = 0;
        while (index < source.Count)
        {
            var bdo = FindBdoOverride(source[index].Element);
            if (bdo == null)
            {
                index++;
                continue;
            }

            int end = index + 1;
            while (end < source.Count &&
                   ReferenceEquals(FindBdoOverride(source[end].Element), bdo))
                end++;

            int left = index;
            int right = end - 1;
            while (left <= right)
            {
                if (source[left].TextRun is { Length: > 0 } leftText)
                    source[left].TextRun = ReverseTextElements(leftText);
                if (left != right && source[right].TextRun is { Length: > 0 } rightText)
                    source[right].TextRun = ReverseTextElements(rightText);
                (source[left], source[right]) = (source[right], source[left]);
                left++;
                right--;
            }

            index = end;
        }
    }

    private static DomElement? FindBdoOverride(DomElement? element)
    {
        for (var current = element; current != null; current = current.Parent as DomElement)
        {
            if (current.TagName == "bdo" &&
                current.Style?.UnicodeBidi == "bidi-override" &&
                current.Style.Direction == DirectionValue.Rtl)
                return current;
        }
        return null;
    }

    /// <summary>
    /// Shared auto-size math for HTML 4.01 form controls, used BOTH when the
    /// layout tree is built and when the line measures the box.
    /// </summary>
    public static bool ControlNaturalSize(DomElement el, ComputedStyle? style,
                                          out float width, out float height)
    {
        width = 0f;
        height = 0f;
        if (style == null || _fontCache == null)
            return false;

        var font = ResolveRunFont(style);
        height = Math.Max(21f, font.GetHeight(_measureG) + 6f);

        switch (el.TagName)
        {
            case "input":
                {
                    string type = el.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
                    if (type == "hidden")
                        return false;
                    if (type == "image")
                        return false;
                    if (type is "submit" or "reset" or "button")
                    {
                        string label = type switch
                        {
                            "submit" => el.GetAttr("value") ?? "Submit Query",
                            "reset" => el.GetAttr("value") ?? "Reset",
                            _ => el.GetAttr("value") ?? "Button"
                        };
                        float labelWidth = MeasureTextWidth(label, style);
                        if (HasCssPadding(style))
                        {
                            width = labelWidth;
                            height = font.GetHeight(_measureG);
                        }
                        else
                            width = labelWidth + 24f;
                    }
                    else if (type is "text" or "password")
                    {
                        // HTML 4.01 §17.4: default size for text/password inputs is 20 chars.
                        int size = el.GetAttrInt("size", 20);
                        if (size > 0)
                            width = MeasureTextWidth(new string('0', size), style);
                        // Layout adds CSS padding and borders around this, so
                        // the built-in spacing would be counted twice.
                        if (HasCssPadding(style))
                            height = font.GetHeight(_measureG);
                        else if (size > 0)
                            width += 12f;
                    }
                    else if (type == "file")
                    {
                        int size = el.GetAttrInt("size", 0);
                        float legacyWidth = size > 0
                            ? MeasureTextWidth(new string('0', size), style) + 12f
                            : 0f;
                        float buttonWidth = Math.Max(92f,
                            MeasureTextWidth("Browse...", style) + 24f);
                        const float labelWidth = 132f;
                        width = Math.Max(
                            legacyWidth,
                            buttonWidth + labelWidth + 12f);
                    }
                    else if (type is "checkbox" or "radio")
                    {
                        width = 13f;
                        height = 13f;
                    }
                    return true;
                }

            case "button":
                {
                    // HTML 4.01 §17.5: <button> supports rich inline content (text + images).
                    float contentWidth = MeasureButtonContentWidth(el, style, out float contentHeight);
                    if (contentWidth <= 0f)
                    {
                        string label = el.GetAttr("value") ?? "Button";
                        contentWidth = MeasureTextWidth(label, style);
                    }
                    if (HasCssPadding(style))
                    {
                        width = contentWidth;
                        height = Math.Max(font.GetHeight(_measureG), contentHeight);
                    }
                    else
                    {
                        width = contentWidth + 24f;
                        if (contentHeight > 0f)
                            height = Math.Max(height, contentHeight + 10f);
                    }
                    return true;
                }

            case "select":
                {
                    float longest = 40f;
                    foreach (var row in SelectRowModel.Build(el))
                    {
                        if (row.Label.Length == 0) continue;
                        longest = Math.Max(longest,
                            MeasureTextWidth(Render.GlyphSubstitution.MapGlyphs(
                                row.Label), style) + row.Indent);
                    }
                    width = Math.Max(60f, longest + 36f);
                    int visibleRows = Math.Max(1, el.GetAttrInt("size", 1));
                    if (el.HasAttr("multiple") && visibleRows == 1)
                        visibleRows = 4;
                    height = (float)Math.Ceiling(
                        ResolveRunFont(style).GetHeight(_measureG) + 2f) * visibleRows
                        + (HasCssPadding(style) ? 0f : 4f);
                    return true;
                }

            case "textarea":
                {
                    int cols = el.GetAttrInt("cols", 20);
                    if (cols > 0)
                    {
                        float charAdvance = MeasureTextWidth("0", style);
                        width = cols * (charAdvance > 0f ? charAdvance : 8f) + 12f;
                    }
                    int rows = Math.Max(1, el.GetAttrInt("rows", 4));
                    height = (float)Math.Ceiling(font.GetHeight(_measureG)) * rows + 4f;
                    return true;
                }
        }

        return false;
    }

    // Layout adds CSS padding around the natural size, so the built-in
    // button spacing must only apply when the page gave none.
    private static bool HasCssPadding(ComputedStyle style) =>
        style.PaddingLeft > 0f || style.PaddingRight > 0f ||
        style.PaddingTop > 0f || style.PaddingBottom > 0f;

    private static float MeasureButtonContentWidth(
        DomElement button, ComputedStyle fallbackStyle, out float maxInnerHeight)
    {
        float width = 0f;
        float maxH = 0f;
        bool previousWasSpace = true;

        void Visit(DomNode node, ComputedStyle inheritedStyle)
        {
            if (node is DomText textNode)
            {
                var normalized = new System.Text.StringBuilder();
                foreach (char c in textNode.Data)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        if (!previousWasSpace)
                        {
                            normalized.Append(' ');
                            previousWasSpace = true;
                        }
                    }
                    else
                    {
                        normalized.Append(c);
                        previousWasSpace = false;
                    }
                }

                if (normalized.Length > 0)
                {
                    string text = Render.GlyphSubstitution.MapGlyphs(normalized.ToString());
                    var font = ResolveRunFont(inheritedStyle);
                    width += font.SkFont.MeasureText(text);
                    maxH = Math.Max(maxH, font.GetHeight(_measureG));
                }
                return;
            }

            if (node is DomElement element)
            {
                inheritedStyle = element.Style ?? inheritedStyle;
                if (element.TagName == "img")
                {
                    float imgW = element.Style?.Width ?? 0f;
                    if (imgW <= 0f && float.TryParse(element.GetAttr("width"),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out float attrW))
                        imgW = attrW;
                    float imgH = element.Style?.Height ?? 0f;
                    if (imgH <= 0f && float.TryParse(element.GetAttr("height"),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out float attrH))
                        imgH = attrH;
                    width += Math.Max(0f, imgW);
                    maxH = Math.Max(maxH, Math.Max(0f, imgH));
                    previousWasSpace = false;
                    return;
                }
            }

            foreach (var child in node.Children)
                Visit(child, inheritedStyle);
        }

        Visit(button, button.Style ?? fallbackStyle);
        maxInnerHeight = maxH;
        return width;
    }

    private enum VAlignMode { Baseline, Top, Middle, Bottom, TextTop, TextBottom }

    private readonly record struct MeasuredItem(
        LayoutBox Box, float W, float H, float Asc, float ContentHeight, float LeadingTop, VAlignMode VA,
        bool Atomic, float MarginL, float MarginR, bool IsHardLineBreak = false, bool IsBreakOpportunity = false,
        bool BreakBefore = false, RubyPair? Ruby = null);

    // Rows stay in logical order; Mirrored flips each row when it's painted.
    private sealed record RubyPair(
        List<List<MeasuredItem>> AnnotationRows, List<List<MeasuredItem>> BaseRows, bool Mirrored);

    private static (float Top, float Bottom) VerticalControlMargins(MeasuredItem item) =>
        item.Atomic && item.Box.Element is
            { TagName: "input" or "button" or "select" or "textarea", Style: { } style }
            ? (style.MarginTop, style.MarginBottom)
            : (0f, 0f);

    private static VAlignMode GetVAlignMode(LayoutBox box)
    {
        var style = box.StyleOverride ?? box.Element?.Style;
        if (style?.OwnVerticalAlign == true)
        {
            if (style.VerticalAlignPercent.HasValue)
                return VAlignMode.Baseline;
            return style.VerticalAlign switch
            {
                VerticalAlign.Top => VAlignMode.Top,
                VerticalAlign.TextTop => VAlignMode.TextTop,
                VerticalAlign.Middle => VAlignMode.Middle,
                VerticalAlign.Bottom => VAlignMode.Bottom,
                VerticalAlign.TextBottom => VAlignMode.TextBottom,
                _ => VAlignMode.Baseline
            };
        }

        var align = box.Element?.GetAttr("align")?.Trim().ToLowerInvariant();
        return align switch
        {
            "top" => VAlignMode.Top,
            "texttop" => VAlignMode.TextTop,
            "middle" => VAlignMode.Middle,
            "center" => VAlignMode.Middle,
            "absmiddle" => VAlignMode.Middle,
            "absbottom" => VAlignMode.Bottom,
            "baseline" => VAlignMode.Baseline,
            "bottom" => VAlignMode.Baseline,
            _ => VAlignMode.Baseline
        };
    }

    // ─────────────────────────────────────────────────────────────────────
    // Entry point
    // ─────────────────────────────────────────────────────────────────────

    public static float Layout(
        IReadOnlyList<LayoutBox> inlineChildren,
        float containerWidth,
        float containerX,
        float startY,
        ComputedStyle containerStyle,
        FloatContext? floats)
    {
        if (inlineChildren == null || inlineChildren.Count == 0)
            return 0f;

        if (LayoutTrace.Enabled)
            LayoutTrace.Log($"InlineLayout.Layout ENTER containerX={containerX:F1} " +
                $"startY={startY:F1} containerWidth={containerWidth:F1} " +
                $"hasFloats={floats?.HasFloats} itemCount={inlineChildren.Count} " +
                $"firstItemTag={inlineChildren[0].Element?.TagName} " +
                $"firstItemText=\"{Truncate(inlineChildren[0].TextRun)}\"");

        var source = inlineChildren.ToList();
        ApplyBdoOverrides(source);
        var floatContext = floats ?? new FloatContext();
        floats = floatContext;

        var items = new List<MeasuredItem>(source.Count);
        var firstLetterApplied = new HashSet<DomElement>();
        bool lastWasSpace = true;

        float currentY = startY;
        float availW = containerWidth;
        bool firstLine = true;
        bool nowrap = containerStyle.WhiteSpace is WhiteSpaceValue.Nowrap
                                                or WhiteSpaceValue.Pre;

        void RecomputeAvailableWidth()
        {
            float rawAvail = GetAvailableWidth(containerX, currentY, containerWidth, floats);
            if (rawAvail <= 0.01f && floats != null && floats.HasFloats)
            {
                float next = floats.GetNextBlockingFloatBottom(currentY);
                if (next < float.MaxValue && next > currentY + 0.01f)
                    currentY = next;
                rawAvail = GetAvailableWidth(containerX, currentY, containerWidth, floats);
            }

            availW = rawAvail;
            if (firstLine)
                availW = Math.Max(0f, availW - ResolveTextIndent(containerStyle, containerWidth));
        }

        void PlaceInlineFloat(LayoutBox floatBox, float lineTopY)
        {
            MeasureBox(floatBox, out float floatWidth, out float floatHeight,
                out _, out float floatContentHeight, out _, floatBox.StyleOverride);
            float floatOuterWidth = floatWidth;
            if (floatBox.StyleOverride is { } floatStyle &&
                ReferenceEquals(floatBox.Element?.Style?.FirstLetterStyle, floatStyle))
            {
                ApplyFirstLetterBoxModel(floatBox, floatStyle, containerWidth,
                    applyVerticalPadding: true);
                floatOuterWidth += floatBox.PaddingLeft + floatBox.PaddingRight
                    + floatBox.BorderLeft + floatBox.BorderRight;
                floatHeight = Math.Max(floatHeight, floatContentHeight)
                    + floatBox.PaddingTop + floatBox.PaddingBottom
                    + floatBox.BorderTop + floatBox.BorderBottom;
            }
            floatBox.Width = floatWidth;
            floatBox.Height = floatHeight;

            float fitW = floatOuterWidth + floatBox.MarginLeft + floatBox.MarginRight;
            float placeY = lineTopY + floatBox.MarginTop;

            if (floatContext.HasFloats)
            {
                var candidates = new List<float> { placeY };
                foreach (float bottom in floatContext.FloatBottoms())
                    if (bottom > placeY + 0.5f)
                        candidates.Add(bottom);
                candidates.Sort();

                bool placed = false;
                foreach (float cand in candidates)
                {
                    float l = Math.Max(containerX, floatContext.GetLeftEdge(cand));
                    float r = floatContext.GetRightEdge(cand);
                    if (r == float.MaxValue) r = containerX + containerWidth;
                    r = Math.Min(r, containerX + containerWidth);
                    if (r - l >= fitW) { placeY = cand; placed = true; break; }
                }
                if (!placed && candidates.Count > 0)
                    placeY = candidates[^1];
            }

            floatBox.Y = placeY;
            float leftEdge = Math.Max(containerX, floatContext.GetLeftEdge(placeY));
            float rightEdge = floatContext.GetRightEdge(placeY);
            if (rightEdge == float.MaxValue)
                rightEdge = containerX + containerWidth;
            rightEdge = Math.Min(rightEdge, containerX + containerWidth);

            floatBox.X = floatBox.FloatSide == FloatValue.Right
                ? rightEdge - floatOuterWidth - floatBox.MarginRight
                : leftEdge + floatBox.MarginLeft;
            floatContext.AddFloat(floatBox);
        }

        // Fragment + measure inline boxes, deferring inline floats until line pass
        // so mid-paragraph floats anchor at their actual line Y.
        foreach (var box in source)
        {
            if (box.StyleWidthPercent is { } widthPercent &&
                box.Element is { } sizedElement &&
                box.BoxType is BoxType.Replaced or BoxType.Frame)
            {
                float resolvedWidth = containerWidth * widthPercent / 100f;
                if (sizedElement.TagName is "input" or "select" or "textarea" or "button")
                    resolvedWidth = LayoutEngine.ResolveCssContentWidth(box, resolvedWidth);
                box.Width = Math.Min(Math.Max(0f, resolvedWidth), 32768f);
                box.StyleWidthPercent = null;
            }

            foreach (var prepared in ApplyFirstLetter(box, firstLetterApplied))
            {
                if (prepared.IsFloated)
                {
                    items.Add(new MeasuredItem(prepared, 0f, 0f, 0f, 0f, 0f,
                        VAlignMode.Baseline, Atomic: false, 0f, 0f));
                    continue;
                }

                foreach (var frag in FragmentTextBox(prepared))
                {
                    bool isNewlineMarker = frag.TextRun == "\n";
                    if (isNewlineMarker)
                    {
                        MeasureBox(frag, out _, out float nlH, out float nlAsc,
                            out float nlContentH, out float nlLeading);
                        items.Add(new MeasuredItem(frag, 0f, nlH, nlAsc, nlContentH, nlLeading,
                            VAlignMode.Baseline, Atomic: false, 0f, 0f, IsHardLineBreak: true));
                        lastWasSpace = true;
                        continue;
                    }

                    bool isWbr = frag.Element?.TagName == "wbr";
                    if (isWbr)
                    {
                        items.Add(new MeasuredItem(frag, 0f, 0f, 0f, 0f, 0f,
                            VAlignMode.Baseline, Atomic: false, 0f, 0f, IsBreakOpportunity: true));
                        continue;
                    }

                    bool isSpace = frag.TextRun == " ";
                    if (isSpace && lastWasSpace)
                    {
                        frag.X = containerX;
                        frag.Y = startY;
                        continue;
                    }

                    bool isFirstLetter = frag.StyleOverride is { } firstLetterStyle &&
                        ReferenceEquals(frag.Element?.Style?.FirstLetterStyle, firstLetterStyle);
                    if (isFirstLetter)
                        ApplyFirstLetterBoxModel(frag, frag.StyleOverride!, containerWidth,
                            applyVerticalPadding: false);
                    MeasureBox(frag, out float w, out float h, out float asc,
                        out float contentHeight, out float leadingTop);
                    if (isFirstLetter)
                    {
                        float horizontalChrome = frag.PaddingLeft + frag.PaddingRight
                            + frag.BorderLeft + frag.BorderRight;
                        float verticalChrome = frag.PaddingTop + frag.PaddingBottom
                            + frag.BorderTop + frag.BorderBottom;
                        w += horizontalChrome;
                        h += verticalChrome;
                        asc += frag.PaddingTop + frag.BorderTop;
                        contentHeight += verticalChrome;
                        leadingTop += frag.PaddingTop + frag.BorderTop;
                    }
                    bool atomic = frag.Element?.TagName == "spacer"
                                  || frag.BoxType is BoxType.Replaced or BoxType.InlineBlock or BoxType.Frame
                                  || frag.ReplacedImage != null;
                    items.Add(new MeasuredItem(frag, w, h, asc, contentHeight, leadingTop,
                        GetVAlignMode(frag), atomic,
                        atomic || isFirstLetter ? frag.MarginLeft : frag.InlineWrapperMarginLeft,
                        atomic || isFirstLetter ? frag.MarginRight : frag.InlineWrapperMarginRight));
                    // A hidden input draws nothing, so the spaces on either side
                    // of it still collapse into one.
                    bool isHiddenInput = frag.Element?.TagName == "input" &&
                        frag.BoxType == BoxType.Replaced &&
                        frag.Element.GetAttrOrDefault("type", "text").Trim()
                            .Equals("hidden", StringComparison.OrdinalIgnoreCase);
                    if (!isHiddenInput) lastWasSpace = isSpace;
                }
            }
        }

        bool bidiOverride = containerStyle.Direction == DirectionValue.Rtl &&
            string.Equals(containerStyle.UnicodeBidi, "bidi-override", StringComparison.OrdinalIgnoreCase);
        if (bidiOverride)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Box.IsFloated || item.IsHardLineBreak || item.IsBreakOpportunity)
                    continue;
                if (item.Box.TextRun is not { Length: > 0 } text)
                    continue;
                item.Box.TextRun = ReverseTextElements(text);
                MeasureBox(item.Box, out float width, out float height, out float ascent,
                    out float contentHeight, out float leadingTop);
                items[i] = item with
                {
                    W = width,
                    H = height,
                    Asc = ascent,
                    ContentHeight = contentHeight,
                    LeadingTop = leadingTop
                };
            }
            items.Reverse();
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Box.IsFloated || item.IsHardLineBreak || item.IsBreakOpportunity)
                continue;
            var element = item.Box.Element;
            var style = element?.Style;
            if (item.Atomic || style?.Display != DisplayValue.Inline)
                continue;

            bool firstFragment = i == 0 || items[i - 1].Box.Element != element;
            bool lastFragment = i == items.Count - 1 || items[i + 1].Box.Element != element;
            float paddingTop = ResolveInlinePadding(
                style.PaddingTop, style.PaddingTopPercent, containerWidth);
            float paddingBottom = ResolveInlinePadding(
                style.PaddingBottom, style.PaddingBottomPercent, containerWidth);
            float paddingLeft = firstFragment
                ? ResolveInlinePadding(style.PaddingLeft, style.PaddingLeftPercent, containerWidth)
                : 0f;
            float paddingRight = lastFragment
                ? ResolveInlinePadding(style.PaddingRight, style.PaddingRightPercent, containerWidth)
                : 0f;
            float borderTop = BorderSnap.Width(style.BorderTopWidth, style.BorderTopStyle);
            float borderBottom = BorderSnap.Width(style.BorderBottomWidth, style.BorderBottomStyle);
            float borderLeft = firstFragment ? BorderSnap.Width(style.BorderLeftWidth, style.BorderLeftStyle) : 0f;
            float borderRight = lastFragment ? BorderSnap.Width(style.BorderRightWidth, style.BorderRightStyle) : 0f;
            item.Box.PaddingTop = paddingTop;
            item.Box.PaddingBottom = paddingBottom;
            item.Box.PaddingLeft = paddingLeft;
            item.Box.PaddingRight = paddingRight;
            item.Box.BorderTop = borderTop;
            item.Box.BorderBottom = borderBottom;
            item.Box.BorderLeft = borderLeft;
            item.Box.BorderRight = borderRight;

            float marginLeft = firstFragment
                ? item.MarginL + style.MarginLeft +
                    (style.MarginLeftPercent ?? 0f) * containerWidth / 100f
                : item.MarginL;
            float marginRight = lastFragment
                ? item.MarginR + style.MarginRight +
                    (style.MarginRightPercent ?? 0f) * containerWidth / 100f
                : item.MarginR;
            items[i] = item with
            {
                W = item.W + paddingLeft + paddingRight + borderLeft + borderRight,
                MarginL = marginLeft,
                MarginR = marginRight
            };
        }

        // Pairs are matched in logical order, so undo the bidi reversal around it.
        if (bidiOverride) items.Reverse();
        items = GroupRuby(items, mirrored: bidiOverride);
        if (bidiOverride) items.Reverse();

        RecomputeAvailableWidth();
        if (LayoutTrace.Enabled)
            LayoutTrace.Log($"  initial availW at y={currentY:F1} => {availW:F1} " +
                $"(containerWidth={containerWidth:F1})");

        var lineItems = new List<MeasuredItem>();
        float lineW = 0f;
        int lastWbrLineIndex = -1;
        float lineWAtLastWbr = 0f;
        bool wbrPending = false;

        void AppendToLine(MeasuredItem item)
        {
            if (lineItems.Count > 0)
                lineW += InterItemLetterSpacing(lineItems[^1].Box, item.Box);
            lineItems.Add(item);
            lineW += item.MarginL + item.W + item.MarginR;
        }

        void ResetWbrState()
        {
            lastWbrLineIndex = -1;
            lineWAtLastWbr = 0f;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            it.Box.SoftHyphenTaken = false;

            if (it.Box.IsFloated)
            {
                PlaceInlineFloat(it.Box, currentY);
                RecomputeAvailableWidth();
                continue;
            }

            if (it.IsBreakOpportunity)
            {
                wbrPending = true;
                if (lineItems.Count > 0)
                {
                    lastWbrLineIndex = lineItems.Count;
                    lineWAtLastWbr = lineW;
                }
                it.Box.X = containerX;
                it.Box.Y = currentY;
                it.Box.Width = 0f;
                it.Box.Height = 0f;
                continue;
            }

            ComputedStyle? firstLineStyle = null;
            if (firstLine)
            {
                firstLineStyle = GetFirstLineStyle(it.Box, containerStyle);
                if (firstLineStyle != null) it = Remeasure(it, firstLineStyle);
            }

            if (lineItems.Count == 0 && it.Box.TextRun == " ")
            {
                it.Box.X = containerX;
                it.Box.Y = currentY;
                it.Box.Width = 0f;
                it.Box.Height = it.H;
                continue;
            }

            if (it.Box.Element?.TagName == "br" || it.IsHardLineBreak)
            {
                float brH = it.H > 0 ? it.H :
                            (lineItems.Count > 0 ? lineItems[^1].H : 16f);
                bool hadLineContent = lineItems.Count > 0;

                currentY += FlushLine(lineItems, containerX, currentY, lineW,
                                      containerWidth, containerStyle, floats,
                                      justifyLine: false, firstLine);
                firstLine = false;
                lineItems.Clear();
                lineW = 0f;
                ResetWbrState();

                if (it.Box.Element?.TagName == "br")
                {
                    var clear = GetBrClear(it.Box.Element);
                    if (clear != ClearValue.None && floats != null && floats.HasFloats)
                    {
                        currentY = Math.Max(currentY, floats.GetClearY(currentY, clear));
                        floats.ResetBandsBelow(currentY);
                    }
                }

                it.Box.X = containerX;
                it.Box.Y = currentY;
                it.Box.Width = 0f;
                it.Box.Height = brH;
                if (!hadLineContent)
                    currentY += brH;
                RecomputeAvailableWidth();
                continue;
            }

            if (it.Atomic && it.Box.Element is { } ctl &&
                ctl.TagName is "input" or "select" or "textarea" or "button" &&
                !ctl.HasAttr("width") &&
                availW > 40f &&
                it.W + it.MarginL + it.MarginR > availW)
            {
                float over = it.W + it.MarginL + it.MarginR - availW;
                float newW = Math.Max(24f, it.W - over);
                if (it.Box.Width > 0f)
                    it.Box.Width = newW;
                it = it with { W = newW };
            }

            if (it.Atomic && it.Box.Element?.TagName == "img" &&
                IsInsideTableCell(it.Box) && availW > 1f &&
                it.W + it.MarginL + it.MarginR > availW)
            {
                float horizontalChrome = it.W - it.Box.Width;
                float verticalChrome = it.H - it.Box.Height;
                float oldContentW = Math.Max(1f, it.Box.Width);
                float newContentW = Math.Max(1f,
                    availW - it.MarginL - it.MarginR - horizontalChrome);
                float scale = newContentW / oldContentW;
                float newContentH = Math.Max(1f, it.Box.Height * scale);
                it.Box.Width = newContentW;
                it.Box.Height = newContentH;
                it = it with
                {
                    W = newContentW + horizontalChrome,
                    H = newContentH + verticalChrome,
                    Asc = newContentH + verticalChrome
                };
            }

            if (!nowrap && it.Ruby is { } oversized && it.W > availW)
                it = WrapRuby(it, oversized, availW, IsInsideTableCell(it.Box));

            float outerW = it.MarginL + it.W + it.MarginR;

            if (!nowrap && lineItems.Count == 0 && !it.Atomic && it.Ruby == null &&
                !string.IsNullOrEmpty(it.Box.TextRun) &&
                it.W > availW && IsInsideTableCell(it.Box))
            {
                var pieces = SplitOversizedText(it.Box);
                if (pieces.Count > 1)
                {
                    items.RemoveAt(i);
                    items.InsertRange(i, pieces);
                    it = items[i];
                    outerW = it.MarginL + it.W + it.MarginR;
                }
            }

            bool keepSearchSubmitTogether = IsSubmitFollowingSearchField(it, lineItems);
            if (wbrPending)
            {
                it = it with { BreakBefore = true };
                wbrPending = false;
            }

            // An element boundary is not a break opportunity: in "<b>word</b>,"
            // the comma takes "word" down with it. With no opportunity anywhere
            // on the line, the glued run overflows instead.
            int breakAt = 0;
            // The slack absorbs float error: a shrink-to-fit box adds and then
            // removes fractional borders, and can come out a hair too narrow.
            if (!nowrap && lineItems.Count > 0 && lineW + outerW > availW + 0.01f &&
                !keepSearchSubmitTogether)
            {
                breakAt = lineItems.Count;
                MeasuredItem next = it;
                while (breakAt > 0 && (!CanBreakBetween(lineItems[breakAt - 1], next) ||
                    !SoftHyphenFits(lineItems, breakAt, availW)))
                    next = lineItems[--breakAt];
            }

            if (breakAt > 0)
            {
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"  WRAP at y={currentY:F1}: lineW={lineW:F1} + outerW={outerW:F1} " +
                        $"> availW={availW:F1} (word=\"{Truncate(it.Box.TextRun)}\")");
                var carried = lineItems.GetRange(breakAt, lineItems.Count - breakAt);
                if (carried.Count > 0)
                {
                    var head = lineItems.GetRange(0, breakAt);
                    lineItems.Clear();
                    lineW = 0f;
                    head.ForEach(AppendToLine);
                }
                if (lineItems[^1].Box.TextRun is [.., SoftHyphen])
                {
                    var tail = lineItems[^1];
                    float hyphenW = HyphenWidth(tail.Box);
                    tail.Box.SoftHyphenTaken = true;
                    lineItems[^1] = tail with { W = tail.W + hyphenW };
                    lineW += hyphenW;
                }
                currentY += FlushLine(lineItems, containerX, currentY, lineW,
                                      containerWidth, containerStyle, floats,
                                      justifyLine: true, firstLine);
                bool leftFirstLine = firstLine;
                firstLine = false;
                lineItems.Clear();
                lineW = 0f;
                ResetWbrState();
                RecomputeAvailableWidth();
                foreach (var item in carried)
                {
                    bool restyle = leftFirstLine &&
                        GetFirstLineStyle(item.Box, containerStyle) != null;
                    AppendToLine(restyle ? Remeasure(item, null) : item);
                }
                if (firstLineStyle != null)
                {
                    it = Remeasure(it, null);
                    outerW = it.MarginL + it.W + it.MarginR;
                }
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"  new availW at y={currentY:F1} => {availW:F1}");
                if (lineItems.Count == 0 && it.Box.TextRun == " ")
                {
                    it.Box.X = containerX;
                    it.Box.Y = currentY;
                    it.Box.Width = 0f;
                    it.Box.Height = it.H;
                    continue;
                }
            }
            else if (nowrap && lastWbrLineIndex > 0 && lineW + outerW > availW)
            {
                // <wbr> forces a break opportunity even inside white-space: nowrap
                var flushPart = lineItems.GetRange(0, lastWbrLineIndex);
                var carryPart = lineItems.GetRange(lastWbrLineIndex, lineItems.Count - lastWbrLineIndex);
                currentY += FlushLine(flushPart, containerX, currentY, lineWAtLastWbr,
                                      containerWidth, containerStyle, floats,
                                      justifyLine: false, firstLine);
                firstLine = false;
                lineItems.Clear();
                lineW = 0f;
                ResetWbrState();
                RecomputeAvailableWidth();
                carryPart.ForEach(AppendToLine);
            }

            AppendToLine(it);
        }

        if (lineItems.Count > 0)
            currentY += FlushLine(lineItems, containerX, currentY, lineW,
                                  containerWidth, containerStyle, floats,
                                  justifyLine: false, firstLine);

        return Math.Max(0f, currentY - startY);
    }

    // Atomic boxes (images, controls) may wrap on either side without a space.
    private static bool CanBreakBetween(in MeasuredItem previous, in MeasuredItem next) =>
        next.BreakBefore || previous.Atomic || next.Atomic ||
        previous.Box.TextRun is [.., ' '] || next.Box.TextRun is [' ', ..] ||
        previous.Box.TextRun is [.., SoftHyphen] ||
        previous.Box.TextRun is [.., var letter, '-'] && char.IsLetter(letter) &&
        next.Box.TextRun is [var first, ..] && char.IsLetter(first);

    internal const char SoftHyphen = '\u00AD';

    private static float HyphenWidth(LayoutBox box) =>
        box.EffectiveStyle is { } style ? MeasureTextWidth("-", style) : 0f;

    // Breaking at a soft hyphen adds a visible "-", which has to fit too.
    private static bool SoftHyphenFits(List<MeasuredItem> line, int count, float availW)
    {
        if (line[count - 1].Box.TextRun is not [.., SoftHyphen]) return true;
        float width = HyphenWidth(line[count - 1].Box);
        for (int i = 0; i < count; i++)
            width += line[i].MarginL + line[i].W + line[i].MarginR;
        return width <= availW;
    }

    // Index just past the next soft hyphen, or hyphen between two letters, or -1.
    // "-5", "--" and a leading or trailing hyphen are not break points.
    internal static int HyphenBreak(string text, int start)
    {
        for (int i = Math.Max(start, 1); i < text.Length - 1; i++)
            if (text[i] == SoftHyphen ||
                text[i] == '-' && char.IsLetter(text[i - 1]) && char.IsLetter(text[i + 1]))
                return i + 1;
        return -1;
    }

    private static string ReverseTextElements(string text)
    {
        int[] starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        var result = new System.Text.StringBuilder(text.Length);
        for (int i = starts.Length - 1; i >= 0; i--)
        {
            int end = i + 1 < starts.Length ? starts[i + 1] : text.Length;
            result.Append(text, starts[i], end - starts[i]);
        }
        return result.ToString();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Fragmentation
    // ─────────────────────────────────────────────────────────────────────

    private static bool IsInsideTableCell(LayoutBox box)
    {
        for (var ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor.BoxType == BoxType.TableCell)
                return true;
        return false;
    }

    private static bool IsSubmitFollowingSearchField(
        MeasuredItem candidate, IReadOnlyList<MeasuredItem> precedingItems)
    {
        var submit = candidate.Box.Element;
        if (submit?.TagName != "input" ||
            !submit.GetAttrOrDefault("type", "text").Trim()
                .Equals("submit", StringComparison.OrdinalIgnoreCase))
            return false;

        DomElement? query = null;
        for (int i = precedingItems.Count - 1; i >= 0; i--)
        {
            var box = precedingItems[i].Box;
            if (box.TextRun == " ")
                continue;
            query = box.Element;
            break;
        }

        if (query?.TagName != "input")
            return false;

        string queryType = query.GetAttrOrDefault("type", "text").Trim();
        if (!queryType.Equals("text", StringComparison.OrdinalIgnoreCase) &&
            !queryType.Equals("search", StringComparison.OrdinalIgnoreCase))
            return false;

        DomElement? queryForm = GetAncestorForm(query);
        return queryForm != null && ReferenceEquals(queryForm, GetAncestorForm(submit));
    }

    private static DomElement? GetAncestorForm(DomElement element)
    {
        for (var node = element.Parent; node != null; node = node.Parent)
            if (node is DomElement ancestor && ancestor.TagName == "form")
                return ancestor;
        return null;
    }

    private static List<MeasuredItem> SplitOversizedText(LayoutBox box)
    {
        var parent = box.Parent;
        if (parent == null) return [];

        int index = parent.Children.IndexOf(box);
        if (index < 0) return [];

        var pieces = new List<LayoutBox>();
        var elements = StringInfo.GetTextElementEnumerator(box.TextRun!);
        while (elements.MoveNext())
            pieces.Add(new LayoutBox(box.Element, BoxType.Inline)
            {
                TextRun = elements.GetTextElement(),
                Parent = parent,
                StyleOverride = box.StyleOverride
            });

        parent.Children.RemoveAt(index);
        parent.Children.InsertRange(index, pieces);

        var measured = new List<MeasuredItem>(pieces.Count);
        foreach (var piece in pieces)
        {
            MeasureBox(piece, out float width, out float height, out float ascent,
                out float contentHeight, out float leadingTop);
            measured.Add(new MeasuredItem(piece, width, height, ascent, contentHeight, leadingTop,
                GetVAlignMode(piece), false, 0f, 0f, BreakBefore: true));
        }
        return measured;
    }

    private static MeasuredItem Remeasure(MeasuredItem item, ComputedStyle? styleOverride)
    {
        // ::first-line doesn't restyle ruby; measuring one box would lose the pair.
        if (item.Ruby != null) return item;

        MeasureBox(item.Box, out float width, out float height, out float ascent,
            out float contentHeight, out float leadingTop, styleOverride);
        return item with
        {
            W = width, H = height, Asc = ascent,
            ContentHeight = contentHeight, LeadingTop = leadingTop
        };
    }

    private static WhiteSpaceValue GetEffectiveWhiteSpace(DomElement? elem)
    {
        for (var node = (DomNode?)elem; node != null; node = node.Parent)
        {
            if (node is DomElement de && de.Style != null)
                return de.Style.WhiteSpace;
        }
        return WhiteSpaceValue.Normal;
    }

    private static List<LayoutBox> FragmentTextBox(LayoutBox box)
    {
        string text = box.TextRun ?? "";
        var ws = GetEffectiveWhiteSpace(box.Element);

        // In CSS2 white-space: pre, literal '\n' breaks lines while spaces stay intact.
        if (ws == WhiteSpaceValue.Pre)
        {
            if (text.IndexOf('\n') < 0)
                return new List<LayoutBox> { box };

            var parentPre = box.Parent;
            int idxPre = parentPre != null ? parentPre.Children.IndexOf(box) : -1;
            if (idxPre < 0)
                return new List<LayoutBox> { box };

            var preFrags = new List<LayoutBox>();
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int l = 0; l < lines.Length; l++)
            {
                if (lines[l].Length > 0)
                {
                    preFrags.Add(new LayoutBox(box.Element, BoxType.Inline)
                    {
                        TextRun = lines[l],
                        Parent = parentPre!,
                        StyleOverride = box.StyleOverride
                    });
                }
                if (l < lines.Length - 1)
                {
                    preFrags.Add(new LayoutBox(box.Element, BoxType.Inline)
                    {
                        TextRun = "\n",
                        Parent = parentPre!,
                        StyleOverride = box.StyleOverride
                    });
                }
            }

            if (preFrags.Count == 0)
                return new List<LayoutBox> { box };

            preFrags[0].InlineWrapperMarginLeft = box.InlineWrapperMarginLeft;
            preFrags[^1].InlineWrapperMarginRight = box.InlineWrapperMarginRight;
            parentPre!.Children.RemoveAt(idxPre);
            parentPre.Children.InsertRange(idxPre, preFrags);
            return preFrags;
        }

        if (ws == WhiteSpaceValue.Nowrap || (text.IndexOf(' ') < 0 && HyphenBreak(text, 0) < 0))
            return new List<LayoutBox> { box };

        var parent = box.Parent;
        int idx = parent != null ? parent.Children.IndexOf(box) : -1;
        if (idx < 0)
            return new List<LayoutBox> { box };

        var frags = new List<LayoutBox>();
        int i = 0, n = text.Length;
        while (i < n)
        {
            int sp = text.IndexOf(' ', i);
            int end = sp < 0 ? n : sp;

            while (end > i)
            {
                int cut = HyphenBreak(text, i);
                if (cut < 0 || cut >= end) cut = end;
                frags.Add(new LayoutBox(box.Element, BoxType.Inline)
                {
                    TextRun = text[i..cut],
                    Parent = parent!,
                    StyleOverride = box.StyleOverride
                });
                i = cut;
            }
            if (sp < 0) break;

            frags.Add(new LayoutBox(box.Element, BoxType.Inline)
            {
                TextRun = " ",
                Parent = parent!,
                StyleOverride = box.StyleOverride
            });
            i = sp + 1;
        }

        if (frags.Count == 0)
            return new List<LayoutBox> { box };

        for (int k = 1; k < frags.Count; k++)
            frags[k].ContinuesWord = frags[k - 1].TextRun is [.., SoftHyphen];

        frags[0].InlineWrapperMarginLeft = box.InlineWrapperMarginLeft;
        frags[^1].InlineWrapperMarginRight = box.InlineWrapperMarginRight;
        parent!.Children.RemoveAt(idx);
        parent.Children.InsertRange(idx, frags);

        return frags;
    }

    private static ClearValue GetBrClear(DomElement? elem)
    {
        var clear = elem?.GetAttr("clear")?.Trim().ToLowerInvariant();
        return clear switch
        {
            "left" => ClearValue.Left,
            "right" => ClearValue.Right,
            "all" => ClearValue.Both,
            "both" => ClearValue.Both,
            _ => ClearValue.None
        };
    }

    // ─────────────────────────────────────────────────────────────────────
    // Line flushing
    // ─────────────────────────────────────────────────────────────────────

    private static float FlushLine(
        List<MeasuredItem> items,
        float containerX, float y,
        float lineW, float containerWidth,
        ComputedStyle containerStyle,
        FloatContext? floats,
        bool justifyLine,
        bool firstLine)
    {
        if (items.Count == 0) return 0f;

        // Trim trailing space width so Center / Right / Justify alignment is exact.
        float effectiveLineW = lineW;
        int visibleCount = items.Count;
        while (visibleCount > 0 && items[visibleCount - 1].Box.TextRun == " ")
        {
            visibleCount--;
            var trailingSpace = items[visibleCount];
            effectiveLineW -= trailingSpace.MarginL + trailingSpace.W + trailingSpace.MarginR;
            trailingSpace.Box.X = containerX + effectiveLineW;
            trailingSpace.Box.Y = y;
            trailingSpace.Box.Width = 0f;
            trailingSpace.Box.Height = trailingSpace.H;
        }
        effectiveLineW = Math.Max(0f, effectiveLineW);

        float maxAscent = 0f, maxDescent = 0f;
        float minLeadingTop = float.MaxValue;
        for (int idx = 0; idx < visibleCount; idx++)
        {
            var it = items[idx];
            // A form control takes up its vertical margins on the line too.
            var (marginTop, marginBottom) = VerticalControlMargins(it);
            if (marginTop != 0f || marginBottom != 0f)
                items[idx] = it = it with
                {
                    H = it.H + marginTop + marginBottom,
                    Asc = it.Asc + marginTop
                };
            maxAscent = Math.Max(maxAscent, it.Asc);
            maxDescent = Math.Max(maxDescent, it.H - it.Asc);
            minLeadingTop = Math.Min(minLeadingTop, it.LeadingTop);
        }
        if (minLeadingTop == float.MaxValue) minLeadingTop = 0f;

        float lineH = Math.Max(maxAscent + maxDescent, 1f);
        float unshiftedLineH = lineH;
        for (int idx = 0; idx < visibleCount; idx++)
        {
            var it = items[idx];
            if (it.VA != VAlignMode.Baseline) continue;
            float shift = GetBaselineShift(it, lineH);
            maxAscent = Math.Max(maxAscent, it.Asc + shift);
            maxDescent = Math.Max(maxDescent, it.H - it.Asc - shift);
        }
        lineH = Math.Max(maxAscent + maxDescent, 1f);

        // Parent font metrics for CSS2 vertical-align: text-top / text-bottom
        float parentTextTop = y + minLeadingTop;
        float parentTextBottom = y + unshiftedLineH - minLeadingTop;
        if (_fontCache != null)
        {
            var pFont = ResolveRunFont(containerStyle);
            float pContentH = pFont.GetHeight(_measureG);
            float cellH = pFont.FontFamily.GetLineSpacing(pFont.Style);
            float ascentU = pFont.FontFamily.GetCellAscent(pFont.Style);
            float pAsc = cellH > 0f ? pContentH * (ascentU / cellH) : pContentH * 0.8f;
            float pDesc = pContentH - pAsc;
            float baselineY = y + maxAscent;
            parentTextTop = baselineY - pAsc;
            parentTextBottom = baselineY + pDesc;
        }

        float containerRight = containerX + containerWidth;
        float leftEdge = containerX;
        float rightEdge = containerRight;
        if (floats != null && floats.HasFloats)
        {
            leftEdge = Math.Max(containerX, floats.GetLeftEdge(y));
            float re = floats.GetRightEdge(y);
            if (re != float.MaxValue)
                rightEdge = Math.Min(rightEdge, re);
        }
        if (LayoutTrace.Enabled)
            LayoutTrace.Log($"FlushLine y={y:F1} firstLine={firstLine} containerX={containerX:F1} " +
                $"=> leftEdge={leftEdge:F1} rightEdge={rightEdge:F1} lineW={effectiveLineW:F1} " +
                $"firstWord=\"{Truncate(visibleCount > 0 ? items[0].Box.TextRun : null)}\"");

        if (firstLine) leftEdge += ResolveTextIndent(containerStyle, containerWidth);
        float x = leftEdge;
        float extra = 0f;

        TextAlign alignment = containerStyle.TextAlign;
        if (alignment == TextAlign.Left &&
            containerStyle.Direction == DirectionValue.Rtl &&
            string.Equals(containerStyle.UnicodeBidi, "bidi-override", StringComparison.OrdinalIgnoreCase))
            alignment = TextAlign.Right;

        switch (alignment)
        {
            case TextAlign.Center:
                x += Math.Max(0f, (rightEdge - leftEdge - effectiveLineW) / 2f);
                break;
            case TextAlign.Right:
                x += Math.Max(0f, rightEdge - leftEdge - effectiveLineW);
                break;
            case TextAlign.Justify when justifyLine && visibleCount > 1:
                int spaceGaps = 0;
                for (int i = 0; i < visibleCount; i++)
                    if (items[i].Box.TextRun == " ")
                        spaceGaps++;
                if (spaceGaps > 0)
                    extra = Math.Max(0f, (rightEdge - leftEdge - effectiveLineW) / spaceGaps);
                break;
        }

        if (Retro96.DebugLog.Enabled)
            Retro96.DebugLog.Write($"[flushdbg] y={y:F1} textAlign={containerStyle.TextAlign} " +
                $"leftEdge={leftEdge:F1} rightEdge={rightEdge:F1} lineW={effectiveLineW:F1} " +
                $"computed_x={x:F1} firstWord=\"{Truncate(visibleCount > 0 ? items[0].Box.TextRun : null)}\"");

        for (int i = 0; i < visibleCount; i++)
        {
            var it = items[i];
            var box = it.Box;

            if (i > 0) x += InterItemLetterSpacing(items[i - 1].Box, box);

            if (firstLine &&
                GetFirstLineStyle(box, containerStyle) is { } firstLineStyle)
                box.StyleOverride = firstLineStyle;

            if (it.Ruby is { } ruby)
            {
                PlaceRuby(ruby, x, y + maxAscent - GetBaselineShift(it, lineH) - it.Asc, it.W);
                x += it.W;
                continue;
            }

            box.X = x + it.MarginL;
            if (!it.Atomic)
            {
                bool isFirstLetterBox = box.StyleOverride is { } boxStyle &&
                    ReferenceEquals(box.Element?.Style?.FirstLetterStyle, boxStyle);
                box.Width = Math.Max(0f, it.W -
                    box.PaddingLeft - box.PaddingRight - box.BorderLeft - box.BorderRight);
                box.Height = isFirstLetterBox
                    ? Math.Max(0f, it.H - box.PaddingTop - box.PaddingBottom -
                        box.BorderTop - box.BorderBottom)
                    : it.H;
            }

            float contentY;
            switch (it.VA)
            {
                case VAlignMode.Top:
                    contentY = y + minLeadingTop - it.LeadingTop;
                    break;
                case VAlignMode.TextTop:
                    contentY = parentTextTop - it.LeadingTop;
                    break;
                case VAlignMode.Middle:
                    contentY = y + (unshiftedLineH - it.ContentHeight) / 2f - it.LeadingTop;
                    break;
                case VAlignMode.Bottom:
                    contentY = y + unshiftedLineH - minLeadingTop - it.ContentHeight - it.LeadingTop;
                    break;
                case VAlignMode.TextBottom:
                    contentY = parentTextBottom - it.ContentHeight - it.LeadingTop;
                    break;
                default:
                    // text snaps the shared baseline, not each run's top, so
                    // fonts with different ascents stay level
                    contentY = it.Box.TextRun != null
                        ? MathF.Round(y + maxAscent - GetBaselineShift(it, lineH)) - it.Asc
                        : y + maxAscent - it.Asc - GetBaselineShift(it, lineH);
                    break;
            }

            if (!it.Atomic && (it.VA != VAlignMode.Baseline || it.Box.TextRun == null))
                contentY = MathF.Round(contentY);

            bool isFirstLetterFragment = box.StyleOverride is { } firstLetterStyle &&
                ReferenceEquals(box.Element?.Style?.FirstLetterStyle, firstLetterStyle);
            box.Y = it.Atomic || isFirstLetterFragment
                ? contentY + VerticalControlMargins(it).Top
                : contentY - box.BorderTop - box.PaddingTop;

            x += it.MarginL + it.W + it.MarginR;
            if (extra > 0f && it.Box.TextRun == " ")
                x += extra;
        }

        return lineH;
    }

    // Each base run and the <rt> text after it become one unbreakable item,
    // as wide as the wider of the two and tall enough to stack them.
    private static List<MeasuredItem> GroupRuby(List<MeasuredItem> items, bool mirrored)
    {
        var grouped = new List<MeasuredItem>(items.Count);
        int i = 0;
        while (i < items.Count)
        {
            var ruby = RubyOf(items[i], out bool isAnnotation);
            if (ruby == null || isAnnotation || items[i].Box.TextRun == " ")
            {
                grouped.Add(items[i++]);
                continue;
            }

            int annotationStart = i;
            while (annotationStart < items.Count &&
                   RubyOf(items[annotationStart], out bool inRt) == ruby && !inRt)
                annotationStart++;
            int end = annotationStart;
            while (end < items.Count && RubyOf(items[end], out bool inRt) == ruby && inRt)
                end++;

            if (end == annotationStart)
            {
                grouped.AddRange(items.GetRange(i, end - i));
                i = end;
                continue;
            }

            var baseRun = items.GetRange(i, annotationStart - i);
            var annotation = items.GetRange(annotationStart, end - annotationStart);
            var trailingSpaces = new List<MeasuredItem>();
            foreach (var run in new[] { baseRun, annotation })
                while (run.Count > 0 && run[^1].Box.TextRun == " ")
                {
                    trailingSpaces.Add(run[^1]);
                    run.RemoveAt(run.Count - 1);
                }

            if (annotation.Count == 0)
                grouped.AddRange(baseRun);
            else
                grouped.Add(StackRuby(
                    new RubyPair([annotation], [baseRun], mirrored), baseRun[0].BreakBefore));
            grouped.AddRange(trailingSpaces);
            i = end;
        }
        return grouped;
    }

    private static MeasuredItem StackRuby(RubyPair pair, bool breakBefore)
    {
        var first = pair.BaseRows[0];
        float annotationHeight = pair.AnnotationRows.Sum(RubyRowHeight);
        float height = annotationHeight + pair.BaseRows.Sum(RubyRowHeight);
        float width = pair.AnnotationRows.Concat(pair.BaseRows).Max(RubyRowWidth);
        return new MeasuredItem(first[0].Box, width, height,
            annotationHeight + first.Max(item => item.Asc), height,
            first.Min(item => item.LeadingTop),
            VAlignMode.Baseline, Atomic: false, 0f, 0f,
            BreakBefore: breakBefore, Ruby: pair);
    }

    // A pair wider than the line wraps the annotation and the base separately,
    // each into centred rows, with all annotation rows above the base.
    private static MeasuredItem WrapRuby(
        MeasuredItem item, RubyPair pair, float maxWidth, bool inTableCell)
    {
        List<List<MeasuredItem>> Wrap(List<List<MeasuredItem>> rows)
        {
            var wrapped = new List<List<MeasuredItem>> { new() };
            float width = 0f;
            foreach (var part in rows.SelectMany(row => row).ToList())
            {
                // CJK may break between any two characters. Latin words only
                // split inside table cells, like the text around them.
                var pieces = !pair.Mirrored && !part.Atomic && part.W > maxWidth &&
                             part.Box.TextRun is { Length: > 1 } text &&
                             (inTableCell || text.Any(c => c >= '\u2E80'))
                    ? SplitOversizedText(part.Box)
                    : [];
                foreach (var piece in pieces.Count > 0 ? pieces : [part])
                {
                    var row = wrapped[^1];
                    float pieceWidth = piece.MarginL + piece.W + piece.MarginR;
                    if (row.Count > 0 && piece.Box.TextRun != " " &&
                        width + pieceWidth > maxWidth + 0.01f && CanBreakBetween(row[^1], piece))
                    {
                        wrapped.Add(row = new());
                        width = 0f;
                    }
                    row.Add(piece);
                    width += pieceWidth;
                }
            }
            return wrapped;
        }

        return StackRuby(
            pair with { AnnotationRows = Wrap(pair.AnnotationRows), BaseRows = Wrap(pair.BaseRows) },
            item.BreakBefore);
    }

    private static DomElement? RubyOf(MeasuredItem item, out bool isAnnotation)
    {
        isAnnotation = false;
        if (item.Box.IsFloated || item.IsHardLineBreak || item.IsBreakOpportunity ||
            item.Box.Element?.TagName == "br")
            return null;
        return FindRuby(item.Box, out isAnnotation);
    }

    internal static DomElement? FindRuby(LayoutBox box, out bool isAnnotation)
    {
        isAnnotation = false;
        for (var element = box.Element; element != null; element = element.Parent as DomElement)
        {
            if (element.TagName == "ruby") return element;
            if (element.TagName == "rt") isAnnotation = true;
        }
        return null;
    }

    private static float RubyRowHeight(List<MeasuredItem> row) =>
        row.Max(item => item.Asc) + row.Max(item => item.H - item.Asc);

    // Trailing spaces hang off the row so they don't skew its centring.
    private static float RubyRowWidth(List<MeasuredItem> row)
    {
        int count = row.Count;
        while (count > 0 && row[count - 1].Box.TextRun == " ")
            count--;

        float width = 0f;
        for (int i = 0; i < count; i++)
        {
            if (i > 0) width += InterItemLetterSpacing(row[i - 1].Box, row[i].Box);
            width += row[i].MarginL + row[i].W + row[i].MarginR;
        }
        return width;
    }

    private static void PlaceRuby(RubyPair pair, float x, float top, float width)
    {
        foreach (var row in pair.AnnotationRows.Concat(pair.BaseRows))
        {
            var visual = pair.Mirrored ? Enumerable.Reverse(row).ToList() : row;
            PlaceRubyRow(visual, x + (width - RubyRowWidth(row)) / 2f,
                MathF.Round(top + row.Max(item => item.Asc)));
            top += RubyRowHeight(row);
        }
    }

    private static void PlaceRubyRow(List<MeasuredItem> row, float x, float baseline)
    {
        for (int i = 0; i < row.Count; i++)
        {
            var item = row[i];
            var box = item.Box;
            if (i > 0) x += InterItemLetterSpacing(row[i - 1].Box, box);

            box.X = x + item.MarginL;
            if (item.Atomic)
                box.Y = baseline - item.Asc;
            else
            {
                box.Width = Math.Max(0f, item.W -
                    box.PaddingLeft - box.PaddingRight - box.BorderLeft - box.BorderRight);
                box.Height = item.H;
                box.Y = baseline - item.Asc - box.BorderTop - box.PaddingTop;
            }
            x += item.MarginL + item.W + item.MarginR;
        }
    }

    private static float GetBaselineShift(MeasuredItem item, float lineHeight)
    {
        var box = item.Box;
        var style = box.StyleOverride ?? box.Element?.Style;
        float shift = 0f;
        if (style?.VerticalAlign == VerticalAlign.Super || box.Element?.TagName == "sup")
            shift += item.H * 0.35f;
        else if (style?.VerticalAlign == VerticalAlign.Sub || box.Element?.TagName == "sub")
            shift -= item.H * 0.25f;
        if (style?.VerticalAlignPercent is { } percent)
            shift += lineHeight * percent / 100f;
        if (style?.VerticalAlignLength is { } length)
            shift += length;
        return shift;
    }

    private static float ResolveTextIndent(ComputedStyle style, float containingWidth) =>
        style.TextIndentPercent.HasValue
            ? containingWidth * style.TextIndentPercent.Value / 100f
            : style.TextIndent;

    private static float ResolveInlinePadding(float value, float? percent, float containingWidth) =>
        Math.Max(0f, percent.HasValue ? containingWidth * percent.Value / 100f : value);

    private static float InterItemLetterSpacing(LayoutBox previous, LayoutBox current)
    {
        if (string.IsNullOrEmpty(previous.TextRun) || string.IsNullOrEmpty(current.TextRun))
            return 0f;
        var style = current.StyleOverride ?? current.Element?.Style;
        return style?.LetterSpacing ?? 0f;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Measurement
    // ─────────────────────────────────────────────────────────────────────

    private static void MeasureBox(LayoutBox box,
        out float width, out float height, out float ascent,
        out float contentHeight, out float leadingTop,
        ComputedStyle? styleOverride = null)
    {
        if (box.Element?.TagName == "spacer" ||
            box.BoxType is BoxType.Replaced or BoxType.InlineBlock or BoxType.Frame
            || box.ReplacedImage != null)
        {
            var el = box.Element;

            if (el != null && el.TagName == "input" &&
                el.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant() == "hidden")
            {
                width = 0f; height = 0f; ascent = 0f;
                contentHeight = 0f; leadingTop = 0f;
                return;
            }

            float cw = box.Width > 0 ? box.Width : (box.ReplacedImage?.Width ?? 0);
            float ch = box.Height > 0 ? box.Height : (box.ReplacedImage?.Height ?? 0);

            if (el != null && ControlNaturalSize(el, el.Style, out float nw, out float nh))
            {
                if (nw > 0f && !el.HasAttr("width") && !box.ShrinkToFitCell &&
                    el.Style?.Width == null && el.Style?.WidthPercent == null)
                    box.Width = cw = Math.Max(cw, nw);
                if (nh > 0f && !el.HasAttr("height")) box.Height = ch = Math.Max(ch, nh);
            }

            width = cw + box.BorderLeft + box.BorderRight + box.PaddingLeft + box.PaddingRight;
            height = ch + box.BorderTop + box.BorderBottom + box.PaddingTop + box.PaddingBottom;
            contentHeight = height;
            leadingTop = 0f;

            bool isFormControl = el != null &&
                el.TagName is "input" or "select" or "button" or "textarea";
            // Checkboxes and radios sit on the text baseline; other controls
            // hang below it so their inner text lines up with the line's.
            bool isToggle = el is { TagName: "input" } &&
                el.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant()
                    is "checkbox" or "radio";
            // A textarea has no inner baseline to line up: its bottom edge sits on the line's.
            ascent = isFormControl && !isToggle && el!.TagName != "textarea"
                ? height * 0.68f : height;
            return;
        }

        if (!string.IsNullOrEmpty(box.TextRun))
        {
            if (box.TextRun == "\n")
            {
                var nlStyle = styleOverride ?? box.StyleOverride ?? box.Element?.Style;
                float nlSize = nlStyle?.FontSize > 0f ? nlStyle.FontSize : 16f;
                width = 0f;
                contentHeight = _fontCache != null && nlStyle != null
                    ? ResolveRunFont(nlStyle).GetHeight(_measureG)
                    : nlSize * 1.2f;
                height = (float)Math.Ceiling(contentHeight);
                ascent = height * 0.8f;
                leadingTop = 0f;
                return;
            }

            var style = styleOverride ?? box.StyleOverride ?? box.Element?.Style;
            if (_fontCache != null && style != null)
            {
                var measuredText = TransformText(box.TextRun, style.TextTransform, box.ContinuesWord);
                var font = ResolveRunFont(style, measuredText);
                width = MeasureTextWidth(measuredText, style);
                contentHeight = font.GetHeight(_measureG);

                height = style.LineHeightMode switch
                {
                    LineHeightMode.Number => (float)Math.Ceiling(Math.Max(0f, style.LineHeight) * style.FontSize),
                    LineHeightMode.Absolute => (float)Math.Ceiling(Math.Max(0f, style.LineHeightPixels)),
                    _ => (float)Math.Ceiling(contentHeight)
                };
                leadingTop = (height - contentHeight) / 2f;

                // must match the painter, which only offsets by the leading
                // when line-height is set
                ascent = font.AscentPx +
                    (style.LineHeightMode == LineHeightMode.Normal ? 0f : leadingTop);
                return;
            }

            float fSize = style?.FontSize > 0f ? style.FontSize : 16f;
            width = TransformText(box.TextRun!, style?.TextTransform ?? TextTransform.None).Length
                * fSize * 0.55f;
            contentHeight = fSize * 1.2f;
            height = style?.LineHeightMode switch
            {
                LineHeightMode.Number => Math.Max(0f, style.LineHeight * style.FontSize),
                LineHeightMode.Absolute => Math.Max(0f, style.LineHeightPixels),
                _ => contentHeight
            };
            leadingTop = (height - contentHeight) / 2f;
            ascent = fSize * 0.85f + leadingTop;
            return;
        }

        width = 0f; height = 0f; ascent = 0f;
        contentHeight = 0f; leadingTop = 0f;
    }

    private static ComputedStyle? GetFirstLineStyle(LayoutBox box, ComputedStyle containerStyle)
    {
        var element = box.Element;
        if (box.StyleOverride != null || string.IsNullOrEmpty(box.TextRun) ||
            element?.Style is not { } elementStyle)
            return null;

        if (elementStyle.FirstLineStyle is { } ownFirstLineStyle &&
            (ReferenceEquals(elementStyle, containerStyle) ||
             ReferenceEquals(box.Parent?.Element, element)))
            return ownFirstLineStyle;

        for (var parent = box.Parent; parent != null; parent = parent.Parent)
        {
            if (parent.Element?.Style?.FirstLineStyle is not { } parentFirstLineStyle)
                continue;

            var inlineFirstLineStyle = elementStyle.Clone();
            if (!elementStyle.OwnFontWeight)
                inlineFirstLineStyle.FontWeight = parentFirstLineStyle.FontWeight;
            if (!elementStyle.OwnFontStyle)
                inlineFirstLineStyle.FontStyle = parentFirstLineStyle.FontStyle;
            if (!elementStyle.OwnFontVariant)
                inlineFirstLineStyle.FontVariant = parentFirstLineStyle.FontVariant;
            if (!elementStyle.OwnTextTransform)
                inlineFirstLineStyle.TextTransform = parentFirstLineStyle.TextTransform;
            if (!elementStyle.OwnColor)
                inlineFirstLineStyle.Color = parentFirstLineStyle.Color;
            return inlineFirstLineStyle;
        }

        return null;
    }

    internal static string TransformText(string text, TextTransform transform,
        bool continuesWord = false) =>
        transform switch
        {
            TextTransform.Uppercase => text.ToUpperInvariant(),
            TextTransform.Lowercase => text.ToLowerInvariant(),
            TextTransform.Capitalize => CapitalizeWords(text, continuesWord),
            _ => text
        };

    private static string CapitalizeWords(string text, bool continuesWord = false)
    {
        var chars = text.ToCharArray();
        bool start = !continuesWord;
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsLetterOrDigit(chars[i]))
            {
                if (start) chars[i] = char.ToUpperInvariant(chars[i]);
                start = false;
            }
            else if (chars[i] != '\u00AD')
            {
                start = true;
            }
        }
        return new string(chars);
    }

    private static IEnumerable<LayoutBox> ApplyFirstLetter(
        LayoutBox box, HashSet<DomElement> appliedElements)
    {
        var element = box.Element;
        var elementStyle = element?.Style;
        var style = elementStyle?.FirstLetterStyle;
        string text = box.TextRun ?? "";
        bool supportsFirstLetter = elementStyle?.Display is
            DisplayValue.Block or DisplayValue.ListItem or DisplayValue.InlineBlock or
            DisplayValue.TableCell or DisplayValue.TableCaption or DisplayValue.RunIn;
        bool isGeneratedBefore = elementStyle?.GeneratedBefore is { } beforeStyle &&
            ReferenceEquals(box.StyleOverride, beforeStyle);
        if (style == null || element == null || !supportsFirstLetter || text.Length == 0 ||
            box.Parent == null || appliedElements.Contains(element) ||
            box.StyleOverride != null && !isGeneratedBefore)
        {
            yield return box;
            yield break;
        }

        int first = 0;
        while (first < text.Length && IsCollapsibleCssWhitespace(text[first])) first++;
        if (first >= text.Length)
        {
            yield return box;
            yield break;
        }

        int firstLetterEnd = isGeneratedBefore
            ? first + GetTextElementLength(text, first)
            : FindFirstLetterEnd(text, first);
        if (firstLetterEnd <= first)
        {
            yield return box;
            yield break;
        }

        appliedElements.Add(element);
        var firstBox = new LayoutBox(box.Element, BoxType.Inline)
        {
            TextRun = text[first..firstLetterEnd],
            Parent = box.Parent,
            StyleOverride = style,
            IsFloated = style.Float is FloatValue.Left or FloatValue.Right,
            FloatSide = style.Float
        };
        var rest = text[..first] + text[firstLetterEnd..];
        var restBox = new LayoutBox(box.Element, BoxType.Inline)
        {
            TextRun = rest,
            Parent = box.Parent,
            StyleOverride = box.StyleOverride
        };
        int index = box.Parent.Children.IndexOf(box);
        box.Parent.Children.RemoveAt(index);
        box.Parent.Children.Insert(index, firstBox);
        if (rest.Length > 0)
            box.Parent.Children.Insert(index + 1, restBox);

        yield return firstBox;
        if (rest.Length > 0)
            yield return restBox;
    }

    private static bool IsCollapsibleCssWhitespace(char value) =>
        value is ' ' or '\t' or '\n' or '\r' or '\f';

    private static int FindFirstLetterEnd(string text, int start)
    {
        int index = start;
        bool hasLetter = false;
        while (index < text.Length)
        {
            int length = GetTextElementLength(text, index);
            var category = GetUnicodeCategory(text, index);
            if (IsFirstLetterPunctuation(category))
            {
                // CSS2 §5.12.2: include punctuation preceding AND immediately following the first letter.
                index += length;
                continue;
            }

            if (hasLetter || category is not (UnicodeCategory.UppercaseLetter or
                UnicodeCategory.LowercaseLetter or
                UnicodeCategory.TitlecaseLetter or
                UnicodeCategory.ModifierLetter or
                UnicodeCategory.OtherLetter or
                UnicodeCategory.DecimalDigitNumber))
                break;

            hasLetter = true;
            index += length;
        }

        return hasLetter ? index : 0;
    }

    private static int GetTextElementLength(string text, int index)
    {
        int length = char.IsHighSurrogate(text[index]) && index + 1 < text.Length &&
            char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
        while (index + length < text.Length &&
               CharUnicodeInfo.GetUnicodeCategory(text, index + length) is
                   UnicodeCategory.NonSpacingMark or
                   UnicodeCategory.SpacingCombiningMark or
                   UnicodeCategory.EnclosingMark)
        {
            int markLength = char.IsHighSurrogate(text[index + length]) &&
                index + length + 1 < text.Length &&
                char.IsLowSurrogate(text[index + length + 1]) ? 2 : 1;
            length += markLength;
        }
        return length;
    }

    private static UnicodeCategory GetUnicodeCategory(string text, int index) =>
        CharUnicodeInfo.GetUnicodeCategory(text, index);

    private static bool IsFirstLetterPunctuation(UnicodeCategory category) =>
        category is UnicodeCategory.ConnectorPunctuation or
            UnicodeCategory.DashPunctuation or
            UnicodeCategory.OpenPunctuation or
            UnicodeCategory.ClosePunctuation or
            UnicodeCategory.InitialQuotePunctuation or
            UnicodeCategory.FinalQuotePunctuation or
            UnicodeCategory.OtherPunctuation;

    private static void ApplyFirstLetterBoxModel(
        LayoutBox box, ComputedStyle style, float containingWidth,
        bool applyVerticalPadding)
    {
        box.MarginLeft = ResolveInlineMargin(
            style.MarginLeft, style.MarginLeftPercent, containingWidth);
        box.MarginRight = ResolveInlineMargin(
            style.MarginRight, style.MarginRightPercent, containingWidth);
        box.PaddingTop = applyVerticalPadding
            ? ResolveInlinePadding(style.PaddingTop, style.PaddingTopPercent, containingWidth)
            : 0f;
        box.PaddingRight = ResolveInlinePadding(
            style.PaddingRight, style.PaddingRightPercent, containingWidth);
        box.PaddingBottom = applyVerticalPadding
            ? ResolveInlinePadding(style.PaddingBottom, style.PaddingBottomPercent, containingWidth)
            : 0f;
        box.PaddingLeft = ResolveInlinePadding(
            style.PaddingLeft, style.PaddingLeftPercent, containingWidth);
        box.BorderTop = BorderSnap.Width(style.BorderTopWidth, style.BorderTopStyle);
        box.BorderRight = BorderSnap.Width(style.BorderRightWidth, style.BorderRightStyle);
        box.BorderBottom = BorderSnap.Width(style.BorderBottomWidth, style.BorderBottomStyle);
        box.BorderLeft = BorderSnap.Width(style.BorderLeftWidth, style.BorderLeftStyle);
    }

    private static float ResolveInlineMargin(float value, float? percent, float containingWidth) =>
        percent.HasValue ? containingWidth * percent.Value / 100f : value;

    private static float GetAvailableWidth(float containerX, float y,
                                            float containerWidth, FloatContext? floats)
    {
        float containerRight = containerX + containerWidth;

        if (floats == null || !floats.HasFloats)
            return containerWidth;

        float l = Math.Max(containerX, floats.GetLeftEdge(y));
        float r = floats.GetRightEdge(y);
        r = (r == float.MaxValue) ? containerRight : Math.Min(r, containerRight);

        return Math.Max(0f, r - l);
    }

    private static string Truncate(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\n", "\\n");
        return s.Length <= 24 ? s : s[..24] + "…";
    }
}

public sealed record SelectRow(DomElement? Option, string Label, float Indent, bool IsGroupHeader);

public static class SelectRowModel
{
    public const float GroupIndent = 12f;

    public static bool IsDisabled(DomElement option) =>
        option.HasAttr("disabled") ||
        option.Parent is DomElement { TagName: "optgroup" } group && group.HasAttr("disabled");

    public static bool IsSelectable(SelectRow row) =>
        row.Option != null && !IsDisabled(row.Option);

    public static int FindSelectableRow(IReadOnlyList<SelectRow> rows, int start, int direction)
    {
        if (rows.Count == 0 || direction == 0)
            return -1;

        int step = Math.Sign(direction);
        for (int index = start; index >= 0 && index < rows.Count; index += step)
            if (IsSelectable(rows[index]))
                return index;
        return -1;
    }

    public static List<SelectRow> Build(DomElement select)
    {
        var rows = new List<SelectRow>();
        foreach (var node in select.Children)
        {
            if (node is not DomElement e)
                continue;
            switch (e.TagName)
            {
                case "optgroup":
                    {
                        string label = (e.GetAttr("label") ?? "").Trim();
                        if (label.Length == 0)
                            label = GroupTextContent(e);
                        rows.Add(new SelectRow(null, label, 0f, IsGroupHeader: true));
                        foreach (var child in e.Children)
                            if (child is DomElement opt && opt.TagName == "option")
                                rows.Add(new SelectRow(opt, OptionLabel(opt),
                                    GroupIndent, IsGroupHeader: false));
                        break;
                    }
                case "option":
                    rows.Add(new SelectRow(e, OptionLabel(e), 0f, IsGroupHeader: false));
                    break;
            }
        }
        return rows;
    }

    public static string OptionLabel(DomElement opt) =>
        (opt.GetAttr("label") ?? opt.InnerText ?? "").Trim();

    private static string GroupTextContent(DomElement group)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var child in group.Children)
            if (child is DomText t)
                sb.Append(t.Data);
        return sb.ToString().Trim();
    }
}

public static class LayoutTrace
{
    public static readonly bool Enabled =
        Retro96.DebugLog.Enabled ||
        Environment.GetEnvironmentVariable("RETRO96_TRACE_FLOATS") == "1";

    static LayoutTrace()
    {
        if (!Enabled) return;
        try
        {
            string markerPath = System.IO.Path.Combine(
                AppContext.BaseDirectory, "retro96-trace-marker.txt");
            System.IO.File.WriteAllText(markerPath,
                $"LayoutTrace loaded at {DateTime.Now:O}{Environment.NewLine}" +
                $"BaseDirectory={AppContext.BaseDirectory}{Environment.NewLine}" +
                $"RETRO96_TRACE_FLOATS env var raw value = " +
                $"'{Environment.GetEnvironmentVariable("RETRO96_TRACE_FLOATS") ?? "(not set)"}'{Environment.NewLine}" +
                $"Enabled={Enabled}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            try
            {
                string fallback = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "retro96-trace-marker.txt");
                System.IO.File.WriteAllText(fallback,
                    $"BaseDirectory write failed: {ex}{Environment.NewLine}");
            }
            catch { }
        }
    }

    private static readonly object Gate = new();

    public static void Log(string message)
    {
        if (!Enabled) return;

        System.Diagnostics.Debug.WriteLine("[float-trace] " + message);
        Console.WriteLine("[float-trace] " + message);

        lock (Gate)
        {
            string path = System.IO.Path.Combine(
                AppContext.BaseDirectory, "retro96-float-trace.txt");
            try
            {
                System.IO.File.AppendAllText(path, message + Environment.NewLine);
            }
            catch (Exception ex)
            {
                try
                {
                    string fallback = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "retro96-float-trace.txt");
                    System.IO.File.AppendAllText(fallback,
                        message + Environment.NewLine);
                    System.IO.File.AppendAllText(fallback,
                        $"[note] primary path '{path}' failed: {ex.Message}{Environment.NewLine}");
                }
                catch { }
            }
        }
    }
}
