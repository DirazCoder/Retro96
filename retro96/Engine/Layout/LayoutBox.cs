using System;
using System.Collections.Generic;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

public enum BoxType
{
    Inline,
    InlineBlock,
    Block,
    ListItem,
    Replaced,
    Frame,
    Anonymous,
    Table,
    TableRow,
    TableCell,
    TableCaption
}

public readonly record struct OverflowScrollMetrics(
    bool HasVerticalScrollbar,
    bool HasHorizontalScrollbar,
    float ViewportWidth,
    float ViewportHeight,
    float ContentRight,
    float ContentBottom,
    float MaxScrollX,
    float MaxScrollY);

/// <summary>
/// A box in the layout tree.
///
/// Coordinate model used throughout the engine:
///   box.X / box.Y  = border-box origin (document-relative; margins external)
///   box.Width      = content width   (excludes margins/borders/padding)
///   box.Height     = content height  (excludes margins/borders/padding)
///
/// Derived rectangles (correctly nested):
///   content box : origin (X + BorderLeft + PaddingLeft, Y + BorderTop + PaddingTop), size (Width, Height)
///   padding box : content + padding
///   border  box : padding + border, origin (X, Y)
///   margin  box : border + margin, origin (X - MarginLeft, Y - MarginTop)
/// </summary>
public class LayoutBox
{
    public const float ScrollbarSize = 14f;

    public DomElement? Element { get; init; }     // null = anonymous box
    public BoxType BoxType { get; set; }
    public List<LayoutBox> Children { get; } = [];
    public LayoutBox? Parent { get; set; }

    // Position (border-box origin) and content size
    public float X, Y, Width, Height;
    public float ViewportWidth, ViewportHeight;
    public ComputedStyle? StyleOverride { get; set; }
    public float InlineWrapperMarginLeft, InlineWrapperMarginRight;
    public bool ShrinkToFitCell { get; set; }
    public float TableGridTopInset { get; set; }
    public float TableGridBottomInset { get; set; }
    public bool IsRunIn { get; set; }

    /// <summary>Incremental layout: this subtree was adopted from the previous
    /// pass with unchanged layout inputs.  Its geometry is complete and
    /// document-absolute; placement may only translate it (never re-lay it
    /// out or recurse into it).</summary>
    public bool IsReusedSubtree { get; set; }

    /// <summary>A reused subtree now under a rebuilt parent. Placement moves
    /// it whole, so later shifts of an ancestor carry it correctly.</summary>
    public bool MovesAsSubtree { get; set; }

    // Spacing (px)
    public float MarginTop, MarginRight, MarginBottom, MarginLeft;
    public float? MarginTopPercent, MarginRightPercent, MarginBottomPercent, MarginLeftPercent;
    public float PaddingTop, PaddingRight, PaddingBottom, PaddingLeft;
    public float? PaddingTopPercent, PaddingRightPercent, PaddingBottomPercent, PaddingLeftPercent;
    public float BorderTop, BorderRight, BorderBottom, BorderLeft;

    // CSS1/CSS2 auto margins / percentage sizes — resolved during layout
    public bool MarginLeftAuto, MarginRightAuto;
    public float? StyleWidthPercent;
    public bool ListMarkerInside;

    // Float & positioning state
    public bool IsFloated { get; set; }
    public FloatValue FloatSide { get; set; }
    public bool IsAbsolutelyPositioned { get; set; }
    public float ScrollOffsetX { get; set; }
    public float ScrollOffsetY { get; set; }

    // Inline content: text run or image
    public string? TextRun { get; set; }
    // Set by line breaking when the line ends at this run's soft hyphen.
    public bool SoftHyphenTaken { get; set; }
    // The run before this one ended in a soft hyphen: same word, so no capital.
    public bool ContinuesWord { get; set; }
    public Image? ReplacedImage { get; set; }

    public ComputedStyle? EffectiveStyle => StyleOverride ?? Element?.Style;

    // Set when layout derived the size, so a second pass knows to derive it again.
    public bool WidthFromContainer { get; set; }
    public bool HeightFromContent { get; set; }

    public bool IsFixedPositioned =>
        EffectiveStyle?.Position == PositionValue.Fixed;

    // Fixed boxes and everything inside them stay with the viewport, so they
    // can't be scrolled to and mustn't lengthen the page (CSS2 §9.6.1).
    public bool IsInFixedSubtree
    {
        get
        {
            for (var box = this; box != null; box = box.Parent)
                if (box.IsFixedPositioned)
                    return true;
            return false;
        }
    }

    public bool IsPositioned =>
        IsAbsolutelyPositioned ||
        (EffectiveStyle?.Position is PositionValue.Relative or PositionValue.Absolute or PositionValue.Fixed);

    public RectangleF ContentRect => new(
        X + BorderLeft + PaddingLeft,
        Y + BorderTop + PaddingTop,
        Width, Height);

    public RectangleF PaddingRect => new(
        X + BorderLeft, Y + BorderTop,
        Width + PaddingLeft + PaddingRight,
        Height + PaddingTop + PaddingBottom);

    public RectangleF BorderRect => new(
        X, Y,
        Width + PaddingLeft + PaddingRight + BorderLeft + BorderRight,
        Height + PaddingTop + PaddingBottom + BorderTop + BorderBottom);

    public RectangleF MarginRect => new(
        X - MarginLeft, Y - MarginTop,
        Width + PaddingLeft + PaddingRight + BorderLeft + BorderRight + MarginLeft + MarginRight,
        Height + PaddingTop + PaddingBottom + BorderTop + BorderBottom + MarginTop + MarginBottom);

    public OverflowScrollMetrics GetOverflowScrollMetrics()
    {
        const float epsilon = 0.5f;
        var viewport = PaddingRect;
        // Start at the near edges. Starting at the far ones made one scrollbar
        // force the other, since the bar shrinks the viewport below that value.
        float contentRight = viewport.Left;
        float contentBottom = viewport.Top;

        if (Children.Count > 0)
        {
            var stack = new Stack<LayoutBox>();
            for (int i = Children.Count - 1; i >= 0; i--)
                stack.Push(Children[i]);

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                var marginRect = node.MarginRect;
                var borderRect = node.BorderRect;
                contentRight = Math.Max(contentRight, Math.Max(borderRect.Right, marginRect.Right));
                contentBottom = Math.Max(contentBottom, Math.Max(borderRect.Bottom, marginRect.Bottom));

                // Do not leak clipped descendants of nested scroll/hidden containers
                var nodeOverflow = node.EffectiveStyle?.Overflow ?? OverflowValue.Visible;
                if (nodeOverflow != OverflowValue.Visible)
                    continue;

                var kids = node.Children;
                for (int i = kids.Count - 1; i >= 0; i--)
                    stack.Push(kids[i]);
            }
        }

        bool hasVerticalScrollbar = false;
        bool hasHorizontalScrollbar = false;
        var overflow = EffectiveStyle?.Overflow ?? OverflowValue.Visible;
        if (overflow == OverflowValue.Scroll)
        {
            // CSS2 §11.1.1: overflow: scroll always renders both scrollbars.
            hasVerticalScrollbar = true;
            hasHorizontalScrollbar = true;
        }
        else if (overflow == OverflowValue.Auto)
        {
            foreach (var state in new[]
                     {
                         (Vertical: false, Horizontal: false),
                         (Vertical: true, Horizontal: false),
                         (Vertical: false, Horizontal: true),
                         (Vertical: true, Horizontal: true)
                     })
            {
                bool needsVertical = contentBottom >
                    viewport.Bottom - (state.Horizontal ? ScrollbarSize : 0f) + epsilon;
                bool needsHorizontal = contentRight >
                    viewport.Right - (state.Vertical ? ScrollbarSize : 0f) + epsilon;
                if (needsVertical == state.Vertical &&
                    needsHorizontal == state.Horizontal)
                {
                    hasVerticalScrollbar = state.Vertical;
                    hasHorizontalScrollbar = state.Horizontal;
                    break;
                }
            }
        }

        float viewportWidth = Math.Max(0f,
            viewport.Width - (hasVerticalScrollbar ? ScrollbarSize : 0f));
        float viewportHeight = Math.Max(0f,
            viewport.Height - (hasHorizontalScrollbar ? ScrollbarSize : 0f));
        float maxScrollX = Math.Max(0f,
            contentRight - viewport.Left - viewportWidth);
        float maxScrollY = Math.Max(0f,
            contentBottom - viewport.Top - viewportHeight);

        return new OverflowScrollMetrics(
            hasVerticalScrollbar, hasHorizontalScrollbar,
            viewportWidth, viewportHeight,
            Math.Max(contentRight, viewport.Left + viewportWidth),
            Math.Max(contentBottom, viewport.Top + viewportHeight),
            maxScrollX, maxScrollY);
    }

    public float ScrollableRight => ScrollableRightUsing(null);

    // Scanning many boxes? Share one dictionary across the pass: asking a scroll
    // container for its scrollbar walks its whole subtree.
    public float ScrollableRightUsing(Dictionary<LayoutBox, bool>? verticalBars) =>
        ClipRightToAncestors(X + Math.Max(0f, Width), verticalBars);

    public float ScrollableMarginRightUsing(Dictionary<LayoutBox, bool>? verticalBars) =>
        ClipRightToAncestors(MarginRect.Right, verticalBars);

    // Content hidden or scrolled inside a box must not lengthen the page. An
    // absolute box escapes ancestors that aren't its containing block.
    public float ClipBottomToAncestors(float bottom)
    {
        bool escaping = IsAbsolutelyPositioned;
        for (var ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            if (escaping && !ancestor.IsPositioned)
                continue;
            escaping = ancestor.IsAbsolutelyPositioned;

            var style = ancestor.EffectiveStyle;
            if (style != null && style.Overflow != OverflowValue.Visible &&
                ancestor.Element?.TagName is not ("body" or "html"))
                bottom = Math.Min(bottom, ancestor.PaddingRect.Bottom);
        }
        return bottom;
    }

    private float ClipRightToAncestors(float right, Dictionary<LayoutBox, bool>? verticalBars)
    {
        for (var ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            var style = ancestor.EffectiveStyle;
            if (style == null || style.Overflow == OverflowValue.Visible)
                continue;

            float clipRight = ancestor.PaddingRect.Right;
            if (style.Overflow is OverflowValue.Scroll or OverflowValue.Auto)
            {
                bool hasBar = false;
                if (verticalBars == null || !verticalBars.TryGetValue(ancestor, out hasBar))
                {
                    hasBar = ancestor.GetOverflowScrollMetrics().HasVerticalScrollbar;
                    verticalBars?.Add(ancestor, hasBar);
                }
                if (hasBar)
                    clipRight -= ScrollbarSize;
            }
            right = Math.Min(right, clipRight);
        }
        return right;
    }

    public bool HitTest(float px, float py)
    {
        var rect = BorderRect;
        return px >= rect.Left && px <= rect.Right &&
               py >= rect.Top && py <= rect.Bottom;
    }

    public LayoutBox(DomElement? element, BoxType boxType)
    {
        Element = element;
        BoxType = boxType;
    }

    /// <summary>Descendant boxes (depth-first pre-order), excluding this box.</summary>
    public IEnumerable<LayoutBox> Descendants()
    {
        if (Children.Count == 0) yield break;
        var stack = new Stack<LayoutBox>();
        for (int i = Children.Count - 1; i >= 0; i--)
            stack.Push(Children[i]);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            var kids = node.Children;
            for (int i = kids.Count - 1; i >= 0; i--)
                stack.Push(kids[i]);
        }
    }

    /// <summary>Find the deepest visible box containing the given point, respecting CSS2 stacking and overflow scroll/clip.</summary>
    public LayoutBox? BoxAtPoint(float px, float py)
    {
        var style = EffectiveStyle;
        var overflow = style?.Overflow ?? OverflowValue.Visible;
        bool clipsChildren = overflow != OverflowValue.Visible;

        bool canHitChildren = true;
        float childPx = px;
        float childPy = py;

        if (clipsChildren)
        {
            var clipRect = PaddingRect;
            if (overflow is OverflowValue.Scroll or OverflowValue.Auto)
            {
                var metrics = GetOverflowScrollMetrics();
                float visibleRight = clipRect.Left + metrics.ViewportWidth;
                float visibleBottom = clipRect.Top + metrics.ViewportHeight;
                canHitChildren = px >= clipRect.Left && px <= visibleRight &&
                                 py >= clipRect.Top && py <= visibleBottom;
            }
            else
            {
                canHitChildren = px >= clipRect.Left && px <= clipRect.Right &&
                                 py >= clipRect.Top && py <= clipRect.Bottom;
            }

            childPx += ScrollOffsetX;
            childPy += ScrollOffsetY;
        }

        if (canHitChildren && Children.Count > 0)
        {
            bool hasPositionedOrZIndex = false;
            for (int i = 0; i < Children.Count; i++)
            {
                var c = Children[i];
                if (c.IsPositioned || (c.EffectiveStyle?.ZIndex ?? 0) != 0)
                {
                    hasPositionedOrZIndex = true;
                    break;
                }
            }

            if (!hasPositionedOrZIndex)
            {
                for (int i = Children.Count - 1; i >= 0; i--)
                {
                    var found = Children[i].BoxAtPoint(childPx, childPy);
                    if (found != null)
                        return found;
                }
            }
            else
            {
                // CSS2 §9.9.1 stacking order (topmost to bottommost):
                // 1. Positioned boxes with z-index > 0 (descending z-index, then reverse document order)
                // 2. Positioned boxes with z-index == 0 / auto (reverse document order)
                // 3. Non-positioned boxes in reverse document order
                // 4. Positioned boxes with z-index < 0 (descending z-index, then reverse document order)
                var ordered = new List<(LayoutBox Box, int Layer, int Z, int Index)>(Children.Count);
                for (int i = 0; i < Children.Count; i++)
                {
                    var c = Children[i];
                    bool positioned = c.IsPositioned;
                    int z = positioned ? (c.EffectiveStyle?.ZIndex ?? 0) : 0;
                    int layer = positioned
                        ? (z > 0 ? 3 : z == 0 ? 2 : 0)
                        : 1;
                    ordered.Add((c, layer, z, i));
                }

                ordered.Sort((a, b) =>
                {
                    int cmp = b.Layer.CompareTo(a.Layer);
                    if (cmp != 0) return cmp;
                    cmp = b.Z.CompareTo(a.Z);
                    if (cmp != 0) return cmp;
                    return b.Index.CompareTo(a.Index);
                });

                for (int i = 0; i < ordered.Count; i++)
                {
                    var found = ordered[i].Box.BoxAtPoint(childPx, childPy);
                    if (found != null)
                        return found;
                }
            }
        }

        if (style?.Visibility == VisibilityValue.Hidden)
            return null;

        if (HitTest(px, py))
            return this;

        return null;
    }

    /// <summary>
    /// Nearest ancestor that establishes a containing block per CSS2 §10.1:
    /// - position: fixed    -> root viewport box
    /// - position: absolute -> nearest positioned ancestor (or root box)
    /// - static / relative  -> nearest block-level / table-cell / frame ancestor
    /// </summary>
    public LayoutBox? GetContainingBlock()
    {
        if (IsFixedPositioned)
        {
            var root = this;
            while (root.Parent != null)
                root = root.Parent;
            return ReferenceEquals(root, this) ? null : root;
        }

        if (IsAbsolutelyPositioned)
        {
            var current = Parent;
            LayoutBox? root = null;
            while (current != null)
            {
                if (current.IsPositioned)
                    return current;
                root = current;
                current = current.Parent;
            }
            return root;
        }

        var ancestor = Parent;
        while (ancestor != null)
        {
            if (ancestor.BoxType is BoxType.Block or BoxType.Anonymous
                                    or BoxType.InlineBlock or BoxType.Frame
                                    or BoxType.Table or BoxType.TableCell
                                    or BoxType.TableCaption or BoxType.ListItem)
            {
                return ancestor;
            }
            ancestor = ancestor.Parent;
        }
        return null;
    }

    public LayoutBox? GetNextSibling()
    {
        if (Parent == null) return null;
        int idx = Parent.Children.IndexOf(this);
        if (idx < 0 || idx >= Parent.Children.Count - 1) return null;
        return Parent.Children[idx + 1];
    }

    public LayoutBox? GetPreviousSibling()
    {
        if (Parent == null) return null;
        int idx = Parent.Children.IndexOf(this);
        if (idx <= 0) return null;
        return Parent.Children[idx - 1];
    }
}