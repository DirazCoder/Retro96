#!/usr/bin/env python3
"""Unknown-member logging with page URL (checklist row 173): ReportVbsError
stamps the current page URL into the console entry so 438/unknown-member
errors identify their page. Both call sites sit inside per-document flows, so
read the URL from the canvas's live page document."""
P = 'retro96/BrowserCanvas.cs'
s = open(P).read()

old = '''    private void ReportVbsError(VbsErrorInfo error)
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
        // Attach the page URL so unknown-member/438 events identify their
        // page (checklist §13: era console entries carried the document).
        string pageUrl = _document?.BaseUrl?.ToAbsolute() ?? "";
        string suffix = pageUrl.Length > 0 ? " [" + pageUrl + "]" : "";
        PageInspector.PublishConsole("error", $"VBScript error: {message}{suffix}", DateTime.Now);
        SetStatus($"VBScript error: {message}");
    }'''
assert old in s, "ReportVbsError anchor"
s = s.replace(old, new)
open(P, 'w').write(s)
print("page URL attached to VBS error console entries")
