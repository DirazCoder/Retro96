using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using EmitLabel = System.Reflection.Emit.Label;

namespace Retro96.Engine.Vbs;

/// <summary>Compiled JIT entry point: runs the frame from f.Pc to
/// completion. Exceptions propagate; the caller (VbsVm.RunJitLoop)
/// dispatches them through the same handler-region table the VM uses and
/// re-enters here at the handler pc — the frame's own arrays hold all
/// state, so resumption is exact (and on-stack replacement is free: the
/// entry switch lands at the loop head with the live stack).</summary>
internal delegate void VbsJitEntry(VbsInterpreter interp, VbsVmFrame f);

/// <summary>
/// The JIT tier (phase 3): a TEMPLATE JIT — one DynamicMethod per
/// procedure, IL emitted per bytecode op of the same VbsProcCode the VM
/// runs. The emitted code operates on the VM's own frame (same stack
/// array, same cells, same pending-invoke stack, same countdown), so:
///
///   • an exception at any point unwinds to VbsVm.RunJitLoop, which
///     dispatches through the compile-time handler table exactly like the
///     VM's RunLoop and re-enters the compiled code at the handler pc —
///     there is no state left in IL locals the VM cannot resume;
///   • the timeout countdown keeps ticking through the same Tick();
///   • OSR is free: when a VM frame's loop back-edge crosses the
///     threshold, the VM sets f.Pc to the loop head and transfers into
///     the compiled entry — the entry switch lands at the loop head.
///
/// Hot shapes get guarded inline IL (constant loads, local slot access,
/// integral arithmetic with checked overflow falling back to VbsOps,
/// comparisons, branches); everything else is a call into VbsJitOps,
/// which mirrors the VM's case bodies and runs the same interpreter
/// helpers — coercion rules exist once.
///
/// Refusal, not failure: any opcode the emitter does not know refuses the
/// compilation (logged like VM fallbacks) and the procedure keeps running
/// on the VM forever. No function-pointer types (dotnet/runtime#136453);
/// catch blocks only (no filters).
/// </summary>
internal static class VbsJit
{
    // ── tier activity counters ───────────────────────────────────────────
    internal static long StatCompiles;
    internal static long StatCompiled;
    internal static long StatRefused;
    internal static long StatCompiledRuns;
    internal static long StatOsr;

    internal static void ResetStats()
    {
        System.Threading.Interlocked.Exchange(ref StatCompiles, 0);
        System.Threading.Interlocked.Exchange(ref StatCompiled, 0);
        System.Threading.Interlocked.Exchange(ref StatRefused, 0);
        System.Threading.Interlocked.Exchange(ref StatCompiledRuns, 0);
        System.Threading.Interlocked.Exchange(ref StatOsr, 0);
    }

    /// <summary>Procedures this small are not worth a DynamicMethod (the
    /// compile costs more than the body ever will) — the AST walker's
    /// direct statement dispatch beats both the VM's per-op loop and the
    /// JIT's entry/frame machinery at this size. Skipped in test mode
    /// (threshold 1) so differential tests compile everything.</summary>
    internal const int MinCompilableCodeBytes = 64;

    public static VbsJitEntry? GetOrCompile(VbsProcCode code)
    {
        if (code.JitEntry is { } cached) return cached;
        if (code.JitTried) return null;
        System.Threading.Interlocked.Increment(ref StatCompiles);
        try
        {
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                throw new VbsJitRefusalException("dynamic code not supported by the runtime");
            if (VbsTierOptions.JitHotThreshold != 1 && code.Code.Length < MinCompilableCodeBytes)
                throw new VbsJitRefusalException(
                    $"tiny body ({code.Code.Length} bytes) — the AST walker wins",
                    favorsAst: true);
            if (VbsTierOptions.JitHotThreshold != 1 && IsCallForwardingBody(code))
                throw new VbsJitRefusalException(
                    "call-forwarding body — the interpreter's call path is cheaper",
                    favorsAst: true);
            if (VbsTierOptions.JitHotThreshold != 1 && IsBuiltinDenseBody(code))
                throw new VbsJitRefusalException(
                    "builtin-call-dense body — the VM's op loop wins");
            var entry = new Emitter(code).Emit();
            code.JitEntry = entry;
            System.Threading.Interlocked.Increment(ref StatCompiled);
            return entry;
        }
        catch (VbsJitRefusalException ex)
        {
            code.JitTried = true;
            code.JitRefusal = ex.Message;
            if (ex.FavorsAst) code.RunOnAst = true;
            VbsCompileStats.RecordRefusal(code.DebugName, ex.Message);
            System.Threading.Interlocked.Increment(ref StatRefused);
            return null;
        }
        catch (Exception ex)
        {
            code.JitTried = true;
            code.JitRefusal = $"emission failed: {ex.GetType().Name}: {ex.Message}" +
                (Environment.GetEnvironmentVariable("VBSJIT_TRACE") == "1" ? $"\n{ex.StackTrace}" : "");
            VbsCompileStats.RecordRefusal(code.DebugName, code.JitRefusal);
            System.Threading.Interlocked.Increment(ref StatRefused);
            return null;
        }
    }

    internal sealed class VbsJitRefusalException : Exception
    {
        /// <summary>True for refusals where the refusing shape runs faster
        /// on the AST walker than on the VM (tiny / call-forwarding bodies)
        /// — the procedure is routed back to the reference tier.</summary>
        public bool FavorsAst { get; }

        public VbsJitRefusalException(string reason, bool favorsAst = false) : base(reason) =>
            FavorsAst = favorsAst;
    }

    /// <summary>True when a body's op mix is dominated by procedure calls
    /// that forward to RunProcedureCells — the JIT's per-op machinery adds
    /// cost without removing any (the callee runs its own tier), so those
    /// bodies stay on the lower tier. Measured on the byref/numeric bench
    /// shapes; skipped in test mode so differential tests compile them.</summary>
    private static bool IsCallForwardingBody(VbsProcCode code)
    {
        int total = 0, calls = 0, arith = 0;
        var buf = code.Code;
        int pc = 0;
        while (pc < buf.Length)
        {
            var op = (VbsOp)buf[pc];
            total++;
            switch (op)
            {
                case VbsOp.Invoke:
                case VbsOp.InvokeGo:
                case VbsOp.InvokeMember:
                case VbsOp.InvokeWith:
                case VbsOp.ArgCellLocal:
                case VbsOp.ArgCellExpr:
                case VbsOp.ArgVal:
                    calls++;
                    break;
                case VbsOp.Add: case VbsOp.Sub: case VbsOp.Mul: case VbsOp.Div:
                case VbsOp.IntDiv: case VbsOp.Mod: case VbsOp.Pow: case VbsOp.Cmp:
                case VbsOp.LdLocal: case VbsOp.StLocal:
                    arith++;
                    break;
            }
            pc += 1 + VbsBytecode.OperandSize(op);
        }
        return total > 0 && calls >= 4 && calls * 10 > total * 4 && arith * 10 < total * 2;
    }

    /// <summary>True when a body's op mix is dominated by builtin function
    /// calls (conversions, string ops) the fusion peephole cannot cross —
    /// every such statement pays the JIT's per-op frame machinery without
    /// gaining anything over the VM's compact op loop. Measured on the
    /// bench shapes: builtin/string bodies land at 8-9% builtin-invoke
    /// density and run 8-38% faster left on the VM; call- and member-
    /// dominated bodies (byref, dom) sit at 0% and the JIT wins. Skipped in
    /// test mode so differential suites compile everything.</summary>
    private static bool IsBuiltinDenseBody(VbsProcCode code)
    {
        var buf = code.Code;
        var consts = code.Constants;
        int pc = 0, total = 0, builtinInvokes = 0;
        while (pc < buf.Length)
        {
            var op = (VbsOp)buf[pc];
            if (op == VbsOp.Invoke)
            {
                var name = consts[buf[pc + 1] | (buf[pc + 2] << 8)] as string;
                if (name != null && VbsBuiltins.Table.ContainsKey(name))
                    builtinInvokes++;
            }
            total++;
            pc += 1 + VbsBytecode.OperandSize(op);
        }
        return builtinInvokes >= 6 && builtinInvokes * 20 > total;   // > 5% density
    }

    // ═════════════════════════════════════════════════════════════════════

    private sealed class Emitter
    {
        private readonly VbsProcCode _code;
        private readonly byte[] _buf;
        private readonly object?[] _consts;
        private readonly ILGenerator _il;
        private readonly Dictionary<int, EmitLabel> _labels = new();
        private readonly SortedSet<int> _entryPoints = new();

        // locals
        private readonly LocalBuilder _v1;        // VbsVariant scratch
        private readonly LocalBuilder _vl;        // VbsVariant left
        private readonly LocalBuilder _vr;        // VbsVariant right
        private readonly LocalBuilder _vdA;       // double scratch (cmp/pow)
        private readonly LocalBuilder _vdB;       // double scratch (cmp)
        private readonly LocalBuilder _sum;       // long
        private readonly LocalBuilder _rec;       // VbsVmFrame.InvokeRecord
        private readonly LocalBuilder _cell;      // VbsCell
        private readonly LocalBuilder _slots;     // VbsCell?[]
        private readonly LocalBuilder _constsLocal;
        private readonly LocalBuilder _entryPc;
        private readonly LocalBuilder _loopSt;      // VbsLoopState (inline For head/tail)

        private static readonly FieldInfo FiStack = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Stack))!;
        private static readonly FieldInfo FiSp = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Sp))!;
        private static readonly FieldInfo FiPc = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Pc))!;
        private static readonly FieldInfo FiSpill = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Spill))!;
        private static readonly FieldInfo FiFrame = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Frame))!;
        private static readonly FieldInfo FiSlots = typeof(VbsFrame).GetField(nameof(VbsFrame.Slots))!;

        private static readonly MethodInfo MiOfShort = typeof(VbsVariant).GetMethod(
            nameof(VbsVariant.Of), new[] { typeof(short) })!;
        private static readonly MethodInfo MiOfBool = typeof(VbsVariant).GetMethod(
            nameof(VbsVariant.Of), new[] { typeof(bool) })!;
        private static readonly MethodInfo MiFromLong = typeof(VbsVariant).GetMethod(
            nameof(VbsVariant.FromLong))!;
        private static readonly MethodInfo MiFromArithmetic = typeof(VbsVariant).GetMethod(
            nameof(VbsVariant.FromArithmetic))!;
        private static readonly MethodInfo MiIsCond = typeof(VbsVariant).GetMethod(
            nameof(VbsVariant.IsConditionTrue))!;
        private static readonly MethodInfo MiIsIntegral = typeof(VbsVariant).GetProperty(
            nameof(VbsVariant.IsIntegralSubtype),
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetMethod!;
        private static readonly MethodInfo MiMathIntegral = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.MathIntegralValue))!;
        private static readonly MethodInfo MiIsDoubleArithPair = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsDoubleArithPair))!;
        private static readonly MethodInfo MiIsDoubleCmpPair = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsDoubleCmpPair))!;
        private static readonly MethodInfo MiIsNumericRawPair = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsNumericRawPair))!;
        private static readonly MethodInfo MiToDoubleRaw = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.ToDoubleRaw))!;
        private static readonly MethodInfo MiFromRawDouble = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.FromRawDouble))!;
        private static readonly MethodInfo MiIsDouble = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsDouble))!;
        private static readonly MethodInfo MiIsDoubleOrIntegral = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsDoubleOrIntegral))!;
        private static readonly MethodInfo MiIsNumericRaw = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.IsNumericRaw))!;
        private static readonly MethodInfo MiHasFloatRaw = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.HasFloatRaw))!;
        private static readonly MethodInfo MiLoadLocalValue = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.LoadLocalValue))!;
        private static readonly MethodInfo MiStoreLocalValue = typeof(VbsJitOps).GetMethod(
            nameof(VbsJitOps.StoreLocalValue))!;
        private static readonly MethodInfo MiPow = typeof(Math).GetMethod(nameof(Math.Pow))!;
        private static readonly MethodInfo MiIsNaN = typeof(double).GetMethod(nameof(double.IsNaN))!;
        private static readonly MethodInfo MiIsInf = typeof(double).GetMethod(nameof(double.IsInfinity))!;

        // ── inline For head/tail (fast-kind integral loops) ─────────────
        private static readonly System.Reflection.BindingFlags AllInst =
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance;
        private static readonly FieldInfo FiLoops = typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Loops))!;
        private static readonly FieldInfo FiLpCtrl = typeof(VbsLoopState).GetField(nameof(VbsLoopState.Control), AllInst)!;
        private static readonly FieldInfo FiLpInit = typeof(VbsLoopState).GetField(nameof(VbsLoopState.Initialized), AllInst)!;
        private static readonly FieldInfo FiLpKind = typeof(VbsLoopState).GetField(nameof(VbsLoopState.FastKind), AllInst)!;
        private static readonly FieldInfo FiLpAsc = typeof(VbsLoopState).GetField(nameof(VbsLoopState.FastAsc), AllInst)!;
        private static readonly FieldInfo FiLpTo = typeof(VbsLoopState).GetField(nameof(VbsLoopState.FastTo), AllInst)!;
        private static readonly FieldInfo FiLpStep = typeof(VbsLoopState).GetField(nameof(VbsLoopState.FastStep), AllInst)!;
        private static readonly FieldInfo FiCountdown = typeof(VbsInterpreter).GetField("_checkCountdown", AllInst)!;
        private static readonly MethodInfo MiVType = typeof(VbsVariant).GetProperty(nameof(VbsVariant.Type))!.GetMethod!;
        private static readonly FieldInfo FiVRaw = typeof(VbsVariant).GetField("_raw", AllInst)!;
        private static readonly MethodInfo MiCellGet = typeof(VbsCell).GetProperty(nameof(VbsCell.Value))!.GetMethod!;
        private static readonly MethodInfo MiCellSet = typeof(VbsCell).GetProperty(nameof(VbsCell.Value))!.SetMethod!;
        private static readonly MethodInfo MiTick = typeof(Emitter).GetMethod(nameof(TickHelper),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly MethodInfo MiForCmpExit = typeof(VbsJitOps).GetMethod(nameof(VbsJitOps.ForCmpExit))!;
        private static readonly MethodInfo MiForStepExit = typeof(VbsJitOps).GetMethod(nameof(VbsJitOps.ForStepExit))!;
        private static readonly MethodInfo MiTopPending = typeof(VbsVmFrame)
            .GetProperty(nameof(VbsVmFrame.TopPending))!.GetMethod!;

        private readonly DynamicMethod _dm;
        private readonly MethodBuilder? _dumpMethod;
        private readonly PersistedAssemblyBuilder? _dumpAsm;

        public Emitter(VbsProcCode code)
        {
            _code = code;
            _buf = code.Code;
            _consts = code.Constants;

            string? dumpDir = Environment.GetEnvironmentVariable("VBSJIT_DUMP");
            if (dumpDir != null)
            {
                var ab = new PersistedAssemblyBuilder(
                    new AssemblyName("vbsjitdump"), typeof(object).Assembly);
                var mod = ((AssemblyBuilder)ab).DefineDynamicModule("vbsjitdump.dll");
                var type = mod.DefineType("Dump", TypeAttributes.Public | TypeAttributes.Abstract
                    | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit);
                _dumpMethod = type.DefineMethod("Entry_" + code.DebugName,
                    MethodAttributes.Public | MethodAttributes.Static,
                    typeof(void),
                    new[] { typeof(VbsInterpreter), typeof(VbsVmFrame) });
                _dumpAsm = ab;
                _dm = null!;
                _il = _dumpMethod.GetILGenerator();
                _dumpType = type;
            }
            else
            {
                _dm = new DynamicMethod(
                    "vbsjit_" + (code.DebugName ?? "?"), typeof(void),
                    new[] { typeof(VbsInterpreter), typeof(VbsVmFrame) }, typeof(VbsJit).Module,
                    skipVisibility: true);
                _il = _dm.GetILGenerator();
            }

            _v1 = _il.DeclareLocal(typeof(VbsVariant));
            _vl = _il.DeclareLocal(typeof(VbsVariant));
            _vr = _il.DeclareLocal(typeof(VbsVariant));
            _vdA = _il.DeclareLocal(typeof(double));
            _vdB = _il.DeclareLocal(typeof(double));
            _sum = _il.DeclareLocal(typeof(long));
            _rec = _il.DeclareLocal(typeof(VbsVmFrame.InvokeRecord));
            _cell = _il.DeclareLocal(typeof(VbsCell));
            _slots = _il.DeclareLocal(typeof(VbsCell?[]));
            _constsLocal = _il.DeclareLocal(typeof(object?[]));
            _entryPc = _il.DeclareLocal(typeof(int));
            _loopSt = _il.DeclareLocal(typeof(VbsLoopState));
        }

        private readonly TypeBuilder? _dumpType;

        public VbsJitEntry Emit()
        {
            CollectEntryPoints();
            EmitEntrySwitch();
            var capStr = Environment.GetEnvironmentVariable("VBSJIT_MAXOPS");
            if (capStr != null && int.TryParse(capStr, out int cap))
            {
                // diagnostic: emit only the first `cap` ops
                int p = 0, n = 0;
                while (p < _buf.Length)
                {
                    var op = (VbsOp)_buf[p];
                    int opnd = p + 1;
                    if (_labels.TryGetValue(p, out var l0))
                        _il.MarkLabel(l0);
                    if (n++ < cap)
                        EmitOp(op, opnd, p);
                    p = opnd + VbsBytecode.OperandSize(op);
                }
                if (_labels.TryGetValue(_buf.Length, out var endL))
                    _il.MarkLabel(endL);
                _il.Emit(OpCodes.Ret);
            }
            else
            {
                EmitBody();
            }
            if (_dumpAsm != null)
            {
                _dumpType!.CreateType();
                string dir = Environment.GetEnvironmentVariable("VBSJIT_DUMP")!;
                Directory.CreateDirectory(dir);
                _dumpAsm.Save(Path.Combine(dir, "vbsjitdump.dll"));
                throw new VbsJitRefusalException("dumped");
            }
            return (VbsJitEntry)_dm.CreateDelegate(typeof(VbsJitEntry));
        }

        // ── entry points / labels ────────────────────────────────────────

        private void CollectEntryPoints()
        {
            _entryPoints.Add(0);
            int pc = 0;
            while (pc < _buf.Length)
            {
                var op = (VbsOp)_buf[pc];
                int opnd = pc + 1;
                switch (op)
                {
                    case VbsOp.Jmp:
                    case VbsOp.JmpTrue:
                    case VbsOp.JmpFalse:
                    case VbsOp.LoopBackedge:
                        _entryPoints.Add(I32(opnd));
                        break;
                    case VbsOp.ExitDo:
                    case VbsOp.ExitFor:
                        _entryPoints.Add(I32(opnd));
                        break;
                    case VbsOp.ForCmp:
                    case VbsOp.ForStep:
                    case VbsOp.ForEachInit:
                    case VbsOp.ForEachNext:
                        _entryPoints.Add(I32(opnd + 2));
                        break;
                }
                pc = opnd + VbsBytecode.OperandSize(op);
            }
            foreach (var h in _code.Handlers)
            {
                _entryPoints.Add(h.Start);
                _entryPoints.Add(h.Target);
            }
            // The last statement's region target (and ExitProc-adjacent
            // targets) can be past the end — completion.
            _entryPoints.Add(_buf.Length);
            foreach (int e in _entryPoints)
                _labels[e] = _il.DefineLabel();
        }

        private void EmitEntrySwitch()
        {
            // _consts = f.Code.Constants
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, typeof(VbsVmFrame).GetField(nameof(VbsVmFrame.Code))!);
            _il.Emit(OpCodes.Ldfld, typeof(VbsProcCode).GetField(nameof(VbsProcCode.Constants))!);
            _il.Emit(OpCodes.Stloc, _constsLocal);

            // t = f.Pc
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiPc);
            _il.Emit(OpCodes.Stloc, _entryPc);

            var entries = new List<int>(_entryPoints);
            int min = entries[0], max = entries[^1];
            if (max - min <= entries.Count * 4)
            {
                // dense: switch table
                EmitLabel[] table = new EmitLabel[max - min + 1];
                for (int i = 0; i < table.Length; i++)
                    table[i] = _labels.TryGetValue(i + min, out var lab)
                        ? lab
                        : _labels[0];   // unreachable pads reuse entry 0's label
                _il.Emit(OpCodes.Ldloc, _entryPc);
                _il.Emit(OpCodes.Ldc_I4, min);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Switch, table);
            }
            else
            {
                foreach (int e in entries)
                {
                    _il.Emit(OpCodes.Ldloc, _entryPc);
                    _il.Emit(OpCodes.Ldc_I4, e);
                    _il.Emit(OpCodes.Beq, _labels[e]);
                }
            }
            // unknown pc: frame completed (past the end) or a bug — treat as
            // completion; the dispatcher never targets an unlabelled pc.
            _il.Emit(OpCodes.Ret);
        }

        private void EmitBody()
        {
            int p = 0;
            while (p < _buf.Length)
            {
                var op = (VbsOp)_buf[p];
                int opnd = p + 1;
                if (_labels.TryGetValue(p, out var l0))
                    _il.MarkLabel(l0);
                if (TryFuse(p, out int fusedLen))
                {
                    p += fusedLen;
                    continue;
                }
                EmitOp(op, opnd, p);
                p = opnd + VbsBytecode.OperandSize(op);
            }
            if (_labels.TryGetValue(_buf.Length, out var endL))
                _il.MarkLabel(endL);
            _il.Emit(OpCodes.Ret);
        }

        // ═════════════════════════════════════════════════════════════════
        // Peephole fusion: statement-level fast paths.
        //
        // The per-op template runs every operand through the frame stack
        // array (a 24-byte VbsVariant copy each way) and a per-op SetPc —
        // on arithmetic-heavy loops the walker's register-resident
        // expression evaluation still wins despite the inline operator
        // guards. The fusion peephole recognizes self-contained statement
        // shapes in the op stream —
        //
        //   local/spill/const operands -> guarded Add/Sub/Mul/IntDiv/Mod/
        //   Div/Pow/Cmp chains -> StLocal | JmpTrue | JmpFalse
        //
        // and emits them with operands in IL locals and constants as raw
        // ldc values: no frame-stack traffic, no per-op SetPc, and a
        // compare feeding a branch never materializes a Boolean variant.
        //
        // Safety rules, all enforced at match time:
        //   • the window is self-contained — it starts with pushes and its
        //     single consumer (store/branch) takes the relative stack depth
        //     back to base, so no outside operand is consumed and nothing
        //     is left staged;
        //   • no pc inside the window (except the first) is an entry point
        //     (branch target, loop head, handler-region boundary) — control
        //     never enters the middle, so the window is straight-line IL;
        //   • all window ops belong to one statement, so the single
        //     SetPc(window start) attributes any fault to the same handler
        //     region and resume target the per-op path would choose;
        //   • every runtime guard misses to the same VbsOps helper the
        //     per-op path calls, and loads/stores keep their
        //     name-resolution fallbacks — behaviour cannot diverge.
        // A fault mid-window leaves f.Sp at the statement base; every
        // Resume target resets it anyway (statement boundaries have both
        // stacks empty).
        // ═════════════════════════════════════════════════════════════════

        /// <summary>A fused operand reference (compile time only).</summary>
        private sealed class FRef
        {
            public const byte KSlot = 0, KSpill = 1, KConstI = 2, KConstD = 3, KLocal = 4, KCmp = 5;
            public byte Kind;
            public int Slot;          // KSlot / KSpill / KLocal(fv index)
            public string Name = "";  // KSlot
            public long I;            // KConstI
            public double D;          // KConstD
            public byte Cmp;          // KCmp: operator byte
            public FRef? L, R;        // KCmp: lazy compare operands
        }

        /// <summary>A planned emission step (compile time only).</summary>
        private sealed class FStep
        {
            public const byte LoadSlot = 0, LoadSpill = 1, Arith = 2, MatCmp = 3, Store = 4, Branch = 5;
            public byte Kind;
            public int Fv;                     // result local (Load*/Arith/MatCmp)
            public FRef A = null!, B = null!;  // Arith/MatCmp operands
            public VbsOp Op;                   // Arith
            public byte CmpOp;                 // MatCmp
            public FRef Src = null!;           // Store/Branch source
            public int Slot;                   // Store target
            public string Name = "";           // Store target
            public bool BrTrue;                // Branch polarity
            public EmitLabel Target = default; // Branch target
        }

        private const int FvPool = 12;
        private readonly LocalBuilder?[] _fv = new LocalBuilder?[FvPool];
        private int _fvTop;

        private LocalBuilder FvLocal(int i) =>
            _fv[i] ??= _il.DeclareLocal(typeof(VbsVariant));

        /// <summary>Matches a fused window starting at <paramref name="pc"/>.
        /// On success the plan has been EMITTED and length is the window's
        /// byte size; on failure nothing was emitted.</summary>
        private bool TryFuse(int pc, out int length)
        {
            length = 0;
            var first = (VbsOp)_buf[pc];
            if (first is not (VbsOp.LdLocal or VbsOp.Ldc or VbsOp.LdI16 or VbsOp.Load))
                return false;

            const int MaxSlots = 10, MaxOps = 48;
            var stack = new FRef[MaxSlots];
            var plan = new List<FStep>(8);
            int sp = 0, ops = 0, p = pc;
            _fvTop = 0;

            while (p < _buf.Length)
            {
                var op = (VbsOp)_buf[p];
                int opnd = p + 1;
                if (p != pc && _labels.ContainsKey(p))
                    return false;   // control enters mid-window
                if (++ops > MaxOps || sp >= MaxSlots && op is not (VbsOp.StLocal or VbsOp.JmpTrue or VbsOp.JmpFalse))
                    return false;

                switch (op)
                {
                    case VbsOp.LdLocal:
                    {
                        int slot = SlotAt(opnd);
                        if (slot < 0) return false;
                        stack[sp++] = new FRef { Kind = FRef.KSlot, Slot = slot, Name = NameAt(opnd + 2) };
                        break;
                    }
                    case VbsOp.LdI16:
                        stack[sp++] = new FRef { Kind = FRef.KConstI, I = (short)I16(opnd) };
                        break;
                    case VbsOp.Ldc:
                    {
                        if (_consts[U16(opnd)] is not VbsVariant c) return false;
                        switch (c.Type)
                        {
                            case VbVarType.Integer: case VbVarType.Long:
                            case VbVarType.Byte: case VbVarType.Boolean:
                                stack[sp++] = new FRef { Kind = FRef.KConstI, I = c.MathIntegralValue() };
                                break;
                            case VbVarType.Double:
                                // NaN literals cannot occur, but stay safe:
                                // the fused NaN rule assumes non-NaN consts.
                                if (double.IsNaN(c.RawDouble)) return false;
                                stack[sp++] = new FRef { Kind = FRef.KConstD, D = c.RawDouble };
                                break;
                            default:
                                return false;   // Single/String/Date/... stay per-op
                        }
                        break;
                    }
                    case VbsOp.Load:
                        stack[sp++] = new FRef { Kind = FRef.KSpill, Slot = U16(opnd) };
                        break;

                    case VbsOp.Add: case VbsOp.Sub: case VbsOp.Mul:
                    case VbsOp.IntDiv: case VbsOp.Mod: case VbsOp.Div: case VbsOp.Pow:
                    {
                        if (sp < 2) return false;
                        var a = stack[sp - 2];
                        var b = stack[sp - 1];
                        // both constants: constant folding is not this
                        // peephole's job — leave it to the per-op path
                        if (a.Kind is FRef.KConstI or FRef.KConstD &&
                            b.Kind is FRef.KConstI or FRef.KConstD)
                            return false;
                        a = PlanMaterialize(plan, a);
                        b = PlanMaterialize(plan, b);
                        if (a.Kind > FRef.KCmp || b.Kind > FRef.KCmp) return false;   // pool exhausted
                        if (_fvTop >= FvPool) return false;
                        int fv = _fvTop++;
                        plan.Add(new FStep { Kind = FStep.Arith, Fv = fv, A = a, B = b, Op = op });
                        stack[sp - 2] = new FRef { Kind = FRef.KLocal, Slot = fv };
                        sp--;
                        break;
                    }
                    case VbsOp.Cmp:
                    {
                        if (sp < 2) return false;
                        // lazy: no step yet — the consumer decides whether
                        // the compare becomes a raw branch or a variant
                        stack[sp - 2] = new FRef { Kind = FRef.KCmp, Cmp = _buf[opnd], L = stack[sp - 2], R = stack[sp - 1] };
                        sp--;
                        break;
                    }
                    case VbsOp.StLocal:
                    {
                        if (sp != 1) return false;
                        if ((_buf[opnd + 4] & 1) != 0) return false;   // Set assignment
                        int slot = SlotAt(opnd);
                        if (slot < 0) return false;
                        var src = PlanMaterialize(plan, stack[0]);
                        if (src.Kind > FRef.KCmp) return false;
                        plan.Add(new FStep { Kind = FStep.Store, Src = src, Slot = slot, Name = NameAt(opnd + 2) });
                        length = opnd + VbsBytecode.OperandSize(op) - pc;
                        EmitFusedPlan(pc, plan);
                        return true;
                    }
                    case VbsOp.JmpTrue: case VbsOp.JmpFalse:
                    {
                        if (sp != 1) return false;
                        if (!_labels.TryGetValue(I32(opnd), out var lab)) return false;
                        var src = stack[0];
                        if (src.Kind == FRef.KCmp)
                        {
                            // the raw-branch fast path guards the operands
                            src.L = PlanMaterialize(plan, src.L!);
                            src.R = PlanMaterialize(plan, src.R!);
                            if (src.L.Kind > FRef.KCmp || src.R.Kind > FRef.KCmp) return false;
                        }
                        else
                        {
                            src = PlanMaterialize(plan, src);
                            if (src.Kind > FRef.KCmp) return false;
                        }
                        plan.Add(new FStep { Kind = FStep.Branch, Src = src, BrTrue = op == VbsOp.JmpTrue, Target = lab });
                        length = opnd + VbsBytecode.OperandSize(op) - pc;
                        EmitFusedPlan(pc, plan);
                        return true;
                    }
                    default:
                        return false;
                }
                p = opnd + VbsBytecode.OperandSize(op);
            }
            return false;
        }

        /// <summary>Plans the materialization of a slot/spill/lazy-cmp
        /// operand into an IL local; consts and locals pass through.</summary>
        private FRef PlanMaterialize(List<FStep> plan, FRef r)
        {
            switch (r.Kind)
            {
                case FRef.KLocal: case FRef.KConstI: case FRef.KConstD:
                    return r;
                case FRef.KSlot:
                {
                    if (_fvTop >= FvPool) return BadRef;
                    int fv = _fvTop++;
                    plan.Add(new FStep { Kind = FStep.LoadSlot, Fv = fv, Slot = r.Slot, Name = r.Name });
                    return new FRef { Kind = FRef.KLocal, Slot = fv };
                }
                case FRef.KSpill:
                {
                    if (_fvTop >= FvPool) return BadRef;
                    int fv = _fvTop++;
                    plan.Add(new FStep { Kind = FStep.LoadSpill, Fv = fv, Slot = r.Slot });
                    return new FRef { Kind = FRef.KLocal, Slot = fv };
                }
                case FRef.KCmp:
                {
                    var l = PlanMaterialize(plan, r.L!);
                    var rr = PlanMaterialize(plan, r.R!);
                    if (l.Kind > FRef.KCmp || rr.Kind > FRef.KCmp) return BadRef;   // pool exhausted
                    if (_fvTop >= FvPool) return BadRef;
                    int fv = _fvTop++;
                    plan.Add(new FStep { Kind = FStep.MatCmp, Fv = fv, A = l, B = rr, CmpOp = r.Cmp });
                    return new FRef { Kind = FRef.KLocal, Slot = fv };
                }
            }
            return BadRef;
        }

        /// <summary>Sentinel that aborts matching when the local pool is
        /// exhausted (checked by the callers).</summary>
        private static readonly FRef BadRef = new() { Kind = 99 };

        private void EmitFusedPlan(int pc, List<FStep> plan)
        {
            // one SetPc per window: every op belongs to the same statement,
            // so any fault attributes to the same handler region/resume
            // target the per-op emission would use
            SetPc(pc);
            foreach (var s in plan)
                EmitFusedStep(s);
        }

        private void EmitFusedStep(FStep s)
        {
            switch (s.Kind)
            {
                case FStep.LoadSlot:
                {
                    var slow = _il.DefineLabel();
                    var done = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiFrame);
                    _il.Emit(OpCodes.Ldfld, FiSlots);
                    _il.Emit(OpCodes.Stloc, _slots);
                    _il.Emit(OpCodes.Ldloc, _slots);
                    _il.Emit(OpCodes.Brfalse, slow);
                    _il.Emit(OpCodes.Ldloc, _slots);
                    _il.Emit(OpCodes.Ldc_I4, s.Slot);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Stloc, _cell);
                    _il.Emit(OpCodes.Ldloc, _cell);
                    _il.Emit(OpCodes.Brfalse, slow);
                    _il.Emit(OpCodes.Ldloc, _cell);
                    _il.Emit(OpCodes.Callvirt, MiCellGet);
                    _il.Emit(OpCodes.Stloc, FvLocal(s.Fv));
                    _il.Emit(OpCodes.Br, done);
                    _il.MarkLabel(slow);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, s.Name);
                    _il.Emit(OpCodes.Ldc_I4, s.Slot);
                    _il.Emit(OpCodes.Call, MiLoadLocalValue);
                    _il.Emit(OpCodes.Stloc, FvLocal(s.Fv));
                    _il.MarkLabel(done);
                    break;
                }
                case FStep.LoadSpill:
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiSpill);
                    _il.Emit(OpCodes.Ldc_I4, s.Slot);
                    _il.Emit(OpCodes.Ldelem, typeof(VbsVariant));
                    _il.Emit(OpCodes.Stloc, FvLocal(s.Fv));
                    break;
                case FStep.Arith:
                    EmitFusedArith(s);
                    break;
                case FStep.MatCmp:
                    EmitFusedCmpVariant(s);
                    break;
                case FStep.Store:
                {
                    // value into _v1
                    if (s.Src.Kind == FRef.KLocal)
                    {
                        _il.Emit(OpCodes.Ldloc, FvLocal(s.Src.Slot));
                        _il.Emit(OpCodes.Stloc, _v1);
                    }
                    else if (s.Src.Kind == FRef.KConstI)
                    {
                        _il.Emit(OpCodes.Ldc_I8, s.Src.I);
                        _il.Emit(OpCodes.Call, MiFromLong);
                        _il.Emit(OpCodes.Stloc, _v1);
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldc_R8, s.Src.D);
                        _il.Emit(OpCodes.Call, MiFromRawDouble);
                        _il.Emit(OpCodes.Stloc, _v1);
                    }
                    var slow = _il.DefineLabel();
                    var done = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiFrame);
                    _il.Emit(OpCodes.Ldfld, FiSlots);
                    _il.Emit(OpCodes.Stloc, _slots);
                    _il.Emit(OpCodes.Ldloc, _slots);
                    _il.Emit(OpCodes.Brfalse, slow);
                    _il.Emit(OpCodes.Ldloc, _slots);
                    _il.Emit(OpCodes.Ldc_I4, s.Slot);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Stloc, _cell);
                    _il.Emit(OpCodes.Ldloc, _cell);
                    _il.Emit(OpCodes.Brfalse, slow);
                    _il.Emit(OpCodes.Ldloc, _cell);
                    _il.Emit(OpCodes.Ldloc, _v1);
                    _il.Emit(OpCodes.Callvirt, MiCellSet);
                    _il.Emit(OpCodes.Br, done);
                    _il.MarkLabel(slow);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, s.Name);
                    _il.Emit(OpCodes.Ldc_I4, s.Slot);
                    _il.Emit(OpCodes.Ldloc, _v1);
                    _il.Emit(OpCodes.Call, MiStoreLocalValue);
                    _il.MarkLabel(done);
                    break;
                }
                case FStep.Branch:
                    EmitFusedBranch(s);
                    break;
            }
        }

        // ── fused operand emission ─────────────────────────────────────

        /// <summary>Pushes the operand's raw long (integral guard passed).</summary>
        private void EmitFLong(FRef r)
        {
            if (r.Kind == FRef.KConstI)
            {
                if (r.I >= int.MinValue && r.I <= int.MaxValue)
                {
                    _il.Emit(OpCodes.Ldc_I4, (int)r.I);
                    _il.Emit(OpCodes.Conv_I8);
                }
                else
                {
                    _il.Emit(OpCodes.Ldc_I8, r.I);
                }
            }
            else
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(r.Slot));
                _il.Emit(OpCodes.Call, MiMathIntegral);
            }
        }

        /// <summary>Pushes the operand's raw double (double guard passed).</summary>
        private void EmitFDouble(FRef r)
        {
            switch (r.Kind)
            {
                case FRef.KConstI:
                    _il.Emit(OpCodes.Ldc_I8, r.I);
                    _il.Emit(OpCodes.Conv_R8);
                    break;
                case FRef.KConstD:
                    _il.Emit(OpCodes.Ldc_R8, r.D);
                    break;
                default:
                    _il.Emit(OpCodes.Ldloca, FvLocal(r.Slot));
                    _il.Emit(OpCodes.Call, MiToDoubleRaw);
                    break;
            }
        }

        /// <summary>Pushes the operand as a variant value (slow-path calls).</summary>
        private void EmitFVariant(FRef r)
        {
            switch (r.Kind)
            {
                case FRef.KConstI:
                    _il.Emit(OpCodes.Ldc_I8, r.I);
                    _il.Emit(OpCodes.Call, MiFromLong);
                    break;
                case FRef.KConstD:
                    _il.Emit(OpCodes.Ldc_R8, r.D);
                    _il.Emit(OpCodes.Call, MiFromRawDouble);
                    break;
                default:
                    _il.Emit(OpCodes.Ldloc, FvLocal(r.Slot));
                    break;
            }
        }

        /// <summary>Guard: operand integral, else jump (consts pass).</summary>
        private void EmitFGuardIntegral(FRef r, EmitLabel miss)
        {
            if (r.Kind == FRef.KLocal)
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(r.Slot));
                _il.Emit(OpCodes.Call, MiIsIntegral);
                _il.Emit(OpCodes.Brfalse, miss);
            }
        }

        /// <summary>Guard via a single-operand VbsJitOps predicate (consts pass).</summary>
        private void EmitFGuard(FRef r, MethodInfo mi, EmitLabel miss)
        {
            if (r.Kind == FRef.KLocal)
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(r.Slot));
                _il.Emit(OpCodes.Call, mi);
                _il.Emit(OpCodes.Brfalse, miss);
            }
        }

        private static MethodInfo MiVbsOp(VbsOp op) => typeof(VbsOps).GetMethod(op switch
        {
            VbsOp.Add => nameof(VbsOps.Add),
            VbsOp.Sub => nameof(VbsOps.Subtract),
            VbsOp.Mul => nameof(VbsOps.Multiply),
            VbsOp.Div => nameof(VbsOps.Divide),
            VbsOp.Pow => nameof(VbsOps.Power),
            VbsOp.IntDiv => nameof(VbsOps.IntDivide),
            _ => nameof(VbsOps.Modulo),
        })!;

        /// <summary>Guarded arithmetic into fv — the same three-level guard
        /// ladder as the per-op emitters (integral -> raw double -> helper),
        /// with constants folded out of the guards.</summary>
        private void EmitFusedArith(FStep s)
        {
            var op = s.Op;
            var a = s.A;
            var b = s.B;
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            var fv = FvLocal(s.Fv);

            if (op == VbsOp.Pow)
            {
                EmitFGuard(a, MiIsNumericRaw, slow);
                EmitFGuard(b, MiIsNumericRaw, slow);
                EmitFDouble(a);
                EmitFDouble(b);
                _il.Emit(OpCodes.Call, MiPow);
                _il.Emit(OpCodes.Stloc, _vdA);
                _il.Emit(OpCodes.Ldloc, _vdA);
                _il.Emit(OpCodes.Call, MiIsNaN);
                _il.Emit(OpCodes.Brtrue, slow);
                _il.Emit(OpCodes.Ldloc, _vdA);
                _il.Emit(OpCodes.Call, MiIsInf);
                _il.Emit(OpCodes.Brtrue, slow);
                _il.Emit(OpCodes.Ldloc, _vdA);
                _il.Emit(OpCodes.Call, MiFromRawDouble);
                _il.Emit(OpCodes.Stloc, fv);
                _il.Emit(OpCodes.Br, done);
            }
            else if (op is VbsOp.IntDiv or VbsOp.Mod)
            {
                // integral only; zero divisor -> helper (error 11)
                if (b.Kind == FRef.KConstI && b.I == 0)
                {
                    // always slow: the helper raises the error
                }
                else
                {
                    EmitFGuardIntegral(a, slow);
                    EmitFGuardIntegral(b, slow);
                    if (b.Kind == FRef.KLocal)
                    {
                        EmitFLong(b);
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Conv_I8);
                        _il.Emit(OpCodes.Beq, slow);
                    }
                    EmitFLong(a);
                    EmitFLong(b);
                    _il.Emit(op == VbsOp.IntDiv ? OpCodes.Div : OpCodes.Rem);
                    _il.Emit(OpCodes.Call, MiFromLong);
                    _il.Emit(OpCodes.Stloc, fv);
                    _il.Emit(OpCodes.Br, done);
                }
            }
            else
            {
                // Add/Sub/Mul: integral (checked) then raw-double; Div: raw-double only
                bool aD = a.Kind == FRef.KConstD, bD = b.Kind == FRef.KConstD;
                bool aI = a.Kind == FRef.KConstI, bI = b.Kind == FRef.KConstI;
                var tryDouble = _il.DefineLabel();
                if (op != VbsOp.Div && !aD && !bD)
                {
                    EmitFGuardIntegral(a, tryDouble);
                    EmitFGuardIntegral(b, tryDouble);
                    var fastDone = _il.DefineLabel();
                    _il.BeginExceptionBlock();
                    EmitFLong(a);
                    EmitFLong(b);
                    _il.Emit(op switch
                    {
                        VbsOp.Add => OpCodes.Add_Ovf,
                        VbsOp.Sub => OpCodes.Sub_Ovf,
                        _ => OpCodes.Mul_Ovf,
                    });
                    _il.Emit(OpCodes.Call, MiFromLong);
                    _il.Emit(OpCodes.Stloc, fv);
                    _il.Emit(OpCodes.Leave, fastDone);
                    _il.BeginCatchBlock(typeof(OverflowException));
                    _il.Emit(OpCodes.Pop);
                    _il.Emit(OpCodes.Leave, slow);
                    _il.EndExceptionBlock();
                    _il.MarkLabel(fastDone);
                    _il.Emit(OpCodes.Br, done);
                }
                _il.MarkLabel(tryDouble);
                // admitted iff both sides double-or-integral AND at least
                // one side exactly Double — the const compositions decide
                // which single guard (or none) is needed
                if (aD) EmitFGuard(b, MiIsDoubleOrIntegral, slow);
                else if (bD) EmitFGuard(a, MiIsDoubleOrIntegral, slow);
                else if (aI) EmitFGuard(b, MiIsDouble, slow);
                else if (bI) EmitFGuard(a, MiIsDouble, slow);
                else
                {
                    _il.Emit(OpCodes.Ldloca, FvLocal(a.Slot));
                    _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                    _il.Emit(OpCodes.Call, MiIsDoubleArithPair);
                    _il.Emit(OpCodes.Brfalse, slow);
                }
                if (op == VbsOp.Div)
                {
                    // zero divisor -> helper (error 11). A zero constant on
                    // either numeric kind would bypass the runtime zero
                    // check and yield Infinity instead of the error, so it
                    // takes the helper too.
                    bool bZeroConst = b.Kind == FRef.KConstI ? b.I == 0
                        : b.Kind == FRef.KConstD && b.D == 0.0;
                    if (bZeroConst) { /* fall to slow */ }
                    else
                    {
                        if (b.Kind == FRef.KLocal)
                        {
                            _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                            _il.Emit(OpCodes.Call, MiToDoubleRaw);
                            _il.Emit(OpCodes.Ldc_R8, 0.0);
                            _il.Emit(OpCodes.Beq, slow);
                        }
                        EmitFDouble(a);
                        EmitFDouble(b);
                        _il.Emit(OpCodes.Div);
                        _il.Emit(OpCodes.Call, MiFromRawDouble);
                        _il.Emit(OpCodes.Stloc, fv);
                        _il.Emit(OpCodes.Br, done);
                    }
                }
                else
                {
                    EmitFDouble(a);
                    EmitFDouble(b);
                    _il.Emit(op switch
                    {
                        VbsOp.Add => OpCodes.Add,
                        VbsOp.Sub => OpCodes.Sub,
                        _ => OpCodes.Mul,
                    });
                    _il.Emit(OpCodes.Call, MiFromRawDouble);
                    _il.Emit(OpCodes.Stloc, fv);
                    _il.Emit(OpCodes.Br, done);
                }
            }

            _il.MarkLabel(slow);
            EmitFVariant(a);
            EmitFVariant(b);
            _il.Emit(OpCodes.Call, MiVbsOp(op));
            _il.Emit(OpCodes.Stloc, fv);
            _il.MarkLabel(done);
        }

        /// <summary>Guarded compare producing a Boolean variant into fv —
        /// the materialized form of a lazy compare (same ladder as
        /// EmitCmp).</summary>
        private void EmitFusedCmpVariant(FStep s)
        {
            var a = s.A;
            var b = s.B;
            // operand byte: low 3 bits operator, upper bits literal flags
            byte cmpOp = (byte)(s.CmpOp & 7);
            int literals = s.CmpOp >> 3;
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();
            var fv = FvLocal(s.Fv);
            var tryDouble = _il.DefineLabel();
            bool aD = a.Kind == FRef.KConstD, bD = b.Kind == FRef.KConstD;
            bool aI = a.Kind == FRef.KConstI, bI = b.Kind == FRef.KConstI;

            if (!aD && !bD)
            {
                EmitFGuardIntegral(a, tryDouble);
                EmitFGuardIntegral(b, tryDouble);
                EmitFLong(a);
                EmitFLong(b);
                EmitCmpBranches(cmpOp, out var t, out var f);
                _il.MarkLabel(t);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Call, MiOfBool);
                _il.Emit(OpCodes.Stloc, fv);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(f);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, MiOfBool);
                _il.Emit(OpCodes.Stloc, fv);
                _il.Emit(OpCodes.Br, done);
            }
            _il.MarkLabel(tryDouble);

            // IsDoubleCmpPair semantics: both sides numeric-raw, at least
            // one side Single/Double; consts are never NaN
            if (aD) EmitFGuard(b, MiIsNumericRaw, slow);
            else if (bD) EmitFGuard(a, MiIsNumericRaw, slow);
            else if (aI) EmitFGuard(b, MiHasFloatRaw, slow);
            else if (bI) EmitFGuard(a, MiHasFloatRaw, slow);
            else
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(a.Slot));
                _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                _il.Emit(OpCodes.Call, MiIsDoubleCmpPair);
                _il.Emit(OpCodes.Brfalse, slow);
            }
            // NaN on a local side: only <> is true
            var nanRes = _il.DefineLabel();
            if (a.Kind == FRef.KLocal)
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(a.Slot));
                _il.Emit(OpCodes.Call, MiToDoubleRaw);
                _il.Emit(OpCodes.Stloc, _vdA);
                _il.Emit(OpCodes.Ldloc, _vdA);
                _il.Emit(OpCodes.Call, MiIsNaN);
                _il.Emit(OpCodes.Brtrue, nanRes);
            }
            if (b.Kind == FRef.KLocal)
            {
                _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                _il.Emit(OpCodes.Call, MiToDoubleRaw);
                _il.Emit(OpCodes.Stloc, _vdB);
                _il.Emit(OpCodes.Ldloc, _vdB);
                _il.Emit(OpCodes.Call, MiIsNaN);
                _il.Emit(OpCodes.Brtrue, nanRes);
            }
            if (a.Kind == FRef.KLocal) _il.Emit(OpCodes.Ldloc, _vdA); else EmitFDouble(a);
            if (b.Kind == FRef.KLocal) _il.Emit(OpCodes.Ldloc, _vdB); else EmitFDouble(b);
            EmitCmpBranches(cmpOp, out var dt, out var df);
            _il.MarkLabel(dt);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, fv);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(df);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, fv);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(nanRes);
            _il.Emit(cmpOp == 1 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, fv);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            EmitFVariant(a);
            EmitFVariant(b);
            _il.Emit(OpCodes.Ldstr, CmpNames[cmpOp]);
            _il.Emit(OpCodes.Ldc_I4, literals);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(nameof(VbsOps.CompareExpr))!);
            _il.Emit(OpCodes.Stloc, fv);
            _il.MarkLabel(done);
        }

        /// <summary>Branch consumer: a lazy compare becomes a raw guarded
        /// branch (no Boolean variant at all); anything else is
        /// IsConditionTrue on the materialized value.</summary>
        private void EmitFusedBranch(FStep s)
        {
            var done = _il.DefineLabel();
            if (s.Src.Kind == FRef.KCmp)
            {
                var c = s.Src;
                var a = c.L!;
                var b = c.R!;
                // operand byte: low 3 bits operator, upper bits literal
                // flags (CompareExpr's string/number typing rules)
                byte cmpOp = (byte)(c.Cmp & 7);
                int literals = c.Cmp >> 3;
                var slow = _il.DefineLabel();
                var tryDouble = _il.DefineLabel();
                bool aD = a.Kind == FRef.KConstD, bD = b.Kind == FRef.KConstD;
                bool aI = a.Kind == FRef.KConstI, bI = b.Kind == FRef.KConstI;

                void Branch(bool cmpIsTrue)
                {
                    _il.Emit(OpCodes.Br, cmpIsTrue == s.BrTrue ? s.Target : done);
                }

                if (!aD && !bD)
                {
                    EmitFGuardIntegral(a, tryDouble);
                    EmitFGuardIntegral(b, tryDouble);
                    EmitFLong(a);
                    EmitFLong(b);
                    EmitCmpBranches(cmpOp, out var t, out var f);
                    _il.MarkLabel(t);
                    Branch(true);
                    _il.MarkLabel(f);
                    Branch(false);
                }
                _il.MarkLabel(tryDouble);
                if (aD) EmitFGuard(b, MiIsNumericRaw, slow);
                else if (bD) EmitFGuard(a, MiIsNumericRaw, slow);
                else if (aI) EmitFGuard(b, MiHasFloatRaw, slow);
                else if (bI) EmitFGuard(a, MiHasFloatRaw, slow);
                else
                {
                    _il.Emit(OpCodes.Ldloca, FvLocal(a.Slot));
                    _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                    _il.Emit(OpCodes.Call, MiIsDoubleCmpPair);
                    _il.Emit(OpCodes.Brfalse, slow);
                }
                var nanRes = _il.DefineLabel();
                if (a.Kind == FRef.KLocal)
                {
                    _il.Emit(OpCodes.Ldloca, FvLocal(a.Slot));
                    _il.Emit(OpCodes.Call, MiToDoubleRaw);
                    _il.Emit(OpCodes.Stloc, _vdA);
                    _il.Emit(OpCodes.Ldloc, _vdA);
                    _il.Emit(OpCodes.Call, MiIsNaN);
                    _il.Emit(OpCodes.Brtrue, nanRes);
                }
                if (b.Kind == FRef.KLocal)
                {
                    _il.Emit(OpCodes.Ldloca, FvLocal(b.Slot));
                    _il.Emit(OpCodes.Call, MiToDoubleRaw);
                    _il.Emit(OpCodes.Stloc, _vdB);
                    _il.Emit(OpCodes.Ldloc, _vdB);
                    _il.Emit(OpCodes.Call, MiIsNaN);
                    _il.Emit(OpCodes.Brtrue, nanRes);
                }
                if (a.Kind == FRef.KLocal) _il.Emit(OpCodes.Ldloc, _vdA); else EmitFDouble(a);
                if (b.Kind == FRef.KLocal) _il.Emit(OpCodes.Ldloc, _vdB); else EmitFDouble(b);
                EmitCmpBranches(cmpOp, out var dt, out var df);
                _il.MarkLabel(dt);
                Branch(true);
                _il.MarkLabel(df);
                Branch(false);
                _il.MarkLabel(nanRes);
                Branch(cmpOp == 1);

                _il.MarkLabel(slow);
                EmitFVariant(a);
                EmitFVariant(b);
                _il.Emit(OpCodes.Ldstr, CmpNames[cmpOp]);
                _il.Emit(OpCodes.Ldc_I4, literals);
                _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(nameof(VbsOps.CompareExpr))!);
                _il.Emit(OpCodes.Stloc, _v1);
                _il.Emit(OpCodes.Ldloca, _v1);
                _il.Emit(OpCodes.Call, MiIsCond);
                _il.Emit(s.BrTrue ? OpCodes.Brtrue : OpCodes.Brfalse, s.Target);
                // falls through to done when the branch is not taken
            }
            else
            {
                // variant condition
                if (s.Src.Kind == FRef.KLocal)
                {
                    _il.Emit(OpCodes.Ldloc, FvLocal(s.Src.Slot));
                    _il.Emit(OpCodes.Stloc, _v1);
                }
                else if (s.Src.Kind == FRef.KConstI)
                {
                    _il.Emit(OpCodes.Ldc_I8, s.Src.I);
                    _il.Emit(OpCodes.Call, MiFromLong);
                    _il.Emit(OpCodes.Stloc, _v1);
                }
                else
                {
                    _il.Emit(OpCodes.Ldc_R8, s.Src.D);
                    _il.Emit(OpCodes.Call, MiFromRawDouble);
                    _il.Emit(OpCodes.Stloc, _v1);
                }
                _il.Emit(OpCodes.Ldloca, _v1);
                _il.Emit(OpCodes.Call, MiIsCond);
                // polarity matters: JmpFalse branches when the condition
                // is FALSE (single-line If/Else with a bare variable
                // condition compiles to exactly this shape)
                _il.Emit(s.BrTrue ? OpCodes.Brtrue : OpCodes.Brfalse, s.Target);
                _il.Emit(OpCodes.Br, done);
            }
            _il.MarkLabel(done);
        }

        // ── plumbing ─────────────────────────────────────────────────────

        private int U16(int at) => _buf[at] | (_buf[at + 1] << 8);

        private int I32(int at) =>
            _buf[at] | (_buf[at + 1] << 8) | (_buf[at + 2] << 16) | (_buf[at + 3] << 24);

        private string NameAt(int at) => (string)_consts[U16(at)]!;

        private int SlotAt(int at)
        {
            int slot = U16(at);
            return slot == 0xFFFF ? -1 : slot;
        }

        /// <summary>Synchronizes f.Pc so an exception unwinding to the
        /// dispatcher reports the faulting statement/op.</summary>
        private void SetPc(int v)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, v);
            _il.Emit(OpCodes.Stfld, FiPc);
        }

        private void SpAdd(int d)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            if (d == 1) _il.Emit(OpCodes.Ldc_I4_1);
            else _il.Emit(OpCodes.Ldc_I4, d);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stfld, FiSp);
        }

        /// <summary>Stack[Sp - depth] → local.</summary>
        private void PeekTo(LocalBuilder v, int depth)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            if (depth != 1)
            {
                _il.Emit(OpCodes.Ldc_I4, -depth);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldelem, typeof(VbsVariant));
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Ldelem, typeof(VbsVariant));
            }
            _il.Emit(OpCodes.Stloc, v);
        }

        /// <summary>Pushes local v onto the operand stack.</summary>
        private void PushLocal(LocalBuilder v)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldloc, v);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
            SpAdd(1);
        }

        private void CallInterp(MethodInfo mi)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, mi);
        }

        private void CallInterpFrame(MethodInfo mi)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Call, mi);
        }

        private static readonly Type T = typeof(VbsJitOps);

        // ── per-op emission ──────────────────────────────────────────────

        private void EmitOp(VbsOp op, int pc, int opPc)
        {
            switch (op)
            {
                case VbsOp.Nop:
                    break;

                // ── constants (cannot throw — no pc sync) ─────────────────
                case VbsOp.Ldc:
                {
                    _il.Emit(OpCodes.Ldloc, _constsLocal);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Unbox_Any, typeof(VbsVariant));
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                }
                case VbsOp.LdEmpty:
                    _il.Emit(OpCodes.Ldsfld, typeof(VbsVariant)
                        .GetField(nameof(VbsVariant.Empty))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                case VbsOp.LdNull:
                    _il.Emit(OpCodes.Ldsfld, typeof(VbsVariant)
                        .GetField(nameof(VbsVariant.Null))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                case VbsOp.LdNothing:
                    _il.Emit(OpCodes.Ldsfld, typeof(VbsVariant)
                        .GetField(nameof(VbsVariant.Nothing))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                case VbsOp.LdTrue:
                case VbsOp.LdFalse:
                    _il.Emit(op == VbsOp.LdTrue ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Call, MiOfBool);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                case VbsOp.LdI16:
                    _il.Emit(OpCodes.Ldc_I4, (int)(short)I16(pc));
                    _il.Emit(OpCodes.Conv_I2);
                    _il.Emit(OpCodes.Call, MiOfShort);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                case VbsOp.Pop:
                    SpAdd(-1);
                    break;
                case VbsOp.Dup:
                    PeekTo(_v1, 1);
                    PushLocal(_v1);
                    break;

                // ── names ─────────────────────────────────────────────────
                case VbsOp.LdLocal:
                {
                    SetPc(opPc);   // the fallback can throw
                    int slot = SlotAt(pc);
                    if (slot >= 0)
                    {
                        // fast: f.Frame.Slots[slot] non-null -> push cell.Value
                        var slow = _il.DefineLabel();
                        var done = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldfld, FiFrame);
                        _il.Emit(OpCodes.Ldfld, FiSlots);
                        _il.Emit(OpCodes.Stloc, _slots);
                        _il.Emit(OpCodes.Ldloc, _slots);
                        _il.Emit(OpCodes.Brfalse, slow);
                        _il.Emit(OpCodes.Ldloc, _slots);
                        _il.Emit(OpCodes.Ldc_I4, slot);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Stloc, _cell);
                        _il.Emit(OpCodes.Ldloc, _cell);
                        _il.Emit(OpCodes.Brfalse, slow);
                        _il.Emit(OpCodes.Ldloc, _cell);
                        _il.Emit(OpCodes.Callvirt, typeof(VbsCell)
                            .GetProperty(nameof(VbsCell.Value))!.GetMethod!);
                        _il.Emit(OpCodes.Stloc, _v1);
                        PushLocal(_v1);
                        _il.Emit(OpCodes.Br, done);
                        _il.MarkLabel(slow);
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                        _il.Emit(OpCodes.Ldc_I4, slot);
                        _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.LdLocal))!);
                        _il.MarkLabel(done);
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                        _il.Emit(OpCodes.Ldc_I4, -1);
                        _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.LdLocal))!);
                    }
                    break;
                }
                case VbsOp.LdName:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.LdName))!);
                    break;
                case VbsOp.StLocal:
                {
                    // VbsJitOps.StLocal pops the value from the frame itself
                    // (5 args: interp, frame, name, slot, isSet).
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 4] & 1));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.StLocal))!);
                    break;
                }
                case VbsOp.Spill:
                    // f.Spill[c] = f.Stack[--f.Sp]
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiSpill);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiStack);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiSp);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Ldelem, typeof(VbsVariant));
                    _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
                    SpAdd(-1);
                    break;
                case VbsOp.Load:
                    // v = f.Spill[c]; push
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldfld, FiSpill);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem, typeof(VbsVariant));
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;

                // ── objects / members ─────────────────────────────────────
                case VbsOp.LdMe:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.LdMe))!);
                    break;
                case VbsOp.GetMember:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.GetMember))!);
                    break;
                case VbsOp.WithGet:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithGet))!);
                    break;
                case VbsOp.WithBegin:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithBegin))!);
                    break;
                case VbsOp.WithEnd:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithEnd))!);
                    break;
                case VbsOp.WithPop:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithPop))!);
                    break;
                case VbsOp.New:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.NewOp))!);
                    break;

                // ── argument staging ──────────────────────────────────────
                case VbsOp.ArgVal:
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ArgVal))!);
                    break;
                case VbsOp.ArgCellLocal:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 4]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ArgCellLocal))!);
                    break;
                case VbsOp.ArgCellExpr:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _constsLocal);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Castclass, typeof(VbsExpr));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ArgCellExpr))!);
                    break;

                // ── invokes ───────────────────────────────────────────────
                case VbsOp.Invoke:
                {
                    SetPc(opPc);
                    // rec = VbsJitOps.PushPending(f)
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.PushPending))!);
                    _il.Emit(OpCodes.Stloc, _rec);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc + 4));
                    _il.Emit(OpCodes.Ldloc, _rec);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokePrep))!);
                    break;
                }
                case VbsOp.InvokeGo:
                {
                    SetPc(opPc);
                    // f.TopPending — NOT the saved _rec local: a nested
                    // invoke inside this one's argument expression pushed
                    // and popped its own record since our prep, so the
                    // innermost pending record is the one being dispatched.
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, MiTopPending);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokeGo))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                }
                case VbsOp.InvokeMemberPrep:
                {
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.PushPending))!);
                    _il.Emit(OpCodes.Stloc, _rec);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _rec);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokeMemberPrep))!);
                    break;
                }
                case VbsOp.InvokeMember:
                {
                    SetPc(opPc);
                    // f.TopPending (see InvokeGo — nested invokes clobber _rec)
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, MiTopPending);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokeMember))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                }
                case VbsOp.InvokeWithPrep:
                {
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.PushPending))!);
                    _il.Emit(OpCodes.Stloc, _rec);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _rec);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokeWithPrep))!);
                    break;
                }
                case VbsOp.InvokeWith:
                {
                    SetPc(opPc);
                    // f.TopPending (see InvokeGo — nested invokes clobber _rec)
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, MiTopPending);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.InvokeWithMember))!);
                    _il.Emit(OpCodes.Stloc, _v1);
                    PushLocal(_v1);
                    break;
                }

                // ── operators ─────────────────────────────────────────────
                case VbsOp.Add:
                case VbsOp.Sub:
                case VbsOp.Mul:
                    SetPc(opPc);
                    EmitIntegralArith(op);
                    break;
                case VbsOp.IntDiv:
                case VbsOp.Mod:
                    SetPc(opPc);
                    EmitIntegralDivMod(op);
                    break;
                case VbsOp.Cmp:
                    SetPc(opPc);
                    EmitCmp(_buf[pc]);
                    break;
                case VbsOp.Div:
                    SetPc(opPc);
                    EmitDoubleDivide();
                    break;
                case VbsOp.Pow:
                    SetPc(opPc);
                    EmitPow();
                    break;
                case VbsOp.Concat:
                case VbsOp.IsOp:
                case VbsOp.AndOp:
                case VbsOp.OrOp:
                case VbsOp.XorOp:
                case VbsOp.EqvOp:
                case VbsOp.ImpOp:
                    SetPc(opPc);
                    EmitVbsOpsCall(op);
                    break;
                case VbsOp.Neg:
                case VbsOp.Not:
                    SetPc(opPc);
                    EmitUnary(op);
                    break;

                // ── statements ────────────────────────────────────────────
                case VbsOp.DimDecl:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 4]);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 5]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.DimDecl))!);
                    break;
                case VbsOp.ConstDecl:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ConstDecl))!);
                    break;
                case VbsOp.ReDim:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 3]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ReDimOp))!);
                    break;
                case VbsOp.EraseName:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.EraseOp))!);
                    break;
                case VbsOp.OnErr:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.OnErr))!);
                    break;
                case VbsOp.OptExplicit:
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.OptExplicit))!);
                    break;
                case VbsOp.AssignMember:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 2] & 1));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignMember))!);
                    break;
                case VbsOp.AssignWith:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 2] & 1));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignWith))!);
                    break;
                case VbsOp.AssignIndexPrep:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndexPrep))!);
                    break;
                case VbsOp.AssignIndex:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 3] & 1));
                    _il.Emit(OpCodes.Ldc_I4, SlotAt(pc + 4));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndex))!);
                    break;
                case VbsOp.AssignIndexMPrep:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndexMPrep))!);
                    break;
                case VbsOp.AssignIndexM:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 3] & 1));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndexM))!);
                    break;
                case VbsOp.AssignIndexWPrep:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndexWPrep))!);
                    break;
                case VbsOp.AssignIndexW:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldstr, NameAt(pc));
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 2]);
                    _il.Emit(OpCodes.Ldc_I4, (int)(_buf[pc + 3] & 1));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AssignIndexW))!);
                    break;

                // ── control flow ──────────────────────────────────────────
                case VbsOp.Jmp:
                    _il.Emit(OpCodes.Br, _labels[I32(pc)]);
                    break;
                case VbsOp.JmpTrue:
                case VbsOp.JmpFalse:
                {
                    SetPc(opPc);
                    PeekTo(_v1, 1);
                    SpAdd(-1);
                    _il.Emit(OpCodes.Ldloca, _v1);
                    _il.Emit(OpCodes.Call, MiIsCond);
                    _il.Emit(op == VbsOp.JmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse,
                        _labels[I32(pc)]);
                    break;
                }
                case VbsOp.LoopBackedge:
                    // Already running compiled code: tick only. (OSR into
                    // this entry is pointless — we are here.)
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, typeof(Emitter).GetMethod(nameof(TickHelper),
                        System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Static)!);
                    _il.Emit(OpCodes.Br, _labels[I32(pc)]);
                    break;
                case VbsOp.ExitProc:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithPop))!);
                    _il.Emit(OpCodes.Ret);
                    break;
                case VbsOp.ExitDo:
                case VbsOp.ExitFor:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, (int)_buf[pc + 4]);
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.WithPop))!);
                    _il.Emit(OpCodes.Br, _labels[I32(pc)]);
                    break;

                // ── loops ─────────────────────────────────────────────────
                case VbsOp.ForCtrl:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForCtrl))!);
                    break;
                case VbsOp.ForBind:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForBind))!);
                    break;
                case VbsOp.ForCmp:
                {
                    SetPc(opPc);
                    int site = U16(pc);
                    EmitForCmp(site, _labels[I32(pc + 2)]);
                    break;
                }
                case VbsOp.ForStep:
                {
                    SetPc(opPc);
                    int site = U16(pc);
                    EmitForStep(site, _labels[I32(pc + 2)]);
                    break;
                }
                case VbsOp.ForEachInit:
                {
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForEachInitExit))!);
                    _il.Emit(OpCodes.Brtrue, _labels[I32(pc + 2)]);
                    break;
                }
                case VbsOp.ForEachNext:
                {
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForEachNextExit))!);
                    _il.Emit(OpCodes.Brtrue, _labels[I32(pc + 2)]);
                    break;
                }

                // ── reference-walker handoff ──────────────────────────────
                case VbsOp.ExecStmt:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _constsLocal);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Castclass, typeof(VbsStmt));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ExecStmt))!);
                    break;
                case VbsOp.AstExpr:
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _constsLocal);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Castclass, typeof(VbsExpr));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.AstExpr))!);
                    break;

                default:
                    throw new VbsJitRefusalException($"opcode {op} not emittable");
            }
        }

        private int I16(int at) => (short)(_buf[at] | (_buf[at + 1] << 8));

        /// <summary>Add/Sub/Mul: guarded inline checked arithmetic with
        /// exact subtype promotion; the guard miss (and an arithmetic
        /// overflow of the CLR op) falls back to VbsOps, which raises the
        /// proper VBScript error. A second guard covers the Double shapes —
        /// at least one operand exactly Double, the other Double or
        /// integral — where VbsOps' Double arm is exactly
        /// Of(raw(l) OP raw(r)).</summary>
        private void EmitIntegralArith(VbsOp op)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);
            // leave result under (l, r): stack: [.., result]

            var slow = _il.DefineLabel();
            var tryDouble = _il.DefineLabel();
            var done = _il.DefineLabel();

            // guard 1: both integral
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, tryDouble);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, tryDouble);

            var tryStart = _il.BeginExceptionBlock();
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(op switch
            {
                VbsOp.Add => OpCodes.Add_Ovf,
                VbsOp.Sub => OpCodes.Sub_Ovf,
                _ => OpCodes.Mul_Ovf,
            });
            _il.Emit(OpCodes.Call, MiFromArithmetic);
            _il.Emit(OpCodes.Stloc, _v1);
            var fastDone = _il.DefineLabel();
            _il.Emit(OpCodes.Leave, fastDone);

            _il.BeginCatchBlock(typeof(OverflowException));
            _il.Emit(OpCodes.Pop);
            EmitSlowBinary(op);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Leave, fastDone);
            _il.EndExceptionBlock();

            _il.MarkLabel(fastDone);
            _il.Emit(OpCodes.Br, done);

            // guard 2: raw-double pair (one side Double, other Double/integral)
            _il.MarkLabel(tryDouble);
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsDoubleArithPair);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(op switch
            {
                VbsOp.Add => OpCodes.Add,
                VbsOp.Sub => OpCodes.Sub,
                _ => OpCodes.Mul,
            });
            _il.Emit(OpCodes.Call, MiFromRawDouble);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            EmitSlowBinary(op);
            _il.Emit(OpCodes.Stloc, _v1);

            _il.MarkLabel(done);
            // stack: [.., vl, vr, <free slot>] — store result over l, drop r
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
            // Sp already adjusted by -1 above; the result REPLACES l at the
            // new top.
        }

        private void EmitSlowBinary(VbsOp op)
        {
            _il.Emit(OpCodes.Ldloc, _vl);
            _il.Emit(OpCodes.Ldloc, _vr);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(op switch
            {
                VbsOp.Add => nameof(VbsOps.Add),
                VbsOp.Sub => nameof(VbsOps.Subtract),
                VbsOp.Mul => nameof(VbsOps.Multiply),
                VbsOp.Div => nameof(VbsOps.Divide),
                VbsOp.Pow => nameof(VbsOps.Power),
                VbsOp.IntDiv => nameof(VbsOps.IntDivide),
                _ => nameof(VbsOps.Modulo),
            })!);
        }

        private void EmitIntegralDivMod(VbsOp op)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            var slow = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, slow);
            // divisor == 0 -> slow (VbsOps raises VBScript's error 11)
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_I8);
            _il.Emit(OpCodes.Beq, slow);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(op == VbsOp.IntDiv ? OpCodes.Div : OpCodes.Rem);
            _il.Emit(OpCodes.Call, MiFromLong);
            _il.Emit(OpCodes.Stloc, _v1);
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            EmitSlowBinary(op);
            _il.Emit(OpCodes.Stloc, _v1);

            _il.MarkLabel(done);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        /// <summary>" / ": inline for the raw-double pair (one side exactly
        /// Double, the other Double or integral — the operand set for which
        /// VbsOps.Divide is Of(raw(l) / raw(r))); a zero divisor takes the
        /// helper, which raises VBScript's error 11.</summary>
        private void EmitDoubleDivide()
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);

            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsDoubleArithPair);
            _il.Emit(OpCodes.Brfalse, slow);
            // divisor == 0 -> slow (VbsOps raises error 11)
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Ldc_R8, 0.0);
            _il.Emit(OpCodes.Beq, slow);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Div);
            _il.Emit(OpCodes.Call, MiFromRawDouble);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            EmitSlowBinary(VbsOp.Div);
            _il.Emit(OpCodes.Stloc, _v1);

            _il.MarkLabel(done);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        /// <summary>" ^ ": inline Math.Pow for numeric inline payloads —
        /// VbsOps.Power is exactly Math.Pow over ToDoubleMath for every
        /// numeric pair. NaN/Infinity results take the helper, which raises
        /// VBScript's error 5 / error 6.</summary>
        private void EmitPow()
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);

            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsNumericRawPair);
            _il.Emit(OpCodes.Brfalse, slow);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Call, MiPow);
            _il.Emit(OpCodes.Stloc, _vdA);
            // NaN -> error 5, Infinity -> error 6 — via the helper
            _il.Emit(OpCodes.Ldloc, _vdA);
            _il.Emit(OpCodes.Call, MiIsNaN);
            _il.Emit(OpCodes.Brtrue, slow);
            _il.Emit(OpCodes.Ldloc, _vdA);
            _il.Emit(OpCodes.Call, MiIsInf);
            _il.Emit(OpCodes.Brtrue, slow);

            _il.Emit(OpCodes.Ldloc, _vdA);
            _il.Emit(OpCodes.Call, MiFromRawDouble);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            EmitSlowBinary(VbsOp.Pow);
            _il.Emit(OpCodes.Stloc, _v1);

            _il.MarkLabel(done);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        private static readonly string[] CmpNames = { "=", "<>", "<", "<=", ">", ">=" };

        /// <summary>Comparison: inline for both-integral (long compare) and
        /// the numeric raw-double shapes (both Single/Double, or one
        /// Single/Double against an integral — VbsOps' arms all reduce to
        /// comparing ToDoubleMath of the two sides, with NaN making only
        /// &lt;&gt; true); VbsOps.Compare otherwise (Null/string/Date).</summary>
        private void EmitCmp(byte cmpOp)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);

            var slow = _il.DefineLabel();
            var tryDouble = _il.DefineLabel();
            var done = _il.DefineLabel();

            // both integral -> long compare
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, tryDouble);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, tryDouble);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            EmitCmpBranches((byte)(cmpOp & 7), out var fastTrue, out var fastFalse);

            _il.MarkLabel(fastTrue);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(fastFalse);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);

            // numeric raw-double pair -> double compare (NaN: only <> true)
            _il.MarkLabel(tryDouble);
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsDoubleCmpPair);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Stloc, _vdA);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiToDoubleRaw);
            _il.Emit(OpCodes.Stloc, _vdB);
            var nanRes = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _vdA);
            _il.Emit(OpCodes.Call, MiIsNaN);
            _il.Emit(OpCodes.Brtrue, nanRes);
            _il.Emit(OpCodes.Ldloc, _vdB);
            _il.Emit(OpCodes.Call, MiIsNaN);
            _il.Emit(OpCodes.Brtrue, nanRes);
            _il.Emit(OpCodes.Ldloc, _vdA);
            _il.Emit(OpCodes.Ldloc, _vdB);
            EmitCmpBranches(cmpOp, out var dTrue, out var dFalse);
            _il.MarkLabel(dTrue);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(dFalse);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);
            // NaN on either side: every comparison is false except <>
            _il.MarkLabel(nanRes);
            _il.Emit(cmpOp == 1 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldloc, _vl);
            _il.Emit(OpCodes.Ldloc, _vr);
            _il.Emit(OpCodes.Ldstr, CmpNames[cmpOp & 7]);
            _il.Emit(OpCodes.Ldc_I4, cmpOp >> 3);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(nameof(VbsOps.CompareExpr))!);
            _il.Emit(OpCodes.Stloc, _v1);

            _il.MarkLabel(done);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        /// <summary>Emits compare branches for two longs on the eval stack.</summary>
        private void EmitCmpBranches(byte cmpOp, out EmitLabel isTrue, out EmitLabel isFalse)
        {
            isTrue = _il.DefineLabel();
            isFalse = _il.DefineLabel();
            switch (cmpOp)
            {
                case 0: // =
                    _il.Emit(OpCodes.Beq, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
                case 1: // <>
                    _il.Emit(OpCodes.Bne_Un, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
                case 2: // <
                    _il.Emit(OpCodes.Blt, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
                case 3: // <=
                    _il.Emit(OpCodes.Ble, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
                case 4: // >
                    _il.Emit(OpCodes.Bgt, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
                default: // >=
                    _il.Emit(OpCodes.Bge, isTrue);
                    _il.Emit(OpCodes.Br, isFalse);
                    break;
            }
        }

        // ── inline For head/tail ────────────────────────────────────────
        // For loops are the hot shape of era pages; their head (ForCmp) and
        // tail (ForStep) run once per iteration. For the fast-kind integral
        // loop (Integer/Long control — the overwhelmingly dominant form)
        // both ops emit as raw IL: the tick countdown, the compare against
        // the classified bound and the raw step-add, with zero calls. Any
        // guard miss branches to the shared wrapper helper, which runs the
        // exact generic logic (other integral subtypes, double loops,
        // retyped controls, error 92 / overflow paths).

        /// <summary>Inline countdown: `if (--i._checkCountdown <= 0)
        /// TickHelper(i)` — the same cadence as Tick (the helper re-checks
        /// and resets, so the budget is examined every 512 iterations).</summary>
        private void EmitInlineTick()
        {
            var tickSlow = _il.DefineLabel();
            var tickDone = _il.DefineLabel();
            // i._checkCountdown = i._checkCountdown - 1;
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, FiCountdown);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Stfld, FiCountdown);
            // if (i._checkCountdown <= 0) TickHelper(i);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, FiCountdown);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ble, tickSlow);
            _il.Emit(OpCodes.Br, tickDone);
            _il.MarkLabel(tickSlow);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, MiTick);
            _il.MarkLabel(tickDone);
        }

        /// <summary>Loads f.Loops[site] into _loopSt.</summary>
        private void LoadLoopState(int site)
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiLoops);
            _il.Emit(OpCodes.Ldc_I4, site);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Stloc, _loopSt);
        }

        /// <summary>Guard sequence shared by head and tail: fast-kind
        /// integral loop with an Integer/Long control. Branches to
        /// <paramref name=\"slow\"/> on any miss; on success _cell holds the
        /// control cell and _v1 its value.</summary>
        private void GuardFastIntLoop(EmitLabel slow)
        {
            // if (state.FastKind != 1) goto slow;
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpKind);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Bne_Un, slow);
            // if (!state.Initialized) goto slow;   (wrapper exits / err 92)
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpInit);
            _il.Emit(OpCodes.Brfalse, slow);
            // _cell = state.Control; _v1 = _cell.Value;
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpCtrl);
            _il.Emit(OpCodes.Stloc, _cell);
            _il.Emit(OpCodes.Ldloc, _cell);
            _il.Emit(OpCodes.Callvirt, MiCellGet);
            _il.Emit(OpCodes.Stloc, _v1);
            // control must be Integer(2) or Long(3): the raw word is the
            // MathIntegralValue; other subtypes take the wrapper.
            var kindOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloca, _v1);
            _il.Emit(OpCodes.Call, MiVType);
            _il.Emit(OpCodes.Ldc_I4, (int)VbVarType.Integer);
            _il.Emit(OpCodes.Beq, kindOk);
            _il.Emit(OpCodes.Ldloca, _v1);
            _il.Emit(OpCodes.Call, MiVType);
            _il.Emit(OpCodes.Ldc_I4, (int)VbVarType.Long);
            _il.Emit(OpCodes.Beq, kindOk);
            _il.Emit(OpCodes.Br, slow);
            _il.MarkLabel(kindOk);
        }

        private void EmitForCmp(int site, EmitLabel exitLabel)
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            EmitInlineTick();
            LoadLoopState(site);
            GuardFastIntLoop(slow);

            // fast: exit = FastAsc ? raw > FastTo : raw < FastTo
            var asc = _il.DefineLabel();
            var cmpDone = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloca, _v1);
            _il.Emit(OpCodes.Ldfld, FiVRaw);
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpTo);
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpAsc);
            _il.Emit(OpCodes.Brfalse, asc);
            _il.Emit(OpCodes.Bgt, exitLabel);
            _il.Emit(OpCodes.Br, cmpDone);
            _il.MarkLabel(asc);
            _il.Emit(OpCodes.Blt, exitLabel);
            _il.MarkLabel(cmpDone);
            _il.Emit(OpCodes.Br, done);

            // slow: the shared wrapper (tick + generic compare + exit)
            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, site);
            _il.Emit(OpCodes.Call, MiForCmpExit);
            _il.Emit(OpCodes.Brtrue, exitLabel);
            _il.MarkLabel(done);
        }

        private void EmitForStep(int site, EmitLabel exitLabel)
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            LoadLoopState(site);
            GuardFastIntLoop(slow);

            // fast: control.Value = FromArithmetic(raw + FastStep)
            // (both operands are int32-range so the int64 add cannot
            // overflow; FromArithmetic is IntegralAdd's exact promotion —
            // Integer/Long in range, Double past VBScript's int32 Long,
            // where FromLong would wrongly raise Overflow)
            _il.Emit(OpCodes.Ldloca, _v1);
            _il.Emit(OpCodes.Ldfld, FiVRaw);
            _il.Emit(OpCodes.Ldloc, _loopSt);
            _il.Emit(OpCodes.Ldfld, FiLpStep);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Call, MiFromArithmetic);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Ldloc, _cell);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Callvirt, MiCellSet);
            _il.Emit(OpCodes.Br, done);

            // slow: the shared wrapper (err 92 + ForAdvance generic tail)
            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, site);
            _il.Emit(OpCodes.Call, MiForStepExit);
            _il.Emit(OpCodes.Brtrue, exitLabel);
            _il.MarkLabel(done);
        }

        private void EmitVbsOpsCall(VbsOp op)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);
            _il.Emit(OpCodes.Ldloc, _vl);
            _il.Emit(OpCodes.Ldloc, _vr);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(op switch
            {
                VbsOp.Div => nameof(VbsOps.Divide),
                VbsOp.Pow => nameof(VbsOps.Power),
                VbsOp.Concat => nameof(VbsOps.Concat),
                VbsOp.IsOp => nameof(VbsOps.IsOp),
                VbsOp.AndOp => nameof(VbsOps.AndOp),
                VbsOp.OrOp => nameof(VbsOps.OrOp),
                VbsOp.XorOp => nameof(VbsOps.XorOp),
                VbsOp.EqvOp => nameof(VbsOps.EqvOp),
                VbsOp.ImpOp => nameof(VbsOps.ImpOp),
                _ => throw new VbsJitRefusalException($"bad binary op {op}"),
            })!);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        // unary ops Neg/Not pop one and push one. Neg inlines the exactly-
        // Double shape (VbsOps.Negate's default arm is Of(-ToDoubleMath),
        // which for a Double payload is -raw).
        private void EmitUnary(VbsOp op)
        {
            PeekTo(_v1, 1);
            var done = _il.DefineLabel();
            if (op == VbsOp.Neg)
            {
                var slow = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloca, _v1);
                _il.Emit(OpCodes.Call, MiIsDouble);
                _il.Emit(OpCodes.Brfalse, slow);
                _il.Emit(OpCodes.Ldloca, _v1);
                _il.Emit(OpCodes.Call, MiToDoubleRaw);
                _il.Emit(OpCodes.Neg);
                _il.Emit(OpCodes.Call, MiFromRawDouble);
                _il.Emit(OpCodes.Stloc, _v1);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(slow);
            }
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(
                op == VbsOp.Neg ? nameof(VbsOps.Negate) : nameof(VbsOps.NotOp))!);
            _il.Emit(OpCodes.Stloc, _v1);
            _il.MarkLabel(done);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiStack);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, FiSp);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Stelem, typeof(VbsVariant));
        }

        internal static void TickHelper(VbsInterpreter i) => i.TickFromJit();
    }
}
