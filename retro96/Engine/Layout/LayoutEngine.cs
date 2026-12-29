using System;
using System.Collections.Generic;
using Retro96.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

/// <summary>
/// Rounds solid border widths down to whole device pixels, as current browsers
/// do, so opposite sides paint equally wide at fractional zoom.
/// </summary>
internal static class BorderSnap
{
    public static float Scale = 1f;

    public static float Width(float cssWidth, BorderStyleValue style)
    {
        if (cssWidth <= 0f) return 0f;
        if (style != BorderStyleValue.Solid) return cssWidth;
        // The epsilon keeps an already snapped width from dropping a pixel.
        return MathF.Max(1f, MathF.Floor(cssWidth * Scale + 0.001f)) / Scale;
    }
}

/// <summary>
/// Orchestrates the complete layout pipeline for the Retro96 1996-era browser engine.
///
/// Coordinate model (consistent throughout the engine):
///   box.X / box.Y  = border-box origin (document-relative; margins external)
///   box.Width      = content width   (excludes margins/borders/padding)
///   box.Height     = content height  (excludes margins/borders/padding)
///
/// Visual box model for a child placed inside a parent:
///   child border-box left  = parentContentX + child.MarginLeft
///   child border-box top   = currentY       + collapsedTopMargin
///   child content left     = child.X + child.BorderLeft + child.PaddingLeft
///   child content top      = child.Y + child.BorderTop  + child.PaddingTop
///
/// Quirks implemented (Netscape Navigator 2 / 3, 1996):
///   NN23       – &lt;spacer type="horizontal"&gt;   inline spacer
///   NN24       – &lt;spacer type="vertical"&gt;      block  spacer
///   NN25       – &lt;multicol cols=N gutter=G&gt;   balanced multi-column block
///   NN-BLINK   – &lt;blink&gt;                      inline; flattened so its content
///                                             is measured — the runs keep the
///                                             blink element so the shell timer
///                                             can toggle them through it
///   NN-CENTER  – &lt;center&gt;                     block, centres inline runs AND block children
///   NN-FONT    – &lt;font size color face&gt;       inline; attributes resolved by StyleResolver
///   NN-NOBR    – &lt;nobr&gt;                       inline; no-break text
///   NN-PRE     – &lt;pre&gt;/&lt;listing&gt;/&lt;xmp&gt;         literal whitespace, tab stops at 8 cols, no wrap
///   IE-MARQUEE – &lt;marquee&gt;                     block; scrolled externally by the shell timer
///   HTML32-HR  – &lt;hr size width align&gt;         block rule, default ALIGN=center per HTML 3.2
/// </summary>
public static class LayoutEngine
{
    private const float DefaultBodyMarginH = 10f;
    private const float DefaultBodyMarginV = 10f;
    private const int PreTabStopColumns = 8;
    private const float MaxAttrLength = 32768f;
    private static readonly ComputedStyle DefaultStyle = new();

    public static LayoutBox BuildLayoutTree(
        DomDocument document,
        float viewportWidth,
        float viewportHeight)
    {
        if (document == null)
            return MakeRootBox(null, viewportWidth, viewportHeight);

        // Incremental path: when the previous tree is available and only
        // marked-dirty subtrees changed, patch it instead of rebuilding.
        // Rebuilds run with ReuseActive off, so full passes behave exactly
        // as before.
        var incrementalRoot = IncrementalLayout.Run(
            document, viewportWidth, viewportHeight);
        if (incrementalRoot != null)
            return incrementalRoot;

        foreach (var e in document.ElementDescendants())
        {
            e.Box = null;
            e.LayoutBox = null;
        }
        // A full rebuild is also the bookkeeping point: the fresh tree is
        // the current layout result, so nothing is dirty and the reuse
        // caches describe boxes that no longer exist in the tree.
        LayoutInvalidation.NoteFullLayout(document, viewportWidth, viewportHeight);

        var frameset = FindTopLevelFrameset(document);
        if (frameset != null)
            return LayoutFrameset(frameset, 0f, 0f, viewportWidth, viewportHeight);

        var body = document.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        if (body == null)
            return MakeRootBox(null, viewportWidth, viewportHeight);

        var rootBox = MakeRootBox(null, viewportWidth, viewportHeight);
        var bodyBox = BuildBodyBox(body, rootBox, viewportWidth);
        rootBox.Children.Add(bodyBox);

        if (Retro96.DebugLog.Enabled)
            Retro96.DebugLog.Write(
                $"BuildLayoutTree: body DOM children={body.Children.Count} " +
                $"({string.Join(",", body.Children.Select(n => n is DomElement de ? de.TagName : n is DomText dt ? $"text[{(dt.Data ?? "").Length}]" : n.GetType().Name))})");

        var rawChildren = GenerateBoxes(body, bodyBox, bodyBox.Width);
        NormaliseAndAttach(rawChildren, bodyBox);

        LayoutBlock(bodyBox, viewportWidth, viewportHeight);
        ExpandRoot(rootBox, viewportWidth, viewportHeight);

        // Record every element's finished box: the reusable state a later
        // incremental pass adopts (dirty elements included — their fresh
        // boxes become the new clean state).
        LayoutInvalidation.RecordLaidBoxes(document);

        if (Retro96.DebugLog.Enabled)
            Retro96.DebugLog.Write(
                $"BuildLayoutTree: bodyBox children={bodyBox.Children.Count} " +
                $"bodyBox W={bodyBox.Width} H={bodyBox.Height} X={bodyBox.X} Y={bodyBox.Y}");

        return rootBox;
    }

    private static DomElement? FindTopLevelFrameset(DomDocument document)
    {
        foreach (var e in document.ElementDescendants())
        {
            if (e.TagName != "frameset") continue;

            bool insideBody = false;
            for (var p = e.Parent; p != null; p = p.Parent)
            {
                if (p is DomElement pe && pe.TagName == "body")
                {
                    insideBody = true;
                    break;
                }
            }
            if (!insideBody) return e;
        }
        return null;
    }

    private static LayoutBox BuildBodyBox(
        DomElement body, LayoutBox rootBox, float viewportWidth)
    {
        int lm = Math.Max(body.GetAttrInt("leftmargin", -1),
                          body.GetAttrInt("marginwidth", -1));
        int rm = Math.Max(body.GetAttrInt("rightmargin", -1),
                          body.GetAttrInt("marginwidth", -1));
        int tm = Math.Max(body.GetAttrInt("topmargin", -1),
                          body.GetAttrInt("marginheight", -1));
        int bm = Math.Max(body.GetAttrInt("bottommargin", -1),
                          body.GetAttrInt("marginheight", -1));

        float attrL = lm >= 0 ? lm : DefaultBodyMarginH;
        float attrR = rm >= 0 ? rm : DefaultBodyMarginH;
        float attrT = tm >= 0 ? tm : DefaultBodyMarginV;
        float attrB = bm >= 0 ? bm : DefaultBodyMarginV;

        var style = body.Style;
        float marginL = ResolveStyleLength(style?.MarginLeft, style?.MarginLeftPercent, attrL, viewportWidth, allowNegative: true);
        float marginR = ResolveStyleLength(style?.MarginRight, style?.MarginRightPercent, attrR, viewportWidth, allowNegative: true);
        float marginT = ResolveStyleLength(style?.MarginTop, style?.MarginTopPercent, attrT, viewportWidth, allowNegative: true);
        float marginB = ResolveStyleLength(style?.MarginBottom, style?.MarginBottomPercent, attrB, viewportWidth, allowNegative: true);

        float padL = ResolveStyleLength(style?.PaddingLeft, style?.PaddingLeftPercent, 0f, viewportWidth);
        float padR = ResolveStyleLength(style?.PaddingRight, style?.PaddingRightPercent, 0f, viewportWidth);
        float padT = ResolveStyleLength(style?.PaddingTop, style?.PaddingTopPercent, 0f, viewportWidth);
        float padB = ResolveStyleLength(style?.PaddingBottom, style?.PaddingBottomPercent, 0f, viewportWidth);

        float borL = BorderSnap.Width(style?.BorderLeftWidth ?? 0f, style?.BorderLeftStyle ?? BorderStyleValue.None);
        float borR = BorderSnap.Width(style?.BorderRightWidth ?? 0f, style?.BorderRightStyle ?? BorderStyleValue.None);
        float borT = BorderSnap.Width(style?.BorderTopWidth ?? 0f, style?.BorderTopStyle ?? BorderStyleValue.None);
        float borB = BorderSnap.Width(style?.BorderBottomWidth ?? 0f, style?.BorderBottomStyle ?? BorderStyleValue.None);

        float contentW = Math.Max(0f,
            viewportWidth - marginL - marginR - borL - borR - padL - padR);

        var bodyBox = new LayoutBox(body, BoxType.Block)
        {
            X = marginL,
            Y = marginT,
            Width = contentW,
            Height = 0f,
            MarginTop = marginT,
            MarginRight = marginR,
            MarginBottom = marginB,
            MarginLeft = marginL,
            PaddingTop = padT,
            PaddingRight = padR,
            PaddingBottom = padB,
            PaddingLeft = padL,
            BorderTop = borT,
            BorderRight = borR,
            BorderBottom = borB,
            BorderLeft = borL,
            Parent = rootBox
        };

        PublishBox(body, bodyBox);
        return bodyBox;
    }

    private static void PublishBox(DomElement element, LayoutBox box)
    {
        element.LayoutBox = box;
        element.Box = box;
    }

    // ── incremental layout entry (called from BuildLayoutTree) ────────

    /// <summary>One incremental pass: re-lay the body box's dirty children
    /// against its (unchanged) width, adopting clean children's existing
    /// boxes and shifting later siblings.  Returns the same root, or null
    /// when the shape of the change needs the full builder.</summary>
    internal static LayoutBox? TryRunIncremental(
        DomDocument document, float viewportWidth, float viewportHeight)
    {
        return IncrementalLayout.Run(document, viewportWidth, viewportHeight);
    }

    /// <summary>Public wrapper the incremental driver calls after patching
    /// the tree: recompute the root extent from the live (half-reused)
    /// tree.</summary>
    internal static void ExpandRootPublic(
        LayoutBox root, float viewportWidth, float viewportHeight) =>
        ExpandRoot(root, viewportWidth, viewportHeight);

    /// <summary>Relay the body's children incrementally.  The pass IS the
    /// full body path — GenerateBoxes (with adoption), NormaliseAndAttach,
    /// LayoutBlock — so a regenerated element goes through byte-identical
    /// code; only the reuse decision differs: a clean element whose previous
    /// box's parent is this same body box returns the previous box object,
    /// frozen (translated, never re-laid).</summary>
    internal static void RelayoutBodyIncrementally(
        DomDocument document, LayoutBox bodyBox,
        float viewportWidth, float viewportHeight)
    {
        LayoutInvalidation.ReuseActive = true;
        try
        {
            var body = BodyOwnerElement(document);
            var previousChildren = bodyBox.Children.ToList();
            // Positions by value: an adopted child is the same object, moved in place.
            var previousPositions = new Dictionary<DomElement, (float X, float Y)>();
            foreach (var child in previousChildren)
                if (child.Element != null)
                    previousPositions.TryAdd(child.Element, (child.X, child.Y));

            // Same shape as the full path: regenerate, normalise, lay out.
            // Publishing starts from a clean slate so elements that stop
            // generating boxes (display:none, non-visual) lose their stale
            // references; the reuse cache (LaidBox) is separate and
            // unaffected, so adoption still works.
            // Adoption republishes only the subtree root, so remember the
            // descendants' links before they are cleared.
            List<(DomElement Element, LayoutBox Box)> previousLinks;
            using (Retro96.DebugLog.Time("inc-unlink"))
            {
                previousLinks = document.ElementDescendants()
                    .Where(e => !ReferenceEquals(e, body) && e.LayoutBox != null)
                    .Select(e => (Element: e, Box: e.LayoutBox!))
                    .ToList();
                foreach (var e in document.ElementDescendants())
                {
                    if (!ReferenceEquals(e, body))
                    {
                        e.Box = null;
                        e.LayoutBox = null;
                    }
                }
            }
            bodyBox.Children.Clear();
            // Layout reads a positive height as authored, so last pass's height
            // would stick even after the content got shorter.
            bodyBox.Height = 0f;
            using (Retro96.DebugLog.Time("inc-boxes"))
            {
                var rawChildren = GenerateBoxes(body, bodyBox, bodyBox.Width, adopting: true);
                NormaliseAndAttach(rawChildren, bodyBox);
            }
            using (Retro96.DebugLog.Time("inc-layout"))
                LayoutBlock(bodyBox, viewportWidth, viewportHeight);

            using (Retro96.DebugLog.Time("inc-relink"))
            {
                var liveBoxes = bodyBox.Descendants().ToHashSet();
                foreach (var (element, box) in previousLinks)
                    if (element.LayoutBox == null && liveBoxes.Contains(box))
                        PublishBox(element, box);
            }

            foreach (var child in bodyBox.Children)
            {
                if (child.Element != null &&
                    previousPositions.TryGetValue(child.Element, out var old) &&
                    (Math.Abs(child.X - old.X) > 0.01f || Math.Abs(child.Y - old.Y) > 0.01f))
                    LayoutInvalidation.AddPaintRects(child, old.X, old.Y);
            }
        }
        finally
        {
            LayoutInvalidation.ReuseActive = false;
        }
    }

    private static DomElement BodyOwnerElement(DomDocument document) =>
        document.ElementDescendants().First(e => e.TagName == "body");

    /// <summary>Adoption decision, in one place.  A clean element whose
    /// recorded box's parent IS the parent box being generated against can
    /// return its previous box: the parent box object is unchanged, hence
    /// its content width (the whole layout-input key) is unchanged, hence
    /// the previous internal layout is still exact.  Callers must publish
    /// the box (element↔box link) and set IsReusedSubtree.</summary>
    internal static LayoutBox? AdoptableBox(DomElement element, LayoutBox parentBox)
    {
        if (!LayoutInvalidation.ReuseActive ||
            LayoutInvalidation.IsSubtreeDirty(element))
            return null;
        var cached = LayoutInvalidation.ReuseBoxFor(element);
        if (cached == null)
            return null;
        if (cached.Parent == parentBox)
        {
            cached.MovesAsSubtree = false;
            return cached;
        }
        if (!CanChangeParent(element, cached, parentBox))
            return null;
        cached.Parent = parentBox;
        cached.MovesAsSubtree = true;
        return cached;
    }

    // Limited to authored widths, which are known before the new parent is laid
    // out. Percent heights and positioned roots depend on more than width.
    private static bool CanChangeParent(DomElement element, LayoutBox cached, LayoutBox parentBox) =>
        cached.Parent is { } oldParent &&
        parentBox.Element != null && oldParent.Element == parentBox.Element &&
        parentBox.BoxType == BoxType.Block &&
        cached.BoxType is BoxType.Block or BoxType.Table &&
        parentBox.Width > 0f && Math.Abs(oldParent.Width - parentBox.Width) <= 0.01f &&
        element.Style is { Position: PositionValue.Static,
            HeightPercent: null, MinHeightPercent: null, MaxHeightPercent: null };

    private static float ResolveStyleLength(float? absolute, float? percent, float fallback,
        float containingWidth, bool allowNegative = false)
    {
        if (percent.HasValue)
        {
            float value = containingWidth * percent.Value / 100f;
            return allowNegative ? value : Math.Max(0f, value);
        }
        if (absolute.HasValue)
            return allowNegative ? absolute.Value : Math.Max(0f, absolute.Value);
        return Math.Max(0f, fallback);
    }

    private static List<LayoutBox> GenerateBoxes(
        DomElement element, LayoutBox parentBox, float containingWidth,
        bool inheritedPre = false, bool adopting = false)
    {
        var result = new List<LayoutBox>();

        bool parentIsPre = inheritedPre
            || element.Style?.WhiteSpace == WhiteSpaceValue.Pre
            || element.TagName is "pre" or "listing" or "xmp" or "plaintext";

        AddGeneratedContent(element, parentBox, result, before: true);

        foreach (var node in element.Children)
        {
            switch (node)
            {
                case DomElement elem:
                    {
                        if (IsNonVisualTag(elem.TagName))
                            break;

                        var style = elem.Style ?? FallbackStyleFor(elem);
                        if (style == null)
                            break;

                        if (elem.Style == null) elem.Style = style;

                        if (style.Display == DisplayValue.None)
                            break;

                        if (elem.TagName == "spacer")
                        {
                            var spacer = CreateSpacerBox(elem, parentBox);
                            if (spacer != null) result.Add(spacer);
                            break;
                        }

                        if (style.Display == DisplayValue.RunIn &&
                            IsFollowedByBlockSibling(elem))
                        {
                            var runInBox = new LayoutBox(elem, BoxType.Inline)
                            {
                                Parent = parentBox,
                                IsRunIn = true
                            };
                            PublishBox(elem, runInBox);
                            var runInChildren = GenerateBoxes(elem, runInBox,
                                containingWidth, parentIsPre, adopting);
                            NormaliseAndAttach(runInChildren, runInBox);
                            result.Add(runInBox);
                            break;
                        }

                        var boxType = DetermineBoxType(elem, style);
                        if (style.Display == DisplayValue.TableCell &&
                            elem.TagName is not ("td" or "th") &&
                            !IsTableFormattingParent(parentBox))
                        {
                            boxType = BoxType.InlineBlock;
                        }
                        if (elem.TagName == "object" &&
                            elem.GetAttr("classid")?.StartsWith("clsid:", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            boxType = BoxType.InlineBlock;
                        }

                        if (boxType == BoxType.Inline &&
                            (style.Float != FloatValue.None ||
                             style.Position is PositionValue.Absolute or PositionValue.Fixed))
                            boxType = BoxType.Block;

                        if (boxType == BoxType.Inline
                            && elem.TagName != "br"
                            && elem.TagName != "wbr")
                        {
                            var inlineChildren = GenerateBoxes(elem, parentBox,
                                containingWidth, parentIsPre, adopting);
                            if (inlineChildren.Count > 0)
                            {
                                if (inlineChildren[0].Element != elem)
                                {
                                    inlineChildren[0].InlineWrapperMarginLeft += style.MarginLeftPercent.HasValue
                                        ? containingWidth * style.MarginLeftPercent.Value / 100f
                                        : style.MarginLeft;
                                }
                                if (inlineChildren[^1].Element != elem)
                                {
                                    inlineChildren[^1].InlineWrapperMarginRight += style.MarginRightPercent.HasValue
                                        ? containingWidth * style.MarginRightPercent.Value / 100f
                                        : style.MarginRight;
                                }
                            }
                            result.AddRange(inlineChildren);
                            break;
                        }

                        // Incremental adoption: clean element + previous box
                        // parented to this same parentBox ⇒ previous layout
                        // inputs (content width) are unchanged ⇒ return the
                        // existing box frozen.  Placement will translate it;
                        // nothing below it re-runs.
                        if (adopting && AdoptableBox(elem, parentBox) is { } adopted)
                        {
                            adopted.IsReusedSubtree = true;
                            LayoutInvalidation.ReusedBoxes++;
                            PublishBox(elem, adopted);
                            result.Add(adopted);
                            break;
                        }

                        var box = new LayoutBox(elem, boxType) { Parent = parentBox };
                        PublishBox(elem, box);
                        LayoutInvalidation.LaidOutBoxes++;

                        ApplyStylesToBox(box, style);
                        ApplyHtmlPresentationalAttrs(box, elem, containingWidth);

                        if (elem.TagName == "dd")
                            box.MarginLeft = Math.Max(box.MarginLeft, 40f);

                        if (BrowserRuntime.UsesIe5BoxModelFor(elem.OwnerDocument()) &&
                            elem.TagName == "img" &&
                            (style.Width is > 0f || style.Height is > 0f))
                        {
                            box.PaddingLeft = 0f;
                            box.PaddingRight = 0f;
                            box.PaddingTop = 0f;
                            box.PaddingBottom = 0f;
                        }
                        if (style.Width is > 0f)
                            box.Width = AuthoredContentExtent(elem, style.Width.Value,
                                box.PaddingLeft + box.PaddingRight,
                                box.BorderLeft + box.BorderRight);
                        if (style.Height is > 0f)
                            box.Height = AuthoredContentExtent(elem, style.Height.Value,
                                box.PaddingTop + box.PaddingBottom,
                                box.BorderTop + box.BorderBottom);

                        if (boxType == BoxType.Replaced && elem.IsImage())
                            ResolveImageNaturalSize(box, elem);

                        if (box.Width > 0f) ClampWidthToBounds(box, containingWidth);
                        if (box.Height > 0f) ClampHeightToBounds(box, 0f);

                        if (boxType != BoxType.Replaced && boxType != BoxType.Frame)
                        {
                            float childContaining = box.Width > 0f ? box.Width : containingWidth;
                            var childRaw = GenerateBoxes(elem, box, childContaining,
                                inheritedPre: parentIsPre, adopting: adopting);
                            NormaliseAndAttach(childRaw, box);
                        }

                        result.Add(box);
                        break;
                    }

                case DomText textNode:
                    {
                        if (parentIsPre)
                        {
                            bool strip = ShouldStripLeadingNewline(textNode, element);
                            AddPreFormattedText(textNode.Data ?? "", element, parentBox,
                                                result, strip,
                                                HasFollowingContent(textNode));
                        }
                        else
                        {
                            string data = CollapseWhitespace(textNode.Data ?? "");
                            if (data.Length == 0)
                                break;

                            result.Add(new LayoutBox(element, BoxType.Inline)
                            {
                                TextRun = Render.GlyphSubstitution.MapGlyphs(data),
                                Parent = parentBox,
                                StyleOverride = textNode.BaseFontStyle
                            });
                        }
                        break;
                    }
            }
        }

        AddGeneratedContent(element, parentBox, result, before: false);
        return result;
    }

    private static void AddGeneratedContent(
        DomElement element, LayoutBox parentBox, List<LayoutBox> result, bool before)
    {
        var pseudo = before ? element.Style?.GeneratedBefore : element.Style?.GeneratedAfter;
        if (pseudo == null)
            return;

        var tokens = pseudo.Content;
        if (tokens == null || tokens.Count == 0)
            return;
        if (pseudo.Display == DisplayValue.Marker)
            return;

        string text = pseudo.ResolvedGeneratedContentText ?? GeneratedContentText(tokens, element);
        if (text.Length == 0)
            return;

        result.Add(new LayoutBox(element, BoxType.Inline)
        {
            TextRun = Render.GlyphSubstitution.MapGlyphs(text),
            Parent = parentBox,
            StyleOverride = pseudo
        });
    }

    internal static string GeneratedContentText(List<ContentToken> tokens, DomElement element)
    {
        var sb = new StringBuilder();
        foreach (var token in tokens)
        {
            switch (token.Type)
            {
                case "string":
                    sb.Append(token.Text);
                    break;
                case "attr":
                    sb.Append(element.GetAttr(token.Text) ?? string.Empty);
                    break;
            }
        }
        return sb.ToString();
    }

    private static bool ShouldStripLeadingNewline(DomText node, DomElement owner)
    {
        if (!ReferenceEquals(node.Parent, owner)) return false;
        bool ownerIsPre = owner.TagName is "pre" or "listing" or "xmp" or "plaintext"
            || owner.Style?.WhiteSpace == WhiteSpaceValue.Pre;
        if (!ownerIsPre) return false;
        return owner.Children.Count > 0 && ReferenceEquals(owner.Children[0], node);
    }

    private static bool HasFollowingContent(DomNode node)
    {
        for (var current = node; current.Parent is DomElement parent; current = parent)
        {
            for (int i = parent.Children.IndexOf(current) + 1; i < parent.Children.Count; i++)
            {
                var sibling = parent.Children[i];
                if (sibling is DomText { Data.Length: > 0 } ||
                    sibling is DomElement element && !IsNonVisualTag(element.TagName))
                    return true;
            }
            if (parent.Style?.Display != DisplayValue.Inline)
                break;
        }
        return false;
    }

    private static void AddPreFormattedText(
        string data, DomElement owner, LayoutBox parentBox, List<LayoutBox> result,
        bool stripLeadingNewline, bool hasFollowingContent)
    {
        if (stripLeadingNewline)
        {
            if (data.StartsWith("\r\n")) data = data[2..];
            else if (data.StartsWith('\n')) data = data[1..];
        }

        var lines = data.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int last = lines.Length - 1;
        // Only the block's final newline is invisible. Scripts append one text
        // node per log line, and those newlines must still break.
        if (!hasFollowingContent && last > 0 && lines[last].Length == 0)
            last--;

        for (int i = 0; i <= last; i++)
        {
            string line = ExpandTabs(lines[i]);

            if (line.Length > 0)
            {
                result.Add(new LayoutBox(owner, BoxType.Inline)
                {
                    TextRun = Render.GlyphSubstitution.MapGlyphs(line),
                    Parent = parentBox
                });
            }

            if (i < last)
            {
                var brElem = new DomElement("br");
                brElem.Style = FallbackStyleFor(brElem);
                result.Add(new LayoutBox(brElem, BoxType.Inline)
                {
                    Parent = parentBox
                });
            }
        }
    }

    private static string ExpandTabs(string line)
    {
        if (line.IndexOf('\t') < 0)
            return line;

        var sb = new StringBuilder(line.Length + 8);
        int col = 0;
        foreach (char c in line)
        {
            if (c == '\t')
            {
                int spaces = PreTabStopColumns - (col % PreTabStopColumns);
                sb.Append(' ', spaces);
                col += spaces;
            }
            else
            {
                sb.Append(c);
                col++;
            }
        }
        return sb.ToString();
    }

    private static void NormaliseAndAttach(List<LayoutBox> rawBoxes, LayoutBox parent)
    {
        for (int i = 0; i < rawBoxes.Count; i++)
        {
            var runIn = rawBoxes[i];
            if (!runIn.IsRunIn)
                continue;

            int nextIndex = i + 1;
            while (nextIndex < rawBoxes.Count &&
                   rawBoxes[nextIndex].TextRun is { } text &&
                   IsAsciiWhitespaceOnly(text))
                nextIndex++;

            if (nextIndex < rawBoxes.Count && IsBlockLevel(rawBoxes[nextIndex]))
            {
                var target = rawBoxes[nextIndex];
                target.Children.InsertRange(0, runIn.Children);
                foreach (var child in runIn.Children)
                    child.Parent = target;
                runIn.Children.Clear();
                rawBoxes.RemoveAt(i--);
            }
            else
            {
                runIn.IsRunIn = false;
                runIn.BoxType = BoxType.Block;
            }
        }

        if (rawBoxes.Count == 0)
            return;

        bool hasBlock = rawBoxes.Any(b => IsBlockLevel(b) && !b.IsAbsolutelyPositioned);
        bool hasInline = rawBoxes.Any(b => !IsBlockLevel(b));

        if (!hasBlock || !hasInline)
        {
            if (IsAllWhitespaceRun(rawBoxes))
                return;

            foreach (var b in rawBoxes)
            {
                parent.Children.Add(b);
                b.Parent = parent;
            }
            return;
        }

        var inlineRun = new List<LayoutBox>();

        foreach (var b in rawBoxes)
        {
            // Out of flow, so it must not break the line it sits in.
            if (b.IsAbsolutelyPositioned)
            {
                parent.Children.Add(b);
                b.Parent = parent;
            }
            else if (IsBlockLevel(b))
            {
                if (inlineRun.Count > 0)
                {
                    FlushAnonBlock(inlineRun, parent);
                    inlineRun.Clear();
                }
                parent.Children.Add(b);
                b.Parent = parent;
            }
            else
            {
                inlineRun.Add(b);
            }
        }

        if (inlineRun.Count > 0)
            FlushAnonBlock(inlineRun, parent);
    }

    private static void FlushAnonBlock(List<LayoutBox> inlines, LayoutBox parent)
    {
        if (IsAllWhitespaceRun(inlines))
            return;

        var anon = new LayoutBox(null, BoxType.Anonymous) { Parent = parent };
        foreach (var b in inlines)
        {
            anon.Children.Add(b);
            b.Parent = anon;
        }
        parent.Children.Add(anon);
    }

    private static bool IsAllWhitespaceRun(List<LayoutBox> run) =>
        run.Count > 0 && run.All(b =>
            b.TextRun != null && IsAsciiWhitespaceOnly(b.TextRun));

    internal static bool IsAsciiWhitespaceOnly(string s)
    {
        foreach (char c in s)
            if (!IsAsciiWhitespace(c))
                return false;
        return true;
    }

    internal static bool IsAsciiWhitespace(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v';

    private static bool IsBlockLevel(LayoutBox b) =>
        b.Element?.TagName == "hr"
        || b.BoxType is
            BoxType.Block or BoxType.Table or BoxType.ListItem
            or BoxType.Anonymous or BoxType.TableRow or BoxType.TableCell
            or BoxType.TableCaption;

    private static bool IsFollowedByBlockSibling(DomElement element)
    {
        if (element.Parent is not DomElement parent)
            return false;

        int index = parent.Children.IndexOf(element);
        for (int i = index + 1; i < parent.Children.Count; i++)
        {
            if (parent.Children[i] is DomText text)
            {
                if (IsAsciiWhitespaceOnly(text.Data ?? ""))
                    continue;
                return false;
            }

            if (parent.Children[i] is not DomElement sibling)
                continue;
            if (IsNonVisualTag(sibling.TagName))
                continue;

            var style = sibling.Style ?? FallbackStyleFor(sibling);
            return style?.Display is DisplayValue.Block or DisplayValue.ListItem or
                DisplayValue.Table or DisplayValue.TableRow or DisplayValue.TableCell or
                DisplayValue.TableCaption;
        }

        return false;
    }

    private static LayoutBox? CreateSpacerBox(DomElement elem, LayoutBox parentBox)
    {
        string type = elem.GetAttrOrDefault("type", "horizontal").Trim().ToLowerInvariant();
        int size = Math.Max(0, elem.GetAttrInt("size", 0));
        int width = Math.Max(0, elem.GetAttrInt("width", size));
        int height = Math.Max(0, elem.GetAttrInt("height", size));

        LayoutBox? box = type switch
        {
            "horizontal" => new LayoutBox(elem, BoxType.Inline)
            { Width = Math.Max(1, width), Height = 1, Parent = parentBox },
            "vertical" => new LayoutBox(elem, BoxType.Block)
            { Width = 1, Height = Math.Max(1, height), Parent = parentBox },
            "block" => new LayoutBox(elem, BoxType.Block)
            { Width = Math.Max(1, width), Height = Math.Max(1, height), Parent = parentBox },
            _ => null
        };
        if (box != null) PublishBox(elem, box);
        return box;
    }

    private static bool IsTableFormattingParent(LayoutBox box)
    {
        if (box.BoxType is BoxType.Table or BoxType.TableRow)
            return true;

        if (box.Element?.TagName is "table" or "tr" or "thead" or "tbody" or "tfoot")
            return true;

        return box.Element?.Style?.Display is DisplayValue.Table or
            DisplayValue.TableRow or DisplayValue.TableRowGroup or
            DisplayValue.TableHeaderGroup or DisplayValue.TableFooterGroup;
    }

    private static BoxType DetermineBoxType(DomElement elem, ComputedStyle style)
    {
        switch (elem.TagName)
        {
            case "img":
            case "input":
            case "button":
            case "select":
            case "textarea":
            case "object":
            case "embed":
            case "hr":
            case "isindex":
            case "canvas":
                return BoxType.Replaced;

            // VML vector shapes (IE5, urn:schemas-microsoft-com:vml): the
            // geometry comes from attributes + the style attr, painted by
            // the renderer — replaced-box layout is exactly right.
            case "v:rect":
            case "v:roundrect":
            case "v:oval":
            case "v:line":
            case "v:shape":
            case "v:group":
                return BoxType.Replaced;

            case "iframe":
                return BoxType.Frame;
        }

        return style.Display switch
        {
            DisplayValue.Table => BoxType.Table,
            DisplayValue.InlineTable => BoxType.InlineBlock,
            DisplayValue.TableRow => BoxType.TableRow,
            DisplayValue.TableRowGroup or DisplayValue.TableHeaderGroup or
                DisplayValue.TableFooterGroup => BoxType.Block,
            DisplayValue.TableCell => BoxType.TableCell,
            DisplayValue.TableCaption => BoxType.TableCaption,
            DisplayValue.ListItem => BoxType.ListItem,
            DisplayValue.Block => BoxType.Block,
            DisplayValue.RunIn => BoxType.Block,
            DisplayValue.InlineBlock => BoxType.InlineBlock,
            DisplayValue.Compact => BoxType.Block,
            _ => BoxType.Inline
        };
    }

    private static void ApplyStylesToBox(LayoutBox box, ComputedStyle style)
    {
        box.MarginTop = style.MarginTop;
        box.MarginRight = style.MarginRight;
        box.MarginBottom = style.MarginBottom;
        box.MarginLeft = style.MarginLeft;
        box.MarginTopPercent = style.MarginTopPercent;
        box.MarginRightPercent = style.MarginRightPercent;
        box.MarginBottomPercent = style.MarginBottomPercent;
        box.MarginLeftPercent = style.MarginLeftPercent;

        box.MarginLeftAuto = style.MarginLeftAuto;
        box.MarginRightAuto = style.MarginRightAuto;

        box.PaddingTop = Math.Max(0f, style.PaddingTop);
        box.PaddingRight = Math.Max(0f, style.PaddingRight);
        box.PaddingBottom = Math.Max(0f, style.PaddingBottom);
        box.PaddingLeft = Math.Max(0f, style.PaddingLeft);
        box.PaddingTopPercent = style.PaddingTopPercent;
        box.PaddingRightPercent = style.PaddingRightPercent;
        box.PaddingBottomPercent = style.PaddingBottomPercent;
        box.PaddingLeftPercent = style.PaddingLeftPercent;
        box.ListMarkerInside = style.Display == DisplayValue.ListItem &&
                               style.ListStylePosition == ListStylePosition.Inside &&
                               style.ListStyleType != ListStyleType.None;

        box.BorderTop = BorderSnap.Width(style.BorderTopWidth, style.BorderTopStyle);
        box.BorderRight = BorderSnap.Width(style.BorderRightWidth, style.BorderRightStyle);
        box.BorderBottom = BorderSnap.Width(style.BorderBottomWidth, style.BorderBottomStyle);
        box.BorderLeft = BorderSnap.Width(style.BorderLeftWidth, style.BorderLeftStyle);

        box.IsFloated = style.Float != FloatValue.None;
        box.FloatSide = style.Float;
        box.IsAbsolutelyPositioned = style.Position == PositionValue.Absolute
                                  || style.Position == PositionValue.Fixed;

        box.StyleWidthPercent = style.WidthPercent;
    }

    private static void ResolveBoxPercentages(LayoutBox box, float containingWidth)
    {
        float basis = Math.Max(0f, containingWidth);
        if (box.MarginTopPercent.HasValue) box.MarginTop = basis * box.MarginTopPercent.Value / 100f;
        if (box.MarginRightPercent.HasValue) box.MarginRight = basis * box.MarginRightPercent.Value / 100f;
        if (box.MarginBottomPercent.HasValue) box.MarginBottom = basis * box.MarginBottomPercent.Value / 100f;
        if (box.MarginLeftPercent.HasValue) box.MarginLeft = basis * box.MarginLeftPercent.Value / 100f;
        if (box.PaddingTopPercent.HasValue) box.PaddingTop = Math.Max(0f, basis * box.PaddingTopPercent.Value / 100f);
        if (box.PaddingRightPercent.HasValue) box.PaddingRight = Math.Max(0f, basis * box.PaddingRightPercent.Value / 100f);
        if (box.PaddingBottomPercent.HasValue) box.PaddingBottom = Math.Max(0f, basis * box.PaddingBottomPercent.Value / 100f);
        if (box.PaddingLeftPercent.HasValue) box.PaddingLeft = Math.Max(0f, basis * box.PaddingLeftPercent.Value / 100f);
    }

    private static void ApplyHtmlPresentationalAttrs(
        LayoutBox box, DomElement elem, float containingWidth)
    {
        int hspace = Math.Max(0, elem.GetAttrInt("hspace", 0));
        int vspace = Math.Max(0, elem.GetAttrInt("vspace", 0));
        if (hspace > 0)
        {
            box.MarginLeft = Math.Max(box.MarginLeft, hspace);
            box.MarginRight = Math.Max(box.MarginRight, hspace);
        }
        if (vspace > 0)
        {
            box.MarginTop = Math.Max(box.MarginTop, vspace);
            box.MarginBottom = Math.Max(box.MarginBottom, vspace);
        }

        if (elem.TagName is "img" or "table" ||
            (elem.TagName == "input" &&
             elem.GetAttrOrDefault("type", "text").Trim()
                 .Equals("image", StringComparison.OrdinalIgnoreCase)))
        {
            int bw = elem.GetAttrInt("border", -1);
            if (bw < 0 && elem.HasAttr("border") &&
                string.IsNullOrWhiteSpace(elem.GetAttr("border")))
                bw = 1;
            if (bw >= 0)
            {
                bw = Math.Min(bw, (int)MaxAttrLength);
                var style = elem.Style;
                if (style?.OwnBorderTopWidth != true) box.BorderTop = bw;
                if (style?.OwnBorderRightWidth != true) box.BorderRight = bw;
                if (style?.OwnBorderBottomWidth != true) box.BorderBottom = bw;
                if (style?.OwnBorderLeftWidth != true) box.BorderLeft = bw;
            }
        }

        string? wAttr = elem.GetAttr("width");
        if (!string.IsNullOrEmpty(wAttr))
        {
            var parsed = ParseLengthOrPercent(wAttr);
            if (parsed.Percent.HasValue)
            {
                float computed = containingWidth * parsed.Percent.Value / 100f
                               - box.MarginLeft - box.MarginRight
                               - box.BorderLeft - box.BorderRight
                               - box.PaddingLeft - box.PaddingRight;
                if (computed > 0f) box.Width = Math.Min(computed, MaxAttrLength);
            }
            else if (parsed.Pixels > 0f)
            {
                box.Width = parsed.Pixels;
            }
        }

        string? hAttr = elem.GetAttr("height");
        if (!string.IsNullOrEmpty(hAttr))
        {
            var parsed = ParseLengthOrPercent(hAttr);
            if (parsed.Pixels > 0f)
                box.Height = parsed.Pixels;
        }

        if (elem.TagName is "img" or "iframe" or "object"
                        or "embed" or "table")
        {
            string align = elem.GetAttrOrDefault("align", "").Trim().ToLowerInvariant();
            if (align == "left")
            {
                box.IsFloated = true;
                box.FloatSide = FloatValue.Left;
            }
            else if (align == "right")
            {
                box.IsFloated = true;
                box.FloatSide = FloatValue.Right;
            }
        }

        switch (elem.TagName)
        {
            case "embed":
                if (box.Width <= 0f && box.Height <= 0f &&
                    !elem.HasAttr("width") && !elem.HasAttr("height"))
                {
                    box.Width = 0f;
                    box.Height = 0f;
                }
                else
                {
                    if (box.Width <= 0f && !elem.HasAttr("width")) box.Width = 145f;
                    if (box.Height <= 0f && !elem.HasAttr("height")) box.Height = 60f;
                }
                break;

            case "iframe":
                if (box.Width <= 0f) box.Width = 300f;
                if (box.Height <= 0f) box.Height = 150f;
                break;

            case "input":
                {
                    string t = elem.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
                    if (t == "hidden")
                    {
                        box.Width = 0f;
                        box.Height = 0f;
                        break;
                    }
                    // Sized like <img>, from the picture itself.
                    if (t == "image") break;
                    if (box.Height <= 0f) box.Height = 22f;
                    if (box.Width <= 0f)
                    {
                        box.Width = t switch
                        {
                            "checkbox" or "radio" => 13f,
                            "submit" or "reset" or "button" => 80f,
                            _ => 150f
                        };

                        if (!elem.HasAttr("width") &&
                            InlineLayout.ControlNaturalSize(elem, elem.Style,
                                out float nw, out float nh))
                        {
                            if (nw > 0f) box.Width = nw;
                            if (nh > 0f) box.Height = nh;
                        }
                    }
                    break;
                }

            case "select":
                if (box.Width <= 0f) box.Width = 150f;
                if (box.Height <= 0f) box.Height = 22f;
                if (!elem.HasAttr("width") &&
                    InlineLayout.ControlNaturalSize(elem, elem.Style, out float sw, out float sh))
                {
                    if (sw > 0f) box.Width = sw;
                    if (sh > 0f) box.Height = sh;
                }
                break;

            case "textarea":
                if (box.Width <= 0f) box.Width = Math.Min(elem.GetAttrInt("cols", 20) > 0
                    ? elem.GetAttrInt("cols", 20) * 8f : 160f, MaxAttrLength);
                if (box.Height <= 0f) box.Height = Math.Min(elem.GetAttrInt("rows", 4) * 16f, MaxAttrLength);
                if (!elem.HasAttr("width") &&
                    InlineLayout.ControlNaturalSize(elem, elem.Style, out float tw, out float th))
                {
                    if (tw > 0f) box.Width = tw;
                    if (th > 0f) box.Height = th;
                }
                break;

            case "button":
                if (box.Width <= 0f) box.Width = 80f;
                if (box.Height <= 0f) box.Height = 22f;
                if (!elem.HasAttr("width") &&
                    InlineLayout.ControlNaturalSize(elem, elem.Style, out float bw, out float bh))
                {
                    if (bw > 0f) box.Width = bw;
                    if (bh > 0f) box.Height = bh;
                }
                break;

            case "isindex":
                if (box.Width <= 0f) box.Width = 200f;
                if (box.Height <= 0f) box.Height = 22f;
                break;

            case "hr":
                float size = ParseLengthOrPercent(elem.GetAttrOrDefault("size", "")).Pixels;
                box.Height = Math.Max(1f, Math.Min(size > 0f ? size : 2f, MaxAttrLength));
                break;
        }
    }

    private static void ResolveImageNaturalSize(LayoutBox box, DomElement elem)
    {
        if (!elem.HasAttr("src") && !elem.HasAttr("lowsrc"))
        {
            string? alt = elem.GetAttr("alt");
            if (!string.IsNullOrEmpty(alt))
                box.Width = Math.Max(box.Width, Math.Min(MaxAttrLength,
                    alt.Length * 7.5f + 28f));
        }

        if (box.Width > 0f && box.Height > 0f) return;

        string? naturalSrc = elem.GetAttr("src") ?? elem.GetAttr("lowsrc");
        if (!string.IsNullOrEmpty(naturalSrc))
        {
            string abs;
            try
            {
                abs = Retro96.Engine.Render.ImageCache.ResolveUrl(
                    naturalSrc, elem.OwnerDocument()?.BaseUrl?.ToAbsolute());
            }
            catch { abs = naturalSrc; }

            if (Retro96.Engine.Render.NaturalImageSizes.TryGetSize(abs, out int nw, out int nh))
            {
                if (box.Width > 0f && box.Height <= 0f && nw > 0)
                    box.Height = box.Width * nh / nw;
                else if (box.Height > 0f && box.Width <= 0f && nh > 0)
                    box.Width = box.Height * nw / nh;
                else
                {
                    if (box.Width <= 0f) box.Width = nw;
                    if (box.Height <= 0f) box.Height = nh;
                }
            }
        }
        if (box.Width <= 0f) box.Width = 32f;
        if (box.Height <= 0f) box.Height = 32f;
    }

    private static (float Pixels, float? Percent) ParseLengthOrPercent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (0f, null);

        string t = value.Trim();
        if (t.EndsWith('%'))
        {
            if (float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
                return (0f, pct);
            return (0f, null);
        }
        return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
            ? (Math.Clamp(px, 0f, MaxAttrLength), null)
            : (0f, null);
    }

    private static ComputedStyle? FallbackStyleFor(DomElement elem)
    {
        var s = new ComputedStyle();

        switch (elem.TagName)
        {
            case "h1":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 32f; s.MarginTop = 14; s.MarginBottom = 14; break;
            case "h2":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 24f; s.MarginTop = 14; s.MarginBottom = 14; break;
            case "h3":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 19f; s.MarginTop = 12; s.MarginBottom = 12; break;
            case "h4":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 16f; s.MarginTop = 12; s.MarginBottom = 12; break;
            case "h5":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 13f; s.MarginTop = 10; s.MarginBottom = 10; break;
            case "h6":
                s.Display = DisplayValue.Block; s.FontWeight = FontWeightValue.Bold;
                s.FontSize = 11f; s.MarginTop = 10; s.MarginBottom = 10; break;

            case "p":
                s.Display = DisplayValue.Block;
                s.MarginTop = 8; s.MarginBottom = 8; break;
            case "div": s.Display = DisplayValue.Block; break;

            case "article":
            case "section":
            case "aside":
            case "header":
            case "footer":
            case "main":
            case "nav":
            case "figure":
                s.Display = DisplayValue.Block; break;

            case "center":
                s.Display = DisplayValue.Block;
                s.TextAlign = TextAlign.Center; break;

            case "blockquote":
                s.Display = DisplayValue.Block;
                s.MarginLeft = 40; s.MarginRight = 40;
                s.MarginTop = 8; s.MarginBottom = 8; break;

            case "ul":
            case "ol":
            case "menu":
            case "dir":
                s.Display = DisplayValue.Block;
                s.MarginLeft = 40; s.MarginTop = 8; s.MarginBottom = 8; break;
            case "li":
                s.Display = DisplayValue.ListItem; break;
            case "dl":
                s.Display = DisplayValue.Block;
                s.MarginTop = 8; s.MarginBottom = 8; break;
            case "dt":
                s.Display = DisplayValue.Block; break;
            case "dd":
                s.Display = DisplayValue.Block;
                s.MarginLeft = 40; break;

            case "pre":
            case "listing":
            case "xmp":
            case "plaintext":
                s.Display = DisplayValue.Block;
                s.FontFamily = ["Courier New", "monospace"];
                s.FontSize = 13f;
                s.WhiteSpace = WhiteSpaceValue.Pre;
                s.MarginTop = 8; s.MarginBottom = 8; break;

            case "table":
                s.Display = DisplayValue.Table; break;
            case "tbody":
            case "thead":
            case "tfoot":
                s.Display = DisplayValue.TableRowGroup; break;
            case "tr":
                s.Display = DisplayValue.TableRow; break;
            case "td":
                s.Display = DisplayValue.TableCell;
                s.PaddingTop = 2; s.PaddingRight = 5;
                s.PaddingBottom = 2; s.PaddingLeft = 5; break;
            case "th":
                s.Display = DisplayValue.TableCell;
                s.FontWeight = FontWeightValue.Bold;
                s.TextAlign = TextAlign.Center;
                s.PaddingTop = 2; s.PaddingRight = 5;
                s.PaddingBottom = 2; s.PaddingLeft = 5; break;
            case "caption":
                s.Display = DisplayValue.TableCaption; break;
            case "col":
            case "colgroup":
                s.Display = DisplayValue.None; break;

            case "form":
                s.Display = DisplayValue.Block;
                s.MarginBottom = 8; break;
            case "fieldset":
                s.Display = DisplayValue.Block;
                s.BorderTopWidth = 1; s.BorderRightWidth = 1;
                s.BorderBottomWidth = 1; s.BorderLeftWidth = 1;
                s.PaddingTop = 6; s.PaddingRight = 6;
                s.PaddingBottom = 6; s.PaddingLeft = 6; break;
            case "legend":
                s.Display = DisplayValue.InlineBlock; break;
            case "label":
                s.Display = DisplayValue.Inline; break;

            case "img":
            case "object":
            case "embed":
            case "applet":
                s.Display = DisplayValue.Inline; break;

            case "input":
            case "select":
            case "textarea":
                s.Display = DisplayValue.InlineBlock;
                s.BorderTopStyle = s.BorderRightStyle
                                     = s.BorderBottomStyle
                                     = s.BorderLeftStyle = BorderStyleValue.Inset;
                s.BorderTopWidth = s.BorderRightWidth
                                     = s.BorderBottomWidth
                                     = s.BorderLeftWidth = 2; break;
            case "button":
                s.Display = DisplayValue.InlineBlock;
                s.BorderTopStyle = s.BorderRightStyle
                                     = s.BorderBottomStyle
                                     = s.BorderLeftStyle = BorderStyleValue.Outset;
                s.BorderTopWidth = s.BorderRightWidth
                                     = s.BorderBottomWidth
                                     = s.BorderLeftWidth = 2; break;

            case "hr":
                s.Display = DisplayValue.Block;
                s.MarginTop = 4; s.MarginBottom = 4; break;

            case "a":
            case "span":
            case "abbr":
            case "acronym":
            case "cite":
            case "q":
            case "dfn":
            case "big":
            case "small":
            case "sup":
            case "sub":
            case "code":
            case "tt":
            case "kbd":
            case "samp":
            case "var":
            case "b":
            case "strong":
            case "i":
            case "em":
            case "u":
            case "ins":
            case "s":
            case "strike":
            case "del":
            case "font":
            case "blink":
            case "wbr":
            case "br":
                s.Display = DisplayValue.Inline; break;

            case "nobr":
                s.Display = DisplayValue.Inline;
                s.WhiteSpace = WhiteSpaceValue.Nowrap; break;

            case "marquee":
                s.Display = DisplayValue.Block;
                s.WhiteSpace = WhiteSpaceValue.Nowrap;
                s.Overflow = OverflowValue.Hidden;
                break;

            case "multicol": s.Display = DisplayValue.Block; break;
            case "layer": case "ilayer": s.Display = DisplayValue.Block; break;

            case "address":
                s.Display = DisplayValue.Block;
                s.FontStyle = FontStyleValue.Italic;
                s.MarginTop = 4; s.MarginBottom = 4; break;

            case "map":
            case "area":
            case "bgsound":
                return null;

            default:
                s.Display = DisplayValue.Inline; break;
        }

        return s;
    }

    private static void LayoutBlock(
        LayoutBox box, float containingWidth, float containingHeight,
        FloatContext? inheritedFloats = null)
    {
        ResolveBoxPercentages(box, containingWidth);
        if (box.BoxType == BoxType.Table ||
            box.Element?.Style?.Display == DisplayValue.InlineTable)
        {
            ResolvePercentWidth(box, containingWidth);
            TableLayout.Layout(box, containingWidth, inheritedFloats?.Clone());
            return;
        }

        if (box.Element?.TagName == "multicol")
        {
            LayoutMulticolumn(box, containingWidth, containingHeight);
            return;
        }

        ResolveAutoWidth(box, containingWidth);

        var childFloats = box.Element?.Style?.Overflow is
            OverflowValue.Hidden or OverflowValue.Auto or OverflowValue.Scroll
                ? new FloatContext()
                : inheritedFloats;
        float authoredHeight = box.Height;
        LayoutBlockChildren(box, containingWidth, containingHeight, childFloats);

        ClampHeightToBounds(box, containingHeight);

        if (NeedsVerticalScrollbarRoom(box))
        {
            // Whether the bar exists is only known after a first pass, so the
            // children are laid out again in the narrower space beside it.
            float width = box.Width;
            box.Width = Math.Max(0f, width - LayoutBox.ScrollbarSize);
            box.Height = authoredHeight;
            ForgetDerivedSizes(box);
            LayoutBlockChildren(box, containingWidth, containingHeight, new FloatContext());
            box.Width = width;
            ClampHeightToBounds(box, containingHeight);
        }
    }

    // Layout only fills in sizes that are still zero, so without this the
    // second pass keeps the first pass's widths, under the scrollbar.
    private static void ForgetDerivedSizes(LayoutBox box)
    {
        foreach (var child in box.Children)
        {
            if (child.IsReusedSubtree) continue;
            if (child.WidthFromContainer) child.Width = 0f;
            if (child.HeightFromContent) child.Height = 0f;
            ForgetDerivedSizes(child);
        }
    }

    private static bool NeedsVerticalScrollbarRoom(LayoutBox box) =>
        box.Element is { TagName: not ("html" or "body"), Style: { } style } element &&
        ReferenceEquals(element.LayoutBox, box) &&
        (style.Overflow == OverflowValue.Scroll ||
         style.Overflow == OverflowValue.Auto &&
         box.GetOverflowScrollMetrics().HasVerticalScrollbar);

    internal static float LayoutInlineRun(
        IReadOnlyList<LayoutBox> inlineBoxes, float containerWidth,
        float contentX, float startY, ComputedStyle containerStyle,
        FloatContext? floats, float containingHeight)
    {
        var inlineBlocks = new List<(LayoutBox Box, float X, float Y)>();
        foreach (var container in inlineBoxes.Where(child =>
                     child.BoxType == BoxType.InlineBlock && child.Element != null))
        {
            var element = container.Element;
            if (element == null) continue;

            var style = element.Style;
            if (style?.Display == DisplayValue.TableCell &&
                container.Width <= 0f)
            {
                float chrome = container.PaddingLeft + container.PaddingRight
                    + container.BorderLeft + container.BorderRight;
                float available = Math.Max(0f,
                    containerWidth - container.MarginLeft - container.MarginRight);
                container.Width = Math.Max(0f, Math.Min(available,
                    TableLayout.MeasureInlineCellPreferredWidth(container)) - chrome);
            }
            else if (container.Width <= 0f &&
                     style?.Width == null && style?.WidthPercent == null &&
                     !element.HasAttr("width"))
            {
                float chrome = container.PaddingLeft + container.PaddingRight
                    + container.BorderLeft + container.BorderRight;
                float available = Math.Max(0f,
                    containerWidth - container.MarginLeft - container.MarginRight - chrome);
                container.Width = TableLayout.MeasureShrinkToFitContentWidth(
                    container, available);
            }

            container.X = contentX + container.MarginLeft;
            container.Y = startY;
            LayoutBlock(container,
                container.Width > 0f ? container.Width : containerWidth,
                containingHeight, floats?.Clone());
            inlineBlocks.Add((container, container.X, container.Y));
        }

        float height = InlineLayout.Layout(
            inlineBoxes, containerWidth, contentX, startY, containerStyle, floats);
        foreach (var (container, oldX, oldY) in inlineBlocks)
        {
            float dx = container.X - oldX;
            float dy = container.Y - oldY;
            if (Math.Abs(dx) < 0.01f && Math.Abs(dy) < 0.01f) continue;
            foreach (var child in container.Children)
                OffsetBoxTree(child, dx, dy);
        }
        return height;
    }

    private static void ResolvePercentWidth(LayoutBox box, float containingWidth)
    {
        string? wAttr = box.Element?.GetAttr("width");
        if (string.IsNullOrEmpty(wAttr) || !wAttr.TrimEnd().EndsWith('%'))
            return;

        var parsed = ParseLengthOrPercent(wAttr);
        if (!parsed.Percent.HasValue)
            return;

        float resolved = containingWidth * parsed.Percent.Value / 100f
                       - box.MarginLeft - box.MarginRight
                       - box.BorderLeft - box.BorderRight
                       - box.PaddingLeft - box.PaddingRight;
        if (resolved > 0f) box.Width = Math.Min(resolved, MaxAttrLength);
    }

    private static void ResolvePercentHeight(LayoutBox box, float containingHeight)
    {
        if (containingHeight <= 0f || box.Height > 0f)
            return;

        string? hAttr = box.Element?.GetAttr("height");
        if (string.IsNullOrEmpty(hAttr) || !hAttr.TrimEnd().EndsWith('%'))
            return;

        var parsed = ParseLengthOrPercent(hAttr);
        if (!parsed.Percent.HasValue)
            return;

        float resolved = containingHeight * parsed.Percent.Value / 100f
                       - box.MarginTop - box.MarginBottom
                       - box.BorderTop - box.BorderBottom
                       - box.PaddingTop - box.PaddingBottom;
        if (resolved > 0f) box.Height = Math.Min(resolved, MaxAttrLength);
    }

    private static void ResolveAutoWidth(LayoutBox box, float containingWidth)
    {
        bool hasCssPercentageWidth = box.StyleWidthPercent.HasValue;

        if (box.StyleWidthPercent is { } pct)
        {
            float resolved = ResolveCssContentWidth(box, containingWidth * pct / 100f);
            box.Width = Math.Min(Math.Max(0f, resolved), MaxAttrLength);
            box.StyleWidthPercent = null;
        }

        ResolvePercentWidth(box, containingWidth);

        if (box.Width <= 0f && !hasCssPercentageWidth)
        {
            box.WidthFromContainer = true;
            box.Width = Math.Max(0f,
                containingWidth
                - box.MarginLeft - box.MarginRight
                - box.BorderLeft - box.BorderRight
                - box.PaddingLeft - box.PaddingRight);
        }

        ClampWidthToBounds(box, containingWidth);
    }

    private static float AuthoredContentExtent(DomElement elem, float authored,
        float paddingExtent, float borderExtent)
    {
        if (!UsesBorderBoxSizing(elem))
            return authored;
        float pad = elem.TagName == "img" ? 0f : paddingExtent;
        return Math.Max(0f, authored - pad - borderExtent);
    }

    private static bool UsesBorderBoxSizing(DomElement? element) =>
        element != null &&
        (BrowserRuntime.UsesIe5BoxModelFor(element.OwnerDocument()) ||
         element.TagName is "input" or "select" or "textarea" or "button");

    internal static float ResolveCssContentWidth(LayoutBox box, float authoredWidth)
    {
        if (!UsesBorderBoxSizing(box.Element))
            return authoredWidth;
        return Math.Max(0f, authoredWidth - box.PaddingLeft - box.PaddingRight
            - box.BorderLeft - box.BorderRight);
    }

    private static void ClampWidthToBounds(LayoutBox box, float containingWidth)
    {
        var style = box.Element?.Style;
        if (style == null) return;
        if (!style.MinWidth.HasValue && !style.MaxWidth.HasValue &&
            !style.MinWidthPercent.HasValue && !style.MaxWidthPercent.HasValue)
            return;

        float basis = Math.Max(0f, containingWidth);
        float min = style.MinWidth ??
            (style.MinWidthPercent is { } mp ? basis * mp / 100f : 0f);
        float max = style.MaxWidth ??
            (style.MaxWidthPercent is { } xp ? basis * xp / 100f : float.MaxValue);
        if (max < min) max = min;

        if (UsesBorderBoxSizing(box.Element))
        {
            float chrome = box.BorderLeft + box.BorderRight
                         + box.PaddingLeft + box.PaddingRight;
            float outer = box.Width + chrome;
            if (outer < min) outer = min;
            if (outer > max) outer = max;
            box.Width = Math.Max(0f, outer - chrome);
        }
        else
        {
            if (box.Width < min) box.Width = min;
            if (box.Width > max) box.Width = max;
        }
    }

    private static void ClampHeightToBounds(LayoutBox box, float containingHeight)
    {
        var style = box.Element?.Style;
        if (style == null) return;
        if (!style.MinHeight.HasValue && !style.MaxHeight.HasValue &&
            !style.MinHeightPercent.HasValue && !style.MaxHeightPercent.HasValue)
            return;

        float basis = Math.Max(0f, containingHeight);
        float min = style.MinHeight ??
            (style.MinHeightPercent is { } mp ? basis * mp / 100f : 0f);
        float max = style.MaxHeight ??
            (style.MaxHeightPercent is { } xp ? basis * xp / 100f : float.MaxValue);
        if (max < min) max = min;

        if (BrowserRuntime.UsesIe5BoxModelFor(box.Element?.OwnerDocument()))
        {
            float chrome = box.BorderTop + box.BorderBottom
                         + box.PaddingTop + box.PaddingBottom;
            float outer = box.Height + chrome;
            if (outer < min) outer = min;
            if (outer > max) outer = max;
            box.Height = Math.Max(0f, outer - chrome);
        }
        else
        {
            if (box.Height < min) box.Height = min;
            if (box.Height > max) box.Height = max;
        }
    }

    private static void LayoutBlockChildren(
        LayoutBox box, float containingWidth, float containingHeight,
        FloatContext? inheritedFloats = null)
    {
        float contentX = box.X + box.BorderLeft + box.PaddingLeft;
        if (box.ListMarkerInside) contentX += 20f;
        float contentY = box.Y + box.BorderTop + box.PaddingTop;

        float currentY = contentY;
        bool hasExplicitHeight = box.Height > 0f;

        var containerStyle = box.Element?.Style
                          ?? box.Parent?.Element?.Style
                          ?? DefaultStyle;

        bool centerBlockChildren =
            box.Element?.TagName == "center" ||
            containerStyle.TextAlign == TextAlign.Center;

        float prevMarginBottom = 0f;

        var floatCtx = inheritedFloats ?? new FloatContext();
        int firstLocalFloat = floatCtx.FloatCount;
        var pendingInline = new List<LayoutBox>();

        void FlushInlineRun()
        {
            if (pendingInline.Count == 0) return;

            if (!IsAllWhitespaceRun(pendingInline))
            {
                float start = currentY + prevMarginBottom;
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"FlushInlineRun: box(tag={box.Element?.TagName},anon={box.BoxType == BoxType.Anonymous}) " +
                        $"currentY={currentY:F1} prevMarginBottom={prevMarginBottom:F1} => start={start:F1} " +
                        $"contentX={contentX:F1} box.Width={box.Width:F1}");
                float inlineHeight = LayoutInlineRun(
                    pendingInline, box.Width, contentX, start,
                    containerStyle, floatCtx, containingHeight);
                currentY = start + inlineHeight;
                prevMarginBottom = 0f;
            }

            pendingInline.Clear();
        }

        foreach (var child in box.Children)
        {
            ResolveBoxPercentages(child, box.Width);
            if (child.IsAbsolutelyPositioned)
                continue;

            if (child.IsFloated)
            {
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"LayoutBlockChildren: placing FLOAT tag={child.Element?.TagName} " +
                        $"at flow currentY={currentY:F1} prevMarginBottom={prevMarginBottom:F1} " +
                        $"=> placeY={currentY + prevMarginBottom:F1}, box.Width(container)={box.Width:F1}");
                PlaceFloat(child, contentX, currentY + prevMarginBottom,
                           box.Width, containingHeight, floatCtx);
                floatCtx.AddFloat(child);
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"  float placed at final X={child.X:F1} Y={child.Y:F1} " +
                        $"W={child.Width:F1} H={child.Height:F1}");

                if (child.Y > currentY)
                    currentY = child.Y;

                continue;
            }

            if (box.Element?.TagName == "fieldset" && child.Element?.TagName == "legend")
            {
                FlushInlineRun();
                pendingInline.Add(child);
                FlushInlineRun();
                // It moves up onto the border later, so only its lower half takes up room.
                currentY = Math.Max(contentY,
                    box.BorderRect.Top + box.BorderTop / 2f + child.BorderRect.Height / 2f);
                continue;
            }

            if (!IsBlockLevel(child))
            {
                pendingInline.Add(child);
                continue;
            }

            FlushInlineRun();

            ResolvePercentHeight(child, containingHeight);

            var clear = child.Element?.Style?.Clear ?? ClearValue.None;
            if (clear != ClearValue.None && floatCtx.HasFloats)
            {
                currentY = Math.Max(currentY, floatCtx.GetClearY(currentY, clear));
                floatCtx.ResetBandsBelow(currentY);
            }

            float collapsedMargin = CollapseMargins(prevMarginBottom, child.MarginTop);

            // body's top margin collapses with that of its first block (CSS 2.1 8.3.1);
            // body already sits at its own margin, so only the excess is added.
            if (box.Element?.TagName == "body" && currentY == contentY &&
                box.PaddingTop == 0f && box.BorderTop == 0f)
                collapsedMargin = CollapseMargins(box.MarginTop, collapsedMargin) - box.MarginTop;

            float placedX = contentX + child.MarginLeft;
            float placedY = currentY + collapsedMargin;
            // A reused box still has last pass's descendants, so they move with it.
            if (child.MovesAsSubtree || child.IsReusedSubtree)
            {
                OffsetBoxTree(child, placedX - child.X, placedY - child.Y);
            }
            else
            {
                child.X = placedX;
                child.Y = placedY;
            }

            if (child.BoxType == BoxType.Anonymous)
            {
                child.Width = Math.Max(0f,
                    box.Width - child.MarginLeft - child.MarginRight
                             - child.BorderLeft - child.BorderRight
                             - child.PaddingLeft - child.PaddingRight);
                if (LayoutTrace.Enabled)
                    LayoutTrace.Log($"LayoutBlockChildren: recursing into ANON block " +
                        $"X={child.X:F1} Y={child.Y:F1} Width={child.Width:F1} " +
                        $"hasFloatsInCtx={floatCtx.HasFloats}");
                LayoutBlockChildren(child, child.Width, containingHeight, floatCtx);
            }
            else if (child.BoxType is BoxType.Block
                             or BoxType.ListItem
                             or BoxType.TableRow
                             or BoxType.TableCell
                             or BoxType.TableCaption)
            {
                if (child.IsReusedSubtree)
                {
                    // Adopted from the previous pass with matching inputs:
                    // internal geometry is already final; only its position
                    // changes (translated after placement, never re-laid).
                }
                else
                {
                    LayoutBlock(child, box.Width, containingHeight, floatCtx);
                }
            }
            else if (child.BoxType == BoxType.Table)
            {
                if (child.IsReusedSubtree)
                {
                    // Adopted table: columns and row geometry are unchanged.
                }
                else
                {
                    ResolvePercentWidth(child, box.Width);
                    TableLayout.Layout(child, box.Width, floatCtx);
                }
            }
            else if (child.BoxType == BoxType.Replaced)
            {
                ResolveAutoWidth(child, box.Width);
            }

            bool collapsesThrough = child.Children.Count == 0
                                 && child.Height <= 0f
                                 && child.PaddingTop == 0f
                                 && child.PaddingBottom == 0f;
            if (collapsesThrough)
            {
                prevMarginBottom = CollapseMargins(
                    CollapseMargins(prevMarginBottom, child.MarginTop),
                    child.MarginBottom);
                continue;
            }

            bool hasAutoMargins = (child.MarginLeftAuto || child.MarginRightAuto)
                                  && child.Width > 0f;
            if (hasAutoMargins)
            {
                float borderBoxW = child.BorderLeft + child.PaddingLeft
                                 + child.Width
                                 + child.PaddingRight + child.BorderRight;
                float leftover = box.Width
                               - child.MarginLeft - borderBoxW - child.MarginRight;
                if (leftover > 0f)
                {
                    float newLeft = child.MarginLeft, newRight = child.MarginRight;
                    if (child.MarginLeftAuto && child.MarginRightAuto)
                    {
                        newLeft = leftover / 2f;
                        newRight = leftover / 2f;
                    }
                    else if (child.MarginLeftAuto)
                        newLeft = leftover;
                    else
                        newRight = leftover;

                    float newX = contentX + newLeft;
                    child.MarginLeft = newLeft;
                    child.MarginRight = newRight;
                    float deltaX = newX - child.X;
                    if (Math.Abs(deltaX) > 0.5f)
                        OffsetBoxTree(child, deltaX, 0f);
                }
            }

            string? selfAlign = child.Element?.GetAttr("align")?.Trim().ToLowerInvariant();
            bool centerThisChild = !hasAutoMargins
                                && (centerBlockChildren
                                || selfAlign == "center"
                                || (selfAlign == null && child.Element?.TagName == "hr"));

            float childOuterW = child.MarginLeft
                              + child.BorderLeft + child.PaddingLeft
                              + child.Width
                              + child.PaddingRight + child.BorderRight
                              + child.MarginRight;

            if (centerThisChild && child.Width > 0f)
            {
                if (childOuterW < box.Width - 1f)
                {
                    float newX = contentX + (box.Width - childOuterW) / 2f + child.MarginLeft;
                    float deltaX = newX - child.X;
                    if (Math.Abs(deltaX) > 0.5f)
                        OffsetBoxTree(child, deltaX, 0f);
                }
            }
            else if (selfAlign == "right" && child.Width > 0f)
            {
                float newX = contentX + box.Width - childOuterW + child.MarginLeft;
                float deltaX = newX - child.X;
                if (Math.Abs(deltaX) > 0.5f)
                    OffsetBoxTree(child, deltaX, 0f);
            }

            if (child.Element?.TagName == "fieldset" &&
                FindFieldsetLegend(child) is { } fieldsetLegend)
            {
                // The legend straddles the top border, so keep its upper half clear of earlier content.
                float overhang = child.BorderRect.Top - fieldsetLegend.BorderRect.Top;
                if (overhang > 0.01f)
                    OffsetBoxTree(child, 0f, overhang);
            }

            prevMarginBottom = child.MarginBottom;

            currentY = child.Y
                     + child.BorderTop + child.PaddingTop
                     + child.Height
                     + child.PaddingBottom + child.BorderBottom;
        }

        FlushInlineRun();

        if (box.Element?.TagName == "fieldset" &&
            FindFieldsetLegend(box) is { } legend)
        {
            float legendTop = box.BorderRect.Top + box.BorderTop / 2f
                - legend.BorderRect.Height / 2f;
            OffsetBoxTree(legend, 0f, legendTop - legend.Y);
        }

        if (!hasExplicitHeight)
        {
            box.HeightFromContent = true;
            box.Height = Math.Max(0f, currentY - contentY);
            if (box.Element?.Style?.Overflow is
                OverflowValue.Hidden or OverflowValue.Auto or OverflowValue.Scroll)
            {
                float floatBottom = floatCtx.FloatBottomsFrom(firstLocalFloat)
                    .DefaultIfEmpty(contentY)
                    .Max();
                box.Height = Math.Max(box.Height, floatBottom - contentY);
            }
            if (box.PaddingBottom == 0f && box.BorderBottom == 0f &&
                box.Element?.Style is
                    { Overflow: OverflowValue.Visible } style &&
                style.MinHeight.GetValueOrDefault() <= 0f &&
                style.MinHeightPercent.GetValueOrDefault() <= 0f)
            {
                box.MarginBottom = CollapseMargins(box.MarginBottom, prevMarginBottom);
            }
            else if (box.BoxType != BoxType.TableCell &&
                     box.Element?.TagName is not ("html" or "body" or "td" or "th"))
            {
                // The margin can't escape this box, so it takes up room inside.
                // Cells and body drop it, as quirks-mode browsers do.
                box.Height = Math.Max(box.Height, currentY + prevMarginBottom - contentY);
            }
        }

        LayoutPositionedChildren(box, contentX, currentY + prevMarginBottom);
    }

    /// <summary>Places absolute/fixed children and applies relative offsets.
    /// Every block formatter must call this after its in-flow pass.</summary>
    internal static void LayoutPositionedChildren(LayoutBox box, float contentX, float staticY)
    {
        foreach (var child in box.Children.Where(c => c.IsAbsolutelyPositioned))
        {
            ResolveBoxPercentages(child, box.Width);
            var st = child.Element?.Style;

            if (st?.Left == null && st?.LeftPercent == null &&
                st?.Right == null && st?.RightPercent == null)
                child.X = contentX;
            if (st?.Top == null && st?.TopPercent == null &&
                st?.Bottom == null && st?.BottomPercent == null)
                child.Y = staticY;

            var positionedContainingBlock = st?.Position == PositionValue.Fixed
                ? FindViewportContainingBlock(box)
                : FindPositionedInlineAncestor(box, child)
                    ?? FindPositionedContainingBlock(box);
            bool hasLeft = st?.Left.HasValue == true || st?.LeftPercent.HasValue == true;
            bool hasRight = st?.Right.HasValue == true || st?.RightPercent.HasValue == true;
            if (child.Width <= 0f && st?.Width == null && st?.WidthPercent == null &&
                child.Element?.HasAttr("width") != true && hasLeft != hasRight)
            {
                float chrome = child.PaddingLeft + child.PaddingRight
                    + child.BorderLeft + child.BorderRight;
                float available = Math.Max(0f,
                    positionedContainingBlock.Width - child.MarginLeft -
                    child.MarginRight - chrome);
                child.Width = TableLayout.MeasureShrinkToFitContentWidth(child, available);
            }
            if (st?.HeightPercent is { } heightPercent)
            {
                float basis = st.Position == PositionValue.Fixed &&
                    positionedContainingBlock.ViewportHeight > 0f
                        ? positionedContainingBlock.ViewportHeight
                        : positionedContainingBlock.Height + positionedContainingBlock.PaddingTop
                            + positionedContainingBlock.PaddingBottom;
                if (basis > 0f) child.Height = basis * heightPercent / 100f;
            }
            LayoutBlock(child, positionedContainingBlock.Width, positionedContainingBlock.Height);
            LayoutAbsolute(child, positionedContainingBlock);
        }

        foreach (var child in box.Children.Where(c =>
            c.Element is { } element &&
            element.Style?.Position == PositionValue.Relative &&
            ReferenceEquals(element.LayoutBox, c)))
            LayoutRelative(child);
    }

    private static LayoutBox? FindFieldsetLegend(LayoutBox fieldset)
    {
        foreach (var child in fieldset.Children)
        {
            if (child.Element?.TagName == "legend")
                return child;
            if (child.Element?.TagName == "fieldset")
                continue;

            var nestedLegend = FindFieldsetLegend(child);
            if (nestedLegend != null)
                return nestedLegend;
        }

        return null;
    }

    private static void LayoutMulticolumn(
        LayoutBox box, float containingWidth, float containingHeight)
    {
        var elem = box.Element;
        if (elem == null)
        {
            LayoutBlockChildren(box, containingWidth, containingHeight);
            return;
        }

        ResolveAutoWidth(box, containingWidth);
        float contentW = box.Width;

        int cols = Math.Clamp(elem.GetAttrInt("cols", 2), 1, 12);
        float gutter = Math.Max(0f,
            ParseLengthOrPercent(elem.GetAttrOrDefault("gutter", "10")).Pixels);

        if (cols <= 1 || contentW <= 1f)
        {
            LayoutBlockChildren(box, containingWidth, containingHeight);
            return;
        }

        bool hasExplicitHeight = box.Height > 0f;
        float colW = Math.Max(1f, (contentW - gutter * (cols - 1)) / cols);

        box.Width = colW;
        LayoutBlockChildren(box, colW, containingHeight);
        box.Width = contentW;

        float contentX = box.X + box.BorderLeft + box.PaddingLeft;
        float contentY = box.Y + box.BorderTop + box.PaddingTop;

        var kids = box.Children.Where(c => !c.IsAbsolutelyPositioned).ToList();
        if (kids.Count == 0)
        {
            if (!hasExplicitHeight) box.Height = 0f;
            return;
        }

        float totalH = 0f;
        foreach (var k in kids)
            totalH = Math.Max(totalH, OuterBottom(k) - contentY);
        float target = totalH / cols;

        int cur = 0;
        float colStart = contentY;
        float colMax = contentY;
        bool colHasContent = false;

        foreach (var k in kids)
        {
            float top = k.Y;
            float bottom = OuterBottom(k);

            if (colHasContent && cur < cols - 1 && (bottom - colStart) > target)
            {
                cur++;
                colStart = top;
                colHasContent = false;
            }

            float dx = cur * (colW + gutter);
            float dy = contentY - colStart;
            if (Math.Abs(dx) > 0.01f || Math.Abs(dy) > 0.01f)
                OffsetBoxTree(k, dx, dy);

            colMax = Math.Max(colMax, bottom + dy);
            colHasContent = true;
        }

        if (!hasExplicitHeight)
            box.Height = Math.Max(0f, colMax - contentY);
    }

    private static float OuterBottom(LayoutBox b) =>
        b.Y + b.BorderTop + b.PaddingTop
           + b.Height
           + b.PaddingBottom + b.BorderBottom + b.MarginBottom;

    private static void PlaceFloat(
        LayoutBox box, float contentX, float currentY,
        float containingWidth, float containingHeight, FloatContext floats)
    {
        float provX = contentX;
        float provY = currentY;
        box.X = provX;
        box.Y = provY;
        ResolveBoxPercentages(box, containingWidth);

        if (box.BoxType == BoxType.Table)
        {
            ResolvePercentWidth(box, containingWidth);
            TableLayout.Layout(box, containingWidth);
        }
        else
        {
            if (box.StyleWidthPercent is { } cssPercent)
            {
                box.Width = Math.Min(Math.Max(0f,
                    containingWidth * cssPercent / 100f), MaxAttrLength);
                box.StyleWidthPercent = null;
            }
            if (box.Width <= 0f)
            {
                float availableContentWidth = Math.Max(0f,
                    containingWidth
                    - box.MarginLeft - box.MarginRight
                    - box.BorderLeft - box.BorderRight
                    - box.PaddingLeft - box.PaddingRight);
                box.Width = TableLayout.MeasureShrinkToFitContentWidth(
                    box, availableContentWidth);
            }

            float floatContainerW = box.Width
                                  + box.MarginLeft + box.MarginRight
                                  + box.BorderLeft + box.BorderRight
                                  + box.PaddingLeft + box.PaddingRight;
            // floatContainerW is the float's own size, so keep LayoutBlock from
            // re-resolving percent margins and padding against it.
            var margins = (box.MarginTopPercent, box.MarginRightPercent,
                           box.MarginBottomPercent, box.MarginLeftPercent);
            var paddings = (box.PaddingTopPercent, box.PaddingRightPercent,
                            box.PaddingBottomPercent, box.PaddingLeftPercent);
            (box.MarginTopPercent, box.MarginRightPercent,
             box.MarginBottomPercent, box.MarginLeftPercent) = (null, null, null, null);
            (box.PaddingTopPercent, box.PaddingRightPercent,
             box.PaddingBottomPercent, box.PaddingLeftPercent) = (null, null, null, null);
            LayoutBlock(box, floatContainerW, containingHeight);
            (box.MarginTopPercent, box.MarginRightPercent,
             box.MarginBottomPercent, box.MarginLeftPercent) = margins;
            (box.PaddingTopPercent, box.PaddingRightPercent,
             box.PaddingBottomPercent, box.PaddingLeftPercent) = paddings;
        }

        float boxW = box.BorderLeft + box.BorderRight
                   + box.PaddingLeft + box.PaddingRight
                   + box.Width;

        float top = currentY + box.MarginTop;
        float outerW = boxW + box.MarginLeft + box.MarginRight;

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
                    rightEdge = contentX + containingWidth;
                rightEdge = Math.Min(rightEdge, contentX + containingWidth);

                if (rightEdge - leftEdge >= outerW)
                {
                    y = cand;
                    placed = true;
                    break;
                }
            }
            if (!placed && candidates.Count > 0)
                y = candidates[^1];
        }

        float newX;
        if (box.FloatSide == FloatValue.Right)
        {
            float boundary = contentX + containingWidth;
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
        if (LayoutTrace.Enabled)
            LayoutTrace.Log($"  PlaceFloat internal: contentX={contentX:F1} currentY={currentY:F1} " +
                $"provX={provX:F1} provY={provY:F1} boxW(afterLayout)={box.Width:F1} " +
                $"outerW={outerW:F1} finalY={y:F1} finalX={newX:F1} dx={dx:F1} dy={dy:F1}");
        if (Math.Abs(dx) > 0.01f || Math.Abs(dy) > 0.01f)
            foreach (var child in box.Children)
                OffsetBoxTree(child, dx, dy);
    }

    private static LayoutBox FindPositionedContainingBlock(LayoutBox from)
    {
        var current = from;
        LayoutBox root = from;
        while (current != null)
        {
            root = current;
            var pos = current.Element?.Style?.Position;
            if (pos == PositionValue.Relative
             || pos == PositionValue.Absolute
             || pos == PositionValue.Fixed)
                return current;
            current = current.Parent;
        }
        return root;
    }

    // Inline elements are flattened into text fragments and have no box of
    // their own, so a positioned <span> is rebuilt from what it covers.
    private static LayoutBox? FindPositionedInlineAncestor(LayoutBox container, LayoutBox child)
    {
        var owner = container;
        while (owner.Element == null && owner.Parent != null)
            owner = owner.Parent;

        for (var ancestor = child.Element?.Parent as DomElement;
             ancestor != null && ancestor != owner.Element;
             ancestor = ancestor.Parent as DomElement)
        {
            if (ancestor.Style?.Position is not (PositionValue.Relative or PositionValue.Absolute))
                continue;

            RectangleF? covered = null;
            foreach (var box in container.Descendants())
            {
                if (!IsInFlowContentOf(box, ancestor, container))
                    continue;
                var next = box.BorderRect;
                covered = covered is { } soFar
                    ? RectangleF.FromLTRB(
                        Math.Min(soFar.Left, next.Left), Math.Min(soFar.Top, next.Top),
                        Math.Max(soFar.Right, next.Right), Math.Max(soFar.Bottom, next.Bottom))
                    : next;
            }

            if (covered is { } rect)
                return new LayoutBox(ancestor, BoxType.Block)
                {
                    X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height
                };
        }

        return null;
    }

    private static bool IsInFlowContentOf(LayoutBox box, DomElement element, LayoutBox container)
    {
        for (var current = box; current != null && current != container; current = current.Parent)
            if (current.IsAbsolutelyPositioned)
                return false;

        for (DomNode? node = box.Element; node != null; node = node.Parent)
            if (node == element)
                return true;
        return false;
    }

    private static LayoutBox FindViewportContainingBlock(LayoutBox from)
    {
        var root = from;
        while (root.Parent != null)
            root = root.Parent;
        return root;
    }

    private static void LayoutAbsolute(LayoutBox box, LayoutBox containingBlock)
    {
        var style = box.Element?.Style;
        if (style == null) return;

        float cbPaddingX = containingBlock.X + containingBlock.BorderLeft - containingBlock.ScrollOffsetX;
        float cbPaddingY = containingBlock.Y + containingBlock.BorderTop - containingBlock.ScrollOffsetY;
        float cbWidth = style.Position == PositionValue.Fixed &&
            containingBlock.ViewportWidth > 0f
                ? containingBlock.ViewportWidth
                : containingBlock.Width + containingBlock.PaddingLeft + containingBlock.PaddingRight;
        float cbHeight = style.Position == PositionValue.Fixed &&
            containingBlock.ViewportHeight > 0f
                ? containingBlock.ViewportHeight
                : containingBlock.Height + containingBlock.PaddingTop + containingBlock.PaddingBottom;

        float? left = style.Left ?? (style.LeftPercent is { } lp ? lp / 100f * cbWidth : null);
        float? right = style.Right ?? (style.RightPercent is { } rp ? rp / 100f * cbWidth : null);
        float? top = style.Top ?? (style.TopPercent is { } tp ? tp / 100f * cbHeight : null);
        float? bottom = style.Bottom ?? (style.BottomPercent is { } bp ? bp / 100f * cbHeight : null);

        float targetX = box.X;
        float targetY = box.Y;

        if (left.HasValue)
            targetX = cbPaddingX + left.Value + box.MarginLeft;
        else if (right.HasValue)
            targetX = cbPaddingX + cbWidth
                    - right.Value
                    - box.MarginRight - box.BorderLeft - box.BorderRight
                    - box.PaddingLeft - box.PaddingRight - box.Width;

        if (top.HasValue)
            targetY = cbPaddingY + top.Value + box.MarginTop;
        else if (bottom.HasValue)
            targetY = cbPaddingY + cbHeight
                    - bottom.Value
                    - box.MarginBottom - box.BorderTop - box.BorderBottom
                    - box.PaddingTop - box.PaddingBottom - box.Height;

        float dx = targetX - box.X;
        float dy = targetY - box.Y;
        if (Math.Abs(dx) > 0.01f || Math.Abs(dy) > 0.01f)
            OffsetBoxTree(box, dx, dy);
    }

    private static void LayoutRelative(LayoutBox box)
    {
        var style = box.Element?.Style;
        if (style == null) return;

        float dx = 0f, dy = 0f;
        if (style.Left.HasValue) dx = style.Left.Value;
        else if (style.Right.HasValue) dx = -style.Right.Value;

        if (style.Top.HasValue) dy = style.Top.Value;
        else if (style.Bottom.HasValue) dy = -style.Bottom.Value;

        if (dx == 0f && dy == 0f) return;

        OffsetBoxTree(box, dx, dy);
    }

    private static LayoutBox LayoutFrameset(
        DomElement frameset, float x, float y, float width, float height)
    {
        var box = new LayoutBox(frameset, BoxType.Block)
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            ViewportWidth = width,
            ViewportHeight = height
        };
        PublishBox(frameset, box);

        var rows = ParseFramesetSizes(frameset.GetAttrOrDefault("rows", ""), height);
        var cols = ParseFramesetSizes(frameset.GetAttrOrDefault("cols", ""), width);

        if (rows.Count == 0) rows.Add(height);
        if (cols.Count == 0) cols.Add(width);

        NormalizeSizes(rows, height);
        NormalizeSizes(cols, width);

        int frameIndex = 0;
        float cy = y;

        for (int r = 0; r < rows.Count; r++)
        {
            float cx = x;
            for (int c = 0; c < cols.Count; c++)
            {
                DomElement? frameElem = null;
                while (frameIndex < frameset.Children.Count)
                {
                    if (frameset.Children[frameIndex] is DomElement fe &&
                        (fe.TagName == "frame" || fe.TagName == "frameset"))
                    {
                        frameElem = fe;
                        frameIndex++;
                        break;
                    }
                    frameIndex++;
                }

                if (frameElem != null)
                {
                    if (frameElem.TagName == "frameset")
                    {
                        var nested = LayoutFrameset(frameElem, cx, cy, cols[c], rows[r]);
                        nested.Parent = box;
                        box.Children.Add(nested);
                    }
                    else
                    {
                        var frameBox = new LayoutBox(frameElem, BoxType.Frame)
                        {
                            X = cx,
                            Y = cy,
                            Width = cols[c],
                            Height = rows[r],
                            Parent = box
                        };
                        PublishBox(frameElem, frameBox);
                        box.Children.Add(frameBox);
                    }
                }

                cx += cols[c];
            }
            cy += rows[r];
        }

        return box;
    }

    private static void NormalizeSizes(List<float> sizes, float total)
    {
        if (total <= 0f) return;
        float sum = 0f;
        foreach (var s in sizes) sum += s;
        if (sum <= 0f)
        {
            for (int i = 0; i < sizes.Count; i++)
                sizes[i] = total / sizes.Count;
        }
        // Framesets always fill their area: shrink oversized tracks and
        // stretch undersized ones (e.g. cols="25%,25%").
        else if (MathF.Abs(sum - total) > 0.5f)
        {
            float scale = total / sum;
            for (int i = 0; i < sizes.Count; i++)
                sizes[i] *= scale;
        }
    }

    private static List<float> ParseFramesetSizes(string attr, float total)
    {
        if (string.IsNullOrWhiteSpace(attr))
            return new List<float>();

        string[] parts = attr.Split(',');
        var sizes = new List<float>(parts.Length);
        var wildcards = new List<(int Index, float Weight)>();
        float used = 0f;

        for (int i = 0; i < parts.Length; i++)
        {
            string t = parts[i].Trim();

            if (t == "*")
            {
                sizes.Add(0f);
                wildcards.Add((i, 1f));
            }
            else if (t.EndsWith('*'))
            {
                if (float.TryParse(t[..^1], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out float weight) && weight > 0f)
                {
                    sizes.Add(0f);
                    wildcards.Add((i, weight));
                }
                else
                {
                    sizes.Add(0f);
                    wildcards.Add((i, 1f));
                }
            }
            else if (t.EndsWith('%') &&
                     float.TryParse(t[..^1], NumberStyles.Float,
                         CultureInfo.InvariantCulture, out float pct))
            {
                float px = total * pct / 100f;
                sizes.Add(px);
                used += px;
            }
            else if (float.TryParse(t, NumberStyles.Float,
                         CultureInfo.InvariantCulture, out float px))
            {
                px = Math.Clamp(px, 0f, Math.Max(0f, total));
                sizes.Add(px);
                used += px;
            }
            else
            {
                sizes.Add(0f);
                wildcards.Add((i, 1f));
            }
        }

        if (wildcards.Count > 0)
        {
            float totalWeight = 0f;
            foreach (var (_, w) in wildcards) totalWeight += w;

            float remaining = Math.Max(0f, total - used);
            foreach (var (idx, w) in wildcards)
                sizes[idx] = remaining * (w / totalWeight);
        }

        return sizes;
    }

    private static bool IsNonVisualTag(string tag) => tag switch
    {
        "script" or "noscript" or "style" or "link" or "meta"
             or "head" or "title" or "base" or "param"
             or "noframes" or "basefont"
             or "map" or "area"
             or "col" or "colgroup"
             or "frame" or "option" or "optgroup" => true,
        _ => false
    };

    internal static void OffsetBoxTree(LayoutBox box, float dx, float dy)
    {
        if (dx == 0f && dy == 0f) return;

        var stack = new Stack<LayoutBox>();
        stack.Push(box);
        while (stack.Count > 0)
        {
            var b = stack.Pop();
            b.X += dx;
            b.Y += dy;
            var kids = b.Children;
            for (int i = 0; i < kids.Count; i++)
                stack.Push(kids[i]);
        }
    }

    private static LayoutBox MakeRootBox(DomElement? elem, float w, float h)
        => new LayoutBox(elem, BoxType.Block)
        {
            X = 0, Y = 0, Width = w, Height = h,
            ViewportWidth = w, ViewportHeight = h
        };

    private static void ExpandRoot(LayoutBox root, float viewportWidth, float viewportHeight)
    {
        float maxRight = viewportWidth;
        float maxBottom = viewportHeight;

        var verticalBars = new Dictionary<LayoutBox, bool>();
        foreach (var b in root.Descendants())
        {
            if (b.IsInFixedSubtree) continue;
            var mr = b.MarginRect;
            float scrollableRight = b.ScrollableMarginRightUsing(verticalBars);
            if (scrollableRight > maxRight) maxRight = scrollableRight;
            float scrollableBottom = b.ClipBottomToAncestors(mr.Bottom);
            if (scrollableBottom > maxBottom) maxBottom = scrollableBottom;
        }

        root.Width = Math.Max(viewportWidth, maxRight);
        root.Height = Math.Max(viewportHeight, maxBottom);
    }

    private static float CollapseMargins(float first, float second)
    {
        if (first >= 0f && second >= 0f)
            return Math.Max(first, second);
        if (first <= 0f && second <= 0f)
            return Math.Min(first, second);
        return first + second;
    }

    private static string CollapseWhitespace(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";

        var sb = new StringBuilder(s.Length);
        bool inWs = false;

        foreach (char c in s)
        {
            if (IsAsciiWhitespace(c))
            {
                if (!inWs) { sb.Append(' '); inWs = true; }
            }
            else
            {
                sb.Append(c);
                inWs = false;
            }
        }

        return sb.ToString();
    }
}