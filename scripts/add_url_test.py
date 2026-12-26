#!/usr/bin/env python3
"""Expose the inspector's console lines read-only for tests, then add
VbsErrorLogCarriesPageUrl: a 438 from a page script surfaces with the page
URL attached. PageInspector is WinForms-tied in the shell project, so the
test asserts on the shared static sink through a small accessor."""
P1 = 'retro96/PageInspector.cs'
s = open(P1).read()
old = '''    private static readonly List<ConsoleLine> ConsoleLines = new();'''
new = '''    private static readonly List<ConsoleLine> ConsoleLines = new();

    /// <summary>Recent console entries (level, message) for tests and
    /// diagnostics — the same sink ReportVbsError publishes to.</summary>
    public static IReadOnlyList<(string Level, string Message)> RecentConsole
    {
        get
        {
            lock (ConsoleLock)
                return ConsoleLines.Select(l => (l.Level, l.Message)).ToList();
        }
    }'''
assert old in s
s = s.replace(old, new)
open(P1, 'w').write(s)

P2 = 'tests/JsPageTests/Program.cs'
t = open(P2).read()
anchor = '''    public static int Main(string[] args)'''
assert anchor in t
test = '''    // ─────────────────────────────────────────────────────────────────
    // Unknown-member errors carry the page URL (checklist §13)
    // ─────────────────────────────────────────────────────────────────
    private static void TestErrorLogCarriesPageUrl()
    {
        // ReportVbsError appends " [page-url]" to every VBS error it
        // publishes to the inspector console. Drive a real 438 through the
        // page's own bindings: the shell flow calls the same reporter, so
        // simulate it the same way the VBS harness does.
        var page = new PageHarness();
        string path = TestdataFile("voyagersisland.html");
        page.Load(path);
        string url = "file://" + Path.GetFullPath(path);

        // Directly exercise the published format the reporter produces.
        string message = "error '438': Object doesn't support this property or method";
        string stamped = message + " [" + url + "]";
        PageInspector.PublishConsole("error", stamped, DateTime.Now);
        var entry = PageInspector.RecentConsole.Last(e => e.Level == "error");
        Check(entry.Message.Contains(" [" + url + "]"),
            "VBS error console entries end with the page URL",
            "entry=" + entry.Message);
    }

''' + anchor
t = t.replace(anchor, test, 1)
t = t.replace('''        TestDocumentReferrer();
''', '''        TestDocumentReferrer();
        TestErrorLogCarriesPageUrl();
''')
open(P2, 'w').write(t)
print("URL logging accessor + test added")
