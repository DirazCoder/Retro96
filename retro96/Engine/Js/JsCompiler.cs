using System.Collections.Generic;

namespace Retro96.Engine.Js;

/// <summary>
/// AST → bytecode (Phase 2 of docs/js-vm-design.md). Compilation is purely
/// structural: every decision the tree-walking interpreter makes from the
/// AST shape (reference-before-RHS ordering, receiver rules, era error
/// message wording, navigation hooks, arguments syncing, for-in key
/// ordering, finally/with unwinding) is encoded here, while the runtime
/// state (scopes, objects) still resolves through the exact same
/// JsScope/JsObject machinery — that is what keeps eval/with/arguments
/// semantics identical to the reference engine.
///
/// Contract: every compiled expression leaves exactly one value; every
/// statement leaves exactly one value (the tree-walker's statement return
/// value). Loop/label/with/finally nesting is tracked so break/continue/
/// return unwind through active with-scopes and hand off to finallys.
/// </summary>
internal static class JsCompiler
{
    public static JsFunctionCode CompileFunction(FunctionExpr fn)
    {
        var c = new Compiler($"function {fn.Id?.Name ?? "<anonymous>"}");
        c.ElideFlowGuards = !JsInterpreter.MaySeeDynamicFlow(fn.Body.Body);
        c.CompileBody(fn.Body.Body, isFunctionBody: true, allowTopLevelReturn: false);
        return c.Finish();
    }

    public static JsFunctionCode CompileProgram(ProgramNode program, bool allowTopLevelReturn)
    {
        var c = new Compiler("program");
        // top-level returns (inline handlers) hand off dynamically via
        // FlowReturn and need the CheckFlow guards intact
        c.ElideFlowGuards = !allowTopLevelReturn && !JsInterpreter.MaySeeDynamicFlow(program.Body);
        c.CompileBody(program.Body, isFunctionBody: false, allowTopLevelReturn: allowTopLevelReturn);
        return c.Finish();
    }

    // ── runtime descriptors carried in the constant pool ──

    internal sealed class ForInSite
    {
        public required string? VarName;        // var-decl binding (declared per iteration)
        public required string? IdentName;      // identifier binding
        public required bool Member;            // member binding (binding code emitted inline)
        public required bool MemberComputed;   // computed member name
        public required string? MemberName;     // static member name
        public int CompletionCell;              // era completion value cell
        public int EnumCell;                    // object cell (enumerator index / keys)
        public override string ToString() => "for-in";
    }

    internal sealed class FinallySite
    {
        public int FlowKindCell;    // saved flow kind (number)
        public int LabelCell;       // saved label (string/undefined)
        public int ValueCell;      // saved flow value
        public int PendingCell;    // pending exception (object cell)
        public override string ToString() => "finally";
    }

    internal sealed class FuncDeclInfo
    {
        public required FunctionDeclaration Original;   // identity for the nested-declaration set
        public required FunctionExpr Body;              // the copy bound per execution
        public required string[] ParamNames;
        public override string ToString() => $"function {Original.Id.Name}";
    }

    // ─────────────────────────────────────────────────────────────────────

    private sealed class Compiler
    {
        private const int CtxLoop = 0, CtxLabel = 1, CtxSwitch = 2, CtxWith = 3,
                          CtxTryFinally = 4, CtxCatch = 5;

        private sealed class Ctx
        {
            public int Kind;
            public List<string>? LoopLabels;   // labels attaching directly to this loop
            public string? Label;              // label name (CtxLabel)
            public readonly List<int> BreakFixups = new();
            public readonly List<int> ContinueFixups = new();
            public readonly List<int> FinallyFixups = new();  // jumps to the finally entry
            public int ContinuePc = -1;        // known continue target (for-loops: update; while: test)
            public int FinallyPc = -1;          // entry of the finally region (TryFinally)
        }

        private readonly string _debugName;
        private readonly List<byte> _code = new(256);
        private readonly List<object?> _consts = new(32);
        private readonly Dictionary<string, int> _nameCache = new(StringComparer.Ordinal);
        private readonly Dictionary<double, int> _numCache = new();
        private readonly List<HandlerRegion> _handlers = new();
        private readonly List<Ctx> _ctx = new();
        private int _stack, _maxStack, _refSlots, _siteSlots;
        private int _scopePushDepth;   // with/catch pushes active here (handler regions)

        /// <summary>Flow elision: when the body cannot observe dynamic
        /// flow (no direct eval, no try-finally), the per-statement
        /// CheckFlow guards and the loop ExitsLoop / labeled
        /// ConsumeBreak tails are dead code — the function's own
        /// break/continue/return are static jumps. Loops still keep their
        /// back-edge checkpoints (timeout budget).</summary>
        internal bool ElideFlowGuards;

        public Compiler(string debugName) => _debugName = debugName;

        public JsFunctionCode Finish()
        {
            // u16 operand ceiling: a unit needing more than 65535 pool
            // entries cannot be addressed by the compact encoding — it
            // defers to the tree-walking interpreter (the per-function
            // fallback path, logged by the VM).
            if (_consts.Count > 65_500)
            {
                return new JsFunctionCode
                {
                    DebugName = _debugName,
                    Code = new byte[] { (byte)JsOp.LdUndef, (byte)JsOp.Return },
                    Constants = Array.Empty<object?>(),
                    MaxStack = 1,
                    RefSlotCount = 0,
                    SiteSlotCount = 0,
                    Handlers = Array.Empty<HandlerRegion>(),
                    InterpreterOnly = true,
                    FallbackReason = $"constant pool {_consts.Count} exceeds the u16 index range",
                };
            }

            return Build();
        }

        private JsFunctionCode Build() => new()
        {
            DebugName = _debugName,
            Code = _code.ToArray(),
            Constants = _consts.ToArray(),
            MaxStack = _maxStack,
            RefSlotCount = _refSlots,
            SiteSlotCount = _siteSlots,
            Handlers = _handlers.ToArray(),
        };

        // ── emit helpers ──────────────────────────────────────────────

        private int Here => _code.Count;

        private void Op(JsOp op) => _code.Add((byte)op);

        private void OpU16(JsOp op, int operand)
        {
            _code.Add((byte)op);
            _code.Add((byte)operand);
            _code.Add((byte)(operand >> 8));
        }

        /// <summary>Emit op + i32 operand; returns the operand byte position.</summary>
        private int OpI32(JsOp op, int operand)
        {
            _code.Add((byte)op);
            int at = Here;
            _code.Add((byte)operand);
            _code.Add((byte)(operand >> 8));
            _code.Add((byte)(operand >> 16));
            _code.Add((byte)(operand >> 24));
            return at;
        }

        /// <summary>Emit op + byte + byte (Unary's b+b operand).</summary>
        private void OpB2(JsOp op, byte b1, byte b2)
        {
            _code.Add((byte)op);
            _code.Add(b1);
            _code.Add(b2);
        }

        /// <summary>Emit op + single byte operand (Binary/Compound).</summary>
        private void OpB1(JsOp op, byte sub)
        {
            _code.Add((byte)op);
            _code.Add(sub);
        }

        private void OpB2U16(JsOp op, byte b1, byte b2, int u16)
        {
            _code.Add((byte)op);
            _code.Add(b1);
            _code.Add(b2);
            _code.Add((byte)u16);
            _code.Add((byte)(u16 >> 8));
        }

        private void OpU16I32(JsOp op, int u16, int i32)
        {
            _code.Add((byte)op);
            _code.Add((byte)u16);
            _code.Add((byte)(u16 >> 8));
            _code.Add((byte)i32);
            _code.Add((byte)(i32 >> 8));
            _code.Add((byte)(i32 >> 16));
            _code.Add((byte)(i32 >> 24));
        }

        private void Patch(int operandPos, int target)
        {
            _code[operandPos] = (byte)target;
            _code[operandPos + 1] = (byte)(target >> 8);
            _code[operandPos + 2] = (byte)(target >> 16);
            _code[operandPos + 3] = (byte)(target >> 24);
        }

        private void Stack(int delta)
        {
            _stack += delta;
            if (_stack > _maxStack) _maxStack = _stack;
            if (_stack < 0) _stack = 0;
        }

        private readonly Dictionary<string, int> _stringCache = new(StringComparer.Ordinal);
        private readonly Dictionary<JsValue, int> _valueCache = new();
        private readonly Dictionary<object, int> _identityCache = new(ReferenceEqualityComparer.Instance);
        private int _nullConst = -1;

        private int Const(object? value)
        {
            // hash lookups — the pool can hold 10^5 entries in the era's
            // generated-source tests (regress-366601) and a linear scan
            // there is quadratic
            if (value is null)
            {
                if (_nullConst < 0)
                {
                    _consts.Add(null);
                    _nullConst = _consts.Count - 1;
                }
                return _nullConst;
            }
            if (value is string s)
            {
                if (_stringCache.TryGetValue(s, out int k)) return k;
                _consts.Add(value);
                return _stringCache[s] = _consts.Count - 1;
            }
            if (value is JsValue v)
            {
                if (_valueCache.TryGetValue(v, out int k)) return k;
                _consts.Add(value);
                return _valueCache[v] = _consts.Count - 1;
            }
            if (_identityCache.TryGetValue(value, out int k2)) return k2;
            _consts.Add(value);
            return _identityCache[value] = _consts.Count - 1;
        }

        private int ConstName(string name)
        {
            if (_nameCache.TryGetValue(name, out int k)) return k;
            k = Const(name);
            _nameCache[name] = k;
            return k;
        }

        private int ConstNum(double v)
        {
            if (_numCache.TryGetValue(v, out int k)) return k;
            k = Const(JsValue.From(v));
            _numCache[v] = k;
            return k;
        }

        private (int K, JsNameSite Site) Site(string name)
        {
            var site = new JsNameSite { Name = name, RefIndex = _refSlots++ };
            _consts.Add(site);
            return (_consts.Count - 1, site);
        }

        private int NewCell() => _siteSlots++;

        // ── statement lists ───────────────────────────────────────────

        /// <summary>A statement sequence (program body, function body,
        /// block): each statement stashes its value; on pending flow the
        /// sequence stops (CheckFlow); the cell holds the last value.</summary>
        private void CompileStmtList(IReadOnlyList<Stmt> body, bool isFunctionBody, bool allowTopLevelReturn)
        {
            if (body.Count == 0)
            {
                Op(JsOp.LdUndef); Stack(1);
                return;
            }

            int resultCell = NewCell();
            var checks = new List<int>();

            for (int i = 0; i < body.Count; i++)
            {
                if (i > 0 && !ElideFlowGuards)
                    Op(JsOp.Checkpoint);   // timeout cadence (loop ops carry it when elided)
                CompileStatement(body[i], isFunctionBody, allowTopLevelReturn);
                OpU16(JsOp.StashResult, resultCell); Stack(-1);
                if (i + 1 < body.Count && !ElideFlowGuards)
                    checks.Add(OpI32(JsOp.CheckFlow, 0));
            }

            int end = Here;
            foreach (int c in checks) Patch(c, end);
            OpU16(JsOp.UnstashResult, resultCell); Stack(1);
        }

        internal void CompileBody(IReadOnlyList<Stmt> body, bool isFunctionBody, bool allowTopLevelReturn)
        {
            CompileStmtList(body, isFunctionBody, allowTopLevelReturn);
            if (isFunctionBody)
            {
                Op(JsOp.Pop); Stack(-1);
                Op(JsOp.LdUndef); Stack(1);
            }
            Op(JsOp.Return); Stack(-1);
        }

        // ── statements ────────────────────────────────────────────────

        private void CompileStatement(Stmt stmt, bool isFunctionBody, bool allowTopLevelReturn)
        {
            switch (stmt)
            {
                case BlockStatement block:
                    // blocks are the same function context — a return inside
                    // a block is the enclosing function's return
                    CompileStmtList(block.Body, isFunctionBody, allowTopLevelReturn);
                    break;

                case VarDeclaration varDecl:
                    foreach (var d in varDecl.Declarations)
                    {
                        var (siteK, _) = Site(d.Id.Name);
                        OpU16(JsOp.DeclVar, siteK);
                        if (d.Init != null)
                        {
                            CompileExpr(d.Init);
                            OpU16(JsOp.StName, siteK); Stack(-1);
                        }
                    }
                    Op(JsOp.LdUndef); Stack(1);
                    break;

                case ExpressionStatement exprStmt:
                    CompileExpr(exprStmt.Expression);
                    break;

                case IfStatement ifStmt:
                {
                    CompileExpr(ifStmt.Test);
                    Op(JsOp.DebugIfTest);
                    int elseFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    CompileStatement(ifStmt.Consequent, isFunctionBody, allowTopLevelReturn);
                    int endFix = OpI32(JsOp.Jmp, 0);
                    Patch(elseFix, Here);
                    if (ifStmt.Alternate != null)
                        CompileStatement(ifStmt.Alternate, isFunctionBody, allowTopLevelReturn);
                    else { Op(JsOp.LdUndef); Stack(1); }
                    Patch(endFix, Here);
                    break;
                }

                case WhileStatement w:
                {
                    // while (test) { CheckTimeout(); body; ExitsLoop }
                    var ctx = Push(new Ctx { Kind = CtxLoop });
                    int head = Here;
                    ctx.ContinuePc = head;               // continue → test
                    CompileExpr(w.Test);
                    int endFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    Op(JsOp.Checkpoint);
                    CompileStatement(w.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(null, out exitsEnd);
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    Patch(endFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    break;
                }

                case DoWhileStatement dw:
                {
                    // do { CheckTimeout(); body; ExitsLoop } while (test)
                    // Canonical back-edge: test; JmpFalse end; LoopBackedge
                    // head (the plain `JmpTrue head` the first cut emitted was
                    // invisible to the loop machinery — hot-edge counting,
                    // OSR and the unboxed region tier all key on
                    // LoopBackedge, so do-while loops never tiered up).
                    var ctx = Push(new Ctx { Kind = CtxLoop });
                    int head = Here;
                    Op(JsOp.Checkpoint);
                    CompileStatement(dw.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(null, out exitsEnd);
                    ctx.ContinuePc = Here;               // continue → test
                    CompileExpr(dw.Test);
                    int exitFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    Patch(exitFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    break;
                }

                case ForStatement f:
                {
                    if (f.Init != null)
                    {
                        if (f.Init is VarDeclaration vd)
                        {
                            CompileStatement(vd, isFunctionBody, allowTopLevelReturn);
                            Op(JsOp.Pop); Stack(-1);   // init value is discarded
                        }
                        else if (f.Init is ExpressionStatement es)
                        {
                            CompileExpr(es.Expression);
                            Op(JsOp.Pop); Stack(-1);   // init value is discarded
                        }
                    }
                    // while (true) { CheckTimeout(); [test]; body; ExitsLoop; update; }
                    var ctx = Push(new Ctx { Kind = CtxLoop });
                    int head = Here;
                    Op(JsOp.Checkpoint);
                    int endFix = -1;
                    if (f.Test != null)
                    {
                        CompileExpr(f.Test);
                        endFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    }
                    CompileStatement(f.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(null, out exitsEnd);
                    ctx.ContinuePc = Here;               // continue → update
                    if (f.Update != null)
                    {
                        CompileExpr(f.Update);
                        Op(JsOp.Pop); Stack(-1);
                    }
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    if (endFix >= 0) Patch(endFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    break;
                }

                case ForInStatement fi:
                    CompileForIn(fi, null, isFunctionBody, allowTopLevelReturn);
                    break;

                case LabeledStatement lab:
                    CompileLabeled(lab, isFunctionBody, allowTopLevelReturn);
                    break;

                case ReturnStatement ret:
                {
                    if (ret.Argument != null) CompileExpr(ret.Argument);
                    else { Op(JsOp.LdUndef); Stack(1); }

                    bool functionReturn = isFunctionBody && !allowTopLevelReturn;
                    var (crossesFinally, finallyCtx) = UnwindToFrame();
                    if (functionReturn && !crossesFinally)
                    {
                        Op(JsOp.Return); Stack(-1);
                    }
                    else
                    {
                        Op(JsOp.FlowReturn); Stack(-1);
                        if (crossesFinally)
                        {
                            int j = OpI32(JsOp.Jmp, 0);
                            finallyCtx!.FinallyFixups.Add(j);
                        }
                        Op(JsOp.LdUndef); Stack(1);
                    }
                    break;
                }

                case BreakStatement br:
                    EmitBreak(br.Label);
                    break;

                case ContinueStatement co:
                    EmitContinue(co.Label);
                    break;

                case SwitchStatement sw:
                    CompileSwitch(sw, isFunctionBody, allowTopLevelReturn);
                    break;

                case ThrowStatement th:
                    CompileExpr(th.Argument);
                    Op(JsOp.Throw); Stack(-1);
                    Op(JsOp.LdUndef); Stack(1);   // unreachable; keeps the contract
                    break;

                case TryStatement tr:
                    CompileTry(tr, isFunctionBody, allowTopLevelReturn);
                    break;

                case WithStatement with:
                {
                    CompileExpr(with.Object);
                    Op(JsOp.WithEnter); Stack(-1);
                    _scopePushDepth++;
                    Push(new Ctx { Kind = CtxWith });
                    CompileStatement(with.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.WithExit);
                    Pop();
                    _scopePushDepth--;
                    break;
                }

                case FunctionDeclaration fnDecl:
                {
                    var info = new FuncDeclInfo
                    {
                        Original = fnDecl,
                        Body = new FunctionExpr(fnDecl.Id, fnDecl.Params, fnDecl.Body, fnDecl.SourceText),
                        ParamNames = ParamNames(fnDecl.Params),
                    };
                    OpU16(JsOp.FuncDecl, Const(info));
                    Op(JsOp.LdUndef); Stack(1);
                    break;
                }

                case EmptyStatement:
                    Op(JsOp.LdUndef); Stack(1);
                    break;

                default:
                    OpU16(JsOp.RuntimeError, Const($"Unknown statement: {stmt.GetType().Name}"));
                    Op(JsOp.LdUndef); Stack(1);
                    break;
            }
        }

        private void EmitExitsLoop(List<string>? labels, out int endOperandPos)
        {
            int labelsK = Const(labels);
            _code.Add((byte)JsOp.ExitsLoop);
            _code.Add((byte)labelsK);
            _code.Add((byte)(labelsK >> 8));
            endOperandPos = Here;
            _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);
        }

        private void PatchBack(int operandPos, int head) => Patch(operandPos, head);

        private void PatchCtx(Ctx ctx, int endPc, int continuePc)
        {
            foreach (int f in ctx.BreakFixups) Patch(f, endPc);
            foreach (int f in ctx.ContinueFixups) Patch(f, continuePc);
        }

        private Ctx Push(Ctx ctx) { _ctx.Add(ctx); return ctx; }
        private void Pop() => _ctx.RemoveAt(_ctx.Count - 1);

        // ── break / continue / return unwinding ────────────────────────

        /// <summary>Unwind toward the frame exit (return): pop with/catch
        /// scopes between here and the nearest finally; returns whether a
        /// finally must run first (and which).</summary>
        private (bool CrossesFinally, Ctx? FinallyCtx) UnwindToFrame()
        {
            for (int i = _ctx.Count - 1; i >= 0; i--)
            {
                switch (_ctx[i].Kind)
                {
                    case CtxWith:
                    case CtxCatch:
                        Op(JsOp.WithExit);   // both are frame scope pops
                        break;
                    case CtxTryFinally:
                        return (true, _ctx[i]);
                }
            }
            return (false, null);
        }

        private void EmitBreak(string? label)
        {
            int target = -1;
            for (int i = _ctx.Count - 1; i >= 0; i--)
            {
                var c = _ctx[i];
                if (label == null)
                {
                    if (c.Kind is CtxLoop or CtxSwitch) { target = i; break; }
                }
                else
                {
                    if (c.Kind == CtxLoop && c.LoopLabels != null && c.LoopLabels.Contains(label)) { target = i; break; }
                    if (c.Kind == CtxLabel && c.Label == label) { target = i; break; }
                }
            }

            if (target < 0)
            {
                OpU16(JsOp.RuntimeError, Const($"Illegal break: {(label == null ? "not inside an iteration, switch, or labeled statement" : $"no enclosing label '{label}'")}"));
                Op(JsOp.LdUndef); Stack(1);
                return;
            }

            // Pop with/catch scopes between here and the nearest finally
            // (if one precedes the target), or to the target itself.
            int i2;
            for (i2 = _ctx.Count - 1; i2 > target; i2--)
            {
                if (_ctx[i2].Kind == CtxTryFinally) break;
                if (_ctx[i2].Kind is CtxWith or CtxCatch) Op(JsOp.WithExit);
            }
            bool crossesFinally = i2 > target && _ctx[i2].Kind == CtxTryFinally;
            var tgt = _ctx[target];

            // Value bookkeeping at the landing site: a loop or switch exit
            // pushes its own Undefined result, but a labeled statement's
            // end does not — the break's Undefined becomes the labeled
            // statement's value (the tree-walker's flow-through-blocks
            // semantics).
            bool pushLandingValue = tgt.Kind == CtxLabel && !crossesFinally;
            if (pushLandingValue) { Op(JsOp.LdUndef); Stack(1); }

            if (crossesFinally)
            {
                var finallyCtx = _ctx[i2];
                OpU16(JsOp.FlowBreak, label == null ? Const(null) : ConstName(label));
                int j = OpI32(JsOp.Jmp, 0);
                finallyCtx.FinallyFixups.Add(j);
            }
            else
            {
                int j = OpI32(JsOp.Jmp, 0);
                tgt.BreakFixups.Add(j);
            }

            // Unreachable value for the compiler's stack accounting; the
            // real landing value was pushed above when needed.
            if (!pushLandingValue) { Op(JsOp.LdUndef); Stack(1); }
        }

        private void EmitContinue(string? label)
        {
            int target = -1;
            for (int i = _ctx.Count - 1; i >= 0; i--)
            {
                var c = _ctx[i];
                if (c.Kind != CtxLoop) continue;
                if (label == null || (c.LoopLabels != null && c.LoopLabels.Contains(label))) { target = i; break; }
            }
            if (target < 0)
            {
                OpU16(JsOp.RuntimeError, Const("Illegal continue: not inside an iteration statement"));
                Op(JsOp.LdUndef); Stack(1);
                return;
            }

            int i2;
            for (i2 = _ctx.Count - 1; i2 > target; i2--)
            {
                if (_ctx[i2].Kind == CtxTryFinally) break;
                if (_ctx[i2].Kind is CtxWith or CtxCatch) Op(JsOp.WithExit);
            }
            bool crossesFinally = i2 > target && _ctx[i2].Kind == CtxTryFinally;

            if (crossesFinally)
            {
                var finallyCtx = _ctx[i2];
                OpU16(JsOp.FlowContinue, label == null ? Const(null) : ConstName(label));
                int j = OpI32(JsOp.Jmp, 0);
                finallyCtx.FinallyFixups.Add(j);
            }
            else
            {
                var tgt = _ctx[target];
                int j = OpI32(JsOp.Jmp, 0);
                if (tgt.ContinuePc >= 0) Patch(j, tgt.ContinuePc);
                else tgt.ContinueFixups.Add(j);
            }
            Op(JsOp.LdUndef); Stack(1);
        }

        // ── labeled statements & loops with labels ────────────────────

        private void CompileLabeled(LabeledStatement lab, bool isFunctionBody, bool allowTopLevelReturn)
        {
            switch (lab.Body)
            {
                // a label chain attaching directly to a loop: the loop owns
                // the labels for break AND continue
                case WhileStatement or DoWhileStatement or ForStatement or ForInStatement:
                {
                    var labels = new List<string>();
                    for (LabeledStatement? l = lab; l != null; l = l.Body as LabeledStatement)
                        labels.Add(l.Label);
                    var target = UnwrapLabels(lab);
                    CompileLabeledLoop(target, labels, isFunctionBody, allowTopLevelReturn);
                    return;
                }
                default:
                {
                    var ctx = Push(new Ctx { Kind = CtxLabel, Label = lab.Label });
                    if (lab.Body is LabeledStatement inner)
                        CompileLabeled(inner, isFunctionBody, allowTopLevelReturn);
                    else
                        CompileStatement(lab.Body, isFunctionBody, allowTopLevelReturn);
                    if (!ElideFlowGuards)
                        OpU16(JsOp.ConsumeBreak, ConstName(lab.Label));
                    int labelEnd = Here;
                    PatchCtx(ctx, labelEnd, -1);
                    Pop();
                    // body value already on the stack
                    return;
                }
            }
        }

        private static Stmt UnwrapLabels(LabeledStatement lab)
        {
            Stmt body = lab.Body;
            while (body is LabeledStatement inner) body = inner.Body;
            return body;
        }

        private void CompileLabeledLoop(Stmt loop, List<string> labels, bool isFunctionBody, bool allowTopLevelReturn)
        {
            switch (loop)
            {
                case WhileStatement w:
                {
                    var ctx = Push(new Ctx { Kind = CtxLoop, LoopLabels = labels });
                    int head = Here;
                    ctx.ContinuePc = head;
                    CompileExpr(w.Test);
                    int endFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    Op(JsOp.Checkpoint);
                    CompileStatement(w.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(labels, out exitsEnd);
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    Patch(endFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    return;
                }
                case DoWhileStatement dw:
                {
                    // Canonical back-edge like the unlabeled shape above:
                    // test; JmpFalse end; LoopBackedge head — the loop
                    // machinery (hot counting, OSR, region tier) keys on
                    // LoopBackedge.
                    var ctx = Push(new Ctx { Kind = CtxLoop, LoopLabels = labels });
                    int head = Here;
                    Op(JsOp.Checkpoint);
                    CompileStatement(dw.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(labels, out exitsEnd);
                    ctx.ContinuePc = Here;
                    CompileExpr(dw.Test);
                    int exitFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    Patch(exitFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    return;
                }
                case ForStatement f:
                {
                    if (f.Init != null)
                    {
                        if (f.Init is VarDeclaration vd)
                        {
                            CompileStatement(vd, isFunctionBody, allowTopLevelReturn);
                            Op(JsOp.Pop); Stack(-1);   // init value is discarded
                        }
                        else if (f.Init is ExpressionStatement es)
                        {
                            CompileExpr(es.Expression); Op(JsOp.Pop); Stack(-1);
                        }
                    }
                    var ctx = Push(new Ctx { Kind = CtxLoop, LoopLabels = labels });
                    int head = Here;
                    Op(JsOp.Checkpoint);
                    int endFix = -1;
                    if (f.Test != null)
                    {
                        CompileExpr(f.Test);
                        endFix = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    }
                    CompileStatement(f.Body, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    int flowCheck = -1;
                    if (!ElideFlowGuards) flowCheck = OpI32(JsOp.CheckFlow, 0);
                    int exitsEnd = -1;
                    if (!ElideFlowGuards) EmitExitsLoop(labels, out exitsEnd);
                    ctx.ContinuePc = Here;
                    if (f.Update != null)
                    {
                        CompileExpr(f.Update);
                        Op(JsOp.Pop); Stack(-1);
                    }
                    int back = OpI32(JsOp.LoopBackedge, head);
                    int end = Here;
                    if (endFix >= 0) Patch(endFix, end);
                    if (exitsEnd >= 0) Patch(exitsEnd, end);
                    if (flowCheck >= 0) Patch(flowCheck, end);
                    PatchBack(back, head);
                    Op(JsOp.LdUndef); Stack(1);
                    PatchCtx(ctx, end, ctx.ContinuePc);
                    Pop();
                    return;
                }
                case ForInStatement fi:
                    CompileForIn(fi, labels, isFunctionBody, allowTopLevelReturn);
                    return;
            }
        }

        // ── for-in ────────────────────────────────────────────────────

        private void CompileForIn(ForInStatement fi, List<string>? labels, bool isFunctionBody, bool allowTopLevelReturn)
        {
            var ctx = Push(new Ctx { Kind = CtxLoop, LoopLabels = labels });

            string? varName = null, identName = null, memberName = null;
            bool member = false, memberComputed = false;

            Node left = fi.Left;
            if (left is ExpressionStatement es) left = es.Expression;
            if (left is VarDeclaration vd)
            {
                varName = vd.Declarations[0].Id.Name;
            }
            else if (left is Identifier plain)
            {
                identName = plain.Name;
            }
            else if (left is MemberExpr memberExpr)
            {
                member = true;
                memberComputed = memberExpr.Computed;
                if (!memberComputed) memberName = ((Identifier)memberExpr.Property).Name;
            }

            var site = new ForInSite
            {
                VarName = varName,
                IdentName = identName,
                Member = member,
                MemberComputed = memberComputed,
                MemberName = memberName,
                CompletionCell = NewCell(),
                EnumCell = NewCell(),
            };
            int siteK = Const(site);

            // default binding (var/identifier): the name ops after ForInNext
            int bindNameK = -1;
            JsNameSite? bindSite = null;
            if (varName != null || identName != null)
                (bindNameK, bindSite) = Site(varName ?? identName!);

            CompileExpr(fi.Right);
            OpU16(JsOp.ForInPrep, siteK); Stack(-1);

            int head = Here;
            OpU16I32(JsOp.ForInNext, siteK, 0);
            int nextEndPos = Here - 4;   // i32 end operand just emitted

            // binding code — consumes the key pushed by ForInNext
            if (varName != null)
            {
                OpU16(JsOp.DeclVar, bindNameK);
                OpU16(JsOp.StNameNoSync, bindNameK); Stack(-1);
            }
            else if (identName != null)
            {
                OpU16(JsOp.StNameNoSync, bindNameK); Stack(-1);
            }
            else if (member)
            {
                // the member OBJECT expression re-evaluates every iteration;
                // the key is on the stack
                Node l2 = fi.Left;
                if (l2 is ExpressionStatement es2) l2 = es2.Expression;
                var m = (MemberExpr)l2;
                CompileExpr(m.Object);
                if (m.Computed)
                {
                    CompileExpr(m.Property);
                    Op(JsOp.SetPropDynForIn); Stack(-3);
                }
                else
                {
                    OpU16(JsOp.SetPropForIn, ConstName(((Identifier)m.Property).Name)); Stack(-2);
                }
            }
            else
            {
                Op(JsOp.Pop); Stack(-1);   // unrecognised LHS: ignored, like the tree-walker
            }

            Op(JsOp.Checkpoint);
            CompileStatement(fi.Body, isFunctionBody, allowTopLevelReturn);
            OpU16(JsOp.ForInDone, siteK); Stack(-1);
            int flowCheck = OpI32(JsOp.CheckFlow, 0);
            EmitExitsLoop(labels, out int exitsEnd);
            int back = OpI32(JsOp.LoopBackedge, head);

            int end = Here;
            Patch(nextEndPos, end);
            Patch(exitsEnd, end);
            Patch(flowCheck, end);
            PatchBack(back, head);
            OpU16(JsOp.UnstashResult, site.CompletionCell); Stack(1);
            PatchCtx(ctx, end, ctx.ContinuePc);
            Pop();
        }

        // ── switch ────────────────────────────────────────────────────

        private void CompileSwitch(SwitchStatement sw, bool isFunctionBody, bool allowTopLevelReturn)
        {
            CompileExpr(sw.Discriminant);
            int discCell = NewCell();
            OpU16(JsOp.StashResult, discCell); Stack(-1);

            var ctx = Push(new Ctx { Kind = CtxSwitch });

            var matchJumps = new List<(int Pos, int CaseIdx)>();
            foreach (var c in sw.Cases)
            {
                if (c.Test == null) continue;
                OpU16(JsOp.UnstashResult, discCell); Stack(1);
                CompileExpr(c.Test);
                OpB1(JsOp.Binary, (byte)JsBinOp.Seq); Stack(-1);
                matchJumps.Add((OpI32(JsOp.JmpTrue, 0), IndexOfCase(sw, c))); Stack(-1);
            }
            int defaultJump = OpI32(JsOp.Jmp, 0);

            var caseStart = new int[sw.Cases.Count];
            var checks = new List<int>();
            for (int i = 0; i < sw.Cases.Count; i++)
            {
                caseStart[i] = Here;
                foreach (var s in sw.Cases[i].Consequent)
                {
                    CompileStatement(s, isFunctionBody, allowTopLevelReturn);
                    Op(JsOp.Pop); Stack(-1);
                    checks.Add(OpI32(JsOp.CheckFlow, 0));
                }
            }
            int end = Here;

            foreach (var (pos, caseIdx) in matchJumps) Patch(pos, caseStart[caseIdx]);
            int defaultIdx = -1;
            for (int i = 0; i < sw.Cases.Count; i++)
                if (sw.Cases[i].Test == null) { defaultIdx = i; break; }
            Patch(defaultJump, defaultIdx >= 0 ? caseStart[defaultIdx] : end);
            foreach (int c in checks) Patch(c, end);

            // ExecuteSwitch tail: consume an unlabeled dynamic break
            if (!ElideFlowGuards)
                OpU16(JsOp.ConsumeBreak, Const(null));
            Op(JsOp.LdUndef); Stack(1);
            PatchCtx(ctx, end, ctx.ContinuePc);
            Pop();
        }

        private static int IndexOfCase(SwitchStatement sw, SwitchCase c)
        {
            for (int i = 0; i < sw.Cases.Count; i++)
                if (ReferenceEquals(sw.Cases[i], c)) return i;
            return -1;
        }

        // ── try/catch/finally ─────────────────────────────────────────

        private void CompileTry(TryStatement tr, bool isFunctionBody, bool allowTopLevelReturn)
        {
            int tryStart = Here;
            int stackAtEntry = _stack;
            int scopeDepthAtEntry = _scopePushDepth;

            // the flow-handoff context exists only when a finally must run
            Ctx? tryCtx = tr.Finalizer != null ? Push(new Ctx { Kind = CtxTryFinally }) : null;

            CompileStatement(tr.Block, isFunctionBody, allowTopLevelReturn);
            Op(JsOp.Pop); Stack(-1);
            int tryEnd = Here;
            int jumpOverCatch = OpI32(JsOp.Jmp, 0);

            int catchPc = -1;
            if (tr.Handler != null)
            {
                catchPc = Here;
                OpU16(JsOp.CatchEnter, ConstName(tr.Handler.Param.Name));
                _scopePushDepth++;
                Push(new Ctx { Kind = CtxCatch });
                CompileStatement(tr.Handler.Body, isFunctionBody, allowTopLevelReturn);
                Op(JsOp.Pop); Stack(-1);
                Op(JsOp.WithExit);          // pop the catch scope (RunCatchHandler's finally)
                Pop();
                _scopePushDepth--;
            }
            // normal try/catch completion falls to the finally (or end)
            int fallToFinally = tr.Finalizer != null ? OpI32(JsOp.Jmp, 0) : jumpOverCatch;

            int finallyPc = -1;
            if (tr.Finalizer != null && tryCtx != null)
            {
                finallyPc = Here;
                tryCtx.FinallyPc = finallyPc;
                foreach (int f in tryCtx.FinallyFixups) Patch(f, finallyPc);
                tryCtx.FinallyFixups.Clear();

                var site = new FinallySite
                {
                    FlowKindCell = NewCell(),
                    LabelCell = NewCell(),
                    ValueCell = NewCell(),
                    PendingCell = NewCell(),
                };
                int siteK = Const(site);

                OpU16(JsOp.FinallyEnter, siteK);
                CompileStatement(tr.Finalizer, isFunctionBody, allowTopLevelReturn);
                Op(JsOp.Pop); Stack(-1);
                OpU16(JsOp.FinallyEnd, siteK);

                // handler regions — the scope-push depth at try entry
                if (tr.Handler != null)
                {
                    _handlers.Add(new HandlerRegion
                    {
                        Start = tryStart, End = tryEnd, CatchPc = catchPc,
                        FinallyPc = finallyPc, StackHeight = stackAtEntry, ScopeDepth = scopeDepthAtEntry,
                    });
                    _handlers.Add(new HandlerRegion
                    {
                        Start = tryStart, End = finallyPc, CatchPc = -1,
                        FinallyPc = finallyPc, StackHeight = stackAtEntry, ScopeDepth = scopeDepthAtEntry,
                    });
                }
                else
                {
                    _handlers.Add(new HandlerRegion
                    {
                        Start = tryStart, End = finallyPc, CatchPc = -1,
                        FinallyPc = finallyPc, StackHeight = stackAtEntry, ScopeDepth = scopeDepthAtEntry,
                    });
                }
            }
            else
            {
                if (tr.Handler != null)
                    _handlers.Add(new HandlerRegion
                    {
                        Start = tryStart, End = tryEnd, CatchPc = catchPc,
                        FinallyPc = -1, StackHeight = stackAtEntry, ScopeDepth = scopeDepthAtEntry,
                    });
            }

            int end = Here;
            Patch(fallToFinally, finallyPc >= 0 ? finallyPc : end);
            Patch(jumpOverCatch, finallyPc >= 0 ? finallyPc : end);

            Op(JsOp.LdUndef); Stack(1);
            if (tryCtx != null) Pop();
        }

        // ── expressions ────────────────────────────────────────────────

        // ── compile-time constant folding ────────────────────────────
        // Only folds shapes whose VM execution is pure and identical:
        // number/number arithmetic+bitwise+shifts+comparisons, string
        // concatenation of two string literals, typeof of literals and
        // unary minus/plus/bitwise-not/logical-not of number literals.

        private static bool TryFoldNumber(Expr e, out double v)
        {
            switch (e)
            {
                case NumberLiteral n: v = n.Value; return true;
                case UnaryExpr u when u.Argument is NumberLiteral n2 && u.Operator == "-": v = -n2.Value; return true;
                case UnaryExpr u2 when u2.Argument is NumberLiteral n3 && u2.Operator == "+": v = n3.Value; return true;
                default: v = 0; return false;
            }
        }

        private static bool TryFoldString(Expr e, out string s)
        {
            if (e is StringLiteral lit) { s = lit.Value; return true; }
            s = ""; return false;
        }

        /// <summary>Fold a binary operation on two number literals using
        /// the same arithmetic the VM applies (double math for + - * / %,
        /// ToInt32 semantics for bitwise/shifts).</summary>
        private static bool TryFoldBinaryNumber(JsBinOp op, double l, double r, out double result)
        {
            switch (op)
            {
                case JsBinOp.Add: result = l + r; return true;
                case JsBinOp.Sub: result = l - r; return true;
                case JsBinOp.Mul: result = l * r; return true;
                case JsBinOp.Div: result = l / r; return true;
                case JsBinOp.Mod: result = l % r; return true;
                case JsBinOp.BitAnd: result = ToInt32(l) & ToInt32(r); return true;
                case JsBinOp.BitOr: result = ToInt32(l) | ToInt32(r); return true;
                case JsBinOp.BitXor: result = ToInt32(l) ^ ToInt32(r); return true;
                case JsBinOp.Shl: result = ToInt32(l) << (ToInt32(r) & 31); return true;
                case JsBinOp.Shr: result = ToInt32(l) >> (ToInt32(r) & 31); return true;
                case JsBinOp.UShr: result = (uint)ToInt32(l) >> (ToInt32(r) & 31); return true;
                default: result = 0; return false;
            }
        }

        private static int ToInt32(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
            d = System.Math.Truncate(d);
            double m = d % 4294967296.0;
            if (m < 0) m += 4294967296.0;
            if (m >= 2147483648.0) return (int)(m - 4294967296.0);
            return (int)m;
        }

        /// <summary>Returns the folded constant, or null when the
        /// expression is not foldable.</summary>
        private static JsValue? TryFold(Expr expr)
        {
            switch (expr)
            {
                case NumberLiteral n:
                    return JsValue.From(n.Value);
                case StringLiteral s:
                    return JsValue.From(s.Value);
                case BoolLiteral b:
                    return b.Value ? JsValue.True : JsValue.False;

                case UnaryExpr u when u.Operator == "typeof":
                    if (u.Argument is NumberLiteral) return JsValue.From("number");
                    if (u.Argument is StringLiteral) return JsValue.From("string");
                    if (u.Argument is BoolLiteral) return JsValue.From("boolean");
                    if (u.Argument is NullLiteral) return JsValue.From("object");
                    return null;
                case UnaryExpr u2 when u2.Operator == "!" && u2.Argument is BoolLiteral b2:
                    return b2.Value ? JsValue.False : JsValue.True;

                case BinaryExpr bin when bin.Operator is not
                    ("+" or "-" or "*" or "/" or "%" or "<<" or ">>" or ">>>"
                    or "&" or "|" or "^" or "<" or ">" or "<=" or ">=" or "===" or "!=="):
                    // comma and other operators never fold (BinOpOf's
                    // default mapping must not reach the fold logic)
                    return null;

                case BinaryExpr bin:
                {
                    var op = BinOpOf(bin.Operator);
                    if (TryFoldNumber(bin.Left, out double l) && TryFoldNumber(bin.Right, out double r))
                    {
                        if (TryFoldBinaryNumber(op, l, r, out double result))
                            return JsValue.From(result);
                        // comparisons on two numbers
                        return op switch
                        {
                            JsBinOp.Lt => JsValue.From(l < r),
                            JsBinOp.Gt => JsValue.From(l > r),
                            JsBinOp.Le => JsValue.From(l <= r),
                            JsBinOp.Ge => JsValue.From(l >= r),
                            JsBinOp.Seq => JsValue.From(l == r),
                            JsBinOp.Sne => JsValue.From(l != r),
                            _ => null,
                        };
                    }
                    if (op == JsBinOp.Add &&
                        TryFoldString(bin.Left, out string sl) && TryFoldString(bin.Right, out string sr))
                        return JsValue.From(sl + sr);
                    return null;
                }

                default:
                    return null;
            }
        }

        private void CompileExpr(Expr expr)
        {
            // constant folding: the folded value compiles to one Ldc
            if (TryFold(expr) is { } folded)
            {
                if (folded.Type == JsType.Number &&
                    folded.GetNumber() >= int.MinValue + 1 && folded.GetNumber() <= int.MaxValue - 1 &&
                    folded.GetNumber() == (int)folded.GetNumber())
                    OpI32(JsOp.LdcI32, (int)folded.GetNumber());
                else
                    OpU16(JsOp.Ldc, Const(folded));
                Stack(1);
                return;
            }
            switch (expr)
            {
                case NumberLiteral num:
                {
                    double v = num.Value;
                    if (v >= int.MinValue + 1 && v <= int.MaxValue - 1 && v == (int)v)
                    {
                        OpI32(JsOp.LdcI32, (int)v); Stack(1);
                    }
                    else
                    {
                        OpU16(JsOp.Ldc, ConstNum(v)); Stack(1);
                    }
                    break;
                }

                case StringLiteral str:
                    OpU16(JsOp.Ldc, Const(JsValue.From(str.Value))); Stack(1);
                    break;

                case BoolLiteral b:
                    Op(b.Value ? JsOp.LdTrue : JsOp.LdFalse); Stack(1);
                    break;

                case NullLiteral:
                    Op(JsOp.LdNull); Stack(1);
                    break;

                case Identifier id:
                {
                    var (siteK, _) = Site(id.Name);
                    OpU16(JsOp.LdName, siteK); Stack(1);
                    break;
                }

                case ThisExpr:
                    Op(JsOp.This); Stack(1);
                    break;

                case AssignmentExpr a:
                    CompileAssignment(a);
                    break;

                case BinaryExpr b when b.Operator == ",":
                    CompileExpr(b.Left);
                    Op(JsOp.Pop); Stack(-1);
                    CompileExpr(b.Right);
                    break;

                case BinaryExpr b:
                {
                    // left-deep same-operator chains compile iteratively
                    // (the parser builds them unboundedly deep; the
                    // tree-walker folds them the same way)
                    if (b.Left is BinaryExpr chain && chain.Operator == b.Operator)
                    {
                        var rights = new List<Expr>();
                        Expr node = b;
                        while (node is BinaryExpr link && link.Operator == b.Operator)
                        {
                            rights.Add(link.Right);
                            node = link.Left;
                        }
                        var sub = BinOpOf(b.Operator);
                        CompileExpr(node);
                        for (int i = rights.Count - 1; i >= 0; i--)
                        {
                            CompileExpr(rights[i]);
                            OpB1(JsOp.Binary, (byte)sub); Stack(-1);
                        }
                        break;
                    }
                    // constant-add superinstruction: a + <int literal>
                    if (b.Operator == "+" && b.Right is NumberLiteral rn &&
                        rn.Value >= int.MinValue + 1 && rn.Value <= int.MaxValue - 1 &&
                        rn.Value == (int)rn.Value && TryFoldNumber(b.Left, out _))
                    {
                        CompileExpr(b.Left);
                        OpI32(JsOp.AddI32, (int)rn.Value);
                        break;
                    }
                    CompileExpr(b.Left);
                    CompileExpr(b.Right);
                    OpB1(JsOp.Binary, (byte)BinOpOf(b.Operator)); Stack(-1);
                    break;
                }

                case LogicalExpr l when l.Left is LogicalExpr chain2 && chain2.Operator == l.Operator:
                {
                    // left-deep same-operator chains: fold pairwise, the
                    // same result semantics as the nested tree
                    var rights = new List<Expr>();
                    Expr node = l;
                    while (node is LogicalExpr link && link.Operator == l.Operator)
                    {
                        rights.Add(link.Right);
                        node = link.Left;
                    }
                    CompileExpr(node);
                    for (int i = rights.Count - 1; i >= 0; i--)
                    {
                        Op(JsOp.Dup); Stack(1);
                        int keep = l.Operator == "&&"
                            ? OpI32(JsOp.JmpFalseKeep, 0)
                            : OpI32(JsOp.JmpTrueKeep, 0);
                        Op(JsOp.Pop); Stack(-1);
                        Op(JsOp.Pop); Stack(-1);
                        CompileExpr(rights[i]);
                        Patch(keep, Here);
                    }
                    break;
                }

                case LogicalExpr l:
                {
                    // left; Dup; JmpXKeep — on short-circuit the tested copy
                    // is consumed and the ORIGINAL left stays as the result;
                    // otherwise both copies drop and right is the result
                    CompileExpr(l.Left);
                    Op(JsOp.Dup); Stack(1);
                    int keep;
                    if (l.Operator == "&&")
                        keep = OpI32(JsOp.JmpFalseKeep, 0);
                    else
                        keep = OpI32(JsOp.JmpTrueKeep, 0);
                    Op(JsOp.Pop); Stack(-1);
                    Op(JsOp.Pop); Stack(-1);
                    CompileExpr(l.Right);
                    Patch(keep, Here);
                    break;
                }

                case UnaryExpr u:
                    CompileUnary(u);
                    break;

                case UpdateExpr up:
                    CompileUpdate(up);
                    break;

                case TernaryExpr t:
                {
                    CompileExpr(t.Test);
                    Op(JsOp.DebugIfTest);
                    int jf = OpI32(JsOp.JmpFalse, 0); Stack(-1);
                    CompileExpr(t.Consequent);
                    int jEnd = OpI32(JsOp.Jmp, 0);
                    Patch(jf, Here);
                    CompileExpr(t.Alternate);
                    Patch(jEnd, Here);
                    break;
                }

                case CallExpr call:
                    CompileCall(call);
                    break;

                case NewExpr newExpr:
                    CompileNew(newExpr);
                    break;

                case MemberExpr m when m.Computed &&
                                        m.Object is Identifier oi &&
                                        m.Property is Identifier pi:
                {
                    // fused element read: identifier[index] (the era's
                    // dominant shape — one op instead of three)
                    var (objK, _) = Site(oi.Name);
                    var (idxK, _) = Site(pi.Name);
                    _code.Add((byte)JsOp.GetIndexName);
                    _code.Add((byte)objK);
                    _code.Add((byte)(objK >> 8));
                    _code.Add((byte)idxK);
                    _code.Add((byte)(idxK >> 8));
                    Stack(1);
                    break;
                }

                case MemberExpr m when m.Object is MemberExpr:
                {
                    // left-deep member chains compile iteratively (the
                    // tree-walker evaluates them the same way)
                    var links = new List<MemberExpr>();
                    Expr node = m;
                    while (node is MemberExpr link)
                    {
                        links.Add(link);
                        node = link.Object;
                    }
                    CompileExpr(node);
                    for (int i = links.Count - 1; i >= 0; i--)
                    {
                        var link = links[i];
                        if (link.Computed)
                        {
                            CompileExpr(link.Property);
                            Op(JsOp.GetPropDyn); Stack(-1);
                        }
                        else
                        {
                            OpU16(JsOp.GetProp, ConstName(((Identifier)link.Property).Name)); Stack(-1);
                        }
                    }
                    break;
                }

                case MemberExpr m:
                {
                    CompileExpr(m.Object);
                    if (m.Computed)
                    {
                        CompileExpr(m.Property);
                        Op(JsOp.GetPropDyn); Stack(-1);
                    }
                    else
                    {
                        OpU16(JsOp.GetProp, ConstName(((Identifier)m.Property).Name)); Stack(-1);
                    }
                    break;
                }

                case FunctionExpr f:
                {
                    var info = new JsFunctionInfo { Body = f, ParamNames = ParamNames(f.Params) };
                    OpU16(JsOp.MakeFunc, Const(info)); Stack(1);
                    break;
                }

                case ArrayExpr arr:
                {
                    Op(JsOp.NewArray); Stack(1);
                    int index = 0;
                    foreach (var elem in arr.Elements)
                    {
                        if (elem != null)
                        {
                            CompileExpr(elem);
                            OpU16(JsOp.ArrayPut, index); Stack(-1);
                        }
                        index++;
                    }
                    OpU16(JsOp.ArrayFinish, index);
                    break;
                }

                case ObjectExpr o:
                {
                    Op(JsOp.NewObject); Stack(1);
                    foreach (var prop in o.Properties)
                    {
                        switch (prop.Key)
                        {
                            case Identifier id:
                                CompileExpr(prop.Value);
                                OpU16(JsOp.PutProp, ConstName(id.Name)); Stack(-1);
                                break;
                            case StringLiteral s:
                                CompileExpr(prop.Value);
                                OpU16(JsOp.PutProp, ConstName(s.Value)); Stack(-1);
                                break;
                            default:
                                CompileExpr(prop.Key);
                                CompileExpr(prop.Value);
                                Op(JsOp.PutPropDyn); Stack(-2);
                                break;
                        }
                    }
                    break;
                }

                case RegexLiteral rx:
                {
                    var info = new JsRegexInfo { Pattern = rx.Pattern, Flags = rx.Flags };
                    OpU16(JsOp.NewRegex, Const(info)); Stack(1);
                    break;
                }

                case VoidExpr v:
                    CompileExpr(v.Argument);
                    Op(JsOp.Pop); Stack(-1);
                    Op(JsOp.LdUndef); Stack(1);
                    break;

                case TypeofExpr t2:
                {
                    if (t2.Argument is Identifier id)
                    {
                        var (siteK, _) = Site(id.Name);
                        OpU16(JsOp.TypeofName, siteK); Stack(1);
                    }
                    else
                    {
                        CompileExpr(t2.Argument);
                        OpB2(JsOp.Unary, (byte)JsBinOp.Typeof, 0);
                    }
                    break;
                }

                case DeleteExpr d:
                    CompileDelete(d);
                    break;

                case InExpr i:
                    CompileExpr(i.Left);
                    CompileExpr(i.Right);
                    Op(JsOp.OpIn); Stack(-1);
                    break;

                case InstanceofExpr ins:
                    CompileExpr(ins.Left);
                    CompileExpr(ins.Right);
                    Op(JsOp.OpInstanceof); Stack(-1);
                    break;

                default:
                    OpU16(JsOp.RuntimeError, Const($"Unknown expression: {expr.GetType().Name}"));
                    Op(JsOp.LdUndef); Stack(1);
                    break;
            }
        }

        private void CompileAssignment(AssignmentExpr a)
        {
            if (a.Left is Identifier ident)
            {
                var (siteK, _) = Site(ident.Name);
                OpU16(JsOp.PrepAssign, siteK);

                if (a.Operator != "=")
                {
                    // §11.13.2: old value read after the reference is
                    // prepared, RHS after that
                    OpU16(JsOp.LdName, siteK); Stack(1);
                    CompileExpr(a.Right);
                    OpB1(JsOp.Compound, (byte)CompoundOpOf(a.Operator)); Stack(-1);
                }
                else
                {
                    CompileExpr(a.Right);
                }

                if (ident.Name == "location")
                {
                    // NavIfString: i32 jump past the store when it navigates
                    _code.Add((byte)JsOp.NavIfString);
                    int nav = Here;
                    _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);
                    OpU16(JsOp.StorePrepared, siteK); Stack(-1); Stack(1);
                    Patch(nav, Here);
                }
                else
                {
                    OpU16(JsOp.StorePrepared, siteK); Stack(-1); Stack(1);
                }
                return;
            }

            if (a.Left is MemberExpr member)
            {
                // fused computed store: obj[key] = rhs with identifier
                // object and key — the store superinstruction pulls both
                // from frame cells (must run BEFORE the generic paths,
                // which evaluate the object up-front)
                if (a.Operator == "=" && member.Computed && !IsWindowishObject(member) &&
                    member.Object is Identifier fso && member.Property is Identifier fsk)
                {
                    var (fobjK, _) = Site(fso.Name);
                    var (fkeyK, _) = Site(fsk.Name);
                    int fobjCell = NewCell(), fkeyCell = NewCell();
                    OpU16(JsOp.LdName, fobjK); Stack(1);
                    OpU16(JsOp.SpillValue, fobjCell); Stack(-1);
                    OpU16(JsOp.LdName, fkeyK); Stack(1);
                    OpU16(JsOp.SpillValue, fkeyCell); Stack(-1);
                    CompileExpr(a.Right);              // [value]
                    _code.Add((byte)JsOp.SetPropCells);
                    _code.Add((byte)fobjCell);
                    _code.Add((byte)(fobjCell >> 8));
                    _code.Add((byte)fkeyCell);
                    _code.Add((byte)(fkeyCell >> 8));
                    return;
                }

                bool computed = member.Computed;
                int nameK = computed ? -1 : ConstName(((Identifier)member.Property).Name);

                // evaluate the object exactly once (side effects must not double)
                CompileExpr(member.Object);

                if (!computed && a.Operator == "=")
                {
                    CompileExpr(a.Right);
                    if (IsWindowishLocation(member, nameK))
                    {
                        int nav = EmitNavMember(nameK);
                        OpU16(JsOp.SetProp, nameK); Stack(-2); Stack(1);
                        Patch(nav, Here);
                    }
                    else
                    {
                        OpU16(JsOp.SetProp, nameK); Stack(-2); Stack(1);
                    }
                    return;
                }

                if (!computed && a.Operator != "=")
                {
                    // [obj] → [obj, old]
                    Op(JsOp.Dup); Stack(1);
                    OpU16(JsOp.GetProp, nameK); Stack(-1);
                    CompileExpr(a.Right);
                    OpB1(JsOp.Compound, (byte)CompoundOpOf(a.Operator)); Stack(-1);
                    // [obj, new]
                    if (IsWindowishLocation(member, nameK))
                    {
                        int nav = EmitNavMember(nameK);
                        OpU16(JsOp.SetProp, nameK); Stack(-2); Stack(1);
                        Patch(nav, Here);
                    }
                    else
                    {
                        OpU16(JsOp.SetProp, nameK); Stack(-2); Stack(1);
                    }
                    return;
                }

                // computed member: `obj[key] = rhs` — evaluate object once,
                // key, then RHS; store through the computed name
                if (a.Operator == "=")
                {
                    CompileExpr(member.Property);      // [obj, key]
                    CompileExpr(a.Right);              // [obj, key, value]
                    if (IsWindowishObject(member))
                    {
                        int nav = EmitNavMemberDyn();  // peek; may navigate
                        Op(JsOp.SetPropDyn); Stack(-3); Stack(1);
                        Patch(nav, Here);
                    }
                    else
                    {
                        Op(JsOp.SetPropDyn); Stack(-3); Stack(1);
                    }
                    return;
                }

                // computed compound member: keep [obj, key] in frame cells
                // across the RHS, read the old value, fold
                int objCell = NewCell(), keyCell = NewCell();
                CompileExpr(member.Property);          // [obj, key]
                OpU16(JsOp.SpillValue, keyCell); Stack(-1);   // [obj]
                OpU16(JsOp.SpillValue, objCell); Stack(-1);   // []
                OpU16(JsOp.LoadValue, objCell); Stack(1);     // [obj]
                OpU16(JsOp.LoadValue, keyCell); Stack(1);     // [obj, key]
                Op(JsOp.GetPropDynKeep); Stack(-1);           // [obj, old]
                CompileExpr(a.Right);
                OpB1(JsOp.Compound, (byte)CompoundOpOf(a.Operator)); Stack(-1);
                int resultCell = NewCell();
                OpU16(JsOp.SpillValue, resultCell); Stack(-1);
                Op(JsOp.Pop); Stack(-1);   // drop the kept object — the store reloads it from the cell
                if (IsWindowishObject(member))
                {
                    // key may be "location" at run time
                    OpU16(JsOp.LoadValue, objCell); Stack(1);
                    OpU16(JsOp.LoadValue, keyCell); Stack(1);
                    OpU16(JsOp.LoadValue, resultCell); Stack(1);
                    int nav = EmitNavMemberDyn();
                    OpU16(JsOp.LoadValue, objCell); Stack(1);
                    OpU16(JsOp.LoadValue, keyCell); Stack(1);
                    OpU16(JsOp.LoadValue, resultCell); Stack(1);
                    Op(JsOp.SetPropDyn); Stack(-3); Stack(1);
                    Patch(nav, Here);
                }
                else
                {
                    OpU16(JsOp.LoadValue, objCell); Stack(1);
                    OpU16(JsOp.LoadValue, keyCell); Stack(1);
                    OpU16(JsOp.LoadValue, resultCell); Stack(1);
                    Op(JsOp.SetPropDyn); Stack(-3); Stack(1);
                }
                return;
            }

            OpU16(JsOp.RuntimeError, Const("Invalid left side in assignment"));
            Op(JsOp.LdUndef); Stack(1);
        }

        /// <summary>Compile-time shape of `window.location = "url"` style
        /// navigation targets (non-computed, windowish object).</summary>
        private static bool IsWindowishLocation(MemberExpr member, int nameK)
        {
            if (member.Computed) return false;
            if (member.Object is not Identifier objId) return false;
            if (objId.Name is not ("window" or "document" or "self" or "top" or "parent")) return false;
            return true;   // name is static; the op checks == "location"
        }

        /// <summary>NavMemberIfString: u16 nameK + i32 jump target. Returns
        /// the i32 operand position for patching.</summary>
        private int EmitNavMember(int nameK)
        {
            _code.Add((byte)JsOp.NavMemberIfString);
            _code.Add((byte)nameK);
            _code.Add((byte)(nameK >> 8));
            int at = Here;
            _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);
            return at;
        }

        /// <summary>NavMemberDynIfString: i32 jump target.</summary>
        private int EmitNavMemberDyn()
        {
            _code.Add((byte)JsOp.NavMemberDynIfString);
            int at = Here;
            _code.Add(0); _code.Add(0); _code.Add(0); _code.Add(0);
            return at;
        }

        private static bool IsWindowishObject(MemberExpr member) =>
            !member.Computed && member.Object is Identifier objId &&
            objId.Name is "window" or "document" or "self" or "top" or "parent";

        private void CompileUnary(UnaryExpr u)
        {
            if (u.Operator == "typeof" && u.Argument is Identifier id)
            {
                var (siteK, _) = Site(id.Name);
                OpU16(JsOp.TypeofName, siteK); Stack(1);
                return;
            }

            switch (u.Operator)
            {
                case "delete":
                    CompileDelete(new DeleteExpr(u.Argument));
                    return;
                case "void":
                    CompileExpr(u.Argument);
                    Op(JsOp.Pop); Stack(-1);
                    Op(JsOp.LdUndef); Stack(1);
                    return;
            }

            CompileExpr(u.Argument);
            var sub = u.Operator switch
            {
                "!" => JsBinOp.Not,
                "~" => JsBinOp.BitNot,
                "+" => JsBinOp.Plus,
                "-" => JsBinOp.Minus,
                "typeof" => JsBinOp.Typeof,
                _ => JsBinOp.Plus,
            };
            OpB2(JsOp.Unary, (byte)sub, 0);
        }

        private void CompileUpdate(UpdateExpr up)
        {
            var sub = up.Operator == "++" ? JsBinOp.Inc : JsBinOp.Dec;
            byte prefix = (byte)(up.Prefix ? 1 : 0);

            if (up.Argument is Identifier id)
            {
                var (siteK, _) = Site(id.Name);
                OpB2U16(JsOp.UpdateName, (byte)sub, prefix, siteK); Stack(1);
                return;
            }

            if (up.Argument is MemberExpr member)
            {
                CompileExpr(member.Object);
                if (member.Computed)
                {
                    CompileExpr(member.Property);
                    OpB2U16(JsOp.UpdateProp, (byte)sub, prefix, 0xFFFF); Stack(-1); Stack(1);
                }
                else
                {
                    int nameK = ConstName(((Identifier)member.Property).Name);
                    OpB2U16(JsOp.UpdateProp, (byte)sub, prefix, nameK); Stack(-1); Stack(1);
                }
                return;
            }

            OpU16(JsOp.RuntimeError, Const("Invalid operand for ++/--"));
            Op(JsOp.LdUndef); Stack(1);
        }

        private void CompileCall(CallExpr call)
        {
            if (call.Callee is MemberExpr member)
            {
                CompileExpr(member.Object);
                if (member.Computed)
                {
                    CompileExpr(member.Property);
                    Op(JsOp.GetPropDynKeep); Stack(-1);   // [obj, callee]
                }
                else
                {
                    Op(JsOp.Dup); Stack(1);
                    OpU16(JsOp.GetProp, ConstName(((Identifier)member.Property).Name)); Stack(-1);
                }
                foreach (var arg in call.Arguments) CompileExpr(arg);
                OpU16(JsOp.CallMethod, call.Arguments.Count);
                Stack(-(call.Arguments.Count + 1)); Stack(1);
                return;
            }

            CompileExpr(call.Callee);
            foreach (var arg in call.Arguments) CompileExpr(arg);
            string name = call.Callee switch
            {
                Identifier id => id.Name,
                MemberExpr m when !m.Computed => RenderCalleeName(m),
                _ => "expression",
            };
            int nameK = name == "expression" ? Const("expression") : ConstName(name);
            _code.Add((byte)JsOp.Call);
            _code.Add((byte)call.Arguments.Count);
            _code.Add((byte)(call.Arguments.Count >> 8));
            _code.Add((byte)nameK);
            _code.Add((byte)(nameK >> 8));
            Stack(-(call.Arguments.Count + 1)); Stack(1);
        }

        private static string RenderCalleeName(MemberExpr m) =>
            RenderCalleeExpr(m.Object) + "." + ((Identifier)m.Property).Name;

        private static string RenderCalleeExpr(Expr e) => e switch
        {
            Identifier id => id.Name,
            MemberExpr m when !m.Computed => RenderCalleeExpr(m.Object) + "." + ((Identifier)m.Property).Name,
            _ => "expression",
        };

        private void CompileNew(NewExpr newExpr)
        {
            CompileExpr(newExpr.Callee);
            foreach (var arg in newExpr.Arguments) CompileExpr(arg);
            string name = newExpr.Callee is Identifier or MemberExpr
                ? RenderCalleeExpr(newExpr.Callee)
                : "expression";
            int nameK = name == "expression" ? Const("expression") : ConstName(name);
            _code.Add((byte)JsOp.New);
            _code.Add((byte)newExpr.Arguments.Count);
            _code.Add((byte)(newExpr.Arguments.Count >> 8));
            _code.Add((byte)nameK);
            _code.Add((byte)(nameK >> 8));
            Stack(-newExpr.Arguments.Count); Stack(1);
        }

        private void CompileDelete(DeleteExpr d)
        {
            if (d.Argument is Identifier ident)
            {
                var (siteK, _) = Site(ident.Name);
                OpU16(JsOp.DelName, siteK); Stack(1);
                return;
            }
            if (d.Argument is MemberExpr member)
            {
                CompileExpr(member.Object);
                if (member.Computed)
                {
                    CompileExpr(member.Property);
                    Op(JsOp.DelPropDyn); Stack(-1);
                }
                else
                {
                    OpU16(JsOp.DelProp, ConstName(((Identifier)member.Property).Name)); Stack(-1);
                }
                Stack(1);
                return;
            }
            CompileExpr(d.Argument);
            Op(JsOp.Pop); Stack(-1);
            Op(JsOp.LdTrue); Stack(1);
        }

        private static string[] ParamNames(IReadOnlyList<Identifier> ps)
        {
            var names = new string[ps.Count];
            for (int i = 0; i < names.Length; i++) names[i] = ps[i].Name;
            return names;
        }

        private static JsBinOp BinOpOf(string op) => op switch
        {
            "+" => JsBinOp.Add, "-" => JsBinOp.Sub, "*" => JsBinOp.Mul,
            "/" => JsBinOp.Div, "%" => JsBinOp.Mod,
            "&" => JsBinOp.BitAnd, "|" => JsBinOp.BitOr, "^" => JsBinOp.BitXor,
            "<<" => JsBinOp.Shl, ">>" => JsBinOp.Shr, ">>>" => JsBinOp.UShr,
            "==" => JsBinOp.Eq, "!=" => JsBinOp.Ne,
            "===" => JsBinOp.Seq, "!==" => JsBinOp.Sne,
            "<" => JsBinOp.Lt, ">" => JsBinOp.Gt, "<=" => JsBinOp.Le, ">=" => JsBinOp.Ge,
            _ => JsBinOp.Add,
        };

        private static JsBinOp CompoundOpOf(string op) => op switch
        {
            "+=" => JsBinOp.Add, "-=" => JsBinOp.Sub, "*=" => JsBinOp.Mul,
            "/=" => JsBinOp.Div, "%=" => JsBinOp.Mod,
            "<<=" => JsBinOp.Shl, ">>=" => JsBinOp.Shr, ">>>=" => JsBinOp.UShr,
            "&=" => JsBinOp.BitAnd, "|=" => JsBinOp.BitOr, "^=" => JsBinOp.BitXor,
            _ => JsBinOp.Add,
        };
    }
}
