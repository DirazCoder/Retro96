using System;
using System.Collections.Generic;
using Retro96.Drawing;
using System.Linq;
using SkiaSharp;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;
using ControlPaint = Retro96.Drawing.ControlPaint;

namespace Retro96.Engine.Render;

/// <summary>
/// Paints the LayoutBox tree into a SkiaSharp-backed Bitmap abstraction.
///
/// The whole document is rendered at document size (no viewport culling —
/// the shell blits the visible region).  Text uses ClearType antialiasing; thin era rules remain pixel-crisp; nothing else is resampled.  The output bitmap is capped
/// (see MaxSurfaceDimension/MaxSurfacePixels) so hostile markup cannot turn
/// into a multi-gigabyte allocation.
///
/// Quirks: NN-BLINK toggling (any box whose element descends from a
/// &lt;blink&gt; — the layout engine flattens the wrapper), HR 3-D rules with
/// NOSHADE, sunken grey table cells inside an outset table frame, list
/// markers honouring UL/OL/LI TYPE + START + VALUE + nesting depth,
/// VLINK/ALINK link colours from &lt;body&gt;, LOWSRC placeholders, the 2-px
/// default border on linked images, and a sunken frame placeholder for
/// frame boxes whose child documents the shell paints over them.
/// </summary>
public class Renderer : IDisposable
{
    private HashSet<LayoutBox>? _deferredStackedBoxes;
    private LayoutBox? _paintingDeferredStackingEntry;
    private HashSet<LayoutBox>? _deferredOverflowTextBoxes;
    private int _clippedPaintDepth;
    private readonly Dictionary<LayoutBox, SKRect?> _cullBounds = new();

    /// <summary>The part of a scroll box's contents that has been recorded.
    /// A null picture marks a box that can't be replayed.</summary>
    internal readonly record struct ScrollContent(SKPicture? Picture, SKRect Area);

    /// <summary>Owned by the caller so recordings survive a scroll.</summary>
    internal Dictionary<LayoutBox, ScrollContent>? ScrollContentCache { get; set; }

    // Recorded beyond each edge of the box, so most wheel notches replay.
    private const float ScrollRecordMargin = 500f;

    internal static readonly List<string> DefaultFontFamily = ["Times New Roman", "serif"];
    private static readonly List<string> MonospaceFamily = ["Courier New", "monospace"];

    /// <summary>Hard cap per bitmap edge — hostile width="99999999" markup
    /// used to reach here as a real allocation request. Kept high enough
    /// that an ordinary long single-column page (a personal homepage full
    /// of stacked tables/images can easily run past 8-9k px tall) never
    /// hits it; MaxSurfacePixels below is the real memory backstop, since
    /// it bounds total allocation regardless of aspect ratio.</summary>
    private const int MaxSurfaceDimension = 32768;

    /// <summary>Hard cap on total pixels (~128 MB BGRA).</summary>
    private const long MaxSurfacePixels = 33_554_432;

    /// <summary>Cap on background-tile draws per element — a tiny tiled
    /// background on a huge rect used to be an unbounded loop.</summary>
    private const int MaxBackgroundTiles = 100_000;

    private readonly record struct SkiaTextOptions(SKTextAlign Alignment, bool verticalCenter, bool clip, bool ellipsis);

    private static readonly SkiaTextOptions TypographicText = new(
        SKTextAlign.Left, verticalCenter: false, clip: false, ellipsis: false);

    private static readonly SkiaTextOptions ButtonText = new(
        SKTextAlign.Center, verticalCenter: true, clip: true, ellipsis: true);

    // Instance-scoped fill/stroke paint caches so offscreen background renders
    // never race with UI-thread GPU canvas repaints.
    private readonly Dictionary<Color, SKPaint> _fillPaints = new();
    private readonly Dictionary<(Color Color, int Width), SKPaint> _strokePaints = new();

    // Marquee timing is scoped to this renderer/document rather than tied to
    // process uptime. BEHAVIOR=slide therefore starts at the entry edge when
    // the marquee is first painted, makes one traversal, then stays parked.
    private readonly Dictionary<DomElement, long> _marqueeStartTicks = new();

    // ── Marquee script-event bridge (Task 9, checklist §11) ───────────
    // The render layer cannot call the script interpreter directly (the
    // interpreter lives with the shell), so the shell installs this hook to
    // route marquee events into JsInterpreter.FireEvent.  Invoked with
    // (element, eventName) using the DOM-0 handler spellings:
    // "onstart" (scroll begins, once per marquee epoch), "onbounce"
    // (alternate mode, each direction reversal), "onfinish" (slide mode,
    // the single traversal reaching the resting edge).
    internal static Action<DomElement, string>? MarqueeEventHook = null;

    // Alternate-mode bounce counters (each span-length of travel is one
    // turnaround) and the slide-mode completion flags, per marquee element.
    private readonly Dictionary<DomElement, long> _marqueeBounces = new();
    private readonly HashSet<DomElement> _marqueeFinished = new();

    private static void RaiseMarqueeEvent(DomElement elem, string eventName)
    {
        var hook = MarqueeEventHook;
        if (hook == null) return;
        try { hook(elem, eventName); }
        catch (Exception ex)
        {
            // A faulty shell hook must never break painting.
            Retro96.DebugLog.WriteException("Renderer.MarqueeEventHook", ex);
        }
    }

    private static SKPaint CreateFillPaint(Color c, bool antialias = true) => new()
    {
        Color = c.ToSkColor(),
        Style = SKPaintStyle.Fill,
        IsAntialias = antialias,
        BlendMode = SKBlendMode.SrcOver
    };

    private static SKPaint CreateStrokePaint(Color c, float width = 1f, bool antialias = true) => new()
    {
        Color = c.ToSkColor(),
        Style = SKPaintStyle.Stroke,
        StrokeWidth = Math.Max(1f, width),
        IsAntialias = antialias,
        BlendMode = SKBlendMode.SrcOver
    };

    private SKPaint FillPaintFor(Color c)
    {
        if (_fillPaints.TryGetValue(c, out var paint)) return paint;
        if (_fillPaints.Count > 256)
        {
            foreach (var value in _fillPaints.Values) value.Dispose();
            _fillPaints.Clear();
        }
        paint = CreateFillPaint(c);
        _fillPaints[c] = paint;
        return paint;
    }

    private SKPaint StrokePaintFor(Color c, int width = 1)
    {
        var key = (c, Math.Max(1, width));
        if (_strokePaints.TryGetValue(key, out var paint)) return paint;
        if (_strokePaints.Count > 512)
        {
            foreach (var value in _strokePaints.Values) value.Dispose();
            _strokePaints.Clear();
        }
        paint = CreateStrokePaint(c, key.Item2);
        _strokePaints[key] = paint;
        return paint;
    }

    public void Dispose()
    {
        DropBlockPictures();
        foreach (var value in _fillPaints.Values) value.Dispose();
        _fillPaints.Clear();
        foreach (var value in _strokePaints.Values) value.Dispose();
        _strokePaints.Clear();
    }

    /// <summary>Set by the canvas at 100% zoom and above; below that, aliased
    /// 1px rules could disappear altogether.</summary>
    internal static bool CrispRects;
    // Page pictures are recorded at 1x, so snapping needs the replay scale.
    internal static float DeviceScale = 1f;

    /// <summary>Animation clock seam. Null (default) means the real
    /// wall clock; tests pin it so marquee phases are deterministic and
    /// two renders of the same frame compare pixel-identical.</summary>
    internal static long? AnimationClockOverride = null;
    internal static long AnimationNow => AnimationClockOverride ?? Environment.TickCount64;

    private sealed class SkiaRenderContext : IDisposable
    {
        private const char LegacyBulletMarker = '\uE000';
        private static readonly SKSamplingOptions LinearSampling =
            new(SKFilterMode.Linear, SKMipmapMode.Linear);
        private static readonly SKSamplingOptions CubicSampling =
            new(SKCubicResampler.Mitchell);

        public SKCanvas Canvas { get; }
        private readonly GRContext? _gpuContext;

        public SkiaRenderContext(SKCanvas canvas, GRContext? gpuContext = null)
        {
            Canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
            _gpuContext = gpuContext;
        }

        public int Save() => Canvas.Save();
        public void Restore(int state) => Canvas.RestoreToCount(state);

        public void SetClip(RectangleF rect, SKClipOperation operation = SKClipOperation.Intersect)
        {
            Canvas.ClipRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), operation);
        }

        public void SetClip(Region region, SKClipOperation operation = SKClipOperation.Intersect)
        {
            if (region == null) throw new ArgumentNullException(nameof(region));
            // Aliased on purpose: two antialiased clips sharing a miter each
            // cover the diagonal partially and the background shows through.
            Canvas.ClipPath(region.Path, operation, antialias: false);
        }

        public void FillRectangle(SKPaint paint, RectangleF rect) =>
            FillRectangle(paint, rect.X, rect.Y, rect.Width, rect.Height);

        public void FillRectangle(SKPaint paint, float x, float y, float width, float height)
        {
            // Antialiasing both a background and the border over it lets the
            // background bleed through as a faint seam at fractional zoom.
            bool antialias = paint.IsAntialias;
            if (CrispRects) paint.IsAntialias = false;
            Canvas.DrawRect(SKRect.Create(x, y, width, height), paint);
            paint.IsAntialias = antialias;
        }

        public void DrawRectangle(SKPaint paint, RectangleF rect) =>
            Canvas.DrawRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), paint);

        public void DrawRectangle(SKPaint paint, float x, float y, float width, float height) =>
            Canvas.DrawRect(SKRect.Create(x, y, width, height), paint);

        public void DrawLine(SKPaint paint, float x1, float y1, float x2, float y2) =>
            Canvas.DrawLine(x1, y1, x2, y2, paint);

        public void DrawEllipse(SKPaint paint, float x, float y, float width, float height) =>
            Canvas.DrawOval(SKRect.Create(x, y, width, height), paint);

        public void FillEllipse(SKPaint paint, float x, float y, float width, float height) =>
            Canvas.DrawOval(SKRect.Create(x, y, width, height), paint);

        public void FillPolygon(SKPaint paint, PointF[] points)
        {
            if (points == null || points.Length < 3) return;
            using var builder = new SKPathBuilder();
            builder.MoveTo(points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; i++)
                builder.LineTo(points[i].X, points[i].Y);
            builder.Close();
            using var path = builder.Detach();
            Canvas.DrawPath(path, paint);
        }

        public void DrawImage(Image image, RectangleF destRect, SKSamplingOptions? sampling = null)
        {
            if (image == null || destRect.Width <= 0f || destRect.Height <= 0f) return;
            var raster = image.GetGpuImage(_gpuContext);
            Canvas.DrawImage(raster,
                SKRect.Create(destRect.X, destRect.Y, destRect.Width, destRect.Height),
                sampling ?? GetImageSampling(raster.Width, raster.Height,
                    destRect.Width, destRect.Height));
        }

        public void DrawImage(Image image, float x, float y, float width, float height,
                              SKSamplingOptions? sampling = null)
        {
            if (image == null || width <= 0f || height <= 0f) return;
            var raster = image.GetGpuImage(_gpuContext);
            Canvas.DrawImage(raster,
                SKRect.Create(x, y, width, height),
                sampling ?? GetImageSampling(raster.Width, raster.Height, width, height));
        }

        private SKSamplingOptions GetImageSampling(float sourceWidth, float sourceHeight,
                                                   float destinationWidth, float destinationHeight)
        {
            var matrix = Canvas.TotalMatrix;
            float scaleX = Math.Abs(matrix.ScaleX) * destinationWidth / Math.Max(1f, sourceWidth);
            float scaleY = Math.Abs(matrix.ScaleY) * destinationHeight / Math.Max(1f, sourceHeight);
            return scaleX > 1f || scaleY > 1f ? CubicSampling : LinearSampling;
        }

        public void DrawString(string? text, Font font, SKPaint paint, float x, float y,
                               SkiaTextOptions options)
        {
            if (string.IsNullOrEmpty(text) || font == null) return;
            float baseline = y + font.AscentPx;
            DrawSingleLine(text, font, paint, x, baseline, options.Alignment);
        }

        public void DrawString(string? text, Font font, SKPaint paint, float x, float y)
            => DrawString(text, font, paint, x, y, TypographicText);

        public void DrawString(string? text, Font font, SKPaint paint, RectangleF rect,
                               SkiaTextOptions options)
        {
            if (string.IsNullOrEmpty(text) || font == null || rect.Width <= 0f || rect.Height <= 0f)
                return;

            string line = options.ellipsis ? EllipsizeToWidth(text, font, rect.Width) : text;
            float width = font.SkFont.MeasureText(line);
            float x = options.Alignment switch
            {
                SKTextAlign.Center => rect.X + (rect.Width - width) * 0.5f,
                SKTextAlign.Right => rect.Right - width,
                _ => rect.X,
            };
            float y = rect.Y;
            if (options.verticalCenter)
                y += Math.Max(0f, (rect.Height - font.GetHeight()) * 0.5f);

            float baseline = y + font.AscentPx;
            if (options.clip)
            {
                int save = Canvas.Save();
                try
                {
                    Canvas.ClipRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height),
                        SKClipOperation.Intersect);
                    DrawSingleLine(line, font, paint, x, baseline, SKTextAlign.Left);
                }
                finally
                {
                    Canvas.RestoreToCount(save);
                }
            }
            else
            {
                DrawSingleLine(line, font, paint, x, baseline, SKTextAlign.Left);
            }
        }

        public SKSize MeasureString(string? text, Font font)
        {
            if (string.IsNullOrEmpty(text) || font == null)
                return SKSize.Empty;
            return new SKSize(font.SkFont.MeasureText(text), font.GetHeight());
        }

        public SKSize MeasureString(string? text, Font font, int maxWidth, SkiaTextOptions options) =>
            MeasureString(text, font);

        private void DrawSingleLine(string text, Font font, SKPaint paint,
                                    float x, float baseline, SKTextAlign align)
        {
            // Layout can put a line on a half pixel, which smears it over two
            // rows at 100% zoom.
            if (CrispRects) baseline = SnapToDevice(baseline);

            text = Drawing.Graphics.StripSoftHyphens(text);
            if (text.IndexOf(LegacyBulletMarker) >= 0)
            {
                DrawTextWithSpecialGlyphs(text, font, paint, x, baseline);
                return;
            }

            Canvas.DrawText(text, x, baseline, align, font.SkFont, paint);
        }

        private void DrawTextWithSpecialGlyphs(string text, Font font, SKPaint paint,
                                               float x, float baseline)
        {
            float cursor = x;
            int start = 0;
            float lineHeight = font.GetHeight();
            float bulletAdvance = Math.Max(1f, font.SkFont.MeasureText("·"));
            float diameter = Math.Max(2.5f, lineHeight * 0.22f);
            float centerY = baseline - font.AscentPx + lineHeight * 0.52f;

            for (int i = 0; i <= text.Length; i++)
            {
                if (i < text.Length && text[i] != LegacyBulletMarker)
                    continue;

                if (i > start)
                {
                    string normal = text[start..i];
                    Canvas.DrawText(normal, cursor, baseline, SKTextAlign.Left, font.SkFont, paint);
                    cursor += font.SkFont.MeasureText(normal);
                }

                if (i < text.Length)
                {
                    float left = cursor + (bulletAdvance - diameter) * 0.5f;
                    using var dot = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill,
                        Color = paint.Color,
                        BlendMode = SKBlendMode.SrcOver
                    };
                    Canvas.DrawOval(SKRect.Create(left, centerY - diameter * 0.5f,
                        diameter, diameter), dot);
                    cursor += bulletAdvance;
                    start = i + 1;
                }
            }
        }

        private static string EllipsizeToWidth(string text, Font font, float maxWidth)
        {
            if (font.SkFont.MeasureText(text) <= maxWidth) return text;
            const string ellipsis = "…";
            if (font.SkFont.MeasureText(ellipsis) > maxWidth) return string.Empty;

            string candidate = text;
            while (candidate.Length > 1)
            {
                candidate = candidate[..^1] + ellipsis;
                if (font.SkFont.MeasureText(candidate) <= maxWidth)
                    return candidate;
                candidate = candidate[..^2];
            }
            return ellipsis;
        }

        public void Dispose()
        {
            // The render context does not own the SKCanvas/SKSurface.
        }
    }

    /// <summary>Control currently held down — painted with the Win95
    /// pressed-in bevel.</summary>
    public DomElement? PressedElement { get; set; }

    // Textareas keep their scroll position as control-local state in the shell.
    // The renderer is deliberately agnostic about focus ownership, so the
    // shell supplies the current scroll offsets and whether the scrollbar is
    // visible for each control.
    public Func<DomElement, (int ScrollLine, float ScrollX, bool ShowScrollbar)>? TextareaStateResolver { get; set; }

    // Multiple-select listboxes keep their option scroll position in the shell,
    // just like textarea scrolling. This resolver keeps the renderer stateless.
    public Func<DomElement, int>? SelectScrollResolver { get; set; }

    // Single-line text inputs can acquire a control-local horizontal viewport when
    // Find navigates to text that is outside the visible portion of the field.
    // Keeping this in the renderer (rather than only moving the highlight overlay)
    // makes the actual text and the highlight share one coordinate system.
    public Func<DomElement, float>? FieldScrollResolver { get; set; }

    private readonly ResourceLoader _resourceLoader;

    /// <summary>Host-provided GPU-native embedded-content compositor. When present it
    /// paints directly into the active Skia canvas and avoids a CPU bitmap staging buffer.</summary>
    public Func<SKCanvas, DomElement, LayoutBox, bool, bool>? EmbeddedCanvasResolver { get; set; }

    /// <summary>When true, embedded/replaced content is left as a lightweight
    /// fallback in the display list and the live host paints the dynamic embed
    /// separately on the GPU canvas. This prevents a plugin frame update
    /// from invalidating the entire document display list.
    /// </summary>
    public bool SkipEmbeddedContent { get; set; }

    /// <summary>CPU bitmap fallback used only by print/export and legacy embedded providers.</summary>
    public Func<DomElement, LayoutBox, bool, Bitmap?>? EmbeddedFrameResolver { get; set; }
    public bool IsPrintRendering { get; set; }
    private string? _baseUrl;
    private float _scrollX, _scrollY;
    private float _viewportWidth, _viewportHeight;
    private bool _pageScrollTransformApplied;

    // fontCache/imageCache are accepted for shell API compatibility; the
    // per-call Render(...) arguments are the ones used for painting.
    public Renderer(FontCache fontCache, ImageCache imageCache, ResourceLoader resourceLoader)
    {
        _resourceLoader = resourceLoader ?? throw new ArgumentNullException(nameof(resourceLoader));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Entry point
    // ─────────────────────────────────────────────────────────────────────

    public Bitmap Render(LayoutBox rootBox, DomDocument document,
                          FontCache fonts, ImageCache images,
                          float viewportWidth, float viewportHeight,
                          float scrollX, float scrollY,
                          DomElement? hoveredElement,
                          bool blinkVisible,
                          bool showBoxOutlines = false,
                          DomElement? focusedElement = null,
                          float renderScale = 1f,
                          bool showFocusOutline = true)
    {
        if (rootBox == null)
            return new Bitmap(1, 1);

        _baseUrl = document?.BaseUrl?.ToAbsolute();
        _scrollX = scrollX;
        _scrollY = scrollY;
        _viewportWidth = viewportWidth;
        _viewportHeight = viewportHeight;
        _pageScrollTransformApplied = false;

        renderScale = float.IsFinite(renderScale) ? Math.Clamp(renderScale, 0.25f, 4f) : 1f;

        float docWidth = Math.Max(rootBox.Width, viewportWidth);
        float docHeight = Math.Max(rootBox.Height, viewportHeight);

        // The layout tree stays in CSS/logical pixels, while the raster surface
        // is allocated at the requested browser zoom. The old path rendered a
        // 1× page and then enlarged that bitmap on screen, which made text look
        // like a blurry MS-Paint screenshot. Rasterizing the vector/text
        // primitives directly at the final zoom keeps glyphs and rules crisp
        // while the narrower logical viewport drives real line reflow.
        int bw = Math.Max(1, (int)Math.Ceiling(docWidth * renderScale));
        int bh = Math.Max(1, (int)Math.Ceiling(docHeight * renderScale));
        if (bw > MaxSurfaceDimension) bw = MaxSurfaceDimension;
        if (bh > MaxSurfaceDimension) bh = MaxSurfaceDimension;
        if ((long)bw * bh > MaxSurfacePixels)
        {
            if (bw >= bh) bw = (int)Math.Max(1, MaxSurfacePixels / bh);
            else bh = (int)Math.Max(1, MaxSurfacePixels / bw);
        }

        var skBitmap = new SKBitmap(new SKImageInfo(
            bw, bh, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(skBitmap.Info, skBitmap.GetPixels(), skBitmap.RowBytes)
            ?? throw new InvalidOperationException("Could not create Skia raster surface.");
        using var g = new SkiaRenderContext(surface.Canvas);

        // ── Page background: fill the physical surface first, then switch to
        //    logical CSS coordinates for the whole page. This makes background
        //    images, borders, text and embedded content participate in the same
        //    crisp zoom transform rather than being resampled afterwards.
        Color pageBackground = BrowserRuntime.ResolveBackground(ResolveBodyBackgroundColor(document));
        g.FillRectangle(FillPaintFor(pageBackground), 0, 0, skBitmap.Width, skBitmap.Height);

        int zoomState = g.Save();
        if (Math.Abs(renderScale - 1f) > 0.0005f)
            g.Canvas.Scale(renderScale, renderScale);
        PaintBodyBackgroundImage(document, images, g, docWidth, docHeight);

        try
        {
            PaintDocument(g, rootBox, fonts, images, hoveredElement, blinkVisible,
                focusedElement, showFocusOutline: showFocusOutline);

            if (showBoxOutlines)
                PaintBoxOutlines(g, rootBox);
        }
        catch (Exception ex)
        {
            // One bad box used to abort the WHOLE document paint after the
            // bitmap was created — the shell then saw Render throw, nulled
            // its bitmap, and the page came out completely blank.  Draw a
            // visible notice and keep the partially-painted bitmap instead.
            Retro96.DebugLog.WriteException("Renderer.Render/PaintBox", ex);
            using var errFont = new Font(FontFamily.GenericSansSerif, 11f, FontStyle.Regular,
                GraphicsUnit.Pixel);
            using var errBrush = CreateFillPaint(Color.FromArgb(0x80, 0x00, 0x00));
            g.DrawString(
                $"Rendering stopped part-way: {ex.Message}",
                errFont, errBrush, 8f, Math.Max(8f, skBitmap.Height - 24f), TypographicText);
        }

        g.Restore(zoomState);
        g.Canvas.Flush();
        return new Bitmap(skBitmap);
    }

    /// <summary>
    /// Paints a document directly into the caller's Skia canvas. The caller may
    /// supply a GPU-backed SKCanvas (SKGLControl) or a raster canvas for export.
    /// No intermediate page bitmap is allocated by this path.
    /// </summary>
    public void RenderToCanvas(SKCanvas canvas, LayoutBox rootBox, DomDocument document,
                               FontCache fonts, ImageCache images,
                               float viewportWidth, float viewportHeight,
                               float scrollX, float scrollY,
                               DomElement? hoveredElement,
                               bool blinkVisible,
                               bool showBoxOutlines = false,
                               DomElement? focusedElement = null,
                               float renderScale = 1f,
                               bool clearBackground = true,
                               GRContext? gpuContext = null,
                               bool skipAnimatedContent = false,
                               bool skipAnimatedImages = false,
                               bool skipFixedPositioned = false,
                               bool showFocusOutline = true)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(rootBox);
        ArgumentNullException.ThrowIfNull(document);

        _baseUrl = document.BaseUrl?.ToAbsolute();
        _scrollX = float.IsFinite(scrollX) ? Math.Max(0f, scrollX) : 0f;
        _scrollY = float.IsFinite(scrollY) ? Math.Max(0f, scrollY) : 0f;
        _viewportWidth = Math.Max(1f, viewportWidth);
        _viewportHeight = Math.Max(1f, viewportHeight);
        renderScale = float.IsFinite(renderScale) ? Math.Clamp(renderScale, 0.25f, 4f) : 1f;
        bool previousPageScrollTransform = _pageScrollTransformApplied;
        _pageScrollTransformApplied = true;

        float docWidth = Math.Max(rootBox.Width, _viewportWidth);
        float docHeight = Math.Max(rootBox.Height, _viewportHeight);
        Color pageBackground = BrowserRuntime.ResolveBackground(ResolveBodyBackgroundColor(document));

        int state = canvas.Save();
        try
        {
            if (Math.Abs(renderScale - 1f) > 0.0005f)
                canvas.Scale(renderScale, renderScale);

            canvas.ClipRect(SKRect.Create(0f, 0f, _viewportWidth, _viewportHeight), SKClipOperation.Intersect);
            if (clearBackground)
                canvas.DrawRect(SKRect.Create(0f, 0f, _viewportWidth, _viewportHeight), FillPaintFor(pageBackground));

            using var g = new SkiaRenderContext(canvas, gpuContext);
            canvas.Save();
            try
            {
                canvas.Translate(-_scrollX, -_scrollY);
                PaintBodyBackgroundImage(document, images, g, docWidth, docHeight);
                PaintDocument(g, rootBox, fonts, images, hoveredElement, blinkVisible, focusedElement,
                    skipAnimatedContent, skipAnimatedImages, skipFixedPositioned,
                    showFocusOutline);
                if (showBoxOutlines)
                    PaintBoxOutlines(g, rootBox);
            }
            finally
            {
                canvas.Restore();
            }
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("Renderer.RenderToCanvas/PaintBox", ex);
            using var errFont = new Font(FontFamily.GenericSansSerif, 11f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var errBrush = CreateFillPaint(Color.FromArgb(0x80, 0x00, 0x00));
            float errorY = Math.Max(8f, _scrollY + _viewportHeight - errFont.GetHeight() - 8f);
            using var errorContext = new SkiaRenderContext(canvas, gpuContext);
            errorContext.DrawString($"Rendering stopped part-way: {ex.Message}", errFont, errBrush,
                _scrollX + 8f, errorY, TypographicText);
        }
        finally
        {
            canvas.RestoreToCount(state);
            _pageScrollTransformApplied = previousPageScrollTransform;
        }
    }

    /// <summary>
    /// Paints fixed-positioned subtrees over the scrolled page layer. The
    /// caller has already applied the page scroll translation; this method
    /// cancels it so fixed boxes remain at their viewport-relative layout
    /// coordinates.
    /// </summary>
    public void RenderFixedToCanvas(SKCanvas canvas, LayoutBox rootBox, DomDocument document,
                                    FontCache fonts, ImageCache images,
                                    float viewportWidth, float viewportHeight,
                                    float scrollX, float scrollY,
                                    DomElement? hoveredElement, bool blinkVisible,
                                    DomElement? focusedElement = null,
                                    GRContext? gpuContext = null,
                                    IReadOnlyList<LayoutBox>? fixedBoxes = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(rootBox);
        ArgumentNullException.ThrowIfNull(document);

        string? previousBaseUrl = _baseUrl;
        float previousScrollX = _scrollX;
        float previousScrollY = _scrollY;
        float previousViewportWidth = _viewportWidth;
        float previousViewportHeight = _viewportHeight;
        _baseUrl = document.BaseUrl?.ToAbsolute();
        _scrollX = 0f;
        _scrollY = 0f;
        _viewportWidth = Math.Max(1f, viewportWidth);
        _viewportHeight = Math.Max(1f, viewportHeight);

        int state = canvas.Save();
        try
        {
            canvas.Translate(
                float.IsFinite(scrollX) ? Math.Max(0f, scrollX) : 0f,
                float.IsFinite(scrollY) ? Math.Max(0f, scrollY) : 0f);
            using var g = new SkiaRenderContext(canvas, gpuContext);
            // Layout floors the CSS viewport to whole pixels but painting does
            // not, so at fractional zoom bottom/right anchored boxes fall short.
            float slackX = _viewportWidth - rootBox.ViewportWidth;
            float slackY = _viewportHeight - rootBox.ViewportHeight;
            if (slackX is not (> 0f and < 1f)) slackX = 0f;
            if (slackY is not (> 0f and < 1f)) slackY = 0f;

            foreach (var box in fixedBoxes ?? TopLevelFixedBoxes(rootBox))
            {
                var style = box.Element?.Style;
                bool anchoredRight = (style?.Right ?? style?.RightPercent) != null &&
                    (style?.Left ?? style?.LeftPercent) == null;
                bool anchoredBottom = (style?.Bottom ?? style?.BottomPercent) != null &&
                    (style?.Top ?? style?.TopPercent) == null;

                int boxState = canvas.Save();
                canvas.Translate(anchoredRight ? slackX : 0f, anchoredBottom ? slackY : 0f);
                PaintBox(g, box, fonts, images, hoveredElement, blinkVisible, focusedElement);
                canvas.RestoreToCount(boxState);
            }
        }
        finally
        {
            canvas.RestoreToCount(state);
            _baseUrl = previousBaseUrl;
            _scrollX = previousScrollX;
            _scrollY = previousScrollY;
            _viewportWidth = previousViewportWidth;
            _viewportHeight = previousViewportHeight;
        }
    }

    private static IEnumerable<LayoutBox> TopLevelFixedBoxes(LayoutBox root)
    {
        foreach (var child in PaintOrder(root))
        {
            if (IsFixedPrincipalBox(child))
            {
                yield return child;
                continue;
            }

            foreach (var nested in TopLevelFixedBoxes(child))
                yield return nested;
        }
    }

    internal static List<LayoutBox> CollectTopLevelFixedBoxes(LayoutBox root) =>
        TopLevelFixedBoxes(root).ToList();

    private static bool IsFixedPrincipalBox(LayoutBox box) =>
        box.Element is { } element &&
        element.Style?.Position == PositionValue.Fixed &&
        ReferenceEquals(element.LayoutBox, box);

    /// <summary>GPU-local render helper for a frame's content viewport.</summary>
    internal void RenderLocalToCanvas(SKCanvas canvas, LayoutBox rootBox, DomDocument document,
                                      FontCache fonts, ImageCache images,
                                      float viewportWidth, float viewportHeight,
                                      float scrollX, float scrollY,
                                      DomElement? hoveredElement, bool blinkVisible,
                                      DomElement? focusedElement = null,
                                      bool showBoxOutlines = false)
    {
        RenderToCanvas(canvas, rootBox, document, fonts, images,
            viewportWidth, viewportHeight, scrollX, scrollY,
            hoveredElement, blinkVisible, showBoxOutlines, focusedElement,
            renderScale: 1f, clearBackground: true);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Body background
    // ─────────────────────────────────────────────────────────────────────

    private static Color ResolveBodyBackgroundColor(DomDocument? doc)
    {
        var source = ResolveCanvasBackgroundElement(doc);
        return source == null ? Color.White : ResolveElementBackgroundColor(source);
    }

    private void PaintBodyBackgroundImage(DomDocument? doc,
        ImageCache images, SkiaRenderContext g, float w, float h)
    {
        if (BrowserRuntime.Settings.BackgroundMode == BackgroundMode.Force) return;

        var source = ResolveCanvasBackgroundElement(doc);
        if (source == null) return;

        // Gradients need no download, so the image setting does not apply.
        if (source.Style != null)
            GradientPainter.Paint(g.Canvas, SKRect.Create(0, 0, w, h), source.Style);
        if (!BrowserRuntime.ImagesEnabled) return;

        string? bgAttr = source.GetAttr("background");
        string? bgImg = !string.IsNullOrEmpty(bgAttr) ? bgAttr
            : ParseCssUrl(source.Style?.BackgroundImage);
        if (string.IsNullOrEmpty(bgImg)) return;

        try
        {
            string absolute = ImageCache.ResolveUrl(bgImg, _baseUrl);
            var task = images.GetAsync(absolute, _resourceLoader, default);
            if (images.IsBroken(absolute) || !task.IsCompletedSuccessfully)
                return;
            var decoded = task.Result;
            if (decoded == null || decoded.Frames.Count <= 0)
                return;
            var frame = images.GetCurrentFrame(absolute) ?? decoded.Frames[0];
            if (frame.Width <= 0 || frame.Height <= 0) return;

            var style = source.Style?.Clone() ?? new ComputedStyle();
            style.BackgroundImage = bgImg;
            if (string.IsNullOrEmpty(source.Style?.BackgroundImage))
                style.BackgroundRepeat = BackgroundRepeat.Repeat;
            PaintBackgroundImage(g, new RectangleF(0, 0, w, h), frame, style);
        }
        catch { }
    }

    private static DomElement? ResolveCanvasBackgroundElement(DomDocument? doc)
    {
        if (doc == null) return null;

        var root = doc.ElementDescendants().FirstOrDefault(element => element.TagName == "html");
        bool rootHasBackground = root is not null &&
            (!string.IsNullOrEmpty(root.GetAttr("background")) ||
             root.Style is { } rootStyle &&
             ((rootStyle.OwnBackground &&
               rootStyle.BackgroundColor != Color.Transparent &&
              rootStyle.BackgroundColor != Color.Empty ||
              !string.IsNullOrEmpty(rootStyle.BackgroundImage) &&
              rootStyle.BackgroundImage != "none" ||
              rootStyle.BackgroundGradient != null)));
        if (rootHasBackground)
            return root;

        return doc.ElementDescendants().FirstOrDefault(element => element.TagName == "body")
            ?? root;
    }

    private static Color ResolveElementBackgroundColor(DomElement element)
    {
        string? colorAttribute = element.Style?.OwnBackground == true ? null : element.GetAttr("bgcolor");
        if (!string.IsNullOrEmpty(colorAttribute))
        {
            Color parsed = ParseHtmlColor(colorAttribute);
            if (parsed != Color.Empty) return parsed;
        }

        var color = element.Style?.BackgroundColor ?? Color.Transparent;
        return color == Color.Transparent || color == Color.Empty
            ? Color.White
            : color;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Box painting
    // ─────────────────────────────────────────────────────────────────────

    private static bool IsSameOrAncestor(DomElement candidate, DomElement? stateElement)
    {
        for (DomNode? node = stateElement; node != null; node = node.Parent)
            if (ReferenceEquals(node, candidate)) return true;
        return false;
    }

    private static bool IsPositionedBox(LayoutBox box)
    {
        var style = box.Element?.Style;
        return style?.Position is PositionValue.Absolute or PositionValue.Fixed or PositionValue.Relative &&
               (box.Element == null || ReferenceEquals(box.Element.LayoutBox, box));
    }

    private static bool EstablishesStackingContext(LayoutBox box, bool isRoot)
    {
        if (isRoot) return true;
        var style = box.Element?.Style;
        if (style == null || !IsPositionedBox(box))
            return false;
        return !style.ZIndexAuto;
    }

    private static IEnumerable<LayoutBox> PaintOrder(LayoutBox box)
    {
        var children = box.Children;
        if (children.Count < 2)
            return children;

        static int InFlowPhase(LayoutBox child)
        {
            if (!IsPositionedBox(child))
                return 0;
            int z = child.Element?.Style?.ZIndex ?? 0;
            if (z < 0) return -1;
            if (z == 0) return 1;
            return 2;
        }

        bool alreadyOrdered = true;
        int prevPhase = InFlowPhase(children[0]);
        int prevZ = IsPositionedBox(children[0]) ? (children[0].Element?.Style?.ZIndex ?? 0) : 0;
        for (int i = 1; i < children.Count; i++)
        {
            int phase = InFlowPhase(children[i]);
            int z = IsPositionedBox(children[i]) ? (children[i].Element?.Style?.ZIndex ?? 0) : 0;
            if (phase < prevPhase || (phase == prevPhase && z < prevZ))
            {
                alreadyOrdered = false;
                break;
            }
            prevPhase = phase;
            prevZ = z;
        }

        if (alreadyOrdered)
            return children;

        return children.Select((child, index) => (child, index))
            .OrderBy(p => InFlowPhase(p.child))
            .ThenBy(p => IsPositionedBox(p.child) ? (p.child.Element?.Style?.ZIndex ?? 0) : 0)
            .ThenBy(p => p.index)
            .Select(p => p.child);
    }

    private static void CollectStackingContextParticipants(
        LayoutBox contextRoot,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> negative,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> zero,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> positive)
    {
        int order = 0;
        void Walk(LayoutBox current)
        {
            foreach (var child in current.Children)
            {
                int myOrder = order++;
                if (IsPositionedBox(child))
                {
                    int z = child.Element?.Style?.ZIndex ?? 0;
                    if (z < 0)
                        negative.Add((child, z, myOrder));
                    else if (z > 0)
                        positive.Add((child, z, myOrder));
                    else
                        zero.Add((child, z, myOrder));

                    if (EstablishesStackingContext(child, isRoot: false))
                        continue;
                }

                Walk(child);
            }
        }

        Walk(contextRoot);
    }

    // ── chunked painting (RETRO96_COMPOSITE_LAYERS) ───────────────────
    // The compositor splits the root stacking context's paint output into
    // reusable per-participant chunks. The two entry points below paint
    // exactly what the monolithic PaintDocument paints, but scoped:
    //
    //   RecordBaseChunk         the root context's own paint + in-flow
    //                           content + negative-z participants
    //   RecordParticipantChunk  one positioned participant, with the same
    //                           overflow-ancestor clip the monolithic pass
    //                           applies

    /// <summary>Collects the ROOT stacking context's participants — the
    /// same walk PaintStackingContext performs, exposed for the
    /// compositor's chunk decomposition.</summary>
    internal static void CollectRootStackingParticipants(
        LayoutBox root,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> negative,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> zero,
        List<(LayoutBox Box, int ZIndex, int TreeOrder)> positive) =>
        CollectStackingContextParticipants(root, negative, zero, positive);

    /// <summary>True when this box's element is inside a marquee or blink
    /// subtree — those boxes replay in the animated pass, after any
    /// promoted layer would blit, so they block layer promotion.</summary>
    internal static bool BoxIsAnimatedSubtree(LayoutBox box) =>
        IsAnimatedSubtree(box.Element);

    /// <summary>Paints the root stacking context's own output — the canvas
    /// background, the root box with its in-flow descendants, its negative-z
    /// participants and the deferred overflow text — leaving the
    /// zero/positive positioned participants unpainted so the compositor can
    /// slot them in separately, in the same order.</summary>
    internal void RecordBaseChunk(SKCanvas canvas, LayoutBox rootBox, DomDocument document,
        FontCache fonts, ImageCache images,
        float viewportWidth, float viewportHeight,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement,
        bool skipAnimatedContent = true, bool skipAnimatedImages = true,
        bool skipFixedPositioned = true)
    {
        if (!KeepBlockPictures)
            DropBlockPictures();
        KeepBlockPictures = false;
        var previousBlocks = _blockPictures;
        _blockPictures = new Dictionary<LayoutBox, BlockPicture>();

        _baseUrl = document.BaseUrl?.ToAbsolute();
        _scrollX = 0f;
        _scrollY = 0f;
        _viewportWidth = Math.Max(1f, viewportWidth);
        _viewportHeight = Math.Max(1f, viewportHeight);
        _pageScrollTransformApplied = false;
        _cullBounds.Clear();

        PruneMarqueeState(rootBox);
        var previousDeferred = _deferredStackedBoxes;
        var previousPass = _paintingDeferredStackingEntry;
        var previousOverflowText = _deferredOverflowTextBoxes;
        HashSet<LayoutBox> overflowText;
        using (Retro96.DebugLog.Time("rec-collect-overflow"))
            overflowText = CollectOverflowTextBoxes(rootBox, blinkVisible,
                skipAnimatedContent, skipFixedPositioned);
        try
        {
            _reusableBlocks = previousBlocks;
            _deferredStackedBoxes = new HashSet<LayoutBox>();
            _deferredOverflowTextBoxes = overflowText;

            // Same participant collection as PaintStackingContext, but the
            // zero/positive participants are painted by their own chunks:
            // hold them back from the base chunk.
            var negative = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
            var zero = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
            var positive = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
            CollectStackingContextParticipants(rootBox, negative, zero, positive);
            // ALL participants are held back from the in-flow walk: negative
            // ones paint through the negativeParticipants slot inside
            // PaintBoxCore, zero/positive ones through their own chunks —
            // exactly the deferral PaintStackingContext performs.
            foreach (var item in negative) _deferredStackedBoxes.Add(item.Box);
            foreach (var item in zero) _deferredStackedBoxes.Add(item.Box);
            foreach (var item in positive) _deferredStackedBoxes.Add(item.Box);

            // The monolithic RenderToCanvas paints the canvas background and
            // the body background image BEFORE the document; the base chunk
            // owns both (page background + root context paint).
            float docWidth = Math.Max(rootBox.Width, _viewportWidth);
            float docHeight = Math.Max(rootBox.Height, _viewportHeight);
            Color pageBackground = BrowserRuntime.ResolveBackground(
                ResolveBodyBackgroundColor(document));
            canvas.DrawRect(SKRect.Create(0f, 0f, docWidth, docHeight),
                FillPaintFor(pageBackground));
            using var g = new SkiaRenderContext(canvas);
            PaintBodyBackgroundImage(document, images, g, docWidth, docHeight);
            using (Retro96.DebugLog.Time("rec-paint-boxes"))
                PaintBoxWithClipAndFixed(g, rootBox, fonts, images, hoveredElement, blinkVisible,
                    focusedElement, skipAnimatedContent: skipAnimatedContent,
                    skipAnimatedImages: skipAnimatedImages,
                    skipFixedPositioned: skipFixedPositioned, negativeParticipants: negative);

            // The walk above skips held-back overflow text; paint it now, as
            // PaintStackingContext does, or those words never appear.
            foreach (var box in overflowText)
                PaintContent(g, box, fonts, images, hoveredElement, focusedElement);
        }
        finally
        {
            // Whatever was not carried over belongs to a box that is gone.
            foreach (var stale in previousBlocks.Values)
                stale.Picture.Dispose();
            _reusableBlocks = null;
            _deferredStackedBoxes = previousDeferred;
            _paintingDeferredStackingEntry = previousPass;
            _deferredOverflowTextBoxes = previousOverflowText;
        }
    }

    /// <summary>Paints one positioned stacking participant with the same
    /// clip treatment the monolithic pass applies (PaintStackingParticipant:
    /// overflow-ancestor clips, transition/filter layers, fixed handling).</summary>
    internal void RecordParticipantChunk(SKCanvas canvas, LayoutBox box, DomDocument document,
        FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement,
        float viewportWidth = 0f, float viewportHeight = 0f,
        bool skipAnimatedContent = false, bool skipAnimatedImages = false,
        bool skipFixedPositioned = false)
    {
        if (skipFixedPositioned && HasFixedPositionedAncestor(box)) return;

        _baseUrl = document.BaseUrl?.ToAbsolute();
        if (viewportWidth > 0f) _viewportWidth = viewportWidth;
        if (viewportHeight > 0f) _viewportHeight = viewportHeight;

        using var g = new SkiaRenderContext(canvas);
        var previous = _paintingDeferredStackingEntry;
        _paintingDeferredStackingEntry = box;
        int clipState = g.Save();
        try
        {
            ClipToOverflowAncestors(g, box);
            PaintBox(g, box, fonts, images, hoveredElement, blinkVisible, focusedElement,
                skipAnimatedContent: skipAnimatedContent,
                skipAnimatedImages: skipAnimatedImages,
                skipFixedPositioned: skipFixedPositioned);
        }
        finally
        {
            g.Restore(clipState);
            _paintingDeferredStackingEntry = previous;
        }
    }

    /// <summary>Compositor debug overlay: outlines a chunk/layer bounds.</summary>
    internal static void DrawCompositorDebugOutline(SKCanvas canvas, SKRect bounds,
        SKColor color, string label)
    {
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = false,
        };
        canvas.DrawRect(bounds, paint);
        using var text = new SKPaint { Color = color, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 9);
        canvas.DrawText(label, bounds.Left, Math.Max(10f, bounds.Top - 2f),
            SKTextAlign.Left, font, text);
    }

    private void PaintDocument(SkiaRenderContext g, LayoutBox rootBox, FontCache fonts,
                               ImageCache images, DomElement? hoveredElement,
                               bool blinkVisible, DomElement? focusedElement = null,
                               bool skipAnimatedContent = false, bool skipAnimatedImages = false,
                               bool skipFixedPositioned = false,
                               bool showFocusOutline = true)
    {
                               PruneMarqueeState(rootBox);
        var previousDeferred = _deferredStackedBoxes;
        var previousPass = _paintingDeferredStackingEntry;
        var previousOverflowText = _deferredOverflowTextBoxes;
        HashSet<LayoutBox> overflowText;
        using (Retro96.DebugLog.Time("paint-collect-overflow"))
            overflowText = CollectOverflowTextBoxes(rootBox, blinkVisible,
                skipAnimatedContent, skipFixedPositioned);
        try
        {
            _deferredStackedBoxes = new HashSet<LayoutBox>();
            _deferredOverflowTextBoxes = overflowText;

            using (Retro96.DebugLog.Time("paint-boxes"))
                PaintStackingContext(g, rootBox, isRoot: true, fonts, images, hoveredElement,
                    blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                    skipFixedPositioned);

            if (showFocusOutline)
                PaintFocusedElementOutline(g, rootBox, focusedElement);
        }
        finally
        {
            _deferredStackedBoxes = previousDeferred;
            _paintingDeferredStackingEntry = previousPass;
            _deferredOverflowTextBoxes = previousOverflowText;
        }
    }

    private void PaintStackingContext(SkiaRenderContext g, LayoutBox contextRoot, bool isRoot,
                                      FontCache fonts, ImageCache images,
                                      DomElement? hoveredElement, bool blinkVisible,
                                      DomElement? focusedElement, bool skipAnimatedContent,
                                      bool skipAnimatedImages, bool skipFixedPositioned)
    {
        var negative = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var zero = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var positive = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        CollectStackingContextParticipants(contextRoot, negative, zero, positive);

        if (_deferredStackedBoxes != null)
        {
            foreach (var item in negative) _deferredStackedBoxes.Add(item.Box);
            foreach (var item in zero) _deferredStackedBoxes.Add(item.Box);
            foreach (var item in positive) _deferredStackedBoxes.Add(item.Box);
        }

        PaintBoxWithClipAndFixed(g, contextRoot, fonts, images, hoveredElement, blinkVisible,
            focusedElement, skipAnimatedContent, skipAnimatedImages, skipFixedPositioned,
            negativeParticipants: negative);

        // Held-back overflow text is still in-flow: it goes under positioned layers.
        if (isRoot && _deferredOverflowTextBoxes != null)
            foreach (var box in _deferredOverflowTextBoxes)
                PaintContent(g, box, fonts, images, hoveredElement, focusedElement);

        foreach (var item in zero.OrderBy(x => x.TreeOrder))
            PaintStackingParticipant(g, item.Box, fonts, images, hoveredElement,
                blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                skipFixedPositioned);

        foreach (var item in positive.OrderBy(x => x.ZIndex).ThenBy(x => x.TreeOrder))
            PaintStackingParticipant(g, item.Box, fonts, images, hoveredElement,
                blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                skipFixedPositioned);
    }

    private void PaintStackingParticipant(
        SkiaRenderContext g, LayoutBox box, FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement,
        bool skipAnimatedContent, bool skipAnimatedImages, bool skipFixedPositioned)
    {
        // Positioned descendants of a fixed box are collected as participants in
        // their own right, so skipping only the fixed box would leave them behind.
        if (skipFixedPositioned && HasFixedPositionedAncestor(box)) return;

        var previous = _paintingDeferredStackingEntry;
        _paintingDeferredStackingEntry = box;
        int clipState = g.Save();
        try
        {
            ClipToOverflowAncestors(g, box);
            PaintBox(g, box, fonts, images, hoveredElement, blinkVisible,
                focusedElement, skipAnimatedContent, skipAnimatedImages,
                skipFixedPositioned);
        }
        finally
        {
            g.Restore(clipState);
            _paintingDeferredStackingEntry = previous;
        }
    }

    // An absolute box escapes clips below its containing block, so those
    // ancestors are skipped. Body/html overflow belongs to the viewport.
    private static void ClipToOverflowAncestors(SkiaRenderContext g, LayoutBox box)
    {
        var position = box.Element?.Style?.Position;
        if (position == PositionValue.Fixed) return;
        bool escaping = position == PositionValue.Absolute;

        for (var p = box.Parent; p != null; p = p.Parent)
        {
            if (p.Element is not { Style: { } style } element ||
                !ReferenceEquals(element.LayoutBox, p))
                continue;
            if (escaping && style.Position == PositionValue.Static)
                continue;

            if (style.Overflow != OverflowValue.Visible &&
                element.TagName is not ("body" or "html"))
                g.SetClip(p.PaddingRect, SKClipOperation.Intersect);

            if (style.Position == PositionValue.Fixed) return;
            escaping = style.Position == PositionValue.Absolute;
        }
    }

    private void PruneMarqueeState(LayoutBox rootBox)
    {
        var active = rootBox.Descendants()
            .Select(box => box.Element)
            .Where(element => element?.TagName == "marquee")
            .ToHashSet();
        if (rootBox.Element?.TagName == "marquee")
            active.Add(rootBox.Element);

        foreach (var element in _marqueeStartTicks.Keys
                     .Where(element => !active.Contains(element)).ToArray())
        {
            _marqueeStartTicks.Remove(element);
            _marqueeBounces.Remove(element);
            _marqueeFinished.Remove(element);
        }
    }

    private static HashSet<LayoutBox> CollectOverflowTextBoxes(
        LayoutBox rootBox, bool blinkVisible, bool skipAnimatedContent,
        bool skipFixedPositioned)
    {
        var deferred = new HashSet<LayoutBox>();
        var paintOrders = new Dictionary<LayoutBox, SiblingPaintOrder>();
        foreach (var box in rootBox.Descendants())
        {
            if (string.IsNullOrEmpty(box.TextRun) || box.Width <= 0f || box.Height <= 0f ||
                box.Element?.Style is not { Position: PositionValue.Static } ||
                !blinkVisible && InsideBlink(box.Element))
                continue;

            var textRect = box.ContentRect;
            bool escapesVisibleOverflow = false;
            var ownStyle = box.StyleOverride ?? box.Element?.Style;
            bool clippedOrStacked = ownStyle != null &&
                (ownStyle.Overflow != OverflowValue.Visible || ownStyle.Clip != null ||
                 ownStyle.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse);
            for (var ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                var style = ancestor.Element?.Style ?? ancestor.StyleOverride;
                if (style != null &&
                    (style.Overflow != OverflowValue.Visible ||
                     style.Clip != null ||
                     style.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse ||
                     style.Position is PositionValue.Absolute or PositionValue.Fixed or PositionValue.Relative))
                {
                    clippedOrStacked = true;
                    break;
                }

                if (ancestor.Element?.Style is { Overflow: OverflowValue.Visible } &&
                    textRect.Bottom > ancestor.BorderRect.Bottom + 0.5f)
                    escapesVisibleOverflow = true;
            }

            if (clippedOrStacked || !escapesVisibleOverflow ||
                HasAnimatedAncestor(box) && skipAnimatedContent ||
                skipFixedPositioned && HasFixedPositionedAncestor(box) ||
                !PaintsOverLaterSibling(box, textRect, paintOrders))
                continue;

            deferred.Add(box);
        }

        return deferred;
    }

    private sealed record SiblingPaintOrder(
        Dictionary<LayoutBox, int> Positions,
        List<(int Position, RectangleF Rect)> Backgrounds);

    private static SiblingPaintOrder BuildSiblingPaintOrder(LayoutBox parent)
    {
        var positions = new Dictionary<LayoutBox, int>();
        var backgrounds = new List<(int Position, RectangleF Rect)>();
        int position = 0;
        foreach (var child in PaintOrder(parent))
        {
            positions.TryAdd(child, position);
            var style = child.Element?.Style ?? child.StyleOverride;
            if (style != null &&
                (style.BackgroundColor.A != 0 || !string.IsNullOrEmpty(style.BackgroundImage) ||
                 style.BackgroundGradient != null))
                backgrounds.Add((position, child.BorderRect));
            position++;
        }
        return new SiblingPaintOrder(positions, backgrounds);
    }

    // The cache matters: a long table asks about the same parents thousands of times.
    private static bool PaintsOverLaterSibling(
        LayoutBox box, RectangleF textRect, Dictionary<LayoutBox, SiblingPaintOrder> paintOrders)
    {
        var branch = box;
        for (var parent = box.Parent; parent != null; branch = parent, parent = parent.Parent)
        {
            if (!paintOrders.TryGetValue(parent, out var order))
                paintOrders[parent] = order = BuildSiblingPaintOrder(parent);
            int branchPosition = order.Positions.GetValueOrDefault(branch, -1);
            for (int i = order.Backgrounds.Count - 1;
                 i >= 0 && order.Backgrounds[i].Position > branchPosition; i--)
            {
                if (Intersects(textRect, order.Backgrounds[i].Rect))
                    return true;
            }
        }

        return false;
    }

    private static bool Intersects(RectangleF first, RectangleF second) =>
        first.Left < second.Right && first.Right > second.Left &&
        first.Top < second.Bottom && first.Bottom > second.Top;

    private static bool HasAnimatedAncestor(LayoutBox box)
    {
        for (var current = box.Element; current != null; current = current.Parent as DomElement)
            if (IsAnimatedSubtree(current))
                return true;
        return false;
    }

    internal static bool HasFixedPositionedAncestor(LayoutBox box)
    {
        for (var current = box; current != null; current = current.Parent)
            if (IsFixedPrincipalBox(current))
                return true;
        return false;
    }

    private void PaintBox(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                          ImageCache images, DomElement? hoveredElement,
                          bool blinkVisible, DomElement? focusedElement = null,
                          bool skipAnimatedContent = false, bool skipAnimatedImages = false,
                          bool skipFixedPositioned = false)
    {
        if (box == null) return;
        if (_deferredStackedBoxes?.Contains(box) == true &&
            !ReferenceEquals(box, _paintingDeferredStackingEntry))
            return;

        if (EstablishesStackingContext(box, isRoot: false))
        {
            PaintStackingContext(g, box, isRoot: false, fonts, images, hoveredElement,
                blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                skipFixedPositioned);
            return;
        }

        PaintBoxWithClipAndFixed(g, box, fonts, images, hoveredElement, blinkVisible,
            focusedElement, skipAnimatedContent, skipAnimatedImages, skipFixedPositioned,
            negativeParticipants: null);
    }

    private void PaintBoxWithClipAndFixed(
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
            return;

        // blendTrans/revealTrans in flight: fade the subtree by progress.
        // Completed transitions paint normally (progress >= 1 -> skipped).
        if (style != null && style.TransitionDuration > 0f &&
            box.Element != null && box.Element.OwnerDocument() is { } trDoc)
        {
            float trProgress = ComputeTransitionProgress(trDoc, box.Element,
                style.TransitionDuration);
            if (trProgress >= 0f && trProgress < 1f)
            {
                int trState = g.Save();
                var trBounds = SKRect.Create(box.BorderRect.X, box.BorderRect.Y,
                    box.BorderRect.Width, box.BorderRect.Height);
                using var trPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, (byte)(255 * EaseInOut(trProgress))),
                };
                g.Canvas.SaveLayer(trBounds, trPaint);
                try
                {
                    PaintBoxWithClipAndFixedInner(g, box, fonts, images, hoveredElement,
                        blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                        skipFixedPositioned, negativeParticipants);
                }
                finally
                {
                    g.Canvas.RestoreToCount(trState);
                }
                return;
            }
        }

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
            return;
        int fixedState = fixedPosition ? g.Save() : 0;
        try
        {
            if (fixedPosition)
                g.Canvas.Translate(_scrollX, _scrollY);

            if (style?.Position is not (PositionValue.Absolute or PositionValue.Fixed) ||
                style.Clip is not { } clip)
            {
                PaintBoxCore(g, box, fonts, images, hoveredElement, blinkVisible,
                    focusedElement, skipAnimatedContent, skipAnimatedImages,
                    skipFixedPositioned, negativeParticipants);
                return;
            }

            var bounds = box.BorderRect;
            float left = clip.Left ?? 0f;
            float top = clip.Top ?? 0f;
            float right = clip.Right ?? bounds.Width;
            float bottom = clip.Bottom ?? bounds.Height;
            int clipState = g.Save();
            try
            {
                g.SetClip(new RectangleF(
                    bounds.X + left, bounds.Y + top,
                    Math.Max(0f, right - left), Math.Max(0f, bottom - top)));
                PaintBoxCore(g, box, fonts, images, hoveredElement, blinkVisible,
                    focusedElement, skipAnimatedContent, skipAnimatedImages,
                    skipFixedPositioned, negativeParticipants);
            }
            finally
            {
                g.Restore(clipState);
            }
        }
        finally
        {
            if (fixedPosition)
                g.Restore(fixedState);
        }
    }

    // Slack around a recorded block so overhanging ink isn't clipped.
    private const float BlockRecordMargin = 128f;

    private sealed record BlockPicture(SKPicture Picture, float X, float Y, long Key);

    private Dictionary<LayoutBox, BlockPicture> _blockPictures = new();
    // Last recording's pictures, only set while the base chunk is being recorded.
    private Dictionary<LayoutBox, BlockPicture>? _reusableBlocks;

    /// <summary>Set before a base-chunk recording that follows an incremental
    /// layout. Any other recording starts from nothing, because a repaint can
    /// change pixels without changing anything the block key sees.</summary>
    internal bool KeepBlockPictures { get; set; }

    /// <summary>Pixels per CSS pixel, so a moved picture stays on the grid.</summary>
    internal float BlockSnapScale { get; set; } = 1f;

    internal void DropBlockPictures()
    {
        foreach (var block in _blockPictures.Values)
            block.Picture.Dispose();
        _blockPictures.Clear();
        KeepBlockPictures = false;
    }

    /// <summary>Drops only the pictures that reach into a repainted area and
    /// lets the next recording reuse the rest.</summary>
    internal void DropBlockPictures(IReadOnlyList<RectangleF> repainted)
    {
        foreach (var (box, block) in _blockPictures.ToArray())
        {
            // Box by box: one rectangle around the whole subtree can stretch
            // to the top of the page and drop blocks nowhere near the repaint.
            if (!box.Descendants().Prepend(box).Any(Repainted))
                continue;
            block.Picture.Dispose();
            _blockPictures.Remove(box);
        }
        KeepBlockPictures = true;

        bool Repainted(LayoutBox current)
        {
            var bounds = current.BorderRect;
            bounds.Inflate(8f, 8f);
            return repainted.Any(area => area.IntersectsWith(bounds));
        }
    }

    private bool TryPaintCachedBlock(SkiaRenderContext g, LayoutBox block, FontCache fonts,
        ImageCache images, DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement, bool skipAnimatedContent, bool skipAnimatedImages,
        bool skipFixedPositioned)
    {
        if (BlockKey(block, images, hoveredElement, focusedElement) is not { } key)
            return false;

        float dx = 0f, dy = 0f;
        BlockPicture? cached = null;
        if (_reusableBlocks!.Remove(block, out var previous))
        {
            dx = block.X - previous.X;
            dy = block.Y - previous.Y;
            if (previous.Key == key && OnPixelGrid(dx) && OnPixelGrid(dy))
                cached = previous;
            else
                previous.Picture.Dispose();
        }

        if (cached == null)
        {
            using var timing = Retro96.DebugLog.Time("rec-block");
            var bounds = SKRect.Create(block.BorderRect.X, block.BorderRect.Y,
                block.BorderRect.Width, block.BorderRect.Height);
            bounds.Union(CompositedPageCache.SubtreeBounds(block));
            bounds.Inflate(BlockRecordMargin, BlockRecordMargin);
            using var recorder = new SKPictureRecorder();
            using (var blockContext = new SkiaRenderContext(recorder.BeginRecording(bounds)))
                PaintBox(blockContext, block, fonts, images, hoveredElement, blinkVisible,
                    focusedElement, skipAnimatedContent, skipAnimatedImages, skipFixedPositioned);
            cached = new BlockPicture(recorder.EndRecording(), block.X, block.Y, key);
            dx = dy = 0f;
        }

        _blockPictures[block] = cached;
        int state = g.Save();
        g.Canvas.Translate(dx, dy);
        g.Canvas.DrawPicture(cached.Picture);
        g.Canvas.RestoreToCount(state);
        return true;

        bool OnPixelGrid(float delta) =>
            Math.Abs(delta * BlockSnapScale - MathF.Round(delta * BlockSnapScale)) < 0.01f;
    }

    /// <summary>Fingerprint of everything in a block that can change while the
    /// box objects survive, or null when the block paints in a way a stored
    /// picture cannot reproduce.</summary>
    private long? BlockKey(LayoutBox block, ImageCache images,
        DomElement? hoveredElement, DomElement? focusedElement)
    {
        var hash = new HashCode();
        foreach (var box in block.Descendants().Prepend(block))
        {
            if (_deferredStackedBoxes?.Contains(box) == true ||
                _deferredOverflowTextBoxes?.Contains(box) == true ||
                box.BoxType == BoxType.Frame || IsAnimatedImageBox(box, images))
                return null;

            var element = box.Element;
            var style = element?.Style;
            if (element != null &&
                (element.TagName is "img" or "marquee" or "blink" or
                     "input" or "select" or "textarea" or "button" ||
                 element.IsCompositedLayer || IsAnimatedSubtree(element)))
                return null;
            if (style != null &&
                (style.Position != PositionValue.Static ||
                 style.Overflow != OverflowValue.Visible ||
                 style.Filters.Count > 0 || style.TransitionDuration > 0f ||
                 !string.IsNullOrEmpty(style.BackgroundImage) || style.BackgroundGradient != null))
                return null;

            // A restyle hands the element a new style object.
            hash.Add(style);
            hash.Add(box.StyleOverride);
            hash.Add(box.TextRun);
            hash.Add(box.SoftHyphenTaken);
            hash.Add(box.X - block.X);
            hash.Add(box.Y - block.Y);
            hash.Add(box.Width);
            hash.Add(box.Height);
            hash.Add(element != null && element == hoveredElement);
            hash.Add(element != null && element == focusedElement);
        }
        return hash.ToHashCode();
    }

    private void PaintBoxCore(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                              ImageCache images, DomElement? hoveredElement,
                              bool blinkVisible, DomElement? focusedElement = null,
                              bool skipAnimatedContent = false, bool skipAnimatedImages = false,
                              bool skipFixedPositioned = false,
                              List<(LayoutBox Box, int ZIndex, int TreeOrder)>? negativeParticipants = null)
    {
        if (box == null) return;

        if (box.EffectiveStyle?.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse)
            return;

        // Animated and composited subtrees are omitted from the cached display
        // list so their current pixels can be redrawn without rebuilding the page.
        if (skipAnimatedContent &&
            (IsAnimatedSubtree(box.Element) || box.Element?.IsCompositedLayer == true))
            return;
        if (skipAnimatedImages && IsAnimatedImageBox(box, images))
            return;

        // <blink> content toggles on the shell's timer.  The layout engine
        // flattens blink wrappers, so any box whose element DESCENDS from a
        // <blink> must toggle — not just boxes owned by the blink element
        // itself.
        if (!blinkVisible && InsideBlink(box.Element))
            return;

        // Frame/iframe: the shell paints the child document into this
        // rect — leave a sunken placeholder border here
        if (box.BoxType == BoxType.Frame)
        {
            PaintFramePlaceholder(g, box);
            return;
        }

        // Text fragments created for a block element keep the owning element
        // on LayoutBox so they inherit its text style. They are not the
        // element's principal box. Repainting the block background for each
        // word resets a tiled image's origin and creates stray colour patches
        // behind individual words.
        bool isDecorationFragment = box.BoxType == BoxType.Inline &&
            box.Element?.Style?.Display is not null &&
            box.Element.Style.Display != DisplayValue.Inline &&
            !(box.StyleOverride is { } overrideStyle &&
              ReferenceEquals(box.Element.Style.FirstLetterStyle, overrideStyle));
        if (!isDecorationFragment && !ShouldConcealEmptyCell(box) &&
            !(box.BoxType == BoxType.Inline && IsBorderedInline(box.Element)))
        {
            // PaintDecoratedInlines already filled these behind the whole
            // line; filling per word again paints over the previous glyphs.
            if (!(box.BoxType == BoxType.Inline && box.TextRun != null &&
                  box.Element is { } owner && IsFilledInline(owner) &&
                  owner.Style!.BackgroundImage == null && owner.Style.BackgroundGradient == null))
                PaintBackground(g, box, images);
            PaintBorder(g, box);
            // CSS2 outline (Task 9) — drawn after the border, out of flow
            // (never affects layout).
            PaintOutline(g, box);
        }

        if (negativeParticipants is { Count: > 0 })
        {
            foreach (var item in negativeParticipants.OrderBy(x => x.ZIndex).ThenBy(x => x.TreeOrder))
            {
                var prev = _paintingDeferredStackingEntry;
                _paintingDeferredStackingEntry = item.Box;
                try
                {
                    PaintBox(g, item.Box, fonts, images, hoveredElement, blinkVisible,
                        focusedElement, skipAnimatedContent, skipAnimatedImages,
                        skipFixedPositioned);
                }
                finally
                {
                    _paintingDeferredStackingEntry = prev;
                }
            }
        }

        // <marquee> — IE/NN extension: the block lays out normally, but the
        // content is repainted through a horizontal scroll transform clipped
        // to the marquee's border box.
        if (box.Element?.TagName == "marquee" && BrowserRuntime.MarqueeEnabled)
        {
            PaintMarqueeContent(g, box, fonts, images, hoveredElement,
                blinkVisible, focusedElement);
            return;
        }

        // Inline text fragments share their owner's DOM element/style, but
        // only the element's principal box establishes an overflow container.
        // Applying scrollbars/clipping to each word fragment paints tracks
        // over the text and prevents wheel input from reaching the container.
        var overflow = box.Element is { } element &&
                       ReferenceEquals(element.LayoutBox, box)
            ? element.Style?.Overflow ?? OverflowValue.Visible
            : OverflowValue.Visible;
        var scrollMetrics = overflow is OverflowValue.Scroll or OverflowValue.Auto
            ? box.GetOverflowScrollMetrics()
            : default;
        int clipState = 0;
        if (overflow != OverflowValue.Visible)
        {
            clipState = g.Save();
            float clipWidth = box.Width + box.PaddingLeft + box.PaddingRight;
            float clipHeight = box.Height + box.PaddingTop + box.PaddingBottom;
            if (scrollMetrics.HasVerticalScrollbar)
                clipWidth = Math.Max(0f, clipWidth - 14f);
            if (scrollMetrics.HasHorizontalScrollbar)
                clipHeight = Math.Max(0f, clipHeight - 14f);
            g.SetClip(new RectangleF(
                box.X + box.BorderLeft,
                box.Y + box.BorderTop,
                clipWidth, clipHeight),
                SKClipOperation.Intersect);
        }

        if (overflow is OverflowValue.Hidden or OverflowValue.Auto or OverflowValue.Scroll)
            g.Canvas.Translate(-box.ScrollOffsetX, -box.ScrollOffsetY);

        // Overflow clipping and scrolling apply to the box's own content as
        // well as its descendants. Painting it before establishing the clip
        // let text on the scroll container escape onto the page.
        if (_deferredOverflowTextBoxes?.Contains(box) != true)
            PaintContent(g, box, fonts, images, hoveredElement, focusedElement);

        PaintDecoratedInlines(g, box);

        bool clipsChildren = overflow != OverflowValue.Visible;
        // Boxes move between paints, so bounds only live as long as the outermost clip.
        if (clipsChildren && _clippedPaintDepth++ == 0)
            _cullBounds.Clear();

        bool reuseBlocks = _reusableBlocks != null && !clipsChildren &&
            box.Element?.TagName == "body";

        void PaintChildren(SkiaRenderContext target)
        {
            foreach (var child in PaintOrder(box))
            {
                if (_clippedPaintDepth > 0 && CullBounds(child) is { } bounds &&
                    target.Canvas.QuickReject(bounds))
                    continue;

                if (reuseBlocks && TryPaintCachedBlock(target, child, fonts, images, hoveredElement,
                        blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                        skipFixedPositioned))
                    continue;

                // FIX: one bad subtree used to abort every sibling after it
                // (the exception unwound straight to the root catch).  Skip the
                // failure, log it, keep painting the rest of the page.
                try
                {
                    PaintBox(target, child, fonts, images, hoveredElement, blinkVisible, focusedElement,
                        skipAnimatedContent, skipAnimatedImages, skipFixedPositioned);
                }
                catch (Exception ex)
                {
                    Retro96.DebugLog.WriteException("Renderer.PaintBox(child)", ex);
                }
            }
        }

        if (overflow is OverflowValue.Scroll or OverflowValue.Auto &&
            ScrollContentCache is { } cache)
        {
            var visible = SKRect.Create(
                box.PaddingRect.X + box.ScrollOffsetX, box.PaddingRect.Y + box.ScrollOffsetY,
                box.PaddingRect.Width, box.PaddingRect.Height);
            bool cached = cache.TryGetValue(box, out var content);
            if (!cached || (content.Picture != null && !content.Area.Contains(visible)))
            {
                content.Picture?.Dispose();
                var area = visible;
                area.Inflate(ScrollRecordMargin, ScrollRecordMargin);
                // A box already rejected stays rejected until the cache is dropped.
                var picture = cached || CanReplayScrollContent(box)
                    ? RecordScrollContent(area, PaintChildren)
                    : null;
                cache[box] = content = new ScrollContent(picture, area);
            }
            if (content.Picture != null)
                g.Canvas.DrawPicture(content.Picture);
            else
                PaintChildren(g);
        }
        else
        {
            PaintChildren(g);
        }

        if (clipsChildren)
            _clippedPaintDepth--;

        if (overflow != OverflowValue.Visible)
        {
            g.Restore(clipState);
            if (scrollMetrics.HasVerticalScrollbar || scrollMetrics.HasHorizontalScrollbar)
                PaintOverflowScrollbars(g, box, scrollMetrics);
        }
    }

    // The clip makes the usual out-of-view culling skip everything outside area.
    private static SKPicture RecordScrollContent(SKRect area, Action<SkiaRenderContext> paint)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(area);
        canvas.ClipRect(area);
        using (var context = new SkiaRenderContext(canvas))
            paint(context);
        return recorder.EndRecording();
    }

    // Only content that looks the same at every scroll offset and on every
    // tick can be replayed.
    private static bool CanReplayScrollContent(LayoutBox box) =>
        box.Descendants().All(child =>
            !child.IsPositioned && !child.IsFloated &&
            (child.EffectiveStyle?.ZIndex ?? 0) == 0 &&
            !(child.Element is { } element && ReferenceEquals(element.LayoutBox, child) &&
              element.Style?.Overflow is not (null or OverflowValue.Visible)) &&
            child.Element?.TagName is not ("marquee" or "blink" or "img" or "input" or "select" or
                "textarea" or "button" or "embed" or "object" or "applet" or "iframe") &&
            !InsideBlink(child.Element));

    /// <summary>Everything a subtree can paint, or null when it must never be
    /// skipped (fixed boxes and marquees draw away from their layout position).</summary>
    private SKRect? CullBounds(LayoutBox box)
    {
        if (_cullBounds.TryGetValue(box, out var cached))
            return cached;

        SKRect? result = null;
        if (box.EffectiveStyle?.Position != PositionValue.Fixed && box.Element?.TagName != "marquee")
        {
            // Slack for glyph overhang and list markers, which stick out of their box.
            float slack = 64f + Math.Max(0f, box.EffectiveStyle?.OutlineWidth ?? 0f);
            var rect = box.BorderRect;
            var bounds = new SKRect(
                rect.Left - slack, rect.Top - slack, rect.Right + slack, rect.Bottom + slack);
            result = bounds;
            foreach (var child in box.Children)
            {
                if (CullBounds(child) is not { } childBounds)
                {
                    result = null;
                    break;
                }
                bounds.Union(childBounds);
                result = bounds;
            }
        }

        _cullBounds[box] = result;
        return result;
    }

    internal static List<LayoutBox> OverlayLayers(LayoutBox root) =>
        root.Descendants().Where(b => b.Element?.Style is { } s &&
            ReferenceEquals(b.Element.LayoutBox, b) &&
            (s.Position is PositionValue.Absolute or PositionValue.Fixed && s.ZIndex >= 0 ||
             s.Position == PositionValue.Relative && s.ZIndex > 0)).ToList();

    private static bool IsUnderLayer(LayoutBox box, List<LayoutBox> layers)
    {
        foreach (var layer in layers)
        {
            bool inside = false;
            for (var p = box; p != null && !inside; p = p.Parent)
                inside = ReferenceEquals(p, layer);
            if (!inside && layer.BorderRect.IntersectsWith(box.BorderRect))
                return true;
        }
        return false;
    }

    private static bool IsBorderedInline(DomElement? e) =>
        e?.Style is { Display: DisplayValue.Inline, Position: PositionValue.Static } s &&
        e.TagName is not ("img" or "input" or "select" or "textarea" or "button") &&
        (s.BorderTopStyle is not (BorderStyleValue.None or BorderStyleValue.Hidden) && s.BorderTopWidth > 0f);

    private static bool IsFilledInline(DomElement e) =>
        e.Style is { Display: DisplayValue.Inline, Position: PositionValue.Static } s &&
        s.BackgroundColor != Color.Empty && s.BackgroundColor != Color.Transparent;

    /// <summary>Draws each bordered or filled inline once per line, behind all of
    /// its text, including text owned by nested elements such as &lt;b&gt;.</summary>
    private void PaintDecoratedInlines(SkiaRenderContext g, LayoutBox block)
    {
        Dictionary<DomElement, List<RectangleF>>? lines = null;
        foreach (var child in block.Children)
        {
            if (child.BoxType != BoxType.Inline || string.IsNullOrWhiteSpace(child.TextRun))
                continue;
            for (var e = child.Element; e != null && !ReferenceEquals(e, block.Element);
                 e = e.Parent as DomElement)
            {
                if (!IsBorderedInline(e) && !IsFilledInline(e))
                    continue;
                lines ??= new();
                if (!lines.TryGetValue(e, out var rects)) lines[e] = rects = new();
                var r = child.ContentRect;
                if (rects.Count > 0 && r.Top < rects[^1].Bottom - 1f)
                    rects[^1] = RectangleF.FromLTRB(Math.Min(rects[^1].Left, r.Left), Math.Min(rects[^1].Top, r.Top),
                        Math.Max(rects[^1].Right, r.Right), Math.Max(rects[^1].Bottom, r.Bottom));
                else
                    rects.Add(r);
            }
        }
        if (lines == null) return;

        foreach (var (e, rects) in lines)
        {
            var s = e.Style!;
            if (s.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse)
                continue;
            if (!IsBorderedInline(e))
            {
                for (int i = 0; i < rects.Count; i++)
                {
                    var c = rects[i];
                    g.FillRectangle(FillPaintFor(s.BackgroundColor), RectangleF.FromLTRB(
                        c.Left - (i == 0 ? s.PaddingLeft : 0f),
                        c.Top - s.PaddingTop,
                        c.Right + (i == rects.Count - 1 ? s.PaddingRight : 0f),
                        c.Bottom + s.PaddingBottom));
                }
                continue;
            }
            for (int i = 0; i < rects.Count; i++)
            {
                float left = i == 0 ? BorderSnap.Width(s.BorderLeftWidth, s.BorderLeftStyle) : 0f;
                float right = i == rects.Count - 1 ? BorderSnap.Width(s.BorderRightWidth, s.BorderRightStyle) : 0f;
                float top = BorderSnap.Width(s.BorderTopWidth, s.BorderTopStyle);
                float bottom = BorderSnap.Width(s.BorderBottomWidth, s.BorderBottomStyle);
                var c = rects[i];
                var rect = RectangleF.FromLTRB(
                    c.Left - left - (i == 0 ? s.PaddingLeft : 0f),
                    c.Top - top - s.PaddingTop,
                    c.Right + right + (i == rects.Count - 1 ? s.PaddingRight : 0f),
                    c.Bottom + bottom + s.PaddingBottom);
                var back = s.BackgroundColor;
                if (back != Color.Empty && back != Color.Transparent)
                    g.FillRectangle(FillPaintFor(back), rect);
                else
                    back = ResolveLocalBackground(e, Color.White);

                PaintBorderSide(g, rect, top, s.BorderTopStyle, BorderColorOrBlack(s.BorderTopColor),
                    BorderSide.Top, back, left, right, true);
                PaintBorderSide(g, rect, right, s.BorderRightStyle, BorderColorOrBlack(s.BorderRightColor),
                    BorderSide.Right, back, top, bottom, true);
                PaintBorderSide(g, rect, bottom, s.BorderBottomStyle, BorderColorOrBlack(s.BorderBottomColor),
                    BorderSide.Bottom, back, left, right, true);
                PaintBorderSide(g, rect, left, s.BorderLeftStyle, BorderColorOrBlack(s.BorderLeftColor),
                    BorderSide.Left, back, top, bottom, true);
            }
        }
    }

    private static void PaintOverflowScrollbars(
        SkiaRenderContext g, LayoutBox box, OverflowScrollMetrics metrics)
    {
        const float size = 14f;
        var viewport = box.PaddingRect;
        if (viewport.Width <= size || viewport.Height <= size) return;

        if (metrics.HasVerticalScrollbar)
        {
            var vertical = new RectangleF(viewport.Right - size, viewport.Top,
                size, metrics.ViewportHeight);
            float contentHeight = Math.Max(viewport.Height,
                metrics.ContentBottom - viewport.Top);
            float thumbHeight = Math.Max(8f,
                vertical.Height * metrics.ViewportHeight / contentHeight);
            float thumbY = vertical.Top + (vertical.Height - thumbHeight) *
                (metrics.MaxScrollY <= 0f ? 0f : box.ScrollOffsetY / metrics.MaxScrollY);
            var verticalThumb = new RectangleF(vertical.Left + 2, thumbY + 2,
                Math.Max(1f, size - 4), Math.Max(1f, thumbHeight - 4));
            ScrollbarPainter.Track(g.Canvas, vertical);
            ScrollbarPainter.Thumb(g.Canvas, verticalThumb);
        }

        if (metrics.HasHorizontalScrollbar)
        {
            var horizontal = new RectangleF(viewport.Left, viewport.Bottom - size,
                metrics.ViewportWidth, size);
            float contentWidth = Math.Max(viewport.Width,
                metrics.ContentRight - viewport.Left);
            float thumbWidth = Math.Max(8f,
                horizontal.Width * metrics.ViewportWidth / contentWidth);
            float thumbX = horizontal.Left + (horizontal.Width - thumbWidth) *
                (metrics.MaxScrollX <= 0f ? 0f : box.ScrollOffsetX / metrics.MaxScrollX);
            var horizontalThumb = new RectangleF(thumbX + 2, horizontal.Top + 2,
                Math.Max(1f, thumbWidth - 4), Math.Max(1f, size - 4));
            ScrollbarPainter.Track(g.Canvas, horizontal);
            ScrollbarPainter.Thumb(g.Canvas, horizontalThumb);
        }
    }

    // ── Marquee ─────────────────────────────────────────────────────

    // Each marquee gets its own animation epoch so page load/repaint order does
    // not inherit an arbitrary phase from system uptime. This is essential for
    // BEHAVIOR=slide, which must start at the entry edge and never wrap.
    private long GetMarqueeElapsedMs(DomElement elem, long now)
    {
        if (!_marqueeStartTicks.TryGetValue(elem, out long start))
        {
            start = now;
            _marqueeStartTicks[elem] = start;
            // The first animation query IS the start of the scroll — the
            // natural single point to fire onstart (every behavior).
            RaiseMarqueeEvent(elem, "onstart");
            return 0L;
        }

        long elapsed = now - start;
        return elapsed < 0L ? 0L : elapsed;
    }

    internal float GetMarqueeTranslationX(LayoutBox marqueeBox, long now)
        => GetMarqueeTranslation(marqueeBox, now).X;

    internal PointF GetMarqueeTranslation(LayoutBox marqueeBox, long now)
    {
        var elem = marqueeBox.Element;
        if (elem == null) return PointF.Empty;
        var rect = marqueeBox.ContentRect;
        if (rect.Width <= 0f || rect.Height <= 0f) return PointF.Empty;

        float contentW = 0f;
        float contentH = 0f;
        foreach (var child in marqueeBox.Children)
        {
            contentW = Math.Max(contentW,
                child.BorderRect.Right - rect.Left);
            contentH = Math.Max(contentH,
                child.BorderRect.Bottom - rect.Top);
        }
        bool vertical = elem.GetAttrOrDefault("direction", "left").Trim()
            .Equals("up", StringComparison.OrdinalIgnoreCase) ||
            elem.GetAttrOrDefault("direction", "left").Trim()
            .Equals("down", StringComparison.OrdinalIgnoreCase);
        float contentExtent = vertical ? contentH : contentW;
        float viewportExtent = vertical ? rect.Height : rect.Width;
        if (contentExtent <= 0f) return PointF.Empty;

        float scrollAmount = Math.Clamp(elem.GetAttrInt("scrollamount", 6), 1, 4096);
        int minimumDelay = elem.HasAttr("truespeed") ? 1 : 60;
        int scrollDelay = Math.Clamp(elem.GetAttrInt("scrolldelay", 85),
            minimumDelay, 60_000);
        string behavior = elem.GetAttrOrDefault("behavior", "scroll").Trim().ToLowerInvariant();
        string direction = elem.GetAttrOrDefault("direction", "left").Trim().ToLowerInvariant();
        bool towardEnd = vertical ? direction == "down" : direction == "right";
        int loopCount = elem.GetAttrInt("loop", -1);
        float pxPerMs = scrollAmount / (float)scrollDelay *
            BrowserRuntime.MarqueeSpeedPercent / 100f;
        long elapsedMs = GetMarqueeElapsedMs(elem, now);
        float distance = elapsedMs * pxPerMs;
        float translation;

        switch (behavior)
        {
            case "alternate":
                {
                    float span = Math.Max(1f, viewportExtent - contentExtent);
                    float cycleDistance = 2f * span;
                    bool finished = loopCount >= 0 &&
                        distance >= cycleDistance * loopCount;
                    float pos = finished ? 0f : distance % cycleDistance;
                    if (pos > span) pos = cycleDistance - pos;

                    long travelSteps = (long)Math.Floor(distance / span);
                    if (loopCount >= 0)
                        travelSteps = Math.Min(travelSteps, (long)loopCount * 2L);
                    if (travelSteps > _marqueeBounces.GetValueOrDefault(elem))
                    {
                        _marqueeBounces[elem] = travelSteps;
                        RaiseMarqueeEvent(elem, "onbounce");
                    }

                    if (finished && _marqueeFinished.Add(elem))
                        RaiseMarqueeEvent(elem, "onfinish");

                    translation = towardEnd
                        ? pos
                        : viewportExtent - contentExtent - pos;
                    break;
                }

            case "slide":
                {
                    float done = Math.Clamp(distance, 0f, viewportExtent);

                    if (done >= viewportExtent && !_marqueeFinished.Contains(elem))
                    {
                        _marqueeFinished.Add(elem);
                        RaiseMarqueeEvent(elem, "onfinish");
                    }

                    translation = towardEnd
                        ? -contentExtent + done
                        : viewportExtent - done;
                    break;
                }

            default: // scroll
                {
                    float travel = viewportExtent + contentExtent;
                    bool finished = loopCount >= 0 &&
                        distance >= travel * loopCount;
                    float pos = finished ? (loopCount == 0 ? 0f : travel)
                        : distance % travel;
                    if (finished && _marqueeFinished.Add(elem))
                        RaiseMarqueeEvent(elem, "onfinish");
                    translation = towardEnd
                        ? -contentExtent + pos
                        : viewportExtent - pos;
                    break;
                }
        }

        return vertical ? new PointF(0f, translation) : new PointF(translation, 0f);
    }

    /// <summary>
    /// Paints a &lt;marquee&gt;'s children shifted by the current animation phase.
    /// The content is clipped to the marquee viewport and replayed directly on
    /// the GPU animation path. BEHAVIOR=slide makes one traversal and parks.
    /// </summary>
    private void PaintMarqueeContent(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                                     ImageCache images, DomElement? hoveredElement,
                                     bool blinkVisible, DomElement? focusedElement)
    {
        var elem = box.Element!;
        var rect = box.ContentRect;
        if (rect.Width <= 0f || rect.Height <= 0f) return;

        string? bg = elem.Style?.OwnBackground == true ? null : elem.GetAttr("bgcolor");
        if (!string.IsNullOrEmpty(bg))
        {
            Color c = ParseHtmlColor(bg);
            if (c != Color.Empty)
                using (var brush = CreateFillPaint(c))
                    g.FillRectangle(brush, rect);
        }

        float contentW = 0f;
        float contentH = 0f;
        foreach (var child in box.Children)
        {
            contentW = Math.Max(contentW,
                child.BorderRect.Right - rect.Left);
            contentH = Math.Max(contentH,
                child.BorderRect.Bottom - rect.Top);
        }
        if (contentW <= 0f && contentH <= 0f) return;

        string behavior = elem.GetAttrOrDefault("behavior", "scroll").Trim().ToLowerInvariant();
        string direction = elem.GetAttrOrDefault("direction", "left").Trim().ToLowerInvariant();
        bool vertical = direction is "up" or "down";
        bool towardEnd = vertical ? direction == "down" : direction == "right";
        var translation = GetMarqueeTranslation(box, AnimationNow);

        // The marquee is repainted every display frame directly onto the GPU.
        // Feeding a glyph run a continuously-changing fractional X position can
        // make Skia re-rasterize the glyph edges differently on successive frames,
        // which is perceived as a tiny horizontal wobble (especially while the
        // page itself is being scrolled).  Keep the animation clock continuous,
        // but quantize only the final marquee translation to one device pixel so
        // the text samples a stable raster position while still advancing at the
        // display refresh cadence.
        float deviceScaleX = MathF.Abs(g.Canvas.TotalMatrix.ScaleX);
        float deviceScaleY = MathF.Abs(g.Canvas.TotalMatrix.ScaleY);
        if (!float.IsFinite(deviceScaleX) || deviceScaleX < 0.01f)
            deviceScaleX = 1f;
        if (!float.IsFinite(deviceScaleY) || deviceScaleY < 0.01f)
            deviceScaleY = 1f;
        float devicePixelX = 1f / deviceScaleX;
        float devicePixelY = 1f / deviceScaleY;
        translation.X = MathF.Round(translation.X / devicePixelX) * devicePixelX;
        translation.Y = MathF.Round(translation.Y / devicePixelY) * devicePixelY;

        float travel = vertical ? rect.Height + contentH : rect.Width + contentW;

        int marqueeState = g.Save();
        try
        {
            g.SetClip(rect, SKClipOperation.Intersect);
            g.Canvas.Translate(translation.X, translation.Y);
            PaintContent(g, box, fonts, images, hoveredElement, focusedElement);
            foreach (var child in PaintOrder(box))
                PaintBox(g, child, fonts, images, hoveredElement, blinkVisible, focusedElement, false);

            if (behavior == "scroll")
            {
                float secondOffset = towardEnd ? -travel : travel;
                g.Canvas.Translate(vertical ? 0f : secondOffset,
                    vertical ? secondOffset : 0f);
                PaintContent(g, box, fonts, images, hoveredElement, focusedElement);
                foreach (var child in PaintOrder(box))
                    PaintBox(g, child, fonts, images, hoveredElement, blinkVisible, focusedElement, false);
            }
        }
        finally
        {
            // Restore both the marquee clip and the caller's transform. Do not
            // ResetMatrix here: the renderer may be inside a zoomed page, frame,
            // or nested marquee, and resetting to identity loses that parent
            // transform and makes later content jump to the wrong position.
            g.Restore(marqueeState);
        }
    }

    /// <summary>Paints a single animated image box directly into the caller's GPU canvas.
    /// The image is sampled at paint time, so GIF frame advancement never requires
    /// rebuilding the static page display list.
    /// </summary>
    internal void RenderAnimatedImageToCanvas(SKCanvas canvas, LayoutBox box,
                                              DomDocument document, ImageCache images,
                                              FontCache fonts,
                                              GRContext? gpuContext = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(images);

        _baseUrl = document.BaseUrl?.ToAbsolute();
        using var g = new SkiaRenderContext(canvas, gpuContext);
        PaintImage(g, box, images, fonts);
    }

    /// <summary>Paints one animation subtree directly into the caller's GPU canvas.
    /// Unlike RenderToCanvas this never clears the surface or rebuilds unrelated
    /// page content, so marquee motion and blink repaints stay on the GPU fast path.
    /// </summary>
    internal void RenderAnimatedBoxToCanvas(SKCanvas canvas, LayoutBox box,
                                            DomDocument document, FontCache fonts,
                                            ImageCache images,
                                            DomElement? hoveredElement,
                                            bool blinkVisible,
                                            DomElement? focusedElement = null,
                                            GRContext? gpuContext = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(box);
        ArgumentNullException.ThrowIfNull(document);

        _baseUrl = document.BaseUrl?.ToAbsolute();
        using var g = new SkiaRenderContext(canvas, gpuContext);
        PaintBox(g, box, fonts, images, hoveredElement, blinkVisible, focusedElement,
            skipAnimatedContent: false);
    }

    // ─────────────────────────────────────────────────────────────────
    // blendTrans / revealTrans (IE4/5)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>Progress 0..1 of the element's running transition; starts the
    /// clock on first sight of a visible element with a transition, advances
    /// with the document's TransitionClockMs, and reports 1 once done.</summary>
    private static float ComputeTransitionProgress(DomDocument doc, DomElement el,
                                                   float durationSec)
    {
        double durationMs = MathF.Max(0.1f, durationSec) * 1000.0;
        if (!doc.ActiveTransitions.TryGetValue(el, out var slot))
        {
            // Start the clock now; a single-frame render lands at t=0
            // (alpha 0) — the shell's NEXT repaint advances it.
            slot = (doc.TransitionClockMs, durationMs);
            doc.ActiveTransitions[el] = slot;
        }
        if (slot.DurationMs <= 0)
            return 1f;   // done marker: paint normally
        double elapsed = doc.TransitionClockMs - slot.StartMs;
        if (elapsed >= slot.DurationMs)
            return 1f;
        return (float)(elapsed / slot.DurationMs);
    }

    /// <summary>smoothstep: the era's fades eased at both ends.</summary>
    private static float EaseInOut(float t) =>
        t * t * (3f - 2f * t);

    // ─────────────────────────────────────────────────────────────────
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
                    float glowStrength = MathF.Max(1f, f.GetFloat("strength", 5f));
                    var glow = SKImageFilter.CreateDropShadow(0, 0, glowStrength, glowStrength, col);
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
                {
                    // 255-v per channel via byte tables — the premultiplied
                    // SaveLayer surface rejects negative-coefficient matrices,
                    // and the table form matches the era filter exactly.
                    var ident = new byte[256];
                    var invTable = new byte[256];
                    for (int v = 0; v < 256; v++) { ident[v] = (byte)v; invTable[v] = (byte)(255 - v); }
                    var inv = SKColorFilter.CreateTable(ident, invTable, invTable, invTable);
                    color = color == null ? inv : SKColorFilter.CreateCompose(color, inv);
                    break;
                }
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

        // alpha(): via the paint's alpha when no color filter is on the
        // chain. When a color filter IS present, composing the two crashed
        // this SkiaSharp's SaveLayer path (alpha+invert reproduced it), so
        // the color filter wins and alpha degrades — era pages used
        // alpha() alone for fades; the combination is documented.
        if (opacity < 1f && color == null)
            layer.Color = new SKColor(0, 0, 0, (byte)Math.Clamp((int)(opacity * 255), 0, 255));
        if (image != null) layer.ImageFilter = image;
        if (color != null) layer.ColorFilter = color;
        // fliph/flipv need GEOMETRIC mirroring; SaveLayer composites with a
        // paint that cannot transform. Documented approximation: the era's
        // most common flip use (reflection fades) degrades to the unflipped
        // image with its alpha/blur chain intact.
        _ = flipH; _ = flipV;
    }

    private static readonly float[] GrayMatrix =
    {
        .3f, .59f, .11f, 0, 0,
        .3f, .59f, .11f, 0, 0,
        .3f, .59f, .11f, 0, 0,
        0,   0,    0,   1, 0,
    };



    private static readonly float[] XrayMatrix =
    {
        .3f,  .59f, .11f, 0, 0,
        .3f,  .59f, .11f, 0, 0,
        .3f,  .59f, .11f, 0, 0,
        0,    0,    0,    1, 0,
    };

    // ─────────────────────────────────────────────────────────────────
    // VML (Vector Markup Language, IE5)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>The document must declare the VML namespace, exactly like
    /// era pages did: <html xmlns:v="urn:schemas-microsoft-com:vml">.</summary>
    private static bool DocumentDeclaresVmlNamespace(DomElement element)
    {
        for (DomNode? n = element; n != null; n = n.Parent)
            if (n is DomDocument doc)
                return doc.ElementDescendants()
                          .FirstOrDefault(e => e.TagName == "html")
                          ?.GetAttr("xmlns:v")
                          ?.Equals("urn:schemas-microsoft-com:vml",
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

        using var builder = new SKPathBuilder();
        switch (el.TagName)
        {
            case "v:rect":
                builder.AddRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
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
                builder.AddRoundRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), r, r);
                break;
            }
            case "v:oval":
                builder.AddOval(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
                break;
            case "v:line":
            {
                // from/to: "x1,y1" pairs in coordsize units (default 100,100
                // when absent — the element's style box is the viewport).
                var size = VmlCoordSize(el);
                var from = VmlPoint(el.GetAttr("from"), 0, 0, size);
                var to = VmlPoint(el.GetAttr("to"), size.w, size.h, size);
                builder.MoveTo(rect.X + from.X * rect.Width / Math.Max(1, size.w),
                            rect.Y + from.Y * rect.Height / Math.Max(1, size.h));
                builder.LineTo(rect.X + to.X * rect.Width / Math.Max(1, size.w),
                            rect.Y + to.Y * rect.Height / Math.Max(1, size.h));
                break;
            }
            case "v:shape":
            case "v:group":
            {
                var size = VmlCoordSize(el);
                VmlAppendPath(builder, el.GetAttr("path"), rect, size);
                break;
            }
        }

        var path = builder.Detach();
        if (path.IsEmpty && el.TagName is "v:shape" or "v:group")
        {
            path.Dispose();
            builder.AddRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height));
            path = builder.Detach();
        }
        if (filled && fill.Alpha > 0)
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
    private static void VmlAppendPath(SKPathBuilder builder, string? pathAttr, RectangleF rect,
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
                            builder.MoveTo(cur.X, cur.Y);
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
                        builder.LineTo(cur.X, cur.Y);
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
                            builder.CubicTo(c1.X, c1.Y, c2.X, c2.Y, e2.X, e2.Y);
                            cur = e2;
                        }
                        i += 7;
                    }
                    else i++;
                    break;
                case "x":
                    builder.Close();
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

    private bool IsAnimatedImageBox(LayoutBox box, ImageCache images)
    {
        var element = box.Element;
        if (element == null || box.BoxType != BoxType.Replaced ||
            !element.TagName.Equals("img", StringComparison.OrdinalIgnoreCase))
            return false;

        string? src = element.GetAttr("src");
        if (string.IsNullOrWhiteSpace(src)) return false;
        try
        {
            return images.IsAnimated(ImageCache.ResolveUrl(src, _baseUrl));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAnimatedSubtree(DomElement? elem)
        => (BrowserRuntime.BlinkEnabled && InsideBlink(elem)) ||
           (BrowserRuntime.MarqueeEnabled && InsideMarquee(elem));

    private static bool InsideMarquee(DomElement? elem)
    {
        for (var node = (DomNode?)elem; node != null; node = node.Parent)
        {
            if (node is DomElement de && de.TagName == "marquee")
                return true;
        }
        return false;
    }

    /// <summary>True when the element is, or descends from, a &lt;blink&gt;.</summary>
    private static bool InsideBlink(DomElement? elem)
    {
        for (var node = (DomNode?)elem; node != null; node = node.Parent)
        {
            if (node is DomElement de && de.TagName == "blink")
                return true;
        }
        return false;
    }

    // ── Background ───────────────────────────────────────────────────────

    private void PaintBackground(SkiaRenderContext g, LayoutBox box, ImageCache images)
    {
        if (box.Element == null) return;   // anonymous boxes have no background

        var style = box.StyleOverride ?? box.Element.Style;
        if (style == null) return;

        var rect = box.BorderRect;
        if (box.Element.TagName == "body" &&
            BrowserRuntime.Settings.BackgroundMode == BackgroundMode.Force)
        {
            g.FillRectangle(FillPaintFor(BrowserRuntime.Settings.GetForcedBackgroundColor()),
                rect.X, rect.Y, rect.Width, rect.Height);
            return;
        }
        // The root or body background is propagated to the canvas. Do not
        // repaint that source at its element box; a non-source body paints
        // normally when the root element supplies the canvas background.
        if (ReferenceEquals(
                ResolveCanvasBackgroundElement(box.Element.OwnerDocument()), box.Element))
            return;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        // Solid colour — CSS beats the bgcolor attribute
        Color bg = style.BackgroundColor;
        string? bgAttr = style.OwnBackground ? null : box.Element.GetAttr("bgcolor");
        if (!string.IsNullOrEmpty(bgAttr))
        {
            Color parsed = ParseHtmlColor(bgAttr);
            if (parsed != Color.Empty) bg = parsed;
        }

        if (bg != Color.Transparent && bg != Color.Empty)
        {
            // FIX: shared brush pool — was a fresh SKPaint per box per paint.
            if (style.Display == DisplayValue.Inline)
            {
                float deviceScale = MathF.Abs(g.Canvas.TotalMatrix.ScaleX);
                if (float.IsFinite(deviceScale) && deviceScale > 0.01f)
                {
                    // Adjacent inline fragments can land on fractional device
                    // pixels after zoom; overlap their backgrounds by one pixel
                    // to avoid hairline seams between fragments of one inline.
                    float overlap = 1f / deviceScale;
                    rect = new RectangleF(
                        rect.X - overlap, rect.Y,
                        rect.Width + overlap * 2f, rect.Height);
                }
            }

            // Borders are snapped to device pixels, so the fill
            // has to round the same way or it peeks out beside them.
            if (CrispRects)
            {
                rect = RectangleF.FromLTRB(
                    SnapToDevice(rect.Left), SnapToDevice(rect.Top),
                    SnapToDevice(rect.Right), SnapToDevice(rect.Bottom));
            }

            g.FillRectangle(FillPaintFor(bg), rect.X, rect.Y, rect.Width, rect.Height);
        }

        GradientPainter.Paint(g.Canvas,
            SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), style);

        // Background image
        if (!BrowserRuntime.ImagesEnabled) return;
        string? bgCss = style.BackgroundImage;
        if (string.IsNullOrEmpty(bgCss) || bgCss == "none") return;

        string? bgUrl = ParseCssUrl(bgCss);
        if (string.IsNullOrEmpty(bgUrl)) return;

        try
        {
            string absolute = ImageCache.ResolveUrl(bgUrl, _baseUrl);
            var task = images.GetAsync(absolute, _resourceLoader, default);
            if (!task.IsCompletedSuccessfully) return;
            // Failed background images are cached as broken-image frames for
            // normal <img> fallback rendering, but must never be tiled into
            // an element background.
            if (images.IsBroken(absolute)) return;
            var decoded = task.Result;
            if (decoded?.Frames.Count > 0)
                PaintBackgroundImage(g, rect,
                    images.GetCurrentFrame(absolute) ?? decoded.Frames[0], style);
        }
        catch { }
    }

    private void PaintBackgroundImage(SkiaRenderContext g, RectangleF rect,
                                             Image image, ComputedStyle style)
    {
        float iw = image.Width;
        float ih = image.Height;
        if (iw <= 0 || ih <= 0) return;

        float positionX = style.BackgroundFixed
            ? (_pageScrollTransformApplied ? _scrollX : 0f)
            : rect.X;
        float positionY = style.BackgroundFixed
            ? (_pageScrollTransformApplied ? _scrollY : 0f)
            : rect.Y;
        float positionWidth = style.BackgroundFixed ? _viewportWidth : rect.Width;
        float positionHeight = style.BackgroundFixed ? _viewportHeight : rect.Height;
        float anchorX = style.BackgroundPositionXLength.HasValue
            ? positionX + style.BackgroundPositionXLength.Value
            : positionX + (style.BackgroundPosition.X / 100f) * (positionWidth - iw);
        float anchorY = style.BackgroundPositionYLength.HasValue
            ? positionY + style.BackgroundPositionYLength.Value
            : positionY + (style.BackgroundPosition.Y / 100f) * (positionHeight - ih);

        var state = g.Save();
        try
        {
            g.SetClip(rect, SKClipOperation.Intersect);

            // FIX: draw cap — a small tile on a large element used to be an
            // unbounded loop (worst case: millions of DrawImage calls).
            int drawn = 0;
            try
            {
                switch (style.BackgroundRepeat)
                {
                    case BackgroundRepeat.NoRepeat:
                        g.DrawImage(image, anchorX, anchorY, iw, ih);
                        break;

                    case BackgroundRepeat.RepeatX:
                        {
                            // Tile in BOTH directions from the anchor, or a
                            // positioned tile leaves the left of the rect uncovered
                            float x0 = BackOffToCover(anchorX, rect.Left, iw);
                            for (float x = x0; x < rect.Right && drawn < MaxBackgroundTiles; x += iw)
                            {
                                g.DrawImage(image, x, anchorY, iw, ih);
                                drawn++;
                            }
                            break;
                        }
                    case BackgroundRepeat.RepeatY:
                        {
                            float y0 = BackOffToCover(anchorY, rect.Top, ih);
                            for (float y = y0; y < rect.Bottom && drawn < MaxBackgroundTiles; y += ih)
                            {
                                g.DrawImage(image, anchorX, y, iw, ih);
                                drawn++;
                            }
                            break;
                        }
                    default:
                        {
                            float x0 = BackOffToCover(anchorX, rect.Left, iw);
                            float y0 = BackOffToCover(anchorY, rect.Top, ih);
                            for (float y = y0; y < rect.Bottom && drawn < MaxBackgroundTiles; y += ih)
                                for (float x = x0; x < rect.Right && drawn < MaxBackgroundTiles; x += iw)
                                {
                                    g.DrawImage(image, x, y, iw, ih);
                                    drawn++;
                                }
                            break;
                        }
                }
            }
            finally
            {
            }
        }
        finally
        {
            g.Restore(state);   // (ResetClip would have cleared any outer clip)
        }
    }

    /// <summary>Moves a tile anchor, either way, to the last tile starting at or
    /// before <paramref name="edge"/>. A fixed background anchors far above its
    /// box, and tiles drawn on the way down would use up the draw cap.</summary>
    private static float BackOffToCover(float anchor, float edge, float step)
    {
        if (step <= 0f) return anchor;
        return anchor + MathF.Floor((edge - anchor) / step) * step;
    }

    // ── Border ───────────────────────────────────────────────────────────

    private void PaintBorder(SkiaRenderContext g, LayoutBox box)
    {
        if (box.Element == null) return;

        var style = box.StyleOverride ?? box.Element.Style;
        if (style == null) return;

        var elem = box.Element;

        // Form controls paint their own 3-D chrome at the layout-reserved
        // border ring — the generic path would duplicate it.
        if (elem.TagName is "select" or "textarea" or "button" ||
            (elem.TagName == "input" &&
             !elem.GetAttrOrDefault("type", "text").Trim()
                 .Equals("image", StringComparison.OrdinalIgnoreCase)))
            return;

        // <hr> — the 3-D inset rule of the era
        if (elem.TagName == "hr")
        {
            PaintHr(g, box);
            return;
        }

        if (elem.TagName == "table" &&
            style.BorderCollapse == BorderCollapseValue.Collapse &&
            box.Descendants().Any(cell =>
                cell.Element?.TagName is "td" or "th" &&
                (cell.Element.Style?.BorderTopStyle == BorderStyleValue.Hidden ||
                 cell.Element.Style?.BorderRightStyle == BorderStyleValue.Hidden ||
                 cell.Element.Style?.BorderBottomStyle == BorderStyleValue.Hidden ||
                 cell.Element.Style?.BorderLeftStyle == BorderStyleValue.Hidden)))
        {
            PaintCollapsedTableOuterBorder(g, box, style);
            return;
        }

        // The outset frame belongs to the legacy HTML border attribute;
        // CSS-authored table borders use their computed style below.
        if (UsesLegacyTableFrame(box))
        {
            PaintTableOuterBorder(g, box);
            return;
        }

        bool isTableCell = elem.TagName is "td" or "th";
        Color localBackground = ResolveLocalBackground(elem, Color.White);
        bool exactColor = isTableCell && HasCellBorderColor(elem);
        var borderRect = GetTableGridBorderRect(box);
        bool sunken = isTableCell && IsInBevelledTable(box);
        BorderStyleValue CellStyle(BorderStyleValue side, bool authored) =>
            sunken && !authored && side == BorderStyleValue.None ? BorderStyleValue.Inset : side;
        var topStyle = CellStyle(style.BorderTopStyle, style.OwnBorderTopStyle);
        var rightStyle = CellStyle(style.BorderRightStyle, style.OwnBorderRightStyle);
        var bottomStyle = CellStyle(style.BorderBottomStyle, style.OwnBorderBottomStyle);
        var leftStyle = CellStyle(style.BorderLeftStyle, style.OwnBorderLeftStyle);

        // Paint from the box's layout-resolved widths — they include HTML
        // border attributes the CSS style may know nothing about.
        Color topColor = BorderColorFor(BorderColorOrBlack(style.BorderTopColor),
            topStyle, style.OwnBorderTopStyle, isTableCell, localBackground, exactColor);
        Color rightColor = BorderColorFor(BorderColorOrBlack(style.BorderRightColor),
            rightStyle, style.OwnBorderRightStyle, isTableCell, localBackground, exactColor);
        Color bottomColor = BorderColorFor(BorderColorOrBlack(style.BorderBottomColor),
            bottomStyle, style.OwnBorderBottomStyle, isTableCell, localBackground, exactColor);
        Color leftColor = BorderColorFor(BorderColorOrBlack(style.BorderLeftColor),
            leftStyle, style.OwnBorderLeftStyle, isTableCell, localBackground, exactColor);

        if (box.BorderTop >= 3f &&
            box.BorderTop.Equals(box.BorderRight) &&
            box.BorderTop.Equals(box.BorderBottom) &&
            box.BorderTop.Equals(box.BorderLeft) &&
            style.BorderTopStyle == BorderStyleValue.Double &&
            style.BorderTopStyle == style.BorderRightStyle &&
            style.BorderTopStyle == style.BorderBottomStyle &&
            style.BorderTopStyle == style.BorderLeftStyle &&
            topColor.Equals(rightColor) &&
            topColor.Equals(bottomColor) &&
            topColor.Equals(leftColor))
        {
            PaintDoublePerimeter(g, borderRect, box.BorderTop, topColor);
            return;
        }

        var legend = elem.TagName == "fieldset" &&
                     style.BorderTopStyle is not (BorderStyleValue.None or BorderStyleValue.Hidden)
            ? FindFieldsetLegend(box)
            : null;
        if (legend == null)
        {
            PaintBorderSide(g, borderRect, box.BorderTop, topStyle,
                            topColor, BorderSide.Top, localBackground,
                            BorderCornerInset(box.BorderTop, topStyle, topColor,
                                              box.BorderLeft, leftStyle, leftColor),
                            BorderCornerInset(box.BorderTop, topStyle, topColor,
                                              box.BorderRight, rightStyle, rightColor),
                            style.OwnBorderTopStyle);
        }
        else
        {
            PaintFieldsetTopBorder(g, borderRect, box.BorderTop, topStyle,
                topColor, localBackground, style.OwnBorderTopStyle, legend.BorderRect);
        }
        PaintBorderSide(g, borderRect, box.BorderRight, rightStyle,
                        rightColor, BorderSide.Right, localBackground,
                        BorderCornerInset(box.BorderRight, rightStyle, rightColor,
                                          box.BorderTop, topStyle, topColor),
                        BorderCornerInset(box.BorderRight, rightStyle, rightColor,
                                          box.BorderBottom, bottomStyle, bottomColor),
                        style.OwnBorderRightStyle);
        PaintBorderSide(g, borderRect, box.BorderBottom, bottomStyle,
                        bottomColor, BorderSide.Bottom, localBackground,
                        BorderCornerInset(box.BorderBottom, bottomStyle, bottomColor,
                                          box.BorderLeft, leftStyle, leftColor),
                        BorderCornerInset(box.BorderBottom, bottomStyle, bottomColor,
                                          box.BorderRight, rightStyle, rightColor),
                        style.OwnBorderBottomStyle);
        PaintBorderSide(g, borderRect, box.BorderLeft, leftStyle,
                        leftColor, BorderSide.Left, localBackground,
                        BorderCornerInset(box.BorderLeft, leftStyle, leftColor,
                                          box.BorderTop, topStyle, topColor),
                        BorderCornerInset(box.BorderLeft, leftStyle, leftColor,
                                          box.BorderBottom, bottomStyle, bottomColor),
                        style.OwnBorderLeftStyle);

    }

    private static void PaintFieldsetTopBorder(
        SkiaRenderContext g, RectangleF rect, float width, BorderStyleValue style,
        Color color, Color background, bool authoredStyle, RectangleF legendRect)
    {
        float gapLeft = Math.Clamp(legendRect.Left - 2f, rect.Left, rect.Right);
        float gapRight = Math.Clamp(legendRect.Right + 2f, rect.Left, rect.Right);
        int state = g.Save();
        try
        {
            g.SetClip(new RectangleF(rect.Left, rect.Top,
                Math.Max(0f, gapLeft - rect.Left), width), SKClipOperation.Intersect);
            PaintBorderSide(g, rect, width, style, color, BorderSide.Top,
                background, 0f, 0f, authoredStyle);
        }
        finally
        {
            g.Restore(state);
        }

        state = g.Save();
        try
        {
            g.SetClip(new RectangleF(gapRight, rect.Top,
                Math.Max(0f, rect.Right - gapRight), width), SKClipOperation.Intersect);
            PaintBorderSide(g, rect, width, style, color, BorderSide.Top,
                background, 0f, 0f, authoredStyle);
        }
        finally
        {
            g.Restore(state);
        }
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

    private static RectangleF GetTableGridBorderRect(LayoutBox box) =>
        box.BoxType == BoxType.Table
            ? new RectangleF(
                box.BorderRect.X,
                box.BorderRect.Y + box.TableGridTopInset,
                box.BorderRect.Width,
                Math.Max(0f, box.BorderRect.Height -
                    box.TableGridTopInset - box.TableGridBottomInset))
            : box.BorderRect;

    private static bool SameBorderEdge(float widthA, BorderStyleValue styleA, Color colorA,
        float widthB, BorderStyleValue styleB, Color colorB) =>
        widthA.Equals(widthB) && styleA == styleB && colorA.Equals(colorB);

    private static float BorderCornerInset(float width, BorderStyleValue style, Color color,
        float adjacentWidth, BorderStyleValue adjacentStyle, Color adjacentColor)
    {
        bool bevel = style is BorderStyleValue.Groove or BorderStyleValue.Ridge or
            BorderStyleValue.Inset or BorderStyleValue.Outset or BorderStyleValue.Double ||
            adjacentStyle is BorderStyleValue.Groove or BorderStyleValue.Ridge or
            BorderStyleValue.Inset or BorderStyleValue.Outset or BorderStyleValue.Double;
        return !bevel && SameBorderEdge(width, style, color,
            adjacentWidth, adjacentStyle, adjacentColor) ? 0f : adjacentWidth;
    }

    /// <summary>Table cell rules were grey (#808080), not text-black.
    /// Keep that default and adapt bevel and attribute borders that are too
    /// close to their local background.</summary>
    private static Color BorderColorFor(Color cssColor, BorderStyleValue borderStyle,
        bool authoredStyle, bool isTableCell, Color background, bool exactColor = false)
    {
        // BORDERCOLOR is taken literally, even black or the same as the background.
        if (exactColor) return cssColor;

        // Flat CSS borders keep the authored colour, however faint. The
        // contrast boost is for bevels and HTML attribute borders.
        if (authoredStyle && borderStyle is BorderStyleValue.Solid or BorderStyleValue.Dashed
                or BorderStyleValue.Dotted or BorderStyleValue.Double)
            return cssColor;

        var color = isTableCell && cssColor == Color.Black
            ? Color.FromArgb(0x80, 0x80, 0x80)
            : cssColor;

        return LuminanceDistance(color, background) >= 0.14f
            ? color
            : EnsureBevelContrast(color, background,
                preferLighter: RelativeLuminance(color) >= RelativeLuminance(background));
    }

    // Cells take BORDERCOLOR from themselves, their row or their own table.
    private static bool HasCellBorderColor(DomElement cell)
    {
        for (DomElement? e = cell; e != null; e = e.Parent as DomElement)
        {
            if (e.GetAttr("bordercolor") is { } value && ParseHtmlColor(value) != Color.Empty) return true;
            if (e.TagName == "table") break;
        }
        return false;
    }

    /// <summary>An unset border colour paints black (an Empty colour makes an invisible pen).</summary>
    private static Color BorderColorOrBlack(Color c) => c == Color.Empty ? Color.Black : c;

    // ── CSS2 outline (Task 9) ────────────────────────────────────────────

    /// <summary>
    /// Paints a CSS outline ring around the border box.
    /// </summary>
    private static void PaintOutline(SkiaRenderContext g, LayoutBox box)
    {
        var style = box.Element?.Style;
        if (style == null ||
            style.OutlineStyle == BorderStyleValue.None ||
            style.OutlineWidth <= 0f)
            return;

        var rect = GetTableGridBorderRect(box);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        const float OutlineOffset = 0f;
        float w = Math.Max(1f, style.OutlineWidth);
        float x = rect.X - OutlineOffset - w / 2f;
        float y = rect.Y - OutlineOffset - w / 2f;
        float width = rect.Width + 2f * (OutlineOffset + w / 2f);
        float height = rect.Height + 2f * (OutlineOffset + w / 2f);

        Color background = ResolveLocalBackground(box.Element, Color.White);
        Color color = style.OutlineColorInvert
            ? RelativeLuminance(background) < 0.5f ? Color.White : Color.Black
            : BorderColorOrBlack(style.OutlineColor);

        if (style.OutlineStyle is BorderStyleValue.Dotted or BorderStyleValue.Dashed)
        {
            // Same dots and dashes as borders, on a ring just outside the box.
            var ring = new RectangleF(x - w / 2f, y - w / 2f, width + w, height + w);
            foreach (var side in new[] { BorderSide.Top, BorderSide.Right,
                                         BorderSide.Bottom, BorderSide.Left })
                PaintSimpleSide(g, ring, w, style.OutlineStyle, color, side, w, w);
            return;
        }

        // Filled, not stroked: fills snap to pixels the same way the control's
        // face does, while an antialiased stroke leaves a seam between them.
        using var fill = CreateFillPaint(color);
        g.FillRectangle(fill, rect.X - w, rect.Y - w, rect.Width + 2f * w, w);
        g.FillRectangle(fill, rect.X - w, rect.Bottom, rect.Width + 2f * w, w);
        g.FillRectangle(fill, rect.X - w, rect.Y, w, rect.Height);
        g.FillRectangle(fill, rect.Right, rect.Y, w, rect.Height);
    }

    private static void PaintFocusedElementOutline(
        SkiaRenderContext g, LayoutBox rootBox, DomElement? focusedElement)
    {
        if (focusedElement?.Style is not { } style ||
            style.OutlineStyle != BorderStyleValue.None && style.OutlineWidth > 0f)
            return;

        RectangleF? bounds = null;
        foreach (var box in rootBox.Descendants())
        {
            if (!ReferenceEquals(box.Element, focusedElement) ||
                box.Width <= 0f || box.Height <= 0f ||
                box.Element?.Style?.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse)
                continue;

            var rect = box.BorderRect;
            if (rect.Width <= 0f || rect.Height <= 0f)
                continue;

            if (bounds is { } current)
            {
                float left = Math.Min(current.Left, rect.Left);
                float top = Math.Min(current.Top, rect.Top);
                float right = Math.Max(current.Right, rect.Right);
                float bottom = Math.Max(current.Bottom, rect.Bottom);
                bounds = new RectangleF(left, top, right - left, bottom - top);
            }
            else
            {
                bounds = rect;
            }
        }

        if (bounds is not { } focusRect)
            return;

        const float outlineWidth = 1f;
        const float outlineOffset = 0f;
        float x = focusRect.X - outlineOffset - outlineWidth / 2f;
        float y = focusRect.Y - outlineOffset - outlineWidth / 2f;
        float width = focusRect.Width + 2f * (outlineOffset + outlineWidth / 2f);
        float height = focusRect.Height + 2f * (outlineOffset + outlineWidth / 2f);
        using var dash = SKPathEffect.CreateDash([1f, 1f], 0f);
        Color background = ResolveLocalBackground(focusedElement,
            Color.White);
        Color focusColor = RelativeLuminance(background) < 0.5f
            ? Color.White
            : Color.Black;
        using var pen = CreateStrokePaint(focusColor, outlineWidth);
        pen.PathEffect = dash;
        g.DrawRectangle(pen, x, y, width, height);
    }

    /// <summary>
    /// CSS2 empty-cells:hide — a fully empty cell paints neither background
    /// nor border.  The property is read from the cell itself OR the owning
    /// TABLE (the common authoring position — empty-cells is not wired into
    /// ComputedStyle.Inherit, so a table-level declaration never reaches the
    /// cells' computed styles).  Only applies in the separated-borders model;
    /// a collapsed table keeps its shared grid lines.
    /// </summary>
    private static bool ShouldConcealEmptyCell(LayoutBox box)
    {
        if (box.BoxType != BoxType.TableCell || box.Element == null)
            return false;

        bool hide = box.Element.Style?.EmptyCells == EmptyCellsValue.Hide;
        bool collapsedTable = false;
        for (var p = box.Parent; p != null; p = p.Parent)
        {
            if (p.BoxType != BoxType.Table) continue;
            hide |= p.Element?.Style?.EmptyCells == EmptyCellsValue.Hide;
            collapsedTable = p.Element?.Style?.BorderCollapse == BorderCollapseValue.Collapse;
            break;
        }

        return hide && !collapsedTable && box.Children.Count == 0;
    }

    // A cell of a table drawn with the BORDER attribute's raised frame.
    // BORDERCOLOR keeps the rules flat, as it does the frame.
    private static bool IsInBevelledTable(LayoutBox cell)
    {
        if (cell.Element?.HasAttr("bordercolor") == true) return false;
        for (var box = cell.Parent; box != null; box = box.Parent)
            if (box.Element is { TagName: "table" } table)
                return UsesLegacyTableFrame(box) && !table.HasAttr("bordercolor");
        return false;
    }

    private static bool UsesLegacyTableFrame(LayoutBox box) =>
        box.Element is { TagName: "table" } table &&
        table.HasAttr("border") && box.BorderTop > 0 &&
        table.Style?.OwnBorderTopStyle != true;

    private static void PaintTableOuterBorder(SkiaRenderContext g, LayoutBox box)
    {
        var rect = GetTableGridBorderRect(box);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        float w = Math.Max(1, box.BorderTop);
        Color background = ResolveLocalBackground(box.Element, Color.White);
        Color surroundingBackground = ResolveLocalBackground(
            box.Element?.Parent as DomElement, Color.White);
        Color light = EnsureBevelContrast(
            Color.White, surroundingBackground, preferLighter: true);
        Color dark = EnsureBevelContrast(Color.FromArgb(0x80, 0x80, 0x80), background, preferLighter: false);
        // BORDERCOLOR flattens the bevel to one colour, as IE did.
        if (box.Element?.HasAttr("bordercolor") == true && box.Element.Style is { } style)
            light = dark = style.BorderTopColor;
        using var brushDark = CreateFillPaint(dark, antialias: false);
        using var brushLight = CreateFillPaint(light, antialias: false);

        FillBevelFrame(g, rect, w, brushLight, brushDark);
    }

    /// <summary>The boxes the two overlay passes below can paint. Callers that
    /// repaint every frame cache this instead of walking the tree each time.</summary>
    internal static List<LayoutBox> CollectOverlayBoxes(LayoutBox root)
    {
        var layers = OverlayLayers(root);
        return root.Descendants().Prepend(root)
            .Where(box => (UsesLegacyTableFrame(box) ||
                    box.Element is { TagName: "input" or "button" or "select" or "textarea" }) &&
                !IsUnderLayer(box, layers))
            .ToList();
    }

    private static bool IsOffScreen(SKCanvas canvas, LayoutBox box)
    {
        var rect = box.BorderRect;
        // Padded so that a bevel on the viewport edge is never dropped.
        return canvas.QuickReject(new SKRect(
            rect.Left - 8, rect.Top - 8, rect.Right + 8, rect.Bottom + 8));
    }

    internal static void PaintLegacyTableBorders(SKCanvas canvas, LayoutBox root,
        IReadOnlyList<LayoutBox>? overlayBoxes = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(root);

        using var context = new SkiaRenderContext(canvas);
        foreach (var box in overlayBoxes ?? CollectOverlayBoxes(root))
        {
            if (UsesLegacyTableFrame(box) && !IsOffScreen(canvas, box))
                PaintTableOuterBorder(context, box);
        }
    }

    internal static void PaintNativeControlBorders(
        SKCanvas canvas, LayoutBox root, DomElement? pressedElement = null,
        bool redrawAuthoredBorders = false, DomElement? focusedElement = null,
        IReadOnlyList<LayoutBox>? overlayBoxes = null)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(root);

        using var context = new SkiaRenderContext(canvas);
        foreach (var box in overlayBoxes ?? CollectOverlayBoxes(root))
        {
            var element = box.Element;
            if (element == null || !ReferenceEquals(element.LayoutBox, box) ||
                IsOffScreen(canvas, box))
                continue;

            string type = element.TagName == "input"
                ? element.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant()
                : "";
            var style = element.Style ?? new ComputedStyle();
            bool disabled = element.HasAttr("disabled");
            var rect = box.BorderRect;

            if (element.TagName == "button" ||
                element.TagName == "input" &&
                type is "submit" or "reset" or "button")
            {
                if (HasAuthoredControlBorder(style))
                {
                    if (redrawAuthoredBorders)
                        PaintAuthoredControlBorder(context, box, style,
                            style.OwnBackground && style.BackgroundColor != Color.Transparent
                                ? style.BackgroundColor : Color.FromArgb(0xC0, 0xC0, 0xC0));
                    continue;
                }

                Color face = disabled
                    ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                    : Color.FromArgb(0xC0, 0xC0, 0xC0);
                if (ReferenceEquals(element, pressedElement))
                    PaintSunkenRect(context, rect, 2, face);
                else
                    PaintRaisedRect(context, rect, 2, face);
                continue;
            }

            if (element.TagName == "select")
            {
                if (HasAuthoredControlBorder(style))
                {
                    if (redrawAuthoredBorders)
                        PaintAuthoredControlBorder(context, box, style,
                            style.OwnBackground && style.BackgroundColor != Color.Transparent
                                ? style.BackgroundColor : Color.White);
                    continue;
                }

                PaintSunkenRect(context, rect, 2, disabled
                    ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                    : Color.White);
                continue;
            }

            if (element.TagName == "textarea")
            {
                if (HasAuthoredControlBorder(style))
                {
                    if (redrawAuthoredBorders)
                        PaintAuthoredControlBorder(context, box, style,
                            style.OwnBackground && style.BackgroundColor != Color.Transparent
                                ? style.BackgroundColor : Color.White);
                    continue;
                }

                Color face = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                    : style.OwnBackground && style.BackgroundColor != Color.Transparent
                        ? style.BackgroundColor
                        : Color.White;
                PaintSunkenRect(context, rect, 2, face);
                continue;
            }

            if (element.TagName != "input")
                continue;

            if (type == "file")
            {
                Color outer = disabled
                    ? Color.FromArgb(0xD0, 0xD0, 0xD0)
                    : Color.FromArgb(0xC0, 0xC0, 0xC0);
                PaintSunkenRect(context, rect, 1, outer);
                var face = box.ContentRect;
                float buttonWidth = Math.Min(92f, Math.Max(34f, rect.Width - 8f));
                var buttonRect = new RectangleF(
                    face.Right - buttonWidth - 2, face.Y + 2,
                    buttonWidth, Math.Max(1f, face.Height - 4));
                Color buttonFace = disabled
                    ? Color.FromArgb(0xD8, 0xD8, 0xD8)
                    : Color.FromArgb(0xE0, 0xE0, 0xE0);
                if (ReferenceEquals(element, pressedElement))
                    PaintSunkenRect(context, buttonRect, 2, buttonFace);
                else
                    PaintRaisedRect(context, buttonRect, 2, buttonFace);
                continue;
            }

            if (type is "checkbox" or "radio" or "hidden" or "image")
                continue;

            Color inputFace = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                : style.OwnBackground && style.BackgroundColor != Color.Transparent
                    ? style.BackgroundColor
                    : Color.White;
            if (HasAuthoredControlBorder(style))
            {
                if (redrawAuthoredBorders)
                    PaintAuthoredControlBorder(context, box, style,
                        style.OwnBackground && style.BackgroundColor != Color.Transparent
                            ? style.BackgroundColor : Color.White);
                continue;
            }

            PaintSunkenRect(context, rect, 2, inputFace);
        }
    }

    private static void PaintCollapsedTableOuterBorder(
        SkiaRenderContext g, LayoutBox box, ComputedStyle style)
    {
        var rect = GetTableGridBorderRect(box);
        var cells = box.Descendants()
            .Where(cell => cell.Element?.TagName is "td" or "th")
            .OrderBy(cell => cell.BorderRect.Top)
            .ThenBy(cell => cell.BorderRect.Left)
            .ToList();
        if (cells.Count == 0)
        {
            PaintCssOuterBorder(g, box, style, rect);
            return;
        }

        float topRow = cells.Min(cell => cell.BorderRect.Top);
        float bottomRow = cells.Max(cell => cell.BorderRect.Bottom);
        var firstRow = cells.Where(cell => Math.Abs(cell.BorderRect.Top - topRow) < 0.5f).ToList();
        var lastRow = cells.Where(cell => Math.Abs(cell.BorderRect.Bottom - bottomRow) < 0.5f).ToList();
        var firstColumn = cells.GroupBy(cell => MathF.Round(cell.BorderRect.Left))
            .OrderBy(group => group.Key).First().ToList();
        var lastColumn = cells.GroupBy(cell => MathF.Round(cell.BorderRect.Right))
            .OrderByDescending(group => group.Key).First().ToList();

        PaintHorizontal(style.BorderTopStyle, style.BorderTopColor, box.BorderTop,
            BorderSide.Top, style.OwnBorderTopStyle,
            ExtendHorizontalCorners(firstRow
                .Where(cell => cell.Element?.Style?.BorderTopStyle != BorderStyleValue.Hidden)
                .Select(cell => (cell.BorderRect.Left, cell.BorderRect.Right)).ToList(),
                IsVisibleBorder(firstRow.OrderBy(cell => cell.BorderRect.Left).FirstOrDefault(),
                    BorderSide.Top),
                IsVisibleBorder(firstRow.OrderByDescending(cell => cell.BorderRect.Right).FirstOrDefault(),
                    BorderSide.Top)));
        PaintHorizontal(style.BorderBottomStyle, style.BorderBottomColor, box.BorderBottom,
            BorderSide.Bottom, style.OwnBorderBottomStyle,
            ExtendHorizontalCorners(lastRow
                .Where(cell => cell.Element?.Style?.BorderBottomStyle != BorderStyleValue.Hidden)
                .Select(cell => (cell.BorderRect.Left, cell.BorderRect.Right)).ToList(),
                IsVisibleBorder(lastRow.OrderBy(cell => cell.BorderRect.Left).FirstOrDefault(),
                    BorderSide.Bottom),
                IsVisibleBorder(lastRow.OrderByDescending(cell => cell.BorderRect.Right).FirstOrDefault(),
                    BorderSide.Bottom)));
        PaintVertical(style.BorderLeftStyle, style.BorderLeftColor, box.BorderLeft,
            BorderSide.Left, style.OwnBorderLeftStyle,
            ExtendVerticalCorners(firstColumn
                .Where(cell => cell.Element?.Style?.BorderLeftStyle != BorderStyleValue.Hidden)
                .Select(cell => (cell.BorderRect.Top, cell.BorderRect.Bottom)).ToList(),
                IsVisibleBorder(firstColumn.OrderBy(cell => cell.BorderRect.Top).FirstOrDefault(),
                    BorderSide.Left),
                IsVisibleBorder(firstColumn.OrderByDescending(cell => cell.BorderRect.Bottom).FirstOrDefault(),
                    BorderSide.Left)));
        PaintVertical(style.BorderRightStyle, style.BorderRightColor, box.BorderRight,
            BorderSide.Right, style.OwnBorderRightStyle,
            ExtendVerticalCorners(lastColumn
                .Where(cell => cell.Element?.Style?.BorderRightStyle != BorderStyleValue.Hidden)
                .Select(cell => (cell.BorderRect.Top, cell.BorderRect.Bottom)).ToList(),
                IsVisibleBorder(lastColumn.OrderBy(cell => cell.BorderRect.Top).FirstOrDefault(),
                    BorderSide.Right),
                IsVisibleBorder(lastColumn.OrderByDescending(cell => cell.BorderRect.Bottom).FirstOrDefault(),
                    BorderSide.Right)));

        bool IsVisibleBorder(LayoutBox? cell, BorderSide side) =>
            cell?.Element?.Style is not { } cellStyle ||
            (side switch
            {
                BorderSide.Top => cellStyle.BorderTopStyle,
                BorderSide.Right => cellStyle.BorderRightStyle,
                BorderSide.Bottom => cellStyle.BorderBottomStyle,
                _ => cellStyle.BorderLeftStyle
            }) != BorderStyleValue.Hidden;

        List<(float Start, float End)> ExtendHorizontalCorners(
            List<(float Start, float End)> spans, bool extendStart, bool extendEnd)
        {
            if (spans.Count == 0) return spans;
            spans.Sort((left, right) => left.Start.CompareTo(right.Start));
            if (extendStart) spans[0] = (rect.Left, spans[0].End);
            if (extendEnd) spans[^1] = (spans[^1].Start, rect.Right);
            return spans;
        }

        List<(float Start, float End)> ExtendVerticalCorners(
            List<(float Start, float End)> spans, bool extendStart, bool extendEnd)
        {
            if (spans.Count == 0) return spans;
            spans.Sort((top, bottom) => top.Start.CompareTo(bottom.Start));
            if (extendStart) spans[0] = (rect.Top, spans[0].End);
            if (extendEnd) spans[^1] = (spans[^1].Start, rect.Bottom);
            return spans;
        }

        void PaintHorizontal(BorderStyleValue borderStyle, Color color, float width,
            BorderSide side, bool explicitlyStyled, IEnumerable<(float Start, float End)> spans)
        {
            if (borderStyle == BorderStyleValue.Hidden || width <= 0f) return;
            foreach (var (start, end) in spans)
            {
                var clip = new RectangleF(start, side == BorderSide.Top ? rect.Top : rect.Bottom - width,
                    Math.Max(0f, end - start), width);
                PaintClippedSide(clip, borderStyle, color, width, side, explicitlyStyled);
            }
        }

        void PaintVertical(BorderStyleValue borderStyle, Color color, float width,
            BorderSide side, bool explicitlyStyled, IEnumerable<(float Start, float End)> spans)
        {
            if (borderStyle == BorderStyleValue.Hidden || width <= 0f) return;
            foreach (var (start, end) in spans)
            {
                var clip = new RectangleF(side == BorderSide.Left ? rect.Left : rect.Right - width,
                    start, width, Math.Max(0f, end - start));
                PaintClippedSide(clip, borderStyle, color, width, side, explicitlyStyled);
            }
        }

        void PaintClippedSide(RectangleF clip, BorderStyleValue borderStyle, Color color,
            float width, BorderSide side, bool explicitlyStyled)
        {
            int state = g.Save();
            try
            {
                g.SetClip(clip);
                PaintBorderSide(g, rect, width, borderStyle, BorderColorOrBlack(color),
                    side, Color.White, 0f, 0f, explicitlyStyled);
            }
            finally
            {
                g.Restore(state);
            }
        }
    }

    private static void PaintCssOuterBorder(SkiaRenderContext g, LayoutBox box,
        ComputedStyle style, RectangleF rect)
    {
        PaintBorderSide(g, rect, box.BorderTop, style.BorderTopStyle,
            BorderColorOrBlack(style.BorderTopColor), BorderSide.Top, Color.White, 0f, 0f,
            style.OwnBorderTopStyle);
        PaintBorderSide(g, rect, box.BorderRight, style.BorderRightStyle,
            BorderColorOrBlack(style.BorderRightColor), BorderSide.Right, Color.White, 0f, 0f,
            style.OwnBorderRightStyle);
        PaintBorderSide(g, rect, box.BorderBottom, style.BorderBottomStyle,
            BorderColorOrBlack(style.BorderBottomColor), BorderSide.Bottom, Color.White, 0f, 0f,
            style.OwnBorderBottomStyle);
        PaintBorderSide(g, rect, box.BorderLeft, style.BorderLeftStyle,
            BorderColorOrBlack(style.BorderLeftColor), BorderSide.Left, Color.White, 0f, 0f,
            style.OwnBorderLeftStyle);
    }

    /// <summary>3-D sunken frame placeholder for frame/iframe boxes.</summary>
    private static void PaintFramePlaceholder(SkiaRenderContext g, LayoutBox box)
    {
        var rect = box.BorderRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        using var bg = CreateFillPaint(Color.FromArgb(0xC0, 0xC0, 0xC0));
        g.FillRectangle(bg, rect);
        PaintSunkenRect(g, rect, 2, Color.FromArgb(0xC0, 0xC0, 0xC0));
    }

    /// <summary>
    /// &lt;hr&gt;: SIZE thick 3-D inset rule; NOSHADE draws a flat grey bar.
    /// Width/size/alignment were resolved during layout.
    /// </summary>
    private void PaintHr(SkiaRenderContext g, LayoutBox box)
    {
        var elem = box.Element!;
        var style = elem.Style;
        bool noshade = elem.HasAttr("noshade");

        // HTML COLOR is a presentational attribute, not a CSS border colour,
        // so make it authoritative at paint time too.  This also keeps the
        // renderer robust if a caller builds a layout tree without running
        // the normal style-attribute pass first.
        Color color = ParseHtmlColor(elem.GetAttr("color") ?? string.Empty);
        if (color == Color.Empty && style != null)
            color = style.BorderTopColor != Color.Empty
                ? style.BorderTopColor
                : style.Color;
        if (color == Color.Empty)
            color = Color.Black;

        var rect = box.ContentRect;
        float x1 = rect.X;
        float x2 = rect.X + rect.Width;
        int thick = Math.Max(1, (int)Math.Round(box.Height));

        if (noshade || ParseHtmlColor(elem.GetAttr("color") ?? string.Empty) != Color.Empty)
        {
            // NOSHADE and COLOR both give a flat rule in the authored colour.
            g.FillRectangle(FillPaintFor(color),
                x1, rect.Y, rect.Width, thick);
            return;
        }

        // 3-D inset: keep the authored colour while deriving a darker top and
        // lighter bottom shade.  A coloured <hr> therefore stays coloured in
        // both NOSHADE and the default 3-D presentation.
        var background = ResolveLocalBackground(elem, Color.White);
        var dark = EnsureBevelContrast(Shade(color, 0.55f), background, preferLighter: false);
        var light = EnsureBevelContrast(Tint(color, 0.65f), background, preferLighter: true);
        int half = (thick + 1) / 2;
        // Filled rows, not stroked lines: 1px strokes vanish under gesture zoom.
        for (int i = 0; i < thick; i++)
        {
            float y = rect.Y + i;
            g.FillRectangle(FillPaintFor(i < half ? dark : light), x1, y - 0.5f, x2 - x1, 1f);
        }
    }

    private static Color Shade(Color color, float factor) =>
        Color.FromArgb(color.A,
            (int)Math.Round(color.R * factor),
            (int)Math.Round(color.G * factor),
            (int)Math.Round(color.B * factor));

    private static Color Tint(Color color, float factor) =>
        Color.FromArgb(color.A,
            (int)Math.Round(color.R + (255 - color.R) * factor),
            (int)Math.Round(color.G + (255 - color.G) * factor),
            (int)Math.Round(color.B + (255 - color.B) * factor));

    private enum BorderSide { Top, Right, Bottom, Left }

    private static void PaintBorderSide(SkiaRenderContext g, RectangleF rect, float width,
        BorderStyleValue bStyle, Color color, BorderSide side, Color background,
        float nearCornerWidth, float farCornerWidth, bool authoredStyle)
    {
        if (width <= 0) return;

        if (bStyle == BorderStyleValue.Hidden ||
            (bStyle == BorderStyleValue.None && authoredStyle))
            return;

        if (bStyle == BorderStyleValue.None)
        {
            // A positive box border with no resolvable style can only have
            // come from an HTML attribute (img/table BORDER), table cell
            // rules or the fieldset UA rule — those paint as the era
            // default: solid.
            bStyle = BorderStyleValue.Solid;
        }

        if (rect.Width <= 0 || rect.Height <= 0) return;

        int w = Math.Max(1, (int)Math.Round(width));

        if (bStyle is BorderStyleValue.Groove or BorderStyleValue.Ridge
                   or BorderStyleValue.Inset or BorderStyleValue.Outset)
        {
            Paint3DBorder(g, rect, bStyle, w, color, side, background,
                nearCornerWidth, farCornerWidth);
            return;
        }

        if (bStyle == BorderStyleValue.Double)
        {
            PaintDoubleBorder(g, rect, w, color, side, nearCornerWidth, farCornerWidth);
            return;
        }

        PaintSimpleSide(g, rect, Math.Max(1f, width), bStyle, color, side,
            nearCornerWidth, farCornerWidth);
    }

    private static void PaintDottedSide(
        SkiaRenderContext g, RectangleF rect, float diameter, Color color,
        BorderSide side)
    {
        bool horizontal = side is BorderSide.Top or BorderSide.Bottom;
        float axisStart = horizontal ? rect.Left : rect.Top;
        float axisEnd = horizontal ? rect.Right : rect.Bottom;
        float crossStart = side switch
        {
            BorderSide.Top => rect.Top,
            BorderSide.Bottom => rect.Bottom - diameter,
            BorderSide.Left => rect.Left,
            _ => rect.Right - diameter
        };

        // Centre a dot on each corner so adjacent sides share it.
        float centerSpan = Math.Max(0f, axisEnd - axisStart - diameter);
        int gaps = centerSpan > 0f
            ? Math.Max(1, (int)MathF.Round(centerSpan / (diameter * 2f)))
            : 0;
        float pitch = gaps > 0 ? centerSpan / gaps : 0f;
        float firstCenter = axisStart + diameter / 2f;
        using var brush = CreateFillPaint(color);

        for (int i = 0; i <= gaps; i++)
        {
            float center = firstCenter + i * pitch;
            if (horizontal)
                g.FillEllipse(brush, center - diameter / 2f,
                    crossStart, diameter, diameter);
            else
                g.FillEllipse(brush, crossStart, center - diameter / 2f,
                    diameter, diameter);
        }
    }

    /// <summary>Draws border scanlines with mitered endpoints and CSS-scaled dash spacing.</summary>
    private static void PaintSimpleSide(SkiaRenderContext g, RectangleF rect, float w,
        BorderStyleValue style, Color color, BorderSide side,
        float nearCornerWidth, float farCornerWidth)
    {
        // A 1px line on a fractional position smears or covers 1 or 2 device
        // pixels (100% zoom included), so plain borders are snapped to whole ones.
        if (CrispRects && style == BorderStyleValue.Solid &&
            nearCornerWidth == 0f && farCornerWidth == 0f)
        {
            FillSnappedSide(g, rect, w, color, side);
            return;
        }

        using var clip = new Region(GetBorderPolygon(
            rect, w, side, nearCornerWidth, farCornerWidth));
        int state = g.Save();
        using var brush = CreateFillPaint(color);
        float dashLength = Math.Max(3f, w * 2f);
        float dashGap = Math.Max(2f, w);
        bool horizontal = side is BorderSide.Top or BorderSide.Bottom;
        float axisStart = horizontal ? rect.Left : rect.Top;
        float axisEnd = horizontal ? rect.Right : rect.Bottom;
        float crossStart = side switch
        {
            BorderSide.Top => rect.Top,
            BorderSide.Bottom => rect.Bottom - w,
            BorderSide.Left => rect.Left,
            _ => rect.Right - w
        };

        try
        {
            g.SetClip(clip, SKClipOperation.Intersect);
            if (style == BorderStyleValue.Dotted)
            {
                PaintDottedSide(g, rect, w, color, side);
            }
            else if (style == BorderStyleValue.Dashed)
            {
                float span = axisEnd - axisStart;
                int dashCount = Math.Max(1,
                    (int)MathF.Floor((span + dashGap) / (dashLength + dashGap)));
                // Both ends of a side get a dash so adjacent sides meet in a
                // solid corner; the leftover length is shared between the gaps.
                float paintedDashes = dashCount > 1 ? dashLength : span;
                float gap = dashCount > 1
                    ? (span - dashCount * dashLength) / (dashCount - 1)
                    : 0f;
                float position = axisStart;
                for (int i = 0; i < dashCount; i++)
                {
                    if (horizontal)
                        g.FillRectangle(brush, position, crossStart, paintedDashes, w);
                    else
                        g.FillRectangle(brush, crossStart, position, w, paintedDashes);
                    position += paintedDashes + gap;
                }
            }
            else if (horizontal)
            {
                g.FillRectangle(brush, axisStart, crossStart, axisEnd - axisStart, w);
            }
            else
            {
                g.FillRectangle(brush, crossStart, axisStart, w, axisEnd - axisStart);
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    // Halves always round up. MathF.Round's round-to-even would move a box and
    // the child inside its border by different amounts.
    private static float SnapToDevice(float v) =>
        MathF.Floor(v * DeviceScale + 0.5f) / DeviceScale;

    private static void FillSnappedSide(
        SkiaRenderContext g, RectangleF rect, float w, Color color, BorderSide side)
    {
        // A border ends where its content's fill starts, so both edges are
        // snapped. Scaling the width alone left a gap at 150% zoom.
        float minimum = 1f / DeviceScale;

        using var brush = CreateFillPaint(color);
        if (side is BorderSide.Top or BorderSide.Bottom)
        {
            float thickness = side == BorderSide.Top
                ? SnapToDevice(rect.Top + w) - SnapToDevice(rect.Top)
                : SnapToDevice(rect.Bottom) - SnapToDevice(rect.Bottom - w);
            thickness = MathF.Max(minimum, thickness);
            float y = side == BorderSide.Top ? SnapToDevice(rect.Top) : SnapToDevice(rect.Bottom) - thickness;
            g.FillRectangle(brush, SnapToDevice(rect.Left), y, SnapToDevice(rect.Right) - SnapToDevice(rect.Left), thickness);
        }
        else
        {
            float thickness = side == BorderSide.Left
                ? SnapToDevice(rect.Left + w) - SnapToDevice(rect.Left)
                : SnapToDevice(rect.Right) - SnapToDevice(rect.Right - w);
            thickness = MathF.Max(minimum, thickness);
            float x = side == BorderSide.Left ? SnapToDevice(rect.Left) : SnapToDevice(rect.Right) - thickness;
            g.FillRectangle(brush, x, SnapToDevice(rect.Top), thickness, SnapToDevice(rect.Bottom) - SnapToDevice(rect.Top));
        }
    }

    private static PointF[] GetBorderPolygon(RectangleF rect, float width, BorderSide side,
        float nearCornerWidth, float farCornerWidth)
    {
        float maxCorner = side is BorderSide.Top or BorderSide.Bottom ? rect.Width : rect.Height;
        float near = Math.Clamp(nearCornerWidth, 0f, maxCorner);
        float far = Math.Clamp(farCornerWidth, 0f, maxCorner);
        return side switch
        {
            BorderSide.Top => [
                new PointF(rect.Left, rect.Top), new PointF(rect.Right, rect.Top),
                new PointF(rect.Right - far, rect.Top + width),
                new PointF(rect.Left + near, rect.Top + width)],
            BorderSide.Right => [
                new PointF(rect.Right, rect.Top), new PointF(rect.Right, rect.Bottom),
                new PointF(rect.Right - width, rect.Bottom - far),
                new PointF(rect.Right - width, rect.Top + near)],
            BorderSide.Bottom => [
                new PointF(rect.Right, rect.Bottom), new PointF(rect.Left, rect.Bottom),
                new PointF(rect.Left + near, rect.Bottom - width),
                new PointF(rect.Right - far, rect.Bottom - width)],
            _ => [
                new PointF(rect.Left, rect.Bottom), new PointF(rect.Left, rect.Top),
                new PointF(rect.Left + width, rect.Top + near),
                new PointF(rect.Left + width, rect.Bottom - far)]
        };
    }

    private static void GetBorderSpan(RectangleF rect, BorderSide side, int offset,
        int sideWidth, float nearCornerWidth, float farCornerWidth,
        out float start, out float end)
    {
        float fraction = (offset + 0.5f) / sideWidth;
        bool horizontal = side is BorderSide.Top or BorderSide.Bottom;
        float lengthStart = horizontal ? rect.Left : rect.Top;
        float lengthEnd = horizontal ? rect.Right : rect.Bottom;
        start = lengthStart + nearCornerWidth * fraction;
        end = lengthEnd - farCornerWidth * fraction;
    }

    private static void DrawBorderScanline(SkiaRenderContext g, SKPaint brush, RectangleF rect,
        BorderSide side, int offset, float start, float end)
    {
        if (end <= start) return;
        if (side is BorderSide.Top or BorderSide.Bottom)
        {
            float y = side == BorderSide.Top ? rect.Top + offset : rect.Bottom - offset - 1;
            g.FillRectangle(brush, start, y, end - start, 1f);
        }
        else
        {
            float x = side == BorderSide.Left ? rect.Left + offset : rect.Right - offset - 1;
            g.FillRectangle(brush, x, start, 1f, end - start);
        }
    }

    // A coloured bevel keeps its hue on any background. The contrast fallback
    // swaps in shades of the background, which hid e.g. yellow on pink.
    private static bool IsTinted(Color c) =>
        Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B)) > 24;

    private static void Paint3DBorder(SkiaRenderContext g, RectangleF rect,
        BorderStyleValue style, int w, Color baseColor, BorderSide side, Color background,
        float nearCornerWidth, float farCornerWidth)
    {
        if (w < 1) return;

        Color light = EnsureBevelContrast(ControlPaint.LightLight(baseColor), background, preferLighter: true);
        Color midLight = EnsureBevelContrast(ControlPaint.Light(baseColor), background, preferLighter: true);
        Color dark = EnsureBevelContrast(ControlPaint.Dark(baseColor), background, preferLighter: false);
        Color darkDark = EnsureBevelContrast(ControlPaint.DarkDark(baseColor), background, preferLighter: false);

        bool topLeft = side is BorderSide.Top or BorderSide.Left;
        bool raised = style is BorderStyleValue.Ridge or BorderStyleValue.Outset;
        using var clip = new Region(GetBorderPolygon(
            rect, w, side, nearCornerWidth, farCornerWidth));
        int state = g.Save();
        try
        {
            // A 1px corner is one pixel on the miter, which both aliased clips
            // can reject. Let the sides overlap there instead.
            if (w > 1) g.SetClip(clip, SKClipOperation.Intersect);

            if (style is BorderStyleValue.Inset or BorderStyleValue.Outset)
            {
                Color shade = (raised == topLeft) ? light : darkDark;
                if (IsTinted(baseColor) || NeedsStrongBevelOutline(background))
                {
                    shade = IsTinted(baseColor)
                        ? raised == topLeft ? Tint(baseColor, 0.55f) : Shade(baseColor, 0.45f)
                        : raised == topLeft ? BevelHighlightColor(background) : BevelShadowColor(background);
                }
                using var brush = CreateFillPaint(shade);
                switch (side)
                {
                    case BorderSide.Top: g.FillRectangle(brush, rect.Left, rect.Top, rect.Width, w); break;
                    case BorderSide.Bottom: g.FillRectangle(brush, rect.Left, rect.Bottom - w, rect.Width, w); break;
                    case BorderSide.Left: g.FillRectangle(brush, rect.Left, rect.Top, w, rect.Height); break;
                    case BorderSide.Right: g.FillRectangle(brush, rect.Right - w, rect.Top, w, rect.Height); break;
                }
                return;
            }

            // Groove and ridge are two-tone borders. Split each side along
            // its width, while the clipped trapezoid joins the bands at corners.
            bool outerLight = raised == topLeft;
            Color outer = outerLight ? light : darkDark;
            Color inner = outerLight ? dark : midLight;
            if (IsTinted(baseColor) || NeedsStrongBevelOutline(background))
            {
                if (IsTinted(baseColor))
                {
                    // Same pair as inset/outset, so all four read as 3D.
                    Color tint = Tint(baseColor, 0.55f), shadow = Shade(baseColor, 0.45f);
                    outer = outerLight ? tint : shadow;
                    inner = outerLight ? shadow : tint;
                }
                else
                {
                    outer = outerLight ? BevelHighlightColor(background) : BevelShadowColor(background);
                    inner = outerLight ? BevelShadowColor(background) : BevelHighlightColor(background);
                }
            }

            int first = Math.Max(1, w / 2);
            int second = Math.Max(1, w - first);
            using var outerBrush = CreateFillPaint(outer, antialias: false);
            using var innerBrush = CreateFillPaint(inner, antialias: false);

            void FillBand(SKPaint brush, int startOffset, int endOffset)
            {
                if (endOffset <= startOffset) return;
                float bandStart = startOffset == 0 ? 0f : startOffset - 0.5f;
                float bandEnd = endOffset == w ? w : endOffset + 0.5f;
                float bandWidth = bandEnd - bandStart;
                if (side is BorderSide.Top or BorderSide.Bottom)
                {
                    float y = side == BorderSide.Top
                        ? rect.Top + bandStart
                        : rect.Bottom - w + bandStart;
                    g.FillRectangle(brush, rect.Left, y, rect.Width, bandWidth);
                }
                else
                {
                    float x = side == BorderSide.Left
                        ? rect.Left + bandStart
                        : rect.Right - w + bandStart;
                    g.FillRectangle(brush, x, rect.Top, bandWidth, rect.Height);
                }
            }

            if (topLeft)
            {
                FillBand(outerBrush, 0, first);
                FillBand(innerBrush, first, w);
            }
            else
            {
                FillBand(innerBrush, 0, second);
                FillBand(outerBrush, second, w);
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    private static void PaintDoubleBorder(SkiaRenderContext g, RectangleF rect, int w,
        Color color, BorderSide side, float nearCornerWidth, float farCornerWidth)
    {
        if (w < 3)
        {
            PaintSimpleSide(g, rect, w, BorderStyleValue.Solid, color, side,
                nearCornerWidth, farCornerWidth);
            return;
        }

        int line = Math.Max(1, w / 3);
        int secondLineStart = w - line;
        using var brush = CreateFillPaint(color);
        for (int offset = 0; offset < w; offset++)
        {
            if (offset < line || offset >= secondLineStart)
            {
                GetBorderSpan(rect, side, offset, w, nearCornerWidth, farCornerWidth,
                    out float start, out float end);
                DrawBorderScanline(g, brush, rect, side, offset, start, end);
            }
        }
    }

    private static void PaintDoublePerimeter(
        SkiaRenderContext g, RectangleF rect, float borderWidth, Color color)
    {
        int width = Math.Max(1, (int)Math.Round(borderWidth));
        if (width < 3)
        {
            PaintSimpleSide(g, rect, width, BorderStyleValue.Solid,
                color, BorderSide.Top, 0f, 0f);
            PaintSimpleSide(g, rect, width, BorderStyleValue.Solid,
                color, BorderSide.Right, 0f, 0f);
            PaintSimpleSide(g, rect, width, BorderStyleValue.Solid,
                color, BorderSide.Bottom, 0f, 0f);
            PaintSimpleSide(g, rect, width, BorderStyleValue.Solid,
                color, BorderSide.Left, 0f, 0f);
            return;
        }

        int lineWidth = Math.Max(1, width / 3);
        int innerLineStart = width - lineWidth;
        using var brush = CreateFillPaint(color, antialias: false);

        // Build both rectangular rules from overlapping side fills instead
        // of independently mitering four scanline sets. The overlap closes
        // the single-pixel corner pinholes caused by fractional raster scale.
        g.FillRectangle(brush, rect.Left, rect.Top,
            rect.Width, lineWidth);
        g.FillRectangle(brush, rect.Left, rect.Bottom - lineWidth,
            rect.Width, lineWidth);
        g.FillRectangle(brush, rect.Left, rect.Top + lineWidth,
            lineWidth, Math.Max(0f, rect.Height - 2f * lineWidth));
        g.FillRectangle(brush, rect.Right - lineWidth, rect.Top + lineWidth,
            lineWidth, Math.Max(0f, rect.Height - 2f * lineWidth));

        float innerTop = rect.Top + innerLineStart;
        float innerBottom = rect.Bottom - width;
        float innerLeft = rect.Left + innerLineStart;
        float innerRight = rect.Right - width;
        float innerHorizontalWidth = Math.Max(0f, rect.Width - 2f * innerLineStart);
        float innerVerticalHeight = Math.Max(0f, rect.Height - 2f * innerLineStart);
        g.FillRectangle(brush, innerLeft, innerTop,
            innerHorizontalWidth, lineWidth);
        g.FillRectangle(brush, innerLeft, innerBottom,
            innerHorizontalWidth, lineWidth);
        g.FillRectangle(brush, innerLeft, innerTop,
            lineWidth, innerVerticalHeight);
        g.FillRectangle(brush, innerRight, innerTop,
            lineWidth, innerVerticalHeight);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Content
    // ─────────────────────────────────────────────────────────────────────

    private void PaintContent(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                              ImageCache images, DomElement? hoveredElement,
                              DomElement? focusedElement = null)
    {
        if (box.Element != null)
        {
            if (box.BoxType == BoxType.Replaced)
            {
                switch (box.Element.TagName)
                {
                    case "img":
                        PaintImage(g, box, images, fonts);
                        return;
                    case "object":
                        if (box.Element.GetAttr("type")?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true &&
                            !string.IsNullOrEmpty(box.Element.GetAttr("data")))
                        {
                            PaintObjectImage(g, box, images, fonts);
                            return;
                        }
                        PaintFallbackContent(g, box);
                        return;
                    case "input":
                        PaintInputElement(g, box, fonts, images, box.Element == focusedElement);
                        return;
                    case "select":
                        PaintSelect(g, box, fonts);
                        return;
                    case "textarea":
                        PaintTextArea(g, box, fonts, box.Element == focusedElement);
                        return;
                    case "button":
                        {
                            string label = (box.Element.InnerText ?? "").Trim();
                            if (label.Length == 0)
                                label = box.Element.GetAttr("value") ?? "Button";
                            PaintButton(g, box, fonts, GlyphSubstitution.MapGlyphs(label),
                                box.Element, images);
                            return;
                        }
                    case "v:rect":
                    case "v:roundrect":
                    case "v:oval":
                    case "v:line":
                    case "v:shape":
                    case "v:group":
                        if (DocumentDeclaresVmlNamespace(box.Element))
                            PaintVmlShape(g, box, fonts);
                        return;
                    case "hr":
                        return;   // painted as border
                    case "embed":
                        if (SkipEmbeddedContent)
                        {
                            string? deferredSrc = box.Element.GetAttr("src");
                            string deferredPath = deferredSrc?.Split('?', '#')[0] ?? string.Empty;
                            bool deferredMidi = deferredPath.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
                                deferredPath.EndsWith(".midi", StringComparison.OrdinalIgnoreCase);
                            if (!deferredMidi) PaintFallbackContent(g, box);
                            return;
                        }
                        if (EmbeddedCanvasResolver?.Invoke(g.Canvas, box.Element, box, IsPrintRendering) == true)
                            return;
                        if (EmbeddedFrameResolver?.Invoke(box.Element, box, IsPrintRendering) is { } embeddedFrame)
                        {
                            g.DrawImage(embeddedFrame, box.X, box.Y, box.Width, box.Height);
                            return;
                        }
                        // Legacy MIDI <embed> controls are painted by
                        // BrowserCanvas. Do not leave the generic plugin
                        // placeholder underneath them (or underneath a
                        // hidden/zero-sized embed). Non-MIDI embeds retain the
                        // historic fallback surface.
                        string? embedSrc = box.Element.GetAttr("src");
                        string embedPath = embedSrc?.Split('?', '#')[0] ?? string.Empty;
                        bool isMidiEmbed = embedPath.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
                            embedPath.EndsWith(".midi", StringComparison.OrdinalIgnoreCase);
                        if (!isMidiEmbed) PaintFallbackContent(g, box);
                        return;
                    default:
                        PaintFallbackContent(g, box);
                        return;
                }
            }

            if (box.BoxType == BoxType.ListItem)
                PaintListMarker(g, box, fonts, images);
        }

        if (string.IsNullOrEmpty(box.TextRun) || box.Width <= 0f || box.Height <= 0f)
            return;

        var elemForStyle = box.Element;
        if (elemForStyle == null) return;
        var style = box.StyleOverride ?? elemForStyle.Style ?? FallbackStyle(elemForStyle);
        if (style == null) return;

        Color textColor = EffectiveTextColor(style);

        var linkAnchor = FindAncestorElement(elemForStyle, "a");
        bool isLink = linkAnchor?.HasAttr("href") == true;
        bool linkHasAuthorColor = linkAnchor?.Style?.OwnColor == true;
        Color? linkDecorationColor = null;

        if (isLink)
        {
            var ownerDoc = elemForStyle.OwnerDocument();
            if (ownerDoc != null)
            {
                string? href = linkAnchor!.GetAttr("href");
                bool visited = false;
                try
                {
                    visited = href != null &&
                        ownerDoc.VisitedUrls.Contains(
                            ownerDoc.BaseUrl == null ? href :
                            (ownerDoc.BaseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                                ? ParsedUrl.Parse(FileUrls.Resolve(ownerDoc.BaseUrl, href)).ToAbsolute()
                                : ownerDoc.BaseUrl.Resolve(href).ToAbsolute()));
                }
                catch
                {
                    // Odd schemes (snews:, cid:, …) in an href must not take
                    // the whole paint down — treat as unvisited.
                }

                bool active = IsSameOrAncestor(linkAnchor!, ownerDoc.ActiveElement);

                // Author CSS (a:hover/a:active/a:visited) is represented in
                // the computed style and therefore wins naturally. Legacy
                // BODY ALINK, however, means the pressed/active link color —
                // it is NOT a general pointer-hover color.
                Color docLink = StyleResolver.GetLinkColor(ownerDoc);

                // <font color> or CSS on an element inside the link beats
                // the link colour for its own text, not for the underline.
                bool innerHasColor = false;
                for (DomNode? n = elemForStyle; n != null && n != linkAnchor; n = n.Parent)
                    innerHasColor |= (n as DomElement)?.Style?.OwnColor == true;

                Color linkColor = textColor;
                if (!linkHasAuthorColor)
                {
                    if (active)
                        linkColor = StyleResolver.GetALinkColor(ownerDoc);
                    else if (visited)
                        linkColor = StyleResolver.GetVLinkColor(ownerDoc);
                    else
                        linkColor = docLink;
                }

                if (!innerHasColor) textColor = linkColor;

                linkDecorationColor = linkHasAuthorColor
                    ? EffectiveTextColor(linkAnchor!.Style!)
                    : linkColor;
            }
            else if (linkAnchor?.Style is { } anchorStyle)
                linkDecorationColor = EffectiveTextColor(anchorStyle);
        }

        var contentRect = box.ContentRect;
        if (!float.IsFinite(contentRect.X) || !float.IsFinite(contentRect.Y) ||
            !float.IsFinite(contentRect.Width) || !float.IsFinite(contentRect.Height) ||
            !float.IsFinite(box.Width) || !float.IsFinite(box.Height))
            return;

        string text = style.TextTransform switch
        {
            TextTransform.Uppercase => box.TextRun.ToUpperInvariant(),
            TextTransform.Lowercase => box.TextRun.ToLowerInvariant(),
            TextTransform.Capitalize => CapitalizeWords(box.TextRun, box.ContinuesWord),
            _ => box.TextRun
        };
        if (box.SoftHyphenTaken) text += "-";
        var font = ResolveFontForText(fonts, style, text);

        float textY = contentRect.Y;
        if (style.LineHeightMode != LineHeightMode.Normal)
            textY += (contentRect.Height - font.GetHeight()) / 2f;

        // FIX: shared format + shared brush — a text-heavy page used to
        // allocate one Skia text options and one SKPaint per WORD BOX on
        // every repaint (the caret blink repaints twice a second).
        var brush = FillPaintFor(textColor);
        var sf = TypographicText;

        PaintTextShadows(g, contentRect.X, textY, text, font, style, fonts, sf);

        if (style.FontVariant == FontVariantValue.SmallCaps)
            PaintSmallCapsText(g, contentRect.X, textY, text, style, fonts, textColor, sf);
        else if (Math.Abs(style.LetterSpacing) > 0.001f || Math.Abs(style.WordSpacing) > 0.001f)
            PaintSpacedText(g, contentRect.X, textY, text, font, brush, style, sf);
        else
            g.DrawString(text, font, brush, contentRect.X, textY, sf);

        var decorationOrigins = new List<DomElement>();
        for (var origin = elemForStyle; origin != null; origin = origin.Parent as DomElement)
            decorationOrigins.Add(origin);
        decorationOrigins.Reverse();

        var decorations = new Dictionary<TextDecoration, Color>();
        foreach (var origin in decorationOrigins)
        {
            var originStyle = ReferenceEquals(origin, elemForStyle)
                ? style
                : origin.Style;
            if (originStyle == null) continue;

            var decoration = originStyle.TextDecoration;
            if (isLink && ReferenceEquals(origin, linkAnchor) &&
                linkAnchor?.Style?.TextDecoration.HasFlag(TextDecoration.Underline) == true)
                decoration |= TextDecoration.Underline;
            Color decorationColor = isLink && ReferenceEquals(origin, linkAnchor) &&
                                    linkDecorationColor.HasValue
                ? linkDecorationColor.Value
                : EffectiveTextColor(originStyle);
            foreach (var flag in new[]
                     {
                         TextDecoration.Underline,
                         TextDecoration.LineThrough,
                         TextDecoration.Overline
                     })
            {
                if (decoration.HasFlag(flag))
                    decorations.TryAdd(flag, decorationColor);
            }
        }

        // A blank (space-only) run that sits at the EDGE of a link draws no
        // glyphs, so decorating it leaves a stray "_" stub.  But a blank
        // run BETWEEN two words is the gap in "Sign the Guestbook" and MUST
        // stay decorated, or the underline turns into dashed "_ _ _".
        if (decorations.Count > 0 && IsBlankRun(box) && !BridgedByText(box))
            decorations.Clear();

        if (decorations.Count > 0)
        {
            // Span the fragment's FULL advance width (spaces included) so
            // underline/decoration renders as one continuous line instead
            // of the dashed "_  _  _" the per-word measurement produced.
            float lineRight = contentRect.X + Math.Max(box.Width, 0f);
            if (!float.IsFinite(lineRight)) return;
            float deviceScale = MathF.Abs(g.Canvas.TotalMatrix.ScaleX);
            if (!float.IsFinite(deviceScale) || deviceScale < 0.01f)
                deviceScale = 1f;
            float overlap = 1f / deviceScale;
            // One side is enough to close the seam between fragments.
            float lineLeft = contentRect.X;
            lineRight += overlap;

            foreach (var (deco, decorationColor) in decorations)
            {
                var decoP = FillPaintFor(decorationColor); // strokes vanish under gesture zoom
                if (deco == TextDecoration.Underline)
                {
                    float uy = textY + font.GetHeight() - 1.5f;
                    if (CrispRects) uy = SnapToDevice(uy);
                    g.FillRectangle(decoP, lineLeft, uy, lineRight - lineLeft, 1f);
                }
                else if (deco == TextDecoration.LineThrough)
                {
                    float sy = textY + font.GetHeight() / 2f - 0.5f;
                    if (CrispRects) sy = SnapToDevice(sy);
                    g.FillRectangle(decoP, lineLeft, sy, lineRight - lineLeft, 1f);
                }
                else if (deco == TextDecoration.Overline)
                {
                    float oy = textY - 0.5f;
                    if (CrispRects) oy = SnapToDevice(oy);
                    g.FillRectangle(decoP, lineLeft, oy, lineRight - lineLeft, 1f);
                }
            }
        }
    }

    private static void PaintSpacedText(SkiaRenderContext g, float x, float y, string text,
                                        Font font, SKPaint brush, ComputedStyle style, SkiaTextOptions sf)
    {
        // Draw glyphs individually when CSS1 tracking is non-zero. A single
        // DrawString call can report the expanded advance to layout while
        // still painting the original untracked glyph positions. Keeping the
        // rasterized positions in lock-step with measurement makes headings,
        // nav labels and buttons line up with the box geometry.
        float drawX = x;
        for (int i = 0; i < text.Length; i++)
        {
            string glyph = text[i].ToString();
            g.DrawString(glyph, font, brush, drawX, y, sf);

            float advance = g.MeasureString(glyph, font, int.MaxValue, sf).Width;
            if (i + 1 < text.Length)
                advance += style.LetterSpacing;
            if (char.IsWhiteSpace(text[i]))
                advance += style.WordSpacing;
            drawX += advance;
        }
    }

    private readonly record struct TextShadowSpec(float OffsetX, float OffsetY, float Blur, Color Color);

    private static void PaintTextShadows(SkiaRenderContext g, float x, float y, string text,
        Font font, ComputedStyle style, FontCache fonts, SkiaTextOptions sf)
    {
        if (string.IsNullOrWhiteSpace(style.TextShadow))
            return;

        var shadows = ParseTextShadows(style.TextShadow, style);
        for (int i = shadows.Count - 1; i >= 0; i--)
        {
            var shadow = shadows[i];
            using var paint = CreateFillPaint(shadow.Color);

            int state = g.Save();
            try
            {
                g.Canvas.Translate(shadow.OffsetX, shadow.OffsetY);
                if (style.FontVariant == FontVariantValue.SmallCaps)
                    PaintSmallCapsText(g, x, y, text, style, fonts, shadow.Color, sf);
                else if (Math.Abs(style.LetterSpacing) > 0.001f ||
                         Math.Abs(style.WordSpacing) > 0.001f)
                    PaintSpacedText(g, x, y, text, font, paint, style, sf);
                else
                    g.DrawString(text, font, paint, x, y, sf);
            }
            finally
            {
                g.Restore(state);
            }
        }
    }

    private static List<TextShadowSpec> ParseTextShadows(string value, ComputedStyle style)
    {
        var result = new List<TextShadowSpec>();
        foreach (string layer in SplitShadowLayers(value))
        {
            var tokens = SplitShadowTokens(layer);
            var lengths = new List<float>(3);
            Color color = style.Color;
            bool hasColor = false;

            foreach (string token in tokens)
            {
                if (TryParseShadowLength(token, style.FontSize, out float length))
                {
                    lengths.Add(length);
                    continue;
                }

                Color parsed = token.Equals("currentColor", StringComparison.OrdinalIgnoreCase)
                    ? style.Color
                    : ComputedStyle.ParseColor(token, Color.Empty);
                if (parsed == Color.Empty || hasColor)
                    continue;
                color = parsed;
                hasColor = true;
            }

            if (lengths.Count < 2)
                continue;

            result.Add(new TextShadowSpec(lengths[0], lengths[1],
                lengths.Count > 2 ? Math.Max(0f, lengths[2]) : 0f, color));
        }
        return result;
    }

    private static List<string> SplitShadowLayers(string value)
    {
        var layers = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '(') depth++;
            else if (value[i] == ')') depth = Math.Max(0, depth - 1);
            else if (value[i] == ',' && depth == 0)
            {
                layers.Add(value[start..i].Trim());
                start = i + 1;
            }
        }
        layers.Add(value[start..].Trim());
        return layers;
    }

    private static List<string> SplitShadowTokens(string value)
    {
        var tokens = new List<string>();
        int depth = 0, start = -1;
        for (int i = 0; i <= value.Length; i++)
        {
            char c = i < value.Length ? value[i] : ' ';
            if (c == '(')
            {
                depth++;
                if (start < 0) start = i;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (start >= 0)
                {
                    tokens.Add(value[start..i]);
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }
        return tokens;
    }

    private static bool TryParseShadowLength(string token, float fontSize, out float value)
    {
        value = 0f;
        int numericEnd = 0;
        if (token.Length > 0 && token[0] is '+' or '-') numericEnd++;
        bool hasDigit = false;
        while (numericEnd < token.Length &&
               (char.IsDigit(token[numericEnd]) || token[numericEnd] == '.'))
        {
            hasDigit |= char.IsDigit(token[numericEnd]);
            numericEnd++;
        }
        if (!hasDigit) return false;

        string unit = token[numericEnd..];
        if (unit.Length > 0 && unit is not ("px" or "pt" or "pc" or "in" or "cm" or "mm" or "em" or "ex"))
            return false;
        value = ComputedStyle.ParseLength(token, fontSize, 0f);
        return float.IsFinite(value);
    }

    /// <summary>True for a text run made only of collapsible whitespace.</summary>
    private static void PaintSmallCapsText(SkiaRenderContext g, float x, float y, string text,
                                           ComputedStyle style, FontCache fonts,
                                           Color color, SkiaTextOptions sf)
    {
        float smallSize = Math.Max(1f, style.FontSize * 0.80f);
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;
        var smallFont = fonts.ResolveForCss(family, smallSize, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch);
        var fullFont = fonts.ResolveForCss(family,
            style.FontSize > 0f ? style.FontSize : 16f, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch);
        using var runBrush = CreateFillPaint(color);

        int i = 0;
        float drawX = x;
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
            var runFont = lower ? smallFont : fullFont;
            float baselineOffset = lower ? Math.Max(0f, fullFont.AscentPx - smallFont.AscentPx) : 0f;
            g.DrawString(draw, runFont, runBrush, drawX, y + baselineOffset, sf);

            // Advance with the same font used to draw this run. Tracking is
            // applied per character so measured and painted advances agree.
            drawX += g.MeasureString(draw, runFont, int.MaxValue, sf).Width;
            drawX += (i < text.Length ? run.Length : Math.Max(0, run.Length - 1)) * style.LetterSpacing;
            foreach (char character in run)
                if (char.IsWhiteSpace(character)) drawX += style.WordSpacing;
        }
    }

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

    private static bool IsBlankRun(LayoutBox box)
    {
        if (string.IsNullOrEmpty(box.TextRun)) return false;
        foreach (char ch in box.TextRun)
            if (ch != ' ' && ch != '\t' && ch != '\r' && ch != '\n')
                return false;
        return true;
    }

    /// <summary>
    /// True when a blank run sits between two non-blank text runs that are
    /// part of the SAME link/decoration — i.e. it is an inter-word gap, not
    /// a dangling edge space next to an image.
    /// </summary>
    private static bool BridgedByText(LayoutBox box)
    {
        var siblings = box.Parent?.Children;
        if (siblings == null) return false;

        int i = siblings.IndexOf(box);
        if (i <= 0 || i >= siblings.Count - 1) return false;

        static bool IsWord(LayoutBox b) =>
            !string.IsNullOrEmpty(b.TextRun) && !IsBlankRun(b);

        var prev = siblings[i - 1];
        var next = siblings[i + 1];
        if (!IsWord(prev) || !IsWord(next)) return false;

        // Both neighbours must carry the same underline, otherwise the gap
        // straddles a decoration boundary (plain text | link) and the
        // decorated side should not extend across it.
        var ps = prev.Element?.Style?.TextDecoration ?? TextDecoration.None;
        var ns = next.Element?.Style?.TextDecoration ?? TextDecoration.None;
        var me = box.Element?.Style?.TextDecoration ?? TextDecoration.None;
        return ps.HasFlag(TextDecoration.Underline) == me.HasFlag(TextDecoration.Underline)
            && ns.HasFlag(TextDecoration.Underline) == me.HasFlag(TextDecoration.Underline);
    }

    private static Font ResolveFont(FontCache fonts, ComputedStyle style)
    {
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        float size = style.FontSize > 0f ? style.FontSize : 16f;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;
        return fonts.ResolveForCss(family, size, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch);
    }

    private static Font ResolveFontForText(FontCache fonts, ComputedStyle style, string text)
    {
        var family = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
        float size = style.FontSize > 0f ? style.FontSize : 16f;
        bool italic = style.FontStyle == FontStyleValue.Italic;
        bool oblique = style.FontStyle == FontStyleValue.Oblique;
        return fonts.ResolveForCss(family, size, (int)style.FontWeight,
            italic, oblique, style.FontSizeAdjust, style.FontStretch, text);
    }

    /// <summary>Unset/transparent text colours render black, not invisible.</summary>
    private static Color EffectiveTextColor(ComputedStyle style)
    {
        Color c = style.Color;
        return (c == Color.Empty || c == Color.Transparent) ? Color.Black : c;
    }

    // ── Images ────────────────────────────────────────────────────────────

    private void PaintImage(SkiaRenderContext g, LayoutBox box, ImageCache images,
                            FontCache fonts)
    {
        if (!BrowserRuntime.ImagesEnabled) return;

        var elem = box.Element!;
        var rect = box.ContentRect;
        string? src = elem.GetAttr("src");
        string? lowsrc = elem.GetAttr("lowsrc");

        Bitmap? frame = null;

        if (!string.IsNullOrEmpty(src))
        {
            string absolute = ImageCache.ResolveUrl(src, _baseUrl);
            if (TryGetFrame(images, absolute, out var f))
                frame = f;
        }

        // LOWSRC placeholder while the real image is still loading
        if (frame == null && !string.IsNullOrEmpty(lowsrc) && !string.IsNullOrEmpty(src))
        {
            string absoluteLow = ImageCache.ResolveUrl(lowsrc, _baseUrl);
            if (TryGetFrame(images, absoluteLow, out var lowFrame) &&
                images.IsLoaded(ImageCache.ResolveUrl(src, _baseUrl)) == false)
            {
                frame = lowFrame;
            }
        }

        float dw = rect.Width > 0 ? rect.Width : (frame?.Width ?? 32f);
        float dh = rect.Height > 0 ? rect.Height : (frame?.Height ?? 32f);
        if (frame == null) { dw = Math.Max(16, dw); dh = Math.Max(16, dh); }
        var drawRect = new RectangleF(rect.X, rect.Y, dw, dh);

        if (frame != null)
            g.DrawImage(frame, drawRect);
        else
            DrawBrokenImage(g, box, drawRect, fonts);

        // Linked images with no BORDER attribute get the 2-px link-coloured
        // border (era default) — broken images too.  The pen is centred on
        // the path, so inset by 1 to keep the border inside the box.
        var imageStyle = elem.Style;
        bool authoredBorder = imageStyle is not null &&
            (imageStyle.OwnBorderTopStyle || imageStyle.OwnBorderRightStyle ||
             imageStyle.OwnBorderBottomStyle || imageStyle.OwnBorderLeftStyle ||
             imageStyle.OwnBorderTopWidth || imageStyle.OwnBorderRightWidth ||
             imageStyle.OwnBorderBottomWidth || imageStyle.OwnBorderLeftWidth);
        if (box.BorderLeft <= 0 && !elem.HasAttr("border") && !authoredBorder &&
            dw >= 4 && dh >= 4 &&
            FindAncestorElement(elem, "a")?.HasAttr("href") == true)
        {
            var doc = elem.OwnerDocument();
            using var linkPen = CreateStrokePaint(
                doc != null ? StyleResolver.GetLinkColor(doc) : Color.FromArgb(0, 0, 0xEE), 2);
            g.DrawRectangle(linkPen, drawRect.X + 1, drawRect.Y + 1, dw - 2, dh - 2);
        }
    }

    private void PaintObjectImage(SkiaRenderContext g, LayoutBox box, ImageCache images,
                                  FontCache fonts)
    {
        if (!BrowserRuntime.ImagesEnabled) return;

        var rect = box.ContentRect;
        string data = box.Element!.GetAttr("data")!;
        string absolute = ImageCache.ResolveUrl(data, _baseUrl);
        if (TryGetFrame(images, absolute, out var frame) && frame != null)
            g.DrawImage(frame, rect);
        else
            DrawBrokenImage(g, box, new RectangleF(rect.X, rect.Y,
                Math.Max(16f, rect.Width), Math.Max(16f, rect.Height)), fonts);
    }

    private bool TryGetFrame(ImageCache images, string absoluteUrl, out Bitmap? frame)
    {
        if (!BrowserRuntime.ImagesEnabled)
        {
            frame = null;
            return false;
        }

        try
        {
            // The high-refresh animated-image path calls PaintImage every
            // display frame. Once decoded, avoid allocating an async Task and
            // touching the loader on every paint; GetCurrentFrame is the cheap
            // time-based sampler for cached images.
            if (images.IsLoaded(absoluteUrl) && !images.IsBroken(absoluteUrl))
            {
                frame = images.GetCurrentFrame(absoluteUrl);
                if (frame != null) return true;
            }
            else
            {
                var task = images.GetAsync(absoluteUrl, _resourceLoader, default);
                if (task.IsCompletedSuccessfully && task.Result?.Frames.Count > 0)
                {
                    frame = images.GetCurrentFrame(absoluteUrl) ?? task.Result.Frames[0];
                    return true;
                }
            }
        }
        catch { }
        frame = null;
        return false;
    }

    private void DrawBrokenImage(SkiaRenderContext g, LayoutBox box, RectangleF br,
                                 FontCache fonts)
    {
        g.FillRectangle(FillPaintFor(Color.LightGray), br);
        g.DrawRectangle(StrokePaintFor(Color.DarkGray), br.X, br.Y, br.Width - 1, br.Height - 1);

        float iconSize = Math.Min(20f, Math.Max(12f, Math.Min(br.Width, br.Height) - 4f));
        using var p = CreateStrokePaint(Color.Red, 2);
        g.DrawLine(p, br.X + 2, br.Y + 2,
            br.X + iconSize - 2, br.Y + iconSize - 2);
        g.DrawLine(p, br.X + iconSize - 2, br.Y + 2,
            br.X + 2, br.Y + iconSize - 2);

        // Keep alt text readable beside the broken-image marker instead of
        // drawing it over the marker and losing most of the label.
        string? alt = box.Element?.GetAttr("alt");
        if (!string.IsNullOrEmpty(alt))
        {
            var font = fonts.Resolve(["Arial", "sans-serif"], 11f, 400, false);
            float textX = br.X + iconSize + 3;
            float textWidth = Math.Max(br.Right - textX,
                font.SkFont.MeasureText(alt) + 1f);
            var sf = new SkiaTextOptions(
                SKTextAlign.Left, verticalCenter: true, clip: true, ellipsis: false);
            var textRect = new RectangleF(textX, br.Y + 1,
                textWidth, Math.Max(1f, br.Height - 2));
            g.DrawString(alt, font, FillPaintFor(Color.DarkGray), textRect, sf);
        }
    }

    /// <summary>object/embed: reserved box + fallback content.</summary>
    private void PaintFallbackContent(SkiaRenderContext g, LayoutBox box)
    {
        var r = box.ContentRect;
        if (r.Width <= 0 || r.Height <= 0) return;

        using var bg = CreateFillPaint(Color.FromArgb(0xC0, 0xC0, 0xC0));
        g.FillRectangle(bg, r);
        g.DrawRectangle(StrokePaintFor(Color.Gray), r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    // ── Form controls ─────────────────────────────────────────────────────

    private void PaintInputElement(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                                   ImageCache images, bool isFocused = false)
    {
        var elem = box.Element!;
        var style = elem.Style ?? FallbackStyle(elem);
        string type = elem.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();

        switch (type)
        {
            case "hidden":
                return;

            case "checkbox":
            case "radio":
                PaintCheckboxOrRadio(g, box, type == "radio");
                return;

            case "submit":
            case "reset":
            case "button":
                PaintButton(g, box, fonts,
                    elem.GetAttr("value") ?? (type switch
                    {
                        "submit" => "Submit Query",
                        "reset" => "Reset",
                        _ => "Button"
                    }));
                return;

            case "image":
                // Image inputs render their SRC image just like <img>
                PaintImage(g, box, images, fonts);
                return;

            case "file":
                PaintFileInput(g, box, fonts, style);
                return;

            default:    // text, password, and unknown → text field
                string value = elem.GetAttr("value") ?? "";
                if (type == "password")
                    value = new string('*', value.Length);
                PaintTextControl(g, box, fonts, style, value, isFocused,
                    type == "password", isPlaceholder: false);
                return;
        }
    }

    // ── Adaptive 3-D chrome ──────────────────────────────────────────────

    /// <summary>
    /// Finds the nearest opaque background that is actually painted behind an
    /// element. Background is not inherited in CSS, so walking ancestors until
    /// an explicit background is found is a better approximation of the local
    /// pixel than using one document-wide colour.
    /// </summary>
    private static Color ResolveLocalBackground(DomElement? element, Color fallback)
    {
        for (DomNode? node = element; node != null; node = node.Parent)
        {
            if (node is not DomElement elem) continue;

            string? attr = elem.Style?.OwnBackground == true ? null : elem.GetAttr("bgcolor");
            if (!string.IsNullOrWhiteSpace(attr))
            {
                Color parsed = ParseHtmlColor(attr);
                if (parsed != Color.Empty && parsed != Color.Transparent)
                    return parsed;
            }

            var style = elem.Style;
            if (style != null && style.BackgroundColor != Color.Empty &&
                style.BackgroundColor != Color.Transparent)
                return style.BackgroundColor;
        }

        return fallback;
    }

    private static float RelativeLuminance(Color color)
    {
        static float Channel(int c)
        {
            float s = c / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return 0.2126f * Channel(color.R) +
               0.7152f * Channel(color.G) +
               0.0722f * Channel(color.B);
    }

    private static float LuminanceDistance(Color a, Color b) =>
        MathF.Abs(RelativeLuminance(a) - RelativeLuminance(b));

    private static Color Mix(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        return Color.FromArgb(from.A,
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    /// <summary>
    /// Keeps the classic white/gray bevel on normal Windows-grey faces but
    /// moves either tone far enough away from the element's real local
    /// background when the normal tone would disappear into it.
    /// </summary>
    private static bool NeedsStrongBevelOutline(Color background)
    {
        float l = RelativeLuminance(background);
        return l >= 0.82f || l <= 0.12f;
    }

    private static Color BevelShadowColor(Color background)
    {
        float l = RelativeLuminance(background);
        if (l >= 0.82f) return Color.FromArgb(0x80, 0x80, 0x80);
        if (l <= 0.12f) return Color.FromArgb(0x28, 0x28, 0x28);
        return Color.FromArgb(0x60, 0x60, 0x60);
    }

    private static Color BevelHighlightColor(Color background)
    {
        float l = RelativeLuminance(background);

        // On white/near-white surfaces, a near-white highlight is effectively
        // invisible.  Keep it light enough to read as a raised edge, but make
        // it a definite neutral grey so the bevel remains visible.
        if (l >= 0.50f) return Color.FromArgb(0xC8, 0xC8, 0xC8);
        if (l <= 0.12f) return Color.FromArgb(0xF8, 0xF8, 0xF8);
        return Color.FromArgb(0xF0, 0xF0, 0xF0);
    }

    /// <summary>
    /// Keeps the classic white/gray bevel on normal Windows-grey faces, but
    /// deliberately increases the tone separation when a near-white or
    /// near-black local background would wash the bevel out.
    /// </summary>
    private static Color EnsureBevelContrast(Color candidate, Color background, bool preferLighter)
    {
        if (candidate == Color.Empty || candidate == Color.Transparent)
            candidate = preferLighter ? Color.White : Color.FromArgb(0x80, 0x80, 0x80);

        float bg = RelativeLuminance(background);

        // A white highlight technically has enough luminance distance from a
        // light-grey control face, but it still disappears against the page
        // when the chrome sits on a white/near-white surface.  Force the
        // light edge into a visible neutral-grey range on light backgrounds.
        if (preferLighter && bg >= 0.50f && RelativeLuminance(candidate) >= 0.90f)
            return BevelHighlightColor(background);

        if (NeedsStrongBevelOutline(background))
            return preferLighter ? BevelHighlightColor(background) : BevelShadowColor(background);

        const float MinimumLuminanceContrast = 0.22f;
        if (LuminanceDistance(candidate, background) >= MinimumLuminanceContrast)
            return candidate;

        if (preferLighter)
            return bg > 0.72f ? Mix(background, Color.Black, 0.20f)
                              : Mix(background, Color.White, 0.78f);

        return bg < 0.28f ? Mix(background, Color.White, 0.55f)
                          : Mix(background, Color.Black, 0.78f);
    }

    /// <summary>2-tone sunken (inset) rectangle frame, `size` px thick.</summary>
    private static void PaintSunkenRect(
        SkiaRenderContext g, RectangleF rect, int size, Color background = default) =>
        PaintAdaptiveBevel(g, rect, size, background, sunken: true);

    internal static void PaintSunkenRect(Graphics g, RectangleF rect, int size, Color background = default)
    {
        using var context = new SkiaRenderContext(g.Canvas);
        PaintAdaptiveBevel(context, rect, size, background, sunken: true);
    }

    /// <summary>2-tone raised (outset) rectangle frame, `size` px thick.</summary>
    private static void PaintRaisedRect(
        SkiaRenderContext g, RectangleF rect, int size, Color background = default) =>
        PaintAdaptiveBevel(g, rect, size, background, sunken: false);

    /// <summary>Mitred two-tone frame. Recorded and live passes must share
    /// this geometry, so it never snaps to the current device scale.</summary>
    private static void FillBevelFrame(SkiaRenderContext g, RectangleF rect, float width,
        SKPaint topLeft, SKPaint bottomRight)
    {
        float w = Math.Min(width, Math.Min(rect.Width, rect.Height) / 2f);
        float l = rect.Left, t = rect.Top, r = rect.Right, b = rect.Bottom;

        // Lay the whole ring down first so the mitre can never leave a gap.
        g.FillRectangle(bottomRight, l, t, r - l, w);
        g.FillRectangle(bottomRight, l, b - w, r - l, w);
        g.FillRectangle(bottomRight, l, t, w, b - t);
        g.FillRectangle(bottomRight, r - w, t, w, b - t);

        using var builder = new SKPathBuilder();
        builder.MoveTo(l, t);
        builder.LineTo(r, t);
        builder.LineTo(r - w, t + w);
        builder.LineTo(l + w, t + w);
        builder.LineTo(l + w, b - w);
        builder.LineTo(l, b);
        builder.Close();
        using var path = builder.Detach();
        g.Canvas.DrawPath(path, topLeft);
    }

    private static void PaintAdaptiveBevel(
        SkiaRenderContext g, RectangleF rect, int size, Color background, bool sunken)
    {
        if (rect.Width <= 0f || rect.Height <= 0f || size <= 0)
            return;
        if (background == Color.Empty || background == Color.Transparent)
            background = Color.White;

        Color light = EnsureBevelContrast(Color.White, background, preferLighter: true);
        Color dark = EnsureBevelContrast(Color.FromArgb(0x80, 0x80, 0x80),
            background, preferLighter: false);
        Color topLeft = sunken ? dark : light;
        Color bottomRight = sunken ? light : dark;
        using var brushTopLeft = CreateFillPaint(topLeft, antialias: false);
        using var brushBottomRight = CreateFillPaint(bottomRight, antialias: false);

        FillBevelFrame(g, rect, size, brushTopLeft, brushBottomRight);
    }

    private void PaintFileInput(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                                       ComputedStyle style)
    {
        var rect = box.BorderRect;
        var face = box.ContentRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        bool disabled = box.Element?.HasAttr("disabled") == true;
        Color outer = disabled ? Color.FromArgb(0xD0, 0xD0, 0xD0) : Color.FromArgb(0xC0, 0xC0, 0xC0);
        Color buttonFace = disabled ? Color.FromArgb(0xD8, 0xD8, 0xD8) : Color.FromArgb(0xE0, 0xE0, 0xE0);
        Color textColor = disabled ? Color.Gray
            : style.OwnColor ? style.Color : Color.Black;

        using (var bg = CreateFillPaint(outer))
            g.FillRectangle(bg, rect.X, rect.Y, rect.Width, rect.Height);
        PaintSunkenRect(g, rect, 1, outer);

        const float buttonWidth = 92f;
        float actualButtonWidth = Math.Min(buttonWidth, Math.Max(34f, rect.Width - 8f));
        var button = new RectangleF(
            face.Right - actualButtonWidth - 2, face.Y + 2,
            actualButtonWidth, Math.Max(1f, face.Height - 4));

        using (var buttonBrush = CreateFillPaint(buttonFace))
            g.FillRectangle(buttonBrush, button.X, button.Y, button.Width, button.Height);

        bool pressed = box.Element != null && ReferenceEquals(box.Element, PressedElement);
        if (pressed)
        {
            // File-input controls contain a real button-like sub-face. Keep
            // the same Win95 press-in treatment as ordinary buttons.
            PaintSunkenRect(g, button, 2, buttonFace);
        }
        else
        {
            PaintRaisedRect(g, button, 2, buttonFace);
        }

        var font = ResolveFont(fonts, style);
        using var brush = CreateFillPaint(textColor);
        var fmt = new SkiaTextOptions(
            SKTextAlign.Center, verticalCenter: true, clip: false, ellipsis: true);

        var labelButtonRect = pressed
            ? new RectangleF(button.X + 1, button.Y + 1, Math.Max(0, button.Width - 1), Math.Max(0, button.Height - 1))
            : button;
        g.DrawString("Browse...", font, brush, labelButtonRect, fmt);

        string chosen = box.Element?.GetAttr("data-file-name") ?? "";
        var labelRect = new RectangleF(
            face.X + 4, face.Y + 1,
            Math.Max(0f, button.Left - face.X - 8), face.Height - 2);
        using (var well = CreateFillPaint(disabled ? buttonFace : Color.White))
            g.FillRectangle(well, face.X + 1, face.Y + 1,
                Math.Max(0f, button.Left - face.X - 4), Math.Max(0f, face.Height - 2));

        string displayLabel = FitFileNameToWidth(g, chosen, font, Math.Max(0f, labelRect.Width));
        var labelFmt = new SkiaTextOptions(
            SKTextAlign.Left, verticalCenter: true, clip: false, ellipsis: false);
        var clip = g.Save();
        g.SetClip(labelRect, SKClipOperation.Intersect);
        g.DrawString(displayLabel, font, brush, labelRect, labelFmt);
        g.Restore(clip);
    }

    private static string FitFileNameToWidth(SkiaRenderContext g, string fileName, Font font, float width)
    {
        if (width <= 0f || string.IsNullOrEmpty(fileName)) return fileName;
        if (g.MeasureString(fileName, font).Width <= width) return fileName;

        const string ellipsis = "…";
        string extension = System.IO.Path.GetExtension(fileName);
        string stem = extension.Length > 0 ? fileName[..^extension.Length] : fileName;

        // Preserve the complete final extension. Remove characters from the
        // middle of the stem until the prefix + suffix + extension fits.
        int left = (stem.Length + 1) / 2;
        int right = stem.Length / 2;
        while (left + right > 0)
        {
            string candidate = stem[..left] + ellipsis +
                               (right > 0 ? stem[^right..] : string.Empty) + extension;
            if (g.MeasureString(candidate, font).Width <= width)
                return candidate;

            if (left >= right && left > 0) left--;
            else if (right > 0) right--;
            else break;
        }

        string extensionOnly = ellipsis + extension;
        if (g.MeasureString(extensionOnly, font).Width <= width)
            return extensionOnly;
        return extension.Length > 0 ? extension : ellipsis;
    }

    private void PaintTextControl(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                                  ComputedStyle style, string text, bool isFocused,
                                  bool isPassword, bool isPlaceholder)
    {
        var rect = box.BorderRect;   // chrome sits on the layout-reserved ring
        var face = box.ContentRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        // CSS1-authored colours (IE3-era form styling): declarations the
        // page itself put on the control win; everything else keeps the
        // classic native white-on-black sunken field.  Only OWN
        // declarations count — an inherited BODY text= white must never
        // turn the field's text invisible.
        bool disabled = box.Element?.HasAttr("disabled") == true;
        bool authoredBg = style.OwnBackground && style.BackgroundColor != Color.Transparent;
        Color bgColor = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                     : authoredBg ? style.BackgroundColor : Color.White;
        Color fgColor = disabled ? Color.Gray
                     : style.OwnColor ? style.Color : Color.Black;

        using (var faceBrush = CreateFillPaint(bgColor))
            g.FillRectangle(faceBrush, rect.X, rect.Y, rect.Width, rect.Height);
        if (HasAuthoredControlBorder(style))
            PaintAuthoredControlBorder(g, box, style, bgColor);
        else
            PaintSunkenRect(g, rect, 2, bgColor);

        var font = ResolveFont(fonts, style);
        using var brush = CreateFillPaint(isPlaceholder ? Color.Gray : fgColor);
        SKTextAlign textAlign = style.OwnTextAlign
            ? (style.TextAlign == TextAlign.Center ? SKTextAlign.Center
              : style.TextAlign == TextAlign.Right ? SKTextAlign.Right
              : SKTextAlign.Left)
            : SKTextAlign.Left;
        var sf = new SkiaTextOptions(
            SKTextAlign.Left, verticalCenter: true, clip: true, ellipsis: false);

        var textRect = new RectangleF(face.X + 3, face.Y,
                                      Math.Max(0, face.Width - 6), face.Height);
        float fieldScroll = 0f;
        if (!isPassword && !isPlaceholder && box.Element != null)
            fieldScroll = Math.Max(0f, FieldScrollResolver?.Invoke(box.Element) ?? 0f);

        // Skia text edging is a mutable Skia text state. Password masks may
        // use single-bit grid fitting for crisp '*' glyphs, but that setting
        // must never leak into the text painted after this control. Save the
        // full graphics state and explicitly select the correct hint for this draw.
        var textState = g.Save();
        var previousEdging = font.SkFont.Edging;
        try
        {
            g.SetClip(textRect, SKClipOperation.Intersect);
            font.SkFont.Edging = isPassword ? SKFontEdging.Alias : SKFontEdging.Antialias;

            float lineY = textRect.Y + Math.Max(0f, (textRect.Height - font.GetHeight()) * 0.5f);
            if (isPassword && !isPlaceholder && box.Element != null)
            {
                int length = text.Length;
                float advance = PasswordMaskLayout.GetAdvance(font);
                float totalWidth = length * advance;
                float passwordX = textRect.X;
                if (totalWidth < textRect.Width - 0.01f)
                {
                    passwordX = textAlign switch
                    {
                        SKTextAlign.Center => textRect.X + (textRect.Width - totalWidth) * 0.5f,
                        SKTextAlign.Right => textRect.Right - totalWidth,
                        _ => textRect.X
                    };
                }
                DrawPasswordMaskRange(g, length, font, brush, passwordX, textRect.Y,
                    textRect.Height, 0, length);
            }
            else if (!string.IsNullOrEmpty(text))
            {
                float totalWidth = font.SkFont.MeasureText(text);
                float drawX = textRect.X;
                if (totalWidth < textRect.Width - 0.01f)
                {
                    drawX = textAlign switch
                    {
                        SKTextAlign.Center => textRect.X + (textRect.Width - totalWidth) * 0.5f,
                        SKTextAlign.Right => textRect.Right - totalWidth,
                        _ => textRect.X
                    };
                }
                else
                {
                    drawX -= Math.Min(fieldScroll, Math.Max(0f, totalWidth - textRect.Width));
                }

                g.DrawString(text, font, brush, drawX, lineY, sf);
            }
        }
        finally
        {
            font.SkFont.Edging = previousEdging;
            g.Restore(textState);
        }
    }

    private static void DrawPasswordMaskRange(SkiaRenderContext g, int length, Font font, SKPaint paint,
                                              float x, float y, float height, int start, int end)
    {
        if (length <= 0 || end <= start) return;
        start = Math.Clamp(start, 0, length);
        end = Math.Clamp(end, start, length);

        float advance = PasswordMaskLayout.GetAdvance(font);

        // Use the same centered-in-line metrics as ordinary control text. The
        // previous x/y overload treated y as a baseline, so password masks were
        // painted at the top of the input instead of vertically centered. A
        // per-glyph rectangle also makes the horizontal alignment deterministic.
        var glyphOptions = new SkiaTextOptions(
            SKTextAlign.Center, verticalCenter: true, clip: true, ellipsis: false);
        for (int i = start; i < end; i++)
        {
            var glyphRect = new RectangleF(
                x + i * advance, y, Math.Max(1f, advance), Math.Max(1f, height));
            g.DrawString("*", font, paint, glyphRect, glyphOptions);
        }
    }

    private static void PaintCheckboxOrRadio(SkiaRenderContext g, LayoutBox box, bool isRadio)
    {
        var rect = box.ContentRect;
        float size = Math.Min(rect.Width, rect.Height);
        float x = rect.X + (rect.Width - size) / 2;
        float y = rect.Y + (rect.Height - size) / 2;
        bool disabled = box.Element?.HasAttr("disabled") == true;
        Color face = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0) : Color.White;
        Color controlColor = disabled ? Color.Gray : Color.Black;

        bool isChecked = box.Element!.HasAttr("checked");
        var controlRect = new RectangleF(x, y, size, size);
        if (isRadio)
        {
            using (var shadow = CreateFillPaint(Color.FromArgb(0x80, 0x80, 0x80)))
                g.FillEllipse(shadow, x, y, size, size);
            using (var light = CreateFillPaint(Color.FromArgb(0xC0, 0xC0, 0xC0)))
                g.FillEllipse(light, x + 1.5f, y + 1.5f, size - 1.5f, size - 1.5f);
            using (var well = CreateFillPaint(face))
                g.FillEllipse(well, x + 2f, y + 2f, size - 4f, size - 4f);

            if (isChecked)
                using (var brush = CreateFillPaint(controlColor))
                    g.FillEllipse(brush,
                    x + size * 0.32f, y + size * 0.32f,
                    size * 0.36f, size * 0.36f);
        }
        else
        {
            using (var well = CreateFillPaint(face))
                g.FillRectangle(well, x, y, size, size);
            PaintSunkenRect(g, controlRect, 2, face);
            if (isChecked)
            {
                // a filled outline, so the diagonals stay smooth when zoomed
                using var tick = CreateFillPaint(controlColor);
                float unit = size / 13f;
                using var builder = new SKPathBuilder();
                builder.MoveTo(x + 3f * unit, y + 5.5f * unit);
                builder.LineTo(x + 5.25f * unit, y + 7.75f * unit);
                builder.LineTo(x + 10f * unit, y + 3f * unit);
                builder.LineTo(x + 10f * unit, y + 5.5f * unit);
                builder.LineTo(x + 5.25f * unit, y + 10.25f * unit);
                builder.LineTo(x + 3f * unit, y + 8f * unit);
                builder.Close();
                using var path = builder.Detach();
                g.Canvas.DrawPath(path, tick);
            }
        }
    }

    private void PaintSelect(SkiaRenderContext g, LayoutBox box, FontCache fonts)
    {
        var elem = box.Element!;
        var rect = box.BorderRect;
        var face = box.ContentRect;
        var style = elem.Style ?? FallbackStyle(elem);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        bool disabled = elem.HasAttr("disabled");

        var font = ResolveFont(fonts, style);

        int sizeAttr = Math.Max(1, elem.GetAttrInt("size", 1));
        bool isListbox = sizeAttr > 1 || elem.HasAttr("multiple");   // MULTIPLE → listbox, era rule
        int visibleRows = elem.HasAttr("multiple") && sizeAttr == 1 ? 4 : sizeAttr;

        // OPTGROUP-aware row model (Task 9): header rows are non-selectable,
        // options inside a group are indented.  The flat options list is
        // derived back out of it for the closed-dropdown face below.
        var rows = SelectRowModel.Build(elem);
        var options = rows.Where(r => r.Option != null).Select(r => r.Option!).ToList();

        Color selectFaceColor = disabled
            ? Color.FromArgb(0xE0, 0xE0, 0xE0)
            : style.OwnBackground && style.BackgroundColor != Color.Transparent
                ? style.BackgroundColor
                : Color.White;
        using var faceBrush = CreateFillPaint(selectFaceColor);
        g.FillRectangle(faceBrush, rect.X, rect.Y, rect.Width, rect.Height);
        if (HasAuthoredControlBorder(style))
            PaintAuthoredControlBorder(g, box, style, selectFaceColor);
        else
            PaintSunkenRect(g, rect, 2, selectFaceColor);

        if (isListbox && rows.Count > 0)
        {
            float rowH = font.GetHeight() + 2;
            visibleRows = Math.Max(1, visibleRows);
            int maxScroll = Math.Max(0, rows.Count - visibleRows);
            int scrollOffset = Math.Clamp(SelectScrollResolver?.Invoke(elem) ?? 0, 0, maxScroll);
            bool needsScrollbar = rows.Count > visibleRows && face.Width >= 16;
            const float scrollbarWidth = 14f;
            float optionWidth = Math.Max(1f, face.Width - (needsScrollbar ? scrollbarWidth : 0f));
            var optionFace = new RectangleF(face.X, face.Y, optionWidth, face.Height);

            // Group headers render bold-ish (a heavier weight of the control
            // font), like the era dropdowns.
            var headerFamily = style.FontFamily is { Count: > 0 } ? style.FontFamily : DefaultFontFamily;
            var headerFont = fonts.ResolveForCss(headerFamily,
                Math.Max(1f, style.FontSize), 700, false, false,
                style.FontSizeAdjust, style.FontStretch);

            int displayRows = Math.Min(visibleRows, rows.Count - scrollOffset);
            var state = g.Save();
            try
            {
                g.SetClip(optionFace, SKClipOperation.Intersect);
                for (int row = 0; row < displayRows; row++)
                {
                    var r = rows[scrollOffset + row];
                    float rowY = face.Y + row * rowH;
                    if (rowY + rowH > face.Bottom) break;

                    if (r.IsGroupHeader)
                    {
                        // Non-selectable group header — plain face, no
                        // selection band, label from LABEL/direct text.
                        using var headerBrush = CreateFillPaint(disabled ? Color.Gray : Color.Black);
                        g.DrawString(GlyphSubstitution.MapGlyphs(r.Label), headerFont, headerBrush,
                            optionFace.X + 3 + r.Indent, rowY + 1);
                        continue;
                    }

                    var opt = r.Option!;
                    bool selected = opt.HasAttr("selected");
                    if (selected)
                        g.FillRectangle(FillPaintFor(Color.Navy),
                            optionFace.X + 1 + r.Indent, rowY,
                            Math.Max(1f, optionFace.Width - 2 - r.Indent), rowH);

                    var optionStyle = opt.Style;
                    Color optionColor = optionStyle != null
                        ? EffectiveTextColor(optionStyle)
                        : Color.Black;
                    using var brush = CreateFillPaint(disabled || SelectRowModel.IsDisabled(opt)
                        ? Color.Gray : selected ? Color.White : optionColor);
                    g.DrawString(GlyphSubstitution.MapGlyphs(r.Label), font, brush,
                        optionFace.X + 3 + r.Indent, rowY + 1);
                }
            }
            finally
            {
                g.Restore(state);
            }

            if (needsScrollbar)
                PaintSelectScrollbar(g, face, rows.Count, visibleRows, scrollOffset);
            return;
        }

        // Dropdown: selected option text + arrow
        var selectedOpt = options.FirstOrDefault(o => o.HasAttr("selected"))
                       ?? options.FirstOrDefault();
        string text = selectedOpt != null
            ? GlyphSubstitution.MapGlyphs(SelectRowModel.OptionLabel(selectedOpt))
            : "";

        Color selectedOptionColor = selectedOpt?.Style is { } selectedStyle
            ? EffectiveTextColor(selectedStyle)
            : Color.Black;
        using var brush2 = CreateFillPaint(disabled ? Color.Gray : selectedOptionColor);
        var sf = new SkiaTextOptions(
            SKTextAlign.Left, verticalCenter: true, clip: true, ellipsis: true);

        const float arrowButtonWidth = 16f;
        var textRect = new RectangleF(face.X + 3, face.Y,
            Math.Max(0f, face.Width - arrowButtonWidth - 4f), face.Height);
        g.DrawString(text, font, brush2, textRect, sf);

        // Arrow button
        var arrowButton = new RectangleF(
            face.Right - arrowButtonWidth, face.Top + 1f,
            arrowButtonWidth - 1f, Math.Max(1f, face.Height - 2f));
        Color arrowFace = disabled
            ? Color.FromArgb(0xD0, 0xD0, 0xD0)
            : Color.FromArgb(0xC0, 0xC0, 0xC0);
        PaintRaisedRect(g, arrowButton, 2, arrowFace);
        float arrowX = arrowButton.Left + (arrowButton.Width - 8f) / 2f;
        float arrowY = face.Y + face.Height / 2;
        using var arrowBrush = CreateFillPaint(disabled ? Color.Gray : Color.Black);
        g.FillPolygon(arrowBrush, new[]
        {
            new PointF(arrowX, arrowY - 4),
            new PointF(arrowX + 8, arrowY - 4),
            new PointF(arrowX + 4, arrowY + 3)
        });
    }

    private static void PaintSelectScrollbar(SkiaRenderContext g, RectangleF face,
                                              int optionCount, int visibleRows,
                                              int scrollOffset)
    {
        if (optionCount <= visibleRows || face.Width < 16 || face.Height < 8) return;

        const float barWidth = 14f;
        float trackX = face.Right - barWidth + 1f;
        float trackY = face.Top + 1f;
        float trackHeight = Math.Max(1f, face.Height - 2f);
        ScrollbarPainter.Track(g.Canvas, new RectangleF(trackX, trackY, barWidth - 1f, trackHeight));
        float maxThumbHeight = Math.Max(1f, trackHeight - 2f);
        float thumbHeight = Math.Min(maxThumbHeight, Math.Max(10f,
            trackHeight * visibleRows / Math.Max(1f, optionCount)));
        float travel = Math.Max(0f, trackHeight - 2f - thumbHeight);
        int maxScroll = Math.Max(0, optionCount - visibleRows);
        float thumbY = trackY + 1f +
            travel * Math.Clamp(scrollOffset / (float)Math.Max(1, maxScroll), 0f, 1f);
        ScrollbarPainter.Thumb(g.Canvas, new RectangleF(trackX, thumbY, barWidth - 1f, thumbHeight));
    }

    private static void PaintAuthoredControlBorder(SkiaRenderContext g, LayoutBox box,
        ComputedStyle style, Color background)
    {
        if (style.OwnBorderTopStyle)
            PaintBorderSide(g, box.BorderRect, box.BorderTop, style.BorderTopStyle,
                BorderColorOrBlack(style.BorderTopColor), BorderSide.Top, background,
                box.BorderLeft, box.BorderRight, authoredStyle: true);
        if (style.OwnBorderRightStyle)
            PaintBorderSide(g, box.BorderRect, box.BorderRight, style.BorderRightStyle,
                BorderColorOrBlack(style.BorderRightColor), BorderSide.Right, background,
                box.BorderTop, box.BorderBottom, authoredStyle: true);
        if (style.OwnBorderBottomStyle)
            PaintBorderSide(g, box.BorderRect, box.BorderBottom, style.BorderBottomStyle,
                BorderColorOrBlack(style.BorderBottomColor), BorderSide.Bottom, background,
                box.BorderLeft, box.BorderRight, authoredStyle: true);
        if (style.OwnBorderLeftStyle)
            PaintBorderSide(g, box.BorderRect, box.BorderLeft, style.BorderLeftStyle,
                BorderColorOrBlack(style.BorderLeftColor), BorderSide.Left, background,
                box.BorderTop, box.BorderBottom, authoredStyle: true);
    }

    private static bool HasAuthoredControlBorder(ComputedStyle style) =>
        style.OwnBorderTopStyle || style.OwnBorderRightStyle ||
        style.OwnBorderBottomStyle || style.OwnBorderLeftStyle;

    private void PaintTextArea(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                               bool isFocused)
    {
        var elem = box.Element!;
        var rect = box.BorderRect;
        var face = box.ContentRect;
        var style = elem.Style ?? FallbackStyle(elem);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        bool disabled = elem.HasAttr("disabled");
        bool authoredBg = style.OwnBackground && style.BackgroundColor != Color.Transparent;
        Color bgColor = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0)
                     : authoredBg ? style.BackgroundColor : Color.White;
        Color fgColor = disabled ? Color.Gray
                     : style.OwnColor ? style.Color : Color.Black;

        using (var faceBrush = CreateFillPaint(bgColor))
            g.FillRectangle(faceBrush, rect.X, rect.Y, rect.Width, rect.Height);
        if (HasAuthoredControlBorder(style))
            PaintAuthoredControlBorder(g, box, style, bgColor);
        else
            PaintSunkenRect(g, rect, 2, bgColor);

        var font = ResolveFont(fonts, style);
        string text = elem.InnerText ?? "";
        using var brush = CreateFillPaint(fgColor);
        bool wrapOff = elem.GetAttrOrDefault("wrap", "").Trim()
            .Equals("off", StringComparison.OrdinalIgnoreCase);

        var layout = TextareaOverlay.CalculateLayout(g.Canvas, text, font,
            face.Width, face.Height, wrapOff);
        var textareaState = TextareaStateResolver?.Invoke(elem) ?? default;
        int requestedScroll = textareaState.ScrollLine;
        int scrollLine = Math.Clamp(requestedScroll, 0,
            Math.Max(0, layout.Lines.Count - layout.VisibleLines));
        float requestedScrollX = textareaState.ScrollX;
        float maxScrollX = Math.Max(0f, layout.TextWidth - layout.TextViewportWidth);
        float scrollX = wrapOff ? Math.Clamp(requestedScrollX, 0f, maxScrollX) : 0f;

        int textState = g.Save();
        try
        {
            g.SetClip(new RectangleF(face.X + 1, face.Y + 1,
                Math.Max(1, face.Width - 2), Math.Max(1, face.Height - 2)),
                SKClipOperation.Intersect);
            TextareaOverlay.DrawLines(g.Canvas, text, font, layout.Lines, brush,
                face.X + 3 - scrollX, face.Y + 2,
                layout.TextWidth, layout.LineHeight, scrollLine,
                layout.VisibleLines + 1);
        }
        finally
        {
            g.Restore(textState);
        }

        // The scrollbar is focus-owned UI.  Its absence while unfocused is
        // intentional, but the text layout still reserves the same gutter so
        // wrapping does not jump when focus moves away.
        if (isFocused && layout.NeedsVerticalScrollbar)
            PaintTextareaScrollbar(g, face, layout.Lines.Count,
                layout.VisibleLines, scrollLine,
                authoredBg ? bgColor : Color.FromArgb(0xE0, 0xE0, 0xE0));
        if (isFocused && layout.NeedsHorizontalScrollbar)
            PaintTextareaHorizontalScrollbar(g, face, layout.TextWidth,
                layout.TextViewportWidth, scrollX, layout.NeedsVerticalScrollbar,
                authoredBg ? bgColor : Color.FromArgb(0xE0, 0xE0, 0xE0));
    }

    private static void PaintTextareaScrollbar(SkiaRenderContext g, RectangleF face,
                                               int lineCount, int visibleLines,
                                               int scrollLine, Color trackColor)
    {
        if (lineCount <= visibleLines || face.Width < 16 || face.Height < 8) return;

        const float barWidth = 14f;
        float trackX = face.Right - barWidth + 1f;
        float trackY = face.Top + 1f;
        float trackHeight = Math.Max(1f, face.Height - 2f);
        ScrollbarPainter.Track(g.Canvas, new RectangleF(trackX, trackY, barWidth - 1f, trackHeight), trackColor);

        float thumbHeight = Math.Clamp(
            trackHeight * visibleLines / Math.Max(1f, lineCount), 10f, trackHeight - 2f);
        float travel = Math.Max(0f, trackHeight - 2f - thumbHeight);
        int maxLine = Math.Max(0, lineCount - visibleLines);
        float thumbY = trackY + 1f +
            travel * Math.Clamp(scrollLine / (float)Math.Max(1, maxLine), 0f, 1f);
        ScrollbarPainter.Thumb(g.Canvas, new RectangleF(trackX, thumbY, barWidth - 1f, thumbHeight));
    }

    private static void PaintTextareaHorizontalScrollbar(
        SkiaRenderContext g, RectangleF face, float textWidth,
        float viewportWidth, float scrollX, bool hasVerticalScrollbar,
        Color trackColor)
    {
        const float barHeight = 14f;
        if (face.Width < 16f || face.Height < barHeight + 8f) return;
        float trackWidth = Math.Max(1f,
            face.Width - 2f - (hasVerticalScrollbar ? barHeight : 0f));
        float trackY = face.Bottom - barHeight + 1f;
        float thumbWidth = Math.Clamp(
            trackWidth * viewportWidth / Math.Max(viewportWidth, textWidth),
            10f, Math.Max(10f, trackWidth - 2f));
        float travel = Math.Max(0f, trackWidth - 2f - thumbWidth);
        float maxScroll = Math.Max(0f, textWidth - viewportWidth);
        float thumbX = face.Left + 1f +
            travel * Math.Clamp(scrollX / Math.Max(1f, maxScroll), 0f, 1f);
        ScrollbarPainter.Track(g.Canvas, new RectangleF(face.Left + 1f, trackY, trackWidth, barHeight - 1f), trackColor);
        ScrollbarPainter.Thumb(g.Canvas, new RectangleF(thumbX, trackY, thumbWidth, barHeight - 1f));
    }

    private void PaintButton(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                             string text, DomElement? richContent = null,
                             ImageCache? images = null)
    {
        var style = box.Element!.Style ?? FallbackStyle(box.Element);
        var rect = box.BorderRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        bool pressed = box.Element != null && ReferenceEquals(box.Element, PressedElement);
        bool disabled = box.Element?.HasAttr("disabled") == true;

        bool authoredBg = style.OwnBackground && style.BackgroundColor != Color.Transparent;
        Color face = disabled ? Color.FromArgb(0xE0, 0xE0, 0xE0)
            : authoredBg ? style.BackgroundColor : Color.FromArgb(0xC0, 0xC0, 0xC0);
        using var faceBrush = CreateFillPaint(face);
        g.FillRectangle(faceBrush, rect.X, rect.Y, rect.Width, rect.Height);
        if (HasAuthoredControlBorder(style))
            PaintAuthoredControlBorder(g, box, style, face);
        else if (pressed)
            PaintSunkenRect(g, rect, 2, face);
        else
            PaintRaisedRect(g, rect, 2, face);

        // MUST be GenericTypographic like InlineLayout._sf: a plain Skia text options
        // adds ~1/6em of side padding that layout never reserved, which pushed
        // the label past the face and got it ellipsized ("Submit...").
        // Win95 buttons clip, they never ellipsize.
        // Centre on the whole border box (minus the 2px bevel) instead of the
        // content rect, which layout may have shrunk by padding.
        var textRect = RectangleF.Inflate(rect, -2, -2);
        if (pressed) textRect.Offset(1, 1);
        if (richContent != null)
            PaintRichButtonContent(g, richContent, fonts, images, textRect, disabled, text);
        else
        {
            string displayText = style.TextTransform switch
            {
                TextTransform.Uppercase => text.ToUpperInvariant(),
                TextTransform.Lowercase => text.ToLowerInvariant(),
                TextTransform.Capitalize => CapitalizeWords(text),
                _ => text
            };
            var font = ResolveFont(fonts, style);
            using var brush = CreateFillPaint(disabled ? Color.Gray
                : style.OwnColor ? EffectiveTextColor(style) : Color.Black);
            g.DrawString(displayText, font, brush, textRect, ButtonText);
        }
    }

    private void PaintRichButtonContent(SkiaRenderContext g, DomElement button,
                                       FontCache fonts, ImageCache? images, RectangleF rect,
                                       bool disabled, string fallbackText)
    {
        var runs = new List<RichButtonRun>();
        bool previousWasSpace = true;
        void Visit(DomNode node, ComputedStyle inherited)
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
                    string raw = normalized.ToString();
                    string transformed = inherited.TextTransform switch
                    {
                        TextTransform.Uppercase => raw.ToUpperInvariant(),
                        TextTransform.Lowercase => raw.ToLowerInvariant(),
                        TextTransform.Capitalize => CapitalizeWords(raw),
                        _ => raw
                    };
                    string text = GlyphSubstitution.MapGlyphs(transformed);
                    var font = ResolveFont(fonts, inherited);
                    runs.Add(new RichButtonRun(text, font, inherited,
                        font.SkFont.MeasureText(text), null, 0f, 0f));
                }
                return;
            }

            if (node is DomElement element)
            {
                inherited = element.Style ?? inherited;
                if (element.TagName == "img")
                {
                    string? src = element.GetAttr("src");
                    if (images != null && !string.IsNullOrEmpty(src) &&
                        TryGetFrame(images, ImageCache.ResolveUrl(src, _baseUrl), out var frame) &&
                        frame != null)
                    {
                        var imageBox = element.LayoutBox;
                        float imageWidth = imageBox is { Width: > 0f }
                            ? imageBox.BorderRect.Width : frame.Width;
                        float imageHeight = imageBox is { Height: > 0f }
                            ? imageBox.BorderRect.Height : frame.Height;
                        var font = ResolveFont(fonts, inherited);
                        runs.Add(new RichButtonRun(string.Empty, font, inherited,
                            imageWidth, frame, imageWidth, imageHeight));
                        previousWasSpace = false;
                    }
                    return;
                }
            }
            foreach (var child in node.Children)
                Visit(child, inherited);
        }

        var buttonStyle = button.Style ?? FallbackStyle(button);
        Visit(button, buttonStyle);
        if (runs.Count > 0 && runs[^1].Text.EndsWith(' '))
        {
            var last = runs[^1];
            if (last.Image == null)
            {
                string trimmed = last.Text.TrimEnd();
                runs[^1] = last with
                {
                    Text = trimmed,
                    Width = last.Font.SkFont.MeasureText(trimmed)
                };
            }
        }
        if (runs.Count == 0)
        {
            var font = ResolveFont(fonts, button.Style ?? FallbackStyle(button));
            runs.Add(new RichButtonRun(fallbackText, font, button.Style ?? FallbackStyle(button),
                font.SkFont.MeasureText(fallbackText), null, 0f, 0f));
        }

        float totalWidth = runs.Sum(run => run.Width);
        float lineHeight = runs.Max(run => Math.Max(
            run.Font.GetHeight(), run.ImageHeight));
        float top = rect.Top + Math.Max(0f, (rect.Height - lineHeight) * 0.5f);
        float x = rect.Left + Math.Max(0f, (rect.Width - totalWidth) * 0.5f);
        int clipState = g.Save();
        try
        {
            g.SetClip(rect, SKClipOperation.Intersect);
            foreach (var run in runs)
            {
                if (run.Image is { } image)
                {
                    float imageY = top + Math.Max(0f, (lineHeight - run.ImageHeight) / 2f);
                    g.DrawImage(image, new RectangleF(
                        x, imageY, run.ImageWidth, run.ImageHeight));
                    x += run.Width;
                    continue;
                }
                if (run.Text.Length == 0) continue;
                Color color = disabled ? Color.Gray : EffectiveTextColor(run.Style);
                using var brush = CreateFillPaint(color);
                g.DrawString(run.Text, run.Font, brush, x, top, TypographicText);
                if (run.Style.TextDecoration.HasFlag(TextDecoration.Underline))
                {
                    using var underline = CreateFillPaint(color);
                    float y = top + run.Font.GetHeight() - 1f;
                    g.DrawLine(underline, x, y, x + run.Width, y);
                }
                x += run.Width;
            }
        }

        finally
        {
            g.Restore(clipState);
        }
    }

    private readonly record struct RichButtonRun(
        string Text, Font Font, ComputedStyle Style, float Width,
        Bitmap? Image, float ImageWidth, float ImageHeight);

    // ── List markers ─────────────────────────────────────────────────────

    private void PaintListMarker(SkiaRenderContext g, LayoutBox box, FontCache fonts,
                                 ImageCache images)
    {
        var elem = box.Element!;
        var parent = elem.Parent as DomElement;
        if (parent == null) return;

        string parentTag = parent.TagName;

        // <li TYPE=...> beats <ul TYPE=...>/<ol TYPE=...>
        string? type = (elem.GetAttr("type") ?? parent.GetAttr("type"))?.Trim();
        int value = elem.GetAttrInt("value", -1);
        int start = parent.GetAttrInt("start", 1);

        var style = elem.Style ?? FallbackStyle(elem);
        var listStyle = style.Clone();
        if (!style.OwnListStyleType && parent.Style != null)
            listStyle.ListStyleType = parent.Style.ListStyleType;
        if (!style.OwnListStyleImage && parent.Style != null)
            listStyle.ListStyleImage = parent.Style.ListStyleImage;
        var font = ResolveFont(fonts, style);
        Color markerColor = EffectiveTextColor(style);

        float markerY = box.Y + box.BorderTop + box.PaddingTop;
        var firstContent = box.Descendants().FirstOrDefault(child =>
            !string.IsNullOrWhiteSpace(child.TextRun) || child.BoxType == BoxType.Replaced);
        if (firstContent != null)
            markerY = firstContent.Y;
        bool inside = box.ListMarkerInside;
        float insideX = box.X + box.BorderLeft + box.PaddingLeft + 2f;
        float insideContentStart = firstContent?.X ??
            box.X + box.BorderLeft + box.PaddingLeft + 20f;

        if (style.GeneratedBefore is { Display: DisplayValue.Marker } markerStyle)
        {
            string markerText = markerStyle.ResolvedGeneratedContentText ??
                LayoutEngine.GeneratedContentText(markerStyle.Content ?? [], elem);
            if (markerText.Length > 0)
            {
                var markerFont = ResolveFont(fonts, markerStyle);
                using var markerBrush = CreateFillPaint(EffectiveTextColor(markerStyle));
                float markerOffset = Math.Max(0f, markerStyle.MarkerOffset);
                float markerWidth = g.MeasureString(markerText, markerFont).Width;
                float markerX = inside
                    ? insideContentStart - markerWidth - 2f
                    : box.X - markerOffset - markerWidth;
                g.DrawString(markerText, markerFont, markerBrush,
                    markerX, markerY, TypographicText);
            }
            return;
        }

        if (listStyle.ListStyleType == ListStyleType.None)
            return;

        if (listStyle.ListStyleImage is { Length: > 0 } imageUrl)
        {
            string absolute = ImageCache.ResolveUrl(imageUrl, _baseUrl);
            if (TryGetFrame(images, absolute, out var frame) && frame != null)
            {
                float markerX = inside ? insideContentStart - frame.Width - 2f
                    : box.X - frame.Width - 4f - Math.Max(0f, style.MarkerOffset);
                float imageLineHeight = firstContent?.Height > 0f
                    ? firstContent.Height
                    : font.GetHeight();
                g.DrawImage(frame, markerX, markerY + (imageLineHeight - frame.Height) * 0.5f,
                    frame.Width, frame.Height);
                return;
            }
        }

        using var brush = CreateFillPaint(markerColor);

        if (parentTag == "ol")
        {
            // Ordinal: honour VALUE attr; otherwise count preceding <li>
            // siblings + START
            int index = value;
            if (index < 0)
            {
                index = start;
                foreach (var sib in parent.Children)
                {
                    if (sib == elem) break;
                    if (sib is DomElement de && de.TagName == "li")
                    {
                        int siblingValue = de.GetAttrInt("value", -1);
                        index = siblingValue >= 0 ? siblingValue + 1 : index + 1;
                    }
                }
            }

            // TYPE is case-sensitive: "A"/"I" are the uppercase forms.
            string marker = type switch
            {
                "a" => MarkerLetters(index, 'a'),
                "A" => MarkerLetters(index, 'A'),
                "i" => MarkerRoman(index, lowercase: true),
                "I" => MarkerRoman(index, lowercase: false),
                _ => FormatListMarker(listStyle.ListStyleType, index)
            };

            string label = marker + ".";
            var sf = TypographicText;
            var markerFont = ResolveFontForText(fonts, style, label);
            var size = g.MeasureString(label, markerFont);
            float markerRight = inside
                ? insideX + Math.Max(16f, size.Width)
                : box.X - 4f - Math.Max(0f, style.MarkerOffset);
            g.DrawString(label, markerFont, brush, markerRight - size.Width, markerY, sf);
            return;
        }

        // Unordered: disc / circle / square, with nesting-depth default
        // (disc → circle → square, per the era's nesting behaviour)
        if (parentTag is "ul" or "menu" or "dir" || style.Display == DisplayValue.ListItem)
        {
            // CSS list-style-* is inherited by the <li>; use the computed
            // style rather than looking only at the old HTML TYPE attribute.
            // `none` means there is no marker at all.
            // HTML TYPE and CSS list-style-type are explicit choices.  When
            // neither is present, use the historical nested-list convention
            // (disc -> circle -> square).  The old code could never reach its
            // depth fallback because every <ul>/<menu>/<dir> received the UA
            // ListStyleType.Disc value during style resolution, so even
            // TYPE=circle/square collapsed to a filled disc at paint time.
            bool explicitHtmlType = !string.IsNullOrWhiteSpace(type);
            bool explicitCssType = style.OwnListStyleType ||
                                   parent.Style?.OwnListStyleType == true;

            string shape;
            if (explicitHtmlType || explicitCssType)
            {
                shape = listStyle.ListStyleType switch
                {
                    ListStyleType.Circle => "circle",
                    ListStyleType.Square => "square",
                    ListStyleType.Disc => "disc",
                    ListStyleType.LowerAlpha or ListStyleType.UpperAlpha or
                    ListStyleType.LowerGreek or ListStyleType.LowerRoman or
                    ListStyleType.UpperRoman or ListStyleType.Decimal or
                    ListStyleType.DecimalLeadingZero or ListStyleType.Armenian or
                    ListStyleType.Georgian or ListStyleType.Hebrew or
                    ListStyleType.Hiragana or ListStyleType.Katakana or
                    ListStyleType.HiraganaIroha or ListStyleType.KatakanaIroha or
                    ListStyleType.CjkIdeographic => "number",
                    _ => (type ?? "").ToLowerInvariant()
                };
            }
            else
            {
                int depth = 0;
                var p = elem.Parent;
                while (p != null)
                {
                    if (p is DomElement pe && pe.TagName is "ul" or "menu" or "dir")
                        depth++;
                    p = p.Parent;
                }
                shape = depth <= 1 ? "disc" : depth == 2 ? "circle" : "square";
            }

            float markerSize = Math.Max(4f, (style.FontSize > 0f ? style.FontSize : 16f) * 0.33f);
            float cx = inside ? insideX + markerSize * 0.5f + 2f
                : box.X - 10f - Math.Max(0f, style.MarkerOffset);
            float markerLineHeight = firstContent?.Height > 0f
                ? firstContent.Height
                : font.GetHeight();
            float cy = markerY + markerLineHeight * 0.5f;
            float half = markerSize * 0.5f;

            if (shape == "number")
            {
                int index = 1;
                foreach (var sibling in parent.Children)
                {
                    if (ReferenceEquals(sibling, elem)) break;
                    if (sibling is DomElement siblingElement &&
                        siblingElement.Style?.Display == DisplayValue.ListItem)
                        index++;
                }
                string marker = FormatListMarker(listStyle.ListStyleType, index);
                string label = marker + ".";
                var markerFont = ResolveFontForText(fonts, style, label);
                var size = g.MeasureString(label, markerFont);
                float markerRight = inside
                    ? insideX + Math.Max(16f, size.Width)
                    : box.X - 4f - Math.Max(0f, style.MarkerOffset);
                g.DrawString(label, markerFont, brush, markerRight - size.Width, markerY, TypographicText);
                return;
            }

            switch (shape)
            {
                case "circle":
                    using (var pen = CreateStrokePaint(markerColor, 1))
                        g.DrawEllipse(pen, cx - half, cy - half, markerSize, markerSize);
                    break;
                case "square":
                    g.FillRectangle(brush, cx - half, cy - half, markerSize, markerSize);
                    break;
                default:
                    g.FillEllipse(brush, cx - half, cy - half, markerSize, markerSize);
                    break;
            }
        }
    }

    internal static string FormatListMarker(ListStyleType type, int index)
    {
        if (type == ListStyleType.DecimalLeadingZero && index is >= 0 and < 10)
            return "0" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return type switch
        {
            ListStyleType.LowerAlpha => MarkerLetters(index, 'a'),
            ListStyleType.UpperAlpha => MarkerLetters(index, 'A'),
            ListStyleType.LowerGreek => MarkerGreek(index),
            ListStyleType.LowerRoman => MarkerRoman(index, lowercase: true),
            ListStyleType.UpperRoman => MarkerRoman(index, lowercase: false),
            ListStyleType.Armenian => MarkerAlphabeticNumber(index,
                ["Ա", "Բ", "Գ", "Դ", "Ե", "Զ", "Է", "Ը", "Թ"],
                ["Ժ", "Ի", "Լ", "Խ", "Ծ", "Կ", "Հ", "Ձ", "Ղ"],
                ["Ճ", "Մ", "Յ", "Ն", "Շ", "Ո", "Չ", "Պ", "Ջ"],
                ["Ռ", "Ս", "Վ", "Տ", "Ր", "Ց", "Ւ", "Փ", "Ք"]),
            ListStyleType.Georgian => MarkerGeorgian(index),
            ListStyleType.Hebrew => MarkerHebrew(index),
            ListStyleType.Hiragana => MarkerSequence(index, "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわをん"),
            ListStyleType.Katakana => MarkerSequence(index, "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヲン"),
            ListStyleType.HiraganaIroha => MarkerSequence(index, "いろはにほへとちりぬるをわかよたれそつねならむうゐのおくやまけふこえてあさきゆめみしゑひもせす"),
            ListStyleType.KatakanaIroha => MarkerSequence(index, "イロハニホヘトチリヌルヲワカヨタレソツネナラムウヰノオクヤマケフコエテアサキユメミシヱヒモセス"),
            ListStyleType.CjkIdeographic => MarkerCjkIdeographic(index),
            _ => index.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    private static string MarkerSequence(int index, string sequence) =>
        index > 0 && index <= sequence.Length ? sequence[index - 1].ToString() :
            index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string MarkerCjkIdeographic(int index)
    {
        if (index == 0)
            return "〇";
        if (index < 0 || index > 9999)
            return index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        string[] digits = ["零", "一", "二", "三", "四", "五", "六", "七", "八", "九"];
        string[] units = ["", "十", "百", "千"];
        int[] places = [1000, 100, 10, 1];
        string result = "";
        bool pendingZero = false;

        for (int place = 3; place >= 0; place--)
        {
            int digit = index / places[place];
            index %= places[place];
            if (digit == 0)
            {
                if (result.Length > 0 && index > 0)
                    pendingZero = true;
                continue;
            }

            if (pendingZero)
            {
                result += digits[0];
                pendingZero = false;
            }
            if (!(place == 1 && digit == 1 && result.Length == 0))
                result += digits[digit];
            result += units[place];
        }

        return result;
    }

    private static string MarkerAlphabeticNumber(int index, string[] ones, string[] tens,
        string[] hundreds, string[] thousands)
    {
        if (index is < 1 or > 9999)
            return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[][] places = [ones, tens, hundreds, thousands];
        var result = new System.Text.StringBuilder();
        for (int place = 0; index > 0; place++, index /= 10)
        {
            int digit = index % 10;
            if (digit > 0)
                result.Insert(0, places[place][digit - 1]);
        }
        return result.ToString();
    }

    private static string MarkerGeorgian(int index)
    {
        string[] symbols =
        [
            "ა","ბ","გ","დ","ე","ვ","ზ","ჱ","თ","ი","კ","ლ","მ","ნ","ჲ","ო","პ","ჟ",
            "რ","ს","ტ","ჳ","უ","ფ","ქ","ღ","ყ","შ","ჩ","ც","ძ","წ","ჭ","ხ","ჴ","ჯ","ჰ","ჵ"
        ];
        int[] values =
        [
            1,2,3,4,5,6,7,8,9,10,20,30,40,50,60,70,80,90,
            100,200,300,400,500,600,700,800,900,
            1000,2000,3000,4000,5000,6000,7000,8000,9000,10000,10000,10000
        ];
        if (index is < 1 or > 19999)
            return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var result = new System.Text.StringBuilder();
        for (int i = values.Length - 1; i >= 0; i--)
            while (index >= values[i])
            {
                result.Append(symbols[i]);
                index -= values[i];
            }
        return result.ToString();
    }

    private static string MarkerHebrew(int index)
    {
        if (index is < 1 or > 9999)
            return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string result = index % 1000 == 0 ? string.Empty : MarkerHebrewUnderThousand(index % 1000);
        int thousands = index / 1000;
        while (thousands-- > 0)
            result = MarkerHebrewUnderThousand(1000) + result;
        return result;
    }

    private static string MarkerHebrewUnderThousand(int value)
    {
        string[] symbols =
        [
            "א","ב","ג","ד","ה","ו","ז","ח","ט","י","כ","ל","מ","נ","ס","ע","פ","צ","ק",
            "ר","ש","ת"
        ];
        int[] values = [1,2,3,4,5,6,7,8,9,10,20,30,40,50,60,70,80,90,100,200,300,400];
        if (value % 100 == 15) return MarkerHebrewUnderThousand(value - 9) + "ו";
        if (value % 100 == 16) return MarkerHebrewUnderThousand(value - 9) + "ז";
        var result = new System.Text.StringBuilder();
        for (int i = values.Length - 1; i >= 0; i--)
            while (value >= values[i])
            {
                result.Append(symbols[i]);
                value -= values[i];
            }
        return result.ToString();
    }

    private static string MarkerLetters(int index, char startChar)
    {
        // 1→a, 26→z, 27→aa (the era clamped at zz for sanity)
        if (index <= 0) index = 1;
        var sb = new System.Text.StringBuilder();
        while (index > 0)
        {
            index--;
            sb.Insert(0, (char)(startChar + index % 26));
            index /= 26;
        }
        return sb.ToString();
    }

    private static string MarkerGreek(int index)
    {
        string[] letters = ["α", "β", "γ", "δ", "ε", "ζ", "η", "θ", "ι", "κ", "λ", "μ",
                            "ν", "ξ", "ο", "π", "ρ", "σ", "τ", "υ", "φ", "χ", "ψ", "ω"];
        if (index <= 0) index = 1;
        var result = new System.Text.StringBuilder();
        while (index > 0)
        {
            index--;
            result.Insert(0, letters[index % letters.Length]);
            index /= letters.Length;
        }
        return result.ToString();
    }

    private static string MarkerRoman(int index, bool lowercase)
    {
        if (index <= 0) index = 1;
        int[] values = { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
        string[] syms = { "m", "cm", "d", "cd", "c", "xc", "l", "xl", "x", "ix", "v", "iv", "i" };
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < values.Length; i++)
        {
            while (index >= values[i])
            {
                sb.Append(syms[i]);
                index -= values[i];
            }
        }
        string result = sb.ToString();
        return lowercase ? result : result.ToUpperInvariant();
    }

    // ─────────────────────────────────────────────────────────────────────
    // DevTools-style overlay
    // ─────────────────────────────────────────────────────────────────────

    // FIX: the four stroke paints are allocated once per overlay (inside the recursion)
    // — F11 on a large tree churned thousands of native pens per paint.
    private static void PaintBoxOutlines(SkiaRenderContext g, LayoutBox root)
    {
        using var marginPen = CreateStrokePaint(Color.FromArgb(160, Color.Orange), 1);
        using var borderPen = CreateStrokePaint(Color.FromArgb(200, Color.Red), 1);
        using var paddingPen = CreateStrokePaint(Color.FromArgb(200, Color.Green), 1);
        using var contentPen = CreateStrokePaint(Color.FromArgb(220, Color.Blue), 1);
        PaintBoxOutlinesCore(g, root, marginPen, borderPen, paddingPen, contentPen);
    }

    private static void PaintBoxOutlinesCore(SkiaRenderContext g, LayoutBox box,
        SKPaint marginPen, SKPaint borderPen, SKPaint paddingPen, SKPaint contentPen)
    {
        if (box.Width > 0f || box.Height > 0f)
        {
            static void DrawRect(SkiaRenderContext g, SKPaint pen, RectangleF r)
            {
                if (r.Width <= 0f || r.Height <= 0f) return;
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }

            DrawRect(g, marginPen, box.MarginRect);
            DrawRect(g, borderPen, box.BorderRect);
            DrawRect(g, paddingPen, box.PaddingRect);
            DrawRect(g, contentPen, box.ContentRect);
        }

        foreach (var child in box.Children)
            PaintBoxOutlinesCore(g, child, marginPen, borderPen, paddingPen, contentPen);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────

    private static DomElement? FindAncestorElement(DomElement elem, string tagName)
    {
        // The element ITSELF counts — a text run directly inside <a> or
        // <font> carries that element as its own style element
        var node = elem as DomNode;
        while (node != null)
        {
            if (node is DomElement de)
            {
                if (de.TagName == tagName) return de;
                if (de.TagName is "body" or "html") break;
            }
            node = node.Parent;
        }
        return null;
    }

    private static ComputedStyle FallbackStyle(DomElement elem)
    {
        var s = new ComputedStyle();
        s.Color = Color.Black;
        s.FontFamily = ["Times New Roman", "serif"];
        s.FontSize = 16f;
        s.Display = DisplayValue.Inline;
        return s;
    }

    /// <summary>Parses a CSS url() value, stripping quotes.</summary>
    internal static string? ParseCssUrl(string? cssValue)
    {
        if (string.IsNullOrWhiteSpace(cssValue) || cssValue == "none")
            return null;

        ReadOnlySpan<char> span = cssValue.AsSpan().Trim();
        if (!span.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            return cssValue;

        // must be at least "url(x)" and properly closed — an unterminated
        // url( used to silently swallow its last character
        if (span.Length < 6 || span[^1] != ')')
            return null;

        span = span[4..^1].Trim();

        if (span.Length >= 2)
        {
            char first = span[0];
            if ((first == '"' || first == '\'') && span[^1] == first)
                span = span[1..^1];
        }

        return span.IsEmpty ? null : span.ToString();
    }

    /// <summary>Parses #rrggbb, #rgb, and named HTML colours.</summary>
    internal static Color ParseHtmlColor(string value)
    {
        return StyleResolver.ParseHtmlColor(value) ?? Color.Empty;
    }
}

internal enum ScrollArrow { Up, Down, Left, Right }

/// <summary>The one Win95 look shared by page, frame and control scrollbars.
/// Everything is an un-antialiased fill, so edges stay sharp when zoomed.</summary>
internal static class ScrollbarPainter
{
    private static readonly SKColor Face = new(212, 208, 200);
    private static readonly SKColor Light = new(255, 255, 255);
    private static readonly SKColor Shadow = new(128, 128, 128);
    private static readonly SKColor DarkShadow = new(64, 64, 64);
    private static readonly SKColor Groove = new(232, 230, 226);

    public static void Track(SKCanvas canvas, RectangleF rect, Color? color = null)
    {
        var fill = color is { } c ? new SKColor(c.R, c.G, c.B, c.A) : Groove;
        Fill(canvas, rect.X, rect.Y, rect.Width, rect.Height, fill);
    }

    /// <summary>A raised bevel, used for thumbs, buttons and the corner.</summary>
    public static void Thumb(SKCanvas canvas, RectangleF rect)
    {
        float x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height;
        Fill(canvas, x, y, w, h, Face);
        if (w < 4f || h < 4f) return;
        Fill(canvas, x + 1, y + 1, w - 3, 1, Light);
        Fill(canvas, x + 1, y + 1, 1, h - 3, Light);
        Fill(canvas, x + 1, y + h - 2, w - 2, 1, Shadow);
        Fill(canvas, x + w - 2, y + 1, 1, h - 2, Shadow);
        Fill(canvas, x, y + h - 1, w, 1, DarkShadow);
        Fill(canvas, x + w - 1, y, 1, h, DarkShadow);
    }

    public static void Button(SKCanvas canvas, RectangleF rect, ScrollArrow arrow)
    {
        Thumb(canvas, rect);
        float cx = MathF.Floor(rect.X + rect.Width / 2f);
        float cy = MathF.Floor(rect.Y + rect.Height / 2f);
        // Stacked 1px strips, so the arrow has stair-step edges instead of blur.
        for (int i = 0; i < 4; i++)
        {
            int span = arrow is ScrollArrow.Up or ScrollArrow.Left ? i : 3 - i;
            if (arrow is ScrollArrow.Up or ScrollArrow.Down)
                Fill(canvas, cx - span - 1, cy - 2 + i, span * 2 + 1, 1, SKColors.Black);
            else
                Fill(canvas, cx - 2 + i, cy - span - 1, 1, span * 2 + 1, SKColors.Black);
        }
    }

    private static void Fill(SKCanvas canvas, float x, float y, float width, float height, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = false };
        canvas.DrawRect(x, y, width, height, paint);
    }
}
