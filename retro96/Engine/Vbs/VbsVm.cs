using System.Runtime.ExceptionServices;
using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

/// <summary>Per-execution VM state: operand stack, argument staging stack,
/// spill cells, loop-site state. Wraps the SHARED VbsFrame (same cells,
/// same Locals dictionary) so ByRef binding, Eval/Execute and the
/// Class_Terminate reachability scan see exactly the interpreter's view.</summary>
internal sealed class VbsVmFrame
{
    public VbsProcCode Code = null!;
    public VbsFrame Frame = null!;
    public VbsVariant[] Stack = null!;
    public int Sp;
    public VbsCell?[] ArgStack = null!;
    public int ArgSp;
    public VbsVariant[] Spill = Array.Empty<VbsVariant>();
    public VbsLoopState[] Loops = Array.Empty<VbsLoopState>();
    public int Pc;
    public int WithBoundary;         // interpreter's With-object count at entry

    // InvokePrep records: a STACK, because argument staging may contain
    // nested invokes whose own preps run between this invoke's prep and
    // its go. The top record belongs to the invoke currently staging or
    // dispatching. Kind decides whether staged name arguments bind LIVE
    // cells (ByRef) or snapshot their value at the argument's evaluation
    // position — the reference evaluates every argument exactly once,
    // left to right, and ByVal/builtin/array consumers read the value AT
    // THAT MOMENT.
    public sealed class InvokeRecord
    {
        public byte Kind = InvokeNone;
        public string Name = "";
        public int Argc;
        public VbsProcedure? Proc;
        public VbsBuiltinFunction? Builtin;
        public object? Target;   // VbsArray or IVbsDispatchObject captured at prep
    }

    public const byte InvokeProc = 0;        // user procedure (per-param ByVal/ByRef)
    public const byte InvokeBuiltin = 1;     // values
    public const byte InvokeMeChain = 2;     // Me members first, live cells
    public const byte InvokeArray = 3;       // values (indices)
    public const byte InvokeCellTarget = 4;  // IVbsInvokeWithCells, live cells
    public const byte InvokePlainObject = 5; // values
    public const byte InvokeScalarCell = 6;  // TypeMismatch after staging
    public const byte InvokeNone = 255;

    public InvokeRecord[] Pending = new InvokeRecord[4];
    public int PendingDepth;

    public VbsVmFrame()
    {
        for (int i = 0; i < Pending.Length; i++)
            Pending[i] = new InvokeRecord();
    }

    /// <summary>Begins a new pending record (prep).</summary>
    public InvokeRecord PushPending()
    {
        if (PendingDepth == Pending.Length)
        {
            Array.Resize(ref Pending, Pending.Length * 2);
            for (int i = PendingDepth; i < Pending.Length; i++)
                Pending[i] = new InvokeRecord();
        }
        var r = Pending[PendingDepth++];
        r.Kind = InvokeNone;
        r.Name = "";
        r.Argc = 0;
        r.Proc = null;
        r.Builtin = null;
        r.Target = null;
        return r;
    }

    public InvokeRecord TopPending => Pending[PendingDepth - 1];

    /// <summary>True when a name argument at index paramIdx must snapshot
    /// its value at the staging position (ByVal parameter, or a consumer
    /// that reads values). Live cells otherwise (ByRef).</summary>
    public bool SnapshotArg(int paramIdx)
    {
        if (PendingDepth == 0) return false;
        var r = Pending[PendingDepth - 1];
        switch (r.Kind)
        {
            case InvokeProc:
                var ps = r.Proc?.Params;
                return ps != null && paramIdx < ps.Count && ps[paramIdx].ByVal;
            case InvokeBuiltin:
            case InvokeArray:
            case InvokePlainObject:
                return true;
            default:
                return false;   // Me chain / cell-carrying target: live cells
        }
    }
}

/// <summary>
/// The bytecode VM (phase 2). One handler-region table instead of
/// per-statement try/catch: exceptions unwind to <see cref="RunLoop"/>,
/// which finds the innermost region containing the faulting pc (for the
/// exception's kind) and re-enters the loop at the region target —
/// On Error Resume Next resumes at the next statement, Exit forms jump,
/// and unhandled errors propagate with their statement line attached.
///
/// Complex operations call the SAME interpreter helpers the AST walker
/// uses (VbsInterpreter.Shared.cs), so coercion rules exist once.
/// </summary>
internal sealed class VbsVm
{
    private readonly VbsInterpreter _interp;

    internal VbsVm(VbsInterpreter interp) => _interp = interp;

    // ── entry ────────────────────────────────────────────────────────────

    internal void RunFrame(VbsProcCode code, VbsFrame frame)
    {
        var f = TakeFrame(code, frame);
        RunLoop(f);
    }

    /// <summary>JIT entry: the procedure is hot; run its frame on the
    /// compiled entry with the same exception dispatch as the VM.</summary>
    internal void RunFrameJit(VbsProcCode code, VbsFrame frame, VbsJitEntry entry)
    {
        var f = TakeFrame(code, frame);
        RunJitLoop(f, entry);
    }

    /// <summary>OSR transfer target, set by a VM loop back-edge that
    /// crossed the hot threshold.</summary>
    private VbsJitEntry? _jitTransfer;

    /// <summary>Runs the frame on a compiled entry. Exceptions dispatch
    /// through the same handler-region table the VM uses and re-enter the
    /// compiled code at the handler pc (the entry switch) — the frame's
    /// own arrays hold all state, so resumption is exact. Mirrors
    /// RunLoop.</summary>
    private void RunJitLoop(VbsVmFrame f, VbsJitEntry entry)
    {
        System.Threading.Interlocked.Increment(ref VbsJit.StatCompiledRuns);
        while (true)
        {
            ExceptionDispatchInfo? unhandled = null;
            try
            {
                entry(_interp, f);
                UnwindWith(f);
                ReleaseFrame(f);
                return;
            }
            catch (Exception ex)
            {
                if (!DispatchException(f, ex))
                {
                    UnwindWith(f);
                    ReleaseFrame(f);
                    unhandled = ExceptionDispatchInfo.Capture(ex);
                }
                // handler entered — re-enter the compiled code at the new pc
            }
            // thrown outside the catch so nested frames do not stack up handlers
            unhandled?.Throw();
        }
    }

    // ── frame pool ───────────────────────────────────────────────────────
    // Thread-static: no lock on the call path. A pooled frame keeps its
    // stack arrays across calls (grown when a larger procedure needs more
    // room). Releasing happens ONLY after the frame's execution or
    // exception dispatch is fully complete — a dispatched-to handler still
    // runs on the same frame.

    [ThreadStatic]
    private static Stack<VbsVmFrame>? _pool;

    private VbsVmFrame TakeFrame(VbsProcCode code, VbsFrame frame)
    {
        var pool = _pool ??= new Stack<VbsVmFrame>();
        VbsVmFrame f = pool.Count > 0 ? pool.Pop() : new VbsVmFrame();
        int stackNeed = code.MaxStack + 8;
        int argsNeed = code.MaxArgs + 8;
        if (f.Stack is null || f.Stack.Length < stackNeed) f.Stack = new VbsVariant[stackNeed];
        if (f.ArgStack is null || f.ArgStack.Length < argsNeed) f.ArgStack = new VbsCell?[argsNeed];
        if (code.SpillCells > 0 && (f.Spill is null || f.Spill.Length < code.SpillCells))
            f.Spill = new VbsVariant[code.SpillCells];
        else if (code.SpillCells == 0)
            f.Spill = Array.Empty<VbsVariant>();
        if (code.LoopSites.Length > 0 && (f.Loops is null || f.Loops.Length < code.LoopSites.Length))
        {
            f.Loops = new VbsLoopState[code.LoopSites.Length];
            for (int i = 0; i < f.Loops.Length; i++) f.Loops[i] = new VbsLoopState();
        }
        else if (code.LoopSites.Length == 0)
        {
            f.Loops = Array.Empty<VbsLoopState>();
        }
        f.Code = code;
        f.Frame = frame;
        f.Sp = 0;
        f.ArgSp = 0;
        f.Pc = 0;
        f.WithBoundary = _interp.WithBoundary;
        f.PendingDepth = 0;
        return f;
    }

    private void ReleaseFrame(VbsVmFrame f)
    {
        // Loop state holds live enumerators — drop them so a pooled frame
        // never resurrects a previous call's iterator.
        var loops = f.Loops;
        if (loops != null)
            for (int i = 0; i < loops.Length; i++)
                loops[i].Enumerator = null;
        f.Code = null!;
        f.Frame = null!;
        f.PendingDepth = 0;
        if (_pool is { Count: < 32 })
            _pool.Push(f);
    }

    private void RunLoop(VbsVmFrame f)
    {
        while (true)
        {
            ExceptionDispatchInfo? unhandled = null;
            VbsJitEntry? transfer = null;
            var completed = false;
            try
            {
                ExecuteLoop(f);
                transfer = _jitTransfer;
                _jitTransfer = null;
                completed = true;
            }
            catch (Exception ex)
            {
                if (!DispatchException(f, ex))
                {
                    UnwindWith(f);
                    ReleaseFrame(f);
                    unhandled = ExceptionDispatchInfo.Capture(ex);
                }
                // dispatched — the loop re-enters at the new pc
            }
            // thrown outside the catch so nested frames do not stack up handlers
            unhandled?.Throw();
            if (!completed)
                continue;
            if (transfer != null)
            {
                // OSR: a loop back-edge crossed the threshold; the frame
                // continues in compiled code from the loop head. RunJitLoop
                // is OUTSIDE the try on purpose: its unhandled-exception
                // path has already dispatched (or released the frame and
                // rethrown), so this frame must not be dispatched again.
                System.Threading.Interlocked.Increment(ref VbsJit.StatOsr);
                RunJitLoop(f, transfer);
                return;
            }
            UnwindWith(f);
            ReleaseFrame(f);
            return;
        }
    }

    private void UnwindWith(VbsVmFrame f) =>
        _interp.WithPopToBoundary(f.Frame, f.WithBoundary);

    // ── exception dispatch (the statement resume table) ─────────────────

    private bool DispatchException(VbsVmFrame f, Exception ex)
    {
        if (ex is VbsExitLoopException loop)
        {
            byte kind = loop.Kind == VbsExitKind.Do
                ? VbsHandlerRegion.KindExitDo
                : VbsHandlerRegion.KindExitFor;
            var region = Innermost(f, kind);
            if (region == null) return false;
            f.Pc = region.Target;
            return true;
        }

        if (ex is VbsExitProcedureException)
        {
            f.Pc = f.Code.Code.Length;   // past the end: the frame returns
            return true;
        }

        if (ex is VbsRuntimeException rex)
        {
            var region = Innermost(f, VbsHandlerRegion.KindResume);
            if (region == null) return false;

            // Attach the statement line exactly like ExecuteStatement does
            // (innermost statement, only when the thrower had none).
            VbsRuntimeException toThrow = rex;
            if (rex.Line == 0 && region.Line > 0)
                toThrow = new VbsRuntimeException(rex.Number, rex.Description,
                    region.Line, rex.ErrSource);

            if (f.Frame.ErrorResumeNext)
            {
                _interp.UpdateErr(toThrow);
                f.Pc = region.Target;
                // The failed statement's partial expression evaluation may
                // have left operands staged; every Resume target is a
                // statement boundary where both stacks are empty.
                f.Sp = 0;
                f.ArgSp = 0;
                f.PendingDepth = 0;
                return true;
            }
            if (!ReferenceEquals(toThrow, rex))
                throw toThrow;   // line attached, still unhandled
            return false;
        }

        return false;   // VbsTimeoutException, VbsQuitException, engine bugs
    }

    private VbsHandlerRegion? Innermost(VbsVmFrame f, byte kind)
    {
        var handlers = f.Code.Handlers;
        VbsHandlerRegion? best = null;
        int pc = f.Pc;
        for (int i = 0; i < handlers.Length; i++)
        {
            var h = handlers[i];
            if (h.Kind != kind || !h.Contains(pc)) continue;
            if (best == null || h.Start > best.Start) best = h;
        }
        return best;
    }

    // ── the loop ─────────────────────────────────────────────────────────

    private static readonly string[] CmpOps = { "=", "<>", "<", "<=", ">", ">=" };

    private void ExecuteLoop(VbsVmFrame f)
    {
        var code = f.Code.Code;
        var consts = f.Code.Constants;
        var stack = f.Stack;
        var frame = f.Frame;

        while (true)
        {
            int opPc = f.Pc;
            if (opPc >= code.Length) return;               // frame completed
            var op = (VbsOp)code[opPc];
            int pc = opPc + 1;                              // operand start
            int next = pc + VbsBytecode.OperandSize(op);    // next instruction

            switch (op)
            {
                case VbsOp.Nop:
                    break;

                // ── stack / constants ────────────────────────────────────
                case VbsOp.Ldc:
                    stack[f.Sp++] = (VbsVariant)consts[U16(code, pc)]!;
                    break;
                case VbsOp.LdEmpty: stack[f.Sp++] = VbsVariant.Empty; break;
                case VbsOp.LdNull: stack[f.Sp++] = VbsVariant.Null; break;
                case VbsOp.LdNothing: stack[f.Sp++] = VbsVariant.Nothing; break;
                case VbsOp.LdTrue: stack[f.Sp++] = VbsVariant.Of(true); break;
                case VbsOp.LdFalse: stack[f.Sp++] = VbsVariant.Of(false); break;
                case VbsOp.LdI16:
                    stack[f.Sp++] = VbsVariant.Of((short)(code[pc] | (code[pc + 1] << 8)));
                    break;
                case VbsOp.Pop: f.Sp--; break;
                case VbsOp.Dup: stack[f.Sp] = stack[f.Sp - 1]; f.Sp++; break;

                // ── names ────────────────────────────────────────────────
                case VbsOp.LdLocal:
                {
                    int slot = U16(code, pc);
                    if (slot != 0xFFFF && frame.Slots![slot] is { } cell)
                        stack[f.Sp++] = cell.Value;
                    else
                        stack[f.Sp++] = _interp.LoadName(frame, (string)consts[U16(code, pc + 2)]!, -1);
                    break;
                }
                case VbsOp.LdName:
                    stack[f.Sp++] = _interp.LoadName(frame, (string)consts[U16(code, pc)]!, -1);
                    break;
                case VbsOp.StLocal:
                {
                    var value = stack[--f.Sp];
                    int slot = U16(code, pc);
                    _interp.AssignToName(frame, (string)consts[U16(code, pc + 2)]!,
                        slot == 0xFFFF ? -1 : slot, value,
                        (code[pc + 4] & 1) != 0, 0);
                    break;
                }
                case VbsOp.Spill:
                    f.Spill[U16(code, pc)] = stack[--f.Sp];
                    break;
                case VbsOp.Load:
                    stack[f.Sp++] = f.Spill[U16(code, pc)];
                    break;

                // ── objects / members ────────────────────────────────────
                case VbsOp.LdMe:
                    stack[f.Sp++] = frame.Me is { } me
                        ? VbsVariant.Of(me)
                        : throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                            "Object required");
                    break;
                case VbsOp.GetMember:
                    stack[f.Sp - 1] = _interp.GetMemberValue(stack[f.Sp - 1],
                        (string)consts[U16(code, pc)]!);
                    break;
                case VbsOp.WithGet:
                    stack[f.Sp++] = _interp.GetWithMemberValue(frame, (string)consts[U16(code, pc)]!);
                    break;
                case VbsOp.WithBegin:
                    _interp.WithPush(frame, stack[--f.Sp], 0);
                    break;
                case VbsOp.WithEnd:
                    _interp.WithPopOne(frame);
                    break;
                case VbsOp.WithPop:
                    _interp.WithPopMany(frame, code[pc]);
                    break;
                case VbsOp.New:
                    stack[f.Sp++] = _interp.NewInstance((string)consts[U16(code, pc)]!, 0);
                    break;

                // ── argument staging ─────────────────────────────────────
                case VbsOp.ArgVal:
                    f.ArgStack[f.ArgSp++] = new VbsCell(stack[--f.Sp]);
                    break;
                case VbsOp.ArgCellLocal:
                {
                    int slot = U16(code, pc);
                    int paramIdx = code[pc + 4];
                    f.ArgStack[f.ArgSp++] = _interp.BindNameCellStaged(frame,
                        (string)consts[U16(code, pc + 2)]!, slot == 0xFFFF ? -1 : slot,
                        f.SnapshotArg(paramIdx));
                    break;
                }
                case VbsOp.ArgCellExpr:
                    f.ArgStack[f.ArgSp++] = _interp.BindArgCellStaged(
                        (VbsExpr)consts[U16(code, pc)]!, frame, f.SnapshotArg(0));
                    break;

                // ── invokes ──────────────────────────────────────────────
                case VbsOp.Invoke:
                {
                    // Prep: resolve the target ONCE, capturing the array or
                    // object AT THIS MOMENT (the reference reads the cell's
                    // value at branch entry, before evaluating arguments —
                    // a later argument may replace it).
                    string name = (string)consts[U16(code, pc)]!;
                    int argc = code[pc + 2];
                    int slot = U16(code, pc + 4);
                    var r = f.PushPending();
                    r.Name = name;
                    r.Argc = argc;
                    _interp.ResolveInvokePrep(frame, name, slot == 0xFFFF ? -1 : slot, r);
                    break;
                }
                case VbsOp.InvokeGo:
                {
                    var r = f.TopPending;
                    int argc = r.Argc;
                    var cells = TakeArgs(f, argc);
                    VbsVariant result = r.Kind switch
                    {
                        VbsVmFrame.InvokeProc =>
                            _interp.RunProcedureCells(r.Proc!, cells, me: null),
                        VbsVmFrame.InvokeBuiltin =>
                            _interp.CallBuiltin(frame, r.Builtin!, cells),
                        VbsVmFrame.InvokeArray =>
                            ((VbsArray)r.Target!).Get(VbsInterpreter.ToIndicesOp(
                                VbsInterpreter.CellsToValuesOp(cells))),
                        VbsVmFrame.InvokeCellTarget =>
                            _interp.InvokeCellTargetDispatch(frame, r.Name,
                                (IVbsDispatchObject)r.Target!, cells),
                        VbsVmFrame.InvokePlainObject =>
                            _interp.InvokePlainObjectDispatch(frame, r.Name,
                                (IVbsDispatchObject)r.Target!, cells),
                        VbsVmFrame.InvokeScalarCell =>
                            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                                $"Type mismatch: '{r.Name}'"),
                        _ => _interp.InvokeNameDispatch(frame, r.Name, cells),
                    };
                    f.PendingDepth--;
                    stack[f.Sp++] = result;
                    break;
                }
                case VbsOp.InvokeMemberPrep:
                {
                    // 424/91 checks before the arguments, plus the target
                    // resolution (cell-carrying vs plain) so staged name
                    // arguments know live-cell vs value semantics.
                    var objVal = stack[f.Sp - 1];
                    if (objVal.Type != VbVarType.Object)
                        throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                            "Object required");
                    var obj = objVal.AsObject() ??
                        throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                            "Object variable not set");
                    var r = f.PushPending();
                    r.Kind = obj is IVbsInvokeWithCells
                        ? VbsVmFrame.InvokeCellTarget
                        : VbsVmFrame.InvokePlainObject;
                    r.Target = obj;
                    break;
                }
                case VbsOp.InvokeMember:
                {
                    var r = f.TopPending;
                    int argc = code[pc + 2];
                    var cells = TakeArgs(f, argc);
                    f.Sp--;   // object consumed (target captured at prep)
                    string member = (string)consts[U16(code, pc)]!;
                    r.Name = member;
                    VbsVariant result = r.Kind == VbsVmFrame.InvokeCellTarget
                        ? _interp.InvokeCellTargetMember((IVbsDispatchObject)r.Target!,
                            member, cells)
                        : _interp.InvokePlainObjectMember((IVbsDispatchObject)r.Target!,
                            member, cells);
                    f.PendingDepth--;
                    stack[f.Sp++] = result;
                    break;
                }
                case VbsOp.InvokeWithPrep:
                {
                    // With-object presence before the arguments + resolution.
                    var inner = _interp.WithObject(frame) ??
                        throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                            "Object required");
                    var r = f.PushPending();
                    r.Kind = inner is IVbsInvokeWithCells
                        ? VbsVmFrame.InvokeCellTarget
                        : VbsVmFrame.InvokePlainObject;
                    r.Target = inner;
                    break;
                }
                case VbsOp.InvokeWith:
                {
                    var r = f.TopPending;
                    int argc = code[pc + 2];
                    var cells = TakeArgs(f, argc);
                    string member = (string)consts[U16(code, pc)]!;
                    r.Name = member;
                    VbsVariant result = r.Kind == VbsVmFrame.InvokeCellTarget
                        ? _interp.InvokeCellTargetMember((IVbsDispatchObject)r.Target!,
                            member, cells)
                        : _interp.InvokePlainObjectMember((IVbsDispatchObject)r.Target!,
                            member, cells);
                    f.PendingDepth--;
                    stack[f.Sp++] = result;
                    break;
                }

                // ── operators ────────────────────────────────────────────
                case VbsOp.Add: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Add(stack[f.Sp - 1], r); break; }
                case VbsOp.Sub: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Subtract(stack[f.Sp - 1], r); break; }
                case VbsOp.Mul: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Multiply(stack[f.Sp - 1], r); break; }
                case VbsOp.Div: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Divide(stack[f.Sp - 1], r); break; }
                case VbsOp.IntDiv: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.IntDivide(stack[f.Sp - 1], r); break; }
                case VbsOp.Mod: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Modulo(stack[f.Sp - 1], r); break; }
                case VbsOp.Pow: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Power(stack[f.Sp - 1], r); break; }
                case VbsOp.Concat: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.Concat(stack[f.Sp - 1], r); break; }
                case VbsOp.Cmp:
                {
                    var r = stack[--f.Sp];
                    stack[f.Sp - 1] = VbsOps.CompareExpr(stack[f.Sp - 1], r, CmpOps[code[pc] & 7], code[pc] >> 3);
                    break;
                }
                case VbsOp.IsOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.IsOp(stack[f.Sp - 1], r); break; }
                case VbsOp.AndOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.AndOp(stack[f.Sp - 1], r); break; }
                case VbsOp.OrOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.OrOp(stack[f.Sp - 1], r); break; }
                case VbsOp.XorOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.XorOp(stack[f.Sp - 1], r); break; }
                case VbsOp.EqvOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.EqvOp(stack[f.Sp - 1], r); break; }
                case VbsOp.ImpOp: { var r = stack[--f.Sp]; stack[f.Sp - 1] = VbsOps.ImpOp(stack[f.Sp - 1], r); break; }
                case VbsOp.Neg: stack[f.Sp - 1] = VbsOps.Negate(stack[f.Sp - 1]); break;
                case VbsOp.Not: stack[f.Sp - 1] = VbsOps.NotOp(stack[f.Sp - 1]); break;

                // ── statements ───────────────────────────────────────────
                case VbsOp.DimDecl:
                {
                    int slot = U16(code, pc);
                    string name = (string)consts[U16(code, pc + 2)]!;
                    byte kind = code[pc + 4];
                    byte dims = code[pc + 5];
                    int[]? lens = null;
                    if (kind == 2)
                    {
                        var bounds = new VbsVariant[dims];
                        for (int i = 0; i < dims; i++)
                            bounds[i] = stack[f.Sp - dims + i];
                        f.Sp -= dims;
                        lens = VbsInterpreter.LengthsFromValues(bounds, 0);
                    }
                    _interp.DimOne(frame, name, slot == 0xFFFF ? -1 : slot,
                        kind != 0, lens, 0);
                    break;
                }
                case VbsOp.ConstDecl:
                {
                    int slot = U16(code, pc);
                    var value = stack[--f.Sp];
                    _interp.ConstOne(frame, (string)consts[U16(code, pc + 2)]!,
                        slot == 0xFFFF ? -1 : slot, value, 0);
                    break;
                }
                case VbsOp.ReDim:
                {
                    byte dims = code[pc + 3];
                    var bounds = new VbsVariant[dims];
                    for (int i = 0; i < dims; i++)
                        bounds[i] = stack[f.Sp - dims + i];
                    f.Sp -= dims;
                    _interp.ReDimOne(frame, (string)consts[U16(code, pc)]!, -1,
                        VbsInterpreter.LengthsFromValues(bounds, 0),
                        code[pc + 2] != 0, 0);
                    break;
                }
                case VbsOp.EraseName:
                    _interp.EraseOne(frame, (string)consts[U16(code, pc)]!, -1, 0);
                    break;
                case VbsOp.OnErr:
                    _interp.SetErrorResumeNext(frame, code[pc] != 0);
                    break;
                case VbsOp.OptExplicit:
                    _interp.SetOptionExplicit();
                    break;
                case VbsOp.AssignMember:
                {
                    var objVal = stack[--f.Sp];
                    var value = stack[--f.Sp];
                    _interp.AssignToMember(frame, objVal, (string)consts[U16(code, pc)]!,
                        value, (code[pc + 2] & 1) != 0, 0);
                    break;
                }
                case VbsOp.AssignWith:
                {
                    var value = stack[--f.Sp];
                    _interp.AssignToWithMember(frame, (string)consts[U16(code, pc)]!,
                        value, (code[pc + 2] & 1) != 0, 0);
                    break;
                }
                case VbsOp.AssignIndexPrep:
                {
                    int slot = U16(code, pc);
                    _interp.AssignIndexProbeName(frame, (string)consts[U16(code, pc + 2)]!,
                        slot == 0xFFFF ? -1 : slot);
                    break;
                }
                case VbsOp.AssignIndex:
                {
                    int argc = code[pc + 2];
                    var indices = PopIndices(f, argc);
                    var value = stack[--f.Sp];
                    int slot = U16(code, pc + 4);
                    _interp.AssignIndexToName(frame, (string)consts[U16(code, pc)]!,
                        slot == 0xFFFF ? -1 : slot, indices, value,
                        (code[pc + 3] & 1) != 0, 0);
                    break;
                }
                case VbsOp.AssignIndexMPrep:
                    VbsInterpreter.AssignIndexProbeMember(stack[f.Sp - 1]);
                    break;
                case VbsOp.AssignIndexM:
                {
                    int argc = code[pc + 2];
                    var indices = PopIndices(f, argc);
                    var objVal = stack[--f.Sp];
                    var value = stack[--f.Sp];
                    _interp.AssignIndexToMember(objVal, (string)consts[U16(code, pc)]!,
                        indices, value, (code[pc + 3] & 1) != 0);
                    break;
                }
                case VbsOp.AssignIndexWPrep:
                    _interp.AssignIndexProbeWith(frame);
                    break;
                case VbsOp.AssignIndexW:
                {
                    int argc = code[pc + 2];
                    var indices = PopIndices(f, argc);
                    var value = stack[--f.Sp];
                    _interp.AssignIndexToWith(frame, (string)consts[U16(code, pc)]!,
                        indices, value, (code[pc + 3] & 1) != 0);
                    break;
                }

                // ── control flow ─────────────────────────────────────────
                case VbsOp.Jmp:
                    next = I32(code, pc);
                    break;
                case VbsOp.JmpTrue:
                    if (stack[--f.Sp].IsConditionTrue()) next = I32(code, pc);
                    break;
                case VbsOp.JmpFalse:
                    if (!stack[--f.Sp].IsConditionTrue()) next = I32(code, pc);
                    break;
                case VbsOp.LoopBackedge:
                    _interp.Tick();
                    if (VbsTierOptions.JitEnabled)
                    {
                        // hot loop: OSR — compile (or take the cached entry)
                        // and transfer the live frame at the head.
                        var entry = f.Code.JitEntry ?? _interp.BumpHot(f.Code);
                        if (entry != null)
                        {
                            f.Pc = I32(code, pc);
                            _jitTransfer = entry;
                            return;
                        }
                    }
                    next = I32(code, pc);
                    break;
                case VbsOp.ExitProc:
                    _interp.WithPopMany(frame, code[pc]);
                    return;
                case VbsOp.ExitDo:
                case VbsOp.ExitFor:
                    _interp.WithPopMany(frame, code[pc + 4]);
                    next = I32(code, pc);
                    break;

                // ── loops ────────────────────────────────────────────────
                case VbsOp.ForCtrl:
                {
                    var site = f.Code.LoopSites[U16(code, pc)];
                    var state = f.Loops[U16(code, pc)];
                    state.Control = _interp.ResolveCellForWriteOp(frame, site.VarName, site.Slot);
                    state.Initialized = false;
                    state.Enumerator = null;
                    break;
                }
                case VbsOp.ForBind:
                {
                    var state = f.Loops[U16(code, pc)];
                    var step = stack[--f.Sp];
                    var to = stack[--f.Sp];
                    var from = stack[--f.Sp];
                    double stepNum = step.ToDoubleMath();
                    if (double.IsNaN(stepNum))
                        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                            "Type mismatch");
                    state.To = to;
                    state.Step = step;
                    state.Cmp = stepNum >= 0 ? "<=" : ">=";
                    state.Control!.Value = from;
                    state.Initialized = true;
                    state.ClassifyFast(from, to, step);
                    break;
                }
                case VbsOp.ForCmp:
                {
                    _interp.Tick();
                    var state = f.Loops[U16(code, pc)];
                    if (!state.Initialized)
                    {
                        next = I32(code, pc + 2);
                        break;
                    }
                    if (VbsTierOptions.JitEnabled)
                    {
                        var entry = f.Code.JitEntry ?? _interp.BumpHot(f.Code);
                        if (entry != null)
                        {
                            f.Pc = opPc;
                            _jitTransfer = entry;
                            return;
                        }
                    }
                    // Classified loop heads (all-integral / all-double at
                    // bind) compare raw values — a per-iteration type guard
                    // on the control misses to the generic VbsOps.Compare
                    // head, so semantics are the reference ones. (This was
                    // left disabled behind `false &&` — re-enabled: the
                    // bytecode tier paid a full generic variant compare per
                    // iteration, losing 18-24% to the walker on hot loops.)
                    if (state.TryFastCmp(out bool fastExit))
                    {
                        if (fastExit) next = I32(code, pc + 2);
                        break;
                    }
                    var cont = VbsOps.Compare(state.Control!.Value, state.To, state.Cmp);
                    if (cont.Type != VbVarType.Boolean || !cont.AsBoolean())
                        next = I32(code, pc + 2);
                    break;
                }
                case VbsOp.ForStep:
                {
                    var state = f.Loops[U16(code, pc)];
                    if (!state.Initialized)
                    {
                        // The header errored under Resume Next: the body ran
                        // once, and the Next raises a suppressed error 92
                        // that exits the loop (verified semantics).
                        var notInitialized = new VbsRuntimeException(
                            VbsErrorNumbers.ForLoopNotInitialized, "For loop not initialized");
                        if (frame.ErrorResumeNext)
                        {
                            _interp.UpdateErr(notInitialized);
                            next = I32(code, pc + 2);
                            break;
                        }
                        throw notInitialized;
                    }
                    // classified loops step raw; the generic tail is
                    // ForAdvance — Add with the error on the Next line
                    if (!state.TryFastStep())
                        state.Control!.Value = VbsOps.ForAdvance(
                            state.Control.Value, state.Step,
                            f.Code.LoopSites[U16(code, pc)].NextLine);
                    break;
                }
                case VbsOp.ForEachInit:
                {
                    var site = f.Code.LoopSites[U16(code, pc)];
                    var state = f.Loops[U16(code, pc)];
                    var coll = stack[--f.Sp];
                    state.Control = _interp.ResolveCellForWriteOp(frame, site.VarName, site.Slot);
                    state.Initialized = true;

                    IEnumerable<VbsVariant> items;
                    if (coll.Type == VbVarType.Array)
                        items = coll.AsArray().Elements();
                    else if (coll.Type == VbVarType.Object)
                    {
                        var obj = coll.AsObject() ??
                            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                                "Object variable not set");
                        if (!obj.TryEnumerate(out items))
                            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                                "Object doesn't support this property or method");
                    }
                    else
                    {
                        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                            "Type mismatch");
                    }

                    var enumerator = items.GetEnumerator();
                    state.Enumerator = enumerator;
                    if (!enumerator.MoveNext())
                    {
                        next = I32(code, pc + 2);
                        break;
                    }
                    state.Control!.Value = enumerator.Current;
                    break;
                }
                case VbsOp.ForEachNext:
                {
                    _interp.Tick();
                    var state = f.Loops[U16(code, pc)];
                    if (state.Enumerator!.MoveNext())
                        state.Control!.Value = state.Enumerator.Current;
                    else
                        next = I32(code, pc + 2);
                    break;
                }

                // ── reference-walker handoff ─────────────────────────────
                case VbsOp.ExecStmt:
                    _interp.ExecStatementOp((VbsStmt)consts[U16(code, pc)]!, frame);
                    break;
                case VbsOp.AstExpr:
                    stack[f.Sp++] = _interp.EvalExprOp((VbsExpr)consts[U16(code, pc)]!, frame);
                    break;

                default:
                    throw new InvalidOperationException(
                        $"VBS VM: unhandled opcode {op} at {opPc} in {f.Code.DebugName}");
            }

            f.Pc = next;
        }
    }

    private static VbsCell?[] TakeArgs(VbsVmFrame f, int argc)
    {
        var cells = new VbsCell?[argc];
        Array.Copy(f.ArgStack, f.ArgSp - argc, cells, 0, argc);
        f.ArgSp -= argc;
        return cells;
    }

    private static VbsVariant[] PopIndices(VbsVmFrame f, int argc)
    {
        var vals = new VbsVariant[argc];
        for (int i = 0; i < argc; i++)
            vals[i] = f.Stack[f.Sp - argc + i];
        f.Sp -= argc;
        return vals;
    }

    private static int U16(byte[] code, int at) => code[at] | (code[at + 1] << 8);

    private static int I32(byte[] code, int at) =>
        code[at] | (code[at + 1] << 8) | (code[at + 2] << 16) | (code[at + 3] << 24);
}
