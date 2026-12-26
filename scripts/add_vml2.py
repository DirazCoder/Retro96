#!/usr/bin/env python3
"""VML rendering (IE5) — part 2: the paint cases + shape painter.

Adds to the Replaced switch:
  v:rect / v:roundrect / v:oval / v:line / v:shape / v:group
plus PaintVmlShape: reads fillcolor/strokecolor/strokeweight/arcsize/path/
from/to/coordsize attrs, maps VML colors (#fe8040 / rgb(...) / named) to
SKColor, builds the path, fills+strokes into the box content rect.
Namespace gate: only when the document declares the VML xmlns."""
P = 'retro96/Engine/Render/Renderer.cs'
s = open(P).read()

anchor = '''                    case "hr":
                        return;   // painted as border'''
assert anchor in s, "replaced switch anchor"
addition = '''                    case "v:rect":
                    case "v:roundrect":
                    case "v:oval":
                    case "v:line":
                    case "v:shape":
                    case "v:group":
                        if (DocumentDeclaresVmlNamespace(box.Element))
                            PaintVmlShape(g, box, fonts);
                        return;
                    case "hr":
                        return;   // painted as border'''
s = s.replace(anchor, addition, 1)

# Implementation block: insert before IsAnimatedImageBox.
anchor2 = '''    private bool IsAnimatedImageBox(LayoutBox box, ImageCache images)'''
assert anchor2 in s, "impl anchor"
impl = '''    // ─────────────────────────────────────────────────────────────────
    // VML (Vector Markup Language, IE5)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>The document must declare the VML namespace, exactly like
    /// era pages did: <html xmlns:v="urn:schemas-microsoft-com:vml">.</summary>
    private static bool DocumentDeclaresVmlNamespace(DomElement element)
    {
        for (DomNode? n = element; n != null; n = n.Parent)
            if (n is DomDocument doc)
                return doc.Root != null &&
                       doc.Root.GetAttr("xmlns:v")?.Equals(
                           "urn:schemas-microsoft-com:vml",
                           StringComparison.OrdinalIgnoreCase) == true;
        return false;
    }

    private static SKColor VmlColor(string? value, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var c = ComputedStyle.ParseColor(value.Trim(), Retro96.Drawing.Color.Empty);
        if (c == Retro96.Drawing.Color.Empty) return fallback;
        return new SKColor(c.R, c.G, c.B, c.A);
    }

    /// <summary>VML geometry painter: fills+strokes the shape described by
    /// the element's attributes into the box's content rect.</summary>
    private void PaintVmlShape(SkiaRenderContext g, LayoutBox box, FontCache fonts)
    {
        var el = box.Element!;
        var rect = box.ContentRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        bool filled = el.GetAttr("filled") is null ||
                      !el.GetAttr("filled")!.Equals("false", StringComparison.OrdinalIgnoreCase);
        bool stroked = el.GetAttr("stroked") is null ||
                       !el.GetAttr("stroked")!.Equals("false", StringComparison.OrdinalIgnoreCase);
        var fill = VmlColor(el.GetAttr("fillcolor"), new SKColor(0, 0, 0, 255));
        var stroke = VmlColor(el.GetAttr("strokecolor"), new SKColor(0, 0, 0, 255));

        // strokeweight: "1.5pt"/"2px"/plain number -> px
        float strokeWeight = 1f;
        string? sw = el.GetAttr("strokeweight");
        if (!string.IsNullOrWhiteSpace(sw))
        {
            var len = ComputedStyle.ParseLength(sw, 1f, 12f, rect.Width);
            if (len > 0) strokeWeight = len;
        }

        var path = new SKPath();
        switch (el.TagName)
        {
            case "v:rect":
                path.AddRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
                break;
            case "v:roundrect":
            {
                // arcsize: fraction of half the SHORTER side (default .5 of
                // the era default rounding — IE used a subtle default).
                float arc = .25f;
                string? asz = el.GetAttr("arcsize");
                if (!string.IsNullOrWhiteSpace(asz) &&
                    float.TryParse(asz.TrimEnd('%', 'f'),
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var av))
                {
                    arc = av > 1f ? av / 100f : av;    // % -> fraction
                    arc = Math.Clamp(arc, 0f, .5f);
                }
                float r = Math.Min(rect.Width, rect.Height) * arc;
                path.AddRoundRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), r, r);
                break;
            }
            case "v:oval":
                path.AddOval(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
                break;
            case "v:line":
            {
                // from/to: "x1,y1" pairs in coordsize units (default 100,100
                // when absent — the element's style box is the viewport).
                var size = VmlCoordSize(el);
                var from = VmlPoint(el.GetAttr("from"), 0, 0, size);
                var to = VmlPoint(el.GetAttr("to"), size.w, size.h, size);
                path.MoveTo(rect.X + from.X * rect.Width / Math.Max(1, size.w),
                            rect.Y + from.Y * rect.Height / Math.Max(1, size.h));
                path.LineTo(rect.X + to.X * rect.Width / Math.Max(1, size.w),
                            rect.Y + to.Y * rect.Height / Math.Max(1, size.h));
                break;
            }
            case "v:shape":
            case "v:group":
            {
                var size = VmlCoordSize(el);
                VmlAppendPath(path, el.GetAttr("path"), rect, size);
                if (path.IsEmpty)
                    path.AddRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
                break;
            }
        }

        if (filled && !fill.IsTransparent())
        {
            using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, Color = fill, IsAntialias = true };
            g.Canvas.DrawPath(path, fillPaint);
        }
        if (stroked)
        {
            using var strokePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = stroke,
                StrokeWidth = strokeWeight,
                IsAntialias = true,
            };
            g.Canvas.DrawPath(path, strokePaint);
        }
        path.Dispose();
    }

    private static (float w, float h) VmlCoordSize(DomElement el)
    {
        string? cs = el.GetAttr("coordsize");
        if (!string.IsNullOrWhiteSpace(cs))
        {
            var parts = cs.Split(',');
            if (parts.Length == 2 &&
                float.TryParse(parts[0].Trim(), out var w) &&
                float.TryParse(parts[1].Trim(), out var h) && w > 0 && h > 0)
                return (w, h);
        }
        return (100f, 100f);
    }

    private static PointF VmlPoint(string? value, float defX, float defY, (float w, float h) size)
    {
        if (string.IsNullOrWhiteSpace(value)) return new PointF(defX, defY);
        var parts = value.Split(',');
        if (parts.Length == 2 &&
            float.TryParse(parts[0].Trim(), out var x) &&
            float.TryParse(parts[1].Trim(), out var y))
            return new PointF(x, y);
        return new PointF(defX, defY);
    }

    /// <summary>VML path grammar subset (the era's common commands):
    /// m x,y (move) l x,y (lineto; repeated pairs continue) x (close) c
    /// cx,cy ax,ay bx,by (cubic bezier) t (quadratic-ish, treated as line)
    /// r w,h rx,ry (rect from current point) e (end).</summary>
    private static void VmlAppendPath(SKPath path, string? pathAttr, RectangleF rect,
                                      (float w, float h) size)
    {
        if (string.IsNullOrWhiteSpace(pathAttr)) return;
        float sx = size.w <= 0 ? 1 : rect.Width / size.w;
        float sy = size.h <= 0 ? 1 : rect.Height / size.h;

        PointF Map(float x, float y) => new(rect.X + x * sx, rect.Y + y * sy);

        var tokens = pathAttr.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        PointF cur = new(rect.X, rect.Y);
        while (i < tokens.Length)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "m":
                    if (i + 2 < tokens.Length + 1 && i + 2 < tokens.Length + 1)
                    {
                        // m x y
                        if (float.TryParse(tokens[i + 1], out var mx) &&
                            float.TryParse(tokens[i + 2], out var my))
                        {
                            cur = Map(mx, my);
                            path.MoveTo(cur.X, cur.Y);
                        }
                        i += 3;
                    }
                    else i++;
                    break;
                case "l":
                case "t":
                {
                    // l x1 y1 x2 y2 ... : consecutive pairs are implicit linetos
                    i++;
                    while (i + 1 < tokens.Length &&
                           float.TryParse(tokens[i], out var lx) &&
                           float.TryParse(tokens[i + 1], out var ly))
                    {
                        cur = Map(lx, ly);
                        path.LineTo(cur.X, cur.Y);
                        i += 2;
                    }
                    break;
                }
                case "c":
                    if (i + 6 < tokens.Length)
                    {
                        var nums = new float[6];
                        bool ok = true;
                        for (int k = 0; k < 6; k++)
                            ok &= float.TryParse(tokens[i + 1 + k], out nums[k]);
                        if (ok)
                        {
                            var c1 = Map(nums[0], nums[1]);
                            var c2 = Map(nums[2], nums[3]);
                            var e2 = Map(nums[4], nums[5]);
                            path.CubicTo(c1.X, c1.Y, c2.X, c2.Y, e2.X, e2.Y);
                            cur = e2;
                        }
                        i += 7;
                    }
                    else i++;
                    break;
                case "x":
                    path.Close();
                    i++;
                    break;
                case "e":
                    i = tokens.Length;   // end
                    break;
                default:
                    i++;   // unknown token: skip (q/r/v etc. stay unpainted)
                    break;
            }
        }
    }

''' + anchor2
s = s.replace(anchor2, impl, 1)
open(P, 'w').write(s)
print("VML rendering in place")
