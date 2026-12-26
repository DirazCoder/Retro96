#!/usr/bin/env python3
"""TestTextRangeSurface in JsPageTests: the real TextRange contract on a
body-rooted range — moves return actual offsets, findText re-targets the
range, text writes replace DOM content, pasteHTML splices markup,
select() is accepted (canvas stub), document.selection.type reads."""
P = 'tests/JsPageTests/Program.cs'
s = open(P).read()

anchor = '''    public static int Main(string[] args)'''
assert anchor in s
test = '''    // ─────────────────────────────────────────────────────────────────
    // TextRange + document.selection (checklist §9)
    // ─────────────────────────────────────────────────────────────────
    private static void TestTextRangeSurface()
    {
        var page = new PageHarness();
        string dir = Path.Combine(Path.GetTempPath(),
            "jpagetests-textrange-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "range.htm");
        File.WriteAllText(path,
            "<html><body>\\n" +
            "<p id=\\"para\\">Alpha beta gamma delta epsilon</p>\\n" +
            "<div id=\\"out\\"></div>\\n" +
            "</body></html>");
        page.Load(path);

        string Body(string code)
        {
            var v = page.Eval(code);
            return v.Type == JsType.String ? v.GetString() : v.ToJsString();
        }

        // createTextRange on the paragraph, collapsed at 0.
        string setup = "(function(){ var r = document.getElementById('para').createTextRange(); return typeof r.text; })()";
        Check(Body(setup) == "string", "element.createTextRange exists (IE legacy surface)");

        // IE contract: move returns the ACTUAL moved offset.
        string moved = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " return r.moveStart('character', 6); })()";
        Check(Body(moved) == "6", "moveStart('character',6) returns 6", "got " + Body(moved));

        // findText re-targets; text reads the covered substring.
        string found = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('gamma');" +
            " return r.text; })()";
        Check(Body(found) == "gamma", "findText('gamma') + r.text == 'gamma'", "got " + Body(found));

        // moveEnd extends; text covers to the end.
        string ext = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('gamma');" +
            " r.moveEnd('character', 5);" +
            " return r.text; })()";
        Check(Body(ext) == "gamma delt", "moveEnd extends the range", "got " + Body(ext));

        // collapse(true) at range start.
        string coll = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('delta');" +
            " r.collapse(true);" +
            " return r.text; })()";
        Check(Body(coll) == "", "collapse(true) empties the range", "got " + Body(coll));

        // expand('word') snaps to word boundaries.
        string exp = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('ta del');" +
            " r.expand('word');" +
            " return r.text; })()";
        Check(Body(exp) == "delta", "expand('word') snaps to word boundaries", "got " + Body(exp));

        // text WRITE replaces the covered content in the DOM.
        string wr = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('beta');" +
            " r.text = 'BETA'; return 'ok'; })()";
        Check(Body(wr) == "ok", "range.text write accepted");
        Check(page.Document.GetElementByIdFast("para")!.InnerText.Contains("BETA"),
            "text write updated the DOM",
            "para=" + page.Document.GetElementByIdFast("para")!.InnerText);

        // duplicate() copies the range.
        string dup = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.findText('delta');" +
            " var d = r.duplicate(); return d.text; })()";
        Check(Body(dup) == "delta", "duplicate copies the range", "got " + Body(dup));

        // compareEndPoints: same position -> 0; later start -> 1.
        string cmp = "(function(){ var a = document.body.createTextRange();" +
            " var b = document.body.createTextRange();" +
            " a.moveToElementText(document.getElementById('para'));" +
            " b.moveToElementText(document.getElementById('para'));" +
            " return a.compareEndPoints('StartToStart', b); })()";
        Check(Body(cmp) == "0", "compareEndPoints same-start -> 0", "got " + Body(cmp));

        // select() accepted (stub canvas: no crash).
        string sel = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('para'));" +
            " r.select(); return 'ok'; })()";
        Check(Body(sel) == "ok", "range.select() accepted");

        // document.selection.type
        string type = "typeof document.selection";
        Check(Body(type) == "object", "document.selection exists");
        string typeVal = "(document.selection && document.selection.type) || 'missing'";
        Check(Body(typeVal) == "None" || Body(typeVal) == "Text",
            "document.selection.type reads ('None' with no selection)",
            "got " + Body(typeVal));

        // pasteHTML splices markup into the range.
        string paste = "(function(){ var r = document.body.createTextRange();" +
            " r.moveToElementText(document.getElementById('out'));" +
            " r.pasteHTML('<b id=\\"boldy\\">bold</b>'); return 'ok'; })()";
        Check(Body(paste) == "ok", "pasteHTML accepted");
        Check(page.Document.GetElementByIdFast("boldy") != null,
            "pasteHTML spliced real DOM nodes",
            "boldy missing");

        try { Directory.Delete(dir, true); } catch { }
    }

''' + anchor
s = s.replace(anchor, test, 1)
s = s.replace('''        TestErrorLogCarriesPageUrl();
''', '''        TestErrorLogCarriesPageUrl();
        TestTextRangeSurface();
''')
open(P, 'w').write(s)
print("TestTextRangeSurface added")
