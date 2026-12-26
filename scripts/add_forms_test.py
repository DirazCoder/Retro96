#!/usr/bin/env python3
"""TestFormTableDomSurface in JsPageTests: insertRow/deleteRow/insertCell/
deleteCell, live select.options with add/remove (incl. new Option), length
truncate, defaultValue, readOnly read+write."""
P = 'tests/JsPageTests/Program.cs'
s = open(P).read()

anchor = '''    public static int Main(string[] args)'''
assert anchor in s
test = '''    // ─────────────────────────────────────────────────────────────────
    // Forms/tables DOM surface (checklist §10)
    // ─────────────────────────────────────────────────────────────────
    private static void TestFormTableDomSurface()
    {
        var page = new PageHarness();
        string dir = Path.Combine(Path.GetTempPath(),
            "jpagetests-forms-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "forms.htm");
        File.WriteAllText(path,
            "<html><body>\\n" +
            "<table id=\\"t\\"><tr><td>one</td></tr></table>\\n" +
            "<select id=\\"s\\"><option value=\\"a\\">Alpha</option></select>\\n" +
            "<form id=\\"f\\">\\n" +
            "<input type=\\"text\\" id=\\"i1\\" value=\\"orig\\">\\n" +
            "<input type=\\"text\\" id=\\"i2\\" value=\\"locked\\" readonly>\\n" +
            "<textarea id=\\"ta\\">seed</textarea>\\n" +
            "</form></body></html>");
        page.Load(path);

        string J(string code)
        {
            var v = page.Eval(code);
            return v.Type == JsType.String ? v.GetString() : v.ToJsString();
        }

        // ── table rows/cells ──
        Check(J("var t = document.getElementById('t');" +
                " var tr = t.insertRow(-1); typeof tr.tagName") == "string" ||
              J("typeof document.getElementById('t').insertRow") == "function",
            "table.insertRow exposed");
        string rowsBefore = J("document.getElementById('t').rows.length");
        J("document.getElementById('t').insertRow(-1)");
        string rowsAfter = J("document.getElementById('t').rows.length");
        Check(rowsAfter == "2", "insertRow(-1) appends a row", rowsBefore + "->" + rowsAfter);

        string cell = J("(function(){ var tr = document.getElementById('t').rows[1];" +
                        " var td = tr.insertCell(-1); td.innerHTML = 'two'; return tr.cells[0].innerHTML; })()");
        Check(cell == "two", "insertCell(-1) appends a cell with content", "got " + cell);

        J("document.getElementById('t').deleteRow(0)");
        Check(J("document.getElementById('t').rows.length") == "1",
            "deleteRow(0) removes the first row");
        Check(J("document.getElementById('t').rows[0].cells[0].innerHTML") == "two",
            "the remaining row is the inserted one");

        string delCell = J("(function(){ var tr = document.getElementById('t').rows[0];" +
                           " tr.deleteCell(0); return tr.cells.length; })()");
        Check(delCell == "0", "deleteCell(0) removes the cell", "got " + delCell);

        // ── select.options live collection ──
        Check(J("document.getElementById('s').options.length") == "1",
            "options.length reads live", J("document.getElementById('s').options.length"));
        string added = J("(function(){ var s = document.getElementById('s');" +
                         " var o = new Option('Beta', 'b'); s.options.add(o);" +
                         " return s.options.length + '|' + s.options[1].text + '|' + s.options[1].value; })()");
        Check(added == "2|Beta|b", "options.add(new Option) appends and is readable",
            "got " + added);
        string live = J("(function(){ var s = document.getElementById('s');" +
                        " s.options.add(new Option('Gamma', 'c'));" +
                        " s.options.remove(0);" +
                        " return s.options.length + '|' + s.options[0].text; })()");
        Check(live == "2|Beta", "options.remove(0) drops the first; live re-read",
            "got " + live);
        string trunc = J("(function(){ var s = document.getElementById('s');" +
                         " s.options.length = 1; return s.options.length; })()");
        Check(trunc == "1", "options.length = 1 truncates", "got " + trunc);

        // ── defaultValue / readOnly ──
        Check(J("document.getElementById('i1').defaultValue") == "orig",
            "input.defaultValue reads the parsed value",
            "got " + J("document.getElementById('i1').defaultValue"));
        Check(J("document.getElementById('ta').defaultValue") == "seed",
            "textarea.defaultValue reads the initial content",
            "got " + J("document.getElementById('ta').defaultValue"));
        Check(J("document.getElementById('i2').readOnly") == "true",
            "readOnly reads true for readonly inputs",
            "got " + J("document.getElementById('i2').readOnly"));
        string ro = J("(function(){ document.getElementById('i1').readOnly = true;" +
                      " return document.getElementById('i1').readOnly; })()");
        Check(ro == "true", "readOnly write sticks", "got " + ro);
        string ro2 = J("(function(){ document.getElementById('i2').readOnly = false;" +
                       " return document.getElementById('i2').readOnly; })()");
        Check(ro2 == "false", "readOnly false removes the attribute", "got " + ro2);

        try { Directory.Delete(dir, true); } catch { }
    }

''' + anchor
s = s.replace(anchor, test, 1)
s = s.replace('''        TestTextRangeSurface();
''', '''        TestTextRangeSurface();
        TestFormTableDomSurface();
''')
open(P, 'w').write(s)
print("TestFormTableDomSurface added")
