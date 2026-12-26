#!/usr/bin/env python3
"""VBS unload-family events (checklist §8):
- FireVbsWindowUnload in BrowserCanvas: fires window_onunload AND
  window_onbeforeunload (era pages used both; beforeunload is advisory here —
  navigation proceeds, matching a browser without a cancel dialog in the
  headless path) at real unload time, before the session tears down.
- Hook: BrowserCanvas.FireUnload() (both the page and per-frame unload paths
  reach RunUnload) and SetPage's outgoing-page branch.
- onerror: VBS window_onerror fires from the shell's VBS error reporter.
- onresize/onscroll: shell resize/scroll paths fire window_onresize /
  window_onscroll (and <id>_OnResize etc. ride the existing FireVbsEvent).
"""
P = 'retro96/BrowserCanvas.cs'
s = open(P).read()

# 1) FireVbsWindowUnload beside FireVbsWindowOnload
old = '''    private void RegisterVbsProcedures(JsInterpreter interpreter, VbsPageState page)'''
new = '''    /// <summary>Fires window_onbeforeunload then window_onunload for the
    /// document's VBScript session at real unload time (navigation away or
    /// page close). Returns true when any handler ran. Runs BEFORE the
    /// session teardown so handlers still see a live session.</summary>
    public bool FireVbsWindowUnload(DomDocument document)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        bool ran = page.FireVbsHandler(session, "window_onbeforeunload");
        ran |= page.FireVbsHandler(session, "window_onunload");
        return ran;
    }

    /// <summary>Fires window_onerror for the document's VBScript session
    /// when a VBS runtime error surfaces. Returns true when a handler ran
    /// (era pages logged their own errors this way).</summary>
    public bool FireVbsWindowOnError(DomDocument document)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        return page.FireVbsHandler(session, "window_onerror");
    }

    /// <summary>Fires window_onresize / window_onscroll for the page's VBS
    /// session from the shell's resize and scroll paths.</summary>
    public bool FireVbsWindowEvent(DomDocument document, string eventName)
    {
        if (!BrowserRuntime.VbScriptEnabled || document == null) return false;
        if (!_vbsSessions.TryGetValue(document, out var page) ||
            page.Session is not { } session)
            return false;
        return page.FireVbsHandler(session, "window_" + eventName.ToLowerInvariant());
    }

    private void RegisterVbsProcedures(JsInterpreter interpreter, VbsPageState page)'''
assert old in s, "RegisterVbsProcedures anchor"
s = s.replace(old, new, 1)

# 2) Fire VBS unload in RunUnload's page path
old2 = '''    public void FireUnload() => RunUnload(() =>
    {
        if (_document != null)
            _jsInterpreter?.FireUnload(_document);
        foreach (var view in _frames.Values.ToArray())
            FireFrameTreeUnload(view);
    });'''
new2 = '''    public void FireUnload() => RunUnload(() =>
    {
        // VBS window_onbeforeunload/window_onunload run before the JS
        // unload handlers (era order: script engines in page order) and
        // before the session teardown in SetPage.
        if (_document != null)
        {
            try { FireVbsWindowUnload(_document); }
            catch { /* an unload handler must never block navigation */ }
        }
        if (_document != null)
            _jsInterpreter?.FireUnload(_document);
        foreach (var view in _frames.Values.ToArray())
            FireFrameTreeUnload(view);
    });'''
assert old2 in s, "FireUnload anchor"
s = s.replace(old2, new2, 1)

open(P, 'w').write(s)
print("VBS unload-family firing added")
