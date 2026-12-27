namespace Retro96.Engine.Render;

using System;
using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// UI → engine input queue with coalescing.
///
/// The UI thread never blocks on the engine. It enqueues what happened and
/// paints the last frame. The engine thread drains the queue in order,
/// except for high-frequency streams that collapse to their LATEST value:
///   • MouseMove — only the newest position matters (hover hit-tests are
///     idempotent; a stale move would flicker hover backwards).
///   • ViewportResize — same: layout runs at the newest size; intermediate
///     sizes would waste a full reflow each.
/// Wheel, key, click and other discrete inputs are kept 1:1: pages get
/// cancelable events (onkeydown/onmousewheel/onclick returning false) and
/// the engine must see each one exactly once.
///
/// Replies: cancelable events need an answer before the UI applies the
/// default action. The UI never waits synchronously — it applies the
/// default action only when the engine's reply arrives (via a posted
/// completion the UI pumps), or performs the default immediately when the
/// engine declines/no handler exists. Which side performs the action is
/// decided by the event kind, so the queue itself only carries the
/// decision request, never the wait.
/// </summary>
public sealed class EngineInputQueue
{
    /// <summary>Input the engine must process. Discrete kinds are queued
    /// 1:1; coalesced kinds keep only the newest payload.</summary>
    public enum Kind : byte
    {
        MouseMove,       // coalesced: newest wins
        MouseDown,
        MouseUp,
        Click,
        DoubleClick,
        Wheel,           // cancelable: page onmousewheel may veto the scroll
        KeyDown,         // cancelable: page onkeydown may veto the default
        KeyPress,
        KeyUp,
        ViewportResize,  // coalesced: newest wins
        ScrollTo,        // programmatic scroll (anchors, find, scripts)
        FocusChange,
        Blur,
        SelectionDrag,   // coalesced: newest point
        Custom,          // engine-specific one-shot work item
    }

    /// <summary>A queued input with its sequence and payload.</summary>
    public sealed record Input(
        Kind Kind,
        float X, float Y,
        int Key,
        int Delta,
        long Sequence,
        object? State = null);

    public interface IWorkItem
    {
        void Run();
    }

    private readonly ConcurrentQueue<Input> _queue = new();
    // Latest-value slots for coalesced kinds. A slot is "occupied" when the
    // newest payload with that kind has not been drained yet.
    private long _moveSequence = -1;      // seq of newest undrained MouseMove
    private float _moveX, _moveY;
    private long _resizeSequence = -1;    // seq of newest undrained Resize
    private float _resizeW, _resizeH;
    private long _dragSequence = -1;      // seq of newest undrained SelectionDrag
    private float _dragX, _dragY;
    private long _nextSequence;

    /// <summary>Total inputs posted (monotonic; used by tests).</summary>
    public long PostedCount => Volatile.Read(ref _nextSequence);

    public void PostMouseMove(float x, float y)
    {
        long seq = Interlocked.Increment(ref _nextSequence);
        Interlocked.Exchange(ref _moveSequence, seq);
        _moveX = x; _moveY = y;
        _queue.Enqueue(new Input(Kind.MouseMove, x, y, 0, 0, seq));
    }

    public void PostViewportResize(float width, float height)
    {
        long seq = Interlocked.Increment(ref _nextSequence);
        Interlocked.Exchange(ref _resizeSequence, seq);
        _resizeW = width; _resizeH = height;
        _queue.Enqueue(new Input(Kind.ViewportResize, width, height, 0, 0, seq));
    }

    public void PostSelectionDrag(float x, float y, object? state = null)
    {
        long seq = Interlocked.Increment(ref _nextSequence);
        Interlocked.Exchange(ref _dragSequence, seq);
        _dragX = x; _dragY = y;
        _queue.Enqueue(new Input(Kind.SelectionDrag, x, y, 0, 0, seq, state));
    }

    public void PostDiscrete(Kind kind, float x = 0f, float y = 0f,
                             int key = 0, int delta = 0, object? state = null)
    {
        if (kind is Kind.MouseMove or Kind.ViewportResize or Kind.SelectionDrag)
            throw new ArgumentException(
                $"{kind} is coalesced; use its dedicated Post method", nameof(kind));
        long seq = Interlocked.Increment(ref _nextSequence);
        _queue.Enqueue(new Input(kind, x, y, key, delta, seq, state));
    }

    public void PostCustom(IWorkItem work)
    {
        long seq = Interlocked.Increment(ref _nextSequence);
        _queue.Enqueue(new Input(Kind.Custom, 0f, 0f, 0, 0, seq, work));
    }

    /// <summary>Engine side: drains pending inputs in sequence order,
    /// collapsing coalesced kinds to their newest payload. Inputs whose
    /// coalesced slot was superseded are skipped (the newer payload is
    /// returned instead, at the newer sequence's queue position).</summary>
    public bool TryTake(out Input input)
    {
        while (_queue.TryDequeue(out var next))
        {
            switch (next.Kind)
            {
                case Kind.MouseMove:
                    // Skip superseded moves; deliver only the newest.
                    if (next.Sequence < Volatile.Read(ref _moveSequence))
                        continue;
                    Interlocked.Exchange(ref _moveSequence, -1);
                    input = next with { X = _moveX, Y = _moveY };
                    return true;
                case Kind.ViewportResize:
                    if (next.Sequence < Volatile.Read(ref _resizeSequence))
                        continue;
                    Interlocked.Exchange(ref _resizeSequence, -1);
                    input = next with { X = _resizeW, Y = _resizeH };
                    return true;
                case Kind.SelectionDrag:
                    if (next.Sequence < Volatile.Read(ref _dragSequence))
                        continue;
                    Interlocked.Exchange(ref _dragSequence, -1);
                    input = next with { X = _dragX, Y = _dragY };
                    return true;
                default:
                    input = next;
                    return true;
            }
        }
        input = null!;
        return false;
    }

    /// <summary>Engine side: clears everything (navigation/close).</summary>
    public void Reset()
    {
        while (_queue.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _moveSequence, -1);
        Interlocked.Exchange(ref _resizeSequence, -1);
        Interlocked.Exchange(ref _dragSequence, -1);
    }
}
