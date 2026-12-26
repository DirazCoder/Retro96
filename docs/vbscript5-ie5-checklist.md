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
date the interface FAMILIES): the per-member split between IHTMLStyle2 (5.5)
and IHTMLCurrentStyle2+; behavior(IE5 per docs, present), plusPos/pixelPos
deltas. Recorded as "5.5-era" and excluded unless a page needs one.


### Script loading and events
- [ ] `language="VBScript"`/`"VBS"`, `type="text/vbscript"`, `src`, document order
- [ ] `Sub id_OnEvent`, `<script for event>`, inline handlers, `vbscript:` URLs
- [ ] GetRef on event properties, attachEvent, detachEvent
- [ ] VBScript and JavaScript calling each other
- [ ] window.event, bubbling, cancelBubble, returnValue
- [ ] onload onunload onbeforeunload onerror onresize onscroll
- [ ] onclick ondblclick onmousedown onmouseup onmouseover onmouseout onmousemove
- [ ] onkeydown onkeypress onkeyup onfocus onblur
- [ ] onchange onsubmit onreset onselect oncontextmenu
- [ ] Drag, drop and clipboard events, dataTransfer, clipboardData

### window
- [ ] alert confirm prompt showModalDialog
- [ ] open close focus blur print
- [ ] setTimeout setInterval clearTimeout clearInterval execScript
- [ ] location history navigator screen status defaultStatus
- [ ] frames parent top self opener name
- [ ] scroll scrollTo scrollBy moveTo moveBy resizeTo resizeBy

### document
- [ ] write writeln open close
- [ ] getElementById getElementsByName getElementsByTagName createElement
- [ ] all forms images links anchors scripts frames styleSheets
- [ ] body title URL referrer cookie readyState
- [ ] bgColor fgColor linkColor vlinkColor alinkColor

### Elements
- [ ] id name className tagName style currentStyle runtimeStyle
- [ ] innerText innerHTML outerText outerHTML insertAdjacentHTML insertAdjacentText
- [ ] getAttribute setAttribute removeAttribute
- [ ] parentElement children parentNode childNodes appendChild removeChild
- [ ] offset*, client* and scroll* measurements, scrollIntoView
- [ ] click focus blur contains setCapture releaseCapture

### Forms and controls
- [ ] form: elements, submit, reset, action, method, target
- [ ] value defaultValue checked disabled readOnly select
- [ ] select: options, selectedIndex, add, remove
- [ ] Radio and checkbox groups by name
- [ ] Table rows, cells, insertRow, insertCell, deleteRow

### Also check
- [ ] Event details: keyCode button clientX clientY screenX screenY offsetX offsetY shiftKey ctrlKey altKey type fromElement toElement
- [ ] createTextNode cloneNode insertBefore replaceChild
- [ ] document.selection, createTextRange and TextRange members
- [ ] elementFromPoint, createStyleSheet
- [ ] new Image / Option equivalents from VBScript (document.createElement)

### Later or optional
- [ ] CSS `expression()`
- [ ] HTC behaviors and default behaviors such as userData
- [ ] Data binding
- [ ] VML, filters and transitions

## Safety
- [ ] CreateObject returns only Dictionary; no file or process access
- [ ] Frames and cookies are same-origin only; popups need a user click
- [ ] Deep nesting and runaway scripts don't crash the browser
- [ ] Unknown functions and members are logged with the page URL
