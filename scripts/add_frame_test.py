#!/usr/bin/env python3
"""Fix the frame reach test: harness owns an optional FrameContentResolver
copied into the state on Load; test installs it via the harness."""
PATH_FILE = 'tests/JsPageTests/Program.cs'
s = open(PATH_FILE).read()

old = '''        public DomDocument Document = null!;
        public List<string> ScriptErrors = new();
'''
new = '''        public DomDocument Document = null!;
        public List<string> ScriptErrors = new();

        /// <summary>Optional frame-element -> child-document resolver,
        /// copied into the bindings state on Load (same-origin frame reach).</summary>
        public Func<DomElement, DomDocument?>? FrameContentResolver;
'''
assert old in s, "harness field anchor"
s = s.replace(old, new)

old2 = '''            State = new DocumentBindingsState { Interpreter = Interpreter, Canvas = Canvas };
            Interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, State);

            Document = HtmlParser.Parse(html, url, new CookieStore(),
                (doc, src, _) => RunInlineScript(doc, src));
            return Document;'''
new2 = '''            State = new DocumentBindingsState
            {
                Interpreter = Interpreter,
                Canvas = Canvas,
                FrameContentResolver = FrameContentResolver
            };
            Interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, State);

            Document = HtmlParser.Parse(html, url, new CookieStore(),
                (doc, src, _) => RunInlineScript(doc, src));
            return Document;'''
assert old2 in s, "harness load anchor"
s = s.replace(old2, new2)

i = s.find('    private static void TestFrameContentReach()')
j = s.find('    public static int Main(string[] args)')
assert i > 0 and j > i, (i, j)

body = '''    // ─────────────────────────────────────────────────────────────────
    // Same-origin frame reach vs cross-origin block (checklist §5)
    // ─────────────────────────────────────────────────────────────────
    private static void TestFrameContentReach()
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "jpagetests-frames-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string parentSame = Path.Combine(dir, "parent-same.html");
            string childSame = Path.Combine(dir, "child-same.html");
            File.WriteAllText(childSame,
                "<html><body><p id=\\"child-marker\\">from-child</p></body></html>");
            File.WriteAllText(parentSame,
                "<html><body><iframe id=\\"fr\\" src=\\"child-same.html\\" width=\\"100\\" height=\\"50\\"></iframe></body></html>");

            // Same-origin: parent file:// + child file:// in the same dir
            // (the era local model - one origin per directory, matching the
            // cookie store). The resolver parses the child page for the
            // frame element, like the shell resolves the loaded FrameView.
            var page = new PageHarness
            {
                FrameContentResolver = frameEl =>
                {
                    string src = frameEl.GetAttrOrDefault("src", "");
                    if (src.Length == 0) return null;
                    string local = Path.Combine(dir, src);
                    return File.Exists(local)
                        ? HtmlParser.Parse(File.ReadAllText(local),
                            ParsedUrl.Parse("file://" + local), new CookieStore())
                        : null;
                }
            };
            page.Load(parentSame);

            var fr = page.Document.GetElementByIdFast("fr");
            var wrapper = DomBindings.WrapElement(fr!, page.State);
            var contentDoc = wrapper.Get("contentDocument");
            Check(contentDoc.Type == JsType.Object,
                "same-origin contentDocument returns the child document object",
                "type=" + contentDoc.Type);
            if (contentDoc.Type == JsType.Object)
            {
                var getElementById = contentDoc.GetObject().Get("getElementById");
                Check(getElementById.Type == JsType.Function,
                    "child document exposes getElementById (real DOM reach)",
                    "type=" + getElementById.Type);
                var marker = contentDoc.GetObject().Get("URL");
                Check(marker.Type == JsType.String &&
                      marker.GetJsString().Contains("child-same.html"),
                    "child document carries its own URL",
                    "URL=" + (marker.Type == JsType.String ? marker.GetJsString() : "?"));
            }

            // Cross-origin: parent file://, child http://other.example.com.
            var page2 = new PageHarness
            {
                FrameContentResolver = frameEl =>
                {
                    string src = frameEl.GetAttrOrDefault("src", "");
                    if (!src.StartsWith("http")) return null;
                    return HtmlParser.Parse("<html><body><p id='x'>other</p></body></html>",
                        ParsedUrl.Parse(src), new CookieStore());
                }
            };
            string parentCross = Path.Combine(dir, "parent-cross.html");
            File.WriteAllText(parentCross,
                "<html><body><iframe id=\\"fr\\" src=\\"http://other.example.com/child.html\\" width=\\"100\\" height=\\"50\\"></iframe></body></html>");
            page2.Load(parentCross);

            var fr2 = page2.Document.GetElementByIdFast("fr");
            var wrapper2 = DomBindings.WrapElement(fr2!, page2.State);
            var crossDoc = wrapper2.Get("contentDocument");
            Check(crossDoc.Type == JsType.Undefined,
                "cross-origin contentDocument is undefined (blocked)",
                "type=" + crossDoc.Type);
            var crossWin = wrapper2.Get("contentWindow");
            Check(crossWin.Type == JsType.Undefined,
                "cross-origin contentWindow is undefined (blocked)",
                "type=" + crossWin.Type);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

'''
s = s[:i] + body + s[j:]
open(PATH_FILE, 'w').write(s)
print("test rewritten to use harness resolver")
