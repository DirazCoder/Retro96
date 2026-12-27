using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Retro96.Engine.Vbs;

/// <summary>
/// Static per-op implementations the JIT's emitted IL calls for everything
/// that is not inlined. Each mirrors the VM's switch case exactly — both
/// call the same interpreter helpers (VbsInterpreter.Shared.cs), so the
/// semantics exist once and the differential suite guards the equivalence.
/// </summary>
internal static class VbsJitOps
{
    // ── names ────────────────────────────────────────────────────────────

    public static void LdName(VbsInterpreter i, VbsVmFrame f, string name)
    {
        f.Stack[f.Sp] = i.LoadName(f.Frame, name, -1);
        f.Sp++;
    }

    public static void LdLocal(VbsInterpreter i, VbsVmFrame f, string name, int slot)
    {
        var slots = f.Frame.Slots;
        if (slot >= 0 && slots != null && slot < slots.Length && slots[slot] is { } cell)
            f.Stack[f.Sp] = cell.Value;
        else
            f.Stack[f.Sp] = i.LoadName(f.Frame, name, -1);
        f.Sp++;
    }

    public static void StLocal(VbsInterpreter i, VbsVmFrame f, string name, int slot, bool isSet)
    {
        f.Sp--;
        i.AssignToName(f.Frame, name, slot, f.Stack[f.Sp], isSet, 0);
    }

    public static void SpillOp(VbsVmFrame f, int cell) => f.Spill[cell] = f.Stack[--f.Sp];

    public static void LoadOp(VbsVmFrame f, int cell)
    {
        f.Stack[f.Sp] = f.Spill[cell];
        f.Sp++;
    }

    // ── objects / members ────────────────────────────────────────────────

    public static void LdMe(VbsVmFrame f)
    {
        var me = f.Frame.Me;
        if (me == null)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        f.Stack[f.Sp] = VbsVariant.Of(me);
        f.Sp++;
    }

    public static void GetMember(VbsInterpreter i, VbsVmFrame f, string name)
    {
        f.Stack[f.Sp - 1] = i.GetMemberValue(f.Stack[f.Sp - 1], name);
    }

    public static void WithGet(VbsInterpreter i, VbsVmFrame f, string name)
    {
        f.Stack[f.Sp] = i.GetWithMemberValue(f.Frame, name);
        f.Sp++;
    }

    public static void WithBegin(VbsInterpreter i, VbsVmFrame f)
    {
        f.Sp--;
        i.WithPush(f.Frame, f.Stack[f.Sp], 0);
    }

    public static void WithEnd(VbsInterpreter i, VbsVmFrame f) => i.WithPopOne(f.Frame);

    public static void WithPop(VbsInterpreter i, VbsVmFrame f, int n) => i.WithPopMany(f.Frame, n);

    public static void NewOp(VbsInterpreter i, VbsVmFrame f, string name)
    {
        f.Stack[f.Sp] = i.NewInstance(name, 0);
        f.Sp++;
    }

    // ── argument staging ─────────────────────────────────────────────────

    public static void ArgVal(VbsVmFrame f)
    {
        f.Sp--;
        f.ArgStack[f.ArgSp++] = new VbsCell(f.Stack[f.Sp]);
    }

    public static void ArgCellLocal(VbsInterpreter i, VbsVmFrame f, string name, int slot,
                                    int paramIdx)
    {
        f.ArgStack[f.ArgSp++] =
            i.BindNameCellStaged(f.Frame, name, slot, f.SnapshotArg(paramIdx));
    }

    public static void ArgCellExpr(VbsInterpreter i, VbsVmFrame f, VbsExpr node, int paramIdx)
    {
        f.ArgStack[f.ArgSp++] = i.BindArgCellStaged(node, f.Frame, f.SnapshotArg(paramIdx));
    }

    // ── invokes ──────────────────────────────────────────────────────────

    public static void InvokePrep(VbsInterpreter i, VbsVmFrame f, string name, int argc,
                                  int slot, VbsVmFrame.InvokeRecord r)
    {
        r.Name = name;
        r.Argc = argc;
        i.ResolveInvokePrep(f.Frame, name, slot, r);
    }

    public static VbsVariant InvokeGo(VbsInterpreter i, VbsVmFrame f, VbsVmFrame.InvokeRecord r)
    {
        var cells = TakeArgs(f, r.Argc);
        VbsVariant result = r.Kind switch
        {
            VbsVmFrame.InvokeProc => i.RunProcedureCells(r.Proc!, cells, me: null),
            VbsVmFrame.InvokeBuiltin => i.CallBuiltin(f.Frame, r.Builtin!, cells),
            VbsVmFrame.InvokeArray =>
                ((VbsArray)r.Target!).Get(VbsInterpreter.ToIndicesOp(
                    VbsInterpreter.CellsToValuesOp(cells))),
            VbsVmFrame.InvokeCellTarget =>
                i.InvokeCellTargetDispatch(f.Frame, r.Name, (IVbsDispatchObject)r.Target!, cells),
            VbsVmFrame.InvokePlainObject =>
                i.InvokePlainObjectDispatch(f.Frame, r.Name, (IVbsDispatchObject)r.Target!, cells),
            VbsVmFrame.InvokeScalarCell =>
                throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                    $"Type mismatch: '{r.Name}'"),
            _ => i.InvokeNameDispatch(f.Frame, r.Name, cells),
        };
        f.PendingDepth--;
        return result;
    }

    public static void InvokeMemberPrep(VbsInterpreter i, VbsVmFrame f, VbsVmFrame.InvokeRecord r)
    {
        var objVal = f.Stack[f.Sp - 1];
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set");
        r.Kind = obj is IVbsInvokeWithCells
            ? VbsVmFrame.InvokeCellTarget
            : VbsVmFrame.InvokePlainObject;
        r.Target = obj;
    }

    /// <summary>.Member(args) inside With — NO object on the operand stack
    /// (unlike InvokeMember, Sp is not decremented).</summary>
    public static VbsVariant InvokeWithMember(VbsInterpreter i, VbsVmFrame f,
                                              VbsVmFrame.InvokeRecord r, string member, int argc)
    {
        var cells = TakeArgs(f, argc);
        r.Name = member;
        VbsVariant result = r.Kind == VbsVmFrame.InvokeCellTarget
            ? i.InvokeCellTargetMember((IVbsDispatchObject)r.Target!, member, cells)
            : i.InvokePlainObjectMember((IVbsDispatchObject)r.Target!, member, cells);
        f.PendingDepth--;
        return result;
    }

    public static void InvokeWithPrep(VbsInterpreter i, VbsVmFrame f, VbsVmFrame.InvokeRecord r)
    {
        var inner = i.WithObject(f.Frame) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                "Object required");
        r.Kind = inner is IVbsInvokeWithCells
            ? VbsVmFrame.InvokeCellTarget
            : VbsVmFrame.InvokePlainObject;
        r.Target = inner;
    }

    public static VbsVariant InvokeMember(VbsInterpreter i, VbsVmFrame f,
                                          VbsVmFrame.InvokeRecord r, string member, int argc)
    {
        var cells = TakeArgs(f, argc);
        f.Sp--;   // object consumed (target captured at prep)
        r.Name = member;
        VbsVariant result = r.Kind == VbsVmFrame.InvokeCellTarget
            ? i.InvokeCellTargetMember((IVbsDispatchObject)r.Target!, member, cells)
            : i.InvokePlainObjectMember((IVbsDispatchObject)r.Target!, member, cells);
        f.PendingDepth--;
        return result;
    }

    public static VbsVmFrame.InvokeRecord PushPending(VbsVmFrame f) => f.PushPending();

    public static void PopPending(VbsVmFrame f) => f.PendingDepth--;

    // ── statements ───────────────────────────────────────────────────────

    public static void DimDecl(VbsInterpreter i, VbsVmFrame f, string name, int slot,
                               byte kind, byte dims)
    {
        int[]? lens = null;
        if (kind == 2)
        {
            var bounds = new VbsVariant[dims];
            for (int k = 0; k < dims; k++)
                bounds[k] = f.Stack[f.Sp - dims + k];
            f.Sp -= dims;
            lens = VbsInterpreter.LengthsFromValues(bounds, 0);
        }
        i.DimOne(f.Frame, name, slot, kind != 0, lens, 0);
    }

    public static void ConstDecl(VbsInterpreter i, VbsVmFrame f, string name, int slot)
    {
        f.Sp--;
        i.ConstOne(f.Frame, name, slot, f.Stack[f.Sp], 0);
    }

    public static void ReDimOp(VbsInterpreter i, VbsVmFrame f, string name, bool preserve,
                               int dims)
    {
        var bounds = new VbsVariant[dims];
        for (int k = 0; k < dims; k++)
            bounds[k] = f.Stack[f.Sp - dims + k];
        f.Sp -= dims;
        i.ReDimOne(f.Frame, name, -1, VbsInterpreter.LengthsFromValues(bounds, 0), preserve, 0);
    }

    public static void EraseOp(VbsInterpreter i, VbsVmFrame f, string name) =>
        i.EraseOne(f.Frame, name, -1, 0);

    public static void OnErr(VbsInterpreter i, VbsVmFrame f, bool resumeNext) =>
        i.SetErrorResumeNext(f.Frame, resumeNext);

    public static void OptExplicit(VbsInterpreter i) => i.SetOptionExplicit();

    public static void AssignMember(VbsInterpreter i, VbsVmFrame f, string member, bool isSet)
    {
        var objVal = f.Stack[--f.Sp];
        var value = f.Stack[--f.Sp];
        i.AssignToMember(f.Frame, objVal, member, value, isSet, 0);
    }

    public static void AssignWith(VbsInterpreter i, VbsVmFrame f, string member, bool isSet)
    {
        var value = f.Stack[--f.Sp];
        i.AssignToWithMember(f.Frame, member, value, isSet, 0);
    }

    public static void AssignIndexPrep(VbsInterpreter i, VbsVmFrame f, string name, int slot) =>
        i.AssignIndexProbeName(f.Frame, name, slot);

    public static void AssignIndex(VbsInterpreter i, VbsVmFrame f, string name, int argc,
                                   bool isSet, int slot)
    {
        var indices = PopIndices(f, argc);
        var value = f.Stack[--f.Sp];
        i.AssignIndexToName(f.Frame, name, slot, indices, value, isSet, 0);
    }

    public static void AssignIndexMPrep(VbsVmFrame f) =>
        VbsInterpreter.AssignIndexProbeMember(f.Stack[f.Sp - 1]);

    public static void AssignIndexM(VbsInterpreter i, VbsVmFrame f, string member, int argc,
                                    bool isSet)
    {
        var indices = PopIndices(f, argc);
        var objVal = f.Stack[--f.Sp];
        var value = f.Stack[--f.Sp];
        i.AssignIndexToMember(objVal, member, indices, value, isSet);
    }

    public static void AssignIndexWPrep(VbsInterpreter i, VbsVmFrame f) =>
        i.AssignIndexProbeWith(f.Frame);

    public static void AssignIndexW(VbsInterpreter i, VbsVmFrame f, string member, int argc,
                                    bool isSet)
    {
        var indices = PopIndices(f, argc);
        var value = f.Stack[--f.Sp];
        i.AssignIndexToWith(f.Frame, member, indices, value, isSet);
    }

    // ── loops ────────────────────────────────────────────────────────────

    public static void ForCtrl(VbsInterpreter i, VbsVmFrame f, int site)
    {
        var info = f.Code.LoopSites[site];
        var state = f.Loops[site];
        state.Control = i.ResolveCellForWriteOp(f.Frame, info.VarName, info.Slot);
        state.Initialized = false;
        state.Enumerator = null;
    }

    public static void ForBind(VbsVmFrame f, int site)
    {
        var state = f.Loops[site];
        var step = f.Stack[--f.Sp];
        var to = f.Stack[--f.Sp];
        var from = f.Stack[--f.Sp];
        double stepNum = step.ToDoubleMath();
        if (double.IsNaN(stepNum))
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch");
        state.To = to;
        state.Step = step;
        state.Cmp = stepNum >= 0 ? "<=" : ">=";
        state.Control!.Value = from;
        state.Initialized = true;
        state.ClassifyFast(from, to, step);
    }

    /// <summary>ForCmp returns true when the loop should EXIT.</summary>
    public static bool ForCmpExit(VbsInterpreter i, VbsVmFrame f, int site)
    {
        i.Tick();
        var state = f.Loops[site];
        if (!state.Initialized)
            return true;
        if (state.TryFastCmp(out bool fastExit))
            return fastExit;
        var cont = VbsOps.Compare(state.Control!.Value, state.To, state.Cmp);
        return cont.Type != VbVarType.Boolean || !cont.AsBoolean();
    }

    /// <summary>ForStep returns true when the loop should EXIT (the
    /// not-initialized suppressed error 92 path).</summary>
    public static bool ForStepExit(VbsInterpreter i, VbsVmFrame f, int site)
    {
        var state = f.Loops[site];
        if (!state.Initialized)
        {
            var notInitialized = new VbsRuntimeException(
                VbsErrorNumbers.ForLoopNotInitialized, "For loop not initialized");
            if (f.Frame.ErrorResumeNext)
            {
                i.UpdateErr(notInitialized);
                return true;
            }
            throw notInitialized;
        }
        // fast path first (classified integral/double loops step raw);
        // the generic tail is ForAdvance — Add with the error attributed
        // to the Next line (checked against cscript).
        if (state.TryFastStep())
            return false;
        state.Control!.Value = VbsOps.ForAdvance(
            state.Control.Value, state.Step, f.Code.LoopSites[site].NextLine);
        return false;
    }

    /// <summary>ForEachInit returns true when the collection is empty.</summary>
    public static bool ForEachInitExit(VbsInterpreter i, VbsVmFrame f, int site)
    {
        var info = f.Code.LoopSites[site];
        var state = f.Loops[site];
        var coll = f.Stack[--f.Sp];
        state.Control = i.ResolveCellForWriteOp(f.Frame, info.VarName, info.Slot);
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
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch");
        }

        var enumerator = items.GetEnumerator();
        state.Enumerator = enumerator;
        if (!enumerator.MoveNext())
            return true;
        state.Control!.Value = enumerator.Current;
        return false;
    }

    /// <summary>ForEachNext returns true when the enumeration is exhausted.</summary>
    public static bool ForEachNextExit(VbsInterpreter i, VbsVmFrame f, int site)
    {
        i.Tick();
        var state = f.Loops[site];
        if (state.Enumerator!.MoveNext())
        {
            state.Control!.Value = state.Enumerator.Current;
            return false;
        }
        return true;
    }

    // ── reference-walker handoff ────────────────────────────────────────

    public static void ExecStmt(VbsInterpreter i, VbsVmFrame f, VbsStmt stmt) =>
        i.ExecStatementOp(stmt, f.Frame);

    public static void AstExpr(VbsInterpreter i, VbsVmFrame f, VbsExpr expr)
    {
        f.Stack[f.Sp] = i.EvalExprOp(expr, f.Frame);
        f.Sp++;
    }

    /// <summary>VbsVariant.MathIntegralValue is internal on the struct —
    /// public wrapper for the JIT's emitted IL. AggressiveInlining: the
    /// emitted fast paths call this several times per operator; leaving
    /// it a real call made the JIT tier SLOWER than the walker on
    /// arithmetic-heavy loops.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MathIntegralValue(in VbsVariant v) => v.MathIntegralValue();

    // ── guarded double fast paths (emitter bridges) ─────────────────
    // Each guard admits exactly the operand pairs for which the raw
    // conversion below is IDENTICAL to VbsOps' ToDoubleMath-based arms —
    // a guard miss simply falls back to the shared helper, so behaviour
    // can never diverge from the reference operator layer.
    // All are AggressiveInlining: they sit on the per-operator hot path
    // of emitted code and are each a handful of compare/branch instructions.

    /// <summary>Exactly Double (Single deliberately excluded).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDouble(in VbsVariant v) => v.Type == VbVarType.Double;

    /// <summary>True when the pair takes the raw-double arithmetic path
    /// (Add/Sub/Mul/Div): at least one side exactly Double, the other
    /// Double or an integral subtype. This is exactly the operand set for
    /// which VbsOps' Double arm returns Of(raw(l) OP raw(r)).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDoubleArithPair(in VbsVariant l, in VbsVariant r) =>
        (IsDouble(l) && (IsDouble(r) || r.IsIntegralSubtype)) ||
        (IsDouble(r) && (IsDouble(l) || l.IsIntegralSubtype));

    /// <summary>True when both sides carry numeric inline payloads and at
    /// least one is Single/Double — the comparison fast path. VbsOps'
    /// double-raw and general arms both compare ToDoubleMath of the two
    /// sides (NaN: only &lt;&gt; is true), which for these types is the
    /// raw value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDoubleCmpPair(in VbsVariant l, in VbsVariant r) =>
        (l.HasDoubleRaw || r.HasDoubleRaw) &&
        (l.HasDoubleRaw || l.IsIntegralSubtype) &&
        (r.HasDoubleRaw || r.IsIntegralSubtype);

    /// <summary>True when both sides carry numeric inline payloads
    /// (integral, Single or Double) — the Math.Pow fast path; VbsOps.Power
    /// is Math.Pow over ToDoubleMath for every numeric pair.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNumericRawPair(in VbsVariant l, in VbsVariant r) =>
        (l.HasDoubleRaw || l.IsIntegralSubtype) &&
        (r.HasDoubleRaw || r.IsIntegralSubtype);

    /// <summary>Raw double for the guarded fast paths — Single/Double
    /// payloads exactly as stored, integral as MathIntegralValue.
    /// Identical to ToDoubleMath for every type the guards above admit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToDoubleRaw(in VbsVariant v) =>
        v.HasDoubleRaw ? v.RawDouble : v.MathIntegralValue();

    /// <summary>VbsVariant.FromRawDouble is internal on the struct —
    /// public wrapper for the emitted IL.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static VbsVariant FromRawDouble(double v) => VbsVariant.FromRawDouble(v);

    /// <summary>Pushes a variant onto the frame's operand stack (JIT
    /// helper).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PushOp(VbsVmFrame f, VbsVariant v)
    {
        f.Stack[f.Sp++] = v;
    }

    // ── peephole fusion bridges ─────────────────────────────────────────
    // The fused statement shapes (local/const -> guarded arithmetic ->
    // local store / branch) never touch the frame operand stack; these
    // bridges give them the same fallbacks the per-op emission uses.

    /// <summary>Exactly Double or an integral subtype — the double-arith
    /// pair guard for the side opposite a Double constant.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDoubleOrIntegral(in VbsVariant v) =>
        v.Type == VbVarType.Double || v.IsIntegralSubtype;

    /// <summary>Numeric inline payload (Single/Double or integral) — the
    /// Math.Pow fast-path guard for the side opposite a numeric constant,
    /// and the compare guard opposite a Double constant.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNumericRaw(in VbsVariant v) => v.HasDoubleRaw || v.IsIntegralSubtype;

    /// <summary>Single/Double payload present — the compare guard opposite
    /// an integral constant (the pair needs the float side from here).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasFloatRaw(in VbsVariant v) => v.HasDoubleRaw;

    /// <summary>LdLocal with the frame-stack push removed: slot cell fast
    /// path, name-resolution fallback — identical to the op's own logic.</summary>
    public static VbsVariant LoadLocalValue(VbsInterpreter i, VbsVmFrame f, string name, int slot)
    {
        var slots = f.Frame.Slots;
        if (slot >= 0 && slots != null && slot < slots.Length && slots[slot] is { } cell)
            return cell.Value;
        return i.LoadName(f.Frame, name, -1);
    }

    /// <summary>StLocal with the frame-stack pop removed: the same
    /// assignment path the op helper uses.</summary>
    public static void StoreLocalValue(VbsInterpreter i, VbsVmFrame f, string name, int slot,
        VbsVariant value) => i.AssignToName(f.Frame, name, slot, value, false, 0);

    // ── shared plumbing ─────────────────────────────────────────────────

    public static VbsCell?[] TakeArgs(VbsVmFrame f, int argc)
    {
        var cells = new VbsCell?[argc];
        Array.Copy(f.ArgStack, f.ArgSp - argc, cells, 0, argc);
        f.ArgSp -= argc;
        return cells;
    }

    public static VbsVariant[] PopIndices(VbsVmFrame f, int argc)
    {
        var vals = new VbsVariant[argc];
        for (int k = 0; k < argc; k++)
            vals[k] = f.Stack[f.Sp - argc + k];
        f.Sp -= argc;
        return vals;
    }
}
