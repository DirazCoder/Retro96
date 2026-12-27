using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;

namespace Retro96.Engine.Render;

/// <summary>Finds the page areas a paint-only style change touched, so that
/// only the raster tiles under them need redrawing.</summary>
internal static class PaintDiff
{
    // Covers what paints outside a box: list markers, glyph overhang, focus rings.
    private const float Bleed = 48f;

    // Every public member, so a new style property is tracked without editing this.
    private static readonly Func<ComputedStyle, object?>[] StyleReaders =
        typeof(ComputedStyle).GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Cast<MemberInfo>()
            .Concat(typeof(ComputedStyle).GetFields(BindingFlags.Instance | BindingFlags.Public))
            .Select(CompileReader)
            .ToArray();

    private static Func<ComputedStyle, object?> CompileReader(MemberInfo member)
    {
        var style = Expression.Parameter(typeof(ComputedStyle));
        var value = Expression.Convert(
            Expression.MakeMemberAccess(style, member), typeof(object));
        return Expression.Lambda<Func<ComputedStyle, object?>>(value, style).Compile();
    }

    /// <summary>Fingerprints the elements a restyle can touch; only these are
    /// compared afterwards.</summary>
    public static Dictionary<DomElement, int> Snapshot(IEnumerable<DomElement> elements) =>
        elements.ToDictionary(e => e, e => Fingerprint(e.Style));

    private static int Fingerprint(ComputedStyle? style)
    {
        if (style == null) return 0;
        var hash = new HashCode();
        foreach (var read in StyleReaders)
        {
            switch (read(style))
            {
                case ComputedStyle pseudo:
                    hash.Add(Fingerprint(pseudo));
                    break;
                case IList list:
                    hash.Add(list.Count);
                    foreach (var item in list) hash.Add(item);
                    break;
                case var other:
                    hash.Add(other);
                    break;
            }
        }
        return hash.ToHashCode();
    }

    /// <summary>Returns false when the change can't be bounded to a set of
    /// rectangles and the whole page has to be redrawn.</summary>
    public static bool TryGetDirtyRects(LayoutBox root,
        Dictionary<DomElement, int> before, out List<RectangleF> dirty,
        IReadOnlyCollection<DomElement>? alsoRepaint = null)
    {
        dirty = [];
        var changed = new HashSet<DomElement>();
        foreach (var (element, old) in before)
        {
            if (old == Fingerprint(element.Style))
                continue;
            // Their backgrounds propagate to the whole canvas.
            if (element.TagName is "html" or "body")
                return false;
            changed.Add(element);
        }
        if (alsoRepaint != null)
            changed.UnionWith(alsoRepaint);

        var painted = new HashSet<DomElement>();
        var pending = new Stack<(LayoutBox Box, bool Inside, bool Scrolled)>();
        pending.Push((root, false, false));
        while (pending.Count > 0)
        {
            var (box, inside, scrolled) = pending.Pop();
            // Ask the DOM too: layout flattens inline wrappers, so a changed
            // <a> may have no box above the text it styles.
            for (DomNode? node = box.Element; node is DomElement element; node = element.Parent)
            {
                if (!changed.Contains(element)) continue;
                painted.Add(element);
                inside = true;
            }

            bool scrolls = scrolled || box.ScrollOffsetX != 0f || box.ScrollOffsetY != 0f;
            if (inside)
            {
                // Scrolled content is drawn away from its layout coordinates.
                if (scrolls) return false;

                var style = box.EffectiveStyle;
                float bleed = Bleed + (style == null ? 0f : style.OutlineWidth + style.FontSize);
                var rect = box.BorderRect;
                rect.Inflate(bleed, bleed);
                dirty.Add(rect);
            }

            foreach (var child in box.Children)
                pending.Push((child, inside, scrolls));
        }

        // A changed element that no box descends from, in layout or DOM, may
        // still paint somewhere this walk can't see.
        return changed.IsSubsetOf(painted);
    }
}
