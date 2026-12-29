using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Retro96.Engine.Css;
using Retro96.Engine.Layout;
using Retro96.Engine.Network;

namespace Retro96.Engine.Dom;

public enum NodeType { Document, Element, Text, Comment, Doctype }

/// <summary>
/// Base node in the DOM tree.  Tree mutation helpers keep Parent in sync
/// and refuse cycles (a cyclic tree would hang every Descendants() walk).
/// </summary>
public abstract class DomNode
{
    /// <summary>Cached script-side wrapper (ElementWrapper and friends) —
    /// the Blink-style 1:1 wrapper cache. Stored ON the node so every
    /// lookup path (getElementById, document.all[…], parentNode, el.style,
    /// collections) returns the exact same JsObject in O(1), across
    /// bindings-state replacements. Cleared never — a node keeps its
    /// wrapper identity for life, exactly like a real browser's JS wrapper
    /// (the DOM node keeps the wrapper alive and vice versa; they die
    /// together).</summary>
    internal object? ScriptWrapper;

    public NodeType      NodeType { get; protected init; }
    public DomNode?      Parent   { get; set; }
    public List<DomNode> Children { get; } = [];

    public DomNode? FirstChild => Children.Count > 0 ? Children[0]  : null;
    public DomNode? LastChild  => Children.Count > 0 ? Children[^1] : null;

    public DomNode? NextSibling
    {
        get
        {
            if (Parent == null) return null;
            int idx = Parent.Children.IndexOf(this);
            if (idx < 0 || idx >= Parent.Children.Count - 1) return null;
            return Parent.Children[idx + 1];
        }
    }

    public DomNode? PreviousSibling
    {
        get
        {
            if (Parent == null) return null;
            int idx = Parent.Children.IndexOf(this);
            if (idx <= 0) return null;
            return Parent.Children[idx - 1];
        }
    }

    public void AppendChild(DomNode child)
    {
        if (child == null) return;
        // DOM1: inserting a fragment moves its children, never the fragment.
        if (child is DomElement { TagName: DomElement.FragmentTagName })
        {
            foreach (var node in child.Children.ToArray())
                AppendChild(node);
            return;
        }
        if (WouldCreateCycle(child)) return;
        var oldDocument = child.OwnerDocument();
        var newDocument = OwnerDocument();
        bool affectsStyles = AffectsStyleRules(child, this);
        if (child.Parent != null)
            child.Parent.Children.Remove(child);
        child.Parent = this;
        Children.Add(child);
        LayoutInvalidation.MarkStructureDirty(this);
        // structure revision: the id/name index rebuilds lazily on the
        // next indexed lookup (removals cannot update it incrementally
        // without a subtree walk, so they mark the index dirty instead).
        // Text and comments are never indexed.
        if (child is DomElement)
        {
            oldDocument?.MarkStructureChanged();
            if (!ReferenceEquals(oldDocument, newDocument))
                newDocument?.MarkStructureChanged();
        }
        if (affectsStyles)
        {
            oldDocument?.MarkStyleRulesChanged();
            if (!ReferenceEquals(oldDocument, newDocument))
                newDocument?.MarkStyleRulesChanged();
        }
    }

    public void InsertBefore(DomNode newNode, DomNode? referenceNode)
    {
        if (newNode == null) return;
        if (newNode is DomElement { TagName: DomElement.FragmentTagName })
        {
            foreach (var node in newNode.Children.ToArray())
                InsertBefore(node, referenceNode);
            return;
        }
        if (referenceNode == null)
        {
            AppendChild(newNode);
            return;
        }
        if (WouldCreateCycle(newNode)) return;

        int idx = Children.IndexOf(referenceNode);
        if (idx < 0)
        {
            AppendChild(newNode);
            return;
        }

        var oldDocument = newNode.OwnerDocument();
        var newDocument = OwnerDocument();
        bool affectsStyles = AffectsStyleRules(newNode, this);
        if (newNode.Parent != null)
            newNode.Parent.Children.Remove(newNode);

        newNode.Parent = this;
        Children.Insert(idx, newNode);
        LayoutInvalidation.MarkStructureDirty(this);
        if (newNode is DomElement)
        {
            oldDocument?.MarkStructureChanged();
            if (!ReferenceEquals(oldDocument, newDocument))
                newDocument?.MarkStructureChanged();
        }
        if (affectsStyles)
        {
            oldDocument?.MarkStyleRulesChanged();
            if (!ReferenceEquals(oldDocument, newDocument))
                newDocument?.MarkStyleRulesChanged();
        }
    }

    private static bool AffectsStyleRules(DomNode node, DomNode targetParent)
    {
        if (targetParent is DomElement { TagName: "style" })
            return true;
        if (node.Parent is DomElement { TagName: "style" })
            return true;
        return node.ElementDescendants().Any(e => e.TagName == "style");
    }

    /// <summary>
    /// True when appending <paramref name="node"/> to this one would create
    /// a cycle: node is this, or an ancestor of it.  JS DOM code can attempt
    /// exactly that (node.appendChild(node.parentNode)); a cyclic tree would
    /// make Descendants()/layout loop forever, so the mutators refuse it.
    /// </summary>
    private bool WouldCreateCycle(DomNode node)
    {
        if (node == this) return true;
        for (var n = this; n != null; n = n.Parent)
            if (n == node) return true;
        return false;
    }

    public void RemoveChild(DomNode child)
    {
        if (child == null) return;
        var document = child.OwnerDocument();
        bool affectsStyles = AffectsStyleRules(child, this);
        if (Children.Remove(child))
        {
            child.Parent = null;
            LayoutInvalidation.MarkSelfDirty(child);
            LayoutInvalidation.MarkStructureDirty(this);
            if (child is DomElement)
                document?.MarkStructureChanged();
            if (affectsStyles)
                document?.MarkStyleRulesChanged();
        }
    }

    /// <summary>Walk the entire subtree (depth-first pre-order), including this node.</summary>
    public IEnumerable<DomNode> Descendants()
    {
        // An explicit stack: recursive iterators hand every node up through
        // each ancestor, and layout walks the whole document many times.
        var pending = new Stack<DomNode>();
        pending.Push(this);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            yield return node;
            for (int i = node.Children.Count - 1; i >= 0; i--)
                pending.Push(node.Children[i]);
        }
    }

    public IEnumerable<DomElement> ElementDescendants() => Descendants().OfType<DomElement>();

    /// <summary>Direct element children only.</summary>
    public IEnumerable<DomElement> ElementChildren() => Children.OfType<DomElement>();

    /// <summary>Find the owning document by walking up the tree.</summary>
    public DomDocument? OwnerDocument()
    {
        var node = this as DomNode;
        while (node != null)
        {
            if (node is DomDocument doc) return doc;
            node = node.Parent;
        }
        return null;
    }

    // CSS selector queries (first match / all matches over strict descendants).
    public DomElement? QuerySelector(string selector)
    {
        var selectors = CssSelector.ParseSelector(selector);
        if (selectors.Count == 0) return null;
        return Descendants().Skip(1).OfType<DomElement>()
            .FirstOrDefault(e => selectors.Any(s => s.Matches(e)));
    }

    public IEnumerable<DomElement> QuerySelectorAll(string selector)
    {
        var selectors = CssSelector.ParseSelector(selector);
        if (selectors.Count == 0) return Enumerable.Empty<DomElement>();
        return Descendants().Skip(1).OfType<DomElement>()
            .Where(e => selectors.Any(s => s.Matches(e)));
    }
}

/// <summary>
/// The document node.  Carries document-wide state that the 1996-1999 engine must
/// track: title, base URL/target, charset, body colour attributes, base font
/// size (BASEFONT), visited-link set and the cookie store.
/// </summary>
public class DomDocument : DomNode
{
    public long StyleRulesRevision { get; private set; }

    internal void MarkStyleRulesChanged() => StyleRulesRevision++;

    // ── blendTrans/revealTrans runtime state (IE4/5) ────────────────
    // A transition runs from the moment the element becomes visible;
    // progress advances with the shell's repaint clock. Entries are
    // (startTimestamp ms, durationMs); elapsed >= duration -> done.
    // RevealTrans uses the same alpha fade (documented approximation).
    internal readonly Dictionary<DomElement, (double StartMs, double DurationMs)>
        ActiveTransitions = new();
    internal double TransitionClockMs { get; set; }

    /// <summary>Advances the transition clock (the shell's repaint timer
    /// calls this); prunes finished transitions so the final state paints
    /// normally forever after.</summary>
    public void TickTransitions(double deltaMs)
    {
        TransitionClockMs += deltaMs;
        // Finished transitions are MARKED (duration 0), not removed: the
        // renderer must see them as done — a re-created entry would restart
        // the fade on every paint.
        foreach (var key in ActiveTransitions.Keys.ToList())
        {
            var slot = ActiveTransitions[key];
            if (TransitionClockMs - slot.StartMs >= slot.DurationMs)
                ActiveTransitions[key] = (slot.StartMs, 0);
        }
    }

    // ── structure revision & id/name index (Blink-style) ─────────────
    // Every tree mutation (AppendChild/InsertBefore/RemoveChild and
    // id/name attribute writes through the JS bindings) bumps the
    // revision. The id/name index is rebuilt lazily on the next indexed
    // lookup — O(doc) once per mutation batch, then O(1) per lookup, so
    // getElementById and document.all["name"] in loops never walk the
    // tree. Removing a subtree cannot update the maps incrementally, so
    // removals (and inserts whose order cannot be pinned) mark the index
    // dirty; id/name RENAMES of already-indexed elements update the maps
    // in place (order preserved).
    internal long StructureRevision { get; private set; }

    internal void MarkStructureChanged() => StructureRevision++;

    private long _baseFontRevision = -1;
    private bool _hasBaseFont;

    // Cached because single-element style resolution asks once per element.
    internal bool HasBaseFontElement
    {
        get
        {
            if (_baseFontRevision != StructureRevision)
            {
                _hasBaseFont = ElementDescendants().Any(e => e.TagName == "basefont");
                _baseFontRevision = StructureRevision;
            }
            return _hasBaseFont;
        }
    }

    internal sealed class IdNameIndex
    {
        /// <summary>lowercased id → elements in document order.</summary>
        public readonly Dictionary<string, List<DomElement>> ById = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>lowercased name → elements in document order.</summary>
        public readonly Dictionary<string, List<DomElement>> ByName = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Document order of each indexed element (for merging
        /// id+name candidates in the order a tree walk would return).</summary>
        public readonly Dictionary<DomElement, int> Order = new();
    }

    internal IdNameIndex? _idIndex;
    internal long _idIndexRevision = -1;

    /// <summary>The live id/name index, rebuilt when the structure
    /// revision moved since the last build.</summary>
    internal IdNameIndex IdIndex()
    {
        if (_idIndex != null && _idIndexRevision == StructureRevision)
            return _idIndex;
        var index = new IdNameIndex();
        int order = 0;
        foreach (var el in ElementDescendants())
        {
            string? id = el.GetAttr("id");
            string? name = el.GetAttr("name");
            if (id == null && name == null) continue;
            index.Order[el] = order++;
            if (id != null)
            {
                (index.ById.TryGetValue(id.ToLowerInvariant(), out var list)
                    ? list : index.ById[id.ToLowerInvariant()] = new()).Add(el);
            }
            if (name != null)
            {
                (index.ByName.TryGetValue(name.ToLowerInvariant(), out var list)
                    ? list : index.ByName[name.ToLowerInvariant()] = new()).Add(el);
            }
        }
        _idIndex = index;
        _idIndexRevision = StructureRevision;
        return index;
    }

    /// <summary>First element whose id matches EXACTLY, else the first in
    /// document order matching case-insensitively (the legacy forgiving
    /// fallback era pages relied on).</summary>
    public DomElement? GetElementByIdFast(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var index = IdIndex();
        if (!index.ById.TryGetValue(id.ToLowerInvariant(), out var list))
            return null;
        foreach (var el in list)
            if (string.Equals(el.GetAttr("id"), id, StringComparison.Ordinal))
                return el;
        return list.Count > 0 ? list[0] : null;   // CI fallback, doc order
    }

    /// <summary>First element in DOCUMENT ORDER whose id OR name matches
    /// the key case-insensitively — the document.all[…]/namedItem lookup
    /// order. Elements matching both keys are returned once.</summary>
    public DomElement? FirstByNameOrId(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var index = IdIndex();
        DomElement? best = null;
        int bestOrder = int.MaxValue;
        if (index.ById.TryGetValue(key.ToLowerInvariant(), out var byId))
            foreach (var el in byId)
            {
                int o = index.Order.TryGetValue(el, out int v) ? v : int.MaxValue;
                if (o < bestOrder) { bestOrder = o; best = el; }
            }
        if (index.ByName.TryGetValue(key.ToLowerInvariant(), out var byName))
            foreach (var el in byName)
            {
                int o = index.Order.TryGetValue(el, out int v) ? v : int.MaxValue;
                if (o < bestOrder) { bestOrder = o; best = el; }
            }
        return best;
    }

    public string       Title        { get; set; } = "";
    public ParsedUrl?   BaseUrl      { get; set; }
    // Where the document was loaded from; unlike BaseUrl, <base> cannot move it.
    public ParsedUrl?   DocumentUrl  { get; init; }
    public float        TextSizeScale { get; set; } = 1f;
    public string       BaseTarget   { get; set; } = "";
    public string       Charset      { get; set; } = "iso-8859-1";
    public string       QuirksMode   { get; set; } = "html32";

    /// <summary>Quirks mode as current browsers define it, which differs from
    /// <see cref="QuirksMode"/>. No DOCTYPE means quirks.</summary>
    public bool         UsesModernQuirks { get; set; } = true;
    public bool         AuthorStylesDisabled { get; set; }
    public string       MediaType    { get; set; } = "screen";
    public IReadOnlyList<CssFontFaceRule> FontFaceRules { get; internal set; } =
        Array.Empty<CssFontFaceRule>();
    public IReadOnlyList<CssPageRule> PageRules { get; internal set; } =
        Array.Empty<CssPageRule>();

    /// <summary>True when the shell executes inline scripts for this
    /// document — gates &lt;noscript&gt; visibility (hidden with JS on,
    /// visible with JS off) in the style resolver.</summary>
    public bool ScriptingEnabled { get; set; }

    // Dynamic CSS interaction state. BrowserCanvas updates these references
    // as the pointer/focus/press state changes; selectors walk ancestors so
    // a:hover also matches when a descendant span/text node is under the
    // pointer.
    public DomElement? HoveredElement { get; set; }
    public DomElement? ActiveElement { get; set; }
    public DomElement? FocusedElement { get; set; }

    /// <summary>IE5 setCapture target: all mouse events route here until
    /// releaseCapture. Null when no capture is active.</summary>
    public DomElement? MouseCaptureElement { get; set; }

    /// <summary>
    /// Set by HtmlParser.Parse just before it returns.  While false (the
    /// parse is still streaming), document.write output is handed back to
    /// the parser callback for stream splicing.  Once true, document.write
    /// from event handlers or timers REPLACES the live document — the
    /// period browsers' implicit document.open() semantics.
    /// </summary>
    public bool ParseComplete { get; set; }

    // <body text= link= vlink= alink= bgcolor= background=...>
    public string BodyTextColor { get; set; } = "#000000";
    public string BodyLinkColor { get; set; } = "#0000ee";
    public string BodyVLinkColor { get; set; } = "#551a8b";
    public string BodyALinkColor { get; set; } = "#ff0000";
    public string? BodyBackground { get; set; }

    // <basefont size=N> — document-wide base for relative <font size=+n>.
    public int BaseFontSize { get; set; } = 3;

    // Session-visited URLs (absolute), copied in by the browser shell.
    public HashSet<string> VisitedUrls { get; } = new(StringComparer.OrdinalIgnoreCase);

    public CookieStore Cookies { get; }

    // META refresh: "N;url=..." pending navigation, consumed by the shell.
    public string? MetaRefresh { get; set; }

    // Live (lazily evaluated) DOM-0 collections.
    public IEnumerable<DomElement> Forms =>
        ElementDescendants().Where(e => e.TagName == "form");
    public IEnumerable<DomElement> Images =>
        ElementDescendants().Where(e => e.TagName == "img");
    public IEnumerable<DomElement> Links =>
        ElementDescendants().Where(e =>
            (e.TagName == "a" && e.HasAttr("href")) ||
            (e.TagName == "area" && e.HasAttr("href")));
    public IEnumerable<DomElement> Anchors =>
        ElementDescendants().Where(e => e.TagName == "a" && e.HasAttr("name"));

    public DomDocument(CookieStore cookies)
    {
        NodeType = NodeType.Document;
        Cookies = cookies;
    }
}

public class DomElement : DomNode
{
    public const string FragmentTagName = "#document-fragment";

    public string TagName { get; }
    public Dictionary<string, string> Attrs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Blink-style style-dirty marker: set by script style writes
    /// (el.style.*, cssText, className) instead of recalculating styles or
    /// layout synchronously per write. Layout-metric reads (offsetWidth,
    /// clientWidth, …) and the paint path resolve styles/layout through the
    /// existing EnsureLayoutForDomRead / script-completion flush; a plain
    /// repaint reads whatever the last reflow produced. Purely advisory —
    /// the resolve always recomputes correctly whether or not the flag is
    /// consulted.</summary>
    public bool NeedsStyleRecalc { get; internal set; }

    // Populated by the style resolver.
    public ComputedStyle? Style { get; set; }
    // Populated by the layout engine.
    public LayoutBox?    Box   { get; set; }
    // Canonical DomElement → LayoutBox reference (Task 9 wiring): the
    // element's PRINCIPAL box, reassigned on every BuildLayoutTree pass and
    // cleared for elements that no longer generate one. `Box` above is the
    // legacy public slot DomBindings reads today; the layout engine keeps
    // the two in sync until the bindings migrate to this property.
    public LayoutBox?    LayoutBox { get; internal set; }
    public bool IsCompositedLayer { get; set; }
    // Inline event handlers ("onclick" -> source), set by the HTML parser.
    public Dictionary<string, string> EventHandlers { get; } = [];

    /// <summary>
    /// Era "form owner" association: when a page opens &lt;form&gt; between
    /// &lt;table&gt; and &lt;tr&gt; (the 1996 search-box idiom), the parser
    /// foster-parents the form out of the table, so controls inside the
    /// cells are NOT tree-descendants of the form.  Period browsers keep
    /// the "form element pointer" so those controls still belong to the
    /// form; this field mirrors that, and FormSubmitter / DomBindings
    /// honour it.  Null for controls that really sit inside a form (or
    /// in no form at all).
    /// </summary>
    public DomElement? FormOwner { get; set; }

    public DomElement(string tagName)
    {
        TagName = tagName.ToLowerInvariant();
        NodeType = NodeType.Element;
    }

    public string? GetAttr(string name) =>
        Attrs.TryGetValue(name, out var value) ? value : null;

    public bool HasAttr(string name) => Attrs.ContainsKey(name);

    /// <summary>&lt;img&gt;, or the &lt;input type=image&gt; that sizes and loads like one.</summary>
    public bool IsImage() =>
        TagName == "img" || TagName == "input" &&
        GetAttrOrDefault("type", "text").Trim().Equals("image", StringComparison.OrdinalIgnoreCase);

    public string GetAttrOrDefault(string name, string def)
    {
        var value = GetAttr(name);
        return value ?? def;
    }

    public int GetAttrInt(string name, int def)
    {
        var value = GetAttr(name);
        if (value != null && int.TryParse(value.Trim(), out int result))
            return result;
        return def;
    }

    /// <summary>Set or remove a boolean-ish attribute.</summary>
    public void SetAttr(string name, string? value)
    {
        string? previous = GetAttr(name);
        if (string.Equals(previous, value, StringComparison.Ordinal))
            return;
        bool wasIndexed = string.Equals(name, "id", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(name, "name", StringComparison.OrdinalIgnoreCase);
        string? previousKey = null;
        if (wasIndexed)
            previousKey = previous?.ToLowerInvariant();
        if (value == null) Attrs.Remove(name);
        else Attrs[name] = value;
        if (wasIndexed)
        {
            // keep a built id/name index incrementally correct: re-key the
            // element in place when it was already indexed, dirty the index
            // when its document order cannot be pinned cheaply
            var doc = OwnerDocument();
            if (doc != null)
            {
                var index = doc._idIndex;
                if (index != null && doc._idIndexRevision == doc.StructureRevision &&
                    index.Order.ContainsKey(this) && previousKey != null)
                {
                    if (index.ById.TryGetValue(previousKey, out var ids))
                        ids.Remove(this);
                    if (index.ByName.TryGetValue(previousKey, out var names))
                        names.Remove(this);
                    if (value != null)   // rename; a removal just drops the entries
                    {
                        string newKey = value.ToLowerInvariant();
                        if (name.Equals("id", StringComparison.OrdinalIgnoreCase))
                            (index.ById.TryGetValue(newKey, out var l) ? l : index.ById[newKey] = new()).Add(this);
                        else
                            (index.ByName.TryGetValue(newKey, out var l2) ? l2 : index.ByName[newKey] = new()).Add(this);
                    }
                }
                else
                {
                    doc.MarkStructureChanged();
                }
            }
        }
        if ((TagName == "style" &&
             name.Equals("media", StringComparison.OrdinalIgnoreCase)) ||
            (TagName == "basefont" &&
             name.Equals("size", StringComparison.OrdinalIgnoreCase)))
            OwnerDocument()?.MarkStyleRulesChanged();

        // Every attribute write can affect presentation (style/class change
        // computed style; width/height/src/align change box geometry), so the
        // element needs a restyle and its box re-laid-out.  Marked here, in
        // the single attribute mutator, so setAttribute, the routed property
        // writes, the VBScript bridge and the parser all land in one place.
        LayoutInvalidation.MarkSelfDirty(this);
    }

    /// <summary>
    /// Concatenated text of all Text descendants.  Non-rendering subtrees
    /// (style/script/noscript/xml/comment/noembed/nolayer/server) are skipped
    /// ENTIRELY — the old walker only skipped the element node itself and
    /// still picked up its Text children, so script, stylesheet, and data-island
    /// SOURCE leaked into every InnerText read.
    /// </summary>
    public string InnerText
    {
        get
        {
            var sb = new StringBuilder();
            AppendInnerTextFrom(this, sb);
            return sb.ToString();
        }
    }

    private static void AppendInnerTextFrom(DomNode node, StringBuilder sb)
    {
        foreach (var child in node.Children)
        {
            switch (child)
            {
                case DomText textNode:
                    sb.Append(textNode.Data);
                    break;
                case DomElement elem:
                    if (elem.TagName is not ("style" or "script" or "noscript" or
                        "xml" or "comment" or "noembed" or "nolayer" or "server"))
                        AppendInnerTextFrom(elem, sb);
                    break;
            }
        }
    }
}

public class DomText : DomNode
{
    // Set by the style resolver when a <basefont> earlier in the same parent
    // changed the size; otherwise this text uses its parent's style.
    public ComputedStyle? BaseFontStyle { get; set; }

    private string _data = "";
    public string Data
    {
        get => _data;
        set
        {
            string normalized = value ?? "";
            if (_data == normalized)
                return;
            _data = normalized;
            if (Parent is DomElement { TagName: "style" } style)
                style.OwnerDocument()?.MarkStyleRulesChanged();
            else if (Parent != null)
                LayoutInvalidation.MarkSelfDirty(this);
        }
    }

    public DomText()
    {
        NodeType = NodeType.Text;
    }

    public DomText(string data) : this()
    {
        _data = data ?? "";
    }
}

public class DomComment : DomNode
{
    public string Text { get; }

    public DomComment(string text)
    {
        Text = text ?? "";
        NodeType = NodeType.Comment;
    }
}

public class DomDoctype : DomNode
{
    public string RawText { get; }

    public DomDoctype(string rawText)
    {
        RawText = rawText ?? "";
        NodeType = NodeType.Doctype;
    }
}
