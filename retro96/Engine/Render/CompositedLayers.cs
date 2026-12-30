using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;
using SkiaSharp;

namespace Retro96.Engine.Render;

/// <summary>
/// Opt-in RenderingNG-style compositor for the Retro96 renderer
/// (on by default; RETRO96_COMPOSITE_LAYERS=0 turns it off).
///
/// Paint chunks — the root stacking context's paint output is split into a
/// base chunk (canvas + body background, the root context's own paint,
/// negative-z participants and held-back overflow text) plus one chunk per
/// zero/positive positioned participant. Clean chunks replay their cached
/// SKPicture; only dirty chunks re-record. Paint order is exactly the
/// monolithic renderer's order, so flag ON and OFF are pixel-identical.
///
/// Composited layers — an element that script moves repeatedly is promoted:
/// its paint is rasterized once into a bitmap in LOCAL coordinates (relative
/// to the element's own origin), and every later frame just blits that
/// bitmap at the element's current position. A pure move neither re-records
/// the page nor re-rasters anything; only a content/style change re-rasters
/// that one layer. Promotion is deliberately conservative (see CanPromote):
/// anything that could paint above or after the element blocks promotion,
/// and the element keeps chunk semantics instead.
///
/// Merge-by-default / caps — layers exist only while their element keeps
/// moving (idle ones are demoted back into their chunk), the count is capped
/// (MaxLayers), the memory is capped (MaxLayerBytes, LRU eviction), and any
/// rasterization failure demotes rather than drawing something wrong.
/// </summary>
public static class CompositorFlags
{
    /// <summary>Test/shell override hook. When null, the environment
    /// variable decides (on unless RETRO96_COMPOSITE_LAYERS=0).</summary>
    public static Func<bool>? Override;

    public static bool Enabled =>
        Override?.Invoke() ?? Environment.GetEnvironmentVariable("RETRO96_COMPOSITE_LAYERS") != "0";

    /// <summary>RETRO96_LAYER_DEBUG=1 (implies Enabled): outline every
    /// chunk/layer and log why each layer was created.</summary>
    public static bool DebugLayers =>
        Enabled && Environment.GetEnvironmentVariable("RETRO96_LAYER_DEBUG") == "1";

    /// <summary>RETRO96_LAYER_VERIFY=1 (implies Enabled): render both the
    /// chunked and the monolithic way, compare, save a diff image on
    /// mismatch (path from RETRO96_LAYER_VERIFY_DIR or the temp dir).</summary>
    public static bool Verify =>
        Enabled && Environment.GetEnvironmentVariable("RETRO96_LAYER_VERIFY") == "1";

    public static string VerifyDir =>
        Environment.GetEnvironmentVariable("RETRO96_LAYER_VERIFY_DIR") ??
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "retro96-layer-verify");
}

public sealed class CompositedPageCache : IDisposable
{
    // ── caps (layer explosion) ────────────────────────────────────────
    public const int MaxLayers = 48;
    public const long MaxLayerBytes = 192L * 1024 * 1024;
    public const int MaxLayerEdge = 4096;
    /// <summary>Moves observed before an element is promotable.</summary>
    public const int PromotionMoveThreshold = 3;
    /// <summary>Boxes smaller than this both ways are cheaper to re-record
    /// than to layer, and chunks keep their stacking order exact.</summary>
    public const float MinLayerEdge = 24f;
    /// <summary>A layer that stops moving for this long is merged back
    /// into its chunk (merged by default, promoted only while moving).</summary>
    public const long DemoteAfterIdleMs = 4000;
    /// <summary>Extra slack around subtree bounds for glyph overhang,
    /// list markers and outlines (ghosting protection).</summary>
    private const float GhostSlack = 8f;

    public enum LayerReason
    {
        None,
        FrequentMove,
        HostComposited,
    }

    public sealed class PaintChunk : IDisposable
    {
        public DomElement? Element;            // participant element (null = base)
        public LayoutBox? Owner;
        public SKPicture? Picture;
        public SKRect Bounds;                  // logical bounds at record time
        public long StyleKey;
        public bool Dirty = true;
        public string DebugName = "";

        public void Dispose()
        {
            Picture?.Dispose();
            Picture = null;
        }
    }

    public sealed class RasterLayer : IDisposable
    {
        public DomElement Element = null!;
        public LayoutBox Box = null!;
        public SKBitmap? Raster;               // content in LOCAL coordinates
        public SKRect LocalBounds;             // local rect the raster covers
        public SKRect LastBlitBounds = SKRect.Empty;
        public LayerReason Reason;
        public int MoveCount;
        public long LastMoveTick;
        public long Bytes;
        public float Zoom = 1f;                // device pixels per page unit in Raster
        public long ContentKey;                // content/style fingerprint
        public float LocalWidth, LocalHeight;  // local content extent

        public void Dispose()
        {
            Raster?.Dispose();
            Raster = null;
        }
    }

    private readonly Renderer _renderer;
    private readonly List<PaintChunk> _chunks = new();
    private readonly Dictionary<DomElement, RasterLayer> _layers = new();
    private readonly Dictionary<DomElement, (SKPoint Origin, int Moves)> _moveHistory = new();
    private readonly Dictionary<DomElement, long> _lastActivity = new();
    private readonly Dictionary<DomElement, int> _restyleCounts = new();
    private readonly List<(string Name, LayerReason Reason, string Detail)> _layerLog = new();
    private DomDocument? _document;
    private LayoutBox? _rootBox;
    private long _styleRulesRevision = -1;
    private SKRect _lastBaseExtent = SKRect.Empty;
    private long _frameCount;
    private long _chunksReused, _chunksRecorded, _layerBlits, _layerRasters, _demotions;

    // Per-frame outputs the caller consumes.
    private readonly List<SKRect> _changedAreas = new();
    public IReadOnlyList<SKRect> ChangedAreas => _changedAreas;
    private readonly List<SKRect> _lastFrameLayerAreas = new();
    public IReadOnlyList<SKRect> LayerAreas => _lastFrameLayerAreas;

    /// <summary>Blits a promoted layer's raster (used by the shell's
    /// repaint-layers-above pass). True when the layer was promoted and
    /// blitted; false when the caller should re-render normally.</summary>
    public bool TryBlitLayer(SKCanvas canvas, LayoutBox box)
    {
        var element = box.Element;
        if (element == null) return false;
        if (!_layers.TryGetValue(element, out var layer)) return false;
        if (layer.Raster == null || !ReferenceEquals(layer.Box, box)) return false;
        var br = box.BorderRect;
        var local = layer.LocalBounds;
        DrawLayer(canvas, layer, br.X + local.Left, br.Y + local.Top);
        return true;
    }

    // The raster is already in device pixels and the canvas is already zoomed,
    // so the destination has to be given in page units or zoom applies twice.
    private static void DrawLayer(SKCanvas canvas, RasterLayer layer, float x, float y)
    {
        var raster = layer.Raster!;
        // Land on whole device pixels. At fractional zoom a moving box otherwise
        // falls between them and nearest sampling makes its edges and text wobble.
        var matrix = canvas.TotalMatrix;
        x = (MathF.Round(x * matrix.ScaleX + matrix.TransX) - matrix.TransX) / matrix.ScaleX;
        y = (MathF.Round(y * matrix.ScaleY + matrix.TransY) - matrix.TransY) / matrix.ScaleY;
        canvas.DrawBitmap(raster,
            SKRect.Create(x, y, raster.Width / layer.Zoom, raster.Height / layer.Zoom),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
    }

    public int ChunkCount => _chunks.Count;
    public int LayerCount => _layers.Count;
    public long Frames => _frameCount;
    public long ChunksReused => _chunksReused;
    public long ChunksRecorded => _chunksRecorded;
    public long LayerBlits => _layerBlits;
    public long LayerRasters => _layerRasters;
    public long Demotions => _demotions;
    public IReadOnlyList<(string Name, LayerReason Reason, string Detail)> LayerLog => _layerLog;

    public CompositedPageCache(Renderer renderer)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    }

    public void Dispose()
    {
        foreach (var chunk in _chunks) chunk.Dispose();
        _chunks.Clear();
        foreach (var layer in _layers.Values) layer.Dispose();
        _layers.Clear();
    }

    // ── verify mode (RETRO96_LAYER_VERIFY=1) ──────────────────────────

    private int _verifyFrame;
    private int _verifyMismatches;

    /// <summary>Verify-mode frames that mismatched (0 = all identical).</summary>
    public int VerifyMismatches => _verifyMismatches;

    /// <summary>Renders the CURRENT page both ways — chunked (chunks +
    /// layer blits) and monolithic — compares them, and on mismatch saves
    /// composited/reference/diff PNGs into CompositorFlags.VerifyDir.
    /// Returns true when identical.</summary>
    public bool VerifyFrame(
        SKCanvas unusedCanvas,
        LayoutBox rootBox, DomDocument document,
        FontCache fonts, ImageCache images,
        float viewportWidth, float viewportHeight,
        DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement)
    {
        ArgumentNullException.ThrowIfNull(rootBox);
        int w = Math.Max(1, (int)MathF.Min(viewportWidth, 2048));
        int h = Math.Max(1, (int)MathF.Min(viewportHeight, 2048));

        // 1) composited: merged chunks + layer blits
        var composited = new SKBitmap(new SKImageInfo(w, h,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var surface = SKSurface.Create(composited.Info, composited.GetPixels(), composited.RowBytes))
        {
            var cvs = surface.Canvas;
            cvs.Clear(SKColors.White);
            float width = Math.Max(1f, Math.Max(rootBox.Width, viewportWidth));
            float height = Math.Max(1f, Math.Max(rootBox.Height, viewportHeight));
            RecordFrame(rootBox, document, fonts, images, width, height,
                hoveredElement, blinkVisible, focusedElement, zoom: _rasterZoom);
            using var merged = BuildMergedPicture(width, height);
            cvs.DrawPicture(merged);
            PaintLayers(cvs);
        }

        // 2) monolithic reference
        var reference = new SKBitmap(new SKImageInfo(w, h,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var surface = SKSurface.Create(reference.Info, reference.GetPixels(), reference.RowBytes))
        {
            var cvs = surface.Canvas;
            cvs.Clear(SKColors.White);
            // The composited side has no fixed pass, so neither may the reference.
            _renderer.RenderToCanvas(cvs, rootBox, document, fonts, images,
                w, h, 0f, 0f, hoveredElement, blinkVisible, skipFixedPositioned: true);
        }

        // 3) compare + save on mismatch
        bool identical = true;
        Span<uint> pc = composited.PeekPixels().GetPixelSpan<uint>();
        Span<uint> pr = reference.PeekPixels().GetPixelSpan<uint>();
        for (int i = 0; i < pc.Length; i++)
            if (pc[i] != pr[i]) { identical = false; break; }

        if (!identical)
        {
            _verifyMismatches++;
            try
            {
                System.IO.Directory.CreateDirectory(CompositorFlags.VerifyDir);
                string prefix = System.IO.Path.Combine(CompositorFlags.VerifyDir,
                    $"verify-{_verifyFrame}");
                SavePng(composited, prefix + "-composited.png");
                SavePng(reference, prefix + "-reference.png");
                using var diff = new SKBitmap(new SKImageInfo(w, h,
                    SKColorType.Bgra8888, SKAlphaType.Premul));
                Span<uint> pd = diff.PeekPixels().GetPixelSpan<uint>();
                for (int i = 0; i < pd.Length; i++)
                    pd[i] = pc[i] == pr[i] ? 0xFF000000u : 0xFFFFFF00u;
                SavePng(diff, prefix + "-diff.png");
            }
            catch { /* verification IO must never crash rendering */ }
        }
        _verifyFrame++;
        return identical;
    }

    private static void SavePng(SKBitmap bmp, string path)
    {
        using var image = SKImage.FromPixels(bmp.Info, bmp.GetPixels(), bmp.RowBytes);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = System.IO.File.OpenWrite(path);
        data.SaveTo(fs);
    }

    /// <summary>Drops every cache. Call on navigation, wholesale relayouts
    /// and anything that replaces the layout tree.</summary>
    public void Reset()
    {
        foreach (var chunk in _chunks) chunk.Dispose();
        _chunks.Clear();
        foreach (var layer in _layers.Values) layer.Dispose();
        _layers.Clear();
        _moveHistory.Clear();
        _document = null;
        _rootBox = null;
        _styleRulesRevision = -1;
        _lastBaseExtent = SKRect.Empty;
        _changedAreas.Clear();
        _lastFrameLayerAreas.Clear();
        _renderer.DropBlockPictures();
    }

    // ── move accounting ───────────────────────────────────────────────

    /// <summary>Records a successful offset-only move of an element (the
    /// style.left/top fast paths). Drives promotion.</summary>
    public void NoteMove(DomElement element)
    {
        if (!CompositorFlags.Enabled) return;
        var box = element.LayoutBox ?? element.Box;
        if (box == null) return;
        _lastActivity[element] = Environment.TickCount64;

        var origin = new SKPoint(box.BorderRect.Left, box.BorderRect.Top);
        if (_moveHistory.TryGetValue(element, out var prev))
        {
            bool moved = MathF.Abs(prev.Origin.X - origin.X) > 0.25f ||
                         MathF.Abs(prev.Origin.Y - origin.Y) > 0.25f;
            int moves = prev.Moves + (moved ? 1 : 0);
            _moveHistory[element] = (origin, moves);
            if (_layers.TryGetValue(element, out var layer))
            {
                layer.MoveCount = moves;
                layer.LastMoveTick = Environment.TickCount64;
            }
            else if (moved && moves >= PromotionMoveThreshold)
            {
                TryPromote(element, box, LayerReason.FrequentMove);
            }
        }
        else
        {
            _moveHistory[element] = (origin, 1);
        }
    }

    private void TryPromote(DomElement element, LayoutBox box, LayerReason reason)
    {
        if (_layers.Count >= MaxLayers) return;
        if (!CanPromote(box, out string whyNot)) return;

        var local = LocalSubtreeBounds(box);
        var layer = new RasterLayer
        {
            Element = element,
            Box = box,
            Reason = reason,
            MoveCount = _moveHistory.TryGetValue(element, out var h) ? h.Moves : 0,
            LastMoveTick = Environment.TickCount64,
            LocalBounds = local,
            LocalWidth = local.Width,
            LocalHeight = local.Height,
        };
        _layers[element] = layer;
        _layerLog.Add((Describe(element), reason, whyNot));
        if (_layerLog.Count > 256) _layerLog.RemoveAt(0);
    }

    private static string Describe(DomElement element) =>
        (element.GetAttr("id") is { } id ? "#" + id :
         element.GetAttr("class") is { } cls ? "." + cls : "") + element.TagName;

    // ── promotion gate ────────────────────────────────────────────────

    /// <summary>A participant may be promoted only when nothing else would
    /// have to paint above or after it: no overflow-clip ancestor (a blit
    /// would escape the clip), no filters/transitions on the element, no
    /// later-pass content inside the subtree or intersecting it (fixed
    /// boxes, marquee/blink, frames, embeds, animated images), and no
    /// higher non-promoted participant over it. Otherwise the element
    /// keeps chunk semantics — the monolithic paint order stays exact.</summary>
    private bool CanPromote(LayoutBox box, out string reasonDetail)
    {
        reasonDetail = "ok";

        // Cursor trails and the like: layering them buys nothing, and they soon
        // wander under content that the promotion-time overlap check never saw.
        if (box.BorderRect.Width < MinLayerEdge && box.BorderRect.Height < MinLayerEdge)
        {
            reasonDetail = "too small to be worth a layer";
            return false;
        }

        // A layer blits in document space; fixed content lives in viewport space.
        if (box.IsInFixedSubtree)
        {
            reasonDetail = "fixed to the viewport";
            return false;
        }

        // An overflow-clip ancestor clips at paint time; a moving blit
        // would escape it. (The shell's own animated-subtree path re-clips
        // per frame — we simply do not promote inside clips.)
        for (var p = box.Parent; p != null; p = p.Parent)
        {
            var overflow = p.Element?.Style?.Overflow;
            if (overflow is OverflowValue.Hidden or OverflowValue.Scroll or OverflowValue.Auto)
            {
                reasonDetail = "clipped by ancestor overflow";
                return false;
            }
        }

        var style = box.Element?.Style;
        if (style is { } s && (s.Filters.Count > 0 || s.TransitionDuration > 0f))
        {
            reasonDetail = "filters/transitions move with the box";
            return false;
        }

        // Nothing inside may paint in another pass.
        if (SubtreeHasLaterPassContent(box, out string tag))
        {
            reasonDetail = $"subtree contains {tag}";
            return false;
        }

        // Later-pass content elsewhere on the page that intersects us
        // (list cached per frame — see RefreshLaterPassBoxes).
        var bounds = SubtreeBounds(box);
        foreach (var (other, rect) in _laterPassBoxes)
        {
            if (other.Element == null || ReferenceEquals(other.Element, box.Element)) continue;
            if (Intersects(bounds, rect))
            {
                reasonDetail = $"intersects later-pass {other.Element.TagName}";
                return false;
            }
        }

        // Static participants stacked above this one.
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null || chunk.Owner == null ||
                ReferenceEquals(chunk.Element, box.Element)) continue;
            if (_layers.ContainsKey(chunk.Element)) continue;   // both promoted: order kept
            if (!IsStackedAbove(chunk.Owner, box)) continue;
            if (Intersects(bounds, SubtreeBounds(chunk.Owner)))
            {
                reasonDetail = $"below static {Describe(chunk.Element)}";
                return false;
            }
        }

        return true;
    }

    /// <summary>Boxes whose paint happens in passes after the page tiles:
    /// fixed-positioned, marquee/blink, frames, embedded objects and
    /// animated images.</summary>
    private static bool IsLaterPassBox(LayoutBox box, HashSet<LayoutBox> animatedImages)
    {
        if (box.IsFixedPositioned) return true;
        if (box.BoxType == BoxType.Frame) return true;
        if (box.Element?.TagName is "embed" or "object") return true;
        if (animatedImages.Contains(box)) return true;
        return Renderer.BoxIsAnimatedSubtree(box);
    }

    private static bool SubtreeHasLaterPassContent(LayoutBox box, out string tag)
    {
        tag = "";
        if (box.Element?.TagName is "marquee" or "blink")
        { tag = box.Element.TagName; return true; }
        foreach (var descendant in box.Descendants())
        {
            if (descendant.IsFixedPositioned) { tag = "fixed descendant"; return true; }
            if (descendant.BoxType == BoxType.Frame) { tag = "frame"; return true; }
            if (descendant.Element?.TagName is "embed" or "object")
            { tag = "embed/object"; return true; }
            if (descendant.Element?.TagName is "marquee" or "blink")
            { tag = descendant.Element.TagName; return true; }
        }
        return false;
    }

    private static bool Intersects(SKRect a, RectangleF b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private static bool Intersects(SKRect a, SKRect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    /// <summary>True when <paramref name="a"/> paints at or after
    /// <paramref name="b"/> in the root context's participant order
    /// (z-index, then tree order).</summary>
    private static bool IsStackedAbove(LayoutBox a, LayoutBox b)
    {
        int za = a.Element?.Style?.ZIndex ?? 0, zb = b.Element?.Style?.ZIndex ?? 0;
        if (za != zb) return za > zb;
        return TreeOrderIndex(a) > TreeOrderIndex(b);
    }

    private static int TreeOrderIndex(LayoutBox box)
    {
        int order = 0;
        for (var node = box; node.Parent != null; node = node.Parent)
            order = order * 97 + node.Parent.Children.IndexOf(node) + 1;
        return order;
    }

    // ── content fingerprints ──────────────────────────────────────────

    /// <summary>Geometry+style fingerprint of the base flow: the root tree
    /// with participant subtrees (and fixed/marquee boxes, which paint in
    /// their own passes) excluded. Detects paint-time geometry changes the
    /// dirty flags never see (TableLayout grid adjustments).</summary>
    private static long BaseFlowKey(LayoutBox root, HashSet<LayoutBox> participants)
    {
        long key = 17;
        int visited = 0;
        AccumulateBase(root, ref key, ref visited);
        return key;

        void AccumulateBase(LayoutBox current, ref long key, ref int visited)
        {
            if (visited++ > 8192) return;
            if (participants.Contains(current)) return;               // own chunk
            if (current.EffectiveStyle?.Position == PositionValue.Fixed ||
                current.Element?.TagName is "marquee" or "blink")
                return;                                               // own pass
            var rect = current.BorderRect;
            key = key * 31 + rect.Left.GetHashCode();
            key = key * 31 + rect.Top.GetHashCode();
            key = key * 31 + rect.Width.GetHashCode();
            key = key * 31 + rect.Height.GetHashCode();
            key = key * 31 + (current.TextRun?.GetHashCode(StringComparison.Ordinal) ?? 0);
            var style = current.StyleOverride ?? current.Element?.Style;
            if (style != null)
            {
                key = key * 31 + style.BackgroundColor.GetHashCode();
                key = key * 31 + (style.BackgroundGradient?.GetHashCode(StringComparison.Ordinal) ?? 0);
                key = key * 31 + (int)style.Visibility;
                key = key * 31 + style.Color.GetHashCode();
            }
            foreach (var child in current.Children)
                AccumulateBase(child, ref key, ref visited);
        }
    }

    /// <summary>Paint-relevant fingerprint of a subtree: geometry RELATIVE
    /// to the subtree's own origin (a pure move keeps the key stable — that
    /// is what makes layer content reusable across moves), plus style bits,
    /// text content and hover/focus identity.</summary>
    private static long SubtreeKey(LayoutBox box, SKPoint origin,
        DomElement? hovered, DomElement? focused)
    {
        long key = 17;
        int visited = 0;
        Accumulate(box, ref key, ref visited, origin, hovered, focused);
        return key;

        static void Accumulate(LayoutBox current, ref long key, ref int visited,
            SKPoint origin, DomElement? hovered, DomElement? focused)
        {
            if (visited++ > 4096) return;
            var rect = current.BorderRect;
            key = key * 31 + (rect.Left - origin.X).GetHashCode();
            key = key * 31 + (rect.Top - origin.Y).GetHashCode();
            key = key * 31 + rect.Width.GetHashCode();
            key = key * 31 + rect.Height.GetHashCode();
            key = key * 31 + (current.TextRun?.GetHashCode(StringComparison.Ordinal) ?? 0);
            var style = current.StyleOverride ?? current.Element?.Style;
            if (style != null)
            {
                key = key * 31 + style.BackgroundColor.GetHashCode();
                key = key * 31 + (style.BackgroundImage?.GetHashCode(StringComparison.Ordinal) ?? 0);
                key = key * 31 + (style.BackgroundGradient?.GetHashCode(StringComparison.Ordinal) ?? 0);
                key = key * 31 + (int)style.Visibility;
                key = key * 31 + style.ZIndex;
                key = key * 31 + (int)style.Position;
                key = key * 31 + style.BorderTopWidth.GetHashCode();
                key = key * 31 + (int)style.BorderTopStyle;
                key = key * 31 + style.BorderTopColor.GetHashCode();
                key = key * 31 + style.OutlineWidth.GetHashCode();
                key = key * 31 + (int)style.OutlineStyle;
                key = key * 31 + style.Color.GetHashCode();
                key = key * 31 + (int)style.TextDecoration;
            }
            if (ReferenceEquals(current.Element, hovered)) key ^= 0x5f5f;
            if (ReferenceEquals(current.Element, focused)) key ^= 0xf0f0;
            foreach (var child in current.Children)
                Accumulate(child, ref key, ref visited, origin, hovered, focused);
        }
    }

    // ── bounds ────────────────────────────────────────────────────────

    /// <summary>Bounds of a box subtree in page coordinates, with ghost
    /// slack (glyph overhang, list markers, outlines). Fixed and marquee
    /// descendants are excluded — they paint away from this position.</summary>
    internal static SKRect SubtreeBounds(LayoutBox box)
    {
        var rect = box.BorderRect;
        var bounds = new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        foreach (var child in box.Children)
            AccumulateBounds(child, ref bounds);
        return bounds;

        static void AccumulateBounds(LayoutBox current, ref SKRect into)
        {
            if (current.EffectiveStyle?.Position == PositionValue.Fixed ||
                current.Element?.TagName == "marquee")
                return;
            float slack = GhostSlack + Math.Max(0f, current.EffectiveStyle?.OutlineWidth ?? 0f);
            var r = current.BorderRect;
            into.Left = Math.Min(into.Left, r.Left - slack);
            into.Top = Math.Min(into.Top, r.Top - slack);
            into.Right = Math.Max(into.Right, r.Right + slack);
            into.Bottom = Math.Max(into.Bottom, r.Bottom + slack);
            foreach (var child in current.Children)
                AccumulateBounds(child, ref into);
        }
    }

    /// <summary>Subtree bounds translated into the element's LOCAL frame:
    /// (0,0) is the element's border-box top-left. This is the raster's
    /// coordinate space; a move changes only the blit position, never the
    /// raster.</summary>
    private static SKRect LocalSubtreeBounds(LayoutBox box)
    {
        var page = SubtreeBounds(box);
        var br = box.BorderRect;
            var origin = new SKPoint(br.X, br.Y);
        // SKRect takes right/bottom edges, not a size.
        return SKRect.Create(page.Left - origin.X, page.Top - origin.Y,
            Math.Max(1f, page.Width), Math.Max(1f, page.Height));
    }

    private bool _contentStale;

    /// <summary>Forces every chunk to re-record on the next frame. The chunk
    /// keys stop partway through large pages, so a restyle can go unnoticed.
    /// The caller must discard the tiles it changed, and pass those areas so
    /// blocks outside them can be reused.</summary>
    public void MarkContentStale(IReadOnlyList<RectangleF> repainted)
    {
        _contentStale = true;
        _renderer.DropBlockPictures(repainted);
    }

    private bool _paintOnly;

    /// <summary>Re-records the chunks for a paint-only restyle. Unchanged
    /// blocks are reused and no tiles are dropped, so the caller must discard
    /// the areas it restyled.</summary>
    public void MarkPaintOnly()
    {
        _contentStale = true;
        _paintOnly = true;
        _renderer.KeepBlockPictures = true;
    }

    /// <summary>Lets the next base recording reuse unchanged blocks. Only for
    /// repaints caused by an incremental layout.</summary>
    public void KeepBlocksOnNextRecord() => _renderer.KeepBlockPictures = true;

    /// <summary>Records a paint-only restyle of an element (the
    /// twinkling-star pattern). Frequently restyled elements get promoted
    /// too — the raster re-renders the element's own pixels only, not the
    /// whole page's tiles.</summary>
    public void NoteRestyle(DomElement element)
    {
        if (!CompositorFlags.Enabled) return;
        _lastActivity[element] = Environment.TickCount64;
        int count = _restyleCounts.GetValueOrDefault(element) + 1;
        _restyleCounts[element] = count;
        if (count >= PromotionMoveThreshold &&
            !_layers.ContainsKey(element) &&
            element.LayoutBox is { } box &&
            _layers.Count < MaxLayers)
        {
            TryPromote(element, box, LayerReason.FrequentMove);
        }
    }

    // ── per-frame record ──────────────────────────────────────────────

    private float _rasterZoom = 1f;
    private readonly HashSet<LayoutBox> _animatedImageBoxes = new();
    // Later-pass boxes (fixed/marquee/blink/frame/embed/animated-image),
    // computed once per frame and shared by every CanPromote check.
    private readonly List<(LayoutBox Box, RectangleF Rect)> _laterPassBoxes = new();

    /// <summary>
    /// One frame's record pass: re-record dirty chunks, rasterize changed
    /// layers, and report the page areas whose pixels changed (old + new
    /// bounds, ghost-slack inflated — for tile invalidation).
    /// </summary>
    public void RecordFrame(
        LayoutBox rootBox, DomDocument document,
        FontCache fonts, ImageCache images,
        float viewportWidth, float viewportHeight,
        DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement,
        IReadOnlyList<DomElement>? forcedDirtyElements = null,
        float zoom = 1f)
    {
        ArgumentNullException.ThrowIfNull(rootBox);
        ArgumentNullException.ThrowIfNull(document);

        _rasterZoom = zoom > 0.01f ? zoom : 1f;
        _renderer.BlockSnapScale = _rasterZoom;
        _frameCount++;
        _changedAreas.Clear();
        _lastFrameLayerAreas.Clear();

        if (!ReferenceEquals(_document, document))
        {
            // Navigation: everything from the old page is invalid.
            Reset();
            _document = document;
        }
        _rootBox = rootBox;

        using (Retro96.DebugLog.Time("rec-refresh"))
        {
            RefreshAnimatedImageBoxes(rootBox, document, images);
            RefreshLaterPassBoxes(rootBox);
            PruneAndDemoteLayers(rootBox);
        }

        // Root stacking participants, in the renderer's exact order.
        var negative = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var zero = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var positive = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        Renderer.CollectRootStackingParticipants(rootBox, negative, zero, positive);
        var ordered = zero.OrderBy(x => x.TreeOrder)
            .Concat(positive.OrderBy(x => x.ZIndex).ThenBy(x => x.TreeOrder))
            .Select(x => x.Box)
            .ToList();

        SyncChunkList(ordered);

        using (Retro96.DebugLog.Time("rec-dirty-scan"))
        {
            // Dirty scan.
            bool baseDirty = BaseNeedsRerecord(rootBox, document);
            foreach (var chunk in _chunks)
            {
                if (chunk.Element == null)
                {
                    chunk.Dirty |= baseDirty;
                    continue;
                }
                if (_layers.ContainsKey(chunk.Element)) { chunk.Dirty = false; continue; }

                // ABSOLUTE coordinates in the key: a moved chunk re-records
                // (its picture replays at absolute page coordinates).
                long key = SubtreeKey(chunk.Owner!, new SKPoint(0f, 0f),
                    hoveredElement, focusedElement);
                chunk.Dirty = chunk.Picture == null || chunk.Dirty || key != chunk.StyleKey ||
                              forcedDirtyElements?.Contains(chunk.Element) == true;
            }
        }

        // Paint-only writes leave layout dirty flags set, which would otherwise
        // count as a change to the whole base chunk and drop every tile.
        bool keepBaseTiles = _paintOnly &&
            _styleRulesRevision == document.StyleRulesRevision &&
            _lastBaseExtent.Width == rootBox.Width &&
            _lastBaseExtent.Height == rootBox.Height;
        _paintOnly = false;

        // Record dirty chunks; both their old and new bounds are invalid.
        foreach (var chunk in _chunks)
        {
            if (chunk.Element != null && _layers.ContainsKey(chunk.Element)) continue;
            if (!chunk.Dirty && !_contentStale) { _chunksReused++; continue; }

            // A stale-only re-record adds no changed area: that would throw
            // away the whole page's tiles for the base chunk.
            bool boundsChanged = chunk.Dirty && !(keepBaseTiles && chunk.Element == null);
            var oldBounds = chunk.Picture != null ? chunk.Bounds : SKRect.Empty;
            using (Retro96.DebugLog.Time("rec-chunk"))
                RecordChunk(chunk, rootBox, document, fonts, images,
                    viewportWidth, viewportHeight, hoveredElement, blinkVisible, focusedElement);
            _chunksRecorded++;
            if (!boundsChanged) continue;
            if (!oldBounds.IsEmpty) _changedAreas.Add(oldBounds);
            _changedAreas.Add(chunk.Bounds);
        }
        _contentStale = false;

        // Rasterize layers whose CONTENT changed (moves do not re-raster).
        using (Retro96.DebugLog.Time("rec-layers"))
            RasterizeChangedLayers(document, fonts, images, hoveredElement, blinkVisible, focusedElement);

        _styleRulesRevision = document.StyleRulesRevision;
        _lastBaseExtent = new SKRect(0, 0, rootBox.Width, rootBox.Height);
    }

    private bool BaseNeedsRerecord(LayoutBox rootBox, DomDocument document)
    {
        if (_chunks.Count == 0 || _chunks[0].Picture == null) return true;
        if (_styleRulesRevision != document.StyleRulesRevision) return true;
        if (MathF.Abs(_lastBaseExtent.Width - rootBox.Width) > 0.01f ||
            MathF.Abs(_lastBaseExtent.Height - rootBox.Height) > 0.01f)
            return true;
        // Geometry fingerprint of the BASE FLOW (participants excluded):
        // some engine paths adjust table grids during paint (TableLayout),
        // invisible to the DOM dirty flags. Any change re-records the base.
        var participants = new HashSet<LayoutBox>(
            _chunks.Where(c => c.Owner != null).Select(c => c.Owner!));
        long geometryKey = BaseFlowKey(rootBox, participants);
        if (geometryKey != _lastBaseGeometryKey)
        {
            _lastBaseGeometryKey = geometryKey;
            return true;
        }
        // The move fast paths leave style-dirty flags set forever (the
        // shell never runs layout to clear them), so IsDocumentDirty alone
        // false-positives every frame. Instead: the base chunk depends on
        // in-flow content only, so it re-records when a dirty element is
        // NOT one of our participants (participants own their own chunks).
        if (!Engine.Layout.LayoutInvalidation.IsDocumentDirty(document))
            return false;
        var participantElements = new HashSet<DomElement>(
            _chunks.Where(c => c.Element != null).Select(c => c.Element!),
            ReferenceEqualityComparer.Instance);
        // A dirty flag on an element is base-relevant only when the element
        // itself changed (Self) or a base-relevant descendant did. Style
        // writes to participants propagate Descendants-dirty up to body —
        // that alone must not re-record the base.
        bool BaseRelevant(DomElement element)
        {
            switch (Engine.Layout.LayoutInvalidation.GetDirty(element))
            {
                case Engine.Layout.LayoutDirtyKind.Clean:
                    return false;
                case Engine.Layout.LayoutDirtyKind.Self:
                    return !participantElements.Contains(element);
                default:
                    foreach (var child in element.Children.OfType<DomElement>())
                        if (BaseRelevant(child))
                            return true;
                    return false;
            }
        }

        var body = document.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        if (body != null && BaseRelevant(body))
        {
            _baseDirtyReason = Describe(body);
            return true;
        }
        _baseDirtyReason = null;
        return false;
    }

    private string? _baseDirtyReason;
    private long _lastBaseGeometryKey;

    private void SyncChunkList(List<LayoutBox> ordered)
    {
        bool shapeChanged = _chunks.Count != ordered.Count + 1 ||
                            _chunks.Count == 0 || _chunks[0].Element != null;
        if (!shapeChanged)
        {
            for (int i = 0; i < ordered.Count; i++)
                if (!ReferenceEquals(_chunks[i + 1].Element, ordered[i].Element))
                { shapeChanged = true; break; }
        }
        if (!shapeChanged)
        {
            int slot = 1;
            foreach (var box in ordered)
                _chunks[slot++].Owner = box;
            return;
        }

        // Rebuild: keep pictures for elements that survive, drop the rest.
        var orderedElements = new HashSet<DomElement>(
            ordered.Select(b => b.Element!), ReferenceEqualityComparer.Instance);

        foreach (var chunk in _chunks.ToList())
        {
            if (chunk.Element == null) continue;
            if (orderedElements.Contains(chunk.Element)) continue;
            _changedAreas.Add(chunk.Bounds);
            chunk.Dispose();
            _chunks.Remove(chunk);
            if (_layers.Remove(chunk.Element, out var layer))
            {
                if (!layer.LastBlitBounds.IsEmpty)
                    _changedAreas.Add(layer.LastBlitBounds);
                layer.Dispose();
            }
        }

        // Base chunk first.
        if (_chunks.Count == 0 || _chunks[0].Element != null)
        {
            var baseChunk = _chunks.FirstOrDefault(c => c.Element == null);
            if (baseChunk != null) _chunks.Remove(baseChunk);
            else baseChunk = new PaintChunk { DebugName = "base", Dirty = true };
            _chunks.Insert(0, baseChunk);
        }

        // Participants in order.
        int insert = 1;
        foreach (var box in ordered)
        {
            var element = box.Element!;
            var existing = _chunks.FirstOrDefault(c => ReferenceEquals(c.Element, element));
            if (existing != null)
            {
                existing.Owner = box;
                int at = _chunks.IndexOf(existing);
                if (at != insert)
                {
                    _chunks.RemoveAt(at);
                    _chunks.Insert(Math.Min(insert, _chunks.Count), existing);
                }
            }
            else
            {
                _chunks.Insert(Math.Min(insert, _chunks.Count), new PaintChunk
                {
                    Element = element,
                    Owner = box,
                    Dirty = true,
                    DebugName = Describe(element),
                });
            }
            insert++;
        }
        while (_chunks.Count > ordered.Count + 1)
        {
            var extra = _chunks[^1];
            _changedAreas.Add(extra.Bounds);
            extra.Dispose();
            _chunks.RemoveAt(_chunks.Count - 1);
        }
    }

    private void RefreshAnimatedImageBoxes(LayoutBox rootBox, DomDocument document, ImageCache images)
    {
        _animatedImageBoxes.Clear();
        if (!BrowserRuntime.ImagesEnabled || !BrowserRuntime.AnimatedImagesEnabled)
            return;
        foreach (var box in rootBox.Descendants())
        {
            var element = box.Element;
            if (element == null || box.BoxType != BoxType.Replaced ||
                element.TagName != "img" ||
                element.GetAttr("src") is not { } src)
                continue;
            try
            {
                string abs = ImageCache.ResolveUrl(src, document.BaseUrl?.ToAbsolute());
                if (images.IsAnimated(abs)) _animatedImageBoxes.Add(box);
            }
            catch { /* broken URL: treat as static */ }
        }
    }

    /// <summary>One tree walk per frame collecting the boxes that paint in
    /// passes after the page tiles — shared by every promotion check.</summary>
    private void RefreshLaterPassBoxes(LayoutBox rootBox)
    {
        _laterPassBoxes.Clear();
        foreach (var box in rootBox.Descendants())
        {
            if (box.Element == null) continue;
            if (IsLaterPassBox(box, _animatedImageBoxes))
                _laterPassBoxes.Add((box, box.BorderRect));
        }
    }

    private void PruneAndDemoteLayers(LayoutBox rootBox)
    {
        long now = Environment.TickCount64;
        foreach (var (element, layer) in _layers.ToList())
        {
            var box = element.LayoutBox ?? element.Box;
            if (box == null || !IsInTree(rootBox, box))
            {
                Demote(element, "box replaced/removed");
                continue;
            }
            layer.Box = box;

            bool idle = now - layer.LastMoveTick > DemoteAfterIdleMs;
            if (idle)
                Demote(element, "idle");
        }
    }

    private void Demote(DomElement element, string why)
    {
        if (!_layers.Remove(element, out var layer)) return;
        if (!layer.LastBlitBounds.IsEmpty)
            _changedAreas.Add(layer.LastBlitBounds);
        if (layer.Box != null)
            _changedAreas.Add(SubtreeBounds(layer.Box));
        layer.Dispose();
        _demotions++;
        MarkChunkDirty(element);
        _layerLog.Add((Describe(element), LayerReason.None, why));
        if (_layerLog.Count > 256) _layerLog.RemoveAt(0);
    }

    private void MarkChunkDirty(DomElement element)
    {
        foreach (var chunk in _chunks)
            if (ReferenceEquals(chunk.Element, element))
            { chunk.Dirty = true; return; }
    }

    private static bool IsInTree(LayoutBox root, LayoutBox box)
    {
        for (var node = box; node != null; node = node.Parent)
            if (ReferenceEquals(node, root)) return true;
        return false;
    }

    private void RecordChunk(
        PaintChunk chunk, LayoutBox rootBox, DomDocument document,
        FontCache fonts, ImageCache images,
        float viewportWidth, float viewportHeight,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement)
    {
        chunk.Picture?.Dispose();
        chunk.Picture = null;

        SKRect recordBounds = chunk.Owner == null
            ? SKRect.Create(0, 0,
                Math.Max(rootBox.Width, viewportWidth),
                Math.Max(rootBox.Height, viewportHeight))
            : Inflate(SubtreeBounds(chunk.Owner), 128f);

        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(recordBounds, useRTree: true);
        if (chunk.Owner == null)
        {
            // EXACTLY the shell's page-picture flags: animated content,
            // animated images and fixed boxes paint in their own per-frame
            // passes over the tiles, so the cached picture skips them.
            _renderer.RecordBaseChunk(canvas, rootBox, document, fonts, images,
                viewportWidth, viewportHeight, hoveredElement, blinkVisible, focusedElement,
                skipAnimatedContent: true, skipAnimatedImages: true,
                skipFixedPositioned: true);
        }
        else
        {
            _renderer.RecordParticipantChunk(canvas, chunk.Owner, document, fonts, images,
                hoveredElement, blinkVisible, focusedElement, skipFixedPositioned: true);
        }
        chunk.Picture = recorder.EndRecording();
        chunk.Bounds = chunk.Owner == null ? recordBounds : SubtreeBounds(chunk.Owner);
        chunk.StyleKey = chunk.Owner == null
            ? 0
            : SubtreeKey(chunk.Owner, new SKPoint(0f, 0f), hoveredElement, focusedElement);
        chunk.Dirty = false;
    }

    // ── layers: raster + blit ─────────────────────────────────────────

    /// <summary>Rasterizes layers whose CONTENT changed (relative key or
    /// size). A pure move keeps the raster — PaintLayers just blits it at
    /// the new position.</summary>
    public void RasterizeChangedLayers(DomDocument document, FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement)
    {
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null || chunk.Owner == null) continue;
            if (!_layers.TryGetValue(chunk.Element, out var layer)) continue;

            var box = layer.Box;
            var br = box.BorderRect;
            var origin = new SKPoint(br.X, br.Y);
            long contentKey = SubtreeKey(box, origin, hoveredElement, focusedElement);
            var local = LocalSubtreeBounds(box);

            bool contentChanged = contentKey != layer.ContentKey ||
                                  layer.Zoom != _rasterZoom ||
                                  MathF.Abs(local.Width - layer.LocalWidth) > 0.25f ||
                                  MathF.Abs(local.Height - layer.LocalHeight) > 0.25f;
            layer.ContentKey = contentKey;
            layer.LocalWidth = local.Width;
            layer.LocalHeight = local.Height;

            if (contentChanged || layer.Raster == null)
            {
                if (!RasterizeLayer(layer, document, fonts, images,
                        hoveredElement, blinkVisible, focusedElement))
                {
                    // Rasterization declined (too large / over budget):
                    // merge back rather than draw something wrong.
                    Demote(layer.Element, "raster declined");
                }
            }
        }
    }

    private bool RasterizeLayer(
        RasterLayer layer, DomDocument document,
        FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement)
    {
        float zoom = _rasterZoom;
        var local = LocalSubtreeBounds(layer.Box);
        float w = MathF.Min(local.Width * zoom, MaxLayerEdge);
        float h = MathF.Min(local.Height * zoom, MaxLayerEdge);
        if (w <= 0f || h <= 0f) return false;
        int width = Math.Max(1, (int)MathF.Ceiling(w));
        int height = Math.Max(1, (int)MathF.Ceiling(h));

        long bytes = 4L * width * height;
        if (TotalLayerBytes() - layer.Bytes + bytes > MaxLayerBytes)
        {
            // Evict least-recently-moved layers; if still over, decline.
            foreach (var victim in _layers.Values.Where(l => !ReferenceEquals(l, layer))
                         .OrderBy(l => l.LastMoveTick).ToList())
            {
                if (TotalLayerBytes() - layer.Bytes + bytes <= MaxLayerBytes) break;
                Demote(victim.Element, "memory cap");
            }
            if (TotalLayerBytes() - layer.Bytes + bytes > MaxLayerBytes)
                return false;
        }

        layer.Raster?.Dispose();
        var raster = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var surface = SKSurface.Create(raster.Info, raster.GetPixels(), raster.RowBytes))
        {
            var cvs = surface.Canvas;
            cvs.Clear(SKColors.Transparent);
            cvs.Scale(zoom, zoom);
            var lbr = layer.Box.BorderRect;
            var origin = new SKPoint(lbr.X, lbr.Y);
            // The raster's top-left is local.Left/Top (negative, for the slack),
            // not the box origin; the blit adds that offset back.
            cvs.Translate(-origin.X - local.Left, -origin.Y - local.Top);
            _renderer.RecordParticipantChunk(cvs, layer.Box, document, fonts, images,
                hoveredElement, blinkVisible, focusedElement);
        }
        layer.Raster = raster;
        layer.Zoom = zoom;
        layer.LocalBounds = local;
        layer.Bytes = bytes;
        _layerRasters++;
        return true;
    }

    /// <summary>Paints promoted layers into the page-transformed canvas in
    /// participant order. Call after the page tiles + overlay border
    /// passes, before animated content.</summary>
    public void PaintLayers(SKCanvas canvas)
    {
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null || chunk.Owner == null) continue;
            if (!_layers.TryGetValue(chunk.Element, out var layer)) continue;
            if (layer.Raster == null) continue;

            var lbr = layer.Box.BorderRect;
            var origin = new SKPoint(lbr.X, lbr.Y);
            var local = layer.LocalBounds;
            float destX = origin.X + local.Left;
            float destY = origin.Y + local.Top;
            if (local.Width <= 0 || local.Height <= 0) continue;

            if (CompositorFlags.DebugLayers)
                Console.WriteLine($"[layer] {chunk.DebugName} blit at {destX:F1},{destY:F1} " +
                    $"(origin {origin.X:F1},{origin.Y:F1} local {local.Left:F1},{local.Top:F1} " +
                    $"{local.Width:F0}x{local.Height:F0})");
            DrawLayer(canvas, layer, destX, destY);
            _layerBlits++;
            var blit = new SKRect(destX, destY, destX + local.Width, destY + local.Height);
            if (!layer.LastBlitBounds.IsEmpty && layer.LastBlitBounds != blit)
                _lastFrameLayerAreas.Add(layer.LastBlitBounds);
            _lastFrameLayerAreas.Add(blit);
            layer.LastBlitBounds = blit;

            if (CompositorFlags.DebugLayers)
                Renderer.DrawCompositorDebugOutline(canvas, blit,
                    SKColors.Magenta, $"LAYER {layer.Reason} {chunk.DebugName}");
        }
    }

    /// <summary>The shell's RepaintLayersAbove, compositor edition: after
    /// the animated pass paints over the page, every participant chunk or
    /// layer stacked above an animated box must paint again, clipped to
    /// that box's area — the exact rule BrowserCanvas.RepaintLayersAbove
    /// applies to its overlay layers.</summary>
    public void RepaintLayersAboveAnimated(
        SKCanvas canvas, IReadOnlyList<LayoutBox> animatedBoxes,
        Action<LayoutBox> repaintParticipant)
    {
        if (animatedBoxes.Count == 0 || _rootBox == null) return;
        var layers = Renderer.OverlayLayers(_rootBox)
            .Where(l => l.Element?.Style?.Position != PositionValue.Fixed)
            .OrderBy(StackLevel)
            .ToList();
        if (layers.Count == 0) return;

        foreach (var animated in animatedBoxes)
        {
            if (animated.Width <= 0f || animated.Height <= 0f) continue;
            int level = StackLevel(animated);
            bool animatedInLayer = layers.Any(l => Contains(l, animated));
            var area = animated.BorderRect;
            foreach (var layer in layers)
            {
                if (Contains(layer, animated) || Contains(animated, layer)) continue;
                if (layers.Any(outer => outer != layer && Contains(outer, layer))) continue;
                int layerLevel = StackLevel(layer);
                if (layerLevel < level || (layerLevel == level && animatedInLayer)) continue;
                var rect = layer.BorderRect;
                if (rect.Right <= area.Left || rect.Left >= area.Right ||
                    rect.Bottom <= area.Top || rect.Top >= area.Bottom)
                    continue;

                int state = canvas.Save();
                try
                {
                    canvas.ClipRect(SKRect.Create(area.Left, area.Top,
                        area.Right - area.Left, area.Bottom - area.Top));
                    // A promoted layer blits its raster; a plain chunk
                    // re-renders through the caller's participant repaint.
                    var layerElement = layer.Element!;
                    if (_layers.TryGetValue(layerElement, out var rasterLayer) &&
                        rasterLayer.Raster != null)
                    {
                        var origin2 = layer.BorderRect;
                        var local2 = rasterLayer.LocalBounds;
                        DrawLayer(canvas, rasterLayer,
                            origin2.X + local2.Left, origin2.Y + local2.Top);
                    }
                    else
                    {
                        repaintParticipant(layer);
                    }
                }
                finally { canvas.RestoreToCount(state); }
            }
        }

        static bool Contains(LayoutBox outer, LayoutBox inner)
        {
            for (var node = inner; node != null; node = node.Parent)
                if (ReferenceEquals(node, outer)) return true;
            return false;
        }

        static int StackLevel(LayoutBox box)
        {
            int level = 0;
            for (var node = box; node != null; node = node.Parent)
                if (node.Element?.Style is { } style && style.Position != PositionValue.Static &&
                    style.ZIndex != 0 && ReferenceEquals(node.Element.LayoutBox, node))
                    level = style.ZIndex;
            return level;
        }
    }

    /// <summary>Merges the current chunks (excluding promoted layers) into
    /// one picture for the tile rasterizer — the direct replacement for
    /// the monolithic page display list.</summary>
    public SKPicture? BuildMergedPicture(float width, float height)
    {
        if (_chunks.Count == 0) return null;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(SKRect.Create(0, 0, width, height), useRTree: true);
        foreach (var chunk in _chunks)
        {
            if (chunk.Element != null && _layers.ContainsKey(chunk.Element)) continue;
            if (chunk.Picture == null) continue;
            canvas.DrawPicture(chunk.Picture);
        }
        var picture = recorder.EndRecording();
        if (CompositorFlags.DebugLayers)
        {
            foreach (var chunk in _chunks)
            {
                if (chunk.Element != null && _layers.ContainsKey(chunk.Element)) continue;
                if (chunk.Picture == null) continue;
                Renderer.DrawCompositorDebugOutline(canvas, chunk.Bounds,
                    chunk.Element == null ? SKColors.Cyan : SKColors.Yellow,
                    $"CHUNK {chunk.DebugName}");
            }
        }
        return picture;
    }

    private long TotalLayerBytes() => _layers.Values.Sum(l => l.Bytes);

    private static SKRect Inflate(SKRect r, float by) =>
        new(r.Left - by, r.Top - by, r.Right + by, r.Bottom + by);

    /// <summary>Last element that forced a base re-record (diagnostics).</summary>
    public string? BaseDirtyReason => _baseDirtyReason;

    public string Describe() =>
        $"chunks={_chunks.Count} layers={_layers.Count} reused={_chunksReused} " +
        $"recorded={_chunksRecorded} blits={_layerBlits} rasters={_layerRasters} " +
        $"demotions={_demotions} frames={_frameCount}";
}

/// <summary>Reference-equality comparer for DomElement keys.</summary>
internal sealed class ReferenceEqualityComparer : IEqualityComparer<DomElement>
{
    public static readonly ReferenceEqualityComparer Instance = new();
    public bool Equals(DomElement? a, DomElement? b) => ReferenceEquals(a, b);
    public int GetHashCode(DomElement obj) => RuntimeHelpers.GetHashCode(obj);
}
