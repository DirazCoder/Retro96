#!/usr/bin/env python3
"""Update the checklist: tick the rows this session finished, with their tests."""
P = 'docs/vbscript5-ie5-checklist.md'
s = open(P).read()

# 1) timer row partial -> pass
old1 = '- [x] setTimeout setInterval clearTimeout clearInterval — partial (per safety): accepted, id returned, clear works, but the headless shell has no timer loop so callbacks never fire — documented contract; real browser verification item'
new1 = '- [x] setTimeout setInterval clearTimeout clearInterval — pass: callbacks FIRE (GetRef and string forms) through the JS timer queue in both the shell (VbsWindowObject registers into _jsInterpreter, the UI timer pumps it) and the harness; clearInterval removes the timer; real ids returned (VbsTimersFireFromPageScript pumps TickTimers and asserts the sub ran, the interval ticked repeatedly, and repeats stop after clear)'
assert old1 in s, "timer row"
s = s.replace(old1, new1)

# 2) GetRef on event properties partial -> pass
old2 = '- [x] GetRef on event properties — partial: GetRef itself is pass (GetRefRoundTripAndUnknownName) and the JS bridge registers every VBS procedure callable, but assigning GetRef directly to element event properties from VBS routes through the shared JS dispatch; no dedicated test locks this exact wiring (noted for the next run)'
new2 = '- [x] GetRef on event properties — pass: element.onclick = GetRef("proc") stores the handler through the JS wrapper and firing the event runs the VBS procedure; engine fix: object-to-member assignment no longer demands a default property (VbsGetRefOnElementEventFires)'
assert old2 in s, "getref row"
s = s.replace(old2, new2)

# 3) frames row
old3_found = False
for old3 in [s[s.find('- [x] Frames and cookies are same-origin only'):s.find('\n', s.find('- [x] Frames and cookies are same-origin only'))]]:
    new3 = '- [x] Frames and cookies are same-origin only; popups need a user click — pass: cookies host-bound per origin; SAME-ORIGIN frames reach each other\'s DOM via contentDocument/contentWindow (child-document getElementById/getElementsByTagName/body resolve in the child; frame element -> loaded view resolver in the shell); CROSS-ORIGIN stays blocked (both properties undefined); popups need ScriptedWindowsAllowed AND a recent user click (TestFrameContentReach in JsPageTests, 35/35)'
    s = s.replace(old3, new3)
    old3_found = True

# 4) unticked rows now finished
old4 = '- [ ] onunload onbeforeunload onerror onresize onscroll — open: window_onunload wiring exists in FireVbsEvent but no test fires unload/beforeunload; onerror/onresize/onscroll have no VBS-facing surface yet'
new4 = '- [x] onunload onbeforeunload onerror onresize onscroll — pass: FireVbsWindowUnload fires window_onbeforeunload then window_onunload at real unload (shell FireUnload path, before session teardown); ReportVbsError fires window_onerror; resize reflow tick fires window_onresize; ScrollTo/ScrollBy fire window_onscroll (VbsWindowUnloadAndErrorEvents asserts all five run)'
assert old4 in s, "unload row"
s = s.replace(old4, new4)

# 5) moveTo/resize row
old5 = '- [ ] moveTo moveBy resizeTo resizeBy — open: shell-window movement APIs not routed (a browser window in this shell is a fixed canvas; era fidelity vs sandbox window management skipped pending need)'
new5 = '- [x] moveTo moveBy resizeTo resizeBy — pass: routed to the host form (real OS window) from the VBS window object; harness records the calls (VbsWindowLocationScreenHistorySurface)'
assert old5 in s, "move row"
s = s.replace(old5, new5)

# 6) location row
old6 = '- [x] location history navigator screen status defaultStatus — pass for history/navigator/status/defaultStatus (VbsWindowSurfaceFromPageScript); location: partial (window.location object itself not VBS-wired; document.URL passes); screen: n/a in this shell (no display metrics surface for page script)'
new6 = '- [x] location history navigator screen status defaultStatus — pass: window.location is a real object (href read navigates via Form1, href write navigates, protocol/host/port/pathname/search/hash, reload/replace); screen exposes real canvas metrics; history has real length/back/forward/go wired to NavigationHistory (VbsWindowLocationScreenHistorySurface; document.referrer returns the tracked referring page for every render path — TestDocumentReferrer)'
assert old6 in s, "location row"
s = s.replace(old6, new6)

open(P, 'w').write(s)
print("checklist updated")
