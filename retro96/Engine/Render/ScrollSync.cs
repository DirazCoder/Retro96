namespace Retro96.Engine.Render;

using System;
using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// Versioned scroll synchronization between the UI (which scrolls the last
/// published frame immediately) and the engine (which owns the document).
///
/// Problem being solved: the UI paints frame N and the user wheels. The UI
/// applies the offset locally and posts it. Meanwhile the engine publishes
/// frame N+1, which the engine built from ITS scroll offset — which is still
/// the pre-wheel value. If the engine then adopted the posted offset, fine;
/// but the engine must not adopt an offset computed against a frame OLDER
/// than its current one and then hand it back through the next publish,
/// because a long reflow in between could otherwise resurrect a position the
/// user already scrolled away from ("page snaps back").
///
/// Protocol:
///   • UI: ApplyUiWheel / SetUiScroll adjust the LOCAL offset (paints the
///     last frame immediately) and enqueue (version, x, y), where version is
///     the published frame the offset was computed against.
///   • Engine: DrainFrameScrolls(upToVersion) takes only tickets whose
///     version is >= the version of the frame the engine is about to
///     supersede; older tickets are dropped — they describe positions of a
///     frame that no longer matches the document. The newest surviving
///     ticket wins.
///   • The UI offset is authoritative for painting until the next publish
///     adopts it; a publish also carries the offset it was built with so
///     the paint does not double-apply.
/// </summary>
public sealed class ScrollSync
{
    private readonly record struct Ticket(long Version, float X, float Y);

    private readonly ConcurrentQueue<Ticket> _pending = new();
    // Latest-value slot for coalescing: only the NEWEST full offset matters.
    private long _lastEnqueuedVersion;
    private readonly object _applyLock = new();

    /// <summary>Called by the UI side after adjusting its local offset.</summary>
    public void PostUiOffset(long frameVersion, float x, float y)
    {
        lock (_applyLock)
        {
            // Coalesce: keep at most the newest ticket. A older-versioned
            // ticket arriving after a newer one must not resurrect itself.
            if (frameVersion < _lastEnqueuedVersion)
                return;
            _lastEnqueuedVersion = frameVersion;
        }
        _pending.Enqueue(new Ticket(frameVersion, x, y));
    }

    /// <summary>Engine side: applies the newest ticket whose version is at
    /// least minVersion (the frame being superseded). Returns false when no
    /// applicable ticket exists (the engine keeps its own offset).</summary>
    public bool TryTakeEngineOffset(long minVersion, out float x, out float y)
    {
        x = y = 0f;
        bool found = false;
        long bestVersion = long.MinValue;
        float bestX = 0f, bestY = 0f;

        // Drain everything; only tickets describing a frame the engine is
        // about to supersede (or newer) may be adopted.
        while (_pending.TryDequeue(out var ticket))
        {
            if (ticket.Version < minVersion)
                continue;   // stale: describes a frame older than the engine's
            if (ticket.Version >= bestVersion)
            {
                bestVersion = ticket.Version;
                bestX = ticket.X;
                bestY = ticket.Y;
                found = true;
            }
        }
        if (!found) return false;
        x = bestX;
        y = bestY;
        return true;
    }

    /// <summary>Resets the coalescing state (navigation/close).</summary>
    public void Reset()
    {
        lock (_applyLock)
        {
            _lastEnqueuedVersion = 0;
        }
        while (_pending.TryDequeue(out _)) { }
    }
}
