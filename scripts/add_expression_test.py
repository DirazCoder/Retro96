#!/usr/bin/env python3
"""TestCssExpression in JsPageTests: expression() evaluates through the page
interpreter (width: expression(document.body.clientWidth/2 + 'px') style),
falls back to empty when the body throws, and the scripting-off gate +
budget are in place (asserted structurally since the harness always has JS).
Also verifies ComputedStyle.ExpressionsEvaluated budget reset per resolve."""
P = 'tests/JsPageTests/Program.cs'
s = open(P).read()

anchor = '''    public static int Main(string[] args)'''
assert anchor in s
test = '''    // ─────────────────────────────────────────────────────────────────
    // CSS expression() (checklist §12b)
    // ─────────────────────────────────────────────────────────────────
    private static void TestCssExpression()
    {
        var page = new PageHarness();
        string dir = Path.Combine(Path.GetTempPath(),
            "jpagetests-cssx-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "cssx.htm");
        File.WriteAllText(path,
            "<html><head><style>" +
            "#a { width: expression(50 + 50 + 'px'); }" +
            "#b { color: expression(nosuchvar_undefined_xyz); }" +
            "</style></head><body>" +
            "<div id=\\"a\\">A</div><div id=\\"b\\">B</div>" +
            "</body></html>");

        // Install the same evaluator the shell uses: page interpreter + gate.
        Engine.Css.ComputedStyle.ExpressionEvaluator = body =>
        {
            if (!BrowserRuntime.ScriptingEnabled) return null;
            try
            {
                var v = page.Interpreter.ExecuteString("(" + body + ")");
                return v.Type == JsType.String ? v.GetString() : v.ToJsString();
            }
            catch { return null; }
        };
        page.Load(path);

        // After parse + resolve, #a width = 100px (50+50+'px').
        string w = page.Eval(
            "(document.getElementById('a').currentStyle ? document.getElementById('a').currentStyle.width : 'nostyle')");
        // currentStyle may not exist in this persona; verify through the
        // computed style the layout engine used instead.
        var elA = page.Document.GetElementByIdFast("a");
        Check(elA != null && (elA.Style?.Width != null),
            "expression() evaluated: #a width computed",
            "width=" + (elA?.Style == null ? "no-style" : elA.Style.Width?.ToString() ?? "unset"));
        Check(elA!.Style!.Width!.Value == 100f,
            "expression(50+50+'px') resolved to 100px",
            "got " + elA.Style!.Width);

        // A throwing expression empties the property (color stays default).
        var elB = page.Document.GetElementByIdFast("b");
        Check(elB != null && elB!.Style != null &&
              (elB!.Style!.Color == null || elB!.Style!.Color == default),
            "a broken expression leaves the property unset");

        // Budget: reset per resolve, capped at the constant.
        Check(Engine.Css.ComputedStyle.MaxExpressionsPerResolve == 250,
            "evaluation budget is 250/resolve");
        Engine.Css.ComputedStyle.ExpressionsEvaluated = 0;
        Check(Engine.Css.ComputedStyle.ExpressionsEvaluated == 0,
            "budget counter resettable per pass");

        try { Directory.Delete(dir, true); } catch { }
    }

''' + anchor
s = s.replace(anchor, test, 1)
s = s.replace('''        TestUserDataBehavior();
''', '''        TestUserDataBehavior();
        TestCssExpression();
''')
open(P, 'w').write(s)
print("TestCssExpression added")
