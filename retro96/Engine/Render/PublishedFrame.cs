namespace Retro96.Engine.Render;

using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;
using Retro96.Engine.Dom;
using Retro96.Engine.Layout;

/// <summary>
/// Immutable rendering snapshot the engine publishes and the UI consumes.
///
/// Ownership contract:
///   • Exactly one published frame is live at a time. The publisher swaps
///     atomically (Volatile write of the reference); the UI reads it at the
///     top of a paint and keeps the reference only for that paint.
///   • Skia objects in a retired frame are disposed by the PUBLISHER, never
///     by the UI. The UI never disposes frame content: it only reads.
///     Because the UI holds a frame only for the duration of a synchronous
///     OnPaintSurface, and the publisher's swap-then-dispose-retired
///     sequence is ordered after the volatile swap, a paint that grabbed
///     the retired frame finishes before the publisher's NEXT swap can
///     dispose it (publishes are serialized on the engine thread and the
///     UI can only observe frames in publish order).
///   • Pictures are recorded WITHOUT a GPU context. GPU texture promotion
///     (Image.GetGpuImage) and tile rasterization stay on the UI thread
///     against its own GRContext, which is the only context that ever
///     touches GPU objects. SKPicture is an immutable op list: replaying
///     it on another thread than it was recorded on is safe.
/// </summary>
public sealed class PublishedFrame : IDisposable
{
    /// <summary>Monotonic per-canvas frame sequence.</summary>
    public long Version { get; }

    /// <summary>Root page picture (document space, scroll excluded).</summary>
    public SKPicture? RootPicture { get; }
    public SKSize RootSize { get; }

    /// <summary>Nested frame views: picture per frame box, in paint order.</summary>
    public IReadOnlyList<FrameLayer> Frames { get; }

    /// <summary>Fixed-position layer, replayed outside the scroll transform.
    /// The engine records it because fixed boxes must not move with the
    /// page scroll; the UI blits it at viewport coordinates.</summary>
    public SKPicture? FixedPicture { get; }
    public SKSize FixedSize { get; }

    /// <summary>Document-space extent of scrollable content (logical px).</summary>
    public SKSize DocumentExtent { get; }

    /// <summary>Scrollbar visibility the engine solved for this frame.</summary>
    public bool ShowVerticalScrollbar { get; }
    public bool ShowHorizontalScrollbar { get; }

    /// <summary>Scroll containers (overflow boxes) the wheel can target:
    /// document-space viewport rect plus scroll range. Read by the UI to
    /// decide wheel routing without walking the box tree.</summary>
    public IReadOnlyList<ScrollContainerInfo> ScrollContainers { get; }

    /// <summary>Document version the box tree was built from. Guards stale
    /// hit-test results after navigation swapped the document out.</summary>
    public DomDocument Document { get; }

    /// <summary>Which engine layout built this frame. Two frames from the
    /// same generation share box identity, which the hit-test data relies
    /// on when it hands LayoutBox references back to the engine.</summary>
    public LayoutBox RootBox { get; }

    /// <summary>Hover/active/blink state baked into the pictures.</summary>
    public DomElement? HoveredElement { get; }
    public bool BlinkVisible { get; }

    /// <summary>Engine-resolved focus for native-control borders.</summary>
    public DomElement? FocusedElement { get; }
    public bool ShowFocusOutline { get; }

    /// <summary>Document title at publish time (cheap for the shell).</summary>
    public string Title { get; }

    private PublishedFrame(
        long version,
        SKPicture? rootPicture, SKSize rootSize,
        IReadOnlyList<FrameLayer> frames,
        SKPicture? fixedPicture, SKSize fixedSize,
        SKSize documentExtent,
        bool showVerticalScrollbar, bool showHorizontalScrollbar,
        IReadOnlyList<ScrollContainerInfo> scrollContainers,
        DomDocument document, LayoutBox rootBox,
        DomElement? hoveredElement, bool blinkVisible,
        DomElement? focusedElement, bool showFocusOutline,
        string title)
    {
        Version = version;
        RootPicture = rootPicture;
        RootSize = rootSize;
        Frames = frames;
        FixedPicture = fixedPicture;
        FixedSize = fixedSize;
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
        Title = title;
    }

    public void Dispose()
    {
        RootPicture?.Dispose();
        FixedPicture?.Dispose();
        foreach (var frame in Frames)
            frame.Picture?.Dispose();
    }

    /// <summary>A nested frame/iframe layer inside the page.</summary>
    public sealed record FrameLayer(
        LayoutBox Box,
        SKPicture Picture,
        SKSize PictureSize,
        float ScrollX,
        float ScrollY,
        bool ScrollingEnabled)
    {
        public void Dispose() => Picture?.Dispose();
    }

    /// <summary>One wheel-scrollable overflow box, pre-resolved.</summary>
    public readonly record struct ScrollContainerInfo(
        SKRect ViewportRect,         // document-space padding rect
        float MaxScrollX,
        float MaxScrollY,
        bool HasVerticalScrollbar,
        bool HasHorizontalScrollbar);

    /// <summary>Builder used by the engine thread; Publish() hands the
    /// finished frame over. All inputs must already be engine-owned.</summary>
    public sealed class Builder
    {
        private readonly long _version;
        private SKPicture? _rootPicture;
        private SKSize _rootSize;
        private readonly List<FrameLayer> _frames = new();
        private SKPicture? _fixedPicture;
        private SKSize _fixedSize;
        private SKSize _documentExtent;
        private bool _showVertical, _showHorizontal;
        private readonly List<ScrollContainerInfo> _scrollContainers = new();
        private DomDocument? _document;
        private LayoutBox? _rootBox;
        private DomElement? _hovered;
        private bool _blinkVisible = true;
        private DomElement? _focused;
        private bool _showFocusOutline;
        private string _title = "";

        public Builder(long version) => _version = version;

        public void SetRoot(SKPicture? picture, SKSize size)
        {
            _rootPicture = picture;
            _rootSize = size;
        }

        public void AddFrame(FrameLayer layer) => _frames.Add(layer);

        public void SetFixed(SKPicture? picture, SKSize size)
        {
            _fixedPicture = picture;
            _fixedSize = size;
        }

        public void SetDocumentExtent(SKSize extent) => _documentExtent = extent;

        public void SetScrollbars(bool vertical, bool horizontal)
        {
            _showVertical = vertical;
            _showHorizontal = horizontal;
        }

        public void AddScrollContainer(ScrollContainerInfo info) => _scrollContainers.Add(info);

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

        /// <summary>Builds the immutable frame. Ownership of every Skia
        /// object passes to the frame. Returns null when the engine has no
        /// renderable state yet (no document).</summary>
        public PublishedFrame? Build() =>
            _document == null || _rootBox == null
                ? null
                : new PublishedFrame(
                    _version,
                    _rootPicture, _rootSize,
                    _frames.ToArray(),
                    _fixedPicture, _fixedSize,
                    _documentExtent,
                    _showVertical, _showHorizontal,
                    _scrollContainers.ToArray(),
                    _document, _rootBox,
                    _hovered, _blinkVisible,
                    _focused, _showFocusOutline,
                    _title);
    }
}
