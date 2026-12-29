using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Retro96.Engine.Dom;
using Retro96.Engine.Network;
using Retro96.Engine.Js;

namespace Retro96.Engine.Html;

/// <summary>
/// Optional hook executed when an inline &lt;script&gt; element finishes
/// parsing.  Receives the document being built and the raw script source;
/// returns any HTML the script wrote via document.write(), which the parser
/// splices into the token stream immediately after the script — the
/// period-accurate merged-stream behaviour.
/// Return an empty string when nothing was written.
/// </summary>
public delegate string InlineScriptExecutor(DomDocument document, string scriptSource, bool isVbScript);
public delegate string? ExternalScriptLoader(DomDocument document, string sourceUrl);

/// <summary>
/// HTML 3.2/4.01-era tag-soup parser.  Builds a DOM from a token stream while
/// recovering from everything a real 1996/1999 page contains:
///
///   - missing HTML/HEAD/BODY (structure inferred lazily)
///   - unclosed P, LI, TD, TR, DT, DD, OPTION, OPTGROUP (implied end tags
///     BEFORE insert)
///   - implied &lt;tbody&gt; wrappers for rows written directly in &lt;table&gt;
///     and implied end of an open row group before a new thead/tbody/tfoot
///   - mismatched/overlapping inline tags (stray end tags ignored)
///   - HEAD content after BODY started
///   - multiple BODY tags (attributes merged into one body)
///   - FRAMESET documents (body replaced, NOFRAMES kept for fallback)
///   - inline &lt;script&gt; execution with document.write() token splicing
///     (including scripts that write further script tags — chained content)
///   - IE5/NS4 concealment tags: &lt;comment&gt;, &lt;noembed&gt; and
///     &lt;nolayer&gt; swallow their content as raw text that never
///     reaches the DOM as markup or visible text; &lt;noscript&gt; does the
///     same only while scripting is enabled; &lt;xml&gt; data islands keep
///     their payload as a raw text child for scripts
///   - raw &lt;/PRE&gt; first-newline quirk, &amp;nbsp; not collapsed
/// </summary>
public static class HtmlParser
{
    // Runaway guard for document.write chains: a script whose output
    // contains another script that also writes grows the token stream
    // without bound.  The cap counts INSERTED TOKENS (the old per-round
    // cap of 50 silently dropped the output of the 51st script on a
    // write-heavy page); 200k tokens is far beyond any real page and
    // still stops an infinite chain in well under a second.

    // Start tags that imply the end of an open <p> (HTML 3.2: P contains %inline).
    private static readonly HashSet<string> ClosesP =
        new(StringComparer.Ordinal)
        {
            "p", "h1", "h2", "h3", "h4", "h5", "h6",
            "ul", "ol", "dir", "menu", "dl", "dt", "dd",
            "pre", "listing", "xmp", "blockquote", "address",
            "center", "div", "table", "hr", "form", "isindex", "multicol"
        };

    // Never pop past these while hunting for an implied-end-tag target.
    private static readonly HashSet<string> StopBoundaries =
        new(StringComparer.Ordinal)
        {
            "table", "tbody", "thead", "tfoot", "tr", "td", "th", "caption",
            "body", "html", "frameset", "frame"
        };

    // HTML tag-soup formatting elements whose end tags can legally arrive
    // while another formatting element is still open.  For these, old
    // browsers reconstructed the still-open formatting chain instead of
    // popping every intervening element.  This matters for pages such as:
    //   <font color=red><b>red bold</font> bold after font?</b>
    // where the first phrase must remain red+bold but the later phrase must
    // remain bold after FONT has closed.
    private static readonly HashSet<string> ReconstructibleFormattingTags =
        new(StringComparer.Ordinal)
        {
            "b", "big", "code", "em", "font", "i", "kbd",
            "s", "small", "strike", "strong", "sub", "sup",
            "tt", "u", "var"
        };
    private const int MaxFormattingReconstructionDepth = 8;

    public static DomDocument Parse(string html, ParsedUrl baseUrl, CookieStore cookies,
                                    InlineScriptExecutor? onScript = null,
                                    ExternalScriptLoader? loadExternalScript = null)
    {
        // A live script executor means scripting is on — <noscript>
        // content must not render (era NN behaviour).  The runtime
        // scripting toggle also gates it: the shell only hands over an
        // executor when BrowserRuntime.ScriptingEnabled, and consulting
        // the runtime here as well keeps direct parser callers honest.
        bool scripting = onScript != null &&
                         global::Retro96.BrowserRuntime.ScriptingEnabled;

        var doc = new DomDocument(cookies)
        {
            BaseUrl = baseUrl,
            DocumentUrl = baseUrl,
            Charset = "iso-8859-1",
            ScriptingEnabled = scripting
        };

        var builder = new TreeBuilder(doc, onScript, loadExternalScript);
        builder.Build(HtmlTokenizer.Tokenize(html ?? "", scripting).ToList());

        // Everything from here on is post-parse: document.write calls made
        // by event handlers and timers take the implicit-open/replace path
        // in DomBindings instead of the stream-splice path.
        doc.ParseComplete = true;
        return doc;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Tree builder
    // ─────────────────────────────────────────────────────────────────────

    private sealed class TreeBuilder
    {
        private readonly DomDocument _doc;
        private readonly InlineScriptExecutor? _onScript;
        private readonly ExternalScriptLoader? _loadExternalScript;

        private readonly Stack<DomElement> _open = new();
        private DomElement? _current;
        private DomElement? _html;
        private DomElement? _head;
        private DomElement? _body;
        private DomElement? _frameset;
        private bool _bodyClosed;
        private DomElement? _documentTitleElement;

        // Era "form element pointer" — the most recently opened <form>.
        // When a page opens <form> between <table> and <tr> (the 1996
        // search-box idiom), the form is foster-parented out of the table
        // and the cell controls are NOT tree-descendants of it; period
        // browsers associate them with the form through this pointer, and
        // we mirror that via DomElement.FormOwner.
        private DomElement? _formPointer;

        public TreeBuilder(DomDocument doc, InlineScriptExecutor? onScript,
                           ExternalScriptLoader? loadExternalScript)
        {
            _doc = doc;
            _onScript = onScript;
            _loadExternalScript = loadExternalScript;
        }

        public void Build(List<HtmlToken> tokens)
        {
            int splicedTokens = 0;

            for (int i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];

                switch (token)
                {
                    case DoctypeToken doctype:
                        _doc.QuirksMode = DetermineQuirksMode(doctype.RawText);
                        _doc.UsesModernQuirks = IsModernQuirksDoctype(doctype.RawText);
                        _doc.AppendChild(new DomDoctype(doctype.RawText));
                        break;

                    case StartTag startTag:
                        HandleStartTag(startTag);
                        break;

                    case EndTag endTag:
                        var written = HandleEndTag(endTag);

                        // </script> may have produced document.write output —
                        // splice its tokens right after this position so the
                        // merged stream keeps parsing from the same spot.
                        if (written.Length > 0)
                        {
                            var spliced = HtmlTokenizer
                                .Tokenize(written, _doc.ScriptingEnabled)
                                .ToList();
                            if (spliced.Count > 0 &&
                                splicedTokens + spliced.Count <= BrowserRuntime.MaxScriptSpliceTokens)
                            {
                                splicedTokens += spliced.Count;
                                tokens.InsertRange(i + 1, spliced);
                            }
                        }
                        break;

                    case TextToken text:
                        HandleText(text.Data);
                        break;

                    case CommentToken comment:
                        if (_current != null)
                            _current.AppendChild(new DomComment(comment.Text));
                        else
                            _doc.AppendChild(new DomComment(comment.Text));
                        break;
                }
            }

            // EOF: nothing left to close by hand — the tokenizer emits a
            // synthetic end tag for every unterminated raw-text element
            // (script/style/textarea/title/…), so scripts left open at EOF
            // still execute.
        }

        // ── Element creation helpers ──────────────────────────────────────

        private DomElement Create(StartTag tag)
        {
            var element = new DomElement(tag.Name);
            foreach (var attr in tag.Attrs)
            {
                element.Attrs[attr.Key] = attr.Value;
                if (attr.Key.StartsWith("on", StringComparison.OrdinalIgnoreCase) &&
                    attr.Key.Length > 2)
                {
                    // Keep the "on" prefix: every FireEvent caller and the JS
                    // `el.onclick = fn` path key handlers as "onclick".
                    element.EventHandlers[attr.Key.ToLowerInvariant()] = attr.Value;
                }
            }
            return element;
        }

        private void Push(DomElement element)
        {
            _open.Push(element);
            _current = element;
        }

        /// <summary>Append a void (never-closed) element to the current insertion point.</summary>
        private void InsertVoid(DomElement element)
        {
            if (TryFosterParentStrayTableElement(element))
                return;
            if (_current != null)
                _current.AppendChild(element);
            else
                _doc.AppendChild(element);
        }

        private void EnsureHtml()
        {
            if (_html != null) return;
            _html = new DomElement("html");
            _doc.AppendChild(_html);
        }

        private void EnsureHead()
        {
            if (_head != null) return;
            EnsureHtml();
            _head = new DomElement("head");
            _html!.AppendChild(_head);
        }

        /// <summary>
        /// Synthesize <html><body> as needed.  Returns the element that new
        /// body-level content should be appended to (the body).
        /// </summary>
        private DomElement EnsureBody()
        {
            if (_frameset != null)
                return _frameset;   // content inside a frameset is dropped by layout

            if (_body != null && !_bodyClosed)
                return _body;

            EnsureHtml();
            EnsureHead();

            if (_body == null)
            {
                _body = new DomElement("body");
                _html!.AppendChild(_body);
                Push(_body);
            }
            else
            {
                // Re-open the existing body (multiple <body> tags in the source)
                Push(_body);
            }
            _bodyClosed = false;
            return _body;
        }

        // ── Implied end tags (run BEFORE inserting the new element) ────────

        private void CloseImpliedBefore(string name)
        {
            if (_open.Count == 0 || _current == null)
                return;

            // Block-level tags close an open paragraph even through inline
            // formatting descendants, but never across a table/cell boundary.
            if (ClosesP.Contains(name) && IsOpenInScope("p"))
            {
                PopUpTo("p");
                return;
            }

            switch (name)
            {
                case "li":
                    PopUpTo(name, extraStop: "ul ol dir menu");
                    break;

                case "rt":
                case "rp":
                    PopUpTo("rt", "rp", stop: "ruby");
                    break;

                case "dt":
                case "dd":
                    PopUpTo("dt", "dd", stop: "dl");
                    break;

                case "tr":
                    // Close open cells and any open row — never past a table,
                    // and never past an open row-group. tbody/thead/tfoot are
                    // a new <tr>'s intended PARENT, not stale elements to
                    // close: popping them here (as the old code did) orphans
                    // every row in the group as a loose sibling of <table>
                    // instead of a child of <thead>/<tbody>/<tfoot> (TN-06).
                    while (_open.Count > 0)
                    {
                        string t = _open.Peek().TagName;
                        if (t is "table" or "body" or "html" or "frameset" or
                               "tbody" or "thead" or "tfoot") break;
                        if (t is "td" or "th" or "tr" or "caption" or "colgroup")
                            { PopOne(); continue; }
                        PopOne();
                    }
                    break;

                case "td":
                case "th":
                    // Close the current CELL (and its unclosed content),
                    // leaving the row open for the next cell — and never
                    // crossing a table boundary (nested-table safety).
                    while (_open.Count > 0)
                    {
                        string t = _open.Peek().TagName;
                        if (t is "td" or "th") { PopOne(); break; }
                        if (t is "tr" or "table" or "tbody" or "thead" or "tfoot" or
                               "caption" or "colgroup" or "body" or "html" or "frameset")
                            break;
                        PopOne();
                    }
                    break;

                case "option":
                    // An option left open (or an option with stray inline
                    // elements inside it) closes before the next one —
                    // never crossing out of the optgroup/select.
                    if (IsOpenInStack("option"))
                        PopUpTo("option", extraStop: "select optgroup");
                    break;

                case "optgroup":
                    // HTML 4.01 §13.6 error recovery: an <optgroup> start
                    // implies the end of the previous option AND the
                    // previous optgroup — groups are siblings inside the
                    // select, never nested.  (The 3.2 parser had no rule
                    // here, so a second <optgroup> nested inside the first
                    // and its options scattered between the two.)
                    if (IsOpen("option"))
                        PopOne();
                    if (IsOpenInStack("optgroup"))
                        PopUpTo("optgroup", extraStop: "select");
                    break;

                case "p":
                    // <p><b>text<p> — the second P closes through the open
                    // inline elements to the real paragraph. The old code
                    // only checked the stack TOP, so the new <p> nested
                    // inside the <b> inside the old <p>. PopUpTo stops at
                    // table/cell boundaries, so this can never escape the
                    // current cell.
                    if (IsOpenInScope("p"))
                        PopUpTo("p");
                    break;

                case "a":
                    // Nested <a> closes the earlier link (era behaviour) —
                    // also through intervening inline elements.
                    if (IsOpenInStack("a"))
                        PopUpTo("a");
                    break;

                default:
                    // Headings do not nest: <h1><b>text<h2> closes both the
                    // <b> and the <h1>. The old top-only check swallowed the
                    // new heading inside the open inline child.
                    if (IsHeadingName(name) && StackHasOpenHeading())
                        PopToOpenHeading();
                    break;
            }
        }

        private static bool IsHeadingName(string name) =>
            name.Length == 2 && name[0] == 'h' && name[1] is >= '1' and <= '6';

        private bool IsOpen(string name) => _current != null && _current.TagName == name;

        private bool IsOpenInStack(string name) => _open.Any(e => e.TagName == name);

        private bool IsOpenInScope(string name)
        {
            foreach (var element in _open)
            {
                if (element.TagName == name)
                    return true;
                if (StopBoundaries.Contains(element.TagName))
                    return false;
            }
            return false;
        }

        /// <summary>True when a heading is open above every boundary element.</summary>
        private bool StackHasOpenHeading()
        {
            foreach (var e in _open)
            {
                if (IsHeadingName(e.TagName)) return true;
                if (StopBoundaries.Contains(e.TagName)) return false;
            }
            return false;
        }

        /// <summary>Pops (through inline elements) until the open heading is closed.</summary>
        private void PopToOpenHeading()
        {
            while (_open.Count > 0)
            {
                var top = _open.Peek();
                if (IsHeadingName(top.TagName)) { PopOne(); return; }
                if (StopBoundaries.Contains(top.TagName)) return;
                PopOne();
            }
        }

        private void PopOne()
        {
            if (_open.Count == 0) return;
            _open.Pop();
            _current = _open.Count > 0 ? _open.Peek() : null;
        }

        /// <summary>
        /// Pop elements until <paramref name="target"/> is found and popped,
        /// stopping (without popping) at any boundary element.
        /// </summary>
        private void PopUpTo(string target, string extraStop = "")
        {
            var stops = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in extraStop.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                stops.Add(s);

            // Nothing to close in this scope: pop nothing, or a stray <li>/<dd>
            // would also close every block around it.
            if (!_open.TakeWhile(e => e.TagName == target ||
                    !(StopBoundaries.Contains(e.TagName) || stops.Contains(e.TagName)))
                .Any(e => e.TagName == target))
                return;

            while (_open.Count > 0)
            {
                var top = _open.Peek();
                if (top.TagName == target)
                {
                    PopOne();
                    return;
                }
                if (StopBoundaries.Contains(top.TagName) || stops.Contains(top.TagName))
                    return;
                PopOne();
            }
        }

        private void PopUpTo(string t1, string t2, string stop)
        {
            // Nothing to close in this scope: pop nothing, or a stray <li>/<dd>
            // would also close every block around it.
            if (!_open.TakeWhile(e => (e.TagName == t1 || e.TagName == t2) ||
                    !(StopBoundaries.Contains(e.TagName) || e.TagName == stop))
                .Any(e => (e.TagName == t1 || e.TagName == t2)))
                return;

            while (_open.Count > 0)
            {
                var top = _open.Peek();
                if (top.TagName == t1 || top.TagName == t2)
                {
                    PopOne();
                    return;
                }
                if (StopBoundaries.Contains(top.TagName) || top.TagName == stop)
                    return;
                PopOne();
            }
        }

        // ── Start tags ─────────────────────────────────────────────────────

        private void HandleStartTag(StartTag tag)
        {
            switch (tag.Name)
            {
                case "html":
                    if (_html == null)
                    {
                        _html = Create(tag);
                        _doc.AppendChild(_html);
                        Push(_html);
                    }
                    // Duplicate <html> tags: keep the first, merge attrs.
                    else
                    {
                        foreach (var a in tag.Attrs)
                            _html.Attrs.TryAdd(a.Key, a.Value);
                    }
                    return;

                case "head":
                    if (_head == null && _body == null && _frameset == null)
                    {
                        EnsureHtml();
                        _head = Create(tag);
                        _html!.AppendChild(_head);
                        Push(_head);
                    }
                    // <head> after body started: ignore the tag itself; its
                    // children still parse into the current position.
                    return;

                case "body":
                    HandleBodyStart(tag);
                    return;

                case "frameset":
                    HandleFramesetStart(tag);
                    return;

                case "frame":
                    // Void element, only meaningful inside a frameset.
                    if (_frameset != null || _open.Any(e => e.TagName == "frameset"))
                    {
                        CloseImpliedBefore("frame");
                        InsertVoid(Create(tag));
                    }
                    return;

                case "noframes":
                    // Kept in the tree; layout hides it when a frameset renders.
                    InsertElementNormally(tag);
                    return;

                case "base":
                    {
                        var element = Create(tag);
                        // BASE applies document-wide.
                        if (element.HasAttr("href") && !string.IsNullOrEmpty(element.GetAttr("href")))
                        {
                            try
                            {
                                string baseHref = element.GetAttr("href")!;
                                _doc.BaseUrl = _doc.BaseUrl != null
                                    ? (_doc.BaseUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase)
                                        ? ParsedUrl.Parse(FileUrls.Resolve(_doc.BaseUrl, baseHref))
                                        : _doc.BaseUrl.Resolve(baseHref))
                                    : ParsedUrl.Parse(baseHref);
                            }
                            catch { /* invalid URL in <base href> — ignore */ }
                        }
                        if (element.HasAttr("target"))
                            _doc.BaseTarget = element.GetAttr("target")!;
                        InsertIntoHeadOrCurrent(element);
                        return;
                    }

                case "meta":
                    {
                        var element = Create(tag);
                        HandleMeta(element);
                        InsertIntoHeadOrCurrent(element);
                        return;
                    }

                case "title":
                    {
                        // <title> has no case of its own before this fix, so it
                        // fell through to the default branch (InsertElementNormally),
                        // which unconditionally calls EnsureBody() — meaning the
                        // very first <title> in the document forced <body> open
                        // early and every subsequent head tag (meta, link, and
                        // the whitespace between them) landed inside <body>
                        // instead of <head>. That left <body> with nothing but
                        // non-visual tags, so layout produced zero boxes and the
                        // page rendered blank. Route it through the same
                        // head-or-current logic as meta/link/base instead, and
                        // push it so its text content (handled in HandleText's
                        // "title" case) still accumulates into _doc.Title.
                        var element = Create(tag);
                        _documentTitleElement ??= element;
                        InsertIntoHeadOrCurrent(element);
                        if (!tag.SelfClosing)
                            Push(element);
                        return;
                    }

                case "link":
                    {
                        var element = Create(tag);
                        InsertIntoHeadOrCurrent(element);
                        return;
                    }

                // ── Head raw-text elements that ALSO legally appear in the
                //    body. These used to fall into InsertElementNormally,
                //    whose unconditional EnsureBody() created a SPURIOUS
                //    <body> NESTED INSIDE the still-open <head> whenever a
                //    page put a <script> (or <style>) before <title> — the
                //    Wayback/Netscape 1996 head starts with exactly such a
                //    script. The later </head> then popped through the
                //    phantom body, the real <body> start tag never re-opened
                //    it (it only re-pushes when _bodyClosed), and every
                //    content element of the page ended up a DIRECT child of
                //    <html>. Layout renders from <body> — which held only
                //    head junk — so the whole page came out completely
                //    blank. Route them head-or-current exactly like
                //    meta/link/base/title, and push so the tokenizer's raw
                //    text child attaches to the right element.
                case "script":
                case "style":
                case "noscript":
                    {
                        var element = Create(tag);
                        InsertIntoHeadOrCurrent(element);
                        if (!tag.SelfClosing)
                            Push(element);
                        return;
                    }

                case "isindex":
                    HandleIsindex(tag);
                    return;

                case "form":
                    {
                        // Period pages open <form> between <table> and <tr> and
                        // close it after the cells (the 1996 search-box idiom).
                        // The old default path pushed the form under <table>,
                        // where the <tr> handler's CloseImpliedCellsAndRows
                        // popped it EMPTY — every control then landed outside
                        // the form and BOTH the click and the Enter submit
                        // chains died.  Browsers foster-parent such a form out
                        // of the table (inserted before it as a sibling) and
                        // associate the cell controls with it through the
                        // "form element pointer"; we mirror both halves.
                        var element = Create(tag);
                        bool formStraddlesTableStructure =
                            _current != null &&
                            _current.TagName is "table" or "tbody" or "thead"
                                or "tfoot" or "tr";
                        if (formStraddlesTableStructure && !IsOpenInStack("form"))
                        {
                            var snapshot = _open.ToArray();   // index 0 = top
                            DomElement? table = null;
                            for (int i = 0; i < snapshot.Length; i++)
                                if (snapshot[i].TagName == "table") { table = snapshot[i]; break; }
                            var parent = table?.Parent;
                            if (table != null && parent != null)
                                parent.InsertBefore(element, table);
                            else
                            {
                                EnsureBody();
                                if (_current != null) _current.AppendChild(element);
                                else _doc.AppendChild(element);
                            }
                            // Never pushed: the table structure continues
                            // uninterrupted through <tr>/<td>.
                        }
                        else
                        {
                            CloseImpliedBefore(tag.Name);
                            EnsureBody();
                            if (_current != null) _current.AppendChild(element);
                            else _doc.AppendChild(element);
                            Push(element);
                        }
                        _formPointer = element;
                        return;
                    }

                case "table":
                case "tbody":
                case "thead":
                case "tfoot":
                case "tr":
                case "td":
                case "th":
                case "caption":
                case "colgroup":
                case "col":
                    HandleTableStructure(tag);
                    return;

                case "br":
                    InsertVoid(Create(tag));
                    return;

                default:
                    InsertElementNormally(tag);
                    return;
            }
        }

        private void InsertElementNormally(StartTag tag)
        {
            var formattingToReopen = tag.Name == "p"
                ? CloseParagraphAndGetFormattingChain()
                : null;
            if (tag.Name != "p")
                CloseImpliedBefore(tag.Name);
            EnsureBody();
            var element = Create(tag);

            // Era "form element pointer": controls that are NOT inside any
            // open <form> (the <form>-between-table-and-rows idiom, where
            // the form is foster-parented out of the table) still belong
            // to the most recently opened form — exactly like period
            // browsers.
            if (_formPointer != null && !IsOpenInStack("form") &&
                tag.Name is "input" or "select" or "textarea" or "button")
            {
                element.FormOwner = _formPointer;
            }

            if (_current != null)
            {
                if (!TryFosterParentStrayTableElement(element))
                    _current.AppendChild(element);
            }
            else
                _doc.AppendChild(element);

            if (!IsVoidElement(tag.Name) && !tag.SelfClosing)
            {
                Push(element);
                if (formattingToReopen != null)
                {
                    foreach (var source in formattingToReopen)
                    {
                        var clone = CloneFormattingElement(source);
                        _current!.AppendChild(clone);
                        Push(clone);
                    }
                }
            }
            // A "self-closing" non-void tag (<div/>) — period browsers
            // actually treated it as an open tag, but tolerating the XML-ish
            // syntax here is harmless and matches IE-era behaviour.
        }

        private List<DomElement>? CloseParagraphAndGetFormattingChain()
        {
            var snapshot = _open.ToArray();
            int paragraphDepth = -1;
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (StopBoundaries.Contains(snapshot[i].TagName))
                    break;
                if (snapshot[i].TagName == "p")
                {
                    paragraphDepth = i;
                    break;
                }
            }

            List<DomElement>? formattingChain = null;
            if (paragraphDepth > 0)
            {
                formattingChain = new List<DomElement>(paragraphDepth);
                for (int i = paragraphDepth - 1; i >= 0; i--)
                {
                    if (!ReconstructibleFormattingTags.Contains(snapshot[i].TagName))
                    {
                        formattingChain = null;
                        break;
                    }
                    formattingChain.Add(snapshot[i]);
                }
            }

            CloseImpliedBefore("p");
            return formattingChain;
        }

        private void InsertIntoHeadOrCurrent(DomElement element)
        {
            // BUG (found after the earlier <title> fix had no effect): this
            // used to check `_current == null`, but _current is _html (not
            // null) the whole time between <html> opening and <body>/<head>
            // ever being reached — Push(_html) sets it immediately. So this
            // always took the "body already started" branch for any document
            // whose <head> tag is implicit (i.e. almost everything), forcing
            // EnsureBody() on the very first meta/link/title and dragging
            // every subsequent head tag into <body> with it. What actually
            // matters is just "has <body> been opened yet", not what _current
            // happens to be.
            if (_body == null && _frameset == null)
            {
                EnsureHead();
                _head!.AppendChild(element);
            }
            else
            {
                // HEAD content appearing after BODY started — 1996 browsers
                // appended it wherever it appeared; these tags are all
                // non-visual so it renders fine.
                EnsureBody();
                if (_current != null)
                    _current.AppendChild(element);
                else
                    _doc.AppendChild(element);
            }
        }

        private void HandleBodyStart(StartTag tag)
        {
            if (_frameset != null)
                return;   // body after frameset: dropped

            if (_body != null)
            {
                // Multiple <body> tags: merge attributes into the first body
                // (period behaviour) and continue appending content to it.
                // FIRST occurrence wins per attribute — a later duplicate
                // <body> only fills gaps.  (Found by the VisualDiff harness:
                // broken-html.html's second <body bgcolor="#FFFFCC"> used
                // to overwrite the first <body bgcolor="#C0C0C0">, painting
                // the whole page the wrong colour where every period
                // browser — and the reference browser — kept the first.)
                foreach (var a in tag.Attrs)
                {
                    if (!_body.Attrs.ContainsKey(a.Key))
                        _body.Attrs[a.Key] = a.Value;
                    if (a.Key.StartsWith("on", StringComparison.OrdinalIgnoreCase) &&
                        a.Key.Length > 2)
                        _body.EventHandlers[a.Key.ToLowerInvariant()] = a.Value;
                }
                ApplyBodyAttrs(_body);
                // Re-open only when the body is genuinely closed — OR when
                // some recovery path (e.g. an end tag popping through a
                // mis-nested stack) removed it from the open stack while
                // _bodyClosed stayed false. Without the second check the
                // body start tag silently dropped and everything after it
                // landed one level too high (directly under <html>).
                if (_bodyClosed || !IsOpenInStack("body"))
                {
                    Push(_body);
                    _bodyClosed = false;
                }
                return;
            }

            EnsureHtml();
            EnsureHead();
            _body = Create(tag);
            _html!.AppendChild(_body);
            ApplyBodyAttrs(_body);
            Push(_body);
        }

        private void HandleFramesetStart(StartTag tag)
        {
            if (_body != null && _body.Children.Count > 0)
            {
                // Frameset after real body content — dropped (period behaviour).
                return;
            }

            if (_body != null)
            {
                // Empty body created earlier: remove it in favour of the frameset.
                var parent = _body.Parent;
                parent?.RemoveChild(_body);
                while (_open.Count > 0 && _open.Peek() != _body)
                    PopOne();
                if (_open.Count > 0)
                    PopOne(); // the body itself
                _body = null;
                _bodyClosed = false;
            }

            var element = Create(tag);
            if (_frameset == null)
            {
                EnsureHtml();
                _frameset = element;
                _html!.AppendChild(element);
                Push(element);
            }
            else
            {
                // Nested frameset
                if (_current != null)
                    _current.AppendChild(element);
                else
                    _doc.AppendChild(element);
                Push(element);
            }
        }

        private void ApplyBodyAttrs(DomElement body)
        {
            if (body.HasAttr("text")) _doc.BodyTextColor = body.GetAttr("text")!;
            if (body.HasAttr("link")) _doc.BodyLinkColor = body.GetAttr("link")!;
            if (body.HasAttr("vlink")) _doc.BodyVLinkColor = body.GetAttr("vlink")!;
            if (body.HasAttr("alink")) _doc.BodyALinkColor = body.GetAttr("alink")!;
            if (body.HasAttr("background")) _doc.BodyBackground = body.GetAttr("background");
            // BGCOLOR is read straight off the <body> element by the
            // renderer — no document-level mirror needed.
        }

        private void HandleMeta(DomElement element)
        {
            if (!element.HasAttr("http-equiv") || !element.HasAttr("content"))
                return;

            string httpEquiv = element.GetAttr("http-equiv")!.ToLowerInvariant();
            string content = element.GetAttr("content")!;

            if (httpEquiv == "refresh")
            {
                // "N;url=..." or just "N" (reload same page)
                _doc.MetaRefresh = content;
            }
            else if (httpEquiv == "content-type")
            {
                int idx = content.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string charset = content.Substring(idx + 8).Trim().Trim('"', '\'', ' ');
                    if (charset.Length > 0)
                        _doc.Charset = charset;
                }
            }
            else if (httpEquiv == "set-cookie")
            {
                try { _doc.Cookies?.Set(content, _doc.BaseUrl!); }
                catch { /* ignore malformed cookie */ }
            }
        }

        private void HandleIsindex(StartTag tag)
        {
            var element = Create(tag);
            EnsureBody();

            var form = new DomElement("form");
            if (element.HasAttr("action"))
                form.SetAttr("action", element.GetAttr("action"));
            var p = new DomElement("p");
            if (element.HasAttr("prompt") && element.GetAttr("prompt") is string prompt)
                p.AppendChild(new DomText(prompt + " "));

            var input = new DomElement("input");
            input.Attrs["type"] = "text";
            input.Attrs["name"] = element.HasAttr("name")
                ? element.GetAttr("name")!
                : "terms";
            p.AppendChild(input);
            form.AppendChild(p);

            if (_current != null)
                _current.AppendChild(form);
            else
                _doc.AppendChild(form);
            // The synthesized form is complete — nothing is left open.
        }

        /// <summary>
        /// Table-structure recovery: auto-close cells/rows and synthesize
        /// missing &lt;tr&gt; wrappers so every cell lands inside a row, and
        /// implied &lt;tbody&gt; wrappers so rows written directly inside
        /// &lt;table&gt; land in a row group (HTML 4.01 error recovery).
        /// </summary>
        private void HandleTableStructure(StartTag tag)
        {
            switch (tag.Name)
            {
                case "table":
                    InsertElementNormally(tag);
                    return;

                case "caption":
                case "colgroup":
                    CloseImpliedCellsAndRows();
                    CloseOpenRowGroup();
                    InsertElementNormally(tag);
                    return;

                case "col":
                    CloseImpliedCellsAndRows(stopAtColGroup: true);
                    CloseOpenRowGroup();
                    InsertVoid(Create(tag));
                    return;

                case "tbody":
                case "thead":
                case "tfoot":
                    CloseImpliedCellsAndRows();
                    if (IsOpen("tr"))
                        PopOne();
                    // A row-group start tag implies the end of any open row
                    // group (explicit or implied): groups are siblings of
                    // <table>, never children of each other.  Without this,
                    // <table><tr>…<tfoot> would nest the tfoot INSIDE the
                    // implied tbody — and TableLayout's row-group walk would
                    // drop the tfoot's rows from the grid entirely.
                    CloseOpenRowGroup();
                    InsertElementNormally(tag);
                    return;

                case "tr":
                    CloseImpliedCellsAndRows();
                    OpenImpliedTbodyIfNeeded();
                    InsertElementNormally(tag);
                    return;

                case "td":
                case "th":
                    {
                        // Close only the current CELL — the row stays open so
                        // sibling cells land in the SAME <tr> (the previous
                        // close-everything behaviour produced one <tr> per cell).
                        CloseImpliedCellOnly();

                        // If we are directly under table/tbody/thead/tfoot (no
                        // <tr> was written), synthesize one — and when we are
                        // directly under the TABLE, synthesize the implied
                        // <tbody> row group first (HTML 4.01 §11.2.1 error
                        // recovery: rows are never direct table children).
                        if (_current != null &&
                            _current.TagName is "table" or "tbody" or "thead" or "tfoot")
                        {
                            if (_current.TagName == "table")
                                OpenImpliedTbodyIfNeeded();
                            var tr = new DomElement("tr");
                            _current.AppendChild(tr);
                            Push(tr);
                        }
                        else if (_current == null || _current.TagName is not ("tr" or "td" or "th"))
                        {
                            // Cell outside any table — treat as ordinary content.
                            InsertElementNormally(tag);
                            return;
                        }

                        var cell = Create(tag);
                        _current!.AppendChild(cell);
                        Push(cell);
                        return;
                    }
            }
        }

        /// <summary>
        /// HTML 4.01 implied TBODY: a row (or cell) arriving while the
        /// insertion point is the &lt;table&gt; itself — no open row group —
        /// gets a synthesized &lt;tbody&gt; wrapper, exactly as if the author
        /// had written one.  Only the FIRST such row synthesizes the group;
        /// it then stays open (an explicit &lt;/tbody&gt; never comes) and
        /// every following row nests inside it.  A later explicit
        /// thead/tbody/tfoot start (or a closed group followed by more rows)
        /// closes it first and starts a fresh group, matching the row-group
        /// bucketing TableLayout already performs for authored markup.
        /// </summary>
        private void OpenImpliedTbodyIfNeeded()
        {
            if (_current != null && _current.TagName == "table")
            {
                var tbody = new DomElement("tbody");
                _current.AppendChild(tbody);
                Push(tbody);
            }
        }

        /// <summary>
        /// Implied end of an open row group: fired when a new
        /// thead/tbody/tfoot/caption/colgroup starts.  Row groups never
        /// nest in valid HTML, and the 1999 browsers closed the open group
        /// before inserting the new one.
        /// </summary>
        private void CloseOpenRowGroup()
        {
            if (_current != null && _current.TagName is "tbody" or "thead" or "tfoot")
                PopOne();
        }

        private void CloseImpliedCellsAndRows(bool stopAtColGroup = false)
        {
            // Pop cells/rows/captions and their unclosed content, but never
            // cross into an OUTER table (nested-table safety) and never pop
            // an open tbody/thead/tfoot — a new <tr> belongs INSIDE that
            // group, not next to it. Popping the group here (as the old
            // code did) orphans every row in it as a sibling of <table>
            // instead of a child of <thead>/<tbody>/<tfoot> (TN-06).
            while (_open.Count > 0)
            {
                string t = _open.Peek().TagName;
                if (t is "table" or "body" or "html" or "frameset" or
                       "tbody" or "thead" or "tfoot" ||
                    (stopAtColGroup && t == "colgroup"))
                    break;
                if (t is "td" or "th" or "tr" or "caption" or "colgroup")
                {
                    PopOne();
                    continue;
                }
                PopOne();
            }
        }

        /// <summary>
        /// Pops the current cell and anything left open inside it, leaving
        /// the containing row open — used when a new TD/TH starts.
        /// </summary>
        private void CloseImpliedCellOnly()
        {
            while (_open.Count > 0)
            {
                string t = _open.Peek().TagName;
                if (t is "td" or "th") { PopOne(); return; }
                if (t is "tr" or "table" or "tbody" or "thead" or "tfoot" or
                       "caption" or "colgroup" or "body" or "html" or "frameset")
                    return;
                PopOne();
            }
        }

        // ── End tags ───────────────────────────────────────────────────────

        /// <summary>
        /// Handles an end tag; returns HTML written by an executed script
        /// (empty string for every other tag).
        /// </summary>
        private string HandleEndTag(EndTag tag)
        {
            // </br> seen in the wild — treated as <br> by period browsers.
            if (tag.Name == "br")
            {
                InsertVoid(new DomElement("br"));
                return "";
            }

            // A stray </p> with no open paragraph is rendered by Netscape as
            // an empty paragraph.
            if (tag.Name == "p" && !IsOpenInStack("p"))
            {
                var p = new DomElement("p");
                EnsureBody();
                if (_current != null)
                    _current.AppendChild(p);
                else
                    _doc.AppendChild(p);
                return "";
            }

            // A foster-parented form (the <form>-between-table-and-rows
            // idiom) never sits on the open stack, so its </form> arrives
            // with no stack match — it must still clear the form pointer so
            // later controls don't attach to a closed form.  Likewise when
            // the pointer form itself is the one being closed.
            if (tag.Name == "form" && _formPointer != null)
            {
                var formSnapshot = _open.ToArray();
                int formDepth = -1;
                for (int i = 0; i < formSnapshot.Length; i++)
                    if (formSnapshot[i].TagName == "form") { formDepth = i; break; }
                if (formDepth < 0 || formSnapshot[formDepth] == _formPointer)
                    _formPointer = null;
            }

            // Find the most recently opened matching element (search from top).
            int depthFromTop = -1;
            var snapshot = _open.ToArray(); // index 0 = top
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (snapshot[i].TagName == tag.Name)
                {
                    depthFromTop = i;
                    break;
                }
            }

            if (depthFromTop < 0)
                return ""; // stray end tag: ignore

            // Misnested inline formatting: close the requested formatting
            // element, but reconstruct the still-open formatting chain outside
            // it rather than dropping those styles from following text.
            // This is the critical recovery for BH-04's
            // <font><b>...</font> ...</b> case.
            if (depthFromTop > 0 &&
                ReconstructibleFormattingTags.Contains(tag.Name) &&
                TryReconstructFormattingChain(snapshot, depthFromTop))
            {
                return "";
            }

            // Never pop html/body through a random end tag.
            if (snapshot[depthFromTop].TagName is "html" or "body" or "frameset")
            {
                if (tag.Name == "body")
                {
                    for (int i = 0; i < depthFromTop; i++)
                        PopOne();
                    PopOne(); // the body
                    _bodyClosed = true;
                }
                else if (tag.Name == "frameset")
                {
                    for (int i = 0; i < depthFromTop; i++)
                        PopOne();
                    PopOne();
                }
                // </html>: ignore entirely
                return "";
            }

            // </form> closes only the form. Period pages end it inside a cell
            // of a table opened after <form>, so popping down to it would
            // close that table early and orphan the remaining rows.
            if (tag.Name == "form")
            {
                for (int i = 0; i <= depthFromTop; i++)
                    PopOne();
                for (int i = depthFromTop - 1; i >= 0; i--)
                    Push(snapshot[i]);
                return "";
            }

            string written = "";

            // Closing a <script>: execute it and collect document.write output.
            if (tag.Name == "script")
            {
                var scriptElement = snapshot[depthFromTop];
                written = ExecuteScript(scriptElement);
            }

            for (int i = 0; i <= depthFromTop; i++)
                PopOne();

            return written;
        }

        private bool TryReconstructFormattingChain(DomElement[] snapshot, int targetDepthFromTop)
        {
            if (targetDepthFromTop > MaxFormattingReconstructionDepth)
                return false;

            var target = snapshot[targetDepthFromTop];
            var parent = target.Parent as DomElement;
            if (parent == null) return false;

            // Only reconstruct a pure inline-formatting chain.  Crossing a
            // block/table/form boundary falls back to the normal recovery path
            // rather than inventing a more intrusive tree rewrite.
            for (int i = 0; i < targetDepthFromTop; i++)
            {
                if (!ReconstructibleFormattingTags.Contains(snapshot[i].TagName))
                    return false;
            }

            // Clone the still-open chain from the element immediately inside
            // the target out to the current element.  The ORIGINAL chain stays
            // under the closing target, preserving the styling of content that
            // occurred before </target>.  The clone becomes the live open chain
            // for content that follows the misplaced end tag.
            var clones = new List<DomElement>(targetDepthFromTop);
            DomElement cloneParent = parent;
            for (int i = targetDepthFromTop - 1; i >= 0; i--)
            {
                var clone = CloneFormattingElement(snapshot[i]);
                cloneParent.AppendChild(clone);
                clones.Add(clone);
                cloneParent = clone;
            }

            // Close the original target and all formatting elements above it.
            for (int i = 0; i <= targetDepthFromTop; i++)
                PopOne();

            // Re-open the cloned chain in bottom-to-top order.  The last push is
            // therefore the same logical formatting element that was current
            // immediately before </target>.
            foreach (var clone in clones)
                Push(clone);

            return true;
        }

        private static DomElement CloneFormattingElement(DomElement source)
        {
            var clone = new DomElement(source.TagName);
            foreach (var attr in source.Attrs)
                clone.Attrs[attr.Key] = attr.Value;
            foreach (var handler in source.EventHandlers)
                clone.EventHandlers[handler.Key] = handler.Value;
            return clone;
        }

        private string ExecuteScript(DomElement scriptElement)
        {
            if (_onScript == null)
                return "";

            string language = scriptElement.GetAttrOrDefault("language", "").Trim().ToLowerInvariant();
            string type = scriptElement.GetAttrOrDefault("type", "").Trim().ToLowerInvariant();
            bool vbScript = language is "vbscript" or "vbs" ||
                            type.StartsWith("text/vbscript", StringComparison.Ordinal) ||
                            type.StartsWith("application/vbscript", StringComparison.Ordinal) ||
                            type.StartsWith("application/x-vbscript", StringComparison.Ordinal);
            // A non-empty type decides on its own. Unknown types are data blocks
            // (templates etc.) and must not run just because language is absent.
            bool javaScript = type.Length > 0
                ? type.Split(';')[0].Trim() is
                    "text/javascript" or "application/javascript" or "application/x-javascript" or
                    "text/ecmascript" or "application/ecmascript" or "text/jscript" or
                    "text/livescript" or "javascript"
                : language.Length == 0 ||
                  language.StartsWith("java", StringComparison.Ordinal) ||
                  language.StartsWith("jscript", StringComparison.Ordinal) ||
                  language.StartsWith("ecmascript", StringComparison.Ordinal) ||
                  language.StartsWith("livescript", StringComparison.Ordinal);

            // IE3-era pages used the language=JavaScript/JScript form and
            // text/javascript. Do not silently teach the IE3 personality about
            // later application/* script MIME aliases. The Netscape 3 profile
            // keeps the broader compatibility accepted by Retro96.
            if (global::Retro96.BrowserRuntime.IsInternetExplorer3 &&
                type.StartsWith("application/", StringComparison.Ordinal))
                javaScript = false;

            // ── JavaScript version gating (checklist §12) ─────────────────
            // Netscape SKIPPED blocks tagged with a language version it did
            // not support: Navigator 3 ran JavaScript 1.1 and ignored
            // JavaScript1.2+ blocks; Navigator 4.7 ran 1.3 and ignored
            // 1.4/1.5. Internet Explorer ignored the version suffixes and
            // ran every JavaScript* block, and the Retro96 union mode keeps
            // the permissive behaviour.
            if (javaScript && language.StartsWith("javascript1.", StringComparison.Ordinal) &&
                language.Length > 12 && char.IsDigit(language[12]))
            {
                int minor = language[12] - '0';
                int maxMinor = global::Retro96.BrowserRuntime.IsNetscape47 ? 3
                             : global::Retro96.BrowserRuntime.IsNetscape3 ? 1
                             : int.MaxValue;
                if (minor > maxMinor)
                    return "";
            }

            if (!vbScript && !javaScript)
                return "";

            // High trust mode has no VBScript execution surface at all.
            // Return before resolving external sources so a blocked VBScript
            // cannot cause a network fetch or populate the script runtime.
            if (vbScript && !global::Retro96.BrowserRuntime.VbScriptEnabled)
                return "";

            // Classic browsers execute an external script synchronously at
            // the point where the parser encounters </script>. Resolve and
            // fetch through the shell's scheme-aware resource pipeline, then
            // dispatch to the script engine selected by the element language.
            string? source = null;
            if (scriptElement.HasAttr("src"))
            {
                if (_loadExternalScript == null) return "";
                string src = scriptElement.GetAttrOrDefault("src", "").Trim();
                if (src.Length == 0) return "";
                try { source = _loadExternalScript(_doc, src); }
                catch { return ""; }
            }
            else
            {
                var textNode = scriptElement.Children.OfType<DomText>().FirstOrDefault();
                source = textNode?.Data;
            }

            if (string.IsNullOrEmpty(source))
                return "";

            // IE's <script for="id" event="onclick"> binds the block to the
            // named element's event. VBScript pages wrote a bare body (or a
            // full Sub) here; for the bare-body form, wrap it so the VBS
            // implicit-handler wiring (id_OnClick) can dispatch it later.
            if (vbScript && scriptElement.HasAttr("for") && scriptElement.HasAttr("event"))
            {
                string forId = scriptElement.GetAttrOrDefault("for", "").Trim();
                string ev = scriptElement.GetAttrOrDefault("event", "").Trim()
                    .Trim('(', ')').Trim();
                if (forId.Length > 0 && ev.Length > 0)
                {
                    string body = source.TrimEnd();
                    bool bareBody = !body.Contains("\nSub ", StringComparison.OrdinalIgnoreCase) &&
                                    !body.Contains("\nFunction ", StringComparison.OrdinalIgnoreCase) &&
                                    !body.StartsWith("Sub ", StringComparison.OrdinalIgnoreCase) &&
                                    !body.StartsWith("Function ", StringComparison.OrdinalIgnoreCase);
                    if (bareBody)
                    {
                        string evName = ev.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                            ? ev[2..] : ev;
                        string handler = char.ToUpperInvariant(evName[0]) +
                                         evName[1..].ToLowerInvariant();
                        body = "Sub " + forId + "_" + handler + "()\n" + body + "\nEnd Sub";
                    }
                    source = body;
                }
            }

            try
            {
                return _onScript(_doc, source, vbScript) ?? "";
            }
            catch
            {
                // Script errors must never halt parsing of the rest of the page.
                return "";
            }
        }

        // ── Text ───────────────────────────────────────────────────────────

        private void HandleText(string data)
        {
            if (string.IsNullOrEmpty(data))
                return;

            // HTML 3.2-era table recovery ("foster parenting"): text that
            // appears directly between table rows does not become table-grid
            // content.  Real browsers move non-whitespace text outside the
            // table, before the table itself.  Whitespace-only runs are simply
            // ignored, which preserves the TN-07 behaviour.
            if (TryFosterParentStrayTableText(data))
                return;

            // Whitespace-only text before any structure exists is dropped.
            if (_current == null)
            {
                if (IsAllHtmlWhitespace(data))
                    return;
                EnsureBody();
            }

            // Text inside a frameset is ignored.
            if (_frameset != null && _current != null && IsInsideFrameset())
                return;

            var parent = _current!;

            // Whitespace between <html> and <head> is not a node, so
            // documentElement.firstChild is HEAD.
            if (parent == _html && parent.Children.Count == 0 && IsAllHtmlWhitespace(data))
                return;

            switch (parent.TagName)
            {
                case "title":
                    {
                        // The first title element defines document.title. A later
                        // title in body content must not concatenate into it.
                        if (ReferenceEquals(parent, _documentTitleElement))
                            _doc.Title += data;
                        parent.AppendChild(new DomText(data));
                        return;
                    }
                case "pre":
                case "listing":
                case "xmp":
                case "textarea":
                case "plaintext":
                    {
                        // Literal whitespace preserved (PLAINTEXT used to fall
                        // through to the collapsing path below — it is a
                        // literal-text element like PRE).  HTML quirk: a single
                        // newline immediately after the start tag is ignored.
                        if (parent.Children.Count == 0)
                        {
                            if (data.StartsWith("\r\n")) data = data[2..];
                            else if (data.StartsWith('\n')) data = data[1..];
                        }
                        if (data.Length == 0)
                            return;
                        parent.AppendChild(new DomText(data));
                        return;
                    }
                case "script":
                case "style":
                    {
                        parent.AppendChild(new DomText(data));
                        return;
                    }

                case "noscript":
                case "xml":
                    {
                        // Reached only while scripting is enabled (raw-text
                        // mode): append the raw source verbatim.  The
                        // noscript subtree is hidden by the style resolver
                        // (display:none while doc.ScriptingEnabled); the
                        // <xml> data island keeps its payload for scripts —
                        // document.all(id).innerHTML — and needs the
                        // renderer's UA default (display:none) to stay
                        // invisible (integrator note).
                        parent.AppendChild(new DomText(data));
                        return;
                    }

                case "comment":
                case "noembed":
                case "nolayer":
                    {
                        // IE5/NS4-era concealment, parser-level equivalent
                        // of display:none: the tokenizer swallowed the
                        // content as raw text and the parser DROPS it — no
                        // text node, no markup, nothing for the renderer
                        // (or InnerText walks) to ever show.  The element
                        // itself stays in the tree so scripts can still find
                        // it in document.all.
                        return;
                    }
            }

            // Keep source whitespace until CSS has been resolved.  white-space
            // is author-settable on any element, so collapsing here would
            // irreversibly discard line breaks and indentation for `pre`.
            // Normal-flow collapsing is performed by layout instead.
            parent.AppendChild(new DomText(data));
        }

        /// <summary>
        /// Relocates non-whitespace text that occurs in the table insertion
        /// context but outside any row/cell.  Netscape-era HTML recovery
        /// foster-parented this text before the nearest table rather than
        /// manufacturing a phantom row/cell.  This is intentionally narrow:
        /// text inside TD/TH remains normal cell content, and whitespace-only
        /// runs between rows remain invisible.
        /// </summary>
        private bool TryFosterParentStrayTableText(string data)
        {
            if (_open.Count == 0 || _current == null)
                return false;
            if (_current.TagName is "script" or "style" or "noscript" or "xml" or
                "comment" or "noembed" or "nolayer")
                return false;
            var openTable = _open.FirstOrDefault(element => element.TagName == "table");
            if (openTable != null && !IsWithinElement(_current, openTable))
                return false;

            if (IsAllHtmlWhitespace(data))
            {
                // Only suppress whitespace in the actual row-group/table gap;
                // ordinary whitespace elsewhere must continue through the
                // normal collapsing path below.
                foreach (var e in _open)
                {
                    if (e.TagName is "td" or "th" or "tr") return false;
                    if (e.TagName == "caption" || e.TagName == "colgroup") return false;
                    if (e.TagName is "table" or "tbody" or "thead" or "tfoot")
                        return true;
                }
                return false;
            }

            DomElement? table = null;
            foreach (var e in _open)
            {
                // A cell/row above the nearest table means this text belongs
                // to that cell/row, not to the table's foster-parent area.
                if (e.TagName is "td" or "th" or "tr")
                    return false;

                if (e.TagName == "caption" || e.TagName == "colgroup")
                    return false;

                if (e.TagName == "table")
                {
                    table = e;
                    break;
                }
            }

            if (table == null || table.Parent == null)
                return false;

            // Collapse ASCII HTML whitespace exactly as ordinary text does,
            // but insert the resulting run before the table so it participates
            // in normal block flow outside the table grid.
            var sb = new StringBuilder(data.Length);
            bool lastWasWhitespace = false;
            foreach (char c in data)
            {
                if (IsHtmlWhitespace(c))
                {
                    if (!lastWasWhitespace)
                    {
                        sb.Append(' ');
                        lastWasWhitespace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    lastWasWhitespace = false;
                }
            }

            string fostered = sb.ToString();
            if (fostered.Length == 0)
                return true;

            var textNode = new DomText(fostered);
            table.Parent.InsertBefore(textNode, table);
            return true;
        }

        private bool TryFosterParentStrayTableElement(DomElement element)
        {
            if (_open.Count == 0 || _current == null ||
                element.TagName is "table" or "tbody" or "thead" or "tfoot" or
                    "tr" or "td" or "th" or "caption" or "colgroup" or "col")
                return false;

            var openTable = _open.FirstOrDefault(openElement => openElement.TagName == "table");
            if (openTable != null && !IsWithinElement(_current, openTable))
                return false;

            DomElement? table = null;
            foreach (var openElement in _open)
            {
                if (openElement.TagName is "td" or "th" or "tr" or "caption" or "colgroup")
                    return false;
                if (openElement.TagName == "table")
                {
                    table = openElement;
                    break;
                }
            }

            if (table?.Parent is not { } parent)
                return false;
            parent.InsertBefore(element, table);
            return true;
        }

        private static bool IsWithinElement(DomElement element, DomElement ancestor)
        {
            for (DomElement? current = element; current != null; current = current.Parent as DomElement)
                if (ReferenceEquals(current, ancestor))
                    return true;
            return false;
        }

        private bool IsInsideFrameset()
        {
            foreach (var e in _open)
            {
                if (e.TagName == "frameset") return true;
                if (e.TagName == "noframes") return false;
            }
            return false;
        }

        private static bool IsHtmlWhitespace(char c) =>
            c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

        private static bool IsAllHtmlWhitespace(string s)
        {
            foreach (char c in s)
                if (!IsHtmlWhitespace(c))
                    return false;
            return true;
        }

        private static bool IsVoidElement(string name) => name switch
        {
            "img" or "br" or "hr" or "input" or "param" or "wbr" or "area"
            or "col" or "basefont" or "frame" or "isindex" or "link"
            or "meta" or "base" or "spacer" or "bgsound" or "embed"
            // HTML 4.01 KEYGEN: a form control emitted as a self-contained
            // challenge/key pair — never has content.  SERVER is the old
            // Netscape Commerce-server side-include tag: same shape, parse
            // and ignore.
            or "keygen" or "server" => true,
            _ => false
        };
    }

    // ─────────────────────────────────────────────────────────────────────
    // Quirks mode from DOCTYPE
    // ─────────────────────────────────────────────────────────────────────

    // https://html.spec.whatwg.org/multipage/parsing.html#the-initial-insertion-mode
    private static bool IsModernQuirksDoctype(string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return true;

        string upper = rawText.ToUpperInvariant();
        if (upper.Contains("DTD HTML 3") || upper.Contains("DTD HTML 2") ||
            upper.Contains("DTD HTML//") ||
            upper.Contains("DTD HTML 4.0 TRANSITIONAL") ||
            upper.Contains("DTD HTML 4.0 FRAMESET"))
            return true;

        bool loose401 = upper.Contains("DTD HTML 4.01 TRANSITIONAL") ||
                        upper.Contains("DTD HTML 4.01 FRAMESET");
        // These two are quirks only when the system identifier is missing.
        return loose401 && !upper.Contains(".DTD");
    }

    private static string DetermineQuirksMode(string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return "quirks";

        string upper = rawText.ToUpperInvariant();

        if (upper.Contains("HTML 3.2"))
            return "html32";
        if (upper.Contains("HTML 2.0") || upper.Contains("RFC 1866"))
            return "html20";
        if (upper.Contains("HTML 4.01") || upper.Contains("HTML 4.0") ||
            upper.Contains("XHTML"))
        {
            // HTML 4.0/4.01 come in three DTD flavours.  Strict earns the
            // standards label; Transitional and Frameset — the loose DTDs
            // that keep the presentational 3.2-era attributes, which is
            // what the 1999 pages actually copied — render in quirks mode
            // in every period browser (IE5 and NS4.7 both switched layouts
            // for them, especially without the system identifier).
            if (upper.Contains("TRANSITIONAL") || upper.Contains("FRAMESET") ||
                upper.Contains("LOOSE"))
                return "quirks";
            return "strict";
        }
        // "<!DOCTYPE html>" and friends
        if (upper.Contains("<!DOCTYPE HTML>") && !upper.Contains("DTD"))
            return "strict";
        if (upper.Contains("HTML") && upper.Contains("DTD"))
            return "quirks";
        return "quirks";
    }
}