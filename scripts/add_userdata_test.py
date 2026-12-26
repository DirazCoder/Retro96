#!/usr/bin/env python3
"""TestUserDataBehavior in JsPageTests: addBehavior('#default#userData'),
setAttribute, save, then a FRESH harness load of a second page calling
load() and getAttribute — persistence across page loads + XMLDocument
existence + removeAttribute."""
P = 'tests/JsPageTests/Program.cs'
s = open(P).read()

anchor = '''    public static int Main(string[] args)'''
assert anchor in s
test = '''    // ─────────────────────────────────────────────────────────────────
    // userData behavior persistence (checklist §12)
    // ─────────────────────────────────────────────────────────────────
    private static void TestUserDataBehavior()
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "jpagetests-ud-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string page1 = Path.Combine(dir, "store.htm");
            string page2 = Path.Combine(dir, "read.htm");
            File.WriteAllText(page1,
                "<html><body><div id=\\"d\\">x</div>" +
                "<script>var d = document.getElementById('d');" +
                "d.addBehavior('#default#userData');" +
                "d.load('mystore');" +
                "d.setAttribute('visits', '42');" +
                "d.setAttribute('name', 'tester');" +
                "d.save('mystore');</script></body></html>");
            File.WriteAllText(page2,
                "<html><body><div id=\\"d\\">y</div>" +
                "<script>var d = document.getElementById('d');" +
                "d.addBehavior('#default#userData');" +
                "window.okLoad = d.load('mystore');" +
                "window.v1 = d.getAttribute('visits');" +
                "window.v2 = d.getAttribute('name');</script></body></html>");

            var a = new PageHarness();
            a.Load(page1);
            var b = new PageHarness();
            b.Load(page2);

            string J2(string code)
            {
                var v = b.Eval(code);
                return v.Type == JsType.String ? v.GetString() : v.ToJsString();
            }

            Check(J2("window.okLoad") == "true", "load() returns true for a saved store",
                "got " + J2("window.okLoad"));
            Check(J2("window.v1") == "42",
                "getAttribute reads the persisted value across page loads",
                "got " + J2("window.v1"));
            Check(J2("window.v2") == "tester",
                "second attribute persisted too", "got " + J2("window.v2"));

            // removeAttribute + save + reload clears it.
            b.Eval("d.removeAttribute('visits'); d.save('mystore');");
            string gone = J2("(function(){ d.load('mystore'); return d.getAttribute('visits'); })()");
            Check(gone == "null", "removeAttribute persisted: value gone after re-load",
                "got " + gone);

            // XMLDocument is an object (era pages probed it).
            Check(J2("typeof document.getElementById('d').XMLDocument") == "object",
                "XMLDocument exposed on userData elements",
                "got " + J2("typeof document.getElementById('d').XMLDocument"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

''' + anchor
s = s.replace(anchor, test, 1)
s = s.replace('''        TestFormTableDomSurface();
''', '''        TestFormTableDomSurface();
        TestUserDataBehavior();
''')
open(P, 'w').write(s)
print("TestUserDataBehavior added")
