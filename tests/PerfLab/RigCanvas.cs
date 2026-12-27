// RigCanvas — headless BrowserCanvas subclass whose fast paths mirror the
// REAL WinForms canvas semantics (BrowserCanvas.TryMoveWithoutReflow,
// ReflowDocument, TryApplyCompositedLayerUpdates), so PerfLab measures the
// same work the shell does per tick instead of the stub's constant-false
// fallbacks. Rendering hooks delegate to the owning PageRig.
using Retro96;
using Retro96.Drawing;
using Retro96.Engine.Css;
using Retro96.Engine.Dom;
using Retro96.Engine.Js;
using Retro96.Engine.Layout;
using Retro96.Engine.Render;

namespace PerfLab;

public sealed class RigCanvas : BrowserCanvas
{
    private readonly PageRig _rig;
    public int MovesWithoutReflow;
    public int Reflows;
    public int Rerenders;
    public int CompositedUpdates;
    public int PaintOnlyStyleUpdates;

    public RigCanvas(PageRig rig) => _rig = rig;

    public LayoutBox? RigRootBox
    {
        get => RootBox;
        set => RootBox = value;
    }

    public DomDocument? RigDocument { get; set; }

    /// <summary>BrowserCanvas.TryMoveWithoutReflow, same conditions: shift
    /// the box tree, keep the scroll size stable, invalidate old+new areas.
    /// With the compositor on, the move is recorded for layer promotion and
    /// only the layer/tiles under the two bounds are touched.</summary>
    public override bool TryMoveWithoutReflow(DomElement element, LayoutBox box, float dx, float dy)
    {
        var root = RootBox;
        if (root == null || RigDocument == null ||
            !ReferenceEquals(element.OwnerDocument(), RigDocument))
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

        var content = _rig.GetDocumentContentSize();
        if (Math.Max(before.Right, after.Right) >= content.Width - 1f ||
            Math.Max(before.Bottom, after.Bottom) >= content.Height - 1f)
            return false;

        LayoutEngine.OffsetBoxTree(box, dx, dy);

        before.Inflate(8f, 8f);
        after.Inflate(8f, 8f);
        _rig.NoteMoved(element, new[] { before, after });
        MovesWithoutReflow++;
        return true;
    }

    public override void ReflowDocument()
    {
        Reflows++;
        _rig.RequestReflow();
    }

    public override void RequestRepaint(DomDocument document, IReadOnlyList<DomElement> elements) =>
        RequestRerender();

    public override void RequestRerender()
    {
        Rerenders++;
        _rig.RequestRepaint();
    }

    public override void NotePaintOnlyStyleUpdate(DomElement element)
    {
        PaintOnlyStyleUpdates++;
        _rig.NoteRestyled(element);
    }

    public override bool TryApplyCompositedLayerUpdates(
        DomDocument document,
        IReadOnlyList<KeyValuePair<DomElement, DocumentBindingsState.CompositedStyleUpdate>> updates)
    {
        if (base.TryApplyCompositedLayerUpdates(document, updates))
        {
            CompositedUpdates += updates.Count;
            foreach (var (element, _) in updates)
                _rig.NoteMoved(element, null);
            return true;
        }
        return false;
    }
}
