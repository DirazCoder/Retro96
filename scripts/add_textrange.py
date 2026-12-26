#!/usr/bin/env python3
"""Real TextRange surface (checklist row 158).

Model (era TextRange on a block element, simplified to the shell's text):
- The range is (root element, character offsets [start, end)) over the root's
  concatenated text-node content.
- createTextRange() on body/element: root = that element, start=end=0.
- moveToElementText(el): re-root + collapse to element start.
- collapse(toStart|toEnd): IE 'true'/'false' (string or bool).
- moveStart/moveEnd('character'|'word', n): shift the offset (word = to the
  next whitespace boundary); returns the ACTUAL offset moved (IE contract).
- findText(s): search from start; hit -> end = start+found.length, true;
  miss -> false.
- select(): make the shell's page selection this range via canvas
  SelectTextRange(root, start, end) (new internal API; stub canvas no-ops).
- expand('word'|'textedit'): snap to word boundaries / whole element text.
- text read/write: get the substring; a write REPLACES the range's text in
  the DOM (pasteHTML does markup; text write is plain text).
- htmlText read: substring with markup preserved (inner text of covered nodes).
- pasteHTML(html): replace range content with parsed markup.
- compareEndPoints/setEndPoint('StartToEnd' etc., other): offset math.
- document.selection.createRange(): range over the CURRENT page selection
  (falls back to a collapsed range at the selection anchor; empty -> false
  from selection.createRange? era returns a collapsed range; type: 'None').
"""
P = 'retro96/Engine/Js/DomBindings.cs'
s = open(P).read()

old = s[s.find('    private sealed class LegacyTextRangeObject : JsObject'):
        s.find('    /// <summary>new Image().src = "..." — starts the preload fetch.</summary>')]
assert 'public override JsValue Get(string name)' in old

new_class = '''    private sealed class LegacyTextRangeObject : JsObject
    {
        private DomElement? _root;
        private readonly BrowserCanvas? _canvas;
        private readonly JsScope _scope;
        private readonly DocumentBindingsState? _state;
        private readonly bool _useSelection;

        // Real character range over _root's text content (checklist §9):
        // [Start, End) offsets into the concatenated text of the subtree.
        private int _start;
        private int _end;

        public LegacyTextRangeObject(DomElement? root, BrowserCanvas? canvas, JsScope scope,
                                     DocumentBindingsState? state, bool useSelection)
        {
            _root = root;
            _canvas = canvas;
            _scope = scope;
            _state = state;
            _useSelection = useSelection;
            Class = "TextRange";
            if (useSelection)
            {
                // A selection-backed range starts collapsed at the anchor.
                _start = 0;
                _end = 0;
            }
        }

        /// <summary>Concatenated text of the root subtree (era TextRange
        /// works over the element's rendered text).</summary>
        private string RootText => _root?.InnerText ?? "";

        private static int Clamp(int v, int lo, int hi) =>
            v < lo ? lo : (v > hi ? hi : v);

        public override JsValue Get(string name)
        {
            if (name.Equals("text", StringComparison.OrdinalIgnoreCase))
            {
                if (_useSelection)
                    return JsValue.From(_canvas!.GetDomSelectionText() ?? "");
                string t = RootText;
                int lo = Clamp(Math.Min(_start, _end), 0, t.Length);
                int hi = Clamp(Math.Max(_start, _end), 0, t.Length);
                return JsValue.From(t[lo..hi]);
            }

            if (name.Equals("htmlText", StringComparison.OrdinalIgnoreCase))
                return JsValue.From(RootText[
                    (Clamp(Math.Min(_start, _end), 0, RootText.Length))..
                    (Clamp(Math.Max(_start, _end), 0, RootText.Length))]);

            if (name.Equals("parentElement", StringComparison.OrdinalIgnoreCase))
                return _root == null || _state == null ? JsValue.Null
                    : JsValue.FromObject(WrapElement(_root, _state));

            if (name.Equals("moveToElementText", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (args.Length > 0 && args[0].Type == JsType.Object &&
                        args[0].GetObjectOrFunction() is ElementWrapper wrapper)
                    {
                        _root = wrapper.Element;
                        _start = _end = 0;
                    }
                    return JsValue.Undefined;
                }, _scope, "moveToElementText"));

            if (name.Equals("duplicate", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    var copy = new LegacyTextRangeObject(
                        _root, _canvas, _scope, _state, _useSelection)
                    { _start = _start, _end = _end };
                    return JsValue.FromObject(copy);
                }, _scope, "duplicate"));

            if (name.Equals("collapse", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    // collapse(true) -> start; collapse(false)/no-arg -> end.
                    bool toStart = args.Length > 0 && args[0].ToJsString()
                        .Equals("true", StringComparison.OrdinalIgnoreCase);
                    _start = _end = toStart
                        ? Math.Min(_start, _end)
                        : Math.Max(_start, _end);
                    return JsValue.Undefined;
                }, _scope, "collapse"));

            if (name.Equals("moveStart", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("moveEnd", StringComparison.OrdinalIgnoreCase))
            {
                bool isStart = name.Equals("moveStart", StringComparison.OrdinalIgnoreCase);
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string unit = args.Length > 0 ? args[0].ToJsString().ToLowerInvariant()
                                                  : "character";
                    int count = args.Length > 1 ? (int)args[1].ToNumberLike() : 1;
                    string t = RootText;
                    int cur = isStart ? Math.Min(_start, _end) : Math.Max(_start, _end);
                    int moved = 0;
                    if (unit == "character")
                    {
                        int target = Clamp(cur + count, 0, t.Length);
                        moved = target - cur;
                        cur = target;
                    }
                    else if (unit == "word")
                    {
                        // Move by whitespace-delimited words; sign = direction.
                        int dir = Math.Sign(count);
                        for (int i = 0; i < Math.Abs(count); i++)
                        {
                            int next = cur;
                            if (dir > 0)
                            {
                                while (next < t.Length && !char.IsWhiteSpace(t[next])) next++;
                                while (next < t.Length && char.IsWhiteSpace(t[next])) next++;
                            }
                            else
                            {
                                next = Math.Max(0, next - 1);
                                while (next > 0 && char.IsWhiteSpace(t[next])) next--;
                                while (next > 0 && !char.IsWhiteSpace(t[next - 1])) next--;
                            }
                            if (next == cur) break;
                            moved += Math.Sign(next - cur);
                            cur = next;
                        }
                    }
                    if (isStart) _start = cur; else _end = cur;
                    return JsValue.From(moved);
                }, _scope, name));
            }

            if (name.Equals("findText", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (args.Length == 0 || _root == null) return JsValue.From(false);
                    string needle = args[0].ToJsString();
                    if (needle.Length == 0) return JsValue.From(false);
                    string t = RootText;
                    int from = Clamp(Math.Min(_start, _end), 0, t.Length);
                    int idx = t.IndexOf(needle, from, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) return JsValue.From(false);
                    _start = idx;
                    _end = idx + needle.Length;
                    return JsValue.From(true);
                }, _scope, "findText"));

            if (name.Equals("expand", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    string unit = args.Length > 0 ? args[0].ToJsString().ToLowerInvariant()
                                                  : "word";
                    string t = RootText;
                    if (unit == "textedit")
                    {
                        _start = 0;
                        _end = t.Length;
                        return JsValue.From(true);
                    }
                    // word: snap both ends to whitespace boundaries.
                    int lo = Clamp(Math.Min(_start, _end), 0, t.Length);
                    int hi = Clamp(Math.Max(_start, _end), 0, t.Length);
                    while (lo > 0 && !char.IsWhiteSpace(t[lo - 1])) lo--;
                    while (hi < t.Length && !char.IsWhiteSpace(t[hi])) hi++;
                    bool grew = lo != Math.Min(_start, _end) || hi != Math.Max(_start, _end);
                    _start = lo;
                    _end = hi;
                    return JsValue.From(grew || (hi > lo));
                }, _scope, "expand"));

            if (name.Equals("select", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (_root != null)
                        _canvas?.SelectTextRange(_root,
                            Clamp(Math.Min(_start, _end), 0, RootText.Length),
                            Clamp(Math.Max(_start, _end), 0, RootText.Length));
                    return JsValue.Undefined;
                }, _scope, "select"));

            if (name.Equals("pasteHTML", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    // Without a root there is nothing to paste into.
                    if (_root == null || _state == null) return JsValue.Undefined;
                    string html = args.Length > 0 ? args[0].ToJsString() : "";
                    string t = RootText;
                    int lo = Clamp(Math.Min(_start, _end), 0, t.Length);
                    int hi = Clamp(Math.Max(_start, _end), 0, t.Length);
                    ReplaceRange(_root, t, lo, hi, html, markup: true);
                    _start = _end = lo;   // collapsed after the paste
                    return JsValue.Undefined;
                }, _scope, "pasteHTML"));

            if (name.Equals("setEndPoint", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    // setEndPoint('StartToEnd'|'EndToStart', other): align my
                    // start/end with the other range's end/start (same root
                    // only — cross-root is a no-op, era could only do it
                    // within one text edit session anyway).
                    if (args.Length > 1 &&
                        args[1].Type == JsType.Object &&
                        args[1].GetObjectOrFunction() is LegacyTextRangeObject other)
                    {
                        string how = args[0].ToJsString().ToLowerInvariant();
                        if (how.Contains("tostart"))
                            _start = other._end;
                        else if (how.Contains("toend"))
                            _end = other._start;
                    }
                    return JsValue.Undefined;
                }, _scope, "setEndPoint"));

            if (name.Equals("compareEndPoints", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    if (args.Length > 1 &&
                        args[1].Type == JsType.Object &&
                        args[1].GetObjectOrFunction() is LegacyTextRangeObject other)
                    {
                        string how = args[0].ToJsString().ToLowerInvariant();
                        int mine = how.StartsWith("start") ? Math.Min(_start, _end)
                                                             : Math.Max(_start, _end);
                        int theirs = how.EndsWith("tostart") || how.EndsWith("start")
                            ? Math.Min(other._start, other._end)
                            : Math.Max(other._start, other._end);
                        return JsValue.From(Math.Sign(mine - theirs));
                    }
                    return JsValue.From(0);
                }, _scope, "compareEndPoints"));

            // text WRITE path goes through Set().
            return base.Get(name);
        }

        public override void Set(string name, JsValue value)
        {
            if (name.Equals("text", StringComparison.OrdinalIgnoreCase) && !_useSelection)
            {
                // A text write replaces the range's content with plain text.
                if (_root != null)
                {
                    string t = RootText;
                    int lo = Clamp(Math.Min(_start, _end), 0, t.Length);
                    int hi = Clamp(Math.Max(_start, _end), 0, t.Length);
                    string plain = value.Type == JsType.String
                        ? value.GetString()
                        : value.ToJsString();
                    ReplaceRange(_root, t, lo, hi, plain, markup: false);
                    _start = _end = lo + plain.Length;
                }
                return;
            }
            base.Set(name, value);
        }

        /// <summary>Replaces [lo,hi) of the root's text with new content.
        /// The DOM side keeps it simple and robust: the root's children are
        /// replaced by (leading text, replacement, trailing text); markup
        /// replacements splice parsed inline nodes in place.</summary>
        private void ReplaceRange(DomElement root, string text, int lo, int hi,
                                  string replacement, bool markup)
        {
            string lead = lo > 0 ? text[..lo] : "";
            string tail = hi < text.Length ? text[hi..] : "";

            var children = root.Children.ToList();
            foreach (var child in children)
                root.RemoveChild(child);

            if (lead.Length > 0)
                root.AppendChild(new DomText(lead));
            if (replacement.Length > 0)
            {
                if (markup && root.OwnerDocument() is { } doc && doc.BaseUrl != null)
                {
                    var parsed = HtmlParser.Parse("<div>" + replacement + "</div>",
                        doc.BaseUrl, new Engine.Network.CookieStore());
                    var holder = parsed.ElementDescendants()
                        .FirstOrDefault(e => e.TagName == "div");
                    if (holder != null)
                        foreach (var child in holder.Children.ToList())
                            root.AppendChild(child);
                }
                else
                {
                    root.AppendChild(new DomText(replacement));
                }
            }
            if (tail.Length > 0)
                root.AppendChild(new DomText(tail));
        }
    }

'''
s = s.replace(old, new_class)

# Document.selection gains type/clear + createRange stays live.
old_sel = s[s.find('    private sealed class LegacySelectionObject : JsObject'):
            s.find('    private sealed class LegacyTextRangeObject : JsObject')]
new_sel = '''    private sealed class LegacySelectionObject : JsObject
    {
        private readonly BrowserCanvas _canvas;
        private readonly JsScope _scope;
        private readonly DocumentBindingsState _state;

        public LegacySelectionObject(BrowserCanvas canvas, JsScope scope, DocumentBindingsState state)
        {
            _canvas = canvas;
            _scope = scope;
            _state = state;
            Class = "IHTMLSelectionObject";
        }

        public override JsValue Get(string name)
        {
            if (name.Equals("createRange", StringComparison.OrdinalIgnoreCase))
            {
                return JsValue.FromFunction(new JsFunction((self, args) =>
                    JsValue.FromObject(new LegacyTextRangeObject(
                        null, _canvas, _scope, _state, useSelection: true)),
                    _scope, "createRange"));
            }
            if (name.Equals("empty", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("clear", StringComparison.OrdinalIgnoreCase))
                return JsValue.FromFunction(new JsFunction((self, args) =>
                {
                    _canvas.ClearPageSelection();
                    return JsValue.Undefined;
                }, _scope, name));
            if (name.Equals("type", StringComparison.OrdinalIgnoreCase))
            {
                // 'Text' when something is selected, 'None' otherwise (IE5).
                return JsValue.From(_canvas.GetDomSelectionText().Length > 0
                    ? "Text" : "None");
            }
            return base.Get(name);
        }
    }

'''
s = s.replace(old_sel, new_sel)
open(P, 'w').write(s)
print("real TextRange + selection surface in place")
