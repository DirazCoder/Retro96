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
    private readonly Renderer _renderer;          // ONE renderer: chunk recording,
                                                  // animated replay AND reference
                                                  // renders share marquee epoch state
    private CompositedPageCache? _compositor;
    public bool UseCompositor;   // mirrors RETRO96_COMPOSITE_LAYERS for the rig

    public CompositedPageCache? Compositor => _compositor;

    // Shell-like coalesced reflow/repaint requests (set by RigCanvas).
    internal bool ReflowRequested;
    internal bool RepaintRequested;
    internal readonly List<RectangleF> PendingMoveAreas = new();
    internal readonly List<DomElement> PendingMoveElements = new();

    public JsScope Scope = new();
    public JsInterpreter Interpreter = null!;
    public DocumentBindingsState State = new();
    public DomDocument Document = null!;
    public LayoutBox? RootBox;
    public readonly RigCanvas Canvas;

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
        Canvas = new RigCanvas(this);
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
    private int _frameIndex;

    public StageTimings RunFrame(StageTimings t)
    {
        _frameIndex++;
        var sw = Stopwatch.StartNew();
        // Pin the animation clock: composited and reference renders within
        // this frame must see the SAME marquee phase.
        FrameClock = Environment.TickCount64;
        Renderer.AnimationClockOverride = FrameClock;

        // script tick (what _jsTimer does at 16ms cadence)
        var stage = Stopwatch.StartNew();
        t.ScriptCalls++;
        Interpreter.TickTimers();
        // Moves that landed during the tick feed layer promotion accounting
        // (the shell does this inside its own move fast paths).
        if (_compositor != null && UseCompositor)
        {
            foreach (var element in PendingMoveElements)
                _compositor.NoteMove(element);
        }
        PendingMoveElements.Clear();
        t.ScriptMs += stage.Elapsed.TotalMilliseconds;

        // layout — ONLY when something actually requested a reflow (the
        // shell's RequestRerender/ReflowDocument coalescing, not per frame).
        stage = Stopwatch.StartNew();
        bool rebuilt = false;
        if (ReflowRequested || NeedsRelayout())
        {
            t.LayoutCalls++;
            StyleResolver.Resolve(Document, _vw);
            RootBox = LayoutEngine.BuildLayoutTree(Document, _vw, _vh);
            Canvas.RigRootBox = RootBox;
            Canvas.RigDocument = Document;
            rebuilt = true;
            ReflowRequested = false;
        }
        if (_frameIndex == 5 && RootBox != null)
        {
            var dirty = new List<string>();
            foreach (var el in Document.ElementDescendants())
                if (Retro96.Engine.Layout.LayoutInvalidation.IsSubtreeDirty(el))
                    dirty.Add(el.TagName + (el.GetAttr("id") is { } id ? "#" + id : ""));
            Console.WriteLine($"[diag] frame 5 dirty elements: {string.Join(", ", dirty.Take(12))}" +
                (dirty.Count > 12 ? $" ...+{dirty.Count - 12}" : ""));
        }
        t.LayoutMs += stage.Elapsed.TotalMilliseconds;

        // record-page (BuildRootDisplayList / compositor RecordFrame) —
        // only when the page actually changed (repaint requested / rebuilt).
        stage = Stopwatch.StartNew();
        bool needsRecord = RepaintRequested || rebuilt || _rootDisplayList == null;
        if (needsRecord && _compositor != null && UseCompositor && RootBox != null)
        {
            t.RecordCalls++;
            float width = Math.Max(1f, Math.Max(RootBox.Width, _vw));
            float height = Math.Max(1f, Math.Max(RootBox.Height, _vh));
            _rootDisplayListSize = new SizeF(width, height);
            int recordedBefore = (int)_compositor.ChunksRecorded;
            _compositor.RecordFrame(RootBox, Document, _fontCache, _imageCache,
                width, height, null, true, null, zoom: _tileZoom);

            // The merged picture is only rebuilt when chunks actually
            // changed; an all-clean frame keeps the previous one.
            if (_compositor.ChunksRecorded != recordedBefore || _rootDisplayList == null)
            {
                _rootDisplayList?.Dispose();
                _rootDisplayList = _compositor.BuildMergedPicture(width, height);
            }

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
        else if (needsRecord)
        {
            t.RecordCalls++;
            // The shell's TryMoveWithoutReflow keeps tiles outside the two
            // moved bounds; every other repaint rebuilds the whole list.
            if (PendingMoveAreas.Count > 0 && _rootDisplayList != null)
            {
                foreach (var area in PendingMoveAreas)
                    DiscardTilesAt(area);
            }
            else
            {
                foreach (var tile in _tiles.Values) tile.Bitmap.Dispose();
                _tiles.Clear();
            }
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
        PendingMoveAreas.Clear();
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

            // compositor: blit promoted layers (rasterization already ran
            // in the record stage — RecordFrame rasterizes changed layers).
            if (_compositor != null && UseCompositor && RootBox != null)
            {
                var layerStage = Stopwatch.StartNew();
                _compositor.PaintLayers(cvs);
                t.LayerMs += stage.Elapsed.TotalMilliseconds - rasterStage.Elapsed.TotalMilliseconds;
            }

            // animated subtrees (marquee, blink, composited layers)
            if (RootBox != null)
            {
                foreach (var box in _animatedSubtrees)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    t.AnimatedSubtreesPainted++;
                    _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                // animated images
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _renderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
            }

            // fixed boxes paint last, over the page
            if (RootBox != null)
            {
                _renderer.RenderFixedToCanvas(cvs, RootBox, Document,
                    _fontCache, _imageCache, _vw, _vh, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        t.CompositeMs += stage.Elapsed.TotalMilliseconds;
        t.FrameMs += sw.Elapsed.TotalMilliseconds;
        RepaintRequested = false;
        return t;
    }

    internal void RequestReflow() => ReflowRequested = true;

    internal void NoteRestyled(DomElement element)
    {
        _compositor?.NoteRestyle(element);
        RepaintRequested = true;
    }
    internal void RequestRepaint() => RepaintRequested = true;

    /// <summary>RigCanvas move hook: record the element for promotion
    /// accounting and (flag OFF) collect the two invalidated areas.</summary>
    internal void NoteMoved(DomElement element, RectangleF[]? areas)
    {
        PendingMoveElements.Add(element);
        if (areas != null)
            PendingMoveAreas.AddRange(areas);
        RepaintRequested = true;
    }

    internal SizeF GetDocumentContentSize()
    {
        if (RootBox == null) return new SizeF(_vw, _vh);
        float w = Math.Max(RootBox.ScrollableRight, _vw);
        float h = 0f;
        foreach (var box in RootBox.Descendants())
        {
            var r = box.BorderRect;
            if (r.Bottom > h) h = r.Bottom;
        }
        return new SizeF(Math.Max(w, _vw), Math.Max(h, _vh));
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
        // Mirrors the shell exactly: a reflow runs only when script
        // requested one (RequestReflow → ReflowDocument) or there is no
        // tree yet. Style-dirty flags from paint-only fast-path writes are
        // deliberately LEFT dirty — the shell does the same (they resolve
        // lazily at the next layout-metric read).
        if (RootBox == null) return true;
        return false;
    }

    private void DiscardTilesAt(RectangleF area)
    {
        float side = TileSize / _tileZoom;
        int minCol = Math.Max(0, (int)Math.Floor(area.Left / side) - 1);
        int maxCol = (int)Math.Ceiling(area.Right / side) + 1;
        int minRow = Math.Max(0, (int)Math.Floor(area.Top / side) - 1);
        int maxRow = (int)Math.Ceiling(area.Bottom / side) + 1;
        for (int row = minRow; row <= maxRow; row++)
        for (int col = minCol; col <= maxCol; col++)
        {
            if (_tiles.Remove((col, row), out var stale))
                stale.Bitmap.Dispose();
        }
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
        if (System.Diagnostics.Debugger.IsAttached) { }
        // trace: where is the table now?
        if (RootBox != null)
        {
            var tbl = RootBox.Descendants().FirstOrDefault(b => b.Element?.TagName == "table");
            if (tbl != null)
            {
                var cell = tbl.Descendants().FirstOrDefault(b => b.Element?.TagName == "th");
                var row = tbl.Descendants().FirstOrDefault(b => b.Element?.TagName == "tr");
                var grid = tbl.Children.FirstOrDefault();
                Console.WriteLine($"[trace] f={_frameIndex} table X={tbl.X:F1} W={tbl.Width:F1} " +
                    $"grid X={grid?.X ?? -1:F1} W={grid?.Width ?? -1:F1} " +
                    $"row X={row?.X ?? -1:F1} th X={cell?.X ?? -1:F1} thW={cell?.Width ?? -1:F1}");
            }
        }
        var bmp = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (RootBox != null)
        {
            _renderer.RenderToCanvas(cvs, RootBox, Document, _fontCache, _imageCache,
                width, height, 0f, 0f, null, true);
            // The shell's on-screen composition includes the two overlay
            // passes over the page; the reference must match what the user
            // sees, not the bare document render.
            var overlays = Renderer.CollectOverlayBoxes(RootBox);
            Renderer.PaintLegacyTableBorders(cvs, RootBox, overlays);
            Renderer.PaintNativeControlBorders(cvs, RootBox);
        }
        return bmp;
    }

    /// <summary>The composited surface produced by RunFrame — what the user sees.</summary>
    /// <summary>Merged chunks picture alone (compositor ON) vs the shell's
    /// monolithic page picture with the same skip flags (compositor OFF).
    /// Isolates chunk-decomposition errors from layer/tile artifacts.</summary>
    public bool SuppressLayersInChunksOnly;

    public SKBitmap RenderChunksOnly(int width, int height)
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
            // Promoted layers replace their participant chunks in the page
            // representation — include their blits (unless suppressed to
            // isolate base-chunk bugs).
            if (!SuppressLayersInChunksOnly && UseCompositor && _compositor != null)
                _compositor.PaintLayers(cvs);
        }
        return bmp;
    }

    /// <summary>The shell's monolithic page picture (skip animated/images/
    /// fixed), rendered fresh — the pixel-exact target of the chunks.</summary>
    public SKBitmap RenderPagePictureReference(int width, int height)
    {
        Renderer.AnimationClockOverride = FrameClock;
        var bmp = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (RootBox != null)
        {
            float w = Math.Max(1f, Math.Max(RootBox.Width, width));
            float h = Math.Max(1f, Math.Max(RootBox.Height, height));
            _renderer.RenderToCanvas(cvs, RootBox, Document, _fontCache, _imageCache,
                w, h, 0f, 0f, null, true, showBoxOutlines: false, null,
                renderScale: 1f, clearBackground: true, gpuContext: null,
                skipAnimatedContent: true, skipAnimatedImages: true,
                skipFixedPositioned: true);
        }
        return bmp;
    }

    /// <summary>Same as RenderComposited but draws the merged picture
    /// directly (no tiles) — isolates tile-seam artifacts.</summary>
    public SKBitmap RenderCompositedDirect(int width, int height)
    {
        Renderer.AnimationClockOverride = FrameClock;
        var bmp = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (_rootDisplayList != null)
        {
            if (UseCompositor && _compositor != null)
            {
                // tiles + overlays + layers + animated + fixed, no tiling
                _compositor.PaintLayers(cvs);
            }
            cvs.DrawPicture(_rootDisplayList);
            if (UseCompositor && _compositor != null)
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
                    _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                // RepaintLayersAbove: animated content painted over the page
                // must not cover participants stacked above it (the shell
                // does exactly this after its animated pass).
                if (UseCompositor && _compositor != null)
                    _compositor.RepaintLayersAboveAnimated(cvs, _animatedSubtrees,
                        box => _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                            _fontCache, _imageCache, null, true, null));
                else
                    RepaintLayersAboveStatic(cvs, _animatedSubtrees);
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _renderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
                _renderer.RenderFixedToCanvas(cvs, RootBox, Document,
                    _fontCache, _imageCache, width, height, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        return bmp;
    }

    /// <summary>The shell's RepaintLayersAbove (BrowserCanvas), for the
    /// flag-OFF rig path: re-paint positioned participants above each
    /// animated box, clipped to the animated area.</summary>
    private void RepaintLayersAboveStatic(SKCanvas cvs, List<LayoutBox> animated)
    {
        if (animated.Count == 0 || RootBox == null) return;
        var layers = Renderer.OverlayLayers(RootBox)
            .Where(l => l.Element?.Style?.Position != PositionValue.Fixed)
            .OrderBy(StackLevelOf)
            .ToList();
        if (layers.Count == 0) return;

        foreach (var box in animated)
        {
            if (box.Width <= 0f || box.Height <= 0f) continue;
            int level = StackLevelOf(box);
            bool boxInLayer = layers.Any(l => BoxContains(l, box));
            var area = box.BorderRect;
            foreach (var layer in layers)
            {
                if (BoxContains(layer, box) || BoxContains(box, layer)) continue;
                if (layers.Any(outer => outer != layer && BoxContains(outer, layer))) continue;
                int layerLevel = StackLevelOf(layer);
                if (layerLevel < level || (layerLevel == level && boxInLayer)) continue;
                var rect = layer.BorderRect;
                if (rect.Right <= area.Left || rect.Left >= area.Right ||
                    rect.Bottom <= area.Top || rect.Top >= area.Bottom)
                    continue;
                int state = cvs.Save();
                try
                {
                    cvs.ClipRect(SKRect.Create(area.Left, area.Top,
                        area.Right - area.Left, area.Bottom - area.Top));
                    _renderer.RenderAnimatedBoxToCanvas(cvs, layer, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                finally { cvs.RestoreToCount(state); }
            }
        }
    }

    private static bool BoxContains(LayoutBox outer, LayoutBox inner)
    {
        for (var node = inner; node != null; node = node.Parent)
            if (ReferenceEquals(node, outer)) return true;
        return false;
    }

    private static int StackLevelOf(LayoutBox box)
    {
        int level = 0;
        for (var node = box; node != null; node = node.Parent)
            if (node.Element?.Style is { } style && style.Position != PositionValue.Static &&
                style.ZIndex != 0 && ReferenceEquals(node.Element.LayoutBox, node))
                level = style.ZIndex;
        return level;
    }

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
                    _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                // RepaintLayersAbove: animated content painted over the page
                // must not cover participants stacked above it (the shell
                // does exactly this after its animated pass).
                if (UseCompositor && _compositor != null)
                    _compositor.RepaintLayersAboveAnimated(cvs, _animatedSubtrees,
                        box => _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                            _fontCache, _imageCache, null, true, null));
                else
                    RepaintLayersAboveStatic(cvs, _animatedSubtrees);
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _renderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
                _renderer.RenderFixedToCanvas(cvs, RootBox, Document,
                    _fontCache, _imageCache, width, height, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        return bmp;
    }

    /// <summary>The shell's RepaintLayersAbove (BrowserCanvas), for the
    /// flag-OFF rig path: re-paint positioned participants above each
    /// animated box, clipped to the animated area.</summary>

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
