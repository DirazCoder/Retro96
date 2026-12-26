using System;
using System.Collections.Generic;
using System.Linq;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;
using SkiaSharp;

namespace Retro96.Engine.Render;

/// <summary>
/// Opt-in RenderingNG-style compositor for the Retro96 renderer
/// (RETRO96_COMPOSITE_LAYERS=1, default OFF).
///
/// Paint chunks: the root stacking context's paint output is split into a
/// base chunk (the root context's own paint, including its negative-z
/// participants, exactly what PaintStackingContext paints before its
/// zero/positive loops) plus one chunk per positioned stacking
/// participant. Clean chunks replay their cached SKPicture; only dirty
/// chunks re-record. Paint order is the monolithic renderer's order.
///
/// Layers: an element that script moves repeatedly is promoted — its
/// participant paint is rasterized once into a bitmap and blitted at its
/// current position every frame, so a move neither re-records the page nor
/// re-rasters tiles. Promotion is deliberately conservative: anything that
/// could paint above or after the element (a higher non-promoted
/// participant, marquee/blink subtrees, fixed boxes, frames, embedded
/// content, animated images) blocks promotion, and bounds must be
/// device-pixel aligned so the blit is exactly the monolithic pixels.
/// </summary>
public static class CompositorFlags
{
    /// <summary>Test/shell override hook. When null, the environment
    /// variable decides.</summary>
    public static Func<bool>? Override;

    public static bool Enabled =>
        Override?.Invoke() ?? Environment.GetEnvironmentVariable("RETRO96_COMPOSITE_LAYERS") == "1";

    /// <summary>RETRO96_LAYER_DEBUG=1 (implies Enabled): outline every
    /// chunk/layer and log why each layer was created.</summary>
    public static bool DebugLayers =>
        Enabled && Environment.GetEnvironmentVariable("RETRO96_LAYER_DEBUG") == "1";

    /// <summary>RETRO96_LAYER_VERIFY=1 (implies Enabled): render both the
    /// chunked and the monolithic way, compare, save a diff image on
    /// mismatch.</summary>
    public static bool Verify =>
        Enabled && Environment.GetEnvironmentVariable("RETRO96_LAYER_VERIFY") == "1";
}

public sealed class CompositedPageCache : IDisposable
{
    // ── caps (layer explosion) ────────────────────────────────────────
    public const int MaxLayers = 48;
    public const long MaxLayerBytes = 192L * 1024 * 1024;
    public const int MaxLayerEdge = 4096;
    /// <summary>Moves observed before an element is promotable.</summary>
    public const int PromotionMoveThreshold = 3;
    /// <summary>A layer that has not moved for this long is merged back
    /// into its chunk (merged by default, promoted only while moving).</summary>
    public const long DemoteAfterIdleMs = 4000;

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
        public SKBitmap? Raster;
        public SKRect Bounds;                  // device-snapped logical bounds
        public LayerReason Reason;
        public int MoveCount;
        public long LastMoveTick;
        public long Bytes;
        public bool Demoted;

        public void Dispose()
        {
            Raster?.Dispose();
            Raster = null;
        }
    }

    private readonly Renderer _renderer;
    private readonly List<PaintChunk> _chunks = new();
    private readonly Dictionary<DomElement, RasterLayer> _layers = new();
    private readonly Dictionary<DomElement, (SKRect Bounds, int Moves)> _moveHistory = new();
    private readonly List<(string Name, LayerReason Reason, string Detail)> _layerLog = new();
    private DomDocument? _document;
    private LayoutBox? _rootBox;
    private long _styleRulesRevision = -1;
    private float _baseBodyWidth = -1, _baseBodyHeight = -1;
    private long _frameCount;
    private long _chunksReused, _chunksRecorded, _layerBlits, _fallbacks;

    // Per-frame outputs the caller consumes.
    private readonly List<SKRect> _changedAreas = new();
    public IReadOnlyList<SKRect> ChangedAreas => _changedAreas;

    public int ChunkCount => _chunks.Count;
    public int LayerCount => _layers.Count;
    public long Frames => _frameCount;
    public long ChunksReused => _chunksReused;
    public long ChunksRecorded => _chunksRecorded;
    public long LayerBlits => _layerBlits;
    public long FullFallbacks => _fallbacks;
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

    /// <summary>Drops every cache (chunks, layers, move history). Call on
    /// navigation, full relayouts and anything that replaces the layout
    /// tree wholesale.</summary>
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
        _baseBodyWidth = _baseBodyHeight = -1;
        _changedAreas.Clear();
    }

    // ── move accounting ───────────────────────────────────────────────

    /// <summary>Records a successful offset-only move of an element (the
    /// style.left/top fast paths). Drives promotion.</summary>
    public void NoteMove(DomElement element)
    {
        if (!CompositorFlags.Enabled) return;
        var box = element.LayoutBox ?? element.Box;
        if (box == null) return;

        var bounds = SubtreeBounds(box);
        if (_moveHistory.TryGetValue(element, out var prev))
        {
            int moves = prev.Moves + 1;
            _moveHistory[element] = (bounds, moves);
            if (_layers.TryGetValue(element, out var layer))
            {
                layer.MoveCount = moves;
                layer.LastMoveTick = Environment.TickCount64;
            }
            else if (moves >= PromotionMoveThreshold)
            {
                TryPromote(element, box, bounds, LayerReason.FrequentMove);
            }
        }
        else
        {
            _moveHistory[element] = (bounds, 1);
        }
    }

    private void TryPromote(DomElement element, LayoutBox box, SKRect bounds, LayerReason reason)
    {
        if (_layers.Count >= MaxLayers) return;
        string whyNot;
        if (!CanPromote(box, bounds, out whyNot)) return;

        var layer = new RasterLayer
        {
            Element = element,
            Box = box,
            Reason = reason,
            MoveCount = _moveHistory.TryGetValue(element, out var h) ? h.Moves : 0,
            LastMoveTick = Environment.TickCount64,
            Bounds = bounds,
        };
        _layers[element] = layer;
        _layerLog.Add((Describe(element), reason, whyNot));
        if (_layerLog.Count > 256) _layerLog.RemoveAt(0);
    }

    private static string Describe(DomElement element) =>
        (element.GetAttr("id") is { } id ? "#" + id : element.GetAttr("class") is { } cls ? "." + cls : "") +
        element.TagName;

    // ── promotion gate ────────────────────────────────────────────────

    /// <summary>A participant may be promoted only when nothing else would
    /// have to paint above or after it: no higher non-promoted participant
    /// intersects, and no marquee/blink subtree, fixed box, frame,
    /// embedded object or animated image intersects (all of those paint in
    /// later passes). Otherwise the element keeps chunk semantics — the
    /// monolithic paint order stays exact.</summary>
    private bool CanPromote(LayoutBox box, SKRect bounds, out string reasonDetail)
    {
        reasonDetail = "ok";

        // Device alignment: the blit must land on whole device pixels or
        // the layer would not be pixel-identical to the monolithic path.
        // (Callers pass zoom via the raster pass; the check uses the
        // current raster zoom recorded at composite time.)
        float zoom = _rasterZoom;
        if (MathF.Abs(bounds.Left * zoom - MathF.Round(bounds.Left * zoom)) > 0.01f ||
            MathF.Abs(bounds.Top * zoom - MathF.Round(bounds.Top * zoom)) > 0.01f)
        {
            reasonDetail = "fractional device position";
            return false;
        }

        if (bounds.Width * zoom > MaxLayerEdge || bounds.Height * zoom > MaxLayerEdge)
        {
            reasonDetail = "layer too large";
            return false;
        }

        // Later passes that would paint over the layer.
        foreach (var other in _rootBox!.Descendants())
        {
            if (ReferenceEquals(other, box) || other.Element == null) continue;

            bool laterPass = other.BoxType == BoxType.Frame ||
                             other.BoxType == BoxType.Replaced &&
                             other.Element.TagName is "embed" or "object" or "img" ||
                             other.IsFixedPositioned ||
                             Renderer.BoxIsAnimatedSubtree(other);
            if (!laterPass) continue;
            if (other.Element.TagName == "img" && !_animatedImageBoxes.Contains(other))
                continue;   // static images are fine; only animated ones replay later

            if (Intersects(bounds, other.BorderRect))
            {
                reasonDetail = $"intersects later-pass {other.Element.TagName}";
                return false;
            }
        }

        // Static participants stacked above this one.
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null || chunk.Element == box.Element) continue;
            if (_layers.ContainsKey(chunk.Element)) continue;   // both promoted: order kept
            if (!IsStackedAbove(chunk.Owner!, box)) continue;
            if (Intersects(bounds, SubtreeBounds(chunk.Owner!)))
            {
                reasonDetail = $"below static {Describe(chunk.Element)}";
                return false;
            }
        }

        return true;
    }

    private static bool Intersects(SKRect a, RectangleF b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private static bool Intersects(SKRect a, SKRect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    /// <summary>True when <paramref name="a"/> paints at or after
    /// <paramref name="b"/> in the root context's participant order
    /// (z-index, then tree order) — the same order the chunks paint in.</summary>
    private static bool IsStackedAbove(LayoutBox a, LayoutBox b)
    {
        int za = a.Element?.Style?.ZIndex ?? 0, zb = b.Element?.Style?.ZIndex ?? 0;
        if (za != zb) return za > zb;
        return TreeOrder(a) > TreeOrder(b);
    }

    private static int TreeOrder(LayoutBox box)
    {
        int order = 0;
        for (var node = box; node.Parent != null; node = node.Parent)
        {
            var siblings = node.Parent.Children;
            int index = siblings.IndexOf(node);
            order += index;
        }
        return order;
    }

    // ── dirty scan ────────────────────────────────────────────────────

    /// <summary>Cheap fingerprint of a box subtree's paint-relevant state:
    /// geometry and style bits of the owner and (bounded) descendants,
    /// plus hover/focus identity.</summary>
    private static long SubtreeKey(LayoutBox box, DomElement? hovered, DomElement? focused)
    {
        long key = 17;
        int visited = 0;
        Accumulate(box, ref key, ref visited, hovered, focused);
        return visited > 128 ? key ^ 0x5a5a5a5a : key;

        static void Accumulate(LayoutBox current, ref long key, ref int visited,
            DomElement? hovered, DomElement? focused)
        {
            if (visited++ > 128) return;
            key = key * 31 + current.X.GetHashCode();
            key = key * 31 + current.Y.GetHashCode();
            key = key * 31 + current.Width.GetHashCode();
            key = key * 31 + current.Height.GetHashCode();
            key = key * 31 + (current.TextRun?.GetHashCode() ?? 0);
            var style = current.StyleOverride ?? current.Element?.Style;
            if (style != null)
            {
                key = key * 31 + style.BackgroundColor.GetHashCode();
                key = key * 31 + (style.BackgroundImage?.GetHashCode() ?? 0);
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
                Accumulate(child, ref key, ref visited, hovered, focused);
        }
    }

    private bool BaseNeedsRerecord(LayoutBox rootBox, DomDocument document)
    {
        if (_chunks.Count == 0 || _chunks[0].Picture == null) return true;
        if (_styleRulesRevision != document.StyleRulesRevision) return true;
        var bodyBox = document.ElementDescendants()
            .FirstOrDefault(e => e.TagName == "body")?.LayoutBox;
        if (bodyBox == null) return true;
        if (Math.Abs(bodyBox.Width - _baseBodyWidth) > 0.01f ||
            Math.Abs(bodyBox.Height - _baseBodyHeight) > 0.01f) return true;
        // DOM mutations below participants (text writes, structural
        // changes) are caught by the document dirty flags the caller
        // consults; anything unaccounted falls back to a full record.
        return Engine.Layout.LayoutInvalidation.IsDocumentDirty(document);
    }

    // ── per-frame record ──────────────────────────────────────────────

    private float _rasterZoom = 1f;
    private readonly HashSet<LayoutBox> _animatedImageBoxes = new();
    private LayoutBox? _lastRootBox;

    /// <summary>
    /// Re-records dirty chunks and returns the areas whose pixels changed
    /// (for tile invalidation). <paramref name="forcedDirtyElements"/> are
    /// elements whose paint-only style changed this tick.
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
        _frameCount++;
        _changedAreas.Clear();

        if (!ReferenceEquals(_document, document) || !ReferenceEquals(_rootBox, rootBox))
        {
            Reset();
            _document = document;
            _rootBox = rootBox;
        }
        _lastRootBox = rootBox;

        RefreshAnimatedImageBoxes(rootBox, document, images);
        PruneAndDemoteLayers(rootBox);

        // Root stacking participants, in the renderer's exact order.
        var negative = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var zero = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        var positive = new List<(LayoutBox Box, int ZIndex, int TreeOrder)>();
        Renderer.CollectRootStackingParticipants(rootBox, negative, zero, positive);
        var ordered = zero.OrderBy(x => x.TreeOrder)
            .Concat(positive.OrderBy(x => x.ZIndex).ThenBy(x => x.TreeOrder))
            .Select(x => x.Box)
            .ToList();

        // Rebuild the chunk list when the participant set changed shape
        // (chunks are keyed by element identity, so surviving elements
        // keep their pictures).
        bool shapeChanged = _chunks.Count != ordered.Count + 1;
        if (!shapeChanged)
        {
            var chunkElements = _chunks.Where(c => c.Element != null).Select(c => c.Element!).ToList();
            for (int i = 0; i < ordered.Count; i++)
                if (!ReferenceEquals(chunkElements[i], ordered[i].Element))
                { shapeChanged = true; break; }
        }
        if (shapeChanged)
        {
            var byElement = _chunks.Where(c => c.Element != null)
                .ToDictionary(c => c.Element!);
            foreach (var chunk in _chunks.ToList())
            {
                var element = chunk.Element;
                if (element != null && ordered.All(b => !ReferenceEquals(b.Element, element)))
                {
                    _changedAreas.Add(GrowForGhost(chunk.Bounds));
                    chunk.Dispose();
                    _chunks.Remove(chunk);
                    _layers.Remove(element, out var layer);
                    layer?.Dispose();
                }
            }
            // (Re)insert missing participants in order.
            int slot = 1;
            foreach (var box in ordered)
            {
                var element = box.Element!;
                PaintChunk? chunk;
                if (!byElement.TryGetValue(element, out chunk))
                {
                    chunk = new PaintChunk
                    {
                        Element = element,
                        Owner = box,
                        Dirty = true,
                        DebugName = Describe(element),
                    };
                    _chunks.Insert(Math.Min(slot, _chunks.Count), chunk);
                }
                else
                {
                    chunk.Owner = box;
                    int existing = _chunks.IndexOf(chunk);
                    if (existing != slot && existing >= 0)
                    {
                        _chunks.RemoveAt(existing);
                        _chunks.Insert(Math.Min(slot, _chunks.Count), chunk);
                    }
                }
                slot++;
            }
        }
        else
        {
            int slot = 1;
            foreach (var box in ordered)
            {
                var chunk = _chunks[slot];
                chunk.Owner = box;
                slot++;
            }
        }

        // Dirty scan.
        bool baseDirty = BaseNeedsRerecord(rootBox, document);
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null)
            {
                chunk.Dirty |= baseDirty;
                continue;
            }
            // Promoted elements never record a chunk.
            if (_layers.ContainsKey(chunk.Element)) { chunk.Dirty = false; continue; }

            long key = SubtreeKey(chunk.Owner!, hoveredElement, focusedElement);
            if (chunk.Picture != null && key == chunk.StyleKey && !chunk.Dirty &&
                forcedDirtyElements?.Contains(chunk.Element) != true)
                chunk.Dirty = false;
            else
                chunk.Dirty = true;
        }

        // Record dirty chunks.
        foreach (var chunk in _chunks)
        {
            if (chunk.Element != null && _layers.ContainsKey(chunk.Element)) continue;
            if (!chunk.Dirty) { _chunksReused++; continue; }

            var oldBounds = chunk.Picture != null ? chunk.Bounds : SKRect.Empty;
            RecordChunk(chunk, rootBox, document, fonts, images,
                viewportWidth, viewportHeight, hoveredElement, blinkVisible, focusedElement);
            _chunksRecorded++;
            if (!oldBounds.IsEmpty) _changedAreas.Add(GrowForGhost(oldBounds));
            _changedAreas.Add(GrowForGhost(chunk.Bounds));
        }

        _styleRulesRevision = document.StyleRulesRevision;
        var body = document.ElementDescendants().FirstOrDefault(e => e.TagName == "body")?.LayoutBox;
        if (body != null)
        {
            _baseBodyWidth = body.Width;
            _baseBodyHeight = body.Height;
        }
    }

    private static SKRect GrowForGhost(SKRect bounds) =>
        bounds.IsEmpty ? bounds :
        new SKRect(bounds.Left - 2f, bounds.Top - 2f, bounds.Right + 2f, bounds.Bottom + 2f);

    private void RefreshAnimatedImageBoxes(LayoutBox rootBox, DomDocument document, ImageCache images)
    {
        _animatedImageBoxes.Clear();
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
            catch { }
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
                // Box replaced by a relayout, or element gone: drop the
                // layer; re-promotion happens only if it moves again.
                _changedAreas.Add(GrowForGhost(layer.Bounds));
                layer.Dispose();
                _layers.Remove(element);
                MarkChunkDirty(element);
                continue;
            }
            layer.Box = box;

            bool idle = now - layer.LastMoveTick > DemoteAfterIdleMs;
            if (idle || layer.Demoted ||
                !CanPromote(box, SubtreeBounds(box), out _))
            {
                // Merge back into the static page (merged by default).
                _changedAreas.Add(GrowForGhost(layer.Bounds));
                _changedAreas.Add(GrowForGhost(SubtreeBounds(box)));
                layer.Dispose();
                _layers.Remove(element);
                MarkChunkDirty(element);
            }
        }
    }

    private void MarkChunkDirty(DomElement element)
    {
        var chunk = _chunks.FirstOrDefault(c => ReferenceEquals(c.Element, element));
        if (chunk != null) chunk.Dirty = true;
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

        // Generous cull rect: pictures only store it as a bounds hint, and
        // glyph overhang/list markers can paint outside the box subtree's
        // border rects.
        SKRect recordBounds = chunk.Owner == null
            ? SKRect.Create(0, 0,
                Math.Max(rootBox.Width, viewportWidth),
                Math.Max(rootBox.Height, viewportHeight))
            : Inflate(SubtreeBounds(chunk.Owner), 128f);

        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(recordBounds);
        if (chunk.Owner == null)
        {
            _renderer.RecordBaseChunk(canvas, rootBox, document, fonts, images,
                viewportWidth, viewportHeight, hoveredElement, blinkVisible, focusedElement);
        }
        else
        {
            _renderer.RecordParticipantChunk(canvas, chunk.Owner, document, fonts, images,
                hoveredElement, blinkVisible, focusedElement);
        }
        chunk.Picture = recorder.EndRecording();
        chunk.Bounds = SubtreeBounds(chunk.Owner!);
        chunk.StyleKey = SubtreeKey(chunk.Owner!, hoveredElement, focusedElement);
        chunk.Dirty = false;
    }

    // ── composite ─────────────────────────────────────────────────────

    /// <summary>Merges the current chunks into one picture for the tile
    /// rasterizer (promoted layers are excluded — they blit per frame).</summary>
    public SKPicture? BuildMergedPicture(float width, float height)
    {
        if (_chunks.Count == 0) return null;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(SKRect.Create(0, 0, width, height));
        foreach (var chunk in _chunks)
        {
            if (chunk.Element != null && _layers.ContainsKey(chunk.Element)) continue;
            if (chunk.Picture == null) continue;
            canvas.DrawPicture(chunk.Picture);
        }
        return recorder.EndRecording();
    }

    /// <summary>Paints promoted layers into the page-transformed canvas,
    /// in participant order. Call after the page tiles and overlay border
    /// passes, before animated content.</summary>
    public void PaintLayers(SKCanvas canvas)
    {
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null) continue;
            if (!_layers.TryGetValue(chunk.Element, out var layer)) continue;
            if (layer.Raster == null || layer.Demoted) continue;
            var b = layer.Bounds;
            if (b.Width > 0 && b.Height > 0 && layer.Raster != null)
            {
                canvas.DrawBitmap(layer.Raster, b.Left, b.Top,
                    new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
                _layerBlits++;
            }
            if (CompositorFlags.DebugLayers)
                Renderer.DrawCompositorDebugOutline(canvas, b,
                    SKColors.Magenta, $"layer:{layer.Reason}:{chunk.DebugName}");
        }
    }

    /// <summary>Rasterizes layers whose content or bounds changed since
    /// their last raster. Called once per frame before PaintLayers.</summary>
    public void RasterizeChangedLayers(DomDocument document, FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement)
    {
        foreach (var chunk in _chunks)
        {
            if (chunk.Element == null) continue;
            if (!_layers.TryGetValue(chunk.Element, out var layer)) continue;

            var bounds = SnapToDevice(SubtreeBounds(layer.Box), _rasterZoom);
            bool boundsChanged = Math.Abs(bounds.Left - layer.Bounds.Left) > 0.01f ||
                                 Math.Abs(bounds.Top - layer.Bounds.Top) > 0.01f ||
                                 Math.Abs(bounds.Right - layer.Bounds.Right) > 0.01f ||
                                 Math.Abs(bounds.Bottom - layer.Bounds.Bottom) > 0.01f;
            long key = SubtreeKey(layer.Box, hoveredElement, focusedElement);
            bool styleChanged = key != _layerStyleKeys.GetValueOrDefault(layer.Element);
            _layerStyleKeys[layer.Element] = key;

            if (boundsChanged || styleChanged || layer.Raster == null)
            {
                if (!RasterizeLayer(layer, bounds, document, fonts, images,
                        hoveredElement, blinkVisible, focusedElement))
                {
                    // Rasterization failed (too large / over budget): merge
                    // back rather than draw something wrong.
                    layer.Demoted = true;
                }
            }
        }
    }

    private readonly Dictionary<DomElement, long> _layerStyleKeys = new();

    private static SKRect SnapToDevice(SKRect bounds, float zoom)
    {
        // Whole-device-pixel bounds keep the blit exactly 1:1.
        float left = MathF.Round(bounds.Left * zoom) / zoom;
        float top = MathF.Round(bounds.Top * zoom) / zoom;
        float right = MathF.Round(bounds.Right * zoom) / zoom;
        float bottom = MathF.Round(bounds.Bottom * zoom) / zoom;
        return new SKRect(left, top, Math.Max(right, left), Math.Max(bottom, top));
    }

    private bool RasterizeLayer(
        RasterLayer layer, SKRect bounds, DomDocument document,
        FontCache fonts, ImageCache images,
        DomElement? hoveredElement, bool blinkVisible, DomElement? focusedElement)
    {
        float zoom = _rasterZoom;
        int width = (int)Math.Ceiling(bounds.Width * zoom);
        int height = (int)Math.Ceiling(bounds.Height * zoom);
        if (width <= 0 || height <= 0 || width > MaxLayerEdge || height > MaxLayerEdge)
            return false;

        long bytes = 4L * width * height;
        if (TotalLayerBytes() - layer.Bytes + bytes > MaxLayerBytes)
        {
            // Evict least-recently-moved layers; if still over budget,
            // decline (caller demotes).
            foreach (var victim in _layers.Values.Where(l => !ReferenceEquals(l, layer))
                         .OrderBy(l => l.LastMoveTick).ToList())
            {
                if (TotalLayerBytes() - layer.Bytes + bytes <= MaxLayerBytes) break;
                _changedAreas.Add(GrowForGhost(victim.Bounds));
                victim.Dispose();
                _layers.Remove(victim.Element);
                MarkChunkDirty(victim.Element);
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
            cvs.Translate(-bounds.Left, -bounds.Top);
            _renderer.RecordParticipantChunk(cvs, layer.Box, document, fonts, images,
                hoveredElement, blinkVisible, focusedElement);
        }
        layer.Raster = raster;
        layer.Bytes = bytes;
        layer.Bounds = bounds;
        return true;
    }

    private long TotalLayerBytes() => _layers.Values.Sum(l => l.Bytes);

    /// <summary>Bounds of a box subtree, with the renderer's cull slack
    /// for glyph overhang, list markers and outlines. Fixed and marquee
    /// descendants are excluded — they paint away from this position.</summary>
    internal static SKRect SubtreeBounds(LayoutBox box)
    {
        var rect = box.BorderRect;
        var bounds = new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        foreach (var child in box.Children)
            Accumulate(child, ref bounds);
        return bounds;

        static void Accumulate(LayoutBox current, ref SKRect into)
        {
            if (current.EffectiveStyle?.Position == PositionValue.Fixed ||
                current.Element?.TagName == "marquee")
                return;
            float outline = Math.Max(0f, current.EffectiveStyle?.OutlineWidth ?? 0f);
            float slack = 8f + outline;
            var r = current.BorderRect;
            into.Left = Math.Min(into.Left, r.Left - slack);
            into.Top = Math.Min(into.Top, r.Top - slack);
            into.Right = Math.Max(into.Right, r.Right + slack);
            into.Bottom = Math.Max(into.Bottom, r.Bottom + slack);
            foreach (var child in current.Children)
                Accumulate(child, ref into);
        }
    }

    private static SKRect Inflate(SKRect r, float by) =>
        new(r.Left - by, r.Top - by, r.Right + by, r.Bottom + by);

    public string Describe() =>
        $"chunks={_chunks.Count} layers={_layers.Count} reused={_chunksReused} " +
        $"recorded={_chunksRecorded} layerBlits={_layerBlits} frames={_frameCount}";
}
