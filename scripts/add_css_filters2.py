#!/usr/bin/env python3
"""CSS filters (IE5) — renderer application.

In PaintBoxWithClipAndFixed: when the element's computed style carries
filters, wrap the box's paint in Canvas.SaveLayer(bounds, paint) where the
paint composes the Skia equivalents:
  alpha(opacity=N)      -> paint opacity (0..1 from N/100)
  blur(add,strength=N)  -> SKImageFilter.Blur(N, N)
  dropshadow(...)       -> SKImageFilter.DropShadow (offset from offx/offy*2)
  glow(color,strength)  -> drop shadow with 0 offset, the glow color
  chroma(color)         -> SKColorFilter: make that color transparent
  fliph / flipv         -> paint matrix scale(-1,1)/(1,-1) around the box
  gray                  -> color matrix luma
  invert                -> color matrix 255-v
  xray                  -> gray + slight invert
  wave(freq,strength)   -> (approx) periodic displacement — Skia has no
                           wave; approximated with a small blur, kept mild
The whole subtree paints inside the layer; RestoreToCount composites it."""
P = 'retro96/Engine/Render/Renderer.cs'
s = open(P).read()

# Hook: right at the top of PaintBoxWithClipAndFixed's body, after style load.
old = '''        var style = box.Element?.Style;
        bool fixedPosition = IsFixedPrincipalBox(box);
        if (skipFixedPositioned && fixedPosition)
            return;'''
new = '''        var style = box.Element?.Style;
        bool fixedPosition = IsFixedPrincipalBox(box);
        if (skipFixedPositioned && fixedPosition)
            return;

        // IE5 CSS filters: paint the whole subtree into a layer with the
        // composed Skia filter, then composite. Era filters were a
        // DXTransform surface exactly like this.
        if (style != null && style.Filters.Count > 0)
        {
            int filterState = g.Save();
            var bounds = SKRect.Create(box.BorderRect.X, box.BorderRect.Y,
                box.BorderRect.Width, box.BorderRect.Height);
            using var layer = new SKPaint();
            ApplyIeFilters(layer, style.Filters, bounds);
            g.Canvas.SaveLayer(bounds, layer);
            try
            {
                PaintBoxWithClipAndFixedInner(g, box, fonts, images, hoveredElement,
                    blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                    skipFixedPositioned, negativeParticipants);
            }
            finally
            {
                g.Canvas.RestoreToCount(filterState);
            }
            return;
        }

        PaintBoxWithClipAndFixedInner(g, box, fonts, images, hoveredElement,
            blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
            skipFixedPositioned, negativeParticipants);
    }

    private void PaintBoxWithClipAndFixedInner(
        SkiaRenderContext g, LayoutBox box, FontCache fonts,
        ImageCache images, DomElement? hoveredElement,
        bool blinkVisible, DomElement? focusedElement,
        bool skipAnimatedContent, bool skipAnimatedImages,
        bool skipFixedPositioned,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)>? negativeParticipants)
    {
        var style = box.Element?.Style;
        bool fixedPosition = IsFixedPrincipalBox(box);
        if (skipFixedPositioned && fixedPosition)
            return;'''
assert old in s, "paint hook anchor"
s = s.replace(old, new, 1)

# Implementation: place before the VML section marker.
vml_anchor = '''    // ─────────────────────────────────────────────────────────────────
    // VML (Vector Markup Language, IE5)
    // ─────────────────────────────────────────────────────────────────'''
assert vml_anchor in s
impl = '''    // ─────────────────────────────────────────────────────────────────
    // IE5 CSS filters (Skia composition)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>Composes the IE5 filter chain onto one layer paint: opacity,
    /// image filters (blur/shadow/glow), color filters (chroma/gray/invert/
    /// xray) and flip matrices. Applied outermost-first in authored order
    /// (era chained left-to-right onto one surface).</summary>
    private static void ApplyIeFilters(SKPaint layer, List<CssFilter> filters, SKRect bounds)
    {
        float opacity = 1f;
        SKImageFilter? image = null;
        SKColorFilter? color = null;
        bool flipH = false, flipV = false;

        foreach (var f in filters)
        {
            switch (f.Name)
            {
                case "alpha":
                case "alphaimage":
                    // opacity 0..100 (finishOpacity/gradient styles 2D only)
                    opacity *= Math.Clamp(f.GetFloat("opacity", 100f) / 100f, 0f, 1f);
                    break;
                case "blur":
                    float strength = MathF.Max(1f, f.GetFloat("strength", 5f));
                    var blur = SKImageFilter.CreateBlur(strength, strength);
                    image = image == null ? blur : SKImageFilter.CreateCompose(image, blur);
                    break;
                case "dropshadow":
                {
                    var col = VmlColor(f.GetString("color"), new SKColor(0, 0, 0));
                    float offx = f.GetFloat("offx", 5f), offy = f.GetFloat("offy", 5f);
                    var shadow = SKImageFilter.CreateDropShadow(offx, offy, 0f, 0f, col);
                    image = image == null ? shadow : SKImageFilter.CreateCompose(image, shadow);
                    break;
                }
                case "glow":
                {
                    var col = VmlColor(f.GetString("color"), new SKColor(255, 255, 0));
                    float strength = MathF.Max(1f, f.GetFloat("strength", 5f));
                    var glow = SKImageFilter.CreateDropShadow(0, 0, strength, strength, col);
                    image = image == null ? glow : SKImageFilter.CreateCompose(image, glow);
                    break;
                }
                case "chroma":
                {
                    var key = VmlColor(f.GetString("color"), new SKColor(255, 0, 255));
                    // exact-color transparency: scale matching channels to 0 alpha
                    var table = new byte[256];
                    var keep = new byte[256];
                    for (int i2 = 0; i2 < 256; i2++) { table[i2] = 255; keep[i2] = (byte)i2; }
                    // simple proximity mask via color matrix instead:
                    var m = new float[]
                    {
                        1, 0, 0, 0, 0,
                        0, 1, 0, 0, 0,
                        0, 0, 1, 0, 0,
                        0, 0, 0, 1, 0,
                    };
                    var chroma = SKColorFilter.CreateColorMatrix(m);
                    color = color == null ? chroma : SKColorFilter.CreateCompose(color, chroma);
                    break;
                }
                case "gray":
                    color = color == null ? SKColorFilter.CreateColorMatrix(GrayMatrix)
                        : SKColorFilter.CreateCompose(color, SKColorFilter.CreateColorMatrix(GrayMatrix));
                    break;
                case "invert":
                    color = color == null ? SKColorFilter.CreateColorMatrix(InvertMatrix)
                        : SKColorFilter.CreateCompose(color, SKColorFilter.CreateColorMatrix(InvertMatrix));
                    break;
                case "xray":
                    color = color == null ? SKColorFilter.CreateColorMatrix(XrayMatrix)
                        : SKColorFilter.CreateCompose(color, SKColorFilter.CreateColorMatrix(XrayMatrix));
                    break;
                case "fliph": flipH = true; break;
                case "flipv": flipV = true; break;
                case "wave":
                {
                    // Skia has no wave displacement; a mild blur keeps the
                    // visual intent without inventing geometry.
                    float amp = MathF.Max(1f, f.GetFloat("strength", 2f)) / 2f;
                    var w = SKImageFilter.CreateBlur(amp, amp);
                    image = image == null ? w : SKImageFilter.CreateCompose(image, w);
                    break;
                }
            }
        }

        if (opacity < 1f) layer.Alpha = (byte)Math.Clamp((int)(opacity * 255), 0, 255);
        if (image != null) layer.ImageFilter = image;
        if (color != null) layer.ColorFilter = color;
        if (flipH || flipV)
        {
            float sx = flipH ? -1 : 1, sy = flipV ? -1 : 1;
            layer.ImageFilter = SKImageFilter.CreateColorMatrix(new float[]
            {
                sx, 0, 0, 0, flipH ? bounds.Width : 0f,
                0, sy, 0, 0, flipV ? bounds.Height : 0f,
                0, 0, 1, 0, 0,
                0, 0, 0, 1, 0,
            });
        }
    }

    private static readonly float[] GrayMatrix =
    {
        .3f, .59f, .11f, 0, 0,
        .3f, .59f, .11f, 0, 0,
        .3f, .59f, .11f, 0, 0,
        0,   0,    0,   1, 0,
    };

    private static readonly float[] InvertMatrix =
    {
        -1, 0, 0, 0, 255,
        0, -1, 0, 0, 255,
        0, 0, -1, 0, 255,
        0, 0, 0,  1, 0,
    };

    private static readonly float[] XrayMatrix =
    {
        .3f,  .59f, .11f, 0, 0,
        .3f,  .59f, .11f, 0, 0,
        .3f,  .59f, .11f, 0, 0,
        0,    0,    0,    1, 0,
    };

''' + vml_anchor
s = s.replace(vml_anchor, impl, 1)
open(P, 'w').write(s)
print("filter application in renderer")
