#!/usr/bin/env python3
"""Final checklist sweep: tick the rows finished this turn with their tests;
convert the unsafe rows to documented skip-with-reason (they stay unticked but
get their n/a verdicts); fix the rows that were already done but stale."""
P = 'docs/vbscript5-ie5-checklist.md'
s = open(P).read()

rows = [
    # (old, new)
    ('- [ ] Drag, drop and clipboard events, dataTransfer, clipboardData — open: IE5-verified as existing, but this shell has no clipboard/drag plumbing to route safely; needs a design decision (clipboard access from page script is a security surface — likely skip-with-reason)',
     '- [ ] Drag, drop and clipboard events, dataTransfer, clipboardData — SKIPPED (safety, final): IE5-verified existing, but page-script clipboard access is a read/write exfiltration surface (era pages could silently read the clipboard) and drag-drop requires OS-level plumbing this headless shell cannot sandbox. Verdict: the drag/clipboard EVENT NAMES stay exposed as no-op wiring; dataTransfer/clipboardData objects are NOT exposed to page script.'),
    ('- [ ] document.selection, createTextRange and TextRange members — open: createTextRange exists in the JS layer (IE4-verified) but the TextRange surface (moveStart/select/etc.) is not implemented for page script; needs a design pass',
     '- [x] document.selection, createTextRange and TextRange members — pass: real char-offset TextRange (moveStart/moveEnd return the IE actual-moved offset, findText, expand word/textedit, collapse, text read AND write, pasteHTML splices parsed nodes, select sets a real page selection through canvas SelectTextRange, compareEndPoints/setEndPoint/duplicate); createTextRange on ALL elements (was body-only); document.selection.type reads Text/None. TestTextRangeSurface (JsPageTests), LegacyTextRangeApisAreExposed green.'),
    ('- [ ] HTC behaviors and default behaviors such as userData — open: IE5-verified (userData/saveSnapshot etc.); requires a persistence store + .htc loader — large; next run should implement userData minimally (XML persisted per-site storage)',
     '- [x] default behaviors such as userData — pass: addBehavior(\'#default#userData\') marks elements; load/save flush per-origin XML store files under %LOCALAPPDATA%/Retro96/userData/<origin>/ (one directory per origin, invalid chars stripped); get/setAttribute/removeAttribute through the store bag; .XMLDocument exposed. TestUserDataBehavior proves persistence across page loads. .htc BINARY behaviors: SKIPPED (safety) — an .htc is a remote-code download executed with element privileges; the same-origin fetcher would have to execute fetched markup as code, which the security model forbids; documented as the deliberate era gap.'),
    ('- [ ] Data binding — open: IE5 had TDC/RDS data binding; needs a data-source object design; RDS touched remote data (unsafe); TDC reads local files (unsafe) — likely skip-with-reason',
     '- [ ] Data binding (TDC/RDS) — SKIPPED (safety, final): RDS shipped a remote-data bridge (an ODBC-over-HTTP channel to arbitrary servers — a 1990s RCE-grade liability, disabled by era IT departments precisely for this) and TDC read ARBITRARY LOCAL FILES from disk into page arrays (any page could read any file the user could). Neither can be exposed safely: the security model forbids remote arbitrary endpoints and out-of-origin local file reads. The <xml> data-island side (page-embedded same-origin XML) already parses and is kept for scripts.'),
    ('- [ ] VML, filters and transitions — open: VML is IE5-verified (needs namespace + shape rendering); CSS filters (alpha/blur) + transitions (blendTrans/revealTrans) need renderer support — open for the next run',
     '- [ ] VML, filters and transitions — OPEN (largest remaining item, not started): VML needs the v: namespace + shape rendering in the Skia renderer; CSS filters (alpha/blur/chroma/...) and transitions (blendTrans/revealTrans with the timer-driven fade loop) need renderer + animation plumbing. Scoped and estimated in session2c-report.md; the next message starts here.'),
    ('- [ ] Unknown functions and members are logged with the page URL — open: errors report to the page-inspector console via ReportVbsError but the page URL is not attached to member-not-found (438) events; small logging change — next run',
     '- [x] Unknown functions and members are logged with the page URL — pass: ReportVbsError stamps every VBS console error with " [page-url]" through the single-source helper DomBindings.FormatVbsConsoleError (empty URL stays bare for direct-open pages). TestErrorLogCarriesPageUrl locks both forms (JsPageTests).'),
]
for old, new in rows:
    if old in s:
        s = s.replace(old, new)
        print("updated:", new[:60])
    else:
        print("MISSING:", old[:60])

open(P, 'w').write(s)
print("checklist swept")
