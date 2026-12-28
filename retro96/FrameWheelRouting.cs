// Wheel routing against published frame data only — no live box tree.
// Mirrors OverflowBoxTakesWheel/TryScrollOverflowBox semantics with one
// key difference: the hit decision uses the frame's pre-resolved
// ScrollContainers, and the actual scroll mutation is a message back to
// the engine (the box tree belongs to the engine; the UI only reads).
using System;
using System.Collections.Generic;
using Retro96.Engine.Layout;
using Retro96.Engine.Render;

namespace Retro96;

public partial class BrowserCanvas
{
    /// <summary>Wheel routing decision from frame data. The UI asks which
    /// scroll container (if any) should take the wheel; the engine does the
    /// actual scrolling when the message is processed, so the box tree is
    /// never touched from the UI thread.</summary>
    private bool FrameOverflowTakesWheel(float docX, float docY, bool horizontal)
    {
        var frame = _publisher.Current;
        if (frame == null) return false;
        frame.Retain();
        try
        {
            if (Environment.TickCount64 - _lastPageWheelAt < PageWheelGestureGapMs)
                return false;
            foreach (var container in frame.ScrollContainers)
            {
                var rect = container.ViewportRect;
                if (docX < rect.Left || docX > rect.Right ||
                    docY < rect.Top || docY > rect.Bottom)
                    continue;
                return horizontal
                    ? container.HasHorizontalScrollbar && container.MaxScrollX > 0f
                    : container.HasVerticalScrollbar && container.MaxScrollY > 0f;
            }
            return false;
        }
        finally
        {
            frame.Dispose();
        }
    }

    /// <summary>Locates the frame-data scroll container at a document
    /// point. Returns the index in the published ScrollContainers list
    /// (stable within one frame) or -1.</summary>
    private int FrameScrollContainerIndexAt(PublishedFrame frame, float docX, float docY)
    {
        for (int i = 0; i < frame.ScrollContainers.Count; i++)
        {
            var rect = frame.ScrollContainers[i].ViewportRect;
            if (docX >= rect.Left && docX <= rect.Right &&
                docY >= rect.Top && docY <= rect.Bottom)
                return i;
        }
        return -1;
    }

    /// <summary>Queues "scroll this overflow container" for the engine and
    /// marks the frame stale so the scrolled content repaints on the next
    /// publish. Until the engine-thread flip this runs inline (same thread
    /// today); the message shape is what makes the flip safe.</summary>
    private void ScrollFrameOverflowContainer(int containerIndex, int wheelDelta, bool horizontal)
    {
        var frame = _publisher.Current;
        if (frame == null) return;
        frame.Retain();
        try
        {
            if ((uint)containerIndex >= (uint)frame.ScrollContainers.Count) return;
            var info = frame.ScrollContainers[containerIndex];
            // The engine resolves the box from its own tree by rect identity;
            // the UI never holds the LayoutBox.
            PostEngineScrollMessage(new EngineScrollMessage(
                EngineScrollTarget.OverflowContainer, info, wheelDelta, horizontal));
        }
        finally
        {
            frame.Dispose();
        }
        _framePublishedForCurrentLists = false;
        Invalidate();
    }

    /// <summary>Engine-side drain point: applies a scroll message against
    /// the live box tree (engine thread only). Until the flip this is
    /// called inline; after the flip it is posted. Resolves the overflow
    /// container by matching the frame-data rect, so the UI never hands a
    /// LayoutBox across threads.</summary>
    private void ApplyEngineScrollMessage(in EngineScrollMessage message)
    {
        if (message.Target == EngineScrollTarget.PageOffset)
        {
            _scrollOffset.X = message.X;
            _scrollOffset.Y = message.Y;
            return;
        }
        if (message.Container is not { } info || _rootBox == null) return;

        foreach (var box in GetWheelTargets(_rootBox).Scrollers)
        {
            var boxRect = box.PaddingRect;
            var frameRect = info.ViewportRect;
            if (Math.Abs(boxRect.X - frameRect.Left) > 0.5f ||
                Math.Abs(boxRect.Y - frameRect.Top) > 0.5f ||
                Math.Abs(boxRect.Width - frameRect.Width) > 0.5f ||
                Math.Abs(boxRect.Height - frameRect.Height) > 0.5f)
                continue;

            var metrics = box.GetOverflowScrollMetrics();
            float amount = message.WheelDelta / 120f * 40f;
            if (Math.Abs(amount) < 0.01f)
                amount = Math.Sign(message.WheelDelta) * 2f;

            if (message.Horizontal && metrics.HasHorizontalScrollbar && metrics.MaxScrollX > 0f)
            {
                float next = Math.Clamp(box.ScrollOffsetX - amount, 0f, metrics.MaxScrollX);
                if (Math.Abs(next - box.ScrollOffsetX) >= 0.01f)
                {
                    box.ScrollOffsetX = next;
                    InvalidateScrolledBox(box);
                }
                return;
            }
            if (!message.Horizontal && metrics.HasVerticalScrollbar && metrics.MaxScrollY > 0f)
            {
                float next = Math.Clamp(box.ScrollOffsetY - amount, 0f, metrics.MaxScrollY);
                if (Math.Abs(next - box.ScrollOffsetY) >= 0.01f)
                {
                    box.ScrollOffsetY = next;
                    InvalidateScrolledBox(box);
                }
                return;
            }
        }
    }

    /// <summary>Where scroll messages wait for the engine. Single-threaded
    /// today (immediate apply); becomes the real queue at the flip.</summary>
    private void PostEngineScrollMessage(EngineScrollMessage message) =>
        ApplyEngineScrollMessage(message);

    /// <summary>Wheel on an overflow container, resolved entirely from
    /// frame data: find the container at the document point, scroll it by
    /// message, repaint. No live box-tree read on the UI side.</summary>
    private void ScrollOverflowViaFrame(float docX, float docY, int wheelDelta, bool horizontal)
    {
        var frame = _publisher.Current;
        if (frame == null) return;
        frame.Retain();
        try
        {
            int index = FrameScrollContainerIndexAt(frame, docX, docY);
            if (index < 0) return;
            var message = new EngineScrollMessage(EngineScrollTarget.OverflowContainer,
                frame.ScrollContainers[index], wheelDelta, horizontal);
            // As an engine batch, so the scrolled box is published right away.
            RunOnEngine(() => PostEngineScrollMessage(message));
        }
        finally
        {
            frame.Dispose();
        }
    }

    /// <summary>Targets an engine-scroll message can address. Overflow
    /// containers are addressed by their frame-data rect (unique within a
    /// frame); the page scroll offset is a direct value.</summary>
    public enum EngineScrollTarget : byte
    {
        OverflowContainer,
        PageOffset,
    }

    /// <summary>Addressable scroll request the engine processes on its own
    /// thread. Public so tests can drive the protocol headlessly.</summary>
    public readonly record struct EngineScrollMessage(
        EngineScrollTarget Target,
        PublishedFrame.ScrollContainerInfo? Container,
        int WheelDelta,
        bool Horizontal,
        // PageOffset target:
        float X = 0f,
        float Y = 0f);
}
