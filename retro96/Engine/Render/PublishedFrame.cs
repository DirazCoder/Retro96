namespace Retro96.Engine.Render;

using System;
using System.Collections.Generic;
using System.Threading;
using SkiaSharp;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;

/// <summary>
/// Refcounted wrapper around an SKPicture shared between the engine's
/// display-list cache and any number of published frames.
///
/// The engine thread records pictures; the UI thread replays them on its
/// GPU canvas. A picture is therefore referenced by whichever frames carry
/// it, plus the engine cache while it is still reusable. Whoever drops the
/// last reference disposes the native picture — no other thread can be
/// touching it at that point, because every touching path holds a
/// reference for exactly as long as it uses the object.
/// </summary>
public sealed class SharedPicture : IDisposable
{
    private SKPicture? _picture;
    private int _refs;

    private SharedPicture(SKPicture picture) => _picture = picture;

    public static SharedPicture Adopt(SKPicture picture)
    {
        var shared = new SharedPicture(picture);
        shared._refs = 1;
        return shared;
    }

    /// <summary>The picture to draw. Valid while a reference is held.</summary>
    public SKPicture Picture => _picture ?? throw new ObjectDisposedException(nameof(SharedPicture));

    public void AddRef() => Interlocked.Increment(ref _refs);

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refs) != 0)
            return;
        var picture = Interlocked.Exchange(ref _picture, null);
        picture?.Dispose();
    }
}

/// <summary>
/// Immutable rendering snapshot the engine publishes and the UI consumes.
///
/// Threading protocol:
///   • The engine publishes by swapping a volatile reference (Publish).
///     The publisher drops ITS reference to the retired frame immediately;
///     a paint that already grabbed the retired frame keeps it alive via
///     its own Retain/Release pair, so picture disposal can never race a
///     concurrent paint.
///   • The UI calls Retain() before touching a frame and Release() in a
///     finally block. It never disposes frame content directly.
///   • Pictures are recorded WITHOUT a GPU context. GPU texture promotion
///     (Image.GetGpuImage) and tile rasterization happen on the UI thread
///     against its own GRContext — the only thread that ever touches GPU
///     objects. SKPicture is an immutable op list, so recording it on the
///     engine thread and replaying it on the UI thread is safe.
/// </summary>
public sealed class PublishedFrame : IDisposable
{
    private int _refs;   // publisher 1 + one per concurrent consumer

    /// <summary>Monotonic per-canvas frame sequence.</summary>
    public long Version { get; }

    /// <summary>Root page picture (document space, scroll excluded, fixed
    /// content and animated subtrees excluded — they have their own
    /// slots).</summary>
    public SharedPicture? RootPicture { get; }
    public SKSize RootSize { get; }

    /// <summary>Nested frame/iframe layers, composed at their document
    /// positions with their own scroll offsets.</summary>
    public IReadOnlyList<FrameLayer> Frames { get; }

    /// <summary>Fixed-position layer, recorded separately so the UI can
    /// blit it outside the scroll transform.</summary>
    public SharedPicture? FixedPicture { get; }
    public SKSize FixedSize { get; }

    /// <summary>Per-tick re-recorded animated content (marquee subtrees,
    /// GIF boxes, blink subtrees), drawn over the root picture. The engine
    /// re-records these on animation ticks and republishes; the root
    /// picture is shared across those publishes via its refcount.</summary>
    public IReadOnlyList<AnimatedLayer> AnimatedLayers { get; }

    /// <summary>Document-space extent of scrollable content (logical px).
    /// The UI clamps its scroll offset against this.</summary>
    public SKSize DocumentExtent { get; }

    /// <summary>Scrollbar visibility the engine solved for this frame.</summary>
    public bool ShowVerticalScrollbar { get; }
    public bool ShowHorizontalScrollbar { get; }

    /// <summary>Scroll containers (overflow boxes) the wheel can target:
    /// document-space viewport rect plus scroll range. Read by the UI to
    /// route the wheel without walking the box tree.</summary>
    public IReadOnlyList<ScrollContainerInfo> ScrollContainers { get; }

    /// <summary>Document version the box tree was built from. Guards stale
    /// hit-test results after navigation swapped the document out.</summary>
    public DomDocument Document { get; }

    /// <summary>Which engine layout built this frame. Two frames from the
    /// same generation share box identity, which the hit-test data relies
    /// on when it hands LayoutBox references back to the engine.</summary>
    public LayoutBox RootBox { get; }

    /// <summary>Box scroll offsets the pictures were recorded at. The live
    /// boxes can already be ahead of what is on screen.</summary>
    public IReadOnlyDictionary<LayoutBox, (float X, float Y)> ScrollOffsets { get; init; } =
        new Dictionary<LayoutBox, (float X, float Y)>();

    /// <summary>Hover/active/blink state baked into the pictures.</summary>
    public DomElement? HoveredElement { get; }
    public bool BlinkVisible { get; }

    /// <summary>Engine-resolved focus for native-control borders.</summary>
    public DomElement? FocusedElement { get; }
    public bool ShowFocusOutline { get; }

    /// <summary>Zoom the pictures were recorded at (border snapping and
    /// tile rasterization depend on it).</summary>
    public float RecordedZoom { get; }

    internal PublishedFrame(
        long version,
        SharedPicture? rootPicture, SKSize rootSize,
        IReadOnlyList<FrameLayer> frames,
        SharedPicture? fixedPicture, SKSize fixedSize,
        IReadOnlyList<AnimatedLayer> animatedLayers,
        SKSize documentExtent,
        bool showVerticalScrollbar, bool showHorizontalScrollbar,
        IReadOnlyList<ScrollContainerInfo> scrollContainers,
        DomDocument document, LayoutBox rootBox,
        DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement, bool showFocusOutline,
        float recordedZoom)
    {
        _refs = 1;
        Version = version;
        RootPicture = rootPicture;
        RootSize = rootSize;
        Frames = frames;
        FixedPicture = fixedPicture;
        FixedSize = fixedSize;
        AnimatedLayers = animatedLayers;
        DocumentExtent = documentExtent;
        ShowVerticalScrollbar = showVerticalScrollbar;
        ShowHorizontalScrollbar = showHorizontalScrollbar;
        ScrollContainers = scrollContainers;
        Document = document;
        RootBox = rootBox;
        HoveredElement = hoveredElement;
        BlinkVisible = blinkVisible;
        FocusedElement = focusedElement;
        ShowFocusOutline = showFocusOutline;
        RecordedZoom = recordedZoom;
    }

    /// <summary>Called by the UI before reading frame data.</summary>
    public void Retain() => Interlocked.Increment(ref _refs);

    /// <summary>Called by the UI when done. Disposes the frame (and its
    /// pictures) when the last reference goes away.</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refs) != 0)
            return;
        RootPicture?.Dispose();
        FixedPicture?.Dispose();
        foreach (var frame in Frames)
            frame.Picture?.Dispose();
        foreach (var animated in AnimatedLayers)
            animated.Picture?.Dispose();
    }

    /// <summary>A nested frame/iframe layer inside the page.</summary>
    public sealed record FrameLayer(
        LayoutBox Box,
        SharedPicture Picture,
        SKSize PictureSize,
        float ScrollX,
        float ScrollY,
        bool ScrollingEnabled,
        bool HasBorder)
    {
        internal BrowserCanvas.FrameScrollMetrics Scrollbars { get; init; }
    }

    /// <summary>A per-tick animated region (marquee subtree, GIF, blink
    /// subtree) drawn on top of the root/frame pictures.</summary>
    public sealed record AnimatedLayer(
        // Owning frame box, or null for the top-level document.
        LayoutBox? OwnerFrameBox,
        SKRect DestRect,              // document-space (or frame-space) rect
        SharedPicture Picture,
        bool Offscreen = false);      // scroll boxes: replay via a surface

    /// <summary>One wheel-scrollable overflow box, pre-resolved.</summary>
    public readonly record struct ScrollContainerInfo(
        SKRect ViewportRect,          // document-space padding rect
        float MaxScrollX,
        float MaxScrollY,
        bool HasVerticalScrollbar,
        bool HasHorizontalScrollbar);
}

/// <summary>Builder used by the engine side; Publish hands the finished
/// frame over. All inputs must already be engine-owned. Not part of the
/// immutable frame contract itself.</summary>
public sealed class PublishedFrameBuilder
{
    private readonly long _version;
    private SharedPicture? _rootPicture;
    private SKSize _rootSize;
    private readonly List<PublishedFrame.FrameLayer> _frames = new();
    private SharedPicture? _fixedPicture;
    private SKSize _fixedSize;
    private readonly List<PublishedFrame.AnimatedLayer> _animatedLayers = new();
    private SKSize _documentExtent;
    private bool _showVertical, _showHorizontal;
    private readonly List<PublishedFrame.ScrollContainerInfo> _scrollContainers = new();
    private DomDocument? _document;
    private LayoutBox? _rootBox;
    private DomElement? _hovered;
    private bool _blinkVisible = true;
    private DomElement? _focused;
    private bool _showFocusOutline;
    private string _title = "";
    private float _recordedZoom = 1f;

    public PublishedFrameBuilder(long version) => _version = version;

    public void SetRoot(SharedPicture picture, SKSize size)
    {
        _rootPicture = picture;
        _rootSize = size;
    }

    public void AddFrame(PublishedFrame.FrameLayer layer) => _frames.Add(layer);

    /// <summary>Direct access for the engine's animated-layer recorder.</summary>
    public List<PublishedFrame.AnimatedLayer> AnimatedLayersList => _animatedLayers;

    public void SetFixed(SKPicture? picture, SKSize size)
    {
        _fixedPicture = picture == null ? null : SharedPicture.Adopt(picture);
        _fixedSize = size;
    }

    public void SetDocumentExtent(SKSize extent) => _documentExtent = extent;

    public void SetScrollbars(bool vertical, bool horizontal)
    {
        _showVertical = vertical;
        _showHorizontal = horizontal;
    }

    public void AddScrollContainer(PublishedFrame.ScrollContainerInfo info) =>
        _scrollContainers.Add(info);

    public void SetState(
        DomDocument document, LayoutBox rootBox,
        DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement, bool showFocusOutline, string title)
    {
        _document = document;
        _rootBox = rootBox;
        _hovered = hoveredElement;
        _blinkVisible = blinkVisible;
        _focused = focusedElement;
        _showFocusOutline = showFocusOutline;
        _title = title ?? "";
    }

    public void SetRecordedZoom(float zoom) => _recordedZoom = zoom;

    private readonly Dictionary<LayoutBox, (float X, float Y)> _scrollOffsets = new();

    public void AddScrollOffset(LayoutBox box, float x, float y) => _scrollOffsets[box] = (x, y);

    /// <summary>Builds the immutable frame. Ownership of every Skia
    /// object passes to the frame. Returns null when there is no
    /// renderable engine state yet (no document).</summary>
    public PublishedFrame? Build() =>
        _document == null || _rootBox == null
            ? null
            : new PublishedFrame(
                _version,
                _rootPicture, _rootSize,
                _frames.ToArray(),
                _fixedPicture, _fixedSize,
                _animatedLayers.ToArray(),
                _documentExtent,
                _showVertical, _showHorizontal,
                _scrollContainers.ToArray(),
                _document, _rootBox,
                _hovered, _blinkVisible,
                _focused, _showFocusOutline,
                _recordedZoom) { ScrollOffsets = _scrollOffsets };
}
