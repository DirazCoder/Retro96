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
        LayoutBox previousRoot,
        float viewportWidth,
        float viewportHeight)
    {
        if (!LayoutInvalidation.Enabled || previousRoot == null)
            return null;

        // Whole-document input changes that no subtree can absorb:
        if (LayoutInvalidation.IsViewportChanged(document, viewportWidth, viewportHeight))
        {
            // Body margins/padding are percentages of the viewport; every
            // containing width below changes.  Too coarse to patch.
            NoteFallback("viewport changed");
            return null;
        }
        if (LayoutInvalidation.IsStyleRulesChanged(document))
        {
            // New/changed author rules can restyle anything: the style pass
            // would have to re-match the whole document.
            NoteFallback("style rules changed");
            return null;
        }

        var body = document.ElementDescendants().FirstOrDefault(e => e.TagName == "body");
        if (body == null || body.LayoutBox == null || previousRoot.Element != null)
            return null;

        // Floats cross block boundaries: if anything is floated inside the
        // dirty range's parent chain, in-flow geometry below the float is
        // input to band math we cannot replay partially.  Conservative gate:
        // any float in the previous tree at all → full layout.  (Common
        // counter/table pages have no floats and take the fast path.)
        if (HasFloats(previousRoot))
        {
            NoteFallback("floats present");
            return null;
        }

        // 1 ─ incremental style: resolve styles for dirty elements and their
        //     descendants (inheritance flows downward).  The author-rule
        //     cache is intact (rules/viewport unchanged), so per-element
        //     resolve is a cascade re-match without re-reading stylesheets.
        RestyleDirty(document, body);

        // 2 ─ incremental boxes.  The body box is re-laid-out (it may have
        //     dirty children); its own inputs (viewport) are unchanged, so
        //     its margins/width stay — rebuild its children against it.
        var bodyBox = body.LayoutBox;
        float bodyOldBottom = bodyBox.BorderRect.Bottom;

        LayoutInvalidation.IncrementalPasses++;

        LayoutEngine.RelayoutBodyIncrementally(document, bodyBox,
            viewportWidth, viewportHeight);

        // 3 ─ root extent.  Clean subtrees kept their document-absolute
        //     geometry, so re-expanding from the live tree is exact.
        LayoutEngine.ExpandRootPublic(previousRoot, viewportWidth, viewportHeight);

        LayoutInvalidation.NoteLayoutViewport(document, viewportWidth, viewportHeight);
        LayoutInvalidation.ClearAllDirty(document);
        return previousRoot;
    }

    private static bool HasFloats(LayoutBox root) =>
        root.Descendants().Any(b => b.IsFloated);

    // ── style pass ─────────────────────────────────────────────────────

    private static void RestyleDirty(DomDocument document, DomElement body)
    {
        // Restyle the body itself if marked (its style feeds everything).
        if (LayoutInvalidation.IsDirty(body))
            StyleResolver.Resolve(document, 800f); // body dirty → cheap path below still fine
        // Per-element incremental resolve: dirty elements + descendants.
        foreach (var element in body.ElementDescendants())
        {
            if (!StyleNeedsRecalc(element))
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
        float viewportWidth = LayoutInvalidation.GetLastInputs(element)?.ContainingWidth ?? 800f;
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
