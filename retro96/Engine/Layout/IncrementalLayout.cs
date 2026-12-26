using System;
using System.Collections.Generic;
using System.Linq;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

/// <summary>
/// The incremental layout driver.  Given the previous box tree and the
/// dirty marks recorded by mutations, it re-lays-out only what changed:
///
///   1. style pass  — resolve styles for dirty elements only (plus their
///      descendants, because style inherits downward);
///   2. box pass    — walk the EXISTING tree top-down.  A clean element
///      with unchanged layout inputs (<see cref="ChildLayoutInputs"/>) is
///      reused as-is: its subtree is frozen and only translated.  A dirty
///      element re-runs the normal block/inline layout on its own box,
///      rebuilding its children; clean descendants inside that re-layout
///      are adopted with their old geometry.  Later siblings of a resized
///      box are shifted (translated), never re-laid-out;
///   3. the root is re-expanded and the resulting deltas feed the paint
///      invalidation rects.
///
/// Anything the driver cannot handle conservatively (framesets, float
/// geometry changes above a dirty box, table column re-measure) falls back
/// to a full <see cref="LayoutEngine.BuildLayoutTree"/> — a correct full
/// rebuild always beats a stale screen.
/// </summary>
internal static class IncrementalLayout
{
    // Fallback reasons are logged once per reason (DebugLog.WritePerformanceOnce
    // semantics) so a pathological page cannot spam the log.
    private static readonly HashSet<string> ReportedFallbacks = new();

    internal static void NoteFallback(string reason)
    {
        if (!ReportedFallbacks.Add(reason))
            return;
        Retro96.DebugLog.WritePerformanceOnce(
            "incremental-fallback:" + reason,
            $"Incremental layout fell back to a full rebuild: {reason}.");
    }

    // ── entry point ────────────────────────────────────────────────────

    /// <summary>Runs one incremental pass over the previous tree.  Returns
    /// the (possibly same) root box, or null when the change requires the
    /// full builder.</summary>
    public static LayoutBox? Run(
        DomDocument document,
        float viewportWidth,
        float viewportHeight)
    {
        if (!LayoutInvalidation.Enabled)
            return null;

        var body = document.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        var bodyBox = body?.LayoutBox;
        if (body == null || bodyBox == null)
            return null;

        // The previous root must still be alive and boxless elements must
        // not exist (a fresh full pass clears LayoutBox; reuse requires the
        // previous tree's boxes to still be referenced).
        var previousRoot = RootOf(bodyBox);
        if (previousRoot == null || previousRoot.Element != null)
            return null;

        // Whole-document input changes that no subtree can absorb:
        if (LayoutInvalidation.IsViewportChanged(document, viewportWidth, viewportHeight))
        {
            NoteFallback("viewport changed");
            return null;
        }
        if (LayoutInvalidation.IsStyleRulesChanged(document))
        {
            NoteFallback("style rules changed");
            return null;
        }
        if (!LayoutInvalidation.IsDocumentDirty(document))
        {
            // Phase 7 fast path: nothing changed since the last completed
            // pass, so the previous tree IS the current layout.  Skip
            // style+layout entirely (DOM reads after a no-op script tick
            // hit this every second on a live counter page).
            return previousRoot;
        }

        // Floats cross block boundaries: band math cannot be replayed
        // partially.  Conservative gate — no floats anywhere in the tree,
        // or we rebuild.
        if (HasFloats(previousRoot))
        {
            NoteFallback("floats present");
            return null;
        }

        // Frameset documents have no body-driven flow.
        if (document.ElementDescendants().Any(e => e.TagName == "frameset"))
        {
            NoteFallback("frameset document");
            return null;
        }

        // 1 ─ incremental style: re-resolve styles for dirty elements (and
        //     descendants, because inheritance flows downward).
        RestyleDirty(document, body);

        // 2 ─ incremental boxes: same code path as a full build, adoption
        //     inside GenerateBoxes, then translation of moved frozen boxes.
        LayoutInvalidation.IncrementalPasses++;
        LayoutEngine.RelayoutBodyIncrementally(document, bodyBox,
            viewportWidth, viewportHeight);

        // 3 ─ root extent from the live (half-reused) tree, then the new
        //     reusable state is what this pass produced.
        LayoutEngine.ExpandRootPublic(previousRoot, viewportWidth, viewportHeight);
        LayoutInvalidation.RecordLaidBoxes(document);

        LayoutInvalidation.NoteLayoutViewport(document, viewportWidth, viewportHeight);
        LayoutInvalidation.ClearAllDirty(document);
        return previousRoot;
    }

    private static LayoutBox? RootOf(LayoutBox box)
    {
        var root = box;
        while (root.Parent != null)
            root = root.Parent;
        return root;
    }

    private static bool HasFloats(LayoutBox root) =>
        root.Descendants().Any(b => b.IsFloated);

    // ── style pass ─────────────────────────────────────────────────────

    private static void RestyleDirty(DomDocument document, DomElement body)
    {
        // Restyle the body itself if marked (its style feeds everything).
        if (LayoutInvalidation.GetDirty(body) == LayoutDirtyKind.Self)
            StyleResolver.Resolve(document, 800f);
        // Per-element incremental resolve: dirty elements + descendants.
        foreach (var element in body.ElementDescendants())
        {
            if (LayoutInvalidation.GetDirty(element) != LayoutDirtyKind.Self)
                continue;
            ResolveSubtreeStyle(element, document);
        }
    }

    private static bool StyleNeedsRecalc(DomElement element) =>
        LayoutInvalidation.GetDirty(element) == LayoutDirtyKind.Self;

    private static void ResolveSubtreeStyle(DomElement element, DomDocument document)
    {
        // ResolveNode walks children with the parent's computed style; the
        // public TryResolveElement resolves one element (and the resolver's
        // ResolveNode recursion below it), which is exactly what an
        // inheritance-driven subtree restyle needs.
        float viewportWidth = 800f;
        if (!StyleResolver.TryResolveElement(element, document, viewportWidth))
        {
            // No author-rule cache (first pass) — resolve whole document once.
            StyleResolver.Resolve(document, viewportWidth);
            return;
        }

        LayoutInvalidation.RestyledElements++;

        // The restyle may change properties that inherit (color, font, …):
        // mark descendants so their own cascade re-runs.  Geometric
        // inheritance is covered because the box pass re-lays the dirty
        // element's box, which re-reads the fresh styles of its children.
        foreach (var child in element.ElementDescendants())
        {
            if (LayoutInvalidation.GetDirty(child) == LayoutDirtyKind.Clean)
                LayoutInvalidation.MarkSelfDirty(child);
        }
    }
}
