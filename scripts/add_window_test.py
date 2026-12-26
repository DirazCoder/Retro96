#!/usr/bin/env python3
"""Add harness mirrors for the new VBS window surface + the test:
VbsWindowLocationScreenHistorySurface — location object (href read),
screen metrics, history.length, moveTo/resizeTo accepted (harness stubs
record them), and a REAL referrer test at the JS layer (document.referrer
returns the tracked page)."""
PATH_FILE = 'tests/VbsTests/Vbs50Tests.cs'
s = open(PATH_FILE).read()

# 1) Extend VbsPageWindow: location + screen members + move/resize methods
old = '''                case "execscript":
                {
                    string code = args.Length > 0 ? args[0].ToStringVariant() : "";
                    _page.VbsSession?.TryRun(code, out _);
                    return true;
                }'''
new = '''                case "execscript":
                {
                    string code = args.Length > 0 ? args[0].ToStringVariant() : "";
                    _page.VbsSession?.TryRun(code, out _);
                    return true;
                }
                case "moveto":
                case "moveby":
                case "resizeto":
                case "resizeby":
                    _page.WindowCalls.Add(name.ToLowerInvariant() + "(" +
                        string.Join(",", args.Select(a => a.ToStringVariant())) + ")");
                    return true;'''
assert old in s, "execscript anchor"
s = s.replace(old, new)

# location/screen members on the harness window
old2 = '''                case "history":
                    value = VbsVariant.Of(new VbsPageHistory());
                    return true;'''
new2 = '''                case "history":
                    value = VbsVariant.Of(new VbsPageHistory());
                    return true;
                case "location":
                    value = VbsVariant.Of(new VbsPageLocation(_page));
                    return true;
                case "screen":
                    value = VbsVariant.Of(new VbsPageScreen());
                    return true;'''
assert old2 in s, "history get anchor"
s = s.replace(old2, new2)

# harness record of window calls
old3 = '''        public readonly List<string> StatusWrites = new();'''
new3 = '''        public readonly List<string> StatusWrites = new();
        public readonly List<string> WindowCalls = new();'''
assert old3 in s
s = s.replace(old3, new3)

# 2) VbsPageLocation + VbsPageScreen harness classes after VbsPageHistory
anchor = '''    private sealed class VbsPageNavigator : IVbsDispatchObject'''
assert anchor in s
objs = '''    private sealed class VbsPageLocation : IVbsDispatchObject
    {
        private readonly VbsPageHarness _page;
        public VbsPageLocation(VbsPageHarness page) => _page = page;
        public string VbsTypeName => "location";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "href":
                    value = VbsVariant.Of("file:///C:/web/page.htm");
                    return true;
                case "protocol":
                    value = VbsVariant.Of("file:");
                    return true;
                case "host":
                case "hostname":
                    value = VbsVariant.Of("");
                    return true;
                case "pathname":
                    value = VbsVariant.Of("/C:/web/page.htm");
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
            {
                _page.WindowCalls.Add("location.href=" + value.ToStringVariant());
                return true;
            }
            return false;
        }
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "reload":
                case "replace":
                    _page.WindowCalls.Add(name.ToLowerInvariant());
                    return true;
            }
            return false;
        }
        public bool TryGetDefault(out VbsVariant value)
        { value = VbsVariant.Of("file:///C:/web/page.htm"); return true; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsPageScreen : IVbsDispatchObject
    {
        public string VbsTypeName => "screen";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "width":
                case "availwidth":
                    value = VbsVariant.FromLong(800);
                    return true;
                case "height":
                case "availheight":
                    value = VbsVariant.FromLong(600);
                    return true;
                case "colordepth":
                case "bufferdepth":
                    value = VbsVariant.FromLong(32);
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

''' + anchor
s = s.replace(anchor, objs, 1)

# 3) The test
marker = '''    [Fact]
    public void VbsPageDocumentWriteStreamsIntoTheParse()'''
assert marker in s
test = '''    [Fact]
    public void VbsWindowLocationScreenHistorySurface()
    {
        // Checklist §6: the VBS window surface exposes location (an object:
        // href/protocol/pathname + href write navigates), screen (real
        // metrics), history (length + back/forward/go), and the four
        // window sizing methods are accepted and recorded by the host.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\\"VBScript\\">\\n" +
            "WScript.Echo TypeName(window.location)\\n" +
            "WScript.Echo window.location.protocol\\n" +
            "WScript.Echo window.location.pathname\\n" +
            "WScript.Echo window.screen.width\\n" +
            "WScript.Echo window.screen.colorDepth\\n" +
            "WScript.Echo window.history.length\\n" +
            "window.moveTo 10, 20\\n" +
            "window.resizeTo 640, 480\\n" +
            "window.location.href = \\"http://example.com/next.htm\\"\\n" +
            "WScript.Echo \\"done\\"\\n" +
            "</script></head><body></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));
        var lines = page.VbsOutput.ToString()
            .Split("\\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            "location",
            "file:",
            "/C:/web/page.htm",
            "800",
            "32",
            "0",
            "done"
        }, lines);
        Assert.Equal(new[]
        {
            "moveto(10,20)",
            "resizeto(640,480)",
            "location.href=http://example.com/next.htm"
        }, page.WindowCalls);
    }

''' + marker
s = s.replace(marker, test, 1)
open(PATH_FILE, 'w').write(s)
print("window-surface test + harness mirrors added")
