using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

/// <summary>VBScript bytecode opcodes. One byte per op, fixed operand size
/// (see <see cref="VbsBytecode.OperandSize"/>) so the VM decodes without
/// variable parsing. Statement boundaries are explicit: every statement's
/// opcode range is covered by a <see cref="VbsHandlerRegion"/> of kind
/// Resume — the statement resume table for On Error Resume Next.</summary>
internal enum VbsOp : byte
{
    Nop = 0,
    // ── stack / constants ──────────────────────────────────────────────
    Ldc,            // u16 const            push constants[k]
    LdEmpty,
    LdNull,
    LdNothing,
    LdTrue,
    LdFalse,
    LdI16,          // i16                  push Integer
    Pop,
    Dup,

    // ── names ──────────────────────────────────────────────────────────
    LdLocal,        // u16 slot, u16 name   push local slot (fallback name)
    LdName,         // u16 name             push via full lookup chain
    StLocal,        // u16 slot, u16 name, u8 flags(bit0 isSet)
    StName,         // u16 name, u8 flags   (reserved)
    Spill,          // u16 cell             operand -> spill cell
    Load,           // u16 cell             spill cell -> operand

    // ── objects / members ──────────────────────────────────────────────
    LdMe,
    GetMember,      // u16 name             pop obj, push obj.name
    WithGet,        // u16 name             push innermostWith.name
    WithBegin,      //                      pop obj, push With frame
    WithEnd,        //                      pop With frame
    WithPop,        // u8 n                 pop n With frames
    New,            // u16 name             construct class / RegExp

    // ── call argument staging (arg stack) ──────────────────────────────
    ArgVal,         //                      pop value, push Cell(value)
    ArgCellLocal,   // u16 slot, u16 name, u8 paramIdx   bind cell (ByRef) or snapshot
    ArgCellExpr,    // u16 astNode, u8 paramIdx          reference BindArgCell
    InvokeGo,       //                      dispatch the InvokePrep record

    Invoke,         // u16 name, u8 argc, u8 flags, u16 slot   — InvokePrep probe
    InvokeMemberPrep,  //                   peek stacked obj: 424/91 before args
    InvokeMember,   // u16 name, u8 argc, u8 pad
    InvokeWithPrep, //                     With-object present before args
    InvokeWith,     // u16 name, u8 argc, u8 pad
    InvokeDefault,  // u8 argc              (reserved — default case uses AstExpr)

    // ── operators ──────────────────────────────────────────────────────
    Add, Sub, Mul, Div, IntDiv, Mod, Pow, Concat,
    Cmp,            // u8 op                =,<>,<,<=,>,>=
    IsOp, AndOp, OrOp, XorOp, EqvOp, ImpOp,
    Neg, Not,

    // ── statements ─────────────────────────────────────────────────────
    DimDecl,        // u16 slot, u16 name, u8 kind, u8 dims
    ConstDecl,      // u16 slot, u16 name   (value popped)
    ReDim,          // u16 name, u8 preserve, u8 dims
    EraseName,      // u16 name
    OnErr,          // u8 flag              1 = Resume Next, 0 = Goto 0
    OptExplicit,    //
    AssignMember,   // u16 name, u8 flags   pop value, pop obj
    AssignWith,     // u16 name, u8 flags   .name = v
    AssignIndexPrep,   // u16 slot, u16 name  probe cell before index eval
    AssignIndex,       // u16 name, u8 argc, u8 flags, u16 slot
    AssignIndexMPrep,  //                    probe stacked obj is an object
    AssignIndexM,      // u16 name, u8 argc, u8 flags, u8 pad, u8 pad
    AssignIndexWPrep,  //                    probe With object present
    AssignIndexW,      // u16 name, u8 argc, u8 flags, u8 pad, u8 pad

    // ── control flow ───────────────────────────────────────────────────
    Jmp,            // i32
    JmpTrue,        // i32   pop condition
    JmpFalse,       // i32   pop condition
    LoopBackedge,   // i32   head — tick, then jump
    ExitProc,       // u8 withPop
    ExitDo,         // i32 target, u8 withPop
    ExitFor,        // i32 target, u8 withPop

    // ── loops ──────────────────────────────────────────────────────────
    ForCtrl,        // u16 site             resolve control cell
    ForBind,        // u16 site             pop from,to,step and bind
    ForCmp,         // u16 site, i32 exit   loop head compare (ticks)
    ForStep,        // u16 site, i32 exit   increment / not-initialized 92
    ForEachInit,    // u16 site, i32 exit   pop collection, first element
    ForEachNext,    // u16 site, i32 exit   next element (ticks)

    // ── reference-walker handoff (safety valves) ───────────────────────
    ExecStmt,       // u16 stmtNode         run AST statement, shared frame
    AstExpr,        // u16 exprNode         push AST expression value

    Count
}

/// <summary>Operand byte size per opcode (fixed per op).</summary>
internal static class VbsBytecode
{
    public static int OperandSize(VbsOp op) => op switch
    {
        VbsOp.Ldc => 2,
        VbsOp.LdI16 => 2,
        VbsOp.LdLocal => 4,
        VbsOp.LdName => 2,
        VbsOp.StLocal => 5,
        VbsOp.StName => 3,
        VbsOp.Spill => 2,
        VbsOp.Load => 2,
        VbsOp.GetMember => 2,
        VbsOp.WithGet => 2,
        VbsOp.WithPop => 1,
        VbsOp.New => 2,
        VbsOp.ArgCellLocal => 5,
        VbsOp.ArgCellExpr => 3,
        VbsOp.Invoke => 6,
        VbsOp.InvokeMember => 4,
        VbsOp.InvokeWith => 4,
        VbsOp.InvokeDefault => 1,
        VbsOp.Cmp => 1,
        VbsOp.DimDecl => 6,
        VbsOp.ConstDecl => 4,
        VbsOp.ReDim => 4,
        VbsOp.EraseName => 2,
        VbsOp.OnErr => 1,
        VbsOp.AssignMember => 3,
        VbsOp.AssignWith => 3,
        VbsOp.AssignIndexPrep => 4,
        VbsOp.AssignIndex => 6,
        VbsOp.AssignIndexMPrep => 0,
        VbsOp.AssignIndexM => 6,
        VbsOp.AssignIndexWPrep => 0,
        VbsOp.AssignIndexW => 6,
        VbsOp.Jmp => 4,
        VbsOp.JmpTrue => 4,
        VbsOp.JmpFalse => 4,
        VbsOp.LoopBackedge => 4,
        VbsOp.ExitProc => 1,
        VbsOp.ExitDo => 5,
        VbsOp.ExitFor => 5,
        VbsOp.ForCtrl => 2,
        VbsOp.ForBind => 2,
        VbsOp.ForCmp => 6,
        VbsOp.ForStep => 6,
        VbsOp.ForEachInit => 6,
        VbsOp.ForEachNext => 6,
        VbsOp.ExecStmt => 2,
        VbsOp.AstExpr => 2,
        _ => 0,
    };
}

/// <summary>Handler region: one protected bytecode range. The VM/JIT
/// dispatcher finds the innermost region containing the faulting pc (for
/// the exception's kind) and jumps to Target.</summary>
internal sealed class VbsHandlerRegion
{
    public const byte KindResume = 0;    // statement under On Error Resume Next
    public const byte KindExitDo = 1;    // whole-loop range, Exit Do target
    public const byte KindExitFor = 2;   // whole-loop range, Exit For target
    public const byte KindExitProc = 3;  // whole procedure, Exit Sub/Function/Property

    public int Start, End, Target;
    public byte Kind;
    public int Line;   // statement line, attached to line-less runtime errors

    public bool Contains(int pc) => pc >= Start && pc < End;
}

/// <summary>Per-frame state for one For/ForEach site.</summary>
internal sealed class VbsLoopState
{
    public VbsCell? Control;
    public VbsVariant To, Step;
    public string Cmp = "<=";
    public bool Initialized;
    public IEnumerator<VbsVariant>? Enumerator;
}

/// <summary>Static config for one For/ForEach site (in VbsProcCode).</summary>
internal sealed class VbsLoopSiteInfo
{
    public string VarName = "";
    public int Slot = -1;
    public int Line;
    public int NextLine;   // For loops only
}

/// <summary>Compiled procedure (or global body). Immutable once built;
/// cached per VbsProcedure instance — which is per session, so compiled
/// code is never shared across documents.</summary>
internal sealed class VbsProcCode
{
    public string DebugName = "";
    public byte[] Code = Array.Empty<byte>();
    public object?[] Constants = Array.Empty<object?>();
    public VbsHandlerRegion[] Handlers = Array.Empty<VbsHandlerRegion>();
    public VbsLoopSiteInfo[] LoopSites = Array.Empty<VbsLoopSiteInfo>();
    public int MaxStack;
    public int MaxArgs;
    public int SpillCells;
    public VbsProcedure? Proc;    // null for the global body
    public VbsScript Script = null!;

    // ── JIT tier state (phase 3) ────────────────────────────────────────
    public long HotCount;         // calls + loop back-edges
    public VbsJitEntry? JitEntry;
    public bool JitTried;
    public string? JitRefusal;
}

/// <summary>Compilation refusal bookkeeping — a tier that silently never
/// runs looks like a slow tier.</summary>
internal static class VbsCompileStats
{
    internal static long StatCompiles;
    internal static long StatCompiled;
    internal static long StatRefused;
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Refusals =
        new(System.StringComparer.Ordinal);

    internal static void Reset()
    {
        System.Threading.Interlocked.Exchange(ref StatCompiles, 0);
        System.Threading.Interlocked.Exchange(ref StatCompiled, 0);
        System.Threading.Interlocked.Exchange(ref StatRefused, 0);
        Refusals.Clear();
    }

    internal static void RecordRefusal(string name, string reason) =>
        Refusals.AddOrUpdate($"{name}: {reason}", 1, (_, n) => n + 1);
}
