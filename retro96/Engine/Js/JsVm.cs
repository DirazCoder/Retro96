using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Retro96.Engine.Js;

/// <summary>
/// The bytecode VM (Phase 2 of docs/js-vm-design.md).
///
/// Every opcode routes its runtime work through the same machinery the
/// tree-walking interpreter uses — JsScope chains (with/eval/arguments
/// semantics), JsObject virtual Get/Set (DOM bindings), the shared
/// per-call scope construction (CreateFunctionScope), the shared property
/// helpers (GetProperty/SetProperty), the same error message wording, the
/// same navigation hooks, and the same sampled timeout budget. Only the
/// dispatch changes: a flat switch loop over compact bytecode instead of
/// recursive AST walking.
///
/// Frames: one per script function call, one per top-level program. Break/
/// continue/return are static jumps inside a frame; flow that leaks in
/// through nested programs (eval) travels on the interpreter's flow state
/// and is checked at statement boundaries — exactly like the reference.
/// Exceptions dispatch through the compile-time handler-region table.
/// </summary>
internal sealed class JsVm
{
    private readonly JsInterpreter _interp;

    private static readonly ConditionalWeakTable<ProgramNode, ProgramCacheEntry> _programCodes = new();
    private static readonly ConditionalWeakTable<FunctionExpr, JsFunctionCode> _functionCodes = new();

    private JsJitEntry? _jitTransfer;   // OSR: set by a loop back-edge that
                                       // crossed the JIT threshold; RunLoop
                                       // transfers the frame mid-loop

    // ── frame pool ─────────────────────────────────────────────────────
    // A JS→JS call used to allocate four objects per invocation (Frame +
    // Stack + Cells + ObjCells). Pooled frames reuse the arrays when the
    // recycled frame is big enough for the incoming code, so the steady
    // state of a hot call loop allocates nothing. Semantics-neutral: the
    // reset clears every cell the compiler's write-before-read contract
    // relies on, plus the reference slots (assign refs, enum state, pending
    // exceptions, region state) that must not leak across calls.
    private readonly Stack<Frame> _framePool = new();
    private const int FramePoolLimit = 128;

    private sealed class ProgramCacheEntry
    {
        public bool AllowTopLevelReturn;
        public JsFunctionCode? Code;
    }

    private static readonly bool _disasmEnabled =
        Environment.GetEnvironmentVariable("RETRO96_JS_DISASM") == "1";
    private static readonly bool _fallbackLogEnabled =
        Environment.GetEnvironmentVariable("RETRO96_VM_FALLBACK_LOG") == "1";
    internal static readonly long[] OpCounts = new long[256];
    internal static bool _opStatsEnabled;
    private static readonly bool _opTraceEnabled =
        Environment.GetEnvironmentVariable("VM_OP_TRACE") == "1";
    private static readonly bool _spTraceEnabled =
        Environment.GetEnvironmentVariable("VM_SP_TRACE") == "1";

    public JsVm(JsInterpreter interpreter) => _interp = interpreter;

    // ─────────────────────────────────────────────────────────────────────
    // Entry points (called from JsInterpreter; fallback = tree walking)
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Run a parsed program on the VM. On completion the pending
    /// top-level flow is left on the interpreter's flow state exactly like
    /// the tree-walker's statement loop, so Execute's shared tail applies.
    /// Returns false when the program must run on the tree-walker.</summary>
    internal bool TryRunProgram(ProgramNode program, JsScope scope, ref JsValue result,
                                bool allowTopLevelReturn = false)
    {
        var code = CompileProgramCached(program, allowTopLevelReturn);
        if (code is null)
            return false;

        // the same hoist the tree path performs (eval-depth rules included)
        _interp.Hoist(program.Body, scope);

        var frame = NewFrame(code, scope);
        var prev = _interp.CurrentScope;
        try
        {
            _interp.CurrentScope = scope;
            if (JsEngineOptions.JitEnabled && BumpHot(code) is { } jitEntry)
                RunJitLoop(frame, jitEntry);
            else
                RunLoop(frame);
            result = frame.Result;
            return true;
        }
        catch (Exception ex) when (ShouldFallbackToTree(code, ex))
        {
            LogFallback(code, ex);
            return false;
        }
        finally
        {
            _interp.CurrentScope = prev;
            ReleaseFrame(frame);
        }
    }

    /// <summary>Run a compiled script-function body (the scope was built by
    /// the shared CreateFunctionScope). Leftover dynamic flow is consumed
    /// at the function boundary like TakeReturnValue.</summary>
    internal bool TryRunFunctionBody(JsFunction func, FunctionExpr body, JsScope funcScope, out JsValue value)
    {
        var code = CompileFunctionCached(body);
        if (code is null)
        {
            value = JsValue.Undefined;
            return false;
        }

        var frame = NewFrame(code, funcScope);
        var prev = _interp.CurrentScope;
        try
        {
            _interp.CurrentScope = funcScope;
            if (JsEngineOptions.JitEnabled && BumpHot(code) is { } jitEntry)
                RunJitLoop(frame, jitEntry);
            else
                RunLoop(frame);
            // Function boundary: TakeReturnValue semantics — a leaked
            // dynamic Return yields its value, other flow yields undefined
            // and is cleared.
            if (_interp._flow != JsInterpreter.Flow.None)
            {
                value = _interp._flow == JsInterpreter.Flow.Return
                    ? _interp._flowValue
                    : JsValue.Undefined;
                _interp.TakeReturnValue();
            }
            else
            {
                value = frame.Result;
            }
            return true;
        }
        catch (Exception ex) when (ShouldFallbackToTree(code, ex))
        {
            LogFallback(code, ex);
            value = JsValue.Undefined;
            return false;
        }
        finally
        {
            _interp.CurrentScope = prev;
            ReleaseFrame(frame);
        }
    }

    private static bool ShouldFallbackToTree(JsFunctionCode code, Exception ex) =>
        ex is JsVmCompileException;

    private static void LogFallback(JsFunctionCode code, Exception ex)
    {
        if (!_fallbackLogEnabled) return;
        Retro96.DebugLog.JsWrite($"VM_FALLBACK {code.DebugName}: {ex.Message}");
    }

    private JsFunctionCode? CompileProgramCached(ProgramNode program, bool allowTopLevelReturn)
    {
        if (!_programCodes.TryGetValue(program, out var entry))
        {
            entry = new ProgramCacheEntry();
            _programCodes.Add(program, entry);
        }
        if (entry.Code is null || entry.AllowTopLevelReturn != allowTopLevelReturn)
        {
            entry.Code = TryCompile(() => JsCompiler.CompileProgram(program, allowTopLevelReturn),
                "program");
            entry.AllowTopLevelReturn = allowTopLevelReturn;
        }
        return entry.Code;
    }

    /// <summary>Run an already-compiled script-function body on a scope
    /// the fast-call path built (the compile lookup and the tree-fallback
    /// catch of TryRunFunctionBody are gone: compilation happened at
    /// template-build time, so a JsVmCompileException is impossible).</summary>
    internal JsValue RunFunctionFast(JsFunction func, JsFunctionCode code, JsScope funcScope)
    {
        var frame = NewFrame(code, funcScope);
        var prev = _interp.CurrentScope;
        try
        {
            _interp.CurrentScope = funcScope;
            if (JsEngineOptions.JitEnabled && BumpHot(code) is { } jitEntry)
                RunJitLoop(frame, jitEntry);
            else
                RunLoop(frame);
            if (_interp._flow != JsInterpreter.Flow.None)
            {
                var value = _interp._flow == JsInterpreter.Flow.Return
                    ? _interp._flowValue
                    : JsValue.Undefined;
                _interp.TakeReturnValue();
                return value;
            }
            return frame.Result;
        }
        finally
        {
            _interp.CurrentScope = prev;
            ReleaseFrame(frame);
        }
    }

    /// <summary>Compile (once, cached) a function body for the fast-call
    /// template — same cache TryRunFunctionBody uses, so a body that ran
    /// before is not recompiled.</summary>
    internal JsFunctionCode? CompileFunctionCode(FunctionExpr body) => CompileFunctionCached(body);

    private JsFunctionCode? CompileFunctionCached(FunctionExpr body)
    {
        if (!_functionCodes.TryGetValue(body, out var code))
        {
            code = TryCompile(() => JsCompiler.CompileFunction(body), $"function {body.Id?.Name ?? "<anonymous>"}");
            _functionCodes.Add(body, code!);
        }
        return code;
    }

    private JsFunctionCode? TryCompile(Func<JsFunctionCode> compile, string name)
    {
        try
        {
            var code = compile();
            if (code.InterpreterOnly)
            {
                if (_fallbackLogEnabled)
                    Retro96.DebugLog.JsWrite($"VM_FALLBACK {name}: {code.FallbackReason ?? "compiler refused"}");
                return null;
            }
            if (_disasmEnabled)
                Retro96.DebugLog.JsWrite(JsBytecode.Disassemble(code));
            return code;
        }
        catch (Exception ex)
        {
            // A compiler defect must never break the page — run this unit
            // on the reference tree-walker instead (and log it).
            Retro96.DebugLog.JsWrite($"VM_COMPILE_ERROR {name}: {ex.GetType().Name}: {ex.Message}");
            throw new JsVmCompileException(ex.Message);
        }
    }

    private sealed class JsVmCompileException : Exception
    {
        public JsVmCompileException(string message) : base(message) { }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Frames
    // ─────────────────────────────────────────────────────────────────────

    internal sealed class Frame
    {
        public JsFunctionCode Code = null!;
        public JsScope Scope = null!;
        public JsValue[] Stack = null!;
        public int Sp;
        public int Pc;
        public JsValue[] Cells = null!;            // result / finally / for-in completion cells
        public object?[] ObjCells = null!;         // assign refs + enum state + pending exceptions
        public int RefSlotBase;                    // ObjCells offset for site cells
        public JsScope[] ScopePushes = Array.Empty<JsScope>();
        public int ScopePushCount;
        public int CheckCountdown = 32;
        public JsValue Result;
        public Exception? PendingException;
    }

    internal sealed class ForInState
    {
        public JsObject Obj = null!;
        public string[] Keys = null!;
        public int Index = -1;
    }

    private Frame NewFrame(JsFunctionCode code, JsScope scope)
    {
        int stackNeed = code.MaxStack + 8;
        int cellsNeed = code.SiteSlotCount;
        int objCellsNeed = code.RefSlotCount + code.SiteSlotCount + 1;

        Frame f;
        lock (_framePool)
        {
            f = _framePool.Count > 0 ? _framePool.Pop() : new Frame();
        }
        if (f.Stack is null || f.Stack.Length < stackNeed) f.Stack = new JsValue[stackNeed];
        if (f.Cells is null || f.Cells.Length < cellsNeed) f.Cells = new JsValue[cellsNeed];
        else if (cellsNeed > 0) Array.Clear(f.Cells, 0, cellsNeed);
        if (f.ObjCells is null || f.ObjCells.Length < objCellsNeed) f.ObjCells = new object?[objCellsNeed];
        // clear the WHOLE array, not just the compiler-known prefix: the JIT
        // grows ObjCells beyond objCellsNeed for per-region specialization
        // states, and a pooled frame must never hand a region a previous
        // call's sticky-deopt state
        else Array.Clear(f.ObjCells, 0, f.ObjCells.Length);

        f.Code = code;
        f.Scope = scope;
        f.Sp = 0;
        f.Pc = 0;
        f.RefSlotBase = code.RefSlotCount;
        f.ScopePushCount = 0;
        f.CheckCountdown = 32;
        f.Result = default;
        f.PendingException = null;
        return f;
    }

    /// <summary>Return a finished frame to the pool. Called only after the
    /// frame's execution (or its exception dispatch) is fully complete —
    /// the caller must never touch the frame again afterward.</summary>
    private void ReleaseFrame(Frame f)
    {
        if (f.ScopePushCount != 0)
            UnwindFrame(f);   // defensive: an unwound path missed its exit
        f.Code = null!;
        f.Scope = null!;
        lock (_framePool)
        {
            if (_framePool.Count < FramePoolLimit)
                _framePool.Push(f);
        }
    }

    internal void UnwindFrame(Frame f)
    {
        while (f.ScopePushCount > 0)
        {
            f.ScopePushCount--;
            _interp.CurrentScope = f.ScopePushes[f.ScopePushCount].Parent!;
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // The loop
    // ─────────────────────────────────────────────────────────────────────

    // ────────────────────────────────────────────────────────────────
    // JIT tier (Phase 4): entry-point hot counting, compiled
    // invocation and OSR transfer. See JsJit for the compiler and
    // docs/js-vm-design.md §6.
    // ────────────────────────────────────────────────────────────────

    /// <summary>Per-engine JIT compile budget. Each DynamicMethod's first
    // invocation costs a full RyuJIT compile (~5ms) even with the
    // compile-time self-verification skipped, so a script that evals
    // thousands of one-shot functions (js1_5 regress-451322 builds 200k
    // `new Function` bodies, each called once) would burn minutes of pure
    // compilation for code that runs once. Real 1996 pages have tens of
    // distinct functions, never thousands. After the budget is spent the
    // remaining functions stay on the VM (refused once, logged like any
    // other refusal). This is also the engine's memory bound: a hostile
    // page cannot grow an unbounded pool of compiled methods.</summary>
    internal const int JitCompileBudget = 8192;
    private int _jitCompilesUsed;

    /// <summary>Count an entry (function call or program run); compile
    /// once the code is hot. Returns the compiled entry, or null while
    /// cold / after a refusal (never retried). The steady state (already
    /// compiled or refused) is a couple of field reads — calls must not
    /// pay for tiering bookkeeping once the decision has been made. The
    /// count itself is a heuristic: a torn increment across engine
    /// instances only shifts when compilation fires, never what it
    /// computes, so no interlocked is spent on it.</summary>
    private JsJitEntry? BumpHot(JsFunctionCode code)
    {
        if (code.JitEntry is { } compiled) return compiled;
        if (code.JitTried) return null;
        if (_jitCompilesUsed >= JitCompileBudget)
        {
            code.JitTried = true;
            code.JitRefusal = "compile budget exhausted — one-shot eval flood protection";
            System.Threading.Interlocked.Increment(ref JsJit.StatRefused);
            JsJit.RecordRefusal(code);
            return null;
        }
        long n = ++code.HotCount;
        if (n < JsEngineOptions.JitHotThreshold) return null;
        var entry = JsJit.GetOrCompile(code);
        if (entry != null) _jitCompilesUsed++;
        return entry;
    }

    /// <summary>Runs the frame on a compiled entry. Exceptions dispatch
    /// through the same handler table the VM uses and re-enter the
    /// compiled code at the handler pc (the entry switch); a JsTimeoutException
    /// fires through the same countdown checkpoints. Mirrors RunLoop.</summary>
    private void RunJitLoop(Frame f, JsJitEntry entry)
    {
        System.Threading.Interlocked.Increment(ref JsJit.StatCompiledRuns);
        while (true)
        {
            try
            {
                entry(_interp, f);
                return;
            }
            catch (Exception ex)
            {
                if (!DispatchException(f, ex))
                {
                    if (ex is IndexOutOfRangeException or InvalidOperationException or InvalidProgramException
                        or NullReferenceException)
                        Console.Error.WriteLine($"JIT CRASH pc={f.Pc} sp={f.Sp} fn={f.Code.DebugName}: {ex.GetType().Name} {ex.Message}");
                    UnwindFrame(f);
                    throw;
                }
                // handler entered — re-enter the compiled code at the new pc
            }
        }
    }

    private void RunLoop(Frame f)
    {
        while (true)
        {
            try
            {
                ExecuteLoop(f);
                var entry = _jitTransfer;
                if (entry != null)
                {
                    // OSR: a loop back-edge crossed the threshold; the
                    // frame continues in compiled code from the loop head
                    _jitTransfer = null;
                    RunJitLoop(f, entry);
                }
                return;
            }
            catch (Exception ex)
            {
                if (!DispatchException(f, ex))
                {
                    if (ex is IndexOutOfRangeException or InvalidOperationException)
                        Console.Error.WriteLine($"VM CRASH pc={f.Pc} sp={f.Sp} fn={f.Code.DebugName}: {ex.GetType().Name} {ex.Message}");
                    UnwindFrame(f);
                    throw;
                }
                // handler entered — the loop continues at the new pc
            }
        }
    }

    private void ExecuteLoop(Frame f)
    {
        var code = f.Code.Code;
        var consts = f.Code.Constants;
        var stack = f.Stack;
        var interp = _interp;

        while (true)
        {
            int opPc = f.Pc;
            var op = (JsOp)code[opPc];
            int pc = opPc + 1;                 // operand start
            int next = pc + JsBytecode.OperandSize(op);   // next instruction
            int newPc = -1;                    // branch target (>= 0 ⇒ jumped)


            if (_opStatsEnabled) OpCounts[(byte)op]++;
            if (_opTraceEnabled)
                Console.Error.WriteLine($"{f.Code.DebugName}:{opPc,4} {op,-15} sp={f.Sp}");

            switch (op)
            {
                case JsOp.Ldc:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    stack[f.Sp++] = (JsValue)consts[k]!;
                    break;
                }
                case JsOp.LdcI32:
                {
                    int n = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    stack[f.Sp++] = JsValue.From(n);
                    break;
                }
                case JsOp.LdUndef: stack[f.Sp++] = JsValue.Undefined; break;
                case JsOp.LdNull: stack[f.Sp++] = JsValue.Null; break;
                case JsOp.LdTrue: stack[f.Sp++] = JsValue.True; break;
                case JsOp.LdFalse: stack[f.Sp++] = JsValue.False; break;
                case JsOp.Pop: f.Sp--; break;
                case JsOp.Dup: stack[f.Sp] = stack[f.Sp - 1]; f.Sp++; break;
                case JsOp.SpillValue:
                {
                    int cell = code[pc] | (code[pc + 1] << 8);
                    f.Cells[cell] = stack[--f.Sp];
                    break;
                }
                case JsOp.LoadValue:
                {
                    int cell = code[pc] | (code[pc + 1] << 8);
                    stack[f.Sp++] = f.Cells[cell];
                    break;
                }
                case JsOp.This:
                {
                    var t = interp.CurrentScope.Get("this");
                    if (t.Type == JsType.Undefined) t = interp.GlobalThis();
                    stack[f.Sp++] = t;
                    break;
                }

                // ── names ──
                case JsOp.LdName:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    JsValue value;
                    if (interp.CurrentScope.TryGetSlot(site.Name, ref site.Slot, out value))
                    {
                        interp.DebugVariableRead(site.Name, value);
                    }
                    else if (!interp.CurrentScope.TryGet(site.Name, out value))
                    {
                        throw new JsReferenceErrorException($"{site.Name} is not defined");
                    }
                    else
                    {
                        interp.DebugVariableRead(site.Name, value);
                    }
                    stack[f.Sp++] = value;
                    break;
                }
                case JsOp.TypeofName:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    stack[f.Sp++] = JsValue.From(interp.CurrentScope.Has(site.Name)
                        ? JsInterpreter.Typeof(interp.CurrentScope.Get(site.Name))
                        : "undefined");
                    break;
                }
                case JsOp.PrepAssign:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    f.ObjCells[site.RefIndex] = ResolveAssignmentSink(interp.CurrentScope, site.Name);
                    break;
                }
                case JsOp.StorePrepared:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    var value = stack[--f.Sp];
                    var sink = (JsAssignRef)f.ObjCells[site.RefIndex]!;
                    sink.Target!.Put(sink.Name, value);
                    if (sink.SyncGlobalFallback)
                        sink.Target.GlobalFallback?.Set(sink.Name, value);
                    JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, value);
                    interp.DebugVariableWrite(site.Name, value);
                    stack[f.Sp++] = value;
                    break;
                }
                case JsOp.StName:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    var value = stack[--f.Sp];
                    interp.CurrentScope.Set(site.Name, value);
                    JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, value);
                    interp.DebugVariableWrite(site.Name, value);
                    break;
                }
                case JsOp.StNameNoSync:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    var value = stack[--f.Sp];
                    interp.CurrentScope.Set(site.Name, value);
                    break;
                }
                case JsOp.DelName:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    stack[f.Sp++] = JsValue.From(interp.CurrentScope.Delete(site.Name));
                    break;
                }
                case JsOp.DeclVar:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsNameSite)consts[k]!;
                    if (interp.EvalDepth > 0)
                        interp.CurrentScope.DefineInVariableEnvEval(site.Name, JsValue.Undefined);
                    else
                        interp.CurrentScope.DeclareInVariableEnv(site.Name);
                    break;
                }

                // ── properties ──
                case JsOp.GetProp:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var target = stack[--f.Sp];
                    stack[f.Sp++] = JsInterpreter.GetProperty(target, (string)consts[k]!);
                    break;
                }
                case JsOp.GetPropDyn:
                {
                    var key = stack[--f.Sp];
                    var target = stack[--f.Sp];
                    // dense inline read: bounds-checked flat-slot load when the
                    // key is an in-window integer and the slot is present;
                    // every miss (hole, out of window, non-array, prototype
                    // lookup) runs the shared full path
                    if (key.Type == JsType.Number && target.Type is (JsType.Object or JsType.Function))
                    {
                        var o = target.GetObjectOrFunction();
                        var fe = o.FastElements;
                        if (fe != null && o.Class == "Array")
                        {
                            double d = key.GetNumber();
                            if (d >= 0 && d < JsObject.DenseWindowLimit && d == (int)d)
                            {
                                int i = (int)d;
                                if (i < fe.Length && o.FastElementPresent![i])
                                {
                                    stack[f.Sp++] = fe[i];
                                    break;
                                }
                            }
                        }
                    }
                    if (TryFastIndex(key, target, out uint idx, out var plain))
                        stack[f.Sp++] = plain.GetElementOrDefault(idx);
                    else
                        stack[f.Sp++] = JsInterpreter.GetProperty(target, key.ToJsString());
                    break;
                }
                case JsOp.GetPropDynKeep:
                {
                    var key = stack[--f.Sp];
                    var target = stack[f.Sp - 1];
                    if (key.Type == JsType.Number && target.Type is (JsType.Object or JsType.Function))
                    {
                        var oK = target.GetObjectOrFunction();
                        var feK = oK.FastElements;
                        if (feK != null && oK.Class == "Array")
                        {
                            double dK = key.GetNumber();
                            if (dK >= 0 && dK < JsObject.DenseWindowLimit && dK == (int)dK)
                            {
                                int iK = (int)dK;
                                if (iK < feK.Length && oK.FastElementPresent![iK])
                                {
                                    stack[f.Sp++] = feK[iK];
                                    break;
                                }
                            }
                        }
                    }
                    if (TryFastIndex(key, target, out uint idxK, out var plainK))
                        stack[f.Sp++] = plainK.GetElementOrDefault(idxK);
                    else
                        stack[f.Sp++] = JsInterpreter.GetProperty(target, key.ToJsString());
                    break;
                }
                case JsOp.SetProp:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    string name = (string)consts[k]!;
                    var value = stack[--f.Sp];
                    var target = stack[--f.Sp];
                    if (Retro96.DebugLog.JsEnabled)
                        Retro96.DebugLog.JsWrite($"ASSIGN member='{name}' operator='=' target={JsInterpreter.DescribeJsValue(target)}");
                    JsInterpreter.SetProperty(target, name, value);
                    stack[f.Sp++] = value;
                    break;
                }
                case JsOp.SetPropDyn:
                {
                    var value = stack[--f.Sp];
                    var key = stack[f.Sp - 1];
                    var target = stack[f.Sp - 2];
                    // dense inline write: an in-bounds present-or-hole slot whose
                    // index is below both the backing array and the cached length
                    // is a plain stelem — growth, sparseness and length bumps run
                    // through SetElement, everything else through SetProperty
                    if (key.Type == JsType.Number && target.Type is (JsType.Object or JsType.Function))
                    {
                        var oS = target.GetObjectOrFunction();
                        if (oS.Class == "Array" && !oS.HasReadOnlyAttr)
                        {
                            double dS = key.GetNumber();
                            if (dS >= 0 && dS < JsObject.DenseWindowLimit && dS == (int)dS)
                            {
                                int iS = (int)dS;
                                var feS = oS.FastElements;
                                if (feS != null && iS < feS.Length && iS < oS.FastLength)
                                {
                                    feS[iS] = value;
                                    oS.FastElementPresent![iS] = true;
                                    f.Sp -= 2;
                                    stack[f.Sp++] = value;
                                    break;
                                }
                                oS.SetElement((uint)iS, value);
                                f.Sp -= 2;
                                stack[f.Sp++] = value;
                                break;
                            }
                        }
                    }
                    f.Sp -= 2;
                    if (TryFastIndex(key, target, out uint idxS, out var plainS))
                        plainS.SetElement(idxS, value);
                    else
                        JsInterpreter.SetProperty(target, key.ToJsString(), value);
                    stack[f.Sp++] = value;
                    break;
                }
                case JsOp.DelProp:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var target = stack[--f.Sp];
                    stack[f.Sp++] = DeleteMember(target, (string)consts[k]!);
                    break;
                }
                case JsOp.DelPropDyn:
                {
                    var key = stack[--f.Sp];
                    var target = stack[--f.Sp];
                    if (TryFastIndex(key, target, out uint idxD, out var plainD))
                        stack[f.Sp++] = JsValue.From(plainD.Delete(JsObject.IndexString(idxD)));
                    else
                        stack[f.Sp++] = DeleteMember(target, key.ToJsString());
                    break;
                }
                case JsOp.GetIndexName:
                {
                    // fused identifier[index]: slot-cached locals + the
                    // numeric element fast path
                    int objK = code[pc] | (code[pc + 1] << 8);
                    int idxK = code[pc + 2] | (code[pc + 3] << 8);
                    var objSite = (JsNameSite)consts[objK]!;
                    var idxSite = (JsNameSite)consts[idxK]!;
                    JsValue objValue, idxValue;
                    var scope = interp.CurrentScope;
                    if (!scope.TryGetSlot(objSite.Name, ref objSite.Slot, out objValue) &&
                        !scope.TryGet(objSite.Name, out objValue))
                        throw new JsReferenceErrorException($"{objSite.Name} is not defined");
                    if (!scope.TryGetSlot(idxSite.Name, ref idxSite.Slot, out idxValue) &&
                        !scope.TryGet(idxSite.Name, out idxValue))
                        throw new JsReferenceErrorException($"{idxSite.Name} is not defined");
                    if (TryFastIndex(idxValue, objValue, out uint gi, out var gplain))
                        stack[f.Sp++] = gplain.GetElementOrDefault(gi);
                    else
                        stack[f.Sp++] = JsInterpreter.GetProperty(objValue, idxValue.ToJsString());
                    break;
                }
                case JsOp.AddI32:
                {
                    int n = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    // the tree-walker's Add: both operands ToPrimitive'd; for
                    // the number+number and string-constant shapes this is
                    // exact, otherwise fall back to the generic Add
                    var v = stack[f.Sp - 1];
                    if (v.Type == JsType.Number)
                        stack[f.Sp - 1] = JsValue.From(v.GetNumber() + n);
                    else
                        stack[f.Sp - 1] = interp.Add(v, JsValue.From(n));
                    break;
                }
                case JsOp.SetPropCells:
                {
                    int objCellK = code[pc] | (code[pc + 1] << 8);
                    int keyCellK = code[pc + 2] | (code[pc + 3] << 8);
                    var value = stack[f.Sp - 1];
                    var objValue = f.Cells[objCellK];
                    var keyValue = f.Cells[keyCellK];
                    if (TryFastIndex(keyValue, objValue, out uint si, out var splain))
                    {
                        splain.SetElement(si, value);
                        break;
                    }
                    JsInterpreter.SetProperty(objValue, keyValue.ToJsString(), value);
                    break;
                }
                case JsOp.NavMemberIfString:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    int end = code[pc + 2] | (code[pc + 3] << 8) | (code[pc + 4] << 16) | (code[pc + 5] << 24);
                    var value = stack[f.Sp - 1];
                    if ((string)consts[k]! == "location" && value.Type == JsType.String)
                    {
                        stack[f.Sp - 2] = value;   // drop the object, keep the value
                        f.Sp--;
                        interp.Navigate(value.GetString());
                        newPc = end;
                    }
                    break;
                }
                case JsOp.NavMemberDynIfString:
                {
                    int end = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    var value = stack[f.Sp - 1];
                    var key = stack[f.Sp - 2];
                    if (key.ToJsString() == "location" && value.Type == JsType.String)
                    {
                        stack[f.Sp - 3] = value;
                        f.Sp -= 2;
                        interp.Navigate(value.GetString());
                        newPc = end;
                    }
                    break;
                }
                case JsOp.NavIfString:
                {
                    int end = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    var value = stack[f.Sp - 1];
                    if (value.Type == JsType.String)
                    {
                        interp.Navigate(value.GetString());
                        newPc = end;   // the store is skipped; the value stays
                    }
                    break;
                }
                case JsOp.SetPropForIn:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var obj = stack[--f.Sp];
                    var forInKey = stack[--f.Sp];
                    JsInterpreter.SetProperty(obj, (string)consts[k]!, forInKey);
                    break;
                }
                case JsOp.SetPropDynForIn:
                {
                    var name = stack[--f.Sp];
                    var obj = stack[--f.Sp];
                    var forInKey = stack[--f.Sp];
                    JsInterpreter.SetProperty(obj, name.ToJsString(), forInKey);
                    break;
                }

                // ── calls ──
                case JsOp.Call:
                {
                    int argc = code[pc] | (code[pc + 1] << 8);
                    int nameK = code[pc + 2] | (code[pc + 3] << 8);
                    string calleeName = (string)consts[nameK]!;
                    var callee = stack[f.Sp - argc - 1];
                    if (callee.Type != JsType.Function)
                        throw new JsTypeErrorException($"{calleeName} is not a function");

                    var args = new JsValue[argc];
                    Array.Copy(stack, f.Sp - argc, args, 0, argc);
                    f.Sp -= argc + 1;

                    var callable = callee.GetFunction();

                    // §15.1.2.1: eval through any non-bare reference is INDIRECT
                    if (ReferenceEquals(callable, interp.GlobalEvalFunction) &&
                        calleeName != "eval" &&
                        args.Length > 0 && args[0].Type == JsType.String)
                    {
                        interp.CallDepth++;
                        try
                        {
                            stack[f.Sp++] = interp.EvalString(args[0].GetString(), interp.GlobalScope);
                            break;
                        }
                        finally { interp.CallDepth--; }
                    }

                    JsValue thisValue = interp.GlobalThis();
                    if (calleeName != "expression" &&
                        interp.CurrentScope.ThisFor(calleeName) is { } owner)
                        thisValue = JsValue.FromObject(owner);

                    if (callable.UseFunctionObjectAsThis)
                        thisValue = callee;

                    stack[f.Sp++] = interp.CallFunction(callable, thisValue, args);
                    break;
                }
                case JsOp.CallMethod:
                {
                    int argc = code[pc] | (code[pc + 1] << 8);
                    var thisValue = stack[f.Sp - argc - 2];
                    var callee = stack[f.Sp - argc - 1];
                    if (callee.Type != JsType.Function)
                        throw new JsTypeErrorException("expression is not a function");

                    var args = new JsValue[argc];
                    Array.Copy(stack, f.Sp - argc, args, 0, argc);
                    f.Sp -= argc + 2;

                    var callable = callee.GetFunction();

                    if (ReferenceEquals(callable, interp.GlobalEvalFunction) &&
                        args.Length > 0 && args[0].Type == JsType.String)
                    {
                        interp.CallDepth++;
                        try
                        {
                            stack[f.Sp++] = interp.EvalString(args[0].GetString(), interp.GlobalScope);
                            break;
                        }
                        finally { interp.CallDepth--; }
                    }

                    if (callable.UseFunctionObjectAsThis)
                        thisValue = callee;

                    stack[f.Sp++] = interp.CallFunction(callable, thisValue, args);
                    break;
                }
                case JsOp.New:
                {
                    int argc = code[pc] | (code[pc + 1] << 8);
                    int nameK = code[pc + 2] | (code[pc + 3] << 8);
                    string calleeName = (string)consts[nameK]!;
                    var callee = stack[f.Sp - argc - 1];
                    if (callee.Type != JsType.Function)
                        throw new JsTypeErrorException($"{calleeName} is not a constructor");

                    var args = new JsValue[argc];
                    Array.Copy(stack, f.Sp - argc, args, 0, argc);
                    f.Sp -= argc + 1;

                    var constructor = callee.GetFunction();
                    var newObj = new JsObject();
                    // Constructors without a prototype property still chain
                    // to the realm's Object.prototype (same rule as New).
                    newObj.Prototype = constructor.Get("prototype") is { Type: JsType.Object or JsType.Function } proto
                        ? proto.GetObjectOrFunction()
                        : interp.GetRealmObjectPrototype();

                    var result = interp.CallFunction(constructor, JsValue.FromObject(newObj), args);
                    stack[f.Sp++] = result.Type is JsType.Object or JsType.Function
                        ? result
                        : JsValue.FromObject(newObj);
                    break;
                }
                case JsOp.MakeFunc:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var info = (JsFunctionInfo)consts[k]!;
                    stack[f.Sp++] = JsValue.FromFunction(
                        new JsFunction(info.Body, info.ParamNames, interp.CurrentScope));
                    break;
                }
                case JsOp.FuncDecl:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var info = (JsCompiler.FuncDeclInfo)consts[k]!;
                    // era with-scope closure semantics (bug 184107) and
                    // nested re-binding — ExecuteFunctionDeclaration's rules
                    bool inWithEnv = false;
                    for (var s = interp.CurrentScope; s != null && !s.IsVariableEnvironment; s = s.Parent)
                    {
                        if (s is JsWithScope) { inWithEnv = true; break; }
                    }
                    if (inWithEnv || JsInterpreter.NestedDeclarations.Contains(info.Original))
                    {
                        var fn = new JsFunction(info.Body, info.ParamNames, interp.CurrentScope);
                        if (interp.EvalDepth > 0)
                            interp.CurrentScope.DefineInVariableEnvEval(info.Original.Id.Name, JsValue.FromFunction(fn));
                        else
                            interp.CurrentScope.DefineInVariableEnv(info.Original.Id.Name, JsValue.FromFunction(fn));
                    }
                    break;
                }

                // ── literals ──
                case JsOp.NewArray:
                {
                    var arr = new JsObject { Class = "Array", Prototype = JsInterpreter.ArrayPrototype };
                    arr.Attrs ??= new Dictionary<string, JsObject.PropAttr>();
                    arr.Attrs["length"] = JsObject.PropAttr.DontEnum | JsObject.PropAttr.DontDelete;
                    stack[f.Sp++] = JsValue.FromObject(arr);
                    break;
                }
                case JsOp.ArrayPut:
                {
                    int i = code[pc] | (code[pc + 1] << 8);
                    var arr = stack[f.Sp - 2].GetObjectOrFunction();
                    var value = stack[f.Sp - 1];
                    if (arr is JsObject plain && plain.Class == "Array")
                        plain.SetElement((uint)i, value);   // fresh literal: dense slot
                    else
                        arr.Set(i.ToString(System.Globalization.CultureInfo.InvariantCulture), value);
                    f.Sp--;
                    break;
                }
                case JsOp.ArrayFinish:
                {
                    int n = code[pc] | (code[pc + 1] << 8);
                    var arr = stack[f.Sp - 1].GetObjectOrFunction();
                    arr.Set("length", JsValue.From(n));
                    interp.TrackAlloc(n * 8);
                    break;
                }
                case JsOp.NewObject:
                    stack[f.Sp++] = JsValue.FromObject(new JsObject { Prototype = JsInterpreter.ObjectPrototype });
                    break;
                case JsOp.PutProp:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var value = stack[--f.Sp];
                    var obj = stack[f.Sp - 1].GetObjectOrFunction();
                    obj.Set((string)consts[k]!, value);
                    break;
                }
                case JsOp.PutPropDyn:
                {
                    var value = stack[--f.Sp];
                    var key = stack[--f.Sp];
                    var obj = stack[f.Sp - 1].GetObjectOrFunction();
                    obj.Set(key.ToJsString(), value);
                    break;
                }
                case JsOp.NewRegex:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var info = (JsRegexInfo)consts[k]!;
                    var regexObj = new JsObject { Class = "RegExp" };
                    JsRuntime.ApplyRegExpShape(regexObj, info.Pattern, info.Flags);
                    regexObj.Prototype = interp.GlobalScope.Get("RegExp") is { Type: JsType.Function } re
                        && re.GetFunction().Get("prototype") is { Type: JsType.Object or JsType.Function } proto
                            ? proto.GetObjectOrFunction()
                            : null;
                    stack[f.Sp++] = JsValue.FromObject(regexObj);
                    break;
                }

                // ── operators ──
                case JsOp.Binary:
                {
                    var sub = (JsBinOp)code[pc];
                    var right = stack[--f.Sp];
                    var left = stack[f.Sp - 1];
                    stack[f.Sp - 1] = Binary(sub, left, right);
                    break;
                }
                case JsOp.Compound:
                {
                    var sub = (JsBinOp)code[pc];
                    var right = stack[--f.Sp];
                    var left = stack[f.Sp - 1];
                    stack[f.Sp - 1] = Compound(sub, left, right);
                    break;
                }
                case JsOp.UpdateName:
                {
                    var sub = (JsBinOp)code[pc];
                    bool prefix = code[pc + 1] != 0;
                    int k = code[pc + 2] | (code[pc + 3] << 8);
                    var site = (JsNameSite)consts[k]!;
                    double delta = sub == JsBinOp.Inc ? 1 : -1;
                    var oldVal = interp.CurrentScope.Get(site.Name);
                    var newVal = JsValue.From(oldVal.ToNumber() + delta);
                    interp.CurrentScope.Set(site.Name, newVal);
                    JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, newVal);
                    stack[f.Sp++] = prefix ? newVal : JsValue.From(oldVal.ToNumber());
                    break;
                }
                case JsOp.UpdateProp:
                {
                    var sub = (JsBinOp)code[pc];
                    bool prefix = code[pc + 1] != 0;
                    int k = code[pc + 2] | (code[pc + 3] << 8);
                    double delta = sub == JsBinOp.Inc ? 1 : -1;
                    JsValue obj;
                    string name;
                    if (k == 0xFFFF)
                    {
                        var key = stack[--f.Sp];
                        obj = stack[--f.Sp];
                        if (TryFastIndex(key, obj, out uint idxU, out var plainU))
                        {
                            var oldU = plainU.GetElementOrDefault(idxU);
                            var newU = JsValue.From(oldU.ToNumber() + delta);
                            plainU.SetElement(idxU, newU);
                            stack[f.Sp++] = prefix ? newU : oldU;
                            break;
                        }
                        name = key.ToJsString();
                    }
                    else
                    {
                        obj = stack[--f.Sp];
                        name = (string)consts[k]!;
                    }
                    var oldVal = JsInterpreter.GetProperty(obj, name);
                    var newVal = JsValue.From(oldVal.ToNumber() + delta);
                    JsInterpreter.SetProperty(obj, name, newVal);
                    stack[f.Sp++] = prefix ? newVal : oldVal;
                    break;
                }
                case JsOp.Unary:
                {
                    var sub = (JsBinOp)code[pc];
                    var v = stack[f.Sp - 1];
                    switch (sub)
                    {
                        case JsBinOp.Not: stack[f.Sp - 1] = JsValue.From(!v.ToBoolean()); break;
                        case JsBinOp.BitNot: stack[f.Sp - 1] = JsValue.From((double)~JsInterpreter.ToInt32(v)); break;
                        case JsBinOp.Plus: stack[f.Sp - 1] = JsValue.From(v.ToNumber()); break;
                        case JsBinOp.Minus: stack[f.Sp - 1] = JsValue.From(-v.ToNumber()); break;
                        case JsBinOp.Typeof: stack[f.Sp - 1] = JsValue.From(JsInterpreter.Typeof(v)); break;
                    }
                    break;
                }
                case JsOp.OpIn:
                {
                    var right = stack[--f.Sp];
                    var left = stack[--f.Sp];
                    if (right.Type is not (JsType.Object or JsType.Function))
                        stack[f.Sp++] = JsValue.From(false);
                    else
                        stack[f.Sp++] = JsValue.From(right.GetObjectOrFunction().Has(left.ToJsString()));
                    break;
                }
                case JsOp.OpInstanceof:
                {
                    var right = stack[--f.Sp];
                    var left = stack[--f.Sp];
                    if (right.Type != JsType.Function)
                        throw new JsTypeErrorException(
                            $"invalid 'instanceof' operand {JsInterpreter.DescribeJsValue(right)}");
                    if (left.Type is not (JsType.Object or JsType.Function))
                        stack[f.Sp++] = JsValue.From(false);
                    else
                    {
                        var obj = left.GetObjectOrFunction();
                        var ctor = right.GetFunction();
                        var ctorProto = ctor.Get("prototype") is { Type: JsType.Object } p ? p.GetObject() : null;
                        if (ctorProto == null) stack[f.Sp++] = JsValue.From(false);
                        else
                        {
                            bool found = false;
                            for (var proto = obj.Prototype; proto != null; proto = proto.Prototype)
                                if (ReferenceEquals(proto, ctorProto)) { found = true; break; }
                            stack[f.Sp++] = JsValue.From(found);
                        }
                    }
                    break;
                }
                case JsOp.Throw:
                {
                    var value = stack[--f.Sp];
                    throw new JsThrownException(value);
                }
                case JsOp.RuntimeError:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    throw new JsInterpreterException((string)consts[k]!);
                }

                // ── control flow ──
                case JsOp.Jmp:
                {
                    newPc = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    break;
                }
                case JsOp.JmpTrue:
                {
                    int t = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (stack[--f.Sp].ToBoolean()) newPc = t;
                    break;
                }
                case JsOp.JmpFalse:
                {
                    int t = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (!stack[--f.Sp].ToBoolean()) newPc = t;
                    break;
                }
                case JsOp.JmpTrueKeep:
                {
                    // short-circuit: only the TAKEN branch consumes the
                    // tested copy; the value beneath stays as the result
                    int t = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (stack[f.Sp - 1].ToBoolean()) { f.Sp--; newPc = t; }
                    break;
                }
                case JsOp.JmpFalseKeep:
                {
                    int t = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (!stack[f.Sp - 1].ToBoolean()) { f.Sp--; newPc = t; }
                    break;
                }
                case JsOp.CheckFlow:
                {
                    int t = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (interp._flow != JsInterpreter.Flow.None) newPc = t;
                    break;
                }
                case JsOp.Checkpoint:
                {
                    if (--f.CheckCountdown <= 0)
                    {
                        f.CheckCountdown = 32;
                        interp.CheckTimeout();
                    }
                    break;
                }
                case JsOp.LoopBackedge:
                {
                    newPc = code[pc] | (code[pc + 1] << 8) | (code[pc + 2] << 16) | (code[pc + 3] << 24);
                    if (--f.CheckCountdown <= 0)
                    {
                        f.CheckCountdown = 32;
                        interp.CheckTimeout();
                    }
                    if (JsEngineOptions.JitEnabled)
                    {
                        // hot loop: OSR — compile (or take the cached
                        // entry) and transfer the live frame at the head
                        var entry = f.Code.JitEntry ?? BumpHot(f.Code);
                        if (entry != null)
                        {
                            System.Threading.Interlocked.Increment(ref JsJit.StatOsr);
                            _jitTransfer = entry;
                            f.Pc = newPc;
                            return;
                        }
                    }
                    if (_spTraceEnabled)
                        Console.Error.WriteLine($"backedge->{newPc} sp={f.Sp}");
                    break;
                }
                case JsOp.ExitsLoop:
                {
                    int labelsK = code[pc] | (code[pc + 1] << 8);
                    int end = code[pc + 2] | (code[pc + 3] << 8) | (code[pc + 4] << 16) | (code[pc + 5] << 24);
                    var flow = interp._flow;
                    if (flow != JsInterpreter.Flow.None)
                    {
                        var labels = consts[labelsK] as List<string>;
                        string? label = interp._flowLabel;
                        bool catches = label == null || labels == null || labels.Contains(label);
                        if (flow == JsInterpreter.Flow.Continue && catches)
                        {
                            interp.TakeReturnValue();          // consume, keep looping
                        }
                        else
                        {
                            if (flow == JsInterpreter.Flow.Break && catches)
                                interp.TakeReturnValue();      // consume, stop
                            newPc = end;                           // stop (flow kept when unclaimed)
                        }
                    }
                    break;
                }
                case JsOp.ConsumeBreak:
                {
                    int labelsK = code[pc] | (code[pc + 1] << 8);
                    if (interp._flow == JsInterpreter.Flow.Break)
                    {
                        if (consts[labelsK] is null)
                        {
                            if (interp._flowLabel == null) interp.TakeReturnValue();
                        }
                        else if ((string)consts[labelsK]! == interp._flowLabel)
                        {
                            interp.TakeReturnValue();
                        }
                    }
                    break;
                }

                // ── with / for-in ──
                case JsOp.WithEnter:
                {
                    var objVal = stack[--f.Sp];
                    if (objVal.Type is JsType.Null or JsType.Undefined)
                        throw new JsTypeErrorException(
                            $"'{JsInterpreter.DescribeJsValue(objVal)}' has no properties");
                    if (objVal.Type is not (JsType.Object or JsType.Function))
                        objVal = JsValue.FromObject(interp.BoxPrimitive(objVal));
                    PushScope(interp, f, new JsWithScope(interp.CurrentScope, objVal.GetObjectOrFunction()));
                    break;
                }
                case JsOp.WithExit:
                    PopScope(interp, f);
                    break;
                case JsOp.ForInPrep:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsCompiler.ForInSite)consts[k]!;
                    var objVal = stack[--f.Sp];
                    f.Cells[site.CompletionCell] = JsValue.Undefined;
                    f.ObjCells[f.RefSlotBase + site.EnumCell] = BuildForInState(interp, objVal);
                    break;
                }
                case JsOp.ForInNext:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    int end = code[pc + 2] | (code[pc + 3] << 8) | (code[pc + 4] << 16) | (code[pc + 5] << 24);
                    var site = (JsCompiler.ForInSite)consts[k]!;
                    var state = f.ObjCells[f.RefSlotBase + site.EnumCell] as ForInState;
                    if (state is null)
                    {
                        newPc = end;
                        break;
                    }
                    while (true)
                    {
                        state.Index++;
                        if (state.Index >= state.Keys.Length)
                        {
                            newPc = end;
                            break;
                        }
                        string key = state.Keys[state.Index];
                        // a property deleted before its turn is not visited
                        if (!state.Obj.Has(key)) continue;
                        stack[f.Sp++] = JsValue.From(key);
                        break;
                    }
                    break;
                }
                case JsOp.ForInDone:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsCompiler.ForInSite)consts[k]!;
                    var bodyValue = stack[--f.Sp];
                    if (interp._flow == JsInterpreter.Flow.None)
                        f.Cells[site.CompletionCell] = bodyValue;
                    break;
                }

                // ── try/catch/finally ──
                case JsOp.CatchEnter:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var bound = stack[--f.Sp];
                    var catchScope = interp.CurrentScope.NewChild();
                    catchScope.IsVariableEnvironment = false;   // §12.14 lexical catch binding
                    PushScope(interp, f, catchScope);
                    catchScope.Define((string)consts[k]!, bound);
                    break;
                }
                case JsOp.FinallyEnter:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsCompiler.FinallySite)consts[k]!;
                    f.Cells[site.FlowKindCell] = JsValue.From((int)interp._flow);
                    f.Cells[site.LabelCell] = interp._flowLabel == null
                        ? JsValue.Undefined
                        : JsValue.From(interp._flowLabel);
                    f.Cells[site.ValueCell] = interp._flowValue;
                    f.ObjCells[f.RefSlotBase + site.PendingCell] = f.PendingException;
                    f.PendingException = null;
                    interp.SetFlow(JsInterpreter.Flow.None);
                    break;
                }
                case JsOp.FinallyEnd:
                {
                    int k = code[pc] | (code[pc + 1] << 8);
                    var site = (JsCompiler.FinallySite)consts[k]!;
                    if (interp._flow == JsInterpreter.Flow.None)
                    {
                        // restore the saved flow; a pending exception rethrows
                        interp.RestoreFlow(
                            (JsInterpreter.Flow)(int)f.Cells[site.FlowKindCell].GetNumber(),
                            f.Cells[site.LabelCell].Type == JsType.String ? f.Cells[site.LabelCell].GetString() : null,
                            f.Cells[site.ValueCell]);
                        if (f.ObjCells[f.RefSlotBase + site.PendingCell] is Exception pending)
                            throw pending;
                    }
                    // else: the finalizer's own flow wins; the pending
                    // exception (and the saved flow) drop — era semantics
                    break;
                }
                case JsOp.FlowBreak:
                {
                    int labelsK = code[pc] | (code[pc + 1] << 8);
                    interp.SetFlow(JsInterpreter.Flow.Break, consts[labelsK] as string);
                    break;
                }
                case JsOp.FlowContinue:
                {
                    int labelsK = code[pc] | (code[pc + 1] << 8);
                    interp.SetFlow(JsInterpreter.Flow.Continue, consts[labelsK] as string);
                    break;
                }
                case JsOp.FlowReturn:
                {
                    var value = stack[--f.Sp];
                    interp.SetFlow(JsInterpreter.Flow.Return);
                    interp.SetFlowValue(value);
                    break;
                }

                // ── statement plumbing ──
                case JsOp.StashResult:
                {
                    int cell = code[pc] | (code[pc + 1] << 8);
                    f.Cells[cell] = stack[--f.Sp];
                    break;
                }
                case JsOp.UnstashResult:
                {
                    int cell = code[pc] | (code[pc + 1] << 8);
                    stack[f.Sp++] = f.Cells[cell];
                    break;
                }
                case JsOp.DebugIfTest:
                {
                    if (Retro96.DebugLog.JsEnabled)
                    {
                        var testValue = stack[f.Sp - 1];
                        var testText = testValue.ToJsString();
                        if (testText.Contains("input", StringComparison.OrdinalIgnoreCase) ||
                            testText.Contains("undefined", StringComparison.OrdinalIgnoreCase) ||
                            testText.Contains("null", StringComparison.OrdinalIgnoreCase))
                            Retro96.DebugLog.JsWrite(
                                $"IF_TEST value={JsInterpreter.DescribeJsValue(testValue)} truthy={testValue.ToBoolean()}");
                    }
                    break;
                }
                case JsOp.Return:
                {
                    f.Result = stack[--f.Sp];
                    return;
                }

                default:
                    throw new JsInterpreterException(
                        $"Unknown opcode {code[opPc]} at {opPc} in {f.Code.DebugName}");
            }

            f.Pc = newPc >= 0 ? newPc : next;
        }
    }

    internal static void DumpOpStats()
    {
        var lines = new (string Name, long Count)[256];
        for (int i = 0; i < 256; i++)
            lines[i] = (((JsOp)i).ToString(), OpCounts[i]);
        foreach (var (name, count) in lines.OrderByDescending(l => l.Count).Take(25))
            if (count > 0) Console.Error.WriteLine($"{name,-15} {count,13}");
    }

    // ─────────────────────────────────────────────────────────────────────
    // Exception dispatch
    // ─────────────────────────────────────────────────────────────────────

    private bool DispatchException(Frame f, Exception ex)
    {
        var code = f.Code;
        HandlerRegion? best = null;
        foreach (var h in code.Handlers)
        {
            if (f.Pc < h.Start || f.Pc >= h.End) continue;
            // innermost region containing the pc: largest start wins; on
            // a tie the smaller range is the inner region (a nested try's
            // try-only region vs its try+catch wrapper, or an inner try
            // sharing the outer's start)
            if (best is null ||
                h.Start > best.Start ||
                (h.Start == best.Start && h.End < best.End))
                best = h;
        }
        if (best is null) return false;

        UnwindToScopeDepth(f, best.ScopeDepth);
        f.Sp = best.StackHeight;

        if (best.CatchPc >= 0 && ex is (JsThrownException or JsInterpreterException))
        {
            JsValue bound = ex is JsThrownException thrown
                ? thrown.Value
                : BuildErrorObject((JsInterpreterException)ex);
            f.Stack[f.Sp++] = bound;
            f.Pc = best.CatchPc;
            return true;
        }
        if (best.FinallyPc >= 0)
        {
            f.PendingException = ex;
            f.Pc = best.FinallyPc;
            return true;
        }
        return false;
    }

    private void UnwindToScopeDepth(Frame f, int depth)
    {
        while (f.ScopePushCount > depth)
        {
            f.ScopePushCount--;
            _interp.CurrentScope = f.ScopePushes[f.ScopePushCount].Parent!;
        }
    }

    /// <summary>Builds the catchable Error object for an engine runtime
    /// error, mirroring ExecuteTry's conversion (name/message, realm
    /// prototype, InternalError chains through Error.prototype).</summary>
    private JsValue BuildErrorObject(JsInterpreterException ex)
    {
        string errorName = ex switch
        {
            JsTypeErrorException => "TypeError",
            JsReferenceErrorException => "ReferenceError",
            JsRangeErrorException => "RangeError",
            JsUriErrorException => "URIError",
            JsSyntaxErrorException => "SyntaxError",
            _ => "Error"
        };
        JsValue constructor = _interp.CurrentScope.Get(errorName);
        JsObject? prototype = constructor.Type == JsType.Function &&
            constructor.GetObjectOrFunction().Get("prototype") is { Type: JsType.Object } prototypeValue
                ? prototypeValue.GetObject()
                : null;
        var err = new JsObject { Class = "Error", Prototype = prototype };
        err.Set("name", JsValue.From(errorName));
        err.Set("message", JsValue.From(ex.Message));
        return JsValue.FromObject(err);
    }

    internal static void PushScope(JsInterpreter interp, Frame f, JsScope scope)
    {
        if (f.ScopePushes.Length == f.ScopePushCount)
        {
            var grown = new JsScope[Math.Max(4, f.ScopePushes.Length * 2)];
            Array.Copy(f.ScopePushes, grown, f.ScopePushes.Length);
            f.ScopePushes = grown;
        }
        f.ScopePushes[f.ScopePushCount++] = scope;
        interp.CurrentScope = scope;
    }

    internal static void PopScope(JsInterpreter interp, Frame f)
    {
        var scope = f.ScopePushes[--f.ScopePushCount];
        interp.CurrentScope = scope.Parent!;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Shared semantic helpers (mirror the tree-walker's exact logic)
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>§11.13.1 — resolve where an assignment lands BEFORE the
    /// RHS runs. Same walk as JsScope.ResolveAssignmentSink, but captured
    /// as a reference in a frame slot instead of a closure.</summary>
    internal static JsAssignRef ResolveAssignmentSink(JsScope from, string name)
    {
        var scope = from;
        while (scope != null)
        {
            if (scope.HasOwn(name))
                return new JsAssignRef
                {
                    Target = scope,
                    Name = name,
                    SyncGlobalFallback = scope.Parent == null,
                };
            if (scope.Parent == null)
                return new JsAssignRef
                {
                    Target = scope,
                    Name = name,
                    SyncGlobalFallback = true,
                };
            scope = scope.Parent;
        }
        return new JsAssignRef { Target = from, Name = name };
    }

    /// <summary>Delete on a member — §11.4.1 including the arguments
    /// mapping sever and the primitive-wrapper rules.</summary>
    internal static JsValue DeleteMember(JsValue target, string name)
    {
        if (target.Type is not (JsType.Object or JsType.Function))
        {
            return JsValue.From(target.Type is not (JsType.Null or JsType.Undefined) && true);
        }
        var obj = target.GetObjectOrFunction();
        if (!obj.Has(name)) return JsValue.From(true);
        if (obj.Class == "Arguments" &&
            JsInterpreter.ArgumentsBindingsByObj.TryGetValue(obj, out var ab) &&
            ab.IndexToParam.TryGetValue(name, out var paramName))
        {
            ab.IndexToParam.Remove(name);
            ab.ParamToIndex.Remove(paramName);
        }
        return JsValue.From(obj.Delete(name));
    }

    /// <summary>Numeric element fast path (base JsObject arrays). The
    /// exact-type check keeps subclass virtual Get/Set (DOM wrappers)
    /// authoritative. Shared by the VM, the JIT helpers and the
    /// compiler's superinstruction paths.</summary>
    internal static bool TryFastIndex(JsValue key, JsValue target, out uint index, out JsObject plain)
    {
        index = 0;
        plain = null!;
        if (key.Type != JsType.Number || target.Type is not (JsType.Object or JsType.Function))
            return false;
        var o = target.GetObjectOrFunction();
        if (o is not JsObject pj || pj.Class != "Array")
            return false;
        double d = key.GetNumber();
        if (d < 0 || d >= uint.MaxValue || d != (uint)d)
            return false;
        index = (uint)d;
        plain = o;
        return true;
    }

    internal static ForInState? BuildForInState(JsInterpreter interp, JsValue objVal)
    {
        if (objVal.Type is JsType.Null or JsType.Undefined)
            return null;

        if (objVal.Type is not (JsType.Object or JsType.Function))
            objVal = JsValue.FromObject(interp.BoxPrimitive(objVal));

        var obj = objVal.GetObjectOrFunction();

        string[] keys;
        if (obj.Class == "Array")
        {
            var indices = new List<string>();
            var others = new List<string>();
            foreach (var k in obj.OwnEnumerableKeys())
            {
                if (k == "length") continue;
                if (long.TryParse(k, out var idx) && idx >= 0)
                    indices.Add(k);
                else
                    others.Add(k);
            }
            indices.Sort((x, y) => long.Parse(x).CompareTo(long.Parse(y)));
            indices.AddRange(others);
            keys = indices.ToArray();
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var names = new List<string>();
            for (var current = obj; current != null; current = current.Prototype)
            {
                if (ReferenceEquals(current, JsInterpreter.ObjectPrototype)) continue;
                foreach (var k in current.OwnEnumerableKeys())
                    if (seen.Add(k))
                        names.Add(k);
            }
            keys = names.ToArray();
        }

        return new ForInState { Obj = obj, Keys = keys };
    }

    private JsValue Binary(JsBinOp op, JsValue left, JsValue right) => op switch
    {
        JsBinOp.Add => _interp.Add(left, right),
        JsBinOp.Sub => JsValue.From(left.ToNumber() - right.ToNumber()),
        JsBinOp.Mul => JsValue.From(left.ToNumber() * right.ToNumber()),
        JsBinOp.Div => JsValue.From(left.ToNumber() / right.ToNumber()),
        JsBinOp.Mod => JsValue.From(left.ToNumber() % right.ToNumber()),
        JsBinOp.BitAnd => JsValue.From((double)(JsInterpreter.ToInt32(left) & JsInterpreter.ToInt32(right))),
        JsBinOp.BitOr => JsValue.From((double)(JsInterpreter.ToInt32(left) | JsInterpreter.ToInt32(right))),
        JsBinOp.BitXor => JsValue.From((double)(JsInterpreter.ToInt32(left) ^ JsInterpreter.ToInt32(right))),
        JsBinOp.Shl => JsValue.From((double)(JsInterpreter.ToInt32(left) << (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Shr => JsValue.From((double)(JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.UShr => JsValue.From((double)((uint)JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Eq => JsValue.From(left.AbstractEquals(right)),
        JsBinOp.Ne => JsValue.From(!left.AbstractEquals(right)),
        JsBinOp.Seq => JsValue.From(left.StrictEquals(right)),
        JsBinOp.Sne => JsValue.From(!left.StrictEquals(right)),
        JsBinOp.Lt => JsValue.From(_interp.RelationalCmp(left, right, swap: false) == JsInterpreter.Cmp3.True),
        JsBinOp.Gt => JsValue.From(_interp.RelationalCmp(left, right, swap: true) == JsInterpreter.Cmp3.True),
        JsBinOp.Le => JsValue.From(_interp.RelationalCmp(left, right, swap: true) == JsInterpreter.Cmp3.False),
        JsBinOp.Ge => JsValue.From(_interp.RelationalCmp(left, right, swap: false) == JsInterpreter.Cmp3.False),
        _ => JsValue.Undefined,
    };

    private JsValue Compound(JsBinOp op, JsValue left, JsValue right) => op switch
    {
        JsBinOp.Add => _interp.Add(left, right),
        JsBinOp.Sub => JsValue.From(left.ToNumber() - right.ToNumber()),
        JsBinOp.Mul => JsValue.From(left.ToNumber() * right.ToNumber()),
        JsBinOp.Div => JsValue.From(left.ToNumber() / right.ToNumber()),
        JsBinOp.Mod => JsValue.From(left.ToNumber() % right.ToNumber()),
        JsBinOp.Shl => JsValue.From((double)(JsInterpreter.ToInt32(left) << (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Shr => JsValue.From((double)(JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.UShr => JsValue.From((double)((uint)JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.BitAnd => JsValue.From((double)(JsInterpreter.ToInt32(left) & JsInterpreter.ToInt32(right))),
        JsBinOp.BitOr => JsValue.From((double)(JsInterpreter.ToInt32(left) | JsInterpreter.ToInt32(right))),
        JsBinOp.BitXor => JsValue.From((double)(JsInterpreter.ToInt32(left) ^ JsInterpreter.ToInt32(right))),
        _ => right,
    };
}
