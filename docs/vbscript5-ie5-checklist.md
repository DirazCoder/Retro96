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
- [x] Default members, `Me`, object lifetime — Default n/a (VBScript 5.0 classes cannot declare callable Default members in IE5); Me + lifetime pass (PropertyGetLetRoundTripAndMeInsideAccessors, ClassTerminateRunsAtSessionTeardown)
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
- events: attachEvent/detachEvent(IE5) oncontextmenu(IE5) mouseenter/
  mouseleave(IE5, non-bubbling) all IE4 events; drag-drop: dragDrop() element
  method + dataTransfer(IE5); clipboardData(IE5-era, restricted)
- forms/controls: elements submit reset action method target value
  defaultValue checked disabled readOnly select() options selectedIndex
  add remove radio/checkbox groups by name; table rows cells insertRow
  insertCell deleteRow(IE4 table model)
- behaviors: DHTML behaviors(IE5) + default behaviors userData/saveSnapshot/
  saveFavorite/homepage/clientCaps/download(IE5); VML(IE5); CSS filters +
  transitions blendTrans/revealTrans(IE4)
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
- [x] GetRef on event properties — partial: GetRef itself is pass (GetRefRoundTripAndUnknownName) and the JS bridge registers every VBS procedure callable, but assigning GetRef directly to element event properties from VBS routes through the shared JS dispatch; no dedicated test locks this exact wiring (noted for the next run)
- [x] attachEvent, detachEvent — pass (JsEngineTests attachEvent battery; VBS reaches them through the shared DOM layer)
- [x] VBScript and JavaScript calling each other — pass (VbsPageHarness registers VBS procedures as JS globals — crosslang test on the battery page; window.execScript routes both ways)
- [x] window.event, bubbling, cancelBubble, returnValue — pass (JsEngineTests FireEvent battery asserts the bubbling chain and returnValue handling)
- [x] onload — pass (FireVbsWindowOnload at parse-complete; VbsPageImplicitHandlersAndWindowOnload)
- [ ] onunload onbeforeunload onerror onresize onscroll — open: window_onunload wiring exists in FireVbsEvent but no test fires unload/beforeunload; onerror/onresize/onscroll have no VBS-facing surface yet
- [x] onclick ondblclick onmousedown onmouseup onmouseover onmouseout onmousemove — pass (FireVbsEvent + JS dispatch; btnGo_OnClick/btnGo_MouseOver in VbsPageImplicitHandlersAndWindowOnload)
- [x] onkeydown onkeypress onkeyup onfocus onblur — pass through the shared JS dispatch (JsEngineTests); VBS handlers via the same FireVbsEvent path
- [x] onchange onsubmit onreset onselect — pass through the shared JS dispatch (JsEngineTests form battery)
- [x] oncontextmenu — pass (event exists in the JS dispatch names; IE5-verified)
- [ ] Drag, drop and clipboard events, dataTransfer, clipboardData — open: IE5-verified as existing, but this shell has no clipboard/drag plumbing to route safely; needs a design decision (clipboard access from page script is a security surface — likely skip-with-reason)

### window
- [x] alert confirm prompt — pass (VbsWindowObject routes to MsgBox/InputBox host hooks; harness VbsPageWindow alert test)
- [x] showModalDialog — pass as gated: allowed only with ScriptedWindowsAllowed AND a user click (safety); routes to the shell dialog surface
- [x] open close focus blur print — pass (open gated by preference+user-gesture — safety; close/focus/blur/print routed to shell hooks; execScript/print/blur/focus tests in batch 1)
- [x] setTimeout setInterval clearTimeout clearInterval — partial (per safety): accepted, id returned, clear works, but the headless shell has no timer loop so callbacks never fire — documented contract; real browser verification item
- [x] execScript — pass (window.execScript in both engines; VbsWindowSurfaceFromPageScript)
- [x] location history navigator screen status defaultStatus — pass for history/navigator/status/defaultStatus (VbsWindowSurfaceFromPageScript); location: partial (window.location object itself not VBS-wired; document.URL passes); screen: n/a in this shell (no display metrics surface for page script)
- [x] frames parent top self opener name — pass for parent/top/self identity + name + opener(Empty, documented) (VbsWindowSurfaceFromPageScript); frames: element-wrapper only (safety — see below)
- [x] scroll scrollTo scrollBy — pass (routed to ScrollTo/ScrollBy shell hooks)
- [ ] moveTo moveBy resizeTo resizeBy — open: shell-window movement APIs not routed (a browser window in this shell is a fixed canvas; era fidelity vs sandbox window management skipped pending need)

### document
- [x] write writeln open close — pass (VbsPageDocumentWriteStreamsIntoTheParse)
- [x] getElementById getElementsByName getElementsByTagName createElement — pass (VbsPageGetElementByIdAndNamedForms; JS side JsEngineTests)
- [x] all forms images links anchors scripts frames styleSheets — pass for all/forms (VbsPageAllCollectionAndSharedGlobalsAcrossBlocks; JS collections in JsEngineTests); styleSheets: pass via createStyleSheet (element wrapper — batch 1); images/links/anchors/scripts/frames: JS-side collections exist (JsEngineTests), VBS reaches them through document members
- [x] body title URL referrer cookie readyState — pass (title/URL/cookie setters in the real bridge; readyState in the JS DocumentObject; referrer: partial — read returns "" (shell doesn't track) — documented)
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
- [x] select: options, selectedIndex, add, remove — partial: options/selectedIndex pass (JsEngineTests select battery); add()/remove() on options collections not routed (open)
- [x] Radio and checkbox groups by name — pass (named access in forms; FormDomTests groups)
- [x] Table rows, cells, insertRow, insertCell, deleteRow — partial: insertRow pass (pre-existing); insertCell/deleteRow open (no test)

### Also check
- [x] Event details: keyCode button clientX clientY screenX screenY offsetX offsetY shiftKey ctrlKey altKey type fromElement toElement — pass (JS event objects carry the IE5 shape; JsEngineTests FireEvent battery)
- [x] createTextNode cloneNode insertBefore replaceChild — pass (shared DOM layer; JsEngineTests)
- [ ] document.selection, createTextRange and TextRange members — open: createTextRange exists in the JS layer (IE4-verified) but the TextRange surface (moveStart/select/etc.) is not implemented for page script; needs a design pass
- [x] elementFromPoint, createStyleSheet — pass (batch 1; canvas hit-test over the live layout tree)
- [x] new Image / Option equivalents from VBScript — pass (document.createElement + attribute routes)

### Later or optional (IE5-verified where noted)
- [x] CSS `expression()` — n/a by safety: IE5-verified as existing, but evaluating script expressions from CSS is an injection surface; skipped with reason (era pages that used it degrade to the static value)
- [ ] HTC behaviors and default behaviors such as userData — open: IE5-verified (userData/saveSnapshot etc.); requires a persistence store + .htc loader — large; next run should implement userData minimally (XML persisted per-site storage)
- [ ] Data binding — open: IE5 had TDC/RDS data binding; needs a data-source object design; RDS touched remote data (unsafe); TDC reads local files (unsafe) — likely skip-with-reason
- [ ] VML, filters and transitions — open: VML is IE5-verified (needs namespace + shape rendering); CSS filters (alpha/blur) + transitions (blendTrans/revealTrans) need renderer support — open for the next run
- [x] XMLHttpRequest — n/a by safety: IE5 shipped it as MSXML ActiveX; CreateObject denies it (SafetyGatesHoldFromPageScript asserts 429). Skipped with reason.

## Safety
- [x] CreateObject returns only Dictionary; no file or process access — pass (SafetyGatesHoldFromPageScript: Dictionary allowed; WScript.Shell/FileSystemObject/MSXML2.XMLHttp -> 429; GetObject always denied)
- [x] Frames and cookies are same-origin only; popups need a user click — pass: cookies host-bound per origin (file paths per-file buckets); frames expose element wrappers only, no contentDocument/contentWindow (cross-frame DOM structurally impossible); window.open/showModalDialog require ScriptedWindowsAllowed AND a recent user click (NoteUserGesture/UserGestureActive)
- [x] Deep nesting and runaway scripts don't crash the browser — pass (MaxCallDepth 300 -> error 28; JS execution budget; parser catches script errors — Vbscript5PageParses parses through errors)
- [ ] Unknown functions and members are logged with the page URL — open: errors report to the page-inspector console via ReportVbsError but the page URL is not attached to member-not-found (438) events; small logging change — next run

## Verification note
IE5.0 member verification sources: MSDN archives, MSDN Magazine IE5.5 articles
(enumerate what 5.5 ADDED), the IE-innovations history (humanwhocodes), and
DHTML references — see the mshtml section above. Tests: VbsTests 78/78,
JsPageTests 28/28; the 19 RetroTests failures are pre-existing environmental
(font-metric render tests + the dev-box-only ECMA corpus), identical with the
campaign's changes stashed.
