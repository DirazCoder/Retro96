namespace Retro96;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Forms;
using Retro96.Engine.Js;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;
using Retro96.Engine.Render;
using Retro96.Engine.Vbs;
using Retro96.Plugins;
using JsValue = Retro96.Engine.Js.JsValue;
using LayoutEngineApi = Retro96.Engine.Layout.LayoutEngine;

/// <summary>
/// Rendering surface + input.  Clicks dispatch on mouse-UP (browser
/// style); Enter/Tab/arrows claimed via IsInputKey so KeyDown fires;
/// double-click selects a word; text fields support a caret, drag
/// selection and Ctrl+A/C/V/X; buttons get a Win95 press-in bevel while
/// held; overflow wheel capture activates after a two-second hover; releasing
/// the mouse OFF a pressed button cancels activation (browser behaviour).
/// </summary>
public partial class BrowserCanvas : SKGLControl, IVbsScriptHost
{
    private DomDocument? _document;
    private LayoutBox? _rootBox;
    private JsInterpreter? _jsInterpreter;
    private readonly ConditionalWeakTable<DomDocument, VbsPageState> _vbsSessions = new();

    // The most recently constructed canvas acts as the marquee-event host
    // (one browser shell per process; the era's single-window model).
    private static BrowserCanvas? _activeCanvas;

    static BrowserCanvas()
    {
        // Marquee events (checklist §11: onstart / onbounce / onfinish) fire
        // from the renderer's animation state machine through the page's
        // script interpreter. Queue them so handlers cannot mutate layout
        // while a Skia paint pass is traversing the display tree.
        Renderer.MarqueeEventHook = (element, eventName) =>
        {
            try
            {
                var canvas = _activeCanvas;
                if (canvas == null || canvas.IsDisposed)
                    return;
                canvas.RunOnEngine(() =>
                {
                    if (canvas.IsDisposed || canvas._jsInterpreter is not { } interp ||
                        !ReferenceEquals(element.OwnerDocument(), canvas._document))
                        return;
                    try { interp.FireEvent(element, eventName); }
                    catch (Exception ex)
                    {
                        Retro96.DebugLog.WriteException("BrowserCanvas.MarqueeEvent", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                Retro96.DebugLog.WriteException("BrowserCanvas.MarqueeEventQueue", ex);
            }
        };
    }
    private ImageCache? _imageCache;
    private ImageCache? _imageEventSource;
    private FontCache? _fontCache;
    private ResourceLoader? _resourceLoader;

    // Top-level scrolling is drawn by Skia on the same GPU surface as the page.
    // The WinForms scrollbar controls were a CPU/GDI child window and were also
    // a source of handle tearing/glitching while the GL surface was repainting.
    private const float TopScrollbarExtent = 16f;
    private bool _showVerticalScrollbar;
    private bool _showHorizontalScrollbar;
    // Visibility is decided only when layout/viewport geometry is dirty.
    // A repaint after a committed zoom must not re-solve the two-axis
    // scrollbar dependency from the same layout and flip H on/off.
    private bool _scrollbarVisibilityDirty = true;
    private enum TopScrollbarAxis { Vertical, Horizontal }
    private TopScrollbarAxis? _topScrollbarDragAxis;
    private float _topScrollbarGrabOffset;

    // Display lists retain vector commands for invalidation and fallback; GPU
    // tiles rasterized from them are reused across frames and scroll transforms.
    private const int TileSize = 512;
    // Tiles kept beyond the visible ones, so that scrolling back is free.
    private const int TileMargin = 2;

    // The engine discards tiles while the UI draws them, so the map is
    // concurrent and the textures are released through GpuRetire.
    private sealed class RasterizedDisplayList(float zoom, IntPtr context) : IDisposable
    {
        public float Zoom { get; } = zoom;
        public System.Collections.Concurrent.ConcurrentDictionary<(int Column, int Row), SKImage> Tiles { get; } = new();

        public void Retire((int Column, int Row) key)
        {
            if (Tiles.TryRemove(key, out var stale))
                GpuRetire.Add(context, stale);
        }

        public void Discard(IReadOnlyList<RectangleF> areas)
        {
            float side = TileSize / Zoom;
            foreach (var key in Tiles.Keys.ToList())
            {
                var bounds = new RectangleF(key.Column * side, key.Row * side, side, side);
                if (!areas.Any(bounds.IntersectsWith)) continue;
                Retire(key);
            }
        }

        public void Dispose()
        {
            foreach (var key in Tiles.Keys)
                Retire(key);
        }
    }

    private SKPicture? _rootDisplayList;
    private RasterizedDisplayList? _rootRasterizedDisplayList;
    // UI-side: the page the root tiles were last painted for.
    private DomDocument? _tiledDocument;
    private SizeF _rootDisplayListSize;
    private readonly Dictionary<FrameView, SKPicture> _frameDisplayLists = new();
    private readonly Dictionary<FrameView, RasterizedDisplayList> _frameRasterizedDisplayLists = new();
    private readonly Dictionary<FrameView, SizeF> _frameDisplayListSizes = new();
    private readonly List<LayoutBox> _rootFixedBoxes = new();
    private bool _rootFixedBoxesCached;
    private readonly Dictionary<LayoutBox, List<LayoutBox>> _overlayBoxes = new();
    private readonly UiTimer _imageRepaintTimer = new() { Interval = 100 };
    private readonly HashSet<string> _arrivedImages = new(StringComparer.Ordinal);
    private readonly Dictionary<FrameView, List<LayoutBox>> _frameFixedBoxes = new();
    private readonly List<LayoutBox> _rootDynamicEmbeds = new();
    private bool _rootDynamicEmbedsCached;
    private readonly List<LayoutBox> _rootAnimatedSubtrees = new();
    private bool _rootAnimatedSubtreesCached;
    private readonly List<LayoutBox> _rootAnimatedImages = new();
    private bool _rootAnimatedImagesCached;
    private readonly Dictionary<FrameView, List<LayoutBox>> _frameDynamicEmbeds = new();
    private readonly Dictionary<FrameView, List<LayoutBox>> _frameAnimatedSubtrees = new();
    private readonly Dictionary<FrameView, List<LayoutBox>> _frameAnimatedImages = new();
    // Areas the next published frame changes. Dropping tiles before that
    // frame is painted would refill them from the old picture for good.
    private readonly List<RectangleF> _staleTileAreas = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<(long Version, RectangleF[] Areas)>
        _tileDiscards = new();
    private bool _displayListsDirty = true;
    private bool _documentContentExtentDirty = true;
    private Renderer? _animationRenderer;
    // Transitional: per-frame-view tile caches used to be keyed by FrameView;
    // frame layers arrive per publish now, so this is a single reuse slot
    // until the per-box raster cache lands with the engine thread.
    // One tile cache per frame, valid only for the picture it was cut from.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        LayoutBox, (SharedPicture Source, RasterizedDisplayList? Tiles)> _frameTiles = new();
    // Engine-side: a frame's picture including its nested frames, reused while
    // the key matches so animation ticks don't throw the tiles away.
    private readonly Dictionary<FrameView, (List<object> Key, SharedPicture Picture)> _composedFrames = new();

    // ── published-frame protocol (engine → UI) ───────────────────────
    // The UI thread paints ONLY from the last published frame; it never
    // reads _document/_rootBox or the display-list caches. Until the engine
    // moves onto its own thread (step 3), PublishFrame() runs on the UI
    // thread too, but the protocol is identical to the threaded one:
    // build a frame, publish atomically, UI retains/releases.
    private readonly FramePublisher _publisher = new();
    private long _frameVersion;
    // True once the current display-list state has been captured into a
    // frame; cleared by anything that invalidates the display lists so the
    // next paint-visible point republishes.
    // Going stale for any reason drops the recorded scroll box contents, so a
    // new invalidation path can't leave old content on screen. Wheel scrolling
    // writes the field directly to keep them.
    private bool _framePublishedForCurrentLists
    {
        get => _framePublished;
        set
        {
            if (!value) _boxContentVersion++;
            _framePublished = value;
        }
    }
    private bool _framePublished;
    private int _boxContentVersion;

    // Engine thread only.
    private readonly Dictionary<LayoutBox, Renderer.ScrollContent> _scrollContents = new();
    private int _scrollContentsVersion;
    // UI→engine scroll hand-off with version guards (see ScrollSync). The
    // UI scrolls the last frame immediately and posts the offset; the
    // publisher adopts it so the next frame carries it.
    private readonly ScrollSync _scrollSync = new();
    // Where engine work runs. Inline by default (headless tests,
    // single-threaded ordering). The shell installs the EngineThread
    // dispatcher after the handle exists — that flips every RunOnEngine
    // call site onto the engine thread without rewriting them.
    private Engine.Threading.EngineDispatcher _engineDispatcher =
        Engine.Threading.EngineDispatcher.Inline;
    private Engine.Threading.EngineThread? _engineThread;

    /// <summary>Installs the real engine thread. Called once by the shell
    /// (Form1) when the tab is created. After this, everything routed
    /// through RunOnEngine executes on the engine thread.</summary>
    public void AttachEngineThread(Engine.Threading.EngineThread engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (!ReferenceEquals(_engineDispatcher, Engine.Threading.EngineDispatcher.Inline))
            return;   // already attached; the first engine wins
        _engineThread = engine;
        _engineDispatcher = Engine.Threading.EngineDispatcher.ForEngine(engine);
    }

    /// <summary>Runs work on the engine thread (inline in headless mode).
    /// The ONLY routing point for engine work; keep every new engine-side
    /// entry going through this so the flip stays total. Engine batches end
    /// with a publish when the frame went stale, so the UI always has a
    /// frame consistent with the engine state that produced it.</summary>
    internal bool RunOnEngine(Action work)
    {
        if (IsDisposed) return false;
        return _engineDispatcher.Run(() =>
        {
            // Claim the batch before work() runs, so nested calls see it and
            // leave publishing to the outermost one.
            if (Environment.CurrentManagedThreadId == _engineBatchOwnerThread)
            {
                work();
                return;
            }
            _engineBatchOwnerThread = Environment.CurrentManagedThreadId;
            try
            {
                long versionBefore = _publisher.CurrentVersion;
                work();
                // Moves and partial repaints only drop the cached page, so
                // that counts as stale too.
                if (FrameIsStale && PublishIsDue())
                    PublishFrame();
                // A repaint requested during work() can run before the publish
                // above and draw the old frame, so every new frame asks again.
                if (_publisher.CurrentVersion != versionBefore ||
                    (!FrameIsStale && _publishNeedsInvalidate))
                {
                    _publishNeedsInvalidate = false;
                    InvalidateFromEngine();
                }
            }
            finally
            {
                _engineBatchOwnerThread = -1;
            }
        });
    }

    private int _engineBatchOwnerThread = -1;

    private bool FrameIsStale => !_framePublishedForCurrentLists || _rootDisplayList == null;

    private const double MinPublishIntervalMs = 16;
    private long _lastPublishStarted;
    private long _lastPublishEnded;
    private double _lastPublishCostMs;
    private const double MaxPublishRestMs = 50;
    private System.Threading.Timer? _deferredPublish;

    // Publishing every batch floods the UI with paints, which starves its
    // WM_TIMER messages, and makes queued batches wait behind page re-records.
    private bool PublishIsDue()
    {
        if (_engineThread == null) return true;
        // Also leave the engine as long free as the last publish took, so
        // slow pages can't fill every interval with re-recording.
        double waitMs = Math.Max(
            MinPublishIntervalMs -
                System.Diagnostics.Stopwatch.GetElapsedTime(_lastPublishStarted).TotalMilliseconds,
            _lastPublishCostMs -
                System.Diagnostics.Stopwatch.GetElapsedTime(_lastPublishEnded).TotalMilliseconds);
        if (waitMs <= 0) return true;

        // An empty batch picks up the stale frame if nothing else runs first.
        _deferredPublish ??= new System.Threading.Timer(_ => RunOnEngine(static () => { }));
        _deferredPublish.Change((int)Math.Ceiling(waitMs),
            System.Threading.Timeout.Infinite);
        return false;
    }
    private volatile bool _publishNeedsInvalidate;

    // A WinForms timer ticks on the thread that starts it. The engine thread
    // has no message loop, so a timer started there never fires.
    private sealed class UiTimer : Timer
    {
        public Control? Owner;

        public override bool Enabled
        {
            get => base.Enabled;
            set => OnOwnerThread(() => base.Enabled = value);
        }

        public void SetInterval(int milliseconds) =>
            OnOwnerThread(() => Interval = milliseconds);

        private void OnOwnerThread(Action change)
        {
            if (Owner is not { InvokeRequired: true }) { change(); return; }
            try { Owner.BeginInvoke(change); }
            catch (InvalidOperationException) { /* handle torn down under us */ }
        }
    }

    /// <summary>Invalidate callable from the engine thread: marshals to the
    /// UI thread via BeginInvoke; direct when already there.</summary>
    private void InvalidateFromEngine()
    {
        if (IsDisposed) return;
        if (!InvokeRequired) { Invalidate(); return; }
        if (!IsHandleCreated) return;
        try { BeginInvoke(Invalidate); }
        catch (InvalidOperationException) { /* handle torn down under us */ }
    }

    private volatile bool _captureRequested;

    // Mouse capture belongs to the UI thread: read from the engine thread,
    // Control.Capture is always false and every drag is ignored.
    private new bool Capture
    {
        get => InvokeRequired ? _captureRequested : base.Capture;
        set
        {
            _captureRequested = value;
            if (!InvokeRequired) { base.Capture = value; return; }
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                // The button may be up by the time this runs; capturing then
                // would swallow the next click elsewhere in the window.
                BeginInvoke(() => base.Capture = value && MouseButtons != MouseButtons.None);
            }
            catch (InvalidOperationException) { /* handle torn down under us */ }
        }
    }

    private void SetCaptureFromBatch(bool capture) => Capture = capture;

    // The same per-thread problem, for the other input state that engine
    // batches use. The UI handlers snapshot the modifiers before posting.
    private volatile Keys _inputModifiers;

    private new Keys ModifierKeys => InvokeRequired ? _inputModifiers : Control.ModifierKeys;

    private new Cursor Cursor
    {
        get => base.Cursor;
        set
        {
            if (!InvokeRequired) { base.Cursor = value; return; }
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(() => base.Cursor = value); }
            catch (InvalidOperationException) { /* handle torn down under us */ }
        }
    }

    private new void Focus()
    {
        if (!InvokeRequired) { base.Focus(); return; }
        if (!IsHandleCreated || IsDisposed) return;
        try { BeginInvoke(() => base.Focus()); }
        catch (InvalidOperationException) { /* handle torn down under us */ }
    }

    /// <summary>Invalidate usable INSIDE engine batches: same-thread calls
    /// invalidate directly (the UI thread); engine-thread calls coalesce to
    /// one marshalled invalidate at batch end (RunOnEngine).</summary>
    private void InvalidateFromBatch()
    {
        if (InvokeRequired)
        {
            _publishNeedsInvalidate = true;
            return;
        }
        Invalidate();
    }

    /// <summary>Public wrapper so the shell (Form1) can post engine
    /// batches (the navigation tail) through the same ordering point.</summary>
    public bool RunEngineWork(Action work) => RunOnEngine(work);

    /// <summary>Cooperative stop: cancels the page's scripts and shuts the
    /// engine thread down. Call from tab close / navigation teardown.</summary>
    public void ShutdownEngine()
    {
        _jsInterpreter?.RequestCancel();
        foreach (var view in _frames.Values)
            view.Interpreter?.RequestCancel();
        _engineThread?.Dispose();
        _engineThread = null;
        _engineDispatcher = Engine.Threading.EngineDispatcher.Inline;
        _publisher.Reset();
        _scrollSync.Reset();
    }

    // ── compositor (RETRO96_COMPOSITE_LAYERS, default on) ────────────
    // One persistent cache per canvas: chunks survive across frames and
    // navigations reset them wholesale.
    private CompositedPageCache? _rootCompositor;
    private Renderer? _compositorRenderer;
    private long _paintFrameCount;
    private bool CompositorEnabled => CompositorFlags.Enabled;
    private SizeF _documentContentExtent = SizeF.Empty;
    private PointF _scrollOffset = PointF.Empty;

    // Kept only as non-visual compatibility objects for existing code paths.
    // They are never added to the control tree, so they cannot participate in
    // painting or steal frames from the GPU surface.
    private readonly VScrollBar _vScroll = new();
    private readonly HScrollBar _hScroll = new();

    // <marquee>/<blink> and animated GIFs stay on the GPU fast path: cached
    // display lists are preserved and only animated content is replayed. The cadence
    // follows the refresh rate of the display hosting this control rather than
    // being hard-coded to 60 Hz. WinForms timers are only a scheduling hint, and
    // presentation does not wait for VSync.
    private readonly UiTimer _animationTimer = new() { Interval = 16 };
    private double _animationFramePeriodMs = 1000.0 / 60.0;
    private long _animationNextDueTicks;
    private int _animationRefreshRate = 60;
    private string _animationDisplayDevice = string.Empty;
    private bool _vsyncConfigured;
    private readonly UiTimer _blinkTimer = new() { Interval = 500 };
    // 10 ms is the WinForms minimum and fires every system tick; 16 or 17 rounds up to two ticks.
    private readonly UiTimer _jsTimer = new() { Interval = 10 };
    private readonly UiTimer _resizeReflowTimer = new() { Interval = 150 };
    // Runs while a Ctrl+wheel/pinch gesture is still producing zoom changes.
    private readonly UiTimer _zoomRasterTimer = new() { Interval = 150 };
    private int _zoomWheelDelta;
    // Zoom the cached page was recorded at. Renderer.DeviceScale can't stand in
    // for it, because every paint overwrites that.
    private float _recordedZoom = 1f;
    private readonly List<ToolStripDropDown> _contextMenus = new();

    private const int DeviceCapsVRefresh = 116;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDeviceCaps(IntPtr hDC, int index);

    private bool _blinkVisible = true;
    private DomElement? _lastHoveredElement;
    private FrameView? _lastHoveredFrame;
    // A wheel gesture that began on the page keeps scrolling the page when a
    // scroll box slides under the pointer.
    private const long PageWheelGestureGapMs = 250;
    private long _lastPageWheelAt = long.MinValue / 2;

    // Focused text field only: editable <input> or <textarea>.
    // Other form controls never enter this text-editing focus mode.
    private DomElement? _focusedInput;
    // Owning frame of the focused editable field. Null means the top-level page.
    private FrameView? _focusedInputFrame;
    private FrameView? _keyboardFocusFrame;
    private bool _hasKeyboardFocusContext;

    // Value snapshot at focus time — drives the onchange-on-blur contract.
    private string? _fieldValueAtFocus;

    // In-field editing: caret + selection (character indices into the field text)
    private int _fieldCaret;
    private int _fieldSelAnchor;
    private bool _fieldDragging;
    private float _fieldScrollXValue;
    private float _fieldScrollX
    {
        get => _fieldScrollXValue;
        set
        {
            if (_fieldScrollXValue == value) return;
            _fieldScrollXValue = value;
            RefreshFocusedTextareaPicture();
        }
    }
    // Last pointer position for an active field drag, kept in the field's
    // logical coordinate space.  This lets a drag keep selecting when the
    // pointer reaches the edge of a horizontally scrollable input instead of
    // clamping the caret at the last visible character forever.
    private float _fieldDragPointerX;
    private float _fieldDragPointerY;
    private FrameView? _fieldDragPointerFrame;
    private readonly UiTimer _fieldDragAutoScrollTimer = new() { Interval = 30 };
    private readonly UiTimer _selectionAutoScrollTimer = new() { Interval = 30 };
    // Find navigation may target a horizontal position inside an unfocused
    // single-line control. Keep that view per element so the highlight remains
    // attached while the control is horizontally scrolled or clipped.
    private readonly Dictionary<DomElement, float> _fieldFindScrollXs = new();
    // Once the user explicitly clicks back into a field after Find has moved its
    // internal viewport, that manual/focus action owns the viewport.  Background
    // Find refreshes must not immediately force the old match back into view.
    private readonly HashSet<DomElement> _findFieldViewportUserOverrides = new();
    private int _textareaScrollLineValue;
    private int _textareaScrollLine
    {
        get => _textareaScrollLineValue;
        set
        {
            if (_textareaScrollLineValue == value) return;
            _textareaScrollLineValue = value;
            RefreshFocusedTextareaPicture();
        }
    }
    // Textarea scrolling belongs to the DOM control, not to focus. Keep it
    // here so blur/unfocus can repaint the field at the same viewport without
    // showing the editing scrollbar.
    private readonly Dictionary<DomElement, int> _textareaScrollLines = new();
    private readonly Dictionary<DomElement, float> _textareaScrollXs = new();
    private bool _textareaScrollbarDragging;
    private FrameView? _textareaScrollbarDragFrame;
    private float _textareaScrollbarGrabOffset;
    private bool _textareaHorizontalScrollbarDragging;
    private FrameView? _textareaHorizontalScrollbarDragFrame;
    private float _textareaHorizontalScrollbarGrabOffset;

    // Multiple-select listboxes have a real in-control vertical scrollbar.
    // Keep the DOM control's scroll position separate from the page scroll.
    private readonly Dictionary<DomElement, int> _selectScrollOffsets = new();
    private bool _selectScrollbarDragging;
    private DomElement? _selectScrollbarDragSelect;
    private FrameView? _selectScrollbarDragFrame;
    private float _selectScrollbarGrabOffset;

    // Pressed button (Win95 bevel animation)
    private DomElement? _pressedControl;
    private FrameView? _pressedControlFrame;

    // Page text selection
    private LayoutBox? _selAnchor, _selFocus;
    // Character offsets inside the anchor/focus text runs.  Selection state is
    // expressed in text coordinates rather than whole layout boxes so partial
    // word/line selections do not paint the surrounding whitespace or padding.
    private int _selAnchorOffset, _selFocusOffset;
    private FrameView? _selectionFrame;
    private LayoutBox? _pendingSelectionAnchor;
    private int _pendingSelectionAnchorOffset;
    private FrameView? _pendingSelectionFrame;
    private System.Drawing.Point _selStart;
    // Ctrl+A page selection is a document-wide visual selection rather than
    // just an endpoint range.  Keeping this explicit lets form controls and
    // every table/text fragment participate without abusing a pair of text
    // boxes that cannot represent replaced controls.
    private bool _selectAllPage;
    private bool _selecting;
    private bool _dragMoved;
    private bool _suppressNextMouseUp;
    // A drag moves the selection on the engine thread while the UI paints it.
    private readonly object _selectionLock = new();
    private DomElement? _selectionSemanticScope;
    private FrameView? _selectionSemanticScopeFrame;
    // Layout boxes do not change until a relayout swaps the root tree. Cache the
    // source-order selectable boxes so mouse selection and painting do not rebuild
    // a full-page list on every pointer event.
    private LayoutBox? _selectionRangeCacheRoot;
    private List<LayoutBox>? _selectionRangeCache;
    private LayoutBox? _lastTextClickBox;
    // Layout boxes are rebuilt when hover/active CSS is resolved. Do not use
    // the box reference itself to recognize a double/triple click; keep the
    // stable DOM element and frame identity instead.
    private DomElement? _lastTextClickElement;
    private FrameView? _lastTextClickFrame;
    private System.Drawing.Point _lastTextClickPoint;
    private long _lastTextClickTicks;
    private int _textClickCount;

    // Editable-field click tracking is separate from page-text selection.
    // A custom canvas does not get native TextBox selection semantics, so we
    // reproduce the familiar double-click word / triple-click all behaviour
    // here for both <input> and <textarea>.
    private DomElement? _lastFieldClickElement;
    private FrameView? _lastFieldClickFrame;
    private System.Drawing.Point _lastFieldClickPoint;
    private long _lastFieldClickTicks;
    private int _fieldClickCount;

    private DomElement? _contextElement;
    private ToolStripDropDown? _openSelectMenu;

    // In-page find state is backed by rendered text runs rather than just
    // Element.InnerText. This avoids duplicate matches on nested containers
    // and lets the active occurrence be highlighted precisely even when the
    // layout engine has split a line into several text boxes.
    private string _findText = string.Empty;
    private bool _findCaseSensitive;
    private bool _findWrap = true;
    private readonly List<FindMatch> _findMatches = new();
    private const int MaxFindAdvanceCacheEntries = 16_384;
    private const int MaxFindAdvanceCacheBoxes = 4_096;
    private readonly Dictionary<LayoutBox, FindAdvanceCache> _findAdvanceCache = new();
    private int _findAdvanceCacheEntryCount;
    private int _findIndex = -1;

    // Layout zoom (buttons/menu/plugins) changes the CSS viewport and reflows
    // the document. Gesture zoom (Ctrl+wheel) is a temporary pointer-anchored
    // visual transform and never changes the committed control zoom.
    private float _layoutZoom = 1f;
    private float _gestureZoom = 1f;
    // Gesture zoom is a viewport transform, not document scrolling. These
    // offsets are retained for compatibility with the paint path, but gesture
    // zoom now keeps them at zero and uses the normal document scroll offset.
    private float _gesturePanX;
    private float _gesturePanY;
    private System.Drawing.Point _lastGesturePoint;
    // After an anchored zoom, the first pointer move should be paint-only.
    // Legacy :hover scripts/CSS can otherwise enqueue a second layout in the
    // same message-loop turn as the zoom reflow, making the page appear to
    // jump only when the cursor moves.
    private bool _skipHoverRelayoutOnceAfterZoom;
    private long _zoomInteractionStabilizeUntilTicks;
    private bool IsZoomInteractionStabilizing => Environment.TickCount64 < _zoomInteractionStabilizeUntilTicks;
    private bool IsGestureZoomActive => Math.Abs(_gestureZoom - 1f) > 0.0005f;
    private float EffectiveZoom => Math.Clamp(_layoutZoom * _gestureZoom, 0.25f, 4f);

    private DomElement? _embeddedMidiElement;
    private string _embeddedMidiLabel = "MIDI";
    private bool _embeddedMidiPlaying;
    private bool _embeddedMidiLoop;
    private int _embeddedMidiVolume = 100;
    private RectangleF _embeddedMidiRect;
    private string? _embeddedMidiPressedAction;
    private bool _embeddedMidiVolumeDragging;
    private DomElement? _focusedEmbeddedElement;
    private DomElement? _pressedEmbeddedElement;

    // Internal callbacks are fields rather than Control properties so WinForms
    // designer serialization never tries to persist delegates from the host.
    internal Func<DomElement, LayoutBox, bool, Bitmap?>? EmbeddedFrameResolver;
    internal Func<SKCanvas, DomElement, LayoutBox, bool, bool>? EmbeddedCanvasResolver;
    internal Action<DomElement, EmbeddedInputEvent>? EmbeddedInputDispatcher;
    internal Func<DomElement, (string ScriptName, IReadOnlyList<string> Methods)?>? EmbeddedScriptInfoResolver;
    internal Func<DomElement, string, IReadOnlyList<Retro96.Plugins.JsValue>, Task<Retro96.Plugins.JsValue>>? EmbeddedScriptCall;

    private readonly Dictionary<LayoutBox, FrameView> _frames = new();
    private readonly Dictionary<DomElement, int> _selectRangeAnchors = new();
    private LayoutBox? _focusedFrame;
    private bool _showBoxOutlines;
    private bool _keyboardFocusOutlineVisible;

    private void SetKeyboardFocusOutlineVisible(bool visible)
    {
        if (_keyboardFocusOutlineVisible == visible)
            return;

        _keyboardFocusOutlineVisible = visible;
        InvalidateDisplayLists();
        Invalidate();
    }

    // Legacy frame/iframe scrollbars are painted inside the frame itself.
    // WinForms scrollbars are reserved for the top-level page, so frame
    // scrollbars need their own hit-testing and thumb-drag state.
    private enum FrameScrollbarAxis { Vertical, Horizontal }
    private LayoutBox? _frameScrollbarDragBox;
    private FrameView? _frameScrollbarDragView;
    private FrameScrollbarAxis _frameScrollbarDragAxis;
    private float _frameScrollbarDragStartPointer;
    private float _frameScrollbarDragStartScroll;
    private bool _frameScrollbarMouseDownHandled;

    // Cached content flags (one DOM pass per render instead of three).
    private bool _hasAnimatedImages;
    private bool _hasBlink;
    private bool _hasMarquee;

    // Last viewport the layout tree was actually built at — skips
    // redundant rebuilds when the resize debounce fires with no change.
    private int _lastLayoutWidth = -1;
    private int _lastLayoutHeight = -1;

    // Status-bar text dedupe (stop event spam 20×/sec + every mouse move).
    private string _lastStatus = "";
    // What the bar shows away from links, and what a link's "return true" asked for.
    private string _pageStatus = "";
    private string _linkStatus = "";
    private DomElement? _linkStatusElement;
    private readonly ConditionalWeakTable<JsInterpreter, string> _seenStatus = new();

    // Textarea line-break cache — the blink timer repaints every 500 ms
    // and caret moves re-query; re-breaking a 4 KB textarea each time
    // was measurable.
    private string? _taCacheText;
    private Font? _taCacheFont;
    private float _taCacheWidth;
    private bool _taCacheWrapOff;
    private List<(int Start, int End)>? _taCacheLines;

    // Skia screen composer; presentation stays on the SKControl canvas.

    private sealed class ControlDefault
    {
        public string? Value;
        public bool Checked;
        public string? TextAreaText;
        public List<DomElement> SelectedOptions = new();
    }
    private readonly Dictionary<DomElement, ControlDefault> _controlDefaults = new();

    public event Action<string>? NavigateRequested;
    public event Action<string>? StatusChanged;
    public event Action<float>? ZoomChanged;
    public event Action<int, int>? FindChanged;
    public event Action? BackRequested;
    public event Action? ForwardRequested;
    public event Action? ReloadRequested;
    public event Action<FrameView>? FrameReloadRequested;
    // Returns an error message, or an empty string once applied.
    public Func<FrameView, string, Task<string>>? FrameSourceApplier;

    public Task<string> ApplyFrameSourceAsync(FrameView view, string markup) =>
        FrameSourceApplier?.Invoke(view, markup) ?? Task.FromResult("Frame editing is not available.");

    public IEnumerable<(string Label, FrameView View)> ListFrames()
    {
        var pending = new Stack<(string Prefix, FrameView View)>(
            _frames.Values.Reverse().Select(v => ("", v)));
        int number = 0;
        while (pending.Count > 0)
        {
            var (prefix, view) = pending.Pop();
            number++;
            string label = prefix + (view.Name.Length > 0 ? view.Name : $"frame {number}");
            yield return (label, view);
            foreach (var (_, child) in Enumerable.Reverse(view.ChildFrames))
                pending.Push((label + " / ", child));
        }
    }
    public event Action? PageChanged;
    public event Action<System.Windows.Forms.ContextMenuStrip, Retro96.Plugins.ContextMenuContext>? PluginContextMenuRequested;
    public event Action<string>? EmbeddedMidiControlRequested;
    public event Action<string>? ExternalProtocolRequested;

    public LayoutBox? RootBox => _rootBox;
    public DomDocument? PageDocument => _document;
    public int FindMatchCount => _findMatches.Count;
    public int FindCurrentIndex => _findIndex >= 0 && _findIndex < _findMatches.Count ? _findIndex + 1 : 0;
    public bool ShowBoxOutlines => _showBoxOutlines;
    public ResourceLoader? ResourceLoader => _resourceLoader;

    public enum FrameScrollMode { Auto, Yes, No }

    private readonly record struct FindMatchSegment(
        FrameView? Frame,
        LayoutBox Box,
        int Start,
        int Length,
        DomElement? SourceElement = null);

    private readonly record struct FindMatch(
        FrameView? Frame,
        LayoutBox Box,
        int Start,
        int Length,
        DomElement? SourceElement = null,
        IReadOnlyList<FindMatchSegment>? Segments = null);

    private sealed class FindAdvanceCache
    {
        public FindAdvanceCache(
            string text,
            ComputedStyle style,
            Font font,
            float letterSpacing,
            float wordSpacing,
            TextTransform textTransform)
        {
            Text = text;
            Style = style;
            Font = font;
            LetterSpacing = letterSpacing;
            WordSpacing = wordSpacing;
            TextTransform = textTransform;
        }

        public string Text { get; }
        public ComputedStyle Style { get; }
        public Font Font { get; }
        public float LetterSpacing { get; }
        public float WordSpacing { get; }
        public TextTransform TextTransform { get; }
        public Dictionary<int, float> PrefixAdvances { get; } = new();
    }

    public sealed class FrameView
    {
        public required DomDocument Document;
        public required LayoutBox RootBox;
        public Retro96.Engine.NavigationHistory History { get; } = new();
        public SizeF ContentSize = SizeF.Empty;
        public PointF Scroll = PointF.Empty;
        public string Name = "";
        public string Url = "";
        public FrameScrollMode ScrollMode = FrameScrollMode.Auto;
        public bool ScrollingEnabled = true;
        public bool FrameBorder = true;
        /// <summary>Bumped per navigation so a slower, older load is discarded.</summary>
        public long LoadSequence;
        public bool NoResize;
        public int MarginWidth = -1;
        public int MarginHeight = -1;

        /// <summary>
        /// Per-frame JS interpreter (frames carry their own scripting
        /// context — timers scheduled by frame scripts are driven by the
        /// canvas's JS timer tick alongside the page's own interpreter).
        /// </summary>
        public Retro96.Engine.Js.JsInterpreter? Interpreter;
        public JsObject? TopWindowObject;
        public JsObject? ParentWindowObject;

        /// <summary>
        /// Frames/iframes nested INSIDE this frame's document. Their boxes
        /// live in this frame's own coordinate space and are composed directly
        /// into the active GPU canvas, avoiding page-level bitmap staging.
        /// </summary>
        public List<(LayoutBox Box, FrameView View)> ChildFrames = new();
    }

    public BrowserCanvas()
    {
        _activeCanvas = this;
        TabStop = true;

        // Top-level scrollbars are GPU-painted overlays. Do not add WinForms
        // VScrollBar/HScrollBar child windows: their GDI repaint path can tear
        // over an OpenGL-backed SKGLControl during high-frequency scrolling.
        _vScroll.Scroll += OnVScroll;
        _hScroll.Scroll += OnHScroll;
        _vScroll.Visible = false;
        _hScroll.Visible = false;
        _vScroll.TabStop = false;
        _hScroll.TabStop = false;

        _animationTimer.Tick += OnAnimationTick;
        _blinkTimer.Tick += OnBlinkTick;
        _jsTimer.Tick += OnJsTimerTick;
        foreach (var timer in new[]
                 {
                     _imageRepaintTimer,
                     _animationTimer,
                     _blinkTimer,
                     _jsTimer,
                     _resizeReflowTimer,
                     _zoomRasterTimer,
                     _fieldDragAutoScrollTimer,
                     _selectionAutoScrollTimer,
                     _caretTimer,
                 })
            timer.Owner = this;

        _resizeReflowTimer.Tick += OnResizeReflowTick;
        _zoomRasterTimer.Tick += (_, _) =>
        {
            _zoomRasterTimer.Stop();
            // Borders are snapped to device pixels while recording, so a
            // picture recorded at another zoom paints them off the grid.
            if (_recordedZoom != EffectiveZoom)
                RunOnEngine(InvalidateDisplayLists);
            Invalidate();
        };
        _imageRepaintTimer.Tick += (_, _) =>
        {
            _imageRepaintTimer.Stop();
            var arrived = _arrivedImages.ToHashSet(StringComparer.Ordinal);
            _arrivedImages.Clear();
            // A reflow rewrites the box tree in place, so doing it here would
            // pull it out from under the engine thread while the page loads.
            RunOnEngine(() =>
            {
                if (MarkArrivedImagesDirty(arrived))
                    ReflowDocument();
                RequestRerender();
            });
        };
        _caretTimer.Tick += OnCaretTick;
        _fieldDragAutoScrollTimer.Tick += OnFieldDragAutoScrollTick;
        _selectionAutoScrollTimer.Tick += OnSelectionAutoScrollTick;
        UpdateAnimationRefreshRate();
        _caretTimer.Start();

        KeyDown += OnDevToolsKeyDown;
        KeyDown += OnEmbeddedKeyDown;
        KeyUp += OnEmbeddedKeyUp;
        KeyUp += OnCanvasKeyUp;
        KeyPress += OnCanvasKeyPress;
        Enter += (_, _) => SendEmbeddedFocus(true);
        Leave += (_, _) => SendEmbeddedFocus(false);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterRawKeyboard();
        _vsyncConfigured = false;
        UpdateAnimationRefreshRate();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        UpdateAnimationRefreshRate();
    }

    private void UpdateAnimationRefreshRate()
    {
        int refresh = 0;
        string displayDevice = string.Empty;
        if (IsHandleCreated && !IsDisposed)
        {
            try { displayDevice = Screen.FromControl(this).DeviceName; } catch { }

            IntPtr hdc = IntPtr.Zero;
            try
            {
                hdc = GetDC(Handle);
                if (hdc != IntPtr.Zero)
                    refresh = GetDeviceCaps(hdc, DeviceCapsVRefresh);
            }
            catch
            {
                refresh = 0;
            }
            finally
            {
                if (hdc != IntPtr.Zero)
                {
                    try { ReleaseDC(Handle, hdc); } catch { }
                }
            }
        }

        if (refresh < 24 || refresh > 1000)
            refresh = 60; // Safe fallback when the display driver cannot report VREFRESH.

        _animationDisplayDevice = displayDevice;
        if (refresh == _animationRefreshRate && Math.Abs(_animationFramePeriodMs - 1000.0 / refresh) < 0.001)
            return;

        _animationRefreshRate = refresh;
        _animationFramePeriodMs = 1000.0 / refresh;
        int displayTickMs = Math.Max(1, (int)Math.Round(_animationFramePeriodMs));
        _animationTimer.SetInterval(displayTickMs);
        _animationNextDueTicks = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_imageEventSource != null)
            {
                _imageEventSource.ImageLoaded -= OnImageLoaded;
                _imageEventSource = null;
            }
            _animationTimer.Dispose();
            _blinkTimer.Dispose();
            _jsTimer.Dispose();
            _resizeReflowTimer.Dispose();
            _zoomRasterTimer.Dispose();
            _imageRepaintTimer.Dispose();
            _caretTimer.Dispose();
            _fieldDragAutoScrollTimer.Dispose();
            _selectionAutoScrollTimer.Dispose();
            _measureGfx?.Dispose();
            DisposeDisplayLists();

            foreach (var frame in _frames.Values)
                DisposeFrameView(frame);
            _frames.Clear();

            foreach (var menu in _contextMenus.ToArray())
            {
                try { menu.Dispose(); } catch { /* already torn down */ }
            }
            _contextMenus.Clear();

            _controlDefaults.Clear();
            _textareaScrollLines.Clear();
            _textareaScrollXs.Clear();
            _fieldFindScrollXs.Clear();
            _textareaScrollbarDragging = false;
            _textareaScrollbarDragFrame = null;
            _textareaHorizontalScrollbarDragging = false;
            _textareaHorizontalScrollbarDragFrame = null;
            _selectScrollOffsets.Clear();
            _selectScrollbarDragging = false;
            _selectScrollbarDragSelect = null;
            _selectScrollbarDragFrame = null;
            _focusedInput = null;
            _focusedInputFrame = null;
            _lastHoveredElement = null;
            _taCacheLines = null;
            _taCacheText = null;
            _taCacheFont = null;
        }
        base.Dispose(disposing);
    }

    // ── CRITICAL: without this override WinForms treats Enter / Tab /
    // arrows as form-navigation keys and NEVER delivers KeyDown for them
    // — Enter-to-submit and arrow-key caret movement were dead on arrival.
    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key is Keys.Enter or Keys.Tab or Keys.Escape
                     or Keys.Up or Keys.Down or Keys.Left or Keys.Right
                     or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)
            return true;
        return base.IsInputKey(keyData);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key == Keys.Tab)
        {
            MoveFocusToNextControl((keyData & Keys.Shift) == Keys.Shift ? -1 : 1);
            return true;
        }

        return base.ProcessDialogKey(keyData);
    }

    // A touchpad pinch makes Windows report Ctrl as held although no keyboard
    // is holding it, so letters typed then reached the shortcuts. Raw input
    // tells the two apart: only a real keyboard's events carry a device handle.
    private bool _rawKeyboard, _leftCtrlDown, _rightCtrlDown, _phantomCtrl;

    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(
        RawInputDevice[] devices, uint count, uint size);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr input, uint command,
        byte[] data, ref uint size, uint headerSize);

    private void RegisterRawKeyboard()
    {
        // Generic desktop page, keyboard usage. Normal key messages still arrive.
        var keyboard = new RawInputDevice { UsagePage = 1, Usage = 6, Target = Handle };
        _rawKeyboard = RegisterRawInputDevices([keyboard], 1,
            (uint)System.Runtime.InteropServices.Marshal.SizeOf<RawInputDevice>());
    }

    private void TrackPhysicalCtrl(IntPtr input)
    {
        const uint RidInput = 0x10000003;
        const int KeyboardType = 1, KeyBreak = 1, KeyE0 = 2;
        int header = 8 + 2 * IntPtr.Size;
        var data = new byte[header + 16];
        uint size = (uint)data.Length;
        uint read = GetRawInputData(input, RidInput, data, ref size, (uint)header);
        if (read == uint.MaxValue || read < header + 8 ||
            BitConverter.ToInt32(data, 0) != KeyboardType ||
            BitConverter.ToUInt16(data, header + 6) != (ushort)Keys.ControlKey)
            return;
        bool fromDevice = IntPtr.Size == 8
            ? BitConverter.ToInt64(data, 8) != 0
            : BitConverter.ToInt32(data, 8) != 0;
        int flags = BitConverter.ToUInt16(data, header + 2);
        Retro96.DebugLog.Write($"raw-ctrl device={fromDevice} " +
            $"make={BitConverter.ToUInt16(data, header)} flags={flags}");
        if (!fromDevice) return;
        bool down = (flags & KeyBreak) == 0;
        if ((flags & KeyE0) != 0) _rightCtrlDown = down;
        else _leftCtrlDown = down;
    }

    // Releases made while another window has focus are never reported.
    protected override void OnLostFocus(EventArgs e)
    {
        _leftCtrlDown = _rightCtrlDown = false;
        base.OnLostFocus(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] keyState);

    [System.Runtime.InteropServices.DllImport("user32.dll",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ToUnicode(uint virtualKey, uint scanCode, byte[] keyState,
        [System.Runtime.InteropServices.Out] char[] buffer, int bufferLength, uint flags);

    private bool TryTypeThroughPinch(Message msg)
    {
        var keyState = new byte[256];
        if (!GetKeyboardState(keyState)) return false;
        keyState[(int)Keys.ControlKey] = 0;
        keyState[(int)Keys.LControlKey] = 0;
        keyState[(int)Keys.RControlKey] = 0;
        var typed = new char[4];
        uint scanCode = (uint)((msg.LParam.ToInt64() >> 16) & 0xFF);
        if (ToUnicode((uint)msg.WParam.ToInt64(), scanCode, keyState, typed, typed.Length, 0) != 1 ||
            typed[0] != '\b' && (typed[0] < ' ' || typed[0] == '\x7f'))
            return false;
        OnCanvasKeyPress(this, new KeyPressEventArgs(typed[0]));
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if ((keyData & Keys.Control) != 0 && (keyData & Keys.KeyCode) != Keys.ControlKey)
            Retro96.DebugLog.Write($"ctrl-key {keyData} phantom={_phantomCtrl} raw={_rawKeyboard} " +
                $"left={_leftCtrlDown} right={_rightCtrlDown} field={_focusedInput?.TagName}");
        if ((keyData & Keys.Control) == 0)
            _phantomCtrl = false;
        else if (_phantomCtrl && !_leftCtrlDown && !_rightCtrlDown &&
            _focusedInput != null && IsEditableField(_focusedInput) &&
            (keyData & Keys.Alt) == 0 &&
            TryTypeThroughPinch(msg))
            return true;

        // WinForms can route Up/Down through command-key preprocessing before
        // the normal KeyDown event, even when IsInputKey claims them. Keep
        // textarea caret navigation ahead of the parent form's scroll/focus
        // handling; other controls and keys retain the normal route.
        if (_focusedInput?.TagName == "textarea" &&
            (keyData & Keys.KeyCode) is Keys.Up or Keys.Down)
        {
            var args = new KeyEventArgs(keyData);
            HandleFieldKey(args);
            return args.Handled;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void DisposeDisplayLists()
    {
        _rootDisplayList?.Dispose();
        _rootDisplayList = null;
        _rootRasterizedDisplayList?.Dispose();
        _rootRasterizedDisplayList = null;
        DropFrameTiles();
        _rootCompositor?.Dispose();
        _rootCompositor = null;
        _compositorRenderer = null;
        foreach (var picture in _frameDisplayLists.Values)
            picture.Dispose();
        _frameDisplayLists.Clear();
        foreach (var raster in _frameRasterizedDisplayLists.Values)
            raster.Dispose();
        _frameRasterizedDisplayLists.Clear();
        _frameDisplayListSizes.Clear();
        _rootDynamicEmbeds.Clear();
        _rootDynamicEmbedsCached = false;
        _rootAnimatedSubtrees.Clear();
        _rootAnimatedSubtreesCached = false;
        _rootAnimatedImages.Clear();
        _rootAnimatedImagesCached = false;
        _frameDynamicEmbeds.Clear();
        _frameAnimatedSubtrees.Clear();
        _frameAnimatedImages.Clear();
        _rootFixedBoxes.Clear();
        _rootFixedBoxesCached = false;
        _frameFixedBoxes.Clear();
        _overlayBoxes.Clear();
        _wheelTargets.Clear();
        _stackedLayers.Clear();
        _tooManyLayers = null;
        _displayListsDirty = true;
        _documentContentExtentDirty = true;
    }

    // Wheel and mouse-move handlers need these on every event; walking the
    // whole tree each time cost about 24 ms per notch on a 20k-cell page.
    private readonly Dictionary<LayoutBox, (List<LayoutBox> Scrollers, bool HasSelect)> _wheelTargets = new();

    private (List<LayoutBox> Scrollers, bool HasSelect) GetWheelTargets(LayoutBox root)
    {
        if (_wheelTargets.TryGetValue(root, out var targets))
            return targets;

        var scrollers = new List<LayoutBox>();
        bool hasSelect = false;
        foreach (var box in root.Descendants())
        {
            if (box.Element is not { } element) continue;
            hasSelect |= element.TagName == "select";
            if (element.Style?.Overflow is OverflowValue.Scroll or OverflowValue.Auto &&
                ReferenceEquals(element.LayoutBox, box))
                scrollers.Add(box);
        }
        // innermost and topmost first
        scrollers.Reverse();
        return _wheelTargets[root] = (scrollers, hasSelect);
    }

    // Read on every paint while anything is drawn live over the page tiles.
    private readonly Dictionary<LayoutBox, List<LayoutBox>> _stackedLayers = new();

    /// <summary>Moves a scrolled box out of the cached page picture so later
    /// scrolls only repaint it. Nested clips aren't replayed by the live pass,
    /// so nested scroll boxes still rebuild the page.</summary>
    private void InvalidateScrolledBox(LayoutBox box)
    {
        var element = box.Element!;
        if (element.IsCompositedLayer)
        {
            // The box has its own layer, but the frame still holds the old
            // picture of it until the next publish. Only the offset changed.
            _framePublished = false;
            return;
        }

        bool nested = false;
        for (var ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
            nested |= ancestor.Element is { TagName: not ("html" or "body"), Style.Overflow: not OverflowValue.Visible };
        if (!nested)
            element.IsCompositedLayer = true;

        // Scrolling inside a box can't change the page's size.
        bool extentDirty = _documentContentExtentDirty;
        InvalidateDisplayLists();
        _documentContentExtentDirty = extentDirty;
    }

    private List<LayoutBox> GetOverlayBoxes(LayoutBox root)
    {
        if (!_overlayBoxes.TryGetValue(root, out var boxes))
            _overlayBoxes[root] = boxes = Renderer.CollectOverlayBoxes(root);
        return boxes;
    }

    private void DropFrameTiles()
    {
        foreach (var box in _frameTiles.Keys)
            if (_frameTiles.TryRemove(box, out var entry))
                entry.Tiles?.Dispose();
    }

    private void DiscardRootTiles(IEnumerable<RectangleF> areas)
    {
        lock (_staleTileAreas) _staleTileAreas.AddRange(areas);
        _framePublishedForCurrentLists = false;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _rebuildCauses = new();

    // Call chains that dropped the display list, for the timing log.
    private void NoteRebuildCause()
    {
        if (_rebuildCauses.Count >= 6) return;
        var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
        _rebuildCauses.TryAdd(
            string.Join(" < ", frames.Take(5).Select(frame => frame.GetMethod()?.Name)), 0);
    }

    private void InvalidateDisplayLists()
    {
        NoteRebuildCause();
        DiscardRootTiles(new[] { new RectangleF(-1e7f, -1e7f, 2e7f, 2e7f) });
        _rootDisplayList?.Dispose();
        _rootDisplayList = null;
        _rootRasterizedDisplayList?.Dispose();
        _rootRasterizedDisplayList = null;
        DropFrameTiles();
        // Navigation/wholesale relayout: every chunk and layer from the old
        // page is invalid.
        _rootCompositor?.Reset();
        foreach (var picture in _frameDisplayLists.Values)
            picture.Dispose();
        _frameDisplayLists.Clear();
        foreach (var raster in _frameRasterizedDisplayLists.Values)
            raster.Dispose();
        _frameRasterizedDisplayLists.Clear();
        _frameDisplayListSizes.Clear();
        _rootDynamicEmbeds.Clear();
        _rootDynamicEmbedsCached = false;
        _rootAnimatedSubtrees.Clear();
        _rootAnimatedSubtreesCached = false;
        _rootAnimatedImages.Clear();
        _rootAnimatedImagesCached = false;
        _frameDynamicEmbeds.Clear();
        _frameAnimatedSubtrees.Clear();
        _frameAnimatedImages.Clear();
        _rootFixedBoxes.Clear();
        _rootFixedBoxesCached = false;
        _frameFixedBoxes.Clear();
        _overlayBoxes.Clear();
        _wheelTargets.Clear();
        _stackedLayers.Clear();
        _tooManyLayers = null;
        _displayListsDirty = true;
        _documentContentExtentDirty = true;
        // The published frame now describes stale pictures: the next
        // paint-visible point must re-snapshot and republish.
        _framePublishedForCurrentLists = false;
    }

    private static List<LayoutBox> CollectDynamicEmbeddedContent(LayoutBox root)
    {
        var result = new List<LayoutBox>();
        foreach (var box in root.Descendants())
        {
            if (box.BoxType != BoxType.Replaced || box.Element == null ||
                box.Width <= 0f || box.Height <= 0f)
                continue;

            string tag = box.Element.TagName;
            if (tag.Equals("embed", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("object", StringComparison.OrdinalIgnoreCase))
                result.Add(box);
        }
        return result;
    }

    private static bool IsEnabledAnimatedElement(DomElement? element)
    {
        if (element == null) return false;
        for (DomNode? node = element; node != null; node = node.Parent)
        {
            if (node is DomElement de)
            {
                if (BrowserRuntime.BlinkEnabled && de.TagName == "blink") return true;
                if (BrowserRuntime.MarqueeEnabled && de.TagName == "marquee") return true;
            }
        }
        return false;
    }

    private static List<LayoutBox> CollectAnimatedSubtrees(LayoutBox root)
    {
        var result = new List<LayoutBox>();
        CollectAnimatedSubtreesCore(root, ancestorAnimated: false, result);
        return result;
    }

    private static void CollectAnimatedSubtreesCore(LayoutBox box, bool ancestorAnimated,
                                                     List<LayoutBox> result)
    {
        if (box.Element?.IsCompositedLayer == true)
        {
            result.Add(box);
            return;
        }

        bool animated = ancestorAnimated || IsEnabledAnimatedElement(box.Element);
        if (animated && !ancestorAnimated)
            result.Add(box);

        foreach (var child in box.Children)
            CollectAnimatedSubtreesCore(child, animated, result);
    }

    private List<LayoutBox> CollectAnimatedImageBoxes(LayoutBox root, DomDocument document)
    {
        var result = new List<LayoutBox>();
        if (_imageCache == null) return result;

        foreach (var box in root.Descendants())
        {
            var element = box.Element;
            if (element == null || box.BoxType != BoxType.Replaced ||
                !element.TagName.Equals("img", StringComparison.OrdinalIgnoreCase))
                continue;

            string? src = element.GetAttr("src");
            if (string.IsNullOrWhiteSpace(src)) continue;

            string absolute;
            try { absolute = ImageCache.ResolveUrl(src, document.BaseUrl?.ToAbsolute()); }
            catch { continue; }

            // GIFs inside <marquee>/<blink> are already replayed through the
            // animated-subtree path, which preserves their transform/visibility.
            // Keep them out of the standalone animated-image overlay.
            if (_imageCache.IsAnimated(absolute) && !IsEnabledAnimatedElement(element))
                result.Add(box);
        }

        return result;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────────────────────────────

    private void BindImageCache(ImageCache images)
    {
        if (ReferenceEquals(_imageEventSource, images)) return;
        if (_imageEventSource != null)
            _imageEventSource.ImageLoaded -= OnImageLoaded;

        _imageEventSource = images;
        _imageEventSource.ImageLoaded += OnImageLoaded;
    }

    private void OnImageLoaded(string absoluteUrl)
    {
        // Image decoding finishes asynchronously, often after the first
        // display list has already been recorded. An animated GIF must be
        // promoted to the dynamic-image path exactly once at that boundary;
        // afterwards every animation frame is composited without re-recording
        // the whole page.
        if (string.IsNullOrEmpty(absoluteUrl) || IsDisposed || !IsHandleCreated)
            return;
        try
        {
            // Each repaint re-records the whole page, so images that land
            // close together share one.
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _arrivedImages.Add(absoluteUrl);
                _imageRepaintTimer.Start();
            });
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    // Only images without both WIDTH and HEIGHT can change the layout.
    private bool MarkArrivedImagesDirty(HashSet<string> arrived)
    {
        bool marked = false;
        string? baseUrl = _document?.BaseUrl?.ToAbsolute();
        foreach (var img in _document?.ElementDescendants() ?? [])
        {
            if (img.TagName != "img" || (img.HasAttr("width") && img.HasAttr("height")))
                continue;
            string? src = img.GetAttr("src") ?? img.GetAttr("lowsrc");
            if (string.IsNullOrEmpty(src) ||
                !arrived.Contains(Engine.Render.ImageCache.ResolveUrl(src, baseUrl)))
                continue;
            LayoutInvalidation.MarkSelfDirty(img);
            marked = true;
        }
        return marked;
    }

    public void SetResourceLoader(ResourceLoader loader)
    {
        _resourceLoader = loader ?? throw new ArgumentNullException(nameof(loader));
        _animationRenderer = null;
    }

    /// <summary>True while onunload handlers run; navigation is refused then.</summary>
    public bool IsUnloading { get; private set; }

    /// <summary>Fires unload for the current page and every frame in it.</summary>
    public void FireUnload() => RunUnload(() =>
    {
        // VBS window_onbeforeunload/window_onunload run before the JS
        // unload handlers (era order: script engines in page order) and
        // before the session teardown in SetPage.
        if (_document != null)
        {
            try { FireVbsWindowUnload(_document); }
            catch { /* an unload handler must never block navigation */ }
        }
        if (_document != null)
            _jsInterpreter?.FireUnload(_document);
        foreach (var view in _frames.Values.ToArray())
            FireFrameTreeUnload(view);
    });

    /// <summary>Fires unload for one frame that is about to be replaced.</summary>
    public void FireUnload(FrameView view) => RunUnload(() => FireFrameTreeUnload(view));

    private void RunUnload(Action fire)
    {
        bool wasUnloading = IsUnloading;
        IsUnloading = true;
        try { fire(); }
        finally { IsUnloading = wasUnloading; }
    }

    private static void FireFrameTreeUnload(FrameView view)
    {
        view.Interpreter?.FireUnload(view.Document);
        foreach (var (_, child) in view.ChildFrames.ToArray())
            FireFrameTreeUnload(child);
    }

    public void SetPage(DomDocument doc, LayoutBox rootBox,
                        JsInterpreter js, FontCache fontCache, ImageCache images)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(rootBox);
        // Installing a page is engine work. In inline mode (tests, and the
        // shell until the flip) this runs immediately; once the engine
        // thread is attached the shell posts the whole UpdatePage batch,
        // so SetPage arrives already on the engine thread and the nested
        // RunOnEngine executes inline there.
        RunOnEngine(() => SetPageCore(doc, rootBox, js, fontCache, images));
    }

    private void SetPageCore(DomDocument doc, LayoutBox rootBox,
                             JsInterpreter js, FontCache fontCache, ImageCache images)
    {

        // Before the VBScript teardown, so window_onunload still has a session.
        // A source edit reuses the interpreter, so it is not an unload.
        if (!ReferenceEquals(js, _jsInterpreter))
            FireUnload();

        // Deterministic VBScript session teardown: the outgoing page's
        // Class_Terminate procedures run at unload time (VBScript 5.0
        // lifetime semantics) instead of waiting for GC of the
        // ConditionalWeakTable entry.
        if (_document != null)
        {
            try
            {
                if (_vbsSessions.TryGetValue(_document, out var endingPage) &&
                    endingPage.Session is { } endingSession)
                    endingSession.Terminate();
            }
            catch { /* page teardown must never abort navigation */ }
        }

        // Dispose nested frame state before installing the new page.
        foreach (var frame in _frames.Values)
            DisposeFrameView(frame);
        _frames.Clear();
        _focusedFrame = null;

        // Focus is dropped silently on navigation — running the old page's
        // blur/change handlers from inside SetPage re-enters navigation.
        _focusedInput = null;
        _focusedInputFrame = null;
        _keyboardFocusFrame = null;
        _hasKeyboardFocusContext = false;
        _keyboardFocusOutlineVisible = false;
        _focusedEmbeddedElement = null;
        _pressedEmbeddedElement = null;
        _fieldDragging = false;
        _lastFieldClickElement = null;
        _lastFieldClickFrame = null;
        _fieldClickCount = 0;
        var focusDoc = _document;
        if (focusDoc != null)
            UpdateCssInteractionState(focusDoc, focusDoc.HoveredElement, focusDoc.ActiveElement, null);
        _fieldValueAtFocus = null;
        _pressedControl = null;
        _pressedControlFrame = null;
        _controlDefaults.Clear();
        _textareaScrollLines.Clear();
        _textareaScrollXs.Clear();
        _fieldFindScrollXs.Clear();
        _textareaScrollbarDragging = false;
        _textareaScrollbarDragFrame = null;
        _textareaHorizontalScrollbarDragging = false;
        _textareaHorizontalScrollbarDragFrame = null;
        _selectScrollOffsets.Clear();
        _selectScrollbarDragging = false;
        _selectScrollbarDragSelect = null;
        _selectScrollbarDragFrame = null;
        _selectRangeAnchors.Clear();
        _contextElement = null;

        ClearFindState();
        ClearPageSelection();
        _selecting = false;
        _lastTextClickBox = null;
        _lastTextClickElement = null;
        _lastTextClickFrame = null;
        _lastTextClickTicks = 0;
        _textClickCount = 0;
        _selectionSemanticScope = null;
        _selectionSemanticScopeFrame = null;

        InvalidateDisplayLists();
        _document = doc;
        _rootBox = rootBox;
        // A UI paint between the invalidate above and this swap caches the old tree's size.
        _documentContentExtentDirty = true;
        _jsInterpreter = js;
        if (js != null)
            js.VbsEventHook = (element, eventName) => FireVbsEvent(element, eventName);
        _fontCache = fontCache;
        BindImageCache(images);
        _imageCache = images;
        _animationRenderer = null;

        _scrollOffset = PointF.Empty;
        _gestureZoom = 1f;
        _zoomWheelDelta = 0;
        _gesturePanX = 0f;
        _gesturePanY = 0f;
        _lastGesturePoint = System.Drawing.Point.Empty;
        _skipHoverRelayoutOnceAfterZoom = false;
        _scrollbarVisibilityDirty = true;
        _lastHoveredElement = null;

        _taCacheText = null;
        _taCacheLines = null;
        _taCacheFont = null;

        // Page-level animation/blink timers stop until the next render
        // re-evaluates them (they used to keep ticking against the OLD page).
        _animationTimer.Stop();
        _blinkTimer.Stop();

        _lastStatus = "";
        PageChanged?.Invoke();
    }

    public void ApplyRelayout(DomDocument document, LayoutBox newRoot)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (newRoot == null) return;

        InvalidateDisplayLists();
        _document = document;
        _scrollbarVisibilityDirty = true;
        RemapFramesToNewRoot(newRoot);
        if (_rootBox != null)
            CarryOverflowScroll(_rootBox, newRoot);
        _rootBox = newRoot;
        _documentContentExtentDirty = true;
        foreach (var (frameBox, frameView) in _frames.ToArray())
            UpdateFrameMetrics(frameBox, frameView);

        // Image-load reflow rebuilds the tree — remap the selection onto
        // the new boxes instead of clearing it.
        RemapSelection(newRoot);
        RefreshFindMatches(preserveCurrent: true);

        PageChanged?.Invoke();
        RequestRerender();
    }

    // Overflow scroll offsets live on layout boxes, which a relayout replaces.
    private static void CarryOverflowScroll(LayoutBox oldRoot, LayoutBox newRoot)
    {
        var offsets = new Dictionary<DomElement, (float X, float Y)>();
        foreach (var box in oldRoot.Descendants())
            if (box.Element is { } element &&
                (box.ScrollOffsetX != 0f || box.ScrollOffsetY != 0f))
                offsets[element] = (box.ScrollOffsetX, box.ScrollOffsetY);
        if (offsets.Count == 0) return;

        foreach (var box in newRoot.Descendants())
        {
            if (box.Element is not { } element ||
                (box.EffectiveStyle?.Overflow ?? OverflowValue.Visible) == OverflowValue.Visible ||
                !offsets.TryGetValue(element, out var offset))
                continue;
            var metrics = box.GetOverflowScrollMetrics();
            box.ScrollOffsetX = Math.Clamp(offset.X, 0f, metrics.MaxScrollX);
            box.ScrollOffsetY = Math.Clamp(offset.Y, 0f, metrics.MaxScrollY);
        }
    }

    /// <summary>
    /// Re-resolves styles and rebuilds the layout tree for the CURRENT
    /// document — the script-driven DOM-mutation path (element.style
    /// writes, display toggling).  A plain repaint is not enough: hiding
    /// or showing a block changes the flow, so the whole tree must be
    /// rebuilt and re-applied.
    /// </summary>
    // Set while JS timers run, so one tick costs at most one full reflow.
    private bool _batchingReflow, _reflowQueued;

    /// <summary>Records a followed link and restyles just the links that
    /// turn visited.</summary>
    public void MarkVisited(string url)
    {
        var doc = _document;
        // A second click on the same link changes nothing on screen.
        if (doc == null || !doc.VisitedUrls.Add(url)) return;
        if (_rootBox == null || StyleResolver.LinkStateRequiresLayout(doc))
        {
            ReflowDocument();
            return;
        }

        var links = doc.ElementDescendants().Where(CssSelector.IsVisited).ToList();
        if (links.Count == 0) return;

        var roots = new List<DomElement>(links);
        foreach (var link in links)
            if (link.Parent is DomElement parent && StyleResolver.CanAffectSiblings(link, doc))
                roots.AddRange(parent.ElementChildren().SkipWhile(child => child != link).Skip(1));

        var stylesBefore = PaintDiff.Snapshot(roots
            .SelectMany(root => root.ElementDescendants().Prepend(root))
            .Distinct());
        float width = GetLayoutViewportSize().Width;
        if (!StyleResolver.CanRestyleSubtrees(doc, width) ||
            !StyleResolver.TryResolveSubtrees(doc, roots.Distinct(), width))
        {
            StyleResolver.ResolveInteractionStyles(doc, width);
            InvalidateDisplayLists();
        }
        // The links are listed because legacy VLINK colour is not a style.
        else if (!TryRepaintChangedAreas(doc, stylesBefore, links))
        {
            InvalidateDisplayLists();
        }
        InvalidateFromBatch();
    }

    public void ReflowDocument()
    {
        if (_document == null || _rootBox == null) return;
        if (_batchingReflow) { _reflowQueued = true; return; }
        foreach (var element in _document.ElementDescendants())
            element.IsCompositedLayer = false;
        ReflowDocumentToStableViewport(restyleDirtyOnly: true);
    }

    // Skips the page rebuild when a script only swapped one-line text or
    // colours, such as a grid of counters ticking in a fixed-layout table.
    // Returning false is always safe: the caller then reflows everything.
    public bool TryPatchTextAndColors(DomDocument document, HashSet<DomElement> changed)
    {
        if (!ReferenceEquals(document, _document) || _rootBox == null || _reflowQueued ||
            LayoutInvalidation.IsStyleRulesChanged(document))
            return false;
        using var timing = Retro96.DebugLog.Time("patch-text");

        // Anything else marked dirty changed in a way this can't see.
        foreach (var element in document.ElementDescendants())
            if (LayoutInvalidation.GetDirty(element) == LayoutDirtyKind.Self && !changed.Contains(element))
                return PatchBail("unreported change", element);

        foreach (var element in changed)
        {
            if (!TryPatchElement(document, element))
                return false;
        }

        LayoutInvalidation.RecordLaidBoxes(document);
        LayoutInvalidation.ClearAllDirty(document);
        bool extentDirty = _documentContentExtentDirty;
        InvalidateDisplayLists();
        _documentContentExtentDirty = extentDirty;
        InvalidateFromBatch();
        return true;
    }

    private bool TryPatchElement(DomDocument document, DomElement element)
    {
        if (element.ElementChildren().Any()) return PatchBail("has child elements", element);
        // An inline element has no box of its own; its text sits in the parent's.
        var container = element.LayoutBox ?? (element.Parent as DomElement)?.LayoutBox;
        if (container?.Element == null) return PatchBail("no box", element);
        if (!IsSizeIndependentOfText(container)) return PatchBail("size may depend on text", element);

        var root = container;
        while (root.Parent != null) root = root.Parent;
        if (!ReferenceEquals(root, _rootBox)) return PatchBail("box not in live tree", element);

        float viewportWidth = 0f;
        for (var box = container; box != null && viewportWidth <= 0f; box = box.Parent)
            viewportWidth = box.ViewportWidth;
        if (viewportWidth <= 0f ||
            !Engine.Css.StyleResolver.TryResolveElement(element, document, viewportWidth) ||
            element.Style is not { } style)
            return PatchBail("restyle failed", element);

        var boxes = container.Descendants().Prepend(container).ToList();
        // Row alignment gives cells a cloned style, which keeps the old colours.
        foreach (var box in boxes)
            if (ReferenceEquals(box.Element, element) &&
                box.StyleOverride is { } clone && !ReferenceEquals(clone, style))
            {
                clone.BackgroundColor = style.BackgroundColor;
                clone.Color = style.Color;
            }

        string text = Engine.Render.GlyphSubstitution.MapGlyphs(
            string.Concat(element.Children.OfType<DomText>().Select(node => node.Data)).Trim());
        var runs = boxes.Where(box => ReferenceEquals(box.Element, element) &&
            !string.IsNullOrWhiteSpace(box.TextRun)).ToList();
        if (text.Length == 0 && runs.Count == 0) return true;
        if (runs.Count != 1 || text.Length == 0 || text.Any(char.IsWhiteSpace))
            return PatchBail($"{runs.Count} text runs for '{text}'", element);

        var run = runs[0];
        if (run.TextRun == text) return true;

        var runStyle = run.StyleOverride ?? style;
        if (runStyle.TextTransform != TextTransform.None ||
            Math.Abs(InlineLayout.MeasureTextWidth(run.TextRun!, runStyle) - run.Width) > 1f)
            return PatchBail("old width does not match", element);
        float width = InlineLayout.MeasureTextWidth(text, runStyle);
        var align = (container.StyleOverride ?? container.Element.Style)?.TextAlign;
        // A new width only moves neighbours that follow the run on its line, or
        // any neighbour on that line when the line is centred or right-aligned.
        bool shifts = align is TextAlign.Center or TextAlign.Right;
        if (Math.Abs(width - run.Width) > 0.5f)
        {
            var neighbour = boxes.FirstOrDefault(box => !ReferenceEquals(box, run) &&
                (!string.IsNullOrWhiteSpace(box.TextRun) || box.BoxType == BoxType.Replaced) &&
                Math.Min(box.Y + box.Height, run.Y + run.Height) - Math.Max(box.Y, run.Y) > 1f &&
                (shifts || box.X >= run.X + run.Width - 0.5f));
            if (neighbour != null)
                return PatchBail($"shares its line with '{neighbour.TextRun}' at " +
                    $"{neighbour.X:F0},{neighbour.Y:F0} h{neighbour.Height:F0}, " +
                    $"run at {run.X:F0},{run.Y:F0} w{run.Width:F0} h{run.Height:F0}", element);
        }
        if (width > container.Width || (!shifts && run.X + width > container.X + container.Width))
            return PatchBail("new text does not fit", element);

        if (align == TextAlign.Center) run.X += (run.Width - width) / 2f;
        else if (align == TextAlign.Right) run.X += run.Width - width;
        run.TextRun = text;
        run.Width = width;
        return true;
    }

    // The note shows up in the timing log, on the reflow that follows.
    private static bool PatchBail(string why, DomElement element)
    {
        Retro96.DebugLog.Note($"patch bail: {why} on {element.GetAttr("id") ?? element.TagName}");
        return false;
    }

    // False when some ancestor shrink-wraps its contents.
    private static bool IsSizeIndependentOfText(LayoutBox start)
    {
        for (var box = start; box != null; box = box.Parent)
        {
            if (box.Element is not { Style: { } style } element) continue;
            if (element.TagName is "body" or "html") return true;
            if (element.TagName is "td" or "th")
            {
                // Fixed layout takes column widths from the table, not the cells.
                var node = element.Parent as DomElement;
                while (node != null && node.TagName != "table")
                    node = node.Parent as DomElement;
                return node?.Style is { TableLayout: TableLayoutValue.Fixed } table &&
                    (table.Width > 0f || table.WidthPercent > 0f);
            }
            if (element.TagName == "table" ||
                style.Display is DisplayValue.InlineBlock or DisplayValue.InlineTable)
                return false;
            if (style.Float != FloatValue.None ||
                style.Position is PositionValue.Absolute or PositionValue.Fixed)
                return style.Width > 0f || style.WidthPercent > 0f;
        }
        return true;
    }

    public bool TryApplyCompositedLayerUpdates(
        DomDocument document,
        IReadOnlyList<KeyValuePair<DomElement,
            DocumentBindingsState.CompositedStyleUpdate>> updates)
    {
        if (!ReferenceEquals(document, _document) || _rootBox == null ||
            updates.Count == 0)
            return false;

        float viewportWidth = _lastLayoutWidth > 0
            ? _lastLayoutWidth
            : GetLayoutViewportSize().Width;
        var compositedPaintRoots = new HashSet<DomElement>();

        foreach (var (element, update) in updates)
        {
            var box = element.LayoutBox ?? element.Box;
            var style = element.Style;
            if (box == null || style == null ||
                FindCompositedPaintRoot(box) is not { } paintRoot)
                return false;
            compositedPaintRoots.Add(paintRoot);
            if (update.ResolveStyle &&
                !StyleResolver.TryResolveElement(element, document, viewportWidth))
                return false;

            style = element.Style;
            if (style == null)
                return false;
            if (!update.ResolveStyle)
            {
                if (update.Left is float left) style.Left = left;
                if (update.Top is float top) style.Top = top;
                if (update.Width is float width) style.Width = width;
                if (update.Height is float height) style.Height = height;
            }

            if (!CanUpdateCompositedGeometry(box, update.Original, style))
                return false;
            if (update.ResolveStyle &&
                (!SameNullable(update.Left ?? update.Original.Left, style.Left) ||
                 !SameNullable(update.Top ?? update.Original.Top, style.Top) ||
                 !SameNullable(update.Width ?? update.Original.Width, style.Width) ||
                 !SameNullable(update.Height ?? update.Original.Height, style.Height)))
                return false;
        }

        foreach (var (element, update) in updates)
        {
            var box = element.LayoutBox ?? element.Box!;
            var style = element.Style!;
            if (update.Left is float left)
                style.Left = left;
            if (update.Top is float top)
                style.Top = top;

            // Place from the style, not by the change since the last frame: a
            // box that starts out stale would otherwise stay offset for good.
            var containingBlock = FindAbsoluteContainingBlock(box);
            if (style.Left is float newLeft)
                box.X = containingBlock.X + containingBlock.BorderLeft -
                    containingBlock.ScrollOffsetX + newLeft + box.MarginLeft;
            if (style.Top is float newTop)
                box.Y = containingBlock.Y + containingBlock.BorderTop -
                    containingBlock.ScrollOffsetY + newTop + box.MarginTop;
            box.Width = style.Width!.Value;
            box.Height = style.Height!.Value;
        }

        bool promotedAny = false;
        foreach (var paintRoot in compositedPaintRoots)
        {
            if (paintRoot.IsCompositedLayer)
                continue;
            paintRoot.IsCompositedLayer = true;
            promotedAny = true;
        }

        if (promotedAny)
            RequestRerender();
        else
        {
            // Layers are recorded at publish time, so a repaint alone would
            // redraw the old positions.
            _framePublishedForCurrentLists = false;
            InvalidateFromBatch();
        }
        return true;
    }

    public bool TryApplyPaintOnlyClassUpdates(
        DomDocument document,
        IReadOnlyList<KeyValuePair<DomElement,
            DocumentBindingsState.CompositedStyleSnapshot>> updates)
    {
        if (!ReferenceEquals(document, _document) || _rootBox == null ||
            updates.Count == 0)
            return false;

        float viewportWidth = _lastLayoutWidth > 0
            ? _lastLayoutWidth
            : GetLayoutViewportSize().Width;
        foreach (var (element, original) in updates)
        {
            var box = element.LayoutBox ?? element.Box;
            if (box == null || element.Style == null ||
                element.Children.Count != 0 || box.Children.Count != 0 ||
                !StyleResolver.TryResolveElement(element, document, viewportWidth) ||
                element.Style is not { } style ||
                !CanUpdateCompositedGeometry(box, original, style))
                return false;
        }

        RequestRepaint(document, updates.Select(u => u.Key).ToArray());
        return true;
    }

    private static DomElement? FindCompositedPaintRoot(LayoutBox box)
    {
        for (var parent = box.Parent; parent != null; parent = parent.Parent)
        {
            var style = parent.Element?.Style;
            if (style?.Position == PositionValue.Relative &&
                style.Overflow == OverflowValue.Hidden)
                return parent.Element;
        }
        return null;
    }

    private static LayoutBox FindAbsoluteContainingBlock(LayoutBox box)
    {
        var current = box.Parent;
        LayoutBox root = box;
        while (current != null)
        {
            root = current;
            var position = current.Element?.Style?.Position;
            if (position is PositionValue.Relative or PositionValue.Absolute or PositionValue.Fixed)
                return current;
            current = current.Parent;
        }
        return root;
    }

    private static DomElement? FindCompositedPaintRoot(DomElement element)
    {
        for (var parent = element.Parent as DomElement;
             parent != null;
             parent = parent.Parent as DomElement)
        {
            if (parent.Style is
                { Position: PositionValue.Relative, Overflow: OverflowValue.Hidden })
                return parent;
        }
        return null;
    }

    public bool TryUpdateFixedWidthText(
        DomElement element, DomText textNode, string newText, bool awaitingPromotion)
    {
        if (_document == null || _rootBox == null ||
            !ReferenceEquals(element.OwnerDocument(), _document) ||
            element.Style is not { TextTransform: TextTransform.None } style ||
            element.Children.Count != 1 ||
            !ReferenceEquals(element.Children[0], textNode) ||
            textNode.Data.Length != newText.Length ||
            newText.Length == 0 ||
            textNode.Data.Any(character => character < '!' || character > '~') ||
            newText.Any(character => character < '!' || character > '~') ||
            !style.FontFamily.Any(family =>
                family.Contains("mono", StringComparison.OrdinalIgnoreCase) ||
                family.Contains("courier", StringComparison.OrdinalIgnoreCase)))
            return false;

        bool insideCompositedLayer = element.IsCompositedLayer;
        for (DomNode? node = element; node != null; node = node.Parent)
        {
            if (node is DomElement ancestor && ancestor.IsCompositedLayer)
            {
                insideCompositedLayer = true;
                break;
            }
        }
        insideCompositedLayer |= awaitingPromotion;

        var textBoxes = EnumerateLayoutBoxes(_rootBox)
            .Where(box => ReferenceEquals(box.Element, element) && box.TextRun != null)
            .Take(2)
            .ToArray();
        if (textBoxes.Length != 1 ||
            !string.Equals(textBoxes[0].TextRun, textNode.Data, StringComparison.Ordinal))
            return false;

        var textBox = textBoxes[0];
        textBox.TextRun = newText;
        if (!insideCompositedLayer && CanPromoteFixedWidthText(element, textBox))
        {
            element.IsCompositedLayer = true;
            RequestRerender();
        }
        else if (!insideCompositedLayer)
            RequestRepaint(_document, new[] { element });
        else
            Invalidate();
        return true;
    }

    private bool CanPromoteFixedWidthText(DomElement element, LayoutBox textBox)
    {
        var style = element.Style;
        if (style == null ||
            style.Position != PositionValue.Static ||
            style.Float != FloatValue.None ||
            style.ZIndex != 0 ||
            style.BackgroundColor.A != 0 ||
            style.BackgroundImage != null ||
            style.BorderTopWidth != 0 || style.BorderRightWidth != 0 ||
            style.BorderBottomWidth != 0 || style.BorderLeftWidth != 0 ||
            style.OutlineStyle != BorderStyleValue.None ||
            style.GeneratedBefore != null || style.GeneratedAfter != null)
            return false;

        foreach (var other in EnumerateLayoutBoxes(_rootBox!))
        {
            if (ReferenceEquals(other, textBox) ||
                IsLayoutAncestor(other, textBox) ||
                IsLayoutAncestor(textBox, other) ||
                other.Width <= 0 || other.Height <= 0)
                continue;

            bool overlaps = textBox.X < other.X + other.Width &&
                textBox.X + textBox.Width > other.X &&
                textBox.Y < other.Y + other.Height &&
                textBox.Y + textBox.Height > other.Y;
            if (overlaps)
                return false;
        }

        return true;
    }

    private static bool IsLayoutAncestor(LayoutBox ancestor, LayoutBox box)
    {
        for (var parent = box.Parent; parent != null; parent = parent.Parent)
            if (ReferenceEquals(parent, ancestor))
                return true;
        return false;
    }

    private static IEnumerable<LayoutBox> EnumerateLayoutBoxes(LayoutBox root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var descendant in EnumerateLayoutBoxes(child))
                yield return descendant;
    }

    private static bool CanUpdateCompositedGeometry(
        LayoutBox box, DocumentBindingsState.CompositedStyleSnapshot previous,
        ComputedStyle current)
    {
        const float epsilon = 0.01f;
        static bool Same(float a, float b) => Math.Abs(a - b) <= epsilon;

        return box.IsAbsolutelyPositioned &&
               box.Children.Count == 0 &&
               previous.Position == current.Position &&
               previous.Position == PositionValue.Absolute &&
               previous.Display == current.Display &&
               previous.Float == current.Float &&
               previous.Clear == current.Clear &&
               previous.LeftPercent == null && current.LeftPercent == null &&
               previous.TopPercent == null && current.TopPercent == null &&
               previous.Right == null && current.Right == null &&
               previous.RightPercent == null && current.RightPercent == null &&
               previous.Bottom == null && current.Bottom == null &&
               previous.BottomPercent == null && current.BottomPercent == null &&
               (!previous.Left.HasValue || current.Left.HasValue) &&
               (!previous.Top.HasValue || current.Top.HasValue) &&
               previous.WidthPercent == null && current.WidthPercent == null &&
               previous.HeightPercent == null && current.HeightPercent == null &&
               previous.Width.HasValue && current.Width.HasValue &&
               previous.Height.HasValue && current.Height.HasValue &&
               Same(box.Width, previous.Width.Value) &&
               Same(box.Height, previous.Height.Value) &&
               float.IsFinite(current.Width.Value) && current.Width.Value >= 0f &&
               float.IsFinite(current.Height.Value) && current.Height.Value >= 0f &&
               Same(previous.MarginLeft, current.MarginLeft) &&
               Same(previous.MarginRight, current.MarginRight) &&
               Same(previous.MarginTop, current.MarginTop) &&
               Same(previous.MarginBottom, current.MarginBottom) &&
               Same(previous.PaddingLeft, current.PaddingLeft) &&
               Same(previous.PaddingRight, current.PaddingRight) &&
               Same(previous.PaddingTop, current.PaddingTop) &&
               Same(previous.PaddingBottom, current.PaddingBottom) &&
               Same(previous.BorderLeftWidth, current.BorderLeftWidth) &&
               Same(previous.BorderRightWidth, current.BorderRightWidth) &&
               Same(previous.BorderTopWidth, current.BorderTopWidth) &&
               Same(previous.BorderBottomWidth, current.BorderBottomWidth) &&
               previous.MinWidth == null && current.MinWidth == null &&
               previous.MaxWidth == null && current.MaxWidth == null &&
               previous.MinHeight == null && current.MinHeight == null &&
               previous.MaxHeight == null && current.MaxHeight == null &&
               previous.MinWidthPercent == null && current.MinWidthPercent == null &&
               previous.MaxWidthPercent == null && current.MaxWidthPercent == null &&
               previous.MinHeightPercent == null && current.MinHeightPercent == null &&
               previous.MaxHeightPercent == null && current.MaxHeightPercent == null &&
               previous.ZIndex == current.ZIndex &&
               previous.ZIndexAuto == current.ZIndexAuto &&
               previous.Overflow == current.Overflow &&
               previous.Visibility == current.Visibility &&
               !previous.HasGeneratedBefore && current.GeneratedBefore == null &&
               !previous.HasGeneratedAfter && current.GeneratedAfter == null &&
               !previous.HasCounterReset &&
               current.CounterReset is not { Count: > 0 } &&
               !previous.HasCounterIncrement &&
               current.CounterIncrement is not { Count: > 0 };
    }

    private static bool SameNullable(float? left, float? right) =>
        left.HasValue == right.HasValue &&
        (!left.HasValue || Math.Abs(left.Value - right.GetValueOrDefault()) <= 0.01f);

    /// <summary>
    /// Forces styles and layout to reflect the supplied document before a
    /// script reads layout-dependent DOM properties. During parser-time
    /// scripts this document has not yet been installed as the current page,
    /// so build its boxes directly without changing the displayed page.
    /// </summary>
    public void EnsureLayoutForDomRead(DomDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (ReferenceEquals(_document, document) && _rootBox != null)
        {
            // Scripts read scrollHeight and friends constantly; rebuilding an
            // unchanged page on each read makes every script pay for page size.
            if (IsLayoutCurrent(document))
                return;
            ReflowDocumentToStableViewport(restyleDirtyOnly: true);
            return;
        }

        var viewport = GetLayoutViewportSize();
        // Fast path: this document was already laid out at this viewport and
        // nothing has mutated since — the existing boxes already answer any
        // layout read.  (Script DOM reads after a no-op timer tick hit this
        // on every counter page.)
        if (document.ElementDescendants().Any(e => e.TagName == "body") &&
            !Engine.Layout.LayoutInvalidation.IsDocumentDirty(document) &&
            !Engine.Layout.LayoutInvalidation.IsViewportChanged(
                document, viewport.Width, viewport.Height) &&
            !Engine.Layout.LayoutInvalidation.IsStyleRulesChanged(document))
        {
            var bodyBox = document.ElementDescendants()
                .First(e => e.TagName == "body").LayoutBox;
            if (bodyBox != null)
                return;
        }

        Engine.Css.StyleResolver.Resolve(document, viewport.Width);
        _ = LayoutEngineApi.BuildLayoutTree(document, viewport.Width, viewport.Height);
    }

    private bool IsLayoutCurrent(DomDocument document) =>
        !_scrollbarVisibilityDirty &&
        Engine.Css.ComputedStyle.ExpressionsEvaluated == 0 &&
        !Engine.Layout.LayoutInvalidation.IsDocumentDirty(document) &&
        !Engine.Layout.LayoutInvalidation.IsStyleRulesChanged(document) &&
        !Engine.Layout.LayoutInvalidation.IsViewportChanged(
            document, _lastLayoutWidth, _lastLayoutHeight);

    public bool ApplyEditedSource(string markup)
        => ApplyEditedSource(markup, out _);

    public bool ApplyEditedSource(string markup, out string error)
    {
        if (_document?.BaseUrl == null || _jsInterpreter == null || _fontCache == null || _imageCache == null)
        {
            error = "The current page is not ready for source editing.";
            return false;
        }

        try
        {
            var document = Engine.Html.HtmlParser.Parse(markup ?? "", _document.BaseUrl, _document.Cookies);
            var viewport = GetLayoutViewportSize();
            Engine.Css.StyleResolver.Resolve(document, viewport.Width);
            var root = LayoutEngineApi.BuildLayoutTree(document, viewport.Width, viewport.Height);
            SetPage(document, root, _jsInterpreter, _fontCache, _imageCache);
            ReRenderPage(_fontCache, _imageCache,
                _resourceLoader ?? throw new InvalidOperationException("Resource loader not configured"));
            Invalidate();
            if (IsHandleCreated && !IsDisposed)
                Update();
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Shell services the JS bindings need.  Virtual so the headless test
    // harness can stub them (a plain canvas with era defaults) — DomBindings
    // itself carries no WinForms types, which is what lets the engine's
    // script layer compile and run anywhere.
    // ─────────────────────────────────────────────────────────────────────

    public virtual void ShowAlert(string message)
    {
        if (!BrowserRuntime.JavaScriptDialogsEnabled) return;
        ShowDialogBlockingEngine(() =>
            MessageBox.Show(FindForm(), message, "Retro96", MessageBoxButtons.OK));
    }

    public virtual bool ShowConfirm(string message)
    {
        if (!BrowserRuntime.JavaScriptDialogsEnabled) return false;
        return ShowDialogBlockingEngine(() =>
            MessageBox.Show(FindForm(), message, "Retro96", MessageBoxButtons.YesNo) ==
            DialogResult.Yes);
    }

    public virtual string? ShowPrompt(string message, string defaultValue)
    {
        if (!BrowserRuntime.JavaScriptDialogsEnabled) return null;
        return ShowDialogBlockingEngine(() =>
            PromptDialog.Show(FindForm(), message, defaultValue, "Retro96 — JavaScript prompt"));
    }

    /// <summary>Dialog bridge for scripts running on the ENGINE thread:
    /// the dialog is shown by the UI (Control.InvokeAsync — fire-and-forget
    /// from here), the SCRIPT blocks on a TaskCompletionSource until the
    /// user answers, and the UI thread never waits on the engine. On the
    /// UI thread (inline dispatcher mode) this runs the dialog directly —
    /// a modal there is the era-correct behaviour and pumps the loop.
    /// Subclasses (tests) override the dialog itself, not this plumbing.</summary>
    private T ShowDialogBlockingEngine<T>(Func<T> showDialog)
    {
        // Parse-time scripts still run on the UI thread. Posting the dialog
        // and waiting for it from there would deadlock the window.
        if (ReferenceEquals(_engineDispatcher, Engine.Threading.EngineDispatcher.Inline) ||
            !IsHandleCreated || IsDisposed || !InvokeRequired)
        {
            return showDialog();
        }

        // The batch won't publish until the dialog closes, so show what the
        // script has changed so far.
        if (!_framePublishedForCurrentLists || _rootDisplayList == null)
        {
            PublishFrame();
            InvalidateFromEngine();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = BeginInvoke(new Action(() =>
        {
            try { tcs.TrySetResult(showDialog()); }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                Retro96.DebugLog.WriteException("Dialog bridge", ex);
            }
        }));
        if (posted == null)
        {
            // Handle torn down under us: answer as if dismissed.
            return showDialog();
        }
        // Block the SCRIPT (engine thread), never the UI. Cancellation is
        // cooperative: a closing tab unwinds the interpreter, which does
        // not run this wait's continuation — but the wait must also give up
        // when the canvas dies, hence the disposal watch.
        var waitTask = tcs.Task;
        while (!waitTask.IsCompleted)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                tcs.TrySetCanceled();
                break;
            }
            waitTask.Wait(50);
        }
        try { return waitTask.Result; }
        catch (AggregateException ax) when (ax.InnerException is OperationCanceledException)
        {
            return default!;
        }
    }

    public void WriteLine(string text) =>
        PageInspector.PublishConsole("log", text, DateTime.Now);

    public VbsMsgBoxResult MsgBox(string prompt, VbsMsgBoxButtons buttons, string title)
    {
        if (!BrowserRuntime.JavaScriptDialogsEnabled)
            return VbsMsgBoxResult.Cancel;

        // The script's value packs the button set (low bits) with an icon flag.
        MessageBoxButtons nativeButtons = (VbsMsgBoxButtons)((int)buttons & 0x07) switch
        {
            VbsMsgBoxButtons.OkOnly => MessageBoxButtons.OK,
            VbsMsgBoxButtons.OkCancel => MessageBoxButtons.OKCancel,
            VbsMsgBoxButtons.AbortRetryIgnore => MessageBoxButtons.AbortRetryIgnore,
            VbsMsgBoxButtons.YesNoCancel => MessageBoxButtons.YesNoCancel,
            VbsMsgBoxButtons.YesNo => MessageBoxButtons.YesNo,
            VbsMsgBoxButtons.RetryCancel => MessageBoxButtons.RetryCancel,
            _ => MessageBoxButtons.OK
        };
        MessageBoxIcon icon = ((int)buttons & 0x70) switch
        {
            16 => MessageBoxIcon.Error,
            32 => MessageBoxIcon.Question,
            48 => MessageBoxIcon.Warning,
            64 => MessageBoxIcon.Information,
            _ => MessageBoxIcon.None
        };
        var result = ShowDialogBlockingEngine(() => MessageBox.Show(FindForm(), prompt,
            string.IsNullOrEmpty(title) ? "Retro96" : title, nativeButtons, icon));
        return result switch
        {
            DialogResult.OK => VbsMsgBoxResult.Ok,
            DialogResult.Cancel => VbsMsgBoxResult.Cancel,
            DialogResult.Abort => VbsMsgBoxResult.Abort,
            DialogResult.Retry => VbsMsgBoxResult.Retry,
            DialogResult.Ignore => VbsMsgBoxResult.Ignore,
            DialogResult.Yes => VbsMsgBoxResult.Yes,
            DialogResult.No => VbsMsgBoxResult.No,
            _ => VbsMsgBoxResult.Cancel
        };
    }

    public string? InputBox(string prompt, string title, string defaultValue)
    {
        if (!BrowserRuntime.JavaScriptDialogsEnabled) return null;
        return PromptDialog.Show(FindForm(), prompt, defaultValue,
            string.IsNullOrEmpty(title) ? "Retro96" : title);
    }

    /// <summary>IE5 elementFromPoint: hit-test the CURRENT layout tree at
    /// viewport-relative coordinates.</summary>
    public DomElement? ElementFromPoint(DomDocument document, float x, float y)
    {
        if (!ReferenceEquals(document, _document) || _rootBox == null) return null;
        var hit = Engine.Layout.HitTester.ElementAt(_rootBox, x + _scrollOffset.X, y + _scrollOffset.Y);
        return hit;
    }

    /// <summary>window.print() — era browsers opened the Print dialog; the
    /// shell hosts a print-to-file style export instead (no OS dialog from
    /// page script — safety).</summary>
    public void PrintDocument()
    {
        // The WinForms canvas has no direct print pipeline wired; era
        // fidelity without an OS dialog is the page-render snapshot path.
        // (Manual click-through item in the final report.)
        RequestRerender();
    }

    /// <summary>window.blur() — yield the shell window's focus.</summary>
    public void WindowBlur()
    {
        var form = FindForm();
        if (form is { } f && f.ActiveControl is { } active)
            f.ActiveControl = null;
    }

    /// <summary>window.focus() — bring the shell window to front.</summary>
    public void WindowFocus()
    {
        FindForm()?.Activate();
    }

    /// <summary>Safety contract: page VBScript may create exactly one object —
    /// Scripting.Dictionary (pure in-memory; no COM, no file, no process).
    /// Everything else is denied with error 429.</summary>
    public IVbsDispatchObject? CreateObject(string progId) =>
        progId is not null &&
        progId.Equals("Scripting.Dictionary", StringComparison.OrdinalIgnoreCase)
            ? new VbsDictionaryObject()
            : null;
    public IVbsDispatchObject? GetObject(string path, string progId) => null;

    /// <summary>Runs a page VBScript block in the document's persistent session.</summary>
    public string RunVbsScript(DomDocument document, string source)
        => RunVbsScript(document, source, null);

    public string RunVbsScript(DomDocument document, string source, JsInterpreter? jsInterpreter)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(source);

        var page = _vbsSessions.GetValue(document, _ => new VbsPageState(document, this));
        page.WriteBuffer.Clear();
        // Set before the script runs; event-time calls pass no interpreter and
        // keep the value from the first run.
        if (jsInterpreter?.Frame is { } frame)
            page.Frame = frame;

        VbsErrorInfo? error;
        bool succeeded;
        if (page.Session == null)
        {
            try
            {
                VbsBuiltins.UseSystemLocale();
                var window = new VbsWindowObject(this, page);
                page.Session = VbsSession.Create(source, this,
                    new Dictionary<string, IVbsDispatchObject>
                    {
                        ["document"] = page.DocumentObject,
                        ["window"] = window,
                        ["navigator"] = new VbsNavigatorObject(),
                        ["screen"] = new VbsScreenObject(this)
                    },
                    new Dictionary<string, IVbsDispatchObject>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["location"] = window.Location
                    });
                page.Js = _jsInterpreter;
                succeeded = page.Session.TryRun(out error);
            }
            catch (VbsSyntaxException ex)
            {
                error = VbsEngine.ToErrorInfo(ex);
                succeeded = false;
            }
        }
        else
        {
            succeeded = page.Session.TryRun(source, out error);
        }

        if (jsInterpreter != null && page.Session != null)
            RegisterVbsProcedures(jsInterpreter, page);

        if (!succeeded && error != null)
        {
            ReportVbsError(error);
        }

        string written = page.WriteBuffer.ToString();
        if (document.ParseComplete)
        {
            if (written.Length > 0)
                ApplyVbsDocumentWrite(document, written);
            return "";
        }
        return written;
    }

    /// <summary>
    /// VBScript implicit event dispatch (IE5 semantics): for a DOM event on
    /// an element, look for &lt;id&gt;_&lt;Event&gt; (btn1_OnClick) in the
    /// document's live VBScript session and call it. Also fires
    /// window_onload when the event is a body/window load. Returns true when
    /// a VBScript handler ran. JS handlers are NOT dispatched here — the JS
    /// FireEvent path stays authoritative for them.
    /// </summary>
    public bool FireVbsEvent(DomElement element, string eventName)
    {
        if (!BrowserRuntime.VbScriptEnabled || element == null) return false;
        var document = element.OwnerDocument();
        if (document == null || !_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;

        // "onclick" -> "OnClick"; window.onload -> window_onload.
        string normalized = eventName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
            ? eventName[2..] : eventName;
        if (normalized.Length == 0) return false;
        normalized = char.ToUpperInvariant(normalized[0]) + normalized[1..].ToLowerInvariant();

        // <id>_OnClick or <name>_OnClick for the element and its bubbling
        // ancestors (IE5 binds both).
        for (DomNode? n = element; n is DomElement; n = n.Parent)
        {
            var current = (DomElement)n;
            foreach (var key in new[] { current.GetAttr("id"), current.GetAttr("name") })
            {
                if (!string.IsNullOrEmpty(key) &&
                    (page.FireVbsHandler(session, key + "_On" + normalized) ||
                     page.FireVbsHandler(session, key + "_" + normalized)))
                    return true;
            }
        }

        // window_onload / window_onunload fire on body load events.
        if ((normalized == "Load" || normalized == "Unload") &&
            page.FireVbsHandler(session, "window_" + normalized.ToLowerInvariant()))
            return true;

        return false;
    }

    /// <summary>Fires window_onload (and the body onload wiring) for the
    /// document's VBScript session at parse-complete. Returns true when a
    /// handler ran.</summary>
    public bool FireVbsWindowOnload(DomDocument document)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        return page.FireVbsHandler(session, "window_onload");
    }

    /// <summary>Fires window_onbeforeunload then window_onunload for the
    /// document's VBScript session at real unload time (navigation away or
    /// page close). Returns true when any handler ran. Runs BEFORE the
    /// session teardown so handlers still see a live session.</summary>
    public bool FireVbsWindowUnload(DomDocument document)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        bool ran = page.FireVbsHandler(session, "window_onbeforeunload");
        ran |= page.FireVbsHandler(session, "window_onunload");
        return ran;
    }

    /// <summary>Fires window_onerror for the document's VBScript session
    /// when a VBS runtime error surfaces. Returns true when a handler ran
    /// (era pages logged their own errors this way).</summary>
    public bool FireVbsWindowOnError(DomDocument document)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        return page.FireVbsHandler(session, "window_onerror");
    }

    /// <summary>Fires window_onresize / window_onscroll for the page's VBS
    /// session from the shell's resize and scroll paths.</summary>
    public bool FireVbsWindowEvent(DomDocument document, string eventName)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        return page.FireVbsHandler(session, "window_" + eventName.ToLowerInvariant());
    }

    private void RegisterVbsProcedures(JsInterpreter interpreter, VbsPageState page)
    {
        foreach (string procedure in page.Session!.ProcedureNames)
        {
            string name = procedure;
            interpreter.GlobalScope.Define(name, JsValue.FromFunction(
                new JsFunction((_, args) =>
                {
                    try
                    {
                        var result = page.Session!.Call(name, args.Select(ToVbsVariant).ToArray());
                        return ToJsValue(result);
                    }
                    catch (VbsRuntimeException ex)
                    {
                        ReportVbsError(VbsEngine.ToErrorInfo(ex));
                        return JsValue.Undefined;
                    }
                }, interpreter.GlobalScope, name)));
        }
    }

    private static VbsVariant ToVbsVariant(JsValue value) => value.Type switch
    {
        JsType.Null => VbsVariant.Null,
        JsType.Boolean => VbsVariant.Of(value.GetBool()),
        JsType.Number => VbsVariant.Of(value.GetNumber()),
        JsType.String => VbsVariant.Of(value.GetString()),
        _ => VbsVariant.Empty
    };

    private static JsValue ToJsValue(VbsVariant value) => value.Type switch
    {
        VbVarType.Null => JsValue.Null,
        VbVarType.Empty => JsValue.Undefined,
        VbVarType.Boolean => JsValue.From(value.AsBoolean()),
        VbVarType.Byte => JsValue.From(value.AsByte()),
        VbVarType.Integer => JsValue.From(value.AsInt16()),
        VbVarType.Long => JsValue.From(value.AsInt32()),
        VbVarType.Single => JsValue.From(value.AsSingle()),
        VbVarType.Double => JsValue.From(value.AsDouble()),
        VbVarType.Currency => JsValue.From((double)value.AsDecimal()),
        VbVarType.String => JsValue.From(value.AsString()),
        _ => JsValue.Undefined
    };

    private void ReportVbsError(VbsErrorInfo error)
    {
        string message = error.ToString();
        // window_onerror sees the error first (era pages logged their own);
        // its return value does not suppress reporting in this shell.
        if (_document != null)
        {
            try { FireVbsWindowOnError(_document); }
            catch { /* the error reporter must never throw */ }
        }
        // Attach the page URL so unknown-member/438 events identify their
        // page (checklist §13: era console entries carried the document).
        string pageUrl = _document?.BaseUrl?.ToAbsolute() ?? "";
        PageInspector.PublishConsole("error",
            $"VBScript error: {Engine.Js.DomBindings.FormatVbsConsoleError(message, pageUrl)}",
            DateTime.Now);
        SetStatus($"VBScript error: {message}");
    }

    private void ApplyVbsDocumentWrite(DomDocument document, string markup)
    {
        if (document.BaseUrl == null) return;
        var replacement = Engine.Html.HtmlParser.Parse(markup, document.BaseUrl, document.Cookies);
        foreach (var child in document.Children.ToList())
            child.Parent = null;
        document.Children.Clear();
        document.MarkStyleRulesChanged();
        foreach (var child in replacement.Children.ToList())
            document.AppendChild(child);

        document.Title = replacement.Title;
        document.BaseTarget = replacement.BaseTarget;
        document.MetaRefresh = replacement.MetaRefresh;
        document.BodyTextColor = replacement.BodyTextColor;
        document.BodyLinkColor = replacement.BodyLinkColor;
        document.BodyVLinkColor = replacement.BodyVLinkColor;
        document.BodyALinkColor = replacement.BodyALinkColor;
        document.BodyBackground = replacement.BodyBackground;
        document.BaseFontSize = replacement.BaseFontSize;
        document.Charset = replacement.Charset;

        if (ReferenceEquals(document, _document))
            ReflowDocument();
    }

    private sealed class VbsPageState
    {
        public readonly StringBuilder WriteBuffer = new();
        public readonly VbsDocumentObject DocumentObject;
        public VbsSession? Session;
        public readonly DomDocument Document;
        /// Null for the top-level page.
        public FrameNavigation? Frame;
        /// The page's JS interpreter — VBS timer callbacks ride its timer
        /// queue (the shell UI timer pumps TickTimers for both engines).
        public JsInterpreter? Js;

        public VbsPageState(DomDocument document, BrowserCanvas canvas)
        {
            Document = document;
            DocumentObject = new VbsDocumentObject(document, canvas, WriteBuffer, this);
        }

        /// <summary>Fires a VBScript implicit event handler (id_OnClick,
        /// window_onload, …) if the session defines one. Returns true when a
        /// handler ran.</summary>
        public bool FireVbsHandler(VbsSession session, string handlerName)
        {
            if (!session.HasProcedure(handlerName))
                return false;
            try
            {
                session.Call(handlerName);
                return true;
            }
            catch (VbsRuntimeException ex)
            {
                DebugLog.WriteException($"VBS handler {handlerName}", ex);
                return true;
            }
        }
    }

    /// <summary>
    /// The VBScript view of window (IE5 surface): status/defaultStatus,
    /// alert/confirm/prompt, setTimeout/clearTimeout (timers run through
    /// the JS engine's scheduling since VBS has none), execScript routing,
    /// navigator-ish name/opener/closed, close/focus/blur/print routing.
    /// Frames are not exposed here (same-origin shells keep one window).
    /// </summary>
    private sealed class VbsWindowObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        private readonly VbsPageState _page;
        private string _status = "";
        private string _defaultStatus = "";

        private readonly FrameNavigation? _frame;

        public VbsWindowObject(BrowserCanvas canvas, VbsPageState page)
            : this(canvas, page, page.Frame) { }

        private VbsWindowObject(BrowserCanvas canvas, VbsPageState page, FrameNavigation? frame)
        {
            _canvas = canvas;
            _page = page;
            _frame = frame;
        }
        public string VbsTypeName => "Window";

        private IVbsDispatchObject? _location;
        public IVbsDispatchObject Location =>
            _location ??= new VbsLocationObject(_canvas, _frame, () =>
                // This window's own document knows its URL while still parsing.
                ReferenceEquals(_frame, _page.Frame) ? _page.Document.BaseUrl?.ToAbsolute()
                // Another window's URL is only for scripts of the same origin.
                : !Engine.Js.DomBindings.SameOrigin(_page.Document,
                    _frame == null ? _canvas.PageDocument : _frame.Document()) ? null
                : _frame == null ? _canvas.PageDocument?.BaseUrl?.ToAbsolute()
                : _frame.Url());

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "status":
                    value = VbsVariant.Of(_status);
                    return true;
                case "defaultstatus":
                    value = VbsVariant.Of(_defaultStatus);
                    return true;
                case "name":
                    value = VbsVariant.Of(_canvas.FindForm()?.Text ?? "");
                    return true;
                case "closed":
                    value = VbsVariant.Of(_canvas.IsDisposed);
                    return true;
                case "self":
                case "window":
                    value = VbsVariant.Of(this);
                    return true;
                // Frame-busting scripts write top.location, which must leave the frame.
                case "top":
                    value = VbsVariant.Of(_frame == null
                        ? this : new VbsWindowObject(_canvas, _page, null));
                    return true;
                case "parent":
                    value = VbsVariant.Of(_frame == null
                        ? this : new VbsWindowObject(_canvas, _page, _frame.Parent()));
                    return true;
                case "document":
                    value = VbsVariant.Of(_page.DocumentObject);
                    return true;
                case "opener":
                    value = VbsVariant.Empty;   // shell does not wire opener
                    return true;
                case "navigator":
                    value = VbsVariant.Of(new VbsNavigatorObject());
                    return true;
                case "history":
                    value = VbsVariant.Of(new VbsHistoryObject(_canvas, _frame));
                    return true;
                case "location":
                    value = VbsVariant.Of(Location);
                    return true;
                case "screen":
                    value = VbsVariant.Of(new VbsScreenObject(_canvas));
                    return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                // top.location = "url" is short for top.location.href.
                case "location":
                    return Location.TrySetMember("href", value);
                case "status":
                    _status = value.ToStringVariant();
                    _canvas.UpdateStatusText(_status);
                    return true;
                case "defaultstatus":
                    _defaultStatus = value.ToStringVariant();
                    _canvas.UpdateStatusText(_defaultStatus);
                    return true;
                case "name":
                    _canvas.UpdateDocumentTitle(value.ToStringVariant());
                    return true;
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "alert":
                    _canvas.MsgBox(args.Length > 0 ? args[0].ToStringVariant() : "",
                        VbsMsgBoxButtons.OkOnly, "");
                    return true;
                case "confirm":
                    result = VbsVariant.Of(_canvas.MsgBox(
                        args.Length > 0 ? args[0].ToStringVariant() : "",
                        VbsMsgBoxButtons.OkCancel, "") != VbsMsgBoxResult.Cancel);
                    return true;
                case "prompt":
                {
                    // Era prompt via the host InputBox surface.
                    string? input = _canvas.InputBox(
                        args.Length > 0 ? args[0].ToStringVariant() : "",
                        "VBScript", args.Length > 1 ? args[1].ToStringVariant() : "");
                    result = input == null ? VbsVariant.Empty : VbsVariant.Of(input);
                    return true;
                }
                case "execscript":
                {
                    // VBScript window.execScript: same-engine routing as JS.
                    string code = args.Length > 0 ? args[0].ToStringVariant() : "";
                    string language = args.Length > 1 ? args[1].ToStringVariant() : "vbscript";
                    if (code.Length == 0 || _page.Session == null) return true;
                    if (language.Equals("vbscript", StringComparison.OrdinalIgnoreCase) ||
                        language.Equals("vbs", StringComparison.OrdinalIgnoreCase))
                        _page.Session.TryRun(code, out _);
                    return true;   // JScript exec runs through the JS bindings
                }
                case "close":
                    _canvas.CloseHostWindow();
                    return true;
                case "focus":
                    _canvas.WindowFocus();
                    return true;
                case "blur":
                    _canvas.WindowBlur();
                    return true;
                case "print":
                    _canvas.PrintDocument();
                    return true;
                case "scrollto":
                case "scroll":
                    if (args.Length >= 2)
                        _canvas.ScrollTo((int)args[0].ToDoubleMath(), (int)args[1].ToDoubleMath());
                    return true;
                case "scrollby":
                    if (args.Length >= 2)
                        _canvas.ScrollBy((float)args[0].ToDoubleMath(), (float)args[1].ToDoubleMath());
                    return true;
                case "moveto":
                {
                    // Era popups positioned themselves; the shell owns the
                    // real OS window, so this routes to the host form.
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Location = new System.Drawing.Point(
                            (int)args[0].ToDoubleMath(), (int)args[1].ToDoubleMath());
                    return true;
                }
                case "moveby":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Location = new System.Drawing.Point(
                            form.Location.X + (int)args[0].ToDoubleMath(),
                            form.Location.Y + (int)args[1].ToDoubleMath());
                    return true;
                }
                case "resizeto":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Size = new System.Drawing.Size(
                            Math.Max(200, (int)args[0].ToDoubleMath()),
                            Math.Max(150, (int)args[1].ToDoubleMath()));
                    return true;
                }
                case "resizeby":
                {
                    var form = _canvas.FindForm();
                    if (form != null && args.Length >= 2)
                        form.Size = new System.Drawing.Size(
                            Math.Max(200, form.Width + (int)args[0].ToDoubleMath()),
                            Math.Max(150, form.Height + (int)args[1].ToDoubleMath()));
                    return true;
                }
                case "settimeout":
                case "setinterval":
                {
                    // Era pages used setTimeout from VBScript with a GetRef
                    // (or a string of code). The callback rides the JS timer
                    // queue: the shell's UI timer pumps TickTimers(), which
                    // invokes the closure below, which calls back into the
                    // VBS session. Both string and GetRef forms fire.
                    bool repeat = name.Equals("setinterval", StringComparison.OrdinalIgnoreCase);
                    if (_page.Session is not { } session) { result = VbsVariant.FromLong(0); return true; }
                    string? procName = null;
                    VbsGetRefObject? getRef = null;
                    if (args.Length > 0)
                    {
                        if (args[0].Type == VbVarType.Object &&
                            args[0].AsObject() is VbsGetRefObject gr)
                            getRef = gr;
                        else
                            procName = args[0].ToStringVariant();
                    }
                    int delay = args.Length > 1 ? (int)args[1].ToDoubleMath() : 0;
                    var canvas = _canvas;
                    var page = _page;
                    var callback = new JsFunction((_, _) =>
                    {
                        if (page.Session is not { } live) return JsValue.Undefined;
                        if (getRef != null) { getRef.TryInvokeDefault(Array.Empty<VbsVariant>(), out _); }
                        else if (procName != null)
                        {
                            // A string names a VBS procedure when one exists
                            // (era idiom: setTimeout "myProc", 500); otherwise
                            // it is a line of VBS code (setTimeout "x = 1+1").
                            if (live.HasProcedure(procName)) live.Call(procName);
                            else live.TryRun(procName, out _);
                        }
                        return JsValue.Undefined;
                    }, canvas._jsInterpreter is { } jsInterp ? jsInterp.GlobalScope : new JsScope(), "vbs-timer");
                    int id = canvas._jsInterpreter?.SetTimeout(JsValue.FromFunction(callback), delay, repeat) ?? 0;
                    result = VbsVariant.FromLong(id);
                    return true;
                }
                case "cleartimeout":
                case "clearinterval":
                    if (args.Length > 0)
                        _canvas._jsInterpreter?.ClearTimer((int)args[0].ToDoubleMath());
                    return true;
            }
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>window.navigator for VBScript pages — read-only UA facts.</summary>
    private sealed class VbsNavigatorObject : IVbsDispatchObject
    {
        public string VbsTypeName => "navigator";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "appname":
                    value = VbsVariant.Of(BrowserRuntime.UserAgent.Contains("MSIE")
                        ? "Microsoft Internet Explorer" : "Netscape");
                    return true;
                case "appversion":
                    value = VbsVariant.Of(BrowserRuntime.UserAgent);
                    return true;
                case "useragent":
                    value = VbsVariant.Of(BrowserRuntime.UserAgent);
                    return true;
                case "appcodename":
                    value = VbsVariant.Of("Mozilla");
                    return true;
                case "platform":
                    value = VbsVariant.Of("Win32");
                    return true;
                case "language":
                    value = VbsVariant.Of("en");
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>window.history for VBScript pages — the real navigation
    /// history through the shell's public back/forward (Go maps to the
    /// history entry and requests navigation like the JS side).</summary>
    private sealed class VbsHistoryObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        private readonly FrameNavigation? _frame;
        public VbsHistoryObject(BrowserCanvas canvas, FrameNavigation? frame)
        {
            _canvas = canvas;
            _frame = frame;
        }
        public string VbsTypeName => "history";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                var form = _canvas.FindForm();
                value = _frame != null ? VbsVariant.FromLong(_frame.HistoryLength())
                    : form is Form1 f ? VbsVariant.FromLong(f.HistoryCount) : VbsVariant.FromLong(0);
                return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            if (_frame != null)
            {
                switch (name.ToLowerInvariant())
                {
                    case "back": _frame.Go(-1); return true;
                    case "forward": _frame.Go(1); return true;
                    case "go":
                        _frame.Go(args.Length > 0 ? (int)args[0].ToDoubleMath() : 0);
                        return true;
                }
                return false;
            }
            switch (name.ToLowerInvariant())
            {
                case "back":
                {
                    if (_canvas.FindForm() is Form1 f) f.NavigateBack();
                    return true;
                }
                case "forward":
                {
                    if (_canvas.FindForm() is Form1 f) f.NavigateForward();
                    return true;
                }
                case "go":
                {
                    int n = args.Length > 0 ? (int)args[0].ToDoubleMath() : 0;
                    if (n == 0)
                    {
                        // Go(0) = reload the current page.
                        if (_canvas.FindForm() is Form1 f && f.HistoryCurrent is { } cur)
                            f.NavigateTo(cur);
                        return true;
                    }
                    if (n < 0)
                    {
                        if (_canvas.FindForm() is Form1 f)
                            for (int i = 0; i < -n; i++) f.NavigateBack();
                    }
                    else
                    {
                        if (_canvas.FindForm() is Form1 f)
                            for (int i = 0; i < n; i++) f.NavigateForward();
                    }
                    return true;
                }
            }
            return false;
        }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>window.location for VBScript pages: href reads the current
    /// URL and a write navigates; protocol/host/port/read-only pieces come
    /// from the parsed current URL. Era pages did location.href = "..." both
    /// ways and read location.protocol/host.</summary>
    private sealed class VbsLocationObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        private readonly FrameNavigation? _frame;
        private readonly Func<string?> _url;
        public VbsLocationObject(BrowserCanvas canvas, FrameNavigation? frame,
                                 Func<string?> url)
        {
            _canvas = canvas;
            _frame = frame;
            _url = url;
        }
        public string VbsTypeName => "location";

        private string CurrentUrl => _url() ?? "about:blank";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            var url = Retro96.Engine.Network.ParsedUrl.Parse(CurrentUrl);
            switch (name.ToLowerInvariant())
            {
                case "href":
                    value = VbsVariant.Of(CurrentUrl);
                    return true;
                case "protocol":
                    value = VbsVariant.Of(url.Scheme + ":");
                    return true;
                case "host":
                    value = VbsVariant.Of(url.Host);
                    return true;
                case "hostname":
                    value = VbsVariant.Of(url.Host);
                    return true;
                case "port":
                    value = VbsVariant.Of(url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return true;
                case "pathname":
                case "path":
                    value = VbsVariant.Of(url.Path ?? "/");
                    return true;
                case "search":
                    value = VbsVariant.Of(string.IsNullOrEmpty(url.Query) ? "" : "?" + url.Query);
                    return true;
                case "hash":
                    value = VbsVariant.Of(string.IsNullOrEmpty(url.Fragment) ? "" : "#" + url.Fragment);
                    return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
            {
                if (_frame != null)
                {
                    _frame.Navigate(value.ToStringVariant());
                    return true;
                }
                _canvas.NavigateTo(value.ToStringVariant());
                return true;
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "tostring":
                    result = VbsVariant.Of(CurrentUrl);
                    return true;
                // location.reload/replace navigate to the given/current URL.
                case "reload":
                    if (_frame != null)
                        _frame.Go(0);
                    else if (_canvas.FindForm() is Form1 f && f.HistoryCurrent is { } cur)
                        f.NavigateTo(cur);
                    return true;
                case "replace":
                    if (args.Length > 0 && _frame != null)
                        _frame.Navigate(args[0].ToStringVariant());
                    else if (args.Length > 0)
                        _canvas.NavigateTo(args[0].ToStringVariant());
                    return true;
            }
            return false;
        }

        public bool TryGetDefault(out VbsVariant value)
        { value = VbsVariant.Of(CurrentUrl); return true; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>window.screen for VBScript pages — real shell metrics.</summary>
    private sealed class VbsScreenObject : IVbsDispatchObject
    {
        private readonly BrowserCanvas _canvas;
        public VbsScreenObject(BrowserCanvas canvas) => _canvas = canvas;
        public string VbsTypeName => "screen";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "width":
                    value = VbsVariant.FromLong((long)_canvas.Width);
                    return true;
                case "height":
                    value = VbsVariant.FromLong((long)_canvas.Height);
                    return true;
                case "colordepth":
                case "bufferdepth":
                    value = VbsVariant.FromLong(32);
                    return true;
                case "availwidth":
                case "availheight":
                    // The canvas IS the available screen for a page script.
                    value = VbsVariant.FromLong((long)_canvas.Height);
                    if (name.ToLowerInvariant() == "availwidth")
                        value = VbsVariant.FromLong((long)_canvas.Width);
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>Converts a DOM element to the VBScript variant surface.</summary>
    private static VbsVariant ToVbsElementValue(DomElement element, BrowserCanvas canvas,
                                                VbsPageState page)
        => VbsVariant.Of(new VbsElementObject(element, canvas, page));

    // ── VBScript DOM bridge ────────────────────────────────────────────────
    // Mirrors the JS DomBindings where the two hosts overlap: getElementById,
    // element attribute/value/innerHTML round-trips, document.write/writeln,
    // named form access. VBScript-specific: object members are method calls
    // without parens and property puts via plain assignment.

    private sealed class VbsElementObject : IVbsDispatchObject
    {
        private readonly DomElement _element;
        private readonly BrowserCanvas _canvas;
        private readonly VbsPageState _page;
        public VbsElementObject(DomElement element, BrowserCanvas canvas, VbsPageState page)
        {
            _element = element;
            _canvas = canvas;
            _page = page;
        }
        public string VbsTypeName => "HTMLElement";

        private static readonly HashSet<string> RoutedAttrs = new(StringComparer.OrdinalIgnoreCase)
        {
            "id", "name", "value", "src", "href", "alt", "title", "target",
            "action", "method", "width", "height", "align", "bgcolor",
            "color", "border", "class", "type", "checked", "disabled",
            "maxlength", "size", "rows", "cols", "wrap", "placeholder"
        };

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "tagname":
                    value = VbsVariant.Of(_element.TagName.ToUpperInvariant());
                    return true;
                case "id":
                    value = VbsVariant.Of(_element.GetAttrOrDefault("id", ""));
                    return true;
                case "innerhtml":
                    value = VbsVariant.Of(InnerHtmlOf(_element));
                    return true;
                case "innertext":
                    value = VbsVariant.Of(_element.InnerText);
                    return true;
                case "outerhtml":
                    value = VbsVariant.Of(OuterHtmlOf(_element));
                    return true;
                case "value":
                    value = VbsVariant.Of(CurrentValue());
                    return true;
                case "selectedindex" when _element.TagName == "select":
                {
                    var selected = Engine.Js.DomBindings.ElementWrapper.SelectedOption(_element);
                    value = VbsVariant.FromLong(
                        selected == null ? -1 : Options().IndexOf(selected));
                    return true;
                }
                case "options" when _element.TagName == "select":
                    value = VbsVariant.Of(new VbsElementList(Options(), _canvas, _page));
                    return true;
                case "checked":
                    value = VbsVariant.Of(_element.HasAttr("checked"));
                    return true;
                case "disabled":
                    value = VbsVariant.Of(_element.HasAttr("disabled"));
                    return true;
                case "form":
                {
                    for (DomNode? n = _element.Parent; n != null; n = n.Parent)
                        if (n is DomElement fe && fe.TagName == "form")
                        {
                            value = ToVbsElementValue(fe, _canvas, _page);
                            return true;
                        }
                    value = VbsVariant.Empty;
                    return true;
                }
                case "style":
                    value = VbsVariant.Of(_element.GetAttrOrDefault("style", ""));
                    return true;
                case "document":
                    value = VbsVariant.Of(_page.DocumentObject);
                    return true;
            }

            if (RoutedAttrs.Contains(name))
            {
                value = VbsVariant.Of(_element.GetAttrOrDefault(name, ""));
                return true;
            }

            // A child FORM is reachable by its name/id (document.formName in
            // real IE reached forms this way through any element).
            var form = _element.ElementDescendants().FirstOrDefault(element =>
                element.TagName == "form" &&
                (string.Equals(element.GetAttr("name"), name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(element.GetAttr("id"), name, StringComparison.OrdinalIgnoreCase)));
            if (form != null)
            {
                value = ToVbsElementValue(form, _canvas, _page);
                return true;
            }

            value = default;
            return false;
        }

        private List<DomElement> Options() =>
            Engine.Js.DomBindings.ElementWrapper.OptionsOf(_element).ToList();

        // <select> and <option> keep their value outside the "value"
        // attribute, so share the JS bridge's rules for them.
        private string CurrentValue()
        {
            switch (_element.TagName)
            {
                case "textarea":
                    return _element.InnerText;
                case "select":
                    var selected = Engine.Js.DomBindings.ElementWrapper.SelectedOption(_element);
                    return selected == null
                        ? "" : Engine.Js.DomBindings.ElementWrapper.OptionValue(selected);
                case "option":
                    return Engine.Js.DomBindings.ElementWrapper.OptionValue(_element);
                default:
                    return _element.GetAttrOrDefault("value", "");
            }
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "innerhtml":
                    SetInnerHtml(value);
                    return true;
                case "innertext":
                    foreach (var child in _element.Children.ToList())
                        _element.RemoveChild(child);
                    _element.AppendChild(new DomText(value.ToStringVariant()));
                    _canvas.ReflowDocument();
                    return true;
                case "value":
                {
                    string text = value.Type is VbVarType.Null or VbVarType.Empty
                        ? "" : value.ToStringVariant();
                    if (_element.TagName == "textarea")
                    {
                        foreach (var child in _element.Children.ToList())
                            _element.RemoveChild(child);
                        _element.AppendChild(new DomText(text));
                    }
                    else if (_element.TagName == "select")
                    {
                        Engine.Js.DomBindings.ElementWrapper.SelectByValue(_element, text);
                    }
                    else
                    {
                        _element.SetAttr("value", text);
                    }
                    _canvas.RequestRerender();
                    return true;
                }
                case "selectedindex" when _element.TagName == "select":
                    Engine.Js.DomBindings.ElementWrapper.SelectByIndex(
                        _element, (int)value.ToDoubleMath());
                    _canvas.RequestRerender();
                    return true;
                case "checked":
                {
                    bool on = value.IsConditionTrue();
                    if (on) _element.SetAttr("checked", "checked");
                    else _element.Attrs.Remove("checked");
                    _canvas.RequestRerender();
                    return true;
                }
                case "disabled":
                {
                    bool on = value.IsConditionTrue();
                    if (on) _element.SetAttr("disabled", "disabled");
                    else _element.Attrs.Remove("disabled");
                    _canvas.RequestRerender();
                    return true;
                }
                case "style":
                    _element.SetAttr("style", value.ToStringVariant());
                    _canvas.ReflowDocument();
                    return true;
            }

            if (RoutedAttrs.Contains(name))
            {
                _element.SetAttr(name, value.ToStringVariant());
                _canvas.ReflowDocument();
                return true;
            }
            return false;
        }

        private void SetInnerHtml(VbsVariant value)
        {
            var doc = _element.OwnerDocument();
            var baseUrl = doc?.BaseUrl ?? Engine.Network.ParsedUrl.Parse("about:blank");
            var fragment = Engine.Html.HtmlParser.Parse(
                "<html><body>" + value.ToStringVariant() + "</body></html>",
                baseUrl, doc?.Cookies ?? new Engine.Network.CookieStore());
            var body = fragment.ElementDescendants()
                .FirstOrDefault(e => e.TagName.Equals("body", StringComparison.OrdinalIgnoreCase));
            var source = body != null ? body.Children : fragment.Children;
            foreach (var child in _element.Children.ToList())
                _element.RemoveChild(child);
            foreach (var child in source.ToList())
                _element.AppendChild(child);
            _canvas.ReflowDocument();
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            switch (name.ToLowerInvariant())
            {
                case "options" when _element.TagName == "select":
                    return new VbsElementList(Options(), _canvas, _page)
                        .TryInvokeDefault(args, out result);
                case "getattribute":
                    result = VbsVariant.Of(_element.GetAttrOrDefault(
                        args.Length > 0 ? args[0].ToStringVariant() : "", ""));
                    return true;
                case "setattribute":
                    if (args.Length >= 2)
                    {
                        _element.SetAttr(args[0].ToStringVariant(), args[1].ToStringVariant());
                        _canvas.ReflowDocument();
                    }
                    result = VbsVariant.Empty;
                    return true;
                case "focus":
                    _canvas.ScrollElementIntoView(_element, alignTop: true);
                    _canvas.RequestRerender();
                    result = VbsVariant.Empty;
                    return true;
                case "click":
                    _canvas.RequestRerender();
                    result = VbsVariant.Empty;
                    return true;
                case "submit":
                    _canvas.SubmitForm(_element.TagName == "form"
                        ? _element : null, null);
                    result = VbsVariant.Empty;
                    return true;
            }
            result = default;
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private static string InnerHtmlOf(DomElement element)
    {
        var sb = new StringBuilder();
        foreach (var child in element.Children)
            sb.Append(SerializeNode(child));
        return sb.ToString();
    }

    private static string OuterHtmlOf(DomElement element)
    {
        var sb = new StringBuilder('<' + element.TagName);
        foreach (var (attrName, attrValue) in element.Attrs)
            sb.Append(' ').Append(attrName).Append("=\"").Append(attrValue).Append('\"');
        sb.Append('>');
        sb.Append(InnerHtmlOf(element));
        sb.Append("</").Append(element.TagName).Append('>');
        return sb.ToString();
    }

    private static string SerializeNode(DomNode node)
    {
        if (node is DomText text) return text.Data;
        if (node is not DomElement element) return "";
        return OuterHtmlOf(element);
    }

    private sealed class VbsDocumentObject : IVbsDispatchObject
    {
        private readonly DomDocument _document;
        private readonly BrowserCanvas _canvas;
        private readonly StringBuilder _writeBuffer;
        private readonly VbsPageState _page;
        public VbsDocumentObject(DomDocument document, BrowserCanvas canvas,
                                  StringBuilder writeBuffer, VbsPageState? page = null)
        {
            _document = document;
            _canvas = canvas;
            _writeBuffer = writeBuffer;
            _page = page ?? new VbsPageState(document, canvas);
        }
        public string VbsTypeName => "Document";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "title":
                    value = VbsVariant.Of(_document.Title);
                    return true;
                case "url":
                    value = VbsVariant.Of(_document.BaseUrl?.ToAbsolute() ?? "");
                    return true;
                case "body":
                {
                    var body = _document.ElementDescendants()
                        .FirstOrDefault(e => e.TagName == "body");
                    if (body != null)
                    {
                        value = ToVbsElementValue(body, _canvas, _page);
                        return true;
                    }
                    value = VbsVariant.Empty;
                    return true;
                }
                case "all":
                    value = VbsVariant.Of(new VbsAllCollection(_document, _canvas, _page));
                    return true;
                case "cookie":
                    value = VbsVariant.Of(_document.Cookies.Get(
                        _document.BaseUrl ?? Engine.Network.ParsedUrl.Parse("about:blank")));
                    return true;
            }

            // Named form access: document.formName (DOM-0).
            var form = _document.ElementDescendants().FirstOrDefault(element =>
                element.TagName == "form" &&
                (string.Equals(element.GetAttr("name"), name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(element.GetAttr("id"), name, StringComparison.OrdinalIgnoreCase)));
            if (form != null)
            {
                value = ToVbsElementValue(form, _canvas, _page);
                return true;
            }

            // Any element by id (document.elementId was legal in IE's
            // VBScript through the all-collection fallback).
            var byId = _document.GetElementByIdFast(name);
            if (byId != null)
            {
                value = ToVbsElementValue(byId, _canvas, _page);
                return true;
            }

            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("title", StringComparison.OrdinalIgnoreCase))
            {
                _document.Title = value.ToStringVariant();
                return true;
            }
            if (name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
            {
                _document.Cookies.Set(value.ToStringVariant(),
                    _document.BaseUrl ?? Engine.Network.ParsedUrl.Parse("about:blank"));
                return true;
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            // `document.all("slot")` / `document.body(...)`: resolve the named
            // member first, then apply the call arguments to it.
            if (!name.Equals("write", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("writeln", StringComparison.OrdinalIgnoreCase) &&
                TryGetMember(name, out var member) &&
                member.Type == VbVarType.Object)
            {
                var resolved = member.AsObject()!;
                if (args.Length == 1 && resolved.TryInvoke(args[0].ToStringVariant(), args, out var hit))
                { result = hit; return true; }
            }
            switch (name.ToLowerInvariant())
            {
                case "write":
                case "writeln":
                    foreach (var arg in args)
                        _writeBuffer.Append(arg.Type == VbVarType.Null ? "" : arg.ToStringVariant());
                    if (name.Equals("writeln", StringComparison.OrdinalIgnoreCase))
                        _writeBuffer.Append("\r\n");
                    result = VbsVariant.Empty;
                    return true;
                case "getelementbyid":
                {
                    string id = args.Length > 0 ? args[0].ToStringVariant() : "";
                    var el = _document.GetElementByIdFast(id);
                    result = el != null
                        ? ToVbsElementValue(el, _canvas, _page)
                        : VbsVariant.Null;
                    return true;
                }
                case "getelementsbyname":
                {
                    string want = args.Length > 0 ? args[0].ToStringVariant() : "";
                    var matches = _document.ElementDescendants()
                        .Where(e => string.Equals(e.GetAttr("name"), want, StringComparison.Ordinal))
                        .ToList();
                    result = VbsVariant.Of(new VbsElementList(matches, _canvas, _page));
                    return true;
                }
                case "getelementsbytagname":
                {
                    string tag = args.Length > 0 ? args[0].ToStringVariant().ToLowerInvariant() : "";
                    var matches = _document.ElementDescendants()
                        .Where(e => e.TagName == tag)
                        .ToList();
                    result = VbsVariant.Of(new VbsElementList(matches, _canvas, _page));
                    return true;
                }
                case "createelement":
                {
                    string tag = args.Length > 0 ? args[0].ToStringVariant() : "div";
                    result = ToVbsElementValue(new DomElement(tag), _canvas, _page);
                    return true;
                }
                case "open":
                    _writeBuffer.Clear();
                    result = VbsVariant.Empty;
                    return true;
                case "close":
                    result = VbsVariant.Empty;
                    return true;
            }
            result = default;
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>document.all for VBScript: item access by index, id or
    /// name; length; tags(). Mirrors the JS LegacyDomCollection surface.</summary>
    private sealed class VbsAllCollection : IVbsDispatchObject
    {
        private readonly DomDocument _document;
        private readonly BrowserCanvas _canvas;
        private readonly VbsPageState _page;
        public VbsAllCollection(DomDocument document, BrowserCanvas canvas, VbsPageState page)
        {
            _document = document;
            _canvas = canvas;
            _page = page;
        }
        public string VbsTypeName => "HTMLCollection";

        private List<DomElement> Snapshot() =>
            _document.ElementDescendants().ToList();

        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                value = VbsVariant.FromLong(Snapshot().Count);
                return true;
            }
            // Index by ordinal string (all("0")) or by id/name.
            if (int.TryParse(name, out int index))
            {
                var list = Snapshot();
                if (index >= 0 && index < list.Count)
                {
                    value = ToVbsElementValue(list[index], _canvas, _page);
                    return true;
                }
                value = VbsVariant.Empty;
                return true;
            }
            var byId = _document.GetElementByIdFast(name);
            if (byId != null)
            {
                value = ToVbsElementValue(byId, _canvas, _page);
                return true;
            }
            var byName = _document.ElementDescendants().FirstOrDefault(e =>
                string.Equals(e.GetAttr("name"), name, StringComparison.Ordinal));
            if (byName != null)
            {
                value = ToVbsElementValue(byName, _canvas, _page);
                return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value) => false;

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            if (name.Equals("item", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("tags", StringComparison.OrdinalIgnoreCase))
            {
                // all.item(i) and all.tags("div") — reuse the id/name lookup.
                string key = args.Length > 0 ? args[0].ToStringVariant() : "";
                return TryGetMember(key, out result);
            }
            // all("navHome") — default-style call through TryInvoke.
            if (args.Length == 1)
                return TryGetMember(args[0].ToStringVariant(), out result);
            result = default;
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        {
            if (args.Length == 1)
                return TryGetMember(args[0].ToStringVariant(), out result);
            result = default;
            return false;
        }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Snapshot().Select(e => ToVbsElementValue(e, _canvas, _page)); return true; }
    }

    /// <summary>A named-element result list (getElementsByName/TagName).</summary>
    private sealed class VbsElementList : IVbsDispatchObject
    {
        private readonly List<DomElement> _elements;
        private readonly BrowserCanvas _canvas;
        private readonly VbsPageState _page;
        public VbsElementList(List<DomElement> elements, BrowserCanvas canvas, VbsPageState page)
        {
            _elements = elements;
            _canvas = canvas;
            _page = page;
        }
        public string VbsTypeName => "HTMLCollection";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                value = VbsVariant.FromLong(_elements.Count);
                return true;
            }
            if (int.TryParse(name, out int index) && index >= 0 && index < _elements.Count)
            {
                value = ToVbsElementValue(_elements[index], _canvas, _page);
                return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            string key = args.Length > 0 ? args[0].ToStringVariant() : "";
            return TryGetMember(key, out result);
        }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        {
            if (args.Length == 1 && int.TryParse(args[0].ToStringVariant(), out int i) &&
                i >= 0 && i < _elements.Count)
            {
                result = ToVbsElementValue(_elements[i], _canvas, _page);
                return true;
            }
            result = default;
            return false;
        }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = _elements.Select(e => ToVbsElementValue(e, _canvas, _page)); return true; }
    }

    public virtual void CloseHostWindow()
        => FindForm()?.Close();

    public virtual System.Drawing.Size GetOuterSize()
        => FindForm()?.Size ?? System.Drawing.Size.Empty;

    public virtual void GetScreenMetrics(out int width, out int height, out int depth)
    {
        width = 800; height = 600; depth = 8;
        try
        {
            var scr = Screen.FromControl(this);
            width = scr.Bounds.Width;
            height = scr.Bounds.Height;
            depth = scr.BitsPerPixel;
        }
        catch { /* headless / no screen handle — era defaults */ }
    }

    /// <summary>
    /// Modal JavaScript prompt dialog (era-style): label, input line,
    /// OK/Cancel.  Cancel (or closing the dialog) returns null — the
    /// JS-visible "user hit Cancel" of the era.
    /// </summary>
    private static class PromptDialog
    {
        public static string? Show(IWin32Window? owner, string message, string defaultValue,
                                   string title)
        {
            string? result = null;

            // Geometry comes from the engine-level contract so the
            // "input at least 200x20" bug can be regression-tested
            // headlessly (see Engine/Js/JsDialogGeometry.cs).
            var layout = Engine.Js.JsDialogGeometry.PromptLayout(message, defaultValue);

            using var form = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                StartPosition = FormStartPosition.CenterParent,
                // FIX: every other window in this app (Form1) explicitly sets
                // AutoScaleMode.None because control positions are placed by
                // hand for pixel-accurate era layout, not through the
                // designer's scaling machinery. This dialog is built the
                // same way (bare `new Form`, manual Bounds on each control)
                // but never opted out of the default AutoScaleMode.Font, so
                // WinForms had no recorded baseline to scale FROM and still
                // tried to apply a DPI/font scale factor to controls that
                // were never meant to be scaled — squashing the label into
                // the input box and pushing OK/Cancel past the bottom edge
                // on any machine running above 100% scaling.
                AutoScaleMode = AutoScaleMode.None,
                ClientSize = new System.Drawing.Size(
                    (int)layout.ClientSize.Width, (int)layout.ClientSize.Height),
                Font = new System.Drawing.Font("Segoe UI", 10f),
                ShowInTaskbar = false
            };

            var label = new Label
            {
                Text = message,
                AutoSize = false,
                Bounds = new System.Drawing.Rectangle(
                    (int)layout.Label.X, (int)layout.Label.Y,
                    (int)layout.Label.Width, (int)layout.Label.Height)
            };
            var box = new TextBox
            {
                Text = defaultValue,
                AutoSize = false,
                Bounds = new System.Drawing.Rectangle(
                    (int)layout.Input.X, (int)layout.Input.Y,
                    (int)layout.Input.Width, (int)layout.Input.Height)
            };
            var ok = new Button
            {
                Text = "OK",
                DialogResult = DialogResult.OK,
                Bounds = new System.Drawing.Rectangle(
                    (int)layout.Ok.X, (int)layout.Ok.Y,
                    (int)layout.Ok.Width, (int)layout.Ok.Height)
            };
            var cancel = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Bounds = new System.Drawing.Rectangle(
                    (int)layout.Cancel.X, (int)layout.Cancel.Y,
                    (int)layout.Cancel.Width, (int)layout.Cancel.Height)
            };

            form.Controls.AddRange(new Control[] { label, box, ok, cancel });
            form.AcceptButton = ok;
            form.CancelButton = cancel;

            if (form.ShowDialog(owner) == DialogResult.OK)
                result = box.Text;

            return result;
        }
    }

    private void RemapSelection(LayoutBox newRoot)
    {
        if (_selAnchor == null && _selFocus == null) return;
        _selAnchor = FindMatchingBox(newRoot, _selAnchor);
        _selFocus = FindMatchingBox(newRoot, _selFocus);
        _selAnchorOffset = _selAnchor == null ? 0 :
            Math.Clamp(_selAnchorOffset, 0, GetSelectionBoxTextLength(_selAnchor));
        _selFocusOffset = _selFocus == null ? 0 :
            Math.Clamp(_selFocusOffset, 0, GetSelectionBoxTextLength(_selFocus));
        if (_selAnchor == null || _selFocus == null ||
            IsSelectionExcludedElement(_selAnchor?.Element) ||
            IsSelectionExcludedElement(_selFocus?.Element))
            ClearPageSelection();
    }

    private void RemapFrameSelection(FrameView frameView, LayoutBox newRoot)
    {
        if (ReferenceEquals(_selectionFrame, frameView))
        {
            var oldAnchor = _selAnchor;
            var oldFocus = _selFocus;
            _selAnchor = FindMatchingBox(newRoot, oldAnchor);
            _selFocus = FindMatchingBox(newRoot, oldFocus);
            _selAnchorOffset = _selAnchor == null ? 0 :
                Math.Clamp(_selAnchorOffset, 0, GetSelectionBoxTextLength(_selAnchor));
            _selFocusOffset = _selFocus == null ? 0 :
                Math.Clamp(_selFocusOffset, 0, GetSelectionBoxTextLength(_selFocus));
            if (_selAnchor == null || _selFocus == null ||
                IsSelectionExcludedElement(_selAnchor?.Element) ||
                IsSelectionExcludedElement(_selFocus?.Element))
                ClearPageSelection();
        }

        if (ReferenceEquals(_pendingSelectionFrame, frameView) && _pendingSelectionAnchor != null)
        {
            _pendingSelectionAnchor = FindMatchingBox(newRoot, _pendingSelectionAnchor);
            _pendingSelectionAnchorOffset = _pendingSelectionAnchor == null ? 0 :
                Math.Clamp(_pendingSelectionAnchorOffset, 0, GetSelectionBoxTextLength(_pendingSelectionAnchor));
            if (_pendingSelectionAnchor == null)
                _pendingSelectionFrame = null;
        }
    }

    private static LayoutBox? FindMatchingBox(LayoutBox root, LayoutBox? old)
    {
        if (old?.Element == null) return null;

        // Layout boxes are disposable: hover/focus changes can rebuild the
        // entire tree while a page selection is still active.  Recover the
        // endpoint from stable DOM identity plus text/position rather than
        // assuming the first matching fragment is the same one.  This is
        // especially important for wrapped text and repeated identical runs.
        string text = old.TextRun ?? "";
        bool oldIsControl = old.BoxType == BoxType.Replaced &&
            IsPageSelectableControl(old.Element);
        var candidates = root.Descendants()
            .Where(b => ReferenceEquals(b.Element, old.Element) &&
                        (!string.IsNullOrEmpty(b.TextRun) ||
                         (oldIsControl && b.BoxType == BoxType.Replaced &&
                          IsPageSelectableControl(b.Element))))
            .ToList();
        if (candidates.Count == 0) return null;

        if (oldIsControl)
        {
            return candidates
                .OrderBy(b => Math.Abs(b.X - old.X) + Math.Abs(b.Y - old.Y))
                .FirstOrDefault();
        }

        var exact = candidates.Where(b => b.TextRun == text).ToList();
        if (exact.Count == 0) exact = candidates;

        return exact
            .OrderBy(b => Math.Abs(b.X - old.X) + Math.Abs(b.Y - old.Y))
            .FirstOrDefault();
    }

    private void RemapFramesToNewRoot(LayoutBox newRoot)
    {
        if (_frames.Count == 0) return;

        var newBoxes = newRoot.Descendants()
            .Where(b => b.BoxType == BoxType.Frame && b.Element != null)
            .ToList();

        var focusedElem = _focusedFrame?.Element;

        var remapped = new Dictionary<LayoutBox, FrameView>();
        var dropped = new List<FrameView>();
        foreach (var kvp in _frames)
        {
            var newBox = newBoxes.FirstOrDefault(b => b.Element == kvp.Key.Element);
            var view = kvp.Value;
            if (newBox == null)
            {
                dropped.Add(view);
                continue;
            }
            // Re-resolve the frame document against its new CSS viewport before
            // rebuilding it. Zoom/resize changes a frame's logical width, so
            // percentage sizes, wrapping and other viewport-dependent styles
            // must be recalculated rather than reusing the old frame layout.
            if (newBox.Width > 0 && newBox.Height > 0)
            {
                try { Engine.Css.StyleResolver.Resolve(view.Document, Math.Max(1, (int)MathF.Round(newBox.Width))); }
                catch { /* keep the frame document's current styles */ }
                var rebuiltFrameRoot = LayoutEngineApi.BuildLayoutTree(
                    view.Document, Math.Max(1, newBox.Width), Math.Max(1, newBox.Height));
                RemapFrameSelection(view, rebuiltFrameRoot);
                view.RootBox = rebuiltFrameRoot;
            }
            RemapChildFrames(view);
            remapped[newBox] = view;
        }

        // FIX: frames that vanished from the new layout leaked their bitmaps.
        foreach (var view in dropped)
            DisposeFrameView(view);

        _frames.Clear();
        foreach (var kvp in remapped)
            _frames[kvp.Key] = kvp.Value;

        _focusedFrame = focusedElem != null
            ? newBoxes.FirstOrDefault(b => b.Element == focusedElem)
            : null;
    }

    /// <summary>
    /// After a relayout rebuilds a frame's own layout tree, the stored
    /// nested-frame boxes are stale. Re-find each child by DOM identity and
    /// rebuild the child document at its NEW viewport size as well. This keeps
    /// nested frame/iframe layout and selection geometry synchronized with
    /// top-level zoom and resize operations.
    /// </summary>
    private void RemapChildFrames(FrameView view)
    {
        if (view.RootBox == null) return;
        if (view.ChildFrames.Count == 0) return;

        var remapped = new List<(LayoutBox, FrameView)>();
        foreach (var (oldBox, childView) in view.ChildFrames)
        {
            var el = oldBox.Element;
            var newBox = el == null ? null
                : view.RootBox.Descendants()
                    .FirstOrDefault(b => b.BoxType == BoxType.Frame && b.Element == el);
            if (newBox == null)
            {
                DisposeFrameView(childView);
                continue;
            }

            if (newBox.Width > 0 && newBox.Height > 0)
            {
                try { Engine.Css.StyleResolver.Resolve(childView.Document, Math.Max(1, (int)MathF.Round(newBox.Width))); }
                catch { /* keep the frame document's current styles */ }
                var rebuiltChildRoot = LayoutEngineApi.BuildLayoutTree(
                    childView.Document, Math.Max(1, newBox.Width), Math.Max(1, newBox.Height));
                RemapFrameSelection(childView, rebuiltChildRoot);
                childView.RootBox = rebuiltChildRoot;
            }

            RemapChildFrames(childView);
            remapped.Add((newBox, childView));
        }

        view.ChildFrames = remapped;
    }

    public LayoutBox? FindFrameBox(DomElement frameElem)
    {
        if (_rootBox == null) return null;
        foreach (var b in _rootBox.Descendants())
            if (b.BoxType == BoxType.Frame && b.Element == frameElem)
                return b;
        return null;
    }

    public void SetFrame(LayoutBox frameBox, FrameView view)
    {
        foreach (var stale in _frames
                     .Where(entry => !ReferenceEquals(entry.Key, frameBox) &&
                         (ReferenceEquals(entry.Value, view) ||
                          (frameBox.Element != null &&
                           ReferenceEquals(entry.Key.Element, frameBox.Element))))
                     .ToArray())
        {
            _frames.Remove(stale.Key);
            if (!ReferenceEquals(stale.Value, view))
            {
                InvalidateFrameDisplayList(stale.Value);
                DisposeFrameView(stale.Value);
            }
        }

        if (_frames.TryGetValue(frameBox, out var old) && !ReferenceEquals(old, view))
        {
            InvalidateFrameDisplayList(old);
            DisposeFrameView(old);
        }
        InvalidateFrameDisplayList(view);
        _frames[frameBox] = view;
        UpdateFrameMetrics(frameBox, view);
        CheckAndStartTimers();
        // Invalidate alone would redraw the last published frame.
        RequestRerender();
    }

    private void InvalidateFrameDisplayList(FrameView view)
    {
        if (_frameDisplayLists.Remove(view, out var picture))
            picture.Dispose();
        if (_frameRasterizedDisplayLists.Remove(view, out var raster))
            raster.Dispose();
        _frameDisplayListSizes.Remove(view);
        _frameDynamicEmbeds.Remove(view);
        _frameAnimatedSubtrees.Remove(view);
        _frameAnimatedImages.Remove(view);
        _frameFixedBoxes.Remove(view);
    }

    public bool HasFrames => _frames.Count > 0;

    public IEnumerable<(LayoutBox Box, FrameView View)> Frames
    {
        get
        {
            foreach (var kvp in _frames)
                yield return (kvp.Key, kvp.Value);
        }
    }

    public bool TryFindParentFrame(FrameView target, out FrameView? parent, out LayoutBox? childBox)
    {
        foreach (var (_, view) in _frames)
        {
            if (TryFindParentFrameRecursive(view, target, out parent, out childBox))
                return true;
        }
        parent = null;
        childBox = null;
        return false;
    }

    /// <summary>Find the frame's immediate host, including top-level frames.</summary>
    public bool TryFindFrameHost(FrameView target, out FrameView? parent, out LayoutBox? box)
    {
        foreach (var (topBox, topView) in _frames)
        {
            if (ReferenceEquals(topView, target))
            {
                parent = null; box = topBox; return true;
            }
            if (TryFindFrameHostRecursive(topView, target, out parent, out box))
                return true;
        }
        parent = null; box = null; return false;
    }

    private static bool TryFindFrameHostRecursive(FrameView current, FrameView target,
                                                   out FrameView? parent, out LayoutBox? box)
    {
        foreach (var (childBox, childView) in current.ChildFrames)
        {
            if (ReferenceEquals(childView, target))
            { parent = current; box = childBox; return true; }
            if (TryFindFrameHostRecursive(childView, target, out parent, out box))
                return true;
        }
        parent = null; box = null; return false;
    }

    private bool TryFindFrameViewByDocument(DomDocument document,
                                            out FrameView? view, out FrameView? parent,
                                            out LayoutBox? box)
    {
        foreach (var (topBox, topView) in _frames)
        {
            if (ReferenceEquals(topView.Document, document))
            { view = topView; parent = null; box = topBox; return true; }
            if (TryFindFrameViewByDocumentRecursive(topView, document, out view, out parent, out box))
                return true;
        }
        view = null; parent = null; box = null; return false;
    }

    private static bool TryFindFrameViewByDocumentRecursive(FrameView current, DomDocument document,
                                                              out FrameView? view, out FrameView? parent,
                                                              out LayoutBox? box)
    {
        foreach (var (childBox, childView) in current.ChildFrames)
        {
            if (ReferenceEquals(childView.Document, document))
            { view = childView; parent = current; box = childBox; return true; }
            if (TryFindFrameViewByDocumentRecursive(childView, document, out view, out parent, out box))
                return true;
        }
        view = null; parent = null; box = null; return false;
    }

    public void ClearChildFrames(FrameView view)
    {
        InvalidateDisplayLists();
        foreach (var (_, child) in view.ChildFrames) DisposeFrameView(child);
        view.ChildFrames.Clear();
    }

    public void RecomposeFrameTree(FrameView view) => RunOnEngine(() =>
    {
        if (view != null && TryFindFrameHost(view, out _, out var box) && box != null)
            UpdateFrameMetrics(box, view);
        // Published frames carry their own scroll offsets, so a repaint alone
        // would draw the old position.
        _framePublishedForCurrentLists = false;
    });

    private static bool TryFindParentFrameRecursive(FrameView current, FrameView target,
                                                    out FrameView? parent, out LayoutBox? childBox)
    {
        foreach (var (box, child) in current.ChildFrames)
        {
            if (ReferenceEquals(child, target))
            {
                parent = current;
                childBox = box;
                return true;
            }
            if (TryFindParentFrameRecursive(child, target, out parent, out childBox))
                return true;
        }
        parent = null;
        childBox = null;
        return false;
    }

    public System.Drawing.Size GetViewportSize()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        // A zoomed frameset overflows, so its bars need room on screen too.
        bool useTopLevelScrollbars = !IsTopLevelFrameset || IsGestureZoomActive;
        if (useTopLevelScrollbars && _showVerticalScrollbar)
            w = Math.Max(0, w - (int)TopScrollbarExtent);
        if (useTopLevelScrollbars && _showHorizontalScrollbar)
            h = Math.Max(0, h - (int)TopScrollbarExtent);
        return new System.Drawing.Size(w, h);
    }

    /// <summary>CSS viewport used by layout zoom.
    /// This is deliberately different from the physical paint viewport so
    /// text wrapping/flow changes instead of scaling a screenshot. </summary>
    /// <summary>Layout viewport readable from any thread. ClientSize is a
    /// cross-thread READ (legal); the scrollbar flags are written by the
    /// engine and read here without locking — worst case a paint uses the
    /// previous visibility, corrected next publish. No synchronous UI
    /// marshalling: the UI thread may be joining the engine at teardown.
    /// </summary>
    public System.Drawing.Size GetLayoutViewportSizeThreadSafe()
    {
        try
        {
            int w = Math.Max(1, ClientSize.Width);
            int h = Math.Max(1, ClientSize.Height);
            bool useTopLevelScrollbars = !IsTopLevelFrameset;
            if (useTopLevelScrollbars && _showVerticalScrollbar)
                w = Math.Max(0, w - (int)TopScrollbarExtent);
            if (useTopLevelScrollbars && _showHorizontalScrollbar)
                h = Math.Max(0, h - (int)TopScrollbarExtent);
            float zoom = Math.Max(0.25f, _layoutZoom);
            return new System.Drawing.Size(
                Math.Max(1, (int)MathF.Floor(w / zoom)),
                Math.Max(1, (int)MathF.Floor(h / zoom)));
        }
        catch
        {
            return new System.Drawing.Size(800, 600);
        }
    }

    public System.Drawing.Size GetLayoutViewportSize()
    {
        if (IsGestureZoomActive &&
            _lastLayoutWidth > 0 && _lastLayoutHeight > 0)
            return new System.Drawing.Size(_lastLayoutWidth, _lastLayoutHeight);

        return GetLayoutViewportSizeForScrollbarState(
            _showVerticalScrollbar, _showHorizontalScrollbar, _layoutZoom);
    }

    private System.Drawing.Size GetLayoutViewportSizeForScrollbarState(
        bool verticalScrollbar, bool horizontalScrollbar, float zoom)
    {
        bool useTopLevelScrollbars = !IsTopLevelFrameset;
        int width = Math.Max(1, ClientSize.Width -
            (useTopLevelScrollbars && verticalScrollbar ? (int)TopScrollbarExtent : 0));
        int height = Math.Max(1, ClientSize.Height -
            (useTopLevelScrollbars && horizontalScrollbar ? (int)TopScrollbarExtent : 0));
        float safeZoom = Math.Max(0.25f, float.IsFinite(zoom) ? zoom : 1f);
        return new System.Drawing.Size(
            Math.Max(1, (int)MathF.Floor(width / safeZoom)),
            Math.Max(1, (int)MathF.Floor(height / safeZoom)));
    }

    private static (float Width, float Height) GetDocumentContentExtent(
        LayoutBox rootBox, float viewportWidth, float viewportHeight)
    {
        float width = Math.Max(1f, Math.Max(viewportWidth, rootBox.Width));
        float height = Math.Max(1f, Math.Max(viewportHeight, rootBox.Height));

        var verticalBars = new Dictionary<LayoutBox, bool>();
        foreach (var box in rootBox.Descendants())
        {
            if (ReferenceEquals(box, rootBox) || box.IsInFixedSubtree) continue;
            width = Math.Max(width, box.ScrollableRightUsing(verticalBars));
            height = Math.Max(height, box.ClipBottomToAncestors(box.Y + Math.Max(0f, box.Height)));
        }

        return (width, height);
    }

    public void SetBoxOutlines(bool show)
    {
        _showBoxOutlines = show;
        RequestRerender();
    }

    public void ClearForNavigation()
    {
        _pageStatus = "";
        _linkStatusElement = null;
        // Engine-owned interaction state (focus, press, selection) — route
        // through the engine dispatcher. Inline in headless mode and after
        // ShutdownEngine (dispatcher resets to Inline), queued when called
        // from the UI thread mid-session.
        RunOnEngine(ClearForNavigationCore);
    }

    private void ClearForNavigationCore()
    {
        // Keep the currently committed page and its scroll position visible
        // while the next document is being parsed, styled, and laid out.
        // SetPage invalidates these display lists when the replacement is
        // ready to be installed.
        _focusedInput = null;
        _focusedInputFrame = null;
        _fieldDragging = false;
        _fieldValueAtFocus = null;
        _pressedControl = null;
        _pressedControlFrame = null;
        ClearPageSelection();
        _selecting = false;
        _lastTextClickBox = null;
        _lastTextClickElement = null;
        _lastTextClickFrame = null;
        _lastTextClickTicks = 0;
        _textClickCount = 0;
        _lastHoveredElement = null;
        _lastHoveredFrame = null;
        _embeddedMidiElement = null;
        _embeddedMidiPressedAction = null;
        _embeddedMidiVolumeDragging = false;
        _embeddedMidiRect = RectangleF.Empty;
        ClearFindState();
        UpdateScrollBars();
        Invalidate();
    }

    private Bitmap? ResolveEmbeddedContent(DomElement element, LayoutBox box, bool printRendering)
    {
        return EmbeddedFrameResolver?.Invoke(element, box, printRendering);
    }

    private bool RenderEmbeddedCanvas(SKCanvas canvas, DomElement element, LayoutBox box, bool printRendering)
    {
        return EmbeddedCanvasResolver?.Invoke(canvas, element, box, printRendering) == true;
    }

    public void ReRenderPage(FontCache fontCache, ImageCache imageCache,
                             ResourceLoader resourceLoader, bool keepCleanLists = false)
    {
        if (_rootBox == null || _document == null) return;

        // Incremental layout produced focused paint rects (old+new bounds of
        // moved/re-laid boxes): re-record the display list but keep every
        // raster tile the rects don't touch — same shape as
        // TryRepaintChangedAreas.  A full rebuild leaves the list empty and
        // the pre-existing wholesale invalidate runs unchanged.
        var incrementalRects = Engine.Layout.LayoutInvalidation.TakePaintRects();
        if (incrementalRects.Count > 0 && !_displayListsDirty)
        {
            NoteRebuildCause();
            _rootDisplayList?.Dispose();
            _rootDisplayList = null;
            _rootCompositor?.KeepBlocksOnNextRecord();
            DiscardRootTiles(incrementalRects);
            _documentContentExtentDirty = true;
            _rootDynamicEmbedsCached = false;
            _rootAnimatedSubtreesCached = false;
            _rootAnimatedImagesCached = false;
            _rootFixedBoxesCached = false;
        }
        else if (!keepCleanLists || _displayListsDirty)
        {
            InvalidateDisplayLists();
        }
        foreach (var (box, view) in _frames)
            UpdateFrameMetrics(box, view);

        UpdateScrollBars(recomputeVisibility: _scrollbarVisibilityDirty);
        CheckAndStartTimers();
        InvalidateFromBatch();
    }

    private void UpdateFrameMetrics(LayoutBox frameBox, FrameView view, int depth = 0)
    {
        if (depth > 8) return;
        if (view.RootBox == null) return;

        try
        {
            var contentSize = GetFrameContentSize(view.RootBox, frameBox.Width, frameBox.Height);
            view.ContentSize = new SizeF(contentSize.Width, contentSize.Height);

            bool overflow = contentSize.Width > frameBox.Width + 0.5f ||
                            contentSize.Height > frameBox.Height + 0.5f;
            view.ScrollingEnabled = view.ScrollMode switch
            {
                FrameScrollMode.Yes => true,
                FrameScrollMode.No => false,
                _ => overflow
            };

            if (!view.ScrollingEnabled)
            {
                view.Scroll = PointF.Empty;
            }
            else
            {
                var metrics = GetFrameScrollMetrics(frameBox, view);
                view.Scroll.X = Math.Clamp(view.Scroll.X, 0f, metrics.MaxScrollX);
                view.Scroll.Y = Math.Clamp(view.Scroll.Y, 0f, metrics.MaxScrollY);
            }
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("UpdateFrameMetrics", ex);
        }

        foreach (var (childBox, childView) in view.ChildFrames)
            UpdateFrameMetrics(childBox, childView, depth + 1);
    }

    /// <summary>
    /// Registers a frame nested inside another frame's document: renders
    /// the child and composes it into the parent's bitmap, then repaints.
    /// </summary>
    public void AddChildFrame(FrameView parent, LayoutBox childBox, FrameView childView)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(childBox);
        ArgumentNullException.ThrowIfNull(childView);
        InvalidateDisplayLists();

        // FIX: registering the same child twice duplicated the entry.
        for (int i = 0; i < parent.ChildFrames.Count; i++)
        {
            if (ReferenceEquals(parent.ChildFrames[i].View, childView))
            {
                parent.ChildFrames.RemoveAt(i);
                break;
            }
        }
        parent.ChildFrames.Add((childBox, childView));

        UpdateFrameMetrics(childBox, childView);
        CheckAndStartTimers();
    }

    /// <summary>Refreshes a child frame's layout metrics; its pixels are painted
    /// directly into the GPU canvas on the next surface paint.</summary>
    public void RefreshChildFrame(FrameView parent, LayoutBox childBox, FrameView childView)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(childBox);
        ArgumentNullException.ThrowIfNull(childView);
        UpdateFrameMetrics(childBox, childView);
        InvalidateFrameDisplayList(childView);
        // The parents’ pictures include this frame, so they need recording again too.
        RequestRerender();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Painting
    // ─────────────────────────────────────────────────────────────────────

    private Renderer? CreateRenderer()
    {
        if (_fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;

        return new Renderer(_fontCache, _imageCache, _resourceLoader)
        {
            PressedElement = _pressedControl,
            TextareaStateResolver = GetTextareaRenderState,
            SelectScrollResolver = GetSelectScrollOffset,
            FieldScrollResolver = GetRendererFieldScrollX,
            EmbeddedFrameResolver = ResolveEmbeddedContent,
            EmbeddedCanvasResolver = RenderEmbeddedCanvas,
            SkipEmbeddedContent = true
        };
    }

    /// <summary>The page compositor (flag-gated). Created once per canvas;
    /// Reset on navigation by InvalidateDisplayLists.</summary>
    private CompositedPageCache? GetRootCompositor()
    {
        // Box outlines are only drawn by the whole-page recording.
        if (!CompositorEnabled || _showBoxOutlines || HasTooManyLayersToComposite()) return null;
        if (_fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;
        if (_rootCompositor == null || _compositorRenderer == null)
        {
            _compositorRenderer = CreateRenderer();
            if (_compositorRenderer == null) return null;
            _rootCompositor = new CompositedPageCache(_compositorRenderer);
        }
        return _rootCompositor;
    }

    // The compositor records one picture per positioned box. A page drawing with
    // thousands of them (DIV "pixels") costs far more that way than as one
    // culled page picture.
    private const int MaxCompositedParticipants = 256;
    private bool? _tooManyLayers;

    private bool HasTooManyLayersToComposite()
    {
        if (_rootBox == null) return false;
        return _tooManyLayers ??= _rootBox.Descendants()
            .Where(box => box.Element?.Style is { } style &&
                style.Position != PositionValue.Static &&
                ReferenceEquals(box.Element.LayoutBox, box))
            .Skip(MaxCompositedParticipants)
            .Any();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Published frames
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Captures the current render state into a PublishedFrame and
    /// swaps it in. Cheap when nothing invalidated since the last publish
    /// (reuses the cached root/frame pictures through their refcounts);
    /// the animated layers are re-recorded every call because they carry
    /// per-tick state (marquee phase, GIF frame, blink phase).
    /// Until the engine thread lands, this runs on the UI thread; the
    /// protocol is already the threaded one.</summary>
    private void PublishFrame()
    {
        if (_document == null || _rootBox == null)
            return;

        // Adopt the UI's scroll offset first: the frame we publish must
        // carry the position the user actually sees, not the pre-wheel one.
        // Tickets older than the frame being superseded are dropped by the
        // version guard (they described a document that no longer exists).
        if (_scrollSync.TryTakeEngineOffset(_publisher.CurrentVersion, out var sx, out var sy))
        {
            _scrollOffset.X = sx;
            _scrollOffset.Y = sy;
        }

        _lastPublishStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        using var publishTiming = Retro96.DebugLog.Time("publish-frame");
        try
        {
            var builder = new PublishedFrameBuilder(++_frameVersion);

            // Root picture: recorded without a GPU context. The UI's own
            // GRContext promotes image textures at paint time (the draw path
            // caches per context), so recording GPU-free keeps the picture
            // valid across GPU-context recreation. Pressed-control bevels and
            // legacy table borders used to be painted live over the tiles;
            // they are engine state, so they are wrapped into the published
            // picture instead.
            var rootDisplayList = GetRootDisplayList(null);
            if (rootDisplayList == null)
                return;
            var rootPicture = WrapRootPictureWithOverlayBorders(rootDisplayList);
            builder.SetRoot(SharedPicture.Adopt(rootPicture), new SKSize(
                _rootDisplayListSize.Width, _rootDisplayListSize.Height));

            // Nested frames: same recording rules, their own scroll offsets.
            foreach (var view in _composedFrames.Keys.Where(v => !_frames.ContainsValue(v)).ToList())
                if (_composedFrames.Remove(view, out var stale))
                    stale.Picture.Dispose();

            foreach (var (box, view) in _frames.ToArray())
            {
                var framePicture = ComposeFramePicture(view);
                if (framePicture == null) continue;
                _frameDisplayListSizes.TryGetValue(view, out var size);
                builder.AddFrame(new PublishedFrame.FrameLayer(
                    box,
                    framePicture,
                    new SKSize(size.Width, size.Height),
                    view.Scroll.X, view.Scroll.Y,
                    view.ScrollingEnabled,
                    view.FrameBorder)
                {
                    Scrollbars = GetFrameScrollMetrics(box, view)
                });
            }

            // Fixed layer: recorded without scroll, replayed by the UI at
            // viewport coordinates (the fixed pass already receives 0,0).
            builder.SetFixed(BuildFixedPicture(null), SKSize.Empty);

            // Per-tick animated content.
            foreach (var layer in RecordAnimatedLayers(null))
                builder.AnimatedLayersList.Add(layer);

            builder.SetDocumentExtent(new SKSize(
                GetDocumentContentSize().Width,
                GetDocumentContentSize().Height));
            builder.SetScrollbars(_showVerticalScrollbar, _showHorizontalScrollbar);
            CollectScrollContainerInfos(builder);
            builder.SetState(
                _document, _rootBox,
                _lastHoveredElement, _blinkVisible,
                _focusedInputFrame == null ? _focusedInput : null,
                _keyboardFocusOutlineVisible && _keyboardFocusFrame == null,
                _document.Title);
            builder.SetRecordedZoom(Math.Max(0.25f, EffectiveZoom));

            var frame = builder.Build();
            if (frame == null)
                return;
            lock (_staleTileAreas)
            {
                if (_staleTileAreas.Count > 0)
                {
                    _tileDiscards.Enqueue((frame.Version, _staleTileAreas.ToArray()));
                    _staleTileAreas.Clear();
                }
            }
            _publisher.Publish(frame);
            _framePublishedForCurrentLists = true;
            // Only a finished publish counts: an early return must not leave
            // a bogus cost behind that defers every later frame.
            _lastPublishEnded = System.Diagnostics.Stopwatch.GetTimestamp();
            _lastPublishCostMs = Math.Min(MaxPublishRestMs, System.Diagnostics.Stopwatch.GetElapsedTime(
                _lastPublishStarted, _lastPublishEnded).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            // Publishing must never break the render pipeline; the UI keeps
            // the previous frame and the next publish retries from scratch.
            Retro96.DebugLog.WriteException("PublishFrame", ex);
        }
    }

    private SKPicture? BuildFixedPicture(GRContext? gpuContext)
    {
        if (_rootBox == null || _document == null || _fontCache == null ||
            _imageCache == null || _resourceLoader == null)
            return null;
        var renderer = GetAnimationRenderer();
        if (renderer == null) return null;

        if (!_rootFixedBoxesCached)
        {
            _rootFixedBoxes.Clear();
            _rootFixedBoxes.AddRange(Renderer.CollectTopLevelFixedBoxes(_rootBox));
            _rootFixedBoxesCached = true;
        }
        if (_rootFixedBoxes.Count == 0)
            return null;

        var logicalViewport = GetLayoutViewportSize();
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(
            SKRect.Create(0f, 0f, logicalViewport.Width, logicalViewport.Height), useRTree: true);
        renderer.RenderFixedToCanvas(canvas, _rootBox, _document,
            _fontCache, _imageCache, logicalViewport.Width, logicalViewport.Height,
            0f, 0f, _lastHoveredElement, _blinkVisible,
            _focusedInputFrame == null ? _focusedInput : null,
            gpuContext, _rootFixedBoxes);
        return recorder.EndRecording();
    }

    /// <summary>Wraps the cached root display list in a fresh recording
    /// that also carries the native control bevels (pressed state) and the
    /// legacy table border pass — engine state that the old paint applied
    /// live over the tiles. The wrapper picture is what gets published.</summary>
    private SKPicture WrapRootPictureWithOverlayBorders(SKPicture rootDisplayList)
    {
        var size = _rootDisplayListSize;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(
            SKRect.Create(0f, 0f, Math.Max(1f, size.Width), Math.Max(1f, size.Height)), useRTree: true);
        canvas.DrawPicture(rootDisplayList);
        if (_rootBox != null)
        {
            var overlays = GetOverlayBoxes(_rootBox);
            Renderer.PaintLegacyTableBorders(canvas, _rootBox, overlays);
            Renderer.PaintNativeControlBorders(canvas, _rootBox, _pressedControl,
                redrawAuthoredBorders: IsGestureZoomActive,
                focusedElement: _focusedInputFrame == null ? _focusedInput : null,
                overlayBoxes: overlays);
        }
        // Promoted elements are left out of the merged page picture, so
        // nothing else draws them.
        _rootCompositor?.PaintLayers(canvas);
        return recorder.EndRecording();
    }

    /// <summary>Re-records the per-tick animated regions (marquee
    /// subtrees, animated GIF boxes) into fresh pictures. Blink is handled
    /// by toggling _blinkVisible and republishing the whole frame: blink
    /// subtrees are excluded from the root picture via the same flag the
    /// engine pass uses, so no separate layer is needed for them.</summary>
    private List<PublishedFrame.AnimatedLayer> RecordAnimatedLayers(GRContext? gpuContext)
    {
        using var timing = Retro96.DebugLog.Time("record-animated");
        var result = new List<PublishedFrame.AnimatedLayer>();
        var renderer = GetAnimationRenderer();
        if (renderer == null || _document == null || _fontCache == null || _imageCache == null)
            return result;

        if (!_rootAnimatedSubtreesCached && _rootBox != null)
        {
            _rootAnimatedSubtrees.Clear();
            _rootAnimatedSubtrees.AddRange(CollectAnimatedSubtrees(_rootBox));
            _rootAnimatedSubtreesCached = true;
        }
        if (!_rootAnimatedImagesCached && _rootBox != null)
        {
            _rootAnimatedImages.Clear();
            _rootAnimatedImages.AddRange(CollectAnimatedImageBoxes(_rootBox, _document));
            _rootAnimatedImagesCached = true;
        }
        var rootLayers = _rootBox == null ? new List<LayoutBox>() : Renderer.OverlayLayers(_rootBox);
        if (_scrollContentsVersion != _boxContentVersion)
        {
            foreach (var content in _scrollContents.Values)
                content.Picture?.Dispose();
            _scrollContents.Clear();
            _scrollContentsVersion = _boxContentVersion;
        }
        renderer.ScrollContentCache = _scrollContents;
        foreach (var box in _rootAnimatedSubtrees)
            RecordAnimatedLayer(result, null, box, rootLayers, canvas =>
                renderer.RenderAnimatedBoxToCanvas(canvas, box,
                    _document, _fontCache, _imageCache,
                    _lastHoveredElement, _blinkVisible,
                    _focusedInputFrame == null ? _focusedInput : null, gpuContext));
        // The same renderer also paints live and for frames.
        renderer.ScrollContentCache = null;
        // The display lists skip animated GIFs, so these layers are the
        // only place they get drawn.
        foreach (var box in _rootAnimatedImages)
            RecordAnimatedLayer(result, null, box, rootLayers, canvas =>
                renderer.RenderAnimatedImageToCanvas(canvas, box,
                    _document, _imageCache, _fontCache, gpuContext));

        foreach (var (frameBox, view) in _frames.ToArray())
        {
            var frameLayers = view.RootBox == null
                ? new List<LayoutBox>() : Renderer.OverlayLayers(view.RootBox);
            if (_frameAnimatedSubtrees.TryGetValue(view, out var subtrees))
                foreach (var box in subtrees)
                    RecordAnimatedLayer(result, frameBox, box, frameLayers, canvas =>
                        renderer.RenderAnimatedBoxToCanvas(canvas, box,
                            view.Document, _fontCache, _imageCache,
                            view.Document.HoveredElement, _blinkVisible,
                            view.Document.FocusedElement, gpuContext));
            if (_frameAnimatedImages.TryGetValue(view, out var images))
                foreach (var box in images)
                    RecordAnimatedLayer(result, frameBox, box, frameLayers, canvas =>
                        renderer.RenderAnimatedImageToCanvas(canvas, box,
                            view.Document, _imageCache, _fontCache, gpuContext));
        }
        return result;
    }

    private static void RecordAnimatedLayer(List<PublishedFrame.AnimatedLayer> layers,
        LayoutBox? ownerFrameBox, LayoutBox box, List<LayoutBox> stacked,
        Action<SKCanvas> render)
    {
        if (box.Width <= 0f || box.Height <= 0f ||
            box.EffectiveStyle?.Visibility is VisibilityValue.Hidden or VisibilityValue.Collapse)
            return;
        try
        {
            var bounds = SKRect.Create(box.BorderRect.X, box.BorderRect.Y,
                box.BorderRect.Width, box.BorderRect.Height);
            using var recorder = new SKPictureRecorder();
            var canvas = recorder.BeginRecording(bounds);
            foreach (var cover in CoversAbove(box, stacked))
                canvas.ClipRect(SKRect.Create(cover.X, cover.Y, cover.Width, cover.Height),
                    SKClipOperation.Difference);
            render(canvas);
            var picture = recorder.EndRecording();
            if (picture != null)
                layers.Add(new PublishedFrame.AnimatedLayer(
                    ownerFrameBox, bounds, SharedPicture.Adopt(picture),
                    Offscreen: box.Element?.Style?.Overflow is
                        OverflowValue.Scroll or OverflowValue.Auto));
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("RecordAnimatedLayers", ex);
        }
    }

    private static IEnumerable<RectangleF> CoversAbove(LayoutBox box, List<LayoutBox> stacked)
    {
        int own = -1;
        for (var p = box; p != null && own < 0; p = p.Parent)
            own = stacked.IndexOf(p);
        int ownZ = own < 0 ? 0 : stacked[own].Element!.Style!.ZIndex;

        for (int i = 0; i < stacked.Count; i++)
        {
            var layer = stacked[i];
            int z = layer.Element!.Style!.ZIndex;
            bool above = own < 0 || z > ownZ || (z == ownZ && i > own);
            if (i != own && above && HasOpaqueSelectionOccluder(layer))
                yield return layer.BorderRect;
        }
    }

    /// <summary>Flattens the wheel-scrollable overflow boxes into frame
    /// data so the UI can route the wheel without reading the box
    /// tree.</summary>
    private void CollectScrollContainerInfos(PublishedFrameBuilder builder)
    {
        if (_rootBox == null) return;
        foreach (var box in _rootBox.Descendants())
        {
            if (box.Element is not { } element ||
                element.TagName is "textarea" or "select" ||
                element.Style?.Overflow is not (OverflowValue.Scroll or OverflowValue.Auto) ||
                !ReferenceEquals(element.LayoutBox, box))
                continue;
            var metrics = box.GetOverflowScrollMetrics();
            var viewport = box.PaddingRect;
            builder.AddScrollOffset(box, box.ScrollOffsetX, box.ScrollOffsetY);
            builder.AddScrollContainer(new PublishedFrame.ScrollContainerInfo(
                SKRect.Create(viewport.X, viewport.Y, viewport.Width, viewport.Height),
                metrics.MaxScrollX, metrics.MaxScrollY,
                metrics.HasVerticalScrollbar, metrics.HasHorizontalScrollbar));
        }
    }

    private SKPicture? BuildRootDisplayList(GRContext? gpuContext)
    {
        var causes = string.Join("; ", _rebuildCauses.Keys);
        _rebuildCauses.Clear();
        using var timing = Retro96.DebugLog.Time($"build-display-list {{{causes}}}");
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;

        var renderer = CreateRenderer();
        if (renderer == null) return null;

        _rootDynamicEmbeds.Clear();
        _rootDynamicEmbeds.AddRange(CollectDynamicEmbeddedContent(_rootBox));
        _rootDynamicEmbedsCached = true;
        _rootFixedBoxes.Clear();
        _rootFixedBoxes.AddRange(Renderer.CollectTopLevelFixedBoxes(_rootBox));
        _rootFixedBoxesCached = true;
        _rootAnimatedSubtrees.Clear();
        _rootAnimatedSubtrees.AddRange(CollectAnimatedSubtrees(_rootBox));
        _rootAnimatedSubtreesCached = true;
        _rootAnimatedImages.Clear();
        _rootAnimatedImages.AddRange(CollectAnimatedImageBoxes(_rootBox, _document));
        _rootAnimatedImagesCached = true;

        var logicalViewport = GetLayoutViewportSize();
        float width = Math.Max(1f, Math.Max(_rootBox.Width, logicalViewport.Width));
        float height = Math.Max(1f, Math.Max(_rootBox.Height, logicalViewport.Height));
        _rootDisplayListSize = new SizeF(width, height);

        // Compositor path: re-record only dirty chunks and merge; the
        // merged picture replaces the monolithic page picture. Everything
        // downstream (tiles, overlays, animated passes) is unchanged.
        var compositor = GetRootCompositor();
        if (compositor != null)
        {
            using var recordTiming = Retro96.DebugLog.Time("record-page");
            compositor.RecordFrame(_rootBox, _document,
                _fontCache, _imageCache, width, height,
                _lastHoveredElement, _blinkVisible,
                _keyboardFocusOutlineVisible && _keyboardFocusFrame == null
                    ? _document.FocusedElement : null,
                zoom: Math.Max(0.25f, EffectiveZoom));
            // Demotion and re-records change pixels outside the moved box.
            DiscardRootTiles(compositor.ChangedAreas
                .Select(a => new RectangleF(a.Left, a.Top, a.Width, a.Height)).ToList());
            return compositor.BuildMergedPicture(width, height);
        }

        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(SKRect.Create(0f, 0f, width, height), useRTree: true);
        using var recordTiming2 = Retro96.DebugLog.Time("record-page");
        renderer.RenderToCanvas(canvas, _rootBox, _document,
            _fontCache, _imageCache, width, height, 0f, 0f,
            _lastHoveredElement, _blinkVisible, _showBoxOutlines, _document.FocusedElement,
            renderScale: 1f, clearBackground: true, gpuContext: gpuContext,
            skipAnimatedContent: true, skipAnimatedImages: true,
            skipFixedPositioned: true,
            showFocusOutline: _keyboardFocusOutlineVisible && _keyboardFocusFrame == null);
        return recorder.EndRecording();
    }

    private SKPicture? BuildFrameDisplayList(FrameView view, GRContext? gpuContext)
    {
        if (view.RootBox == null || _fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;

        var renderer = CreateRenderer();
        if (renderer == null) return null;

        _frameDynamicEmbeds[view] = CollectDynamicEmbeddedContent(view.RootBox);
        _frameFixedBoxes[view] = Renderer.CollectTopLevelFixedBoxes(view.RootBox);
        _frameAnimatedSubtrees[view] = CollectAnimatedSubtrees(view.RootBox);
        _frameAnimatedImages[view] = CollectAnimatedImageBoxes(view.RootBox, view.Document);

        var size = GetFrameContentSize(view.RootBox,
            Math.Max(1f, view.RootBox.Width), Math.Max(1f, view.RootBox.Height));
        float width = Math.Max(1f, Math.Max(view.RootBox.Width, size.Width));
        float height = Math.Max(1f, Math.Max(view.RootBox.Height, size.Height));
        _frameDisplayListSizes[view] = new SizeF(width, height);
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(SKRect.Create(0f, 0f, width, height), useRTree: true);
        renderer.RenderToCanvas(canvas, view.RootBox, view.Document,
            _fontCache, _imageCache, width, height, 0f, 0f,
            view.Document.HoveredElement, _blinkVisible,
            showBoxOutlines: _showBoxOutlines,
            focusedElement: view.Document.FocusedElement,
            renderScale: 1f, clearBackground: true, gpuContext: gpuContext,
            skipAnimatedContent: true, skipAnimatedImages: true,
            skipFixedPositioned: true,
            showFocusOutline: _keyboardFocusOutlineVisible &&
                ReferenceEquals(_keyboardFocusFrame, view));
        return recorder.EndRecording();
    }

    /// <summary>For when tiles can't be allocated: rasterize only the
    /// visible area offscreen, never straight to the GL framebuffer.</summary>
    private static void DrawPictureViaViewport(
        SKCanvas canvas, SKPicture picture, GRContext? gpuContext)
    {
        var bounds = canvas.DeviceClipBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        using var surface = gpuContext == null ? null : SKSurface.Create(gpuContext, true,
            new SKImageInfo(bounds.Width, bounds.Height,
                SKColorType.Bgra8888, SKAlphaType.Premul), 0);
        if (surface == null)
        {
            canvas.DrawPicture(picture);
            return;
        }

        var matrix = canvas.TotalMatrix;
        matrix.TransX -= bounds.Left;
        matrix.TransY -= bounds.Top;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.SetMatrix(matrix);
        surface.Canvas.DrawPicture(picture);
        surface.Canvas.Flush();

        using var image = surface.Snapshot();
        int state = canvas.Save();
        canvas.ResetMatrix();
        canvas.DrawImage(image, bounds.Left, bounds.Top,
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        canvas.RestoreToCount(state);
    }

    /// <summary>Root-picture tile blit for the published-frame path: the
    /// raster cache is the canvas's own field (UI-side state).</summary>
    private bool DrawRasterizedDisplayListCore(
        SKCanvas canvas,
        SKPicture picture,
        GRContext? gpuContext,
        float width,
        float height,
        float zoom,
        bool reuseTileZoom)
    {
        // Route through the shared implementation with our instance cache.
        var before = _rootRasterizedDisplayList;
        var rasterized = before;
        bool result = DrawRasterizedDisplayList(canvas, picture, gpuContext,
            width, height, zoom, reuseTileZoom, ref rasterized);
        // The engine can drop the cache mid-paint; don't bring it back, and
        // don't leave a new one for the finalizer thread to release.
        if (System.Threading.Interlocked.CompareExchange(
                ref _rootRasterizedDisplayList, rasterized, before) != before)
            rasterized?.Dispose();
        return result;
    }

    /// <summary>Per-frame-view tile blit for the published-frame path.
    /// The frame views come and go with publications, so the raster cache is
    /// keyed by the box the layer was recorded for.</summary>
    private bool DrawRasterizedFrameDisplayList(
        SKCanvas canvas, LayoutBox frameBox, SharedPicture picture, GRContext? gpuContext,
        float width, float height, float zoom, bool reuseTileZoom)
    {
        _frameTiles.TryGetValue(frameBox, out var entry);
        var tiles = entry.Tiles;
        if (tiles != null && !ReferenceEquals(entry.Source, picture))
        {
            tiles.Dispose();
            tiles = null;
        }
        bool drawn = DrawRasterizedDisplayList(canvas, picture.Picture, gpuContext,
            width, height, zoom, reuseTileZoom, ref tiles);
        _frameTiles[frameBox] = (picture, tiles);
        return drawn;
    }

    /// <summary>The published picture for a top-level frame. The caller owns
    /// one reference.</summary>
    private SharedPicture? ComposeFramePicture(FrameView view)
    {
        var own = GetFrameDisplayList(view, null);
        if (own == null) return null;

        var key = new List<object>();
        AddFrameKey(view, key, 0);
        if (_composedFrames.TryGetValue(view, out var cached))
        {
            if (cached.Key.SequenceEqual(key))
            {
                cached.Picture.AddRef();
                return cached.Picture;
            }
            cached.Picture.Dispose();
        }

        var size = _frameDisplayListSizes.GetValueOrDefault(view);
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(
            SKRect.Create(0f, 0f, Math.Max(1f, size.Width), Math.Max(1f, size.Height)), useRTree: true);
        RecordFrameTree(canvas, view, 0);
        var shared = SharedPicture.Adopt(recorder.EndRecording());
        _composedFrames[view] = (key, shared);
        shared.AddRef();
        return shared;
    }

    // Everything RecordFrameTree draws from, so a change in any of it re-records.
    private void AddFrameKey(FrameView view, List<object> key, int depth)
    {
        if (GetFrameDisplayList(view, null) is { } picture) key.Add(picture);
        if (_pressedControl != null) key.Add(_pressedControl);
        if (depth >= 8) return;
        foreach (var (box, child) in view.ChildFrames)
        {
            key.Add(box.BorderRect);
            key.Add(child.Scroll);
            AddFrameKey(child, key, depth + 1);
        }
    }

    private void RecordFrameTree(SKCanvas canvas, FrameView view, int depth)
    {
        if (GetFrameDisplayList(view, null) is { } picture)
            canvas.DrawPicture(picture);

        var overlays = GetOverlayBoxes(view.RootBox);
        Renderer.PaintLegacyTableBorders(canvas, view.RootBox, overlays);
        Renderer.PaintNativeControlBorders(canvas, view.RootBox, _pressedControl,
            redrawAuthoredBorders: IsGestureZoomActive,
            focusedElement: _focusedInputFrame == view ? _focusedInput : null,
            overlayBoxes: overlays);

        if (depth >= 8) return;
        foreach (var (box, child) in view.ChildFrames)
        {
            var rect = new RectangleF(box.X, box.Y,
                Math.Max(0f, box.Width), Math.Max(0f, box.Height));
            int state = canvas.Save();
            canvas.ClipRect(FrameContentClip(rect, child.FrameBorder));
            canvas.Translate(rect.X - child.Scroll.X, rect.Y - child.Scroll.Y);
            RecordFrameTree(canvas, child, depth + 1);
            canvas.RestoreToCount(state);

            using var g = Graphics.FromCanvas(canvas);
            PaintFrameScrollbars(g, InsideFrameBorder(rect, child.FrameBorder), child.Scroll,
                GetFrameScrollMetrics(box, child));
            if (child.FrameBorder)
                PaintFrameBorder(g, rect);
        }
    }

    private static bool DrawRasterizedDisplayList(
        SKCanvas canvas,
        SKPicture picture,
        GRContext? gpuContext,
        float width,
        float height,
        float zoom,
        bool reuseTileZoom,
        ref RasterizedDisplayList? rasterized)
    {
        using var timing = Retro96.DebugLog.Time("raster-tiles");
        if (gpuContext == null)
            return false;

        // Mid-gesture, stretch the tiles we already have: re-rasterizing the
        // whole viewport for every intermediate zoom level stalls the UI.
        if (reuseTileZoom && rasterized != null)
            zoom = rasterized.Zoom;
        if (rasterized == null || rasterized.Zoom != zoom)
        {
            rasterized?.Dispose();
            rasterized = new RasterizedDisplayList(zoom, gpuContext.Handle);
        }
        if (!canvas.GetLocalClipBounds(out var visible))
            return true;

        int pixelWidth = (int)Math.Ceiling(width * zoom);
        int pixelHeight = (int)Math.Ceiling(height * zoom);
        int firstColumn = Math.Max(0, (int)(visible.Left * zoom) / TileSize);
        int firstRow = Math.Max(0, (int)(visible.Top * zoom) / TileSize);
        int lastColumn = (Math.Min(pixelWidth, (int)Math.Ceiling(visible.Right * zoom)) - 1) / TileSize;
        int lastRow = (Math.Min(pixelHeight, (int)Math.Ceiling(visible.Bottom * zoom)) - 1) / TileSize;

        foreach (var key in rasterized.Tiles.Keys.Where(k =>
                     k.Column < firstColumn - TileMargin || k.Column > lastColumn + TileMargin ||
                     k.Row < firstRow - TileMargin || k.Row > lastRow + TileMargin).ToList())
        {
            rasterized.Retire(key);
        }

        for (int row = firstRow; row <= lastRow; row++)
        for (int column = firstColumn; column <= lastColumn; column++)
        {
            int left = column * TileSize;
            int top = row * TileSize;
            if (!rasterized.Tiles.TryGetValue((column, row), out var tile))
            {
                // TODO: drop once the slow full-viewport frames are explained.
                using var tileTiming = Retro96.DebugLog.Time(
                    $"raster-tile {column},{row} cached={rasterized.Tiles.Count}");
                var info = new SKImageInfo(
                    Math.Min(TileSize, pixelWidth - left), Math.Min(TileSize, pixelHeight - top),
                    SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(gpuContext, true, info, 0);
                if (surface == null)
                    return false;

                var tileCanvas = surface.Canvas;
                tileCanvas.Clear(SKColors.White);
                tileCanvas.Translate(-left, -top);
                tileCanvas.Scale(zoom, zoom);
                tileCanvas.DrawPicture(picture);
                tileCanvas.Flush();
                tile = surface.Snapshot();
                if (tile == null)
                    return false;
                rasterized.Tiles[(column, row)] = tile;
            }

            // Nearest, not linear: blending during fractional scroll leaves
            // hairline fringes around legacy table-cell backgrounds.
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
            var matrix = canvas.TotalMatrix;
            if (Math.Abs(matrix.ScaleX - zoom) < 0.001f && Math.Abs(matrix.ScaleY - zoom) < 0.001f &&
                matrix.SkewX == 0f && matrix.SkewY == 0f)
            {
                // Copy 1:1 onto whole device pixels. A fractional offset makes
                // nearest sampling drop or double rows and columns of text.
                int state = canvas.Save();
                canvas.ResetMatrix();
                canvas.DrawImage(tile,
                    MathF.Round(matrix.TransX) + left, MathF.Round(matrix.TransY) + top, sampling);
                canvas.RestoreToCount(state);
            }
            else
            {
                canvas.DrawImage(tile,
                    SKRect.Create(left / zoom, top / zoom, tile.Width / zoom, tile.Height / zoom),
                    sampling);
            }
        }
        return true;
    }

    private SKPicture? GetRootDisplayList(GRContext? gpuContext = null)
    {
        Renderer.CrispRects = EffectiveZoom >= 1f;
        Renderer.DeviceScale = EffectiveZoom;
        if (_displayListsDirty || _rootDisplayList == null)
        {
            _rootDisplayList?.Dispose();
            _recordedZoom = EffectiveZoom;
            _rootDisplayList = BuildRootDisplayList(gpuContext);
            _displayListsDirty = _rootDisplayList == null;
        }
        return _rootDisplayList;
    }

    private SKPicture? GetFrameDisplayList(FrameView view, GRContext? gpuContext = null)
    {
        if (_displayListsDirty)
            return null;
        if (_frameDisplayLists.TryGetValue(view, out var cached))
            return cached;
        var created = BuildFrameDisplayList(view, gpuContext);
        if (created != null)
            _frameDisplayLists[view] = created;
        return created;
    }

    private float PaintScrollX
    {
        get
        {
            float value = _scrollOffset.X + _gesturePanX;
            // Whole device pixels, so the cached page and the live field
            // overlays round the same way.
            float zoom = EffectiveZoom;
            return float.IsFinite(value) ? MathF.Round(value * zoom) / zoom : 0f;
        }
    }

    private float PaintScrollY
    {
        get
        {
            float value = _scrollOffset.Y + _gesturePanY;
            // Whole device pixels, so the cached page and the live field
            // overlays round the same way.
            float zoom = EffectiveZoom;
            return float.IsFinite(value) ? MathF.Round(value * zoom) / zoom : 0f;
        }
    }

    public float PageScrollX => PaintScrollX;
    public float PageScrollY => PaintScrollY;

    public void SetPageScrollOffset(float x, float y)
    {
        if (_rootBox == null) return;
        CloseMenusOnScroll();
        var viewport = GetViewportSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - viewport.Width / zoom);
        float maxY = Math.Max(0f, content.Height - viewport.Height / zoom);
        _scrollOffset.X = Math.Clamp(float.IsFinite(x) ? x : _scrollOffset.X, 0f, maxX);
        _scrollOffset.Y = Math.Clamp(float.IsFinite(y) ? y : _scrollOffset.Y, 0f, maxY);
        Invalidate();
    }

    private void PaintDynamicEmbeddedContent(
        SKCanvas canvas, IReadOnlyList<LayoutBox> boxes, RectangleF viewport)
    {
        if (boxes.Count == 0) return;
        // Rendering an embedded element can re-enter layout/cache invalidation
        // and mutate the backing list. Paint the frame's captured set instead.
        foreach (var box in boxes.ToArray())
        {
            if (box.Element == null || box.Width <= 0f || box.Height <= 0f ||
                !IntersectsViewport(box, viewport))
                continue;
            try
            {
                // The static display list deliberately leaves dynamic embeds out.
                // Their current surface/frame is composited here on every GPU frame.
                RenderEmbeddedCanvas(canvas, box.Element, box, false);
            }
            catch (Exception ex)
            {
                Retro96.DebugLog.WriteException("PaintDynamicEmbeddedContent", ex);
            }
        }
    }

    private IReadOnlyList<LayoutBox> GetRootDynamicEmbeddedContent()
    {
        if (!_rootDynamicEmbedsCached && _rootBox != null)
        {
            _rootDynamicEmbeds.Clear();
            _rootDynamicEmbeds.AddRange(CollectDynamicEmbeddedContent(_rootBox));
            _rootDynamicEmbedsCached = true;
        }
        return _rootDynamicEmbeds;
    }

    private IReadOnlyList<LayoutBox> GetFrameDynamicEmbeddedContent(FrameView view)
    {
        if (!_frameDynamicEmbeds.TryGetValue(view, out var boxes))
        {
            boxes = CollectDynamicEmbeddedContent(view.RootBox);
            _frameDynamicEmbeds[view] = boxes;
        }
        return boxes;
    }

    private Renderer? GetAnimationRenderer()
    {
        if (_fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;

        _animationRenderer ??= new Renderer(_fontCache, _imageCache, _resourceLoader);
        _animationRenderer.PressedElement = _pressedControl;
        _animationRenderer.TextareaStateResolver = GetTextareaRenderState;
        _animationRenderer.SelectScrollResolver = GetSelectScrollOffset;
        _animationRenderer.FieldScrollResolver = GetRendererFieldScrollX;
        _animationRenderer.EmbeddedFrameResolver = ResolveEmbeddedContent;
        _animationRenderer.EmbeddedCanvasResolver = RenderEmbeddedCanvas;
        _animationRenderer.SkipEmbeddedContent = true;
        return _animationRenderer;
    }

    private void PaintAnimatedSubtrees(SKCanvas canvas, Renderer renderer,
                                       IEnumerable<LayoutBox> boxes,
                                       DomDocument document, DomElement? hoveredElement,
                                       bool blinkVisible, DomElement? focusedElement,
                                       GRContext? gpuContext)
    {
        foreach (var box in boxes)
        {
            if (box.Width <= 0f || box.Height <= 0f) continue;
            int layerState = -1;
            try
            {
                if (box.Element?.IsCompositedLayer == true)
                {
                    layerState = canvas.Save();
                    for (var ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
                    {
                        if (ancestor.Element?.Style?.Overflow != OverflowValue.Hidden)
                            continue;

                        canvas.ClipRect(SKRect.Create(
                            ancestor.X + ancestor.BorderLeft,
                            ancestor.Y + ancestor.BorderTop,
                            Math.Max(0f, ancestor.Width + ancestor.PaddingLeft + ancestor.PaddingRight),
                            Math.Max(0f, ancestor.Height + ancestor.PaddingTop + ancestor.PaddingBottom)),
                            SKClipOperation.Intersect);
                    }
                }

                if (box.Element?.Style?.Overflow is OverflowValue.Scroll or OverflowValue.Auto)
                {
                    // Painting straight to the GL framebuffer drops path-clipped
                    // borders, so a scroll box goes through an offscreen surface.
                    var bounds = SKRect.Create(box.BorderRect.X, box.BorderRect.Y,
                        box.BorderRect.Width, box.BorderRect.Height);
                    using var recorder = new SKPictureRecorder();
                    renderer.RenderAnimatedBoxToCanvas(recorder.BeginRecording(bounds), box, document,
                        _fontCache!, _imageCache!, hoveredElement, blinkVisible, focusedElement,
                        gpuContext);
                    using var picture = recorder.EndRecording();
                    int boxState = canvas.Save();
                    canvas.ClipRect(bounds);
                    DrawPictureViaViewport(canvas, picture, gpuContext);
                    canvas.RestoreToCount(boxState);
                }
                else
                    renderer.RenderAnimatedBoxToCanvas(canvas, box, document, _fontCache!, _imageCache!,
                        hoveredElement, blinkVisible, focusedElement, gpuContext);
            }
            catch (Exception ex)
            {
                Retro96.DebugLog.WriteException("PaintAnimatedSubtrees", ex);
            }
            finally
            {
                if (layerState >= 0)
                    canvas.RestoreToCount(layerState);
            }
        }

        RepaintLayersAbove(canvas, renderer, boxes, document, hoveredElement,
            blinkVisible, focusedElement, gpuContext);
    }

    /// <summary>Animated subtrees are drawn over the cached page, so anything
    /// stacked higher has to be drawn again on top of them. Fixed boxes are
    /// skipped because they already paint after this pass.</summary>
    private void RepaintLayersAbove(SKCanvas canvas, Renderer renderer,
                                    IEnumerable<LayoutBox> animated,
                                    DomDocument document, DomElement? hoveredElement,
                                    bool blinkVisible, DomElement? focusedElement,
                                    GRContext? gpuContext)
    {
        List<LayoutBox>? layers = null;
        foreach (var box in animated)
        {
            if (layers == null)
            {
                var root = box;
                while (root.Parent != null) root = root.Parent;
                if (!_stackedLayers.TryGetValue(root, out layers))
                    _stackedLayers[root] = layers = Renderer.OverlayLayers(root)
                        .Where(layer => layer.Element?.Style?.Position != PositionValue.Fixed)
                        .OrderBy(StackLevel)
                        .ToList();
            }

            int level = StackLevel(box);
            bool boxInLayer = layers.Any(layer => Contains(layer, box));
            var area = box.BorderRect;
            var compositor = GetRootCompositor();
            foreach (var layer in layers)
            {
                if (Contains(layer, box) || Contains(box, layer)) continue;
                int layerLevel = StackLevel(layer);
                if (layerLevel < level || (layerLevel == level && boxInLayer)) continue;

                var rect = layer.BorderRect;
                if (rect.Right <= area.Left || rect.Left >= area.Right ||
                    rect.Bottom <= area.Top || rect.Top >= area.Bottom)
                    continue;

                // An outer layer paints its nested layers itself. This scans every
                // layer, so it runs only for the few that overlap.
                if (layers.Any(outer => outer != layer && Contains(outer, layer))) continue;

                int state = canvas.Save();
                try
                {
                    canvas.ClipRect(SKRect.Create(area.Left, area.Top,
                        area.Right - area.Left, area.Bottom - area.Top));
                    // Promoted participants blit their raster; everything
                    // else re-renders through the animated-box path.
                    if (compositor != null &&
                        compositor.TryBlitLayer(canvas, layer))
                    {
                    }
                    else
                    {
                        renderer.RenderAnimatedBoxToCanvas(canvas, layer, document, _fontCache!,
                            _imageCache!, hoveredElement, blinkVisible, focusedElement, gpuContext);
                    }
                }
                catch (Exception ex)
                {
                    Retro96.DebugLog.WriteException("RepaintLayersAbove", ex);
                }
                finally
                {
                    canvas.RestoreToCount(state);
                }
            }
        }

        static bool Contains(LayoutBox outer, LayoutBox inner)
        {
            for (LayoutBox? node = inner; node != null; node = node.Parent)
                if (ReferenceEquals(node, outer)) return true;
            return false;
        }

        // z-index of the outermost positioned ancestor, which decides the order.
        static int StackLevel(LayoutBox box)
        {
            int level = 0;
            for (LayoutBox? node = box; node != null; node = node.Parent)
                if (node.Element?.Style is { } style && style.Position != PositionValue.Static &&
                    style.ZIndex != 0 && ReferenceEquals(node.Element.LayoutBox, node))
                    level = style.ZIndex;
            return level;
        }
    }

    private void PaintAnimatedImages(SKCanvas canvas, Renderer renderer,
                                     IEnumerable<LayoutBox> boxes,
                                     DomDocument document, FontCache fonts,
                                     GRContext? gpuContext,
                                     RectangleF viewport)
    {
        foreach (var box in boxes)
        {
            if (box.Width <= 0f || box.Height <= 0f ||
                !IntersectsViewport(box, viewport))
                continue;
            try
            {
                renderer.RenderAnimatedImageToCanvas(
                    canvas, box, document, _imageCache!, fonts, gpuContext);
            }
            catch (Exception ex)
            {
                Retro96.DebugLog.WriteException("PaintAnimatedImages", ex);
            }
        }
    }

    private static bool IntersectsViewport(LayoutBox box, RectangleF viewport) =>
        box.X < viewport.Right && box.X + box.Width > viewport.Left &&
        box.Y < viewport.Bottom && box.Y + box.Height > viewport.Top;

    // The buffer swap, and any vsync wait in it, happens after OnPaintSurface returns.
    protected override void OnPaint(System.Windows.Forms.PaintEventArgs e)
    {
        using var timing = Retro96.DebugLog.Time("present");
        base.OnPaint(e);
    }

    protected override void OnPaintSurface(SKPaintGLSurfaceEventArgs e)
    {
        using var timing = Retro96.DebugLog.Time("paint");
        // Scrolling and reflow move boxes, so the covers only last one paint.
        _occluders = null;
        ScrollBarCache.Clear();
        base.OnPaintSurface(e);

        if (!_vsyncConfigured)
        {
            try
            {
                var context = Context;
                if (context != null)
                    // No vsync wait: it blocks the UI thread, which also runs page scripts.
                    // DWM composites a windowed surface, so this should not tear.
                    context.SwapInterval = 0;
                _vsyncConfigured = true;
            }
            catch (Exception ex)
            {
                _vsyncConfigured = true;
                Retro96.DebugLog.WriteException("Disable browser canvas VSync", ex);
            }
        }

        var canvas = e.Surface.Canvas;
        _paintFrameCount++;
        var currentGpuContext = GRContext;
        if (currentGpuContext != null)
            GpuRetire.Drain(currentGpuContext.Handle);

        int clientW = Math.Max(1, ClientSize.Width);
        int clientH = Math.Max(1, ClientSize.Height);
        int viewportW = Math.Max(1, GetViewportSize().Width);
        int viewportH = Math.Max(1, GetViewportSize().Height);
        float zoom = Math.Max(0.25f, EffectiveZoom);
        float logicalVw = viewportW / zoom;
        float logicalVh = viewportH / zoom;
        float scrollX = PaintScrollX;
        float scrollY = PaintScrollY;

        canvas.Clear(SKColors.White);

        // The frame protocol: the paint reads ONLY the last published frame,
        // never the live DOM/box tree. Retain/Release bracket the read so a
        // concurrent publish cannot dispose pictures under us. Until the
        // engine moves to its own thread, the publisher is this same
        // thread, but the protocol is identical.
        var frame = _publisher.Current;
        if (frame == null)
        {
            // No frame at all yet (first paint before any page): show the
            // plain background and the scrollbars' final decision.
            PaintTopLevelScrollbars(canvas, clientW, clientH, viewportW, viewportH);
            e.Surface.Flush();
            return;
        }
        frame.Retain();
        try
        {
            // Tiles carry no page identity, and the queued discards can miss
            // some while a gesture overlaps a page swap.
            if (!ReferenceEquals(_tiledDocument, frame.Document))
            {
                System.Threading.Interlocked.Exchange(ref _rootRasterizedDisplayList, null)?.Dispose();
                _tiledDocument = frame.Document;
            }
            while (_tileDiscards.TryPeek(out var discard) && discard.Version <= frame.Version &&
                   _tileDiscards.TryDequeue(out discard))
                _rootRasterizedDisplayList?.Discard(discard.Areas);

            int globalState = canvas.Save();
            try
            {
                canvas.Scale(zoom, zoom);
                canvas.ClipRect(SKRect.Create(0f, 0f, logicalVw, logicalVh), SKClipOperation.Intersect);

                int pageState = canvas.Save();
                try
                {
                    canvas.Translate(-scrollX, -scrollY);
                    using (Retro96.DebugLog.Time("root-picture"))
                    if (frame.RootPicture is { } root)
                    {
                        if (!DrawRasterizedSharedDisplayList(canvas, root, currentGpuContext,
                                frame.RootSize.Width, frame.RootSize.Height,
                                zoom, _zoomRasterTimer.Enabled))
                            DrawSharedPictureViaViewport(canvas, root, currentGpuContext);
                        FlushForTiming(canvas);
                    }

                    using (Retro96.DebugLog.Time(
                        $"layers frames={frame.Frames.Count} animated={frame.AnimatedLayers.Count}"))
                    {
                        // Nested frame contents, from the frame snapshot.
                        // The canvas is already scrolled, so these are page coordinates.
                        var visiblePage = new RectangleF(scrollX, scrollY, logicalVw, logicalVh);
                        foreach (var layer in frame.Frames)
                        {
                            var destRect = new RectangleF(
                                layer.Box.X,
                                layer.Box.Y,
                                Math.Max(0f, layer.Box.Width),
                                Math.Max(0f, layer.Box.Height));
                            PaintFrameLayer(canvas, layer, frame.AnimatedLayers, destRect,
                                visiblePage, zoom, currentGpuContext);
                        }

                        // Per-tick animated layers (marquee/GIF/blink phase).
                        foreach (var animated in frame.AnimatedLayers)
                        {
                            var dest = animated.DestRect;
                            if (animated.OwnerFrameBox != null ||
                                dest.Right <= scrollX || dest.Bottom <= scrollY ||
                                dest.Left >= scrollX + logicalVw || dest.Top >= scrollY + logicalVh)
                                continue;
                            if (!animated.Offscreen)
                            {
                                canvas.DrawPicture(animated.Picture.Picture);
                                continue;
                            }
                            // As in PaintAnimatedSubtrees: a scroll box goes
                            // through a surface, not straight to the GL framebuffer.
                            int boxState = canvas.Save();
                            canvas.ClipRect(dest);
                            DrawSharedPictureViaViewport(canvas, animated.Picture, currentGpuContext);
                            canvas.RestoreToCount(boxState);
                        }
                        FlushForTiming(canvas);
                    }
                }
                finally
                {
                    canvas.RestoreToCount(pageState);
                }

                // Fixed layer: recorded at viewport coordinates (0,0), so it
                // paints outside the scroll transform.
                if (frame.FixedPicture is { } fixedPicture)
                {
                    int fixedState = canvas.Save();
                    try
                    {
                        canvas.DrawPicture(fixedPicture.Picture);
                    }
                    finally
                    {
                        canvas.RestoreToCount(fixedState);
                    }
                }

                using var overlayTiming = Retro96.DebugLog.Time("overlays");
                using var g = Graphics.FromCanvas(canvas, GRContext);
                int overlayState = g.Save();
                try
                {
                    g.SetClip(new RectangleF(0, 0, logicalVw, logicalVh), CombineMode.Intersect);
                    _paintedScroll = frame.ScrollOffsets;
                    if (_selectAllPage && _selectionFrame == null)
                        PaintPageSelectAllOverlay(g, scrollX, scrollY);
                    else if (_selAnchor != null && _selFocus != null && _selectionFrame == null)
                    {
                        lock (_selectionLock)
                            PaintPageSelectionOverlay(g, scrollX, scrollY);
                    }
                    if (_selectionFrame is { } selected &&
                        TryGetFrameDestinationRect(selected, out var frameDest) &&
                        TryFindFrameBox(selected, out var frameHost))
                    {
                        // That rect follows _scrollOffset; this paint may be elsewhere.
                        frameDest.Offset(_scrollOffset.X - scrollX, _scrollOffset.Y - scrollY);
                        int frameState = g.Save();
                        g.SetClip(frameDest, CombineMode.Intersect);
                        lock (_selectionLock)
                            PaintFrameSelectionOverlay(g, frameHost, selected, frameDest);
                        g.Restore(frameState);
                    }
                    if (_focusedInput != null && _rootBox != null &&
                        !IsFocusedFieldSuppressedByPageSelection())
                        PaintFieldOverlay(g);
                    PaintFindHighlights(g, scrollX, scrollY);
                    PaintEmbeddedMidiControls(g);
                    FlushForTiming(canvas);
                }
                finally
                {
                    g.Restore(overlayState);
                }
            }
            finally
            {
                canvas.RestoreToCount(globalState);
            }
        }
        finally
        {
            _paintedScroll = null;
            frame.Dispose();   // release the paint's reference
        }

        // Physical-pixel scrollbar UI is drawn in the same GL surface after
        // the page transform is restored, preventing thumb/page phase mismatch.
        using (Retro96.DebugLog.Time("scrollbars"))
            PaintTopLevelScrollbars(canvas, clientW, clientH, viewportW, viewportH);
        using (Retro96.DebugLog.Time("flush"))
            e.Surface.Flush();
    }

    private static void FlushForTiming(SKCanvas canvas)
    {
        if (Retro96.DebugLog.PerformanceDiagnosticsEnabled)
            canvas.Flush();
    }

    /// <summary>Tile-rasterized blit of a shared picture. Same cache and
    /// nearest-sampling rules as the old direct path; keyed on the
    /// RasterizedDisplayList owned by THIS canvas (UI-side state).</summary>
    private bool DrawRasterizedSharedDisplayList(
        SKCanvas canvas, SharedPicture picture, GRContext? gpuContext,
        float width, float height, float zoom, bool reuseTileZoom)
    {
        // The frame's pictures may be shared across publishes; tiles are
        // ours alone, so discard-when-zoom-changes logic is unchanged.
        var shared = picture.Picture;
        return DrawRasterizedDisplayListCore(canvas, shared, gpuContext,
            width, height, zoom, reuseTileZoom);
    }

    /// <summary>Vector fallback when tiles cannot be allocated.</summary>
    private static void DrawSharedPictureViaViewport(
        SKCanvas canvas, SharedPicture picture, GRContext? gpuContext)
    {
        DrawPictureViaViewport(canvas, picture.Picture, gpuContext);
    }

    /// <summary>Composes one nested frame layer from the published
    /// snapshot.</summary>
    private void PaintFrameLayer(
        SKCanvas canvas, PublishedFrame.FrameLayer layer,
        IReadOnlyList<PublishedFrame.AnimatedLayer> animatedLayers, RectangleF destRect,
        RectangleF ancestorClip, float zoom, GRContext? gpuContext)
    {
        var frameBox = layer.Box;
        var visible = IntersectRect(destRect, ancestorClip);
        if (visible.Width <= 0f || visible.Height <= 0f) return;

        int state = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create(visible.X, visible.Y, visible.Width, visible.Height), SKClipOperation.Intersect);
            canvas.Translate(destRect.X, destRect.Y);
            canvas.ClipRect(FrameContentClip(
                new RectangleF(0f, 0f, frameBox.Width, frameBox.Height), layer.HasBorder),
                SKClipOperation.Intersect);
            int contentState = canvas.Save();
            try
            {
                canvas.Translate(-layer.ScrollX, -layer.ScrollY);
                var shared = layer.Picture;
                if (!DrawRasterizedFrameDisplayList(canvas, frameBox, shared, gpuContext,
                        layer.PictureSize.Width, layer.PictureSize.Height,
                        zoom, _zoomRasterTimer.Enabled))
                    DrawPictureViaViewport(canvas, shared.Picture, gpuContext);
                foreach (var animated in animatedLayers)
                    if (ReferenceEquals(animated.OwnerFrameBox, frameBox))
                        canvas.DrawPicture(animated.Picture.Picture);
            }
            finally
            {
                canvas.RestoreToCount(contentState);
            }

            var frameRect = new RectangleF(0, 0, frameBox.Width, frameBox.Height);
            using var g = Graphics.FromCanvas(canvas);
            PaintFrameScrollbars(g, InsideFrameBorder(frameRect, layer.HasBorder),
                new PointF(layer.ScrollX, layer.ScrollY), layer.Scrollbars);
            if (layer.HasBorder)
                PaintFrameBorder(g, frameRect);
        }
        finally
        {
            canvas.RestoreToCount(state);
        }
    }

    private void PaintFrameGpu(SKCanvas canvas, LayoutBox frameBox, FrameView view,
                               RectangleF destRect, RectangleF ancestorClip, int depth, GRContext? gpuContext,
                               Renderer? animationRenderer)
    {
        if (depth > 8 || destRect.Width <= 0f || destRect.Height <= 0f) return;
        var visible = IntersectRect(destRect, ancestorClip);
        if (visible.Width <= 0f || visible.Height <= 0f) return;

        int state = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create(visible.X, visible.Y, visible.Width, visible.Height), SKClipOperation.Intersect);
            canvas.Translate(destRect.X, destRect.Y);
            canvas.ClipRect(SKRect.Create(0, 0, frameBox.Width, frameBox.Height), SKClipOperation.Intersect);
            int contentState = canvas.Save();
            try
            {
                canvas.Translate(-view.Scroll.X, -view.Scroll.Y);

                var picture = GetFrameDisplayList(view, gpuContext);
                if (picture != null)
                {
                    _frameRasterizedDisplayLists.TryGetValue(view, out var rasterized);
                    if (_frameDisplayListSizes.TryGetValue(view, out var pictureSize) &&
                        DrawRasterizedDisplayList(canvas, picture, gpuContext,
                            pictureSize.Width, pictureSize.Height, EffectiveZoom,
                            _zoomRasterTimer.Enabled, ref rasterized))
                    {
                        _frameRasterizedDisplayLists[view] = rasterized!;
                    }
                    else
                    {
                        if (rasterized != null)
                            _frameRasterizedDisplayLists[view] = rasterized;
                        else
                            _frameRasterizedDisplayLists.Remove(view);
                        DrawPictureViaViewport(canvas, picture, gpuContext);
                    }
                }
                if (view.RootBox != null)
                {
                    var overlays = GetOverlayBoxes(view.RootBox);
                    Renderer.PaintLegacyTableBorders(canvas, view.RootBox, overlays);
                    Renderer.PaintNativeControlBorders(canvas, view.RootBox, _pressedControl,
                        redrawAuthoredBorders: IsGestureZoomActive,
                        focusedElement: _focusedInputFrame == view ? _focusedInput : null,
                        overlayBoxes: overlays);
                }

                var frameContentViewport = new RectangleF(
                    view.Scroll.X, view.Scroll.Y, frameBox.Width, frameBox.Height);
                if (view.RootBox != null)
                    PaintDynamicEmbeddedContent(
                        canvas, GetFrameDynamicEmbeddedContent(view), frameContentViewport);
                if (view.RootBox != null && animationRenderer != null)
                {
                    if (!_frameAnimatedSubtrees.TryGetValue(view, out var animatedBoxes))
                    {
                        animatedBoxes = CollectAnimatedSubtrees(view.RootBox);
                        _frameAnimatedSubtrees[view] = animatedBoxes;
                    }
                    PaintAnimatedSubtrees(canvas, animationRenderer, animatedBoxes, view.Document,
                        view.Document.HoveredElement, _blinkVisible,
                        _focusedInputFrame == view ? _focusedInput : null, gpuContext);
                }
                if (animationRenderer != null && _frameAnimatedImages.TryGetValue(view, out var animatedImages) &&
                    animatedImages.Count > 0)
                {
                    PaintAnimatedImages(canvas, animationRenderer, animatedImages,
                        view.Document, _fontCache!, gpuContext, frameContentViewport);
                }
            }
            finally
            {
                canvas.RestoreToCount(contentState);
            }

            if (animationRenderer != null && view.RootBox != null)
            {
                if (!_frameFixedBoxes.TryGetValue(view, out var fixedBoxes))
                {
                    fixedBoxes = Renderer.CollectTopLevelFixedBoxes(view.RootBox);
                    _frameFixedBoxes[view] = fixedBoxes;
                }
                animationRenderer.RenderFixedToCanvas(canvas, view.RootBox, view.Document,
                    _fontCache!, _imageCache!, frameBox.Width, frameBox.Height,
                    0f, 0f,
                    view.Document.HoveredElement, _blinkVisible,
                    _focusedInputFrame == view ? _focusedInput : null, gpuContext,
                    fixedBoxes);
            }
        }
        finally
        {
            canvas.RestoreToCount(state);
        }

        foreach (var (childBox, childView) in view.ChildFrames.ToArray())
        {
            var childDest = new RectangleF(
                destRect.X + childBox.X - view.Scroll.X,
                destRect.Y + childBox.Y - view.Scroll.Y,
                Math.Max(0f, childBox.Width),
                Math.Max(0f, childBox.Height));
            PaintFrameGpu(canvas, childBox, childView, childDest, visible, depth + 1, gpuContext, animationRenderer);
        }

        using var g = Graphics.FromCanvas(canvas, GRContext);
        int overlayState = g.Save();
        try
        {
            g.SetClip(visible, CombineMode.Intersect);
            if (_selAnchor != null && _selFocus != null && ReferenceEquals(_selectionFrame, view))
                PaintFrameSelectionOverlay(g, frameBox, view, destRect);
            PaintFrameScrollbars(g, destRect, view.Scroll, GetFrameScrollMetrics(frameBox, view));
            if (view.FrameBorder) PaintFrameBorder(g, destRect);
            PaintFocusedFrameFieldOverlayRecursive(g, destRect, view);
        }
        finally
        {
            g.Restore(overlayState);
        }
    }

    private float MarqueeSelectionTranslationX(LayoutBox marqueeBox, long now)
    {
        var renderer = _animationRenderer ?? GetAnimationRenderer();
        if (renderer == null) return 0f;

        float translationX = renderer.GetMarqueeTranslationX(marqueeBox, now);

        // The animated marquee renderer snaps the final translation to one
        // device pixel before painting. Selection/Find overlays are painted
        // afterwards, so using the raw animation phase here leaves the yellow
        // or blue overlay a fraction of a pixel away from the moving glyphs.
        // Keep the overlay on the exact same raster position as the renderer.
        float deviceScaleX = MathF.Abs(EffectiveZoom);
        if (!float.IsFinite(deviceScaleX) || deviceScaleX < 0.01f)
            deviceScaleX = 1f;
        float devicePixel = 1f / deviceScaleX;
        return MathF.Round(translationX / devicePixel) * devicePixel;
    }

    private bool TryGetSelectionAnimationOffset(LayoutBox box, LayoutBox selectionRoot,
                                                 out float offsetX)
    {
        offsetX = 0f;
        bool blinkVisible = true;
        long now = Environment.TickCount64;
        var animatedAncestors = new List<(DomElement Element, bool Marquee)>();

        for (var node = box.Element?.Parent as DomElement; node != null; node = node.Parent as DomElement)
        {
            if (BrowserRuntime.BlinkEnabled && node.TagName == "blink")
                blinkVisible &= _blinkVisible;
            if (BrowserRuntime.MarqueeEnabled && node.TagName == "marquee")
                animatedAncestors.Add((node, true));
        }
        if (!blinkVisible) return false;

        // Apply outer-to-inner marquee transforms.  LayoutBox coordinates are
        // document-local, so each active marquee contributes only its own
        // translation; nested marquees naturally accumulate.
        for (int i = animatedAncestors.Count - 1; i >= 0; i--)
        {
            var marqueeElement = animatedAncestors[i].Element;
            var marqueeBox = FindBoxForElement(selectionRoot, marqueeElement);
            if (marqueeBox != null)
                offsetX += MarqueeSelectionTranslationX(marqueeBox, now);
        }

        if (BrowserRuntime.BlinkEnabled && box.Element is not null)
        {
            for (var node = (DomNode?)box.Element; node != null; node = node.Parent)
            {
                if (node is DomElement de && de.TagName == "blink")
                {
                    if (!_blinkVisible) return false;
                    break;
                }
            }
        }
        return true;
    }

    private void PaintFrameSelectionOverlay(Graphics g, LayoutBox frameBox,
                                             FrameView frameView, RectangleF destRect)
    {
        if (frameView.RootBox == null) return;
        if (_selectAllPage && ReferenceEquals(_selectionFrame, frameView))
        {
            PaintFrameSelectAllOverlay(g, frameView, destRect);
            return;
        }
        if (_selAnchor == null || _selFocus == null) return;

        var metrics = GetFrameScrollMetrics(frameBox, frameView);
        var contentRect = new RectangleF(
            destRect.Left,
            destRect.Top,
            metrics.ViewportWidth,
            metrics.ViewportHeight);
        contentRect = IntersectRect(contentRect, destRect);
        if (contentRect.Width <= 0f || contentRect.Height <= 0f) return;

        if (_selectionSemanticScope != null &&
            ReferenceEquals(_selectionSemanticScopeFrame, frameView))
        {
            int semanticState = g.Save();
            try
            {
                g.SetClip(contentRect, CombineMode.Intersect);
                PaintSemanticTextSelectionScope(g, frameView.RootBox,
                    _selectionSemanticScope,
                    destRect.X - frameView.Scroll.X,
                    destRect.Y - frameView.Scroll.Y);
            }
            finally { g.Restore(semanticState); }
            return;
        }

        var ordered = OrderedSelectionRangeBoxes(frameView.RootBox);
        int anchorIndex = ordered.IndexOf(_selAnchor);
        int focusIndex = ordered.IndexOf(_selFocus);
        if (anchorIndex < 0 || focusIndex < 0) return;

        bool forward = anchorIndex < focusIndex ||
            (anchorIndex == focusIndex && _selAnchorOffset <= _selFocusOffset);
        int firstIndex = Math.Min(anchorIndex, focusIndex);
        int lastIndex = Math.Max(anchorIndex, focusIndex);

        int state = g.Save();
        try
        {
            g.SetClip(contentRect, CombineMode.Intersect);
            using var selBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 170));
            float offsetX = destRect.X - frameView.Scroll.X;
            float offsetY = destRect.Y - frameView.Scroll.Y;

            var selectedSpans = new List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)>();
            for (int i = firstIndex; i <= lastIndex; i++)
            {
                var box = ordered[i];
                float boxOffsetX = offsetX;
                float boxOffsetY = offsetY;
                if (IsInsideFixedPositionedBox(box))
                {
                    boxOffsetX = destRect.X;
                    boxOffsetY = destRect.Y;
                }
                int len = GetSelectionBoxTextLength(box);
                if (len == 0) continue;
                if (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element))
                {
                    int a0 = 0, b0 = len;
                    if (i == anchorIndex)
                    {
                        int off = Math.Clamp(_selAnchorOffset, 0, len);
                        if (forward) a0 = off; else b0 = off;
                    }
                    if (i == focusIndex)
                    {
                        int off = Math.Clamp(_selFocusOffset, 0, len);
                        if (forward) b0 = off; else a0 = off;
                    }
                    if (b0 > a0 &&
                        TryGetSelectionAnimationOffset(box, frameView.RootBox, out float controlAnimatedX))
                    {
                        PaintSelectionControl(g, box, boxOffsetX + controlAnimatedX,
                            boxOffsetY, selBrush, a0, b0);
                    }
                    continue;
                }
                if (!TryGetSelectionAnimationOffset(box, frameView.RootBox, out float animatedX))
                    continue;

                int a = 0, b = len;
                if (i == anchorIndex)
                {
                    int off = Math.Clamp(_selAnchorOffset, 0, len);
                    if (forward) a = off; else b = off;
                }
                if (i == focusIndex)
                {
                    int off = Math.Clamp(_selFocusOffset, 0, len);
                    if (forward) b = off; else a = off;
                }
                if (b < a) (a, b) = (b, a);
                if (b <= a) continue;

                foreach (var span in SelectionVisualSpans(g, box, a, b))
                    selectedSpans.Add((box,
                        new RectangleF(span.X + animatedX, span.Y, span.Width, span.Height),
                        boxOffsetX, boxOffsetY));
            }

            BridgeWordGaps(selectedSpans);
            PaintSelectedIframes(g, selBrush, frameView.RootBox, ordered[firstIndex],
                ordered[lastIndex], offsetX, offsetY, contentRect);
            foreach (var (box, span, boxOffsetX, boxOffsetY) in selectedSpans)
            {
                foreach (var visible in VisibleOverlayRects(
                             box, span, boxOffsetX, boxOffsetY, contentRect))
                    g.FillRectangle(selBrush, visible.X, visible.Y,
                        visible.Width, visible.Height);
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    private Color GetActiveLinkPaintColor(DomElement link, DomDocument document)
    {
        // Match Renderer.PaintText's legacy BODY ALINK rules without resolving
        // CSS again. Active state is paint-only, so the geometry and computed
        // font metrics remain exactly those of the cached page display list.
        if (link.Style?.OwnColor == true)
            return link.Style.Color;

        return StyleResolver.GetALinkColor(document);
    }

    private void PaintPressedLinkOverlay(Graphics g, float paintScrollX, float paintScrollY)
    {
        var link = _pressedControl;
        if (link == null || link.TagName != "a" || !link.HasAttr("href") || _fontCache == null)
            return;

        DomDocument? document = _pressedControlFrame?.Document ?? _document;
        LayoutBox? root = _pressedControlFrame?.RootBox ?? _rootBox;
        if (document == null || root == null) return;

        RectangleF frameRect = RectangleF.Empty;
        float offsetX = -paintScrollX;
        float offsetY = -paintScrollY;
        if (_pressedControlFrame != null)
        {
            if (!TryGetFrameScreenRect(_pressedControlFrame, out frameRect)) return;
            offsetX = frameRect.X - _pressedControlFrame.Scroll.X;
            offsetY = frameRect.Y - _pressedControlFrame.Scroll.Y;
            var state = g.Save();
            try
            {
                g.SetClip(frameRect, CombineMode.Intersect);
                PaintPressedLinkTextRuns(g, root, link, document, offsetX, offsetY);
            }
            finally { g.Restore(state); }
            return;
        }

        PaintPressedLinkTextRuns(g, root, link, document, offsetX, offsetY);
    }

    private void PaintPressedLinkTextRuns(Graphics g, LayoutBox root, DomElement link,
                                          DomDocument document, float offsetX, float offsetY)
    {
        foreach (var box in root.Descendants())
        {
            if (!IsSelectionEligibleBox(box) || !IsElementWithin(box.Element, link))
                continue;

            var style = box.StyleOverride ?? box.Element?.Style;
            if (style == null) continue;
            var font = ResolveFieldFontFromStyle(style);
            if (font == null) continue;

            string text = TransformSelectionText(box.TextRun ?? string.Empty, style.TextTransform);
            if (string.IsNullOrEmpty(text)) continue;

            Color color = GetActiveLinkPaintColor(link, document);
            // The legacy HTML in question uses ordinary left-aligned inline text.
            // Keep the exact box origin; no layout-affecting state is changed.
            float x = box.ContentRect.X + offsetX;
            float y = box.ContentRect.Y + offsetY;
            if (style.LineHeightMode != LineHeightMode.Normal)
                y += Math.Max(0f, (box.ContentRect.Height - font.GetHeight(g)) / 2f);
            if (!float.IsFinite(x) || !float.IsFinite(y)) continue;

            using var brush = new SolidBrush(color);
            using var fmt = NewSelectionFormat();
            g.DrawString(text, font, brush, x, y, fmt);
        }
    }

    private Font? ResolveFieldFontFromStyle(ComputedStyle style)
    {
        if (_fontCache == null) return null;
        return _fontCache.Resolve(style.FontFamily, style.FontSize,
            (int)style.FontWeight,
            style.FontStyle == FontStyleValue.Italic,
            style.FontStyle == FontStyleValue.Oblique);
    }

    private void PaintPageSelectAllOverlay(Graphics g, float paintScrollX, float paintScrollY)
    {
        if (_rootBox == null) return;

        PaintSelectAllTreeOverlay(g, _rootBox, _document!, -paintScrollX, -paintScrollY,
            includeFields: true);

        // Frame documents are separate layout trees and are not descendants of
        // the page tree. Ctrl+A on the page must still select their text and
        // their form-control values visually.
        foreach (var (box, view) in _frames.ToArray())
        {
            var dest = new RectangleF(
                box.X - paintScrollX,
                box.Y - paintScrollY,
                box.Width, box.Height);
            PaintFrameSelectAllOverlay(g, view, dest);
        }
    }

    private void PaintFrameSelectAllOverlay(Graphics g, FrameView view, RectangleF destRect)
    {
        if (view.RootBox == null || !TryGetFrameBoxForView(view, out var hostBox)) return;
        var metrics = GetFrameScrollMetrics(hostBox, view);
        var clip = IntersectRect(destRect,
            new RectangleF(destRect.X, destRect.Y,
                Math.Max(0f, metrics.ViewportWidth), Math.Max(0f, metrics.ViewportHeight)));
        if (clip.Width <= 0.01f || clip.Height <= 0.01f) return;

        int state = g.Save();
        try
        {
            g.SetClip(clip, CombineMode.Intersect);
            float ox = destRect.X - view.Scroll.X;
            float oy = destRect.Y - view.Scroll.Y;
            PaintSelectAllTreeOverlay(g, view.RootBox, view.Document, ox, oy, includeFields: true);
            foreach (var (childBox, childView) in view.ChildFrames)
            {
                var childDest = new RectangleF(
                    destRect.X + childBox.X - view.Scroll.X,
                    destRect.Y + childBox.Y - view.Scroll.Y,
                    childBox.Width, childBox.Height);
                PaintFrameSelectAllOverlay(g, childView, childDest);
            }
        }
        finally { g.Restore(state); }
    }

    private static IEnumerable<LayoutBox> EnumerateSelectionTree(LayoutBox root)
    {
        yield return root;
        foreach (var box in root.Descendants())
            yield return box;
    }

    private void PaintSelectAllTreeOverlay(Graphics g, LayoutBox root, DomDocument document,
                                           float offsetX, float offsetY, bool includeFields)
    {
        using var selBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 170));
        var selectedSpans = new List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)>();
        foreach (var box in EnumerateSelectionTree(root))
        {
            if (IsSelectionEligibleBox(box) &&
                TryGetSelectionAnimationOffset(box, root, out float animatedX))
            {
                foreach (var span in SelectionVisualSpans(g, box, 0, box.TextRun!.Length))
                    selectedSpans.Add((box,
                        new RectangleF(span.X + animatedX, span.Y, span.Width, span.Height),
                        offsetX, offsetY));
            }

            if (IsIframeBox(box))
                FillSelectedBox(g, selBrush, box, offsetX, offsetY);

            if (!includeFields || box.BoxType != BoxType.Replaced ||
                !IsPageSelectableControl(box.Element))
                continue;

            if (!TryGetSelectionAnimationOffset(box, root, out float controlAnimatedX))
                continue;

            float controlOffsetX = offsetX + controlAnimatedX;
            if (IsEditableField(box.Element!))
                PaintSelectAllEditableField(g, box, controlOffsetX, offsetY);
            else
                PaintSelectAllControl(g, box, controlOffsetX, offsetY);
        }

        BridgeWordGaps(selectedSpans);
        foreach (var (box, span, spanOffsetX, spanOffsetY) in selectedSpans)
        {
            foreach (var visible in VisibleOverlayRects(box, span, spanOffsetX, spanOffsetY))
                g.FillRectangle(selBrush, visible.X, visible.Y,
                    visible.Width, visible.Height);
        }
    }

    /// <summary>Words are separate boxes, so stretch each highlight to the
    /// next word on the same line of the same block.</summary>
    private static void BridgeWordGaps(
        List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)> spans)
    {
        static LayoutBox? BlockOf(LayoutBox box)
        {
            var parent = box.Parent;
            while (parent is { BoxType: BoxType.Inline or BoxType.Anonymous })
                parent = parent.Parent;
            return parent;
        }

        for (int i = 0; i + 1 < spans.Count; i++)
        {
            var current = spans[i];
            var next = spans[i + 1];
            float height = Math.Min(current.Span.Height, next.Span.Height);
            float overlap = Math.Min(current.Span.Bottom, next.Span.Bottom) -
                            Math.Max(current.Span.Top, next.Span.Top);
            float gap = next.Span.Left - current.Span.Right;
            // A wider gap is layout (a float, a tab stop), not a space.
            if (overlap < height / 2f || gap <= 0f || gap > height ||
                !ReferenceEquals(BlockOf(current.Box), BlockOf(next.Box)))
                continue;
            current.Span = new RectangleF(current.Span.X, current.Span.Y,
                next.Span.Left - current.Span.Left, current.Span.Height);
            spans[i] = current;
        }
    }

    private static bool IsIframeBox(LayoutBox box) =>
        box.BoxType == BoxType.Frame && box.Element?.TagName == "iframe";

    private static void FillSelectedBox(Graphics g, SolidBrush brush, LayoutBox box,
        float offsetX, float offsetY, RectangleF? clip = null)
    {
        var rect = new RectangleF(box.X, box.Y, box.Width, box.Height);
        foreach (var visible in VisibleOverlayRects(box, rect, offsetX, offsetY, clip))
            g.FillRectangle(brush, visible.X, visible.Y, visible.Width, visible.Height);
    }

    /// <summary>An iframe between the two ends of a selection is highlighted
    /// whole, as other browsers do.</summary>
    private static void PaintSelectedIframes(Graphics g, SolidBrush brush, LayoutBox root,
        LayoutBox first, LayoutBox last, float offsetX, float offsetY, RectangleF? clip = null)
    {
        bool inside = false;
        foreach (var box in EnumerateSelectionTree(root))
        {
            if (ReferenceEquals(box, first)) inside = true;
            if (inside && IsIframeBox(box))
                FillSelectedBox(g, brush, box, offsetX, offsetY, clip);
            if (ReferenceEquals(box, last)) break;
        }
    }

    private void PaintSelectAllControl(Graphics g, LayoutBox box,
                                       float offsetX, float offsetY)
    {
        // Select-all uses the same text-only control painter as drag selection.
        // In particular, a <select> exposes only its option label text, never
        // the bevel, arrow glyph, or unused control face. Buttons are excluded
        // by IsPageSelectableControl and therefore never get a page-selection
        // highlight.
        if (!IsPageSelectableControl(box.Element)) return;
        using var highlight = new SolidBrush(Color.FromArgb(120, 0, 0, 170));
        PaintSelectionControl(g, box, offsetX, offsetY, highlight);
    }

    private void PaintSelectAllEditableField(Graphics g, LayoutBox box,
                                             float offsetX, float offsetY)
    {
        var el = box.Element;
        if (el == null || !IsEditableField(el)) return;
        string text = GetFieldText(el);
        if (text.Length == 0) return;

        var font = ResolveFieldFont(el);
        if (font == null) return;
        // The renderer paints the control inside BorderRect.  ContentRect can
        // include layout slack on legacy replaced boxes, which previously let
        // the select-all overlay spill a blue strip outside the actual input.
        var face = IntersectRect(box.ContentRect, box.BorderRect);
        face.X += offsetX; face.Y += offsetY;
        if (face.Width <= 0.01f || face.Height <= 0.01f) return;
        using var format = NewFieldFormat(noWrap: true);
        format.LineAlignment = StringAlignment.Center;

        using var highlight = new SolidBrush(Color.FromArgb(120, 0, 0, 170));

        int state = g.Save();
        try
        {
            // Ctrl+A is a visual overlay, so a replaced control must be clipped
            // to its own face exactly like the focused-field renderer. Otherwise
            // a long textarea line/selection can paint a free-floating blue block
            // outside the input and make it look like a random page selection.
            g.SetClip(face, CombineMode.Intersect);

            if (el.TagName == "textarea")
            {
                var lines = GetTextareaLines(el, box, text, font);
                float lineHeight = font.GetHeight(g);
                var textareaState = GetTextareaRenderState(el);
                float textX = face.X + 3f - textareaState.ScrollX;
                float textY = face.Y + 2f - textareaState.ScrollLine * font.GetHeight(g);
                using var lineFormat = NewFieldFormat(noWrap: true);
                for (int i = 0; i < lines.Count; i++)
                {
                    var (start, end) = lines[i];
                    if (end <= start) continue;
                    float width = g.MeasureString(text[start..end], font, int.MaxValue, lineFormat).Width;
                    float lineY = textY + i * lineHeight;
                    g.FillRectangle(highlight, textX, lineY, Math.Max(1f, width), lineHeight);
                }
                return;
            }

        bool password = el.GetAttrOrDefault("type", "text").Trim()
            .Equals("password", StringComparison.OrdinalIgnoreCase);
        string visual = password ? new string('*', text.Length) : text;
        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float advance = password ? GetPasswordGlyphAdvance(g, font, format) : 0f;
        float totalWidth = GetSingleLineFieldTextWidth(g, visual, font, format, password, advance);
        float alignedOffset = GetSingleLineFieldAlignmentOffset(
            visibleWidth, totalWidth, GetFieldTextAlign(el));
        // Ctrl+A must paint from the same internal viewport as the renderer.
        // Find can intentionally move an unfocused input to the right; ignoring
        // that offset here made the selected value jump back to the left edge.
        float fieldScroll = password || el.TagName != "input"
            ? 0f
            : GetFieldViewportScrollX(el, box);
        float textXSingle = face.X + 3f + alignedOffset - fieldScroll;
        float alignedTextWidth = totalWidth;
        if (alignedTextWidth <= 0.01f) return;

        float visibleLeft = face.Left + 2f;
        float visibleRight = face.Right - 2f;
        float drawLeft = Math.Max(visibleLeft, textXSingle);
        float drawRight = Math.Min(visibleRight, textXSingle + alignedTextWidth + 1f);
        if (drawRight <= drawLeft) return;

        // Tint only: the renderer has already drawn the value, the same as for
        // page text under Ctrl+A.
        g.FillRectangle(highlight, drawLeft, face.Top,
            drawRight - drawLeft, face.Height);
        }
        finally
        {
            g.Restore(state);
        }
    }

    private string GetSelectAllText()
    {
        LayoutBox? root = _selectionFrame?.RootBox ?? _rootBox;
        if (root == null) return string.Empty;
        var parts = new List<string>();
        AppendSelectAllText(root, parts);
        if (_selectionFrame == null)
        {
            foreach (var (_, view) in _frames.ToArray())
                AppendFrameSelectAllText(view, parts);
        }
        return string.Concat(parts);
    }

    private static void AppendSelectAllText(LayoutBox root, List<string> parts)
    {
        // Keep this helper's public shape for the existing frame traversal, but
        // build a visual-order string so spaces between layout fragments are not
        // silently lost when Ctrl+A is copied.
        var boxes = EnumerateSelectionTree(root)
            .Where(IsSelectionRangeBox)
            .Select((box, index) => (box, index))
            .OrderBy(item => item.box.ContentRect.Top)
            .ThenBy(item => item.box.ContentRect.Left)
            .ThenBy(item => item.index)
            .Select(item => item.box)
            .ToList();

        var sb = new StringBuilder();
        LayoutBox? previous = null;
        foreach (var box in boxes)
        {
            string text = IsSelectionEligibleBox(box)
                ? (box.TextRun ?? string.Empty)
                : (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element)
                    ? GetSelectableControlText(box.Element!)
                    : string.Empty);
            if (text.Length == 0) continue;
            if (previous != null) AppendSelectionSeparator(sb, previous, box);
            sb.Append(text);
            previous = box;
        }

        if (sb.Length > 0) parts.Add(sb.ToString());
    }

    private static void AppendFrameSelectAllText(FrameView view, List<string> parts)
    {
        if (view.RootBox != null)
            AppendSelectAllText(view.RootBox, parts);
        foreach (var (_, child) in view.ChildFrames)
            AppendFrameSelectAllText(child, parts);
    }

    private void PaintSelectionControl(Graphics g, LayoutBox box,
                                      float offsetX, float offsetY,
                                      SolidBrush brush, int start = 0, int end = -1)
    {
        var element = box.Element;
        if (!IsPageSelectableControl(element)) return;

        var face = IntersectRect(box.ContentRect, box.BorderRect);
        if (face.Width <= 0.01f || face.Height <= 0.01f) return;

        var font = ResolveFieldFont(element!);
        if (font == null) return;

        int state = g.Save();
        try
        {
            g.SetClip(new RectangleF(face.X + offsetX, face.Y + offsetY,
                face.Width, face.Height), CombineMode.Intersect);

            // A single-row <select> is a control surface, but only its option
            // glyphs participate in text selection.  Never paint the arrow,
            // bevel, or unused face area.
            if (element!.TagName == "select")
            {
                var options = element.Descendants().OfType<DomElement>()
                    .Where(o => o.TagName == "option").ToList();
                if (options.Count == 0) return;

                bool listbox = element.HasAttr("multiple") ||
                               element.GetAttrInt("size", 1) > 1;
                var format = NewFieldFormat(noWrap: true);
                if (!listbox)
                {
                    var selected = options.FirstOrDefault(o => o.HasAttr("selected")) ?? options[0];
                    string sourceText = GetSelectOptionText(selected);
                    string text = GlyphSubstitution.MapGlyphs(sourceText);
                    if (text.Length == 0) return;
                    start = Math.Clamp(start, 0, sourceText.Length);
                    end = end < 0 ? sourceText.Length : Math.Clamp(end, start, sourceText.Length);
                    if (end <= start) return;
                    float textMax = Math.Max(1f, face.Width - 18f);
                    float fullWidth = Math.Min(textMax,
                        g.MeasureString(text, font, int.MaxValue, format).Width);
                    float lineH = Math.Min(face.Height - 2f, Math.Max(1f, font.GetHeight(g)));
                    float x = face.X + 3f;
                    float y = face.Y + Math.Max(0f, (face.Height - lineH) / 2f);
                    float left = x + g.MeasureString(text[..Math.Min(start, text.Length)], font, int.MaxValue, format).Width;
                    float right = x + g.MeasureString(text[..Math.Min(end, text.Length)], font, int.MaxValue, format).Width;
                    left = Math.Max(x, Math.Min(left, x + fullWidth));
                    right = Math.Max(left, Math.Min(right, x + fullWidth));
                    if (right > left)
                        g.FillRectangle(brush, left + offsetX, y + offsetY,
                            Math.Max(1f, right - left + 1f), lineH);
                    return;
                }

                int visibleRows = GetSelectVisibleRows(element);
                int scrollOffset = GetSelectScrollOffset(element);
                float rowH = font.GetHeight(g) + 2f;
                float optionWidth = Math.Max(1f, face.Width - (options.Count > visibleRows ? 14f : 0f));
                var optionClip = new RectangleF(face.X + offsetX, face.Y + offsetY, optionWidth, face.Height);
                int optionState = g.Save();
                try
                {
                    g.SetClip(optionClip, CombineMode.Intersect);
                    int rows = Math.Min(visibleRows, options.Count - scrollOffset);
                    int globalOffset = 0;
                    for (int row = 0; row < scrollOffset; row++)
                        globalOffset += GlyphSubstitution.MapGlyphs(GetSelectOptionText(options[row])).Length + 1;

                    for (int row = 0; row < rows; row++)
                    {
                        var opt = options[scrollOffset + row];
                        string source = GetSelectOptionText(opt);
                        string text = GlyphSubstitution.MapGlyphs(source);
                        int optionStart = globalOffset;
                        int optionEnd = optionStart + source.Length;
                        int a = Math.Clamp(start, optionStart, optionEnd);
                        int b = end < 0 ? optionEnd : Math.Clamp(end, optionStart, optionEnd);
                        if (b > a && text.Length > 0)
                        {
                            int localA = Math.Clamp(a - optionStart, 0, text.Length);
                            int localB = Math.Clamp(b - optionStart, localA, text.Length);
                            float prefixA = g.MeasureString(text[..Math.Min(localA, text.Length)], font, int.MaxValue, format).Width;
                            float prefixB = g.MeasureString(text[..Math.Min(localB, text.Length)], font, int.MaxValue, format).Width;
                            float y = face.Y + row * rowH;
                            float drawTop = y + offsetY;
                            float left = face.X + 3f + prefixA + offsetX;
                            float right = face.X + 3f + prefixB + offsetX;
                            if (right > left)
                                g.FillRectangle(brush, left, drawTop, right - left,
                                    Math.Min(rowH, face.Bottom - y));
                        }
                        globalOffset = optionEnd + 1;
                    }
                }
                finally { g.Restore(optionState); }
                return;
            }

            string textValue = element.TagName == "textarea"
                ? GetFieldText(element) : GetSelectableControlText(element);
            if (textValue.Length == 0) return;

            string visual = element.GetAttrOrDefault("type", "text").Trim()
                .Equals("password", StringComparison.OrdinalIgnoreCase)
                ? new string('*', textValue.Length)
                : GlyphSubstitution.MapGlyphs(textValue);
            var sf = NewFieldFormat(noWrap: true);
            sf.LineAlignment = StringAlignment.Center;
            float widthValue = Math.Min(Math.Max(1f, face.Width - 6f),
                g.MeasureString(visual, font, int.MaxValue, sf).Width);
            g.FillRectangle(brush, face.X + 3f + offsetX, face.Y + offsetY,
                Math.Max(1f, widthValue), face.Height);
        }
        finally { g.Restore(state); }
    }

    private void PaintSemanticTextSelectionScope(Graphics g, LayoutBox root,
                                                  DomElement scope, float offsetX, float offsetY)
    {
        using var brush = new SolidBrush(Color.FromArgb(110, 0, 0, 170));
        var selectedSpans = new List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)>();
        foreach (var box in EnumerateSelectionTree(root))
        {
            if (!IsSelectionEligibleBox(box) || !IsElementWithin(box.Element, scope))
                continue;
            if (!TryGetSelectionAnimationOffset(box, root, out float animatedX))
                continue;
            foreach (var span in SelectionVisualSpans(g, box, 0, box.TextRun!.Length))
                selectedSpans.Add((box,
                    new RectangleF(span.X + animatedX, span.Y, span.Width, span.Height),
                    offsetX, offsetY));
        }

        BridgeWordGaps(selectedSpans);
        foreach (var (box, span, spanOffsetX, spanOffsetY) in selectedSpans)
        {
            foreach (var visible in VisibleOverlayRects(box, span, spanOffsetX, spanOffsetY))
                g.FillRectangle(brush, visible.X, visible.Y,
                    visible.Width, visible.Height);
        }
    }

    private void PaintPageSelectionOverlay(Graphics g, float paintScrollX, float paintScrollY)
    {
        if (_rootBox == null || _selAnchor == null || _selFocus == null) return;
        using var selBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 170));
        // Selections inside frames belong to the frame document's layout
        // tree. Using the top-level page tree here makes every frame endpoint
        // look absent, so the selection is created but never painted.
        var selectionRoot = _selectionFrame?.RootBox ?? _rootBox;
        if (selectionRoot == null) return;
        if (_selectionSemanticScope != null &&
            ReferenceEquals(_selectionSemanticScopeFrame, _selectionFrame))
        {
            if (_selectionFrame != null && TryGetFrameDestinationRect(_selectionFrame, out var semanticFrameDest))
            {
                int semanticState = g.Save();
                try
                {
                    g.SetClip(semanticFrameDest, CombineMode.Intersect);
                    PaintSemanticTextSelectionScope(g, selectionRoot, _selectionSemanticScope,
                        semanticFrameDest.X - _selectionFrame.Scroll.X,
                        semanticFrameDest.Y - _selectionFrame.Scroll.Y);
                }
                finally { g.Restore(semanticState); }
            }
            else
            {
                PaintSemanticTextSelectionScope(g, selectionRoot, _selectionSemanticScope,
                    -paintScrollX, -paintScrollY);
            }
            return;
        }
        var ordered = OrderedSelectionRangeBoxes(selectionRoot);
        int anchorIndex = ordered.IndexOf(_selAnchor);
        int focusIndex = ordered.IndexOf(_selFocus);
        if (anchorIndex < 0 || focusIndex < 0) return;

        bool forward = anchorIndex < focusIndex ||
            (anchorIndex == focusIndex && _selAnchorOffset <= _selFocusOffset);
        int firstIndex = Math.Min(anchorIndex, focusIndex);
        int lastIndex = Math.Max(anchorIndex, focusIndex);
        float offsetX = -paintScrollX;
        float offsetY = -paintScrollY;
        if (_selectionFrame != null && TryGetFrameDestinationRect(_selectionFrame, out var frameDest))
        {
            offsetX = frameDest.X - _selectionFrame.Scroll.X;
            offsetY = frameDest.Y - _selectionFrame.Scroll.Y;
        }

        var selectedSpans = new List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)>();
        for (int i = firstIndex; i <= lastIndex; i++)
        {
            var box = ordered[i];
            float boxOffsetX = offsetX;
            float boxOffsetY = offsetY;
            if (_selectionFrame == null && IsInsideFixedPositionedBox(box))
            {
                boxOffsetX = 0f;
                boxOffsetY = 0f;
            }
            int len = GetSelectionBoxTextLength(box);
            if (len == 0) continue;
            if (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element))
            {
                int a0 = 0, b0 = len;
                if (i == anchorIndex)
                {
                    int off = Math.Clamp(_selAnchorOffset, 0, len);
                    if (forward) a0 = off; else b0 = off;
                }
                if (i == focusIndex)
                {
                    int off = Math.Clamp(_selFocusOffset, 0, len);
                    if (forward) b0 = off; else a0 = off;
                }
                if (b0 > a0 &&
                    TryGetSelectionAnimationOffset(box, selectionRoot, out float controlAnimatedX))
                {
                    PaintSelectionControl(g, box, boxOffsetX + controlAnimatedX,
                        boxOffsetY, selBrush, a0, b0);
                }
                continue;
            }
            if (!TryGetSelectionAnimationOffset(box, selectionRoot, out float animatedX))
                continue;
            int a = 0, b = len;
            if (i == anchorIndex)
            {
                int off = Math.Clamp(_selAnchorOffset, 0, len);
                if (forward) a = off; else b = off;
            }
            if (i == focusIndex)
            {
                int off = Math.Clamp(_selFocusOffset, 0, len);
                if (forward) b = off; else a = off;
            }
            if (b < a) (a, b) = (b, a);
            if (b <= a) continue;
            foreach (var span in SelectionVisualSpans(g, box, a, b))
                selectedSpans.Add((box,
                    new RectangleF(span.X + animatedX, span.Y, span.Width, span.Height),
                    boxOffsetX, boxOffsetY));
        }
        BridgeWordGaps(selectedSpans);
        PaintSelectedIframes(g, selBrush, selectionRoot, ordered[firstIndex],
            ordered[lastIndex], offsetX, offsetY);
        foreach (var (box, span, boxOffsetX, boxOffsetY) in selectedSpans)
        {
            foreach (var visible in VisibleOverlayRects(box, span, boxOffsetX, boxOffsetY))
                g.FillRectangle(selBrush, visible.X, visible.Y,
                    visible.Width, visible.Height);
        }
    }

    // Occlusion testing walks most of the tree, and animated pages repaint
    // constantly. Results are kept in document coordinates; a reflow makes new
    // boxes, so old entries simply get collected.
    private static readonly ConditionalWeakTable<LayoutBox,
        Dictionary<(RectangleF Span, float ScrollX, float ScrollY), IReadOnlyList<RectangleF>>>
        OverlayRectCache = new();

    // Set while overlays paint over a published frame.
    private static IReadOnlyDictionary<LayoutBox, (float X, float Y)>? _paintedScroll;

    private static (float X, float Y) OverlayScroll(LayoutBox box) =>
        _paintedScroll is { } painted && painted.TryGetValue(box, out var offset)
            ? offset
            : (box.ScrollOffsetX, box.ScrollOffsetY);   // e.g. boxes inside frames

    private static IReadOnlyList<RectangleF> VisibleOverlayRects(
        LayoutBox box, RectangleF span, float offsetX, float offsetY,
        RectangleF? additionalClip = null)
    {
        float scrollX = 0f, scrollY = 0f;
        for (var current = box; current != null; current = current.Parent)
        {
            var (x, y) = OverlayScroll(current);
            scrollX += x;
            scrollY += y;
        }

        var entries = OverlayRectCache.GetOrCreateValue(box);
        var key = (span, scrollX, scrollY);
        if (!entries.TryGetValue(key, out var document))
        {
            // Moving text (tickers) adds a new span each step; don't hoard them.
            if (entries.Count >= 8) entries.Clear();
            entries[key] = document = ComputeOverlayRects(box, span);
        }

        var result = new List<RectangleF>(document.Count);
        foreach (var source in document)
        {
            var rect = source;
            rect.Offset(offsetX, offsetY);
            if (additionalClip is { } clip)
                rect = IntersectRect(rect, clip);
            if (rect.Width > 0.01f && rect.Height > 0.01f)
                result.Add(rect);
        }
        return result;
    }

    private static IReadOnlyList<RectangleF> ComputeOverlayRects(LayoutBox box, RectangleF span)
    {
        const float offsetX = 0f, offsetY = 0f;
        var initial = ClipOverlayRectToAncestors(box, span, offsetX, offsetY);
        if (initial.Width <= 0.01f || initial.Height <= 0.01f)
            return Array.Empty<RectangleF>();

        var visible = new List<RectangleF> { initial };
        var root = box;
        while (root.Parent != null)
            root = root.Parent;
        if (_occluders?.Root != root)
            _occluders = new Occluders(root);
        if (!_occluders.PaintedAfter.TryGetValue(box, out int first))
            return visible;

        for (int i = first; i < _occluders.Covers.Count; i++)
        {
            if (_occluders.Covers[i] is not { } cover || !cover.IntersectsWith(initial))
                continue;
            visible = visible.SelectMany(rect => SubtractRect(rect, cover)).ToList();
            if (visible.Count == 0)
                return Array.Empty<RectangleF>();
        }

        return visible;
    }

    // Built at most once per paint. Walking the later siblings for every
    // selected span cost spans x boxes, which took seconds on large tables.
    private static Occluders? _occluders;

    // Measuring a scroll box walks its whole subtree, and every selected span
    // and occluder inside it asks. Cleared on each paint.
    private static readonly Dictionary<LayoutBox, OverflowScrollMetrics> ScrollBarCache = new();

    private sealed class Occluders
    {
        public readonly LayoutBox Root;
        // One entry per box in paint order; null when the box hides nothing.
        public readonly List<RectangleF?> Covers = new();
        // Index of the first entry painted over a box and its subtree.
        public readonly Dictionary<LayoutBox, int> PaintedAfter = new();

        public Occluders(LayoutBox root)
        {
            Root = root;
            Add(root);
        }

        private void Add(LayoutBox box)
        {
            Covers.Add(HasOpaqueSelectionOccluder(box)
                ? ClipOverlayRectToAncestors(box, box.BorderRect, 0f, 0f)
                : null);
            foreach (var child in box.Children.OrderBy(c => c.Element?.Style?.ZIndex ?? 0))
                Add(child);
            PaintedAfter[box] = Covers.Count;
        }
    }

    private static bool HasOpaqueSelectionOccluder(LayoutBox box)
    {
        var element = box.Element;
        var style = element?.Style;
        if (element == null || style == null)
            return false;
        if (style.BackgroundColor.A == 255)
            return true;
        return !string.IsNullOrWhiteSpace(element.GetAttr("bgcolor"));
    }

    private static IEnumerable<RectangleF> SubtractRect(RectangleF source, RectangleF cover)
    {
        var overlap = IntersectRect(source, cover);
        if (overlap.Width <= 0.01f || overlap.Height <= 0.01f)
        {
            yield return source;
            yield break;
        }

        if (overlap.Top > source.Top)
            yield return new RectangleF(source.Left, source.Top,
                source.Width, overlap.Top - source.Top);
        if (overlap.Bottom < source.Bottom)
            yield return new RectangleF(source.Left, overlap.Bottom,
                source.Width, source.Bottom - overlap.Bottom);
        if (overlap.Left > source.Left)
            yield return new RectangleF(source.Left, overlap.Top,
                overlap.Left - source.Left, overlap.Height);
        if (overlap.Right < source.Right)
            yield return new RectangleF(overlap.Right, overlap.Top,
                source.Right - overlap.Right, overlap.Height);
    }

    private static RectangleF ClipOverlayRectToAncestors(
        LayoutBox box, RectangleF rect, float offsetX, float offsetY)
    {
        var clippingAncestors = new List<LayoutBox>();
        for (var current = box; current != null; current = current.Parent)
        {
            if (current.Element is not { } element ||
                !ReferenceEquals(element.LayoutBox, current) ||
                element.Style is not { } style)
                continue;

            bool clipsOverflow = style.Overflow != OverflowValue.Visible;
            bool clipsRect = style.Position != PositionValue.Static && style.Clip.HasValue;
            if (clipsOverflow || clipsRect)
                clippingAncestors.Add(current);
        }

        if (clippingAncestors.Count == 0)
        {
            rect.Offset(offsetX, offsetY);
            return rect;
        }

        clippingAncestors.Reverse();
        float outerScrollX = 0f;
        float outerScrollY = 0f;
        float totalScrollX = 0f;
        float totalScrollY = 0f;
        foreach (var ancestor in clippingAncestors)
        {
            if (ancestor.Element?.Style?.Overflow is OverflowValue.Scroll or OverflowValue.Auto)
            {
                var (x, y) = OverlayScroll(ancestor);
                totalScrollX += x;
                totalScrollY += y;
            }
        }

        rect.Offset(offsetX - totalScrollX, offsetY - totalScrollY);
        foreach (var ancestor in clippingAncestors)
        {
            var style = ancestor.Element!.Style!;
            if (style.Position != PositionValue.Static && style.Clip is { } clipRect)
            {
                var bounds = ancestor.BorderRect;
                float left = clipRect.Left ?? 0f;
                float top = clipRect.Top ?? 0f;
                float right = clipRect.Right ?? bounds.Width;
                float bottom = clipRect.Bottom ?? bounds.Height;
                var clip = new RectangleF(
                    bounds.X + left + offsetX - outerScrollX,
                    bounds.Y + top + offsetY - outerScrollY,
                    Math.Max(0f, right - left),
                    Math.Max(0f, bottom - top));
                rect = IntersectRect(rect, clip);
                if (rect.Width <= 0.01f || rect.Height <= 0.01f)
                    return RectangleF.Empty;
            }

            if (style.Overflow != OverflowValue.Visible)
            {
                var clip = ancestor.PaddingRect;
                clip.Offset(offsetX - outerScrollX, offsetY - outerScrollY);
                if (style.Overflow is OverflowValue.Scroll or OverflowValue.Auto)
                {
                    if (!ScrollBarCache.TryGetValue(ancestor, out var metrics))
                        ScrollBarCache[ancestor] = metrics = ancestor.GetOverflowScrollMetrics();
                    if (metrics.HasVerticalScrollbar)
                        clip.Width = Math.Max(0f, clip.Width - 14f);
                    if (metrics.HasHorizontalScrollbar)
                        clip.Height = Math.Max(0f, clip.Height - 14f);
                }
                rect = IntersectRect(rect, clip);
                if (rect.Width <= 0.01f || rect.Height <= 0.01f)
                    return RectangleF.Empty;
            }

            if (style.Overflow is OverflowValue.Scroll or OverflowValue.Auto)
            {
                var (x, y) = OverlayScroll(ancestor);
                outerScrollX += x;
                outerScrollY += y;
            }
        }
        return rect;
    }

    private static RectangleF IntersectRect(RectangleF a, RectangleF b)
    {
        float left = Math.Max(a.Left, b.Left);
        float top = Math.Max(a.Top, b.Top);
        float right = Math.Min(a.Right, b.Right);
        float bottom = Math.Min(a.Bottom, b.Bottom);
        return new RectangleF(left, top,
            Math.Max(0f, right - left), Math.Max(0f, bottom - top));
    }

    // WinForms/GDI text rectangles and the Skia control renderer both use the
    // font's line height as their vertical centering unit.  Find used to place
    // the highlight at the raw control-top, so inputs/buttons/selects looked
    // a few pixels too high even though their text itself was centered. Keep
    // the overlay on the exact same vertical origin as the control renderer.
    private static float CenteredFieldTextTop(RectangleF rect, float lineHeight) =>
        rect.Top + Math.Max(0f, (rect.Height - lineHeight) * 0.5f);

    private void PaintFindHighlights(Graphics g, float paintScrollX, float paintScrollY)
    {
        if (_findMatches.Count == 0 || string.IsNullOrEmpty(_findText)) return;

        // Find uses one visual treatment everywhere. There is deliberately no
        // separate active color: every match is the same yellow box + border.
        using var matchBrush = new SolidBrush(Color.FromArgb(96, 255, 235, 59));
        using var matchPen = new Pen(Color.FromArgb(190, 160, 100, 0), 1f);
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var viewportSize = GetViewportSize();
        var viewportRect = new RectangleF(0f, 0f,
            viewportSize.Width / zoom, viewportSize.Height / zoom);
        var frameScreenRects = new Dictionary<FrameView, RectangleF?>();

        for (int i = 0; i < _findMatches.Count; i++)
        {
            var match = _findMatches[i];
            var segments = match.Segments;
            if (segments == null || segments.Count == 0)
                segments = new[] { new FindMatchSegment(match.Frame, match.Box,
                    match.Start, match.Length, match.SourceElement) };

            var textSpans = new List<(LayoutBox Box, RectangleF Span, float OffsetX, float OffsetY)>();
            FrameView? spanFrame = null;
            RectangleF? spanClip = null;

            void DrawTextSpans()
            {
                if (textSpans.Count == 0) return;
                BridgeWordGaps(textSpans);
                int clipState = -1;
                if (spanClip is { } textClip)
                {
                    clipState = g.Save();
                    g.SetClip(textClip, CombineMode.Intersect);
                }
                foreach (var (_, span, spanOffsetX, spanOffsetY) in textSpans)
                {
                    var drawRect = new RectangleF(
                        span.X + spanOffsetX, span.Y + spanOffsetY,
                        span.Width, span.Height);
                    g.FillRectangle(matchBrush, drawRect);
                    g.DrawRectangle(matchPen, drawRect.X, drawRect.Y,
                        Math.Max(0.5f, drawRect.Width - 0.5f),
                        Math.Max(0.5f, drawRect.Height - 0.5f));
                }
                if (clipState >= 0)
                    g.Restore(clipState);
                textSpans.Clear();
            }

            foreach (var segment in segments)
            {
                if (segment.Length <= 0) continue;

                float offsetX;
                float offsetY;
                RectangleF? frameRect = null;

                if (segment.Frame == null)
                {
                    offsetX = -paintScrollX;
                    offsetY = -paintScrollY;
                }
                else
                {
                    if (!frameScreenRects.TryGetValue(segment.Frame, out frameRect))
                    {
                        frameRect = TryGetFrameScreenRect(segment.Frame, out var resolvedRect)
                            ? resolvedRect
                            : null;
                        frameScreenRects[segment.Frame] = frameRect;
                    }
                    if (frameRect is not { } resolvedFrameRect)
                        continue;

                    offsetX = resolvedFrameRect.X - segment.Frame.Scroll.X;
                    offsetY = resolvedFrameRect.Y - segment.Frame.Scroll.Y;
                }

                // Skip off-screen rows before the DOM walk below. Vertical only:
                // a marquee can move a match sideways but never up or down.
                var content = segment.Box.ContentRect;
                if (content.Bottom + offsetY <= viewportRect.Top ||
                    content.Top + offsetY >= viewportRect.Bottom)
                    continue;

                LayoutBox? segmentRoot = segment.Frame?.RootBox ?? _rootBox;
                float animatedX = 0f;
                if (segmentRoot != null &&
                    !TryGetSelectionAnimationOffset(segment.Box, segmentRoot, out animatedX))
                    continue;
                float segmentOffsetX = offsetX + animatedX;

                var screenRect = segment.Box.ContentRect;
                screenRect.Offset(segmentOffsetX, offsetY);
                var visibleRect = IntersectRect(screenRect, viewportRect);
                if (visibleRect.Width <= 0.01f || visibleRect.Height <= 0.01f)
                    continue;
                if (frameRect is { } clipRect)
                {
                    visibleRect = IntersectRect(visibleRect, clipRect);
                    if (visibleRect.Width <= 0.01f || visibleRect.Height <= 0.01f)
                        continue;
                }

                int state = -1;
                if (frameRect is { } frameClip)
                {
                    state = g.Save();
                    g.SetClip(frameClip, CombineMode.Intersect);
                }

                var segmentMatch = new FindMatch(
                    segment.Frame, segment.Box, segment.Start, segment.Length,
                    segment.SourceElement);

                if (segment.SourceElement != null &&
                    IsSearchableControlElement(segment.SourceElement))
                {
                    var contentRect = segment.Box.ContentRect;
                    var face = IntersectRect(contentRect, segment.Box.BorderRect);
                    if (face.Width > 0.01f && face.Height > 0.01f)
                    {
                        if (segment.SourceElement.TagName == "textarea")
                        {
                            PaintTextareaFindHighlight(g, segmentMatch, contentRect, face,
                                segmentOffsetX, offsetY, matchBrush, matchBrush,
                                matchPen, matchPen, active: false);
                        }
                        else
                        {
                            PaintSearchableControlFindHighlight(g, segmentMatch, face,
                                segmentOffsetX, offsetY, matchBrush, matchBrush,
                                matchPen, matchPen, active: false);
                        }
                    }
                }
                else
                {
                    var advanceCache = GetFindAdvanceCache(segment.Box);
                    if (!ReferenceEquals(spanFrame, segment.Frame))
                        DrawTextSpans();
                    spanFrame = segment.Frame;
                    spanClip = frameRect;
                    foreach (var span in SelectionVisualSpans(
                                 g, segment.Box, segment.Start,
                                 segment.Start + segment.Length, advanceCache))
                    {
                        if (span.Width <= 0.01f || span.Height <= 0.01f) continue;
                        textSpans.Add((segment.Box,
                            new RectangleF(span.X + animatedX, span.Y, span.Width, span.Height),
                            offsetX, offsetY));
                    }
                }

                if (state >= 0)
                    g.Restore(state);
            }

            DrawTextSpans();
        }
    }

    private float GetStoredFieldFindScrollX(DomElement element, LayoutBox box)
    {
        // Painting is deliberately read-only: it must never rewrite either the
        // live editor viewport or Find's temporary viewport as a side effect of
        // drawing a highlight.  Rewriting during paint was what made a manual
        // scroll/click fight with Find and visibly "snap" back.
        return GetFieldViewportScrollX(element, box);
    }

    private void SetStoredFieldFindScrollX(DomElement element, LayoutBox box, float value)
    {
        float max = GetSingleLineFieldMaxScroll(element, box);
        value = Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, max);
        if (ReferenceEquals(element, _focusedInput))
            _fieldScrollX = value;
        else
            _fieldFindScrollXs[element] = value;

        // The root/frame display lists are cached. This control-local viewport
        // can change during Find navigation, during manual horizontal scrolling
        // just before blur, or while focus is being transferred. Invalidate the
        // cached list so the renderer and the find overlay both consume the same
        // horizontal offset; otherwise one can move while the other remains at
        // the old position. This call is intentionally local to field scroll
        // changes and does not reflow the document.
        InvalidateDisplayLists();
    }

    private static Color GetFindControlTextColor(DomElement element)
    {
        if (element.HasAttr("disabled")) return Color.Gray;
        var style = element.Style;
        return style != null && style.OwnColor ? style.Color : Color.Black;
    }

    private void EnsureFindControlInternalScrollVisible(FindMatch match)
    {
        var element = match.SourceElement;
        if (element == null || !IsSearchableControlElement(element)) return;
        if (_findFieldViewportUserOverrides.Contains(element)) return;
        LayoutBox? box = match.Box;
        if (box == null || element.TagName is not ("input" or "textarea")) return;
        var face = IntersectRect(box.ContentRect, box.BorderRect);
        if (face.Width <= 0.01f || face.Height <= 0.01f) return;
        var font = ResolveFieldFont(element);
        if (font == null) return;

        int start = Math.Max(0, match.Start);
        int end = Math.Max(start, match.Start + match.Length);

        if (element.TagName == "input")
        {
            string type = element.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
            if (type == "file") return; // File inputs have a fixed two-part visual layout, not an editor scroll.

            string source = GetSelectableControlText(element);
            start = Math.Clamp(start, 0, source.Length);
            end = Math.Clamp(end, start, source.Length);
            if (end <= start) return;

            using var format = NewFieldFormat(noWrap: true);
            string visual = GlyphSubstitution.MapGlyphs(source);
            float visibleWidth = Math.Max(1f, face.Width - 6f);
            float totalWidth = MeasureGraphics.MeasureString(visual, font, int.MaxValue, format).Width;
            float alignOffset = GetSingleLineFieldAlignmentOffset(visibleWidth, totalWidth, GetFieldTextAlign(element));
            float baseX = face.Left + 3f + alignOffset;
            float prefixStart = MeasureGraphics.MeasureString(visual[..Math.Min(start, visual.Length)], font, int.MaxValue, format).Width;
            float prefixEnd = MeasureGraphics.MeasureString(visual[..Math.Min(end, visual.Length)], font, int.MaxValue, format).Width;
            float fieldVisibleLeft = face.Left + 2f;
            float fieldVisibleRight = face.Right - 2f;
            float scroll = GetStoredFieldFindScrollX(element, box);
            float left = baseX + prefixStart - scroll;
            float right = baseX + prefixEnd - scroll;

            if (left < fieldVisibleLeft)
                scroll += left - fieldVisibleLeft;
            if (right > fieldVisibleRight)
                scroll += right - fieldVisibleRight;
            SetStoredFieldFindScrollX(element, box, scroll);
            return;
        }

        string text = GetFieldText(element);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        if (end <= start) return;

        bool wrapOff = element.GetAttrOrDefault("wrap", "").Trim()
            .Equals("off", StringComparison.OrdinalIgnoreCase);
        var geo = GetTextareaGeometry(element, box, match.Frame);
        if (geo == null) return;
        float lineHeight = Math.Max(1f, geo.Font.GetHeight(MeasureGraphics));
        var state = GetTextareaRenderState(element);
        float scrollX = state.ScrollX;
        int scrollLine = state.ScrollLine;
        var rects = TextareaOverlay.SelectionRects(
            MeasureGraphics, text, font, face, 0f, 0f, start, end, wrapOff);
        if (rects.Count == 0) return;

        float visibleLeft = face.Left + 2f;
        float visibleRight = face.Right - 2f;
        float minX = rects.Min(r => r.Left);
        float maxX = rects.Max(r => r.Right);
        if (maxX - scrollX > visibleRight)
            scrollX += maxX - scrollX - visibleRight;
        if (minX - scrollX < visibleLeft)
            scrollX += minX - scrollX - visibleLeft;

        float visibleTop = face.Top + 2f;
        float visibleBottom = face.Bottom - 2f;
        float minY = rects.Min(r => r.Top);
        float maxY = rects.Max(r => r.Bottom);
        float scrollY = scrollLine * lineHeight;
        if (maxY - scrollY > visibleBottom)
            scrollY = maxY - visibleBottom;
        if (minY - scrollY < visibleTop)
            scrollY = minY - visibleTop;
        int maxLine = Math.Max(0, geo.Lines.Count - geo.VisibleLines);
        scrollLine = Math.Clamp((int)Math.Round(Math.Max(0f, scrollY) / lineHeight), 0, maxLine);

        _textareaScrollXs[element] = Math.Max(0f, scrollX);
        _textareaScrollLines[element] = scrollLine;
        if (ReferenceEquals(element, _focusedInput))
        {
            _fieldScrollX = Math.Max(0f, scrollX);
            _textareaScrollLine = scrollLine;
        }
    }

    private void PaintSearchableControlFindHighlight(Graphics g, FindMatch match,
                                                      RectangleF face, float offsetX, float offsetY,
                                                      Brush matchBrush, Brush activeBrush,
                                                      Pen matchPen, Pen activePen, bool active)
    {
        var el = match.SourceElement;
        if (el == null) return;

        string source = GetSelectableControlText(el);
        if (string.IsNullOrEmpty(source) || match.Length <= 0) return;
        var font = ResolveFieldFont(el);
        if (font == null) return;

        int start = Math.Clamp(match.Start, 0, source.Length);
        int end = Math.Clamp(match.Start + match.Length, start, source.Length);
        if (end <= start) return;

        using var format = NewFieldFormat(noWrap: true);
        format.LineAlignment = StringAlignment.Center;
        string visualSource = GlyphSubstitution.MapGlyphs(source);
        if (visualSource.Length == 0) return;
        Color textColor = GetFindControlTextColor(el);

        string inputType = el.TagName == "input"
            ? el.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant()
            : string.Empty;

        void DrawFindTextRange(RectangleF textRect, string visualText, int rangeStart, int rangeEnd,
                               StringAlignment align, bool clipToRect = true)
        {
            if (rangeEnd <= rangeStart || visualText.Length == 0) return;
            rangeStart = Math.Clamp(rangeStart, 0, visualText.Length);
            rangeEnd = Math.Clamp(rangeEnd, rangeStart, visualText.Length);
            float totalWidth = g.MeasureString(visualText, font, int.MaxValue, format).Width;
            float x = textRect.Left;
            if (align == StringAlignment.Center)
                x += Math.Max(0f, (textRect.Width - totalWidth) * 0.5f);
            else if (align == StringAlignment.Far)
                x += Math.Max(0f, textRect.Width - totalWidth);

            float p0 = g.MeasureString(visualText[..rangeStart], font, int.MaxValue, format).Width;
            float p1 = g.MeasureString(visualText[..rangeEnd], font, int.MaxValue, format).Width;
            var drawRect = new RectangleF(
                x + p0 + offsetX,
                CenteredFieldTextTop(textRect, Math.Max(1f, font.GetHeight(g))) + offsetY,
                Math.Max(1f, p1 - p0 + 1.0f),
                Math.Max(1f, font.GetHeight(g)));

            int state = g.Save();
            try
            {
                if (clipToRect)
                    g.SetClip(new RectangleF(textRect.X + offsetX, textRect.Y + offsetY,
                        Math.Max(1f, textRect.Width), Math.Max(1f, textRect.Height)), CombineMode.Intersect);
                g.FillRectangle(matchBrush, drawRect);
                g.DrawRectangle(matchPen, drawRect.X, drawRect.Y,
                    Math.Max(0.5f, drawRect.Width - 0.5f),
                    Math.Max(0.5f, drawRect.Height - 0.5f));
                // The live renderer already paints the actual glyphs. Redrawing
                // them here with GDI introduced a second, differently-measured
                // copy of the text, which became visibly offset/overlapped while
                // a field was horizontally scrolled. The translucent fill +
                // border is enough to highlight the existing glyphs.
            }
            finally { g.Restore(state); }
        }

        if (inputType == "file")
        {
            const string buttonLabel = "Browse...";
            string chosen = el.GetAttr("data-file-name") ?? string.Empty;
            string label = chosen;
            int labelStart = buttonLabel.Length + 1;

            float lineHeight = Math.Max(1f, font.GetHeight(g));
            float buttonWidth = 92f;
            float actualButtonWidth = Math.Min(buttonWidth, Math.Max(34f, face.Width - 8f));
            var button = new RectangleF(
                face.Right - actualButtonWidth - 2f, face.Y + 2f, actualButtonWidth, Math.Max(1f, face.Height - 4f));
            var labelRect = new RectangleF(
                face.X + 4f, face.Y + 1f,
                Math.Max(0f, button.Left - face.X - 8f),
                Math.Max(1f, face.Height - 2f));

            // The file input exposes one logical search string but two distinct
            // rendered regions. Split the match at the visual boundary so each
            // part is highlighted in the exact place where Renderer draws it.
            int buttonEnd = Math.Min(end, buttonLabel.Length);
            if (start < buttonLabel.Length && buttonEnd > start)
                DrawFindTextRange(button, buttonLabel, start, buttonEnd, StringAlignment.Center, clipToRect: true);

            int labelRangeStart = Math.Max(start, labelStart) - labelStart;
            int labelRangeEnd = Math.Min(end, labelStart + label.Length) - labelStart;
            if (labelRangeEnd > labelRangeStart)
            {
                DrawFindTextRange(labelRect, GlyphSubstitution.MapGlyphs(label),
                    labelRangeStart, labelRangeEnd, StringAlignment.Near, clipToRect: true);
            }
            return;
        }

        if (el.TagName == "select")
        {
            var options = el.Descendants().OfType<DomElement>()
                .Where(o => o.TagName == "option").ToList();
            bool listbox = el.HasAttr("multiple") || el.GetAttrInt("size", 1) > 1;
            if (!listbox)
            {
                var selected = options.FirstOrDefault(o => o.HasAttr("selected")) ?? options.FirstOrDefault();
                if (selected == null) return;
                string selectedText = GetSelectOptionText(selected);
                source = selectedText;
                start = Math.Clamp(start, 0, source.Length);
                end = Math.Clamp(end, start, source.Length);
                visualSource = GlyphSubstitution.MapGlyphs(source);
                float textRectWidth = Math.Max(1f, face.Width - 18f);
                var textRect = new RectangleF(face.Left + 3f, face.Top, textRectWidth, face.Height);
                DrawFindTextRange(textRect, visualSource, start, end, StringAlignment.Near, true);
                return;
            }

            int global = 0;
            int visibleRows = GetSelectVisibleRows(el);
            int scrollOffset = GetSelectScrollOffset(el);
            float rowH = font.GetHeight(g) + 2f;
            foreach (var (option, optionIndex) in options.Select((o, i) => (o, i)))
            {
                string optionText = GetSelectOptionText(option);
                int rowEnd = global + optionText.Length;
                if (start < rowEnd && end > global)
                {
                    int visibleIndex = optionIndex - scrollOffset;
                    if (visibleIndex < 0 || visibleIndex >= visibleRows) return;
                    string rowVisual = GlyphSubstitution.MapGlyphs(optionText);
                    int localStart = Math.Clamp(start - global, 0, optionText.Length);
                    int localEnd = Math.Clamp(end - global, localStart, optionText.Length);
                    var rowRect = new RectangleF(face.Left + 3f,
                        face.Top + visibleIndex * rowH + 1f,
                        Math.Max(1f, face.Width - 14f), rowH);
                    DrawFindTextRange(rowRect, rowVisual, localStart, localEnd, StringAlignment.Near, true);
                    return;
                }
                global += optionText.Length + 1;
            }
            return;
        }

        if (el.TagName == "button" || (el.TagName == "input" &&
            inputType is "submit" or "reset" or "button"))
        {
            var textRect = RectangleF.Inflate(match.Box.BorderRect, -2f, -2f);
            if (ReferenceEquals(el, _pressedControl))
                textRect.Offset(1f, 1f);
            DrawFindTextRange(textRect, visualSource, start, end, StringAlignment.Center, true);
            return;
        }

        // Single-line text inputs: use the same internal horizontal scroll as
        // the field renderer. This keeps a find match attached to its characters
        // while the user scrolls the value left/right and clips it at the face.
        float lineHeight2 = Math.Max(1f, font.GetHeight(g));
        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float total = g.MeasureString(visualSource, font, int.MaxValue, format).Width;
        float align = GetSingleLineFieldAlignmentOffset(visibleWidth, total, GetFieldTextAlign(el));
        float scrollX = GetStoredFieldFindScrollX(el, match.Box);
        float textX = face.Left + 3f + align - scrollX;
        float pStart = g.MeasureString(visualSource[..Math.Min(start, visualSource.Length)], font, int.MaxValue, format).Width;
        float pEnd = g.MeasureString(visualSource[..Math.Min(end, visualSource.Length)], font, int.MaxValue, format).Width;
        if (pEnd <= pStart) return;

        var drawRect = new RectangleF(
            textX + pStart + offsetX,
            CenteredFieldTextTop(face, lineHeight2) + offsetY,
            Math.Max(1f, pEnd - pStart + 1.0f), lineHeight2);
        var clipRect = new RectangleF(face.Left + offsetX, face.Top + offsetY,
            Math.Max(1f, face.Width), Math.Max(1f, face.Height));
        int state2 = g.Save();
        try
        {
            g.SetClip(clipRect, CombineMode.Intersect);
            g.FillRectangle(matchBrush, drawRect);
            g.DrawRectangle(matchPen, drawRect.X, drawRect.Y,
                Math.Max(0.5f, drawRect.Width - 0.5f),
                Math.Max(0.5f, drawRect.Height - 0.5f));
            using var findTextBrush = new SolidBrush(textColor);
            g.DrawString(visualSource[start..end], font, findTextBrush, drawRect, format);
        }
        finally { g.Restore(state2); }
    }

    private void PaintTextareaFindHighlight(Graphics g, FindMatch match,
                                               RectangleF contentRect, RectangleF clipFace,
                                               float offsetX, float offsetY,
                                               Brush matchBrush, Brush activeBrush,
                                               Pen matchPen, Pen activePen, bool active)
    {
        var el = match.SourceElement;
        if (el == null || el.TagName != "textarea") return;

        var font = ResolveFieldFont(el);
        if (font == null) return;

        string text = GetFieldText(el);
        if (text.Length == 0 || match.Length <= 0) return;

        bool wrapOff = el.GetAttrOrDefault("wrap", "").Trim()
            .Equals("off", StringComparison.OrdinalIgnoreCase);
        var state = GetTextareaRenderState(el);
        var layout = TextareaOverlay.CalculateLayout(
            g.Canvas, text, font, contentRect.Width, contentRect.Height, wrapOff);
        int maxScrollLine = Math.Max(0, layout.Lines.Count - layout.VisibleLines);
        int scrollLine = Math.Clamp(state.ScrollLine, 0, maxScrollLine);
        float scrollY = scrollLine * layout.LineHeight;
        float maxScrollX = Math.Max(0f, layout.TextWidth - layout.TextViewportWidth);
        float scrollX = wrapOff ? Math.Clamp(state.ScrollX, 0f, maxScrollX) : 0f;

        int start = Math.Clamp(match.Start, 0, text.Length);
        int end = Math.Clamp(match.Start + match.Length, start, text.Length);
        if (end <= start) return;

        // Use the same line-breaking + prefix-measurement code as the live
        // textarea editor. That makes a find match line up with the actual
        // characters even when the match wraps across visual lines.
        var rects = TextareaOverlay.SelectionRects(
            text, font, contentRect, scrollX, scrollY,
            start, end, layout);
        if (rects.Count == 0) return;

        var clipRect = new RectangleF(
            clipFace.X + 1f + offsetX, clipFace.Y + 1f + offsetY,
            Math.Max(1f, clipFace.Width - 2f), Math.Max(1f, clipFace.Height - 2f));

        int clipState = g.Save();
        try
        {
            g.SetClip(clipRect, CombineMode.Intersect);
            foreach (var rect in rects)
            {
                if (rect.Width <= 0.01f || rect.Height <= 0.01f) continue;

                var drawRect = new RectangleF(
                    rect.X + offsetX, rect.Y + offsetY, rect.Width, rect.Height);
                g.FillRectangle(active ? activeBrush : matchBrush, drawRect);
                g.DrawRectangle(active ? activePen : matchPen, drawRect.X, drawRect.Y,
                    Math.Max(0.5f, drawRect.Width - 0.5f),
                    Math.Max(0.5f, drawRect.Height - 0.5f));
            }
        }
        finally
        {
            g.Restore(clipState);
        }
    }

    private static readonly Color InputSelectionColor = Color.FromArgb(0x33, 0x90, 0xFF);

    private void PaintFieldOverlay(Graphics g)
    {
        var el = _focusedInput;
        if (el == null || _rootBox == null || !IsEditableField(el)) return;

        var box = FindBoxForElement(_rootBox, el);
        if (box == null || _fontCache == null) return;

        if (el.TagName == "textarea")
        {
            PaintTextareaFieldOverlay(g);
            return;
        }

        var face = IntersectRect(box.ContentRect, box.BorderRect);
        if (face.Width <= 0.01f || face.Height <= 0.01f) return;
        string text = GetFieldText(el);
        bool password = el.GetAttrOrDefault("type", "text").Trim().Equals("password", StringComparison.OrdinalIgnoreCase);
        if (password) text = new string('*', text.Length);

        var font = ResolveFieldFont(el);
        if (font == null) return;
        using var fmt = NewFieldFormat(noWrap: true);

        float scrollX = PaintScrollX;
        float scrollY = PaintScrollY;
        using var scrollFormat = NewFieldFormat(noWrap: true);
        float visibleWidthForScroll = Math.Max(1f, face.Width - 6f);
        float passwordAdvanceForScroll = password ? GetPasswordGlyphAdvance(g, font, scrollFormat) : 0f;
        float totalWidthForScroll = GetSingleLineFieldTextWidth(
            g, text, font, scrollFormat, password, passwordAdvanceForScroll);
        float maxFieldScroll = Math.Max(0f, totalWidthForScroll - visibleWidthForScroll);
        float fieldScroll = Math.Clamp(_fieldScrollX, 0f, maxFieldScroll);
        bool needsTextRepaint = fieldScroll > 0.01f;

        float passwordAdvance = password ? GetPasswordGlyphAdvance(g, font, fmt) : 0f;
        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float totalTextWidth = GetSingleLineFieldTextWidth(
            g, text, font, fmt, password, passwordAdvance);
        TextAlign fieldTextAlign = GetFieldTextAlign(el);
        float alignOffset = GetSingleLineFieldAlignmentOffset(
            visibleWidth, totalTextWidth, fieldTextAlign);
        float textX = face.X + 3 + alignOffset - scrollX - fieldScroll;

        float MeasureTo(int n) => password
            ? Math.Clamp(n, 0, text.Length) * passwordAdvance
            : n <= 0 ? 0f
            : g.MeasureString(text[..Math.Min(n, text.Length)], font, int.MaxValue, fmt).Width;

        int caret = Math.Clamp(_fieldCaret, 0, text.Length);
        int anchor = Math.Clamp(_fieldSelAnchor, 0, text.Length);
        int selStart = Math.Min(anchor, caret);
        int selEnd = Math.Max(anchor, caret);
        float lineH = font.GetHeight(g);
        float top = face.Y + Math.Max(1f, (face.Height - lineH) / 2f) - scrollY;
        float bottom = Math.Min(top + lineH, face.Bottom - 1 - scrollY);

        var oldClip = g.Save();
        g.TextRenderingHint = password
            ? Retro96.Drawing.TextRenderingHint.SingleBitPerPixelGridFit
            : Retro96.Drawing.TextRenderingHint.ClearTypeGridFit;
        g.SetClip(new RectangleF(face.X + 2 - scrollX, face.Y - scrollY,
                                 Math.Max(1, face.Width - 4), face.Height),
                  CombineMode.Intersect);

        var fieldStyle = el.Style;
        Color fieldBackground = fieldStyle != null && fieldStyle.OwnBackground && fieldStyle.BackgroundColor != Color.Transparent
            ? fieldStyle.BackgroundColor : Color.White;
        Color fieldForeground = fieldStyle != null && fieldStyle.OwnColor ? fieldStyle.Color : Color.Black;

        // Selection in text/password inputs is painted from the logical value
        // rather than relying on the already-rasterized page bitmap.  Password
        // fields are especially sensitive here: the renderer has already
        // replaced every character with '*', while a focused-field overlay can
        // otherwise measure/paint a slightly different run and leave the last
        // visible mask glyph outside the highlight. Repainting the content face
        // when a selection exists keeps the masked text, its character advances,
        // and the selection rectangle on exactly the same coordinate system.
        bool paintLiveFieldText = needsTextRepaint || selEnd > selStart;
        using var focusedTextFormat = NewFieldFormat(noWrap: true);
        focusedTextFormat.LineAlignment = StringAlignment.Center;

        if (paintLiveFieldText)
        {
            using (var background = new SolidBrush(fieldBackground))
                g.FillRectangle(background, face.X + 2 - scrollX, face.Y + 2 - scrollY,
                    Math.Max(1, face.Width - 4), Math.Max(1, face.Height - 4));

            float visibleLeft = face.X + 2 - scrollX;
            float visibleRight = face.Right - 2 - scrollX;
            float x = textX;

            void DrawSegment(int from, int to, Color color)
            {
                if (to <= from) return;
                using var brush = new SolidBrush(color);
                if (password)
                {
                    // Password glyphs are laid out one-by-one using the exact same
                    // fixed advance used for caret hit-testing and selection bounds.
                    // This prevents star overlap, last-glyph drift, and a caret that
                    // lands between masked characters.
                    for (int i = from; i < to; i++)
                    {
                        float gx = x + i * passwordAdvance;
                        if (gx + passwordAdvance <= visibleLeft || gx >= visibleRight) continue;
                        PasswordMaskLayout.DrawRange(g, text.Length, font, brush,
                            textX, face.Y - scrollY, face.Height, i, i + 1, focusedTextFormat);
                    }
                    return;
                }

                float x1 = x + MeasureTo(from);
                float x2 = x + MeasureTo(to);
                if (x2 <= visibleLeft || x1 >= visibleRight) return;
                g.DrawStringWithoutLegacyStrokeBoost(text.Substring(from, to - from), font, brush,
                    new RectangleF(x1, face.Y - scrollY,
                        Math.Max(x2 - x1, 1f), face.Height), focusedTextFormat);
            }

            if (selEnd > selStart)
            {
                float sx1 = Math.Max(visibleLeft, x + MeasureTo(selStart));
                float sx2 = Math.Min(visibleRight, x + MeasureTo(selEnd));
                if (sx2 > sx1)
                {
                    using var selBrush = new SolidBrush(InputSelectionColor);
                    g.FillRectangle(selBrush, sx1, top, Math.Max(1f, sx2 - sx1 + 1f), Math.Max(1f, bottom - top));
                }

                DrawSegment(0, selStart, fieldForeground);
                DrawSegment(selStart, selEnd, Color.White);
                DrawSegment(selEnd, text.Length, fieldForeground);
            }
            else
            {
                DrawSegment(0, text.Length, fieldForeground);
            }
        }

        if (selStart == selEnd && (uint)Environment.TickCount / 500 % 2 == 0)
        {
            float cx = textX + MeasureTo(caret);
            using var caretPen = new Pen(fieldForeground, 1);
            g.DrawLine(caretPen, cx, top, cx, bottom);
        }
        g.Restore(oldClip);

        // Same focus ring the textarea overlay draws.
        DrawFieldFocusRing(g, el, new RectangleF(face.X - scrollX, face.Y - scrollY,
            face.Width, face.Height));

    }

    // Chromium-style ring: 2px, drawn over the bevel so only one edge shows.
    // An authored border or outline replaces it.
    private static void DrawFieldFocusRing(Graphics g, DomElement el, RectangleF field)
    {
        if (HasAuthoredFieldBorder(el) ||
            el.OwnerDocument() is { } document &&
            Engine.Css.StyleResolver.FocusRuleReplacesRing(document, el) ||
            el.Style is { OutlineWidth: > 0f } style &&
            style.OutlineStyle != Engine.Css.BorderStyleValue.None)
            return;

        // Filled like the bevel underneath, so both snap to the same pixels.
        using var brush = new SolidBrush(Color.FromArgb(0x10, 0x10, 0x10));
        g.FillRectangle(brush, field.X, field.Y, field.Width, 2);
        g.FillRectangle(brush, field.X, field.Bottom - 2, field.Width, 2);
        g.FillRectangle(brush, field.X, field.Y, 2, field.Height);
        g.FillRectangle(brush, field.Right - 2, field.Y, 2, field.Height);
    }

    private static bool HasAuthoredFieldBorder(DomElement el) =>
        el.Style is { } style &&
        (style.OwnBorderTopStyle || style.OwnBorderRightStyle ||
         style.OwnBorderBottomStyle || style.OwnBorderLeftStyle);

    private bool IsFocusedFieldSuppressedByPageSelection()
    {
        if (_focusedInput == null || _selAnchor == null || _selFocus == null)
            return _selectAllPage;

        LayoutBox? root = _selectionFrame?.RootBox ?? _rootBox;
        if (root == null) return false;
        var focusedRoot = _focusedInputFrame?.RootBox ?? _rootBox;
        if (focusedRoot == null) return false;
        var fieldBox = FindBoxForElement(focusedRoot, _focusedInput);
        if (fieldBox == null) return false;

        // A page selection is painted by one range overlay. Painting the focused
        // control again from the caret overlay produces the exact ghost rectangle
        // seen beside the visitor/time inputs. Treat the live field layer as
        // mutually exclusive with a page-owned selection.
        var ordered = OrderedSelectionRangeBoxes(root);
        int fieldIndex = ordered.IndexOf(fieldBox);
        int a = ordered.IndexOf(_selAnchor);
        int b = ordered.IndexOf(_selFocus);
        if (fieldIndex < 0 || a < 0 || b < 0) return false;
        int first = Math.Min(a, b);
        int last = Math.Max(a, b);
        return fieldIndex >= first && fieldIndex <= last;
    }

    // The bottom and right border lines sit a pixel inside the box, so content
    // clipped to the box itself shows through underneath them.
    private static SKRect FrameContentClip(RectangleF rect, bool border)
    {
        float inset = border ? 2f : 0f;
        return SKRect.Create(rect.X, rect.Y,
            Math.Max(0f, rect.Width - inset), Math.Max(0f, rect.Height - inset));
    }

    private static void PaintFrameBorder(Graphics g, RectangleF rect)
    {
        if (rect.Width < 4 || rect.Height < 4) return;
        // Two-pixel sunken bevel: shadow on the top and left, light on the rest.
        Edge(rect, Color.FromArgb(0x80, 0x80, 0x80), Color.White);
        Edge(RectangleF.Inflate(rect, -1f, -1f),
            Color.FromArgb(0x40, 0x40, 0x40), Color.FromArgb(0xD4, 0xD0, 0xC8));

        void Edge(RectangleF r, Color topLeft, Color bottomRight)
        {
            using var near = new SolidBrush(topLeft);
            using var far = new SolidBrush(bottomRight);
            g.FillRectangle(near, r.X, r.Y, r.Width, 1f);
            g.FillRectangle(near, r.X, r.Y, 1f, r.Height);
            g.FillRectangle(far, r.X, r.Bottom - 1f, r.Width, 1f);
            g.FillRectangle(far, r.Right - 1f, r.Y, 1f, r.Height);
        }
    }

    // Keeps the scrollbars from running underneath the bevel.
    private static RectangleF InsideFrameBorder(RectangleF rect, bool border) =>
        border ? RectangleF.Inflate(rect, -2f, -2f) : rect;

    private void PaintFocusedFrameFieldOverlayRecursive(Graphics g, RectangleF frameDestRect, FrameView view)
    {
        if (_focusedInput == null) return;
        if (IsFocusedFieldSuppressedByPageSelection()) return;

        if (ReferenceEquals(_focusedInputFrame, view))
            PaintFrameFieldOverlay(g, frameDestRect, view);

        foreach (var (childBox, childView) in view.ChildFrames)
        {
            var childDestRect = new RectangleF(
                frameDestRect.X + childBox.X - view.Scroll.X,
                frameDestRect.Y + childBox.Y - view.Scroll.Y,
                childBox.Width, childBox.Height);

            PaintFocusedFrameFieldOverlayRecursive(g, childDestRect, childView);
        }
    }

    private void PaintFrameFieldOverlay(Graphics g, RectangleF frameDestRect, FrameView view)
    {
        var el = _focusedInput;
        if (el == null) return;
        if (view.RootBox == null || _fontCache == null) return;
        var box = FindBoxForElement(view.RootBox, el);
        if (box == null) return;

        var localFace = IntersectRect(box.ContentRect, box.BorderRect);
        if (localFace.Width <= 0.01f || localFace.Height <= 0.01f) return;
        var face = new RectangleF(
            frameDestRect.X + localFace.X - view.Scroll.X,
            frameDestRect.Y + localFace.Y - view.Scroll.Y,
            localFace.Width, localFace.Height);
        var font = ResolveFieldFont(el);
        if (font == null) return;

        string text = GetFieldText(el);
        bool password = el.TagName == "input" &&
            el.GetAttrOrDefault("type", "text").Trim().Equals("password",
                StringComparison.OrdinalIgnoreCase);
        if (password)
            text = new string('*', text.Length);

        int caret = Math.Clamp(_fieldCaret, 0, text.Length);
        int anchor = Math.Clamp(_fieldSelAnchor, 0, text.Length);
        int selStart = Math.Min(anchor, caret);
        int selEnd = Math.Max(anchor, caret);
        var state = g.Save();
        g.TextRenderingHint = password
            ? Retro96.Drawing.TextRenderingHint.SingleBitPerPixelGridFit
            : Retro96.Drawing.TextRenderingHint.ClearTypeGridFit;
        g.SetClip(face, CombineMode.Intersect);

        if (el.TagName == "textarea")
        {
            var geo = GetTextareaGeometry(el, box, _focusedInputFrame);
            if (geo != null)
            {
                float lineHeight = geo.Font.GetHeight(g);
                int visibleLines = geo.VisibleLines;
                int maxScrollLine = Math.Max(0, geo.Lines.Count - visibleLines);
                int scrollLine = Math.Clamp(_textareaScrollLine, 0, maxScrollLine);
                float textX = face.X + 3 - _fieldScrollX;
                float textY = face.Y + 2;
                using var lineFormat = NewFieldFormat(noWrap: true);

                // The cached page image may still contain the scroll position
                // captured before the latest wheel/scrollbar gesture. Always
                // repaint the focused field, including at line zero, so that
                // returning to the top cannot reveal that stale image.
                var style = el.Style;
                Color backgroundColor = style != null && style.OwnBackground &&
                    style.BackgroundColor != Color.Transparent ? style.BackgroundColor : Color.White;
                Color foregroundColor = style != null && style.OwnColor ? style.Color : Color.Black;
                using (var background = new SolidBrush(backgroundColor))
                    g.FillRectangle(background, face.X + 2, face.Y + 2,
                        Math.Max(1, face.Width - 4), Math.Max(1, face.Height - 4));
                using (var foreground = new SolidBrush(foregroundColor))
                    Engine.Render.TextareaOverlay.DrawLines(g.Canvas, text, geo.Font, geo.Lines,
                        foreground.Prepare(antialias: true), textX, textY, geo.TextWidth, geo.Font.GetHeight(), scrollLine,
                        visibleLines + 1);

                float Measure(int start, int end) => end <= start ? 0f
                    : g.MeasureString(text[start..end], geo.Font, int.MaxValue, lineFormat).Width;

                if (selEnd > selStart)
                {
                    using var highlight = new SolidBrush(Color.FromArgb(120, 0, 0, 170));
                    for (int line = 0; line < geo.Lines.Count; line++)
                    {
                        var (start, end) = geo.Lines[line];
                        int a = Math.Max(selStart, start), b = Math.Min(selEnd, end);
                        if (b <= a) continue;
                        float x1 = textX + Measure(start, a);
                        float x2 = textX + Measure(start, b);
                        g.FillRectangle(highlight, x1,
                            textY + (line - scrollLine) * lineHeight,
                            Math.Max(1f, x2 - x1 + 1f), lineHeight);
                    }
                }

                if (selStart == selEnd && (uint)Environment.TickCount / 500 % 2 == 0 && geo.Lines.Count > 0)
                {
                    int line = CaretLineIndex(geo.Lines, caret);
                    var (start, _) = geo.Lines[line];
                    float cx = textX + Measure(start, caret);
                    float caretY = textY + (line - scrollLine) * lineHeight;
                    using var caretPen = new Pen(foregroundColor, 1);
                    g.DrawLine(caretPen, cx, caretY, cx, caretY + lineHeight);
                }

                if (geo.NeedsVerticalScrollbar)
                    PaintTextareaScrollbar(g, new RectangleF(face.X, face.Y, face.Width, face.Height),
                        geo.Lines.Count, lineHeight, scrollLine,
                        style != null && style.OwnBackground &&
                        style.BackgroundColor != Color.Transparent
                            ? backgroundColor
                            : Color.FromArgb(0xE0, 0xE0, 0xE0));
                if (geo.NeedsHorizontalScrollbar)
                    PaintTextareaHorizontalScrollbar(g, face, geo, _fieldScrollX,
                        style != null && style.OwnBackground &&
                        style.BackgroundColor != Color.Transparent
                            ? backgroundColor
                            : Color.FromArgb(0xE0, 0xE0, 0xE0));
            }
        }
        else
        {
            using var format = NewFieldFormat(noWrap: true);
            format.LineAlignment = StringAlignment.Center;
            float scroll = EnsureSingleLineCaretVisible(g, text, font, box.ContentRect, caret, password);
            float passwordAdvance = password ? GetPasswordGlyphAdvance(g, font, format) : 0f;
            float visibleWidth = Math.Max(1f, box.ContentRect.Width - 6f);
            float totalTextWidth = GetSingleLineFieldTextWidth(
                g, text, font, format, password, passwordAdvance);
            TextAlign fieldTextAlign = GetFieldTextAlign(el);
            float alignOffset = GetSingleLineFieldAlignmentOffset(
                visibleWidth, totalTextWidth, fieldTextAlign);
            float textX = face.X + 3 + alignOffset - scroll;
            float MeasureTo(int n) => password
                ? Math.Clamp(n, 0, text.Length) * passwordAdvance
                : n <= 0 ? 0f
                : g.MeasureString(text[..Math.Min(n, text.Length)], font, int.MaxValue, format).Width;

            var style = el.Style;
            Color backgroundColor = style != null && style.OwnBackground &&
                style.BackgroundColor != Color.Transparent ? style.BackgroundColor : Color.White;
            Color foregroundColor = style != null && style.OwnColor ? style.Color : Color.Black;
            bool paintLiveFieldText = scroll > 0.01f || selEnd > selStart;

            if (paintLiveFieldText)
            {
                using var background = new SolidBrush(backgroundColor);
                g.FillRectangle(background, face.X + 2, face.Y + 2,
                        Math.Max(1, face.Width - 4), Math.Max(1, face.Height - 4));

                float visibleLeft = face.X + 2;
                float visibleRight = face.Right - 2;
                void DrawFrameSegment(int from, int to, Color color)
                {
                    if (to <= from) return;
                    using var brush = new SolidBrush(color);
                    if (password)
                    {
                        for (int i = from; i < to; i++)
                        {
                            float gx = textX + i * passwordAdvance;
                            if (gx + passwordAdvance <= visibleLeft || gx >= visibleRight) continue;
                            PasswordMaskLayout.DrawRange(g, text.Length, font, brush,
                                textX, face.Y, face.Height, i, i + 1, format);
                        }
                        return;
                    }

                    float x1 = textX + MeasureTo(from);
                    float x2 = textX + MeasureTo(to);
                    if (x2 <= visibleLeft || x1 >= visibleRight) return;
                    g.DrawStringWithoutLegacyStrokeBoost(text.Substring(from, to - from), font, brush,
                        new RectangleF(x1, face.Y, Math.Max(x2 - x1, 1f), face.Height), format);
                }

                if (selEnd > selStart)
                {
                    float sx1 = Math.Max(visibleLeft, textX + MeasureTo(selStart));
                    float sx2 = Math.Min(visibleRight, textX + MeasureTo(selEnd));
                    if (sx2 > sx1)
                    {
                        using var highlight = new SolidBrush(InputSelectionColor);
                        g.FillRectangle(highlight, sx1, face.Y, Math.Max(1f, sx2 - sx1 + 1f), face.Height);
                    }
                    DrawFrameSegment(0, selStart, foregroundColor);
                    DrawFrameSegment(selStart, selEnd, Color.White);
                    DrawFrameSegment(selEnd, text.Length, foregroundColor);
                }
                else
                {
                    DrawFrameSegment(0, text.Length, foregroundColor);
                }
            }
            if (selStart == selEnd && (uint)Environment.TickCount / 500 % 2 == 0)
            {
                float cx = textX + MeasureTo(caret);
                using var caretPen = new Pen(foregroundColor, 1);
                g.DrawLine(caretPen, cx, face.Y + 2, cx, face.Bottom - 2);
            }
        }
        g.Restore(state);

        DrawFieldFocusRing(g, el, face);
    }

    private readonly record struct TextareaScrollbarMetrics(
        float TrackY, float TrackHeight, float ThumbHeight, float Travel,
        float ThumbTop, int MaxScrollLine);

    private readonly record struct TextareaHorizontalScrollbarMetrics(
        float TrackLeft, float TrackWidth, float ThumbWidth, float Travel,
        float ThumbLeft, float MaxScroll);

    private static bool TryGetTextareaScrollbarMetrics(
        RectangleF face, int lineCount, float lineHeight, int scrollLine,
        out TextareaScrollbarMetrics metrics)
    {
        metrics = default;
        if (lineCount <= 0 || face.Width < 16 || face.Height < 8 || lineHeight <= 0f)
            return false;

        int visibleLines = Math.Max(1, (int)Math.Floor((face.Height - 4f) / lineHeight));
        if (lineCount <= visibleLines) return false;

        float trackY = face.Top + 1f;
        float trackHeight = Math.Max(1f, face.Height - 2f);
        float rawThumbHeight = trackHeight * visibleLines / Math.Max(1f, lineCount);
        float maxThumbHeight = Math.Max(2f, trackHeight - 2f);
        float thumbHeight = Math.Min(maxThumbHeight, Math.Max(10f, rawThumbHeight));
        float travel = Math.Max(0f, trackHeight - 2f - thumbHeight);
        int maxScrollLine = Math.Max(0, lineCount - visibleLines);
        int clampedScrollLine = Math.Clamp(scrollLine, 0, maxScrollLine);
        float thumbTop = trackY + 1f + travel *
            clampedScrollLine / (float)Math.Max(1, maxScrollLine);

        metrics = new TextareaScrollbarMetrics(
            trackY, trackHeight, thumbHeight, travel, thumbTop, maxScrollLine);
        return true;
    }

    private static bool TryGetTextareaHorizontalScrollbarMetrics(
        RectangleF face, TextareaGeometry geo, float scrollX,
        out TextareaHorizontalScrollbarMetrics metrics)
    {
        metrics = default;
        if (!geo.NeedsHorizontalScrollbar || face.Width < 16f || face.Height < 22f)
            return false;

        float trackLeft = face.Left + 1f;
        float trackWidth = Math.Max(1f,
            face.Width - 2f - (geo.NeedsVerticalScrollbar ? 14f : 0f));
        float maxScroll = Math.Max(0f, geo.TextWidth - geo.TextViewportWidth);
        float thumbWidth = Math.Min(Math.Max(2f, trackWidth - 2f),
            Math.Max(10f, trackWidth * geo.TextViewportWidth /
                Math.Max(geo.TextViewportWidth, geo.TextWidth)));
        float travel = Math.Max(0f, trackWidth - 2f - thumbWidth);
        float thumbLeft = trackLeft + 1f + travel *
            Math.Clamp(scrollX / Math.Max(1f, maxScroll), 0f, 1f);
        metrics = new TextareaHorizontalScrollbarMetrics(
            trackLeft, trackWidth, thumbWidth, travel, thumbLeft, maxScroll);
        return true;
    }

    private static RectangleF GetTextareaScrollbarRect(RectangleF face) =>
        new(face.Right - 14f, face.Top, 14f, face.Height);

    private static RectangleF GetTextareaHorizontalScrollbarRect(
        RectangleF face, bool hasVerticalScrollbar) =>
        new(face.Left, face.Bottom - 14f,
            Math.Max(0f, face.Width - (hasVerticalScrollbar ? 14f : 0f)), 14f);

    private static void PaintTextareaHorizontalScrollbar(
        Graphics g, RectangleF face, TextareaGeometry geo, float scrollX,
        Color trackColor)
    {
        if (!TryGetTextareaHorizontalScrollbarMetrics(face, geo, scrollX, out var metrics))
            return;
        float top = face.Bottom - 14f + 1f;
        using var track = new SolidBrush(trackColor);
        using var thumb = new SolidBrush(Color.FromArgb(0x80, 0x80, 0x80));
        g.FillRectangle(track, metrics.TrackLeft, top, metrics.TrackWidth, 13f);
        g.FillRectangle(thumb, metrics.ThumbLeft, top + 1f,
            metrics.ThumbWidth, 11f);
    }

    private static void PaintTextareaScrollbar(Graphics g, RectangleF face,
                                               int lineCount, float lineHeight,
                                               int scrollLine, Color trackColor)
    {
        if (!TryGetTextareaScrollbarMetrics(face, lineCount, lineHeight,
                scrollLine, out var metrics)) return;

        const float barWidth = 14f;
        float trackX = face.Right - barWidth + 1f;
        using var track = new SolidBrush(trackColor);
        using var thumb = new SolidBrush(Color.FromArgb(0x80, 0x80, 0x80));
        g.FillRectangle(track, trackX, metrics.TrackY, barWidth - 1f, metrics.TrackHeight);
        g.FillRectangle(thumb, trackX + 1f, metrics.ThumbTop,
            Math.Max(1f, barWidth - 3f), metrics.ThumbHeight);
    }

    private void PaintTextareaFieldOverlay(Graphics g)
    {
        var el = _focusedInput;
        if (el == null) return;
        var geo = GetTextareaGeometry(el, frameView: _focusedInputFrame);
        if (geo == null) return;

        var font = geo.Font;
        var face = geo.Box.ContentRect;
        string text = geo.Text;
        var lines = geo.Lines;
        float scrollX = PaintScrollX;
        float scrollY = PaintScrollY;
        float textX = face.X + 3 - scrollX - _fieldScrollX;
        float textY = face.Y + 2 - scrollY;
        float lineHeight = font.GetHeight(g);
        int visibleLines = geo.VisibleLines;
        int maxScrollLine = Math.Max(0, lines.Count - visibleLines);
        int scrollLine = Math.Clamp(_textareaScrollLine, 0, maxScrollLine);
        using var noWrap = NewFieldFormat(noWrap: true);

        float Measure(int start, int end) => end <= start ? 0f
            : g.MeasureString(text[start..end], font, int.MaxValue, noWrap).Width;

        int caret = Math.Clamp(_fieldCaret, 0, text.Length);
        int anchor = Math.Clamp(_fieldSelAnchor, 0, text.Length);
        int selStart = Math.Min(anchor, caret);
        int selEnd = Math.Max(anchor, caret);

        var oldClip = g.Save();
        g.SetClip(new RectangleF(face.X + 1 - scrollX, face.Y + 1 - scrollY,
                                 Math.Max(1, face.Width - 2), Math.Max(1, face.Height - 2)),
                  CombineMode.Intersect);

        var style = el.Style;
        Color fieldBackground = style != null && style.OwnBackground && style.BackgroundColor != Color.Transparent
            ? style.BackgroundColor : Color.White;
        Color scrollbarTrack = style != null && style.OwnBackground &&
            style.BackgroundColor != Color.Transparent
            ? fieldBackground
            : Color.FromArgb(0xE0, 0xE0, 0xE0);
        Color fieldForeground = style != null && style.OwnColor ? style.Color : Color.Black;
        using (var background = new SolidBrush(fieldBackground))
            g.FillRectangle(background, face.X + 2 - scrollX, face.Y + 2 - scrollY,
                Math.Max(1, face.Width - 4), Math.Max(1, face.Height - 4));
        using (var foreground = new SolidBrush(fieldForeground))
            Engine.Render.TextareaOverlay.DrawLines(g.Canvas, text, font, lines, foreground.Prepare(antialias: true),
                textX, textY, geo.TextWidth, font.GetHeight(), scrollLine, visibleLines + 1);

        if (selEnd > selStart)
        {
            using var highlight = new SolidBrush(Color.FromArgb(120, 0, 0, 170));
            for (int line = 0; line < lines.Count; line++)
            {
                var (start, end) = lines[line];
                int a = Math.Max(selStart, start), b = Math.Min(selEnd, end);
                if (b <= a) continue;
                float x1 = textX + Measure(start, a);
                float x2 = textX + Measure(start, b);
                g.FillRectangle(highlight, x1,
                    textY + (line - scrollLine) * lineHeight,
                    Math.Max(1f, x2 - x1 + 1f), lineHeight);
            }
        }

        if ((uint)Environment.TickCount / 500 % 2 == 0 && lines.Count > 0)
        {
            int line = CaretLineIndex(lines, caret);
            var (start, _) = lines[line];
            float cx = textX + Measure(start, caret);
            float caretY = textY + (line - scrollLine) * lineHeight;
            using var caretPen = new Pen(fieldForeground, 1);
            g.DrawLine(caretPen, cx, caretY, cx, caretY + lineHeight);
        }
        g.Restore(oldClip);

        if (geo.NeedsVerticalScrollbar)
        {
            var screenFace = new RectangleF(face.X - scrollX, face.Y - scrollY, face.Width, face.Height);
            PaintTextareaScrollbar(g, screenFace, lines.Count, lineHeight, scrollLine,
                scrollbarTrack);
        }
        if (geo.NeedsHorizontalScrollbar)
        {
            var screenFace = new RectangleF(face.X - scrollX, face.Y - scrollY, face.Width, face.Height);
            PaintTextareaHorizontalScrollbar(g, screenFace, geo, _fieldScrollX,
                scrollbarTrack);
        }

        DrawFieldFocusRing(g, el, new RectangleF(face.X - scrollX, face.Y - scrollY,
            face.Width, face.Height));
    }

    private bool EmbeddedMidiUiAllowed()
    {
        if (_embeddedMidiElement == null || _rootBox == null) return false;
        if (LegacyMidiLoop.IsTrue(_embeddedMidiElement.GetAttr("hidden"))) return false;
        var box = FindBoxForElement(_rootBox, _embeddedMidiElement);
        if (box == null) return false;
        // A zero-sized plugin or an embed with neither width nor height is
        // treated as hidden/no-UI by the legacy compatibility rules.
        return box.BorderRect.Width > 0f && box.BorderRect.Height > 0f;
    }

    private static int MidiVolumeFromPoint(RectangleF rect, float x)
    {
        float left = rect.Left + 6f;
        float right = rect.Right - 6f;
        if (right <= left) return 0;
        return (int)Math.Round(Math.Clamp((x - left) / (right - left), 0f, 1f) * 100f);
    }

    private void PaintEmbeddedMidiControls(Graphics g)
    {
        if (!EmbeddedMidiUiAllowed())
        {
            _embeddedMidiRect = RectangleF.Empty;
            return;
        }

        var box = FindBoxForElement(_rootBox!, _embeddedMidiElement!);
        if (box == null) return;

        float width = box.BorderRect.Width;
        float height = box.BorderRect.Height;
        var rect = new RectangleF(box.BorderRect.X, box.BorderRect.Y, width, height);
        _embeddedMidiRect = rect;

        var screenRect = new RectangleF(rect.X - _scrollOffset.X, rect.Y - _scrollOffset.Y,
            rect.Width, rect.Height);
        using var background = new SolidBrush(Color.FromArgb(0xC8, 0xC8, 0xC8));
        using var border = new Pen(Color.FromArgb(0x30, 0x30, 0x30));
        g.FillRectangle(background, screenRect);
        g.DrawRectangle(border, screenRect.X, screenRect.Y,
            Math.Max(0f, screenRect.Width - 1f), Math.Max(0f, screenRect.Height - 1f));

        // Small plugin rectangles in the period commonly collapsed to a single
        // play/pause affordance rather than clipping a multi-control skin.
        if (screenRect.Height < 50f || screenRect.Width < 80f)
        {
            float smallButtonW = Math.Min(screenRect.Width - 8f, Math.Max(44f, screenRect.Width - 8f));
            float smallButtonH = Math.Max(18f, screenRect.Height - 8f);
            var button = new RectangleF(screenRect.X + (screenRect.Width - smallButtonW) / 2f,
                screenRect.Y + (screenRect.Height - smallButtonH) / 2f, smallButtonW, smallButtonH);
            PaintMidiButton(g, button, _embeddedMidiPlaying ? "Pause" : "Play", 8f);
            return;
        }

        float buttonY = screenRect.Y + 5f;
        float buttonH = Math.Max(22f, Math.Min(28f, screenRect.Height - 10f));
        float buttonW = Math.Min(46f, Math.Max(34f, (screenRect.Width - 18f) * 0.28f));
        var playButton = new RectangleF(screenRect.X + 5f, buttonY, buttonW, buttonH);
        var stopButton = new RectangleF(playButton.Right + 4f, buttonY, buttonW, buttonH);
        PaintMidiButton(g, playButton, _embeddedMidiPlaying ? "Pause" : "Play", 7f);
        PaintMidiButton(g, stopButton, "Stop", 7f);

        float sliderLeft = stopButton.Right + 7f;
        float sliderRight = screenRect.Right - 7f;
        float sliderY = screenRect.Y + screenRect.Height / 2f + 4f;
        if (sliderRight > sliderLeft + 20f)
        {
            using var labelFont = new Font(FontFamily.GenericSansSerif, 8f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var labelBrush = new SolidBrush(Color.Black);
            g.DrawString("Vol", labelFont, labelBrush, sliderLeft, screenRect.Y + 5f);
            sliderY = screenRect.Y + screenRect.Height - 12f;
            float trackW = sliderRight - sliderLeft;
            using var track = new Pen(Color.FromArgb(0x55, 0x55, 0x55), 2f);
            g.DrawLine(track, sliderLeft, sliderY, sliderRight, sliderY);
            float thumbX = sliderLeft + trackW * (_embeddedMidiVolume / 100f);
            using var fill = new Pen(Color.FromArgb(0x00, 0x00, 0x80), 3f);
            g.DrawLine(fill, sliderLeft, sliderY, thumbX, sliderY);
            using var thumb = new SolidBrush(Color.FromArgb(0xF0, 0xF0, 0xF0));
            using var thumbPen = new Pen(Color.FromArgb(0x30, 0x30, 0x30));
            g.FillRectangle(thumb, thumbX - 3f, sliderY - 5f, 6f, 10f);
            g.DrawRectangle(thumbPen, thumbX - 3f, sliderY - 5f, 6f, 10f);
        }
    }

    private static void PaintMidiButton(Graphics g, RectangleF rect, string label, float fontSize)
    {
        using var b = new SolidBrush(Color.FromArgb(0xE8, 0xE8, 0xE8));
        using var p = new Pen(Color.FromArgb(0x65, 0x65, 0x65));
        g.FillRectangle(b, rect);
        g.DrawRectangle(p, rect.X, rect.Y, Math.Max(0f, rect.Width - 1f), Math.Max(0f, rect.Height - 1f));
        using var font = new Font(FontFamily.GenericSansSerif, fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
        var size = g.MeasureString(label, font);
        using var tb = new SolidBrush(Color.Black);
        g.DrawString(label, font, tb,
            rect.X + Math.Max(1f, (rect.Width - size.Width) / 2f),
            rect.Y + Math.Max(0f, (rect.Height - size.Height) / 2f));
    }

    public void SetEmbeddedMidiControls(DomElement element, string label, bool loop, bool playing, int volume = 100)
    {
        _embeddedMidiElement = element;
        _embeddedMidiLabel = label ?? "MIDI";
        _embeddedMidiLoop = loop;
        _embeddedMidiPlaying = playing;
        _embeddedMidiVolume = Math.Clamp(volume, 0, 100);
        Invalidate();
    }

    public void UpdateEmbeddedMidiControls(bool loop, bool playing, int volume = -1)
    {
        if (_embeddedMidiElement == null) return;
        _embeddedMidiLoop = loop;
        _embeddedMidiPlaying = playing;
        if (volume >= 0) _embeddedMidiVolume = Math.Clamp(volume, 0, 100);
        Invalidate();
    }

    public void ClearEmbeddedMidiControls()
    {
        _embeddedMidiElement = null;
        _embeddedMidiPressedAction = null;
        _embeddedMidiVolumeDragging = false;
        _embeddedMidiRect = RectangleF.Empty;
        Invalidate();
    }

    private bool TryBeginEmbeddedMidiControl(float x, float y)
    {
        if (!EmbeddedMidiUiAllowed() || !_embeddedMidiRect.Contains(x, y)) return false;
        float localX = x - _embeddedMidiRect.X;
        float localY = y - _embeddedMidiRect.Y;

        if (_embeddedMidiRect.Height < 50f || _embeddedMidiRect.Width < 80f)
        {
            _embeddedMidiPressedAction = _embeddedMidiPlaying ? "pause" : "play";
            return true;
        }

        float buttonY = 5f;
        float buttonH = Math.Max(22f, Math.Min(28f, _embeddedMidiRect.Height - 10f));
        float buttonW = Math.Min(46f, Math.Max(34f, (_embeddedMidiRect.Width - 18f) * 0.28f));
        if (localY >= buttonY && localY <= buttonY + buttonH)
        {
            if (localX >= 5f && localX <= 5f + buttonW)
            {
                _embeddedMidiPressedAction = _embeddedMidiPlaying ? "pause" : "play";
                return true;
            }
            float stopLeft = 5f + buttonW + 4f;
            if (localX >= stopLeft && localX <= stopLeft + buttonW)
            {
                _embeddedMidiPressedAction = "stop";
                return true;
            }
        }

        float sliderLeft = 5f + buttonW + 4f + buttonW + 7f;
        float sliderRight = _embeddedMidiRect.Width - 7f;
        float sliderY = _embeddedMidiRect.Height - 12f;
        if (sliderRight > sliderLeft + 20f && Math.Abs(localY - sliderY) <= 9f)
        {
            _embeddedMidiVolumeDragging = true;
            int volume = MidiVolumeFromPoint(
                new RectangleF(_embeddedMidiRect.X + sliderLeft, 0,
                    sliderRight - sliderLeft, _embeddedMidiRect.Height), x);
            _embeddedMidiVolume = volume;
            _embeddedMidiPressedAction = "volume:" + volume;
            Invalidate();
            return true;
        }
        return false;
    }
    // ─────────────────────────────────────────────────────────────────────
    // Scroll
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Returns the logical scrollable document extent from the CURRENT
    /// layout tree, never from the last raster. During a zoom transition the
    /// bitmap can briefly be at a different scale; basing scrollbar geometry
    /// on that stale raster can falsely report zero overflow and snap the page
    /// back to (0,0).
    /// </summary>
    private (float Width, float Height) GetDocumentContentSize()
    {
        using var timing = Retro96.DebugLog.Time("content-size");
        var viewport = GetViewportSize();
        float layoutZoom = Math.Max(0.25f, _layoutZoom);
        if (_rootBox == null)
            return (Math.Max(1f, viewport.Width / layoutZoom), Math.Max(1f, viewport.Height / layoutZoom));

        // The engine thread rebuilds the tree in place. A UI-thread walk could
        // see it half laid out and cache that height, so use the engine's last
        // measurement instead.
        if (!_engineDispatcher.OwnsCurrentThread)
        {
            var known = _documentContentExtentDirty
                ? new SizeF(PublishedExtent.Width, PublishedExtent.Height)
                : _documentContentExtent;
            return (
                Math.Max(known.Width, viewport.Width / layoutZoom),
                Math.Max(known.Height, viewport.Height / layoutZoom));
        }

        if (IsTopLevelFrameset && !IsGestureZoomActive)
        {
            return (
                Math.Max(_rootBox.Width, viewport.Width / layoutZoom),
                Math.Max(_rootBox.Height, viewport.Height / layoutZoom));
        }

        if (_documentContentExtentDirty)
        {
            float width = Math.Max(1f, _rootBox.Width);
            float height = Math.Max(1f, _rootBox.Height);
            var verticalBars = new Dictionary<LayoutBox, bool>();
            foreach (var box in _rootBox.Descendants())
            {
                if (ReferenceEquals(box, _rootBox) || box.IsInFixedSubtree) continue;
                width = Math.Max(width, box.ScrollableRightUsing(verticalBars));
                height = Math.Max(height, box.ClipBottomToAncestors(box.Y + Math.Max(0f, box.Height)));
            }
            _documentContentExtent = new SizeF(width, height);
            _documentContentExtentDirty = false;
        }

        return (
            Math.Max(_documentContentExtent.Width, viewport.Width / layoutZoom),
            Math.Max(_documentContentExtent.Height, viewport.Height / layoutZoom));
    }

    private bool IsTopLevelFrameset =>
        string.Equals(_rootBox?.Element?.TagName, "frameset", StringComparison.OrdinalIgnoreCase);

    private void ClampScrollOffsetToDocument()
    {
        if (_rootBox == null)
        {
            _scrollOffset = PointF.Empty;
            return;
        }

        var viewport = GetViewportSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - viewport.Width / zoom);
        float maxY = Math.Max(0f, content.Height - viewport.Height / zoom);
        _scrollOffset.X = Math.Clamp(float.IsFinite(_scrollOffset.X) ? _scrollOffset.X : 0f, 0f, maxX);
        _scrollOffset.Y = Math.Clamp(float.IsFinite(_scrollOffset.Y) ? _scrollOffset.Y : 0f, 0f, maxY);
    }

    private static (bool Vertical, bool Horizontal) SolveScrollbarVisibility(
        float physicalDocW, float physicalDocH, int clientW, int clientH)
    {
        physicalDocW = Math.Max(0f, float.IsFinite(physicalDocW) ? physicalDocW : 0f);
        physicalDocH = Math.Max(0f, float.IsFinite(physicalDocH) ? physicalDocH : 0f);
        clientW = Math.Max(1, clientW);
        clientH = Math.Max(1, clientH);

        // Test every possible pair instead of iterating the coupled equations.
        // At tight zoom boundaries the old fixed-point iteration could alternate
        // between (V=1,H=0) and (V=0,H=1), which is exactly the one-frame
        // horizontal-scrollbar flap seen after repeated zoom clicks.
        var states = new (bool Vertical, bool Horizontal)[]
        {
            (false, false), (true, false), (false, true), (true, true)
        };
        foreach (var state in states)
        {
            int viewportW = Math.Max(1, clientW - (state.Vertical ? (int)TopScrollbarExtent : 0));
            int viewportH = Math.Max(1, clientH - (state.Horizontal ? (int)TopScrollbarExtent : 0));
            bool needsV = physicalDocH > viewportH + 0.5f;
            bool needsH = physicalDocW > viewportW + 0.5f;
            if (needsV == state.Vertical && needsH == state.Horizontal)
                return state;
        }

        // There is no exact fixed point only for pathological layouts whose
        // content dimensions themselves change between the four states. Choose
        // both bars deterministically rather than allowing the decision to flap.
        return (true, true);
    }

    private void UpdateScrollBars(bool scheduleReflow = true, bool recomputeVisibility = true)
    {
        if (_rootBox == null)
        {
            _showVerticalScrollbar = false;
            _showHorizontalScrollbar = false;
            _scrollbarVisibilityDirty = true;
            _vScroll.Visible = false;
            _hScroll.Visible = false;
            _scrollOffset = PointF.Empty;
            return;
        }

        if (IsTopLevelFrameset && !IsGestureZoomActive)
        {
            bool hadVerticalScrollbar = _showVerticalScrollbar;
            bool hadHorizontalScrollbar = _showHorizontalScrollbar;
            _showVerticalScrollbar = false;
            _showHorizontalScrollbar = false;
            _scrollbarVisibilityDirty = false;
            _vScroll.Visible = false;
            _hScroll.Visible = false;
            _scrollOffset = PointF.Empty;

            if (scheduleReflow &&
                (hadVerticalScrollbar || hadHorizontalScrollbar) && _document != null)
            {
                _resizeReflowTimer.Stop();
                _resizeReflowTimer.Start();
            }
            return;
        }

        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float logicalDocW = content.Width;
        float logicalDocH = content.Height;
        float physicalDocW = logicalDocW * zoom;
        float physicalDocH = logicalDocH * zoom;
        bool wasVVisible = _showVerticalScrollbar;
        bool wasHVisible = _showHorizontalScrollbar;

        // Scrollbar visibility is a two-way dependency: a vertical bar reduces
        // the horizontal viewport, while a horizontal bar reduces the vertical
        // viewport. Solve both axes together only when layout/viewport geometry
        // is dirty. A plain repaint must use the state already committed by the
        // stable reflow; otherwise a second pass against the same root can flap
        // the horizontal bar as rounding/centering changes at zoom boundaries.
        bool needV = wasVVisible;
        bool needH = wasHVisible;
        if (recomputeVisibility)
        {
            (needV, needH) = SolveScrollbarVisibility(
                physicalDocW, physicalDocH, ClientSize.Width, ClientSize.Height);
            _scrollbarVisibilityDirty = false;
        }
        else if (IsGestureZoomActive)
        {
            // Gesture zoom is a visual transform, so the CSS layout cannot be
            // rebuilt just to discover that the enlarged page now needs a
            // scrollbar. Calculate the temporary scrollbar state from the
            // effective visual scale. No layout/reflow is scheduled here.
            float gestureZoom = Math.Max(0.25f, EffectiveZoom);
            (needV, needH) = SolveScrollbarVisibility(
                logicalDocW * gestureZoom, logicalDocH * gestureZoom,
                ClientSize.Width, ClientSize.Height);
        }

        int vpW = Math.Max(1, ClientSize.Width - (needV ? (int)TopScrollbarExtent : 0));
        int vpH = Math.Max(1, ClientSize.Height - (needH ? (int)TopScrollbarExtent : 0));

        _showVerticalScrollbar = needV;
        _showHorizontalScrollbar = needH;
        // Keep the hidden controls synchronized for any legacy code that
        // inspects their range, but never let their native paint surface show.
        _vScroll.Visible = false;
        _hScroll.Visible = false;
        // Gesture zoom is visual-only. Do not let its temporary scrollbar
        // visibility changes enqueue a layout reflow at the baseline zoom.
        // Discrete zoom buttons/resize still use the debounced stable reflow.
        bool layoutZoomActive = Math.Abs(_gestureZoom - 1f) <= 0.0005f;
        if (scheduleReflow && layoutZoomActive &&
            (wasVVisible != needV || wasHVisible != needH) &&
            _document != null && _rootBox != null)
        {
            _resizeReflowTimer.Stop();
            _resizeReflowTimer.Start();
        }

        // During a visual gesture, scrollbar visibility remains the committed
        // layout state, but the underlying document can still be visually
        // magnified beyond that state's scroll range. Clamp against the actual
        // scaled content extent rather than snapping the regular scroll offset
        // to zero simply because the scrollbar is hidden.
        float maxX = IsGestureZoomActive
            ? Math.Max(0f, logicalDocW - vpW / zoom)
            : needH ? Math.Max(0f, logicalDocW - vpW / zoom) : 0f;
        float maxY = IsGestureZoomActive
            ? Math.Max(0f, logicalDocH - vpH / zoom)
            : needV ? Math.Max(0f, logicalDocH - vpH / zoom) : 0f;
        _scrollOffset.X = Math.Clamp(_scrollOffset.X, 0f, maxX);
        _scrollOffset.Y = Math.Clamp(_scrollOffset.Y, 0f, maxY);
        int logicalVpW = Math.Max(1, (int)MathF.Floor(vpW / zoom));
        int logicalVpH = Math.Max(1, (int)MathF.Floor(vpH / zoom));

        // Native WinForms scrollbar ranges are maintained only as compatibility
        // metadata; visual scrollbars are rendered directly on the GPU below.
        if (needV)
        {
            int page = logicalVpH;
            int maxValue = (int)Math.Min(int.MaxValue - 1L, MathF.Ceiling(maxY)) + page - 1;
            _vScroll.Minimum = 0; _vScroll.LargeChange = page; _vScroll.SmallChange = Math.Max(1, page / 10);
            _vScroll.Maximum = Math.Max(page - 1, maxValue);
            _vScroll.Value = Math.Clamp((int)MathF.Round(_scrollOffset.Y), 0, Math.Max(0, _vScroll.Maximum - _vScroll.LargeChange + 1));
        }
        else
        {
            _vScroll.Minimum = 0; _vScroll.LargeChange = 1; _vScroll.SmallChange = 1; _vScroll.Maximum = 0; _vScroll.Value = 0;
        }
        if (needH)
        {
            int page = logicalVpW;
            int maxValue = (int)Math.Min(int.MaxValue - 1L, MathF.Ceiling(maxX)) + page - 1;
            _hScroll.Minimum = 0; _hScroll.LargeChange = page; _hScroll.SmallChange = Math.Max(1, page / 10);
            _hScroll.Maximum = Math.Max(page - 1, maxValue);
            _hScroll.Value = Math.Clamp((int)MathF.Round(_scrollOffset.X), 0, Math.Max(0, _hScroll.Maximum - _hScroll.LargeChange + 1));
        }
        else
        {
            _hScroll.Minimum = 0; _hScroll.LargeChange = 1; _hScroll.SmallChange = 1; _hScroll.Maximum = 0; _hScroll.Value = 0;
        }
    }

    // UpdateScrollBars runs before the matching frame is published, and scripts
    // can hold that publish for seconds. Measuring the live page meanwhile put
    // the new page's bars over the old page's pixels.
    private SKSize PublishedExtent => _publisher.Current?.DocumentExtent ?? SKSize.Empty;

    private RectangleF GetTopVerticalScrollbarRect(int clientW, int clientH, int viewportW, int viewportH) =>
        new RectangleF(viewportW, 0, TopScrollbarExtent, viewportH);

    private RectangleF GetTopHorizontalScrollbarRect(int clientW, int clientH, int viewportW, int viewportH) =>
        new RectangleF(0, viewportH, viewportW, TopScrollbarExtent);

    private RectangleF GetTopVerticalThumb(RectangleF track, float maxScroll, float scroll)
    {
        const float arrow = TopScrollbarExtent;
        float usable = Math.Max(1f, track.Height - 2f * arrow);
        float ratio = maxScroll <= 0 ? 1f : Math.Clamp(scroll / maxScroll, 0f, 1f);
        float viewportLogical = GetViewportSize().Height / Math.Max(0.25f, EffectiveZoom);
        float docLogical = Math.Max(viewportLogical, PublishedExtent.Height);
        float thumb = Math.Clamp(usable * viewportLogical / Math.Max(1f, docLogical), 18f, usable);
        float travel = Math.Max(1f, usable - thumb);
        return new RectangleF(track.X + 2f, track.Y + arrow + travel * ratio,
            Math.Max(4f, track.Width - 4f), thumb);
    }

    private RectangleF GetTopHorizontalThumb(RectangleF track, float maxScroll, float scroll)
    {
        const float arrow = TopScrollbarExtent;
        float usable = Math.Max(1f, track.Width - 2f * arrow);
        float ratio = maxScroll <= 0 ? 1f : Math.Clamp(scroll / maxScroll, 0f, 1f);
        float viewportLogical = GetViewportSize().Width / Math.Max(0.25f, EffectiveZoom);
        float docLogical = Math.Max(viewportLogical, PublishedExtent.Width);
        float thumb = Math.Clamp(usable * viewportLogical / Math.Max(1f, docLogical), 18f, usable);
        float travel = Math.Max(1f, usable - thumb);
        return new RectangleF(track.Left + arrow + travel * ratio, track.Y + 2f,
            thumb, Math.Max(4f, track.Height - 4f));
    }

    private static void PaintTopScrollbarButton(SKCanvas canvas, RectangleF rect, bool upOrLeft, bool pressed, bool vertical)
    {
        using var face = new SKPaint { Color = new SKColor(212, 208, 200), Style = SKPaintStyle.Fill, IsAntialias = false };
        using var light = new SKPaint { Color = new SKColor(255, 255, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
        using var dark = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
        canvas.DrawRect(SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height), face);
        canvas.DrawRect(SKRect.Create(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1, rect.Height - 1), pressed ? dark : light);
        if (!pressed)
            canvas.DrawLine(rect.Left, rect.Bottom - 0.5f, rect.Right - 0.5f, rect.Bottom - 0.5f, dark);

        float cx = rect.Left + rect.Width * 0.5f, cy = rect.Top + rect.Height * 0.5f;
        using var arrow = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill, IsAntialias = false };
        using var path = new SKPathBuilder();
        if (vertical)
        {
            if (upOrLeft) { path.MoveTo(cx, cy - 4); path.LineTo(cx - 4, cy + 3); path.LineTo(cx + 4, cy + 3); }
            else { path.MoveTo(cx - 4, cy - 3); path.LineTo(cx + 4, cy - 3); path.LineTo(cx, cy + 4); }
        }
        else
        {
            if (upOrLeft) { path.MoveTo(cx - 4, cy); path.LineTo(cx + 3, cy - 4); path.LineTo(cx + 3, cy + 4); }
            else { path.MoveTo(cx + 4, cy); path.LineTo(cx - 3, cy - 4); path.LineTo(cx - 3, cy + 4); }
        }
        path.Close();
        using var p = path.Detach();
        canvas.DrawPath(p, arrow);
    }

    private void PaintTopLevelScrollbars(SKCanvas canvas, int clientW, int clientH, int viewportW, int viewportH)
    {
        var frame = _publisher.Current;
        if (frame == null || IsTopLevelFrameset && !IsGestureZoomActive)
            return;

        // A gesture zoom changes the bars on the UI side without publishing.
        bool showVertical = IsGestureZoomActive ? _showVerticalScrollbar : frame.ShowVerticalScrollbar;
        bool showHorizontal = IsGestureZoomActive ? _showHorizontalScrollbar : frame.ShowHorizontalScrollbar;
        float zoom = Math.Max(0.25f, EffectiveZoom);
        float maxX = Math.Max(0f, frame.DocumentExtent.Width - viewportW / zoom);
        float maxY = Math.Max(0f, frame.DocumentExtent.Height - viewportH / zoom);

        if (showVertical)
        {
            var track = GetTopVerticalScrollbarRect(clientW, clientH, viewportW, viewportH);
            using var bg = new SKPaint { Color = new SKColor(212, 208, 200), Style = SKPaintStyle.Fill, IsAntialias = false };
            using var border = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            canvas.DrawRect(SKRect.Create(track.X, track.Y, track.Width, track.Height), bg);
            canvas.DrawRect(SKRect.Create(track.X + .5f, track.Y + .5f, track.Width - 1, track.Height - 1), border);
            PaintTopScrollbarButton(canvas, new RectangleF(track.X, track.Y, track.Width, TopScrollbarExtent), true, false, true);
            PaintTopScrollbarButton(canvas, new RectangleF(track.X, track.Bottom - TopScrollbarExtent, track.Width, TopScrollbarExtent), false, false, true);
            var thumb = GetTopVerticalThumb(track, maxY, _scrollOffset.Y);
            using var tf = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Fill, IsAntialias = false };
            using var te = new SKPaint { Color = new SKColor(64, 64, 64), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            canvas.DrawRect(SKRect.Create(thumb.X, thumb.Y, thumb.Width, thumb.Height), tf);
            canvas.DrawRect(SKRect.Create(thumb.X + .5f, thumb.Y + .5f, thumb.Width - 1, thumb.Height - 1), te);
        }

        if (showHorizontal)
        {
            var track = GetTopHorizontalScrollbarRect(clientW, clientH, viewportW, viewportH);
            using var bg = new SKPaint { Color = new SKColor(212, 208, 200), Style = SKPaintStyle.Fill, IsAntialias = false };
            using var border = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            canvas.DrawRect(SKRect.Create(track.X, track.Y, track.Width, track.Height), bg);
            canvas.DrawRect(SKRect.Create(track.X + .5f, track.Y + .5f, track.Width - 1, track.Height - 1), border);
            PaintTopScrollbarButton(canvas, new RectangleF(track.X, track.Y, TopScrollbarExtent, track.Height), true, false, false);
            PaintTopScrollbarButton(canvas, new RectangleF(track.Right - TopScrollbarExtent, track.Y, TopScrollbarExtent, track.Height), false, false, false);
            var thumb = GetTopHorizontalThumb(track, maxX, _scrollOffset.X);
            using var tf = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Fill, IsAntialias = false };
            using var te = new SKPaint { Color = new SKColor(64, 64, 64), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            canvas.DrawRect(SKRect.Create(thumb.X, thumb.Y, thumb.Width, thumb.Height), tf);
            canvas.DrawRect(SKRect.Create(thumb.X + .5f, thumb.Y + .5f, thumb.Width - 1, thumb.Height - 1), te);
        }

        if (showVertical && showHorizontal)
        {
            using var corner = new SKPaint { Color = new SKColor(212, 208, 200), Style = SKPaintStyle.Fill, IsAntialias = false };
            using var edge = new SKPaint { Color = new SKColor(128, 128, 128), Style = SKPaintStyle.Stroke, StrokeWidth = 1, IsAntialias = false };
            var rect = SKRect.Create(viewportW, viewportH, TopScrollbarExtent, TopScrollbarExtent);
            canvas.DrawRect(rect, corner);
            canvas.DrawRect(SKRect.Create(rect.Left + .5f, rect.Top + .5f, rect.Width - 1, rect.Height - 1), edge);
        }
    }

    private bool TryBeginTopLevelScrollbarInteraction(int px, int py)
    {
        int viewportW = Math.Max(1, GetViewportSize().Width);
        int viewportH = Math.Max(1, GetViewportSize().Height);
        var content = GetDocumentContentSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        float maxX = Math.Max(0f, content.Width - viewportW / zoom);
        float maxY = Math.Max(0f, content.Height - viewportH / zoom);

        if (_showVerticalScrollbar && py >= 0 && py < viewportH && px >= viewportW && px < ClientSize.Width)
        {
            var track = GetTopVerticalScrollbarRect(ClientSize.Width, ClientSize.Height, viewportW, viewportH);
            var thumb = GetTopVerticalThumb(track, maxY, _scrollOffset.Y);
            if (thumb.Contains(px, py))
            {
                _topScrollbarDragAxis = TopScrollbarAxis.Vertical;
                _topScrollbarGrabOffset = py - thumb.Top;
                Capture = true;
                return true;
            }
            if (py < track.Top + TopScrollbarExtent)
                ScrollBy(0, -Math.Max(40f, viewportH / zoom));
            else if (py > track.Bottom - TopScrollbarExtent)
                ScrollBy(0, Math.Max(40f, viewportH / zoom));
            else if (py < thumb.Top)
                ScrollBy(0, -Math.Max(1f, viewportH / zoom));
            else if (py > thumb.Bottom)
                ScrollBy(0, Math.Max(1f, viewportH / zoom));
            return true;
        }

        if (_showHorizontalScrollbar && py >= viewportH && py < ClientSize.Height && px >= 0 && px < viewportW)
        {
            var track = GetTopHorizontalScrollbarRect(ClientSize.Width, ClientSize.Height, viewportW, viewportH);
            var thumb = GetTopHorizontalThumb(track, maxX, _scrollOffset.X);
            if (thumb.Contains(px, py))
            {
                _topScrollbarDragAxis = TopScrollbarAxis.Horizontal;
                _topScrollbarGrabOffset = px - thumb.Left;
                Capture = true;
                return true;
            }
            if (px < track.Left + TopScrollbarExtent)
                ScrollBy(-Math.Max(40f, viewportW / zoom), 0);
            else if (px > track.Right - TopScrollbarExtent)
                ScrollBy(Math.Max(40f, viewportW / zoom), 0);
            else if (px < thumb.Left)
                ScrollBy(-Math.Max(1f, viewportW / zoom), 0);
            else if (px > thumb.Right)
                ScrollBy(Math.Max(1f, viewportW / zoom), 0);
            return true;
        }
        return false;
    }

    private bool UpdateTopLevelScrollbarDrag(int px, int py)
    {
        if (_topScrollbarDragAxis == null || !Capture) return false;
        int viewportW = Math.Max(1, GetViewportSize().Width);
        int viewportH = Math.Max(1, GetViewportSize().Height);
        var content = GetDocumentContentSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        if (_topScrollbarDragAxis == TopScrollbarAxis.Vertical)
        {
            float maxScroll = Math.Max(0f, content.Height - viewportH / zoom);
            var track = GetTopVerticalScrollbarRect(ClientSize.Width, ClientSize.Height, viewportW, viewportH);
            var thumb = GetTopVerticalThumb(track, maxScroll, _scrollOffset.Y);
            float arrow = TopScrollbarExtent;
            float usable = Math.Max(1f, track.Height - 2f * arrow);
            float travel = Math.Max(1f, usable - thumb.Height);
            float top = Math.Clamp(py - _topScrollbarGrabOffset, track.Top + arrow, track.Bottom - arrow - thumb.Height);
            float t = (top - (track.Top + arrow)) / travel;
            _scrollOffset.Y = Math.Clamp(t * maxScroll, 0f, maxScroll);
        }
        else
        {
            float maxScroll = Math.Max(0f, content.Width - viewportW / zoom);
            var track = GetTopHorizontalScrollbarRect(ClientSize.Width, ClientSize.Height, viewportW, viewportH);
            var thumb = GetTopHorizontalThumb(track, maxScroll, _scrollOffset.X);
            float arrow = TopScrollbarExtent;
            float usable = Math.Max(1f, track.Width - 2f * arrow);
            float travel = Math.Max(1f, usable - thumb.Width);
            float left = Math.Clamp(px - _topScrollbarGrabOffset, track.Left + arrow, track.Right - arrow - thumb.Width);
            float t = (left - (track.Left + arrow)) / travel;
            _scrollOffset.X = Math.Clamp(t * maxScroll, 0f, maxScroll);
        }
        Invalidate();
        return true;
    }

    private void OnVScroll(object? sender, ScrollEventArgs e)
    {
        CloseMenusOnScroll();
        _scrollOffset.Y = e.NewValue;
        Invalidate();
    }

    private void OnHScroll(object? sender, ScrollEventArgs e)
    {
        CloseMenusOnScroll();
        _scrollOffset.X = e.NewValue;
        Invalidate();
    }

    /// <summary>
    /// Scrolling or zooming immediately discards any open dropdown / context
    /// menu because it is anchored to a document position.
    /// </summary>
    private void CloseMenusOnScroll()
    {
        if (_contextMenus.Count == 0) return;
        if (InvokeRequired)
        {
            BeginInvoke(CloseMenusOnScroll);
            return;
        }
        var menus = _contextMenus.ToArray();
        _contextMenus.Clear();
        foreach (var menu in menus)
        {
            try { if (menu.Visible) menu.Close(); }
            catch { /* menu already torn down */ }
            try { menu.Dispose(); }
            catch { }
        }
    }

    public void ScrollTo(int x, int y)
    {
        if (_rootBox == null) return;
        CloseMenusOnScroll();
        if (_document != null)
        {
            try { FireVbsWindowEvent(_document, "onscroll"); }
            catch { /* a scroll handler must never break scrolling */ }
        }
        var vp = GetViewportSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - vp.Width / zoom);
        float maxY = Math.Max(0f, content.Height - vp.Height / zoom);
        _scrollOffset.X = Math.Max(0, Math.Min(x, maxX));
        _scrollOffset.Y = Math.Max(0, Math.Min(y, maxY));
        Invalidate();
    }

    public void ScrollElementIntoView(DomElement element, bool alignTop)
    {
        // Top-level page only: frame boxes are in their own frame's coordinates.
        if (!ReferenceEquals(element.OwnerDocument(), _document) ||
            element.LayoutBox is not { } box)
            return;

        var target = box.BorderRect;
        float viewportHeight = GetViewportSize().Height / Math.Max(0.25f, EffectiveZoom);
        float y = alignTop ? target.Top : target.Bottom - viewportHeight;
        ScrollTo((int)_scrollOffset.X, (int)y);
    }

    public void ScrollBy(float dx, float dy)
    {
        if (_document != null)
        {
            try { FireVbsWindowEvent(_document, "onscroll"); }
            catch { /* a scroll handler must never break scrolling */ }
        }
        float x = float.IsFinite(_scrollOffset.X) ? _scrollOffset.X + dx : dx;
        float y = float.IsFinite(_scrollOffset.Y) ? _scrollOffset.Y + dy : dy;
        var viewport = GetViewportSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - viewport.Width / zoom);
        float maxY = Math.Max(0f, content.Height - viewport.Height / zoom);
        _scrollOffset.X = Math.Clamp(x, 0f, maxX);
        _scrollOffset.Y = Math.Clamp(y, 0f, maxY);
        CloseMenusOnScroll();
        Invalidate();
    }

    // A pinch-zoomed page pans as one surface, so frames and overflow boxes
    // only get the wheel once the page can't move any further that way.
    private bool TryPanGestureZoom(float dx, float dy)
    {
        if (!IsGestureZoomActive) return false;

        var viewport = GetViewportSize();
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - viewport.Width / EffectiveZoom);
        float maxY = Math.Max(0f, content.Height - viewport.Height / EffectiveZoom);
        if (Math.Abs(Math.Clamp(_scrollOffset.X + dx, 0f, maxX) - _scrollOffset.X) < 0.01f &&
            Math.Abs(Math.Clamp(_scrollOffset.Y + dy, 0f, maxY) - _scrollOffset.Y) < 0.01f)
            return false;

        _lastPageWheelAt = Environment.TickCount64;
        ScrollBy(dx, dy);
        return true;
    }

    private bool HandleHorizontalWheel(int delta, System.Drawing.Point clientPoint)
    {
        if (TryPanGestureZoom(-(delta / 120f) * 40f / EffectiveZoom, 0f))
            return true;

        float x = clientPoint.X / EffectiveZoom + PaintScrollX;
        float y = clientPoint.Y / EffectiveZoom + PaintScrollY;

        if (FrameOverflowTakesWheel(x, y, horizontal: true))
        {
            ScrollOverflowViaFrame(x, y, delta, horizontal: true);
            CloseMenusOnScroll();
            Invalidate();
            return true;
        }

        if (TryHitFrame(x, y, out var frameHit) && frameHit.View.ScrollingEnabled)
        {
            var metrics = GetFrameScrollMetrics(frameHit.Box, frameHit.View);
            if (metrics.MaxScrollX > 0)
            {
                CloseMenusOnScroll();
                _focusedFrame = frameHit.Box;
                float amount = (delta / 120f) * 40f;
                if (Math.Abs(amount) < 0.5f) amount = Math.Sign(delta) * 4f;
                frameHit.View.Scroll.X = Math.Clamp(frameHit.View.Scroll.X - amount, 0f, metrics.MaxScrollX);
                Invalidate();
                return true;
            }
            return false;
        }

        if (_rootBox == null) return false;

        // A horizontal wheel/touchpad message can arrive before the deferred
        // relayout triggered by a DOM/style change. Do one synchronous stable
        // pass in that case so the bottom scrollbar and its viewport geometry
        // agree before we calculate the scroll range.
        ReflowForStaleScrollbars();

        var viewport = GetViewportSize();
        var content = GetDocumentContentSize();
        float maxX = Math.Max(0f, content.Width - viewport.Width / Math.Max(0.25f, EffectiveZoom));
        if (maxX <= 0f) return false;

        CloseMenusOnScroll();
        float pageAmount = (delta / 120f) * 40f;
        if (Math.Abs(pageAmount) < 0.5f)
            pageAmount = Math.Sign(delta) * 4f;
        ScrollBy(-pageAmount, 0f);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEHWHEEL = 0x020E;
        const int WM_INPUT = 0x00FF;
        if (m.Msg == WM_INPUT)
            TrackPhysicalCtrl(m.LParam); // base.WndProc still has to clean up
        if (m.Msg == WM_MOUSEHWHEEL)
        {
            long lp = m.LParam.ToInt64();
            int screenX = (short)(lp & 0xFFFF);
            int screenY = (short)((lp >> 16) & 0xFFFF);
            var clientPoint = PointToClient(new System.Drawing.Point(screenX, screenY));
            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                float fx = clientPoint.X / EffectiveZoom + PaintScrollX;
                float fy = clientPoint.Y / EffectiveZoom + PaintScrollY;
                if (ScrollFocusedFieldHorizontally(delta / 120f * 40f, fx, fy))
                    return;
            }
            if (delta != 0 && HandleHorizontalWheel(delta, clientPoint))
                return;
        }

        base.WndProc(ref m);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        using var timing = Retro96.DebugLog.Time("wheel");
        // Ctrl+wheel is a temporary, pointer-anchored gesture. It is deliberately
        // independent from the toolbar/menu zoom ladder: it never changes
        // _layoutZoom and it is never promoted into the control zoom state by a
        // normal mouse-wheel event.
        //
        // Gesture semantics are intentionally bounded by the committed layout
        // zoom. A gesture may zoom IN above that baseline and may zoom back DOWN
        // only far enough to undo its own zoom. Ctrl+wheel-down at the baseline is
        // therefore a no-op; it cannot freely zoom the page below the control zoom.
        if ((ModifierKeys & Keys.Control) == Keys.Control)
        {
            // Remote Desktop keystrokes may have no device handle, so leave
            // Ctrl alone there.
            _phantomCtrl = _rawKeyboard && !SystemInformation.TerminalServerSession &&
                !_leftCtrlDown && !_rightCtrlDown;

            // Touchpad pinches arrive as many small deltas, so only a full
            // notch moves one step on the zoom ladder.
            if (Math.Sign(e.Delta) != Math.Sign(_zoomWheelDelta))
                _zoomWheelDelta = 0;
            _zoomWheelDelta += e.Delta;
            int notches = _zoomWheelDelta / 120;
            _zoomWheelDelta %= 120;

            // ZoomAtPoint clamps to the committed layout zoom and the maximum.
            float target = Math.Max(0.25f, EffectiveZoom);
            for (int i = 0; i < Math.Abs(notches); i++)
                target = NextZoomStep(target, Math.Sign(notches));
            if (notches != 0)
                ZoomAtPoint(target, e.Location);
            return;
        }

        // Ordinary wheel scrolling is completely independent of the temporary
        // gesture. In particular, do NOT commit/promote gesture scale here: doing
        // so makes a later toolbar click appear to inherit the gesture zoom.
        _inputModifiers = Control.ModifierKeys;
        var pointer = PointToClient(Cursor.Position);
        base.OnMouseWheel(e);
        // Routing the wheel walks the box tree, which only the engine thread
        // may touch: a relayout can clear Children in the middle of the walk.
        RunOnEngine(() => RunMouseWheelBatch(e, pointer));
    }

    private void RunMouseWheelBatch(MouseEventArgs e, System.Drawing.Point pointer)
    {
        float px = pointer.X / EffectiveZoom + PaintScrollX;
        float py = pointer.Y / EffectiveZoom + PaintScrollY;
        if (_focusedInput?.TagName == "textarea" &&
            TryGetEditableFieldAtPoint(px, py, out var focusedWheelField,
                out var focusedWheelFieldBox, out var focusedWheelFieldView, out _) &&
            ReferenceEquals(focusedWheelField, _focusedInput) &&
            focusedWheelField?.TagName == "textarea" && focusedWheelFieldBox != null)
        {
            if ((ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                if (ScrollFocusedFieldHorizontally(e.Delta / 120f * 40f, px, py))
                    return;
            }

            var geo = GetTextareaGeometry(focusedWheelField, focusedWheelFieldBox,
                focusedWheelFieldView);
            if (geo != null)
            {
                int maxLine = Math.Max(0, geo.Lines.Count - geo.VisibleLines);
                int delta = e.Delta > 0 ? -3 : 3;
                _textareaScrollLine = Math.Clamp(_textareaScrollLine + delta, 0, maxLine);
                PersistFocusedTextareaScrollState();
                InvalidateFromBatch();
                return;
            }
        }

        if (_focusedEmbeddedElement != null && TryGetEmbeddedBox(_focusedEmbeddedElement, out var feb) &&
            feb.HitTest(px, py))
        {
            SendEmbeddedInput(_focusedEmbeddedElement, MakeEmbeddedMouseEvent(EmbeddedInputEventKind.MouseWheel, e, feb, px, py) with { WheelDelta = e.Delta });
            return;
        }

        float x = px;
        float y = py;

        if ((_frames.Count > 0 || _rootBox != null && GetWheelTargets(_rootBox).HasSelect) &&
            TryGetSelectAtPoint(x, y, out var wheelSelect, out _, out _, out _, out _))
        {
            int visibleRows = GetSelectVisibleRows(wheelSelect);
            int optionCount = wheelSelect.Descendants().OfType<DomElement>()
                .Count(o => o.TagName == "option");
            int maxScroll = Math.Max(0, optionCount - visibleRows);
            if (maxScroll > 0)
            {
                int delta = e.Delta > 0 ? -3 : 3;
                _selectScrollOffsets[wheelSelect] = Math.Clamp(
                    GetSelectScrollOffset(wheelSelect) + delta, 0, maxScroll);
                RerenderNow();
                return;
            }
        }

        // The box keeps the wheel even at its end, so the page doesn't move under it.
        bool sideways = (ModifierKeys & Keys.Shift) == Keys.Shift;

        // A selection drag is the exception: the box it started in scrolls to
        // its end, then the page takes over.
        if (!sideways && _selecting && _dragMoved && (MouseButtons & MouseButtons.Left) != 0 &&
            _selectionFrame == null && _pendingSelectionFrame == null)
        {
            float step = -(e.Delta / 120f) * 40f;
            CloseMenusOnScroll();
            if (!TryScrollSelectionBox(step))
                ScrollBy(0f, step * 2f);
            RunMouseMoveBatch(new MouseEventArgs(MouseButtons.None, 0, pointer.X, pointer.Y, 0));
            InvalidateFromBatch();
            return;
        }

        float pan = -(e.Delta / 120f) * (sideways ? 60f : 80f) / EffectiveZoom;
        if (TryPanGestureZoom(sideways ? pan : 0f, sideways ? 0f : pan))
            return;

        if (FrameOverflowTakesWheel(x, y, sideways))
        {
            ScrollOverflowViaFrame(x, y, e.Delta, sideways);
            CloseMenusOnScroll();
            InvalidateFromBatch();
            return;
        }

        if (TryHitFrame(x, y, out var frameHit) && frameHit.View.ScrollingEnabled)
        {
            var metrics = GetFrameScrollMetrics(frameHit.Box, frameHit.View);
            if (metrics.MaxScrollY > 0 ||
                ((ModifierKeys & Keys.Shift) == Keys.Shift && metrics.MaxScrollX > 0))
            {
                CloseMenusOnScroll();
                _focusedFrame = frameHit.Box;
                float amount = (e.Delta / 120f) * 40f;
                if ((ModifierKeys & Keys.Shift) == Keys.Shift && metrics.MaxScrollX > 0)
                    frameHit.View.Scroll.X = Math.Clamp(frameHit.View.Scroll.X - amount, 0f, metrics.MaxScrollX);
                else
                    frameHit.View.Scroll.Y = Math.Clamp(frameHit.View.Scroll.Y - amount, 0f, metrics.MaxScrollY);
                RecomposeFrameTree(frameHit.View);
            }
            return;
        }

        if (_rootBox == null) return;

        if ((ModifierKeys & Keys.Shift) == Keys.Shift)
        {
            // Shift+wheel: horizontal. Keep the committed scrollbar state
            // synchronized before the first horizontal move after a reflow.
            ReflowForStaleScrollbars();
            CloseMenusOnScroll();
            ScrollBy(-(e.Delta / 120f) * 60f, 0f);
            return;
        }

        // Scrolling is transform-only: reuse the cached GPU display list and
        // submit a new frame with the updated translation. Precision wheel/touchpad
        // deltas stay fractional for smooth motion instead of being truncated.
        _lastPageWheelAt = Environment.TickCount64;
        CloseMenusOnScroll();
        var content = GetDocumentContentSize();
        float zoomForScroll = Math.Max(0.25f, EffectiveZoom);
        float max = Math.Max(0f, content.Height - GetViewportSize().Height / zoomForScroll);
        float deltaY = (e.Delta / 120f) * 80f;
        if (Math.Abs(deltaY) < 0.01f) deltaY = Math.Sign(e.Delta) * 2f;
        _scrollOffset.Y = Math.Clamp(_scrollOffset.Y - deltaY, 0f, max);
        // The offset now describes the last published frame; hand it to the
        // engine side so the next publish keeps the user's position instead
        // of snapping back to the pre-wheel offset.
        _scrollSync.PostUiOffset(_publisher.CurrentVersion, _scrollOffset.X, _scrollOffset.Y);
        InvalidateFromBatch();
    }

    // ── Dragging the scrollbars of overflow:auto/scroll boxes ────────────
    private DomElement? _overflowDragElement;
    private bool _overflowDragVertical;
    private float _overflowDragGrab;

    /// <summary>Track and thumb along one axis, matching
    /// Renderer.PaintOverflowScrollbars.</summary>
    private static (float Start, float Length, float Thumb, float Max) OverflowTrack(
        LayoutBox box, OverflowScrollMetrics metrics, bool vertical)
    {
        var viewport = box.PaddingRect;
        float length = vertical ? metrics.ViewportHeight : metrics.ViewportWidth;
        float content = vertical
            ? Math.Max(viewport.Height, metrics.ContentBottom - viewport.Top)
            : Math.Max(viewport.Width, metrics.ContentRight - viewport.Left);
        float thumb = Math.Max(8f, length * length / Math.Max(1f, content));
        return (vertical ? viewport.Top : viewport.Left, length, thumb,
            vertical ? metrics.MaxScrollY : metrics.MaxScrollX);
    }

    /// <summary>Page coordinates to the box's own, undoing outer box scrolls.</summary>
    private static (float X, float Y) ToBoxSpace(LayoutBox box, float x, float y)
    {
        for (var node = box.Parent; node != null; node = node.Parent)
        {
            x += node.ScrollOffsetX;
            y += node.ScrollOffsetY;
        }
        return (x, y);
    }

    private bool TryBeginOverflowScrollbarDrag(float x, float y)
    {
        const float size = 14f;
        if (_rootBox == null) return false;
        var target = HitTestElement(_rootBox, x, y);

        foreach (var box in _rootBox.Descendants().Reverse())
        {
            if (box.Element is not { } element ||
                element.TagName is "textarea" or "select" ||
                element.Style?.Overflow is not (OverflowValue.Scroll or OverflowValue.Auto) ||
                !ReferenceEquals(element.LayoutBox, box))
                continue;

            // Something else on top of the box keeps the click.
            DomNode? node = target;
            while (node != null && !ReferenceEquals(node, element)) node = node.Parent;
            if (node == null) continue;

            var metrics = box.GetOverflowScrollMetrics();
            var viewport = box.PaddingRect;
            var (px, py) = ToBoxSpace(box, x, y);
            bool vertical = metrics.HasVerticalScrollbar &&
                px >= viewport.Right - size && px <= viewport.Right &&
                py >= viewport.Top && py <= viewport.Top + metrics.ViewportHeight;
            bool horizontal = !vertical && metrics.HasHorizontalScrollbar &&
                py >= viewport.Bottom - size && py <= viewport.Bottom &&
                px >= viewport.Left && px <= viewport.Left + metrics.ViewportWidth;
            if (!vertical && !horizontal) continue;

            var track = OverflowTrack(box, metrics, vertical);
            float offset = vertical ? box.ScrollOffsetY : box.ScrollOffsetX;
            float thumbStart = track.Start + (track.Length - track.Thumb) *
                (track.Max <= 0f ? 0f : offset / track.Max);
            float position = vertical ? py : px;

            _overflowDragElement = element;
            _overflowDragVertical = vertical;
            // A click on the bare track jumps the thumb under the pointer.
            bool onThumb = position >= thumbStart && position <= thumbStart + track.Thumb;
            _overflowDragGrab = onThumb ? position - thumbStart : track.Thumb / 2f;
            Capture = true;
            if (!onThumb) UpdateOverflowScrollbarDrag(x, y);
            return true;
        }
        return false;
    }

    private void UpdateOverflowScrollbarDrag(float x, float y)
    {
        // Looked up each time: a reflow during the drag replaces the box.
        if (_overflowDragElement?.LayoutBox is not { } box) return;
        bool vertical = _overflowDragVertical;
        var track = OverflowTrack(box, box.GetOverflowScrollMetrics(), vertical);
        float travel = track.Length - track.Thumb;
        if (travel <= 0f || track.Max <= 0f) return;

        var (px, py) = ToBoxSpace(box, x, y);
        float next = Math.Clamp(
            ((vertical ? py : px) - track.Start - _overflowDragGrab) / travel * track.Max,
            0f, track.Max);
        if (Math.Abs(next - (vertical ? box.ScrollOffsetY : box.ScrollOffsetX)) < 0.01f) return;
        if (vertical) box.ScrollOffsetY = next;
        else box.ScrollOffsetX = next;

        InvalidateScrolledBox(box);
        Invalidate();
    }

    private bool TryScrollOverflowBox(
        LayoutBox root, float x, float y, int wheelDelta, bool horizontal)
    {
        using var timing = Retro96.DebugLog.Time("scroll-box");
        foreach (var box in GetWheelTargets(root).Scrollers)
        {
            if (!box.HitTest(x, y))
                continue;

            var metrics = box.GetOverflowScrollMetrics();
            float amount = wheelDelta / 120f * 40f;
            if (Math.Abs(amount) < 0.01f)
                amount = Math.Sign(wheelDelta) * 2f;

            if (horizontal && metrics.HasHorizontalScrollbar && metrics.MaxScrollX > 0f)
            {
                float next = Math.Clamp(box.ScrollOffsetX - amount, 0f, metrics.MaxScrollX);
                if (Math.Abs(next - box.ScrollOffsetX) < 0.01f) continue;
                box.ScrollOffsetX = next;
                InvalidateScrolledBox(box);
                return true;
            }
            if (!horizontal && metrics.HasVerticalScrollbar && metrics.MaxScrollY > 0f)
            {
                float next = Math.Clamp(box.ScrollOffsetY - amount, 0f, metrics.MaxScrollY);
                if (Math.Abs(next - box.ScrollOffsetY) < 0.01f) continue;
                box.ScrollOffsetY = next;
                InvalidateScrolledBox(box);
                return true;
            }
        }
        return false;
    }

    private bool TryScrollSelectionBox(float step)
    {
        for (var box = _pendingSelectionAnchor; box != null; box = box.Parent)
        {
            if (box.Element is not { Style.Overflow: OverflowValue.Scroll or OverflowValue.Auto } element ||
                !ReferenceEquals(element.LayoutBox, box))
                continue;

            float max = Math.Max(0f, box.GetOverflowScrollMetrics().MaxScrollY);
            float next = Math.Clamp(box.ScrollOffsetY + step, 0f, max);
            if (Math.Abs(next - box.ScrollOffsetY) < 0.01f) continue;

            box.ScrollOffsetY = next;
            InvalidateScrolledBox(box);
            return true;
        }
        return false;
    }

    private DomElement? FindOverflowScrollElementAtPoint(LayoutBox root, float x, float y)
    {
        foreach (var box in GetWheelTargets(root).Scrollers)
        {
            if (box.Element is not { Style: { } style } element ||
                !box.HitTest(x, y))
                continue;

            if (style.Overflow == OverflowValue.Scroll ||
                box.GetOverflowScrollMetrics() is
                    { HasVerticalScrollbar: true } or { HasHorizontalScrollbar: true })
                return element;
        }
        return null;
    }

    private bool OverflowBoxTakesWheel(LayoutBox root, float x, float y, bool horizontal)
    {
        if (Environment.TickCount64 - _lastPageWheelAt < PageWheelGestureGapMs)
            return false;

        foreach (var box in GetWheelTargets(root).Scrollers)
        {
            if (!box.HitTest(x, y)) continue;
            var metrics = box.GetOverflowScrollMetrics();
            if (horizontal
                    ? metrics.HasHorizontalScrollbar && metrics.MaxScrollX > 0f
                    : metrics.HasVerticalScrollbar && metrics.MaxScrollY > 0f)
                return true;
        }
        return false;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _scrollbarVisibilityDirty = true;
        UpdateScrollBars();
        Invalidate();

        if (_rootBox != null && _document != null)
        {
            _resizeReflowTimer.Stop();
            _resizeReflowTimer.Start();
        }
    }

    private void OnResizeReflowTick(object? sender, EventArgs e)
    {
        _resizeReflowTimer.Stop();
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return;
        // Reflow (and the page's onresize script) is engine work.
        RunOnEngine(RunResizeReflow);
    }

    private void RunResizeReflow()
    {
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return;

        // window_onresize: the page saw a viewport resize (checklist §8).
        try { FireVbsWindowEvent(_document, "onresize"); }
        catch { /* a resize handler must never break the reflow */ }

        ReflowDocumentToStableViewport();
        // The published frame now describes pre-reflow geometry.
        _framePublishedForCurrentLists = false;
        Invalidate();
    }

    private void RecenterScrollAxesIfContentFits()
    {
        var viewport = GetViewportSize();
        float zoom = Math.Max(0.25f, EffectiveZoom);
        var content = GetDocumentContentSize();
        float logicalViewportW = Math.Max(1f, viewport.Width / zoom);
        float logicalViewportH = Math.Max(1f, viewport.Height / zoom);
        const float epsilon = 0.75f;
        if (content.Width <= logicalViewportW + epsilon)
            _scrollOffset.X = 0f;
        if (content.Height <= logicalViewportH + epsilon)
            _scrollOffset.Y = 0f;
    }

    // Wheel messages arrive on the UI thread; the reflow belongs to the engine.
    private void ReflowForStaleScrollbars()
    {
        if (!_scrollbarVisibilityDirty || IsGestureZoomActive) return;
        RunOnEngine(() =>
        {
            // Ticks queued behind a slow batch find the work already done.
            if (_scrollbarVisibilityDirty && !IsGestureZoomActive)
                ReflowDocumentToStableViewport();
        });
    }

    /// <summary>
    /// Reflows the top-level document against all four scrollbar states and
    /// commits the least-reserved exact fixed point. A scrollbar changes the
    /// available width/height, which can change wrapping and therefore whether
    /// the other scrollbar is needed; probing the four states avoids the old
    /// one-frame V/H oscillation during repeated zoom operations.
    /// </summary>
    private bool ReflowDocumentToStableViewport(bool preserveGestureViewport = false, bool restyleDirtyOnly = false)
    {
        // Zoom and wheel reach here on the UI thread while the engine thread may
        // be installing the next page, so work on one document throughout.
        var document = _document;
        if (document == null || _fontCache == null || _imageCache == null || _resourceLoader == null)
            return false;

        if (preserveGestureViewport && IsGestureZoomActive &&
            _lastLayoutWidth > 0 && _lastLayoutHeight > 0)
        {
            LayoutBox gestureRoot;
            try
            {
                Engine.Css.StyleResolver.Resolve(document, _lastLayoutWidth);
                gestureRoot = LayoutEngineApi.BuildLayoutTree(
                    document, _lastLayoutWidth, _lastLayoutHeight);
            }
            catch (Exception ex)
            {
                Retro96.DebugLog.WriteException("Reflow page during gesture zoom", ex);
                return false;
            }

            float gestureKeepScrollX = _scrollOffset.X;
            float gestureKeepScrollY = _scrollOffset.Y;
            // The new page lays itself out; never pair it with these boxes.
            if (!ReferenceEquals(document, _document)) return true;
            ApplyRelayout(document, gestureRoot);
            UpdateScrollBars(scheduleReflow: false, recomputeVisibility: false);
            if (float.IsFinite(gestureKeepScrollX))
                _scrollOffset.X = Math.Max(0f, gestureKeepScrollX);
            if (float.IsFinite(gestureKeepScrollY))
                _scrollOffset.Y = Math.Max(0f, gestureKeepScrollY);
            ClampScrollOffsetToDocument();
            return true;
        }

        using var timing = Retro96.DebugLog.Time("reflow");
        float zoom = Math.Max(0.25f, _layoutZoom);
        var states = new (bool Vertical, bool Horizontal)[]
        {
            (_showVerticalScrollbar, _showHorizontalScrollbar),
            (false, false), (true, false), (false, true), (true, true)
        };

        LayoutBox? stableRoot = null;
        // The stable candidate's content bounds, without the viewport minimum.
        (float Width, float Height) stableContent = default;
        bool stableV = false, stableH = false;
        int stableWidth = 0, stableHeight = 0;
        int stableScore = int.MaxValue;
        bool stableIsLatest = false;

        var probeOrder = states.Distinct().ToList();
        for (int probe = 0; probe < probeOrder.Count; probe++)
        {
            var state = probeOrder[probe];
            var vp = GetLayoutViewportSizeForScrollbarState(state.Vertical, state.Horizontal, zoom);
            if (vp.Width <= 0 || vp.Height <= 0) continue;

            try
            {
                if (!restyleDirtyOnly || !Engine.Layout.IncrementalLayout.WillRestyleDirty(
                        document, vp.Width, vp.Height))
                {
                    using (Retro96.DebugLog.Time("reflow-style"))
                        Engine.Css.StyleResolver.Resolve(document, vp.Width);
                }
            }
            catch { /* keep the document's current computed styles */ }

            LayoutBox candidate;
            try
            {
                using (Retro96.DebugLog.Time("reflow-layout"))
                    candidate = LayoutEngineApi.BuildLayoutTree(document, vp.Width, vp.Height);
            }
            catch { continue; }
            stableIsLatest = false;

            (float Width, float Height) content;
            using (Retro96.DebugLog.Time("reflow-extent"))
                content = GetDocumentContentExtent(candidate, 0f, 0f);
            var extent = (Width: Math.Max(content.Width, vp.Width),
                          Height: Math.Max(content.Height, vp.Height));
            var expected = SolveScrollbarVisibility(
                extent.Width * zoom, extent.Height * zoom,
                ClientSize.Width, ClientSize.Height);

            int score = (state.Vertical ? 1 : 0) + (state.Horizontal ? 1 : 0);
            if (expected.Vertical != state.Vertical || expected.Horizontal != state.Horizontal)
            {
                // Every extra probe is a full rebuild (the viewport size
                // differs), so when the current state fails, try the one its
                // extent asks for before scanning the rest.
                if (probe == 0 && probeOrder.IndexOf(expected) is int at && at > 1)
                {
                    probeOrder.RemoveAt(at);
                    probeOrder.Insert(1, expected);
                }
                continue;
            }

            if (score < stableScore)
            {
                stableRoot = candidate;
                stableContent = content;
                stableV = state.Vertical;
                stableH = state.Horizontal;
                stableWidth = vp.Width;
                stableHeight = vp.Height;
                stableScore = score;
                stableIsLatest = true;
            }

            // The first state that holds is kept: the current one, then the
            // one it asked for, then the rest in rising score order.
            if (stableIsLatest)
                break;
        }

        LayoutBox? finalRoot = stableRoot;
        bool finalV = stableV, finalH = stableH;
        int finalWidth = stableWidth, finalHeight = stableHeight;

        if (finalRoot == null)
        {
            // If none of the four states is an exact fixed point, use the most
            // conservative state and rebuild it once. This is deterministic and
            // prevents the old V/H alternation from leaking into the next zoom.
            finalV = true;
            finalH = true;
            var vp = GetLayoutViewportSizeForScrollbarState(finalV, finalH, zoom);
            try { Engine.Css.StyleResolver.Resolve(document, vp.Width); } catch { }
            try { finalRoot = LayoutEngineApi.BuildLayoutTree(document, vp.Width, vp.Height); }
            catch { return false; }
            finalWidth = vp.Width;
            finalHeight = vp.Height;
        }
        if (finalRoot == null)
            return false;

        // Rebuilding is only needed if a later probe overwrote the DOM's styles
        // and layout boxes after the chosen candidate was built.
        if (!stableIsLatest)
        {
            // The candidate was built with the selected viewport width. Re-resolve
            // and rebuild once so the document's computed styles and the committed
            // layout tree are guaranteed to describe the same viewport. Without this
            // final synchronization, a multi-state probe could leave the DOM's style
            // cache at the last probe width while painting the earlier centered tree.
            try { Engine.Css.StyleResolver.Resolve(document, finalWidth); } catch { }
            try
            {
                finalRoot = LayoutEngineApi.BuildLayoutTree(document, finalWidth, finalHeight);
            }
            catch { return false; }
        }

        // Preserve the current document position across interaction-only
        // reflows. Re-centering immediately after ApplyRelayout could zero the
        // Y offset when an intermediate measurement said the page fit, which is
        // what made Find + moving back onto the page appear to snap to the top.
        if (!ReferenceEquals(document, _document)) return true;

        float keepScrollX = _scrollOffset.X;
        float keepScrollY = _scrollOffset.Y;

        _showVerticalScrollbar = finalV;
        _showHorizontalScrollbar = finalH;
        _lastLayoutWidth = finalWidth;
        _lastLayoutHeight = finalHeight;
        using (Retro96.DebugLog.Time("reflow-apply"))
            ApplyRelayout(document, finalRoot);
        // Same tree the probe measured, so don't walk it again. A rebuilt
        // one has to be measured fresh.
        if (ReferenceEquals(finalRoot, stableRoot))
        {
            _documentContentExtent = new SizeF(stableContent.Width, stableContent.Height);
            _documentContentExtentDirty = false;
        }
        using (Retro96.DebugLog.Time("reflow-scrollbars"))
            UpdateScrollBars(scheduleReflow: false, recomputeVisibility: false);
        if (float.IsFinite(keepScrollX)) _scrollOffset.X = Math.Max(0f, keepScrollX);
        if (float.IsFinite(keepScrollY)) _scrollOffset.Y = Math.Max(0f, keepScrollY);
        ClampScrollOffsetToDocument();
        _scrollbarVisibilityDirty = false;
        return true;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Keyboard
    // ─────────────────────────────────────────────────────────────────────

    private void OnDevToolsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F12)
        {
            if (_rootBox != null)
                LayoutDebug.DumpToDebugOutput(_rootBox);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F11)
        {
            _showBoxOutlines = !_showBoxOutlines;
            RequestRerender();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Tab)
        {
            // FIX: Shift+Tab cycled FORWARD too — now it cycles backwards,
            // and disabled controls are skipped. Focus order walks the box
            // tree: engine work.
            bool backwards = e.Shift;
            RunOnEngine(() => MoveFocusToNextControl(backwards ? -1 : 1));
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter && _focusedInput != null)
        {
            // Key events go to the page's interpreter and the field text
            // lives in the DOM: engine work. The key is claimed now; the
            // insertion/submit runs engine-side (script cancellation is
            // honored there — a page returning false just cancels the DOM
            // default, it cannot resurrect the keystroke).
            var focused = _focusedInput;
            RunOnEngine(() => RunFieldEnterKey(focused));
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.Enter &&
                 FindFocusedDocument() is
                 { Document: { } focusedDocument, Element: { } focusedElement } focused &&
                 !ReferenceEquals(focusedElement, _focusedInput))
        {
            HandleElementClick(focusedElement, focusedDocument, focused.Interpreter,
                0, 0, focused.Frame != null, focused.Frame);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
        else if (_focusedInput != null && IsEditableField(_focusedInput) &&
                 (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down
                                  or Keys.Home or Keys.End
                                  or Keys.Delete ||
                  (e.KeyCode == Keys.A && e.Control) ||
                  (e.KeyCode == Keys.V && e.Control) ||
                  (e.KeyCode == Keys.X && e.Control)))
        {
            // FIX: Up/Down scrolled the PAGE while a textarea was focused,
            // and Home/End jumped to the text edges instead of the line edges.
            HandleFieldKey(e);
        }
        else if (e.KeyCode == Keys.A && e.Control)
        {
            SelectAllText();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.C && e.Control)
        {
            CopySelectionToClipboard();
            e.Handled = true;
        }
        else if (_focusedInput == null && !_selecting &&
                 (e.KeyCode is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown))
        {
            int vh = Math.Max(40, ClientSize.Height);
            int dy = e.KeyCode switch
            {
                Keys.Up => -40,
                Keys.Down => 40,
                Keys.PageUp => -vh,
                Keys.PageDown => vh,
                _ => 0
            };
            ScrollBy(0, dy);
            e.Handled = true;
        }
    }

    private void HandleFieldKey(KeyEventArgs e)
    {
        var el = _focusedInput;
        if (el == null || !IsEditableField(el)) return;

        string text = GetFieldText(el);
        int len = text.Length;
        bool isTextarea = el.TagName == "textarea";

        // JS can rewrite the value mid-edit — never let the caret run off the ends.
        _fieldCaret = Math.Clamp(_fieldCaret, 0, len);
        _fieldSelAnchor = Math.Clamp(_fieldSelAnchor, 0, len);

        // Ctrl+A and other caret/selection commands do not change layout.
        // Re-rendering the whole document for those commands was enough to
        // re-run table/form layout while a password selection overlay was
        // active, producing page-wide position/size jumps. Only value edits
        // need a new document bitmap.
        bool valueChanges = e.KeyCode is Keys.Delete or Keys.V or Keys.X;

        float scrollBefore = _fieldScrollX;
        switch (e.KeyCode)
        {
            case Keys.Left:
                // FIX: Ctrl+Left/Right word jumps were missing.
                _fieldCaret = e.Control ? PrevWordStart(text, _fieldCaret) : Math.Max(0, _fieldCaret - 1);
                if (!e.Shift) _fieldSelAnchor = _fieldCaret;
                break;
            case Keys.Right:
                _fieldCaret = e.Control ? NextWordEnd(text, _fieldCaret) : Math.Min(len, _fieldCaret + 1);
                if (!e.Shift) _fieldSelAnchor = _fieldCaret;
                break;
            case Keys.Up:
                if (isTextarea) MoveTextareaCaret(-1, e.Shift);
                else { _fieldCaret = 0; if (!e.Shift) _fieldSelAnchor = 0; }
                break;
            case Keys.Down:
                if (isTextarea) MoveTextareaCaret(1, e.Shift);
                else { _fieldCaret = len; if (!e.Shift) _fieldSelAnchor = len; }
                break;
            case Keys.Home:
                _fieldCaret = !isTextarea ? 0
                    : e.Control ? 0 : TextareaLineEdge(el, text, start: true);
                if (!e.Shift) _fieldSelAnchor = _fieldCaret;
                break;
            case Keys.End:
                _fieldCaret = !isTextarea ? len
                    : e.Control ? len : TextareaLineEdge(el, text, start: false);
                if (!e.Shift) _fieldSelAnchor = _fieldCaret;
                break;
            case Keys.Delete:
                if (_fieldSelAnchor != _fieldCaret) DeleteFieldSelection();
                else if (_fieldCaret < len)
                {
                    SetFieldText(el, text.Remove(_fieldCaret, 1));
                    _fieldSelAnchor = _fieldCaret;
                }
                break;
            case Keys.A:
                _fieldSelAnchor = 0;
                _fieldCaret = len;
                break;
            case Keys.V:
                try
                {
                    string? clip = Clipboard.GetText();
                    if (!string.IsNullOrEmpty(clip))
                    {
                        // FIX: pasting multi-line clipboard text into a
                        // single-line <input> injected raw newlines.
                        string cleaned = clip.Replace("\r\n", "\n").Replace('\r', '\n');
                        if (!isTextarea) cleaned = cleaned.Replace("\n", "");
                        FieldInsertText(cleaned);
                    }
                }
                catch { }
                break;
            case Keys.X:
                // FIX: with no selection this used to COPY the whole field
                // and leave it intact — i.e. "Ctrl+X = Ctrl+C of everything".
                CopyFieldSelectionToClipboard();
                DeleteFieldSelection();
                break;
        }

        EnsureFocusedCaretVisible();
        // A scrolled input is baked into the page picture, so it needs
        // re-recording even when only the caret moved.
        if (valueChanges || (!isTextarea && _fieldScrollX != scrollBefore))
            RepaintFocusedField();
        else
            Invalidate();
        // Stop WinForms from delivering a second KeyPress for the command key.
        // In particular Ctrl+A must never fall through into the character path.
        e.SuppressKeyPress = true;
        e.Handled = true;
    }

    /// <summary>Engine-side Enter handling for a focused field: fires
    /// onkeydown/onkeypress (cancelable), inserts the newline, or submits
    /// the enclosing form. Runs inside an engine batch.</summary>
    private void RunFieldEnterKey(DomElement? focused)
    {
        if (focused == null || !ReferenceEquals(focused, _focusedInput)) return;
        var js = _focusedInputFrame?.Interpreter ?? _jsInterpreter;
        var evt = js?.CreateKeyEvent("Enter", 13);
        var down = js?.FireEvent(focused, "onkeydown", evt);
        var press = js?.FireEvent(focused, "onkeypress", evt);
        bool cancelled =
            (down is JsValue { Type: JsType.Boolean } downB && !downB.ToBoolean()) ||
            (press is JsValue { Type: JsType.Boolean } pressB && !pressB.ToBoolean());
        if (focused.TagName == "textarea")
        {
            if (!cancelled)
                FieldInsertText("\n");
            return;
        }
        if (!IsEditableField(focused)) return;
        var form = FindEnclosingForm(focused);
        if (!cancelled && form != null)
            SubmitForm(form, null);
    }

    private void OnEmbeddedKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode is Keys.F11 or Keys.F12) return;
        if (_focusedInput != null) return;
        if (_focusedEmbeddedElement == null) return;
        SendEmbeddedInput(_focusedEmbeddedElement, new EmbeddedInputEvent(
            EmbeddedInputEventKind.KeyDown, KeyCode: (int)e.KeyCode, Shift: e.Shift,
            Control: e.Control, Alt: e.Alt, Meta: e.KeyData.HasFlag(Keys.LWin) || e.KeyData.HasFlag(Keys.RWin)));
    }

    private void OnEmbeddedKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode is Keys.F11 or Keys.F12) return;
        if (_focusedInput != null) return;
        if (_focusedEmbeddedElement == null) return;
        SendEmbeddedInput(_focusedEmbeddedElement, new EmbeddedInputEvent(
            EmbeddedInputEventKind.KeyUp, KeyCode: (int)e.KeyCode, Shift: e.Shift,
            Control: e.Control, Alt: e.Alt, Meta: e.KeyData.HasFlag(Keys.LWin) || e.KeyData.HasFlag(Keys.RWin)));
    }

    private void OnCanvasKeyUp(object? sender, KeyEventArgs e)
    {
        var element = _focusedInput;
        if (element == null) return;

        var js = _focusedInputFrame?.Interpreter ?? _jsInterpreter;
        if (js == null) return;

        try
        {
            js.FireEvent(element, "onkeyup",
                js.CreateKeyEvent(e.KeyCode.ToString(), (int)e.KeyCode));
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("Textarea/input keyup handler", ex);
        }
    }

    private void OnCanvasKeyPress(object? sender, KeyPressEventArgs e)
    {
        if (_focusedEmbeddedElement != null && _focusedInput == null)
        {
            SendEmbeddedInput(_focusedEmbeddedElement, new EmbeddedInputEvent(
                EmbeddedInputEventKind.TextInput, Text: e.KeyChar.ToString()));
            return;
        }
        var elem = _focusedInput;
        if (elem == null || !IsEditableField(elem)) return;

        // KeyDown owns Ctrl+A/C/V/X and Enter. WinForms can still emit the
        // corresponding C0 control character through KeyPress; sending that
        // into the text-edit path scheduled a whole document rerender during
        // password select-all, allowing unrelated table/layout state to jump.
        // Backspace is the one control character that is real editing input.
        if ((e.KeyChar < ' ' && e.KeyChar != '\b') || e.KeyChar == '\x7f')
        {
            e.Handled = true;
            return;
        }

        // FIX: plain typing never fired onkeydown/onkeypress on the field,
        // so key-capture scripts (and "return false" input filters) were dead.
        var js = _focusedInputFrame?.Interpreter ?? _jsInterpreter;
        if (js != null)
        {
            try
            {
                var evt = js.CreateKeyEvent(e.KeyChar.ToString(), e.KeyChar);
                var down = js.FireEvent(elem, "onkeydown", evt);
                var press = js.FireEvent(elem, "onkeypress", evt);
                if ((down is { Type: JsType.Boolean } && !down.ToBoolean()) ||
                    (press is { Type: JsType.Boolean } && !press.ToBoolean()))
                {
                    e.Handled = true;
                    return;
                }
            }
            catch { /* a script error must not eat the keystroke */ }
        }

        if (e.KeyChar == '\b')
        {
            if (_fieldSelAnchor != _fieldCaret) DeleteFieldSelection();
            else
            {
                var text = GetFieldText(elem);
                // FIX: if JS shrank the value mid-edit, the caret could sit
                // past the end and text.Remove() threw ArgumentOutOfRange.
                _fieldCaret = Math.Clamp(_fieldCaret, 0, text.Length);
                if (_fieldCaret > 0)
                {
                    SetFieldText(elem, text.Remove(_fieldCaret - 1, 1));
                    _fieldCaret--;
                    _fieldSelAnchor = _fieldCaret;
                }
            }
        }
        else if (e.KeyChar >= ' ' && e.KeyChar != '\x7F')
        {
            FieldInsertText(e.KeyChar.ToString());
        }

        EnsureFocusedCaretVisible();
        RepaintFocusedField();
        e.Handled = true;
    }

    // An edit changes only what the control shows, so re-recording the whole
    // page for each key is wasted work.
    private void RepaintFocusedField()
    {
        var el = _focusedInput;
        var frame = _focusedInputFrame;
        var doc = frame?.Document ?? _document;
        if (el == null || doc == null)
        {
            RequestRerender();
            return;
        }
        RunOnEngine(() =>
        {
            if (frame == null && TryPatchFieldIntoPage(el))
            {
                InvalidateFromBatch();
                return;
            }
            if (!TryRepaintChangedAreas(doc, new Dictionary<DomElement, int>(), [el]))
            {
                RerenderOnEngine();
                return;
            }
            // A frame-only repaint leaves the root list intact, so nothing
            // else would trigger a republish.
            if (frame != null) _framePublishedForCurrentLists = false;
            InvalidateFromBatch();
        });
    }

    // The page picture as it was before the last patch, and the patched one.
    // Patching always starts from the former, so pictures never nest deeper.
    private SKPicture? _fieldBasePicture;
    private SKPicture? _fieldPatchedPicture;

    /// <summary>Paints one field over the existing page picture instead of
    /// re-recording the page. Declines where painting the box on top would not
    /// match a real recording.</summary>
    private bool TryPatchFieldIntoPage(DomElement el)
    {
        if (_displayListsDirty || _rootDisplayList == null || _rootBox == null ||
            _document == null || _fontCache == null || _imageCache == null ||
            GetRootCompositor() is not { } compositor || _compositorRenderer == null)
            return false;

        var box = FindBoxForElement(_rootBox, el);
        if (box == null || Renderer.HasFixedPositionedAncestor(box))
            return false;
        for (var ancestor = box; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor.ScrollOffsetX != 0f || ancestor.ScrollOffsetY != 0f ||
                ancestor.Element is { } owner &&
                (owner.IsCompositedLayer || owner.TagName is "marquee" or "blink"))
                return false;

        var area = box.BorderRect;
        float bleed = 8f + (el.Style?.OutlineWidth ?? 0f);
        area.Inflate(bleed, bleed);

        bool alreadyPatched = ReferenceEquals(_rootDisplayList, _fieldPatchedPicture);
        var basePicture = alreadyPatched ? _fieldBasePicture! : _rootDisplayList;

        Renderer.CrispRects = EffectiveZoom >= 1f;
        Renderer.DeviceScale = EffectiveZoom;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(SKRect.Create(0f, 0f,
            _rootDisplayListSize.Width, _rootDisplayListSize.Height), useRTree: true);
        canvas.DrawPicture(basePicture);
        _compositorRenderer.RecordParticipantChunk(canvas, box, _document,
            _fontCache, _imageCache, _lastHoveredElement, _blinkVisible,
            _keyboardFocusOutlineVisible && _keyboardFocusFrame == null
                ? _document.FocusedElement : null);
        var patched = recorder.EndRecording();

        if (alreadyPatched)
            _rootDisplayList.Dispose();
        else
        {
            _fieldBasePicture?.Dispose();
            _fieldBasePicture = basePicture;
        }
        _rootDisplayList = _fieldPatchedPicture = patched;

        // The compositor's chunks still hold the old value.
        compositor.MarkContentStale(new[] { area });
        DiscardRootTiles(new[] { area });
        return true;
    }

    // ── Field text helpers ────────────────────────────────────────────────

    private static string GetFieldText(DomElement el) =>
        el.TagName == "textarea" ? (el.InnerText ?? "") : (el.GetAttr("value") ?? "");

    private static void SetFieldText(DomElement el, string text)
    {
        if (el.TagName == "textarea") SetTextareaText(el, text);
        else el.SetAttr("value", text);
    }

    private void FieldInsertText(string s)
    {
        var el = _focusedInput;
        if (el == null) return;
        if (_fieldSelAnchor != _fieldCaret) DeleteFieldSelection();
        var text = GetFieldText(el);
        int pos = Math.Clamp(_fieldCaret, 0, text.Length);
        int limit = el.GetAttrInt("maxlength", el.TagName == "textarea" ? 4096 : int.MaxValue);
        int available = Math.Max(0, limit - text.Length);
        if (available == 0) return;
        if (s.Length > available) s = s[..available];
        if (s.Length == 0) return;
        SetFieldText(el, text.Insert(pos, s));
        _fieldCaret = _fieldSelAnchor = pos + s.Length;
        EnsureFocusedCaretVisible();
    }

    private void DeleteFieldSelection()
    {
        var el = _focusedInput;
        if (el == null) return;
        var text = GetFieldText(el);
        int s = Math.Clamp(Math.Min(_fieldSelAnchor, _fieldCaret), 0, text.Length);
        int e2 = Math.Clamp(Math.Max(_fieldSelAnchor, _fieldCaret), 0, text.Length);
        if (s == e2) return;
        SetFieldText(el, text.Remove(s, e2 - s));
        _fieldCaret = _fieldSelAnchor = s;
        EnsureFocusedCaretVisible();
    }

    private void CopyFieldSelectionToClipboard()
    {
        var el = _focusedInput;
        if (el == null || IsPasswordField(el)) return;
        try
        {
            int s = Math.Min(_fieldSelAnchor, _fieldCaret);
            int e2 = Math.Max(_fieldSelAnchor, _fieldCaret);
            if (s == e2) return;   // nothing selected — copy nothing
            var text = GetFieldText(el);
            string slice = text[Math.Clamp(s, 0, text.Length)..Math.Clamp(e2, 0, text.Length)];
            if (slice.Length > 0) Clipboard.SetText(slice);
        }
        catch { }
    }

    private Graphics? _measureGfx;
    private Graphics MeasureGraphics
    {
        get
        {
            if (_measureGfx == null)
            {
                _measureGfx = Graphics.CreateMeasurementContext();
                _measureGfx.TextRenderingHint = Retro96.Drawing.TextRenderingHint.ClearTypeGridFit;
            }
            return _measureGfx;
        }
    }

    /// <summary>Font the field text is drawn with (single-line inputs and textareas).</summary>
    private Font? ResolveFieldFont(DomElement el)
    {
        if (_fontCache == null) return null;
        var style = el.Style;
        bool bold = style?.FontWeight >= FontWeightValue.Bold;
        bool italic = style?.FontStyle == FontStyleValue.Italic;

        return _fontCache.Resolve(
            style?.FontFamily is { Count: > 0 } fam ? fam : new List<string> { "Times New Roman", "serif" },
            style?.FontSize > 0f ? style.FontSize : 16f,
            bold, italic);
    }

    private static TextAlign GetFieldTextAlign(DomElement el)
    {
        // Keep the live editing overlay on the exact same alignment contract
        // as Renderer.PaintTextControl. The overlay used to hard-code
        // StringAlignment.Near, so a centered <input> rendered correctly until
        // focus/selection caused the live overlay to replace it with a
        // left-aligned copy.
        return el.Style?.OwnTextAlign == true ? el.Style.TextAlign : TextAlign.Left;
    }

    private static float GetSingleLineFieldTextWidth(
        Graphics g, string text, Font font, StringFormat fmt, bool password, float passwordAdvance)
    {
        return password
            ? text.Length * passwordAdvance
            : g.MeasureString(text, font, int.MaxValue, fmt).Width;
    }

    private static float GetSingleLineFieldAlignmentOffset(
        float visibleWidth, float textWidth, TextAlign align)
    {
        // Legacy single-line controls do not wrap. While the value fits, honor
        // text-align exactly; once it overflows, the field's horizontal scroll
        // position controls the origin instead of centering a clipped run.
        if (textWidth >= visibleWidth - 0.01f) return 0f;
        float remaining = Math.Max(0f, visibleWidth - textWidth);
        return align switch
        {
            TextAlign.Center => remaining * 0.5f,
            TextAlign.Right => remaining,
            _ => 0f
        };
    }

    private static StringFormat NewFieldFormat(bool noWrap)
    {
        var f = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = (noWrap ? StringFormatFlags.NoWrap : 0)
                        | StringFormatFlags.MeasureTrailingSpaces,
            Trimming = StringTrimming.None,
            LineAlignment = StringAlignment.Near,
            Alignment = StringAlignment.Near
        };
        return f;
    }

    /// <summary>
    /// Break textarea text into visual lines.  Shared by the overlay painter and
    /// click-to-caret so drawing and hit-testing can never disagree.
    /// </summary>
    private static List<(int Start, int End)> BreakTextareaLines(
        Graphics g, string text, Font font, float wrapWidth, bool wrapOff)
        => Engine.Render.TextareaOverlay.BreakLines(g, text, font, wrapWidth, wrapOff);

    // ── Textarea geometry (cached) ───────────────────────────────────────

    private sealed class TextareaGeometry
    {
        public required LayoutBox Box;
        public required Font Font;
        public required string Text;
        public required List<(int Start, int End)> Lines;
        public required float TextWidth;
        public required float TextViewportWidth;
        public required bool NeedsVerticalScrollbar;
        public required bool NeedsHorizontalScrollbar;
        public required int VisibleLines;
    }

    private TextareaGeometry? GetTextareaGeometry(DomElement el, LayoutBox? box = null, FrameView? frameView = null)
    {
        LayoutBox? root = frameView?.RootBox ?? _rootBox;
        if (root == null) return null;
        box ??= FindBoxForElement(root, el);
        var font = ResolveFieldFont(el);
        if (box == null || font == null) return null;
        string text = GetFieldText(el);
        bool wrapOff = el.GetAttrOrDefault("wrap", "").Trim()
            .Equals("off", StringComparison.OrdinalIgnoreCase);
        var layout = TextareaOverlay.CalculateLayout(MeasureGraphics, text, font,
            box.ContentRect.Width, box.ContentRect.Height, wrapOff);
        return new TextareaGeometry
        {
            Box = box, Font = font, Text = text, Lines = layout.Lines,
            TextWidth = layout.TextWidth, TextViewportWidth = layout.TextViewportWidth,
            NeedsVerticalScrollbar = layout.NeedsVerticalScrollbar,
            NeedsHorizontalScrollbar = layout.NeedsHorizontalScrollbar,
            VisibleLines = layout.VisibleLines
        };
    }

    private List<(int Start, int End)> GetTextareaLines(DomElement el, LayoutBox box,
                                                        string text, Font font)
    {
        bool wrapOff = el.GetAttrOrDefault("wrap", "").Trim()
            .Equals("off", StringComparison.OrdinalIgnoreCase);
        float width = Math.Max(1f, box.ContentRect.Width - 6);

        // PERF: the caret blink repainted (and re-broke lines) twice a
        // second and every drag-move re-broke them — now cached per
        // (text, font, width, wrap).
        if (_taCacheLines != null && _taCacheText == text &&
            ReferenceEquals(_taCacheFont, font) &&
            _taCacheWidth == width && _taCacheWrapOff == wrapOff)
            return _taCacheLines;

        var layout = TextareaOverlay.CalculateLayout(MeasureGraphics, text, font,
            box.ContentRect.Width, box.ContentRect.Height, wrapOff);
        var lines = layout.Lines;
        _taCacheText = text;
        _taCacheFont = font;
        _taCacheWidth = width;
        _taCacheWrapOff = wrapOff;
        _taCacheLines = lines;
        return lines;
    }

    /// <summary>
    /// Which visual line a caret index sits on.  A caret at a wrap boundary
    /// belongs to the START of the next line; a caret at a hard newline
    /// belongs to the end of its own line.
    /// </summary>
    private static int CaretLineIndex(List<(int Start, int End)> lines, int caret)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var (ls, le) = lines[i];
            bool lastLine = i == lines.Count - 1;
            if (caret >= ls && (caret < le || lastLine ||
                (caret == le && i + 1 < lines.Count && lines[i + 1].Start != le)))
                return i;
        }
        return Math.Max(0, lines.Count - 1);
    }

    private int EnsureTextareaScrollLine(List<(int Start, int End)> lines,
                                         float lineHeight, float faceHeight,
                                         int caret)
    {
        int visibleLines = Math.Max(1, (int)Math.Floor((faceHeight - 4) / lineHeight));
        int maxLine = Math.Max(0, lines.Count - visibleLines);
        int caretLine = CaretLineIndex(lines, Math.Clamp(caret, 0,
            lines.Count == 0 ? 0 : lines[^1].End));
        if (caretLine < _textareaScrollLine)
            _textareaScrollLine = caretLine;
        else if (caretLine >= _textareaScrollLine + visibleLines)
            _textareaScrollLine = caretLine - visibleLines + 1;
        _textareaScrollLine = Math.Clamp(_textareaScrollLine, 0, maxLine);
        PersistFocusedTextareaScrollState();
        return _textareaScrollLine;
    }

    private void EnsureFocusedCaretVisible()
    {
        var el = _focusedInput;
        if (el == null || !IsEditableField(el)) return;
        if (el.TagName != "textarea")
        {
            var root = _focusedInputFrame?.RootBox ?? _rootBox;
            var box = root == null ? null : FindBoxForElement(root, el);
            var font = ResolveFieldFont(el);
            if (box == null || font == null) return;
            bool password = IsPasswordField(el);
            string text = GetFieldText(el);
            if (password) text = new string('*', text.Length);
            EnsureSingleLineCaretVisible(MeasureGraphics, text, font,
                IntersectRect(box.ContentRect, box.BorderRect), _fieldCaret, password);
            return;
        }
        var geo = GetTextareaGeometry(el, frameView: _focusedInputFrame);
        if (geo == null) return;
        EnsureTextareaScrollLine(geo.Lines, geo.Font.GetHeight(MeasureGraphics),
            geo.Box.ContentRect.Height, _fieldCaret);
    }

    /// <summary>
    /// Caret index inside [start,end) whose x-edge is closest to relX.
    /// PERF: prefix widths are non-decreasing, so a binary search replaces
    /// the old linear scan — which was O(n²) MeasureString calls on every
    /// drag-move for long lines.
    /// </summary>
    private int NearestCaretIndex(string text, Font font, StringFormat fmt,
                                  int start, int end, float relX)
    {
        if (relX <= 0f || end <= start) return start;
        var g = MeasureGraphics;

        float Width(int i) => g.MeasureString(text[start..i], font, int.MaxValue, fmt).Width;

        int lo = start, hi = end;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Width(mid) < relX) lo = mid + 1; else hi = mid;
        }
        if (lo > start)
        {
            float prev = Width(lo - 1), cur = Width(lo);
            if (Math.Abs(prev - relX) <= Math.Abs(cur - relX)) lo -= 1;
        }
        return Math.Clamp(lo, start, end);
    }

    private int FieldCaretFromPoint(DomElement el, LayoutBox box, float docX, float docY, FrameView? frameView = null)
    {
        string text = GetFieldText(el);
        if (text.Length == 0) return 0;

        var font = ResolveFieldFont(el);
        if (font == null) return text.Length;

        using var fmt = NewFieldFormat(noWrap: true);
        var face = box.ContentRect;

        if (el.TagName == "textarea")
        {
            var geo = GetTextareaGeometry(el, box, frameView);
            if (geo == null || geo.Lines.Count == 0) return text.Length;
            float lineH = font.GetHeight(MeasureGraphics);
            int li = Math.Clamp(_textareaScrollLine +
                (int)Math.Floor((docY - (face.Y + 2)) / lineH),
                0, geo.Lines.Count - 1);
            var (ls, le) = geo.Lines[li];
            float textareaScrollX = ReferenceEquals(el, _focusedInput)
                ? _fieldScrollX
                : (_textareaScrollXs.TryGetValue(el, out var storedTextareaX) ? storedTextareaX : 0f);
            return NearestCaretIndex(geo.Text, font, fmt, ls, le,
                docX - (face.X + 3) + textareaScrollX);
        }

        bool password = el.GetAttrOrDefault("type", "text").Trim().Equals("password", StringComparison.OrdinalIgnoreCase);
        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float viewportScrollX = ReferenceEquals(el, _focusedInput)
            ? _fieldScrollX
            : (_fieldFindScrollXs.TryGetValue(el, out var storedFieldX) ? storedFieldX : 0f);
        if (password)
        {
            float advance = GetPasswordGlyphAdvance(MeasureGraphics, font, fmt);
            float passwordTextWidth = text.Length * advance;
            float passwordAlignOffset = GetSingleLineFieldAlignmentOffset(
                visibleWidth, passwordTextWidth, GetFieldTextAlign(el));
            float relX = docX - (face.X + 3 + passwordAlignOffset) + viewportScrollX;
            if (relX <= 0f) return 0;
            int index = (int)Math.Floor((relX / Math.Max(advance, 1f)) + 0.5f);
            return Math.Clamp(index, 0, text.Length);
        }
        float textWidth = MeasureGraphics.MeasureString(text, font, int.MaxValue, fmt).Width;
        if (textWidth > visibleWidth && docX >= face.Right - 6f)
            return text.Length;
        float alignOffset = GetSingleLineFieldAlignmentOffset(
            visibleWidth, textWidth, GetFieldTextAlign(el));
        return NearestCaretIndex(text, font, fmt, 0, text.Length,
            docX - (face.X + 3 + alignOffset) + viewportScrollX);
    }

    private static float GetPasswordGlyphAdvance(Graphics g, Font font, StringFormat fmt)
        => PasswordMaskLayout.GetAdvance(g, font);

    private float EnsureSingleLineCaretVisible(Graphics g, string text, Font font,
                                                RectangleF face, int caret, bool password = false)
    {
        using var fmt = NewFieldFormat(noWrap: true);
        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float advance = password ? GetPasswordGlyphAdvance(g, font, fmt) : 0f;
        float caretX = password
            ? Math.Clamp(caret, 0, text.Length) * advance
            : caret <= 0 ? 0f
            : g.MeasureString(text[..Math.Min(caret, text.Length)], font,
                              int.MaxValue, fmt).Width;
        float totalWidth = password
            ? text.Length * advance
            : g.MeasureString(text, font, int.MaxValue, fmt).Width;
        float maxScroll = Math.Max(0f, totalWidth - visibleWidth);
        if (caretX - _fieldScrollX > visibleWidth)
            _fieldScrollX = caretX - visibleWidth;
        else if (caretX - _fieldScrollX < 0f)
            _fieldScrollX = caretX;
        _fieldScrollX = Math.Clamp(_fieldScrollX, 0f, maxScroll);
        return _fieldScrollX;
    }

    private static int PrevWordStart(string text, int i)
    {
        i = Math.Clamp(i, 0, text.Length);
        while (i > 0 && char.IsWhiteSpace(text[i - 1])) i--;
        while (i > 0 && !char.IsWhiteSpace(text[i - 1])) i--;
        return i;
    }

    private static int NextWordEnd(string text, int i)
    {
        int n = text.Length;
        i = Math.Clamp(i, 0, n);
        while (i < n && char.IsWhiteSpace(text[i])) i++;
        while (i < n && !char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    private int TextareaLineEdge(DomElement el, string text, bool start)
    {
        var geo = GetTextareaGeometry(el, frameView: _focusedInputFrame);
        if (geo == null || geo.Lines.Count == 0)
            return start ? 0 : text.Length;
        int li = CaretLineIndex(geo.Lines, Math.Clamp(_fieldCaret, 0, text.Length));
        return start ? geo.Lines[li].Start : geo.Lines[li].End;
    }

    private void MoveTextareaCaret(int lineDelta, bool extend)
    {
        var el = _focusedInput;
        if (el == null) return;
        var geo = GetTextareaGeometry(el, frameView: _focusedInputFrame);
        if (geo == null || geo.Lines.Count == 0) return;

        int caret = Math.Clamp(_fieldCaret, 0, geo.Text.Length);
        int li = CaretLineIndex(geo.Lines, caret);
        int target = Math.Clamp(li + lineDelta, 0, geo.Lines.Count - 1);
        if (target == li) return;

        using var fmt = NewFieldFormat(noWrap: true);
        var g = MeasureGraphics;
        var (cs, _) = geo.Lines[li];
        float colX = caret > cs
            ? g.MeasureString(geo.Text[cs..caret], geo.Font, int.MaxValue, fmt).Width
            : 0f;
        var (ts, te) = geo.Lines[target];
        _fieldCaret = NearestCaretIndex(geo.Text, geo.Font, fmt, ts, te, colX);
        if (!extend) _fieldSelAnchor = _fieldCaret;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Focus plumbing (onfocus / onblur / onchange)
    // ─────────────────────────────────────────────────────────────────────

    private static bool IsEditableField(DomElement? el)
    {
        if (el == null) return false;
        if (el.TagName == "textarea") return true;
        if (el.TagName != "input") return false;
        return el.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant()
            is "text" or "password";
    }

    private bool TryGetEditableFieldAtPoint(float x, float y,
                                            out DomElement? field,
                                            out LayoutBox? fieldBox,
                                            out FrameView? frameView,
                                            out FrameHit frameHit)
    {
        field = null;
        fieldBox = null;
        frameView = null;
        frameHit = default;

        if (_rootBox != null)
        {
            var deepest = HitTestDeepestBox(_rootBox, x, y);
            var rootElement = deepest?.Element;
            if (IsEditableField(rootElement))
            {
                field = rootElement;
                fieldBox = FindBoxForElement(_rootBox, rootElement!) ?? deepest;
                return fieldBox != null;
            }
        }

        if (TryHitFrame(x, y, out frameHit))
        {
            var deepest = HitTestDeepestBox(frameHit.View.RootBox, frameHit.LocalX, frameHit.LocalY);
            var frameElement = deepest?.Element;
            if (IsEditableField(frameElement))
            {
                field = frameElement;
                fieldBox = FindBoxForElement(frameHit.View.RootBox, frameElement!) ?? deepest;
                frameView = frameHit.View;
                return fieldBox != null;
            }
        }

        return false;
    }

    private bool TryGetFieldBox(DomElement field, FrameView? frameView, out LayoutBox? box)
    {
        var root = frameView?.RootBox ?? _rootBox;
        box = root == null ? null : FindBoxForElement(root, field);
        return box != null;
    }

    private float GetSingleLineFieldMaxScroll(DomElement el, LayoutBox box)
    {
        var font = ResolveFieldFont(el);
        if (font == null) return 0f;
        string text = GetFieldText(el);
        if (el.GetAttrOrDefault("type", "text").Trim().Equals("password", StringComparison.OrdinalIgnoreCase))
            text = new string('*', text.Length);
        using var fmt = NewFieldFormat(noWrap: true);
        bool password = el.GetAttrOrDefault("type", "text").Trim().Equals("password", StringComparison.OrdinalIgnoreCase);
        float visible = Math.Max(1f, box.ContentRect.Width - 6f);
        float width = password
            ? text.Length * GetPasswordGlyphAdvance(MeasureGraphics, font, fmt)
            : MeasureGraphics.MeasureString(text, font, int.MaxValue, fmt).Width;
        return Math.Max(0f, width - visible);
    }

    private float GetTextareaMaxHorizontalScroll(DomElement el, LayoutBox box, FrameView? frameView)
    {
        if (!el.GetAttrOrDefault("wrap", "").Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
            return 0f;
        var font = ResolveFieldFont(el);
        if (font == null) return 0f;
        var geo = GetTextareaGeometry(el, box, frameView);
        if (geo == null) return 0f;
        // CalculateLayout.TextWidth is the measured line width, while
        // TextViewportWidth is the actual drawable width after the vertical
        // scrollbar gutter. Subtract the latter; subtracting TextWidth from
        // itself made horizontal scrolling permanently report zero.
        using var fmt = NewFieldFormat(noWrap: true);
        float maxLine = 0f;
        foreach (var (start, end) in geo.Lines)
            maxLine = Math.Max(maxLine, MeasureGraphics.MeasureString(geo.Text[start..end], font, int.MaxValue, fmt).Width);
        return Math.Max(0f, maxLine - Math.Max(1f, geo.TextViewportWidth));
    }

    private bool UpdateFieldDragSelection(DomElement field, LayoutBox box,
                                           float localX, float localY, FrameView? frameView)
    {
        if (!IsEditableField(field) || field.HasAttr("disabled")) return false;
        if (!ReferenceEquals(field, _focusedInput)) return false;

        var face = box.ContentRect;
        if (face.Width <= 0.01f || face.Height <= 0.01f) return false;

        // Keep the caret in the exact same coordinate system as the rendered
        // text.  When the drag reaches either viewport edge, advance the
        // field's internal horizontal scroll and then resolve the caret again
        // using that new viewport.  The old code only changed the caret index,
        // so dragging past the final visible glyph simply clamped at the edge.
        float maxScroll = field.TagName == "textarea"
            ? GetTextareaMaxHorizontalScroll(field, box, frameView)
            : GetSingleLineFieldMaxScroll(field, box);
        float viewportLeft = face.Left + 3f;
        float viewportRight = face.Right - 3f;
        float nextScroll = Math.Clamp(_fieldScrollX, 0f, maxScroll);

        if (maxScroll > 0f && field.TagName == "input")
        {
            const float edge = 10f;
            if (localX > viewportRight - edge)
            {
                float over = Math.Max(0f, localX - (viewportRight - edge));
                float speed = Math.Clamp(3f + over * 0.65f, 3f, 28f);
                nextScroll = Math.Min(maxScroll, nextScroll + speed);
            }
            else if (localX < viewportLeft + edge)
            {
                float over = Math.Max(0f, (viewportLeft + edge) - localX);
                float speed = Math.Clamp(3f + over * 0.65f, 3f, 28f);
                nextScroll = Math.Max(0f, nextScroll - speed);
            }
        }

        if (Math.Abs(nextScroll - _fieldScrollX) > 0.001f)
        {
            _fieldScrollX = nextScroll;
            if (field.TagName == "input")
                _fieldFindScrollXs.Remove(field);
            InvalidateDisplayLists();
        }

        _fieldCaret = FieldCaretFromPoint(field, box, localX, localY, frameView);
        Invalidate();
        return true;
    }

    private bool UpdateFieldDragSelectionFromCanvasPoint(float canvasX, float canvasY)
    {
        if (!_fieldDragging || _focusedInput == null) return false;

        var frameView = _fieldDragPointerFrame;
        var root = frameView?.RootBox ?? _rootBox;
        if (root == null) return false;
        var box = FindBoxForElement(root, _focusedInput);
        if (box == null) return false;

        float localX = canvasX;
        float localY = canvasY;
        if (frameView != null)
        {
            if (TryGetFrameScreenRect(frameView, out var frameRect))
            {
                localX = canvasX - frameRect.X + frameView.Scroll.X;
                localY = canvasY - frameRect.Y + frameView.Scroll.Y;
            }
        }

        _fieldDragPointerX = localX;
        _fieldDragPointerY = localY;
        return UpdateFieldDragSelection(_focusedInput, box, localX, localY, frameView);
    }

    // Windows sends no MouseMove while the pointer is parked past an edge, so a
    // timer keeps the view scrolling and the selection growing.
    private void OnSelectionAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_selecting || (MouseButtons & MouseButtons.Left) == 0)
        {
            _selectionAutoScrollTimer.Stop();
            return;
        }

        var pointer = PointToClient(Cursor.Position);
        if (ScrollTowardSelectionPointer(pointer))
            OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, pointer.X, pointer.Y, 0));
    }

    // Scrolls the innermost thing the drag started in that can still move:
    // scroll box, then frame, then page.
    private bool ScrollTowardSelectionPointer(System.Drawing.Point pointer)
    {
        float zoom = Math.Max(0.25f, EffectiveZoom);
        float x = pointer.X / zoom + PaintScrollX;
        float y = pointer.Y / zoom + PaintScrollY;
        var view = _selectionFrame ?? _pendingSelectionFrame;

        if (view == null)
        {
            for (var box = _pendingSelectionAnchor; box != null; box = box.Parent)
            {
                if (box.Element is not { Style.Overflow: OverflowValue.Scroll or OverflowValue.Auto } element ||
                    !ReferenceEquals(element.LayoutBox, box))
                    continue;

                var metrics = box.GetOverflowScrollMetrics();
                var (boxX, boxY) = ToBoxSpace(box, x, y);
                var face = box.PaddingRect;
                float nextX = Math.Clamp(box.ScrollOffsetX + EdgeScrollStep(boxX, face.Left, face.Right),
                    0f, Math.Max(0f, metrics.MaxScrollX));
                float nextY = Math.Clamp(box.ScrollOffsetY + EdgeScrollStep(boxY, face.Top, face.Bottom),
                    0f, Math.Max(0f, metrics.MaxScrollY));
                if (nextX == box.ScrollOffsetX && nextY == box.ScrollOffsetY) continue;

                box.ScrollOffsetX = nextX;
                box.ScrollOffsetY = nextY;
                InvalidateScrolledBox(box);
                Invalidate();
                return true;
            }
        }
        else if (TryGetFrameScreenRect(view, out var frame))
        {
            var content = GetFrameContentSize(view.RootBox, frame.Width, frame.Height);
            float nextX = Math.Clamp(view.Scroll.X + EdgeScrollStep(x, frame.Left, frame.Right),
                0f, Math.Max(0f, content.Width - frame.Width));
            float nextY = Math.Clamp(view.Scroll.Y + EdgeScrollStep(y, frame.Top, frame.Bottom),
                0f, Math.Max(0f, content.Height - frame.Height));
            if (view.ScrollingEnabled && (nextX != view.Scroll.X || nextY != view.Scroll.Y))
            {
                view.Scroll.X = nextX;
                view.Scroll.Y = nextY;
                RecomposeFrameTree(view);
                return true;
            }
        }

        var viewport = GetViewportSize();
        float dx = EdgeScrollStep(pointer.X / zoom, 0f, viewport.Width / zoom, 12f);
        float dy = EdgeScrollStep(pointer.Y / zoom, 0f, viewport.Height / zoom, 12f);
        if (dx == 0f && dy == 0f) return false;

        float oldX = _scrollOffset.X, oldY = _scrollOffset.Y;
        ScrollBy(dx, dy);
        return oldX != _scrollOffset.X || oldY != _scrollOffset.Y;
    }

    // The window passes a margin so it scrolls when maximized, where the
    // pointer can't go past the screen.
    private static float EdgeScrollStep(float position, float start, float end, float margin = 0f)
    {
        float before = start + margin - position;
        if (before > 0f) return -Math.Min(48f, 4f + before * 0.5f);
        float after = position - (end - margin);
        return after > 0f ? Math.Min(48f, 4f + after * 0.5f) : 0f;
    }

    private void OnFieldDragAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_fieldDragging || _focusedInput == null)
        {
            _fieldDragAutoScrollTimer.Stop();
            return;
        }

        // Re-apply the edge rule using the last pointer location. This gives
        // native-like autoscroll even when the pointer is parked just beyond
        // the right/left edge and Windows sends no additional MouseMove events.
        var field = _focusedInput;
        var root = _fieldDragPointerFrame?.RootBox ?? _rootBox;
        if (root == null) return;
        var box = FindBoxForElement(root, field);
        if (box == null) return;

        var face = box.ContentRect;
        if (field.TagName == "textarea")
        {
            int lines = _fieldDragPointerY < face.Top ? -1 : _fieldDragPointerY > face.Bottom ? 1 : 0;
            var geo = lines == 0 ? null : GetTextareaGeometry(field, box, _fieldDragPointerFrame);
            if (geo == null) return;
            int next = Math.Clamp(_textareaScrollLine + lines, 0,
                Math.Max(0, geo.Lines.Count - geo.VisibleLines));
            if (next == _textareaScrollLine) return;
            _textareaScrollLine = next;
            PersistFocusedTextareaScrollState();
            UpdateFieldDragSelection(field, box, _fieldDragPointerX,
                _fieldDragPointerY, _fieldDragPointerFrame);
            return;
        }
        if (field.TagName != "input") return;

        const float edge = 10f;
        bool nearLeft = _fieldDragPointerX < face.Left + 3f + edge;
        bool nearRight = _fieldDragPointerX > face.Right - 3f - edge;
        if (!nearLeft && !nearRight)
        {
            _fieldDragAutoScrollTimer.Stop();
            return;
        }

        float maxScroll = GetSingleLineFieldMaxScroll(field, box);
        if (maxScroll <= 0.01f ||
            (nearLeft && _fieldScrollX <= 0.01f) ||
            (nearRight && _fieldScrollX >= maxScroll - 0.01f))
        {
            _fieldCaret = FieldCaretFromPoint(field, box, _fieldDragPointerX,
                _fieldDragPointerY, _fieldDragPointerFrame);
            Invalidate();
            _fieldDragAutoScrollTimer.Stop();
            return;
        }

        UpdateFieldDragSelection(field, box, _fieldDragPointerX,
            _fieldDragPointerY, _fieldDragPointerFrame);
    }

    private bool ScrollFocusedFieldHorizontally(float delta, float x, float y)
    {
        if (!TryGetEditableFieldAtPoint(x, y, out var field, out var box, out var frameView, out _))
            return false;
        if (!ReferenceEquals(field, _focusedInput) || box == null) return false;

        float maxScroll = field!.TagName == "textarea"
            ? GetTextareaMaxHorizontalScroll(field, box, frameView)
            : GetSingleLineFieldMaxScroll(field, box);
        if (maxScroll <= 0f) return true;

        _fieldScrollX = Math.Clamp(_fieldScrollX - delta, 0f, maxScroll);
        // The live focused viewport is the single source of truth while the
        // field is focused. Do not mirror manual scrolling into the unfocused
        // Find-scroll cache: blur must return an input to x=0.
        if (field!.TagName == "input")
            _fieldFindScrollXs.Remove(field);
        else
            PersistFocusedTextareaScrollState();
        InvalidateDisplayLists();
        Invalidate();
        return true;
    }

    private bool HandleEditableFieldMouseDown(DomElement element, LayoutBox box,
                                               float localX, float localY,
                                               FrameView? frameView,
                                               JsInterpreter? js, MouseEventArgs e)
    {
        if (!IsEditableField(element) || element.HasAttr("disabled")) return false;

        long now = Environment.TickCount64;
        bool continuing = ReferenceEquals(element, _lastFieldClickElement) &&
                          ReferenceEquals(frameView, _lastFieldClickFrame) &&
                          now - _lastFieldClickTicks <= SystemInformation.DoubleClickTime &&
                          Math.Abs(e.X - _lastFieldClickPoint.X) <= SystemInformation.DoubleClickSize.Width &&
                          Math.Abs(e.Y - _lastFieldClickPoint.Y) <= SystemInformation.DoubleClickSize.Height;
        _fieldClickCount = continuing ? _fieldClickCount + 1 : 1;
        _lastFieldClickElement = element;
        _lastFieldClickFrame = frameView;
        _lastFieldClickPoint = e.Location;
        _lastFieldClickTicks = now;

        // Resolve the caret against the viewport that is actually visible now.
        // For an unfocused input that may be Find's temporary right-shifted
        // viewport, using only _fieldScrollX would map the click to the wrong
        // characters and a subsequent caret correction would force the viewport
        // right again.
        int caret = FieldCaretFromPoint(element, box, localX, localY, frameView);
        bool hadFindViewport = element.TagName == "input" &&
            !IsPasswordField(element) && _fieldFindScrollXs.ContainsKey(element);
        if (hadFindViewport)
        {
            // The click is an explicit user action. Let FocusControl perform its
            // normal single-line reset to x=0, then never let background Find
            // refreshes reclaim the old viewport until a new Find navigation.
            _findFieldViewportUserOverrides.Add(element);
            _fieldFindScrollXs.Remove(element);
            _fieldScrollX = 0f;
            InvalidateDisplayLists();
        }

        ClearPageSelection();
        FocusControl(element, caret, js, frameView);
        if (frameView == null)
            _focusedFrame = null;

        if (_fieldClickCount >= 3)
        {
            SelectFieldAll(element);
            _fieldClickCount = 0;
            _fieldDragging = false;
            _suppressNextMouseUp = true;
            Capture = true;
            Invalidate();
            return true;
        }
        if (_fieldClickCount == 2)
        {
            SelectFieldWord(element, ref _fieldCaret, ref _fieldSelAnchor);
            _fieldDragging = false;
            _suppressNextMouseUp = true;
            Capture = true;
            Invalidate();
            return true;
        }

        _fieldDragging = true;
        _fieldDragPointerFrame = frameView;
        _fieldDragPointerX = localX;
        _fieldDragPointerY = localY;
        // Do not start the autoscroll timer for an ordinary click. It starts
        // from MouseMove once an actual drag is underway and the pointer is
        // near a horizontal viewport edge.
        _fieldDragAutoScrollTimer.Stop();
        Capture = true;
        return true;
    }

    private static void SelectFieldWord(DomElement el, ref int caret, ref int anchor)
    {
        string text = GetFieldText(el);
        caret = Math.Clamp(caret, 0, text.Length);
        int start = caret;
        int end = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        anchor = start;
        caret = end;
    }

    private void SelectFieldAll(DomElement el)
    {
        int length = GetFieldText(el).Length;
        _fieldSelAnchor = 0;
        _fieldCaret = length;
        _fieldClickCount = 0;
        Invalidate();
    }

    // The live overlay hides the cached page picture while a textarea has focus.
    // Keep that picture at the same scroll position, or blur shows the old one
    // until the next frame is published.
    private void RefreshFocusedTextareaPicture()
    {
        var el = _focusedInput;
        if (el?.TagName != "textarea") return;
        var doc = _focusedInputFrame?.Document ?? _document;
        if (doc == null ||
            !TryRepaintChangedAreas(doc, new Dictionary<DomElement, int>(), [el]))
            InvalidateDisplayLists();
        _framePublishedForCurrentLists = false;
        InvalidateFromBatch();
    }

    private void PersistFocusedTextareaScrollState()
    {
        if (_focusedInput?.TagName != "textarea") return;
        _textareaScrollLines[_focusedInput] = Math.Max(0, _textareaScrollLine);
        _textareaScrollXs[_focusedInput] = Math.Max(0f, _fieldScrollX);
    }

    private void RestoreTextareaScrollState(DomElement el)
    {
        _textareaScrollLine = _textareaScrollLines.TryGetValue(el, out int line) ? Math.Max(0, line) : 0;
        _fieldScrollX = _textareaScrollXs.TryGetValue(el, out float scrollX) ? Math.Max(0f, scrollX) : 0f;
    }

    private (int ScrollLine, float ScrollX, bool ShowScrollbar) GetTextareaRenderState(DomElement el)
    {
        if (ReferenceEquals(el, _focusedInput) && el.TagName == "textarea")
            return (Math.Max(0, _textareaScrollLine), Math.Max(0f, _fieldScrollX), true);

        int line = _textareaScrollLines.TryGetValue(el, out var storedLine) ? Math.Max(0, storedLine) : 0;
        float scrollX = _textareaScrollXs.TryGetValue(el, out var storedX) ? Math.Max(0f, storedX) : 0f;
        return (line, scrollX, false);
    }

    private static int GetSelectVisibleRows(DomElement select)
    {
        int size = Math.Max(1, select.GetAttrInt("size", 1));
        return select.HasAttr("multiple") && size == 1 ? 4 : size;
    }

    private int GetSelectScrollOffset(DomElement el)
    {
        if (el.TagName != "select") return 0;
        int optionCount = el.Descendants().OfType<DomElement>()
            .Count(o => o.TagName == "option");
        int maxScroll = Math.Max(0, optionCount - GetSelectVisibleRows(el));
        int current = _selectScrollOffsets.TryGetValue(el, out var value) ? value : 0;
        int clamped = Math.Clamp(current, 0, maxScroll);
        if (clamped != current) _selectScrollOffsets[el] = clamped;
        return clamped;
    }

    private bool TryGetSelectAtPoint(float x, float y,
                                     out DomElement select, out LayoutBox box,
                                     out FrameView? frameView, out float localX, out float localY)
    {
        select = null!;
        box = null!;
        frameView = null;
        localX = x;
        localY = y;

        LayoutBox? root;
        if (TryHitFrame(x, y, out var frameHit))
        {
            frameView = frameHit.View;
            root = frameView.RootBox;
            localX = frameHit.LocalX;
            localY = frameHit.LocalY;
        }
        else
        {
            root = _rootBox;
        }

        if (root == null) return false;

        var hitElement = HitTestDeepestBox(root, localX, localY)?.Element;
        for (var candidate = hitElement; candidate != null; candidate = candidate.Parent as DomElement)
        {
            if (candidate.TagName != "select") continue;
            if (candidate.HasAttr("disabled") ||
                (!candidate.HasAttr("multiple") && candidate.GetAttrInt("size", 1) <= 1))
                return false;

            var options = candidate.Descendants().OfType<DomElement>()
                .Where(o => o.TagName == "option").ToList();
            int visibleRows = GetSelectVisibleRows(candidate);
            if (options.Count <= visibleRows) return false;

            var candidateBox = FindBoxForElement(root, candidate);
            if (candidateBox == null || !candidateBox.ContentRect.Contains(localX, localY)) return false;

            select = candidate;
            box = candidateBox;
            return true;
        }

        return false;
    }

    private bool TryGetSelectScrollbarPoint(float x, float y,
                                             out DomElement select, out LayoutBox box,
                                             out FrameView? frameView, out float localX, out float localY)
    {
        if (!TryGetSelectAtPoint(x, y, out select, out box, out frameView, out localX, out localY))
            return false;

        const float barWidth = 14f;
        var face = box.ContentRect;
        return new RectangleF(face.Right - barWidth, face.Top, barWidth, face.Height)
            .Contains(localX, localY);
    }

    private void FocusControl(DomElement el, int caretPos, JsInterpreter? js = null, FrameView? frameView = null)
    {
        ArgumentNullException.ThrowIfNull(el);

        // This state owns caret/editing behavior. Only editable input fields
        // and textareas are allowed to enter it.
        if (!IsEditableField(el))
            return;

        _keyboardFocusFrame = frameView;
        _hasKeyboardFocusContext = true;
        js ??= _jsInterpreter;
        bool alreadyFocused = ReferenceEquals(_focusedInput, el);
        var focusDoc = frameView?.Document ?? _document;
        // UpdateCssInteractionState repaints the control only when CSS focus moves.
        bool needsOwnRepaint = !alreadyFocused &&
            ReferenceEquals(focusDoc?.FocusedElement, el);

        if (!alreadyFocused)
        {
            var previousFocusDoc = _focusedInputFrame?.Document ?? _document;
            BlurField(updateCssFocus: !ReferenceEquals(previousFocusDoc, focusDoc));
            _focusedInput = el;
            _focusedInputFrame = frameView;
            _fieldValueAtFocus = GetFieldText(el);
            if (focusDoc != null)
                UpdateCssInteractionState(focusDoc, focusDoc.HoveredElement, focusDoc.ActiveElement, el);
            js?.FireEvent(el, "onfocus");   // FIX: clicking a field never fired onfocus

            // A textarea's scroll position is control-local state. Re-focusing
            // it must resume where the user last scrolled instead of jumping to
            // line zero after every blur/refocus cycle.
            if (el.TagName == "textarea")
                RestoreTextareaScrollState(el);
            else
            {
                _textareaScrollLine = 0;
                // Single-line inputs are intentionally ephemeral viewports.
                // Any horizontal position is reset when focus changes so an
                // input always re-enters from its normal left edge.
                _fieldScrollX = 0f;
                _fieldFindScrollXs.Remove(el);
            }
        }

        _focusedInputFrame = frameView;
        RememberDefault(el);
        _fieldCaret = _fieldSelAnchor = Math.Clamp(caretPos, 0, GetFieldText(el).Length);

        // Frame pictures are recorded whole, so they still need a rerender. At
        // top level, a full rerender here rebuilt the page twice and held back
        // the focus ring.
        if (frameView != null || focusDoc == null)
        {
            RequestRerender();
            return;
        }
        if (needsOwnRepaint &&
            !TryRepaintChangedAreas(focusDoc, new Dictionary<DomElement, int>(), [el]))
            InvalidateDisplayLists();
        InvalidateFromBatch();
    }

    private void BlurField(bool updateCssFocus = true)
    {
        var el = _focusedInput;
        if (el == null) return;
        var ownerFrame = _focusedInputFrame;
        PersistFocusedTextareaScrollState();
        if (el.TagName == "input")
        {
            // A single-line input must snap back to its native left edge as soon
            // as it loses focus. Never carry the live editor viewport into the
            // unfocused renderer; Find may create its own temporary viewport,
            // but ordinary focus/blur must not preserve manual scrolling.
            _fieldScrollX = 0f;
            _fieldFindScrollXs.Remove(el);
        }
        _focusedInput = null;
        _focusedInputFrame = null;
        if (updateCssFocus)
        {
            var focusDoc = ownerFrame?.Document ?? _document;
            if (focusDoc != null && ReferenceEquals(focusDoc.FocusedElement, el))
                UpdateCssInteractionState(focusDoc, focusDoc.HoveredElement,
                    focusDoc.ActiveElement, null);
        }
        _fieldDragging = false;
        _fieldDragPointerFrame = null;
        _fieldDragAutoScrollTimer.Stop();

        var js = ownerFrame?.Interpreter ?? _jsInterpreter;
        // FIX: onchange NEVER fired for text inputs/textareas.  DOM order:
        // change fires before blur.
        if (IsEditableField(el) && GetFieldText(el) != (_fieldValueAtFocus ?? GetFieldText(el)))
            js?.FireEvent(el, "onchange");
        js?.FireEvent(el, "onblur");
        _fieldValueAtFocus = null;
        _lastFieldClickElement = null;
        _lastFieldClickFrame = null;
        _fieldClickCount = 0;

        var ownerDoc = ownerFrame?.Document ?? _document;
        if (ownerFrame != null || ownerDoc == null)
        {
            // Also drops the cached picture that holds the old input viewport.
            RequestRerender();
            return;
        }
        if (!TryRepaintChangedAreas(ownerDoc, new Dictionary<DomElement, int>(), [el]))
            InvalidateDisplayLists();
        InvalidateFromBatch();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Mouse
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Re-records one document's display list but keeps every tile
    /// that the style change didn't touch.</summary>
    private bool TryRepaintChangedAreas(DomDocument doc, Dictionary<DomElement, int> stylesBefore,
                                        IReadOnlyCollection<DomElement>? alsoRepaint = null,
                                        bool paintOnly = false)
    {
        if (_displayListsDirty) return false;

        FrameView? view = null;
        var root = _rootBox;
        if (!ReferenceEquals(doc, _document))
        {
            if (!TryFindFrameViewByDocument(doc, out view, out _, out _) || view == null)
                return false;
            root = view.RootBox;
        }
        if (root == null ||
            !PaintDiff.TryGetDirtyRects(root, stylesBefore, out var dirty, alsoRepaint))
            return false;

        NoteRebuildCause();
        if (view == null)
        {
            _rootDisplayList?.Dispose();
            _rootDisplayList = null;
            if (paintOnly) _rootCompositor?.MarkPaintOnly();
            else _rootCompositor?.MarkContentStale(dirty);
            DiscardRootTiles(dirty);
        }
        else
        {
            if (_frameDisplayLists.Remove(view, out var picture))
                picture.Dispose();
            if (_frameRasterizedDisplayLists.TryGetValue(view, out var raster))
                raster.Discard(dirty);
        }
        return true;
    }

    // Links take the ALINK colour and buttons sink, with no CSS involved.
    private bool PaintsPressedState(DomElement? element)
    {
        for (DomNode? node = element; node is DomElement current; node = current.Parent)
            if (current.TagName == "a" || IsControlElement(current) && !IsEditableField(current))
                return true;
        return false;
    }

    private static bool IsSameOrAncestor(DomElement candidate, DomElement? stateElement)
    {
        for (DomNode? node = stateElement; node != null; node = node.Parent)
            if (ReferenceEquals(node, candidate)) return true;
        return false;
    }

    private void UpdateCssInteractionState(DomDocument doc, DomElement? hovered = null,
                                           DomElement? active = null,
                                           DomElement? focused = null,
                                           bool relayout = true)
    {
        bool hoveredChanged = !ReferenceEquals(doc.HoveredElement, hovered);
        bool activeChanged = !ReferenceEquals(doc.ActiveElement, active);
        bool focusedChanged = !ReferenceEquals(doc.FocusedElement, focused);
        bool changed = hoveredChanged || activeChanged || focusedChanged;
        if (!changed) return;

        // Re-resolving styles walks the whole document, far too slow to do on
        // mouse moves when nothing can react to hover.
        if (!activeChanged && !focusedChanged && !StyleResolver.HasAnyHoverRule(doc))
        {
            doc.HoveredElement = hovered;
            return;
        }

        bool previousHoverStyleMatched = hoveredChanged &&
            doc.HoveredElement != null &&
            StyleResolver.HasMatchingHoverRule(doc);
        bool previousHoverLayoutAffecting = hoveredChanged &&
            doc.HoveredElement != null &&
            StyleResolver.HasLayoutAffectingHoverRule(doc);
        var previousHovered = doc.HoveredElement;
        var previousStateActive = doc.ActiveElement;
        var previousStateFocused = doc.FocusedElement;
        doc.HoveredElement = hovered;
        doc.ActiveElement = active;
        doc.FocusedElement = focused;
        bool currentHoverStyleMatched = hoveredChanged &&
            hovered != null &&
            StyleResolver.HasMatchingHoverRule(doc);
        bool currentHoverLayoutAffecting = hoveredChanged &&
            hovered != null &&
            StyleResolver.HasLayoutAffectingHoverRule(doc);
        bool hoverStyleChanged = previousHoverStyleMatched || currentHoverStyleMatched;
        bool hoverLayoutChanged = previousHoverLayoutAffecting || currentHoverLayoutAffecting;
        // A click always changes :active and :focus. Without a rule that uses
        // them, restyling the whole document would change nothing.
        bool stateCanRestyle =
            activeChanged && (StyleResolver.StateCanRestyle(doc, active, "active") ||
                              StyleResolver.StateCanRestyle(doc, previousStateActive, "active")) ||
            focusedChanged && (StyleResolver.StateCanRestyle(doc, focused, "focus") ||
                               StyleResolver.StateCanRestyle(doc, previousStateFocused, "focus"));
        // Checks the states that didn't change too: a press resolves styles
        // without layout, and the release has to catch geometry up.
        bool stateNeedsLayout = (activeChanged || focusedChanged) &&
            (StyleResolver.StateRequiresLayout(doc, active, "active") ||
             StyleResolver.StateRequiresLayout(doc, previousStateActive, "active") ||
             StyleResolver.StateRequiresLayout(doc, focused, "focus") ||
             StyleResolver.StateRequiresLayout(doc, previousStateFocused, "focus"));
        relayout &= hoverLayoutChanged || stateNeedsLayout;

        // No :hover rule matched before or after this move, so nothing can
        // look different. Skip the whole-document style resolve.
        // Pressing a text field or plain content shows nothing without a
        // rule for it, and re-recording a large page is far from free.
        if (!relayout && !focusedChanged && !hoverStyleChanged && !stateCanRestyle &&
            !PaintsPressedState(previousStateActive) && !PaintsPressedState(active))
            return;

        // Editable-field focus/hover is painted as a live overlay. Rebuilding
        // the whole document for every mouse move/down/up changes the textarea
        // content-box rounding after the page has been scrolled, so the live
        // text layer can move by a pixel even though the page bitmap did not.
        // Keep paint-only interaction changes out of the full document
        // reflow path. Hover rules that affect geometry still reflow below.
        if (!relayout)
        {
            Dictionary<DomElement, int>? stylesBefore = null;

            // Focus rings, ALINK and pressed controls paint from more than
            // computed style, so these are redrawn even if no style changed.
            var stateElements = new List<DomElement>();
            if (activeChanged) { stateElements.Add(previousStateActive!); stateElements.Add(active!); }
            if (focusedChanged) { stateElements.Add(previousStateFocused!); stateElements.Add(focused!); }
            stateElements.RemoveAll(element => element is null || element.TagName is "html" or "body");

            if (hoverStyleChanged || activeChanged || focusedChanged)
            {
                float styleViewportWidth = 800f;
                if (ReferenceEquals(doc, _document))
                {
                    styleViewportWidth = GetLayoutViewportSize().Width;
                }
                else if (TryFindFrameViewByDocument(doc, out _, out _, out var frameKey) &&
                         frameKey != null)
                {
                    styleViewportWidth = Math.Max(1f, frameKey.Width);
                }

                // A state change that restyles only some subtrees only needs
                // those resolved and compared.
                List<DomElement>? restyleRoots = null;
                if (StyleResolver.CanRestyleSubtrees(doc, styleViewportWidth))
                {
                    var roots = new List<DomElement>();
                    if (hoverStyleChanged)
                        roots.AddRange(StyleResolver.HoverRestyleRoots(doc, previousHovered, hovered));
                    if (activeChanged)
                        roots.AddRange(StyleResolver.StateRestyleRoots(doc, previousStateActive, active, "active"));
                    if (focusedChanged)
                        roots.AddRange(StyleResolver.StateRestyleRoots(doc, previousStateFocused, focused, "focus"));
                    restyleRoots = roots.Distinct().ToList();
                }
                bool scopedDiff = restyleRoots != null;
                stylesBefore = PaintDiff.Snapshot(restyleRoots != null
                    ? restyleRoots
                        .SelectMany(root => root.ElementDescendants().Prepend(root))
                        .Distinct()
                    : doc.ElementDescendants());

                try
                {
                    // Dynamic interaction states change computed styles, not
                    // just the legacy BODY ALINK paint color. Re-resolve styles
                    // without rebuilding layout when the changes only affect
                    // painting.
                    using (Retro96.DebugLog.Time("hover-style"))
                    {
                        bool needsDocumentResolve = restyleRoots != null
                            ? !StyleResolver.TryResolveSubtrees(doc, restyleRoots, styleViewportWidth)
                            : stateCanRestyle || hoverStyleChanged;
                        if (needsDocumentResolve)
                        {
                            // A document resolve can reach past the subtrees
                            // that were fingerprinted, so redraw everything.
                            if (scopedDiff) stylesBefore = null;
                            StyleResolver.ResolveInteractionStyles(doc, styleViewportWidth);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Retro96.DebugLog.WriteException("Resolve active CSS styles", ex);
                    stylesBefore = null;
                    RequestRerender();
                }
            }

            // Interaction state changes must still rebuild the cached display
            // list when a matching hover style or another visual interaction
            // state actually changes. Ordinary pointer movement over an
            // unstyled link must not invalidate and re-record the entire page.
            if (hoverStyleChanged || activeChanged || focusedChanged)
            {
                using (Retro96.DebugLog.Time("hover-repaint"))
                {
                    if (stylesBefore == null ||
                        !TryRepaintChangedAreas(doc, stylesBefore, stateElements))
                        InvalidateDisplayLists();
                }
                Invalidate();
            }
            return;
        }

        // Dynamic selectors that change geometry participate in the cascade.
        // Re-resolve and rebuild this document so hover/active/focus changes
        // to layout are reflected in the rendered page.
        try
        {
            LayoutBox? frameKey = null;
            FrameView? frameView = null;
            TryFindFrameViewByDocument(doc, out frameView, out _, out frameKey);

            Engine.Layout.LayoutInvalidation.RequireFullLayout(doc);

            if (ReferenceEquals(doc, _document) && _rootBox != null)
            {
                // ROOT CAUSE FIX:
                // The old path rebuilt the top-level page against the physical
                // client viewport. At non-100% zoom that is the wrong CSS
                // viewport, and it bypassed the coupled V/H scrollbar solver.
                // Merely moving the pointer onto any element therefore changed
                // wrapping/centering and left scrollbar visibility out of sync
                // with the newly-built root. The visible symptom was a random
                // horizontal bar plus the page being pulled toward the left.
                //
                // Use the same stable reflow used by resize/zoom so hover/active
                // CSS can still change geometry without corrupting scroll state.
                if (!ReflowDocumentToStableViewport(preserveGestureViewport: IsGestureZoomActive))
                    throw new InvalidOperationException("Unable to rebuild the page for interaction state.");
            }
            else if (frameView != null && frameKey != null)
            {
                int frameWidth = Math.Max(1, (int)frameKey.Width);
                int frameHeight = Math.Max(1, (int)frameKey.Height);
                StyleResolver.Resolve(doc, frameWidth);
                var rebuiltFrameRoot = LayoutEngineApi.BuildLayoutTree(doc, frameWidth, frameHeight);
                RemapFrameSelection(frameView, rebuiltFrameRoot);
                frameView.RootBox = rebuiltFrameRoot;
                RecomposeFrameTree(frameView);
            }
        }
        catch { RequestRerender(); }
    }

    /// <summary>User-gesture window for popup gating: window.open and
    /// friends only work while this timestamp is fresh (a real click sets
    /// it). Headless tests set it directly.</summary>
    private long _lastUserGestureTicks;
    private static readonly TimeSpan GestureWindow = TimeSpan.FromSeconds(5);
    public void NoteUserGesture() => _lastUserGestureTicks = Environment.TickCount64;
    public bool UserGestureActive =>
        Environment.TickCount64 - _lastUserGestureTicks < GestureWindow.Ticks;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _inputModifiers = Control.ModifierKeys;
        NoteUserGesture();
        base.OnMouseDown(e);

        _dragMoved = false;
        SetKeyboardFocusOutlineVisible(false);

        if (CanFocus && !Focused)
            Focus();

        if (_openSelectMenu != null && !_openSelectMenu.IsDisposed)
            CloseOpenSelectMenu();

        // Everything from here reads the box tree (hit tests, press states,
        // :active restyle, selection anchors): engine work. Fast-path UI
        // captures (scrollbar drags) return without queuing.
        // Multi-click timing is about the clicks, not about when a busy engine
        // gets round to them.
        long clickTicks = Environment.TickCount64;
        RunOnEngine(() => RunMouseDownBatch(e, clickTicks));
    }

    private void RunMouseDownBatch(MouseEventArgs e, long clickTicks)
    {
        var currentDocument = _document;
        if (e.Button != MouseButtons.Left || _rootBox == null || currentDocument == null)
            return;

        int scrollPx = e.X;
        int scrollPy = e.Y;
        if (e.Button == MouseButtons.Left && TryBeginTopLevelScrollbarInteraction(scrollPx, scrollPy))
            return;
        if (TryBeginOverflowScrollbarDrag(e.X / EffectiveZoom + PaintScrollX,
                                          e.Y / EffectiveZoom + PaintScrollY))
            return;

        // A new pointer press starts a new selection context.  Clearing here
        // prevents a previous Ctrl+A/drag/double-click highlight from
        // surviving when the user clicks a button, link, blank area, frame,
        // scrollbar, or form control elsewhere.
        ClearPageSelection();

        float x = e.X / EffectiveZoom + PaintScrollX;
        float y = e.Y / EffectiveZoom + PaintScrollY;

        if (e.Button == MouseButtons.Left && TryBeginEmbeddedInput(x, y, e))
        {
            Capture = true;
            return;
        }

        if (e.Button == MouseButtons.Left && TryBeginEmbeddedMidiControl(x, y))
        {
            Capture = true;
            return;
        }

        if (e.Button == MouseButtons.Left && TryBeginFrameScrollbarInteraction(x, y))
        {
            _frameScrollbarMouseDownHandled = true;
            Capture = true;
            return;
        }

        bool scriptOwnsDrag = DispatchMouseButtonEvent("onmousedown", e.Location);
        if (!ReferenceEquals(currentDocument, _document) || _rootBox == null)
            return;

        if (e.Button == MouseButtons.Left &&
            TryGetTextareaHorizontalScrollbarPoint(x, y, out var horizontalTextarea,
                out var horizontalScrollbarBox, out var horizontalScrollbarFrame,
                out float horizontalScrollbarX))
        {
            if (!ReferenceEquals(_focusedInput, horizontalTextarea))
                FocusControl(horizontalTextarea, 0, horizontalScrollbarFrame?.Interpreter,
                    horizontalScrollbarFrame);
            // A :focus rule can relayout, which replaces the hit-tested box.
            var focusedRoot = horizontalScrollbarFrame?.RootBox ?? _rootBox;
            if (focusedRoot != null)
                horizontalScrollbarBox =
                    FindBoxForElement(focusedRoot, horizontalTextarea) ?? horizontalScrollbarBox;
            var geo = GetTextareaGeometry(horizontalTextarea, horizontalScrollbarBox,
                horizontalScrollbarFrame);
            if (geo != null && TryGetTextareaHorizontalScrollbarMetrics(
                    horizontalScrollbarBox.ContentRect, geo, _fieldScrollX,
                    out var metrics))
            {
                _fieldDragging = false;
                _fieldDragPointerFrame = null;
                _fieldDragAutoScrollTimer.Stop();
                _lastFieldClickElement = null;
                _lastFieldClickFrame = null;
                _fieldClickCount = 0;

                if (horizontalScrollbarX < metrics.ThumbLeft ||
                    horizontalScrollbarX > metrics.ThumbLeft + metrics.ThumbWidth)
                {
                    float desiredLeft = Math.Clamp(
                        horizontalScrollbarX - metrics.ThumbWidth / 2f,
                        metrics.TrackLeft + 1f,
                        metrics.TrackLeft + 1f + metrics.Travel);
                    _fieldScrollX = metrics.Travel <= 0.01f
                        ? 0f
                        : (desiredLeft - metrics.TrackLeft - 1f) /
                            metrics.Travel * metrics.MaxScroll;
                    _textareaHorizontalScrollbarGrabOffset =
                        metrics.ThumbWidth / 2f;
                }
                else
                {
                    _textareaHorizontalScrollbarGrabOffset =
                        horizontalScrollbarX - metrics.ThumbLeft;
                }

                PersistFocusedTextareaScrollState();
                _textareaHorizontalScrollbarDragging = true;
                _textareaHorizontalScrollbarDragFrame = horizontalScrollbarFrame;
                Capture = true;
                Invalidate();
                return;
            }
        }

        if (e.Button == MouseButtons.Left &&
            _focusedInput?.TagName == "textarea" &&
            TryGetFocusedTextareaScrollbarPoint(x, y, out var scrollbarBox,
                out float scrollbarX, out float scrollbarY))
        {
            var geo = GetTextareaGeometry(_focusedInput, scrollbarBox, _focusedInputFrame);
            if (geo != null && TryGetTextareaScrollbarMetrics(
                    scrollbarBox.ContentRect, geo.Lines.Count,
                    geo.Font.GetHeight(MeasureGraphics), _textareaScrollLine,
                    out var metrics))
            {
                // The scrollbar owns this gesture. A prior field drag can still
                // be marked active if the mouse crossed the textarea edge before
                // the button release reached the canvas; never let that stale
                // state reposition the text caret during scrollbar use.
                _fieldDragging = false;
                _fieldDragPointerFrame = null;
                _fieldDragAutoScrollTimer.Stop();
                _lastFieldClickElement = null;
                _lastFieldClickFrame = null;
                _fieldClickCount = 0;

                if (scrollbarY < metrics.ThumbTop ||
                    scrollbarY > metrics.ThumbTop + metrics.ThumbHeight)
                {
                    float desiredTop = Math.Clamp(
                        scrollbarY - metrics.ThumbHeight / 2f,
                        metrics.TrackY + 1f,
                        metrics.TrackY + 1f + metrics.Travel);
                    _textareaScrollLine = Math.Clamp(
                        metrics.MaxScrollLine <= 0 || metrics.Travel <= 0.01f
                            ? 0
                            : (int)Math.Round(
                                (desiredTop - (metrics.TrackY + 1f)) /
                                metrics.Travel * metrics.MaxScrollLine),
                        0, metrics.MaxScrollLine);
                    _textareaScrollbarGrabOffset = metrics.ThumbHeight / 2f;
                }
                else
                {
                    _textareaScrollbarGrabOffset = Math.Clamp(
                        scrollbarY - metrics.ThumbTop, 0f, metrics.ThumbHeight);
                }

                PersistFocusedTextareaScrollState();
                _textareaScrollbarDragging = true;
                _textareaScrollbarDragFrame = _focusedInputFrame;
                Capture = true;
                Invalidate();
                return;
            }
        }

        if (e.Button == MouseButtons.Left &&
            TryGetSelectScrollbarPoint(x, y, out var selectScrollbar,
                out var selectScrollbarBox, out var selectScrollbarFrame,
                out _, out float selectScrollbarY))
        {
            int visibleRows = GetSelectVisibleRows(selectScrollbar);
            int optionCount = selectScrollbar.Descendants().OfType<DomElement>()
                .Count(o => o.TagName == "option");
            int maxScroll = Math.Max(0, optionCount - visibleRows);
            float trackY = selectScrollbarBox.ContentRect.Top + 1f;
            float trackHeight = Math.Max(1f, selectScrollbarBox.ContentRect.Height - 2f);
            float thumbHeight = Math.Max(10f, trackHeight * visibleRows /
                Math.Max(1, optionCount));
            float travel = Math.Max(1f, trackHeight - thumbHeight);
            int currentScroll = GetSelectScrollOffset(selectScrollbar);
            float thumbTop = trackY + travel * currentScroll / Math.Max(1, maxScroll);

            if (selectScrollbarY < thumbTop || selectScrollbarY > thumbTop + thumbHeight)
            {
                float desiredTop = Math.Clamp(selectScrollbarY - thumbHeight / 2f,
                    trackY, trackY + travel);
                currentScroll = Math.Clamp(
                    (int)Math.Round((desiredTop - trackY) / travel * maxScroll),
                    0, maxScroll);
                thumbTop = trackY + travel * currentScroll / Math.Max(1, maxScroll);
                _selectScrollbarGrabOffset = thumbHeight / 2f;
                _selectScrollOffsets[selectScrollbar] = currentScroll;
                RerenderNow();
            }
            else
            {
                _selectScrollbarGrabOffset = Math.Clamp(
                    selectScrollbarY - thumbTop, 0f, thumbHeight);
            }

            _selectScrollbarDragging = true;
            _selectScrollbarDragSelect = selectScrollbar;
            _selectScrollbarDragFrame = selectScrollbarFrame;
            Capture = true;
            Invalidate();
            return;
        }

        // Frame documents have their own layout tree. Resolve controls and
        // events in the deepest frame, not against the page-level <frame> box.
        if (TryHitFrame(x, y, out var frameHit))
        {
            var frameView = frameHit.View;
            var previousFocus = FindFocusedDocument();
            _keyboardFocusFrame = frameView;
            _hasKeyboardFocusContext = true;
            var frameElement = HitTestDeepestBox(frameView.RootBox, frameHit.LocalX, frameHit.LocalY)?.Element;

            if (_focusedInput != null && !ReferenceEquals(frameElement, _focusedInput))
                BlurField();

            if (previousFocus.Document != null &&
                !ReferenceEquals(previousFocus.Document, frameView.Document) &&
                previousFocus.Element != null &&
                ReferenceEquals(previousFocus.Document.FocusedElement, previousFocus.Element))
            {
                if (ReferenceEquals(_focusedInput, previousFocus.Element))
                    BlurField(updateCssFocus: false);
                else
                    previousFocus.Interpreter?.FireEvent(previousFocus.Element, "onblur");
                UpdateCssInteractionState(previousFocus.Document,
                    previousFocus.Document.HoveredElement,
                    previousFocus.Document.ActiveElement, null);
            }

            var frameFocusedElement = frameView.Document.FocusedElement;
            if (frameFocusedElement != null &&
                !IsSameOrAncestor(frameFocusedElement, frameElement))
            {
                if (ReferenceEquals(_focusedInput, frameFocusedElement))
                    BlurField(updateCssFocus: false);
                else
                    frameView.Interpreter?.FireEvent(frameFocusedElement, "onblur");
                UpdateCssInteractionState(frameView.Document,
                    frameView.Document.HoveredElement,
                    frameView.Document.ActiveElement, null);
            }

            // Buttons and other form controls inside a frame get the same
            // Win95 press-in state as controls on the top-level document.
            // The renderer is given the frame-local pressed element below.
            if (frameElement != null && IsControlElement(frameElement))
            {
                if (frameElement.HasAttr("disabled")) return;
                if (IsEditableField(frameElement))
                {
                    var frameFieldBox = FindBoxForElement(frameView.RootBox, frameElement);
                    if (frameFieldBox != null &&
                        HandleEditableFieldMouseDown(frameElement, frameFieldBox,
                            frameHit.LocalX, frameHit.LocalY, frameView,
                            frameView.Interpreter ?? _jsInterpreter, e))
                    {
                        _focusedFrame = frameHit.Box;
                        return;
                    }
                }

                if (!IsPageSelectableControl(frameElement))
                {
                    _pressedControl = frameElement;
                    _pressedControlFrame = frameView;
                    _focusedFrame = frameHit.Box;
                    UpdateCssInteractionState(frameView.Document, frameView.Document.HoveredElement,
                        frameElement, frameView.Document.FocusedElement, relayout: false);
                    Capture = true;
                    RepaintControlNow(frameView.Document, frameElement);
                    return;
                }

                // Keep the native-looking pressed state for buttons/selects,
                // but do not return: drag selection must still be able to use
                // the control as a selectable range box.
                _pressedControl = frameElement;
                _pressedControlFrame = frameView;
                _focusedFrame = frameHit.Box;
                UpdateCssInteractionState(frameView.Document, frameView.Document.HoveredElement,
                    frameElement, frameView.Document.FocusedElement, relayout: false);
            }

            // A pressed link is a paint-only interaction. Re-running layout for
            // :active changes can move inline text by a fractional pixel, so
            // keep the existing geometry frozen while the pointer is held.
            var frameLinkAnchor = frameElement != null && frameElement.TagName == "a"
                ? frameElement
                : frameElement != null ? FindAncestor(frameElement, "a") : null;
            if (frameLinkAnchor != null && frameLinkAnchor.HasAttr("href"))
            {
                // A link press is an activation gesture, not a text-selection
                // gesture. The old path continued into the selection setup
                // below, so a tiny pointer drift while holding the link created
                // a selection highlight and could make the link appear to jump.
                // Cancel any in-progress page selection, freeze the existing
                // layout geometry, and capture the pointer exclusively for the
                // pressed link until mouse-up.
                CancelPageTextSelectionForPointerInteraction();
                _pressedControl = frameLinkAnchor;
                _pressedControlFrame = frameView;
                _focusedFrame = frameHit.Box;
                UpdateCssInteractionState(frameView.Document, frameView.Document.HoveredElement,
                    frameLinkAnchor, frameView.Document.FocusedElement, relayout: false);
                Capture = true;
                Invalidate();
                return;
            }

            // Text selection inside a frame uses the frame's own document
            // and interpreter context.
            var frameTextHit = HitTestTextPosition(frameView.RootBox, frameHit.LocalX, frameHit.LocalY);
            if (frameTextHit != null)
            {
                var frameTextAnchor = frameTextHit.Value.Box;
                int frameTextOffset = frameTextHit.Value.Offset;
                _focusedFrame = frameHit.Box;
                _selStart = e.Location;
                long frameNow = clickTicks;
                var frameTextClickIdentity = GetTextClickIdentity(frameTextAnchor);
                bool continuingFrameTextClick =
                    _lastTextClickFrame == frameView &&
                    ReferenceEquals(frameTextClickIdentity, _lastTextClickElement) &&
                    frameNow - _lastTextClickTicks <= SystemInformation.DoubleClickTime &&
                    Math.Abs(e.X - _lastTextClickPoint.X) <= Math.Max(SystemInformation.DoubleClickSize.Width, 8) &&
                    Math.Abs(e.Y - _lastTextClickPoint.Y) <= Math.Max(SystemInformation.DoubleClickSize.Height, 8);
                int frameEventClicks = Math.Clamp(e.Clicks, 1, 3);
                _textClickCount = continuingFrameTextClick
                    ? Math.Min(3, Math.Max(_textClickCount + 1, frameEventClicks))
                    : frameEventClicks;
                _lastTextClickBox = frameTextAnchor;
                _lastTextClickElement = GetTextClickIdentity(frameTextAnchor);
                _lastTextClickFrame = frameView;
                _lastTextClickPoint = e.Location;
                _lastTextClickTicks = frameNow;

                if (_textClickCount >= 3)
                {
                    _selectionFrame = frameView;
                    SelectTextBlock(frameTextAnchor);
                    _selecting = false;
                    _suppressNextMouseUp = true;
                    Invalidate();
                    return;
                }
                if (_textClickCount == 2)
                {
                    _selectionFrame = frameView;
                    SelectWordAt(frameTextAnchor, frameTextOffset);
                    _selecting = false;
                    // Keep the two-click sequence alive until the third MouseDown.
                    _suppressNextMouseUp = true;
                    Invalidate();
                    return;
                }

                _selectionFrame = null;
                _selAnchor = _selFocus = null;
                _selAnchorOffset = _selFocusOffset = 0;
                _pendingSelectionAnchor = frameTextAnchor;
                _pendingSelectionAnchorOffset = frameTextOffset;
                _pendingSelectionFrame = frameView;
                _selecting = !scriptOwnsDrag;
                Capture = true;
                Invalidate();
                return;
            }
        }

        _focusedFrame = null;
        _keyboardFocusFrame = null;
        _hasKeyboardFocusContext = true;
        var fixedHit = HitTestFixedPositionedBox(
            x - PaintScrollX, y - PaintScrollY);
        if (fixedHit != null)
        {
            x -= PaintScrollX;
            y -= PaintScrollY;
        }
        var deepest = fixedHit ?? HitTestDeepestBox(_rootBox, x, y);
        var el = deepest?.Element;
        var linkAnchor = el != null && el.TagName == "a"
            ? el
            : el != null ? FindAncestor(el, "a") : null;
        if (linkAnchor is { } activeLink && activeLink.HasAttr("href"))
        {
            // A link press ends any focused form-control session first. The
            // focused-field overlay is a live layer; leaving it alive while the
            // page link turns red makes the old caret/selection look like a
            // second, random highlight beside the field.
            if (_focusedInput != null)
                BlurField();

            var previousFocus = currentDocument.FocusedElement;
            // Keep the layout tree stable during an :active press. Renderer
            // already resolves legacy ALINK from ActiveElement, so this needs
            // no reflow just to turn the link red. More importantly, do not
            // fall through into page-text selection while the link is held.
            // That was the source of the tiny link shift + stray highlights.
            CancelPageTextSelectionForPointerInteraction();
            _pressedControl = activeLink;
            _pressedControlFrame = null;
            UpdateCssInteractionState(currentDocument, _lastHoveredElement, activeLink, activeLink,
                relayout: false);
            if (!ReferenceEquals(previousFocus, activeLink))
            {
                if (previousFocus != null)
                    _jsInterpreter?.FireEvent(previousFocus, "onblur");
                _jsInterpreter?.FireEvent(activeLink, "onfocus");
            }
            Capture = true;
            Invalidate();
            return;
        }
        var previouslyFocused = currentDocument.FocusedElement;
        if (previouslyFocused != null &&
            !ReferenceEquals(previouslyFocused, _focusedInput))
            _jsInterpreter?.FireEvent(previouslyFocused, "onblur");
        UpdateCssInteractionState(currentDocument, _lastHoveredElement, el, _focusedInput,
            relayout: false);

        // Clicking anywhere other than the focused control itself blurs it.
        if (_focusedInput != null && !ReferenceEquals(el, _focusedInput))
            BlurField();

        if (el != null && IsControlElement(el))
        {
            if (el.HasAttr("disabled"))
                return;

            if (IsEditableField(el))
            {
                if (HandleEditableFieldMouseDown(el, deepest!, x, y, null, _jsInterpreter, e))
                    return;
                return;
            }

            FocusTabStop(el, null);

            // Paint the native-looking Win95 press immediately.  The chrome is
            // recorded into the cached display list, so merely invalidating the
            // control is not enough after changing PressedElement.
            _pressedControl = el;
            _pressedControlFrame = null;
            RepaintControlNow(_document, el);

            if (!IsPageSelectableControl(el))
            {
                // Push buttons and other activation-only controls must own the
                // pointer until mouse-up so their click is delivered reliably.
                Capture = true;
                return;
            }

            // Selectable controls still fall through to the page range model so
            // dragging can select their label instead of suppressing selection.
        }

        // Page text selection drag.  FIX: a fresh press on blank space used
        // to leave the previous selection highlighted forever.
        _selStart = e.Location;
        var textHit = HitTestTextPosition(_rootBox, x, y);
        var anchor = textHit?.Box;
        int anchorOffset = textHit?.Offset ?? 0;
        // A triple click beside the text in a cell still selects its line.
        var clickedLine = anchor ?? NearestTextInCell(deepest, y);
        long now = clickTicks;
        var textClickIdentity = GetTextClickIdentity(clickedLine);
        bool continuingTextClick = clickedLine != null &&
            _lastTextClickFrame == null &&
            ReferenceEquals(textClickIdentity, _lastTextClickElement) &&
            now - _lastTextClickTicks <= SystemInformation.DoubleClickTime &&
            Math.Abs(e.X - _lastTextClickPoint.X) <= Math.Max(SystemInformation.DoubleClickSize.Width, 8) &&
            Math.Abs(e.Y - _lastTextClickPoint.Y) <= Math.Max(SystemInformation.DoubleClickSize.Height, 8);
        int eventClicks = Math.Clamp(e.Clicks, 1, 3);
        _textClickCount = continuingTextClick
            ? Math.Min(3, Math.Max(_textClickCount + 1, eventClicks))
            : eventClicks;
        Retro96.DebugLog.Write($"text-click count={_textClickCount} clicks={e.Clicks} " +
            $"gap={now - _lastTextClickTicks}ms block={textClickIdentity?.TagName}");
        _lastTextClickBox = clickedLine;
        _lastTextClickElement = textClickIdentity;
        _lastTextClickFrame = null;
        _lastTextClickPoint = e.Location;
        _lastTextClickTicks = now;

        if (clickedLine != null && _textClickCount >= 2)
            _selectionFrame = null;
        if (clickedLine != null && _textClickCount >= 3)
        {
            SelectTextBlock(clickedLine);
            _selecting = false;
            _suppressNextMouseUp = true;
            Invalidate();
            return;
        }
        if (anchor != null && _textClickCount == 2)
        {
            SelectWordAt(anchor, anchorOffset);
            _selecting = false;
            // Preserve the two-click sequence so the third physical click can
            // promote it to triple-click even when WinForms reports Clicks=1.
            _suppressNextMouseUp = true;
            Invalidate();
            return;
        }
        _pendingSelectionAnchor = anchor;
        _pendingSelectionAnchorOffset = anchorOffset;
        _pendingSelectionFrame = null;
        _selecting = anchor != null && !scriptOwnsDrag;
        if (_selecting) Capture = true;
        Invalidate();
    }

    private bool TryBeginEmbeddedInput(float x, float y, MouseEventArgs e)
    {
        if (_rootBox == null || _document == null || EmbeddedInputDispatcher == null) return false;
        var box = HitTestDeepestBox(_rootBox, x, y);
        var element = box?.Element;
        if (element?.TagName != "embed") return false;
        var old = _focusedEmbeddedElement;
        if (!ReferenceEquals(old, element))
        {
            if (old != null) SendEmbeddedInput(old, new EmbeddedInputEvent(EmbeddedInputEventKind.FocusLost));
            _focusedEmbeddedElement = element;
            SendEmbeddedInput(element, new EmbeddedInputEvent(EmbeddedInputEventKind.FocusGained));
        }
        _pressedEmbeddedElement = element;
        SendEmbeddedInput(element, MakeEmbeddedMouseEvent(EmbeddedInputEventKind.MouseDown, e, box!, x, y));
        return true;
    }

    private void SendEmbeddedFocus(bool gained)
    {
        if (_focusedEmbeddedElement == null) return;
        SendEmbeddedInput(_focusedEmbeddedElement, new EmbeddedInputEvent(
            gained ? EmbeddedInputEventKind.FocusGained : EmbeddedInputEventKind.FocusLost));
    }

    private void SendEmbeddedInput(DomElement element, EmbeddedInputEvent ev)
    {
        try { EmbeddedInputDispatcher?.Invoke(element, ev); } catch (Exception ex) { Retro96.DebugLog.WriteException("EmbeddedInput", ex); }
    }

    private bool TryGetEmbeddedBox(DomElement element, out LayoutBox box)
    {
        box = null!;
        if (_rootBox == null) return false;
        box = FindBoxForElement(_rootBox, element)!;
        return box != null;
    }

    private EmbeddedInputEvent MakeEmbeddedMouseEvent(EmbeddedInputEventKind kind, MouseEventArgs e, LayoutBox box, float x, float y)
    {
        return new EmbeddedInputEvent(kind,
            X: Math.Max(0, (int)Math.Round(x - box.X)),
            Y: Math.Max(0, (int)Math.Round(y - box.Y)),
            Button: (int)e.Button,
            WheelDelta: kind == EmbeddedInputEventKind.MouseWheel ? e.Delta : 0,
            Shift: (ModifierKeys & Keys.Shift) != 0,
            Control: (ModifierKeys & Keys.Control) != 0,
            Alt: (ModifierKeys & Keys.Alt) != 0);
    }

    private void UpdateCursorForHit(
        DomElement? element, FrameView? hoverFrame, FrameHit frameHit, DomDocument doc,
        bool overTextareaScrollbar, bool overSelectScrollbar, float x, float y)
    {
        var hoverAnchor = element != null && element.TagName == "a"
            ? element
            : element != null ? FindAncestor(element, "a") : null;

        if (overTextareaScrollbar || overSelectScrollbar)
        {
            Cursor = Cursors.Default;
            SetStatus("");
            return;
        }

        CursorValue cssCursor = element?.Style?.Cursor ?? CursorValue.Auto;
        if (cssCursor != CursorValue.Auto)
        {
            Cursor = cssCursor switch
            {
                CursorValue.Crosshair => Cursors.Cross,
                CursorValue.Default => Cursors.Default,
                CursorValue.Pointer => Cursors.Hand,
                CursorValue.Move => Cursors.SizeAll,
                CursorValue.EResize or CursorValue.WResize => Cursors.SizeWE,
                CursorValue.NResize or CursorValue.SResize => Cursors.SizeNS,
                CursorValue.NeResize or CursorValue.SwResize => Cursors.SizeNESW,
                CursorValue.NwResize or CursorValue.SeResize => Cursors.SizeNWSE,
                CursorValue.Text => Cursors.IBeam,
                CursorValue.Wait => Cursors.WaitCursor,
                CursorValue.Help => Cursors.Help,
                _ => Cursors.Default
            };
            SetStatus("");
            return;
        }

        if (hoverAnchor != null && hoverAnchor.HasAttr("href"))
        {
            Cursor = Cursors.Hand;
            try
            {
                var baseUrl = doc.BaseUrl;
                string href = hoverAnchor.GetAttr("href")!;
                SetStatus(ReferenceEquals(element, _linkStatusElement) ? _linkStatus
                    : baseUrl != null && baseUrl.Scheme == "file"
                    ? FileUrls.Resolve(baseUrl, href)
                    : baseUrl?.Resolve(href).ToAbsolute() ?? "");
            }
            catch { SetStatus(""); }
            return;
        }

        if (element?.TagName == "input" &&
            element.GetAttrOrDefault("type", "text").Trim()
                .Equals("image", StringComparison.OrdinalIgnoreCase))
        {
            Cursor = Cursors.Hand;
            SetStatus("");
            return;
        }

        bool overText = IsEditableField(element) ||
            (hoverFrame != null
                ? HitTestTextBox(hoverFrame.RootBox, frameHit.LocalX, frameHit.LocalY) != null
                : (_rootBox != null && HitTestTextBox(_rootBox, x, y) != null));
        Cursor = overText ? Cursors.IBeam : Cursors.Default;

        SetStatus(RestingStatus(hoverFrame?.Interpreter ?? _jsInterpreter));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _inputModifiers = Control.ModifierKeys;
        using var timing = Retro96.DebugLog.Time("mousemove");
        base.OnMouseMove(e);
        // A pressed link owns the mouse gesture from down to up.  Do not run
        // hover hit-testing or text-selection logic while it is captured: a
        // tiny pointer drift must never synthesize a selection or alter active
        // link geometry.
        if (_pressedControl?.TagName == "a" && _pressedControl.HasAttr("href") && Capture)
        {
            Invalidate();
            return;
        }

        // The rest is engine work (hit tests, hover restyle, selection);
        // coalesce into the newest move through the engine queue so a
        // pointer storm cannot queue unbounded batches. UI-owned drag state
        // is read inside the batch (it only changes on UI-thread input).
        float mx = e.X, my = e.Y;
        _pendingMouseMove = (mx, my);
        if (_mouseMoveBatchQueued) return;
        _mouseMoveBatchQueued = true;
        if (!RunOnEngine(() =>
            {
                _mouseMoveBatchQueued = false;
                var pending = _pendingMouseMove;
                RunMouseMoveBatch(new MouseEventArgs(
                    MouseButtons.None, 0, (int)pending.X, (int)pending.Y, 0));
            }))
        {
            _mouseMoveBatchQueued = false;
        }
    }

    private (float X, float Y) _pendingMouseMove;
    private bool _mouseMoveBatchQueued;

    private void RunMouseMoveBatch(MouseEventArgs e)
    {

        if (_overflowDragElement != null && Capture)
        {
            UpdateOverflowScrollbarDrag(e.X / EffectiveZoom + PaintScrollX,
                                        e.Y / EffectiveZoom + PaintScrollY);
            return;
        }

        if (_topScrollbarDragAxis != null && Capture)
        {
            UpdateTopLevelScrollbarDrag(e.X, e.Y);
            return;
        }

        if (_pressedEmbeddedElement != null && Capture)
        {
            float px = e.X / EffectiveZoom + PaintScrollX;
            float py = e.Y / EffectiveZoom + PaintScrollY;
            if (TryGetEmbeddedBox(_pressedEmbeddedElement, out var eb))
                SendEmbeddedInput(_pressedEmbeddedElement, MakeEmbeddedMouseEvent(EmbeddedInputEventKind.MouseMove, e, eb, px, py));
            return;
        }

        if (_selectScrollbarDragging && _selectScrollbarDragSelect != null && Capture)
        {
            var root = _selectScrollbarDragFrame?.RootBox ?? _rootBox;
            if (root != null)
            {
                float px = e.X / EffectiveZoom + PaintScrollX;
                float py = e.Y / EffectiveZoom + PaintScrollY;
                float localY = py;
                if (_selectScrollbarDragFrame != null)
                {
                    if (!TryHitFrame(px, py, out var hit) ||
                        !ReferenceEquals(hit.View, _selectScrollbarDragFrame))
                        return;
                    localY = hit.LocalY;
                }

                var box = FindBoxForElement(root, _selectScrollbarDragSelect);
                if (box != null)
                {
                    int visibleRows = GetSelectVisibleRows(_selectScrollbarDragSelect);
                    int optionCount = _selectScrollbarDragSelect.Descendants().OfType<DomElement>()
                        .Count(o => o.TagName == "option");
                    int maxScroll = Math.Max(0, optionCount - visibleRows);
                    float trackY = box.ContentRect.Top + 1f;
                    float trackHeight = Math.Max(1f, box.ContentRect.Height - 2f);
                    float thumbHeight = Math.Max(10f, trackHeight * visibleRows /
                        Math.Max(1, optionCount));
                    float travel = Math.Max(1f, trackHeight - thumbHeight);
                    float thumbTop = Math.Clamp(localY - _selectScrollbarGrabOffset,
                        trackY, trackY + travel);
                    int scroll = Math.Clamp(
                        (int)Math.Round((thumbTop - trackY) / travel * maxScroll),
                        0, maxScroll);
                    if (_selectScrollOffsets.TryGetValue(_selectScrollbarDragSelect, out var old) && old == scroll)
                        return;
                    _selectScrollOffsets[_selectScrollbarDragSelect] = scroll;
                    RerenderNow();
                }
            }
            return;
        }

        if (_textareaHorizontalScrollbarDragging &&
            _focusedInput?.TagName == "textarea" && Capture)
        {
            var root = _textareaHorizontalScrollbarDragFrame?.RootBox ?? _rootBox;
            if (root != null)
            {
                float px = e.X / EffectiveZoom + PaintScrollX;
                float py = e.Y / EffectiveZoom + PaintScrollY;
                float localX = px;
                if (_textareaHorizontalScrollbarDragFrame != null)
                {
                    if (!TryHitFrame(px, py, out var hit) ||
                        !ReferenceEquals(hit.View, _textareaHorizontalScrollbarDragFrame))
                        return;
                    localX = hit.LocalX;
                }

                var box = FindBoxForElement(root, _focusedInput);
                if (box != null)
                {
                    var geo = GetTextareaGeometry(_focusedInput, box,
                        _textareaHorizontalScrollbarDragFrame);
                    if (geo != null && TryGetTextareaHorizontalScrollbarMetrics(
                            box.ContentRect, geo, _fieldScrollX, out var metrics))
                    {
                        float thumbLeft = Math.Clamp(
                            localX - _textareaHorizontalScrollbarGrabOffset,
                            metrics.TrackLeft + 1f,
                            metrics.TrackLeft + 1f + metrics.Travel);
                        _fieldScrollX = metrics.Travel <= 0.01f
                            ? 0f
                            : (thumbLeft - metrics.TrackLeft - 1f) /
                                metrics.Travel * metrics.MaxScroll;
                        PersistFocusedTextareaScrollState();
                        InvalidateFromBatch();
                    }
                }
            }
            return;
        }

        if (_textareaScrollbarDragging && _focusedInput?.TagName == "textarea" && Capture)
        {
            var root = _textareaScrollbarDragFrame?.RootBox ?? _rootBox;
            if (root != null)
            {
                float px = e.X / EffectiveZoom + PaintScrollX;
                float py = e.Y / EffectiveZoom + PaintScrollY;
                float localY = py;
                if (_textareaScrollbarDragFrame != null)
                {
                    if (!TryHitFrame(px, py, out var hit) ||
                        !ReferenceEquals(hit.View, _textareaScrollbarDragFrame))
                        return;
                    localY = hit.LocalY;
                }

                var box = FindBoxForElement(root, _focusedInput);
                if (box != null)
                {
                    var geo = GetTextareaGeometry(_focusedInput, box, _textareaScrollbarDragFrame);
                    if (geo != null && TryGetTextareaScrollbarMetrics(
                            box.ContentRect, geo.Lines.Count,
                            geo.Font.GetHeight(MeasureGraphics), _textareaScrollLine,
                            out var metrics))
                    {
                        float thumbTop = Math.Clamp(
                            localY - _textareaScrollbarGrabOffset,
                            metrics.TrackY + 1f,
                            metrics.TrackY + 1f + metrics.Travel);
                        _textareaScrollLine = metrics.MaxScrollLine <= 0 ||
                            metrics.Travel <= 0.01f
                            ? 0
                            : Math.Clamp(
                                (int)Math.Round(
                                    (thumbTop - (metrics.TrackY + 1f)) /
                                    metrics.Travel * metrics.MaxScrollLine),
                                0, metrics.MaxScrollLine);
                        PersistFocusedTextareaScrollState();
                        InvalidateFromBatch();
                    }
                }
            }
            return;
        }

        if (_embeddedMidiVolumeDragging && _embeddedMidiElement != null && _embeddedMidiRect != RectangleF.Empty)
        {
            float x = e.X / EffectiveZoom + PaintScrollX;
            var box = FindBoxForElement(_rootBox!, _embeddedMidiElement);
            if (box != null)
            {
                float buttonW = Math.Min(46f, Math.Max(34f, (_embeddedMidiRect.Width - 18f) * 0.28f));
                float sliderLeft = 5f + buttonW + 4f + buttonW + 7f;
                float sliderRight = _embeddedMidiRect.Width - 7f;
                if (sliderRight > sliderLeft + 20f)
                {
                    int volume = (int)Math.Round(Math.Clamp(
                        (x - (_embeddedMidiRect.X + sliderLeft)) / (sliderRight - sliderLeft), 0f, 1f) * 100f);
                    if (volume != _embeddedMidiVolume)
                    {
                        _embeddedMidiVolume = volume;
                        _embeddedMidiPressedAction = "volume:" + volume;
                        EmbeddedMidiControlRequested?.Invoke(_embeddedMidiPressedAction);
                        InvalidateFromBatch();
                    }
                }
            }
            return;
        }

        if (_frameScrollbarDragView != null && _frameScrollbarDragBox != null && Capture)
        {
            float pointer = _frameScrollbarDragAxis == FrameScrollbarAxis.Vertical
                ? e.Y / EffectiveZoom + PaintScrollY
                : e.X / EffectiveZoom + PaintScrollX;
            var metrics = GetFrameScrollMetrics(_frameScrollbarDragBox, _frameScrollbarDragView);
            float trackLength = _frameScrollbarDragAxis == FrameScrollbarAxis.Vertical
                ? metrics.VerticalTrackLength
                : metrics.HorizontalTrackLength;
            float thumbLength = _frameScrollbarDragAxis == FrameScrollbarAxis.Vertical
                ? metrics.VerticalThumbLength
                : metrics.HorizontalThumbLength;
            float travel = Math.Max(1f, trackLength - thumbLength);
            float delta = pointer - _frameScrollbarDragStartPointer;
            float maxScroll = _frameScrollbarDragAxis == FrameScrollbarAxis.Vertical
                ? metrics.MaxScrollY : metrics.MaxScrollX;
            float ratio = maxScroll <= 0 ? 0 : Math.Clamp(delta / travel, -1f, 1f);
            if (_frameScrollbarDragAxis == FrameScrollbarAxis.Vertical)
                _frameScrollbarDragView.Scroll.Y = Math.Clamp(
                    _frameScrollbarDragStartScroll + ratio * maxScroll, 0f, maxScroll);
            else
                _frameScrollbarDragView.Scroll.X = Math.Clamp(
                    _frameScrollbarDragStartScroll + ratio * maxScroll, 0f, maxScroll);
            RecomposeFrameTree(_frameScrollbarDragView);
            return;
        }

        if (_fieldDragging && _focusedInput != null && _rootBox != null)
        {
            float canvasX = e.X / EffectiveZoom + PaintScrollX;
            float canvasY = e.Y / EffectiveZoom + PaintScrollY;

            // A textarea's scrollbar overlays the same layout face as its text.
            // Once the pointer reaches that gutter, the scrollbar—not text
            // selection—owns the pointer. Otherwise the live field-drag path
            // keeps converting the pointer into a new caret position while the
            // user is trying to grab or move the scrollbar.
            if (_focusedInput.TagName == "textarea" &&
                TryGetFocusedTextareaScrollbarPoint(canvasX, canvasY,
                    out _, out _, out _))
            {
                _fieldDragAutoScrollTimer.Stop();
                return;
            }

            if (_focusedInputFrame != null)
            {
                if (TryHitFrame(canvasX, canvasY, out var fieldHit) &&
                    ReferenceEquals(fieldHit.View, _focusedInputFrame))
                {
                    var box = FindBoxForElement(fieldHit.View.RootBox, _focusedInput);
                    if (box != null)
                        UpdateFieldDragSelection(_focusedInput, box, fieldHit.LocalX, fieldHit.LocalY, fieldHit.View);
                    _fieldDragPointerFrame = fieldHit.View;
                    _fieldDragPointerX = fieldHit.LocalX;
                    _fieldDragPointerY = fieldHit.LocalY;
                    _fieldDragAutoScrollTimer.Start();
                    return;
                }

                // Pointer may leave the field itself while remaining over its
                // frame. Keep converting the pointer into frame-local space so
                // dragging past the right edge can still autoscroll the input.
                _fieldDragPointerFrame = _focusedInputFrame;
                _fieldDragAutoScrollTimer.Start();
                UpdateFieldDragSelectionFromCanvasPoint(canvasX, canvasY);
                return;
            }

            var topBox = FindBoxForElement(_rootBox, _focusedInput);
            if (topBox != null)
            {
                _fieldDragPointerFrame = null;
                UpdateFieldDragSelection(_focusedInput, topBox, canvasX, canvasY, null);
                _fieldDragPointerX = canvasX;
                _fieldDragPointerY = canvasY;
                _fieldDragAutoScrollTimer.Start();
            }
            return;
        }

        if (_selecting)
        {
            // Links are intercepted before selection starts. Other
            // text-bearing controls are intentionally allowed to participate
            // in the page selection drag.
            float x = e.X / EffectiveZoom + PaintScrollX;
            float y = e.Y / EffectiveZoom + PaintScrollY;
            LayoutBox? f = null;
            LayoutBox selectionRoot = _rootBox!;
            var fixedSelectionRoot = HitTestFixedPositionedBox(
                x - PaintScrollX, y - PaintScrollY);
            if (fixedSelectionRoot != null)
            {
                x -= PaintScrollX;
                y -= PaintScrollY;
                selectionRoot = FindTopLevelFixedPositionedBox(fixedSelectionRoot) ??
                    fixedSelectionRoot;
            }
            // Committed together with the box below, so a paint never pairs a
            // new offset with the old box.
            int focusOffset = _selFocusOffset;
            var selectionView = _selectionFrame ?? _pendingSelectionFrame;
            if (selectionView != null)
            {
                // Use the recursive frame hit result here. Looking the frame
                // box up only in _frames fails for nested frames because their
                // boxes live in the parent's ChildFrames collection. That made
                // drag-selection work in a top-level frame but stop updating as
                // soon as the pointer was inside a nested frame.
                if (TryHitFrame(x, y, out var selectionHit) &&
                    ReferenceEquals(selectionHit.View, selectionView))
                {
                    var localHit = HitTestTextPosition(selectionHit.View.RootBox,
                        selectionHit.LocalX, selectionHit.LocalY);
                    if (localHit != null)
                    {
                        f = localHit.Value.Box;
                        focusOffset = localHit.Value.Offset;
                    }
                    else
                    {
                        if (_pendingSelectionAnchor?.BoxType == BoxType.Replaced &&
                            IsPageSelectableControl(_pendingSelectionAnchor.Element))
                        {
                            f = _selFocus ?? _pendingSelectionAnchor;
                        }
                        else
                        {
                            var nearest = FindNearestSelectionPosition(selectionView.RootBox, selectionHit.LocalX, selectionHit.LocalY);
                            if (nearest != null)
                            {
                                f = nearest.Value.Box;
                                focusOffset = nearest.Value.Offset;
                            }
                            else
                            {
                                f = _selFocus;
                            }
                        }
                    }
                }
            }
            else if (_rootBox != null)
            {
                var pageHit = HitTestTextPosition(selectionRoot, x, y);
                if (pageHit != null)
                {
                    f = pageHit.Value.Box;
                    focusOffset = pageHit.Value.Offset;
                }
                else
                {
                    // When the pointer crosses a control bevel, table gutter, or
                    // whitespace gap, keep a deterministic endpoint rather than
                    // allowing the range to become null. The nearest range box
                    // gives drag-selection a stable continuation point and is
                    // especially important for <select> text.
                    if (_pendingSelectionAnchor?.BoxType == BoxType.Replaced &&
                        IsPageSelectableControl(_pendingSelectionAnchor.Element))
                    {
                        f = _selFocus ?? _pendingSelectionAnchor;
                    }
                    else
                    {
                        var nearest = FindNearestSelectionPosition(selectionRoot, x, y);
                        if (nearest != null)
                        {
                            f = nearest.Value.Box;
                            focusOffset = nearest.Value.Offset;
                        }
                        else
                        {
                            f = _selFocus;
                        }
                    }
                }
            }

            if (f != null)
                (f, focusOffset) = SnapOffWhitespace(f, focusOffset);

            bool moved = Math.Abs(e.X - _selStart.X) + Math.Abs(e.Y - _selStart.Y) > 4;
            if (moved && !_dragMoved)
            {
                _dragMoved = true;
                lock (_selectionLock)
                {
                    _selectionFrame = _pendingSelectionFrame;
                    var anchor = _pendingSelectionAnchor;
                    int anchorOffset = _pendingSelectionAnchorOffset;
                    if (anchor != null)
                        (anchor, anchorOffset) = SnapOffWhitespace(anchor, anchorOffset);
                    _selAnchor = anchor;
                    _selAnchorOffset = anchorOffset;
                    _selFocus = f ?? anchor;
                    _selFocusOffset = f == null ? anchorOffset : focusOffset;
                }
                InvalidateFromBatch();
            }
            else if (_dragMoved && f != null &&
                     (f != _selFocus || focusOffset != _selFocusOffset))
            {
                lock (_selectionLock)
                {
                    _selFocus = f;
                    _selFocusOffset = focusOffset;
                }
                InvalidateFromBatch();
            }
            if (_dragMoved) _selectionAutoScrollTimer.Start();
            return;
        }

        if (_rootBox == null || _document == null) return;

        float mx = e.X / EffectiveZoom + PaintScrollX;
        float my = e.Y / EffectiveZoom + PaintScrollY;
        bool skipHoverRelayout = _skipHoverRelayoutOnceAfterZoom;

        DomElement? element;
        DomDocument doc = _document;
        FrameView? hoverFrame = null;
        FrameHit frameHit = default;

        using (Retro96.DebugLog.Time("hit-test"))
        {
            if (TryHitFrame(mx, my, out frameHit))
            {
                hoverFrame = frameHit.View;
                element = HitTestElement(hoverFrame.RootBox, frameHit.LocalX, frameHit.LocalY);
                doc = hoverFrame.Document;
            }
            else
            {
                element = HitTestElement(_rootBox, mx, my);
            }
        }

        bool overTextareaScrollbar = _focusedInput?.TagName == "textarea" &&
            TryGetFocusedTextareaScrollbarPoint(mx, my, out _, out _, out _);
        bool overSelectScrollbar = TryGetSelectScrollbarPoint(mx, my,
            out _, out _, out _, out _, out _);

        if (TryGetEditableFieldAtPoint(mx, my, out var cursorField, out _, out var cursorFrame, out var cursorHit))
        {
            element = cursorField;
            hoverFrame = cursorFrame;
            if (cursorFrame != null)
            {
                frameHit = cursorHit;
                doc = cursorFrame.Document;
            }
        }

        var moveInterpreter = hoverFrame?.Interpreter ?? _jsInterpreter;
        var moveTarget = element ??
            doc.ElementDescendants().FirstOrDefault(candidate => candidate.TagName == "body") ??
            doc.ElementDescendants().FirstOrDefault();
        if (moveInterpreter != null && moveTarget != null)
        {
            int clientX = hoverFrame != null
                ? (int)Math.Round(frameHit.ViewX)
                : (int)Math.Round(e.X / EffectiveZoom);
            int clientY = hoverFrame != null
                ? (int)Math.Round(frameHit.ViewY)
                : (int)Math.Round(e.Y / EffectiveZoom);
            using (Retro96.DebugLog.Time("js-mousemove"))
            {
                moveInterpreter.FireEvent(moveTarget, "onmousemove",
                    CreatePagedMouseEvent(moveInterpreter, "onmousemove", clientX, clientY, 0, hoverFrame));
            }
        }

        var hoverAnchor = element != null && element.TagName == "a"
            ? element
            : element != null ? FindAncestor(element, "a") : null;

        bool fieldInteraction = IsEditableField(element) || IsEditableField(doc.FocusedElement);
        bool pressedLinkInteraction = _pressedControl != null &&
            _pressedControl.HasAttr("href") && ReferenceEquals(_pressedControlFrame, hoverFrame);
        bool selectionInteraction = (_selAnchor != null && _selFocus != null) || _selectAllPage;
        bool interactionRelayout = !fieldInteraction && !pressedLinkInteraction &&
            !selectionInteraction && !skipHoverRelayout &&
            !IsZoomInteractionStabilizing;
        using (Retro96.DebugLog.Time("css-hover"))
        {
            UpdateCssInteractionState(doc, element, doc.ActiveElement, doc.FocusedElement,
                relayout: interactionRelayout);
        }
        using (Retro96.DebugLog.Time("cursor"))
        {
            UpdateCursorForHit(element, hoverFrame, frameHit, doc, overTextareaScrollbar, overSelectScrollbar, mx, my);
        }

        if (!ReferenceEquals(element, _lastHoveredElement) || !ReferenceEquals(hoverFrame, _lastHoveredFrame))
        {
            if (_lastHoveredElement != null)
            {
                var oldFrame = _lastHoveredFrame;
                var oldJs = oldFrame?.Interpreter ?? _jsInterpreter;
                int oldClientX = (int)Math.Round(e.X / EffectiveZoom);
                int oldClientY = (int)Math.Round(e.Y / EffectiveZoom);
                if (oldFrame != null)
                    TryGetFrameRelativeClientPoint(oldFrame, e.X / EffectiveZoom, e.Y / EffectiveZoom,
                        out oldClientX, out oldClientY);
                using (Retro96.DebugLog.Time("js-mouseout"))
                {
                    oldJs?.FireEvent(_lastHoveredElement, "onmouseout",
                        CreatePagedMouseEvent(oldJs, "onmouseout", oldClientX, oldClientY, 0, oldFrame));
                }
                SyncPageStatus(oldJs);
                bool hoverRelayout = !skipHoverRelayout &&
                    !IsZoomInteractionStabilizing &&
                    _selAnchor == null && _selFocus == null && !_selectAllPage;
                // Only the document being left: within one document the new
                // element is already set, and clearing it would undo :hover.
                var oldDoc = oldFrame?.Document ?? _document;
                if (!ReferenceEquals(oldDoc, doc))
                    UpdateCssInteractionState(oldDoc, null, oldDoc.ActiveElement,
                        oldDoc.FocusedElement, relayout: hoverRelayout);
            }
            if (element != null)
            {
                var hoverJs = hoverFrame?.Interpreter ?? _jsInterpreter;
                int hoverClientX = (int)Math.Round(e.X / EffectiveZoom);
                int hoverClientY = (int)Math.Round(e.Y / EffectiveZoom);
                if (hoverFrame != null)
                {
                    hoverClientX = (int)Math.Round(frameHit.ViewX);
                    hoverClientY = (int)Math.Round(frameHit.ViewY);
                }
                JsValue? handled;
                using (Retro96.DebugLog.Time("js-mouseover"))
                {
                    handled = hoverJs?.FireEvent(element, "onmouseover",
                        CreatePagedMouseEvent(hoverJs, "onmouseover", hoverClientX, hoverClientY, 0, hoverFrame));
                }
                var link = element.TagName == "a" ? element : FindAncestor(element, "a");
                bool overLink = link != null && link.HasAttr("href");
                _linkStatusElement = null;
                if (overLink && hoverJs != null &&
                    handled is { Type: JsType.Boolean } answer && answer.GetBool())
                {
                    _linkStatusElement = element;
                    _linkStatus = WindowString(hoverJs, "status");
                    _seenStatus.AddOrUpdate(hoverJs, _linkStatus);
                    SetStatus(_linkStatus);
                }
                else
                {
                    SyncPageStatus(hoverJs);
                    if (!overLink)
                        SetStatus(RestingStatus(hoverJs));
                }
            }
            _lastHoveredElement = element;
            _lastHoveredFrame = hoverFrame;
            // Hover state is baked into the published pictures.
            _framePublishedForCurrentLists = false;
        }
        if (skipHoverRelayout)
            _skipHoverRelayoutOnceAfterZoom = false;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _inputModifiers = Control.ModifierKeys;
        base.OnMouseUp(e);

        // UI-owned capture releases first (scrollbar drags); the rest is
        // engine work (click dispatch, press-state clear, selection).
        RunOnEngine(() => RunMouseUpBatch(e));
    }

    private void RunMouseUpBatch(MouseEventArgs e)
    {
        if (_overflowDragElement != null)
        {
            _overflowDragElement = null;
            SetCaptureFromBatch(false);
            return;
        }

        if (_topScrollbarDragAxis != null)
        {
            _topScrollbarDragAxis = null;
            _topScrollbarGrabOffset = 0f;
            SetCaptureFromBatch(false);
            Invalidate();
            return;
        }

        if (_frameScrollbarDragView != null)
        {
            _frameScrollbarDragBox = null;
            _frameScrollbarDragView = null;
            _frameScrollbarMouseDownHandled = false;
            SetCaptureFromBatch(false);
            Invalidate();
            return;
        }

        if (_frameScrollbarMouseDownHandled)
        {
            _frameScrollbarMouseDownHandled = false;
            SetCaptureFromBatch(false);
            return;
        }

        if (_textareaHorizontalScrollbarDragging)
        {
            _textareaHorizontalScrollbarDragging = false;
            _textareaHorizontalScrollbarDragFrame = null;
            SetCaptureFromBatch(false);
            PersistFocusedTextareaScrollState();
            return;
        }

        if (_textareaScrollbarDragging)
        {
            _textareaScrollbarDragging = false;
            _textareaScrollbarDragFrame = null;
            SetCaptureFromBatch(false);
            PersistFocusedTextareaScrollState();
            return;
        }

        if (_selectScrollbarDragging)
        {
            _selectScrollbarDragging = false;
            _selectScrollbarDragSelect = null;
            _selectScrollbarDragFrame = null;
            SetCaptureFromBatch(false);
            return;
        }

        if (e.Button == MouseButtons.Left)
            DispatchMouseButtonEvent("onmouseup", e.Location);

        if (_pressedEmbeddedElement != null)
        {
            var embed = _pressedEmbeddedElement;
            _pressedEmbeddedElement = null;
            float px = e.X / EffectiveZoom + PaintScrollX;
            float py = e.Y / EffectiveZoom + PaintScrollY;
            if (TryGetEmbeddedBox(embed, out var eb))
                SendEmbeddedInput(embed, MakeEmbeddedMouseEvent(EmbeddedInputEventKind.MouseUp, e, eb, px, py));
            SetCaptureFromBatch(false);
            return;
        }

        if (_embeddedMidiPressedAction != null)
        {
            string action = _embeddedMidiPressedAction;
            _embeddedMidiPressedAction = null;
            _embeddedMidiVolumeDragging = false;
            SetCaptureFromBatch(false);
            if (e.Button == MouseButtons.Left && action != "none")
                EmbeddedMidiControlRequested?.Invoke(action);
            return;
        }

        // FIX: releasing the mouse OFF a pressed button used to activate it
        // anyway — browsers cancel the click in that case.
        var pressedEl = _pressedControl;
        var pressedFrame = _pressedControlFrame;
        bool wasPressed = pressedEl != null;

        bool wasSelecting = _selecting;
        _selecting = false;
        SetCaptureFromBatch(false);

        // Release any pressed button bevel and clear :active in the same
        // document that received the mouse-down.
        if (pressedEl != null)
        {
            if (pressedFrame != null)
                UpdateCssInteractionState(pressedFrame.Document,
                    pressedFrame.Document.HoveredElement, null,
                    pressedFrame.Document.FocusedElement, relayout: false);
            else if (_document != null)
                UpdateCssInteractionState(_document, _document.HoveredElement, null,
                    _document.FocusedElement, relayout: false);
            bool pressedLink = pressedEl.TagName == "a" && pressedEl.HasAttr("href");
            _pressedControl = null;
            _pressedControlFrame = null;
            if (pressedLink)
                Invalidate();
            else
                RepaintControlNow(pressedFrame?.Document ?? _document, pressedEl);
        }

        if (_fieldDragging)
        {
            _fieldDragging = false;
            _fieldDragPointerFrame = null;
            _fieldDragAutoScrollTimer.Stop();
            // The field click was fully handled at mouse-down. Do not clear
            // the active state through a second full relayout here; doing so
            // moved textarea geometry after a page scroll.
            var focusDoc = _focusedInputFrame?.Document ?? _document;
            if (focusDoc != null && focusDoc.ActiveElement != null)
                UpdateCssInteractionState(focusDoc, focusDoc.HoveredElement,
                    null, focusDoc.FocusedElement, relayout: false);
            return;
        }

        // Selection releases are paint-only. Rebuilding layout here can replace
        // the boxes selected by the preceding MouseDown, so a triple-click
        // highlight flashes and disappears. Drag selection also keeps its exact
        // geometry until the next real interaction.
        if (_suppressNextMouseUp)
        {
            _suppressNextMouseUp = false;
            _dragMoved = false;
            return;
        }

        if (_dragMoved)
        {
            _dragMoved = false;
            return;
        }

        if (wasSelecting)
        {
            ClearPageSelection();
            Invalidate();
        }

        if (_document != null && _document.ActiveElement != null)
            UpdateCssInteractionState(_document, _document.HoveredElement, null, _document.FocusedElement,
                relayout: false);

        if (e.Button == MouseButtons.Right)
        {
            ShowContextMenu(e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left)
            return;

        if (wasPressed)
        {
            float ux = e.X / EffectiveZoom + PaintScrollX;
            float uy = e.Y / EffectiveZoom + PaintScrollY;
            DomElement? upEl = null;
            if (pressedFrame != null)
            {
                if (TryHitFrame(ux, uy, out var releaseHit) &&
                    ReferenceEquals(releaseHit.View, pressedFrame))
                    upEl = HitTestDeepestBox(pressedFrame.RootBox,
                        releaseHit.LocalX, releaseHit.LocalY)?.Element;
            }
            else if (_rootBox != null)
            {
                upEl = HitTestDeepestBox(_rootBox, ux, uy)?.Element;
            }
            if (upEl == null || !IsElementWithin(upEl, pressedEl!))
                return;   // released off the control — cancel activation
        }

        DispatchLeftClick(e.Location);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        // Clicks dispatch from OnMouseUp (browser-style activation).
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        _inputModifiers = Control.ModifierKeys;
        base.OnMouseDoubleClick(e);
        if (_rootBox == null || e.Button != MouseButtons.Left)
            return;

        float x = e.X / EffectiveZoom + PaintScrollX;
        float y = e.Y / EffectiveZoom + PaintScrollY;

        // Double-click inside an editable field: the primary mouse-down path
        // already performs the selection. Keep this WinForms event as a
        // compatibility fallback for both the page and nested frames.
        if (_focusedInput != null && _fieldClickCount == 2)
        {
            if (_focusedInputFrame != null &&
                TryHitFrame(x, y, out var fieldHit) &&
                ReferenceEquals(fieldHit.View, _focusedInputFrame))
            {
                var box = FindBoxForElement(fieldHit.View.RootBox, _focusedInput);
                if (box != null)
                {
                    int caret = FieldCaretFromPoint(_focusedInput, box, fieldHit.LocalX, fieldHit.LocalY, fieldHit.View);
                    SelectFieldWord(_focusedInput, ref caret, ref _fieldSelAnchor);
                    _fieldCaret = caret;
                    Invalidate();
                    return;
                }
            }
            else
            {
                var box = FindBoxForElement(_rootBox!, _focusedInput);
                if (box != null && box.BorderRect.Contains(x, y))
                {
                    int caret = FieldCaretFromPoint(_focusedInput, box, x, y);
                    SelectFieldWord(_focusedInput, ref caret, ref _fieldSelAnchor);
                    _fieldCaret = caret;
                    Invalidate();
                    return;
                }
            }
        }
    }

    private void SelectTextBlock(LayoutBox word)
    {
        if (word.BoxType == BoxType.Replaced && IsPageSelectableControl(word.Element))
        {
            _selAnchor = _selFocus = word;
            _selAnchorOffset = 0;
            _selFocusOffset = GetSelectionBoxTextLength(word);
            return;
        }

        LayoutBox? selectionRoot = _selectionFrame?.RootBox ?? _rootBox;
        if (selectionRoot == null) return;

        // Triple-click normally selects the surrounding text block.
        // <center> is a special 1990s-era container: it is often used as a
        // broad wrapper for several independent pieces of content, including
        // image / text / image constructions. Treating the whole <center> as
        // one semantic block therefore made a triple-click on a tiny label
        // select every text run in that wrapper (sometimes effectively the
        // whole page). For <center>, select only the clicked visual line.
        DomElement? scope = null;
        for (var node = word.Element; node != null; node = node.Parent as DomElement)
        {
            if (IsTripleClickBlockTag(node.TagName))
            {
                scope = node;
                break;
            }
        }

        List<LayoutBox> textBoxes = new();
        bool centerScope = scope?.TagName == "center";
        if (centerScope)
        {
            // <center> is a layout/alignment container rather than a reliable
            // text-selection paragraph. Keep only text boxes occupying the same
            // rendered line as the clicked text. This makes constructions such
            // as <img> Social Links <img> triple-clickable without pulling in
            // the rest of the page.
            float lineTolerance = Math.Max(2f, Math.Min(word.ContentRect.Height, 24f) * 0.5f);
            float lineTop = word.ContentRect.Top;
            textBoxes = EnumerateSelectionTree(selectionRoot)
                .Where(IsSelectionEligibleBox)
                .Where(b => IsElementWithin(b.Element, scope!))
                .Where(b => Math.Abs(b.ContentRect.Top - lineTop) <= lineTolerance)
                .ToList();

            // EnumerateSelectionTree already follows layout/DOM source order.
            // Keep that order so the ordinary range model can represent the
            // selected line without screen-coordinate reordering.

            // Do not install <center> as a semantic copy scope. Copying should
            // follow the exact selected text boxes above, not the center's full
            // InnerText.
            _selectionSemanticScope = null;
            _selectionSemanticScopeFrame = null;
        }
        else
        {
            if (scope != null)
            {
                _selectionSemanticScope = scope;
                _selectionSemanticScopeFrame = _selectionFrame;

                // Never rely on the scope element having a dedicated LayoutBox.
                // Inline formatting such as <p><font>...</font></p> and table text
                // can flatten the DOM across anonymous layout wrappers. The DOM
                // ancestry filter is stable and collects every fragmented word run
                // belonging to the same semantic block.
                textBoxes = EnumerateSelectionTree(selectionRoot)
                    .Where(IsSelectionEligibleBox)
                    .Where(b => IsElementWithin(b.Element, scope))
                    .ToList();

                var line = new List<LayoutBox>();
                bool hasWord = false;
                foreach (var box in EnumerateSelectionTree(selectionRoot))
                {
                    // No ancestry check: the <br>s made from <pre> newlines are detached.
                    // A table cell can hold loose text beside nested blocks.
                    bool nestedBlock = IsSelectionEligibleBox(box) && IsElementWithin(box.Element, scope) &&
                        !ReferenceEquals(GetTextClickIdentity(box), scope);
                    if (box.Element?.TagName == "br" || nestedBlock)
                    {
                        if (hasWord) break;
                        line.Clear();
                    }
                    else if (IsSelectionEligibleBox(box) && IsElementWithin(box.Element, scope))
                    {
                        line.Add(box);
                        hasWord |= ReferenceEquals(box, word);
                    }
                }

                // The semantic scope would highlight and copy the whole block.
                if (hasWord && line.Count < textBoxes.Count)
                {
                    textBoxes = line;
                    _selectionSemanticScope = null;
                    _selectionSemanticScopeFrame = null;
                }
            }
            else
            {
                // Legacy pages often put a sentence, inline link, and images
                // directly in <body> without a paragraph wrapper. In that case
                // there is no semantic block to select, so a triple click
                // selects the rendered line rather than only the clicked word
                // (or only the inline link).
                DomElement? lineContainer = null;
                for (var node = word.Element; node != null; node = node.Parent as DomElement)
                {
                    if (node.TagName is "body" or "html")
                    {
                        lineContainer = node;
                        break;
                    }
                }

                float lineTolerance = Math.Max(2f, Math.Min(word.ContentRect.Height, 24f) * 0.5f);
                float lineTop = word.ContentRect.Top;
                textBoxes = EnumerateSelectionTree(selectionRoot)
                    .Where(IsSelectionEligibleBox)
                    .Where(b => lineContainer == null ||
                        IsElementWithin(b.Element, lineContainer))
                    .Where(b => Math.Abs(b.ContentRect.Top - lineTop) <= lineTolerance)
                    .ToList();
                _selectionSemanticScope = null;
                _selectionSemanticScopeFrame = null;
            }
        }

        if (textBoxes.Count == 0)
        {
            // Final fallback for anonymous layout fragments: walk the layout
            // ancestors to the nearest semantic container, then keep the tree
            // order exactly as the range model expects.
            LayoutBox? container = null;
            for (var current = word; current != null; current = current.Parent)
            {
                if (current.Element != null &&
                    (IsTripleClickBlockTag(current.Element.TagName) ||
                     IsTripleClickInlineFallbackTag(current.Element.TagName)))
                {
                    container = current;
                    break;
                }
            }

            container ??= word;
            textBoxes = EnumerateSelectionTree(container)
                .Where(IsSelectionEligibleBox)
                .ToList();
        }

        // A triple click on normal text must select at least the clicked run even
        // when the surrounding element has no dedicated layout box.
        if (textBoxes.Count == 0 && IsSelectionEligibleBox(word))
            textBoxes.Add(word);

        // Painting looks both endpoints up among range boxes, which skip bare
        // whitespace. A line opening with the space after an <img> bullet would
        // otherwise be selected but never highlighted.
        textBoxes.RemoveAll(b => !IsSelectionRangeBox(b));
        if (textBoxes.Count == 0) return;

        _selAnchor = textBoxes[0];
        _selFocus = textBoxes[^1];
        _selAnchorOffset = 0;
        _selFocusOffset = GetSelectionBoxTextLength(_selFocus);
        Retro96.DebugLog.Write($"triple-select boxes={textBoxes.Count} " +
            $"semantic={_selectionSemanticScope?.TagName} clicked='{word.TextRun}' " +
            $"first='{_selAnchor.TextRun}' last='{_selFocus.TextRun}' rect={word.ContentRect}");
    }

    private void SelectWordAt(LayoutBox box, int offset)
    {
        _selectionSemanticScope = null;
        _selectionSemanticScopeFrame = null;
        if (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element))
        {
            int length = GetSelectionBoxTextLength(box);
            _selAnchor = _selFocus = box;
            _selAnchorOffset = 0;
            _selFocusOffset = length;
            return;
        }

        string text = box.TextRun ?? string.Empty;
        if (text.Length == 0) return;
        int p = Math.Clamp(offset, 0, text.Length - 1);
        if (char.IsWhiteSpace(text[p]))
        {
            int left = p - 1;
            while (left >= 0 && char.IsWhiteSpace(text[left])) left--;
            int right = p + 1;
            while (right < text.Length && char.IsWhiteSpace(text[right])) right++;
            if (left >= 0) p = left;
            else if (right < text.Length) p = right;
            else
            {
                _selAnchor = _selFocus = box;
                _selAnchorOffset = _selFocusOffset = 0;
                return;
            }
        }

        var kind = GetCharKind(text, p);
        int start = p;
        int end = p + 1;
        while (start > 0 && GetCharKind(text, start - 1) == kind) start--;
        while (end < text.Length && GetCharKind(text, end) == kind) end++;

        LayoutBox first = box, last = box;
        LayoutBox? root = _selectionFrame?.RootBox ?? _rootBox;
        if (kind == CharKind.Word && root != null)
        {
            // Inline tags split a word across boxes, as in <b>H</b>ello.
            var runs = EnumerateSelectionTree(root).Where(IsSelectionEligibleBox).ToList();
            int index = runs.IndexOf(box);
            for (int i = index - 1; i >= 0 && start == 0; i--)
            {
                string run = runs[i].TextRun!;
                if (!ContinuesWord(runs[i], first) || GetCharKind(run, run.Length - 1) != CharKind.Word)
                    break;
                first = runs[i];
                start = run.Length - 1;
                while (start > 0 && GetCharKind(run, start - 1) == CharKind.Word) start--;
            }
            for (int i = index + 1; index >= 0 && i < runs.Count && end == last.TextRun!.Length; i++)
            {
                string run = runs[i].TextRun!;
                if (!ContinuesWord(last, runs[i]) || GetCharKind(run, 0) != CharKind.Word)
                    break;
                last = runs[i];
                end = 1;
                while (end < run.Length && GetCharKind(run, end) == CharKind.Word) end++;
            }
        }

        _selAnchor = first;
        _selFocus = last;
        _selAnchorOffset = start;
        _selFocusOffset = end;
    }

    private enum CharKind { Space, Word, Punctuation }

    private static CharKind GetCharKind(string text, int i)
    {
        char c = text[i];
        if (char.IsWhiteSpace(c)) return CharKind.Space;
        if (char.IsLetterOrDigit(c) || c == '_' ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark)
            return CharKind.Word;
        bool apostrophe = (c is '\'' or '\u2019') && i > 0 && i + 1 < text.Length &&
                          char.IsLetter(text[i - 1]) && char.IsLetter(text[i + 1]);
        return apostrophe ? CharKind.Word : CharKind.Punctuation;
    }

    private static bool ContinuesWord(LayoutBox left, LayoutBox right) =>
        Math.Abs(left.ContentRect.Right - right.ContentRect.Left) < 1.5f &&
        left.ContentRect.Top < right.ContentRect.Bottom &&
        right.ContentRect.Top < left.ContentRect.Bottom &&
        ReferenceEquals(GetTextClickIdentity(left), GetTextClickIdentity(right));

    private readonly record struct TextSelectionHit(LayoutBox Box, int Offset);

    private static bool IsTripleClickBlockTag(string tag) => tag is
        "p" or "div" or "li" or "pre" or "blockquote" or
        "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or
        "td" or "th" or "dt" or "dd" or "center";

    private static bool IsInsideFixedPositionedBox(LayoutBox box)
    {
        for (var current = box; current != null; current = current.Parent)
        {
            if (current.Element?.Style?.Position == PositionValue.Fixed &&
                ReferenceEquals(current.Element.LayoutBox, current))
                return true;
        }
        return false;
    }

    private static bool IsTripleClickInlineFallbackTag(string tag) => tag is
        "font" or "b" or "strong" or "i" or "em" or "u" or "small" or
        "big" or "tt" or "s" or "strike" or "a";

    private static DomElement? GetTextClickIdentity(LayoutBox? box)
    {
        // Inline text is split into LayoutBoxes whose layout parents may be
        // anonymous. Follow the DOM parent chain to find the semantic block;
        // this is what makes triple-click work for <p><font>long text...</font>.
        DomElement? lineFallback = null;
        for (DomNode? node = box?.Element; node is DomElement element; node = element.Parent)
        {
            if (IsTripleClickBlockTag(element.TagName))
                return element;
            if (element.TagName is "body" or "html")
                lineFallback = element;
        }

        for (var current = box?.Parent; current != null; current = current.Parent)
        {
            if (current.Element is not DomElement element) continue;
            if (IsTripleClickBlockTag(element.TagName))
                return element;
            if (element.TagName is "body" or "html")
                lineFallback ??= element;
        }
        return lineFallback ?? box?.Element;
    }

    private TextSelectionHit? HitTestTextPosition(LayoutBox root, float x, float y)
    {
        // Selection dragging is a very hot mouse-move path. Resolve the deepest
        // hit first; the old code scanned every descendant for animated content
        // before doing the ordinary hit-test, which caused a visible lag spike
        // on long pages even for a tiny text selection.
        var deepest = HitTestDeepestBox(root, x, y);

        if (deepest != null)
        {
            // Selectable controls own their text source even when the deepest
            // layout box is a bevel/arrow child.
            var controlBox = FindPageSelectableControlBox(deepest);
            if (controlBox != null)
            {
                var hitRect = controlBox.BorderRect;
                var (cx, cy) = ToBoxSpace(controlBox, x, y);
                if (hitRect.Contains(cx, cy))
                    return new TextSelectionHit(controlBox, GetControlTextOffset(controlBox, cx, cy));
            }

            // Common case: the deepest hit is already the text fragment. Avoid a
            // second tree traversal during the drag. Marquee/blink text gets its
            // animated offset here when applicable.
            if (IsSelectionEligibleBox(deepest))
            {
                var rect = deepest.BorderRect;
                if (IsSelectionAnimated(deepest.Element))
                {
                    if (TryGetSelectionAnimationOffset(deepest, root, out float animatedX))
                    {
                        rect.X += animatedX;
                        if (rect.Contains(x, y))
                            return new TextSelectionHit(deepest, GetTextOffsetAtPoint(deepest, x - animatedX));
                    }
                }
                else
                {
                    var (bx, by) = ToBoxSpace(deepest, x, y);
                    if (rect.Contains(bx, by))
                        return new TextSelectionHit(deepest, GetTextOffsetAtPoint(deepest, bx));
                }
            }

            // Cheap parent-chain fallback for replaced/selectable controls.
            for (var candidate = deepest; candidate != null; candidate = candidate.Parent)
            {
                if (candidate.BoxType != BoxType.Replaced || !IsPageSelectableControl(candidate.Element))
                    continue;
                var hitRect = candidate.BorderRect;
                var (cx, cy) = ToBoxSpace(candidate, x, y);
                if (hitRect.Contains(cx, cy))
                    return new TextSelectionHit(candidate, GetControlTextOffset(candidate, cx, cy));
                break;
            }
        }

        // A direct hit failed to resolve. Keep marquee/blink support as a
        // fallback only, instead of paying the full descendant scan for every
        // normal text mouse move.
        foreach (var candidate in root.Descendants())
        {
            if (!IsSelectionEligibleBox(candidate) || !IsSelectionAnimated(candidate.Element))
                continue;
            if (!TryGetSelectionAnimationOffset(candidate, root, out float animatedX))
                continue;
            var rect = candidate.BorderRect;
            rect.X += animatedX;
            if (rect.Contains(x, y))
                return new TextSelectionHit(candidate, GetTextOffsetAtPoint(candidate, x - animatedX));
        }

        var box = HitTestTextBox(root, x, y);
        if (box != null && IsSelectionEligibleBox(box))
        {
            if (!TryGetSelectionAnimationOffset(box, root, out float boxAnimationX)) return null;
            var (bx, by) = ToBoxSpace(box, x, y);
            var visibleRect = box.BorderRect;
            visibleRect.X += boxAnimationX;
            if (!visibleRect.Contains(bx, by)) return null;
            return new TextSelectionHit(box, GetTextOffsetAtPoint(box, bx - boxAnimationX));
        }

        return null;
    }

    private static LayoutBox? FindTopLevelFixedPositionedBox(LayoutBox box)
    {
        for (var current = box; current != null; current = current.Parent)
        {
            if (current.Element?.Style?.Position == PositionValue.Fixed &&
                ReferenceEquals(current.Element.LayoutBox, current))
                box = current;
        }
        return box;
    }

    private LayoutBox? HitTestFixedPositionedBox(float viewportX, float viewportY)
    {
        if (_rootBox == null) return null;
        if (!_rootFixedBoxesCached)
        {
            _rootFixedBoxes.AddRange(Renderer.CollectTopLevelFixedBoxes(_rootBox));
            _rootFixedBoxesCached = true;
        }

        // Fixed boxes paint above the scrolled document. Test them back-to-front
        // so hit-testing follows that same stacking order.
        for (int i = _rootFixedBoxes.Count - 1; i >= 0; i--)
        {
            var hit = HitTestDeepestBox(_rootFixedBoxes[i], viewportX, viewportY);
            if (hit != null)
                return hit;
        }
        return null;
    }

    private TextSelectionHit? FindNearestSelectionPosition(LayoutBox root, float x, float y)
    {
        // Pick the nearest visual line first. Pure Euclidean distance can jump
        // to a nearby table cell or paragraph when the pointer crosses a line
        // gap, which makes a manual selection highlight twitch or appear to
        // jump backwards.
        LayoutBox? best = null;
        float bestScore = float.PositiveInfinity;
        float bestLeft = 0f;

        foreach (var candidate in OrderedSelectionRangeBoxes(root))
        {
            // Where the text is on screen: inner scrolling moves it, and rows
            // scrolled out of their box must not be picked.
            var rect = ClipOverlayRectToAncestors(candidate, candidate.ContentRect, 0f, 0f);
            if (rect.Width <= 0.01f || rect.Height <= 0.01f) continue;

            float verticalGap = y < rect.Top ? rect.Top - y : y > rect.Bottom ? y - rect.Bottom : 0f;
            float horizontalGap = x < rect.Left ? rect.Left - x : x > rect.Right ? x - rect.Right : 0f;
            float centerDelta = Math.Abs(y - (rect.Top + rect.Height * 0.5f));
            float score = verticalGap * 10000f + horizontalGap * 10f + centerDelta;
            if (score < bestScore)
            {
                bestScore = score;
                best = candidate;
                bestLeft = rect.Left;
            }
        }

        if (best == null) return null;
        int length = GetSelectionBoxTextLength(best);
        // A pointer just above or below a line still has a column in it.
        int offset = best.BoxType == BoxType.Replaced
            ? (x <= bestLeft ? 0 : length)
            : GetTextOffsetAtPoint(best, ToBoxSpace(best, x, y).X);
        return new TextSelectionHit(best, offset);
    }

    private static bool IsSelectionAnimated(DomElement? element)
    {
        for (var node = element; node != null; node = node.Parent as DomElement)
        {
            if ((BrowserRuntime.MarqueeEnabled && node.TagName == "marquee") ||
                (BrowserRuntime.BlinkEnabled && node.TagName == "blink"))
                return true;
        }
        return false;
    }

    private static string TransformSelectionText(string text, TextTransform transform)
    {
        return transform switch
        {
            TextTransform.Uppercase => text.ToUpperInvariant(),
            TextTransform.Lowercase => text.ToLowerInvariant(),
            TextTransform.Capitalize => CapitalizeSelectionWords(text),
            _ => text
        };
    }

    private static string CapitalizeSelectionWords(string text)
    {
        var chars = text.ToCharArray();
        bool start = true;
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsLetterOrDigit(chars[i]))
            {
                if (start) chars[i] = char.ToUpperInvariant(chars[i]);
                start = false;
            }
            else start = true;
        }
        return new string(chars);
    }

    // Must match what layout and the painter use, including glyph fallback for
    // this particular text, or the highlight drifts away from the letters.
    private Font ResolveSelectionFont(ComputedStyle style, string text) =>
        _fontCache!.ResolveForCss(
            style.FontFamily is { Count: > 0 } ? style.FontFamily : Renderer.DefaultFontFamily,
            style.FontSize > 0f ? style.FontSize : 16f, (int)style.FontWeight,
            style.FontStyle == FontStyleValue.Italic, style.FontStyle == FontStyleValue.Oblique,
            style.FontSizeAdjust, style.FontStretch,
            TransformSelectionText(text, style.TextTransform));

    private int GetTextOffsetAtPoint(LayoutBox box, float x)
    {
        string text = box.TextRun ?? string.Empty;
        if (text.Length == 0) return 0;

        var style = box.StyleOverride ?? box.Element?.Style;
        if (_fontCache == null || style == null)
            return Math.Clamp((int)Math.Round(x - box.ContentRect.X), 0, text.Length);

        var font = ResolveSelectionFont(style, text);
        string visualText = TransformSelectionText(text, style.TextTransform);
        float target = Math.Max(0f, x - box.ContentRect.X);
        Graphics measureGraphics = _measureGfx ?? MeasureGraphics;

        // Selection hit-testing runs for every mouse move while dragging. The
        // previous linear prefix scan measured 1, 2, 3, ... characters, turning
        // a long text run into O(n²) GDI work per pointer event. SelectionAdvance
        // is monotonic, so binary-search the nearest prefix instead. This keeps
        // the same visual metrics while reducing the search to O(log n) prefix
        // measurements.
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            float width = SelectionAdvance(measureGraphics, font, visualText[..mid], style);
            if (width < target) lo = mid;
            else hi = mid - 1;
        }

        int leftIndex = Math.Clamp(lo, 0, text.Length);
        int rightIndex = Math.Min(text.Length, leftIndex + 1);
        float leftWidth = SelectionAdvance(measureGraphics, font, visualText[..leftIndex], style);
        float rightWidth = rightIndex == leftIndex
            ? leftWidth
            : SelectionAdvance(measureGraphics, font, visualText[..rightIndex], style);
        if (rightIndex == leftIndex ||
            (target - leftWidth) <= (rightWidth - target))
            return leftIndex;
        return rightIndex;
    }

    private float SelectionAdvance(Graphics g, Font font, string text, ComputedStyle style)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using var format = NewSelectionFormat();
        float width = g.MeasureString(text, font, int.MaxValue, format).Width;
        if (Math.Abs(style.LetterSpacing) > 0.001f || Math.Abs(style.WordSpacing) > 0.001f)
        {
            width = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                width += g.MeasureString(text[i].ToString(), font, int.MaxValue, format).Width;
                if (i + 1 < text.Length) width += style.LetterSpacing;
                if (char.IsWhiteSpace(text[i])) width += style.WordSpacing;
            }
        }
        return Math.Max(0f, width);
    }

    private StringFormat NewSelectionFormat()
    {
        var sf = new StringFormat();
        sf.FormatFlags |= StringFormatFlags.NoClip | StringFormatFlags.NoWrap;
        return sf;
    }

    private static bool IsSelectionInvisibleCharacter(char ch) =>
        char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF';

    private static bool HasSelectionVisibleCharacters(string text, int start, int end)
    {
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        for (int i = start; i < end; i++)
        {
            if (!IsSelectionInvisibleCharacter(text[i])) return true;
        }
        return false;
    }

    private FindAdvanceCache? GetFindAdvanceCache(LayoutBox box)
    {
        string text = box.TextRun ?? string.Empty;
        var style = box.StyleOverride ?? box.Element?.Style;
        if (text.Length == 0 || style == null || _fontCache == null)
            return null;

        var font = ResolveSelectionFont(style, text);

        if (_findAdvanceCache.TryGetValue(box, out var cached))
        {
            if (ReferenceEquals(cached.Text, text) &&
                ReferenceEquals(cached.Style, style) &&
                ReferenceEquals(cached.Font, font) &&
                cached.LetterSpacing == style.LetterSpacing &&
                cached.WordSpacing == style.WordSpacing &&
                cached.TextTransform == style.TextTransform)
                return cached;

            _findAdvanceCache.Remove(box);
            _findAdvanceCacheEntryCount -= cached.PrefixAdvances.Count;
        }

        if (TransformSelectionText(text, style.TextTransform).Length != text.Length)
            return null;
        if (_findAdvanceCache.Count >= MaxFindAdvanceCacheBoxes)
            return null;

        var advanceCache = new FindAdvanceCache(
            text, style, font, style.LetterSpacing, style.WordSpacing,
            style.TextTransform);
        _findAdvanceCache[box] = advanceCache;
        return advanceCache;
    }

    private float GetSelectionAdvance(
        Graphics g, Font font, string visualText, int index, ComputedStyle style,
        FindAdvanceCache? advanceCache)
    {
        if (advanceCache != null &&
            advanceCache.PrefixAdvances.TryGetValue(index, out float cachedAdvance))
            return cachedAdvance;

        float advance = SelectionAdvance(g, font, visualText[..index], style);
        if (advanceCache != null &&
            _findAdvanceCacheEntryCount < MaxFindAdvanceCacheEntries)
        {
            advanceCache.PrefixAdvances[index] = advance;
            _findAdvanceCacheEntryCount++;
        }
        return advance;
    }

    private void ClearFindAdvanceCache()
    {
        _findAdvanceCache.Clear();
        _findAdvanceCacheEntryCount = 0;
    }

    private IEnumerable<RectangleF> SelectionVisualSpans(
        Graphics g, LayoutBox box, int start, int end, FindAdvanceCache? advanceCache = null)
    {
        string text = box.TextRun ?? string.Empty;
        if (text.Length == 0 || box.Width <= 0.01f || box.Height <= 0.01f) yield break;
        var content = box.ContentRect;
        if (!float.IsFinite(content.X) || !float.IsFinite(content.Y) ||
            !float.IsFinite(content.Width) || !float.IsFinite(content.Height) ||
            content.Width <= 0.01f || content.Height <= 0.01f)
            yield break;
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, 0, text.Length);
        if (end <= start || !HasSelectionVisibleCharacters(text, start, end)) yield break;

        var style = box.StyleOverride ?? box.Element?.Style;
        if (_fontCache == null || style == null)
            yield break;

        var font = ResolveSelectionFont(style, text);
        float lineHeight = Math.Max(1f, Math.Min(box.Height > 0 ? box.Height : font.GetHeight(g), font.GetHeight(g)));
        float baseX = box.ContentRect.X;
        float y = box.ContentRect.Y;
        if (style.LineHeightMode != LineHeightMode.Normal)
            y += Math.Max(0f, (content.Height - font.GetHeight(g)) / 2f);
        string visualText = TransformSelectionText(text, style.TextTransform);

        // Whitespace at the *edges* of a selected text run is often layout-only
        // HTML indentation/newline content. It has no visible glyphs, but its
        // measured advance used to produce the phantom blue rectangles seen
        // beside inputs, table cells and animated marquee text. Keep whitespace
        // between real glyphs selected, but trim invisible characters at both
        // ends so the selection overlay starts/ends where something is actually
        // painted.
        int visualStart = start;
        int visualEnd = end;
        while (visualStart < visualEnd && IsSelectionInvisibleCharacter(text[visualStart]))
            visualStart++;
        while (visualEnd > visualStart && IsSelectionInvisibleCharacter(text[visualEnd - 1]))
            visualEnd--;
        if (visualEnd <= visualStart) yield break;

        // A selected range inside one text run is one continuous visual
        // selection, including the selected whitespace between words. Splitting
        // each word into its own rectangle leaves visible holes in the highlight
        // and does not match normal browser selection rendering.
        float prefixStart = GetSelectionAdvance(
            g, font, visualText, visualStart, style, advanceCache);
        float prefixEnd = GetSelectionAdvance(
            g, font, visualText, visualEnd, style, advanceCache);
        float x1 = baseX + prefixStart;
        float x2 = baseX + prefixEnd;
        float left = Math.Max(x1, content.Left);
        float right = Math.Min(x2, content.Right);
        float height = Math.Max(0f, Math.Min(lineHeight, content.Bottom - y));
        if (right > left && height > 0.01f)
            yield return new RectangleF(left, y, right - left, height);
    }

    private static IEnumerable<RectangleF> MergeSelectionSpans(List<RectangleF> spans)
        => SelectionOverlay.MergeSpans(spans);

    internal void ClearPageSelection()
    {
        _selectAllPage = false;
        _selAnchor = _selFocus = null;
        _selAnchorOffset = _selFocusOffset = 0;
        _selectionFrame = null;
        _pendingSelectionAnchor = null;
        _pendingSelectionAnchorOffset = 0;
        _pendingSelectionFrame = null;
        _selectionSemanticScope = null;
        _selectionSemanticScopeFrame = null;
        _selectionRangeCacheRoot = null;
        _selectionRangeCache = null;
    }

    private void CancelPageTextSelectionForPointerInteraction()
    {
        ClearPageSelection();
        _selecting = false;
        _dragMoved = false;
        _suppressNextMouseUp = false;
        _textClickCount = 0;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        // FIX: onmouseout never fired when the pointer simply left the
        // canvas, and the I-beam/hand cursor stuck.
        if (!_selecting && !_fieldDragging)
        {
            Cursor = Cursors.Default;
            SetStatus(RestingStatus(_jsInterpreter));
        }
        if (_lastHoveredElement != null)
        {
            var hoverJs = _lastHoveredFrame?.Interpreter ?? _jsInterpreter;
            hoverJs?.FireEvent(_lastHoveredElement, "onmouseout");
            bool hoverRelayout = !IsZoomInteractionStabilizing &&
                _selAnchor == null && _selFocus == null && !_selectAllPage;
            if (_lastHoveredFrame != null)
                UpdateCssInteractionState(_lastHoveredFrame.Document, null,
                    _lastHoveredFrame.Document.ActiveElement, _lastHoveredFrame.Document.FocusedElement,
                    relayout: hoverRelayout);
            else if (_document != null)
                UpdateCssInteractionState(_document, null, _document.ActiveElement,
                    _document.FocusedElement, relayout: hoverRelayout);
            _lastHoveredElement = null;
            _lastHoveredFrame = null;
            // Hover state is baked into the published pictures.
            _framePublishedForCurrentLists = false;
        }
    }

    private static bool IsElementWithin(DomElement? el, DomElement ancestor)
    {
        for (var n = el; n != null; n = n.Parent as DomElement)
            if (ReferenceEquals(n, ancestor)) return true;
        return false;
    }

    public void CopySelectionToClipboard()
    {
        try
        {
            // Password fields are intentionally write-only to the clipboard.
            // Never fall back to their logical value even when Ctrl+C comes
            // through the generic context-menu copy path.
            if (_focusedInput != null && IsPasswordField(_focusedInput))
                return;

            string text = GetSelectedText();
            if (text.Length == 0 && _focusedInput != null)
            {
                // FIX: a field WITH a selection copied the WHOLE field text.
                var ft = GetFieldText(_focusedInput);
                int s = Math.Clamp(Math.Min(_fieldSelAnchor, _fieldCaret), 0, ft.Length);
                int e2 = Math.Clamp(Math.Max(_fieldSelAnchor, _fieldCaret), 0, ft.Length);
                text = s == e2 ? ft : ft[s..e2];
            }
            if (text.Length > 0)
                Clipboard.SetText(text);
        }
        catch { }
    }

    private static bool IsSelectionExcludedElement(DomElement? element)
    {
        for (var node = element; node != null; node = node.Parent as DomElement)
        {
            // Form controls have their own selection/caret model. Their text
            // must never leak into the page-selection overlay. Script/style
            // nodes likewise are not rendered/selectable document text.
            if (node.TagName is "input" or "textarea" or "select" or "option" or
                "button" or "script" or "style" or "noscript")
                return true;
        }
        return false;
    }

    private static bool IsSelectionEligibleBox(LayoutBox box)
    {
        if (string.IsNullOrEmpty(box.TextRun) || box.Width <= 0.01f || box.Height <= 0.01f)
            return false;
        var rect = box.ContentRect;
        if (rect.Width <= 0.01f || rect.Height <= 0.01f ||
            !float.IsFinite(rect.X) || !float.IsFinite(rect.Y) ||
            !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height))
            return false;
        return !IsSelectionExcludedElement(box.Element);
    }

    private static bool IsPageSelectableControl(DomElement? element)
    {
        if (element == null) return false;

        // Buttons are activation controls, not page-text selection surfaces.
        // Keep their labels available to Find, but never turn the entire
        // button face into a blue selection rectangle.
        switch (element.TagName)
        {
            case "textarea":
            case "select":
                return true;
            case "input":
            {
                string type = element.GetAttrOrDefault("type", "text").Trim()
                    .ToLowerInvariant();
                // Text-entry inputs participate in page text selection.
                // Push-button and other non-text input controls are activation
                // widgets, just like <button>, and must never get a blue text
                // selection highlight over their chrome.
                return type is not ("hidden" or "button" or "submit" or "reset" or
                                    "image" or "checkbox" or "radio" or "file");
            }
            case "button":
                return false;
            default:
                return false;
        }
    }

    private static bool IsSearchableControlElement(DomElement? element)
    {
        if (element == null) return false;
        return element.TagName switch
        {
            "textarea" or "select" or "button" => true,
            "input" => !element.GetAttrOrDefault("type", "text").Trim()
                .Equals("hidden", StringComparison.OrdinalIgnoreCase) &&
                !element.GetAttrOrDefault("type", "text").Trim()
                    .Equals("password", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string GetSelectOptionText(DomElement option) =>
        option.InnerText.Trim();

    private static bool IsPasswordField(DomElement? element) =>
        element?.TagName == "input" &&
        element.GetAttrOrDefault("type", "text").Trim()
            .Equals("password", StringComparison.OrdinalIgnoreCase);

    private float GetFieldViewportScrollX(DomElement element, LayoutBox? box = null)
    {
        if (element.TagName != "input" || IsPasswordField(element) ||
            element.GetAttrOrDefault("type", "text").Trim().Equals("file", StringComparison.OrdinalIgnoreCase))
            return 0f;

        float value = ReferenceEquals(element, _focusedInput)
            ? _fieldScrollX
            : (_fieldFindScrollXs.TryGetValue(element, out var stored) ? stored : 0f);
        if (box == null) return Math.Max(0f, value);
        return Math.Clamp(value, 0f, GetSingleLineFieldMaxScroll(element, box));
    }

    private float GetRendererFieldScrollX(DomElement element)
    {
        // Renderer instances also paint embedded-frame documents, whose LayoutBox
        // is not part of _rootBox. Do not silently discard a valid Find viewport
        // just because the owning box belongs to a frame.
        return GetFieldViewportScrollX(element);
    }

    private static string GetSelectableControlText(DomElement el)
    {
        switch (el.TagName)
        {
            case "textarea":
                return GetFieldText(el);

            case "button":
            {
                string label = (el.InnerText ?? string.Empty).Trim();
                if (label.Length == 0)
                    label = el.GetAttr("value") ?? "Button";
                return label;
            }

            case "select":
            {
                var options = el.Descendants().OfType<DomElement>()
                    .Where(o => o.TagName == "option")
                    .ToList();
                if (options.Count == 0) return string.Empty;

                // A dropdown exposes its selected option; a listbox exposes
                // all visible option labels to page selection/find.
                bool listbox = el.HasAttr("multiple") || el.GetAttrInt("size", 1) > 1;
                if (!listbox)
                {
                    var selected = options.FirstOrDefault(o => o.HasAttr("selected"))
                        ?? options.FirstOrDefault();
                    return selected == null ? string.Empty : GetSelectOptionText(selected);
                }

                return string.Join("\n", options.Select(GetSelectOptionText)
                    .Where(text => text.Length > 0));
            }

            case "input":
            {
                string type = el.GetAttrOrDefault("type", "text").Trim()
                    .ToLowerInvariant();
                if (type is "hidden" or "checkbox" or "radio" or "image")
                    return string.Empty;
                if (type == "password")
                    return string.Empty;
                if (type == "file")
                {
                    string chosen = el.GetAttr("data-file-name") ?? string.Empty;
                    return "Browse... " + chosen;
                }

                string value = el.GetAttr("value") ?? string.Empty;
                if (value.Length > 0) return value;
                return type switch
                {
                    "submit" => "Submit Query",
                    "reset" => "Reset",
                    "button" => "Button",
                    _ => string.Empty
                };
            }

            default:
                return string.Empty;
        }
    }

    private static int GetSelectionBoxTextLength(LayoutBox box)
    {
        if (IsSelectionEligibleBox(box)) return box.TextRun?.Length ?? 0;
        if (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element))
            return GetSelectableControlText(box.Element!).Length;
        return 0;
    }

    private static bool IsSelectionRangeBox(LayoutBox box)
    {
        if (IsSelectionEligibleBox(box))
            return HasSelectionVisibleCharacters(box.TextRun!, 0, box.TextRun!.Length);
        return box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element) &&
               GetSelectionBoxTextLength(box) > 0;
    }

    // A drag can start or end on a bare space, which is not a range box, so
    // painting would not find it. Move that endpoint to the neighboring text.
    private (LayoutBox Box, int Offset) SnapOffWhitespace(LayoutBox box, int offset)
    {
        var root = (_selectionFrame ?? _pendingSelectionFrame)?.RootBox ?? _rootBox;
        if (root == null || IsSelectionRangeBox(box)) return (box, offset);

        LayoutBox? previous = null;
        bool passed = false;
        foreach (var other in EnumerateSelectionTree(root))
        {
            if (ReferenceEquals(other, box)) passed = true;
            else if (!IsSelectionRangeBox(other)) continue;
            else if (passed) return (other, 0);
            else previous = other;
        }
        return passed && previous != null
            ? (previous, GetSelectionBoxTextLength(previous))
            : (box, offset);
    }

    private List<LayoutBox> OrderedSelectionRangeBoxes(LayoutBox? root = null)
    {
        var selectionRoot = root ?? _selectionFrame?.RootBox ?? _rootBox;
        if (selectionRoot == null) return new List<LayoutBox>();

        // Range semantics must follow layout/DOM source order, not screen
        // coordinates. Cache the result for this root tree; a real relayout swaps
        // the root reference and naturally invalidates the cache.
        if (ReferenceEquals(_selectionRangeCacheRoot, selectionRoot) &&
            _selectionRangeCache != null)
            return _selectionRangeCache;

        _selectionRangeCacheRoot = selectionRoot;
        _selectionRangeCache = EnumerateSelectionTree(selectionRoot)
            .Where(IsSelectionRangeBox)
            .ToList();
        return _selectionRangeCache;
    }

    private static LayoutBox? FindPageSelectableControlBox(LayoutBox? hitBox)
    {
        for (var box = hitBox; box != null; box = box.Parent)
        {
            if (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element))
                return box;
        }
        return null;
    }

    private int GetControlTextOffset(LayoutBox box, float x, float y)
    {
        var element = box.Element;
        if (!IsPageSelectableControl(element)) return 0;
        var face = IntersectRect(box.ContentRect, box.BorderRect);
        if (face.Width <= 0.01f || face.Height <= 0.01f) return 0;

        string source = GetSelectableControlText(element!);
        if (source.Length == 0) return 0;
        var font = ResolveFieldFont(element!);
        if (font == null) return 0;
        using var format = NewFieldFormat(noWrap: true);

        if (element!.TagName == "select")
        {
            var options = element.Descendants().OfType<DomElement>()
                .Where(o => o.TagName == "option").ToList();
            bool listbox = element.HasAttr("multiple") || element.GetAttrInt("size", 1) > 1;
            if (!listbox)
            {
                var selected = options.FirstOrDefault(o => o.HasAttr("selected")) ?? options.FirstOrDefault();
                if (selected == null) return 0;
                source = GetSelectOptionText(selected);
            }
            else if (options.Count > 0)
            {
                int visibleRows = GetSelectVisibleRows(element);
                int row = Math.Clamp((int)Math.Floor((y - face.Top) / Math.Max(1f, font.GetHeight(_measureGfx ?? MeasureGraphics) + 2f)),
                    0, Math.Max(0, visibleRows - 1));
                int index = Math.Min(options.Count - 1, GetSelectScrollOffset(element) + row);
                int globalStart = 0;
                for (int i = 0; i < index; i++)
                    globalStart += GetSelectOptionText(options[i]).Length + 1;
                string optText = GetSelectOptionText(options[index]);
                float textLeft = face.X + 3f;
                int local = GetMeasuredTextOffset(optText, font, format, x - textLeft);
                return Math.Clamp(globalStart + local, 0, source.Length);
            }
        }

        float visibleWidth = Math.Max(1f, face.Width - 6f);
        float totalWidth = _measureGfx != null
            ? _measureGfx.MeasureString(source, font, int.MaxValue, format).Width
            : MeasureGraphics.MeasureString(source, font, int.MaxValue, format).Width;
        float alignOffset = GetSingleLineFieldAlignmentOffset(visibleWidth, totalWidth,
            element!.TagName == "select" ? TextAlign.Left : GetFieldTextAlign(element));
        float textLeftSingle = face.X + 3f + alignOffset;
        return GetMeasuredTextOffset(source, font, format, x - textLeftSingle);
    }

    private int GetMeasuredTextOffset(string text, Font font, StringFormat format, float target)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        target = Math.Max(0f, target);
        float previous = 0f;
        Graphics g = _measureGfx ?? MeasureGraphics;
        for (int i = 1; i <= text.Length; i++)
        {
            float width = g.MeasureString(text[..i], font, int.MaxValue, format).Width;
            if (target <= width)
                return (target - previous) <= (width - target) ? i - 1 : i;
            previous = width;
        }
        return text.Length;
    }

    private List<LayoutBox> OrderedSelectionBoxes()
    {
        if (_selAnchor == null || _selFocus == null)
            return new List<LayoutBox>();
        return OrderedSelectionRangeBoxes();
    }

    private IEnumerable<LayoutBox> SelectedTextBoxes()
    {
        var textBoxes = OrderedSelectionBoxes();
        if (textBoxes.Count == 0 || _selAnchor == null || _selFocus == null)
            yield break;
        int start = textBoxes.IndexOf(_selAnchor);
        int end = textBoxes.IndexOf(_selFocus);
        if (start < 0 || end < 0) yield break;
        if (start > end) (start, end) = (end, start);
        for (int i = start; i <= end; i++)
            yield return textBoxes[i];
    }

    internal string GetPluginSelectedText() => GetSelectedText();

    private static bool HasLayoutWhitespaceBetween(LayoutBox previous, LayoutBox current)
    {
        if (previous.Parent == null || !ReferenceEquals(previous.Parent, current.Parent))
            return false;
        int a = previous.Parent.Children.IndexOf(previous);
        int b = previous.Parent.Children.IndexOf(current);
        if (a < 0 || b < 0 || a == b) return false;
        if (a > b) (a, b) = (b, a);
        for (int i = a + 1; i < b; i++)
        {
            string? between = previous.Parent.Children[i].TextRun;
            if (!string.IsNullOrEmpty(between) && between.All(char.IsWhiteSpace))
                return true;
        }
        return false;
    }

    private static void AppendSelectionSeparator(StringBuilder sb, LayoutBox previous, LayoutBox current)
    {
        if (sb.Length == 0) return;

        var a = previous.ContentRect;
        var b = current.ContentRect;
        float lineTolerance = Math.Max(2f, Math.Min(a.Height, b.Height) * 0.5f);
        bool newLine = Math.Abs(b.Top - a.Top) > lineTolerance;
        if (newLine)
        {
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            return;
        }

        // Word fragmentation stores collapsed HTML spaces as separate layout
        // boxes. Those boxes are not selectable glyphs, so use the actual sibling
        // stream before relying on approximate geometry for clipboard text.
        if ((HasLayoutWhitespaceBetween(previous, current) || b.Left > a.Right + 0.5f) &&
            sb[^1] != ' ' && sb[^1] != '\n')
            sb.Append(' ');
    }

    private static void AppendSelectedBoxText(StringBuilder sb, LayoutBox box, int start, int end,
                                               LayoutBox? previousBox)
    {
        string text = IsSelectionEligibleBox(box)
            ? (box.TextRun ?? string.Empty)
            : (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element)
                ? GetSelectableControlText(box.Element!)
                : string.Empty);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        if (end <= start) return;

        if (previousBox != null)
            AppendSelectionSeparator(sb, previousBox, box);
        sb.Append(text[start..end]);
    }

    private static string NormalizeCollapsedSelectionText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    internal string GetDomSelectionText() => GetSelectedText();

    /// <summary>Makes the page selection the given character range of a
    /// root element's text (TextRange.select()). Best-effort: anchors the
    /// DOM selection on the root's first text-bearing box pair so the
    /// existing render path highlights it.</summary>
    internal void SelectTextRange(DomElement root, int start, int end)
    {
        if (root == null) return;
        var boxes = SelectedTextBoxesForRoot(root).ToList();
        if (boxes.Count == 0) { ClearPageSelection(); return; }
        // Anchor on the first text box, offset within the whole root text.
        _selectAllPage = false;
        _selAnchor = boxes[0];
        _selAnchorOffset = start;
        _selFocus = boxes[boxes.Count - 1];
        _selFocusOffset = end;
        _selectionFrame = null;
        Invalidate();
    }

    private IEnumerable<LayoutBox> SelectedTextBoxesForRoot(DomElement root)
    {
        if (_rootBox == null) yield break;
        foreach (var b in _rootBox.Descendants())
            if (ReferenceEquals(b.Element, root) &&
                IsSelectionEligibleBox(b))
                yield return b;
    }

    private string GetSelectedText()
    {
        if (_selectAllPage)
            return GetSelectAllText();

        // Triple-click is a semantic block selection. Reconstruct the copy text
        // from the DOM scope so collapsed HTML whitespace is restored even when
        // the layout split the paragraph into individual word boxes.
        if (_selectionSemanticScope != null)
        {
            string semanticText = _selectionSemanticScope.InnerText;
            return _selectionSemanticScope.TagName == "pre"
                ? semanticText
                : NormalizeCollapsedSelectionText(semanticText);
        }

        var boxes = OrderedSelectionBoxes();
        if (boxes.Count == 0 || _selAnchor == null || _selFocus == null) return "";
        int ai = boxes.IndexOf(_selAnchor);
        int fi = boxes.IndexOf(_selFocus);
        if (ai < 0 || fi < 0) return "";

        bool forward = ai < fi || (ai == fi && _selAnchorOffset <= _selFocusOffset);
        int startIndex = forward ? ai : fi;
        int endIndex = forward ? fi : ai;
        int startOffset = forward ? _selAnchorOffset : _selFocusOffset;
        int endOffset = forward ? _selFocusOffset : _selAnchorOffset;

        var sb = new System.Text.StringBuilder();
        LayoutBox? previousBox = null;
        for (int i = startIndex; i <= endIndex; i++)
        {
            var box = boxes[i];
            string raw = IsSelectionEligibleBox(box)
                ? (box.TextRun ?? string.Empty)
                : (box.BoxType == BoxType.Replaced && IsPageSelectableControl(box.Element)
                    ? GetSelectableControlText(box.Element!)
                    : string.Empty);
            if (raw.Length == 0) continue;

            int a = 0, b = raw.Length;
            if (i == startIndex) a = Math.Clamp(startOffset, 0, raw.Length);
            if (i == endIndex) b = Math.Clamp(endOffset, a, raw.Length);
            if (b > a)
            {
                AppendSelectedBoxText(sb, box, a, b, previousBox);
                previousBox = box;
            }
        }
        return sb.ToString();
    }

    private void SelectAllText()
    {
        // When an editable field owns keyboard focus, Ctrl+A belongs to that
        // field (handled earlier in HandleFieldKey). Reaching this method means
        // the page itself owns the selection, so select every visual text run
        // plus text-bearing input/textarea controls in the selected document.
        ClearPageSelection();

        FrameView? selectionView = null;
        LayoutBox? selectionRoot = _rootBox;
        if (_focusedFrame != null && TryGetFrameViewForBox(_focusedFrame, out var focusedView) &&
            focusedView != null)
        {
            selectionView = focusedView;
            selectionRoot = focusedView.RootBox;
        }
        if (selectionRoot == null) return;

        var rangeBoxes = OrderedSelectionRangeBoxes(selectionRoot);
        if (rangeBoxes.Count == 0) return;

        _selectionFrame = selectionView;
        _selectAllPage = true;

        // Keep endpoints in the complete visual range model. Replaced controls
        // (input/select/button/textarea) are legitimate selectable boxes even
        // though they do not expose a TextRun.
        _selAnchor = rangeBoxes[0];
        _selFocus = rangeBoxes[^1];
        _selAnchorOffset = 0;
        _selFocusOffset = GetSelectionBoxTextLength(_selFocus);

        Invalidate();
    }

    private static bool IsControlElement(DomElement? element) =>
        element != null && element.TagName is "input" or "select" or "textarea" or "button";

    // ─────────────────────────────────────────────────────────────────────
    // Menus (auto-disposed on close — they used to pile up until the
    // canvas itself was disposed)
    // ─────────────────────────────────────────────────────────────────────

    private void CloseOpenSelectMenu()
    {
        var menu = _openSelectMenu;
        _openSelectMenu = null;
        if (menu == null || menu.IsDisposed) return;
        try { menu.Close(ToolStripDropDownCloseReason.AppClicked); }
        catch { try { menu.Dispose(); } catch { } }
    }

    private void TrackMenu(ToolStripDropDown menu)
    {
        _contextMenus.Add(menu);
        menu.Closed += (s, e) =>
        {
            if (IsDisposed || !IsHandleCreated) { RemoveMenu(menu); return; }
            try { BeginInvoke(() => RemoveMenu(menu)); }
            catch { RemoveMenu(menu); }
        };
    }

    private void RemoveMenu(ToolStripDropDown menu)
    {
        if (_contextMenus.Remove(menu))
        {
            try { menu.Dispose(); } catch { }
        }
    }

    private void ShowContextMenu(System.Drawing.Point clientPoint)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowContextMenu(clientPoint));
            return;
        }

        float x = clientPoint.X / EffectiveZoom + PaintScrollX;
        float y = clientPoint.Y / EffectiveZoom + PaintScrollY;
        _contextElement = _rootBox != null ? HitTestElement(_rootBox, x, y) : null;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Back", null, (s, e) => BackRequested?.Invoke());
        menu.Items.Add("Forward", null, (s, e) => ForwardRequested?.Invoke());
        menu.Items.Add("Reload", null, (s, e) => ReloadRequested?.Invoke());
        if (TryHitFrame(x, y, out var frameHit) && frameHit.View.Url.Length > 0)
            menu.Items.Add("Reload Frame", null,
                (s, e) => FrameReloadRequested?.Invoke(frameHit.View));
        menu.Items.Add(new ToolStripSeparator());

        var copy = menu.Items.Add("Copy", null, (s, e) => CopySelectionToClipboard());
        copy.Enabled = GetSelectedText().Length > 0 || _focusedInput != null;
        menu.Items.Add("Select All", null, (s, e) => SelectAllText());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Inspect Element", null, (s, e) =>
        {
            if (TryHitFrame(x, y, out var hit))
                new PageInspector(this, HitTestElement(hit.View.RootBox, hit.LocalX, hit.LocalY),
                    hit.View).Show(this);
            else
                new PageInspector(this, _contextElement).Show(this);
        });

        string? targetUrl = _contextElement?.GetAttr("href") ?? _contextElement?.GetAttr("src");
        string? targetText = _contextElement?.InnerText;
        bool isLink = (_contextElement?.TagName == "a" || _contextElement?.TagName == "area") && !string.IsNullOrWhiteSpace(_contextElement?.GetAttr("href"));
        bool isImage = _contextElement?.TagName == "img";
        PluginContextMenuRequested?.Invoke(menu, new Retro96.Plugins.ContextMenuContext(targetUrl, targetText, isLink, isImage));

        TrackMenu(menu);
        menu.Show(this, clientPoint);
    }

    // pageX/pageY are Netscape's document coordinates, so they include scroll.
    // Left unset for IE, whose scripts add body.scrollLeft/Top themselves.
    private JsObject CreatePagedMouseEvent(JsInterpreter interpreter, string name,
        int clientX, int clientY, int button, FrameView? frame)
    {
        var mouseEvent = interpreter.CreateMouseEvent(name, clientX, clientY, button);
        if (BrowserRuntime.SupportsNetscapeLegacy)
        {
            var scroll = frame?.Scroll ?? new PointF(PaintScrollX, PaintScrollY);
            mouseEvent.Set("pageX", JsValue.From(clientX + (int)Math.Round(scroll.X)));
            mouseEvent.Set("pageY", JsValue.From(clientY + (int)Math.Round(scroll.Y)));
        }
        return mouseEvent;
    }

    // Fires at whatever the pointer is over. Returns true when the page has
    // claimed the drag, because an active text selection swallows mouse moves.
    private bool DispatchMouseButtonEvent(string name, System.Drawing.Point client)
    {
        var frame = _lastHoveredFrame;
        var interpreter = frame?.Interpreter ?? _jsInterpreter;
        var target = _lastHoveredElement ?? (frame?.Document ?? _document)?
            .ElementDescendants().FirstOrDefault(element => element.TagName == "body");
        if (interpreter == null || target == null)
            return false;

        float logicalX = client.X / EffectiveZoom;
        float logicalY = client.Y / EffectiveZoom;
        int clientX = (int)Math.Round(logicalX);
        int clientY = (int)Math.Round(logicalY);
        if (frame != null)
            TryGetFrameRelativeClientPoint(frame, logicalX, logicalY, out clientX, out clientY);

        var result = interpreter.FireEvent(target, name,
            CreatePagedMouseEvent(interpreter, name, clientX, clientY, 1, frame));
        if (result.Type == JsType.Boolean && !result.GetBool())
            return true;

        for (var node = target; node != null && node.TagName != "body"; node = node.Parent as DomElement)
            if (node.HasAttr("onmousedown"))
                return true;
        return false;
    }

    private void DispatchLeftClick(System.Drawing.Point clientPoint)
    {
        if (_rootBox == null || _document == null) return;

        float x = clientPoint.X / EffectiveZoom + PaintScrollX;
        float y = clientPoint.Y / EffectiveZoom + PaintScrollY;
        if (TryHitFrame(x, y, out var hit))
        {
            _focusedFrame = hit.Box;
            var frameJs = hit.View.Interpreter ?? _jsInterpreter;
            // clientX/clientY in an iframe are relative to that frame's viewport,
            // not the outer BrowserCanvas. hit.ViewX/ViewY are the pre-scroll local
            // viewport coordinates produced by frame hit-testing; LocalX/LocalY
            // include the frame document's scroll offset and therefore must NOT be
            // used for the event's client coordinates.
            var frameEvent = frameJs == null ? null : CreatePagedMouseEvent(frameJs, "onclick",
                (int)Math.Round(hit.ViewX), (int)Math.Round(hit.ViewY), 1, hit.View);
            HandleClickInView(hit.View, hit.Box, hit.LocalX, hit.LocalY, frameEvent);
            return;
        }

        var element = HitTestElement(_rootBox, x, y);
        if (element != null)
        {
            var mouseEvent = _jsInterpreter == null ? null : CreatePagedMouseEvent(_jsInterpreter, "onclick",
                (int)Math.Round(clientPoint.X / EffectiveZoom),
                (int)Math.Round(clientPoint.Y / EffectiveZoom), 1, frame: null);
            HandleElementClick(element, _document, _jsInterpreter, x, y,
                isFrame: false, mouseEvent: mouseEvent);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Hit-testing (zero-size tolerant — tr/tbody wrappers stay 0,0,0,0)
    // ─────────────────────────────────────────────────────────────────────

    private static DomElement? HitTestElement(LayoutBox box, float x, float y) =>
        Engine.Layout.HitTester.ElementAt(box, x, y);

    private static LayoutBox? HitTestDeepestBox(LayoutBox box, float x, float y) =>
        Engine.Layout.HitTester.DeepestBoxAt(box, x, y);

    private static LayoutBox? NearestTextInCell(LayoutBox? hit, float y)
    {
        var cell = hit;
        while (cell != null && cell.Element?.TagName is not ("td" or "th"))
            cell = cell.Parent;
        return cell == null ? null : EnumerateSelectionTree(cell)
            .Where(IsSelectionEligibleBox)
            .MinBy(box => Math.Abs(box.BorderRect.Top + box.BorderRect.Height / 2f - y));
    }

    private static LayoutBox? HitTestTextBox(LayoutBox box, float x, float y) =>
        Engine.Layout.HitTester.TextBoxAt(box, x, y);

    private static (float Width, float Height) GetFrameContentSize(LayoutBox rootBox,
                                                                      float viewportWidth,
                                                                      float viewportHeight)
    {
        float width = Math.Max(1f, Math.Max(viewportWidth, rootBox.Width));
        float height = Math.Max(1f, Math.Max(viewportHeight, rootBox.Height));

        // The root box may stay constrained to the viewport even when one of
        // its descendants overflows it.  Scan the laid-out descendants for
        // the true document extents instead of assuming rootBox.Width/Height
        // are the complete scrollable surface.
        var verticalBars = new Dictionary<LayoutBox, bool>();
        foreach (var box in rootBox.Descendants())
        {
            if (ReferenceEquals(box, rootBox) || box.IsInFixedSubtree) continue;
            width = Math.Max(width, box.ScrollableRightUsing(verticalBars));
            height = Math.Max(height, box.ClipBottomToAncestors(box.Y + Math.Max(0f, box.Height)));
        }

        return (width, height);
    }

    internal readonly record struct FrameScrollMetrics(
        bool Vertical,
        bool Horizontal,
        float ViewportWidth,
        float ViewportHeight,
        float MaxScrollX,
        float MaxScrollY,
        float VerticalTrackLength,
        float VerticalThumbLength,
        float HorizontalTrackLength,
        float HorizontalThumbLength);

    private static FrameScrollMetrics GetFrameScrollMetrics(LayoutBox frameBox, FrameView view)
    {
        const float overflowTolerance = 1.5f;
        float frameW = Math.Max(1f, frameBox.Width);
        float frameH = Math.Max(1f, frameBox.Height);
        var layoutContent = GetFrameContentSize(view.RootBox, frameW, frameH);
        float contentW = Math.Max(frameW, Math.Max(layoutContent.Width, view.ContentSize.Width));
        float contentH = Math.Max(frameH, Math.Max(layoutContent.Height, view.ContentSize.Height));
        const float bar = 16f;

        bool vertical = false, horizontal = false;
        if (view.ScrollMode == FrameScrollMode.No || !view.ScrollingEnabled)
            return new FrameScrollMetrics(false, false, frameW, frameH, 0, 0, 0, 0, 0, 0);

        // scrolling=yes means that a scrollbar is offered even when the
        // current document fits. Keep the classic browser behaviour by
        // forcing the vertical bar; add the horizontal bar when content
        // really needs it (or the reduced viewport created by the vertical
        // bar makes it necessary).
        if (view.ScrollMode == FrameScrollMode.Yes)
            vertical = true;
        else
            vertical = contentH > frameH + 0.5f;

        // The frame document was laid out at frameW. Do not treat the
        // vertical scrollbar's reserved strip as horizontal overflow: unlike
        // the top-level page, frame content is not reflowed at viewportW here.
        horizontal = contentW > frameW + overflowTolerance;

        // A visible scrollbar shrinks the usable content viewport, which can
        // in turn require the other axis. Iterate to a stable pair.
        for (int i = 0; i < 3; i++)
        {
            float vpW = Math.Max(1f, frameW - (vertical ? bar : 0f));
            float vpH = Math.Max(1f, frameH - (horizontal ? bar : 0f));
            bool newHorizontal = horizontal || contentW > frameW + overflowTolerance;
            bool newVertical = view.ScrollMode == FrameScrollMode.Yes
                ? true
                : vertical || contentH > vpH + 0.5f;
            if (newHorizontal == horizontal && newVertical == vertical) break;
            horizontal = newHorizontal;
            vertical = newVertical;
        }

        float viewportW = Math.Max(1f, frameW - (vertical ? bar : 0f));
        float viewportH = Math.Max(1f, frameH - (horizontal ? bar : 0f));
        float maxX = horizontal ? Math.Max(0f, contentW - viewportW) : 0f;
        float maxY = Math.Max(0f, contentH - viewportH);

        const float arrow = 16f;
        float vTrack = vertical ? Math.Max(1f, viewportH - arrow * 2f) : 0f;
        float hTrack = horizontal ? Math.Max(1f, viewportW - arrow * 2f) : 0f;
        float vThumb = vertical
            ? Math.Clamp(vTrack * viewportH / Math.Max(viewportH, contentH),
                Math.Min(10f, vTrack), vTrack)
            : 0f;
        float hThumb = horizontal
            ? Math.Clamp(hTrack * viewportW / Math.Max(viewportW, contentW),
                Math.Min(10f, hTrack), hTrack)
            : 0f;

        return new FrameScrollMetrics(vertical, horizontal, viewportW, viewportH,
            maxX, maxY, vTrack, vThumb, hTrack, hThumb);
    }

    private static RectangleF GetFrameVerticalScrollbarRect(RectangleF rect, FrameScrollMetrics metrics)
    {
        const float bar = 16f;
        return new RectangleF(rect.Right - bar, rect.Top, bar,
            rect.Height - (metrics.Horizontal ? bar : 0f));
    }

    private static RectangleF GetFrameHorizontalScrollbarRect(RectangleF rect, FrameScrollMetrics metrics)
    {
        const float bar = 16f;
        return new RectangleF(rect.Left, rect.Bottom - bar,
            rect.Width - (metrics.Vertical ? bar : 0f), bar);
    }

    private static RectangleF GetFrameVerticalThumb(RectangleF track, FrameScrollMetrics metrics, float scroll)
    {
        const float arrow = 16f;
        float travel = Math.Max(1f, metrics.VerticalTrackLength - metrics.VerticalThumbLength);
        float offset = metrics.MaxScrollY <= 0 ? 0f :
            travel * Math.Clamp(scroll / metrics.MaxScrollY, 0f, 1f);
        return new RectangleF(track.X + 2f, track.Top + arrow + offset,
            Math.Max(4f, track.Width - 4f), metrics.VerticalThumbLength);
    }

    private static RectangleF GetFrameHorizontalThumb(RectangleF track, FrameScrollMetrics metrics, float scroll)
    {
        const float arrow = 16f;
        float travel = Math.Max(1f, metrics.HorizontalTrackLength - metrics.HorizontalThumbLength);
        float offset = metrics.MaxScrollX <= 0 ? 0f :
            travel * Math.Clamp(scroll / metrics.MaxScrollX, 0f, 1f);
        return new RectangleF(track.Left + arrow + offset, track.Y + 2f,
            metrics.HorizontalThumbLength, Math.Max(4f, track.Height - 4f));
    }

    private static void PaintFrameScrollButton(Graphics g, RectangleF rect, bool pressed, bool upOrLeft, bool vertical)
    {
        using var face = new SolidBrush(Color.FromArgb(212, 208, 200));
        using var edgeLight = new Pen(Color.FromArgb(255, 255, 255));
        using var edgeDark = new Pen(Color.FromArgb(128, 128, 128));
        g.FillRectangle(face, rect);
        g.DrawRectangle(pressed ? edgeDark : edgeLight, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        if (!pressed)
            g.DrawLine(edgeDark, rect.Left, rect.Bottom - 1, rect.Right - 1, rect.Bottom - 1);

        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        PointF[] tri = upOrLeft
            ? (vertical
                ? new[] { new PointF(cx, cy - 4), new PointF(cx - 4, cy + 3), new PointF(cx + 4, cy + 3) }
                : new[] { new PointF(cx - 4, cy), new PointF(cx + 3, cy - 4), new PointF(cx + 3, cy + 4) })
            : (vertical
                ? new[] { new PointF(cx - 4, cy - 3), new PointF(cx + 4, cy - 3), new PointF(cx, cy + 4) }
                : new[] { new PointF(cx - 3, cy - 4), new PointF(cx + 4, cy), new PointF(cx - 3, cy + 4) });
        using var arrow = new SolidBrush(Color.FromArgb(0, 0, 0));
        g.FillPolygon(arrow, tri);
    }

    private static void PaintFrameScrollbar(Graphics g, RectangleF track, bool vertical,
                                            float scroll, float maxScroll, float trackLength,
                                            float thumbLength)
    {
        using var bg = new SolidBrush(Color.FromArgb(212, 208, 200));
        using var border = new Pen(Color.FromArgb(128, 128, 128));
        g.FillRectangle(bg, track);
        g.DrawRectangle(border, track.X, track.Y, track.Width - 1, track.Height - 1);

        const float arrow = 16f;
        if (vertical)
        {
            var top = new RectangleF(track.Left, track.Top, track.Width, arrow);
            var bottom = new RectangleF(track.Left, track.Bottom - arrow, track.Width, arrow);
            PaintFrameScrollButton(g, top, false, true, true);
            PaintFrameScrollButton(g, bottom, false, false, true);
            float travel = Math.Max(1f, trackLength - thumbLength);
            float offset = maxScroll <= 0 ? 0f : travel * Math.Clamp(scroll / maxScroll, 0f, 1f);
            var thumb = new RectangleF(track.Left + 2f, track.Top + arrow + offset,
                Math.Max(4f, track.Width - 4f), thumbLength);
            using var thumbFill = new SolidBrush(Color.FromArgb(128, 128, 128));
            using var thumbEdge = new Pen(Color.FromArgb(64, 64, 64));
            g.FillRectangle(thumbFill, thumb);
            g.DrawRectangle(thumbEdge, thumb.X, thumb.Y, thumb.Width - 1, thumb.Height - 1);
        }
        else
        {
            var left = new RectangleF(track.Left, track.Top, arrow, track.Height);
            var right = new RectangleF(track.Right - arrow, track.Top, arrow, track.Height);
            PaintFrameScrollButton(g, left, false, true, false);
            PaintFrameScrollButton(g, right, false, false, false);
            float travel = Math.Max(1f, trackLength - thumbLength);
            float offset = maxScroll <= 0 ? 0f : travel * Math.Clamp(scroll / maxScroll, 0f, 1f);
            var thumb = new RectangleF(track.Left + arrow + offset, track.Top + 2f,
                thumbLength, Math.Max(4f, track.Height - 4f));
            using var thumbFill = new SolidBrush(Color.FromArgb(128, 128, 128));
            using var thumbEdge = new Pen(Color.FromArgb(64, 64, 64));
            g.FillRectangle(thumbFill, thumb);
            g.DrawRectangle(thumbEdge, thumb.X, thumb.Y, thumb.Width - 1, thumb.Height - 1);
        }
    }

    private void PaintFrameScrollbars(Graphics g, RectangleF destRect, PointF scroll, FrameScrollMetrics metrics)
    {
        if (!metrics.Vertical && !metrics.Horizontal) return;

        int state = g.Save();
        g.SetClip(destRect, CombineMode.Intersect);
        if (metrics.Vertical)
        {
            var rect = GetFrameVerticalScrollbarRect(destRect, metrics);
            PaintFrameScrollbar(g, rect, true, scroll.Y, metrics.MaxScrollY,
                metrics.VerticalTrackLength, metrics.VerticalThumbLength);
        }
        if (metrics.Horizontal)
        {
            var rect = GetFrameHorizontalScrollbarRect(destRect, metrics);
            PaintFrameScrollbar(g, rect, false, scroll.X, metrics.MaxScrollX,
                metrics.HorizontalTrackLength, metrics.HorizontalThumbLength);
        }
        if (metrics.Vertical && metrics.Horizontal)
        {
            using var fill = new SolidBrush(Color.FromArgb(212, 208, 200));
            g.FillRectangle(fill, destRect.Right - 16f, destRect.Bottom - 16f, 16f, 16f);
            using var edge = new Pen(Color.FromArgb(128, 128, 128));
            g.DrawRectangle(edge, destRect.Right - 16f, destRect.Bottom - 16f, 15f, 15f);
        }
        g.Restore(state);
    }

    private bool TryBeginFrameScrollbarInteraction(float x, float y)
    {
        if (!TryHitFrame(x, y, out var hit) || !hit.View.ScrollingEnabled)
            return false;

        var metrics = GetFrameScrollMetrics(hit.Box, hit.View);
        var frameRect = new RectangleF(0, 0, hit.Box.Width, hit.Box.Height);
        float localX = hit.ViewX;
        float localY = hit.ViewY;
        if (metrics.Vertical)
        {
            var track = GetFrameVerticalScrollbarRect(frameRect, metrics);
            if (track.Contains(localX, localY))
            {
                const float arrow = 16f;
                var thumb = GetFrameVerticalThumb(track, metrics, hit.View.Scroll.Y);
                if (thumb.Contains(localX, localY))
                {
                    _frameScrollbarDragBox = hit.Box;
                    _frameScrollbarDragView = hit.View;
                    _frameScrollbarDragAxis = FrameScrollbarAxis.Vertical;
                    _frameScrollbarDragStartPointer = y;
                    _frameScrollbarDragStartScroll = hit.View.Scroll.Y;
                    _focusedFrame = hit.Box;
                    return true;
                }
                if (localY < thumb.Top && localY > track.Top + arrow)
                    hit.View.Scroll.Y = Math.Max(0f, hit.View.Scroll.Y - metrics.ViewportHeight);
                else if (localY > thumb.Bottom && localY < track.Bottom - arrow)
                    hit.View.Scroll.Y = Math.Min(metrics.MaxScrollY, hit.View.Scroll.Y + metrics.ViewportHeight);
                else if (localY <= track.Top + arrow)
                    hit.View.Scroll.Y = Math.Max(0f, hit.View.Scroll.Y - 40f);
                else if (localY >= track.Bottom - arrow)
                    hit.View.Scroll.Y = Math.Min(metrics.MaxScrollY, hit.View.Scroll.Y + 40f);
                _focusedFrame = hit.Box;
                RecomposeFrameTree(hit.View);
                return true;
            }
        }

        if (metrics.Horizontal)
        {
            var track = GetFrameHorizontalScrollbarRect(frameRect, metrics);
            if (track.Contains(localX, localY))
            {
                const float arrow = 16f;
                var thumb = GetFrameHorizontalThumb(track, metrics, hit.View.Scroll.X);
                if (thumb.Contains(localX, localY))
                {
                    _frameScrollbarDragBox = hit.Box;
                    _frameScrollbarDragView = hit.View;
                    _frameScrollbarDragAxis = FrameScrollbarAxis.Horizontal;
                    _frameScrollbarDragStartPointer = x;
                    _frameScrollbarDragStartScroll = hit.View.Scroll.X;
                    _focusedFrame = hit.Box;
                    return true;
                }
                if (localX < thumb.Left && localX > track.Left + arrow)
                    hit.View.Scroll.X = Math.Max(0f, hit.View.Scroll.X - metrics.ViewportWidth);
                else if (localX > thumb.Right && localX < track.Right - arrow)
                    hit.View.Scroll.X = Math.Min(metrics.MaxScrollX, hit.View.Scroll.X + metrics.ViewportWidth);
                else if (localX <= track.Left + arrow)
                    hit.View.Scroll.X = Math.Max(0f, hit.View.Scroll.X - 40f);
                else if (localX >= track.Right - arrow)
                    hit.View.Scroll.X = Math.Min(metrics.MaxScrollX, hit.View.Scroll.X + 40f);
                _focusedFrame = hit.Box;
                RecomposeFrameTree(hit.View);
                return true;
            }
        }
        return false;
    }

    private readonly record struct FrameHit(LayoutBox Box, FrameView View, float LocalX, float LocalY, float ViewX, float ViewY);

    private bool TryHitFrame(float x, float y, out FrameHit hit)
    {
        foreach (var (box, view) in _frames)
        {
            if (!box.BorderRect.Contains(x, y)) continue;
            float viewX = x - box.X, viewY = y - box.Y;
            float localX = viewX + view.Scroll.X, localY = viewY + view.Scroll.Y;
            if (TryHitNestedFrame(view, localX, localY, out hit)) return true;
            hit = new FrameHit(box, view, localX, localY, viewX, viewY); return true;
        }
        hit = default; return false;
    }

    private static bool TryHitNestedFrame(FrameView parent, float parentX, float parentY, out FrameHit hit)
    {
        foreach (var (childBox, childView) in parent.ChildFrames)
        {
            if (!childBox.BorderRect.Contains(parentX, parentY)) continue;
            float viewX = parentX - childBox.X, viewY = parentY - childBox.Y;
            float localX = viewX + childView.Scroll.X, localY = viewY + childView.Scroll.Y;
            if (TryHitNestedFrame(childView, localX, localY, out hit)) return true;
            hit = new FrameHit(childBox, childView, localX, localY, viewX, viewY); return true;
        }
        hit = default; return false;
    }

    private LayoutBox? FrameBoxAtPoint(float x, float y) => TryHitFrame(x, y, out var hit) ? hit.Box : null;

    private bool TryFindFrameBox(FrameView view, out LayoutBox box)
    {
        if (TryFindFrameHost(view, out _, out var found) && found != null)
        { box = found; return true; }
        box = null!; return false;
    }

    // Returns the frame view owning a frame layout box, including nested
    // ChildFrames. _frames only contains top-level frame boxes, so direct
    // dictionary lookups are insufficient for selection/focus inside an
    // embedded frame hierarchy.
    private static bool TryGetFrameViewForBox(FrameView current, LayoutBox target,
                                               out FrameView? view)
    {
        foreach (var (childBox, childView) in current.ChildFrames)
        {
            if (ReferenceEquals(childBox, target))
            {
                view = childView;
                return true;
            }
            if (TryGetFrameViewForBox(childView, target, out view))
                return true;
        }
        view = null;
        return false;
    }

    private bool TryGetFrameViewForBox(LayoutBox target, out FrameView? view)
    {
        foreach (var (topBox, topView) in _frames)
        {
            if (ReferenceEquals(topBox, target))
            {
                view = topView;
                return true;
            }
            if (TryGetFrameViewForBox(topView, target, out view))
                return true;
        }
        view = null;
        return false;
    }

    // Computes a frame's actual destination rectangle in top-level canvas
    // coordinates. Child frame boxes are expressed in their parent's document
    // coordinates, so simply using childBox.X/Y produces the wrong offset for
    // nested selections.
    private bool TryGetFrameDestinationRect(FrameView target, out RectangleF rect)
    {
        foreach (var (topBox, topView) in _frames)
        {
            var topRect = new RectangleF(
                topBox.X - _scrollOffset.X,
                topBox.Y - _scrollOffset.Y,
                topBox.Width, topBox.Height);
            if (ReferenceEquals(topView, target))
            {
                rect = topRect;
                return true;
            }
            if (TryGetNestedFrameDestinationRect(topView, target, topRect, out rect))
                return true;
        }
        rect = RectangleF.Empty;
        return false;
    }

    private static bool TryGetNestedFrameDestinationRect(FrameView parent, FrameView target,
                                                          RectangleF parentRect,
                                                          out RectangleF rect)
    {
        foreach (var (childBox, childView) in parent.ChildFrames)
        {
            var childRect = new RectangleF(
                parentRect.X + childBox.X - parent.Scroll.X,
                parentRect.Y + childBox.Y - parent.Scroll.Y,
                childBox.Width, childBox.Height);
            if (ReferenceEquals(childView, target))
            {
                rect = childRect;
                return true;
            }
            if (TryGetNestedFrameDestinationRect(childView, target, childRect, out rect))
                return true;
        }
        rect = RectangleF.Empty;
        return false;
    }

    private bool TryGetFocusedTextareaBox(float x, float y, out LayoutBox box)
    {
        box = null!;
        if (_focusedInput?.TagName != "textarea") return false;
        if (!TryGetEditableFieldAtPoint(x, y, out var field, out var fieldBox, out var frameView, out var frameHit) ||
            !ReferenceEquals(field, _focusedInput) || fieldBox == null)
            return false;
        float localX = frameView == null ? x : frameHit.LocalX;
        float localY = frameView == null ? y : frameHit.LocalY;
        if (!fieldBox.BorderRect.Contains(localX, localY)) return false;
        box = fieldBox;
        return true;
    }

    private bool TryGetFocusedTextareaScrollbarPoint(float x, float y,
                                                      out LayoutBox box,
                                                      out float localX,
                                                      out float localY)
    {
        box = null!;
        localX = localY = 0;
        if (_focusedInput?.TagName != "textarea") return false;

        var frameView = _focusedInputFrame;
        var root = frameView?.RootBox ?? _rootBox;
        if (root == null) return false;

        if (frameView == null)
        {
            localX = x;
            localY = y;
        }
        else
        {
            if (!TryHitFrame(x, y, out var hit) || !ReferenceEquals(hit.View, frameView))
                return false;
            localX = hit.LocalX;
            localY = hit.LocalY;
        }

        // Do not use deepest-box hit testing here: the scrollbar sits on the
        // same visual face as the textarea's text child, so generic hit-testing
        // can report the text node and send the click into text selection.
        var foundBox = FindBoxForElement(root, _focusedInput);
        if (foundBox == null || !foundBox.BorderRect.Contains(localX, localY)) return false;
        box = foundBox;

        var geo = GetTextareaGeometry(_focusedInput, box, frameView);
        if (geo == null || !geo.NeedsVerticalScrollbar) return false;

        var face = box.ContentRect;
        return GetTextareaScrollbarRect(face).Contains(localX, localY);
    }

    private bool TryGetTextareaHorizontalScrollbarPoint(
        float x, float y, out DomElement textarea, out LayoutBox box,
        out FrameView? frameView, out float localX)
    {
        textarea = null!;
        box = null!;
        frameView = null;
        localX = 0f;
        float localY;
        if (TryHitFrame(x, y, out var frameHit))
        {
            frameView = frameHit.View;
            localX = frameHit.LocalX;
            localY = frameHit.LocalY;
        }
        else
        {
            localX = x;
            localY = y;
        }
        var root = frameView?.RootBox ?? _rootBox;
        if (root == null) return false;
        var hitElement = HitTestDeepestBox(root, localX, localY)?.Element;
        var foundTextarea = hitElement?.TagName == "textarea"
            ? hitElement : hitElement == null ? null : FindAncestor(hitElement, "textarea");
        if (foundTextarea == null) return false;
        var foundBox = FindBoxForElement(root, foundTextarea);
        if (foundBox == null || !foundBox.BorderRect.Contains(localX, localY))
            return false;
        var geo = GetTextareaGeometry(foundTextarea, foundBox, frameView);
        if (geo == null || !geo.NeedsHorizontalScrollbar ||
            !GetTextareaHorizontalScrollbarRect(foundBox.ContentRect,
                geo.NeedsVerticalScrollbar).Contains(localX, localY))
            return false;
        textarea = foundTextarea;
        box = foundBox;
        return true;
    }

    private static LayoutBox? FindBoxForElement(LayoutBox root, DomElement element) =>
        Engine.Layout.HitTester.BoxForElement(root, element);

    private static DomElement? FindAncestor(DomElement element, string tagName) =>
        Engine.Forms.FormSubmitter.FindAncestor(element, tagName);

    // ─────────────────────────────────────────────────────────────────────
    // Click dispatch
    // ─────────────────────────────────────────────────────────────────────

    private void HandleClickInView(FrameView view, LayoutBox frameBox, float lx, float ly,
                                   JsObject? mouseEvent = null)
    {
        var element = HitTestElement(view.RootBox, lx, ly);
        if (element == null) return;
        // FIX: frame clicks ran on the PAGE interpreter — frame scripts'
        // own handlers (and their onsubmit) never saw them.
        HandleElementClick(element, view.Document, view.Interpreter ?? _jsInterpreter,
            lx, ly, isFrame: true, frameView: view, mouseEvent: mouseEvent);
    }

    private void HandleElementClick(DomElement element, DomDocument document,
                                    JsInterpreter? js, float x, float y,
                                    bool isFrame, FrameView? frameView = null,
                                    JsObject? mouseEvent = null)
    {
        var layoutRoot = frameView?.RootBox ?? _rootBox;

        // List-box rows are laid out as option elements, but activation belongs
        // to their owning select control.
        if (element.TagName == "option")
        {
            for (var parent = element.Parent as DomElement; parent != null;
                 parent = parent.Parent as DomElement)
            {
                if (parent.TagName != "select") continue;
                element = parent;
                break;
            }
        }

        if (element.TagName == "input")
        {
            if (element.HasAttr("disabled"))
                return;

            string type = element.GetAttrOrDefault("type", "text").Trim().ToLowerInvariant();
            if (type == "file")
            {
                var clickResult = js?.FireEvent(element, "onclick", mouseEvent);
                if (clickResult is JsValue { Type: JsType.Boolean } clickB && !clickB.ToBoolean())
                    return;
                ChooseFileForInput(element, js);
                return;
            }
            if (type is "text" or "password")
            {
                FocusControl(element, GetFieldText(element).Length, js);
                js?.FireEvent(element, "onclick", mouseEvent);
                return;
            }
            if (type is "checkbox")
            {
                if (element.HasAttr("checked")) element.SetAttr("checked", null);
                else element.SetAttr("checked", "");
                js?.FireEvent(element, "onclick", mouseEvent);
                RequestRerender();
                return;
            }
            if (type is "radio")
            {
                string? name = element.GetAttr("name");
                if (name != null)
                {
                    foreach (var other in document.ElementDescendants()
                        .Where(o => o.TagName == "input" &&
                                    o.GetAttrOrDefault("type", "")
                                        .Trim().Equals("radio", StringComparison.OrdinalIgnoreCase) &&
                                    o.GetAttr("name") == name))
                        other.SetAttr("checked", null);
                }
                element.SetAttr("checked", "");
                js?.FireEvent(element, "onclick", mouseEvent);
                RequestRerender();
                return;
            }
            if (type is "submit" or "image")
            {
                // Browsers run the click handler first; returning false cancels the submit.
                var clickResult = js?.FireEvent(element, "onclick", mouseEvent);
                if (clickResult is JsValue { Type: JsType.Boolean } clickB && !clickB.ToBoolean())
                    return;

                var form = FindEnclosingForm(element);
                if (form != null)
                {
                    (string, int, int)? imageClick = null;
                    if (type == "image" && element.HasAttr("name") && layoutRoot != null)
                    {
                        var imgBox = FindBoxForElement(layoutRoot, element);
                        if (imgBox != null)
                            imageClick = (element.GetAttr("name")!,
                                (int)(x - imgBox.X), (int)(y - imgBox.Y));
                    }
                    SubmitFormInternal(form, document, js, imageClick, frameView, element);
                }
                return;
            }
            if (type is "reset")
            {
                js?.FireEvent(element, "onclick", mouseEvent);
                ResetForm(FindEnclosingForm(element));
                RequestRerender();
                return;
            }
            if (type is "button")
            {
                js?.FireEvent(element, "onclick", mouseEvent);
                return;
            }
            return;
        }

        if (element.TagName == "button")
        {
            if (element.GetAttrOrDefault("type", "submit").Trim().ToLowerInvariant() == "submit")
            {
                var clickResult = js?.FireEvent(element, "onclick", mouseEvent);
                if (clickResult is JsValue { Type: JsType.Boolean } clickB && !clickB.ToBoolean())
                    return;

                var form = FindEnclosingForm(element);
                if (form != null)
                {
                    SubmitFormInternal(form, document, js, null, frameView, element);
                }
                return;
            }
            js?.FireEvent(element, "onclick", mouseEvent);
            return;
        }

        if (element.TagName == "select")
        {
            if (element.HasAttr("multiple") || element.GetAttrInt("size", 1) > 1)
            {
                SelectListBoxOption(element, x, y, js, layoutRoot);
                return;
            }
            ShowSelectDropdown(element, js, frameView);
            return;
        }

        if (element.TagName == "textarea")
        {
            FocusControl(element, GetFieldText(element).Length, js);
            return;
        }

        var anchor = element.TagName == "a" ? element : FindAncestor(element, "a");
        if (anchor != null && anchor.HasAttr("href"))
        {
            string href = anchor.GetAttr("href")!;

            // Click handlers run before an anchor's default navigation. A
            // handler returning false cancels that navigation, which is the
            // classic JS pattern used by javascript-basic.html.
            var clickResult = js?.FireEvent(anchor, "onclick", mouseEvent);
            if (clickResult is JsValue { Type: JsType.Boolean } clickB && !clickB.ToBoolean())
                return;

            string trimmedHref = href.TrimStart();
            if (trimmedHref.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                try { js?.ExecuteString(trimmedHref[11..]); }
                catch { }
                return;
            }
            if (trimmedHref.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase))
            {
                if (!BrowserRuntime.VbScriptEnabled) return;
                RunVbsScript(document, trimmedHref[9..]);
                return;
            }

            // External mail links are absolute by definition and must be
            // handled before requiring a document BaseUrl.  Frame documents
            // can legitimately have a missing/placeholder BaseUrl while still
            // containing <a href="mailto:..."> links; those links should open
            // the host mail handler rather than falling through to generic
            // protocol navigation and an error page.
            if (trimmedHref.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                if (TryNormalizeExternalMailto(trimmedHref, out string mailtoAbs))
                    ExternalProtocolRequested?.Invoke(mailtoAbs);
                return;
            }

            if (document.BaseUrl != null)
            {
                string abs = document.BaseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                    ? Engine.Network.FileUrls.Resolve(document.BaseUrl, href)
                    : document.BaseUrl.Resolve(href).ToAbsolute();

                if (abs.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    ExternalProtocolRequested?.Invoke(abs);
                    return;
                }

                string? target = anchor.GetAttr("target");
                if (string.IsNullOrEmpty(target) && !string.IsNullOrEmpty(document.BaseTarget))
                    target = document.BaseTarget;

                // A fragment pointing back into the CURRENT frame document is
                // same-document navigation.  It must scroll the existing frame
                // view rather than route through LoadFrameAsync and reload the
                // frame.  This is especially important for old 1996 table-based
                // nav links such as <a href="#order">Order</a>.
                if (isFrame && frameView != null &&
                    (string.IsNullOrEmpty(target) || target == "_self") &&
                    IsSameDocumentUrl(abs, document.BaseUrl.ToAbsolute()))
                {
                    string fragment = ParsedUrl.Parse(abs).Fragment;
                    if (!string.IsNullOrEmpty(fragment))
                    {
                        ScrollFrameToAnchor(frameView, fragment);
                        return;
                    }
                }

                NavigateWithTarget(abs, target, isFrame ? frameView : null, document);
            }
            return;
        }

        if (element.TagName == "img" && element.HasAttr("usemap"))
        {
            HandleImageMapClick(element, document, x, y, layoutRoot);
            return;
        }

        if (element.TagName == "img" && element.HasAttr("ismap"))
        {
            var ismapAnchor = FindAncestor(element, "a");
            var href = ismapAnchor?.GetAttr("href");
            if (href != null && document.BaseUrl != null && layoutRoot != null)
            {
                var box = FindBoxForElement(layoutRoot, element);
                float relX = box != null ? x - box.X : 0;
                float relY = box != null ? y - box.Y : 0;
                string abs = document.BaseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                    ? Engine.Network.FileUrls.Resolve(document.BaseUrl, href)
                    : document.BaseUrl.Resolve(href).ToAbsolute();
                string sep = abs.Contains('?') ? "&" : "?";
                NavigateRequested?.Invoke($"{abs}{sep}{(int)relX},{(int)relY}");
                return;
            }
        }

        js?.FireEvent(element, "onclick", mouseEvent);
    }

    private void SelectListBoxOption(DomElement select, float x, float y,
                                     JsInterpreter? js, LayoutBox? layoutRoot)
    {
        if (layoutRoot == null || _fontCache == null) return;
        var box = FindBoxForElement(layoutRoot, select);
        if (box == null) return;

        // OPTGROUP-aware row model — identical geometry to the renderer's
        // listbox painting: group headers occupy a row, are painted bold,
        // and are NOT selectable. Clicks on them do nothing.
        var rows = Engine.Layout.SelectRowModel.Build(select);
        var options = rows.Where(r => r.Option != null).Select(r => r.Option!).ToList();
        if (rows.Count == 0 || options.Count == 0) return;

        var font = ResolveFieldFont(select);
        if (font == null) return;
        float rowHeight = font.GetHeight(MeasureGraphics) + 2f;
        int visibleRows = GetSelectVisibleRows(select);
        int scrollOffset = GetSelectScrollOffset(select);
        int index = scrollOffset + (int)Math.Floor((y - box.ContentRect.Y) / rowHeight);
        if (index < scrollOffset || index >= Math.Min(scrollOffset + visibleRows, rows.Count)) return;
        if (!Engine.Layout.SelectRowModel.IsSelectable(rows[index])) return;

        var captured = rows[index].Option!;
        // Range selection works in OPTION index space, not row space.
        int optionIndex = options.IndexOf(captured);
        bool toggle = (ModifierKeys & Keys.Control) == Keys.Control;
        int anchorIndex = 0;
        bool range = (ModifierKeys & Keys.Shift) == Keys.Shift &&
                     select.HasAttr("multiple") &&
                     _selectRangeAnchors.TryGetValue(select, out anchorIndex);

        if (range)
        {
            int lo = Math.Min(anchorIndex, optionIndex);
            int hi = Math.Max(anchorIndex, optionIndex);
            foreach (var option in options)
                option.SetAttr("selected", null);
            for (int i = lo; i <= hi; i++)
                if (!Engine.Layout.SelectRowModel.IsDisabled(options[i]))
                    options[i].SetAttr("selected", "");
        }
        else
        {
            if (!toggle)
                foreach (var option in options)
                    option.SetAttr("selected", null);

            if (toggle && captured.HasAttr("selected"))
                captured.SetAttr("selected", null);
            else
                captured.SetAttr("selected", "");
        }

        _selectRangeAnchors[select] = optionIndex;
        js?.FireEvent(select, "change");
        RequestRerender();
    }

    private static bool IsSameDocumentUrl(string left, string right)
    {
        try
        {
            var a = ParsedUrl.Parse(left);
            var b = ParsedUrl.Parse(right);
            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
                   a.Port == b.Port &&
                   string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a.Query, b.Query, StringComparison.Ordinal);
        }
        catch
        {
            int ah = left.IndexOf('#');
            int bh = right.IndexOf('#');
            return string.Equals(ah >= 0 ? left[..ah] : left,
                                 bh >= 0 ? right[..bh] : right,
                                 StringComparison.OrdinalIgnoreCase);
        }
    }

    public void ScrollFrameToAnchor(FrameView frame, string anchorName)
    {
        if (frame == null || frame.RootBox == null || frame.Document == null ||
            string.IsNullOrEmpty(anchorName))
            return;

        var target = frame.Document.ElementDescendants()
            .FirstOrDefault(e =>
                (e.TagName == "a" &&
                 (e.GetAttr("name") ?? "").Equals(anchorName, StringComparison.OrdinalIgnoreCase)) ||
                (e.GetAttr("id") ?? "").Equals(anchorName, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;

        // Legacy named anchors are often empty (<a name="order"></a>) and
        // therefore have no layout box. Resolve the anchor to the first real
        // laid-out node that follows it rather than the wrapper's start.
        var box = FindAnchorScrollBox(frame.RootBox, target);
        if (box == null) return;

        LayoutBox? frameBox = null;
        foreach (var (candidateBox, candidateView) in _frames)
        {
            if (ReferenceEquals(candidateView, frame))
            {
                frameBox = candidateBox;
                break;
            }

            if (TryFindChildFrameBox(candidateView, frame, out var childBox))
            {
                frameBox = childBox;
                break;
            }
        }

        // A nested frame can be reachable through a parent's ChildFrames tree
        // even when it is not represented in the top-level _frames dictionary.
        if (frameBox == null)
        {
            foreach (var (_, candidateView) in _frames)
            {
                if (TryFindChildFrameBox(candidateView, frame, out var childBox))
                {
                    frameBox = childBox;
                    break;
                }
            }
        }

        float viewportHeight = frameBox?.Height ?? 0f;
        float contentHeight = Math.Max(frame.ContentSize.Height, frame.RootBox.Height);
        float maxY = Math.Max(0f, contentHeight - viewportHeight);
        frame.Scroll.Y = Math.Clamp(box.Y - 10f, 0f, maxY);
        CloseMenusOnScroll();
        _focusedFrame = frameBox;
        if (frameBox != null)
            UpdateFrameMetrics(frameBox, frame);
        RecomposeFrameTree(frame);
    }

    private static bool TryFindChildFrameBox(FrameView parent, FrameView target,
                                              out LayoutBox? result)
    {
        foreach (var (childBox, childView) in parent.ChildFrames)
        {
            if (ReferenceEquals(childView, target))
            {
                result = childBox;
                return true;
            }

            if (TryFindChildFrameBox(childView, target, out result))
                return true;
        }

        result = null;
        return false;
    }

    private static LayoutBox? FindAnchorScrollBox(LayoutBox root, DomElement target)
    {
        var direct = FindBoxForElement(root, target);
        if (direct != null && (direct.Width > 0f || direct.Height > 0f))
            return direct;

        // Walk forward in document order. This intentionally skips the empty
        // anchor itself and any other zero-sized legacy anchors until it reaches
        // the first element that actually participates in layout.
        DomNode? cursor = target;
        while (cursor != null)
        {
            for (var sibling = cursor.NextSibling; sibling != null;
                 sibling = sibling.NextSibling)
            {
                var candidate = FindFirstLayoutBox(root, sibling);
                if (candidate != null)
                    return candidate;
            }

            // If the anchor is the final child of a wrapper, continue with the
            // wrapper's following siblings instead of using the wrapper itself,
            // whose box begins before the anchor.
            cursor = cursor.Parent;
        }

        return null;
    }

    private static LayoutBox? FindFirstLayoutBox(LayoutBox root, DomNode node)
    {
        if (node is DomElement element)
        {
            var box = FindBoxForElement(root, element);
            if (box != null && (box.Width > 0f || box.Height > 0f))
                return box;

            foreach (var descendant in element.ElementDescendants())
            {
                box = FindBoxForElement(root, descendant);
                if (box != null && (box.Width > 0f || box.Height > 0f))
                    return box;
            }
        }

        return null;
    }

    private static FrameView? FindNamedFrameRecursive(FrameView current, string target)
    {
        if (string.Equals(current.Name, target, StringComparison.OrdinalIgnoreCase))
            return current;
        foreach (var (_, child) in current.ChildFrames)
        {
            var found = FindNamedFrameRecursive(child, target);
            if (found != null) return found;
        }
        return null;
    }

    private static FrameView? FindParentOfFrameRecursive(FrameView current, FrameView target)
    {
        foreach (var (_, child) in current.ChildFrames)
        {
            if (ReferenceEquals(child, target)) return current;
            var found = FindParentOfFrameRecursive(child, target);
            if (found != null) return found;
        }
        return null;
    }

    private FrameView? FindNamedFrameForNavigation(FrameView? sourceFrame, string target)
    {
        target = target.Trim();
        if (target.Length == 0) return null;

        // A named target inside a nested frameset resolves to the nearest
        // frameset context first.  Without this, a nested frame named "main"
        // could accidentally resolve to the OUTER frames.html main frame,
        // breaking links on pages such as 1996-corporate.html.
        if (sourceFrame != null)
        {
            foreach (var (_, child) in sourceFrame.ChildFrames)
            {
                var found = FindNamedFrameRecursive(child, target);
                if (found != null) return found;
            }

            FrameView? parent = null;
            foreach (var (_, top) in _frames)
            {
                if (ReferenceEquals(top, sourceFrame)) break;
                parent = FindParentOfFrameRecursive(top, sourceFrame);
                if (parent != null) break;
            }
            if (parent != null)
            {
                foreach (var (_, sibling) in parent.ChildFrames)
                {
                    if (ReferenceEquals(sibling, sourceFrame)) continue;
                    var found = FindNamedFrameRecursive(sibling, target);
                    if (found != null) return found;
                }
                var inParent = FindNamedFrameRecursive(parent, target);
                if (inParent != null && !ReferenceEquals(inParent, sourceFrame)) return inParent;
            }
        }

        foreach (var (_, view) in _frames)
        {
            var found = FindNamedFrameRecursive(view, target);
            if (found != null) return found;
        }
        return null;
    }

    public FrameView? FindFrameByName(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        foreach (var (_, view) in _frames)
        {
            var found = FindNamedFrameRecursive(view, target.Trim());
            if (found != null) return found;
        }
        return null;
    }

    private static bool TryNormalizeExternalMailto(string href, out string absolute)
    {
        absolute = "";
        string s = href.Trim();
        if (!s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            return false;

        // Keep the URI opaque; reject control characters and quotes.  The
        // mail client's registered handler substitutes the URL into its
        // command template — a raw quote from a hostile page must never
        // reach it (ShellExecute argument injection).
        foreach (char c in s)
            if (c < ' ' || c == '\x7F' || c == '"')
                return false;
        if (s.Contains('\'') || s.Length > 2000)
            return false;

        absolute = "mailto:" + s[7..].Replace(" ", "%20");
        return true;
    }

    public event Action? FileNavigationBlocked;
    public Func<string, bool>? ScriptNavigationAllowed;

    private void NavigateWithTarget(string absUrl, string? target, FrameView? sourceFrame,
                                    DomDocument initiator)
    {
        if (absUrl.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !BrowserRuntime.AllowPageFileAccess &&
            initiator.DocumentUrl?.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase) != true)
        {
            FileNavigationBlocked?.Invoke();
            return;
        }

        target = target?.Trim();

        if (string.IsNullOrEmpty(target) || target == "_self")
        {
            if (sourceFrame != null)
            {
                FrameNavigationRequested?.Invoke((this, sourceFrame, absUrl));
                return;
            }
            NavigateRequested?.Invoke(absUrl);
            return;
        }

        if (target == "_top")
        {
            NavigateRequested?.Invoke(absUrl);
            return;
        }

        if (target == "_parent")
        {
            if (sourceFrame != null &&
                TryFindFrameHost(sourceFrame, out var parentView, out _) &&
                parentView != null)
            {
                FrameNavigationRequested?.Invoke((this, parentView, absUrl));
            }
            else
            {
                NavigateRequested?.Invoke(absUrl);
            }
            return;
        }

        if (target == "_blank")
        {
            OpenNewWindow(absUrl);
            return;
        }

        FrameView? named = FindNamedFrameForNavigation(sourceFrame, target);
        if (named != null)
        {
            FrameNavigationRequested?.Invoke((this, named, absUrl));
            return;
        }

        OpenNewWindow(absUrl);
    }

    public event Action<(BrowserCanvas Canvas, FrameView Frame, string Url)>? FrameNavigationRequested;

    // ─────────────────────────────────────────────────────────────────────
    // Focus cycling
    // ─────────────────────────────────────────────────────────────────────

    private void MoveFocusToNextControl(int direction)
    {
        if (_document == null || _rootBox == null) return;

        var controls = new List<(DomElement Element, FrameView? Frame)>();
        controls.AddRange(TabNavigation.GetSequentialFocusOrder(_document)
            .Where(element => IsTabStopRendered(element, _rootBox))
            .Select(element => (element, (FrameView?)null)));
        foreach (var frame in EnumerateFrameViews())
        {
            controls.AddRange(TabNavigation.GetSequentialFocusOrder(frame.Document)
                .Where(element => IsTabStopRendered(element, frame.RootBox))
                .Select(element => (element, (FrameView?)frame)));
        }
        if (controls.Count == 0) return;

        var current = FindFocusedDocument();
        int idx = current.Element != null
            ? controls.FindIndex(item => ReferenceEquals(item.Element, current.Element) &&
                                         ReferenceEquals(item.Frame, current.Frame))
            : -1;
        int next;
        if (idx >= 0)
        {
            next = TabNavigation.GetNextIndex(idx, controls.Count, direction);
        }
        else if (current.Frame != null)
        {
            int firstInFrame = controls.FindIndex(item =>
                ReferenceEquals(item.Frame, current.Frame));
            int lastInFrame = controls.FindLastIndex(item =>
                ReferenceEquals(item.Frame, current.Frame));
            if (firstInFrame < 0)
                next = TabNavigation.GetNextIndex(-1, controls.Count, direction);
            else
                next = direction > 0 ? firstInFrame : lastInFrame;
        }
        else
        {
            next = TabNavigation.GetNextIndex(-1, controls.Count, direction);
        }

        var (target, targetFrame) = controls[next];
        FocusTabStop(target, targetFrame, keyboardNavigation: true);

        var root = targetFrame?.RootBox ?? _rootBox;
        var box = FindBoxForElement(root, target);
        if (box != null && targetFrame == null)
        {
            if (box.Y < _scrollOffset.Y + 20)
                ScrollTo((int)_scrollOffset.X, (int)box.Y - 20);
            else if (box.Y > _scrollOffset.Y + ClientSize.Height - 40)
                ScrollTo((int)_scrollOffset.X, (int)box.Y - ClientSize.Height + 40);
        }
        else if (box != null && targetFrame != null)
        {
            EnsureFrameFocusVisible(targetFrame, box);
        }

        Invalidate();
    }

    private IEnumerable<FrameView> EnumerateFrameViews()
    {
        if (_rootBox == null)
            yield break;

        foreach (var box in _rootBox.Descendants())
        {
            if (box.BoxType != BoxType.Frame ||
                !_frames.TryGetValue(box, out var view))
                continue;

            yield return view;
            foreach (var nested in EnumerateChildFrameViews(view))
                yield return nested;
        }
    }

    private static IEnumerable<FrameView> EnumerateChildFrameViews(FrameView parent)
    {
        foreach (var (_, child) in parent.ChildFrames
                     .OrderBy(item => item.Box.Y)
                     .ThenBy(item => item.Box.X))
        {
            yield return child;
            foreach (var nested in EnumerateChildFrameViews(child))
                yield return nested;
        }
    }

    private (DomDocument? Document, DomElement? Element, FrameView? Frame,
             JsInterpreter? Interpreter) FindFocusedDocument()
    {
        if (_hasKeyboardFocusContext)
        {
            if (_keyboardFocusFrame != null)
                return (_keyboardFocusFrame.Document,
                    _keyboardFocusFrame.Document.FocusedElement,
                    _keyboardFocusFrame, _keyboardFocusFrame.Interpreter);
            return (_document, _document?.FocusedElement, null, _jsInterpreter);
        }

        if (_document?.FocusedElement is { } focused)
            return (_document, focused, null, _jsInterpreter);

        foreach (var frame in EnumerateFrameViews())
        {
            if (frame.Document.FocusedElement is { } frameFocused)
                return (frame.Document, frameFocused, frame, frame.Interpreter);
        }

        return (null, null, null, null);
    }

    private static bool IsTabStopRendered(DomElement element, LayoutBox rootBox)
    {
        if (FindBoxForElement(rootBox, element) == null) return false;

        for (DomNode? node = element; node is DomElement current; node = node.Parent)
        {
            if (current.Style is { Display: DisplayValue.None })
                return false;
        }
        return element.Style?.Visibility != VisibilityValue.Hidden;
    }

    private void EnsureFrameFocusVisible(FrameView frame, LayoutBox box)
    {
        if (TryGetFrameBoxForView(frame, out var frameBox))
        {
            var metrics = GetFrameScrollMetrics(frameBox, frame);
            float nextX = frame.Scroll.X;
            float nextY = frame.Scroll.Y;
            if (box.X < nextX + 20)
                nextX = box.X - 20;
            else if (box.X + box.Width > nextX + metrics.ViewportWidth - 20)
                nextX = box.X + box.Width - metrics.ViewportWidth + 20;
            if (box.Y < nextY + 20)
                nextY = box.Y - 20;
            else if (box.Y + box.Height > nextY + metrics.ViewportHeight - 20)
                nextY = box.Y + box.Height - metrics.ViewportHeight + 20;

            frame.Scroll.X = Math.Clamp(nextX, 0, metrics.MaxScrollX);
            frame.Scroll.Y = Math.Clamp(nextY, 0, metrics.MaxScrollY);
            RecomposeFrameTree(frame);
        }

        if (TryGetFrameScreenRect(frame, out var rect))
        {
            var viewport = GetViewportSize();
            float nextX = _scrollOffset.X;
            float nextY = _scrollOffset.Y;
            if (rect.Left < 0) nextX += rect.Left;
            else if (rect.Right > viewport.Width) nextX += rect.Right - viewport.Width;
            if (rect.Top < 0) nextY += rect.Top;
            else if (rect.Bottom > viewport.Height) nextY += rect.Bottom - viewport.Height;
            if (Math.Abs(nextX - _scrollOffset.X) > 0.1f ||
                Math.Abs(nextY - _scrollOffset.Y) > 0.1f)
                ScrollTo((int)nextX, (int)nextY);
        }
    }

    private void FocusTabStop(DomElement target, FrameView? targetFrame,
                              bool keyboardNavigation = false)
    {
        var document = targetFrame?.Document ?? _document;
        if (document == null) return;
        SetKeyboardFocusOutlineVisible(keyboardNavigation);
        var current = FindFocusedDocument();
        if (ReferenceEquals(current.Element, target) &&
            ReferenceEquals(current.Frame, targetFrame))
            return;

        if (current.Element != null && current.Document != null)
        {
            if (ReferenceEquals(_focusedInput, current.Element))
                BlurField(updateCssFocus: false);
            else
                current.Interpreter?.FireEvent(current.Element, "onblur");

            UpdateCssInteractionState(current.Document, current.Document.HoveredElement,
                current.Document.ActiveElement, null);
        }

        _keyboardFocusFrame = targetFrame;
        _hasKeyboardFocusContext = true;
        var js = targetFrame?.Interpreter ?? _jsInterpreter;
        if (IsEditableField(target))
        {
            FocusControl(target, GetFieldText(target).Length, js, targetFrame);
            return;
        }

        UpdateCssInteractionState(document, document.HoveredElement,
            document.ActiveElement, target, relayout: false);
        js?.FireEvent(target, "onfocus");
    }

    // ─────────────────────────────────────────────────────────────────────
    // Select dropdown
    // ─────────────────────────────────────────────────────────────────────

    // The popup is a WinForms ListBox, so it needs a GDI font matching the control's CSS.
    private static System.Drawing.Font CreatePopupFont(ComputedStyle? css, float zoom)
    {
        var style = System.Drawing.FontStyle.Regular;
        if (css != null && (int)css.FontWeight >= 600) style |= System.Drawing.FontStyle.Bold;
        if (css != null && css.FontStyle != FontStyleValue.Normal) style |= System.Drawing.FontStyle.Italic;
        float size = Math.Max(8f, (css?.FontSize ?? 13f) * zoom);

        foreach (var entry in css?.FontFamily ?? [])
        {
            string name = entry.Trim().Trim('\'', '"');
            var generic = name.ToLowerInvariant() switch
            {
                "monospace" => System.Drawing.FontFamily.GenericMonospace,
                "serif" => System.Drawing.FontFamily.GenericSerif,
                "sans-serif" => System.Drawing.FontFamily.GenericSansSerif,
                _ => null
            };
            if (generic != null)
                return new System.Drawing.Font(generic, size, style, System.Drawing.GraphicsUnit.Pixel);

            // GDI+ silently substitutes a default for unknown names, so check what we got.
            var font = new System.Drawing.Font(name, size, style, System.Drawing.GraphicsUnit.Pixel);
            if (font.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return font;
            font.Dispose();
        }

        return new System.Drawing.Font("Microsoft Sans Serif", size, style,
            System.Drawing.GraphicsUnit.Pixel);
    }

    private void ShowSelectDropdown(DomElement select, JsInterpreter? js, FrameView? frameView = null)
    {
        // Clicks run on the engine thread, which has no message loop: a popup
        // created there paints but never gets input.
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowSelectDropdown(select, js, frameView));
            return;
        }

        var options = select.Descendants()
            .OfType<DomElement>()
            .Where(o => o.TagName == "option")
            .ToList();
        if (options.Count == 0) return;
        var rows = Engine.Layout.SelectRowModel.Build(select);
        bool isMultiple = select.HasAttr("multiple");

        // The option the control currently shows — the popup must mark it.
        var currentOpt = options.FirstOrDefault(o => o.HasAttr("selected"))
                      ?? options.FirstOrDefault();

        CloseOpenSelectMenu();
        // A bare drop-down, not a ContextMenuStrip: menu margins don't fit a list.
        var menu = new ToolStripDropDown
        {
            // Keep the popup open while the pointer merely leaves its bounds,
            // while restoring normal dismissal for a committed item click or
            // a click elsewhere on the page.  AutoClose=true does exactly that
            // without making simple pointer travel outside the popup dismiss it.
            AutoClose = true,
            DropShadowEnabled = false,
            Padding = new Padding(1),
            Renderer = new ClassicPopupRenderer()
        };
        _openSelectMenu = menu;
        const int popupMaxHeight = 360;
        int selectedIndex = Math.Max(0, options.IndexOf(currentOpt!));
        ListBox optionList;

        if (isMultiple)
        {
            var checkedList = new CheckedListBox
            {
                BorderStyle = BorderStyle.None,
                CheckOnClick = true,
                IntegralHeight = false,
                HorizontalScrollbar = false,
                SelectionMode = SelectionMode.One
            };
            foreach (var opt in options)
                checkedList.Items.Add(GlyphSubstituteOptionLabel(opt), opt.HasAttr("selected"));
            checkedList.SelectedIndex = selectedIndex;
            checkedList.ItemCheck += (_, e) =>
            {
                int index = e.Index;
                bool selected = e.NewValue == CheckState.Checked;
                if (index >= 0 && index < options.Count &&
                    Engine.Layout.SelectRowModel.IsDisabled(options[index]))
                {
                    e.NewValue = e.CurrentValue;
                    return;
                }
                BeginInvoke((Action)(() =>
                {
                    if (index < 0 || index >= options.Count || menu.IsDisposed) return;
                    menu.Close(ToolStripDropDownCloseReason.ItemClicked);
                    RunOnEngine(() =>
                    {
                        options[index].SetAttr("selected", selected ? "" : null);
                        js?.FireEvent(select, "onchange");
                        RequestRerender();
                    });
                }));
            };
            optionList = checkedList;
        }
        else
        {
            var list = new ListBox
            {
                BorderStyle = BorderStyle.None,
                IntegralHeight = false,
                HorizontalScrollbar = false,
                DrawMode = DrawMode.OwnerDrawFixed,
                SelectionMode = SelectionMode.One
            };
            foreach (var row in rows)
                list.Items.Add(GlyphSubstitution.MapGlyphs(row.Label));
            int selectedRow = rows.FindIndex(row =>
                ReferenceEquals(row.Option, currentOpt));
            list.SelectedIndex = Math.Max(0, selectedRow);
            int lastSelectableRow = list.SelectedIndex;
            bool restoringSelection = false;
            list.SelectedIndexChanged += (_, _) =>
            {
                if (restoringSelection) return;
                int index = list.SelectedIndex;
                if (index >= 0 && Engine.Layout.SelectRowModel.IsSelectable(rows[index]))
                {
                    lastSelectableRow = index;
                    return;
                }

                restoringSelection = true;
                list.SelectedIndex = lastSelectableRow;
                restoringSelection = false;
            };
            list.DrawItem += (_, e) =>
            {
                if (e.Index < 0 || e.Index >= rows.Count) return;
                var row = rows[e.Index];
                float left = e.Bounds.Left + 3f + row.Indent;
                if (row.IsGroupHeader)
                {
                    e.Graphics.FillRectangle(System.Drawing.SystemBrushes.Window, e.Bounds);
                    using var headerFont = new System.Drawing.Font(
                        list.Font, System.Drawing.FontStyle.Bold);
                    e.Graphics.DrawString((string)list.Items[e.Index]!,
                        headerFont, System.Drawing.SystemBrushes.WindowText,
                        left, e.Bounds.Top + 1f);
                    return;
                }

                bool highlighted = (e.State & DrawItemState.Selected) != 0;
                if (row.Option != null && Engine.Layout.SelectRowModel.IsDisabled(row.Option))
                {
                    e.Graphics.FillRectangle(System.Drawing.SystemBrushes.Window, e.Bounds);
                    e.Graphics.DrawString((string)list.Items[e.Index]!, list.Font,
                        System.Drawing.SystemBrushes.GrayText, left, e.Bounds.Top + 1f);
                    return;
                }

                using var rowBrush = new System.Drawing.SolidBrush(highlighted
                    ? System.Drawing.Color.Navy : System.Drawing.Color.White);
                e.Graphics.FillRectangle(rowBrush, e.Bounds);
                e.Graphics.DrawString((string)list.Items[e.Index]!, list.Font,
                    highlighted ? System.Drawing.Brushes.White : System.Drawing.Brushes.Black,
                    left, e.Bounds.Top + 1f);
            };
            list.MouseMove += (_, e) =>
            {
                int hovered = list.IndexFromPoint(e.Location);
                if (hovered >= 0 && hovered < rows.Count && hovered != list.SelectedIndex &&
                    Engine.Layout.SelectRowModel.IsSelectable(rows[hovered]))
                    list.SelectedIndex = hovered;
            };
            list.MouseClick += (_, e) =>
            {
                int rowIndex = list.IndexFromPoint(e.Location);
                if (rowIndex >= 0 && rowIndex < rows.Count &&
                    Engine.Layout.SelectRowModel.IsSelectable(rows[rowIndex]) &&
                    rows[rowIndex].Option is { } option)
                    ApplySelectedOption(options.IndexOf(option));
                else if (rowIndex >= 0 && rowIndex < rows.Count)
                    list.SelectedIndex = lastSelectableRow;
            };
            list.KeyDown += (_, e) =>
            {
                int direction = e.KeyCode switch
                {
                    Keys.Up or Keys.Home or Keys.PageUp => -1,
                    Keys.Down or Keys.End or Keys.PageDown => 1,
                    _ => 0
                };
                if (direction != 0)
                {
                    int start = e.KeyCode switch
                    {
                        Keys.Home => 0,
                        Keys.End => rows.Count - 1,
                        Keys.PageUp => Math.Max(0, list.SelectedIndex -
                            Math.Max(1, list.ClientSize.Height / Math.Max(1, list.ItemHeight))),
                        Keys.PageDown => Math.Min(rows.Count - 1, list.SelectedIndex +
                            Math.Max(1, list.ClientSize.Height / Math.Max(1, list.ItemHeight))),
                        _ => list.SelectedIndex + direction
                    };
                    int next = Engine.Layout.SelectRowModel.FindSelectableRow(rows, start, direction);
                    if (next >= 0)
                        list.SelectedIndex = next;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }

                if (e.KeyCode != Keys.Enter || list.SelectedIndex < 0) return;
                if (Engine.Layout.SelectRowModel.IsSelectable(rows[list.SelectedIndex]) &&
                    rows[list.SelectedIndex].Option is { } option)
                    ApplySelectedOption(options.IndexOf(option));
                e.Handled = true;
            };
            optionList = list;
        }

        void ApplySelectedOption(int index)
        {
            if (index < 0 || index >= options.Count) return;
            menu.Close(ToolStripDropDownCloseReason.ItemClicked);
            RunOnEngine(() =>
            {
                foreach (var opt in options)
                    opt.SetAttr("selected", ReferenceEquals(opt, options[index]) ? "" : null);
                js?.FireEvent(select, "onchange");
                RequestRerender();
            });
        }

        var anchorRoot = frameView != null ? frameView.RootBox : _rootBox;
        var anchor = anchorRoot != null ? FindBoxForElement(anchorRoot, select) : null;
        float popupZoom = Math.Max(0.25f, EffectiveZoom);
        var popupFont = CreatePopupFont(select.Style, popupZoom);
        menu.Disposed += (_, _) => popupFont.Dispose();
        optionList.Font = popupFont;
        optionList.BackColor = System.Drawing.Color.White;
        optionList.ForeColor = System.Drawing.Color.Black;
        if (optionList.DrawMode == DrawMode.OwnerDrawFixed)
            optionList.ItemHeight = Math.Min(255, popupFont.Height + 2);
        // Opt out of visual styles so the scrollbar is the old 3-D kind.
        optionList.HandleCreated += (_, _) => SetWindowTheme(optionList.Handle, "", "");
        optionList.IntegralHeight = false;
        int rowHeight = Math.Max(1, optionList.ItemHeight);
        int visibleRows = Math.Max(1, Math.Min(isMultiple ? options.Count : rows.Count,
            (popupMaxHeight - 4) / rowHeight));
        int popupHeight = visibleRows * rowHeight + 4;
        // As wide as the control, or wider if a label needs it.
        int popupWidth = (int)Math.Ceiling((anchor?.BorderRect.Width ?? 150f) * popupZoom);
        foreach (var row in rows)
            popupWidth = Math.Max(popupWidth,
                TextRenderer.MeasureText(row.Label, popupFont).Width + (int)row.Indent
                + SystemInformation.VerticalScrollBarWidth + 6);
        optionList.Size = new System.Drawing.Size(popupWidth, popupHeight);
        var host = new ToolStripControlHost(optionList)
        {
            AutoSize = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Size = optionList.Size
        };
        menu.Items.Add(host);
        menu.Opened += (_, _) => optionList.Focus(); // for the mouse wheel
        menu.Disposed += (s, e) =>
        {
            if (ReferenceEquals(_openSelectMenu, menu))
                _openSelectMenu = null;
        };

        // ContextMenuStrip uses PHYSICAL WinForms client coordinates, while
        // layout boxes use logical CSS coordinates. Always convert through the
        // current effective zoom. For a frame, first resolve the frame viewport
        // origin through all ancestor frame scroll offsets, then add the select's
        // local position. The old code subtracted top-level scroll twice and did
        // not scale by zoom, so the popup drifted after either zoom path.
        System.Drawing.Point pt;
        float zoom = Math.Max(0.25f, EffectiveZoom);
        if (frameView != null && TryGetFrameClientOriginLogical(frameView, out var frameClientX, out var frameClientY))
        {
            var frameBox = frameView.RootBox != null ? FindBoxForElement(frameView.RootBox, select) : null;
            if (frameBox != null)
            {
                var border = frameBox.BorderRect;
                float logicalX = frameClientX + border.X - frameView.Scroll.X;
                float logicalY = frameClientY + border.Bottom - frameView.Scroll.Y;
                pt = new System.Drawing.Point(
                    (int)Math.Round(logicalX * zoom),
                    (int)Math.Round(logicalY * zoom));
            }
            else
            {
                pt = PointToClient(MousePosition);
            }
        }
        else
        {
            var box = _rootBox != null ? FindBoxForElement(_rootBox, select) : null;
            if (box != null)
            {
                var border = box.BorderRect;
                pt = new System.Drawing.Point(
                    (int)Math.Round((border.X - PaintScrollX) * zoom),
                    (int)Math.Round((border.Bottom - PaintScrollY) * zoom));
            }
            else
            {
                pt = PointToClient(MousePosition);
            }
        }
        pt.X = Math.Clamp(pt.X, 0, Math.Max(0, ClientSize.Width - 1));
        pt.Y = Math.Clamp(pt.Y, 0, Math.Max(0, ClientSize.Height - 1));

        TrackMenu(menu);
        menu.Show(this, pt);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string appName, string idList);

    /// <summary>A flat white list with a 1px black edge, like a 90s combo box.</summary>
    private sealed class ClassicPopupRenderer : ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) =>
            e.Graphics.Clear(System.Drawing.Color.White);

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) =>
            e.Graphics.DrawRectangle(System.Drawing.Pens.Black,
                0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    private bool TryGetFrameRelativeClientPoint(FrameView target, float pageX, float pageY,
                                                 out int clientX, out int clientY)
    {
        if (TryGetFrameClientOriginLogical(target, out var originX, out var originY))
        {
            clientX = (int)Math.Round(pageX - originX);
            clientY = (int)Math.Round(pageY - originY);
            return true;
        }

        clientX = clientY = 0;
        return false;
    }

    private bool TryGetFrameClientOriginLogical(FrameView target, out float logicalX, out float logicalY)
    {
        foreach (var (box, view) in _frames)
        {
            float rootX = box.X - PaintScrollX;
            float rootY = box.Y - PaintScrollY;
            if (ReferenceEquals(view, target))
            {
                logicalX = rootX;
                logicalY = rootY;
                return true;
            }

            if (TryGetNestedFrameClientOriginLogical(view, rootX, rootY, target,
                                                     out logicalX, out logicalY))
                return true;
        }

        logicalX = logicalY = 0f;
        return false;
    }

    private static bool TryGetNestedFrameClientOriginLogical(FrameView parent,
                                                               float parentClientX,
                                                               float parentClientY,
                                                               FrameView target,
                                                               out float clientX,
                                                               out float clientY)
    {
        foreach (var (childBox, childView) in parent.ChildFrames)
        {
            float childX = parentClientX + childBox.X - parent.Scroll.X;
            float childY = parentClientY + childBox.Y - parent.Scroll.Y;
            if (ReferenceEquals(childView, target))
            {
                clientX = childX;
                clientY = childY;
                return true;
            }

            if (TryGetNestedFrameClientOriginLogical(childView, childX, childY, target,
                                                     out clientX, out clientY))
                return true;
        }

        clientX = clientY = 0f;
        return false;
    }

    private static string GlyphSubstituteOptionLabel(DomElement opt) =>
        Engine.Render.GlyphSubstitution.MapGlyphs(
            Engine.Layout.SelectRowModel.OptionLabel(opt)) is { Length: > 0 } t ? t : " ";

    // ─────────────────────────────────────────────────────────────────────
    // Form control defaults
    // ─────────────────────────────────────────────────────────────────────

    private void RememberDefault(DomElement elem)
    {
        if (_controlDefaults.ContainsKey(elem)) return;

        var def = new ControlDefault();
        switch (elem.TagName)
        {
            case "input":
                def.Value = elem.GetAttr("value");
                def.Checked = elem.HasAttr("checked");
                break;
            case "textarea":
                def.TextAreaText = elem.InnerText ?? "";
                break;
            case "select":
                def.SelectedOptions = elem.Descendants().OfType<DomElement>()
                    .Where(o => o.TagName == "option" && o.HasAttr("selected"))
                    .ToList();
                break;
            default:
                return;
        }
        _controlDefaults[elem] = def;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Forms
    // ─────────────────────────────────────────────────────────────────────

    private static DomElement? FindEnclosingForm(DomElement element) =>
        Engine.Forms.FormSubmitter.FindEnclosingForm(element);

    private void ChooseFileForInput(DomElement input, JsInterpreter? js)
    {
        if (input.HasAttr("disabled")) return;

        using var dialog = new OpenFileDialog
        {
            Title = "Choose File",
            Filter = "All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true
        };

        var owner = FindForm();
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;

        string fullPath = Path.GetFullPath(dialog.FileName);
        Engine.Forms.FormSubmitter.SetFileSelection(input, fullPath);
        // Only expose the browser-visible filename, never the native absolute path.
        input.SetAttr("data-file-name", Path.GetFileName(fullPath));
        input.SetAttr("data-file-path", null);
        js?.FireEvent(input, "onchange");
        RequestRerender();
    }

    private void ResetForm(DomElement? form)
    {
        if (form == null) return;
        // FieldsOf includes foster-form controls (the era
        // <form>-between-table-and-rows idiom) that are not tree
        // descendants of the form.
        foreach (var field in Retro96.Engine.Forms.FormSubmitter.FieldsOf(form))
        {
            switch (field.TagName)
            {
                case "input":
                    if (field.GetAttrOrDefault("type", "text").Trim().Equals("file", StringComparison.OrdinalIgnoreCase))
                    {
                        Engine.Forms.FormSubmitter.ClearFileSelection(field);
                        field.SetAttr("data-file-name", null);
                        field.SetAttr("data-file-path", null);
                    }
                    if (_controlDefaults.TryGetValue(field, out var def))
                    {
                        if (def.Value == null) field.SetAttr("value", null);
                        else field.SetAttr("value", def.Value);
                        if (def.Checked) field.SetAttr("checked", "");
                        else field.SetAttr("checked", null);
                    }
                    else
                    {
                        field.SetAttr("checked", null);
                    }
                    break;
                case "textarea":
                    if (_controlDefaults.TryGetValue(field, out var tdef))
                        SetTextareaText(field, tdef.TextAreaText ?? "");
                    break;
                case "select":
                    var defaults = _controlDefaults.TryGetValue(field, out var sdef)
                        ? sdef.SelectedOptions : null;
                    foreach (var o in field.Descendants().OfType<DomElement>()
                             .Where(o => o.TagName == "option"))
                        o.SetAttr("selected", null);
                    if (defaults != null)
                        foreach (var o in defaults)
                            o.SetAttr("selected", "");
                    break;
            }
        }
    }

    private void SubmitFormInternal(DomElement form, DomDocument document,
                                    JsInterpreter? js,
                                    (string Name, int X, int Y)? imageClick,
                                    FrameView? sourceFrame, DomElement? submitter = null,
                                    bool dispatchSubmitEvent = true)
    {
        // User-initiated submission (submit button / Enter) fires onsubmit.
        // Programmatic HTMLFormElement.submit() is different: it performs the
        // submission directly and deliberately bypasses the form's submit event.
        // Treating both paths identically made `form.submit()` unexpectedly
        // fire onsubmit — and pages that use submit() from inside onsubmit could
        // re-enter the handler or hit the same `return false` guard again.
        if (dispatchSubmitEvent)
        {
            // Only an explicit `return false` cancels the submit. FireEvent
            // returns Undefined when the form has no handler; that must NOT
            // cancel the default submit.
            var result = js?.FireEvent(form, "onsubmit");
            if (result is JsValue { Type: JsType.Boolean } resultB && !resultB.ToBoolean()) return;
        }

        var req = Engine.Forms.FormSubmitter.BuildRequest(
            form, document.BaseUrl, document.BaseTarget, imageClick, submitter);

        if (req.Method == "post")
        {
            string body = req.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                ? req.TextPlainBody ?? req.QueryString
                : req.QueryString;
            FormSubmitRequested?.Invoke((req.Url, body, req.Target, sourceFrame,
                req.MultipartFields, req.MultipartFiles));
        }
        else
        {
            string url = req.Url;
            if (!string.IsNullOrEmpty(req.QueryString))
            {
                int hash = url.IndexOf('#');
                string fragment = hash >= 0 ? url[hash..] : "";
                string withoutFragment = hash >= 0 ? url[..hash] : url;
                url = withoutFragment + (withoutFragment.Contains('?') ? "&" : "?") + req.QueryString + fragment;
            }
            NavigateWithTarget(url, req.Target, sourceFrame, document);
        }
    }

    public event Action<(string Url, string Body, string? Target, FrameView? Frame,
        IReadOnlyList<Engine.Forms.MultipartField>? MultipartFields,
        IReadOnlyList<Engine.Forms.MultipartFile>? MultipartFiles)>? FormSubmitRequested;

    public void SubmitForm(DomElement? form, object? clickCoords, bool dispatchSubmitEvent = true)
    {
        if (form == null || _document == null) return;
        (string Name, int X, int Y)? coords = null;
        if (clickCoords is ValueTuple<string,int,int> tuple) coords = tuple;
        SubmitFormInternal(form, _document, _jsInterpreter, coords, null,
            dispatchSubmitEvent: dispatchSubmitEvent);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Image maps
    // ─────────────────────────────────────────────────────────────────────

    private void HandleImageMapClick(DomElement imgElement, DomDocument document,
                                     float x, float y, LayoutBox? layoutRoot)
    {
        string mapName = imgElement.GetAttr("usemap")!.TrimStart('#');
        var map = document.ElementDescendants()
            .FirstOrDefault(e => e.TagName == "map" && e.GetAttr("name") == mapName);
        if (map == null) return;

        var imgBox = layoutRoot != null ? FindBoxForElement(layoutRoot, imgElement) : null;
        if (imgBox == null) return;

        float relX = x - imgBox.X;
        float relY = y - imgBox.Y;

        DomElement? HitArea(bool defaultAreas)
        {
            foreach (var area in map.Children.OfType<DomElement>())
            {
                // FIX: an <area> without href ABORTED the whole search; per
                // spec it's simply inactive.  And "default" areas only match
                // when no specific shape did — they used to shadow real ones.
                if (area.TagName != "area" || !area.HasAttr("href")) continue;
                bool isDefault = area.GetAttrOrDefault("shape", "rect").Trim().ToLowerInvariant() == "default";
                if (isDefault != defaultAreas) continue;
                if (IsPointInArea(relX, relY, area)) return area;
            }
            return null;
        }

        var hit = HitArea(defaultAreas: false) ?? HitArea(defaultAreas: true);
        if (hit == null) return;

        string href = hit.GetAttr("href")!;
        string trimmedHref = href.TrimStart();
        if (trimmedHref.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            try { _jsInterpreter?.ExecuteString(trimmedHref[11..]); }
            catch { }
            return;
        }
        if (trimmedHref.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase))
        {
            if (!BrowserRuntime.VbScriptEnabled) return;
            if (_document != null)
                RunVbsScript(_document, trimmedHref[9..]);
            return;
        }

        if (document.BaseUrl != null)
        {
            try
            {
                string abs = document.BaseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                    ? Engine.Network.FileUrls.Resolve(document.BaseUrl, href)
                    : document.BaseUrl.Resolve(href).ToAbsolute();
                NavigateWithTarget(abs, hit.GetAttr("target"), null, document);
            }
            catch { }
        }
    }

    private static bool IsPointInArea(float x, float y, DomElement area)
    {
        string shape = area.GetAttrOrDefault("shape", "rect").Trim().ToLowerInvariant();
        var coords = (area.GetAttr("coords") ?? "")
            .Split(',')
            .Select(s => float.TryParse(s.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0)
            .ToArray();

        return shape switch
        {
            // FIX: Math.Pow replaced with multiplies; rect coords normalized
            // (x1>x2 lists are legal and used to fail the contains test).
            "circle" when coords.Length >= 3 =>
                (x - coords[0]) * (x - coords[0]) + (y - coords[1]) * (y - coords[1])
                    <= coords[2] * coords[2],
            "poly" when coords.Length >= 6 => PointInPolygon(x, y, coords),
            "default" => true,
            _ when coords.Length >= 4 =>
                x >= Math.Min(coords[0], coords[2]) && x <= Math.Max(coords[0], coords[2]) &&
                y >= Math.Min(coords[1], coords[3]) && y <= Math.Max(coords[1], coords[3]),
            _ => false
        };
    }

    private static bool PointInPolygon(float x, float y, float[] coords)
    {
        int n = coords.Length / 2;
        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float xi = coords[2 * i], yi = coords[2 * i + 1];
            float xj = coords[2 * j], yj = coords[2 * j + 1];
            if (((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / (yj - yi) + xi))
                inside = !inside;
        }
        return inside;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Timers
    // ─────────────────────────────────────────────────────────────────────

    private void CheckAndStartTimers()
    {
        // PERF: one DOM pass instead of three full scans per render, with
        // early exit (this runs on every animation tick).
        bool hasBlink = false;
        _hasMarquee = false;

        // <blink> is not limited to the top-level document.  Frame and iframe
        // documents have their own DOMs and are rendered from the same shell
        // timer, so the timer must be started when a nested document contains
        // a blink element too.  Previously frames.html could contain a blink
        // page while the outer frameset had no <blink>, causing the shared
        // timer to stop and the frame content to remain permanently visible.
        if (_document != null)
        {
            foreach (var e in _document.ElementDescendants())
            {
                var tag = e.TagName;
                if (tag == "blink") hasBlink = true;
                else if (tag == "marquee") _hasMarquee = true;
                if (hasBlink && _hasMarquee) break;
            }
        }

        if (!hasBlink)
        {
            foreach (var (_, frame) in _frames)
            {
                ScanAnimationTags(frame, ref hasBlink, ref _hasMarquee);
                if (hasBlink && _hasMarquee) break;
            }
        }
        _hasAnimatedImages = _imageCache?.HasAnimatedImages ?? false;
        _hasBlink = hasBlink;

        bool needsAnimatedImages = BrowserRuntime.AnimatedImagesEnabled && _hasAnimatedImages;
        bool needsMarquee = BrowserRuntime.MarqueeEnabled && _hasMarquee;
        bool needsBlinkFrames = BrowserRuntime.BlinkEnabled && hasBlink;
        bool needsGpuAnimation = needsMarquee || needsBlinkFrames || needsAnimatedImages;
        if (needsGpuAnimation) UpdateAnimationRefreshRate();
        if (needsGpuAnimation) { if (!_animationTimer.Enabled) _animationTimer.Start(); }
        else if (_animationTimer.Enabled) _animationTimer.Stop();

        if (!BrowserRuntime.BlinkEnabled)
            _blinkVisible = true;

        if (BrowserRuntime.BlinkEnabled && hasBlink)
        {
            _blinkTimer.SetInterval(BrowserRuntime.BlinkIntervalMilliseconds);
            if (!_blinkTimer.Enabled) _blinkTimer.Start();
        }
        else if (_blinkTimer.Enabled) _blinkTimer.Stop();

        // PERF: the JS timer used to run forever at 20 Hz even with no
        // interpreter at all.  It now stops when there's nothing to tick.
        bool needsJsTick = BrowserRuntime.JavaScriptTimersEnabled &&
            (_jsInterpreter != null || _frames.Values.Any(v => v.Interpreter != null));
        if (needsJsTick) { if (!_jsTimer.Enabled) _jsTimer.Start(); }
        else if (_jsTimer.Enabled) _jsTimer.Stop();
    }

    private static void ScanAnimationTags(FrameView view, ref bool hasBlink, ref bool hasMarquee)
    {
        foreach (var e in view.Document.ElementDescendants())
        {
            var tag = e.TagName;
            if (tag == "blink") hasBlink = true;
            else if (tag == "marquee") hasMarquee = true;
            if (hasBlink && hasMarquee) break;
        }

        if (hasBlink && hasMarquee) return;

        foreach (var (_, child) in view.ChildFrames)
        {
            ScanAnimationTags(child, ref hasBlink, ref hasMarquee);
            if (hasBlink && hasMarquee) return;
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        bool needsMarquee = BrowserRuntime.MarqueeEnabled && _hasMarquee;
        bool needsBlink = BrowserRuntime.BlinkEnabled && _hasBlink;
        bool needsImages = BrowserRuntime.AnimatedImagesEnabled && _hasAnimatedImages;
        if (!(needsMarquee || needsBlink || needsImages))
            return;

        // Follow the refresh cadence of the monitor hosting the canvas for
        // marquee, blink repaint work, and animated GIF sampling. The
        // timer is not locked to VSync.
        // Stopwatch pacing compensates for the integer WinForms timer interval
        // so 120/144/165 Hz displays do not accumulate long-term drift.
        string currentDisplay = string.Empty;
        try { currentDisplay = Screen.FromControl(this).DeviceName; } catch { }
        if (!string.Equals(currentDisplay, _animationDisplayDevice, StringComparison.Ordinal))
            UpdateAnimationRefreshRate();

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_animationNextDueTicks != 0 && now < _animationNextDueTicks)
            return;

        double periodTicks = _animationFramePeriodMs * System.Diagnostics.Stopwatch.Frequency / 1000.0;
        long stepTicks = Math.Max(1L, (long)Math.Round(periodTicks));
        if (_animationNextDueTicks == 0)
            _animationNextDueTicks = now + stepTicks;
        else
        {
            _animationNextDueTicks += stepTicks;
            // A blocked UI thread must not cause a burst of catch-up paints.
            if (_animationNextDueTicks < now)
                _animationNextDueTicks = now + stepTicks;
        }

        PublishAnimationFrame();
    }

    private volatile bool _animationPublishQueued;

    // Animated layers are recorded at publish time and only an engine batch
    // publishes. One queued batch at most, so a slow page can't back up.
    private void PublishAnimationFrame()
    {
        if (_animationPublishQueued) return;
        _animationPublishQueued = true;
        bool queued = RunOnEngine(() =>
        {
            _animationPublishQueued = false;
            _framePublishedForCurrentLists = false;
        });
        if (!queued) _animationPublishQueued = false;
    }

    private void OnBlinkTick(object? sender, EventArgs e)
    {
        if (!BrowserRuntime.BlinkEnabled)
        {
            _blinkVisible = true;
            _blinkTimer.Stop();
            return;
        }
        _blinkVisible = !_blinkVisible;

        RunOnEngine(TickTransitions);

        // The cached page picture intentionally excludes blink subtrees.
        // Blink visibility is baked into the published pictures.
        PublishAnimationFrame();
    }

    // blendTrans/revealTrans fade frames ride the blink clock: advance the
    // document's transition state and repaint while any are live.
    private void TickTransitions()
    {
        if (_document == null || _document.ActiveTransitions.Count == 0) return;
        _document.TickTransitions(500);
        _framePublishedForCurrentLists = false;
        if (_document.ActiveTransitions.Count == 0)
            RequestRerender();   // final frame paints normally
    }

    // The text caret is drawn in OnPaintSurface from Environment.TickCount, so making
    // it blink needs a cheap repaint of just that spot — never a page re-render.
    private readonly UiTimer _caretTimer = new() { Interval = 500 };
    private void OnCaretTick(object? sender, EventArgs e)
    {
        // The caret timer only applies to editable fields.
        if (_focusedInput == null) return;
        RunOnEngine(InvalidateCaret);
    }

    private void InvalidateCaret()
    {
        if (_focusedInput == null || _rootBox == null || !IsEditableField(_focusedInput))
            return;
        var box = FindBoxForElement(_rootBox, _focusedInput);
        if (box == null) return;
        var br = box.BorderRect;
        var r = new System.Drawing.Rectangle(
            (int)Math.Ceiling((br.X - _scrollOffset.X) * EffectiveZoom),
            (int)Math.Ceiling((br.Y - _scrollOffset.Y) * EffectiveZoom),
            Math.Max(1, (int)Math.Ceiling(br.Width * EffectiveZoom)),
            Math.Max(1, (int)Math.Ceiling(br.Height * EffectiveZoom)));
        r.Inflate(2, 2);
        if (!InvokeRequired) { Invalidate(r); return; }
        try { BeginInvoke(() => Invalidate(r)); }
        catch (InvalidOperationException) { /* handle torn down under us */ }
    }

    /// <summary>Disposes a frame view and its nested child views.</summary>
    private void DisposeFrameView(FrameView view)
    {
        foreach (var (_, child) in view.ChildFrames)
            DisposeFrameView(child);
        view.ChildFrames.Clear();
    }

    private static void CollectFrameViews(FrameView view, List<FrameView> result)
    {
        result.Add(view);
        foreach (var (_, child) in view.ChildFrames)
            CollectFrameViews(child, result);
    }

    private void OnJsTimerTick(object? sender, EventArgs e)
    {
        if (!BrowserRuntime.JavaScriptTimersEnabled)
        {
            _jsTimer.Stop();
            return;
        }
        // The WinForms timer is a UI-side SCHEDULING HINT: the engine work
        // (interpreter ticks, reflow flush, status read) runs on the engine
        // thread via RunOnEngine; the UI thread only owns the timer itself.
        // The interval is shorter than a slow batch, so without this the
        // queue grows without bound and input batches wait behind it.
        // Stall probe: a late tick means the UI message queue held the timer
        // back; a long wait means the engine thread was busy.
        long firedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        double sinceLastMs = _lastJsTimerFire == 0 ? 0 :
            System.Diagnostics.Stopwatch.GetElapsedTime(_lastJsTimerFire, firedAt).TotalMilliseconds;
        _lastJsTimerFire = firedAt;
        long paintsSinceLast = _paintFrameCount - _paintCountAtLastJsTimerFire;
        _paintCountAtLastJsTimerFire = _paintFrameCount;

        if (_jsTickQueued) return;
        _jsTickQueued = true;
        var gcPauseBefore = GC.GetTotalPauseDuration();
        bool queued = RunOnEngine(() =>
        {
            _jsTickQueued = false;
            double waitMs = System.Diagnostics.Stopwatch.GetElapsedTime(firedAt).TotalMilliseconds;
            if (sinceLastMs > 60 || waitMs > 60)
                Retro96.DebugLog.TimingNote(
                    $"stall | tick late {sinceLastMs:F0} ms, engine wait {waitMs:F0} ms, " +
                    $"paints {paintsSinceLast}, gc {(GC.GetTotalPauseDuration() - gcPauseBefore).TotalMilliseconds:F0} ms");
            RunJsTimerTick();
        });
        if (!queued) _jsTickQueued = false;
    }

    private volatile bool _jsTickQueued;
    private long _lastJsTimerFire;
    private long _paintCountAtLastJsTimerFire;

    /// <summary>Engine-side body of the JS timer tick. Runs on the engine
    /// thread once AttachEngineThread installed the dispatcher; inline in
    /// headless mode, with identical ordering.</summary>
    private void RunJsTimerTick()
    {
        using var timing = Retro96.DebugLog.Time("js-tick");

        // A modal dialog inside a timer re-enters this tick; only the outer one flushes.
        bool outerBatch = !_batchingReflow;
        _batchingReflow = true;
        try
        {
            _jsInterpreter?.TickTimers();

            // Frame scripts run on their own interpreters — tick those too, or
            // a setTimeout loop inside an iframe (a clock widget) never fires.
            // A timer callback can navigate/rebuild the frame tree, which mutates
            // _frames while this callback is running. Snapshot the views first so
            // that navigation from a timer cannot invalidate the dictionary
            // enumerator and crash the WinForms UI timer.
            var frameViews = new List<FrameView>();
            foreach (var view in _frames.Values)
                CollectFrameViews(view, frameViews);
            foreach (var view in frameViews)
                view.Interpreter?.TickTimers();
        }
        finally
        {
            if (outerBatch)
            {
                _batchingReflow = false;
                if (_reflowQueued)
                {
                    _reflowQueued = false;
                    ReflowDocument();
                }
            }
        }

        var statusJs = _lastHoveredFrame?.Interpreter ?? _jsInterpreter;
        // Only a fresh write counts, or an old message would bury every link's address.
        if (SyncPageStatus(statusJs))
            SetStatus(RestingStatus(statusJs));
    }

    private static float NextZoomStep(float current, int direction)
    {
        float[] steps =
        { 0.25f, 0.33f, 0.50f, 0.67f, 0.75f, 0.80f, 0.90f, 1.00f,
          1.10f, 1.25f, 1.50f, 1.75f, 2.00f, 2.50f, 3.00f, 4.00f };
        if (direction > 0)
        {
            foreach (float step in steps)
                if (step > current + 0.0005f) return step;
            return 4f;
        }
        for (int i = steps.Length - 1; i >= 0; i--)
            if (steps[i] < current - 0.0005f) return steps[i];
        return 0.25f;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    public float ZoomFactor
    {
        get => _layoutZoom;
        set => SetZoom(value, null);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    public float VisualZoomFactor => EffectiveZoom;

    /// <summary>Move the shared discrete zoom ladder by one step for toolbar,
    /// menu, keyboard, or other control-driven zoom. Control zoom is intentionally
    /// independent from the pointer-gesture zoom layer: it reads and changes only
    /// the committed layout zoom. Starting a control zoom therefore does not inherit
    /// a temporary Ctrl+wheel scale or pan.
    /// </summary>
    public bool ChangeZoomStep(int direction, System.Drawing.Point? anchorClient = null)
    {
        if (direction == 0) return false;

        int sign = Math.Sign(direction);
        float current = Math.Max(0.25f, _layoutZoom);
        float target = NextZoomStep(current, sign);
        if (Math.Abs(target - current) <= 0.0005f) return false;

        SetZoom(target, anchorClient);
        return Math.Abs(_layoutZoom - target) <= 0.001f && !IsGestureZoomActive;
    }

    private static float DistanceSquaredToRect(float x, float y, RectangleF rect)
    {
        float dx = x < rect.Left ? rect.Left - x : x > rect.Right ? x - rect.Right : 0f;
        float dy = y < rect.Top ? rect.Top - y : y > rect.Bottom ? y - rect.Bottom : 0f;
        return dx * dx + dy * dy;
    }

    /// <summary>Toolbar/menu/plugin zoom: change the CSS viewport, rebuild the
    /// layout, and rasterize directly at the resulting scale.</summary>
    public void SetZoom(float value, System.Drawing.Point? anchorClient)
    {
        float next = Math.Clamp(float.IsFinite(value) ? value : 1f, 0.25f, 4f);
        float previousLayout = _layoutZoom;
        float previousGesture = _gestureZoom;
        float previousGesturePanX = _gesturePanX;
        float previousGesturePanY = _gesturePanY;

        // This method is the committed/control zoom path. A Ctrl+wheel gesture
        // lives in its own visual transform and must never become the input value
        // for a button/menu zoom. Clear that temporary layer before calculating
        // the control anchor so the control operation is based strictly on the
        // committed layout zoom.
        bool hadGestureZoom = Math.Abs(previousGesture - 1f) >= 0.0005f ||
                              Math.Abs(previousGesturePanX) >= 0.0005f ||
                              Math.Abs(previousGesturePanY) >= 0.0005f;
        _gestureZoom = 1f;
        _gesturePanX = 0f;
        _gesturePanY = 0f;
        _lastGesturePoint = System.Drawing.Point.Empty;

        float previousEffective = Math.Max(0.25f, previousLayout);
        if (Math.Abs(next - previousLayout) < 0.0005f)
        {
            // A programmatic/control request for the already-committed zoom is
            // never allowed to turn the temporary gesture into a committed zoom.
            // If a gesture is active, simply cancel its visual layer and repaint
            // at the unchanged control zoom; do not perform a needless reflow.
            if (hadGestureZoom)
            {
                _resizeReflowTimer.Stop();
                RequestRerender();
            }
            return;
        }

        // Cancel any deferred scrollbar/resize reflow before zooming. Otherwise
        // that stale callback can run when the next mouse move pumps the UI queue
        // and restore the old layout, causing the post-zoom “tweak”.
        _resizeReflowTimer.Stop();

        var physicalBefore = GetViewportSize();
        float anchorX = anchorClient?.X ?? physicalBefore.Width / 2f;
        float anchorY = anchorClient?.Y ?? physicalBefore.Height / 2f;
        anchorX = Math.Clamp(anchorX, 0, Math.Max(0, physicalBefore.Width - 1));
        anchorY = Math.Clamp(anchorY, 0, Math.Max(0, physicalBefore.Height - 1));
        float docX = PaintScrollX + anchorX / Math.Max(0.0001f, previousEffective);
        float docY = PaintScrollY + anchorY / Math.Max(0.0001f, previousEffective);
        if (!float.IsFinite(docX)) docX = _scrollOffset.X;
        if (!float.IsFinite(docY)) docY = _scrollOffset.Y;

        // Centered legacy tables can change their document-space X/Y when the
        // CSS viewport changes. Remember the actual element under the cursor and
        // its fractional point so reflow can preserve that point, not just the
        // old raw document coordinate.
        DomElement? anchorElement = null;
        float anchorFracX = 0f, anchorFracY = 0f;
        if (_rootBox != null)
        {
            var anchorHit = HitTestDeepestBox(_rootBox, docX, docY);
            LayoutBox? anchorBox = anchorHit;
            while (anchorBox != null && anchorBox.Element == null)
                anchorBox = anchorBox.Parent;
            if (anchorBox?.Element is DomElement ae)
            {
                var ar = anchorBox.ContentRect;
                anchorElement = ae;
                anchorFracX = ar.Width > 0.01f ? Math.Clamp((docX - ar.X) / ar.Width, 0f, 1f) : 0f;
                anchorFracY = ar.Height > 0.01f ? Math.Clamp((docY - ar.Y) / ar.Height, 0f, 1f) : 0f;
            }
        }

        // Control/menu zoom owns only the committed layout scale. Gesture zoom
        // was cleared above and is never folded into this value.
        _layoutZoom = next;
        // Layers are rasterized at a specific zoom; a committed zoom change
        // re-rasters everything (chunks too: crisp text rules differ).
        _rootCompositor?.Reset();
        _gestureZoom = 1f;
        _gesturePanX = 0f;
        _gesturePanY = 0f;
        _lastGesturePoint = System.Drawing.Point.Empty;
        _skipHoverRelayoutOnceAfterZoom = false;
        if (_document == null || _rootBox == null || _fontCache == null || _imageCache == null || _resourceLoader == null)
        {
            UpdateScrollBars(); RequestRerender(); ZoomChanged?.Invoke(EffectiveZoom); return;
        }

        try
        {
            if (!ReflowDocumentToStableViewport())
                throw new InvalidOperationException("Unable to rebuild the page at the requested zoom.");

            float anchoredDocX = docX;
            float anchoredDocY = docY;
            if (anchorElement != null && _rootBox != null)
            {
                var candidate = EnumerateSelectionTree(_rootBox)
                    .Where(b => ReferenceEquals(b.Element, anchorElement) &&
                                b.Width > 0.01f && b.Height > 0.01f)
                    .OrderBy(b => DistanceSquaredToRect(docX, docY, b.ContentRect))
                    .FirstOrDefault();
                if (candidate != null)
                {
                    var ar = candidate.ContentRect;
                    anchoredDocX = ar.X + anchorFracX * ar.Width;
                    anchoredDocY = ar.Y + anchorFracY * ar.Height;
                }
            }

            float nextScrollX = anchoredDocX - anchorX / Math.Max(0.0001f, EffectiveZoom);
            float nextScrollY = anchoredDocY - anchorY / Math.Max(0.0001f, EffectiveZoom);
            if (float.IsFinite(nextScrollX)) _scrollOffset.X = Math.Max(0, nextScrollX);
            if (float.IsFinite(nextScrollY)) _scrollOffset.Y = Math.Max(0, nextScrollY);
            ClampScrollOffsetToDocument();
            // ReflowDocumentToStableViewport already committed a self-consistent
            // scrollbar state. Only refresh ranges/clamping here; do not run a
            // second visibility solver from the freshly committed root.
            UpdateScrollBars(scheduleReflow: false, recomputeVisibility: false);
            RecenterScrollAxesIfContentFits();
            _skipHoverRelayoutOnceAfterZoom = true;
            _zoomInteractionStabilizeUntilTicks = Environment.TickCount64 + 500;
            _resizeReflowTimer.Stop();
            RequestRerender();
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("SetZoom", ex);
            _layoutZoom = previousLayout;
            _gestureZoom = previousGesture;
            _gesturePanX = previousGesturePanX;
            _gesturePanY = previousGesturePanY;
            // A failed zoom rebuild can leave a partially rebuilt root. Restore
            // the previous zoom's layout too, rather than pairing the old zoom
            // factor with geometry from the failed target zoom.
            try { ReflowDocumentToStableViewport(); } catch { }
            UpdateScrollBars(scheduleReflow: false, recomputeVisibility: false);
            RequestRerender();
        }
        ZoomChanged?.Invoke(EffectiveZoom);
    }

    /// <summary>Temporary Ctrl+wheel zoom around an explicit client-space point.
    /// The committed/control zoom (_layoutZoom) is the lower bound and is never
    /// modified here. A gesture can only add magnification above that baseline
    /// and can later return exactly to it. The document coordinate beneath the
    /// cursor is preserved before and after the temporary scale change.
    /// </summary>
    public void ZoomAtPoint(float value, System.Drawing.Point clientPoint)
    {
        float current = Math.Max(0.25f, EffectiveZoom);
        float baseline = Math.Max(0.25f, _layoutZoom);
        float target = Math.Clamp(float.IsFinite(value) ? value : current, baseline, 4f);
        if (Math.Abs(target - current) <= 0.0005f) return;

        _zoomRasterTimer.Stop();
        _zoomRasterTimer.Start();
        CloseMenusOnScroll();
        float docX = _scrollOffset.X + clientPoint.X / Math.Max(0.0001f, current);
        float docY = _scrollOffset.Y + clientPoint.Y / Math.Max(0.0001f, current);

        float gesture = target / baseline;
        float maxGesture = Math.Max(1f, 4f / baseline);
        if (!float.IsFinite(gesture)) gesture = 1f;
        _gestureZoom = Math.Clamp(gesture, 1f, maxGesture);
        // Keep the temporary gesture purely as scale + normal document scroll.
        // Do not maintain a second hidden pan layer: that was the source of the
        // gesture/control coupling and made pointer movement appear to change
        // the zoom state.
        _gesturePanX = 0f;
        _gesturePanY = 0f;
        _lastGesturePoint = clientPoint;
        _skipHoverRelayoutOnceAfterZoom = false;
        _zoomInteractionStabilizeUntilTicks = 0;

        float effectiveAfter = Math.Max(0.0001f, EffectiveZoom);
        float nextScrollX = docX - clientPoint.X / effectiveAfter;
        float nextScrollY = docY - clientPoint.Y / effectiveAfter;
        if (float.IsFinite(nextScrollX)) _scrollOffset.X = Math.Max(0f, nextScrollX);
        if (float.IsFinite(nextScrollY)) _scrollOffset.Y = Math.Max(0f, nextScrollY);

        ClampScrollOffsetToDocument();
        _resizeReflowTimer.Stop();
        UpdateScrollBars(
            scheduleReflow: false,
            recomputeVisibility: !IsGestureZoomActive);
        // Gesture zoom is a temporary presentation transform, not a committed
        // zoom change. Do not raise ZoomChanged here: consumers of that event
        // (including zoom controls) must never observe or persist a gesture value.
        // The layout and display list are unchanged; repaint with the existing
        // cached page instead of rebuilding it for every wheel/pinch step.
        Invalidate();
    }

    private void PaintFrameExport(SKCanvas canvas, Renderer renderer, LayoutBox frameBox,
                                          FrameView view, RectangleF destRect,
                                          RectangleF ancestorClip, int depth,
                                          FontCache fonts, ImageCache images,
                                          bool printRendering = false)
    {
        if (depth > 8 || destRect.Width <= 0f || destRect.Height <= 0f) return;
        var visible = IntersectRect(destRect, ancestorClip);
        if (visible.Width <= 0f || visible.Height <= 0f) return;
        int state = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create(visible.X, visible.Y, visible.Width, visible.Height), SKClipOperation.Intersect);
            canvas.Translate(destRect.X, destRect.Y);
            canvas.ClipRect(SKRect.Create(0, 0, frameBox.Width, frameBox.Height), SKClipOperation.Intersect);
            renderer.RenderLocalToCanvas(canvas, view.RootBox!, view.Document, fonts, images,
                Math.Max(1f, frameBox.Width), Math.Max(1f, frameBox.Height),
                view.Scroll.X, view.Scroll.Y,
                printRendering ? null : view.Document.HoveredElement, true,
                printRendering ? null : view.Document.FocusedElement,
                !printRendering && _showBoxOutlines);
        }
        finally
        {
            canvas.RestoreToCount(state);
        }
        foreach (var (childBox, childView) in view.ChildFrames.ToArray())
        {
            var childDest = new RectangleF(
                destRect.X + childBox.X - view.Scroll.X,
                destRect.Y + childBox.Y - view.Scroll.Y,
                childBox.Width, childBox.Height);
            PaintFrameExport(canvas, renderer, childBox, childView, childDest, visible,
                depth + 1, fonts, images, printRendering);
        }
    }

    public byte[] CaptureViewportPng()
    {
        // Screenshot capture is intentionally a raster readback/export boundary:
        // the live browser remains GPU-only, while capture creates a temporary
        // CPU surface solely because PNG encoding needs addressable pixels.
        int width = Math.Max(1, GetViewportSize().Width);
        int height = Math.Max(1, GetViewportSize().Height);
        float zoom = Math.Max(0.25f, EffectiveZoom);
        float logicalVw = width / zoom;
        float logicalVh = height / zoom;

        using var surface = SKSurface.Create(new SKImageInfo(
            width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Unable to create screenshot surface.");
        var canvas = surface.Canvas;
        // Keep viewport captures consistent with the live GL surface. A fixed
        // frameset can be smaller than the zoomed-out viewport; the unused
        // area is document/workspace space, not a second grey canvas.
        canvas.Clear(SKColors.White);

        if (_rootBox != null && _document != null && _fontCache != null &&
            _imageCache != null && _resourceLoader != null)
        {
            var renderer = new Renderer(_fontCache, _imageCache, _resourceLoader)
            {
                PressedElement = _pressedControl,
                TextareaStateResolver = GetTextareaRenderState,
                SelectScrollResolver = GetSelectScrollOffset,
                FieldScrollResolver = GetRendererFieldScrollX,
                EmbeddedFrameResolver = ResolveEmbeddedContent,
                EmbeddedCanvasResolver = RenderEmbeddedCanvas
            };

            renderer.RenderToCanvas(canvas, _rootBox, _document, _fontCache, _imageCache,
                logicalVw, logicalVh, PaintScrollX, PaintScrollY,
                _lastHoveredElement, _blinkVisible, _showBoxOutlines, _document.FocusedElement,
                zoom, clearBackground: true);

            using var overlay = Graphics.FromCanvas(canvas);
            overlay.ScaleTransform(zoom, zoom);
            var viewportRect = new RectangleF(0, 0, logicalVw, logicalVh);
            overlay.SetClip(viewportRect, CombineMode.Intersect);
            foreach (var (box, view) in _frames.ToArray())
            {
                var destRect = new RectangleF(
                    box.X - PaintScrollX, box.Y - PaintScrollY,
                    Math.Max(0f, box.Width), Math.Max(0f, box.Height));
                PaintFrameExport(canvas, renderer, box, view, destRect, viewportRect, 0, _fontCache, _imageCache);
            }
            if (_focusedInput != null) PaintFieldOverlay(overlay);
            PaintFindHighlights(overlay, PaintScrollX, PaintScrollY);
            PaintEmbeddedMidiControls(overlay);
        }

        surface.Flush();
        using var image = surface.Snapshot();
        if (image == null) return Array.Empty<byte>();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    public void FindInPage(string text, bool caseSensitive, bool wrapAround)
    {
        _findFieldViewportUserOverrides.Clear();
        _findText = text ?? string.Empty;
        _findCaseSensitive = caseSensitive;
        _findWrap = wrapAround;
        _findIndex = -1;
        RefreshFindMatches(preserveCurrent: false);
        if (_findMatches.Count > 0)
            FindNext();
    }

    public void FindNext()
    {
        // A deliberate Find navigation is a new request and may reclaim control
        // of the field viewport from a prior manual click.
        _findFieldViewportUserOverrides.Clear();
        if (_findMatches.Count == 0)
        {
            RaiseFindChanged();
            return;
        }

        int next;
        if (_findIndex < 0)
            next = 0;
        else
            next = _findIndex + 1;

        if (next >= _findMatches.Count)
        {
            if (!_findWrap)
            {
                RaiseFindChanged();
                return;
            }
            next = 0;
        }

        if (_findIndex >= 0 && _findIndex < _findMatches.Count)
            ResetFindFieldViewport(_findMatches[_findIndex]);
        _findIndex = next;
        EnsureFindMatchVisible(_findMatches[_findIndex]);
        RaiseFindChanged();
        Invalidate();
    }

    public void FindPrevious()
    {
        _findFieldViewportUserOverrides.Clear();
        if (_findMatches.Count == 0)
        {
            RaiseFindChanged();
            return;
        }

        int previous = _findIndex < 0 ? _findMatches.Count - 1 : _findIndex - 1;
        if (previous < 0)
        {
            if (!_findWrap)
            {
                RaiseFindChanged();
                return;
            }
            previous = _findMatches.Count - 1;
        }

        if (_findIndex >= 0 && _findIndex < _findMatches.Count)
            ResetFindFieldViewport(_findMatches[_findIndex]);
        _findIndex = previous;
        EnsureFindMatchVisible(_findMatches[_findIndex]);
        RaiseFindChanged();
        Invalidate();
    }

    public void FindClear() => ClearFindState();

    private void ClearFindState()
    {
        bool changed = _findText.Length != 0 || _findMatches.Count != 0 || _findIndex != -1;
        _findText = string.Empty;
        // Find may have scrolled a form control, which the cached tiles include.
        bool scrolledControls = _findMatches.Any(m =>
            m.SourceElement != null && IsSearchableControlElement(m.SourceElement));
        _findMatches.Clear();
        ClearFindAdvanceCache();
        _findIndex = -1;
        // Find-created horizontal field viewports are temporary. Once Find is
        // closed there must be no stale offset left on an unfocused input.
        _fieldFindScrollXs.Clear();
        _findFieldViewportUserOverrides.Clear();
        if (_focusedInput?.TagName == "input")
            _fieldScrollX = 0f;
        if (scrolledControls)
            InvalidateDisplayLists();
        if (changed) RaiseFindChanged();
        Invalidate();
    }

    private void RefreshFindMatches(bool preserveCurrent)
    {
        ClearFindAdvanceCache();
        if (string.IsNullOrEmpty(_findText) || _rootBox == null)
        {
            _findMatches.Clear();
            _findIndex = -1;
            RaiseFindChanged();
            Invalidate();
            return;
        }

        DomElement? oldElement = null;
        int oldStart = -1;
        if (preserveCurrent && _findIndex >= 0 && _findIndex < _findMatches.Count)
        {
            var old = _findMatches[_findIndex];
            oldElement = old.Box.Element;
            oldStart = old.Start;
        }

        var matches = new List<FindMatch>();
        StringComparison comparison = _findCaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        CollectFindMatches(_rootBox, null, matches, comparison);
        foreach (var (_, frame) in _frames)
            CollectFindMatchesInFrameTree(frame, matches, comparison);

        _findMatches.Clear();
        _findMatches.AddRange(matches);
        if (_findMatches.Count == 0)
        {
            _findIndex = -1;
        }
        else if (preserveCurrent && oldElement != null)
        {
            _findIndex = _findMatches.FindIndex(m =>
                ReferenceEquals(m.Box.Element, oldElement) && m.Start == oldStart);
            if (_findIndex < 0) _findIndex = Math.Min(_findIndex, _findMatches.Count - 1);
        }
        else
        {
            _findIndex = -1;
        }

        RaiseFindChanged();
    }

    private readonly record struct FindTextPart(
        FrameView? Frame,
        LayoutBox Box,
        string Text);

    private readonly record struct FindTextMap(
        int PartIndex,
        int SourceIndex);

    private static bool FindPartsNeedSeparator(
        FindTextPart previous,
        FindTextPart current)
    {
        var a = previous.Box.ContentRect;
        var b = current.Box.ContentRect;
        if (Math.Abs(b.Top - a.Top) > Math.Max(2f, Math.Min(a.Height, b.Height) * 0.5f))
            return true;

        return HasLayoutWhitespaceBetween(previous.Box, current.Box) ||
               b.Left > a.Right + 0.5f;
    }

    private static void AppendNormalizedFindPart(
        StringBuilder text,
        List<FindTextMap> map,
        FindTextPart part,
        int partIndex)
    {
        bool pendingWhitespace = false;
        int pendingWhitespaceSource = -1;

        for (int i = 0; i < part.Text.Length; i++)
        {
            char ch = part.Text[i];
            if (char.IsWhiteSpace(ch))
            {
                pendingWhitespace = true;
                if (pendingWhitespaceSource < 0)
                    pendingWhitespaceSource = i;
                continue;
            }

            if (pendingWhitespace && text.Length > 0 && text[^1] != ' ')
            {
                text.Append(' ');
                map.Add(new FindTextMap(partIndex, pendingWhitespaceSource));
            }

            pendingWhitespace = false;
            pendingWhitespaceSource = -1;
            text.Append(ch);
            map.Add(new FindTextMap(partIndex, i));
        }

        if (pendingWhitespace && text.Length > 0 && text[^1] != ' ')
        {
            text.Append(' ');
            map.Add(new FindTextMap(partIndex, pendingWhitespaceSource));
        }
    }

    private void AddFindMatchesAcrossTextParts(
        List<FindMatch> output,
        List<FindTextPart> parts,
        StringComparison comparison)
    {
        if (parts.Count == 0 || _findText.Length == 0) return;

        var normalized = new StringBuilder();
        var map = new List<FindTextMap>();
        for (int i = 0; i < parts.Count; i++)
        {
            if (normalized.Length > 0 &&
                FindPartsNeedSeparator(parts[i - 1], parts[i]) &&
                normalized[^1] != ' ')
            {
                normalized.Append(' ');
                // Synthetic separators participate in matching but never paint
                // a phantom glyph.
                map.Add(new FindTextMap(-1, -1));
            }

            AppendNormalizedFindPart(normalized, map, parts[i], i);
        }

        string query = NormalizeFindQuery(_findText);
        if (query.Length == 0 || normalized.Length < query.Length) return;

        string normalizedString = normalized.ToString();
        int from = 0;
        while (from <= normalizedString.Length - query.Length)
        {
            int at = normalizedString.IndexOf(query, from, comparison);
            if (at < 0) break;

            int end = at + query.Length;
            var segments = new List<FindMatchSegment>();
            var segmentStarts = new Dictionary<int, int>();
            var segmentEnds = new Dictionary<int, int>();

            for (int i = at; i < end && i < map.Count; i++)
            {
                var mapped = map[i];
                if (mapped.PartIndex < 0) continue;

                if (!segmentStarts.TryGetValue(mapped.PartIndex, out int existingStart))
                    segmentStarts[mapped.PartIndex] = mapped.SourceIndex;
                else
                    segmentStarts[mapped.PartIndex] =
                        Math.Min(existingStart, mapped.SourceIndex);

                int next = mapped.SourceIndex + 1;
                if (!segmentEnds.TryGetValue(mapped.PartIndex, out int existingEnd))
                    segmentEnds[mapped.PartIndex] = next;
                else
                    segmentEnds[mapped.PartIndex] = Math.Max(existingEnd, next);
            }

            foreach (var pair in segmentStarts.OrderBy(p => p.Key))
            {
                int partIndex = pair.Key;
                int segStart = pair.Value;
                int segEnd = segmentEnds[partIndex];
                if (segEnd <= segStart) continue;

                var part = parts[partIndex];
                segments.Add(new FindMatchSegment(
                    part.Frame, part.Box, segStart, segEnd - segStart, null));
            }

            if (segments.Count > 0)
            {
                var first = segments[0];
                output.Add(new FindMatch(
                    first.Frame, first.Box, first.Start, first.Length, null, segments));
            }

            from = at + Math.Max(1, query.Length);
        }
    }

    private static string NormalizeFindQuery(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        bool pendingWhitespace = false;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingWhitespace = sb.Length > 0;
                continue;
            }

            if (pendingWhitespace)
                sb.Append(' ');
            pendingWhitespace = false;
            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    private void CollectFindMatches(LayoutBox root, FrameView? frame,
                                    List<FindMatch> output,
                                    StringComparison comparison)
    {
        var stack = new Stack<LayoutBox>();
        var textParts = new List<FindTextPart>();
        stack.Push(root);

        void FlushTextParts()
        {
            if (textParts.Count == 0) return;
            AddFindMatchesAcrossTextParts(output, textParts, comparison);
            textParts.Clear();
        }

        while (stack.Count > 0)
        {
            var box = stack.Pop();

            // Searchable replaced controls own their displayed text. Do not also
            // consume an incidental TextRun on the control, and for a single
            // select only search the option actually displayed in the field.
            if (box.BoxType == BoxType.Replaced &&
                IsSearchableControlElement(box.Element))
            {
                FlushTextParts();

                string controlText = GetSelectableControlText(box.Element!);
                if (controlText.Length > 0)
                    AddFindMatchesForText(output, frame, box, controlText,
                        comparison, box.Element);

                // The control owns its displayed value. Descendant <option> /
                // label text is not a second searchable copy; traversing it here
                // made a single dropdown produce matches for hidden options too.
                continue;
            }

            string run = box.TextRun ?? string.Empty;
            if (IsSelectionEligibleBox(box) && run.Length > 0)
                textParts.Add(new FindTextPart(frame, box, run));

            for (int i = box.Children.Count - 1; i >= 0; i--)
                stack.Push(box.Children[i]);
        }

        FlushTextParts();
    }

    private void AddFindMatchesForText(List<FindMatch> output, FrameView? frame,
                                       LayoutBox box, string text,
                                       StringComparison comparison, DomElement? sourceElement)
    {
        if (text.Length == 0 || _findText.Length == 0) return;

        string query = NormalizeFindQuery(_findText);
        string normalized = TextareaOverlay.NormalizeFindTextWithSourceMap(
            text, out var sourceMap);
        if (query.Length == 0 || normalized.Length == 0) return;

        int from = 0;
        while (from <= normalized.Length - query.Length)
        {
            int at = normalized.IndexOf(query, from, comparison);
            if (at < 0) break;

            int originalStart = sourceMap[at];
            int originalEnd = sourceMap[at + query.Length - 1] + 1;

            output.Add(new FindMatch(frame, box,
                originalStart, originalEnd - originalStart, sourceElement));
            from = at + Math.Max(1, query.Length);
        }
    }

    private void CollectFindMatchesInFrameTree(FrameView frame, List<FindMatch> output,
                                               StringComparison comparison)
    {
        CollectFindMatches(frame.RootBox, frame, output, comparison);
        foreach (var (_, child) in frame.ChildFrames)
            CollectFindMatchesInFrameTree(child, output, comparison);
    }

    private void RaiseFindChanged() => FindChanged?.Invoke(
        _findMatches.Count,
        _findIndex >= 0 && _findIndex < _findMatches.Count ? _findIndex + 1 : 0);

    private void ResetFindFieldViewport(FindMatch match)
    {
        var element = match.SourceElement;
        if (element?.TagName != "input" || IsPasswordField(element)) return;
        if (_fieldFindScrollXs.Remove(element))
            InvalidateDisplayLists();
        if (ReferenceEquals(element, _focusedInput))
            _fieldScrollX = 0f;
    }

    private void EnsureFindMatchVisible(FindMatch match)
    {
        // A match can be inside a horizontally/vertically scrollable form control.
        // Bring that control-local viewport to the match first; the page scroll
        // solver then only has to reveal the control itself.
        EnsureFindControlInternalScrollVisible(match);

        if (match.Frame == null)
        {
            EnsureTopLevelFindMatchVisible(match.Box);
            return;
        }

        // Scroll the matched frame internally first. The frame tree is then
        // recomposed so nested-frame changes become visible immediately.
        var metrics = TryGetFrameBoxForView(match.Frame, out var frameBox)
            ? GetFrameScrollMetrics(frameBox, match.Frame)
            : default;
        if (metrics.MaxScrollX > 0 || metrics.MaxScrollY > 0)
        {
            float targetX = match.Frame.Scroll.X;
            float targetY = match.Frame.Scroll.Y;
            if (match.Box.X < targetX + 12f)
                targetX = match.Box.X - 12f;
            else if (match.Box.X + match.Box.Width > targetX + metrics.ViewportWidth - 12f)
                targetX = match.Box.X + match.Box.Width - metrics.ViewportWidth + 12f;
            if (match.Box.Y < targetY + 12f)
                targetY = match.Box.Y - 12f;
            else if (match.Box.Y + match.Box.Height > targetY + metrics.ViewportHeight - 12f)
                targetY = match.Box.Y + match.Box.Height - metrics.ViewportHeight + 12f;

            match.Frame.Scroll.X = Math.Clamp(targetX, 0, metrics.MaxScrollX);
            match.Frame.Scroll.Y = Math.Clamp(targetY, 0, metrics.MaxScrollY);
            RecomposeFrameTree(match.Frame);
        }

        // Also bring the outer frame into view. For deeply nested frames this
        // follows their composed screen rectangle without dereferencing stale
        // layout boxes from a previous reflow.
        if (TryGetFrameScreenRect(match.Frame, out var rect))
        {
            var vp = GetViewportSize();
            float nextX = _scrollOffset.X;
            float nextY = _scrollOffset.Y;
            if (rect.Left < 0) nextX += rect.Left;
            else if (rect.Right > vp.Width) nextX += rect.Right - vp.Width;
            if (rect.Top < 0) nextY += rect.Top;
            else if (rect.Bottom > vp.Height) nextY += rect.Bottom - vp.Height;
            if (Math.Abs(nextX - _scrollOffset.X) > 0.1f || Math.Abs(nextY - _scrollOffset.Y) > 0.1f)
                ScrollTo((int)nextX, (int)nextY);
        }
    }

    private void EnsureTopLevelFindMatchVisible(LayoutBox box)
    {
        var vp = GetViewportSize();
        float viewportW = Math.Max(1, vp.Width) / Math.Max(0.25f, EffectiveZoom);
        float viewportH = Math.Max(1, vp.Height) / Math.Max(0.25f, EffectiveZoom);
        float nextX = _scrollOffset.X;
        float nextY = _scrollOffset.Y;
        float width = Math.Max(1f, box.BorderRect.Width);
        float height = Math.Max(1f, box.BorderRect.Height);

        if (width > viewportW)
            nextX = box.X;
        else if (box.X < nextX + 12f)
            nextX = box.X - 12f;
        else if (box.X + width > nextX + viewportW - 12f)
            nextX = box.X + width - viewportW + 12f;

        if (height > viewportH)
            nextY = box.Y;
        else if (box.Y < nextY + 16f)
            nextY = box.Y - 16f;
        else if (box.Y + height > nextY + viewportH - 16f)
            nextY = box.Y + height - viewportH + 16f;

        ScrollTo((int)Math.Max(0, nextX), (int)Math.Max(0, nextY));
    }

    private bool TryGetFrameBoxForView(FrameView target, out LayoutBox box)
    {
        foreach (var pair in _frames)
        {
            if (ReferenceEquals(pair.Value, target))
            {
                box = pair.Key;
                return true;
            }
            if (TryFindFrameBoxRecursive(pair.Value, target, out box))
                return true;
        }
        box = null!;
        return false;
    }

    private static bool TryFindFrameBoxRecursive(FrameView current, FrameView target, out LayoutBox box)
    {
        foreach (var (childBox, child) in current.ChildFrames)
        {
            if (ReferenceEquals(child, target))
            {
                box = childBox;
                return true;
            }
            if (TryFindFrameBoxRecursive(child, target, out box))
                return true;
        }
        box = null!;
        return false;
    }

    private bool TryGetFrameScreenRect(FrameView target, out RectangleF rect)
    {
        float scrollX = PaintScrollX;
        float scrollY = PaintScrollY;
        foreach (var (box, frame) in _frames)
        {
            var top = new RectangleF(box.X - scrollX, box.Y - scrollY, box.Width, box.Height);
            if (ReferenceEquals(frame, target))
            {
                rect = top;
                return true;
            }
            if (TryGetNestedFrameScreenRect(top, frame, target, out rect))
                return true;
        }
        rect = RectangleF.Empty;
        return false;
    }

    private static bool TryGetNestedFrameScreenRect(RectangleF parentRect, FrameView parent,
                                                    FrameView target, out RectangleF rect)
    {
        foreach (var (box, child) in parent.ChildFrames)
        {
            var childRect = new RectangleF(
                parentRect.X + box.X - parent.Scroll.X,
                parentRect.Y + box.Y - parent.Scroll.Y,
                box.Width,
                box.Height);
            if (ReferenceEquals(child, target))
            {
                rect = childRect;
                return true;
            }
            if (TryGetNestedFrameScreenRect(childRect, child, target, out rect))
                return true;
        }
        rect = RectangleF.Empty;
        return false;
    }

    // ─────────────────────────────────────────────────────────────────────
    // ─────────────────────────────────────────────────────────────────────
    // Shell hooks
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>window.status / defaultStatus write target (IE5). Public
    /// so page script (VBS/JS bridges) can drive the status strip.</summary>
    public void UpdateStatusText(string text)
    {
        _pageStatus = text;
        SetStatus(text);
    }

    private static string WindowString(JsInterpreter? js, string name) =>
        js?.WindowObject?.Get(name) is { Type: JsType.String } value ? value.GetString() : "";

    // True when a script has written window.status since the last look.
    private bool SyncPageStatus(JsInterpreter? js)
    {
        if (js == null) return false;
        string now = WindowString(js, "status");
        if (now == (_seenStatus.TryGetValue(js, out var seen) ? seen : ""))
            return false;
        _seenStatus.AddOrUpdate(js, now);
        _pageStatus = now;
        return true;
    }

    private string RestingStatus(JsInterpreter? js) =>
        _pageStatus.Length > 0 ? _pageStatus : WindowString(js, "defaultStatus");

    private void SetStatus(string text)
    {
        // PERF: stop re-firing StatusChanged with the same string on every
        // mouse move / every 50 ms JS tick.
        if (string.Equals(_lastStatus, text, StringComparison.Ordinal)) return;
        _lastStatus = text;
        StatusChanged?.Invoke(text);
    }

    public void NavigateTo(string url)
    {
        if (ScriptNavigationAllowed?.Invoke(url) == false)
            FileNavigationBlocked?.Invoke();
        else
            NavigateRequested?.Invoke(url);
    }
    public void NavigateToReplace(string url)
    {
        if (ScriptNavigationAllowed?.Invoke(url) == false)
            FileNavigationBlocked?.Invoke();
        else
            NavigateRequested?.Invoke(url);
    }
    public void OpenNewWindow(string url) => NewWindowRequested?.Invoke(url);

    public event Action<string>? NewWindowRequested;

    public void UpdateDocumentTitle(string title)
    {
        // FIX: BeginInvoke with a destroyed handle throws into the JS timer.
        if (!IsHandleCreated || IsDisposed) return;
        FindForm()?.BeginInvoke(() =>
        {
            if (FindForm() is Form f)
                f.Text = string.IsNullOrWhiteSpace(title) ? "Untitled" : title;
        });
    }

    private bool _rerenderQueued;

    /// <summary>
    /// Render + paint right now.  Only for press/release feedback where the
    /// state flag can flip back before a queued render would run.
    /// </summary>
    private void RerenderNow()
    {
        InvalidateDisplayLists();
        PaintNow();
    }

    /// <summary>Press/release feedback that only redraws around one control.</summary>
    private void RepaintControlNow(DomDocument? document, DomElement control)
    {
        if (document == null ||
            !TryRepaintChangedAreas(document, new Dictionary<DomElement, int>(), [control]))
            InvalidateDisplayLists();
        // A frame-only repaint leaves the root list intact, so nothing else
        // would trigger a republish.
        _framePublishedForCurrentLists = false;
        PaintNow();
    }

    private void PaintNow()
    {
        // On the engine thread the batch-end publish repaints; forcing a
        // paint here would show the old frame.
        if (InvokeRequired) { InvalidateFromBatch(); return; }
        Invalidate();
        if (IsHandleCreated && !IsDisposed)
            Update();
    }

    /// <summary>Shifts an out-of-flow box and redraws only the tiles under its old
    /// and new positions. Declines if the scrollable size could change.</summary>
    public bool TryMoveWithoutReflow(DomElement element, LayoutBox box, float dx, float dy)
    {
        // Gesture zoom is fine here: tiles are keyed on the effective zoom, and
        // declining would reflow the whole page on every mouse move of a drag.
        if (_rootBox == null || IsTopLevelFrameset ||
            !ReferenceEquals(element.OwnerDocument(), _document))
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

        // A box on the far edge may be what sets the scroll size.
        var content = GetDocumentContentSize();
        if (Math.Max(before.Right, after.Right) >= content.Width - 1f ||
            Math.Max(before.Bottom, after.Bottom) >= content.Height - 1f)
            return false;

        LayoutEngineApi.OffsetBoxTree(box, dx, dy);
        GetRootCompositor()?.NoteMove(element);
        NoteRebuildCause();

        // Glyphs and outlines can paint slightly outside their box.
        before.Inflate(8f, 8f);
        after.Inflate(8f, 8f);
        _rootDisplayList?.Dispose();
        _rootDisplayList = null;
        _overlayBoxes.Clear();
        // Even a promoted element can still be baked into tiles from before
        // its promotion, so the old and new areas are always stale.
        DiscardRootTiles(new[] { before, after });
        InvalidateFromBatch();
        return true;
    }

    /// <summary>
    /// Coalesced: any number of requests in one message-loop turn collapse
    /// into a single render.
    /// </summary>
    /// <summary>Paint-only style updates land here (the twinkling-star
    /// fast path) so the compositor can account for restyle frequency.</summary>
    public virtual void NotePaintOnlyStyleUpdate(DomElement element)
    {
        GetRootCompositor()?.NoteRestyle(element);
    }

    // Display lists belong to the engine thread; disposing them from the UI
    // thread races a batch that is recording or wrapping them.
    public void RequestRerender()
    {
        NoteRebuildCause();
        RunOnEngine(RerenderOnEngine);
    }

    /// <summary>Repaint for a script write that can't move anything: only the
    /// tiles under the given elements are redrawn.</summary>
    public virtual void RequestRepaint(DomDocument document, IReadOnlyList<DomElement> elements) =>
        RunOnEngine(() =>
        {
            // html and body backgrounds cover the whole canvas.
            if (elements.Any(e => e.TagName is "html" or "body") ||
                !TryRepaintChangedAreas(document, new Dictionary<DomElement, int>(),
                    elements, paintOnly: true))
            {
                RerenderOnEngine();
                return;
            }
            _overlayBoxes.Clear();
            InvalidateFromBatch();
        });

    private void RerenderOnEngine()
    {
        InvalidateDisplayLists();
        if (_rerenderQueued)
        {
            InvalidateFromBatch();
            return;
        }
        _rerenderQueued = true;

        if (IsHandleCreated && !IsDisposed)
        {
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    // The flag stays set until the engine gets to the work, or a
                    // busy engine piles up one full rebuild per request.
                    if (_fontCache != null && _imageCache != null && _resourceLoader != null)
                        RunOnEngine(() =>
                        {
                            _rerenderQueued = false;
                            // The request already invalidated, so a clean
                            // list here was recorded after it.
                            ReRenderPage(_fontCache, _imageCache, _resourceLoader,
                                keepCleanLists: true);
                            _framePublishedForCurrentLists = false;
                            BeginInvoke(Invalidate);
                        });
                    else
                    {
                        _rerenderQueued = false;
                        Invalidate();
                    }
                });
            }
            catch (InvalidOperationException)
            {
                _rerenderQueued = false;
                Invalidate();
            }
        }
        else
        {
            _rerenderQueued = false;
            Invalidate();
        }
    }

    public void PrefetchImage(string url)
    {
        if (!BrowserRuntime.ImagesEnabled) return;
        if (_resourceLoader == null || _imageCache == null || _document?.BaseUrl == null)
            return;
        try
        {
            string abs = ImageCache.ResolveUrl(url, _document.BaseUrl.ToAbsolute());
            _ = _imageCache.GetAsync(abs, _resourceLoader, default);
        }
        catch { }
    }

    /// <summary>
    /// Builds a clean print surface from the current document without using
    /// the user's current scroll/hover/selection state.  The screen bitmap
    /// is a viewport composition, so printing it directly could print a
    /// partially scrolled or highlighted page.  Re-rendering from the live
    /// layout tree at scroll (0,0) gives PrintDocument a stable page surface.
    /// </summary>
    public Bitmap? CreatePrintBitmap()
    {
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return null;

        var mediaDocuments = new List<(DomDocument Document, string MediaType)>();
        void AddPrintDocument(DomDocument document, float viewportWidth)
        {
            if (mediaDocuments.Any(item => ReferenceEquals(item.Document, document)))
                return;
            mediaDocuments.Add((document, document.MediaType));
            document.MediaType = "print";
            Engine.Css.StyleResolver.Resolve(document, Math.Max(1f, viewportWidth));
        }

        void AddFrameDocuments(IEnumerable<(LayoutBox Box, FrameView View)> frames)
        {
            foreach (var (box, frame) in frames)
            {
                AddPrintDocument(frame.Document, box.Width);
                AddFrameDocuments(frame.ChildFrames);
            }
        }

        try
        {
            AddPrintDocument(_document, _rootBox.Width);
            AddFrameDocuments(_frames.Select(entry => (entry.Key, entry.Value)));
            int width = Math.Max(1, (int)Math.Ceiling(_rootBox.Width));
            int height = Math.Max(1, (int)Math.Ceiling(_rootBox.Height));
            var renderer = new Renderer(_fontCache, _imageCache, _resourceLoader)
            {
                PressedElement = null,
                EmbeddedFrameResolver = ResolveEmbeddedContent,
                IsPrintRendering = true
            };

            var bitmap = renderer.Render(
                _rootBox, _document,
                _fontCache, _imageCache,
                width, height,
                0f, 0f,
                hoveredElement: null,
                blinkVisible: true,
                showBoxOutlines: false,
                focusedElement: null);
            if (_frames.Count == 0 || bitmap.SkBitmap is not { } skBitmap)
                return bitmap;

            using var surface = SKSurface.Create(
                skBitmap.Info, skBitmap.GetPixels(), skBitmap.RowBytes)
                ?? throw new InvalidOperationException("Could not create print composition surface.");
            var canvas = surface.Canvas;
            var pageRect = new RectangleF(0f, 0f, width, height);
            foreach (var (frameBox, view) in _frames.ToArray())
            {
                var frameRect = new RectangleF(
                    frameBox.X, frameBox.Y, frameBox.Width, frameBox.Height);
                PaintFrameExport(canvas, renderer, frameBox, view, frameRect, pageRect,
                    0, _fontCache, _imageCache, printRendering: true);
            }
            surface.Flush();
            return bitmap;
        }
        catch (Exception ex)
        {
            Retro96.DebugLog.WriteException("CreatePrintBitmap", ex);
            return null;
        }
        finally
        {
            foreach (var (document, mediaType) in mediaDocuments)
            {
                document.MediaType = mediaType;
                Engine.Css.StyleResolver.Resolve(document,
                    Math.Max(1, (int)MathF.Ceiling(_rootBox?.Width ?? 1)));
            }
        }
    }

    public void ScrollToAnchor(string anchorName)
    {
        if (_rootBox == null || _document == null || string.IsNullOrEmpty(anchorName)) return;

        var target = _document.ElementDescendants()
            .FirstOrDefault(e =>
                (e.TagName == "a" &&
                 (e.GetAttr("name") ?? "").Equals(anchorName, StringComparison.OrdinalIgnoreCase)) ||
                (e.GetAttr("id") ?? "").Equals(anchorName, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;

        var box = FindAnchorScrollBox(_rootBox, target);
        if (box == null) return;

        ScrollTo((int)_scrollOffset.X, Math.Max(0, (int)box.Y - 10));
    }

    private static void SetTextareaText(DomElement elem, string text)
    {
        var textNode = elem.Children.OfType<DomText>().FirstOrDefault();
        if (textNode == null)
        {
            textNode = new DomText { Data = text };
            elem.AppendChild(textNode);
        }
        else
        {
            textNode.Data = text;
        }
    }
}