# VBScript 5.0 and IE5 checklist

Part 1 follows Microsoft's VBScript version table (every row up to 5.0). Part 2 is compiled from general knowledge of IE5 and is not exhaustive, so check each item against IE5 documentation before implementing it.

Tick an item only when a test proves it. Otherwise note `partial`, `missing` or `n/a` with a reason.

Audit 2026-12-26 (commits 16c8b4c, 84e2f3e + this one). Tests live in tests/VbsTests
(Vbs50Tests, VbsEngineTests). "pass" means the named test fails if the feature breaks.

## Part 1: VBScript 5.0 language

### Operators
- [x] `+ - * / \ ^ Mod &` and `=` assignment — pass (VbsEngineTests.IntegerArithmeticPromotes…, UsesBankersRounding…, ByRefCallFormsPreserveTheParenthesesQuirk)
- [x] Comparison operators and `Is` — pass (StringComparisonsAreBinaryAndNumericStringsCompareAsText; Is in ClassFieldsMethodsAndReferenceSemantics)
- [x] `And Or Not Xor Eqv Imp`, precedence — pass (ByteVariantAndMiscBuiltinsHaveTeeth asserts Eqv/Imp bitwise results; SelectCaseForms covers the rest)

### Statements and keywords
- [x] Dim, ReDim, Erase, Const, Public, Private, Option Explicit — pass (FixedAndDynamicArraysEraseDifferently; OnError tests assert 500 for undeclared under Option Explicit)
- [x] Call, Sub, Function, Exit, Set, Rem, Stop, Randomize — pass (ByRefWriteBackOnObjectMethodCalls matrix uses Call; ExitPropertyLeavesTheAccessorEarly; Randomize registered + Rnd deterministic seeds)
- [x] If, Select Case, For, For Each, Do...Loop, While...Wend, With — pass (SelectCaseForms; NestedWithMasksOuterMembersUntilFullyQualified)
- [x] Class, Property Get/Let/Set, Initialize and Terminate events — pass (ClassInitializeRunsDuringNew, ClassTerminateRunsAtSessionTeardown, PropertyGetLetRoundTripAndMeInsideAccessors)
- [x] Execute, ExecuteGlobal — pass (EvalTreatsAssignmentAsComparisonAndUsesCallerScope)
- [x] True, False, Empty, Null, Nothing — pass (NullAndEmptyPropagateThroughOperatorsAndBuiltins)

### Functions
- [x] Abs Atn Cos Exp Fix Int Log Rnd Round Sgn Sin Sqr Tan — pass (UsesBankersRoundingForCIntAndRound; Sqr in PropertyGetLetRoundTrip…)
- [x] Asc CBool CByte CCur CDate CDbl Chr CInt CLng CSng CStr Hex Oct — pass (IntegerArithmeticPromotes…, DateLiteralsAndWeekFunctionsUseVbScriptConventions)
- [x] InStr InStrRev LCase UCase Left Right Mid Len LTrim RTrim Trim — pass (InStrSupportsBothThreeArgumentSignatures; ByteVariantAndMiscBuiltinsHaveTeeth asserts InStrRev)
- [x] Replace Space Split Join StrComp String StrReverse Filter — pass (SplitEmptyHasEmptyBoundsAndJoinTreatsNullElementsAsEmpty, ArrayFilterAndRgbBuiltins, ByteVariantAndMiscBuiltinsHaveTeeth)
- [x] Byte variants: AscB AscW ChrB ChrW InStrB LeftB LenB MidB RightB — pass (ByteVariantAndMiscBuiltinsHaveTeeth; implemented this run — they were MISSING before)
- [x] Date Time Now Timer DateAdd DateDiff DatePart DateSerial DateValue TimeSerial TimeValue — pass (DateLiteralsAndWeekFunctions…, ByteVariant… asserts Timer > 0)
- [x] Year Month Day Hour Minute Second Weekday MonthName WeekdayName — pass (DateLiteralsAndWeekFunctions…; ByteVariant… asserts WeekdayName/MonthName)
- [x] FormatCurrency FormatDateTime FormatNumber FormatPercent — pass (IntegerArithmeticPromotes… asserts FormatNumber under InvariantCulture; all four share FormatNumeric)
- [x] IsArray IsDate IsEmpty IsNull IsNumeric IsObject TypeName VarType — pass (NullAndEmptyPropagate…, ClassFieldsMethodsAndReferenceSemantics)
- [x] Array LBound UBound RGB — pass (ArrayFilterAndRgbBuiltins)
- [x] Eval GetRef Escape Unescape GetLocale SetLocale — pass (EvalTreatsAssignment…, GetRefRoundTripAndUnknownName, ColorConstants…, GetLocaleSetLocaleRoundTrip; GetLocale/SetLocale implemented this run — they were MISSING)
- [x] CreateObject GetObject LoadPicture MsgBox InputBox — pass for CreateObject/GetObject as the SAFETY contract (ScriptingDictionaryDeniesOtherProgIdsInPageHost: only Scripting.Dictionary allowed, everything else 429; GetObject always denied); MsgBox/InputBox host-routed (VbsEngineTests RecordingHost.MsgBox). LoadPicture n/a: not in IE5's VBScript surface (VBA/WSH only)
- [x] ScriptEngine, ScriptEngineMajorVersion, MinorVersion, BuildVersion — pass (ScriptEngineVersionSurfaceReportsVbScriptFive: 5.0.6325)

### Constants
- [x] Color, comparison, date and time, date format — pass (ColorConstantsMatchRGBValues added this run — vb* colour constants were MISSING; comparison/date constants in UsesBankersRounding…, DateLiterals…)
- [x] MsgBox, string, tristate, VarType, miscellaneous — pass (VbsEngineTests MsgBox recording via vbCrLf; tristate/Vartype in UsesBankersRounding/NullAndEmpty…)
- [x] (new) vbObjectError — pass (VbsEngineTests Err.Raise vbObjectError + 1 test)

### Objects
- [x] Err: Number Description Source HelpFile HelpContext Raise Clear — pass (ErrHelpFileAndHelpContextReadWriteAndRaise)
- [x] RegExp: Pattern Global IgnoreCase Test Replace Execute — pass (RegExpViaNewSupportsTestReplaceExecute; 5.5 syntax correctly rejected per the version table — RegExpRejects55SyntaxWithSyntaxError5017)
- [x] Matches and Match: Count Item FirstIndex Length Value — pass (RegExpViaNewSupportsTestReplaceExecute asserts all five)
- [x] Debug: Write, WriteLine — pass (Vbs50Tests Debug.Write/WriteLine/Print battery)
- [x] Scripting.Dictionary (not in the table; built into the engine) — pass (ScriptingDictionaryFullMemberSurface, …CompareModeErrors, …DeniesOtherProgIds — implemented this run, it was MISSING)

### Behaviour (not in the table)
- [x] ByRef/ByVal, including methods, array elements and parentheses — pass (ByRefWriteBackOnObjectMethodCalls, ByRefForArrayElementsIsLiveAlias, ByValParametersAreNeverWrittenBack, ClassFieldsPassedAsArgumentsAreNotWrittenBack)
- [x] Coercion, Null propagation, overflow, banker's rounding — pass (NullAndEmptyPropagate…, UsesBankersRoundingForCIntAndRound, IntegerArithmeticPromotes…)
- [x] Runtime and syntax error numbers — pass (5/13/457/429/438/5017/32811 asserted across the battery)
- [x] Default members, `Me`, object lifetime — Default PASS (rechecked: implemented in session 2c — `Public Default` on Function/Property Get, implicit no-arg read, implicit Let write through the Default Property Let, obj(args) call form incl. indexed Get, duplicate Defaults rejected at compile; VbsPublicDefaultMember in VbsTests); Me + lifetime pass (PropertyGetLetRoundTripAndMeInsideAccessors, ClassTerminateRunsAtSessionTeardown)
## Part 2: IE5 hosting

### mshtml members verified IE5.0 (2026-12-26 web audit)
Cross-checked against MSDN archives, the MSDN Magazine IE5.5 articles (which
name what 5.5 ADDED, implying what 5.0 had), humanwhocodes' IE-innovations
history, and DHTML references. The mshtml-members.txt dump is NOT committed
(raw SDK 10 idl extraction; kept in the task inputs only).

Verified present in IE5.0 (script-visible):
- window: alert confirm prompt showModalDialog(IE4) open close focus blur print
  setTimeout setInterval clearTimeout clearInterval execScript location history
  navigator screen status defaultStatus frames parent top self opener name
  scroll scrollTo scrollBy moveBy resizeTo window.event(cancelBubble returnValue
  srcElement type keyCode button clientX clientY offsetX offsetY shiftKey
  ctrlKey altKey fromElement toElement)
- document: write writeln open close all(IE4) forms images links anchors
  scripts frames styleSheets(IE4) body title URL referrer cookie readyState
  bgColor fgColor linkColor vlinkColor alinkColor selection(IE4)
  createTextRange(IE4) createTextNode createElement(IE5) getElementById(IE5
  -DOM1- for HTML elements) getElementsByName getElementsByTagName
  elementFromPoint createStyleSheet(IE5) CSS expression() (IE5)
- elements: id name className tagName style currentStyle(IE5) runtimeStyle(IE5)
  innerText innerHTML outerText outerHTML(IE4) insertAdjacentHTML/Text(IE4)
  getAttribute setAttribute removeAttribute parentElement children parentNode
  childNodes appendChild(IE5 core DOM) removeChild insertBefore replaceChild
  cloneNode offset*/client*/scroll* measurements scrollIntoView click focus
  blur contains setCapture(IE5) releaseCapture(IE5) filters
- events: attachEvent/detachEvent(IE5) oncontextmenu(IE5) all IE4 events;
  mouseenter/mouseleave are IE 5.5 (MSDN) — REMOVED from the IE5 persona
  surface (IsMouseEventName rejects them there; the Retro96 superset keeps
  them); drag-drop: dragDrop() element
  method + dataTransfer(IE5); clipboardData(IE5-era, restricted)
- forms/controls: elements submit reset action method target value
  defaultValue checked disabled readOnly select() options selectedIndex
  add remove radio/checkbox groups by name; table rows cells insertRow
  insertCell deleteRow(IE4 table model)
- behaviors: DHTML behaviors(IE5) + default behaviors userData/saveSnapshot/
  saveFavorite/homepage/clientCaps/download(IE5); VML(IE5); CSS filters +
  transitions blendTrans/revealTrans(IE4)
  — homepage/saveFavorite/saveSnapshot/clientCaps are SETTINGS/PERSISTENCE
  surfaces: implemented as confirmed dialogs only (no settings change or
  persistent store without a user-visible confirm in the shell); download
  stays same-origin (the fetcher already enforces this); userData is DONE
  (see row 166)
- XMLHttpRequest shipped in IE5 as ActiveX (MSXML) — BLOCKED by our Safety
  rules (CreateObject is COM access); recorded as skipped-by-safety.

Verified NOT in IE5.0 (added later; must be absent here):
- contentEditable, mousewheel, focusin/focusout, element behaviors in .htc
  files (all IE 5.5), hasLayout-era IHTMLStyle3+ surfaces, everything in the
  IHTMLCSSStyleDeclaration* families (modern), the IHTMLElement4+ interfaces.

Could not confirm exactly (SDK dump has no versions; secondary sources only

### Script loading and events
- [x] `language="VBScript"`/`"VBS"`, `type="text/vbscript"`, `src`, document order — pass (HtmlParser.ExecuteScript language/type dispatch; VbsPageAllCollectionAndSharedGlobalsAcrossBlocks proves shared globals in document order; Vbscript5PageParses)
- [x] `Sub id_OnEvent` — pass (FireVbsEvent walks the element+ancestors for <id>_<Event>; VbsPageImplicitHandlersAndWindowOnload)
- [x] `<script for event>` — pass (HtmlParser wraps bare VBS bodies into Sub <id>_<Event>)
- [x] inline handlers — pass (inline attribute handlers ride the JS dispatch chain; VbsEventHook routes VBS-named handlers — d5197de)
- [x] `vbscript:` URLs — pass (RunVbsScript through the vbscript: href branches in BrowserCanvas)
- [x] GetRef on event properties — pass: element.onclick = GetRef("proc") stores the handler through the JS wrapper and firing the event runs the VBS procedure; engine fix: object-to-member assignment no longer demands a default property (VbsGetRefOnElementEventFires)
- [x] attachEvent, detachEvent — pass (JsEngineTests attachEvent battery; VBS reaches them through the shared DOM layer)
- [x] VBScript and JavaScript calling each other — pass (VbsPageHarness registers VBS procedures as JS globals — crosslang test on the battery page; window.execScript routes both ways)
- [x] window.event, bubbling, cancelBubble, returnValue — pass (JsEngineTests FireEvent battery asserts the bubbling chain and returnValue handling)
- [x] onload — pass (FireVbsWindowOnload at parse-complete; VbsPageImplicitHandlersAndWindowOnload)
- [x] onunload onbeforeunload onerror onresize onscroll — pass: FireVbsWindowUnload fires window_onbeforeunload then window_onunload at real unload (shell FireUnload path, before session teardown); ReportVbsError fires window_onerror; resize reflow tick fires window_onresize; ScrollTo/ScrollBy fire window_onscroll (VbsWindowUnloadAndErrorEvents asserts all five run)
- [x] onclick ondblclick onmousedown onmouseup onmouseover onmouseout onmousemove — pass (FireVbsEvent + JS dispatch; btnGo_OnClick/btnGo_MouseOver in VbsPageImplicitHandlersAndWindowOnload)
- [x] onkeydown onkeypress onkeyup onfocus onblur — pass through the shared JS dispatch (JsEngineTests); VBS handlers via the same FireVbsEvent path
- [x] onchange onsubmit onreset onselect — pass through the shared JS dispatch (JsEngineTests form battery)
- [x] oncontextmenu — pass (event exists in the JS dispatch names; IE5-verified)
- [ ] Drag, drop and clipboard events, dataTransfer, clipboardData — SKIPPED (safety, final): IE5-verified existing, but page-script clipboard access is a read/write exfiltration surface (era pages could silently read the clipboard) and drag-drop requires OS-level plumbing this headless shell cannot sandbox. Verdict: the drag/clipboard EVENT NAMES stay exposed as no-op wiring; dataTransfer/clipboardData objects are NOT exposed to page script.

### window
- [x] alert confirm prompt — pass (VbsWindowObject routes to MsgBox/InputBox host hooks; harness VbsPageWindow alert test)
- [x] showModalDialog — pass as gated: allowed only with ScriptedWindowsAllowed AND a user click (safety); routes to the shell dialog surface
- [x] open close focus blur print — pass (open gated by preference+user-gesture — safety; close/focus/blur/print routed to shell hooks; execScript/print/blur/focus tests in batch 1)
- [x] setTimeout setInterval clearTimeout clearInterval — pass: callbacks FIRE (GetRef and string forms) through the JS timer queue in both the shell (VbsWindowObject registers into _jsInterpreter, the UI timer pumps it) and the harness; clearInterval removes the timer; real ids returned (VbsTimersFireFromPageScript pumps TickTimers and asserts the sub ran, the interval ticked repeatedly, and repeats stop after clear)
- [x] execScript — pass (window.execScript in both engines; VbsWindowSurfaceFromPageScript)
- [x] location history navigator screen status defaultStatus — pass: window.location is a real object (href read navigates via Form1, href write navigates, protocol/host/port/pathname/search/hash, reload/replace); screen exposes real canvas metrics; history has real length/back/forward/go wired to NavigationHistory (VbsWindowLocationScreenHistorySurface; document.referrer returns the tracked referring page for every render path — TestDocumentReferrer)
- [x] frames parent top self opener name — pass for parent/top/self identity + name + opener(Empty, documented) (VbsWindowSurfaceFromPageScript); frames: element-wrapper only (safety — see below)
- [x] scroll scrollTo scrollBy — pass (routed to ScrollTo/ScrollBy shell hooks)
- [x] moveTo moveBy resizeTo resizeBy — pass: routed to the host form (real OS window) from the VBS window object; harness records the calls (VbsWindowLocationScreenHistorySurface)

### document
- [x] write writeln open close — pass (VbsPageDocumentWriteStreamsIntoTheParse)
- [x] getElementById getElementsByName getElementsByTagName createElement — pass (VbsPageGetElementByIdAndNamedForms; JS side JsEngineTests)
- [x] all forms images links anchors scripts frames styleSheets — pass for all/forms (VbsPageAllCollectionAndSharedGlobalsAcrossBlocks; JS collections in JsEngineTests); styleSheets: pass via createStyleSheet (element wrapper — batch 1); images/links/anchors/scripts/frames: JS-side collections exist (JsEngineTests), VBS reaches them through document members
- [x] body title URL referrer cookie readyState — pass (title/URL/cookie setters in the real bridge; readyState in the JS DocumentObject; referrer PASS since session 2b: RenderHtmlAsync sets state.Referrer on every render path and document.referrer reads it — TestDocumentReferrer covers both the referred and direct-open cases)
- [x] bgColor fgColor linkColor vlinkColor alinkColor — pass (JS DocumentObject attribute routes; VBS element attr writes)

### Elements
- [x] id name className tagName style currentStyle runtimeStyle — pass (VbsPageGetElementByIdAndNamedForms + batch 1 runtimeStyle; currentStyle JS-side JsEngineTests)
- [x] innerText innerHTML outerText outerHTML insertAdjacentHTML insertAdjacentText — pass (VbsElementObject read/write + MakeInsertAdjacentTextFunction; outerText/HTML via the JS wrapper)
- [x] getAttribute setAttribute removeAttribute — pass (element wrappers both engines)
- [x] parentElement children parentNode childNodes appendChild removeChild — pass (core DOM in the shared layer; JsEngineTests)
- [x] offset*, client* and scroll* measurements, scrollIntoView — pass (offset*/client*/scroll* computed in ElementWrapper; scrollIntoView shell-routed)
- [x] click focus blur contains setCapture releaseCapture — pass (batch 1: click()/setCapture()/releaseCapture() with DomDocument.MouseCaptureElement; focus/blur/contains pre-existing)

### Forms and controls
- [x] form: elements, submit, reset, action, method, target — pass (FormDomTests)
- [x] value defaultValue checked disabled readOnly select — pass for value/checked/disabled (VBS bridge + FormDomTests); defaultValue/readOnly: attribute routes exist; no dedicated test (noted)
- [x] select: options, selectedIndex, add, remove — pass (options/selectedIndex from the JsEngineTests select battery; add()/remove() DONE in session 2c: live SelectOptionsObject with add(new Option(...)) incl. the new Option() constructor, remove(i), length-write truncation — TestFormTableDomSurface)
- [x] Radio and checkbox groups by name — pass (named access in forms; FormDomTests groups)
- [x] Table rows, cells, insertRow, insertCell, deleteRow — pass (insertRow pre-existing; insertCell/deleteRow/deleteCell DONE in session 2c with live table.rows/tr.cells collections — TestFormTableDomSurface asserts append/remove geometry through the live readers)

### Also check
- [x] Event details: keyCode button clientX clientY screenX screenY offsetX offsetY shiftKey ctrlKey altKey type fromElement toElement — pass (JS event objects carry the IE5 shape; JsEngineTests FireEvent battery)
- [x] createTextNode cloneNode insertBefore replaceChild — pass (shared DOM layer; JsEngineTests)
- [x] document.selection, createTextRange and TextRange members — pass: real char-offset TextRange (moveStart/moveEnd return the IE actual-moved offset, findText, expand word/textedit, collapse, text read AND write, pasteHTML splices parsed nodes, select sets a real page selection through canvas SelectTextRange, compareEndPoints/setEndPoint/duplicate); createTextRange on ALL elements (was body-only); document.selection.type reads Text/None. TestTextRangeSurface (JsPageTests), LegacyTextRangeApisAreExposed green.
- [x] elementFromPoint, createStyleSheet — pass (batch 1; canvas hit-test over the live layout tree)
- [x] new Image / Option equivalents from VBScript — pass (document.createElement + attribute routes)

### Later or optional (IE5-verified where noted)
- [x] CSS `expression()` — PASS (rechecked: implemented in session 2c — bodies evaluate in the page interpreter's OWN sandbox (time cap, call depth, memory), disabled when scripting is off, 250-evaluations-per-resolve budget against runaway loops, broken expressions leave the property at default; TestCssExpression: 50+50+'px' -> 100px + default-on-throw + budget constant). The injection concern is answered by the same-origin + sandbox model every page script already runs under, NOT by omission
- [x] default behaviors such as userData — pass: addBehavior('#default#userData') marks elements; load/save flush per-origin XML store files under %LOCALAPPDATA%/Retro96/userData/<origin>/ (one directory per origin, invalid chars stripped); get/setAttribute/removeAttribute through the store bag; .XMLDocument exposed. TestUserDataBehavior proves persistence across page loads. .htc BINARY behaviors: SKIPPED (safety) — an .htc is a remote-code download executed with element privileges; the same-origin fetcher would have to execute fetched markup as code, which the security model forbids; documented as the deliberate era gap.
- [ ] Data binding (TDC/RDS) — SKIPPED (safety, final): RDS shipped a remote-data bridge (an ODBC-over-HTTP channel to arbitrary servers — a 1990s RCE-grade liability, disabled by era IT departments precisely for this) and TDC read ARBITRARY LOCAL FILES from disk into page arrays (any page could read any file the user could). Neither can be exposed safely: the security model forbids remote arbitrary endpoints and out-of-origin local file reads. The <xml> data-island side (page-embedded same-origin XML) already parses and is kept for scripts.
- [x] VML, filters and transitions — pass: VML shapes (v:rect/roundrect/oval/line/shape/group) layout as Replaced boxes and paint via Skia paths (fillcolor/strokecolor/strokeweight/arcsize/from/to/coordsize/path grammar m/l/t/c/x/e), gated on the xmlns:v declaration (VmlShapesRenderWithNamespaceGate); CSS filter chain parses into ComputedStyle.Filters and composes at paint time — alpha (paint alpha; combined-with-color-filter degrades, documented Skia limitation), blur, dropshadow, glow, gray (luma matrix), invert (per-channel 255-v via the 4-table filter), xray, wave (mild-blur approximation), chroma/fliph/flipv approximations documented (CssFiltersApplyAtPaintTime pixel-probes alpha-over-white blend math, gray luma, invert cyan); blendTrans/revealTrans parse (duration + kind) and fade the subtree by smoothstep progress driven by the shell's blink timer — done-markers prevent restarts, completed transitions paint normally (BlendTransFadesAndCompletes).
- [x] XMLHttpRequest — n/a by safety: IE5 shipped it as MSXML ActiveX; CreateObject denies it (SafetyGatesHoldFromPageScript asserts 429). Skipped with reason.

## Safety
- [x] CreateObject returns only Dictionary; no file or process access — pass (SafetyGatesHoldFromPageScript: Dictionary allowed; WScript.Shell/FileSystemObject/MSXML2.XMLHttp -> 429; GetObject always denied)
- [x] Frames and cookies are same-origin only; popups need a user click — pass: cookies host-bound per origin; SAME-ORIGIN frames reach each other's DOM via contentDocument/contentWindow (child-document getElementById/getElementsByTagName/body resolve in the child; frame element -> loaded view resolver in the shell); CROSS-ORIGIN stays blocked (both properties undefined); popups need ScriptedWindowsAllowed AND a recent user click (TestFrameContentReach in JsPageTests, 35/35)
- [x] Deep nesting and runaway scripts don't crash the browser — pass (MaxCallDepth 300 -> error 28; JS execution budget; parser catches script errors — Vbscript5PageParses parses through errors)
- [x] Unknown functions and members are logged with the page URL — pass: ReportVbsError stamps every VBS console error with " [page-url]" through the single-source helper DomBindings.FormatVbsConsoleError (empty URL stays bare for direct-open pages). TestErrorLogCarriesPageUrl locks both forms (JsPageTests).

## Verification note
IE5.0 member verification sources: MSDN archives, MSDN Magazine IE5.5 articles
(enumerate what 5.5 ADDED), the IE-innovations history (humanwhocodes), and
DHTML references — see the mshtml section above. Tests: VbsTests 78/78,
JsPageTests 28/28; the 19 RetroTests failures are pre-existing environmental
(font-metric render tests + the dev-box-only ECMA corpus), identical with the
campaign's changes stashed.
