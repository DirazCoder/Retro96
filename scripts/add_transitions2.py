#!/usr/bin/env python3
"""blendTrans/revealTrans — runtime clock + renderer application.

DomDocument gains the transition bookkeeping (element -> started ticks);
the SHELL's repaint timer advances it (the same clock marquee/blink use).
The renderer asks the document for the element's CURRENT progress and, when
0 < progress < 1, wraps the subtree in an alpha layer (ease-in-out curve).
Completed (>= duration) -> fully visible, no layer: the FINAL state of any
transition is the normal paint, so headless single-frame renders never
leave an element faded."""
# (DomDocument state was applied by a separate inline edit; skip here.)

# Renderer: apply progress alpha in the filter hook (same layer machinery).
P2 = 'retro96/Engine/Render/Renderer.cs'
t = open(P2).read()
old2 = '''        // IE5 CSS filters: paint the whole subtree into a layer with the
        // composed Skia filter, then composite. Era filters were a
        // DXTransform surface exactly like this.
        if (style != null && style.Filters.Count > 0)'''
new2 = '''        // blendTrans/revealTrans in flight: fade the subtree by progress.
        // Completed transitions paint normally (progress >= 1 -> skipped).
        if (style != null && style.TransitionDuration > 0f &&
            box.Element != null && box.Element.OwnerDocument() is { } trDoc)
        {
            float trProgress = ComputeTransitionProgress(trDoc, box.Element,
                style.TransitionDuration);
            if (trProgress > 0f && trProgress < 1f)
            {
                int trState = g.Save();
                var trBounds = SKRect.Create(box.BorderRect.X, box.BorderRect.Y,
                    box.BorderRect.Width, box.BorderRect.Height);
                using var trPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, (byte)(255 * EaseInOut(trProgress))),
                };
                g.Canvas.SaveLayer(trBounds, trPaint);
                try
                {
                    PaintBoxWithClipAndFixedInner(g, box, fonts, images, hoveredElement,
                        blinkVisible, focusedElement, skipAnimatedContent, skipAnimatedImages,
                        skipFixedPositioned, negativeParticipants);
                }
                finally
                {
                    g.Canvas.RestoreToCount(trState);
                }
                return;
            }
        }

        // IE5 CSS filters: paint the whole subtree into a layer with the
        // composed Skia filter, then composite. Era filters were a
        // DXTransform surface exactly like this.
        if (style != null && style.Filters.Count > 0)'''
assert old2 in t, "renderer hook anchor"
t = t.replace(old2, new2, 1)

# Helpers before the VML section.
vml_anchor = '''    // ─────────────────────────────────────────────────────────────────
    // IE5 CSS filters (Skia composition)
    // ─────────────────────────────────────────────────────────────────'''
assert vml_anchor in t
helpers = '''    // ─────────────────────────────────────────────────────────────────
    // blendTrans / revealTrans (IE4/5)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>Progress 0..1 of the element's running transition; starts the
    /// clock on first sight of a visible element with a transition, advances
    /// with the document's TransitionClockMs, and reports 1 once done.</summary>
    private static float ComputeTransitionProgress(DomDocument doc, DomElement el,
                                                   float durationSec)
    {
        double durationMs = MathF.Max(0.1f, durationSec) * 1000.0;
        if (!doc.ActiveTransitions.TryGetValue(el, out var slot))
        {
            // Start the clock now; a single-frame render lands at t=0
            // (alpha 0) — the shell's NEXT repaint advances it. Headless
            // final-state checks must call TickTransitions or wait.
            slot = (doc.TransitionClockMs, durationMs);
            doc.ActiveTransitions[el] = slot;
        }
        double elapsed = doc.TransitionClockMs - slot.StartMs;
        if (elapsed >= slot.DurationMs)
            return 1f;   // done: paint normally (and prune)
        return (float)(elapsed / slot.DurationMs);
    }

    /// <summary>smoothstep: the era's fades eased at both ends.</summary>
    private static float EaseInOut(float t) =>
        t * t * (3f - 2f * t);

''' + vml_anchor
t = t.replace(vml_anchor, helpers, 1)
open(P2, 'w').write(t)
print("renderer transition application")
