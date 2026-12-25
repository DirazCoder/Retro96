namespace Retro96.Engine.Js;

/// <summary>
/// Compact bytecode for the Retro96 JS engine (Phase 2 of the tiering
/// plan, docs/js-vm-design.md). One flat byte stream per function/program,
/// a constant pool, resolved identifier sites, static jumps and an
/// exception-handler region table.
///
/// Encoding: 1-byte opcode, then fixed operand bytes (u16 = 2-byte LE
/// constant-pool index, i32 = 4-byte LE code offset, b = 1 byte).
///
/// Contract: every expression leaves exactly one value; every statement
/// leaves exactly one value (the tree-walker's ExecuteStatement return).
/// The tree-walking interpreter stays the reference; the VM reproduces
/// its observable behaviour exactly — error text, evaluation order,
/// arguments/eval/with semantics and the execution limits included.
/// </summary>
internal enum JsOp : byte
{
    // ── stack & constants ───────────────────────────────────────────────
    /// <summary>u16 k — push the (boxed) JsValue Constants[k].</summary>
    Ldc,
    /// <summary>i32 n — push the small integer n.</summary>
    LdcI32,
    LdUndef, LdNull, LdTrue, LdFalse,
    Pop, Dup,
    /// <summary>u16 cell — pop into the frame value cell.</summary>
    SpillValue,
    /// <summary>u16 cell — push the frame value cell.</summary>
    LoadValue,

    /// <summary>push `this` (undefined → global this, like ThisExpr).</summary>
    This,

    // ── names (scope chain; per-site slot cache like Identifier.Slot) ──
    /// <summary>u16 site — read an identifier; ReferenceError when missing;
    /// DebugVariableRead hook included.</summary>
    LdName,
    /// <summary>u16 site — typeof of an identifier; undeclared →
    /// "undefined" without evaluating.</summary>
    TypeofName,
    /// <summary>u16 site — resolve the assignment target (scope + name)
    /// into the site's frame ref slot NOW (§11.13.1: the LHS reference
    /// resolves before the RHS, so a later binding cannot capture the
    /// store).</summary>
    PrepAssign,
    /// <summary>u16 site — store the top of stack through the prepared
    /// ref (arguments sync, `location = "url"` navigation and the
    /// DebugVariableWrite hook included; the navigation check is emitted
    /// separately as NavIfString before this op).</summary>
    StorePrepared,
    /// <summary>u16 site — scope.Set + arguments sync (var initialisers,
    /// ++/--; the fresh-resolution path, not a captured sink).</summary>
    StName,
    /// <summary>u16 site — scope.Set WITHOUT the arguments sync (for-in
    /// bindings — the tree-walker does not sync those).</summary>
    StNameNoSync,
    /// <summary>u16 site — delete a name binding.</summary>
    DelName,
    /// <summary>u16 site — var declaration at this point in the code
    /// (eval-depth aware, like ExecuteVarDeclaration).</summary>
    DeclVar,

    // ── properties ─────────────────────────────────────────────────────
    /// <summary>u16 k — pop object, push obj.name.</summary>
    GetProp,
    /// <summary>pop key, pop object — push obj[key.ToJsString()].</summary>
    GetPropDyn,
    /// <summary>u16 objSite, u16 idxSite — fused identifier[index]
    /// element read (slot-cached locals + numeric fast path).</summary>
    GetIndexName,
    /// <summary>i32 n — pop value; push value + n (the constant-add
    /// superinstruction for + 1 / += small-int shapes).</summary>
    AddI32,
    /// <summary>u16 objCell, u16 keyCell — pop value; obj/key come from
    /// frame cells (the computed-member store superinstruction).</summary>
    SetPropCells,
    /// <summary>pop key, pop object — push [object, obj[key]] (member-call
    /// receiver retention: the object evaluates exactly once).</summary>
    GetPropDynKeep,
    /// <summary>u16 k — pop value, pop object; obj.name = value; push the
    /// value (assignment result).</summary>
    SetProp,
    /// <summary>pop value, pop key, pop object; obj[key] = value; push the
    /// value.</summary>
    SetPropDyn,
    /// <summary>u16 k — peek the value over the object; when it is a string
    /// and the name is `location` (compile-time), navigate and drop the
    /// object, jumping past the store (the era's location = "url" idiom).
    /// Otherwise fall through to the member store.</summary>
    NavMemberIfString,
    /// <summary>stack [obj, key, value] — when value is a string and
    /// key.ToJsString() == "location", navigate, drop obj+key and jump
    /// past the store; otherwise fall through.</summary>
    NavMemberDynIfString,
    /// <summary>peek the top value; when it is a string, navigate (the
    /// bare `location = "url"` idiom) and jump past the identifier
    /// store.</summary>
    NavIfString,
    /// <summary>u16 k — pop object; push delete obj.name.</summary>
    DelProp,
    /// <summary>pop key, pop object; push delete obj[key].</summary>
    DelPropDyn,
    /// <summary>for-in member binding, static name: stack [key, obj] —
    /// SetProperty(obj, name, key) (the member object re-evaluated this
    /// iteration).</summary>
    SetPropForIn,
    /// <summary>for-in member binding, computed name: stack [key, obj,
    /// name] — SetProperty(obj, name.ToJsString(), key).</summary>
    SetPropDynForIn,

    // ── calls & construction ───────────────────────────────────────────
    /// <summary>u16 argc, u16 nameK — stack [callee, args…] → result.
    /// Bare-name call: this = with-owner or global; the nameK constant is
    /// the pre-rendered callee reference (RenderCalleeName) or null for a
    /// computed callee; includes the indirect-eval rule.</summary>
    Call,
    /// <summary>u16 argc — stack [this, callee, args…] → result (member
    /// call; the receiver object evaluated exactly once).</summary>
    CallMethod,
    /// <summary>u16 argc, u16 nameK — new with [callee, args…].</summary>
    New,
    /// <summary>u16 k — push a new JsFunction closing over the current
    /// scope (Constants[k] = FunctionInfo).</summary>
    MakeFunc,
    /// <summary>u16 k — re-bind a FunctionDeclaration statement in the
    /// current scope (era with-scope/nested-declaration/eval rules).</summary>
    FuncDecl,

    // ── object/array/regex literals ────────────────────────────────────
    /// <summary>push a new array object.</summary>
    NewArray,
    /// <summary>u16 i — arr[i] = value (arr under the top value).</summary>
    ArrayPut,
    /// <summary>u16 n — arr.length = n (elision accounting) + heap charge.</summary>
    ArrayFinish,
    /// <summary>push a new plain object chained to Object.prototype.</summary>
    NewObject,
    /// <summary>u16 k — obj.name = value (obj under the value); the
    /// value stays for the expression result.</summary>
    PutProp,
    /// <summary>obj[key.ToJsString()] = value (obj, key, value on stack);
    /// value stays.</summary>
    PutPropDyn,
    /// <summary>u16 k — new RegExp object (pattern/flags in Constants[k]).</summary>
    NewRegex,

    // ── operators ───────────────────────────────────────────────────────
    /// <summary>b sub — pop right, left; push result (full binary table).</summary>
    Binary,
    /// <summary>b sub — pop right, old; push the compound result.</summary>
    Compound,
    /// <summary>b sub, b prefix, u16 site — ++/-- on an identifier
    /// (fresh resolution + arguments sync; postfix yields ToNumber(old)).</summary>
    UpdateName,
    /// <summary>b sub, b prefix, u16 k — ++/-- on obj.name (object
    /// evaluated once; postfix yields the raw old value).</summary>
    UpdateProp,
    /// <summary>b sub — !, ~, +, -, typeof of a value.</summary>
    Unary,
    /// <summary>pop key, pop container; push `key in obj`.</summary>
    OpIn,
    /// <summary>pop ctor, pop value; push instanceof (era TypeError text).</summary>
    OpInstanceof,
    /// <summary>pop value — throw it as a JS value.</summary>
    Throw,
    /// <summary>u16 k — throw a runtime JsInterpreterException with the
    /// message constant (invalid assignment target).</summary>
    RuntimeError,

    // ── control flow ────────────────────────────────────────────────────
    Jmp,            // i32 target
    JmpTrue,        // i32 target — branch on ToBoolean(pop)
    JmpFalse,       // i32 target
    /// <summary>i32 target — branch WITHOUT popping (&&/|| value
    /// semantics: the kept operand is the result).</summary>
    JmpTrueKeep,
    JmpFalseKeep,
    /// <summary>i32 end — abort the current statement sequence when the
    /// interpreter flow state is set (flow leaked in through nested
    /// programs).</summary>
    CheckFlow,
    /// <summary>timeout checkpoint (sampled clock, like CheckTimeout).</summary>
    Checkpoint,
    /// <summary>i32 loopHead — loop back-edge: checkpoint + JIT hot count.</summary>
    LoopBackedge,
    /// <summary>u16 labelsK, i32 end — the loop bottom: consume a matching
    /// dynamic continue and fall through, stop on a matching/unclaimed
    /// dynamic break (jump end), keep going on no flow (ExitsLoop).</summary>
    ExitsLoop,
    /// <summary>u16 labelsK — labeled-statement / switch end: consume an
    /// unlabeled or matching-label dynamic break (ExecuteLabelled /
    /// ExecuteSwitch tails).</summary>
    ConsumeBreak,

    // ── with / for-in ──────────────────────────────────────────────────
    /// <summary>pop object; box primitives; push a JsWithScope (era
    /// TypeError "'x' has no properties" for null/undefined).</summary>
    WithEnter,
    /// <summary>pop the with-scope pushed by WithEnter.</summary>
    WithExit,
    /// <summary>u16 site — pop the for-in object; build the key enumerator
    /// (array index order, prototype chain walk, Object.prototype skipped)
    /// in the site's frame cells; null/undefined → zero iterations.</summary>
    ForInPrep,
    /// <summary>u16 site, i32 end — advance the enumerator; jump end when
    /// exhausted or the property vanished before its turn; otherwise push
    /// the key string (the compiled binding code follows this op).</summary>
    ForInNext,
    /// <summary>u16 site — pop the body value into the completion cell
    /// when no flow is set (era completion semantics).</summary>
    ForInDone,

    // ── try/catch/finally ──────────────────────────────────────────────
    /// <summary>u16 k — enter the catch scope binding the caught value on
    /// the stack (lexical child scope, not a variable environment).</summary>
    CatchEnter,
    /// <summary>u16 site — enter the finally region: save the flow state,
    /// clear it, record any pending exception in the cells.</summary>
    FinallyEnter,
    /// <summary>u16 site — finalizer completed: finalizer flow wins (any
    /// pending exception drops); otherwise restore the saved flow and
    /// rethrow a pending exception.</summary>
    FinallyEnd,
    /// <summary>u16 labelsK — break leaked into a region that must run a
    /// finally: set the interpreter flow (label included) so the dynamic
    /// dispatch carries it through the finalizer.</summary>
    FlowBreak,
    /// <summary>u16 labelsK — same for continue.</summary>
    FlowContinue,
    /// <summary>pop value — set interpreter flow to Return(value) for the
    /// same handoff (used in finally-crossing returns and top-level
    /// program returns).</summary>
    FlowReturn,

    // ── statement plumbing ─────────────────────────────────────────────
    /// <summary>u16 cell — pop the finished statement's value into the
    /// sequence result cell.</summary>
    StashResult,
    /// <summary>u16 cell — push the sequence result cell.</summary>
    UnstashResult,
    /// <summary>after a test evaluation: DebugLog IF_TEST hook (value
    /// stays).</summary>
    DebugIfTest,
    /// <summary>pop the frame's return value and finish the frame.</summary>
    Return,
}

/// <summary>Sub-opcodes for Binary/Compound/Update/Unary — compiled from
/// the parser's operator strings.</summary>
internal enum JsBinOp : byte
{
    Add, Sub, Mul, Div, Mod,
    BitAnd, BitOr, BitXor, Shl, Shr, UShr,
    Eq, Ne, Seq, Sne,
    Lt, Gt, Le, Ge,
    Not, BitNot, Plus, Minus, Typeof,
    Inc, Dec,
}

/// <summary>
/// A compiled function or program. Immutable after compilation.
/// Constants: boxed JsValue (Ldc), string names, JsNameSite, FunctionInfo,
/// RegexInfo. Name sites are shared between the compiler and the frame.
/// </summary>
internal sealed class JsFunctionCode
{
    public required string DebugName;
    public required byte[] Code;
    public required object?[] Constants;
    public required int MaxStack;
    public required int RefSlotCount;       // prepared-assignment refs (frame ObjCells)
    public required int SiteSlotCount;      // for-in / finally / result cells (frame cells)
    public required HandlerRegion[] Handlers;

    /// <summary>Compile-time refusal: the function defers to the
    /// tree-walking interpreter. Currently nothing refuses; the
    /// per-function fallback path stays plumbed (and logged via
    /// RETRO96_VM_FALLBACK_LOG=1) for hard cases.</summary>
    public bool InterpreterOnly;
    public string? FallbackReason;

    // ── JIT tier (Phase 4) ─────────────────────────────────────────────
    /// <summary>Hotness: function/program entries + loop back-edges. Once
    /// this reaches JsEngineOptions.JitHotThreshold the JIT tier compiles
    /// the unit (or refuses, once — never retried).</summary>
    internal long HotCount;
    /// <summary>Cached compiled entry (null until hot + compiled).</summary>
    internal JsJitEntry? JitEntry;
    /// <summary>Set when a compilation was attempted (success or refusal);
    /// refusals never retry.</summary>
    internal bool JitTried;
    /// <summary>Refusal reason for the fallback log.</summary>
    internal string? JitRefusal;

    public override string ToString() => DebugName;
}

/// <summary>Per-identifier-access site: name + the slot cache the
/// tree-walker keeps on Identifier nodes (revalidated by name on every
/// use, so eval/delete/scope changes only cost a fresh search).</summary>
internal sealed class JsNameSite
{
    public required string Name;
    public int Slot = -1;
    public int RefIndex = -1;      // frame slot for the prepared assignment ref
    public override string ToString() => Name;
}

/// <summary>Assignment target reference captured before the RHS runs
/// (§11.13.1), stored in a frame slot so recursion cannot clobber it.</summary>
internal sealed class JsAssignRef
{
    public JsScope? Target;
    public string Name = "";
    public bool SyncGlobalFallback;
}

/// <summary>Function literal info in the constant pool.</summary>
internal sealed class JsFunctionInfo
{
    public required FunctionExpr Body;
    public required string[] ParamNames;
}

/// <summary>Regex literal info in the constant pool.</summary>
internal sealed class JsRegexInfo
{
    public required string Pattern;
    public required string Flags;
}

/// <summary>Handler region. Innermost region containing the pc wins.
/// JS-catchable exceptions (JsThrownException, JsInterpreterException
/// converted to an Error object) route to CatchPc with the value on the
/// stack; everything else routes to FinallyPc with the exception pending,
/// or rethrows. A second region covering try+catch routes catch-code
/// exceptions to the finally only — mirroring ExecuteTry's nesting.</summary>
internal sealed class HandlerRegion
{
    public int Start, End;          // protected pc range (End exclusive)
    public int CatchPc = -1;
    public int FinallyPc = -1;
    public int StackHeight;
    public int ScopeDepth;
}

internal static class JsBytecode
{
    public static string Disassemble(JsFunctionCode code)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"function {code.DebugName}  (code={code.Code.Length}B consts={code.Constants.Length} " +
                      $"refs={code.RefSlotCount} sites={code.SiteSlotCount} stack={code.MaxStack})");
        for (int i = 0; i < code.Handlers.Length; i++)
        {
            var h = code.Handlers[i];
            sb.AppendLine($"  handler[{i}] range=[{h.Start},{h.End}) catch={h.CatchPc} finally={h.FinallyPc} " +
                          $"stack={h.StackHeight} scopes={h.ScopeDepth}");
        }
        var buf = code.Code;
        int pc = 0;
        while (pc < buf.Length)
        {
            int at = pc;
            var op = (JsOp)buf[pc++];
            string operand = "";
            switch (op)
            {
                case JsOp.Ldc: { int k = ReadU16(buf, ref pc); operand = $"k={k} {Desc(code, k)}"; break; }
                case JsOp.LdcI32: operand = $"n={ReadI32(buf, ref pc)}"; break;
                case JsOp.LdName:
                case JsOp.TypeofName:
                case JsOp.PrepAssign:
                case JsOp.StorePrepared:
                case JsOp.StName:
                case JsOp.StNameNoSync:
                case JsOp.DelName:
                case JsOp.DeclVar:
                { int k = ReadU16(buf, ref pc); operand = $"site[{k}] {Desc(code, k)}"; break; }
                case JsOp.GetProp:
                case JsOp.SetProp:
                case JsOp.DelProp:
                case JsOp.FuncDecl:
                case JsOp.MakeFunc:
                case JsOp.NewRegex:
                case JsOp.PutProp:
                case JsOp.CatchEnter:
                { int k = ReadU16(buf, ref pc); operand = $"k[{k}] {Desc(code, k)}"; break; }
                case JsOp.Call:
                {
                    int argc = ReadU16(buf, ref pc); int k = ReadU16(buf, ref pc);
                    operand = $"argc={argc} name={Desc(code, k)}"; break;
                }
                case JsOp.New:
                {
                    int argc = ReadU16(buf, ref pc); int k = ReadU16(buf, ref pc);
                    operand = $"argc={argc} name={Desc(code, k)}"; break;
                }
                case JsOp.CallMethod: operand = $"argc={ReadU16(buf, ref pc)}"; break;
                case JsOp.ArrayPut: operand = $"i={ReadU16(buf, ref pc)}"; break;
                case JsOp.ArrayFinish: operand = $"n={ReadU16(buf, ref pc)}"; break;
                case JsOp.Binary:
                case JsOp.Compound:
                case JsOp.Unary:
                {
                    var sub = (JsBinOp)buf[pc++];
                    operand = sub.ToString();
                    if (op == JsOp.Unary) operand += buf[pc++] != 0 ? " prefix" : " postfix";
                    break;
                }
                case JsOp.UpdateName:
                {
                    var sub = (JsBinOp)buf[pc++]; var pre = buf[pc++]; int k = ReadU16(buf, ref pc);
                    operand = $"{sub} {(pre != 0 ? "pre" : "post")} site[{k}]"; break;
                }
                case JsOp.UpdateProp:
                {
                    var sub = (JsBinOp)buf[pc++]; var pre = buf[pc++]; int k = ReadU16(buf, ref pc);
                    operand = $"{sub} {(pre != 0 ? "pre" : "post")} k[{k}] {Desc(code, k)}"; break;
                }
                case JsOp.Jmp:
                case JsOp.JmpTrue:
                case JsOp.JmpFalse:
                case JsOp.JmpTrueKeep:
                case JsOp.JmpFalseKeep:
                case JsOp.CheckFlow:
                case JsOp.LoopBackedge:
                    operand = $"-> {ReadI32(buf, ref pc)}"; break;
                case JsOp.ConsumeBreak:
                case JsOp.FlowBreak:
                case JsOp.FlowContinue:
                { int k = ReadU16(buf, ref pc); operand = $"labels[{k}] {Desc(code, k)}"; break; }
                case JsOp.ExitsLoop:
                { int k = ReadU16(buf, ref pc); int end = ReadI32(buf, ref pc); operand = $"labels[{k}] end={end}"; break; }
                case JsOp.SpillValue:
                case JsOp.LoadValue:
                { int k = ReadU16(buf, ref pc); operand = $"cell[{k}]"; break; }
                case JsOp.NavMemberIfString:
                { int k = ReadU16(buf, ref pc); int end = ReadI32(buf, ref pc); operand = $"k[{k}] end={end}"; break; }
                case JsOp.NavMemberDynIfString:
                { int end = ReadI32(buf, ref pc); operand = $"end={end}"; break; }
                case JsOp.GetIndexName:
                { int a = ReadU16(buf, ref pc); int b = ReadU16(buf, ref pc); operand = $"obj[{a}] idx[{b}]"; break; }
                case JsOp.AddI32:
                { int n = ReadI32(buf, ref pc); operand = $"n={n}"; break; }
                case JsOp.SetPropCells:
                { int a = ReadU16(buf, ref pc); int b = ReadU16(buf, ref pc); operand = $"objCell[{a}] keyCell[{b}]"; break; }
                case JsOp.NavIfString:
                { int end = ReadI32(buf, ref pc); operand = $"end={end}"; break; }
                case JsOp.SetPropForIn:
                { int k = ReadU16(buf, ref pc); operand = $"k[{k}] {Desc(code, k)}"; break; }
                case JsOp.ForInPrep:
                case JsOp.ForInDone:
                case JsOp.FinallyEnter:
                case JsOp.FinallyEnd:
                { int k = ReadU16(buf, ref pc); operand = $"site[{k}]"; break; }
                case JsOp.ForInNext:
                { int k = ReadU16(buf, ref pc); int end = ReadI32(buf, ref pc); operand = $"site[{k}] end={end}"; break; }
                case JsOp.StashResult:
                case JsOp.UnstashResult:
                case JsOp.RuntimeError:
                { int k = ReadU16(buf, ref pc); operand = $"cell[{k}] {Desc(code, k)}"; break; }
                default: break;
            }
            sb.AppendLine($"  {at,5}  {op,-15} {operand}");
        }
        return sb.ToString();
    }

    private static string Desc(JsFunctionCode code, int k)
    {
        if (k < 0 || k >= code.Constants.Length) return "?";
        return code.Constants[k] switch
        {
            null => "(null)",
            JsValue v => v.Type switch
            {
                JsType.String => $"'{v.GetString()}'",
                _ => v.ToJsString(),
            },
            string s => $"'{s}'",
            JsNameSite site => site.Name,
            JsFunctionInfo f => $"function {f.Body.Id?.Name ?? "<anonymous>"}",
            JsRegexInfo r => $"/{r.Pattern}/{r.Flags}",
            _ => code.Constants[k]!.ToString() ?? "?",
        };
    }

    internal static ushort ReadU16(byte[] b, ref int pc) =>
        (ushort)(b[pc++] | (b[pc++] << 8));

    internal static int ReadI32(byte[] b, ref int pc) =>
        b[pc++] | (b[pc++] << 8) | (b[pc++] << 16) | (b[pc++] << 24);

    internal static int OperandSize(JsOp op) => op switch
    {
        JsOp.Ldc or JsOp.GetProp or JsOp.SetProp or JsOp.DelProp or JsOp.FuncDecl
            or JsOp.MakeFunc or JsOp.NewRegex or JsOp.PutProp or JsOp.CatchEnter
            or JsOp.ArrayPut or JsOp.ArrayFinish
            or JsOp.LdName or JsOp.TypeofName or JsOp.PrepAssign or JsOp.StorePrepared
            or JsOp.StName or JsOp.StNameNoSync or JsOp.DelName or JsOp.DeclVar
            or JsOp.StashResult or JsOp.UnstashResult or JsOp.RuntimeError
            or JsOp.SpillValue or JsOp.LoadValue
            or JsOp.ConsumeBreak or JsOp.FlowBreak or JsOp.FlowContinue
            or JsOp.ForInPrep or JsOp.ForInDone or JsOp.FinallyEnter or JsOp.FinallyEnd
            or JsOp.CallMethod => 2,
        JsOp.LdcI32 or JsOp.Jmp or JsOp.JmpTrue or JsOp.JmpFalse or JsOp.JmpTrueKeep
            or JsOp.JmpFalseKeep or JsOp.CheckFlow or JsOp.LoopBackedge => 4,
        JsOp.ExitsLoop or JsOp.NavMemberIfString => 6,
        JsOp.NavMemberDynIfString or JsOp.NavIfString => 4,
        JsOp.SetPropForIn => 2,
        JsOp.GetIndexName or JsOp.SetPropCells => 4,
        JsOp.AddI32 => 4,
        JsOp.Call or JsOp.New => 4,             // u16 + u16
        JsOp.UpdateName or JsOp.UpdateProp => 4,// b + b + u16
        JsOp.Binary or JsOp.Compound => 1,
        JsOp.Unary => 2,                        // b + b
        JsOp.ForInNext => 6,                    // u16 + i32
        _ => 0,
    };
}
