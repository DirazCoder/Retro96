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
    /// compile costs more than the body ever will). Skipped in test mode
    /// (threshold 1) so differential tests compile everything.</summary>
    internal const int MinCompilableCodeBytes = 24;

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
                    $"tiny body ({code.Code.Length} bytes) — the VM wins");
            if (VbsTierOptions.JitHotThreshold != 1 && IsCallForwardingBody(code))
                throw new VbsJitRefusalException(
                    "call-forwarding body — the interpreter's call path is cheaper");
            var entry = new Emitter(code).Emit();
            code.JitEntry = entry;
            System.Threading.Interlocked.Increment(ref StatCompiled);
            return entry;
        }
        catch (VbsJitRefusalException ex)
        {
            code.JitTried = true;
            code.JitRefusal = ex.Message;
            VbsCompileStats.RecordRefusal(code.DebugName, ex.Message);
            System.Threading.Interlocked.Increment(ref StatRefused);
            return null;
        }
        catch (Exception ex)
        {
            code.JitTried = true;
            code.JitRefusal = $"emission failed: {ex.GetType().Name}: {ex.Message}";
            VbsCompileStats.RecordRefusal(code.DebugName, code.JitRefusal);
            System.Threading.Interlocked.Increment(ref StatRefused);
            return null;
        }
    }

    internal sealed class VbsJitRefusalException : Exception
    {
        public VbsJitRefusalException(string reason) : base(reason) { }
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
        private readonly LocalBuilder _sum;       // long
        private readonly LocalBuilder _rec;       // VbsVmFrame.InvokeRecord
        private readonly LocalBuilder _cell;      // VbsCell
        private readonly LocalBuilder _slots;     // VbsCell?[]
        private readonly LocalBuilder _constsLocal;
        private readonly LocalBuilder _entryPc;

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
            _sum = _il.DeclareLocal(typeof(long));
            _rec = _il.DeclareLocal(typeof(VbsVmFrame.InvokeRecord));
            _cell = _il.DeclareLocal(typeof(VbsCell));
            _slots = _il.DeclareLocal(typeof(VbsCell?[]));
            _constsLocal = _il.DeclareLocal(typeof(object?[]));
            _entryPc = _il.DeclareLocal(typeof(int));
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
                EmitOp(op, opnd, p);
                p = opnd + VbsBytecode.OperandSize(op);
            }
            if (_labels.TryGetValue(_buf.Length, out var endL))
                _il.MarkLabel(endL);
            _il.Emit(OpCodes.Ret);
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
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _rec);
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
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _rec);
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
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _rec);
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
                case VbsOp.Pow:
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
                    _il.Emit(OpCodes.Call, typeof(Emitter).GetMethod(nameof(TickHelper))!);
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
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForCmpExit))!);
                    _il.Emit(OpCodes.Brtrue, _labels[I32(pc + 2)]);
                    break;
                }
                case VbsOp.ForStep:
                {
                    SetPc(opPc);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Call, T.GetMethod(nameof(VbsJitOps.ForStepExit))!);
                    _il.Emit(OpCodes.Brtrue, _labels[I32(pc + 2)]);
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

        /// <summary>Integral Add/Sub/Mul: guarded inline checked arithmetic
        /// with exact subtype promotion; the guard miss (and an arithmetic
        /// overflow of the CLR op) falls back to VbsOps, which raises the
        /// proper VBScript error.</summary>
        private void EmitIntegralArith(VbsOp op)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);
            // leave result under (l, r): stack: [.., result]

            // guards: both integral
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            var slow = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, slow);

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
            var done = _il.DefineLabel();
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

        private static readonly string[] CmpNames = { "=", "<>", "<", "<=", ">", ">=" };

        /// <summary>Comparison: inline for both-integral and both-double;
        /// VbsOps.Compare otherwise (which handles Null/string/NaN).</summary>
        private void EmitCmp(byte cmpOp)
        {
            PeekTo(_vl, 2);
            PeekTo(_vr, 1);
            SpAdd(-1);

            // both integral -> long compare
            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            var slow = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiIsIntegral);
            _il.Emit(OpCodes.Brfalse, slow);

            _il.Emit(OpCodes.Ldloca, _vl);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            _il.Emit(OpCodes.Ldloca, _vr);
            _il.Emit(OpCodes.Call, MiMathIntegral);
            EmitCmpBranches((byte)(cmpOp & 7), out var fastTrue, out var fastFalse);

            _il.MarkLabel(fastTrue);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Call, MiOfBool);
            _il.Emit(OpCodes.Stloc, _v1);
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(fastFalse);
            _il.Emit(OpCodes.Ldc_I4_0);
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

        // unary ops Neg/Not pop one and push one
        private void EmitUnary(VbsOp op)
        {
            PeekTo(_v1, 1);
            _il.Emit(OpCodes.Ldloc, _v1);
            _il.Emit(OpCodes.Call, typeof(VbsOps).GetMethod(
                op == VbsOp.Neg ? nameof(VbsOps.Negate) : nameof(VbsOps.NotOp))!);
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

        internal static void TickHelper(VbsInterpreter i) => i.TickFromJit();
    }
}
