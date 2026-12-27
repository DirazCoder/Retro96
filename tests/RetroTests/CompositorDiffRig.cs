// CompositorDiffRig — the pixel-diff harness for the RETRO96_COMPOSITE_LAYERS
// compositor, as an xUnit-friendly rig. Mirrors the PerfLab PageRig (which
// mirrors the BrowserCanvas shell): script tick → layout (only when
// requested) → record-page (chunks or monolithic) → tiles → overlays →
// layers → animated → fixed. Both paths render the SAME frame with the
// SAME pinned animation clock, so any pixel difference is a compositor bug.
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

namespace RetroTests;

public sealed class CompositorDiffRig
{
    public const int TileSize = 512;
    private readonly int _vw, _vh;
    private readonly FontCache _fontCache = new();
    private readonly ResourceLoader _loader;
    private readonly CookieStore _cookies = new();
    private readonly ImageCache _imageCache;
    private readonly Renderer _renderer;

    public JsScope Scope = new();
    public JsInterpreter Interpreter = null!;
    public DocumentBindingsState State = new();
    public DomDocument Document = null!;
    public LayoutBox? RootBox;
    public TestCanvas Canvas = null!;

    private SKPicture? _picture;
    private readonly Dictionary<(int, int), SKBitmap> _tiles = new();
    private readonly List<LayoutBox> _animatedSubtrees = new();
    private readonly List<LayoutBox> _fixedBoxes = new();
    private readonly List<LayoutBox> _animatedImages = new();
    private List<LayoutBox>? _overlayBoxes;
    private CompositedPageCache? _compositor;
    public bool UseCompositor;

    public long FrameClock { get; private set; }
    public CompositedPageCache? Compositor => _compositor;
    private long _virtualFrameIndex;
    // A fixed base so parallel/sequential rigs share the same marquee epoch.
    private const long VirtualClockBase = 1_000_000_000L;

    public CompositorDiffRig(int vw, int vh)
    {
        _vw = vw; _vh = vh;
        _loader = new ResourceLoader(_cookies, new NullHttpClient());
        _imageCache = new ImageCache { CookieStore = _cookies };
        InlineLayout.SetFontCache(_fontCache);
        _renderer = new Renderer(_fontCache, _imageCache, _loader);
    }

    public void Load(string html, string url = "http://diff.test/page.html")
    {
        var parsed = ParsedUrl.Parse(url);
        JsRuntime.PopulateGlobalScope(Scope);
        Interpreter = new JsInterpreter(Scope, null, _ => { }, _ => { });
        Interpreter.RegisterRuntimeBuiltins();
        Canvas = new TestCanvas(this);
        State = new DocumentBindingsState { Interpreter = Interpreter, Canvas = Canvas };
        Interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, State);
        Document = HtmlParser.Parse(html, parsed, _cookies,
            (doc, src, _) => RunInlineScript(doc, src));
        State.Document = Document;
        DomBindings.RegisterAll(Scope, Document, new NavigationHistory(), Canvas, State);
        Interpreter.RegisterRuntimeBuiltins();
        var win = State.WindowObject;
        if (win != null) Interpreter.FireWindowEvent(win, "onload");
    }

    private string RunInlineScript(DomDocument document, string scriptSource)
    {
        State.Document = document;
        DomBindings.RegisterAll(Interpreter.GlobalScope, document,
            new NavigationHistory(), Canvas, State);
        Interpreter.RegisterRuntimeBuiltins();
        try { Interpreter.ExecuteString(scriptSource); }
        catch { /* page scripts may throw; the shell keeps going */ }
        State.WriteBuffer.Clear();
        return "";
    }

    /// <summary>Runs one animation frame end-to-end with the compositor
    /// either ON or OFF, then returns the composited viewport bitmap.
    /// The animation clock is VIRTUAL (fixed base + frame index): two rigs
    /// running the same frame see the same marquee phase, so the only
    /// possible pixel differences are compositor bugs.</summary>
    public SKBitmap RunFrame(bool compositorOn)
    {
        FrameClock = VirtualClockBase + _virtualFrameIndex++ * 60;
        Renderer.AnimationClockOverride = FrameClock;
        UseCompositor = compositorOn;

        // script tick
        Interpreter.TickTimers();
        Canvas.PumpPendingMoves(compositorOn);

        // layout — only when requested (shell semantics)
        if (Canvas.ReflowRequested || RootBox == null)
        {
            StyleResolver.Resolve(Document, _vw);
            RootBox = LayoutEngine.BuildLayoutTree(Document, _vw, _vh);
            Canvas.RigRootBox = RootBox;
            Canvas.RigDocument = Document;
            Canvas.ReflowRequested = false;
            Canvas.RepaintRequested = true;
            _animatedSubtrees.Clear();
            _animatedImages.Clear();
            _fixedBoxes.Clear();
            _overlayBoxes = null;
        }

        // record-page
        if (Canvas.RepaintRequested || _picture == null)
        {
            float width = Math.Max(1f, Math.Max(RootBox!.Width, _vw));
            float height = Math.Max(1f, Math.Max(RootBox!.Height, _vh));
            if (compositorOn && _compositor == null)
                _compositor = new CompositedPageCache(_renderer);
            if (!compositorOn)
            {
                // drop the compositor state when switching OFF
                _compositor?.Dispose();
                _compositor = null;
            }
            if (_compositor != null)
            {
                _compositor.RecordFrame(RootBox, Document, _fontCache, _imageCache,
                    width, height, null, true, null, zoom: 1f);
                _picture?.Dispose();
                _picture = _compositor.BuildMergedPicture(width, height);
            }
            else
            {
                _picture?.Dispose();
                _picture = null;
                using var recorder = new SKPictureRecorder();
                var recCanvas = recorder.BeginRecording(SKRect.Create(0, 0, width, height));
                _renderer.RenderToCanvas(recCanvas, RootBox, Document,
                    _fontCache, _imageCache, width, height, 0f, 0f,
                    null, true, showBoxOutlines: false, null,
                    renderScale: 1f, clearBackground: true, gpuContext: null,
                    skipAnimatedContent: true, skipAnimatedImages: true,
                    skipFixedPositioned: true);
                _picture = recorder.EndRecording();
            }
            CollectAnimationCaches();
            Canvas.RepaintRequested = false;
        }

        // composite (tiles + overlays + layers + animated + fixed)
        var bmp = new SKBitmap(new SKImageInfo(_vw, _vh,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes))
        {
            var cvs = surface.Canvas;
            cvs.Clear(SKColors.White);
            if (_picture != null)
            {
                DrawTiles(cvs);
                if (_overlayBoxes == null)
                    _overlayBoxes = Renderer.CollectOverlayBoxes(RootBox!);
                Renderer.PaintLegacyTableBorders(cvs, RootBox!, _overlayBoxes);
                Renderer.PaintNativeControlBorders(cvs, RootBox!);
                if (_compositor != null && compositorOn)
                    _compositor.PaintLayers(cvs);
                foreach (var box in _animatedSubtrees)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                        _fontCache, _imageCache, null, true, null);
                }
                if (_compositor != null && compositorOn)
                    _compositor.RepaintLayersAboveAnimated(cvs, _animatedSubtrees,
                        box => _renderer.RenderAnimatedBoxToCanvas(cvs, box, Document,
                            _fontCache, _imageCache, null, true, null));
                foreach (var box in _animatedImages)
                {
                    if (box.Width <= 0f || box.Height <= 0f) continue;
                    _renderer.RenderAnimatedImageToCanvas(cvs, box, Document,
                        _imageCache, _fontCache);
                }
                _renderer.RenderFixedToCanvas(cvs, RootBox!, Document,
                    _fontCache, _imageCache, _vw, _vh, 0f, 0f, null, true, null,
                    gpuContext: null, fixedBoxes: _fixedBoxes);
            }
        }
        return bmp;
    }

    /// <summary>Reference render of the CURRENT tree: monolithic render +
    /// the shell's overlay passes (what the user sees on screen).</summary>
    public SKBitmap RenderReference()
    {
        Renderer.AnimationClockOverride = FrameClock;
        var bmp = new SKBitmap(new SKImageInfo(_vw, _vh,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surface = SKSurface.Create(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        var cvs = surface.Canvas;
        cvs.Clear(SKColors.White);
        if (RootBox != null)
        {
            _renderer.RenderToCanvas(cvs, RootBox, Document, _fontCache, _imageCache,
                _vw, _vh, 0f, 0f, null, true);
            var overlays = Renderer.CollectOverlayBoxes(RootBox);
            Renderer.PaintLegacyTableBorders(cvs, RootBox, overlays);
            Renderer.PaintNativeControlBorders(cvs, RootBox);
        }
        return bmp;
    }

    private void CollectAnimationCaches()
    {
        if (RootBox == null) return;
        _animatedSubtrees.AddRange(CollectAnimatedSubtrees(RootBox));
        _fixedBoxes.AddRange(Renderer.CollectTopLevelFixedBoxes(RootBox));
        foreach (var box in RootBox.Descendants())
        {
            if (box.BoxType != BoxType.Replaced || box.Element?.TagName != "img" ||
                box.Element.GetAttr("src") is not { } src)
                continue;
            try
            {
                string abs = ImageCache.ResolveUrl(src, Document.BaseUrl?.ToAbsolute());
                if (_imageCache.IsAnimated(abs)) _animatedImages.Add(box);
            }
            catch { }
        }
    }

    private static List<LayoutBox> CollectAnimatedSubtrees(LayoutBox root)
    {
        var result = new List<LayoutBox>();
        void Walk(LayoutBox box, bool ancestorAnimated)
        {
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

    private void DrawTiles(SKCanvas cvs)
    {
        float zoom = 1f;
        int pixelWidth = (int)Math.Ceiling(Math.Max(_picture!.CullRect.Width, _vw));
        int pixelHeight = (int)Math.Ceiling(Math.Max(_picture.CullRect.Height, _vh));
        int cols = Math.Max(0, (Math.Min(pixelWidth, _vw) - 1) / TileSize);
        int rows = Math.Max(0, (Math.Min(pixelHeight, _vh) - 1) / TileSize);

        // discard changed tiles only (compositor reports changed areas)
        if (_compositor != null && UseCompositor)
        {
            foreach (var area in _compositor.ChangedAreas)
                DiscardTilesAt(area.Left, area.Top, area.Right, area.Bottom);
        }
        else if (Canvas.PaintedMoveAreas.Count > 0)
        {
            foreach (var area in Canvas.PaintedMoveAreas)
                DiscardTilesAt(area.Left, area.Top, area.Right, area.Bottom);
            Canvas.PaintedMoveAreas.Clear();
        }

        for (int row = 0; row <= rows; row++)
        for (int column = 0; column <= cols; column++)
        {
            int left = column * TileSize, top = row * TileSize;
            if (!_tiles.TryGetValue((column, row), out var tile))
            {
                int tw = Math.Max(1, Math.Min(TileSize, pixelWidth - left));
                int th = Math.Max(1, Math.Min(TileSize, pixelHeight - top));
                var info = new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul);
                tile = new SKBitmap(info);
                using (var tileSurface = SKSurface.Create(info, tile.GetPixels(), tile.RowBytes))
                {
                    var tc = tileSurface.Canvas;
                    tc.Clear(SKColors.White);
                    tc.Translate(-left, -top);
                    tc.Scale(zoom, zoom);
                    tc.DrawPicture(_picture);
                }
                _tiles[(column, row)] = tile;
            }
            cvs.DrawBitmap(tile, left, top);
        }
    }

    private void DiscardTilesAt(float l, float t, float r, float b)
    {
        const int margin = 1;
        int minCol = Math.Max(0, (int)Math.Floor(l / TileSize) - margin);
        int maxCol = (int)Math.Ceiling(r / TileSize) + margin;
        int minRow = Math.Max(0, (int)Math.Floor(t / TileSize) - margin);
        int maxRow = (int)Math.Ceiling(b / TileSize) + margin;
        for (int row = minRow; row <= maxRow; row++)
        for (int col = minCol; col <= maxCol; col++)
        {
            if (_tiles.Remove((col, row), out var stale))
                stale.Dispose();
        }
    }

    /// <summary>Compares two bitmaps; returns the count of differing pixels.</summary>
    public static int CountDiff(SKBitmap a, SKBitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            return Math.Max(a.Width * a.Height, b.Width * b.Height);
        Span<uint> pa = a.PeekPixels().GetPixelSpan<uint>();
        Span<uint> pb = b.PeekPixels().GetPixelSpan<uint>();
        int diff = 0;
        for (int i = 0; i < pa.Length; i++)
            if (pa[i] != pb[i]) diff++;
        return diff;
    }

    /// <summary>The headless canvas with the shell's move fast-path
    /// semantics (mirrors BrowserCanvas.TryMoveWithoutReflow).</summary>
    public sealed class TestCanvas : BrowserCanvas
    {
        private readonly CompositorDiffRig _rig;
        public bool ReflowRequested;
        public bool RepaintRequested;
        public readonly List<DomElement> PendingMoveElements = new();
        public readonly List<RectangleF> PaintedMoveAreas = new();
        public LayoutBox? RigRootBox { get; set; }
        public DomDocument? RigDocument { get; set; }

        public TestCanvas(CompositorDiffRig rig) => _rig = rig;

        public override bool TryMoveWithoutReflow(DomElement element, LayoutBox box,
            float dx, float dy)
        {
            var root = RigRootBox;
            if (root == null || RigDocument == null ||
                !ReferenceEquals(element.OwnerDocument(), RigDocument))
                return false;

            var before = box.BorderRect;
            foreach (var child in box.Descendants())
            {
                var rect = child.BorderRect;
                before = RectangleF.FromLTRB(
                    Math.Min(before.Left, rect.Left), Math.Min(before.Top, rect.Top),
                    Math.Max(before.Right, rect.Right), Math.Max(before.Bottom, rect.Bottom));
            }
            var after = before;
            after.Offset(dx, dy);

            var content = _rig.GetDocumentContentSize();
            if (Math.Max(before.Right, after.Right) >= content.Width - 1f ||
                Math.Max(before.Bottom, after.Bottom) >= content.Height - 1f)
                return false;

            LayoutEngine.OffsetBoxTree(box, dx, dy);
            before.Inflate(8f, 8f);
            after.Inflate(8f, 8f);
            PendingMoveElements.Add(element);
            PaintedMoveAreas.Add(before);
            PaintedMoveAreas.Add(after);
            RepaintRequested = true;
            return true;
        }

        public void PumpPendingMoves(bool compositorOn)
        {
            if (compositorOn && _rig._compositor != null)
                foreach (var element in PendingMoveElements)
                    _rig._compositor.NoteMove(element);
            PendingMoveElements.Clear();
        }

        public override void ReflowDocument() => ReflowRequested = true;
        public override void RequestRerender() => RepaintRequested = true;
        public override void RequestRepaint(DomDocument document, IReadOnlyList<DomElement> elements) => RequestRerender();
        public override void NotePaintOnlyStyleUpdate(DomElement element)
        {
            if (_rig._compositor != null && _rig.UseCompositor)
                _rig._compositor.NoteRestyle(element);
            RepaintRequested = true;
        }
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

    private sealed class NullHttpClient : Retro96.Engine.Network.HttpClient
    {
        public override Task<HttpResult> GetAsync(ParsedUrl url, CookieStore cookies,
            CancellationToken ct) =>
            Task.FromResult<HttpResult>(new HttpError("offline diff harness"));
        public override Task<HttpResult> PostAsync(ParsedUrl url, string formData,
            CookieStore cookies, CancellationToken ct) =>
            Task.FromResult<HttpResult>(new HttpError("offline diff harness"));
    }
}
