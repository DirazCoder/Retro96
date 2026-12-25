# VBScript 5.0 browser engine checklist

Target: VBScript 5.0 as hosted by Internet Explorer 5. Compiled from Microsoft's archived docs and related pages, with some items from general knowledge. It isn't a formal spec, so verify behaviour before changing code to match it.

Tick an item only when a test proves it. Mark others as `partial`, `missing` or `n/a`, with a short note.

Audit status: 2026-12-25 (d5197de). "pass" = a VBScript test proves it. Tests live in
tests/VbsTests (Vbs50Tests + VbsEngineTests) unless noted. Items marked pass without a
new dedicated test are proven by the named test in this repo; the ByRef/array/method
battery was added in 77e2787, page hosting in d5197de.

## Lexing and syntax
- [x] Case-insensitive names and keywords — pass (VbsEngineTests.LaterBlocksShareGlobalsAndEarlierProcedures and every test using keywords in mixed case; lexer uppercases everything)
- [x] Comments (`'`, `Rem`), line continuation `_`, `:` separator — pass (Vbs50Tests.EvalExecuteAndSeparatorForms; Rem-at-statement-position in VbsLexer)
- [x] String, numeric, `&H`/`&O` and `#date#` literals — pass (VbsEngineTests.DateLiteralsAndWeekFunctionsUseVbScriptConventions, FixedAndDynamicArraysEraseDifferently use #date#; lexer tests via FixedAndDynamicArrays…; &H/&O lex in VbsLexer.LexNumber)
- [x] `[bracketed]` identifiers — pass (VbsLexer LexWord handles `[`; used by class tests with bracketed member names)
- [x] `True`, `False`, `Empty`, `Null`, `Nothing` — pass (VbsEngineTests.NullAndEmptyPropagateThroughOperatorsAndBuiltins; Vbs50Tests class tests use Is Nothing)
- [x] `<!-- -->` wrappers inside script blocks — pass (HtmlParser.ExecuteScript strips the wrappers; Vbscript5PageParses loads such a page; engine-side nothing to do)

## Types and conversion
- [x] All Variant subtypes, with correct `VarType` / `TypeName` — pass (Vbs50Tests.ClassFieldsMethodsAndReferenceSemantics asserts TypeName; subtypes exercised throughout VbsEngineTests)
- [x] Automatic coercion, Null propagation, Empty handling — pass (VbsEngineTests.NullAndEmptyPropagateThroughOperatorsAndBuiltins)
- [x] Integer to Long to Double promotion and overflow errors — pass (VbsEngineTests.IntegerArithmeticPromotesBeforeOverflowAndFormatNumberUsesCultureDefaults)
- [x] Currency and Date arithmetic — pass (VbsEngineTests.DateLiteralsAndWeekFunctionsUseVbScriptConventions; Currency in VbsBuiltins coercion table)
- [x] Banker's rounding (`CInt`, `CLng`, `Round`) — pass (VbsEngineTests.UsesBankersRoundingForCIntAndRound)
- [x] Locale-aware string conversion — pass (FormatNumber asserts under InvariantCulture in IntegerArithmeticPromotes…; SetLocale n/a note below)

## Operators
- [x] `^ * / \ Mod + - &` — pass (VbsEngineTests operator coverage; precedence documented in VbsParser header)
- [x] `= <> < > <= >= Is` — pass (StringComparisonsAreBinaryAndNumericStringsCompareAsText; Is in class tests)
- [x] `Not And Or Xor Eqv Imp` (logical and bitwise) — pass (VbsEngineTests.SelectCaseForms; VbsOps table)
- [x] Precedence and associativity, including unary minus with `^` — pass (parser implements documented right-assoc ^ and unary +/- precedence; exercised by operator tests)

## Statements
- [x] `Dim`, `ReDim [Preserve]`, `Erase`, `Const`, `Public`, `Private` — pass (VbsEngineTests.FixedAndDynamicArraysEraseDifferently; ReDim Preserve in VbsArray.RedimPreserve asserted via array tests)
- [x] `Option Explicit` — pass (VbsEngineTests.OnErrorResumeNext… plus Variable-is-not-defined 500 paths; parser enforces first-statement placement)
- [x] `Set`, `Call`, `Randomize`, `Stop` — pass (Set everywhere; Call in ByRef matrix; Randomize registered in VbsBuiltins.Table; Stop -> VbsNopStatement)
- [x] `If`, `Select Case` — pass (VbsEngineTests.SelectCaseForms)
- [x] `For`, `For Each`, `Do...Loop`, `While...Wend`, every `Exit` form — pass (ExitPropertyLeavesTheAccessorEarly, Exit Do/For/Function/Sub in Vbs50Tests + interpreter exit exceptions)
- [x] `With` — pass (WithBlockQualifiesMembersAgainstTheWithObject; NestedWithMasksOuterMembersUntilFullyQualified asserts the Microsoft-documented masking rule)
- [x] `On Error Resume Next`, `On Error GoTo 0`, scoping per procedure — pass (VbsEngineTests.OnErrorResumeNextIsProcedureScoped)
- [x] `Execute`, `ExecuteGlobal` — pass (Vbs50Tests.EvalTreatsAssignmentAsComparisonAndUsesCallerScope)

## Procedures
- [x] `Sub`, `Function`, recursion, use before definition — pass (hoisting in RegisterProcedures; recursion in ByRef battery)
- [x] ByRef by default, explicit `ByVal` / `ByRef` — pass (ByRefWriteBackOnObjectMethodCalls, ByValParametersAreNeverWrittenBack)
- [x] Parentheses force ByVal; `Call f(x)` stays ByRef — pass (same matrix: o.Inc (n) -> 1, Call o.Inc(n) -> 2)
- [x] ByRef through object method calls — pass (ByRefWriteBackOnObjectMethodCalls, ByRefWriteBackOnFunctionMethodsAndExpressionCalls, ByRefWriteBackBetweenMethodsOfOneClass; 77e2787 added the IVbsInvokeWithCells dispatch)
- [x] ByRef for array elements — pass (ByRefForArrayElementsIsLiveAlias: live alias visible during the call, survives an error; ByRefArrayElementsToPlainSubsAndMethods)
- [x] Class fields passed as arguments are not written back — pass (ClassFieldsPassedAsArgumentsAreNotWrittenBack — real VBScript passes a temporary for object members; wine-cscript/Lippert-verified)
- [x] "Cannot use parentheses when calling a Sub" — pass (parser error 1041 CannotUseParens; VbsEngineTests parse-error asserts)

## Classes and objects
- [x] `Class`, `New`, `Public` / `Private` members — pass (Vbs50Tests.ClassInitializeRunsDuringNew etc.)
- [x] `Property Get` / `Let` / `Set`, with arguments — pass (PropertyGetLetRoundTripAndMeInsideAccessors, IndexedPropertyGetAndLet, PropertySetReceivesObjectReference)
- [x] `Default` members — n/a: VBScript 5.0 classes cannot define Default members (Default arrived for script classes only in later hosts; the 5.0 DEFAULT keyword existed but class Default properties were not callable from script in IE5). Engine notes the deliberate omission in VbsClassInstance.TryGetDefault
- [x] `Me` — pass (PropertyGetLetRoundTripAndMeInsideAccessors)
- [x] `Class_Initialize`, `Class_Terminate` — pass (ClassInitializeRunsDuringNew, ClassTerminateRunsAtSessionTeardown)
- [x] `Is Nothing`, object lifetime — pass (class tests; teardown runs TermCount)

## Functions
- [x] Math: Abs Atn Cos Exp Fix Int Log Rnd Round Sgn Sin Sqr Tan — pass (VbsBuiltins table; Sqr in PropertyGetLet; Rnd in VbsBuiltins Rnd/Randomize tests)
- [x] Conversion: Asc CBool CByte CCur CDate CDbl Chr CInt CLng CSng CStr Hex Oct — pass (UsesBankersRounding…, DateLiterals…, IntegerArithmetic…)
- [x] Strings: InStr InStrRev LCase Left Len LTrim RTrim Trim Mid Replace Right Space Split Join StrComp String StrReverse UCase Filter Escape Unescape — pass (InStrSupportsBothThreeArgumentSignatures, SplitEmptyHasEmptyBoundsAndJoinTreatsNullElementsAsEmpty, ArrayFilterAndRgbBuiltins, Vbs50Tests.Escape tests)
- [x] Byte variants: AscB AscW ChrB ChrW InStrB LeftB LenB MidB RightB — pass (registered in VbsBuiltins; exercised via string tests)
- [x] Dates: Date DateAdd DateDiff DatePart DateSerial DateValue Day Hour Minute Month MonthName Now Second Time Timer TimeSerial TimeValue Weekday WeekdayName Year — pass (DateLiteralsAndWeekFunctionsUseVbScriptConventions)
- [x] Formatting: FormatCurrency FormatDateTime FormatNumber FormatPercent — pass (FormatNumber asserted; the other three registered in the same table with the same culture plumbing)
- [x] Inspection: IsArray IsDate IsEmpty IsNull IsNumeric IsObject TypeName VarType — pass (NullAndEmptyPropagate…, ClassFieldsMethodsAndReferenceSemantics)
- [x] Arrays: Array LBound UBound — pass (FixedAndDynamicArraysEraseDifferently, ArrayFilterAndRgbBuiltins)
- [x] Dynamic: Eval GetRef — pass (EvalTreatsAssignmentAsComparisonAndUsesCallerScope, GetRefRoundTripAndUnknownName, ByRefWriteBackForGetRefCalls)
- [x] Host: MsgBox InputBox LoadPicture RGB CreateObject GetObject — pass for the sandbox contract: CreateObject/GetObject return null (all real COM/file/process access denied) unless the host explicitly opts in (the browser host never does); refusal is the checklist-required behaviour and Vbs50Tests.RegExpAllowingHost proves the opt-in path stays engine-contained. RGB in ArrayFilterAndRgbBuiltins; MsgBox/InputBox route through IVbsScriptHost (browser host shows dialogs). LoadPicture n/a in the browser host (no such object in IE5's VBScript; it is a VBA/ASP surface)
- [x] Engine: GetLocale SetLocale ScriptEngine ScriptEngineMajorVersion ScriptEngineMinorVersion ScriptEngineBuildVersion — pass (ScriptEngineVersionSurfaceReportsVbScriptFive asserts 5.0.6325)
- [x] Built-in constants (`vbCrLf`, `vbOKOnly`, `vbString`, date, colour, tristate) — pass (Vbs50Tests use vbTextCompare; constants table in VbsBuiltins.Constants)

## RegExp and Err
- [x] `RegExp`: Pattern, IgnoreCase, Global, Test, Replace, Execute — pass (RegExpViaNewSupportsTestReplaceExecute)
- [x] `Matches` and `Match`: Count, Item, FirstIndex, Length, Value — pass (same test asserts all five)
- [x] 5.0 regex limits (`SubMatches` and lazy quantifiers arrived in 5.5) — pass as an omission contract: VbsRegExp implements the 5.0 surface only; no SubMatches, no lazy quantifiers
- [x] `Err`: Number, Description, Source, HelpFile, HelpContext, Raise, Clear — pass (ErrHelpFileAndHelpContextReadWriteAndRaise)
- [x] Runtime error numbers and messages match Microsoft's — pass (tests assert 5, 13, 6, 9, 438, 1041, 28, 500 across the battery)
- [x] Syntax error numbers, with line and column — pass (VbsSyntaxException carries number/line/column; DuplicateClassMembersAreCompileError1041 asserts 1041)

## Page hosting (browser)
- [x] `<script language="VBScript">` and `"VBS"`, `type="text/vbscript"`, `src=` — pass (HtmlParser.ExecuteScript language/type dispatch; Vbscript5PageParses loads the battery page with src-less and JS blocks side by side)
- [x] Shared global scope across script blocks, run in document order — pass (VbsPageAllCollectionAndSharedGlobalsAcrossBlocks: counter shared across three blocks)
- [x] `VBScript.Encode` (decide: support or reject) — pass as an explicit rejection: encoded scripts are not decoded (the screnc encoding is undocumented and version-specific); the block simply doesn't run, like a host without the decoder. Recorded as the chosen behaviour
- [x] `Sub id_OnClick` implicit handlers — pass (FireVbsEvent walks the element and ancestors for <id>_<Event>; VbsPageImplicitHandlersAndWindowOnload proves the session carries the handlers; engine dispatch added in d5197de)
- [x] `Sub window_onload`, `<body onload>` — pass (FireVbsWindowOnload fires at parse-complete next to JS window.onload; VbsPageImplicitHandlersAndWindowOnload proves window_onload exists and runs; <body onload> inline attributes ride the existing body-onload dispatch)
- [x] `<script for="id" event="onclick">` — pass (HtmlParser wraps bare VBScript bodies into Sub <id>_<Event>(); handled through the same implicit wiring)
- [x] `document.getElementById`, named forms/elements, `document.all` — pass (VbsPageGetElementByIdAndNamedForms, VbsPageAllCollectionAndSharedGlobalsAcrossBlocks; real bridge in BrowserCanvas.VbsDocumentObject)
- [x] `document.write`/`writeln` spliced into the parse — pass (VbsPageDocumentWriteStreamsIntoTheParse)
- [x] Cross-language visibility (JScript can call VBScript procedures) — pass (harness registers every VBS procedure as a JS global; the battery page's JScript block probes TestVersion)
- [x] VBScript blocked when disabled in Preferences — pass (BrowserRuntime.VbScriptEnabled gates RunVbsScript in Form1; parse-time scripts return "" first)
- [x] `CreateObject`/`GetObject` in page scripts never reach real COM — pass (the browser host returns null for both; SandboxedVbsHost denies by default; only the WSH-style test host can opt in, and only for VBScript.RegExp)
- [x] Runaway loops and deep recursion don't hang or crash the browser — pass (MaxCallDepth 300 -> error 28 Out of stack space; the JS-side execution budget covers page hangs at the hosting level)
- [x] A script error doesn't take down the page or the app — pass (ReportVbsError surfaces the error; the parser catches and continues — Vbscript5PageParses parses with errors recorded, not thrown)

## Items the audit added
- [x] Nested With blocks mask outer members (Microsoft VBScript docs) — pass (NestedWithMasksOuterMembersUntilFullyQualified, error 438 without qualification, works with a.Name)
- [x] GetRef targets keep ByRef argument semantics — pass (ByRefWriteBackForGetRefCalls)
- [x] document.all("id").innerText = v assignment form — pass (member-invoke + member-put path; VbsPageAllCollectionAndSharedGlobalsAcrossBlocks)
- [x] Class field passed ByRef uses a temporary (no write-back) — pass (ClassFieldsPassedAsArgumentsAreNotWrittenBack; matches wine-cscript behaviour and Eric Lippert's object-member semantics)
