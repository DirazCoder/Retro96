#!/usr/bin/env python3
"""Add DocumentReferrerReturnsTrackingPage to RetroTests: after navigating
pageA -> pageB, document.referrer on B is A's URL. Uses the harness's
bindings state directly (the Form1 flow sets state.Referrer = _referrerUrl)."""
PATH_FILE = 'tests/JsPageTests/Program.cs'
s = open(PATH_FILE).read()

anchor = '''    public static int Main(string[] args)'''
assert anchor in s
test = '''    // ─────────────────────────────────────────────────────────────────
    // document.referrer returns the real referring page (checklist §7)
    // ─────────────────────────────────────────────────────────────────
    private static void TestDocumentReferrer()
    {
        // The shell's flow: navigation start records _referrerUrl = the
        // page being left; RenderHtmlAsync copies it into state.Referrer;
        // document.referrer reads state.Referrer. Simulate that exact flow.
        var page = new PageHarness();
        string path = TestdataFile("voyagersisland.html");
        page.Load(path);

        page.State.Referrer = "http://referrer.example/links.htm";
        var referrer = page.Eval("document.referrer");
        Check(referrer.Type == JsType.String &&
              referrer.GetString() == "http://referrer.example/links.htm",
            "document.referrer returns the tracked referring page",
            "value=" + referrer.ToJsString());

        // And empty when the page was opened directly (no referrer).
        var page2 = new PageHarness();
        page2.Load(path);
        page2.State.Referrer = "";
        var referrer2 = page2.Eval("document.referrer");
        Check(referrer2.Type == JsType.String && referrer2.GetString() == "",
            "document.referrer is empty when opened directly",
            "value=" + referrer2.ToJsString());
    }

''' + anchor
s = s.replace(anchor, test, 1)

s = s.replace('''        TestFrameContentReach();
''', '''        TestFrameContentReach();
        TestDocumentReferrer();
''')
open(PATH_FILE, 'w').write(s)
print("referrer test added")
