using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Retro96.Engine.Vbs;

/// <summary>
/// A resolved name→slot mapping for one procedure body (or a script's
/// global body). Slot indexes are a pure function of the AST, so a layout
/// can be cached per declaration node and shared by every interpreter that
/// runs the same script — the layout id stored in resolved name nodes and
/// in frames is stable for the lifetime of the AST.
///
/// Slots hold the SAME cell objects as the frame's name dictionary: the
/// dictionary stays authoritative for every dynamic path (Eval/Execute
/// name lookups, ByRef binding, the Class_Terminate reachability scan),
/// while statically resolved name expressions skip the case-insensitive
/// string hashing. A null slot means the declaration has not executed yet
/// (Dim is a runtime statement in VBScript) and every access falls back to
/// the full lookup chain, preserving all edge behaviours — including a
/// global shadowing an un-executed local Dim.
/// </summary>
public sealed class VbsSlotLayout
{
    /// <summary>Stable identity for the fast path's frame/node match.</summary>
    public readonly int Id;

    /// <summary>Declared name → slot index (case-insensitive).</summary>
    internal readonly Dictionary<string, int> SlotByName =
        new(StringComparer.OrdinalIgnoreCase);

    public int Count { get; private set; }

    internal VbsSlotLayout(int id) => Id = id;

    internal int Declare(string name)
    {
        if (SlotByName.TryGetValue(name, out int existing)) return existing;
        int slot = Count++;
        SlotByName[name] = slot;
        return slot;
    }

    public bool TryGetSlot(string name, out int slot)
    {
        slot = -1;
        if (Count == 0) return false;
        return SlotByName.TryGetValue(name, out slot);
    }
}

/// <summary>
/// Builds per-procedure/global slot layouts and pre-resolves
/// <see cref="VbsNameExpr"/> nodes to their slots. Layouts are cached per
/// declaration AST node (and per script for the global body) with a
/// <see cref="ConditionalWeakTable"/>, so resolving the same AST twice —
/// from any number of interpreters — yields the same layout object and id,
/// and the node mutations are idempotent.
/// </summary>
internal static class VbsSlotResolver
{
    private static int _nextId;
    private static readonly ConditionalWeakTable<object, VbsSlotLayout> Cache = new();

    public static VbsSlotLayout ForProcedure(VbsNode decl, string name, bool isFunction,
        IReadOnlyList<(string Name, bool ByVal)> parameters, IReadOnlyList<VbsStmt> body)
    {
        ArgumentNullException.ThrowIfNull(decl);
        return Cache.GetValue(decl, _ =>
        {
            var layout = NewLayout();
            foreach (var (pname, _) in parameters)
                layout.Declare(pname);
            if (isFunction)
                layout.Declare(name);   // implicit return variable
            CollectDeclarations(body, layout);
            ResolveNames(body, layout);
            return layout;
        });
    }

    public static VbsSlotLayout ForGlobal(VbsScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return Cache.GetValue(script, _ =>
        {
            var layout = NewLayout();
            CollectDeclarations(script.Body, layout);
            ResolveNames(script.Body, layout);
            return layout;
        });
    }

    private static VbsSlotLayout NewLayout() =>
        new(System.Threading.Interlocked.Increment(ref _nextId));

    // ── phase 1: collect declared names ──────────────────────────────────
    // Dim/Const/Public/Private may appear anywhere in a body (they are
    // procedure-scoped in VBScript and only take effect when executed), so
    // the collector recurses through all nested statement lists. Procedure
    // and class declarations are skipped: their bodies resolve under their
    // own layouts.

    private static void CollectDeclarations(IReadOnlyList<VbsStmt> body, VbsSlotLayout layout)
    {
        foreach (var stmt in body)
            CollectStmt(stmt, layout);
    }

    private static void CollectStmt(VbsStmt stmt, VbsSlotLayout layout)
    {
        switch (stmt)
        {
            case VbsDimStatement dim:
                foreach (var d in dim.Decls) layout.Declare(d.Name);
                break;
            case VbsConstStatement cst:
                foreach (var d in cst.Decls) layout.Declare(d.Name);
                break;
            case VbsModuleVarStatement mv:
                foreach (var d in mv.Decls) layout.Declare(d.Name);
                break;
            case VbsForStatement fors:
                layout.Declare(fors.Variable);
                CollectDeclarations(fors.Body, layout);
                break;
            case VbsForEachStatement fe:
                layout.Declare(fe.Variable);
                CollectDeclarations(fe.Body, layout);
                break;
            case VbsIfStatement ifs:
                foreach (var b in ifs.Branches) CollectDeclarations(b.Body, layout);
                if (ifs.ElseBody != null) CollectDeclarations(ifs.ElseBody, layout);
                break;
            case VbsSelectStatement sel:
                foreach (var c in sel.Cases) CollectDeclarations(c.Body, layout);
                if (sel.ElseBody != null) CollectDeclarations(sel.ElseBody, layout);
                break;
            case VbsDoLoopStatement dos:
                CollectDeclarations(dos.Body, layout);
                break;
            case VbsWhileStatement ws:
                CollectDeclarations(ws.Body, layout);
                break;
            case VbsWithStatement with:
                CollectDeclarations(with.Body, layout);
                break;
        }
    }

    // ── phase 2: resolve name nodes ──────────────────────────────────────

    private static void ResolveNames(IReadOnlyList<VbsStmt> body, VbsSlotLayout layout)
    {
        foreach (var stmt in body)
            ResolveStmt(stmt, layout);
    }

    private static void ResolveStmt(VbsStmt stmt, VbsSlotLayout layout)
    {
        switch (stmt)
        {
            case VbsDimStatement dim:
                foreach (var d in dim.Decls)
                    foreach (var b in d.Bounds) WalkExpr(b, layout);
                break;
            case VbsConstStatement cst:
                foreach (var d in cst.Decls) WalkExpr(d.Value, layout);
                break;
            case VbsModuleVarStatement mv:
                foreach (var d in mv.Decls)
                    foreach (var b in d.Bounds) WalkExpr(b, layout);
                break;
            case VbsReDimStatement rd:
                foreach (var d in rd.Decls)
                    foreach (var b in d.Bounds) WalkExpr(b, layout);
                break;
            case VbsAssignmentStatement a:
                WalkExpr(a.Target, layout);
                WalkExpr(a.Value, layout);
                break;
            case VbsCallStatement c:
                WalkExpr(c.Call, layout);
                break;
            case VbsIfStatement ifs:
                foreach (var b in ifs.Branches)
                {
                    WalkExpr(b.Condition, layout);
                    ResolveNames(b.Body, layout);
                }
                if (ifs.ElseBody != null) ResolveNames(ifs.ElseBody, layout);
                break;
            case VbsSelectStatement sel:
                WalkExpr(sel.Subject, layout);
                foreach (var c in sel.Cases)
                {
                    foreach (var item in c.Items)
                    {
                        WalkExpr(item.Value, layout);
                        if (item.ToHigh != null) WalkExpr(item.ToHigh, layout);
                    }
                    ResolveNames(c.Body, layout);
                }
                if (sel.ElseBody != null) ResolveNames(sel.ElseBody, layout);
                break;
            case VbsForStatement fors:
                WalkExpr(fors.From, layout);
                WalkExpr(fors.To, layout);
                if (fors.Step != null) WalkExpr(fors.Step, layout);
                ResolveNames(fors.Body, layout);
                break;
            case VbsForEachStatement fe:
                WalkExpr(fe.Collection, layout);
                ResolveNames(fe.Body, layout);
                break;
            case VbsDoLoopStatement dos:
                if (dos.Top != null) WalkExpr(dos.Top.Condition, layout);
                if (dos.Bottom != null) WalkExpr(dos.Bottom.Condition, layout);
                ResolveNames(dos.Body, layout);
                break;
            case VbsWhileStatement ws:
                WalkExpr(ws.Condition, layout);
                ResolveNames(ws.Body, layout);
                break;
            case VbsWithStatement with:
                WalkExpr(with.Object, layout);
                ResolveNames(with.Body, layout);
                break;
            case VbsEraseStatement:
            case VbsOnErrorStatement:
            case VbsOptionExplicitStatement:
            case VbsNopStatement:
            case VbsSubStatement:
            case VbsClassStatement:
            default:
                break;
        }
    }

    private static void WalkExpr(VbsExpr? e, VbsSlotLayout layout)
    {
        switch (e)
        {
            case null:
                return;
            case VbsNameExpr n:
                if (layout.TryGetSlot(n.Name, out int slot))
                {
                    n.ResolvedSlot = slot;
                    n.ResolvedLayoutId = layout.Id;
                }
                return;
            case VbsParenExpr p:
                WalkExpr(p.Inner, layout);
                return;
            case VbsMemberExpr m:
                WalkExpr(m.Object, layout);
                return;
            case VbsInvokeExpr inv:
                WalkExpr(inv.Target, layout);
                foreach (var a in inv.Args) WalkExpr(a, layout);
                return;
            case VbsUnaryExpr u:
                WalkExpr(u.Operand, layout);
                return;
            case VbsBinaryExpr b:
                WalkExpr(b.Left, layout);
                WalkExpr(b.Right, layout);
                return;
            case VbsWithMemberExpr:
            case VbsLiteralExpr:
            case VbsMeExpr:
            case VbsNewExpr:
            default:
                return;
        }
    }
}
