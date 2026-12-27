using System;
using System.Collections.Generic;
using System.Linq;

namespace Retro96.Engine.Vbs;

/// <summary>
/// Shared tier-agnostic operations: the single home of every semantic rule
/// the AST interpreter and the bytecode VM both need — name load/store,
/// member get/set, invoke dispatch (name / member / with), ByRef argument
/// binding, indexed assignment, Dim/Const/ReDim/Erase, With push/pop and
/// construction. The AST walker's Exec*/Eval* methods delegate here; the
/// VM's ops call the same helpers, so coercion rules exist exactly once
/// and the tiers cannot drift.
///
/// Ordering invariants preserved from the reference interpreter (they are
/// observable under On Error Resume Next):
///   • name(args): procedures checked before arguments are evaluated; the
///     terminal not-resolvable errors (500/13) fire before any argument
///     side effects — hence InvokeNameProbe;
///   • obj.m(args): the object (and its 424/91 checks) before arguments;
///   • .m(args): the With object before arguments;
///   • a(i) = v / obj.p(i) = v: value, then target, then the cell/object
///     probe, then the index expressions.
/// </summary>
public sealed partial class VbsInterpreter
{
    // ── name load / store ────────────────────────────────────────────────

    /// <summary>Name read with a slot hint (0xFFFF/-1 = none).</summary>
    internal VbsVariant LoadName(VbsFrame f, string name, int slotHint)
    {
        if (slotHint >= 0 && f.Slots != null && slotHint < f.Slots.Length &&
                f.Slots[slotHint] is { } cell)
            return cell.Value;
        return LoadNameCore(f, name);
    }

    /// <summary>Assignment to a plain name (Let or Set). Non-Set assignment
    /// of an object value unwraps its default property first; Set runs the
    /// Class_Terminate reachability tracking. This is ExecAssignment's name
    /// target plus AssignTarget's name case, shared with the VM.</summary>
    internal void AssignToName(VbsFrame f, string name, int slotHint,
                               VbsVariant value, bool isSet, int line)
    {
        if (isSet)
        {
            if (value.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required", line);
            WithReferenceTracking(f, () => AssignToNameCore(f, name, slotHint, value));
            return;
        }
        if (value.Type == VbVarType.Object)
        {
            if (!value.TryDefault(out var def))
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    "Object doesn't support this property or method", line);
            value = def;
        }
        AssignToNameCore(f, name, slotHint, value);
    }

    private void AssignToNameCore(VbsFrame f, string name, int slotHint, VbsVariant value)
    {
        var cell = ResolveCellForWrite(name, f, slotHint);
        if (cell.Value.Type == VbVarType.Array && value.Type != VbVarType.Array)
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                $"Type mismatch: '{name}'");
        // VBScript 5.0: a plain Let to a variable holding an OBJECT routes
        // through the object's Default Property Let (Set replaces the ref).
        if (cell.Value.Type == VbVarType.Object && value.Type != VbVarType.Object &&
            cell.Value.TrySetDefaultMember(value))
            return;
        cell.Value = value;
    }

    /// <summary>ResolveCellForWrite with a slot hint (VM For sites).</summary>
    internal VbsCell ResolveCellForWriteOp(VbsFrame f, string name, int slotHint) =>
        ResolveCellForWrite(name, f, slotHint);

    private VbsCell ResolveCellForWrite(string name, VbsFrame f, int slotHint)
    {
        if (slotHint >= 0 && f.Slots != null && slotHint < f.Slots.Length &&
                f.Slots[slotHint] is { } found)
            return found;
        return ResolveCellForWrite(name, f);
    }

    // ── member get / set ─────────────────────────────────────────────────

    /// <summary>obj.member read (EvalMemberGet's body).</summary>
    internal VbsVariant GetMemberValue(VbsVariant objVal, string member)
    {
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set");
        if (obj.TryGetMember(member, out var value))
            return value;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>.member read against the innermost With object.</summary>
    internal VbsVariant GetWithMemberValue(VbsFrame f, string member)
    {
        var inner = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        if (inner.TryGetMember(member, out var value))
            return value;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>obj.member = v (Set or Let). Member targets never unwrap an
    /// object-valued right-hand side.</summary>
    internal void AssignToMember(VbsFrame f, VbsVariant objVal, string member,
                                  VbsVariant value, bool isSet, int line)
    {
        if (isSet)
        {
            if (value.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required", line);
            WithReferenceTracking(f, () =>
            {
                var obj = RequireObject(objVal);
                if (!obj.TrySetMember(member, value))
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                        $"Object doesn't support this property or method: '{member}'");
            });
            return;
        }
        var plain = RequireObject(objVal);
        if (!plain.TrySetMember(member, value))
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>.member = v against the innermost With object.</summary>
    internal void AssignToWithMember(VbsFrame f, string member, VbsVariant value,
                                     bool isSet, int line)
    {
        if (isSet)
        {
            if (value.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required", line);
            WithReferenceTracking(f, () => AssignToWithMemberCore(f, member, value));
            return;
        }
        AssignToWithMemberCore(f, member, value);
    }

    private void AssignToWithMemberCore(VbsFrame f, string member, VbsVariant value)
    {
        var inner = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        if (!inner.TrySetMember(member, value))
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{member}'");
    }

    private static IVbsDispatchObject RequireObject(VbsVariant objVal)
    {
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        return objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set");
    }

    // ── invoke dispatch (shared with the VM's InvokeGo and friends) ──────

    /// <summary>True when a name(args) dispatch could succeed (procedures,
    /// a Me frame, a builtin, or a variable). The reference evaluates the
    /// arguments only in that case — the probe keeps evaluation order
    /// byte-for-byte identical across tiers.</summary>
    internal bool InvokeNameProbe(VbsFrame f, string name, int slotHint) =>
        _procedures.ContainsKey(name) ||
        f.Me != null ||
        VbsBuiltins.Table.ContainsKey(name) ||
        TryFindCell(name, f, slotHint, out _);

    /// <summary>Full name(args) dispatch with pre-staged argument cells:
    /// procedures, Me members, builtins, array indexing, object invoke —
    /// exactly EvalInvoke's name branch. `reevaluateArgs` (AST path only)
    /// reproduces the reference's re-evaluation of the arguments when a Me
    /// frame's member probe misses and the chain falls through — the VM
    /// single-evaluates (documented divergence for side-effecting args).</summary>
    internal VbsVariant InvokeNameDispatch(VbsFrame f, string name, VbsCell?[] argCells,
                                           Func<VbsVariant[]>? reevaluateArgs = null)
    {
        if (_procedures.TryGetValue(name, out var proc))
            return RunProcedureCells(proc, argCells, me: null);

        // Unqualified name(args) inside class code: a method or property
        // of Me (methods see their siblings without the Me. prefix).
        if (f.Me is { } me)
        {
            if (me.TryInvokeWithCells(name, argCells, out var meResult))
                return meResult;
            if (argCells.Length == 0 && me.TryGetMember(name, out meResult))
                return meResult;
            // fall through: not a member of Me — try builtins/variables
        }

        if (VbsBuiltins.Table.TryGetValue(name, out var builtin))
        {
            _ctx.CallerFrame = f;   // Eval/Execute/GetRef need the caller scope
            return builtin(_ctx, reevaluateArgs != null ? reevaluateArgs() : CellsToValues(argCells));
        }

        if (TryFindCell(name, f, -1, out var cell))
        {
            var v = cell.Value;
            var argVals = reevaluateArgs != null ? reevaluateArgs() : CellsToValues(argCells);
            if (v.Type == VbVarType.Array)
                return v.AsArray().Get(ToIndices(argVals));
            if (v.Type == VbVarType.Object)
            {
                var obj = v.AsObject() ??
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                        "Object variable not set");
                // GetRef targets accept ByRef cells; other objects take values.
                if (obj is IVbsInvokeWithCells cellTarget)
                    return InvokeCellTargetDispatch(f, name, (IVbsDispatchObject)cellTarget, argCells);
                return InvokePlainObjectDispatch(f, name, obj, argCells);
            }
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                $"Type mismatch: '{name}'");
        }

        if (_optionExplicit)
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{name}'");
        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
            $"Type mismatch: '{name}'");
    }

    /// <summary>obj.member(args) with pre-staged cells — EvalInvoke's member
    /// branch. The 424/91 target checks run before the caller evaluates the
    /// arguments (the VM's InvokeMemberPrep performs them separately).</summary>
    internal VbsVariant InvokeMemberDispatch(VbsVariant objVal, string member,
                                             VbsCell?[] argCells)
    {
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set");
        // Cell-carrying call first: script classes and GetRef targets write
        // ByRef arguments back into the caller's storage. Foreign host
        // objects keep the value-only TryInvoke path.
        if (obj is IVbsInvokeWithCells cellTarget)
        {
            if (cellTarget.TryInvokeWithCells(member, argCells, out var cellResult))
                return cellResult;
            if (argCells.Length == 0 && obj.TryGetMember(member, out cellResult))
                return cellResult;
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{member}'");
        }
        var argVals = CellsToValues(argCells);
        if (obj.TryInvoke(member, argVals, out var result)) return result;
        if (argVals.Length == 0 && obj.TryGetMember(member, out result)) return result;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>.member(args) inside a With block — the With object was
    /// checked present before the caller staged the arguments.</summary>
    internal VbsVariant InvokeWithDispatch(VbsFrame f, string member, VbsCell?[] argCells)
    {
        var inner = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        if (inner is IVbsInvokeWithCells cellTarget)
        {
            if (cellTarget.TryInvokeWithCells(member, argCells, out var cellResult))
                return cellResult;
            if (argCells.Length == 0 && inner.TryGetMember(member, out cellResult))
                return cellResult;
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                $"Object doesn't support this property or method: '{member}'");
        }
        var argVals = CellsToValues(argCells);
        if (inner.TryInvoke(member, argVals, out var result)) return result;
        if (argVals.Length == 0 && inner.TryGetMember(member, out result)) return result;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    private static VbsVariant[] CellsToValues(VbsCell?[] cells)
    {
        var vals = new VbsVariant[cells.Length];
        for (int i = 0; i < cells.Length; i++)
            vals[i] = cells[i]?.Value ?? VbsVariant.Empty;
        return vals;
    }

    // ── ByRef argument binding (VM staging) ─────────────────────────────

    /// <summary>BindArgCell's plain-name branch as a helper (ByRef cell
    /// aliasing incl. the class-field temporary rule).</summary>
    internal VbsCell BindNameCell(VbsFrame caller, string name, int slotHint)
    {
        if (caller.Me is { } callerMe &&
            !caller.Locals.ContainsKey(name) &&
            callerMe.Fields.TryGetValue(name, out _))
        {
            return new VbsCell(LoadName(caller, name, -1));
        }
        if (slotHint >= 0 && caller.Slots != null && slotHint < caller.Slots.Length &&
                caller.Slots[slotHint] is { } cell)
            return cell;
        if (TryFindCell(name, caller, out var found))
            return found;
        return new VbsCell(LoadName(caller, name, -1));
    }

    /// <summary>InvokePrep resolution for the VM: resolves the name-invoke
    /// target ONCE, before argument staging, capturing the array/object AT
    /// THIS MOMENT (the reference reads the cell value at branch entry).
    /// Throws the terminal not-resolvable error when nothing can match —
    /// before any argument side effects, exactly like the reference.</summary>
    internal void ResolveInvokePrep(VbsFrame f, string name, int slotHint, VbsVmFrame.InvokeRecord prep)
    {
        if (_procedures.TryGetValue(name, out var proc))
        {
            prep.Kind = VbsVmFrame.InvokeProc;
            prep.Proc = proc;
            return;
        }
        if (f.Me != null)
        {
            // The Me-member chain needs the staged cells to probe arity, so
            // it dispatches through the full chain after staging.
            prep.Kind = VbsVmFrame.InvokeMeChain;
            return;
        }
        if (VbsBuiltins.Table.TryGetValue(name, out var builtin))
        {
            prep.Kind = VbsVmFrame.InvokeBuiltin;
            prep.Builtin = builtin;
            return;
        }
        if (TryFindCell(name, f, slotHint, out var cell))
        {
            var v = cell.Value;
            if (v.Type == VbVarType.Array)
            {
                prep.Kind = VbsVmFrame.InvokeArray;
                prep.Target = v.AsArray();
                return;
            }
            if (v.Type == VbVarType.Object)
            {
                var obj = v.AsObject() ??
                    throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                        "Object variable not set");
                if (obj is IVbsInvokeWithCells)
                {
                    prep.Kind = VbsVmFrame.InvokeCellTarget;
                    prep.Target = obj;
                }
                else
                {
                    prep.Kind = VbsVmFrame.InvokePlainObject;
                    prep.Target = obj;
                }
                return;
            }
            // Scalar variable: the reference evaluates the arguments and
            // THEN raises Type mismatch.
            prep.Kind = VbsVmFrame.InvokeScalarCell;
            return;
        }
        ThrowNameNotResolved(name);
    }

    /// <summary>Builtin call with staged cells (values read from the
    /// snapshot cells bound at staging time).</summary>
    internal VbsVariant CallBuiltin(VbsFrame f, VbsBuiltinFunction builtin, VbsCell?[] cells)
    {
        _ctx.CallerFrame = f;
        return builtin(_ctx, CellsToValues(cells));
    }

    /// <summary>obj(args) on an IVbsInvokeWithCells target captured at prep
    /// — the reference's cell-carrying branch.</summary>
    internal VbsVariant InvokeCellTargetDispatch(VbsFrame f, string name,
                                                  IVbsDispatchObject obj, VbsCell?[] argCells)
    {
        if (obj is IVbsInvokeWithCells cellTarget &&
            cellTarget.TryInvokeWithCells(name, argCells, out var cellRes))
            return cellRes;
        if (argCells.Length == 0 && obj.TryGetMember(name, out cellRes))
            return cellRes;
        // obj(args) with no matching member routes through the Default member.
        if (obj.TryInvokeDefault(CellsToValues(argCells), out var defRes))
            return defRes;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            "Object doesn't support this property or method");
    }

    /// <summary>obj(args) on a plain host object captured at prep — the
    /// reference's TryInvoke / TryGetMember / TryInvokeDefault chain.</summary>
    internal VbsVariant InvokePlainObjectDispatch(VbsFrame f, string name,
                                                   IVbsDispatchObject obj, VbsCell?[] argCells)
    {
        var argVals = CellsToValues(argCells);
        if (obj.TryInvoke(name, argVals, out var namedRes)) return namedRes;
        if (argVals.Length == 0 && obj.TryGetMember(name, out namedRes)) return namedRes;
        if (obj.TryInvokeDefault(argVals, out var res)) return res;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            "Object doesn't support this property or method");
    }

    /// <summary>obj.member(args) — member flavor: cell-carrying targets
    /// probe TryInvokeWithCells then a zero-arg member read, NO default
    /// fallback (the name-invoke chain's difference, preserved).</summary>
    internal VbsVariant InvokeCellTargetMember(IVbsDispatchObject obj, string member,
                                               VbsCell?[] argCells)
    {
        if (obj is IVbsInvokeWithCells cellTarget &&
            cellTarget.TryInvokeWithCells(member, argCells, out var cellResult))
            return cellResult;
        if (argCells.Length == 0 && obj.TryGetMember(member, out cellResult))
            return cellResult;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>obj.member(args) — member flavor for plain host objects:
    /// TryInvoke, zero-arg member read, NO default fallback.</summary>
    internal VbsVariant InvokePlainObjectMember(IVbsDispatchObject obj, string member,
                                                 VbsCell?[] argCells)
    {
        var argVals = CellsToValues(argCells);
        if (obj.TryInvoke(member, argVals, out var result)) return result;
        if (argVals.Length == 0 && obj.TryGetMember(member, out result)) return result;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>Values from staged cells (VM helper).</summary>
    internal static VbsVariant[] CellsToValuesOp(VbsCell?[] cells) => CellsToValues(cells);

    /// <summary>BindArgCell's plain-name branch for staged arguments: live
    /// cell for ByRef consumers, value snapshot for ByVal/value consumers
    /// (the reference evaluates each argument exactly once, at its
    /// position).</summary>
    internal VbsCell BindNameCellStaged(VbsFrame caller, string name, int slotHint,
                                        bool snapshot)
    {
        if (snapshot)
            return new VbsCell(LoadName(caller, name, slotHint));
        return BindNameCell(caller, name, slotHint);
    }

    /// <summary>BindArgCell for staged invoke-shaped arguments.</summary>
    internal VbsCell BindArgCellStaged(VbsExpr argExpr, VbsFrame caller, bool snapshot) =>
        snapshot
            ? new VbsCell(EvalExpr(argExpr, caller))
            : BindArgCell(argExpr, caller, byrefAllowed: true);

    // ── indexed assignment (a(i) = v, obj.p(i) = v, .p(i) = v) ───────────

    /// <summary>a(i, ...) = v / Set a(i, ...) = o — AssignTarget's invoke
    /// name case. The value is already evaluated; the index values are the
    /// caller's (evaluated after the cell probe).</summary>
    internal void AssignIndexToName(VbsFrame f, string name, int slotHint,
                                    VbsVariant[] indices, VbsVariant value,
                                    bool isSet, int line)
    {
        if (isSet)
        {
            if (value.Type != VbVarType.Object)
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                    "Object required", line);
            WithReferenceTracking(f, () => AssignIndexToNameCore(f, name, slotHint, indices, value));
            return;
        }
        if (value.Type == VbVarType.Object)
        {
            if (!value.TryDefault(out var def))
                throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                    "Object doesn't support this property or method", line);
            value = def;
        }
        AssignIndexToNameCore(f, name, slotHint, indices, value);
    }

    private void AssignIndexToNameCore(VbsFrame f, string name, int slotHint,
                                       VbsVariant[] indices, VbsVariant value)
    {
        if (TryFindCell(name, f, slotHint, out var cell))
        {
            if (cell.Value.Type == VbVarType.Array)
            {
                cell.Value.AsArray().Set(ToIndices(indices), value);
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
                    indexed.TryAssignIndexed("", indices, value, isSet: false))
                    return;
                if (indices.Length == 0 && obj.TrySetDefault(value)) return;
            }
        }
        else if (_optionExplicit)
        {
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{name}'");
        }
        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
            $"Type mismatch: '{name}'");
    }

    /// <summary>The a(i) cell probe: fails with the interpreter's exact
    /// terminal errors when the name has no variable — before index
    /// evaluation (observable under Resume Next).</summary>
    internal void AssignIndexProbeName(VbsFrame f, string name, int slotHint)
    {
        if (!TryFindCell(name, f, slotHint, out _))
        {
            if (_optionExplicit)
                throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                    $"Variable is not defined: '{name}'");
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
                $"Type mismatch: '{name}'");
        }
    }

    /// <summary>obj.p(i, ...) = v — AssignTarget's invoke-member case.</summary>
    internal void AssignIndexToMember(VbsVariant objVal, string member,
                                      VbsVariant[] indices, VbsVariant value, bool isSet)
    {
        if (objVal.Type == VbVarType.Object &&
            objVal.AsObject() is IVbsIndexedPropertyAssign indexed)
        {
            if (indexed.TryAssignIndexed(member, indices, value, isSet))
                return;
        }
        // `document.all("slot").innerText = v` resolves to an element
        // object; generic host objects accept the call and get the member
        // put (no indexed-property support needed).
        if (objVal.Type == VbVarType.Object && objVal.AsObject() is { } plainObj)
        {
            if (plainObj.TryInvoke(member, indices, out var elemVal) &&
                elemVal.Type == VbVarType.Object &&
                elemVal.AsObject() is { } elementObject &&
                elementObject != plainObj)
            {
                // Assign to the returned object's default/member —
                // `innerText =` lands on the element wrapper.
                if (elementObject.TrySetMember("value", value) ||
                    elementObject.TrySetDefault(value))
                    return;
                if (elementObject.TrySetMember(member, value))
                    return;
            }
        }
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>obj.p(...) target probe: the object value must be an Object
    /// (non-null) before the index expressions are evaluated.</summary>
    internal static void AssignIndexProbeMember(VbsVariant objVal)
    {
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                "Object doesn't support this property or method");
        _ = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
                "Object doesn't support this property or method");
    }

    /// <summary>.p(i, ...) = v — AssignTarget's invoke-with case.</summary>
    internal void AssignIndexToWith(VbsFrame f, string member,
                                    VbsVariant[] indices, VbsVariant value, bool isSet)
    {
        var inner = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
        if (inner is IVbsIndexedPropertyAssign indexed &&
            indexed.TryAssignIndexed(member, indices, value, isSet))
            return;
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectDoesntSupport,
            $"Object doesn't support this property or method: '{member}'");
    }

    /// <summary>.p(...) target probe: the With object must be present
    /// before the index expressions are evaluated.</summary>
    internal void AssignIndexProbeWith(VbsFrame f)
    {
        _ = CurrentWithObject(f) ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired, "Object required");
    }

    // ── declarations ─────────────────────────────────────────────────────

    /// <summary>One Dim/Public/Private declaration (ExecDim's body).</summary>
    internal void DimOne(VbsFrame f, string name, int slotHint, bool isArray,
                         int[]? lengths, int line)
    {
        if ((slotHint >= 0 && f.Slots != null && slotHint < f.Slots.Length &&
                f.Slots[slotHint] != null) || f.Locals.ContainsKey(name))
            throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                $"Name redefined: '{name}'", line);

        VbsVariant value;
        if (!isArray)
            value = VbsVariant.Empty;
        else if (lengths == null || lengths.Length == 0)
            value = VbsVariant.Of(VbsArray.Unallocated());
        else
            value = VbsVariant.Of(VbsArray.Allocate(false, lengths));
        f.Bind(name, new VbsCell(value), slotHint);
    }

    /// <summary>One Const declaration (ExecConst's body).</summary>
    internal void ConstOne(VbsFrame f, string name, int slotHint, VbsVariant value, int line)
    {
        if ((slotHint >= 0 && f.Slots != null && slotHint < f.Slots.Length &&
                f.Slots[slotHint] != null) || f.Locals.ContainsKey(name))
            throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
                $"Name redefined: '{name}'", line);
        f.Bind(name, new VbsCell(value), slotHint);
    }

    /// <summary>One ReDim declaration (ExecReDim's body). Bounds already
    /// evaluated to lengths.</summary>
    internal void ReDimOne(VbsFrame f, string name, int slotHint, int[] lens, bool preserve, int line)
    {
        if (!TryFindCell(name, f, slotHint, out var cell))
            cell = ResolveCellForWrite(name, f, slotHint);

        if (cell.Value.Type == VbVarType.Array)
        {
            var arr = cell.Value.AsArray();
            if (!arr.IsDynamic)
                throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                    "This array is fixed or temporarily locked", line);
            cell.Value = VbsVariant.Of(
                preserve && !arr.Erased ? arr.RedimPreserve(lens) : arr.Redim(lens));
        }
        else if (cell.Value.Type == VbVarType.Empty)
        {
            cell.Value = VbsVariant.Of(VbsArray.Allocate(true, lens));
        }
        else
        {
            throw new VbsRuntimeException(VbsErrorNumbers.ArrayIsFixedOrLocked,
                "This array is fixed or temporarily locked", line);
        }
    }

    /// <summary>One Erase name (ExecErase's body).</summary>
    internal void EraseOne(VbsFrame f, string name, int slotHint, int line)
    {
        if (!TryFindCell(name, f, slotHint, out var cell))
        {
            if (_optionExplicit)
                throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                    $"Variable is not defined: '{name}'", line);
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                line);
        }
        if (cell.Value.Type != VbVarType.Array)
            throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch, "Type mismatch",
                line);
        cell.Value.AsArray().Erase();
    }

    /// <summary>Evaluated array bound values -> lengths (EvaluateArrayLengths
    /// after evaluation).</summary>
    internal static int[] LengthsFromValues(VbsVariant[] bounds, int line)
    {
        var lengths = new int[bounds.Length];
        for (int i = 0; i < lengths.Length; i++)
        {
            long upperBound = bounds[i].ToLongMath();
            if (upperBound < 0)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range", line);
            if (upperBound >= int.MaxValue)
                throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow", line);
            lengths[i] = (int)upperBound + 1;
        }
        return lengths;
    }

    /// <summary>Values on the VM operand stack -> array indices
    /// (ToIndices).</summary>
    internal static int[] ToIndicesOp(VbsVariant[] argVals) => ToIndices(argVals);

    // ── With frames ──────────────────────────────────────────────────────

    /// <summary>Pushes a With object (both the frame stack and the
    /// interpreter's reachability list), after the reference checks.</summary>
    internal void WithPush(VbsFrame f, VbsVariant objVal, int line)
    {
        if (objVal.Type != VbVarType.Object)
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
                "Object required", line);
        var obj = objVal.AsObject() ??
            throw new VbsRuntimeException(VbsErrorNumbers.ObjectVariableNotSet,
                "Object variable not set", line);
        _ = obj;
        (f.WithStack ??= new List<VbsVariant>()).Add(objVal);
        _activeWithObjects.Add(objVal);
    }

    /// <summary>Pops one With frame.</summary>
    internal void WithPopOne(VbsFrame f)
    {
        f.WithStack!.RemoveAt(f.WithStack.Count - 1);
        _activeWithObjects.RemoveAt(_activeWithObjects.Count - 1);
    }

    /// <summary>Pops n With frames (static exits).</summary>
    internal void WithPopMany(VbsFrame f, int n)
    {
        while (n-- > 0 && f.WithStack is { Count: > 0 })
            WithPopOne(f);
    }

    /// <summary>The interpreter's live With-object list — the VM unwinds
    /// frame-pushed entries when a frame exits exceptionally.</summary>
    internal int ActiveWithCount => _activeWithObjects.Count;

    /// <summary>Snapshot boundary: a VM frame records this before running
    /// and pops back to it on unwind.</summary>
    internal int WithBoundary => _activeWithObjects.Count;

    internal void WithPopToBoundary(VbsFrame f, int boundary)
    {
        while (_activeWithObjects.Count > boundary && f.WithStack is { Count: > 0 })
            WithPopOne(f);
    }

    // ── construction ─────────────────────────────────────────────────────

    /// <summary>New ClassName (EvalNew's body).</summary>
    internal VbsVariant NewInstance(string className, int line)
    {
        if (_classes.TryGetValue(className, out var cls))
        {
            var instance = new VbsClassInstance(cls, this);
            instance.Construct(new VbsFrame { Me = instance });
            _liveInstances.Add(instance);
            return VbsVariant.Of(instance);
        }
        // Intrinsic construction: the sandboxed browser host denies
        // CreateObject("VBScript.RegExp"), so RegExp is exposed through New.
        if (className.Equals("RegExp", StringComparison.OrdinalIgnoreCase))
            return VbsVariant.Of(new VbsRegExpObject());
        throw new VbsRuntimeException(VbsErrorNumbers.ObjectRequired,
            $"Class is not defined: '{className}'", line);
    }

    /// <summary>CurrentWithObject for the VM.</summary>
    internal IVbsDispatchObject? WithObject(VbsFrame f) => CurrentWithObject(f);

    // ── Set-assignment reachability tracking (AssignReference) ──────────

    /// <summary>Real VBScript refcounts. This compares what was reachable
    /// before and after a Set, so it never touches temporaries that were
    /// not rooted. Unlike refcounting it also releases cycles. Shared by
    /// the AST walker and every VM Set-assignment op.</summary>
    internal void WithReferenceTracking(VbsFrame f, Action write)
    {
        if (!_liveInstances.Exists(i => i.HasPendingTerminate))
        {
            write();
            return;
        }

        var before = ReachableInstances(f);
        write();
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

    // ── reference-walker handoff (VM safety valves) ─────────────────────

    /// <summary>ExecStmt op: one AST statement on the shared frame.</summary>
    internal void ExecStatementOp(VbsStmt stmt, VbsFrame f) => ExecuteStatement(stmt, f);

    /// <summary>AstExpr op: one AST expression on the shared frame.</summary>
    internal VbsVariant EvalExprOp(VbsExpr expr, VbsFrame f) => EvalExpr(expr, f);

    // ── small VM accessors ──────────────────────────────────────────────

    /// <summary>On Error statement semantics (shared with the VM's OnErr).</summary>
    internal void SetErrorResumeNext(VbsFrame f, bool resumeNext)
    {
        f.ErrorResumeNext = resumeNext;
        if (!resumeNext) _err.Clear();
    }

    /// <summary>Option Explicit (shared with the VM).</summary>
    internal void SetOptionExplicit() => _optionExplicit = true;

    /// <summary>The terminal not-resolvable error for name(args) dispatch
    /// (fired before argument evaluation — reference order).</summary>
    internal void ThrowNameNotResolved(string name)
    {
        if (_optionExplicit)
            throw new VbsRuntimeException(VbsErrorNumbers.VariableNotDefined,
                $"Variable is not defined: '{name}'");
        throw new VbsRuntimeException(VbsErrorNumbers.TypeMismatch,
            $"Type mismatch: '{name}'");
    }
}
