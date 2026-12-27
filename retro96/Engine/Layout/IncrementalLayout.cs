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
    internal static void NoteFallback(string reason)
    {
        Retro96.DebugLog.Note("full rebuild: " + reason);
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

        // Has to come first: it can dirty blocks the float check looks at.
        bool partialRestyle;
        using (Retro96.DebugLog.Time("inc-check"))
        {
            partialRestyle = WillRestyleDirty(document, viewportWidth, viewportHeight);
            if (partialRestyle)
                DirtyDependentSiblings(document, body);
        }

        // Floats cross block boundaries, and band math cannot be replayed
        // partially. One that stays inside an untouched block is safe.
        bool hasFloats;
        using (Retro96.DebugLog.Time("inc-floats"))
            hasFloats = HasFloats(previousRoot);
        if (hasFloats &&
            (!partialRestyle || LayoutInvalidation.GetDirty(body) == LayoutDirtyKind.Self ||
             !FloatsStayContained(previousRoot, bodyBox)))
        {
            // Only restyle when the caller skipped the document resolve.
            if (partialRestyle)
            {
                using (Retro96.DebugLog.Time("inc-restyle"))
                    RestyleDirty(document, body, viewportWidth);
            }
            NoteFallback("floats present");
            return null;
        }

        // Frameset documents have no body-driven flow.
        bool isFrameset;
        using (Retro96.DebugLog.Time("inc-frameset"))
            isFrameset = document.ElementDescendants().Any(e => e.TagName == "frameset");
        if (isFrameset)
        {
            NoteFallback("frameset document");
            return null;
        }

        // 1 ─ incremental style: re-resolve styles for dirty elements (and
        //     descendants, because inheritance flows downward).
        bool addsFloat;
        using (Retro96.DebugLog.Time("inc-restyle"))
            addsFloat = RestyleDirty(document, body, viewportWidth);
        if (hasFloats && addsFloat)
        {
            NoteFallback("floats present");
            return null;
        }

        // 2 ─ incremental boxes: same code path as a full build, adoption
        //     inside GenerateBoxes, then translation of moved frozen boxes.
        LayoutInvalidation.IncrementalPasses++;
        Retro96.DebugLog.Note("incremental pass");
        LayoutEngine.RelayoutBodyIncrementally(document, bodyBox,
            viewportWidth, viewportHeight);

        // 3 ─ root extent from the live (half-reused) tree, then the new
        //     reusable state is what this pass produced.
        using (Retro96.DebugLog.Time("inc-expand"))
            LayoutEngine.ExpandRootPublic(previousRoot, viewportWidth, viewportHeight);
        using (Retro96.DebugLog.Time("inc-record"))
        {
            LayoutInvalidation.RecordLaidBoxes(document);
            LayoutInvalidation.NoteLayoutViewport(document, viewportWidth, viewportHeight);
            LayoutInvalidation.ClearAllDirty(document);
        }

        if (LayoutInvalidation.VerificationEnabled)
            VerifyAgainstFull(document, previousRoot, viewportWidth, viewportHeight);

        return previousRoot;
    }

    private static LayoutBox? RootOf(LayoutBox box)
    {
        var root = box;
        while (root.Parent != null)
            root = root.Parent;
        return root;
    }

    /// <summary>True when the next pass at this size is sure to restyle every
    /// changed element itself, even if its box pass falls back to a full
    /// build, so the caller can skip resolving the whole document first.</summary>
    internal static bool WillRestyleDirty(
        DomDocument document, float viewportWidth, float viewportHeight)
    {
        if (!LayoutInvalidation.Enabled ||
            !LayoutInvalidation.IsDocumentDirty(document) ||
            LayoutInvalidation.IsViewportChanged(document, viewportWidth, viewportHeight) ||
            LayoutInvalidation.IsStyleRulesChanged(document) ||
            // expression() values are re-evaluated by every document resolve.
            ComputedStyle.ExpressionsEvaluated != 0 ||
            !StyleResolver.CanRestyleSubtrees(document, viewportWidth))
            return false;

        var bodyBox = document.ElementDescendants()
            .FirstOrDefault(e => e.TagName == "body")?.LayoutBox;
        if (bodyBox == null)
            return false;
        var root = RootOf(bodyBox);
        if (root == null || root.Element != null)
            return false;

        // A dirty subtree that had generated content or counters can change
        // numbering elsewhere, which only a document resolve redoes.
        return !document.ElementDescendants().Any(e => e.TagName == "frameset" ||
            LayoutInvalidation.GetDirty(e) == LayoutDirtyKind.Self &&
            e.ElementDescendants().Prepend(e).Any(HasGeneratedStyle));
    }

    // ── verification (RETRO96_LAYOUT_VERIFY=1) ─────────────────────────
    //
    // Rebuilds the document fully (dirty state is clear, so the next
    // BuildLayoutTree takes the full path) and compares every box.  The
    // incremental result stays what the caller sees — verification only
    // records the first difference so a bad adoption is diagnosable from
    // the debug log without changing on-screen behaviour.

    private static void VerifyAgainstFull(
        DomDocument document, LayoutBox incrementalRoot,
        float viewportWidth, float viewportHeight)
    {
        var result = new LayoutVerificationResult
        {
            Success = true,
            ComparedElements = 0,
            ComparedTextRuns = 0
        };

        try
        {
            // Force the full path: rules revision bump makes Run() bail.
            document.MarkStyleRulesChanged();
            // Restyle too, or a stale style would match itself.
            StyleResolver.Resolve(document, viewportWidth);
            var fullRoot = LayoutEngine.BuildLayoutTree(
                document, viewportWidth, viewportHeight);

            var differences = CompareTrees(incrementalRoot, fullRoot, "root", result);
            result.Success = differences == 0;
            if (!result.Success)
                Retro96.DebugLog.WritePerformanceOnce("layout-verify",
                    $"LAYOUT VERIFY: incremental tree differs from full rebuild " +
                    $"({differences} box differences).");
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.FirstDifference = "verification threw: " + ex.Message;
        }
        finally
        {
            Retro96.DebugLog.Note(result.Success
                ? "layout verify: ok"
                : "layout verify: DIFF " + result.FirstDifference);
            LayoutInvalidation.LastVerification = result;
        }
    }

    private static int CompareTrees(
        LayoutBox? incremental, LayoutBox? full, string path,
        LayoutVerificationResult result)
    {
        if (incremental == null && full == null) return 0;
        if (incremental == null || full == null)
        {
            if (result.FirstDifference == null)
                result.FirstDifference =
                    $"{path}: one tree is null (inc={incremental != null})";
            return 1;
        }

        int diffs = 0;
        bool geometryDiffers =
            MathF.Abs(incremental.X - full.X) > 0.05f ||
            MathF.Abs(incremental.Y - full.Y) > 0.05f ||
            MathF.Abs(incremental.Width - full.Width) > 0.05f ||
            MathF.Abs(incremental.Height - full.Height) > 0.05f;
        bool textDiffers = incremental.TextRun != full.TextRun;
        if (geometryDiffers || textDiffers)
        {
            diffs++;
            if (result.FirstDifference == null)
                result.FirstDifference =
                    $"{path} ({incremental.Element?.TagName ?? "anon"}" +
                    $"{(incremental.TextRun != null ? $"'{Trunc(incremental.TextRun)}'" : "")}): " +
                    $"inc=({incremental.X:F1},{incremental.Y:F1},{incremental.Width:F1},{incremental.Height:F1}) " +
                    $"full=({full.X:F1},{full.Y:F1},{full.Width:F1},{full.Height:F1})";
        }
        result.ComparedElements++;

        int n = Math.Min(incremental.Children.Count, full.Children.Count);
        for (int i = 0; i < n; i++)
            diffs += CompareTrees(incremental.Children[i], full.Children[i],
                path + "/" + i, result);
        if (incremental.Children.Count != full.Children.Count)
        {
            diffs++;
            if (result.FirstDifference == null)
                result.FirstDifference =
                    $"{path}: child count inc={incremental.Children.Count} " +
                    $"full={full.Children.Count}";
        }
        return diffs;
    }

    private static string Trunc(string s) =>
        s.Length <= 24 ? s : s[..24] + "\u2026";

    private static bool HasFloats(LayoutBox root) =>
        root.Descendants().Any(b => b.IsFloated);

    /// <summary>Every float ends inside a table cell or top-level block that
    /// nothing changed in.</summary>
    private static bool FloatsStayContained(LayoutBox root, LayoutBox bodyBox) =>
        root.Descendants().Where(b => b.IsFloated).All(floated =>
        {
            for (var block = floated.Parent; block != null && block != bodyBox; block = block.Parent)
            {
                if (block.Element != null &&
                    (block.BoxType == BoxType.TableCell || block.Parent == bodyBox) &&
                    !LayoutInvalidation.IsSubtreeDirty(block.Element) &&
                    floated.BorderRect.Bottom <= block.BorderRect.Bottom + 0.5f)
                    return true;
            }
            return false;
        });

    private static bool IsFloatStyle(DomElement element) =>
        element.Style is { } style && style.Float != FloatValue.None;

    private static bool HasGeneratedStyle(DomElement element) =>
        element.Style is { } style &&
        (style.GeneratedBefore != null || style.GeneratedAfter != null ||
         style.CounterReset != null || style.CounterIncrement != null);

    private static void DirtyDependentSiblings(DomDocument document, DomElement body)
    {
        var changed = body.ElementDescendants()
            .Where(e => LayoutInvalidation.GetDirty(e) == LayoutDirtyKind.Self &&
                        StyleResolver.CanAffectSiblings(e, document))
            .ToList();
        foreach (var element in changed)
        {
            if (element.Parent is not DomElement parent) continue;
            foreach (var sibling in parent.ElementChildren()
                         .SkipWhile(child => child != element).Skip(1))
                LayoutInvalidation.MarkSelfDirty(sibling);
        }
    }

    // ── style pass ─────────────────────────────────────────────────────

    /// <returns>Whether a restyled element may now float.</returns>
    private static bool RestyleDirty(
        DomDocument document, DomElement body, float viewportWidth)
    {
        // A dirty body feeds everything, so one document resolve covers all of it.
        bool resolvedAll = LayoutInvalidation.GetDirty(body) == LayoutDirtyKind.Self;
        if (resolvedAll)
            StyleResolver.Resolve(document, viewportWidth);

        // Resolving an element also resolves its subtree; don't repeat that.
        var covered = new HashSet<DomElement>();
        foreach (var element in body.ElementDescendants())
        {
            bool inherited = element.Parent is DomElement parent && covered.Contains(parent);
            bool dirty = LayoutInvalidation.GetDirty(element) == LayoutDirtyKind.Self;
            if (dirty && !inherited && !resolvedAll)
            {
                // No author-rule cache yet: resolve the whole document once.
                if (!StyleResolver.TryResolveElement(element, document, viewportWidth))
                {
                    StyleResolver.Resolve(document, viewportWidth);
                    resolvedAll = true;
                }
                LayoutInvalidation.RestyledElements++;
            }

            if (!dirty && !inherited)
                continue;

            // Inherited properties may have changed, so the box pass must not
            // adopt anything below a restyled element.
            covered.Add(element);
            if (!dirty)
                LayoutInvalidation.MarkSelfDirty(element);
        }

        // A subtree resolve leaves generated content and counters unfilled.
        if (!resolvedAll && covered.Any(HasGeneratedStyle))
        {
            StyleResolver.Resolve(document, viewportWidth);
            resolvedAll = true;
        }

        return resolvedAll || covered.Any(IsFloatStyle);
    }
}
