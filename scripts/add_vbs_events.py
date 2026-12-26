#!/usr/bin/env python3
"""Wire onerror/onresize/onscroll to the VBS window events:
- ReportVbsError fires window_onerror before surfacing the error.
- OnResizeReflowTick fires window_onresize.
- ScrollTo/ScrollBy fire window_onscroll.
Then add the VBS-side test via the harness's FireVbsHandler surface."""
P = 'retro96/BrowserCanvas.cs'
s = open(P).read()

# 1) onerror from the VBS error reporter
old = '''    private void ReportVbsError(VbsErrorInfo error)
    {
        string message = error.ToString();
        PageInspector.PublishConsole("error", $"VBScript error: {message}", DateTime.Now);
        SetStatus($"VBScript error: {message}");
    }'''
new = '''    private void ReportVbsError(VbsErrorInfo error)
    {
        string message = error.ToString();
        // window_onerror sees the error first (era pages logged their own);
        // its return value does not suppress reporting in this shell.
        if (_document != null)
        {
            try { FireVbsWindowOnError(_document); }
            catch { /* the error reporter must never throw */ }
        }
        PageInspector.PublishConsole("error", $"VBScript error: {message}", DateTime.Now);
        SetStatus($"VBScript error: {message}");
    }'''
assert old in s, "ReportVbsError anchor"
s = s.replace(old, new)

# 2) onresize from the resize reflow tick
old2 = '''        _resizeReflowTimer.Stop();
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return;

        ReflowDocumentToStableViewport();'''
new2 = '''        _resizeReflowTimer.Stop();
        if (_rootBox == null || _document == null ||
            _fontCache == null || _imageCache == null || _resourceLoader == null)
            return;

        // window_onresize: the page saw a viewport resize (checklist §8).
        try { FireVbsWindowEvent(_document, "onresize"); }
        catch { /* a resize handler must never break the reflow */ }

        ReflowDocumentToStableViewport();'''
assert old2 in s, "resize tick anchor"
s = s.replace(old2, new2)

# 3) onscroll from ScrollTo and ScrollBy
old3 = '''    public void ScrollTo(int x, int y)
    {
        if (_rootBox == null) return;
        CloseMenusOnScroll();'''
new3 = '''    public void ScrollTo(int x, int y)
    {
        if (_rootBox == null) return;
        CloseMenusOnScroll();
        if (_document != null)
        {
            try { FireVbsWindowEvent(_document, "onscroll"); }
            catch { /* a scroll handler must never break scrolling */ }
        }'''
assert old3 in s, "ScrollTo anchor"
s = s.replace(old3, new3)

old4 = '''    public void ScrollBy(float dx, float dy)
    {
        float x = float.IsFinite(_scrollOffset.X) ? _scrollOffset.X + dx : dx;'''
new4 = '''    public void ScrollBy(float dx, float dy)
    {
        if (_document != null)
        {
            try { FireVbsWindowEvent(_document, "onscroll"); }
            catch { /* a scroll handler must never break scrolling */ }
        }
        float x = float.IsFinite(_scrollOffset.X) ? _scrollOffset.X + dx : dx;'''
assert old4 in s, "ScrollBy anchor"
s = s.replace(old4, new4)

open(P, 'w').write(s)
print("onerror/onresize/onscroll wired")
