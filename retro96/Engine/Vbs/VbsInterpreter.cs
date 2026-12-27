using System;
using System.Collections.Generic;
using System.Linq;

namespace Retro96.Engine.Vbs;

/// <summary>Storage cell — ByRef parameters alias the caller's cell.</summary>
public class VbsCell
{
    public virtual VbsVariant Value { get; set; }
    public VbsCell(VbsVariant value = default) => Value = value;
}

// note: VbsCell's constructor assigns the virtual property; derived classes
// that override Value must not depend on state initialized after base() --
// VbsArrayCell below therefore stores its own snapshot in _value lazily.

/// <summary>Live view of one array element. A ByRef parameter bound to
/// `arr(i)` aliases this cell: writes are visible in the array immediately
/// (even if the call later fails), and a ReDim that replaces the array
/// object detaches harmlessly instead of writing through a dead reference.</summary>
public sealed class VbsArrayCell : VbsCell
{
    private readonly VbsArray _array;
    private readonly int[] _indices;
    private VbsVariant _value;
    private bool _dirty;

    internal VbsArrayCell(VbsArray array, int[] indices)
    {
        _array = array ?? throw new ArgumentNullException(nameof(array));
        _indices = indices ?? throw new ArgumentNullException(nameof(indices));
        _value = array.Get(indices);
        _dirty = false;
    }

    public override VbsVariant Value
    {
        get => _dirty ? (_value = _array.Get(_indices)) : _value;
        set
        {
            // the base VbsCell ctor assigns Value before this ctor runs;
            // if the array fields are not live yet, keep the value locally
            // and mirror it into the array on first read/write.
            if (_array == null) { _value = value; _dirty = true; return; }
            _value = value;
            _dirty = false;
            _array.Set(_indices, value);
        }
    }
}

internal sealed class VbsFrame
{
    public Dictionary<string, VbsCell> Locals = new(StringComparer.OrdinalIgnoreCase);
    public bool IsGlobal;
    public bool ErrorResumeNext;
    public VbsCell? ReturnCell;
    /// <summary>Current class instance while executing class code (Me).</summary>
    public VbsClassInstance? Me;
    /// <summary>Objects of enclosing With blocks, outermost first. Unqualified
    /// `.Member` resolves against the innermost active With object.</summary>
    public List<VbsVariant>? WithStack;

    // ── Slot-resolved locals (name→slot tier) ───────────────────────────
    // Slots and Locals hold the SAME cell objects; the dictionary stays
    // authoritative for dynamic access (Eval/Execute, ByRef binding, the
    // Class_Terminate reachability scan). Null when the frame's code has
    // no layout (Eval/Execute'd code, host-built frames).
    public VbsSlotLayout? Layout;
    public VbsCell?[]? Slots;
    public int LayoutId;

    /// <summary>Binds a parameter/local cell under both views.</summary>
    internal void Bind(string name, VbsCell cell, int slot)
    {
        Locals[name] = cell;
        if (slot >= 0 && Slots != null) Slots[slot] = cell;
    }
}

internal sealed class VbsExitProcedureException : Exception { }

internal sealed class VbsExitLoopException : Exception
{
    public readonly VbsExitKind Kind;
    public VbsExitLoopException(VbsExitKind kind) => Kind = kind;
}

public sealed class VbsProcedure
{
    public string Name { get; }
    public bool IsFunction { get; }
    public List<(string Name, bool ByVal)> Params { get; }
    public List<VbsStmt> Body { get; }
    /// <summary>Slot layout for this procedure's locals (params, implicit
    /// return variable, Dim/Const/For names). Cached per declaration AST
    /// node so the same script resolves identically everywhere.</summary>
    public VbsSlotLayout Layout { get; }

    /// <summary>Bytecode compiled for this procedure (per session — the
    /// VbsProcedure itself is per-interpreter, so compiled code is never
    /// shared across documents). Null while uncompiled or after refusal.</summary>
    internal VbsProcCode? Compiled { get; set; }

    /// <summary>True once compilation was refused — never retried.</summary>
    internal bool CompileRefused { get; set; }

    public VbsProcedure(VbsNode decl, string name, bool isFunction,
                        List<(string, bool)> @params, List<VbsStmt> body)
    {
        Name = name;
        IsFunction = isFunction;
        Params = @params.Select(p => (p.Item1, p.Item2)).ToList();
        Body = body;
        Layout = VbsSlotResolver.ForProcedure(decl, name, isFunction, Params, body);
    }
}

/// <summary>
/// Tree-walking VBScript 5.0 runtime. Two scopes (script-global and
/// procedure-local) plus per-instance class fields visible to class code;
/// procedures and classes hoisted regardless of definition order, ByRef via
/// cell aliasing, On Error Resume Next scoped per procedure, recursion
/// capped (error 28). Adds With blocks (frame-local stack), classes with
/// Public/Private members, Property Get/Let/Set, Me, New, GetRef and the
/// Eval/Execute/ExecuteGlobal builtins (which call back into this object
/// through VbsRuntimeContext).
/// </summary>
public sealed partial class VbsInterpreter
{
    private const int MaxCallDepth = 300;

    // ── Execution limits (all tiers honour these) ────────────────────────
    // A countdown decremented at every loop back-edge and procedure entry;
    // when it hits zero the elapsed time is checked against the budget.
    // Keeps infinite loops from hanging the host without paying a clock
    // read per iteration. The timeout is a VbsTimeoutException, which On
    // Error Resume Next cannot swallow.
    private const int CheckInterval = 512;
    private long _budgetStartMs;
    private int _checkCountdown = CheckInterval;

    /// <summary>Time budget per top-level entry (Run/Call), in
    /// milliseconds. Default 30s — generous for era scripts, still cuts
    /// infinite loops. Zero or negative disables the limit.</summary>
    public int TimeLimitMs { get; set; } = 30_000;

    /// <summary>Back-edge / call countdown checkpoint. Called by every
    // loop iteration of every statement form and by procedure entries —
    // the VM and JIT tiers call the same method so all tiers share one
    // budget.</summary>
    internal void Tick()
    {
        if (--_checkCountdown > 0) return;
        _checkCountdown = CheckInterval;
        if (TimeLimitMs > 0 && Environment.TickCount64 - _budgetStartMs > TimeLimitMs)
            throw new VbsTimeoutException();
    }

    private void ResetBudget() =>
        _budgetStartMs = Environment.TickCount64;

    /// <summary>Stack guard for procedure entries: maps CLR stack
    // exhaustion to VBScript error 28 before it can kill the process.</summary>
    private static void EnsureStack()
    {
        try { System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); }
        catch (System.InsufficientExecutionStackException)
        {
            throw new VbsRuntimeException(VbsErrorNumbers.OutOfStackSpace,
                "Out of stack space");
        }
    }

    private readonly VbsScript _script;
    private readonly Dictionary<string, VbsCell> _globals = new(StringComparer.OrdinalIgnoreCase);
    // Host names a script may reuse for its own variables, Subs or Dims.
    private readonly IReadOnlyDictionary<string, IVbsDispatchObject>? _fallbackItems;
    private readonly Dictionary<string, VbsProcedure> _procedures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VbsClass> _classes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VbsClassInstance> _liveInstances = new();
    private readonly List<VbsFrame> _activeFrames = new();
    private readonly List<VbsVariant> _activeWithObjects = new();
    private readonly IVbsScriptHost _host;
    private readonly VbsErrObject _err = new();
    private readonly Random _random = new();
    private readonly VbsRuntimeContext _ctx;
    private bool _optionExplicit;
    private int _callDepth;

    public VbsErrObject Err => _err;
    public IReadOnlyCollection<string> ProcedureNames => _procedures.Keys;

    public VbsInterpreter(VbsScript script, IVbsScriptHost host,
                          IReadOnlyDictionary<string, IVbsDispatchObject>? namedItems = null,
                          IReadOnlyDictionary<string, IVbsDispatchObject>? fallbackItems = null)
    {
        _fallbackItems = fallbackItems;
        _script = script ?? throw new ArgumentNullException(nameof(script));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _ctx = new VbsRuntimeContext(_host, _random, _err) { Interpreter = this };

        RegisterProcedures(_script);

        // Named host items (WScript, document bridges, ...) become globals.
        if (namedItems != null)
            foreach (var (name, obj) in namedItems)
                _globals[name] = new VbsCell(VbsVariant.Of(obj));
    }

    public bool HasProcedure(string name) => _procedures.ContainsKey(name);

    /// <summary>Class names defined in this interpreter (incl. later blocks).</summary>
    public IReadOnlyCollection<string> ClassNames => _classes.Keys;

    /// <summary>Runs Class_Terminate for every instance still live, newest
    /// first. Called by VbsSession.Terminate/Dispose.</summary>
    public void TerminateClasses()
    {
        var remaining = _liveInstances.ToArray();
        for (int i = remaining.Length - 1; i >= 0; i--)
            remaining[i].Terminate();
        _liveInstances.Clear();
    }

    // ── Entry points ───────────────────────────────────────────────────────

    public void Run() => Run(_script);

    /// <summary>
    /// Runs another script block in this interpreter. Globals, procedures,
    /// Err state, and Option Explicit remain shared with earlier blocks.
    /// </summary>
    public void Run(VbsScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        ResetBudget();
        if (!ReferenceEquals(script, _script))
            RegisterProcedures(script);

        var layout = VbsSlotResolver.ForGlobal(script);
        var frame = new VbsFrame
        {
            Locals = _globals,
            IsGlobal = true,
            Layout = layout,
            LayoutId = layout.Id,
            Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null,
        };
        if (VbsTierOptions.BytecodeEnabled && GetCompiledGlobal(script) is { } globalCode)
        {
            Vm.RunFrame(globalCode, frame);
            return;
        }
        ExecuteStatementList(script.Body, frame);
    }

    private void RegisterProcedures(VbsScript script)
    {
        foreach (var stmt in script.Body.OfType<VbsSubStatement>())
        {
            if (_classes.ContainsKey(stmt.Name) ||
                !_procedures.TryAdd(stmt.Name, new VbsProcedure(stmt, stmt.Name, stmt.IsFunction,
                    stmt.Params.Select(p => (p.Name, p.ByVal)).ToList(), stmt.Body.ToList())))
                throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                    $"Name redefined: '{stmt.Name}'", stmt.Line);
        }
        foreach (var stmt in script.Body.OfType<VbsClassStatement>())
        {
            if (_procedures.ContainsKey(stmt.Name) || _classes.ContainsKey(stmt.Name))
                throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                    $"Name redefined: '{stmt.Name}'", stmt.Line);
            _classes[stmt.Name] = VbsClass.Build(stmt);
        }
    }

    /// <summary>Host-call a procedure by name with by-value arguments.</summary>
    public VbsVariant CallProcedure(string name, params VbsVariant[] args)
    {
        ResetBudget();
        if (!_procedures.TryGetValue(name, out var proc))
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Sub or Function not defined: '{name}'");
        var argExprs = args.Select(a => (VbsExpr)new VbsLiteralExpr(0, a)).ToList();
        var frame = new VbsFrame { Locals = _globals, IsGlobal = true };
        return InvokeProcedure(proc, argExprs, frame, byrefAllowed: false);
    }

    /// <summary>Cell-carrying call used by IVbsInvokeWithCells targets
    /// (GetRef): non-null cells bind ByRef like a direct call. Routes
    /// through the same RunProcedureCells core as every other call —
    /// ByVal parameters copy, exactly like direct calls.</summary>
    internal VbsVariant CallProcedureCells(VbsProcedure proc, VbsCell?[] args)
    {
        ArgumentNullException.ThrowIfNull(proc);
        ResetBudget();
        return RunProcedureCells(proc, args, me: null);
    }

    // ── Unified procedure entry + tier dispatch ─────────────────────────

    /// <summary>The unified procedure/method entry: pre-bound argument
    /// cells (ByVal parameters copy), slot-resolved frame, Me binding,
    /// active-frame and MethodDepth bookkeeping, then the body on the
    /// selected tier (bytecode VM when enabled and compilable, else the
    /// reference AST walker). Shared by direct calls, GetRef calls and
    /// class method dispatch, so ByRef/ByVal semantics exist once.</summary>
    internal VbsVariant RunProcedureCells(VbsProcedure proc, VbsCell?[] args,
                                          VbsClassInstance? me)
    {
        if (args.Length != proc.Params.Count)
            throw new VbsRuntimeException(VbsErrorNumbers.WrongNumberOfArguments,
                $"Wrong number of arguments: '{proc.Name}'");

        Tick();
        EnsureStack();
        if (++_callDepth > MaxCallDepth)
        {
            _callDepth--;
            throw new VbsRuntimeException(VbsErrorNumbers.OutOfStackSpace,
                "Out of stack space");
        }
        try
        {
            var layout = proc.Layout;
            var frame = TakeFrameKit(layout);
            frame.Me = me;

            for (int i = 0; i < proc.Params.Count; i++)
            {
                var (pname, byval) = proc.Params[i];
                frame.Bind(pname,
                    byval
                        ? new VbsCell(args[i]?.Value ?? VbsVariant.Empty)
                        : args[i] ?? new VbsCell(VbsVariant.Empty),
                    layout.TryGetSlot(pname, out int pslot) ? pslot : -1);
            }

            VbsCell? ret = null;
            if (proc.IsFunction)
            {
                ret = new VbsCell();
                frame.Bind(proc.Name, ret,     // implicit return variable
                    layout.TryGetSlot(proc.Name, out int rslot) ? rslot : -1);
                frame.ReturnCell = ret;
            }

            if (me != null) me.MethodDepth++;
            _activeFrames.Add(frame);
            try { RunProcedureBody(proc, frame); }
            catch (VbsExitProcedureException) { }
            finally
            {
                _activeFrames.RemoveAt(_activeFrames.Count - 1);
                if (me != null) me.MethodDepth--;
                ReleaseFrameKit(frame);
            }

            return proc.IsFunction ? ret!.Value : VbsVariant.Empty;
        }
        finally
        {
            _callDepth--;
        }
    }

    // ── pooled frame kits ────────────────────────────────────────────────
    // A procedure call allocates the semantic frame (object + Locals
    // dictionary + slot array) on every invocation; pooling them removes
    // three allocations from the hottest path of EVERY tier. The frame is
    // released only after the body (or its exception dispatch) completed,
    // so nothing can still hold it.

    [ThreadStatic]
    private static Stack<VbsFrame>? _frameKitPool;

    private static VbsFrame TakeFrameKit(VbsSlotLayout layout)
    {
        var pool = _frameKitPool;
        VbsFrame frame;
        if (pool is { Count: > 0 } && pool.Pop() is { } pooled)
        {
            frame = pooled;
            frame.Locals.Clear();
            frame.ErrorResumeNext = false;
            frame.ReturnCell = null;
            if (frame.Slots is null || frame.Slots.Length < layout.Count)
                frame.Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null;
            else if (frame.Slots != null)
                Array.Clear(frame.Slots, 0, frame.Slots.Length);
        }
        else
        {
            frame = new VbsFrame
            {
                Layout = layout,
                LayoutId = layout.Id,
                Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null,
            };
        }
        frame.Layout = layout;
        frame.LayoutId = layout.Id;
        return frame;
    }

    private static void ReleaseFrameKit(VbsFrame frame)
    {
        if (frame.WithStack is { Count: > 0 } || frame.Locals.Count > 64)
            return;   // defensive: never pool odd states
        (_frameKitPool ??= new Stack<VbsFrame>()).Push(frame);
        if (_frameKitPool.Count > 64)
            _frameKitPool.Pop();   // bound the pool
    }

    /// <summary>Runs a procedure body on the active tier: the JIT when
    /// enabled and hot (calls + loop back-edges against the threshold),
    /// else the bytecode VM when enabled and compilable, else the AST
    /// walker. Near-empty bodies stay on the AST — the VM frame machinery
    /// costs more than an empty statement list, so the faster tier wins.
    /// A body the JIT refused for a shape the walker wins (tiny,
    /// call-forwarding) is routed back to the AST from its next entry.</summary>
    private void RunProcedureBody(VbsProcedure proc, VbsFrame frame)
    {
        if (VbsTierOptions.BytecodeEnabled && GetCompiledCode(proc) is { } code &&
            code.Code.Length > 8 && !code.RunOnAst)
        {
            if (VbsTierOptions.JitEnabled && BumpHot(code) is { } entry)
            {
                Vm.RunFrameJit(code, frame, entry);
                return;
            }
            Vm.RunFrame(code, frame);
            return;
        }
        ExecuteStatementList(proc.Body, frame);
    }

    // ── JIT tier plumbing (phase 3) ─────────────────────────────────────

    /// <summary>Per-engine JIT compile budget: a hostile page cannot grow
    /// an unbounded pool of compiled methods, and a flood of one-shot
    /// functions (Execute loops) cannot burn minutes of pure
    /// compilation.</summary>
    internal const int JitCompileBudget = 8192;
    private int _jitCompilesUsed;

    /// <summary>Counts an entry (call or loop back-edge); compiles once
    /// the code is hot. Returns the compiled entry, or null while cold /
    /// after a refusal (never retried). The steady state is a couple of
    /// field reads.</summary>
    internal VbsJitEntry? BumpHot(VbsProcCode code)
    {
        if (code.JitEntry is { } compiled) return compiled;
        if (code.JitTried) return null;
        if (_jitCompilesUsed >= JitCompileBudget)
        {
            code.JitTried = true;
            code.JitRefusal = "compile budget exhausted — one-shot flood protection";
            System.Threading.Interlocked.Increment(ref VbsJit.StatRefused);
            VbsCompileStats.RecordRefusal(code.DebugName, code.JitRefusal);
            return null;
        }
        long n = ++code.HotCount;
        if (n < VbsTierOptions.JitHotThreshold) return null;
        var entry = VbsJit.GetOrCompile(code);
        if (entry != null) _jitCompilesUsed++;
        return entry;
    }

    /// <summary>Tick entry for compiled code (the IL cannot call the
    /// private Tick directly).</summary>
    internal void TickFromJit() => Tick();

    /// <summary>Bytecode for a procedure, compiled once and cached on the
    /// VbsProcedure (per session — never shared across documents). Null
    /// after a refusal, which is never retried but always counted.</summary>
    internal VbsProcCode? GetCompiledCode(VbsProcedure proc)
    {
        if (proc.Compiled is { } cached) return cached;
        if (proc.CompileRefused) return null;
        System.Threading.Interlocked.Increment(ref VbsCompileStats.StatCompiles);
        try
        {
            var code = VbsCompiler.CompileProcedure(proc);
            proc.Compiled = code;
            System.Threading.Interlocked.Increment(ref VbsCompileStats.StatCompiled);
            return code;
        }
        catch (VbsCompileRefusalException ex)
        {
            proc.CompileRefused = true;
            VbsCompileStats.RecordRefusal(proc.Name, ex.Message);
            System.Threading.Interlocked.Increment(ref VbsCompileStats.StatRefused);
            return null;
        }
    }

    /// <summary>The bytecode VM owned by this interpreter (lazy — the
    /// interpreter tier never pays for it).</summary>
    internal VbsVm Vm => _vm ??= new VbsVm(this);
    private VbsVm? _vm;

    /// <summary>Bytecode for a script's global body, cached per script per
    /// interpreter (reference equality — VbsScript is a record).</summary>
    private readonly Dictionary<VbsScript, VbsProcCode?> _globalCode =
        new(ReferenceEqualityComparer.Instance);

    internal VbsProcCode? GetCompiledGlobal(VbsScript script)
    {
        if (_globalCode.TryGetValue(script, out var cached)) return cached;
        System.Threading.Interlocked.Increment(ref VbsCompileStats.StatCompiles);
        VbsProcCode? code;
        try
        {
            code = VbsCompiler.CompileGlobal(script);
            System.Threading.Interlocked.Increment(ref VbsCompileStats.StatCompiled);
        }
        catch (VbsCompileRefusalException ex)
        {
            VbsCompileStats.RecordRefusal("@global", ex.Message);
            System.Threading.Interlocked.Increment(ref VbsCompileStats.StatRefused);
            code = null;
        }
        _globalCode[script] = code;
        return code;
    }

    internal void UpdateErr(VbsRuntimeException ex)
    {
        _err.Number = ex.Number;
        _err.Description = ex.Description;
        _err.Source = ex.ErrSource;
    }

    // ── Statements ──────────────────────────────────────────────────────────

    private void ExecuteStatementList(IReadOnlyList<VbsStmt> list, VbsFrame frame)
    {
        foreach (var stmt in list)
        {
            if (stmt is VbsSubStatement or VbsClassStatement) continue;   // hoisted at construction
            if (frame.ErrorResumeNext)
            {
                try { ExecuteStatement(stmt, frame); }
                catch (VbsRuntimeException ex) { UpdateErr(ex); }
            }
            else
            {
                ExecuteStatement(stmt, frame);
            }
        }
    }

    private void ExecuteStatement(VbsStmt stmt, VbsFrame f)
    {
        try { ExecuteStatementCore(stmt, f); }
        catch (VbsRuntimeException ex) when (ex.Line == 0)
        {
            throw new VbsRuntimeException(ex.Number, ex.Description, stmt.Line, ex.ErrSource);
        }
    }

    private void ExecuteStatementCore(VbsStmt stmt, VbsFrame f)
    {
        switch (stmt)
        {
            case VbsDimStatement dim: ExecDim(dim, f); break;
            case VbsConstStatement cst: ExecConst(cst, f); break;
            case VbsReDimStatement redim: ExecReDim(redim, f); break;
            case VbsEraseStatement erase: ExecErase(erase, f); break;
            case VbsAssignmentStatement assign: ExecAssignment(assign, f); break;
            case VbsCallStatement call: ExecCall(call, f); break;
            case VbsIfStatement ifs: ExecIf(ifs, f); break;
            case VbsSelectStatement sel: ExecSelect(sel, f); break;
            case VbsForStatement fors: ExecFor(fors, f); break;
            case VbsForEachStatement foreachs: ExecForEach(foreachs, f); break;
            case VbsDoLoopStatement dos: ExecDo(dos, f); break;
            case VbsWhileStatement whiles: ExecWhile(whiles, f); break;
            case VbsExitStatement exit: ExecExit(exit); break;
            case VbsOnErrorStatement onError:
                SetErrorResumeNext(f, onError.ResumeNext);
                break;
            case VbsOptionExplicitStatement: SetOptionExplicit(); break;
            case VbsWithStatement with: ExecWith(with, f); break;
            case VbsClassStatement: break;   // hoisted at construction
            case VbsNopStatement: break;   // Stop — no debugger halt
        }
    }

    private void ExecWith(VbsWithStatement stmt, VbsFrame f)
    {
        var objVal = EvalExpr(stmt.Object, f);
        WithPush(f, objVal, stmt.Line);
        try
        {
            ExecuteStatementList(stmt.Body, f);
        }
        finally
        {
            WithPopOne(f);
        }
    }

    private void ExecDim(VbsDimStatement stmt, VbsFrame f)
    {
        foreach (var decl in stmt.Decls)
        {
            int[]? lens = decl.IsArray && decl.Bounds.Count > 0
                ? LengthsFromValues(EvalBounds(decl.Bounds, f), stmt.Line)
                : null;
            DimOne(f, decl.Name, SlotOf(f, decl.Name), decl.IsArray, lens, stmt.Line);
        }
    }

    private VbsVariant[] EvalBounds(IReadOnlyList<VbsExpr> bounds, VbsFrame f)
    {
        var vals = new VbsVariant[bounds.Count];
        for (int i = 0; i < vals.Length; i++)
            vals[i] = EvalExpr(bounds[i], f);
        return vals;
    }

    private void ExecConst(VbsConstStatement stmt, VbsFrame f)
    {
        foreach (var decl in stmt.Decls)
            ConstOne(f, decl.Name, SlotOf(f, decl.Name), EvalExpr(decl.Value, f), stmt.Line);
    }

    /// <summary>Slot index of a declared name in the executing frame's
    /// layout, or -1 when the frame has no layout or the name is not a
    /// declared local of its code.</summary>
    private static int SlotOf(VbsFrame f, string name) =>
        f.Layout != null && f.Slots != null && f.Layout.TryGetSlot(name, out int slot)
            ? slot
            : -1;

    private void ExecReDim(VbsReDimStatement stmt, VbsFrame f)
    {
        foreach (var decl in stmt.Decls)
        {
            var lens = LengthsFromValues(EvalBounds(decl.Bounds, f), stmt.Line);
            ReDimOne(f, decl.Name, -1, lens, stmt.Preserve, stmt.Line);
        }
    }

    private int[] EvaluateArrayLengths(IReadOnlyList<VbsExpr> bounds, VbsFrame f, int line)
    {
        var lengths = new int[bounds.Count];
        for (int i = 0; i < lengths.Length; i++)
        {
            long upperBound = EvalExpr(bounds[i], f).ToLongMath();
            if (upperBound < 0)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range", line);
            if (upperBound >= int.MaxValue)
                throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow", line);
            lengths[i] = (int)upperBound + 1;
        }
        return lengths;
    }

    /// <summary>Class field array bounds (`Public A(10)`), evaluated with a
    /// Me-bound construction frame.</summary>
    internal int[] EvaluateArrayLengths(IReadOnlyList<VbsExpr> bounds, VbsFrame f, string fieldName)
    {
        try { return EvaluateArrayLengths(bounds, f, 0); }
        catch (VbsRuntimeException ex)
        {
            throw new VbsRuntimeException(ex.Number, ex.Description, 0,
                $"Microsoft VBScript runtime error: class field '{fieldName}'");
        }
    }

    private void ExecErase(VbsEraseStatement stmt, VbsFrame f)
    {
        foreach (string name in stmt.Names)
            EraseOne(f, name, -1, stmt.Line);
    }

    private HashSet<VbsClassInstance> ReachableInstances(VbsFrame? current)
    {
        var instances = new HashSet<VbsClassInstance>();
        var dictionaries = new HashSet<VbsDictionaryObject>();
        var pending = new Stack<VbsVariant>();

        void AddFrame(VbsFrame frame)
        {
            foreach (var cell in frame.Locals.Values) pending.Push(cell.Value);
            if (frame.Me != null) pending.Push(VbsVariant.Of(frame.Me));
        }

        foreach (var cell in _globals.Values) pending.Push(cell.Value);
        foreach (var frame in _activeFrames) AddFrame(frame);
        if (current != null) AddFrame(current);
        foreach (var withObject in _activeWithObjects) pending.Push(withObject);

        while (pending.Count > 0)
        {
            var value = pending.Pop();
            if (value.Type == VbVarType.Array)
            {
                foreach (var element in value.AsArray().Elements()) pending.Push(element);
                continue;
            }
            if (value.Type != VbVarType.Object) continue;

            switch (value.AsObject())
            {
                case VbsClassInstance instance when instances.Add(instance):
                    foreach (var field in instance.Fields.Values) pending.Push(field.Value);
                    break;
                case VbsDictionaryObject dictionary when dictionaries.Add(dictionary):
                    foreach (var item in dictionary.Values) pending.Push(item);
                    break;
            }
        }
        return instances;
    }

    private void ExecAssignment(VbsAssignmentStatement stmt, VbsFrame f)
    {
        // Shared with the VM (VbsInterpreter.Shared.cs): every target kind
        // delegates to the tier-agnostic helpers so the semantics exist once.
        switch (stmt.Target)
        {
            case VbsNameExpr n:
            {
                var value = EvalExpr(stmt.Value, f);
                AssignToName(f, n.Name, n.ResolvedSlot >= 0 && f.LayoutId == n.ResolvedLayoutId
                        ? n.ResolvedSlot : -1,
                    value, stmt.IsSet, stmt.Line);
                return;
            }
            case VbsMemberExpr m:
            {
                var value = EvalExpr(stmt.Value, f);
                var objVal = EvalExpr(m.Object, f);
                AssignToMember(f, objVal, m.Member, value, stmt.IsSet, stmt.Line);
                return;
            }
            case VbsWithMemberExpr wm:
            {
                var value = EvalExpr(stmt.Value, f);
                AssignToWithMember(f, wm.Member, value, stmt.IsSet, stmt.Line);
                return;
            }
            case VbsInvokeExpr inv when inv.Target is VbsMemberExpr m2:
            {
                var value = EvalExpr(stmt.Value, f);
                var objVal = EvalExpr(m2.Object, f);
                AssignIndexProbeMember(objVal);
                var indices = EvalArgs(inv.Args, f);
                AssignIndexToMember(objVal, m2.Member, indices, value, stmt.IsSet);
                return;
            }
            case VbsInvokeExpr inv when inv.Target is VbsWithMemberExpr wm2:
            {
                var value = EvalExpr(stmt.Value, f);
                AssignIndexProbeWith(f);
                var indices = EvalArgs(inv.Args, f);
                AssignIndexToWith(f, wm2.Member, indices, value, stmt.IsSet);
                return;
            }
            case VbsInvokeExpr inv when inv.Target is VbsNameExpr n2:
            {
                var value = EvalExpr(stmt.Value, f);
                AssignIndexProbeName(f, n2.Name, -1);
                var indices = EvalArgs(inv.Args, f);
                AssignIndexToName(f, n2.Name, -1, indices, value, stmt.IsSet, stmt.Line);
                return;
            }
            default:
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch");
        }
    }

    private void ExecCall(VbsCallStatement stmt, VbsFrame f)
    {
        if (stmt.Call is not VbsInvokeExpr inv)
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                stmt.Line);
        EvalInvoke(inv, f, byrefAllowed: !stmt.ForceByVal);
    }

    private void ExecIf(VbsIfStatement stmt, VbsFrame f)
    {
        foreach (var branch in stmt.Branches)
        {
            bool met;
            try
            {
                met = EvalExpr(branch.Condition, f).IsConditionTrue();
            }
            catch (VbsRuntimeException ex)
            {
                // Verified against real VBScript (productiverage.com,
                // rhino3d.com error-handling guide): a suppressed error in
                // an If/ElseIf condition makes the condition count as MET
                // — execution continues into that branch's body.
                if (!f.ErrorResumeNext) throw;
                UpdateErr(ex);
                met = true;
            }
            if (met)
            {
                ExecuteStatementList(branch.Body, f);
                return;
            }
        }
        if (stmt.ElseBody != null)
            ExecuteStatementList(stmt.ElseBody, f);
    }

    private void ExecSelect(VbsSelectStatement stmt, VbsFrame f)
    {
        var subject = EvalExpr(stmt.Subject, f);   // evaluated ONCE
        foreach (var c in stmt.Cases)
        {
            foreach (var item in c.Items)
            {
                if (CaseMatches(subject, VbsAst.IsLiteral(stmt.Subject), item, f))
                {
                    ExecuteStatementList(c.Body, f);
                    return;
                }
            }
        }
        if (stmt.ElseBody != null)
            ExecuteStatementList(stmt.ElseBody, f);
    }

    private bool CaseMatches(VbsVariant subject, bool literalSubject, VbsSelectCaseItem item, VbsFrame f)
    {
        if (item.IsOperator != null)
        {
            var v = EvalExpr(item.Value, f);
            var r = VbsOps.CompareExpr(subject, v, item.IsOperator, VbsAst.LiteralFlags(literalSubject, item.Value));
            return r.Type == VbVarType.Boolean && r.AsBoolean();
        }
        if (item.ToHigh != null)
        {
            var lo = EvalExpr(item.Value, f);
            var hi = EvalExpr(item.ToHigh, f);
            var a = VbsOps.CompareExpr(subject, lo, ">=", VbsAst.LiteralFlags(literalSubject, item.Value));
            var b = VbsOps.CompareExpr(subject, hi, "<=", VbsAst.LiteralFlags(literalSubject, item.ToHigh));
            return a.Type == VbVarType.Boolean && a.AsBoolean() &&
                   b.Type == VbVarType.Boolean && b.AsBoolean();
        }
        var plain = EvalExpr(item.Value, f);
        var eq = VbsOps.CompareExpr(subject, plain, "=", VbsAst.LiteralFlags(literalSubject, item.Value));
        return eq.Type == VbVarType.Boolean && eq.AsBoolean();
    }

    private void ExecFor(VbsForStatement stmt, VbsFrame f)
    {
        var cell = ResolveCellForWrite(stmt.Variable, f);
        VbsVariant from, to, step;
        string cmp;
        try
        {
            from = EvalExpr(stmt.From, f);          // bounds evaluated ONCE
            to = EvalExpr(stmt.To, f);
            step = stmt.Step != null ? EvalExpr(stmt.Step, f) : VbsVariant.Of((short)1);
            double stepNum = step.ToDoubleMath();
            if (double.IsNaN(stepNum))
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch", stmt.Line);
            cmp = stepNum >= 0 ? "<=" : ">=";
        }
        catch (VbsRuntimeException ex)
        {
            // Verified against real VBScript (rhino3d.com error-handling
            // guide): an error in the For header under Resume Next resumes
            // INTO the loop body — it runs once with the control variable
            // still unwritten, and the Next raises a suppressed error 92
            // ("For loop not initialized") that exits the loop.
            if (!f.ErrorResumeNext) throw;
            UpdateErr(ex);
            try { ExecuteStatementList(stmt.Body, f); }
            catch (VbsExitLoopException exit) when (exit.Kind == VbsExitKind.For) { return; }
            var notInitialized = new VbsRuntimeException(VbsErrorNumbers.ForLoopNotInitialized,
                "For loop not initialized", stmt.Line);
            if (f.ErrorResumeNext) { UpdateErr(notInitialized); return; }
            throw notInitialized;   // the body turned Resume Next off
        }

        cell.Value = from;
        while (true)
        {
            Tick();
            var cont = VbsOps.Compare(cell.Value, to, cmp);
            if (cont.Type != VbVarType.Boolean || !cont.AsBoolean()) break;
            try
            {
                ExecuteStatementList(stmt.Body, f);
            }
            catch (VbsExitLoopException ex) when (ex.Kind == VbsExitKind.For)
            {
                break;
            }
            cell.Value = VbsOps.ForAdvance(cell.Value, step, stmt.NextLine);
        }
    }

    private void ExecForEach(VbsForEachStatement stmt, VbsFrame f)
    {
        var coll = EvalExpr(stmt.Collection, f);
        IEnumerable<VbsVariant> items;

        if (coll.Type == VbVarType.Array)
            items = coll.AsArray().Elements();
        else if (coll.Type == VbVarType.Object)
        {
            var obj = coll.AsObject() ??
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                    "Object variable not set", stmt.Line);
            if (!obj.TryEnumerate(out items))
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    "Object doesn't support this property or method", stmt.Line);
        }
        else
        {
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                stmt.Line);
        }

        var cell = ResolveCellForWrite(stmt.Variable, f);
        foreach (var item in items)
        {
            Tick();
            cell.Value = item;
            try
            {
                ExecuteStatementList(stmt.Body, f);
            }
            catch (VbsExitLoopException ex) when (ex.Kind == VbsExitKind.For)
            {
                break;
            }
        }
    }

    private void ExecDo(VbsDoLoopStatement stmt, VbsFrame f)
    {
        while (true)
        {
            Tick();
            if (stmt.Top != null && !TestPasses(stmt.Top, f)) break;
            try
            {
                ExecuteStatementList(stmt.Body, f);
            }
            catch (VbsExitLoopException ex) when (ex.Kind == VbsExitKind.Do)
            {
                break;
            }
            if (stmt.Bottom != null && !TestPasses(stmt.Bottom, f)) break;
        }
    }

    private bool TestPasses(VbsLoopTest test, VbsFrame f)
    {
        bool b = EvalExpr(test.Condition, f).IsConditionTrue();
        return test.Until ? !b : b;
    }

    private void ExecWhile(VbsWhileStatement stmt, VbsFrame f)
    {
        while (true)
        {
            Tick();
            if (!EvalExpr(stmt.Condition, f).IsConditionTrue()) break;
            ExecuteStatementList(stmt.Body, f);
        }
    }

    private void ExecExit(VbsExitStatement stmt)
    {
        switch (stmt.Kind)
        {
            case VbsExitKind.Sub:
            case VbsExitKind.Function:
            case VbsExitKind.Property:
                throw new VbsExitProcedureException();
            case VbsExitKind.Do:
                throw new VbsExitLoopException(VbsExitKind.Do);
            case VbsExitKind.For:
                throw new VbsExitLoopException(VbsExitKind.For);
        }
    }

    // ── Expressions ─────────────────────────────────────────────────────────

    /// <summary>Argument evaluation for cell-carrying invokes: ByRef-shaped
    /// arguments (plain variable, array element) come back as their live
    /// cell; everything else as a fresh value cell.</summary>
    private VbsCell?[] EvalArgCells(IReadOnlyList<VbsExpr> args, VbsFrame f, bool byrefAllowed)
    {
        var cells = new VbsCell?[args.Count];
        for (int i = 0; i < args.Count; i++)
            cells[i] = BindArgCell(args[i], f, byrefAllowed);
        return cells;
    }

    private VbsVariant[] EvalArgs(IReadOnlyList<VbsExpr> args, VbsFrame f)
    {
        var vals = new VbsVariant[args.Count];
        for (int i = 0; i < vals.Length; i++)
            vals[i] = EvalExpr(args[i], f);
        return vals;
    }

    private VbsVariant EvalExpr(VbsExpr e, VbsFrame f)
    {
        switch (e)
        {
            case VbsLiteralExpr lit: return lit.Value;
            case VbsParenExpr par: return EvalExpr(par.Inner, f);
            case VbsNameExpr n: return EvalName(n, f);
            case VbsMemberExpr m: return EvalMemberGet(m, f);
            case VbsInvokeExpr inv: return EvalInvoke(inv, f, byrefAllowed: true);
            case VbsMeExpr:
                if (f.Me == null)
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                        "Object required");
                return VbsVariant.Of(f.Me);
            case VbsNewExpr ne: return EvalNew(ne);
            case VbsWithMemberExpr wm: return EvalWithMemberGet(wm, f);
            case VbsUnaryExpr u:
            {
                var v = EvalExpr(u.Operand, f);
                return u.Operator == "-"
                    ? VbsOps.Negate(v)
                    : VbsOps.NotOp(v);
            }
            case VbsBinaryExpr b:
            {
                // No short-circuit in VBScript — both sides always evaluate.
                var l = EvalExpr(b.Left, f);
                var r = EvalExpr(b.Right, f);
                return b.Operator switch
                {
                    "+" => VbsOps.Add(l, r),
                    "-" => VbsOps.Subtract(l, r),
                    "*" => VbsOps.Multiply(l, r),
                    "/" => VbsOps.Divide(l, r),
                    "\\" => VbsOps.IntDivide(l, r),
                    "Mod" => VbsOps.Modulo(l, r),
                    "^" => VbsOps.Power(l, r),
                    "&" => VbsOps.Concat(l, r),
                    "Is" => VbsOps.IsOp(l, r),
                    "=" or "<>" or "<" or "<=" or ">" or ">=" =>
                        VbsOps.CompareExpr(l, r, b.Operator,
                            VbsAst.LiteralFlags(VbsAst.IsLiteral(b.Left), b.Right)),
                    "And" => VbsOps.AndOp(l, r),
                    "Or" => VbsOps.OrOp(l, r),
                    "Xor" => VbsOps.XorOp(l, r),
                    "Eqv" => VbsOps.EqvOp(l, r),
                    "Imp" => VbsOps.ImpOp(l, r),
                    _ => throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                        $"Unknown operator '{b.Operator}'")
                };
            }
            default:
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch");
        }
    }

    /// <summary>Best-effort member put on an object returned from an
    /// indexed read (generic host objects).</summary>
    private static bool TrySetOnReturnedObject(IVbsDispatchObject obj,
        VbsInvokeExpr inv, VbsVariant value, bool isSet)
    {
        // `member = value` where member is the invoked name itself.
        if (inv.Target is VbsMemberExpr m && obj.TrySetMember(m.Member, value))
            return true;
        return false;
    }

    private VbsVariant EvalName(VbsNameExpr e, VbsFrame f)
    {
        int slot = e.ResolvedSlot;
        if (slot >= 0 && f.LayoutId == e.ResolvedLayoutId &&
                f.Slots![slot] is { } resolvedCell)
            return resolvedCell.Value;
        return LoadNameCore(f, e.Name);
    }

    /// <summary>The full name-read chain (no slot fast path) — shared by
    /// the AST walker and the VM's LdName fallback.</summary>
    private VbsVariant LoadNameCore(VbsFrame f, string name)
    {
        if (TryFindCell(name, f, out var cell))
            return cell.Value;

        // Class code may read its own properties and no-arg functions without Me.
        if (f.Me != null && f.Me.TryGetMember(name, out var member))
            return member;

        if (VbsBuiltins.Table.TryGetValue(name, out var builtin))
        {
            _ctx.CallerFrame = f;   // Eval/Execute/GetRef need the caller scope
            return builtin(_ctx, Array.Empty<VbsVariant>());   // Now, Date, Rnd, Err, ...
        }

        if (VbsBuiltins.Constants.TryGetValue(name, out var constant))
            return constant;

        if (_procedures.TryGetValue(name, out var proc))
        {
            // A parameterless user Function is CALLED on a bare-name
            // reference, exactly as the engine already treats the
            // parameterless builtins (Now, Timer, ...) through the Table
            // path above, and as VBA/VBScript examples use intrinsics
            // (`dtmCreated = Now`). Subs and parameterized functions keep
            // the historical no-call Empty (unverified vs cscript — see
            // the checklist).
            if (proc.IsFunction && proc.Params.Count == 0)
                return InvokeProcedure(proc, Array.Empty<VbsExpr>(), f, byrefAllowed: false);
            return VbsVariant.Empty;
        }

        if (_fallbackItems != null && _fallbackItems.TryGetValue(name, out var hostItem))
            return VbsVariant.Of(hostItem);

        if (_optionExplicit)
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{name}'");
        return VbsVariant.Empty;        // undeclared reads Empty
    }

    private VbsVariant EvalMemberGet(VbsMemberExpr m, VbsFrame f) =>
        GetMemberValue(EvalExpr(m.Object, f), m.Member);

    // ── New / With ────────────────────────────────────────────────────────────

    private VbsVariant EvalNew(VbsNewExpr ne) => NewInstance(ne.ClassName, ne.Line);

    /// <summary>Innermost active With object for the frame.</summary>
    private static IVbsDispatchObject? CurrentWithObject(VbsFrame f)
    {
        if (f.WithStack == null || f.WithStack.Count == 0) return null;
        var v = f.WithStack[^1];
        return v.Type == VbVarType.Object ? v.AsObject() : null;
    }

    /// <summary>Unqualified `.Member` read: resolved strictly against the innermost With object.</summary>
    private VbsVariant EvalWithMemberGet(VbsWithMemberExpr e, VbsFrame f) =>
        GetWithMemberValue(f, e.Member);

    /// <summary>
    /// Runtime resolution of name(args): user procedure -> builtin -> array
    /// index -> object default-property invoke. byrefAllowed is false only for
    /// the `f(x)` statement form (single parenthesized argument -> ByVal).
    /// </summary>
    private VbsVariant EvalInvoke(VbsInvokeExpr e, VbsFrame f, bool byrefAllowed)
    {
        if (e.Target is VbsNameExpr name)
        {
            string n = name.Name;

            if (_procedures.TryGetValue(n, out var proc))
                return InvokeProcedure(proc, e.Args, f, byrefAllowed);

            // Argument evaluation happens only when the dispatch chain has
            // any chance of succeeding (shared with the VM's InvokePrep) —
            // the terminal not-resolvable errors fire before any argument
            // side effects.
            if (InvokeNameProbe(f, n, -1))
            {
                var argCells = EvalArgCells(e.Args, f, byrefAllowed);
                // Me frames re-evaluate the arguments when the member probe
                // misses and the chain falls through (reference behaviour).
                return InvokeNameDispatch(f, n, argCells,
                    f.Me != null ? () => EvalArgs(e.Args, f) : null);
            }

            if (_optionExplicit)
                throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                    $"Variable is not defined: '{n}'");
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                $"Type mismatch: '{n}'");
        }

        if (e.Target is VbsMemberExpr mem)
        {
            var objVal = EvalExpr(mem.Object, f);
            // The 424/91 target checks run BEFORE the arguments (shared
            // with the VM's InvokeMemberPrep).
            if (objVal.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
            _ = objVal.AsObject() ??
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                    "Object variable not set");
            var argCells = EvalArgCells(e.Args, f, byrefAllowed);
            return InvokeMemberDispatch(objVal, mem.Member, argCells);
        }

        // `.Member(args)` inside a With block.
        if (e.Target is VbsWithMemberExpr wm)
        {
            _ = CurrentWithObject(f) ??
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required");
            var argCells = EvalArgCells(e.Args, f, byrefAllowed);
            return InvokeWithDispatch(f, wm.Member, argCells);
        }

        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch");
    }

    private static int[] ToIndices(VbsVariant[] argVals)
    {
        var idx = new int[argVals.Length];
        for (int i = 0; i < idx.Length; i++)
        {
            long v = argVals[i].ToLongMath();
            idx[i] = v is < 0 or > int.MaxValue
                ? throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range")
                : (int)v;
        }
        return idx;
    }

    // ── Procedures ──────────────────────────────────────────────────────────

    /// <summary>ByRef argument binding (InvokeProcedure + EvalInvoke):
    /// a plain variable binds its cell; an array element `a(i,…)` binds a
    /// LIVE cell over the element (changes visible while the callee runs);
    /// anything else evaluates to a value cell. `byrefAllowed` is false for
    /// the `f(x)` statement form and for parenthesized arguments.</summary>
    private VbsCell BindArgCell(VbsExpr argExpr, VbsFrame caller, bool byrefAllowed)
    {
        if (byrefAllowed && argExpr is VbsParenExpr par)
            return new VbsCell(EvalExpr(par, caller));

        if (byrefAllowed && argExpr is VbsNameExpr n)
        {
            // Plain local/global variable: alias its cell. But a CLASS
            // FIELD of the enclosing instance is an object member in
            // VBScript's dispatch world — real VBScript passes a temporary
            // for it (verified: wine cscript; Eric Lippert's object-member
            // semantics posts), so the callee never writes back.
            if (caller.Me is { } callerMe &&
                !caller.Locals.ContainsKey(n.Name) &&
                callerMe.Fields.TryGetValue(n.Name, out _))
            {
                return new VbsCell(EvalExpr(argExpr, caller));
            }
            if (TryFindCell(n, caller, out var found))
                return found;
        }

        if (byrefAllowed && argExpr is VbsInvokeExpr inv &&
            inv.Target is VbsNameExpr arrName)
        {
            if (_procedures.ContainsKey(arrName.Name))
                return new VbsCell(EvalExpr(inv, caller));   // procedure shadow: call it
            if (TryFindCell(arrName.Name, caller, out var cell) &&
                cell.Value.Type == VbVarType.Array)
            {
                var arr = cell.Value.AsArray();
                var idx = ToIndices(EvalArgs(inv.Args, caller));
                return arr.CellAt(idx);
            }
        }

        return new VbsCell(EvalExpr(argExpr, caller));
    }

    private VbsVariant InvokeProcedure(VbsProcedure proc, IReadOnlyList<VbsExpr> argExprs,
                                       VbsFrame caller, bool byrefAllowed)
    {
        if (argExprs.Count != proc.Params.Count)
            throw new VbsRuntimeException(VbsErrorNumbers.WrongNumberOfArguments,
                $"Wrong number of arguments: '{proc.Name}'");

        var cells = new VbsCell?[argExprs.Count];
        for (int i = 0; i < argExprs.Count; i++)
        {
            var (_, byval) = proc.Params[i];
            cells[i] = !byval
                ? BindArgCell(argExprs[i], caller, byrefAllowed)
                : new VbsCell(EvalExpr(argExprs[i], caller));
        }
        return RunProcedureCells(proc, cells, me: null);
    }

    // ── Class methods / Eval / Execute / GetRef ──────────────────────────────

    /// <summary>
    /// Invokes a class method or property accessor with `me` bound and
    /// private access enabled. The cell-based entry keeps ByRef semantics:
    /// a non-null arg cell aliases the caller's storage (variable or array
    /// element) so the callee's writes land in it directly; a null cell is
    /// ByVal (the value-only dispatch path).
    /// </summary>
    internal VbsVariant InvokeMethod(VbsProcedure proc, VbsCell?[] args, VbsClassInstance me) =>
        RunProcedureCells(proc, args, me);

    /// <summary>Value-only convenience wrapper over the cell-based
    /// InvokeMethod (foreign dispatch paths that hold plain values).</summary>
    internal VbsVariant InvokeMethod(VbsProcedure proc, VbsVariant[] args, VbsClassInstance me)
    {
        var cells = new VbsCell?[args.Length];
        for (int i = 0; i < args.Length; i++) cells[i] = new VbsCell(args[i]);
        return InvokeMethod(proc, cells, me);
    }

    /// <summary>GetRef(name) -> callable reference to a script procedure.</summary>
    internal IVbsDispatchObject CreateGetRef(string procName)
    {
        if (!_procedures.TryGetValue(procName, out var proc))
            throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                $"Invalid procedure call or argument: GetRef('{procName}')");
        return new VbsGetRefObject(this, proc);
    }

    /// <summary>Eval(code): compiles an expression and evaluates it in the
    /// CALLER's scope. `=` is comparison here — assignments never happen
    /// through Eval.</summary>
    internal VbsVariant EvalText(string code, VbsFrame? callerFrame)
    {
        VbsExpr expr;
        try { expr = VbsParser.ParseExpressionText(code); }
        catch (VbsSyntaxException ex)
        { throw new VbsRuntimeException(ex.Number, ex.Message, ex.Line); }
        var frame = callerFrame ?? new VbsFrame { Locals = _globals, IsGlobal = true };
        return EvalExpr(expr, frame);
    }

    /// <summary>Execute(code): compiles statements and runs them in the
    /// CALLER's scope (procedure locals are visible and mutable). Procedures
    /// and classes declared inside become global.</summary>
    internal void ExecuteText(string code, VbsFrame? callerFrame)
    {
        VbsScript script = ParseRuntimeCode(code);
        RegisterProcedures(script);   // procs/classes declared inside become global
        var frame = callerFrame ?? new VbsFrame { Locals = _globals, IsGlobal = true };
        ExecuteStatementList(script.Body, frame);
    }

    /// <summary>ExecuteGlobal(code): compiles statements and runs them in the
    /// GLOBAL scope — procedure locals of the caller are NOT visible.</summary>
    internal void ExecuteGlobalText(string code)
    {
        VbsScript script = ParseRuntimeCode(code);
        RegisterProcedures(script);
        var frame = new VbsFrame { Locals = _globals, IsGlobal = true };
        ExecuteStatementList(script.Body, frame);
    }

    private static VbsScript ParseRuntimeCode(string code)
    {
        try { return VbsParser.Parse(code); }
        catch (VbsSyntaxException ex)
        { throw new VbsRuntimeException(ex.Number, ex.Message, ex.Line); }
    }

    // ── Scope helpers ───────────────────────────────────────────────────────

    /// <summary>Node-aware lookup: the pre-resolved slot short-circuits the
    /// string chain when this node's layout matches the frame's.</summary>
    private bool TryFindCell(VbsNameExpr e, VbsFrame f, out VbsCell cell)
    {
        int slot = e.ResolvedSlot;
        if (slot >= 0 && f.LayoutId == e.ResolvedLayoutId &&
                f.Slots![slot] is { } resolved)
        {
            cell = resolved;
            return true;
        }
        return TryFindCell(e.Name, f, out cell);
    }

    /// <summary>TryFindCell with a pre-resolved slot hint.</summary>
    private bool TryFindCell(string name, VbsFrame f, int slotHint, out VbsCell cell)
    {
        if (slotHint >= 0 && f.Slots != null && slotHint < f.Slots.Length &&
                f.Slots[slotHint] is { } hinted)
        {
            cell = hinted;
            return true;
        }
        return TryFindCell(name, f, out cell);
    }

    private bool TryFindCell(string name, VbsFrame f, out VbsCell cell)
    {
        if (f.Locals.TryGetValue(name, out var localCell))
        {
            cell = localCell;
            return true;
        }
        // Class code sees its instance's fields unqualified (Me.X optional).
        if (f.Me != null && f.Me.Fields.TryGetValue(name, out var meCell))
        {
            cell = meCell;
            return true;
        }
        if (_globals.TryGetValue(name, out var globalCell))
        {
            cell = globalCell;
            return true;
        }
        cell = null!;
        return false;
    }

    /// <summary>Node-aware write resolution (slot fast path).</summary>
    private VbsCell ResolveCellForWrite(VbsNameExpr e, VbsFrame f)
    {
        int slot = e.ResolvedSlot;
        if (slot >= 0 && f.LayoutId == e.ResolvedLayoutId &&
                f.Slots![slot] is { } resolved)
            return resolved;
        return ResolveCellForWrite(e.Name, f);
    }

    /// <summary>
    /// Cell for an assignment: existing declaration first (procedure-local,
    /// class field, then global). Undeclared: Option Explicit -> 500; otherwise
    /// implicit — local when inside a procedure, global at script level.
    /// A pre-resolved but un-executed slot (Dim later in the code, or a For
    /// variable not yet seen) does NOT shadow an existing global — the
    /// dictionary chain decides, exactly as before slots existed. An
    /// implicitly created local fills its slot so later accesses are fast.
    /// </summary>
    private VbsCell ResolveCellForWrite(string name, VbsFrame f)
    {
        int slot = -1;
        if (f.Layout != null && f.Slots != null && f.Layout.TryGetSlot(name, out slot) &&
            f.Slots[slot] is { } found)
            return found;
        if (f.Locals.TryGetValue(name, out var cell)) return cell;
        if (f.Me != null && f.Me.Fields.TryGetValue(name, out var meCell)) return meCell;
        if (_globals.TryGetValue(name, out cell)) return cell;
        if (_optionExplicit)
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{name}'");
        cell = new VbsCell();
        if (f.IsGlobal)
            _globals[name] = cell;
        else
            f.Locals[name] = cell;
        if (slot >= 0) f.Slots![slot] = cell;   // same cell under both views
        return cell;
    }
}