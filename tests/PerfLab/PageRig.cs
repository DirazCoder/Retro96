// PageRig — headless Retro96 pipeline that mirrors the BrowserCanvas shell
// frame loop, with per-stage timing so before/after numbers are comparable:
//
//   script      TickTimers() — the setInterval work (style writes, DOM ops)
//   layout      StyleResolver + LayoutEngine.BuildLayoutTree (or incremental)
//   record-page RenderToCanvas into an SKPictureRecorder (the display list)
//   raster-tiles rasterize the picture into 512px GPU-style tiles (CPU here)
//   composite   draw tiles + overlay passes + animated subtrees + fixed
//
// The stub BrowserCanvas cannot render, so the rig drives the Renderer
// directly, exactly as BrowserCanvas.OnPaintSurface does.
using System.Diagnostics;
using Retro96;
using Retro96.Drawing;
using Retro96.Engine;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Js;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;
using Retro96.Engine.Render;
using SkiaSharp;

namespace PerfLab;

public sealed class StageTimings
{
    public string Name = "";
    public double ScriptMs;
    public double LayoutMs;
    public double RecordMs;
    public double RasterMs;
    public double CompositeMs;
    public double FrameMs;
    public int ScriptCalls;
    public int LayoutCalls;
    public int RecordCalls;
    public int RasterCalls;
    public int TilesRasterized;
    public int TilesReused;
    public int AnimatedSubtreesPainted;
    public double LayerMs;
    public int RecordMisses;
}

public sealed class PageRig
{
    public const int TileSize = 512;
    private const int TileMargin = 2;

    private readonly int _vw, _vh;
    private readonly FontCache _fontCache = new();
    private readonly ResourceLoader _loader;
    private readonly CookieStore _cookies = new();
    private readonly ImageCache _imageCache;
    private readonly Renderer _renderer;
    private readonly Renderer _animationRenderer;
    private CompositedPageCache? _compositor;
    public bool UseCompositor;   // mirrors RETRO96_COMPOSITE_LAYERS for the rig

    public CompositedPageCache? Compositor => _compositor;

    public JsScope Scope = new();
    public JsInterpreter Interpreter = null!;
    public DocumentBindingsState State = new();
    public DomDocument Document = null!;
    public LayoutBox? RootBox;
    public readonly BrowserCanvas Canvas = new();

    // Display-list caches, mirroring BrowserCanvas.
    private SKPicture? _rootDisplayList;
    private SizeF _rootDisplayListSize;
    private readonly Dictionary<(int Column, int Row), (SKBitmap Bitmap, long Stamp)> _tiles = new();
    private float _tileZoom = 1f;
    private long _tileStamp;
    private readonly List<LayoutBox> _animatedSubtrees = new();
    private readonly List<LayoutBox> _fixedBoxes = new();
    private readonly List<LayoutBox> _animatedImages = new();
    private List<LayoutBox>? _overlayBoxes;

    public PageRig(int vw, int vh)
    {
        _vw = vw; _vh = vh;
        _loader = new ResourceLoader(_cookies, new NullHttpClient());
        _imageCache = new ImageCache { CookieStore = _cookies };
        InlineLayout.SetFontCache(_fontCache);
        _renderer = new Renderer(_fontCache, _imageCache, _loader);
        _animationRenderer = new Renderer(_fontCache, _imageCache, _loader);
        UseCompositor = CompositorFlags.Enabled;
        if (UseCompositor)
            _compositor = new CompositedPageCache(_renderer);
    }

    public void Load(string html, string url = "http://perf.test/page.html")
    {
        var parsed = ParsedUrl.Parse(url);
        JsRuntime.PopulateGlobalScope(Scope);
        Interpreter = new JsInterpreter(Scope, null, _ => { }, _ => { });
        Interpreter.RegisterRuntimeBuiltins();
        State = new DocumentBindingsState { Interpreter = Interpreter, Canvas = Canvas };
        Interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, State);
        Document = HtmlParser.Parse(html, parsed, _cookies,
            (doc, src, _) => RunInlineScript(doc, src));
        State.Document = Document;
        DomBindings.RegisterAll(Scope, Document, new NavigationHistory(), Canvas, State);
        Interpreter.RegisterRuntimeBuiltins();
        var win = State.WindowObject;
        if (win != null) Interpreter.FireWindowEvent(win, "onload");
        foreach (var elem in Document.ElementDescendants()
                     .Where(e => e.EventHandlers.ContainsKey("onload")))
            Interpreter.FireEvent(elem, "onload");
    }

    private string RunInlineScript(DomDocument document, string scriptSource)
    {
        State.Document = document;
        DomBindings.RegisterAll(Interpreter.GlobalScope, document,
            new NavigationHistory(), Canvas, State);
        Interpreter.RegisterRuntimeBuiltins();
        try { Interpreter.ExecuteString(scriptSource); }
        catch { /* page scripts may throw; keep going like the shell */ }
        State.WriteBuffer.Clear();
        return "";
    }

    // ── one animation frame ─────────────────────────────────────────────

    public long FrameClock { get; private set; }

    public StageTimings RunFrame(StageTimings t)
    {
        var sw = Stopwatch.StartNew();
        // Pin the animation clock: composited and reference renders within
        // this frame must see the SAME marquee phase.
        FrameClock = Environment.TickCount64;
        Renderer.AnimationClockOverride = FrameClock;

        // script tick (what _jsTimer does at 16ms cadence)
        var stage = Stopwatch.StartNew();
        t.ScriptCalls++;
        Interpreter.TickTimers();
        t.ScriptMs += stage.Elapsed.TotalMilliseconds;

        // layout (what ReflowDocument does when scripts touched geometry)
        stage = Stopwatch.StartNew();
        bool rebuilt = false;
        if (NeedsRelayout())
        {
            t.LayoutCalls++;
            StyleResolver.Resolve(Document, _vw);
            RootBox = LayoutEngine.BuildLayoutTree(Document, _vw, _vh);
            rebuilt = true;
        }
        t.LayoutMs += stage.Elapsed.TotalMilliseconds;

        // record-page (BuildRootDisplayList / compositor RecordFrame)
        stage = Stopwatch.StartNew();
        bool chunksRecorded = false;
        if (_compositor != null && UseCompositor && RootBox != null)
        {
            t.RecordCalls++;
            if (rebuilt)
            {
                // A fresh tree: keep chunk pictures for surviving elements,
                // but force a shape rescan.
            }
            float width = Math.Max(1f, Math.Max(RootBox.Width, _vw));
            float height = Math.Max(1f, Math.Max(RootBox.Height, _vh));
            _rootDisplayListSize = new SizeF(width, height);
            _compositor.RecordFrame(RootBox, Document, _fontCache, _imageCache,
                width, height, null, true, null, zoom: 1f);
            chunksRecorded = true;

            // The merged picture of clean chunks replaces the monolithic
            // page picture; changed areas invalidate only their tiles.
            _rootDisplayList?.Dispose();
            _rootDisplayList = _compositor.BuildMergedPicture(width, height);
            if (_rootDisplayList != null) t.RecordMisses++; else t.RecordMisses++;

            // Re-collect animation caches when the tree was rebuilt.
            if (rebuilt)
            {
                _animatedSubtrees.Clear();
                _animatedImages.Clear();
                _fixedBoxes.Clear();
                _overlayBoxes = null;
                CollectAnimationCaches();
            }
        }
        else if (rebuilt || _rootDisplayList == null)
        {
            t.RecordCalls++;
            _rootDisplayList?.Dispose();
            _rootDisplayList = null;
            _animatedSubtrees.Clear();
            _animatedImages.Clear();
            _fixedBoxes.Clear();
            _overlayBoxes = null;
            if (RootBox != null)
            {
                CollectAnimationCaches();
                float width = Math.Max(1f, Math.Max(RootBox.Width, _vw));
                float height = Math.Max(1f, Math.Max(RootBox.Height, _vh));
                _rootDisplayListSize = new SizeF(width, height);
                using var recorder = new SKPictureRecorder();
                var canvas = recorder.BeginRecording(SKRect.Create(0, 0, width, height));
                _renderer.RenderToCanvas(canvas, RootBox, Document,
                    _fontCache, _imageCache, width, height, 0f, 0f,
                    null, true, showBoxOutlines: false, null,
                    renderScale: 1f, clearBackground: true, gpuContext: null,
                    skipAnimatedContent: true, skipAnimatedImages: true,
                    skipFixedPositioned: true);
                _rootDisplayList = recorder.EndRecording();
            }
        }
        t.RecordMs += stage.Elapsed.TotalMilliseconds;

        // composite: tiles + overlays + animated subtrees + fixed (CPU surface)
        stage = Stopwatch.StartNew();
        using var surface = SKSurface.Create(new SKImageInfo(_vw, _vh,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (_rootDisplayList != null)
        {
            // raster-tiles stage (DrawRasterizedDisplayList equivalent)
            var rasterStage = Stopwatch.StartNew();
            DrawTiles(cvs, t, _compositor?.ChangedAreas);
            t.RasterMs += rasterStage.Elapsed.TotalMilliseconds;
            t.RasterCalls++;

            // overlay passes
            if (_overlayBoxes == null && RootBox != null)
                _overlayBoxes = Renderer.CollectOverlayBoxes(RootBox);
            if (RootBox != null)
            {
                Renderer.PaintLegacyTableBorders(cvs, RootBox, _overlayBoxes);
                Renderer.PaintNativeControlBorders(cvs, RootBox);
            }

            // compositor: rasterize changed layers, then blit them
            if (_compositor != null && UseCompositor && RootBox != null)
            {
                var layerStage = Stopwatch.StartNew();
                _compositor.RasterizeChangedLayers(Document, _fontCache, _imageCache,
                    null, true, null);
                _compositor.PaintLayers(cvs);
                t.LayerMs += layerStage.Elapsed.TotalMilliseconds;
            }

            // animated subtrees (marquee, blink, composited layers)
            if (RootBox != null)
            {
                foreach (var box in _animatedSubtrees)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    t.AnimatedSubtreesPainted++;
                    _animationRenderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                // animated images
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _animationRenderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
            }

            // fixed boxes paint last, over the page
            if (RootBox != null)
            {
                _animationRenderer.RenderFixedToCanvas(cvs, RootBox, Document,
                    _fontCache, _imageCache, _vw, _vh, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        t.CompositeMs += stage.Elapsed.TotalMilliseconds;
        t.FrameMs += sw.Elapsed.TotalMilliseconds;
        return t;
    }

    private void CollectAnimationCaches()
    {
        if (RootBox == null) return;
        _animatedSubtrees.AddRange(CollectAnimatedSubtrees(RootBox));
        _fixedBoxes.AddRange(Renderer.CollectTopLevelFixedBoxes(RootBox));
        foreach (var box in RootBox.Descendants())
        {
            if (box.BoxType == BoxType.Replaced && box.Element?.TagName == "img" &&
                box.Element.GetAttr("src") is { } src)
            {
                try
                {
                    string abs = ImageCache.ResolveUrl(src, Document.BaseUrl?.ToAbsolute());
                    if (_imageCache.IsAnimated(abs)) _animatedImages.Add(box);
                }
                catch { }
            }
        }
    }

    private static List<LayoutBox> CollectAnimatedSubtrees(LayoutBox root)
    {
        var result = new List<LayoutBox>();
        void Walk(LayoutBox box, bool ancestorAnimated)
        {
            if (box.Element?.IsCompositedLayer == true) { result.Add(box); return; }
            bool animated = ancestorAnimated;
            if (!animated && box.Element is { } el)
            {
                for (DomNode? n = el; n != null; n = n.Parent)
                    if (n is DomElement de && de.TagName is "marquee" or "blink")
                    { animated = true; break; }
            }
            if (animated && !ancestorAnimated) result.Add(box);
            foreach (var child in box.Children)
                Walk(child, animated);
        }
        Walk(root, false);
        return result;
    }

    private bool NeedsRelayout()
    {
        // Mirrors the shell: any pending script reflow request, style dirty
        // elements, or a missing root.
        if (RootBox == null) return true;
        if (State.StyleDirtyElements.Count > 0) return true;
        return LayoutInvalidation.IsDocumentDirty(Document);
    }

    private void DrawTiles(SKCanvas cvs, StageTimings t,
                           IReadOnlyList<SKRect>? changedAreas = null)
    {
        float zoom = _tileZoom;
        if (changedAreas is { Count: > 0 })
        {
            float side = TileSize / zoom;
            foreach (var key in _tiles.Keys.ToList())
            {
                var bounds = new SKRect(key.Column * side, key.Row * side,
                    (key.Column + 1) * side, (key.Row + 1) * side);
                bool hit = false;
                foreach (var area in changedAreas)
                    if (bounds.IntersectsWith(area)) { hit = true; break; }
                if (!hit) continue;
                _tiles.Remove(key, out var stale);
                stale.Bitmap.Dispose();
            }
        }
        int pixelWidth = (int)Math.Ceiling(_rootDisplayListSize.Width * zoom);
        int pixelHeight = (int)Math.Ceiling(_rootDisplayListSize.Height * zoom);
        int cols = Math.Max(0, (Math.Min(pixelWidth, _vw) - 1) / TileSize);
        int rows = Math.Max(0, (Math.Min(pixelHeight, _vh) - 1) / TileSize);
        _tileStamp++;

        // Evict far tiles like the shell does.
        foreach (var key in _tiles.Keys.Where(k =>
                     k.Column > cols + TileMargin || k.Row > rows + TileMargin).ToList())
        {
            _tiles.Remove(key, out var stale);
            stale.Bitmap.Dispose();
        }

        for (int row = 0; row <= rows; row++)
        for (int column = 0; column <= cols; column++)
        {
            int left = column * TileSize, top = row * TileSize;
            if (!_tiles.TryGetValue((column, row), out var tile))
            {
                int tw = Math.Max(1, Math.Min(TileSize, pixelWidth - left));
                int th = Math.Max(1, Math.Min(TileSize, pixelHeight - top));
                var info = new SKImageInfo(tw, th,
                    SKColorType.Bgra8888, SKAlphaType.Premul);
                var bitmap = new SKBitmap(info);
                using (var tileSurface = SKSurface.Create(info, bitmap.GetPixels(), bitmap.RowBytes))
                {
                    var tileCanvas = tileSurface.Canvas;
                    tileCanvas.Clear(SKColors.White);
                    tileCanvas.Translate(-left, -top);
                    tileCanvas.Scale(zoom, zoom);
                    tileCanvas.DrawPicture(_rootDisplayList!);
                    tileCanvas.Flush();
                }
                tile = (bitmap, _tileStamp);
                _tiles[(column, row)] = tile;
                t.TilesRasterized++;
            }
            else
            {
                tile.Stamp = _tileStamp;
                t.TilesReused++;
            }

            cvs.DrawBitmap(tile.Bitmap, left / zoom, top / zoom);
        }
    }

    /// <summary>Renders the CURRENT root into a fresh bitmap — the reference
    /// image used by pixel-diff tests (identical to the non-layered path).</summary>
    public SKBitmap RenderReference(int width, int height)
    {
        Renderer.AnimationClockOverride = FrameClock;
        var bmp = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (RootBox != null)
            _renderer.RenderToCanvas(cvs, RootBox, Document, _fontCache, _imageCache,
                width, height, 0f, 0f, null, true);
        return bmp;
    }

    /// <summary>The composited surface produced by RunFrame — what the user sees.</summary>
    public SKBitmap RenderComposited(int width, int height)
    {
        Renderer.AnimationClockOverride = FrameClock;
        var bmp = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (_rootDisplayList != null)
        {
            cvs.DrawPicture(_rootDisplayList);
            if (_compositor != null && UseCompositor)
                _compositor.PaintLayers(cvs);
            if (_overlayBoxes == null && RootBox != null)
                _overlayBoxes = Renderer.CollectOverlayBoxes(RootBox);
            if (RootBox != null)
            {
                Renderer.PaintLegacyTableBorders(cvs, RootBox, _overlayBoxes);
                Renderer.PaintNativeControlBorders(cvs, RootBox);
                foreach (var box in _animatedSubtrees)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _animationRenderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _animationRenderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
                _animationRenderer.RenderFixedToCanvas(cvs, RootBox, Document,
                    _fontCache, _imageCache, width, height, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        return bmp;
    }

    public void InvalidateDisplayLists()
    {
        _rootDisplayList?.Dispose();
        _rootDisplayList = null;
        foreach (var tile in _tiles.Values) tile.Bitmap.Dispose();
        _tiles.Clear();
        _animatedSubtrees.Clear();
        _animatedImages.Clear();
        _fixedBoxes.Clear();
        _overlayBoxes = null;
    }

    private sealed class NullHttpClient : Retro96.Engine.Network.HttpClient
    {
        public override Task<HttpResult> GetAsync(ParsedUrl url, CookieStore cookies,
            CancellationToken ct) =>
            Task.FromResult<HttpResult>(new HttpError("offline perf harness"));
        public override Task<HttpResult> PostAsync(ParsedUrl url, string formData,
            CookieStore cookies, CancellationToken ct) =>
            Task.FromResult<HttpResult>(new HttpError("offline perf harness"));
    }
}
