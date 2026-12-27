using System;
using System.Collections.Generic;
using System.Linq;
using Retro96.Drawing;
using Retro96.Engine.Dom;
using Retro96.Engine.Css;

namespace Retro96.Engine.Layout;

/// <summary>Layout hit-testing using the same overflow clip and z-order rules as painting.</summary>
public static class HitTester
{
    private static RectangleF? IntersectClip(RectangleF? a, RectangleF b)
    {
        if (!a.HasValue) return b;
        var r = a.Value;
        float l = Math.Max(r.Left, b.Left), t = Math.Max(r.Top, b.Top);
        float rr = Math.Min(r.Right, b.Right), bb = Math.Min(r.Bottom, b.Bottom);
        return rr <= l || bb <= t ? null : new RectangleF(l, t, rr - l, bb - t);
    }

    private static bool VisibleAt(RectangleF? clip, float x, float y) => !clip.HasValue || clip.Value.Contains(x, y);

    private static RectangleF? ChildClip(LayoutBox box, RectangleF? clip)
    {
        var overflow = box.Element?.Style?.Overflow ?? OverflowValue.Visible;
        if (overflow == OverflowValue.Visible) return clip;
        return IntersectClip(clip, new RectangleF(
            box.X + box.BorderLeft,
            box.Y + box.BorderTop,
            box.Width + box.PaddingLeft + box.PaddingRight,
            box.Height + box.PaddingTop + box.PaddingBottom));
    }

    // Children of a scrolled box are laid out where they were before scrolling.
    private static (float X, float Y) InnerScroll(LayoutBox box) =>
        box.Element?.Style?.Overflow is OverflowValue.Scroll or OverflowValue.Auto
            ? (box.ScrollOffsetX, box.ScrollOffsetY)
            : (0f, 0f);

    // Topmost first. Runs on every mouse move, so never look up a child's index here.
    private static IEnumerable<LayoutBox> PaintOrder(LayoutBox box)
    {
        static int ZIndexOf(LayoutBox child) => child.Element?.Style?.ZIndex ?? 0;

        if (box.Children.All(child => ZIndexOf(child) == 0))
            return Enumerable.Reverse(box.Children);

        return box.Children.Select((child, index) => (child, index))
            .OrderByDescending(p => ZIndexOf(p.child))
            .ThenByDescending(p => p.index)
            .Select(p => p.child);
    }

    // A positive z-index paints over later siblings of its ancestors, so those
    // boxes are tried before the tree walk. Boxes under a clipping ancestor are
    // left to the walk, which knows the clip.
    private static IEnumerable<LayoutBox> Raised(LayoutBox root) =>
        root.Descendants()
            .Where(box => box.Element?.Style is { ZIndex: > 0 } style &&
                style.Position is PositionValue.Absolute or PositionValue.Relative &&
                !HasClippingAncestor(box))
            .Reverse()
            .OrderByDescending(box => box.Element!.Style!.ZIndex);

    private static bool HasClippingAncestor(LayoutBox box)
    {
        for (var parent = box.Parent; parent != null; parent = parent.Parent)
            if ((parent.Element?.Style?.Overflow ?? OverflowValue.Visible) != OverflowValue.Visible)
                return true;
        return false;
    }

    public static DomElement? ElementAt(LayoutBox box, float x, float y) =>
        Raised(box).Select(raised => ElementAtCore(raised, x, y, null))
            .FirstOrDefault(hit => hit != null) ?? ElementAtCore(box, x, y, null);

    private static DomElement? ElementAtCore(LayoutBox box, float x, float y, RectangleF? clip)
    {
        if (box.Element?.Style is { } style &&
            (style.Visibility == VisibilityValue.Hidden || style.Display == DisplayValue.None))
            return null;
        if (!VisibleAt(clip, x, y)) return null;
        var childClip = ChildClip(box, clip);
        if (childClip == null && (box.Element?.Style?.Overflow ?? OverflowValue.Visible) != OverflowValue.Visible)
            return box.BorderRect.Contains(x, y) ? box.Element : null;

        // Outside the clip no child can be hit, so don't walk them.
        if (VisibleAt(childClip, x, y))
        {
            var (dx, dy) = InnerScroll(box);
            var shifted = childClip is { } c
                ? new RectangleF(c.X + dx, c.Y + dy, c.Width, c.Height)
                : childClip;
            foreach (var child in PaintOrder(box))
            {
                var hit = ElementAtCore(child, x + dx, y + dy, shifted);
                if (hit != null) return hit;
            }
        }
        return box.BorderRect.Contains(x, y) && VisibleAt(clip, x, y) ? box.Element : null;
    }

    public static LayoutBox? DeepestBoxAt(LayoutBox box, float x, float y) =>
        Raised(box).Select(raised => DeepestCore(raised, x, y, null))
            .FirstOrDefault(hit => hit != null) ?? DeepestCore(box, x, y, null);

    private static LayoutBox? DeepestCore(LayoutBox box, float x, float y, RectangleF? clip)
    {
        if (box.Element?.Style is { } style &&
            (style.Visibility == VisibilityValue.Hidden || style.Display == DisplayValue.None))
            return null;
        if (!VisibleAt(clip, x, y)) return null;
        var childClip = ChildClip(box, clip);
        if (childClip == null && (box.Element?.Style?.Overflow ?? OverflowValue.Visible) != OverflowValue.Visible)
            return box.BorderRect.Contains(x, y) ? box : null;

        if (VisibleAt(childClip, x, y))
        {
            var (dx, dy) = InnerScroll(box);
            var shifted = childClip is { } c
                ? new RectangleF(c.X + dx, c.Y + dy, c.Width, c.Height)
                : childClip;
            foreach (var child in PaintOrder(box))
            {
                var hit = DeepestCore(child, x + dx, y + dy, shifted);
                if (hit != null) return hit;
            }
        }
        return box.BorderRect.Contains(x, y) && VisibleAt(clip, x, y) ? box : null;
    }

    public static LayoutBox? TextBoxAt(LayoutBox box, float x, float y) =>
        Raised(box).Select(raised => TextCore(raised, x, y, null))
            .FirstOrDefault(hit => hit != null) ?? TextCore(box, x, y, null);

    private static LayoutBox? TextCore(LayoutBox box, float x, float y, RectangleF? clip)
    {
        if (box.Element?.Style is { } style &&
            (style.Visibility == VisibilityValue.Hidden || style.Display == DisplayValue.None))
            return null;
        if (!VisibleAt(clip, x, y)) return null;
        var childClip = ChildClip(box, clip);
        if (childClip == null && (box.Element?.Style?.Overflow ?? OverflowValue.Visible) != OverflowValue.Visible)
            return null;

        if (VisibleAt(childClip, x, y))
        {
            var (dx, dy) = InnerScroll(box);
            var shifted = childClip is { } c
                ? new RectangleF(c.X + dx, c.Y + dy, c.Width, c.Height)
                : childClip;
            foreach (var child in PaintOrder(box))
            {
                var hit = TextCore(child, x + dx, y + dy, shifted);
                if (hit != null) return hit;
            }
        }

        var rect = box.BorderRect;
        bool contains = rect.Contains(x, y);
        if (!contains && !string.IsNullOrEmpty(box.TextRun))
        {
            rect.Inflate(0, 2);
            contains = rect.Contains(x, y);
        }
        return contains && !string.IsNullOrEmpty(box.TextRun) && VisibleAt(clip, x, y) ? box : null;
    }

    public static LayoutBox? BoxForElement(LayoutBox root, DomElement element)
    {
        foreach (var b in root.Descendants())
            if (b.Element == element) return b;
        return null;
    }
}
