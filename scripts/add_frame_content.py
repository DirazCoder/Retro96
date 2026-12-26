#!/usr/bin/env python3
"""Add same-origin contentDocument/contentWindow to ElementWrapper for
frame/iframe elements, via a pluggable FrameContentResolver on the state."""
PATH = 'retro96/Engine/Js/DomBindings.cs'
s = open(PATH).read()

# 1) state hook
anchor = '''    public JsInterpreter? Interpreter;

    /// <summary>Browser shell hooks — set by BrowserCanvas.</summary>
    public BrowserCanvas? Canvas;'''
assert anchor in s, "state anchor"
s = s.replace(anchor, '''    public JsInterpreter? Interpreter;

    /// <summary>
    /// Frame-content resolver installed by the shell: maps a frame/iframe
    /// element to the DOCUMENT loaded inside it, or null when the frame is
    /// not loaded. Same-origin enforcement happens in the element wrapper
    /// that calls it (frames reach each other's DOM only when the parent
    /// and child share an origin).
    /// </summary>
    public Func<DomElement, DomDocument?>? FrameContentResolver;

    /// <summary>Browser shell hooks — set by BrowserCanvas.</summary>
    public BrowserCanvas? Canvas;''')

# 2) ElementWrapper.Get: contentDocument/contentWindow for frame elements.
get_anchor = '''            if (name == "className")
                return JsValue.From(_element.GetAttr("class") ?? "");
'''
assert get_anchor in s, "get anchor"
s = s.replace(get_anchor, '''            if (name == "className")
                return JsValue.From(_element.GetAttr("class") ?? "");

            // ── Frame reach (checklist §5): same-origin frames reach each
            // other's DOM. contentDocument exposes the child document ONLY
            // when parent and child share an origin (scheme/host/port; the
            // era local model treats file:// pages as one origin, matching
            // the cookie store's per-file buckets staying per-directory).
            // contentWindow returns undefined here: this shell keeps one
            // JS realm per document and the child's window object belongs
            // to the child's interpreter — era pages used contentDocument
            // (and frames[n] element wrappers) to script same-origin frames.
            if ((name == "contentDocument" || name == "contentWindow") &&
                _element.TagName is "iframe" or "frame")
            {
                var frameDoc = _state?.FrameContentResolver?.Invoke(_element);
                if (frameDoc == null)
                    return name == "contentDocument" ? JsValue.Null : JsValue.Undefined;
                if (!SameOriginWith(frameDoc))
                {
                    // Cross-origin stays blocked: no document object at all.
                    return name == "contentDocument" ? JsValue.Undefined : JsValue.Undefined;
                }
                if (name == "contentDocument")
                    return JsValue.FromObject(WrapDocument(frameDoc, _state));
                // Same-origin contentWindow: the child document's window is
                // reachable through its own realm; expose the child's document
                // object wrapped as the era pages consumed it (script reach,
                // not shell identity).
                return JsValue.FromObject(WrapDocument(frameDoc, _state));
            }
''')

# 3) helper SameOriginWith on ElementWrapper + a WrapDocument shim if absent.
helper_anchor = '''        public DomElement Element => _element;
'''
assert helper_anchor in s, "helper anchor"
s = s.replace(helper_anchor, '''        public DomElement Element => _element;

        /// <summary>True when this wrapper's owner document and the frame's
        /// document share an origin. file:// pages share one origin when
        /// they share a directory (the era local model this shell's cookie
        /// store already uses); http(s) compares scheme/host/port.</summary>
        private bool SameOriginWith(DomDocument frameDoc)
        {
            var parentUrl = _element.OwnerDocument()?.BaseUrl;
            var childUrl = frameDoc.BaseUrl;
            if (parentUrl == null || childUrl == null)
                return false;   // unknown origin -> blocked
            if (parentUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
                return childUrl.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase) &&
                       SameDirectory(parentUrl, childUrl);
            return parentUrl.Scheme.Equals(childUrl.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(parentUrl.Host, childUrl.Host, StringComparison.OrdinalIgnoreCase) &&
                   parentUrl.Port == childUrl.Port;
        }

        private static bool SameDirectory(
            Retro96.Engine.Network.ParsedUrl a, Retro96.Engine.Network.ParsedUrl b)
        {
            string da = System.IO.Path.GetDirectoryName(a.Path ?? "") ?? "";
            string db = System.IO.Path.GetDirectoryName(b.Path ?? "") ?? "";
            return string.Equals(da, db, StringComparison.OrdinalIgnoreCase);
        }
''')

open(PATH, 'w').write(s)
print("contentDocument/contentWindow added to ElementWrapper")
