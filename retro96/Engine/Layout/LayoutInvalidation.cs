using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;

namespace Retro96.Engine.Layout;

/// <summary>
/// Incremental layout support: per-node dirty bits, the layout-input key
/// that gates box reuse, and the document-level invalidation hub.  Mutations
/// mark things dirty where they happen (the DOM primitives are the single
/// choke point every script binding, the VBScript bridge and the shell go
/// through); the layout pass decides, per box, whether the existing box can
/// be kept because its inputs did not change.  The design follows Blink's
/// LayoutNG idea — layout inputs are one explicit value compared in one
/// place — adapted to this engine's mutable box tree instead of an
/// immutable fragment tree.
/// </summary>
public enum LayoutDirtyKind : byte
{
    Clean = 0,
    /// <summary>This node's own style or content changed (needs restyle, and
    /// its box must be re-laid-out if the style affects geometry).</summary>
    Self = 1,
    /// <summary>A descendant is dirty (or was inserted/removed); this node's
    /// own box geometry must be recomputed, but its clean children may be
    /// reused.</summary>
    Descendants = 2
}

/// <summary>
/// The inputs a box subtree's internal layout depends on: the containing
/// (content) width it was sized against and the containing height its
/// percentages resolve against.  A clean element whose recorded inputs match
/// the new ones yields an identical internal layout, so its existing box
/// subtree is valid and is kept (translated when it moves, never re-laid).
/// This is the one explicit cache key, compared in one place
/// (<see cref="Matches"/>) — no scattered "force layout" conditions.
/// Position (X/Y) is deliberately NOT an input: moving a clean subtree is a
/// translation, not a re-layout.
/// </summary>
public readonly struct ChildLayoutInputs
{
    public readonly float ContainingWidth;
    public readonly float ContainingHeight;

    public ChildLayoutInputs(float containingWidth, float containingHeight)
    {
        ContainingWidth = containingWidth;
        ContainingHeight = containingHeight;
    }

    public bool Matches(ChildLayoutInputs other) =>
        Math.Abs(ContainingWidth - other.ContainingWidth) <= 0.01f &&
        Math.Abs(ContainingHeight - other.ContainingHeight) <= 0.01f;
}

/// <summary>Per-element table metrics cached between passes so auto-column
/// sizing can skip re-measuring clean cells.</summary>
public readonly struct CellMetrics
{
    public readonly float MinWidth;
    public readonly float PrefWidth;
    public readonly float OuterWidth;
    public readonly float RowHeight;
    public readonly float ValignShift;

    public CellMetrics(float min, float pref, float outerWidth,
        float rowHeight, float valignShift)
    {
        MinWidth = min;
        PrefWidth = pref;
        OuterWidth = outerWidth;
        RowHeight = rowHeight;
        ValignShift = valignShift;
    }
}

/// <summary>Outcome of one RETRO96_LAYOUT_VERIFY comparison pass.</summary>
public sealed class LayoutVerificationResult
{
    public bool Success { get; set; }
    public string? FirstDifference { get; set; }
    public int ComparedElements { get; set; }
    public int ComparedTextRuns { get; set; }
}

public static class LayoutInvalidation
{
    /// <summary>Per-node dirty state (elements AND text nodes), kept on the
    /// node itself so every mutation site records dirtiness without a
    /// central registry.  StrongBox keeps the CWT entry mutable.  The
    /// invariant: a node carries Descendants iff something strictly below
    /// it is dirty, so "subtree dirty" is exactly GetDirty(node) != Clean —
    /// no subtree walk needed at reuse time.</summary>
    private static readonly ConditionalWeakTable<DomNode, StrongBox<LayoutDirtyKind>> Dirty =
        new();

    private sealed class ElementState
    {
        public ChildLayoutInputs? Inputs;
        public LayoutBox? LaidBox;       // the box object the inputs describe
        public CellMetrics Metrics;
    }

    /// <summary>CWT-friendly holder whose value exists from the first
    /// GetOrCreateValue call (a raw StrongBox starts with a null Value, and
    /// readers like NoteLaidOut dereference it).</summary>
    private sealed class ElementStateBox
    {
        public ElementState Value { get; } = new();
    }

    private static readonly ConditionalWeakTable<DomElement, ElementStateBox>
        ElementStates = new();

    private sealed class DocumentState
    {
        public bool AnyDirty;
        public float LastViewportWidth = -1f;
        public float LastViewportHeight = -1f;
        public long LastStyleRulesRevision = -1;
    }

    private static readonly ConditionalWeakTable<DomDocument, DocumentState> Documents =
        new();

    /// <summary>True while an incremental pass runs: layout helpers consult
    /// the reuse caches only under this flag, so full rebuilds behave
    /// exactly as before (fresh boxes never match the recorded box).</summary>
    [ThreadStatic]
    internal static bool ReuseActive;

    /// <summary>Rectangles the last incremental pass changed (union of old
    /// and new bounds for moved or re-laid boxes).  The canvas consumes them
    /// for tile invalidation.</summary>
    public static readonly List<RectangleF> PendingPaintRects = new();

    // ── counters (test harness + fixture instrumentation) ──
    public static int RestyledElements;
    public static int LaidOutBoxes;
    public static int ReusedBoxes;
    public static int FullLayouts;
    public static int IncrementalPasses;
    public static int FallbackFullRelayouts;

    /// <summary>First difference found by the most recent verification pass
    /// (RETRO96_LAYOUT_VERIFY=1); null when no pass has run.</summary>
    public static LayoutVerificationResult? LastVerification;

    public static void ResetCounters()
    {
        RestyledElements = 0;
        LaidOutBoxes = 0;
        ReusedBoxes = 0;
        FullLayouts = 0;
        IncrementalPasses = 0;
        FallbackFullRelayouts = 0;
    }

    /// <summary>Incremental layout is ON by default (opt out with
    /// RETRO96_INCREMENTAL_LAYOUT=0).  Verified equivalent to the full
    /// rebuild: geometry-parity tests compare every box against a full
    /// rebuild, RETRO96_LAYOUT_VERIFY cross-checks every pass, and the full
    /// test suites produce identical results in both modes.  Anything the
    /// incremental pass cannot handle conservatively still falls back to a
    /// full rebuild internally.</summary>
    public static bool Enabled =>
        Environment.GetEnvironmentVariable("RETRO96_INCREMENTAL_LAYOUT") != "0";

    public static bool VerificationEnabled =>
        Environment.GetEnvironmentVariable("RETRO96_LAYOUT_VERIFY") == "1";

    private static DocumentState StateOf(DomDocument document) =>
        Documents.GetOrCreateValue(document);

    private static ElementStateBox StateBoxOf(DomElement element) =>
        ElementStates.GetOrCreateValue(element);

    // ── dirty bits ─────────────────────────────────────────────────────

    public static LayoutDirtyKind GetDirty(DomNode node) =>
        Dirty.TryGetValue(node, out var box) ? box.Value : LayoutDirtyKind.Clean;

    /// <summary>The complete reuse test: the node itself or anything below
    /// it changed.  Relies on the ancestor-propagation invariant above.</summary>
    public static bool IsSubtreeDirty(DomNode node) => GetDirty(node) != LayoutDirtyKind.Clean;

    /// <summary>Mark the node itself dirty (style/content change).  Text
    /// nodes use this from the Data setter; their parent chain gets
    /// Descendants via propagation.</summary>
    public static void MarkSelfDirty(DomNode node)
    {
        Dirty.GetOrCreateValue(node).Value = LayoutDirtyKind.Self;
        if (node is DomElement element)
        {
            // Stale box/metric caches must never survive a content change.
            ForgetInputs(element);
        }
        PropagateToAncestors(node);
    }

    /// <summary>Mark a structural change at this node: its children list
    /// changed (insert/remove), so its box must be re-laid-out and rebuilt,
    /// but its own computed style did not.</summary>
    public static void MarkStructureDirty(DomNode node)
    {
        if (node is DomElement element)
        {
            Dirty.GetOrCreateValue(element).Value = LayoutDirtyKind.Self;
            ForgetInputs(element);
        }
        PropagateToAncestors(node);
    }

    /// <summary>Mark this element and its whole subtree dirty (zoom, font
    /// swap, stylesheet change): nothing may be reused below it.</summary>
    public static void MarkSubtreeDirty(DomElement element)
    {
        foreach (var node in element.Descendants())
        {
            Dirty.GetOrCreateValue(node).Value = LayoutDirtyKind.Self;
            if (node is DomElement descendant)
                ForgetInputs(descendant);
        }
        PropagateToAncestors(element);
    }

    // Containment (CSS containmen-inspired): a box whose size cannot depend
    // on its content stops the upward propagation — with both dimensions
    // authored AND the box positioned, no geometry above can change
    // (absolute descendants also resolve against it, so nothing escapes).
    private static bool ContainsOwnGeometry(DomElement element)
    {
        if (element.TagName is "body" or "html" or "td" or "th" or "tr" or
            "table" or "tbody" or "thead" or "tfoot" or "caption" or "col" or
            "colgroup" or "frameset" or "frame")
            return false;

        var style = element.Style;
        if (style == null || style.Position == PositionValue.Static)
            return false;

        bool widthFixed = style.Width.HasValue || style.WidthPercent.HasValue ||
                          element.HasAttr("width");
        bool heightFixed = style.Height.HasValue || element.HasAttr("height");
        return widthFixed && heightFixed;
    }

    private static void PropagateToAncestors(DomNode node)
    {
        var document = node.OwnerDocument();
        if (document != null)
            StateOf(document).AnyDirty = true;

        for (var parent = node.Parent; parent is DomElement ancestor; parent = parent.Parent)
        {
            if (ContainsOwnGeometry(ancestor))
                return;
            var box = Dirty.GetOrCreateValue(ancestor);
            if (box.Value == LayoutDirtyKind.Self)
                break;  // already as dirty as it gets; ancestors are covered
            box.Value = LayoutDirtyKind.Descendants;
            if (ancestor.TagName is "body" or "html")
                break;
        }
    }

    public static void ClearDirty(DomNode node)
    {
        if (Dirty.TryGetValue(node, out var box))
            box.Value = LayoutDirtyKind.Clean;
    }

    public static void ClearAllDirty(DomDocument document)
    {
        foreach (var node in document.Descendants())
            ClearDirty(node);
        StateOf(document).AnyDirty = false;
    }

    // ── layout inputs (the reuse cache key) ────────────────────────────

    /// <summary>The box a clean element can reuse: the exact box object
    /// recorded by the last completed layout pass.  Parent-box identity at
    /// the call site completes the key (same parent box ⇒ same content
    /// width ⇒ identical internal layout); the caller checks that.</summary>
    public static LayoutBox? ReuseBoxFor(DomElement element)
    {
        if (!ReuseActive || IsSubtreeDirty(element))
            return null;
        return StateBoxOf(element).Value.LaidBox;
    }

    /// <summary>Record the finished box of a completed layout pass so a
    /// later incremental pass can adopt it.  Called once per element from
    /// the pass-wide record walk (dirty elements included: their fresh
    /// boxes are the new reusable state).</summary>
    public static void NoteLaidOut(DomElement element, LayoutBox box)
    {
        StateBoxOf(element).Value.LaidBox = box;
    }

    /// <summary>Record the finished box of every element in the document —
    /// the reusable state the next incremental pass adopts from.  One walk
    /// after layout completes (full or incremental).</summary>
    public static void RecordLaidBoxes(DomDocument document)
    {
        foreach (var element in document.ElementDescendants())
        {
            var box = element.LayoutBox;
            if (box != null)
                NoteLaidOut(element, box);
        }
    }

    public static void ForgetInputs(DomElement element)
    {
        var state = StateBoxOf(element).Value;
        state.Inputs = null;
        state.LaidBox = null;
        state.Metrics = default;
    }

    // ── cell metric cache (auto table columns + row heights) ───────────

    public static CellMetrics? GetCellMetrics(DomElement cell)
    {
        if (!ReuseActive || IsSubtreeDirty(cell))
            return null;
        var metrics = StateBoxOf(cell).Value.Metrics;
        return metrics.MinWidth > 0f || metrics.PrefWidth > 0f
            ? metrics
            : null;
    }

    /// <summary>Merge metric fields into the cache (each measurement writes
    /// only its own field; the others keep their previously cached
    /// values).</summary>
    public static void SetCellMetrics(DomElement cell, in CellMetrics metrics)
    {
        var state = StateBoxOf(cell).Value;
        var old = state.Metrics;
        state.Metrics = new CellMetrics(
            metrics.MinWidth > 0f ? metrics.MinWidth : old.MinWidth,
            metrics.PrefWidth > 0f ? metrics.PrefWidth : old.PrefWidth,
            metrics.OuterWidth > 0f ? metrics.OuterWidth : old.OuterWidth,
            metrics.RowHeight > 0f ? metrics.RowHeight : old.RowHeight,
            metrics.ValignShift);
    }

    // ── document-level state ───────────────────────────────────────────

    /// <summary>True when any node in the document is dirty — the cheap
    /// "nothing changed" test EnsureLayoutForDomRead uses.</summary>
    public static bool IsDocumentDirty(DomDocument document) =>
        StateOf(document).AnyDirty;

    /// <summary>Record the environment the last pass (full or incremental)
    /// ran with; a change in either forces the next pass to be full.</summary>
    public static void NoteLayoutViewport(DomDocument document, float width, float height)
    {
        var state = StateOf(document);
        state.LastViewportWidth = width;
        state.LastViewportHeight = height;
        state.LastStyleRulesRevision = document.StyleRulesRevision;
    }

    public static bool IsViewportChanged(DomDocument document, float width, float height)
    {
        var state = StateOf(document);
        return Math.Abs(state.LastViewportWidth - width) > 0.01f ||
               Math.Abs(state.LastViewportHeight - height) > 0.01f;
    }

    public static bool IsStyleRulesChanged(DomDocument document) =>
        StateOf(document).LastStyleRulesRevision != document.StyleRulesRevision;

    /// <summary>After a full rebuild (fallback or first layout), nothing is
    /// dirty: everything was just laid out with current inputs.</summary>
    public static void NoteFullLayout(DomDocument document)
    {
        FullLayouts++;
        ClearAllDirty(document);
    }

    /// <summary>Full-layout variant that also records the pass environment
    /// (the next incremental pass compares against it).</summary>
    public static void NoteFullLayout(DomDocument document, float width, float height)
    {
        NoteLayoutViewport(document, width, height);
        NoteFullLayout(document);
    }

    // ── paint invalidation rects ───────────────────────────────────────

    public static void AddPaintRect(RectangleF rect)
    {
        if (PendingPaintRects.Count < 4096)
            PendingPaintRects.Add(rect);
    }

    /// <summary>Union of the old and new border rects of a moved/re-laid
    /// box, plus a coarse bleed for glyph overhang and list markers (same
    /// constant PaintDiff uses).</summary>
    public static void AddPaintRects(LayoutBox box, float oldX, float oldY)
    {
        var current = box.BorderRect;
        float left = Math.Min(oldX, current.X);
        float top = Math.Min(oldY, current.Y);
        AddPaintRect(new RectangleF(
            left, top,
            Math.Max(current.Right - left, 0f),
            Math.Max(current.Bottom - top, 0f)));
        var bled = current;
        bled.Inflate(48f, 48f);
        AddPaintRect(bled);
    }

    public static List<RectangleF> TakePaintRects()
    {
        var rects = new List<RectangleF>(PendingPaintRects);
        PendingPaintRects.Clear();
        return rects;
    }
}
