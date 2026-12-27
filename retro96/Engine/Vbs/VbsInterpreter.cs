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
public sealed class VbsInterpreter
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
    /// (GetRef): non-null cells bind ByRef like a direct call.</summary>
    internal VbsVariant CallProcedureCells(VbsProcedure proc, VbsCell?[] args)
    {
        ArgumentNullException.ThrowIfNull(proc);
        ResetBudget();
        if (args.Length != proc.Params.Count)
            throw new VbsRuntimeException(VbsErrorNumbers.WrongNumberOfArguments,
                $"Wrong number of arguments: '{proc.Name}'");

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
            var frame = new VbsFrame
            {
                Layout = layout,
                LayoutId = layout.Id,
                Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null,
            };
            for (int i = 0; i < proc.Params.Count; i++)
                frame.Bind(proc.Params[i].Name,
                    args[i] ?? new VbsCell(VbsVariant.Empty),
                    layout.TryGetSlot(proc.Params[i].Name, out int pslot) ? pslot : -1);

            VbsCell? ret = null;
            if (proc.IsFunction)
            {
                ret = new VbsCell();
                frame.Bind(proc.Name, ret,
                    layout.TryGetSlot(proc.Name, out int rslot) ? rslot : -1);
                frame.ReturnCell = ret;
            }

            _activeFrames.Add(frame);
            try { ExecuteStatementList(proc.Body, frame); }
            catch (VbsExitProcedureException) { }
            finally { _activeFrames.RemoveAt(_activeFrames.Count - 1); }

            return proc.IsFunction ? ret!.Value : VbsVariant.Empty;
        }
        finally
        {
            _callDepth--;
        }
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
                f.ErrorResumeNext = onError.ResumeNext;
                if (!onError.ResumeNext) _err.Clear();
                break;
            case VbsOptionExplicitStatement: _optionExplicit = true; break;
            case VbsWithStatement with: ExecWith(with, f); break;
            case VbsClassStatement: break;   // hoisted at construction
            case VbsNopStatement: break;   // Stop — no debugger halt
        }
    }

    private void ExecWith(VbsWithStatement stmt, VbsFrame f)
    {
        var objVal = EvalExpr(stmt.Object, f);
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                "Object required", stmt.Line);
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set", stmt.Line);
        _ = obj;
        (f.WithStack ??= new List<VbsVariant>()).Add(objVal);
        _activeWithObjects.Add(objVal);
        try
        {
            ExecuteStatementList(stmt.Body, f);
        }
        finally
        {
            f.WithStack.RemoveAt(f.WithStack.Count - 1);
            _activeWithObjects.RemoveAt(_activeWithObjects.Count - 1);
        }
    }

    private void ExecDim(VbsDimStatement stmt, VbsFrame f)
    {
        foreach (var decl in stmt.Decls)
        {
            int slot = SlotOf(f, decl.Name);
            if ((slot >= 0 && f.Slots![slot] != null) || f.Locals.ContainsKey(decl.Name))
                throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                    $"Name redefined: '{decl.Name}'", stmt.Line);

            VbsVariant value;
            if (!decl.IsArray)
            {
                value = VbsVariant.Empty;
            }
            else if (decl.Bounds.Count == 0)
            {
                value = VbsVariant.Of(VbsArray.Unallocated());
            }
            else
            {
                var lens = EvaluateArrayLengths(decl.Bounds, f, stmt.Line);
                value = VbsVariant.Of(VbsArray.Allocate(false, lens));
            }
            f.Bind(decl.Name, new VbsCell(value), slot);
        }
    }

    private void ExecConst(VbsConstStatement stmt, VbsFrame f)
    {
        foreach (var decl in stmt.Decls)
        {
            int slot = SlotOf(f, decl.Name);
            if ((slot >= 0 && f.Slots![slot] != null) || f.Locals.ContainsKey(decl.Name))
                throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                    $"Name redefined: '{decl.Name}'", stmt.Line);
            f.Bind(decl.Name, new VbsCell(EvalExpr(decl.Value, f)), slot);
        }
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
            var lens = EvaluateArrayLengths(decl.Bounds, f, stmt.Line);

            if (!TryFindCell(decl.Name, f, out var cell))
                cell = ResolveCellForWrite(decl.Name, f);

            if (cell.Value.Type == VbVarType.Array)
            {
                var arr = cell.Value.AsArray();
                if (!arr.IsDynamic)
                    throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                        "This array is fixed or temporarily locked", stmt.Line);
                cell.Value = VbsVariant.Of(
                    stmt.Preserve && !arr.Erased ? arr.RedimPreserve(lens) : arr.Redim(lens));
            }
            else if (cell.Value.Type == VbVarType.Empty)
            {
                cell.Value = VbsVariant.Of(VbsArray.Allocate(true, lens));
            }
            else
            {
                throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                    "This array is fixed or temporarily locked", stmt.Line);
            }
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
        {
            if (!TryFindCell(name, f, out var cell))
            {
                if (_optionExplicit)
                    throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                        $"Variable is not defined: '{name}'", stmt.Line);
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                    stmt.Line);
            }
            if (cell.Value.Type != VbVarType.Array)
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                    stmt.Line);
            cell.Value.AsArray().Erase();
        }
    }

    /// <summary>Real VBScript refcounts. This compares what was reachable before
    /// and after a Set, so it never touches temporaries that were not rooted.
    /// Unlike refcounting it also releases cycles. Locals that simply go out of
    /// scope still wait for session teardown.</summary>
    private void AssignReference(VbsExpr target, VbsVariant value, VbsFrame f)
    {
        if (!_liveInstances.Exists(i => i.HasPendingTerminate))
        {
            AssignTarget(target, value, isSet: true, f);
            return;
        }

        var before = ReachableInstances(f);
        AssignTarget(target, value, isSet: true, f);
        var after = ReachableInstances(f);

        foreach (var instance in _liveInstances.ToArray())
        {
            if (!before.Contains(instance) || after.Contains(instance)) continue;
            // a destructor that ran just before may have stored this one again
            if (ReachableInstances(f).Contains(instance)) continue;
            _liveInstances.Remove(instance);
            instance.Terminate();
        }
    }

    private HashSet<VbsClassInstance> ReachableInstances(VbsFrame current)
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
        AddFrame(current);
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
        if (stmt.IsSet)
        {
            var rhs = EvalExpr(stmt.Value, f);
            if (rhs.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required", stmt.Line);
            AssignReference(stmt.Target, rhs, f);
            return;
        }

        var value = EvalExpr(stmt.Value, f);
        if (value.Type == VbVarType.Object)
        {
            // Implicit Let on an object -> its default property, else 438.
            // EXCEPT when the target is a member of another object: the
            // era's `element.onclick = GetRef("proc")` stores the object
            // itself (no default-property unwrap) — the host object's
            // TrySetMember decides what to do with it.
            if (stmt.Target is not VbsMemberExpr && stmt.Target is not VbsWithMemberExpr)
            {
                if (!value.TryDefault(out var def))
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                        "Object doesn't support this property or method", stmt.Line);
                value = def;
            }
        }
        AssignTarget(stmt.Target, value, isSet: false, f);
    }

    private void AssignTarget(VbsExpr target, VbsVariant value, bool isSet, VbsFrame f)
    {
        switch (target)
        {
            case VbsNameExpr n:
            {
                var cell = ResolveCellForWrite(n, f);
                if (cell.Value.Type == VbVarType.Array && value.Type != VbVarType.Array)
                    throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                        $"Type mismatch: '{n.Name}'");
                // VBScript 5.0: a plain Let to a variable holding an OBJECT
                // routes through the object's Default Property Let (it does
                // NOT replace the object reference — Set does that).
                if (cell.Value.Type == VbVarType.Object && value.Type != VbVarType.Object &&
                    cell.Value.TrySetDefaultMember(value))
                    return;
                cell.Value = value;
                return;
            }

            case VbsMemberExpr m:
            {
                var objVal = EvalExpr(m.Object, f);
                if (objVal.Type != VbVarType.Object)
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                        "Object required");
                var obj = objVal.AsObject() ??
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                        "Object variable not set");
                if (!obj.TrySetMember(m.Member, value))
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                        $"Object doesn't support this property or method: '{m.Member}'");
                return;
            }

            case VbsWithMemberExpr wm:
            {
                var inner = CurrentWithObject(f) ??
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                        "Object required");
                if (inner.TrySetMember(wm.Member, value))
                    return;
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    $"Object doesn't support this property or method: '{wm.Member}'");
            }

            // obj.Prop(i, ...) = v / Set obj.Prop(i, ...) = o -> indexed Property
            // Let/Set (class instances; other objects fall through to 438).
            case VbsInvokeExpr inv when inv.Target is VbsMemberExpr m2:
            {
                var objVal = EvalExpr(m2.Object, f);
                if (objVal.Type == VbVarType.Object &&
                    objVal.AsObject() is IVbsIndexedPropertyAssign indexed)
                {
                    var indices = EvalArgs(inv.Args, f);
                    if (indexed.TryAssignIndexed(m2.Member, indices, value, isSet))
                        return;
                }
                // `document.all("slot").innerText = v` resolves to an element
                // object; generic host objects accept the call and get the
                // member put (no indexed-property support needed).
                if (objVal.Type == VbVarType.Object && objVal.AsObject() is { } plainObj)
                {
                    var argVals = EvalArgs(inv.Args, f);
                    if (plainObj.TryInvoke(m2.Member, argVals, out var elemVal) &&
                        elemVal.Type == VbVarType.Object &&
                        elemVal.AsObject() is { } elementObject &&
                        elementObject != plainObj)
                    {
                        // Assign to the returned object's default/member —
                        // `innerText =` lands on the element wrapper.
                        if (elementObject.TrySetMember("value", value) ||
                            elementObject.TrySetDefault(value))
                            return;
                        if (TrySetOnReturnedObject(elementObject, inv, value, isSet))
                            return;
                    }
                }
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    $"Object doesn't support this property or method: '{m2.Member}'");
            }

            case VbsInvokeExpr inv when inv.Target is VbsWithMemberExpr wm2:
            {
                var inner = CurrentWithObject(f) ??
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                        "Object required");
                var indices = EvalArgs(inv.Args, f);
                if (inner is IVbsIndexedPropertyAssign indexed &&
                    indexed.TryAssignIndexed(wm2.Member, indices, value, isSet))
                    return;
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    $"Object doesn't support this property or method: '{wm2.Member}'");
            }

            case VbsInvokeExpr inv when inv.Target is VbsNameExpr n2:
            {
                if (TryFindCell(n2.Name, f, out var cell))
                {
                    var argVals = EvalArgs(inv.Args, f);
                    if (cell.Value.Type == VbVarType.Array)
                    {
                        cell.Value.AsArray().Set(ToIndices(argVals), value);
                        return;
                    }
                    if (cell.Value.Type == VbVarType.Object)
                    {
                        var obj = cell.Value.AsObject() ??
                            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                                "Object variable not set");
                        // d(key) = v on indexed objects (Scripting.Dictionary):
                        // default Item put through the indexed-assign hook.
                        if (obj is IVbsIndexedPropertyAssign indexed &&
                            indexed.TryAssignIndexed("", argVals, value, isSet))
                            return;
                        if (argVals.Length == 0 && obj.TrySetDefault(value)) return;
                    }
                }
                else if (_optionExplicit)
                {
                    throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                        $"Variable is not defined: '{n2.Name}'");
                }
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                    $"Type mismatch: '{n2.Name}'");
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
                if (CaseMatches(subject, item, f))
                {
                    ExecuteStatementList(c.Body, f);
                    return;
                }
            }
        }
        if (stmt.ElseBody != null)
            ExecuteStatementList(stmt.ElseBody, f);
    }

    private bool CaseMatches(VbsVariant subject, VbsSelectCaseItem item, VbsFrame f)
    {
        if (item.IsOperator != null)
        {
            var v = EvalExpr(item.Value, f);
            var r = VbsOps.Compare(subject, v, item.IsOperator);
            return r.Type == VbVarType.Boolean && r.AsBoolean();
        }
        if (item.ToHigh != null)
        {
            var lo = EvalExpr(item.Value, f);
            var hi = EvalExpr(item.ToHigh, f);
            var a = VbsOps.Compare(subject, lo, ">=");
            var b = VbsOps.Compare(subject, hi, "<=");
            return a.Type == VbVarType.Boolean && a.AsBoolean() &&
                   b.Type == VbVarType.Boolean && b.AsBoolean();
        }
        var plain = EvalExpr(item.Value, f);
        var eq = VbsOps.Compare(subject, plain, "=");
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
            cell.Value = VbsOps.Add(cell.Value, step);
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
                        VbsOps.Compare(l, r, b.Operator),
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

        if (TryFindCell(e.Name, f, out var cell))
            return cell.Value;

        // Class code may read its own properties and no-arg functions without Me.
        if (f.Me != null && f.Me.TryGetMember(e.Name, out var member))
            return member;

        if (VbsBuiltins.Table.TryGetValue(e.Name, out var builtin))
        {
            _ctx.CallerFrame = f;   // Eval/Execute/GetRef need the caller scope
            return builtin(_ctx, Array.Empty<VbsVariant>());   // Now, Date, Rnd, Err, ...
        }

        if (VbsBuiltins.Constants.TryGetValue(e.Name, out var constant))
            return constant;

        if (_procedures.TryGetValue(e.Name, out var proc))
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

        if (_fallbackItems != null && _fallbackItems.TryGetValue(e.Name, out var hostItem))
            return VbsVariant.Of(hostItem);

        if (_optionExplicit)
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{e.Name}'");
        return VbsVariant.Empty;        // undeclared reads Empty
    }

    private VbsVariant EvalMemberGet(VbsMemberExpr m, VbsFrame f)
    {
        var objVal = EvalExpr(m.Object, f);
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set");
        if (obj.TryGetMember(m.Member, out var value))
            return value;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{m.Member}'");
    }

    // ── New / With ────────────────────────────────────────────────────────────

    private VbsVariant EvalNew(VbsNewExpr ne)
    {
        if (_classes.TryGetValue(ne.ClassName, out var cls))
        {
            var instance = new VbsClassInstance(cls, this);
            instance.Construct(new VbsFrame { Me = instance });
            _liveInstances.Add(instance);
            return VbsVariant.Of(instance);
        }
        // Intrinsic construction: the sandboxed browser host denies
        // CreateObject("VBScript.RegExp"), so RegExp is exposed through New.
        if (ne.ClassName.Equals("RegExp", StringComparison.OrdinalIgnoreCase))
            return VbsVariant.Of(new VbsRegExpObject());
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
            $"Class is not defined: '{ne.ClassName}'", ne.Line);
    }

    /// <summary>Innermost active With object for the frame.</summary>
    private static IVbsDispatchObject? CurrentWithObject(VbsFrame f)
    {
        if (f.WithStack == null || f.WithStack.Count == 0) return null;
        var v = f.WithStack[^1];
        return v.Type == VbVarType.Object ? v.AsObject() : null;
    }

    /// <summary>Unqualified `.Member` read: resolved strictly against the innermost With object.</summary>
    private VbsVariant EvalWithMemberGet(VbsWithMemberExpr e, VbsFrame f)
    {
        var inner = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                "Object required");
        if (inner.TryGetMember(e.Member, out var value))
            return value;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{e.Member}'");
    }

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

            // Unqualified name(args) inside class code: a method or property
            // of Me (methods see their siblings without the Me. prefix).
            // Script-level procedures were checked above; Me's members win
            // over builtins and variables, mirroring Me.Helper(...).
            if (f.Me is { } me)
            {
                var argCells = EvalArgCells(e.Args, f, byrefAllowed);
                if (me.TryInvokeWithCells(n, argCells, out var meResult))
                    return meResult;
                if (argCells.Length == 0 && me.TryGetMember(n, out meResult))
                    return meResult;
                // fall through: not a member of Me — try builtins/variables
            }

            if (VbsBuiltins.Table.TryGetValue(n, out var builtin))
            {
                var vals = EvalArgs(e.Args, f);
                _ctx.CallerFrame = f;   // Eval/Execute/GetRef need the caller scope
                return builtin(_ctx, vals);
            }

            if (TryFindCell(name, f, out var cell))
            {
                var v = cell.Value;
                if (v.Type == VbVarType.Array)
                {
                    var argVals = EvalArgs(e.Args, f);
                    return v.AsArray().Get(ToIndices(argVals));
                }
                if (v.Type == VbVarType.Object)
                {
                    var obj = v.AsObject() ??
                        throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                            "Object variable not set");
                    // GetRef targets accept ByRef cells; other objects take values.
                    if (obj is IVbsInvokeWithCells cellTarget)
                    {
                        var argCells = EvalArgCells(e.Args, f, byrefAllowed);
                        if (cellTarget.TryInvokeWithCells(n, argCells, out var cellRes))
                            return cellRes;
                        if (argCells.Length == 0 && obj.TryGetMember(n, out cellRes))
                            return cellRes;
                        // VBScript 5.0: obj(args) with no matching member
                        // routes through the class's Default member.
                        if (obj.TryInvokeDefault(
                                argCells.Select(a => a?.Value ?? VbsVariant.Empty).ToArray(),
                                out var defRes))
                            return defRes;
                        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                            "Object doesn't support this property or method");
                    }
                    var argVals = EvalArgs(e.Args, f);
                    // `document.all("x")`: an invoke on the object itself
                    // (member read + call) before the default-property path.
                    if (obj.TryInvoke(n, argVals, out var namedRes)) return namedRes;
                    if (argVals.Length == 0 && obj.TryGetMember(n, out namedRes)) return namedRes;
                    if (obj.TryInvokeDefault(argVals, out var res)) return res;
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                        "Object doesn't support this property or method");
                }
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                    $"Type mismatch: '{n}'");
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
            if (objVal.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
            var obj = objVal.AsObject() ??
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                    "Object variable not set");
            // Cell-carrying call first: script classes and GetRef targets
            // write ByRef arguments back into the caller's storage. Foreign
            // host objects keep the value-only TryInvoke path.
            if (obj is IVbsInvokeWithCells cellTarget)
            {
                var argCells = EvalArgCells(e.Args, f, byrefAllowed);
                if (cellTarget.TryInvokeWithCells(mem.Member, argCells, out var cellResult))
                    return cellResult;
                if (argCells.Length == 0 && obj.TryGetMember(mem.Member, out cellResult))
                    return cellResult;
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    $"Object doesn't support this property or method: '{mem.Member}'");
            }
            var argVals = EvalArgs(e.Args, f);
            if (obj.TryInvoke(mem.Member, argVals, out var result)) return result;
            if (argVals.Length == 0 && obj.TryGetMember(mem.Member, out result)) return result;
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{mem.Member}'");
        }

        // `.Member(args)` inside a With block.
        if (e.Target is VbsWithMemberExpr wm)
        {
            var inner = CurrentWithObject(f) ??
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required");
            if (inner is IVbsInvokeWithCells cellTarget)
            {
                var argCells = EvalArgCells(e.Args, f, byrefAllowed);
                if (cellTarget.TryInvokeWithCells(wm.Member, argCells, out var cellResult))
                    return cellResult;
                if (argCells.Length == 0 && inner.TryGetMember(wm.Member, out cellResult))
                    return cellResult;
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    $"Object doesn't support this property or method: '{wm.Member}'");
            }
            var argVals = EvalArgs(e.Args, f);
            if (inner.TryInvoke(wm.Member, argVals, out var result)) return result;
            if (argVals.Length == 0 && inner.TryGetMember(wm.Member, out result)) return result;
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{wm.Member}'");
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
            var frame = new VbsFrame
            {
                Layout = layout,
                LayoutId = layout.Id,
                Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null,
            };

            for (int i = 0; i < proc.Params.Count; i++)
            {
                var (pname, byval) = proc.Params[i];
                // ByRef binds the caller's storage: a plain variable's cell,
                // or a LIVE cell over an array element. ByVal, `(x)` and any
                // other expression evaluate to a fresh value cell.
                frame.Bind(pname,
                    !byval
                        ? BindArgCell(argExprs[i], caller, byrefAllowed)
                        : new VbsCell(EvalExpr(argExprs[i], caller)),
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

            _activeFrames.Add(frame);
            try { ExecuteStatementList(proc.Body, frame); }
            catch (VbsExitProcedureException) { }
            finally { _activeFrames.RemoveAt(_activeFrames.Count - 1); }

            return proc.IsFunction ? ret!.Value : VbsVariant.Empty;
        }
        finally
        {
            _callDepth--;
        }
    }

    // ── Class methods / Eval / Execute / GetRef ──────────────────────────────

    /// <summary>
    /// Invokes a class method or property accessor with `me` bound and
    /// private access enabled. The cell-based entry keeps ByRef semantics:
    /// a non-null arg cell aliases the caller's storage (variable or array
    /// element) so the callee's writes land in it directly; a null cell is
    /// ByVal (the value-only dispatch path).
    /// </summary>
    internal VbsVariant InvokeMethod(VbsProcedure proc, VbsCell?[] args, VbsClassInstance me)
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
            var frame = new VbsFrame
            {
                Me = me,
                Layout = layout,
                LayoutId = layout.Id,
                Slots = layout.Count > 0 ? new VbsCell?[layout.Count] : null,
            };
            for (int i = 0; i < proc.Params.Count; i++)
            {
                var (pname, byval) = proc.Params[i];
                // ByVal parameters copy the incoming cell's value — the
                // dispatcher may still hand us the caller's live cell.
                frame.Bind(pname,
                    args[i] is { } cell
                        ? (byval ? new VbsCell(cell.Value) : cell)
                        : new VbsCell(VbsVariant.Empty),
                    layout.TryGetSlot(pname, out int pslot) ? pslot : -1);
            }

            VbsCell? ret = null;
            if (proc.IsFunction)   // Function or Property Get: name = return var
            {
                ret = new VbsCell();
                frame.Bind(proc.Name, ret,
                    layout.TryGetSlot(proc.Name, out int rslot) ? rslot : -1);
                frame.ReturnCell = ret;
            }

            me.MethodDepth++;
            _activeFrames.Add(frame);
            try { ExecuteStatementList(proc.Body, frame); }
            catch (VbsExitProcedureException) { }
            finally
            {
                _activeFrames.RemoveAt(_activeFrames.Count - 1);
                me.MethodDepth--;
            }

            return proc.IsFunction ? ret!.Value : VbsVariant.Empty;
        }
        finally
        {
            _callDepth--;
        }
    }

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