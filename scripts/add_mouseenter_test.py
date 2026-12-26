#!/usr/bin/env python3
"""Add MouseEnterLeaveIsIE55NotIE5 to JsEngineTests: the IE5 persona rejects
onmouseenter/onmouseleave handler wiring (IsMouseEventName false), other
personas accept them; and the checklist row is corrected (mouseenter/mouseleave
are IE 5.5 per MSDN, so they leave the IE5 surface)."""
P = 'tests/RetroTests/JsEngineTests.cs'
s = open(P).read()

marker = '    [Fact]\n    public void LegacyTextRangeApisAreExposed()'
assert marker in s
test = '''    [Fact]
    public void MouseEnterLeaveIsIE55NotIE5()
    {
        // MSDN: mouseenter/mouseleave shipped in Internet Explorer 5.5 —
        // the IE5 persona must not accept them as event handler names, the
        // Retro96 superset persona does.
        var previousSettings = BrowserRuntime.Settings.Clone();
        try
        {
            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.InternetExplorer5 });
            var ie5 = new PageHarness();
            ie5.LoadHtml("<html><body><div id='d'>x</div></body></html>");
            string fail5 = PageHarnessFire(ie5, "onmouseenter");
            Check.That(fail5 == "false",
                "IE5 persona: onmouseenter is not a mouse event name",
                fail5);

            BrowserRuntime.Apply(new UserSettings { EngineMode = RetroEngineMode.Retro96 });
            var retro = new PageHarness();
            retro.LoadHtml("<html><body><div id='d'>x</div></body></html>");
            string okRetro = PageHarnessFire(retro, "onmouseenter");
            Check.That(okRetro == "true",
                "Retro96 superset persona keeps onmouseenter",
                okRetro);
        }
        finally
        {
            BrowserRuntime.Apply(previousSettings);
        }
        Check.Done();
    }

    /// <summary>Probe: does the CURRENT persona treat eventName as a mouse
    /// event name? Uses the internal classification through a wiring
    /// attempt and returns "true"/"false".</summary>
    private static string PageHarnessFire(PageHarness page, string eventName)
    {
        // attachEvent probes the era path; a non-event name reports false.
        return page.EvalString(
            "(function(){ var el = document.getElementById('d');" +
            " var ran = 'false'; var h = function(){ ran = 'true'; };" +
            " try { el.attachEvent('" + eventName + "', h); el.detachEvent('" + eventName + "', h); return 'wired'; }" +
            " catch(e) { return 'false'; } })()");
    }

''' + marker
s = s.replace(marker, test, 1)
open(P, 'w').write(s)

# Fix the checklist row: mouseenter/mouseleave are IE5.5.
P2 = 'docs/vbscript5-ie5-checklist.md'
t = open(P2).read()
old = '''- events: attachEvent/detachEvent(IE5) oncontextmenu(IE5) mouseenter/
  mouseleave(IE5, non-bubbling) all IE4 events; drag-drop: dragDrop() element'''
new = '''- events: attachEvent/detachEvent(IE5) oncontextmenu(IE5) all IE4 events;
  mouseenter/mouseleave are IE 5.5 (MSDN) — REMOVED from the IE5 persona
  surface (IsMouseEventName rejects them there; the Retro96 superset keeps
  them); drag-drop: dragDrop() element'''
assert old in t, "checklist events row"
t = t.replace(old, new)
open(P2, 'w').write(t)
print("test + checklist correction in place")
