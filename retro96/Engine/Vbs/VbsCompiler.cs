using System;
using System.Collections.Generic;

namespace Retro96.Engine.Vbs;

/// <summary>Thrown when a procedure cannot be compiled; the procedure
/// stays on the interpreter tier and the refusal is counted and logged.</summary>
internal sealed class VbsCompileRefusalException : Exception
{
    public VbsCompileRefusalException(string reason) : base(reason) { }
}

/// <summary>
/// Compiles one procedure (or a script's global body) to VbsProcCode.
/// The compilation is a 1:1 lowering of the reference interpreter:
///
///  • every statement's opcode range is covered by a Resume handler region
///    targeting the next sibling statement — the statement resume table
///    for On Error Resume Next (one dispatcher, no per-statement IL try);
///  • If/ElseIf conditions and For headers get nested regions reproducing
///    the verified resume-INTO-the-branch semantics;
///  • name invokes get an InvokePrep probe so argument evaluation happens
///    exactly when the interpreter's dispatch chain would evaluate them
///    (the not-resolvable terminal errors fire before any argument side
///    effects, byte for byte like the reference);
///  • every complex operation calls the same interpreter helper the AST
///    walker uses, so coercion rules exist exactly once.
///
/// Refusals (never retried, counted and logged): procedures containing
/// Eval / Execute / ExecuteGlobal call sites (they read locals by name and
/// can declare global procedures/classes), and bodies over the size cap.
/// Unknown node kinds lower to ExecStmt / AstExpr handoff ops running the
/// reference walker on the same shared frame — correct, just slow.
/// </summary>
internal static class VbsCompiler
{
    internal const int MaxCompilableCodeBytes = 32 * 1024;

    private static readonly HashSet<string> DynamicCodeBuiltins = new(StringComparer.OrdinalIgnoreCase)
    { "Eval", "Execute", "ExecuteGlobal" };

    public static VbsProcCode CompileProcedure(VbsProcedure proc)
    {
        var c = new Compiler(proc.Name, proc, proc.Layout, null);
        c.CompileStatementList(proc.Body);
        return c.Finish();
    }

    public static VbsProcCode CompileGlobal(VbsScript script)
    {
        var layout = VbsSlotResolver.ForGlobal(script);
        var c = new Compiler("@global", null, layout, script);
        c.CompileStatementList(script.Body);
        return c.Finish();
    }

    // ─────────────────────────────────────────────────────────────────────

    private sealed class Compiler
    {
        private readonly string _name;
        private readonly VbsProcedure? _proc;
        private readonly VbsSlotLayout? _layout;
        private readonly VbsScript? _script;
        private readonly List<byte> _code = new(256);
        private readonly List<object?> _consts = new(32);
        private readonly List<VbsHandlerRegion> _handlers = new();
        private readonly List<VbsLoopSiteInfo> _loopSites = new();
        private int _spillCells;
        private int _stack;
        private int _maxStack;
        private int _maxArgs;
        private int _argDepth;
        private int _withDepth;

        // loop context stack: kind, pending exit patches, with-depth at entry
        private readonly List<(VbsExitKind Kind, List<int> ExitPatches, int WithDepth)> _loops = new();

        internal Compiler(string name, VbsProcedure? proc, VbsSlotLayout? layout, VbsScript? script)
        {
            _name = name;
            _proc = proc;
            _layout = layout;
            _script = script;
        }

        internal VbsProcCode Finish()
        {
            var code = _code.ToArray();
            if (code.Length > MaxCompilableCodeBytes)
                throw new VbsCompileRefusalException(
                    $"body too large ({code.Length} bytes > {MaxCompilableCodeBytes})");
            if (_loopSites.Count > 1024)
                throw new VbsCompileRefusalException("too many loop sites");
            return new VbsProcCode
            {
                DebugName = _name,
                Code = code,
                Constants = _consts.ToArray(),
                Handlers = _handlers.ToArray(),
                LoopSites = _loopSites.ToArray(),
                MaxStack = _maxStack,
                MaxArgs = _maxArgs,
                SpillCells = _spillCells,
                Proc = _proc,
                Script = _script!,
            };
        }

        // ── emit primitives ──────────────────────────────────────────────

        private int Pc => _code.Count;

        private void Op(VbsOp op) => _code.Add((byte)op);

        private void Op1(VbsOp op, byte a)
        {
            _code.Add((byte)op);
            _code.Add(a);
        }

        private void Op2(VbsOp op, ushort a)
        {
            _code.Add((byte)op);
            _code.Add((byte)(a & 0xFF));
            _code.Add((byte)(a >> 8));
        }

        private void OpI32(VbsOp op, int v)
        {
            _code.Add((byte)op);
            _code.Add((byte)(v & 0xFF));
            _code.Add((byte)((v >> 8) & 0xFF));
            _code.Add((byte)((v >> 16) & 0xFF));
            _code.Add((byte)((v >> 24) & 0xFF));
        }

        private void OpI16(short v)
        {
            _code.Add((byte)VbsOp.LdI16);
            _code.Add((byte)(v & 0xFF));
            _code.Add((byte)((v >> 8) & 0xFF));
        }

        /// <summary>u16 + u16 operand block.</summary>
        private void Op2x2(VbsOp op, ushort a, ushort b)
        {
            _code.Add((byte)op);
            _code.Add((byte)(a & 0xFF));
            _code.Add((byte)(a >> 8));
            _code.Add((byte)(b & 0xFF));
            _code.Add((byte)(b >> 8));
        }

        private void PatchI32(int at, int target)
        {
            _code[at] = (byte)(target & 0xFF);
            _code[at + 1] = (byte)((target >> 8) & 0xFF);
            _code[at + 2] = (byte)((target >> 16) & 0xFF);
            _code[at + 3] = (byte)((target >> 24) & 0xFF);
        }

        private int Const(object? value)
        {
            _consts.Add(value);
            return _consts.Count - 1;
        }

        private int ConstName(string name) => Const(name);

        private int SlotIndex(string name) =>
            _layout != null && _layout.TryGetSlot(name, out int slot) ? slot : -1;

        private static ushort SlotOperand(int slot) => (ushort)(slot < 0 ? 0xFFFF : slot);

        private void Push(int n = 1)
        {
            _stack += n;
            if (_stack > _maxStack) _maxStack = _stack;
        }

        private void Pop(int n = 1) => _stack -= n;

        private void AddRegion(int start, int end, int target, byte kind, int line = 0) =>
            _handlers.Add(new VbsHandlerRegion
            {
                Start = start,
                End = end,
                Target = target,
                Kind = kind,
                Line = line,
            });

        /// <summary>Emits a 4-byte-operand jump; returns the patch position
        /// (the operand's first byte). JmpTrue/JmpFalse/LoopBackedge pop.</summary>
        private int Jump(VbsOp op, bool pops = true)
        {
            int at = Pc;
            OpI32(op, 0);
            if (pops) Pop();
            return at + 1;
        }

        private void Patch(int operandAt) => PatchI32(operandAt, Pc);

        // ── statements ───────────────────────────────────────────────────

        internal void CompileStatementList(IReadOnlyList<VbsStmt> list)
        {
            foreach (var stmt in list)
            {
                if (stmt is VbsSubStatement or VbsClassStatement) continue;   // hoisted
                int start = Pc;
                CompileStmt(stmt);
                int end = Pc;
                if (end > start)
                    AddRegion(start, end, end, VbsHandlerRegion.KindResume, stmt.Line);
            }
        }

        private void CompileStmt(VbsStmt stmt)
        {
            switch (stmt)
            {
                case VbsDimStatement dim:
                    foreach (var d in dim.Decls) CompileDimDecl(d);
                    break;
                case VbsModuleVarStatement mv:
                    foreach (var d in mv.Decls) CompileDimDecl(d);
                    break;
                case VbsConstStatement cst:
                    foreach (var d in cst.Decls)
                    {
                        CompileExpr(d.Value);
                        Op2x2(VbsOp.ConstDecl, SlotOperand(SlotIndex(d.Name)),
                            (ushort)ConstName(d.Name));
                        Pop();
                    }
                    break;
                case VbsReDimStatement rd:
                    foreach (var d in rd.Decls)
                    {
                        foreach (var b in d.Bounds) CompileExpr(b);
                        _code.Add((byte)VbsOp.ReDim);
                        int nameIdx = ConstName(d.Name);
                        _code.Add((byte)(nameIdx & 0xFF));
                        _code.Add((byte)(nameIdx >> 8));
                        _code.Add((byte)(rd.Preserve ? 1 : 0));
                        _code.Add((byte)d.Bounds.Count);
                        Pop(d.Bounds.Count);
                    }
                    break;
                case VbsEraseStatement er:
                    foreach (string n in er.Names)
                        Op2(VbsOp.EraseName, (ushort)ConstName(n));
                    break;
                case VbsAssignmentStatement a:
                    CompileAssignment(a);
                    break;
                case VbsCallStatement call:
                    if (call.Call is VbsInvokeExpr inv)
                    {
                        CompileInvoke(inv, byrefAllowed: !call.ForceByVal);
                        Op(VbsOp.Pop);
                        Pop();
                    }
                    else
                    {
                        Op2(VbsOp.ExecStmt, (ushort)Const(stmt));
                    }
                    break;
                case VbsIfStatement ifs:
                    CompileIf(ifs);
                    break;
                case VbsSelectStatement sel:
                    CompileSelect(sel);
                    break;
                case VbsForStatement fors:
                    CompileFor(fors);
                    break;
                case VbsForEachStatement fe:
                    CompileForEach(fe);
                    break;
                case VbsDoLoopStatement dos:
                    CompileDo(dos);
                    break;
                case VbsWhileStatement ws:
                    CompileWhile(ws);
                    break;
                case VbsExitStatement exit:
                    CompileExit(exit);
                    break;
                case VbsOnErrorStatement oe:
                    Op1(VbsOp.OnErr, (byte)(oe.ResumeNext ? 1 : 0));
                    break;
                case VbsOptionExplicitStatement:
                    Op(VbsOp.OptExplicit);
                    break;
                case VbsWithStatement with:
                    CompileWith(with);
                    break;
                case VbsNopStatement:
                    Op(VbsOp.Nop);
                    break;
                default:
                    Op2(VbsOp.ExecStmt, (ushort)Const(stmt));
                    break;
            }
        }

        private void CompileDimDecl(VbsDimDecl d)
        {
            // kind: 0 scalar, 1 dynamic array, 2 fixed array (dims bounds)
            byte kind = (byte)(!d.IsArray ? 0 : d.Bounds.Count == 0 ? 1 : 2);
            if (kind == 2)
                foreach (var b in d.Bounds) CompileExpr(b);
            _code.Add((byte)VbsOp.DimDecl);
            ushort s = SlotOperand(SlotIndex(d.Name));
            _code.Add((byte)(s & 0xFF));
            _code.Add((byte)(s >> 8));
            int nameIdx = ConstName(d.Name);
            _code.Add((byte)(nameIdx & 0xFF));
            _code.Add((byte)(nameIdx >> 8));
            _code.Add(kind);
            _code.Add((byte)d.Bounds.Count);
            if (kind == 2) Pop(d.Bounds.Count);
        }

        private void CompileAssignment(VbsAssignmentStatement a)
        {
            switch (a.Target)
            {
                case VbsNameExpr n:
                    CompileExpr(a.Value);
                    // StLocal: u16 slot, u16 name, u8 flags(bit0 isSet)
                    _code.Add((byte)VbsOp.StLocal);
                    ushort s = SlotOperand(SlotIndex(n.Name));
                    _code.Add((byte)(s & 0xFF));
                    _code.Add((byte)(s >> 8));
                    int nameIdx = ConstName(n.Name);
                    _code.Add((byte)(nameIdx & 0xFF));
                    _code.Add((byte)(nameIdx >> 8));
                    _code.Add((byte)(a.IsSet ? 1 : 0));
                    Pop();
                    break;

                case VbsMemberExpr m:
                    CompileExpr(a.Value);
                    CompileExpr(m.Object);
                    // AssignMember: u16 name, u8 flags
                    _code.Add((byte)VbsOp.AssignMember);
                    int mIdx = ConstName(m.Member);
                    _code.Add((byte)(mIdx & 0xFF));
                    _code.Add((byte)(mIdx >> 8));
                    _code.Add((byte)(a.IsSet ? 1 : 0));
                    Pop(2);
                    break;

                case VbsWithMemberExpr wm:
                    CompileExpr(a.Value);
                    OpMemberFlags(VbsOp.AssignWith, wm.Member, a.IsSet);
                    Pop();
                    break;

                case VbsInvokeExpr inv when inv.Target is VbsMemberExpr m2:
                    CompileExpr(a.Value);
                    CompileExpr(m2.Object);
                    // probe BEFORE the index expressions (reference order)
                    Op(VbsOp.AssignIndexMPrep);
                    foreach (var arg in inv.Args) CompileExpr(arg);
                    OpAssignIndex(VbsOp.AssignIndexM, m2.Member, inv.Args.Count, a.IsSet);
                    Pop(2 + inv.Args.Count);
                    break;

                case VbsInvokeExpr inv when inv.Target is VbsWithMemberExpr wm2:
                    CompileExpr(a.Value);
                    Op(VbsOp.AssignIndexWPrep);
                    foreach (var arg in inv.Args) CompileExpr(arg);
                    OpAssignIndex(VbsOp.AssignIndexW, wm2.Member, inv.Args.Count, a.IsSet);
                    Pop(1 + inv.Args.Count);
                    break;

                case VbsInvokeExpr inv when inv.Target is VbsNameExpr n2:
                    CompileExpr(a.Value);
                    Op2x2(VbsOp.AssignIndexPrep, SlotOperand(SlotIndex(n2.Name)),
                        (ushort)ConstName(n2.Name));
                    foreach (var arg in inv.Args) CompileExpr(arg);
                    OpAssignIndex(VbsOp.AssignIndex, n2.Name, inv.Args.Count, a.IsSet,
                        SlotIndex(n2.Name));
                    Pop(1 + inv.Args.Count);
                    break;

                default:
                    Op2(VbsOp.ExecStmt, (ushort)Const(a));
                    break;
            }
        }

        private void OpMemberFlags(VbsOp op, string member, bool isSet)
        {
            _code.Add((byte)op);
            int idx = ConstName(member);
            _code.Add((byte)(idx & 0xFF));
            _code.Add((byte)(idx >> 8));
            _code.Add((byte)(isSet ? 1 : 0));
        }

        private void OpAssignIndex(VbsOp op, string name, int argc, bool isSet, int slot = -1)
        {
            // u16 name, u8 argc, u8 flags, u16 slot (6-byte operand)
            _code.Add((byte)op);
            int idx = ConstName(name);
            _code.Add((byte)(idx & 0xFF));
            _code.Add((byte)(idx >> 8));
            _code.Add((byte)argc);
            _code.Add((byte)(isSet ? 1 : 0));
            ushort s = (ushort)(slot < 0 ? 0xFFFF : slot);
            _code.Add((byte)(s & 0xFF));
            _code.Add((byte)(s >> 8));
        }

        private void CompileIf(VbsIfStatement stmt)
        {
            var endJumps = new List<int>();
            for (int i = 0; i < stmt.Branches.Count; i++)
            {
                var branch = stmt.Branches[i];
                int condStart = Pc;
                CompileExpr(branch.Condition);
                int condEnd = Pc;
                int jf = Jump(VbsOp.JmpFalse);
                int bodyStart = Pc;
                // A suppressed error in the condition counts as MET: the
                // condition's opcode range resumes at the branch body. The
                // range must include the JmpFalse itself — the bool
                // conversion lives in its IsConditionTrue (e.g. error 13 on
                // a non-numeric string), and a fault there must resume into
                // the body exactly like a fault in the condition's ops.
                AddRegion(condStart, Pc, bodyStart, VbsHandlerRegion.KindResume,
                    stmt.Line);
                CompileStatementList(branch.Body);
                if (i < stmt.Branches.Count - 1 || stmt.ElseBody != null)
                {
                    int at = Pc;
                    OpI32(VbsOp.Jmp, 0);
                    endJumps.Add(at + 1);
                }
                Patch(jf);
            }
            if (stmt.ElseBody != null)
                CompileStatementList(stmt.ElseBody);
            foreach (int j in endJumps)
                Patch(j);
        }

        private void CompileSelect(VbsSelectStatement stmt)
        {
            int subj = _spillCells++;
            CompileExpr(stmt.Subject);
            Op2(VbsOp.Spill, (ushort)subj);
            Pop();

            var endJumps = new List<int>();
            foreach (var c in stmt.Cases)
            {
                var itemJumps = new List<int>();
                bool literalSubject = VbsAst.IsLiteral(stmt.Subject);
                foreach (var item in c.Items)
                {
                    int j;
                    if (item.IsOperator != null)
                    {
                        Op2(VbsOp.Load, (ushort)subj); Push();
                        CompileExpr(item.Value);
                        EmitCmp(item.IsOperator, VbsAst.LiteralFlags(literalSubject, item.Value));
                        j = Jump(VbsOp.JmpTrue);
                    }
                    else if (item.ToHigh != null)
                    {
                        Op2(VbsOp.Load, (ushort)subj); Push();
                        CompileExpr(item.Value);
                        EmitCmp(">=", VbsAst.LiteralFlags(literalSubject, item.Value));
                        Op2(VbsOp.Load, (ushort)subj); Push();
                        CompileExpr(item.ToHigh);
                        EmitCmp("<=", VbsAst.LiteralFlags(literalSubject, item.ToHigh));
                        Op(VbsOp.AndOp); Pop();
                        j = Jump(VbsOp.JmpTrue);
                    }
                    else
                    {
                        Op2(VbsOp.Load, (ushort)subj); Push();
                        CompileExpr(item.Value);
                        EmitCmp("=", VbsAst.LiteralFlags(literalSubject, item.Value));
                        j = Jump(VbsOp.JmpTrue);
                    }
                    itemJumps.Add(j);
                }
                int toNext = Pc;
                OpI32(VbsOp.Jmp, 0);
                int bodyStart = Pc;
                foreach (int j in itemJumps) PatchI32(j, bodyStart);
                CompileStatementList(c.Body);
                int endJump = Pc;
                OpI32(VbsOp.Jmp, 0);
                endJumps.Add(endJump + 1);
                PatchI32(toNext + 1, Pc);
            }
            if (stmt.ElseBody != null)
                CompileStatementList(stmt.ElseBody);
            foreach (int j in endJumps)
                Patch(j);
        }

        private static readonly Dictionary<string, byte> CmpOpcodes = new(StringComparer.Ordinal)
        { ["="] = 0, ["<>"] = 1, ["<"] = 2, ["<="] = 3, [">"] = 4, [">="] = 5 };

        // operand byte: low 3 bits = operator, upper bits = literal flags
        private void EmitCmp(string op, int literals)
        {
            Op1(VbsOp.Cmp, (byte)(CmpOpcodes[op] | literals << 3));
            Pop();
        }

        private void CompileFor(VbsForStatement stmt)
        {
            int site = _loopSites.Count;
            _loopSites.Add(new VbsLoopSiteInfo
            {
                VarName = stmt.Variable,
                Slot = SlotIndex(stmt.Variable),
                Line = stmt.Line,
                NextLine = stmt.NextLine,
            });

            // Control-cell resolution OUTSIDE the header region: an
            // Option-Explicit failure here skips the whole statement, like
            // the reference interpreter's ResolveCellForWrite-before-try.
            Op2(VbsOp.ForCtrl, (ushort)site);

            var exitPatches = new List<int>();
            _loops.Add((VbsExitKind.For, exitPatches, _withDepth));

            int headerStart = Pc;
            CompileExpr(stmt.From);
            CompileExpr(stmt.To);
            if (stmt.Step != null) CompileExpr(stmt.Step);
            else { OpI16(1); Push(); }
            Op2(VbsOp.ForBind, (ushort)site);
            Pop(3);

            int loopHead = Pc;
            int cmpExit = JumpAtPlaceholder(VbsOp.ForCmp, (ushort)site);   // site + i32 exit
            int bodyStart = Pc;

            // Header region: a suppressed error resumes INTO the body once
            // (verified against real VBScript — see VbsResumeNextTests).
            AddRegion(headerStart, loopHead, bodyStart, VbsHandlerRegion.KindResume,
                stmt.Line);

            CompileStatementList(stmt.Body);

            // ForStep site, exit
            int stepAt = Pc;
            _code.Add((byte)VbsOp.ForStep);
            _code.Add((byte)(site & 0xFF));
            _code.Add((byte)(site >> 8));
            _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);   // exit i32
            int backEdge = Pc;
            OpI32(VbsOp.Jmp, 0);
            PatchI32(backEdge + 1, loopHead);

            int exitPc = Pc;
            PatchI32(cmpExit, exitPc);
            PatchI32(stepAt + 3, exitPc);
            foreach (int p in exitPatches) PatchI32(p, exitPc);
            _loops.RemoveAt(_loops.Count - 1);

            // Exit For region: the whole loop body range targets exitPc
            AddRegion(bodyStart, exitPc, exitPc, VbsHandlerRegion.KindExitFor);
        }

        /// <summary>Emits an op with u16 site + i32 exit placeholder;
        /// returns the i32 operand position.</summary>
        private int JumpAtPlaceholder(VbsOp op, ushort site)
        {
            _code.Add((byte)op);
            _code.Add((byte)(site & 0xFF));
            _code.Add((byte)(site >> 8));
            int at = Pc;
            _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);
            return at;
        }

        private void CompileForEach(VbsForEachStatement stmt)
        {
            int site = _loopSites.Count;
            _loopSites.Add(new VbsLoopSiteInfo
            {
                VarName = stmt.Variable,
                Slot = SlotIndex(stmt.Variable),
                Line = stmt.Line,
            });

            var exitPatches = new List<int>();
            _loops.Add((VbsExitKind.For, exitPatches, _withDepth));

            CompileExpr(stmt.Collection);
            int initExit = JumpAtPlaceholder(VbsOp.ForEachInit, (ushort)site);
            Pop();

            int bodyStart = Pc;
            int bodyRegionStart = Pc;
            CompileStatementList(stmt.Body);

            int nextExit = JumpAtPlaceholder(VbsOp.ForEachNext, (ushort)site);
            int backEdge = Pc;
            OpI32(VbsOp.Jmp, 0);
            PatchI32(backEdge + 1, bodyStart);

            int exitPc = Pc;
            PatchI32(initExit, exitPc);
            PatchI32(nextExit, exitPc);
            foreach (int p in exitPatches) PatchI32(p, exitPc);
            _loops.RemoveAt(_loops.Count - 1);
            AddRegion(bodyRegionStart, exitPc, exitPc, VbsHandlerRegion.KindExitFor);
        }

        private void CompileDo(VbsDoLoopStatement stmt)
        {
            var exitPatches = new List<int>();
            _loops.Add((VbsExitKind.Do, exitPatches, _withDepth));

            int head = Pc;
            if (stmt.Top != null)
            {
                CompileExpr(stmt.Top.Condition);
                // Do While c: exit when !c; Do Until c: exit when c
                int j = Jump(stmt.Top.Until ? VbsOp.JmpTrue : VbsOp.JmpFalse);
                exitPatches.Add(j);
            }

            CompileStatementList(stmt.Body);

            if (stmt.Bottom != null)
            {
                CompileExpr(stmt.Bottom.Condition);
                // Loop While c: exit when !c; Loop Until c: exit when c
                int j = Jump(stmt.Bottom.Until ? VbsOp.JmpTrue : VbsOp.JmpFalse);
                exitPatches.Add(j);
            }

            int backEdge = Pc;
            OpI32(VbsOp.LoopBackedge, 0);
            PatchI32(backEdge + 1, head);

            int exitPc = Pc;
            foreach (int p in exitPatches) PatchI32(p, exitPc);
            _loops.RemoveAt(_loops.Count - 1);
            AddRegion(head, exitPc, exitPc, VbsHandlerRegion.KindExitDo);
        }

        private void CompileWhile(VbsWhileStatement stmt)
        {
            // No Exit form targets While/Wend (parser-enforced), so no loop
            // context is registered here — an Exit Do inside the body must
            // find the enclosing DO's context.
            var exitPatches = new List<int>();

            int head = Pc;
            CompileExpr(stmt.Condition);
            int jf = Jump(VbsOp.JmpFalse);
            CompileStatementList(stmt.Body);
            int backEdge = Pc;
            OpI32(VbsOp.LoopBackedge, 0);
            PatchI32(backEdge + 1, head);

            int exitPc = Pc;
            PatchI32(jf, exitPc);
            foreach (int p in exitPatches) PatchI32(p, exitPc);
        }

        private void CompileExit(VbsExitStatement stmt)
        {
            switch (stmt.Kind)
            {
                case VbsExitKind.Sub:
                case VbsExitKind.Function:
                case VbsExitKind.Property:
                    Op1(VbsOp.ExitProc, (byte)_withDepth);
                    break;
                case VbsExitKind.Do:
                case VbsExitKind.For:
                {
                    var ctx = FindLoop(stmt.Kind);
                    if (ctx == null)
                    {
                        Op2(VbsOp.ExecStmt, (ushort)Const(stmt));
                        return;
                    }
                    int withPop = _withDepth - ctx.Value.Item3;
                    int at = Pc;
                    _code.Add((byte)(stmt.Kind == VbsExitKind.Do ? VbsOp.ExitDo : VbsOp.ExitFor));
                    _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);   // target i32
                    _code.Add((byte)withPop);
                    ctx.Value.Item2.Add(at + 1);
                    break;
                }
            }
        }

        private (VbsExitKind, List<int>, int)? FindLoop(VbsExitKind kind)
        {
            for (int i = _loops.Count - 1; i >= 0; i--)
                if (_loops[i].Kind == kind)
                    return _loops[i];
            return null;
        }

        private void CompileWith(VbsWithStatement stmt)
        {
            CompileExpr(stmt.Object);
            Op(VbsOp.WithBegin);
            Pop();
            _withDepth++;
            CompileStatementList(stmt.Body);
            Op(VbsOp.WithEnd);
            _withDepth--;
        }

        // ── expressions ──────────────────────────────────────────────────

        private void CompileExpr(VbsExpr e)
        {
            switch (e)
            {
                case VbsLiteralExpr lit:
                    CompileLiteral(lit.Value);
                    break;
                case VbsParenExpr par:
                    CompileExpr(par.Inner);
                    break;
                case VbsNameExpr n:
                {
                    int slot = SlotIndex(n.Name);
                    if (slot >= 0)
                        Op2x2(VbsOp.LdLocal, (ushort)slot, (ushort)ConstName(n.Name));
                    else
                        Op2(VbsOp.LdName, (ushort)ConstName(n.Name));
                    Push();
                    break;
                }
                case VbsMemberExpr m:
                    CompileExpr(m.Object);
                    Op2(VbsOp.GetMember, (ushort)ConstName(m.Member));
                    break;
                case VbsWithMemberExpr wm:
                    Op2(VbsOp.WithGet, (ushort)ConstName(wm.Member));
                    Push();
                    break;
                case VbsInvokeExpr inv:
                    CompileInvoke(inv, byrefAllowed: true);
                    break;
                case VbsMeExpr:
                    Op(VbsOp.LdMe);
                    Push();
                    break;
                case VbsNewExpr ne:
                    Op2(VbsOp.New, (ushort)ConstName(ne.ClassName));
                    Push();
                    break;
                case VbsUnaryExpr u:
                    CompileExpr(u.Operand);
                    Op(u.Operator == "-" ? VbsOp.Neg : VbsOp.Not);
                    break;
                case VbsBinaryExpr b:
                    CompileBinary(b);
                    break;
                default:
                    // Safety valve: evaluate via the reference walker.
                    Op2(VbsOp.AstExpr, (ushort)Const(e));
                    Push();
                    break;
            }
        }

        private void CompileLiteral(VbsVariant v)
        {
            switch (v.Type)
            {
                case VbVarType.Empty: Op(VbsOp.LdEmpty); break;
                case VbVarType.Null: Op(VbsOp.LdNull); break;
                case VbVarType.Boolean:
                    Op(v.AsBoolean() ? VbsOp.LdTrue : VbsOp.LdFalse);
                    break;
                case VbVarType.Integer:
                    OpI16(v.AsInt16());
                    break;
                default:
                    Op2(VbsOp.Ldc, (ushort)Const(v));
                    break;
            }
            Push();
        }

        private void CompileBinary(VbsBinaryExpr b)
        {
            CompileExpr(b.Left);
            CompileExpr(b.Right);
            if (CmpOpcodes.TryGetValue(b.Operator, out byte cmpOp))
            {
                Op1(VbsOp.Cmp, (byte)(cmpOp | VbsAst.LiteralFlags(VbsAst.IsLiteral(b.Left), b.Right) << 3));
            }
            else
            {
                VbsOp op = b.Operator switch
                {
                    "+" => VbsOp.Add,
                    "-" => VbsOp.Sub,
                    "*" => VbsOp.Mul,
                    "/" => VbsOp.Div,
                    "\\" => VbsOp.IntDiv,
                    "Mod" => VbsOp.Mod,
                    "^" => VbsOp.Pow,
                    "&" => VbsOp.Concat,
                    "Is" => VbsOp.IsOp,
                    "And" => VbsOp.AndOp,
                    "Or" => VbsOp.OrOp,
                    "Xor" => VbsOp.XorOp,
                    "Eqv" => VbsOp.EqvOp,
                    "Imp" => VbsOp.ImpOp,
                    _ => throw new VbsCompileRefusalException($"unknown operator '{b.Operator}'"),
                };
                Op(op);
            }
            Pop();
        }

        /// <summary>Compiles name(args) / obj.m(args) / .m(args) / t(args).
        /// Name invokes get the InvokePrep probe (argument evaluation only
        /// when the interpreter's dispatch chain would evaluate them); the
        /// other forms evaluate object then args unconditionally.</summary>
        private void CompileInvoke(VbsInvokeExpr inv, bool byrefAllowed)
        {
            switch (inv.Target)
            {
                case VbsNameExpr n:
                {
                    if (DynamicCodeBuiltins.Contains(n.Name))
                        throw new VbsCompileRefusalException(
                            $"calls {n.Name}() — dynamic-code builtins are refused");
                    // Invoke (prep): u16 name, u8 argc, u8 flags, u16 slot
                    int slot = SlotIndex(n.Name);
                    _code.Add((byte)VbsOp.Invoke);
                    int nameIdx = ConstName(n.Name);
                    _code.Add((byte)(nameIdx & 0xFF));
                    _code.Add((byte)(nameIdx >> 8));
                    _code.Add((byte)inv.Args.Count);
                    byte flags = (byte)(byrefAllowed ? 1 : 0);
                    if (slot >= 0) flags |= 2;
                    _code.Add(flags);
                    ushort slotOp = SlotOperand(slot);
                    _code.Add((byte)(slotOp & 0xFF));
                    _code.Add((byte)(slotOp >> 8));
                    CompileArgStaging(inv.Args, byrefAllowed);
                    Op(VbsOp.InvokeGo);
                    Push();
                    _argDepth -= inv.Args.Count;
                    break;
                }
                case VbsMemberExpr m:
                    CompileExpr(m.Object);
                    Op(VbsOp.InvokeMemberPrep);   // 424/91 before the arguments
                    CompileArgStaging(inv.Args, byrefAllowed);
                    // InvokeMember: u16 name, u8 argc, u8 pad
                    _code.Add((byte)VbsOp.InvokeMember);
                    int mIdx = ConstName(m.Member);
                    _code.Add((byte)(mIdx & 0xFF));
                    _code.Add((byte)(mIdx >> 8));
                    _code.Add((byte)inv.Args.Count);
                    _code.Add(0);
                    Pop(1);          // object consumed, result pushed
                    Push();
                    _argDepth -= inv.Args.Count;
                    break;
                case VbsWithMemberExpr wm:
                    Op(VbsOp.InvokeWithPrep);      // With-object present before args
                    CompileArgStaging(inv.Args, byrefAllowed);
                    _code.Add((byte)VbsOp.InvokeWith);
                    int wIdx = ConstName(wm.Member);
                    _code.Add((byte)(wIdx & 0xFF));
                    _code.Add((byte)(wIdx >> 8));
                    _code.Add((byte)inv.Args.Count);
                    _code.Add(0);
                    Push();
                    _argDepth -= inv.Args.Count;
                    break;
                default:
                    // Exotic invoke target: the reference walker decides.
                    Op2(VbsOp.AstExpr, (ushort)Const(inv));
                    Push();
                    break;
            }
        }

        private void CompileArgStaging(IReadOnlyList<VbsExpr> args, bool byrefAllowed)
        {
            for (int argIdx = 0; argIdx < args.Count; argIdx++)
            {
                var arg = args[argIdx];
                if (byrefAllowed && arg is VbsParenExpr par)
                {
                    CompileExpr(par.Inner);
                    Op(VbsOp.ArgVal);
                    Pop();
                }
                else if (byrefAllowed && arg is VbsNameExpr n)
                {
                    // u16 slot, u16 name, u8 paramIdx
                    _code.Add((byte)VbsOp.ArgCellLocal);
                    ushort s = SlotOperand(SlotIndex(n.Name));
                    _code.Add((byte)(s & 0xFF));
                    _code.Add((byte)(s >> 8));
                    int nameIdx = ConstName(n.Name);
                    _code.Add((byte)(nameIdx & 0xFF));
                    _code.Add((byte)(nameIdx >> 8));
                    _code.Add((byte)argIdx);
                }
                else if (byrefAllowed && arg is VbsInvokeExpr)
                {
                    // Array-element / procedure-call / exotic byref shapes:
                    // the reference BindArgCell logic, node in hand. The
                    // runtime snapshot flag decides live-cell vs value.
                    _code.Add((byte)VbsOp.ArgCellExpr);
                    int nodeIdx = Const(arg);
                    _code.Add((byte)(nodeIdx & 0xFF));
                    _code.Add((byte)(nodeIdx >> 8));
                    _code.Add((byte)argIdx);
                }
                else
                {
                    CompileExpr(arg);
                    Op(VbsOp.ArgVal);
                    Pop();
                }
                _argDepth++;
                if (_argDepth > _maxArgs) _maxArgs = _argDepth;
            }
        }
    }
}
