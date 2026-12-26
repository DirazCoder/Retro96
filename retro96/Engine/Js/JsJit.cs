using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using EmitLabel = System.Reflection.Emit.Label;

namespace Retro96.Engine.Js;

/// <summary>Compiled JIT entry point: runs the frame from f.Pc to
/// completion. Exceptions propagate; the caller (JsVm.RunJitLoop)
/// dispatches them through the same handler-region table the VM uses and
/// re-enters here at the handler pc — state is the frame's own data, so
/// resumption is exact.</summary>
internal delegate void JsJitEntry(JsInterpreter interp, JsVm.Frame f);

/// <summary>
/// The JIT tier (Phase 4 of docs/js-vm-design.md).
///
/// A TEMPLATE JIT: <see cref="System.Reflection.Emit.DynamicMethod"/> IL
/// emitted per bytecode instruction of the same <see cref="JsFunctionCode"/>
/// the VM runs — no hand-written native code. The emitted code operates on
/// the VM's own <see cref="JsVm.Frame"/> (same stack array, same cells,
/// same scope-push log, same countdown), so:
///
///   • an exception at any point unwinds to JsVm.RunJitLoop, which
///     dispatches through the compile-time handler table exactly like
///     RunLoop and re-enters the compiled code at the handler pc via the
///     entry dispatch table — there is no state left behind in IL locals
///     that the VM cannot resume;
///   • timeout checkpoints and loop back-edges keep decrementing the same
///     frame countdown and calling the same CheckTimeout, so
///     JsTimeoutException fires inside compiled code exactly as in the VM;
///   • on-stack replacement is free: when a running VM frame's back-edge
///     count crosses the threshold, the VM sets f.Pc to the loop head and
///     transfers into the compiled entry — the entry switch lands at the
///     loop head with the frame's live stack.
///
/// Hot ops get guarded inline IL (numeric binary arithmetic, constant
/// adds, type tags); everything else is a call into the runtime helpers
/// below, which are line-for-line copies of the VM's case bodies and run
/// the same JsScope/JsObject/interpreter machinery (DOM bindings' virtual
/// Get/Set included). Each op's fast path falls back to its helper in
/// place — a guard miss is a slow path, never a bailout — so there is no
/// wrong-code window around side effects.
///
/// Refusal, not failure: any opcode the emitter does not know, or any
/// error while emitting, refuses the compilation (logged like VM
/// fallbacks) and the function keeps running on the VM forever.
///</summary>
internal static class JsJit
{
    // ═══════════════════════════════════════════════════════════════════════
    // Tier activity counters — the transparency channel the bench harness
    // reads. The lesson of the six-silent-refusals bug: a tier that reports
    // success while never running compiled code looks EXACTLY like a slow
    // tier. Benchmarks print these after every run; a nonzero refusal count
    // or a zero compiled-run count invalidates the numbers.
    // ═══════════════════════════════════════════════════════════════════════
    internal static long StatCompiles;       // compilations attempted
    internal static long StatCompiled;       // entries handed out (compiled OK)
    internal static long StatRefused;        // refused after attempt (never retried)
    internal static long StatSmallLeaf;      // refused before attempt (small leaf)
    internal static long StatCompiledRuns;   // RunJitLoop invocations
    internal static long StatOsr;            // VM->compiled loop transfers
    internal static long StatRegions;        // specialized loop regions compiled

    /// <summary>The exact CLR type of a plain (non-DOM, non-function)
    /// object — the identity bound by inline caches, so DOM wrappers and
    /// JsFunctions keep their virtual Get/Set authoritative.</summary>
    internal static readonly Type PlainObjectType = typeof(JsObject);

    /// <summary>Bytecode size ceiling for JIT candidates. Giant programs
    /// (eval-bomb regressions build 60k-op single expressions) would
    /// compile into megabyte DynamicMethods — the VM dispatch wins there,
    /// and the ceiling bounds per-engine JIT memory and compile time.</summary>
    internal const int MaxCompilableCodeBytes = 32 * 1024;
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Refusals =
        new(System.StringComparer.Ordinal);

    internal static void ResetStats()
    {
        StatCompiles = StatCompiled = StatRefused = StatSmallLeaf = StatCompiledRuns = StatOsr = StatRegions = 0;
        Refusals.Clear();
    }

    internal static void RecordRefusal(JsFunctionCode code)
    {
        string key = code.DebugName + ": " + (code.JitRefusal ?? "?");
        Refusals.AddOrUpdate(key, 1, (_, n) => n + 1);
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Inline caches. Emitted IL guards a fast path by object identity (and,
    // for call sites, callee+scope identity); the guarded body performs the
    // LIVE operation (own-property dictionary access, dense element
    // stelem/stelem) — nothing is value-cached, so every mutation path
    // (prototype change, delete, DOM write-through) is visible to the next
    // access without any invalidation protocol. The cache binds only facts
    // that identity implies: an exact-type plain JsObject (never a DOM
    // wrapper, never a JsFunction), plainness for writes (no ReadOnly
    // attributes), and — for call sites — the callee/this derivation for a
    // specific scope chain.
    //
    // Two entries per site (monomorphic pair): a site that alternates
    // between two receivers (arr[i] over two arrays, o/p pairs) stays on
    // the fast path; beyond that the miss handler keeps repopulating until
    // the megamorphic cutoff freezes the site to the shared slow path
    // forever. Misses are counted per DISTINCT-object populate, not per
    // access, so a frozen site costs one extra compare.
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Property-site inline cache: the two receiver objects this
    /// site has most recently seen (identity guard; plainness was verified
    /// by the miss handler before an object is stored here).</summary>
    internal sealed class JsPropIC
    {
        internal JsObject? A, B;
        internal int Misses;      // distinct-object populates so far
        internal bool Frozen;     // megamorphic: never populate again
    }

    /// <summary>Call-site inline cache: the callee/this pair for one
    /// (function, scope-chain) combination. HasThis = false means the this
    /// value is the live global (recomputed per call, so window
    /// reassignment is honoured).</summary>
    internal sealed class JsCallIC
    {
        internal JsFunction? Fn;
        internal JsScope? Scope;
        internal JsValue ThisValue;
        internal bool HasThis;
        internal int Misses;
        internal bool Frozen;
    }

    internal static JsPropIC[] PropIcPool = Array.Empty<JsPropIC>();
    internal static JsCallIC[] CallIcPool = Array.Empty<JsCallIC>();
    internal static JsNameSite[][] RegionSitesPool = Array.Empty<JsNameSite[]>();
    internal static bool[][] RegionStoresPool = Array.Empty<bool[]>();
    private static readonly object _icPoolLock = new();
    private static int _propIcCount, _callIcCount;
    private static int _regionConstCount;
    private const int IcMegamorphic = 64;

    /// <summary>Reserve a (sites, stores) constant pair for one region and
    /// store the arrays themselves — the guard previously rebuilt BOTH
    /// arrays at run time on every loop back-edge (an allocation and a fill
    /// loop per iteration), which made regions a net loss for any loop they
    /// could not actually specialize.</summary>
    private static int AllocRegionArrays(JsNameSite[] sites, bool[] stores)
    {
        lock (_icPoolLock)
        {
            int idx = _regionConstCount;
            if (_regionConstCount >= RegionSitesPool.Length)
            {
                int cap = Math.Max(64, RegionSitesPool.Length * 2);
                Array.Resize(ref RegionSitesPool, cap);
                Array.Resize(ref RegionStoresPool, cap);
            }
            RegionSitesPool[idx] = sites;
            RegionStoresPool[idx] = stores;
            _regionConstCount = idx + 1;
            return idx;
        }
    }

    /// <summary>Cold every inline cache. Called when a new engine instance
    /// is constructed: pool entries hold STRONG references (the cached
    /// receiver, callee, scope, this) — without the reset a long-lived
    /// process that runs many engines (a browser session, the conformance
    /// worker) would root every finished engine's entire object graph
    /// through the static pools and grow without bound. Replacement, not
    /// clearing: the pool arrays are never moved or emptied (running
    /// compiled code may hold a stale array reference), but each live slot
    /// is swapped for a fresh cache object, so in-flight guards simply miss
    /// and repopulate. Code objects shared between engines (the compile
    /// cache) keep running correctly — their sites just run cold.</summary>
    internal static void ResetIcPools()
    {
        lock (_icPoolLock)
        {
            for (int i = 0; i < _propIcCount; i++)
                PropIcPool[i] = new JsPropIC();
            for (int i = 0; i < _callIcCount; i++)
                CallIcPool[i] = new JsCallIC();
            // The region-constant pools are NOT reset: they are immutable
            // compile-time data shared by emitted IL (never re-populated),
            // and each entry roots only a handful of JsNameSite/bool array
            // objects — bounded by the number of compiled regions ever.
        }
    }

    /// <summary>Reserve pool slots for a compilation. Called once per
    /// compilation before emission so the pool arrays never move while
    /// emitted code is running (a delegate can only reference indices
    /// assigned before it was created, and the pool only grows).</summary>
    private static int AllocPropICs(int count)
    {
        lock (_icPoolLock)
        {
            int first = _propIcCount;
            if (_propIcCount + count > PropIcPool.Length)
            {
                int cap = Math.Max(64, Math.Max(_propIcCount + count, PropIcPool.Length * 2));
                Array.Resize(ref PropIcPool, cap);
            }
            for (int i = 0; i < count; i++)
                PropIcPool[_propIcCount + i] = new JsPropIC();
            _propIcCount += count;
            return first;
        }
    }

    private static int AllocCallICs(int count)
    {
        lock (_icPoolLock)
        {
            int first = _callIcCount;
            if (_callIcCount + count > CallIcPool.Length)
            {
                int cap = Math.Max(64, Math.Max(_callIcCount + count, CallIcPool.Length * 2));
                Array.Resize(ref CallIcPool, cap);
            }
            for (int i = 0; i < count; i++)
                CallIcPool[_callIcCount + i] = new JsCallIC();
            _callIcCount += count;
            return first;
        }
    }

    /// <summary>GET-site miss handler: record the receiver when it is a
    /// plain exact-type JsObject (base Get semantics — own dictionary hit
    /// else prototype walk — is what the emitted fast path inlines).</summary>
    internal static void PropICMissGet(JsPropIC ic, JsValue target)
    {
        if (ic.Frozen) return;
        if (target.Type is not (JsType.Object or JsType.Function)) return;
        var obj = target.GetObjectOrFunction();
        if (ReferenceEquals(obj, ic.A) || ReferenceEquals(obj, ic.B)) return;
        if (++ic.Misses > IcMegamorphic)
        {
            ic.Frozen = true;
            ic.A = ic.B = null;
            return;
        }
        // identity implies exact-type JsObject ⇒ base (non-virtual) Get/Set
        if (obj.GetType() != typeof(JsObject)) return;
        if (ic.A is null) ic.A = obj;
        else if (ic.B is null) ic.B = obj;
        else { ic.A = ic.B; ic.B = obj; }   // rotate the older entry out
    }

    /// <summary>SET-site miss handler: plain exact-type objects only. Arrays
    /// take the element path (their Set has length/element semantics),
    /// Arguments objects write through to mapped parameters, and anything
    /// that could carry a ReadOnly attribute is excluded by the live
    /// HasReadOnlyAttr guard anyway — populate-time exclusion is a
    /// fast-path-frequency decision, not a correctness one.</summary>
    internal static void PropICMissSet(JsPropIC ic, JsValue target)
    {
        if (ic.Frozen) return;
        if (target.Type is not (JsType.Object or JsType.Function)) return;
        var obj = target.GetObjectOrFunction();
        if (ReferenceEquals(obj, ic.A) || ReferenceEquals(obj, ic.B)) return;
        if (++ic.Misses > IcMegamorphic)
        {
            ic.Frozen = true;
            ic.A = ic.B = null;
            return;
        }
        if (obj.GetType() != typeof(JsObject)) return;
        if (obj.Class == "Array" || obj.Class == "Arguments") return;
        if (ic.A is null) ic.A = obj;
        else if (ic.B is null) ic.B = obj;
        else { ic.A = ic.B; ic.B = obj; }
    }

    /// <summary>Call-site miss handler: repopulate the cached
    /// callee/this/scope triple with exactly the CallOp derivation. A miss
    /// with the SAME function only refreshes the scope (the this
    /// derivation depends on the calling scope, not the callee).</summary>
    internal static void CallICMiss(JsInterpreter interp, JsCallIC ic, JsValue callee, string calleeName)
    {
        if (callee.Type != JsType.Function) return;
        var fn = callee.GetFunction();
        if (ReferenceEquals(fn, ic.Fn))
        {
            // same callee under a different scope chain — refresh in place
            ic.Scope = interp.CurrentScope;
            if (calleeName != "expression" &&
                interp.CurrentScope.ThisFor(calleeName) is { } owner)
            {
                ic.ThisValue = JsValue.FromObject(owner);
                ic.HasThis = true;
            }
            else
            {
                ic.HasThis = false;
                ic.ThisValue = default;
            }
            if (fn.UseFunctionObjectAsThis)
            {
                ic.ThisValue = callee;
                ic.HasThis = true;
            }
            return;
        }
        if (ic.Frozen) return;
        if (++ic.Misses > IcMegamorphic)
        {
            ic.Frozen = true;
            ic.Fn = null;
            ic.Scope = null;
            ic.HasThis = false;
            return;
        }
        // cacheable callees: script functions only. Native functions take
        // the helper path (they may throw RegexMatchTimeoutException etc.);
        // the global eval function reached through a non-bare reference is
        // INDIRECT eval (§15.1.2.1) and must keep taking it.
        if (fn.Body is null) return;
        if (ReferenceEquals(fn, interp.GlobalEvalFunction) && calleeName != "eval") return;
        ic.Fn = fn;
        ic.Scope = interp.CurrentScope;
        if (calleeName != "expression" &&
            interp.CurrentScope.ThisFor(calleeName) is { } owner2)
        {
            ic.ThisValue = JsValue.FromObject(owner2);
            ic.HasThis = true;
        }
        else
        {
            ic.HasThis = false;
            ic.ThisValue = default;
        }
        if (fn.UseFunctionObjectAsThis)
        {
            ic.ThisValue = callee;
            ic.HasThis = true;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Runtime helpers — verbatim copies of the VM's case bodies (the
    // differential gates — full Mozilla sweep under interpreter/bytecode/
    // jit with identical per-test categories — keep them in sync).
    // Stack-free helpers take plain values; frame helpers own their
    // stack effects through f and are called with f.Sp synced.
    // ═══════════════════════════════════════════════════════════════════════

    internal static JsValue LoadNameSite(JsInterpreter interp, JsNameSite site)
    {
        JsValue value;
        if (interp.CurrentScope.TryGetSlot(site.Name, ref site.Slot, out value))
        {
            interp.DebugVariableRead(site.Name, value);
        }
        else if (!interp.CurrentScope.TryGet(site.Name, out value))
        {
            throw new JsReferenceErrorException($"{site.Name} is not defined");
        }
        else
        {
            interp.DebugVariableRead(site.Name, value);
        }
        return value;
    }

    internal static JsValue TypeofNameSite(JsInterpreter interp, JsNameSite site) =>
        JsValue.From(interp.CurrentScope.Has(site.Name)
            ? JsInterpreter.Typeof(interp.CurrentScope.Get(site.Name))
            : "undefined");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void PrepAssignSite(JsInterpreter interp, JsVm.Frame f, JsNameSite site)
    {
        // A bare JsScope in the cell means "own slot of that scope": no allocation.
        var scope = interp.CurrentScope;
        f.ObjCells[site.RefIndex] = scope.CanStoreToSlot(site.Name, ref site.Slot)
            ? scope
            : JsVm.ResolveAssignmentSink(scope, site.Name);
    }

    internal static JsValue StorePreparedSite(JsInterpreter interp, JsVm.Frame f, JsNameSite site, JsValue value)
    {
        if (f.ObjCells[site.RefIndex] is JsScope local)
        {
            local.StoreToSlot(site.Name, site.Slot, value);
        }
        else
        {
            var sink = (JsAssignRef)f.ObjCells[site.RefIndex]!;
            sink.Target!.Put(sink.Name, value);
            if (sink.SyncGlobalFallback)
                sink.Target.GlobalFallback?.Set(sink.Name, value);
        }
        JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, value);
        interp.DebugVariableWrite(site.Name, value);
        return value;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void StoreNameSite(JsInterpreter interp, JsNameSite site, JsValue value)
    {
        interp.CurrentScope.Set(site.Name, value);
        JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, value);
        interp.DebugVariableWrite(site.Name, value);
    }

    internal static void StoreNameNoSyncSite(JsInterpreter interp, JsNameSite site, JsValue value) =>
        interp.CurrentScope.Set(site.Name, value);

    internal static JsValue DeleteNameSite(JsInterpreter interp, JsNameSite site) =>
        JsValue.From(interp.CurrentScope.Delete(site.Name));

    internal static void DeclareNameSite(JsInterpreter interp, JsNameSite site)
    {
        if (interp.EvalDepth > 0)
            interp.CurrentScope.DefineInVariableEnvEval(site.Name, JsValue.Undefined);
        else
            interp.CurrentScope.DeclareInVariableEnv(site.Name);
    }

    internal static JsValue LoadThis(JsInterpreter interp)
    {
        var t = interp.CurrentScope.Get("this");
        if (t.Type == JsType.Undefined) t = interp.GlobalThis();
        return t;
    }

    internal static JsValue GetPropDynVals(JsValue target, JsValue key)
    {
        if (JsVm.TryFastIndex(key, target, out uint idx, out var plain))
            return plain.GetElementOrDefault(idx);
        return JsInterpreter.GetProperty(target, key.ToJsString());
    }

    internal static void SetPropDynVals(JsValue target, JsValue key, JsValue value)
    {
        if (JsVm.TryFastIndex(key, target, out uint idx, out var plain))
            plain.SetElement(idx, value);
        else
            JsInterpreter.SetProperty(target, key.ToJsString(), value);
    }

    internal static JsValue DelPropDynVals(JsValue target, JsValue key)
    {
        if (JsVm.TryFastIndex(key, target, out uint idx, out var plain))
            return JsValue.From(plain.Delete(JsObject.IndexString(idx)));
        return JsVm.DeleteMember(target, key.ToJsString());
    }

    internal static void SetPropVals(JsInterpreter interp, JsValue target, string name, JsValue value)
    {
        if (Retro96.DebugLog.JsEnabled)
            Retro96.DebugLog.JsWrite($"ASSIGN member='{name}' operator='=' target={JsInterpreter.DescribeJsValue(target)}");
        JsInterpreter.SetProperty(target, name, value);
    }

    internal static void GetPropDynKeepOp(JsInterpreter interp, JsVm.Frame f)
    {
        var key = f.Stack[--f.Sp];
        var target = f.Stack[f.Sp - 1];
        if (JsVm.TryFastIndex(key, target, out uint idx, out var plain))
            f.Stack[f.Sp++] = plain.GetElementOrDefault(idx);
        else
            f.Stack[f.Sp++] = JsInterpreter.GetProperty(target, key.ToJsString());
    }

    internal static JsValue GetIndexNameSiteOp(JsInterpreter interp, JsNameSite objSite, JsNameSite idxSite)
    {
        JsValue objValue, idxValue;
        var scope = interp.CurrentScope;
        if (!scope.TryGetSlot(objSite.Name, ref objSite.Slot, out objValue) &&
            !scope.TryGet(objSite.Name, out objValue))
            throw new JsReferenceErrorException($"{objSite.Name} is not defined");
        if (!scope.TryGetSlot(idxSite.Name, ref idxSite.Slot, out idxValue) &&
            !scope.TryGet(idxSite.Name, out idxValue))
            throw new JsReferenceErrorException($"{idxSite.Name} is not defined");
        if (JsVm.TryFastIndex(idxValue, objValue, out uint gi, out var gplain))
            return gplain.GetElementOrDefault(gi);
        return JsInterpreter.GetProperty(objValue, idxValue.ToJsString());
    }

    internal static JsValue AddI32Op(JsInterpreter interp, JsValue v, int n)
    {
        if (v.Type == JsType.Number)
            return JsValue.From(v.GetNumber() + n);
        return interp.Add(v, JsValue.From(n));
    }

    internal static void SetPropCellsOp(JsValue[] cells, int objCellK, int keyCellK, JsValue value)
    {
        var objValue = cells[objCellK];
        var keyValue = cells[keyCellK];
        if (JsVm.TryFastIndex(keyValue, objValue, out uint si, out var splain))
        {
            splain.SetElement(si, value);
            return;
        }
        JsInterpreter.SetProperty(objValue, keyValue.ToJsString(), value);
    }

    internal static bool NavMemberIfStringOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var value = f.Stack[f.Sp - 1];
        if ((string)f.Code.Constants[k]! == "location" && value.Type == JsType.String)
        {
            f.Stack[f.Sp - 2] = value;   // drop the object, keep the value
            f.Sp--;
            interp.Navigate(value.GetString());
            return true;
        }
        return false;
    }

    internal static bool NavMemberDynIfStringOp(JsInterpreter interp, JsVm.Frame f)
    {
        var value = f.Stack[f.Sp - 1];
        var key = f.Stack[f.Sp - 2];
        if (key.ToJsString() == "location" && value.Type == JsType.String)
        {
            f.Stack[f.Sp - 3] = value;
            f.Sp -= 2;
            interp.Navigate(value.GetString());
            return true;
        }
        return false;
    }

    internal static bool NavIfStringOp(JsInterpreter interp, JsVm.Frame f)
    {
        var value = f.Stack[f.Sp - 1];
        if (value.Type == JsType.String)
        {
            interp.Navigate(value.GetString());
            return true;   // the store is skipped; the value stays
        }
        return false;
    }

    internal static void SetPropForInOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var obj = f.Stack[--f.Sp];
        var forInKey = f.Stack[--f.Sp];
        JsInterpreter.SetProperty(obj, (string)f.Code.Constants[k]!, forInKey);
    }

    internal static void SetPropDynForInOp(JsInterpreter interp, JsVm.Frame f)
    {
        var name = f.Stack[--f.Sp];
        var obj = f.Stack[--f.Sp];
        var forInKey = f.Stack[--f.Sp];
        JsInterpreter.SetProperty(obj, name.ToJsString(), forInKey);
    }

    internal static void CallOp(JsInterpreter interp, JsVm.Frame f, int argc, int nameK)
    {
        var consts = f.Code.Constants;
        string calleeName = (string)consts[nameK]!;
        var callee = f.Stack[f.Sp - argc - 1];
        if (callee.Type != JsType.Function)
            throw new JsTypeErrorException($"{calleeName} is not a function");

        var args = new JsValue[argc];
        Array.Copy(f.Stack, f.Sp - argc, args, 0, argc);
        f.Sp -= argc + 1;

        var callable = callee.GetFunction();

        // §15.1.2.1: eval through any non-bare reference is INDIRECT
        if (ReferenceEquals(callable, interp.GlobalEvalFunction) &&
            calleeName != "eval" &&
            args.Length > 0 && args[0].Type == JsType.String)
        {
            interp.CallDepth++;
            try
            {
                f.Stack[f.Sp++] = interp.EvalString(args[0].GetString(), interp.GlobalScope);
                return;
            }
            finally { interp.CallDepth--; }
        }

        JsValue thisValue = interp.GlobalThis();
        if (calleeName != "expression" &&
            interp.CurrentScope.ThisFor(calleeName) is { } owner)
            thisValue = JsValue.FromObject(owner);

        if (callable.UseFunctionObjectAsThis)
            thisValue = callee;

        f.Stack[f.Sp++] = interp.CallFunction(callable, thisValue, args);
    }

    internal static void CallMethodOp(JsInterpreter interp, JsVm.Frame f, int argc)
    {
        var thisValue = f.Stack[f.Sp - argc - 2];
        var callee = f.Stack[f.Sp - argc - 1];
        if (callee.Type != JsType.Function)
            throw new JsTypeErrorException("expression is not a function");

        var args = new JsValue[argc];
        Array.Copy(f.Stack, f.Sp - argc, args, 0, argc);
        f.Sp -= argc + 2;

        var callable = callee.GetFunction();

        if (ReferenceEquals(callable, interp.GlobalEvalFunction) &&
            args.Length > 0 && args[0].Type == JsType.String)
        {
            interp.CallDepth++;
            try
            {
                f.Stack[f.Sp++] = interp.EvalString(args[0].GetString(), interp.GlobalScope);
                return;
            }
            finally { interp.CallDepth--; }
        }

        if (callable.UseFunctionObjectAsThis)
            thisValue = callee;

        f.Stack[f.Sp++] = interp.CallFunction(callable, thisValue, args);
    }

    internal static void NewOp(JsInterpreter interp, JsVm.Frame f, int argc, int nameK)
    {
        string calleeName = (string)f.Code.Constants[nameK]!;
        var callee = f.Stack[f.Sp - argc - 1];
        if (callee.Type != JsType.Function)
            throw new JsTypeErrorException($"{calleeName} is not a constructor");

        var args = new JsValue[argc];
        Array.Copy(f.Stack, f.Sp - argc, args, 0, argc);
        f.Sp -= argc + 1;

        var constructor = callee.GetFunction();
        var newObj = new JsObject();
        // Constructors without a prototype property still chain to the
        // realm's Object.prototype (same rule as New).
        newObj.Prototype = constructor.Get("prototype") is { Type: JsType.Object or JsType.Function } proto
            ? proto.GetObjectOrFunction()
            : interp.GetRealmObjectPrototype();

        var result = interp.CallFunction(constructor, JsValue.FromObject(newObj), args);
        f.Stack[f.Sp++] = result.Type is JsType.Object or JsType.Function
            ? result
            : JsValue.FromObject(newObj);
    }

    internal static JsValue MakeFuncValue(JsInterpreter interp, JsFunctionInfo info) =>
        JsValue.FromFunction(new JsFunction(info.Body, info.ParamNames, interp.CurrentScope));

    internal static void FuncDeclOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var info = (JsCompiler.FuncDeclInfo)f.Code.Constants[k]!;
        // era with-scope closure semantics (bug 184107) and nested
        // re-binding — ExecuteFunctionDeclaration's rules
        bool inWithEnv = false;
        for (var s = interp.CurrentScope; s != null && !s.IsVariableEnvironment; s = s.Parent)
        {
            if (s is JsWithScope) { inWithEnv = true; break; }
        }
        if (inWithEnv || JsInterpreter.NestedDeclarations.Contains(info.Original))
        {
            var fn = new JsFunction(info.Body, info.ParamNames, interp.CurrentScope);
            if (interp.EvalDepth > 0)
                interp.CurrentScope.DefineInVariableEnvEval(info.Original.Id.Name, JsValue.FromFunction(fn));
            else
                interp.CurrentScope.DefineInVariableEnv(info.Original.Id.Name, JsValue.FromFunction(fn));
        }
    }

    internal static JsValue NewArrayValue()
    {
        var arr = new JsObject { Class = "Array", Prototype = JsInterpreter.ArrayPrototype };
        arr.Attrs ??= new Dictionary<string, JsObject.PropAttr>();
        arr.Attrs["length"] = JsObject.PropAttr.DontEnum | JsObject.PropAttr.DontDelete;
        return JsValue.FromObject(arr);
    }

    internal static void ArrayPutVals(JsValue arrVal, JsValue value, int i)
    {
        var arr = arrVal.GetObjectOrFunction();
        if (arr is JsObject plain && plain.Class == "Array")
            plain.SetElement((uint)i, value);   // fresh literal: dense slot
        else
            arr.Set(i.ToString(System.Globalization.CultureInfo.InvariantCulture), value);
    }

    internal static void ArrayFinishVals(JsInterpreter interp, JsValue arrVal, int n)
    {
        var arr = arrVal.GetObjectOrFunction();
        arr.Set("length", JsValue.From(n));
        interp.TrackAlloc(n * 8);
    }

    internal static JsValue NewObjectValue() =>
        JsValue.FromObject(new JsObject { Prototype = JsInterpreter.ObjectPrototype });

    internal static void PutPropVals(JsValue objVal, string name, JsValue value) =>
        objVal.GetObjectOrFunction().Set(name, value);

    internal static void PutPropDynVals(JsValue objVal, JsValue key, JsValue value) =>
        objVal.GetObjectOrFunction().Set(key.ToJsString(), value);

    internal static JsValue NewRegexValue(JsInterpreter interp, JsRegexInfo info)
    {
        var regexObj = new JsObject { Class = "RegExp" };
        JsRuntime.ApplyRegExpShape(regexObj, info.Pattern, info.Flags);
        regexObj.Prototype = interp.GlobalScope.Get("RegExp") is { Type: JsType.Function } re
            && re.GetFunction().Get("prototype") is { Type: JsType.Object or JsType.Function } proto
                ? proto.GetObjectOrFunction()
                : null;
        return JsValue.FromObject(regexObj);
    }

    internal static JsValue UpdateNameSite(JsInterpreter interp, JsNameSite site, JsBinOp sub, bool prefix)
    {
        double delta = sub == JsBinOp.Inc ? 1 : -1;
        var oldVal = interp.CurrentScope.Get(site.Name);
        var newVal = JsValue.From(oldVal.ToNumber() + delta);
        interp.CurrentScope.Set(site.Name, newVal);
        JsInterpreter.SyncArgumentsFromParam(interp.CurrentScope, site.Name, newVal);
        return prefix ? newVal : JsValue.From(oldVal.ToNumber());
    }

    internal static void UpdatePropOp(JsInterpreter interp, JsVm.Frame f, JsBinOp sub, bool prefix, int k)
    {
        var consts = f.Code.Constants;
        double delta = sub == JsBinOp.Inc ? 1 : -1;
        JsValue obj;
        string name;
        if (k == 0xFFFF)
        {
            var key = f.Stack[--f.Sp];
            obj = f.Stack[--f.Sp];
            if (JsVm.TryFastIndex(key, obj, out uint idx, out var plain))
            {
                var old = plain.GetElementOrDefault(idx);
                var updated = JsValue.From(old.ToNumber() + delta);
                plain.SetElement(idx, updated);
                f.Stack[f.Sp++] = prefix ? updated : old;
                return;
            }
            name = key.ToJsString();
        }
        else
        {
            obj = f.Stack[--f.Sp];
            name = (string)consts[k]!;
        }
        var oldVal = JsInterpreter.GetProperty(obj, name);
        var newVal = JsValue.From(oldVal.ToNumber() + delta);
        JsInterpreter.SetProperty(obj, name, newVal);
        f.Stack[f.Sp++] = prefix ? newVal : oldVal;
    }

    internal static JsValue UnaryOp(JsBinOp sub, JsValue v) => sub switch
    {
        JsBinOp.Not => JsValue.From(!v.ToBoolean()),
        JsBinOp.BitNot => JsValue.From((double)~JsInterpreter.ToInt32(v)),
        JsBinOp.Plus => JsValue.From(v.ToNumber()),
        JsBinOp.Minus => JsValue.From(-v.ToNumber()),
        JsBinOp.Typeof => JsValue.From(JsInterpreter.Typeof(v)),
        _ => JsValue.Undefined,
    };

    internal static JsValue InOp(JsValue left, JsValue right)
    {
        if (right.Type is not (JsType.Object or JsType.Function))
            return JsValue.From(false);
        return JsValue.From(right.GetObjectOrFunction().Has(left.ToJsString()));
    }

    internal static JsValue InstanceofOp(JsValue left, JsValue right)
    {
        if (right.Type != JsType.Function)
            throw new JsTypeErrorException(
                $"invalid 'instanceof' operand {JsInterpreter.DescribeJsValue(right)}");
        if (left.Type is not (JsType.Object or JsType.Function))
            return JsValue.From(false);
        var obj = left.GetObjectOrFunction();
        var ctor = right.GetFunction();
        var ctorProto = ctor.Get("prototype") is { Type: JsType.Object } p ? p.GetObject() : null;
        if (ctorProto == null) return JsValue.From(false);
        bool found = false;
        for (var proto = obj.Prototype; proto != null; proto = proto.Prototype)
            if (ReferenceEquals(proto, ctorProto)) { found = true; break; }
        return JsValue.From(found);
    }

    internal static void ThrowJs(JsValue value) => throw new JsThrownException(value);

    internal static void ThrowRuntimeError(string message) => throw new JsInterpreterException(message);

    internal static bool FlowPending(JsInterpreter interp) => interp._flow != JsInterpreter.Flow.None;

    internal static void SetFlowBreakOp(JsInterpreter interp, JsVm.Frame f, int labelsK) =>
        interp.SetFlow(JsInterpreter.Flow.Break, f.Code.Constants[labelsK] as string);

    internal static void SetFlowContinueOp(JsInterpreter interp, JsVm.Frame f, int labelsK) =>
        interp.SetFlow(JsInterpreter.Flow.Continue, f.Code.Constants[labelsK] as string);

    internal static void SetFlowReturnOp(JsInterpreter interp, JsValue value)
    {
        interp.SetFlow(JsInterpreter.Flow.Return);
        interp.SetFlowValue(value);
    }

    internal static bool ExitsLoopOp(JsInterpreter interp, JsVm.Frame f, int labelsK)
    {
        var flow = interp._flow;
        if (flow == JsInterpreter.Flow.None) return false;
        var labels = f.Code.Constants[labelsK] as List<string>;
        string? label = interp._flowLabel;
        bool catches = label == null || labels == null || labels.Contains(label);
        if (flow == JsInterpreter.Flow.Continue && catches)
        {
            interp.TakeReturnValue();          // consume, keep looping
            return false;
        }
        if (flow == JsInterpreter.Flow.Break && catches)
            interp.TakeReturnValue();          // consume, stop
        return true;                            // stop (flow kept when unclaimed)
    }

    internal static void ConsumeBreakOp(JsInterpreter interp, JsVm.Frame f, int labelsK)
    {
        if (interp._flow == JsInterpreter.Flow.Break)
        {
            if (f.Code.Constants[labelsK] is null)
            {
                if (interp._flowLabel == null) interp.TakeReturnValue();
            }
            else if ((string)f.Code.Constants[labelsK]! == interp._flowLabel)
            {
                interp.TakeReturnValue();
            }
        }
    }

    internal static void WithEnterOp(JsInterpreter interp, JsVm.Frame f)
    {
        var objVal = f.Stack[--f.Sp];
        if (objVal.Type is JsType.Null or JsType.Undefined)
            throw new JsTypeErrorException(
                $"'{JsInterpreter.DescribeJsValue(objVal)}' has no properties");
        if (objVal.Type is not (JsType.Object or JsType.Function))
            objVal = JsValue.FromObject(interp.BoxPrimitive(objVal));
        JsVm.PushScope(interp, f, new JsWithScope(interp.CurrentScope, objVal.GetObjectOrFunction()));
    }

    internal static void WithExitOp(JsInterpreter interp, JsVm.Frame f) =>
        JsVm.PopScope(interp, f);
    internal static void ForInPrepOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var site = (JsCompiler.ForInSite)f.Code.Constants[k]!;
        var objVal = f.Stack[--f.Sp];
        f.Cells[site.CompletionCell] = JsValue.Undefined;
        f.ObjCells[f.RefSlotBase + site.EnumCell] = JsVm.BuildForInState(interp, objVal);
    }

    /// <summary>True when a key was pushed and the body should run; false
    /// when the enumeration is exhausted (jump end).</summary>
    internal static bool ForInNextOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var site = (JsCompiler.ForInSite)f.Code.Constants[k]!;
        var state = f.ObjCells[f.RefSlotBase + site.EnumCell] as JsVm.ForInState;
        if (state is null) return false;
        while (true)
        {
            state.Index++;
            if (state.Index >= state.Keys.Length) return false;
            string key = state.Keys[state.Index];
            // a property deleted before its turn is not visited
            if (!state.Obj.Has(key)) continue;
            f.Stack[f.Sp++] = JsValue.From(key);
            return true;
        }
    }

    internal static void ForInDoneOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var site = (JsCompiler.ForInSite)f.Code.Constants[k]!;
        var bodyValue = f.Stack[--f.Sp];
        if (interp._flow == JsInterpreter.Flow.None)
            f.Cells[site.CompletionCell] = bodyValue;
    }

    internal static void CatchEnterOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var bound = f.Stack[--f.Sp];
        var catchScope = interp.CurrentScope.NewChild();
        catchScope.IsVariableEnvironment = false;   // §12.14 lexical catch binding
        JsVm.PushScope(interp, f, catchScope);
        catchScope.Define((string)f.Code.Constants[k]!, bound);
    }

    internal static void FinallyEnterOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var site = (JsCompiler.FinallySite)f.Code.Constants[k]!;
        f.Cells[site.FlowKindCell] = JsValue.From((int)interp._flow);
        f.Cells[site.LabelCell] = interp._flowLabel == null
            ? JsValue.Undefined
            : JsValue.From(interp._flowLabel);
        f.Cells[site.ValueCell] = interp._flowValue;
        f.ObjCells[f.RefSlotBase + site.PendingCell] = f.PendingException;
        f.PendingException = null;
        interp.SetFlow(JsInterpreter.Flow.None);
    }

    internal static void FinallyEndOp(JsInterpreter interp, JsVm.Frame f, int k)
    {
        var site = (JsCompiler.FinallySite)f.Code.Constants[k]!;
        if (interp._flow == JsInterpreter.Flow.None)
        {
            // restore the saved flow; a pending exception rethrows
            interp.RestoreFlow(
                (JsInterpreter.Flow)(int)f.Cells[site.FlowKindCell].GetNumber(),
                f.Cells[site.LabelCell].Type == JsType.String ? f.Cells[site.LabelCell].GetString() : null,
                f.Cells[site.ValueCell]);
            if (f.ObjCells[f.RefSlotBase + site.PendingCell] is Exception pending)
                throw pending;
        }
        // else: the finalizer's own flow wins; the pending exception (and
        // the saved flow) drop — era semantics
    }

    internal static void DebugIfTestOp(JsVm.Frame f)
    {
        if (Retro96.DebugLog.JsEnabled)
        {
            var testValue = f.Stack[f.Sp - 1];
            var testText = testValue.ToJsString();
            if (testText.Contains("input", StringComparison.OrdinalIgnoreCase) ||
                testText.Contains("undefined", StringComparison.OrdinalIgnoreCase) ||
                testText.Contains("null", StringComparison.OrdinalIgnoreCase))
                Retro96.DebugLog.JsWrite(
                    $"IF_TEST value={JsInterpreter.DescribeJsValue(testValue)} truthy={testValue.ToBoolean()}");
        }
    }

    // Binary/Compound twins of JsVm's private instance methods (same
    // primitives, same order; the gates keep them in sync).
    internal static JsValue BinaryOp(JsInterpreter interp, JsBinOp op, JsValue left, JsValue right) => op switch
    {
        JsBinOp.Add => interp.Add(left, right),
        JsBinOp.Sub => JsValue.From(left.ToNumber() - right.ToNumber()),
        JsBinOp.Mul => JsValue.From(left.ToNumber() * right.ToNumber()),
        JsBinOp.Div => JsValue.From(left.ToNumber() / right.ToNumber()),
        JsBinOp.Mod => JsValue.From(left.ToNumber() % right.ToNumber()),
        JsBinOp.BitAnd => JsValue.From((double)(JsInterpreter.ToInt32(left) & JsInterpreter.ToInt32(right))),
        JsBinOp.BitOr => JsValue.From((double)(JsInterpreter.ToInt32(left) | JsInterpreter.ToInt32(right))),
        JsBinOp.BitXor => JsValue.From((double)(JsInterpreter.ToInt32(left) ^ JsInterpreter.ToInt32(right))),
        JsBinOp.Shl => JsValue.From((double)(JsInterpreter.ToInt32(left) << (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Shr => JsValue.From((double)(JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.UShr => JsValue.From((double)((uint)JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Eq => JsValue.From(left.AbstractEquals(right)),
        JsBinOp.Ne => JsValue.From(!left.AbstractEquals(right)),
        JsBinOp.Seq => JsValue.From(left.StrictEquals(right)),
        JsBinOp.Sne => JsValue.From(!left.StrictEquals(right)),
        JsBinOp.Lt => JsValue.From(interp.RelationalCmp(left, right, swap: false) == JsInterpreter.Cmp3.True),
        JsBinOp.Gt => JsValue.From(interp.RelationalCmp(left, right, swap: true) == JsInterpreter.Cmp3.True),
        JsBinOp.Le => JsValue.From(interp.RelationalCmp(left, right, swap: true) == JsInterpreter.Cmp3.False),
        JsBinOp.Ge => JsValue.From(interp.RelationalCmp(left, right, swap: false) == JsInterpreter.Cmp3.False),
        _ => JsValue.Undefined,
    };

    /// <summary>String + string concat for the JIT's Binary-Add fast path:
    /// the exact Add string branch (rope over the threshold, flat concat
    /// below it, RangeError past 2^26 — the length check reads the stored
    /// rope fields, never flattening). Callers must have verified both
    /// operands are Strings; every other shape runs the generic Add.</summary>
    internal static JsValue ConcatOp(in JsValue left, in JsValue right)
    {
        long total = (long)JsValue.StringLength(left) + JsValue.StringLength(right);
        if (total > (1L << 26))
            throw new JsRangeErrorException("string length overflow");
        if (total > JsConsString.RopeThreshold)
            return JsValue.From(new JsConsString(left.RawStringPayload(), right.RawStringPayload(), (int)total));
        return JsValue.From(left.GetString() + right.GetString());
    }

    internal static JsValue CompoundOp(JsInterpreter interp, JsBinOp op, JsValue left, JsValue right) => op switch
    {
        JsBinOp.Add => interp.Add(left, right),
        JsBinOp.Sub => JsValue.From(left.ToNumber() - right.ToNumber()),
        JsBinOp.Mul => JsValue.From(left.ToNumber() * right.ToNumber()),
        JsBinOp.Div => JsValue.From(left.ToNumber() / right.ToNumber()),
        JsBinOp.Mod => JsValue.From(left.ToNumber() % right.ToNumber()),
        JsBinOp.Shl => JsValue.From((double)(JsInterpreter.ToInt32(left) << (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.Shr => JsValue.From((double)(JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.UShr => JsValue.From((double)((uint)JsInterpreter.ToInt32(left) >> (JsInterpreter.ToInt32(right) & 31))),
        JsBinOp.BitAnd => JsValue.From((double)(JsInterpreter.ToInt32(left) & JsInterpreter.ToInt32(right))),
        JsBinOp.BitOr => JsValue.From((double)(JsInterpreter.ToInt32(left) | JsInterpreter.ToInt32(right))),
        JsBinOp.BitXor => JsValue.From((double)(JsInterpreter.ToInt32(left) ^ JsInterpreter.ToInt32(right))),
        _ => right,
    };

    internal static void BadEntry(JsVm.Frame f)
    {
        if (Environment.GetEnvironmentVariable("RETRO96_JIT_DUMP") != null)
            Console.Error.WriteLine(JsBytecode.Disassemble(f.Code));
        throw new InvalidOperationException($"JIT entry at unknown pc {f.Pc} in {f.Code.DebugName}");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Loop-region specialization — the unboxed tier.
    //
    // A loop region [head .. back-edge] whose body is purely local numeric
    // work (loads, stores, arithmetic, branches, completion cells, timeouts)
    // is emitted a SECOND time with the loop-carried variables held in
    // unboxed float64 IL locals for the whole region: no per-op
    // re-tagging, no frame-stack traffic, no scope dictionary lookups per
    // iteration. The specialized code sits beside the template emission of
    // the same pcs (which stays the correctness fallback):
    //
    //   head label ──> guard: probe each variable (read with LdName
    //                  semantics, must be Number, must not be an
    //                  arguments-mapped parameter). Any miss, or a nonzero
    //                  entry sp → run the template blocks.
    //                  All hits → seed d_i locals from the bindings.
    //   spec body  :  ops in the region's safe set; Num/Bool-lattice values
    //                  live in IL locals; Tagged values stay in the frame
    //                  stack array. Any op outside the safe set (calls,
    //                  property access, string shapes, break/continue)
    //                  refuses the specialization at compile time; an op
    //                  whose runtime operands are not the compile-time
    //                  numeric shape (e.g. a tagged merge) deopts: it
    //                  materializes the stack, spills the owned variables
    //                  back through the SHIPPED store path, and continues
    //                  in the template code — which re-enters the guard on
    //                  its next back-edge.
    //   exit       :  loop condition false → spill owned variables through
    //                  the shipped store path (StName semantics: scope walk
    //                  + global-object sync + arguments sync), then jump to
    //                  the template block of the exit target.
    //   timeout    :  CheckTimeout calls sit in their own EH block; the
    //                  catch spills owned variables and rethrows, so a
    //                  JsTimeoutException unwinding through a finally sees
    //                  up-to-date bindings.
    //
    // Correctness invariants:
    //  • nothing outside the region can observe the bindings while the
    //    spec code holds them: calls/property access/with/for-in/closures
    //    never appear inside a specialized region;
    //  • delete/typeof/decl of an owned name inside the region refuses
    //    the specialization (only load/store/update shapes are owned);
    //  • the entry sp must be 0 (loops are statements) — checked at the
    //    guard, not assumed;
    //  • every spill writes through the same helpers the VM's own store
    //    path uses, so window/global sync and debug logging are identical.
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Per-frame specialization state: the owned sites (seed and
    /// spill values) cached in a reserved frame ObjCell so re-entering the
    /// guard after a deopt costs name resolutions, not allocations. One
    /// cell PER REGION — see EnsureRegionState.</summary>
    internal sealed class RegionState
    {
        public required JsNameSite[] ProbeSites;
        public required bool[] Stores;
        public required double[] Values;
        /// <summary>Sticky deopt: once this frame has deoptimized out of
        /// the region, the back-edge guard must stop re-probing — a loop
        /// whose property loads feed arithmetic through TAGGED values
        /// would otherwise probe-specialize-deopt on every single
        /// iteration (measured: the JsBench properties shape regressed
        /// 25% over the pre-region baseline before this flag).</summary>
        public bool Deopted;
        public int ProbeFailures;
    }

    // A `var` declared inside the loop body is still undefined at the first
    // head of a frame that entered already compiled, so one failed probe
    // must not be final. The template runs that iteration and the back-edge
    // probes again.
    private const int MaxProbeFailures = 3;

    private static readonly HashSet<string> _regionLogSeen = new();

    // Each distinct line once: these sit on paths a hot loop can hit
    // thousands of times. Gated by RETRO96_VM_FALLBACK_LOG.
    internal static void LogRegion(string message)
    {
        lock (_regionLogSeen)
            if (!_regionLogSeen.Add(message)) return;
        Retro96.DebugLog.JsWrite(message);
    }

    internal static void NoteProbeFailure(RegionState st)
    {
        if (++st.ProbeFailures >= MaxProbeFailures) st.Deopted = true;
    }

    /// <summary>Guard probe for one candidate variable: seed value when the
    /// site is ownable (resolves through the exact LdName read semantics
    /// and holds a Number that is not an arguments-mapped parameter), ok
    /// false otherwise — the region then runs on the template code and the
    /// generic LdName produces whatever it would have (including the
    /// ReferenceError, at the same point in the instruction order).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static double ProbeSite(JsInterpreter interp, JsNameSite site, out bool ok)
    {
        ok = false;
        var scope = interp.CurrentScope;
        if (!scope.TryGetSlot(site.Name, ref site.Slot, out var value) &&
            !scope.TryGet(site.Name, out value))
            return 0;
        if (value.Type != JsType.Number)
        {
            if (_fallbackLogEnabled) LogRegion($"REGION_PROBE_FAIL name={site.Name} type={value.Type}");
            return 0;
        }
        // arguments[i] aliasing: an owned param write skips the scope until
        // the spill, so a mapped parameter would go stale in the arguments
        // object. Refuse ownership of mapped params outright.
        for (var s = scope; s != null; s = s.Parent)
        {
            if (!s.HasArgumentsBinding) continue;
            if (JsInterpreter._argumentsBindingsByScope.TryGetValue(s, out var b) &&
                b.ParamToIndex.ContainsKey(site.Name))
                return 0;
        }
        ok = true;
        return value.GetNumber();
    }

    /// <summary>Guard probe for one PIN candidate: the value behind the
    /// name when it is an exact plain JsObject (DOM wrappers and
    /// JsFunctions keep their virtual Get/Set authoritative — never
    /// pinned), null otherwise (a failure counts toward MaxProbeFailures,
    /// exactly like a numeric probe failure).
    /// An unresolved name also returns null — the template's LdName then
    /// raises the ReferenceError at the right point in the order.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static JsObject? ProbePinSite(JsInterpreter interp, JsNameSite site)
    {
        var scope = interp.CurrentScope;
        if (!scope.TryGetSlot(site.Name, ref site.Slot, out var value) &&
            !scope.TryGet(site.Name, out value))
            return null;
        if (value.Type is not (JsType.Object or JsType.Function)) return null;
        var obj = value.GetObjectOrFunction();
        if (obj.GetType() != typeof(JsObject))
        {
            if (_fallbackLogEnabled) LogRegion($"REGION_PIN_FAIL name={site.Name} class={obj.Class}");
            return null;
        }
        return obj;
    }

    /// <summary>Spill the owned variables back into their bindings through
    /// the shipped store path (scope.Set + global-object sync + arguments
    /// sync + debug write) — the exact StName semantics.</summary>
    internal static void SpillRegion(JsInterpreter interp, RegionState st)
    {
        for (int i = 0; i < st.ProbeSites.Length; i++)
            if (st.Stores[i])
                StoreNameSite(interp, st.ProbeSites[i], JsValue.From(st.Values[i]));
    }

    /// <summary>Get-or-create the per-frame region state in the frame's
    /// reserved ObjCell — ONE CELL PER REGION (base + region index). The
    /// objCells array grows on demand: the region count is only known
    /// after JIT compilation, long after the frame was sized, and pooled
    /// frames are cleared whole in NewFrame so a reused frame never sees
    /// a previous call's sticky deopt.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static RegionState EnsureRegionState(JsVm.Frame f, int cell, JsNameSite[] sites, bool[] stores)
    {
        if (f.ObjCells.Length <= cell)
            Array.Resize(ref f.ObjCells, cell + 8);
        if (f.ObjCells[cell] is RegionState st && ReferenceEquals(st.ProbeSites, sites)) return st;
        st = new RegionState { ProbeSites = sites, Stores = stores, Values = new double[sites.Length] };
        f.ObjCells[cell] = st;
        return st;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static bool IsRegionDeopted(JsVm.Frame f, int cell) =>
        f.ObjCells.Length > cell && f.ObjCells[cell] is RegionState { Deopted: true };


    /// <summary>ToInt32 for the unboxed path — the same §9.5 math as
    /// JsInterpreter.ToInt32(JsValue), on a raw double.</summary>
    internal static int ToInt32D(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
        d = Math.Truncate(d);
        double m = d % 4294967296.0;
        if (m < 0) m += 4294967296.0;
        if (m >= 2147483648.0) return (int)(m - 4294967296.0);
        return (int)m;
    }

    // ── region analysis ──────────────────────────────────────────────────

    internal const int KTagged = 0, KNum = 1, KBool = 2;
    /// <summary>Stack kinds ≥ KPinBase encode "the pinned object #i":
    /// KPinBase + pinIndex. A pinned value never occupies an unboxed
    /// double/int slot — the object lives in the region's pinObj local and
    /// materializes (FromObject) only where a frame-stack slot is needed.</summary>
    internal const int KPinBase = 4;
    /// <summary>Kinds ≥ KMathBase encode "the Math-builtin callee loaded
    /// from a pinned receiver's dictionary, property #i" (see
    /// MathPropId). The function value rides the frame stack (eagerly
    /// written by the loading GetProp); the abstract kind tracks WHICH
    /// builtin it must be so a [pin, KMathFn, KNum] CallMethod can emit a
    /// direct System.Math CLR call. Anything else consuming the slot treats
    /// it as tagged.</summary>
    internal const int KMathBase = 32;

    /// <summary>The Math builtins the JIT inlines as direct System.Math CLR
    /// calls. The engine's own implementations are exactly
    /// Math.X(ToNumber(arg)) on a Number argument (verified per-property in
    /// JsRuntime.RegisterMath), so the inline is semantically identical;
    /// every other shape (non-Number arg, replaced callee, other receiver)
    /// runs the normal call path. Indices are the NativeTag values stored on
    /// the builtin JsFunctions.</summary>
    internal static int MathPropId(string name) => name switch
    {
        "sin" => 0,
        "cos" => 1,
        "sqrt" => 2,
        "abs" => 3,
        "floor" => 4,
        _ => -1,
    };

    /// <summary>True when the callee value IS the engine's tagged Math
    /// builtin for propId (identity against the NativeTag stamped at
    /// RegisterMath — a replaced or user function never matches, so the
    /// inline can only ever replace the genuine builtin).</summary>
    internal static bool IsMathBuiltin(in JsValue callee, int propId)
    {
        if (callee.Type != JsType.Function) return false;
        return callee.GetFunction().NativeTag is int tag && tag == propId;
    }

    /// <summary>One loop-invariant OBJECT receiver pinned for a region's
    /// lifetime: the guard verifies the name resolves to an exact plain
    /// JsObject (never a DOM wrapper or JsFunction — their virtual
    /// Get/Set stay authoritative) and, by role, that it is a dense Array
    /// or a ReadOnly-free plain object; the hoisted dictionary / fast
    /// element references then serve every property access in the loop
    /// without per-access identity checks. PINs never store to their name
    /// inside the region, so the scope binding — and the object — cannot
    /// change between the guard and the back-edge.</summary>
    internal sealed class RegionPin
    {
        public required string Name;
        /// <summary>Representative site for the guard probe (any LdName or
        /// GetIndexName obj-site of this name).</summary>
        public required JsNameSite ProbeSite;
        /// <summary>Element receivers: cache FastElements/present/length
        /// and require Class=="Array" with a live dense window.</summary>
        public bool NeedsElement;
        /// <summary>LICM element writes: additionally require the cached
        /// FastLength and no ReadOnly attributes (an in-window write below
        /// the cached length can never bump length or resize storage).</summary>
        public bool NeedsElementWrite;
        /// <summary>Named receivers: cache the Properties dictionary.</summary>
        public bool NeedsNamedDict;
        /// <summary>Named writes: require no ReadOnly attributes (checked
        /// once — no call inside a region can add attributes mid-loop).</summary>
        public bool NeedsNamedWrite;
    }

    /// <summary>Compile-time plan for one specialized loop region: the pc
    /// span, the owned sites (all-or-nothing), the per-pc abstract stack
    /// state (sp + per-depth kinds), and the ops that must deopt to the
    /// template emission because their operand shapes are not provably
    /// numeric.</summary>
    internal sealed class RegionPlan
    {
        public int Head, Backedge;
        /// <summary>Owned variables, keyed by NAME (different occurrences of
        /// one variable are different JsNameSite objects — the loop's loads
        /// and stores must share a single unboxed local, so ownership is by
        /// name, with one representative site per name for the probe).</summary>
        public required string[] Names;
        public required JsNameSite[] ProbeSites;
        public required bool[] Stores;
        /// <summary>Constant-pool indices of the distinct PrepAssign sites
        /// inside the region: the guard prepares their assign sinks ONCE
        /// per entry, because a region cannot change the scope chain (the
        /// scope-changing ops are outside the safe set), so a sink resolved
        /// at entry stays valid for the region's lifetime — including for a
        /// deopt that lands in the template StorePrepared.</summary>
        public required int[] PrepConsts;
        public required int[] Pcs;
        public required Dictionary<int, int[]> EntryKinds;
        public required HashSet<int> DeoptPcs;
        /// <summary>Loop-invariant pinned object receivers (indexed by
        /// KPinBase+i in the abstract kinds).</summary>
        public required RegionPin[] Pins;
        public int PinIndexOf(string name)
        {
            for (int i = 0; i < Pins.Length; i++)
                if (Pins[i].Name == name) return i;
            return -1;
        }
        /// <summary>SetPropCells (objCell, keyCell) → the LdName+SpillValue
        /// pair that filled each cell (the compiler's fused store pattern
        /// always spills from an adjacent identifier load).</summary>
        public required Dictionary<int, (string Name, int SpillPc)> CellSpills;
        /// <summary>Per-SetPropCells-pc alias resolution: obj name and key
        /// name when the cell still provably holds that name's value (no
        /// re-spill, no store to the name, no join target between the spill
        /// and the use); KeyName null when the key must be read boxed.</summary>
        public required Dictionary<int, (string ObjName, string? KeyName)> SpcAliases;
        public int MaxDepth;

        private Dictionary<string, int>? _nameIdx;
        public int SiteIndex(JsNameSite site)
        {
            _nameIdx ??= Names.Select((n, i) => (n, i)).ToDictionary(t => t.n, t => t.i);
            return _nameIdx.TryGetValue(site.Name, out int i) ? i : -1;
        }
    }

    /// <summary>Analyze the loop region [head..backedge] (inclusive). Null
    /// when the region is not purely the specialization-safe op set, has a
    /// nested loop, overlaps a handler region, or the abstract stack state
    /// cannot be joined consistently. Refusal is always the answer — the
    /// template emission runs those bodies.</summary>
    private static RegionPlan? AnalyzeRegion(JsFunctionCode code, int head, int backedge)
    {
        var buf = code.Code;
        if (backedge - head > 400) return null;
        foreach (var h in code.Handlers)
            if (head < h.End && h.Start < backedge + 1 + JsBytecode.OperandSize(JsOp.LoopBackedge))
                return null;

        // Names, keyed by NAME: the compiler emits a distinct JsNameSite
        // object per occurrence, but a variable's loads and stores must
        // share one unboxed local (or one pin). Collection maps each name
        // op's site to the name's index; store shapes mark the name as
        // stored. PrepAssign sites are collected separately: the guard
        // resolves their sinks once per entry (see RegionPlan.PrepConsts).
        //
        // PIN candidates: a name that is loaded but NEVER stored inside
        // the region is loop-invariant — if the region only uses it as an
        // object receiver, the guard can pin it (verify once that the
        // value is an exact plain JsObject, hoist its dictionary and fast
        // element arrays) instead of failing the numeric probe and
        // refusing the whole region — the pre-pin behaviour for every
        // loop over `o.a` / `arr[i]`. Index-source names (GetIndexName
        // idx sites, SetPropCells key cells) stay OWNED: the LICM paths
        // want them as unboxed doubles.
        var nameIndex = new Dictionary<string, int>();
        var names = new List<string>();
        var probeSites = new List<JsNameSite>();
        var storeFlags = new List<bool>();
        var prepConsts = new List<int>();
        var prepSeen = new HashSet<JsNameSite>();
        var keyRole = new HashSet<string>();                        // index-source names: always owned
        var cellSpill = new Dictionary<int, (string Name, int SpillPc)>();
        var storePcs = new Dictionary<string, List<int>>();
        var ginSites = new List<(int Pc, string Obj, string Idx)>();
        var spcSites = new List<(int Pc, int ObjCell, int KeyCell, string? ObjName, int ObjSpillPc, string? KeyName, int KeySpillPc)>();
        var spdynPcs = new List<int>();
        var setPropSites = new List<(int Pc, int NameK)>();
        int pc = head;
        string? lastLoaded = null;
        int lastLoadedPc = -1;
        while (pc <= backedge)
        {
            var op = (JsOp)buf[pc];
            int opnd = pc + 1;
            if (op == JsOp.PrepAssign)
            {
                var prepSite = (JsNameSite)code.Constants[U16At(buf, opnd)]!;
                if (prepSeen.Add(prepSite))
                    prepConsts.Add(U16At(buf, opnd));
            }
            // LdName→SpillValue adjacency: the compiler's fused store
            // pattern is always `LdName obj; SpillValue cell` back to back
            // (JsCompiler CompileAssign) — record the cell provenance.
            if (op == JsOp.LdName)
            {
                lastLoaded = ((JsNameSite)code.Constants[U16At(buf, opnd)]!).Name;
                lastLoadedPc = pc;
            }
            else if (op == JsOp.SpillValue)
            {
                if (lastLoaded != null && pc == lastLoadedPc + 3)
                    cellSpill[U16At(buf, opnd)] = (lastLoaded, lastLoadedPc);
                lastLoaded = null;
            }
            else
            {
                lastLoaded = null;
            }
            switch (op)
            {
                case JsOp.GetIndexName:
                {
                    var objSite = (JsNameSite)code.Constants[U16At(buf, opnd)]!;
                    var idxSite = (JsNameSite)code.Constants[U16At(buf, opnd + 2)]!;
                    ginSites.Add((pc, objSite.Name, idxSite.Name));
                    keyRole.Add(idxSite.Name);
                    RegisterName(objSite);
                    RegisterName(idxSite);
                    break;
                }
                case JsOp.SetPropCells:
                {
                    int objCell = U16At(buf, opnd), keyCell = U16At(buf, opnd + 2);
                    spcSites.Add((pc, objCell, keyCell,
                        cellSpill.TryGetValue(objCell, out var os) ? os.Name : null,
                        cellSpill.TryGetValue(objCell, out var os2) ? os2.SpillPc : -1,
                        cellSpill.TryGetValue(keyCell, out var ks) ? ks.Name : null,
                        cellSpill.TryGetValue(keyCell, out var ks2) ? ks2.SpillPc : -1));
                    break;
                }
                case JsOp.SetPropDyn: spdynPcs.Add(pc); break;
                case JsOp.SetProp: setPropSites.Add((pc, U16At(buf, opnd))); break;
            }
            JsNameSite? site = op switch
            {
                JsOp.LdName or JsOp.StName or JsOp.StNameNoSync or JsOp.StorePrepared
                    => (JsNameSite)code.Constants[U16At(buf, opnd)]!,
                JsOp.UpdateName => (JsNameSite)code.Constants[U16At(buf, opnd + 2)]!,  // [sub:1][prefix:1][site:u16]
                _ => null,
            };
            if (site != null)
            {
                bool stores = op is not JsOp.LdName;
                if (!nameIndex.TryGetValue(site.Name, out int at))
                {
                    at = names.Count;
                    nameIndex[site.Name] = at;
                    names.Add(site.Name);
                    probeSites.Add(site);
                    storeFlags.Add(stores);
                }
                else if (stores)
                {
                    storeFlags[at] = true;
                }
                if (stores && op is not JsOp.PrepAssign)
                {
                    if (!storePcs.TryGetValue(site.Name, out var lst))
                        storePcs[site.Name] = lst = new List<int>();
                    lst.Add(pc);
                }
            }
            pc = opnd + JsBytecode.OperandSize(op);
        }
        if (names.Count == 0 || names.Count > 16) return null;

        void RegisterName(JsNameSite s)
        {
            if (nameIndex.ContainsKey(s.Name)) return;
            nameIndex[s.Name] = names.Count;
            names.Add(s.Name);
            probeSites.Add(s);
            storeFlags.Add(false);
        }

        // provisional classification: never-stored non-key names are pin
        // candidates; demotion to OWNED happens after the abstract run has
        // seen their uses (arithmetic operand = bad use; no receiver use).
        // Site-based element receivers (GetIndexName obj sites,
        // SetPropCells obj cells) count as receiver uses even though the
        // abstract run does not track them as stack kinds — without this
        // an `arr[i] = v` loop demotes its array and dies on the numeric
        // probe (the exact shape the pins exist to serve).
        var siteElemRecv = new HashSet<string>();
        foreach (var (_, goName, _) in ginSites) siteElemRecv.Add(goName);
        foreach (var spc0 in spcSites)
            if (spc0.ObjName != null) siteElemRecv.Add(spc0.ObjName);
        // (diagnostics switch: RETRO96_JIT_PIN=0 disables pinning — the
        // pre-pin behaviour where object-typed candidates refuse the
        // region — for A/B perf isolation)
        var provPin = new List<string>();
        if (Environment.GetEnvironmentVariable("RETRO96_JIT_PIN") != "0")
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (storeFlags[i] || keyRole.Contains(names[i])) continue;
                provPin.Add(names[i]);
            }
        }

        // abstract interpretation: (sp, kinds[]) from the head, joins at
        // branch targets; only the canonical back-edge may jump backward.
        // Runs up to twice: once provisionally (to observe pin uses), and
        // again after demoting bad pins — demotion changes LdName kinds.
        RunResult Run(Dictionary<string, int> pinOf)
        {
            var entry = new Dictionary<int, int[]>();
            var work = new Stack<(int Pc, int Sp, int[] Kinds)>();
            work.Push((head, 0, Array.Empty<int>()));
            var deopt = new HashSet<int>();
            var bad = new HashSet<int>();
            var useNamed = new HashSet<int>();
            var useNamedWrite = new HashSet<int>();
            var useElem = new HashSet<int>();
            var useElemWrite = new HashSet<int>();
            int maxDepth = 0;

            while (work.Count > 0)
            {
                var (pc0, sp0, kinds0) = work.Pop();
                int p = pc0, sp = sp0;
                int[] kinds = kinds0;
                while (true)
                {
                    var op = (JsOp)buf[p];
                    int opnd = p + 1;
                    int size = JsBytecode.OperandSize(op);

                    // merge at join points
                    if (entry.TryGetValue(p, out var recorded))
                    {
                        if (recorded.Length != sp) return RunResult.Fail;
                        var merged = new int[sp];
                        for (int i = 0; i < sp; i++)
                            merged[i] = recorded[i] == kinds[i] ? kinds[i] : KTagged;
                        if (merged.SequenceEqual(recorded)) break;   // already processed
                        entry[p] = merged;
                        kinds = merged;
                        // fall through and re-process with the merged state
                    }
                    else
                    {
                        entry[p] = kinds;
                    }

                    // INVARIANT: kinds.Length == sp after every effect — the
                    // recorded entry states ARE the arrays (a stale tail entry
                    // would inflate the emitter's join realign to a bogus depth).
                    int[] Pop(int n)
                    {
                        sp -= n;
                        var res = new int[sp];
                        Array.Copy(kinds, res, sp);
                        kinds = res;
                        return res;
                    }
                    void Push(int kind)
                    {
                        var res = new int[sp + 1];
                        Array.Copy(kinds, res, sp);
                        res[sp] = kind;
                        sp++;
                        kinds = res;
                    }
                    int Top() => sp > 0 ? kinds[sp - 1] : KTagged;
                    int At(int d) => sp > d ? kinds[sp - 1 - d] : KTagged;
                    void BadIfPin(int kind)
                    {
                        if (kind >= KPinBase) bad.Add(kind - KPinBase);
                    }

                    switch (op)
                    {
                        case JsOp.LdcI32: Pop(0); Push(KNum); break;
                        // must match EmitSpecRegion, which unboxes Number constants
                        case JsOp.Ldc:
                            Pop(0);
                            Push(code.Constants[U16At(buf, opnd)] is JsValue { Type: JsType.Number } ? KNum : KTagged);
                            break;
                        case JsOp.LdUndef or JsOp.LdNull or JsOp.LdTrue or JsOp.LdFalse:
                            Pop(0); Push(KTagged); break;
                        // hoisting already created the binding, so this is a no-op here
                        case JsOp.DeclVar: break;
                        case JsOp.LdName:
                        {
                            // owned ⇒ Number by the guard; pin ⇒ KPin (the
                            // object lives in the region's pin local)
                            var s = (JsNameSite)code.Constants[U16At(buf, opnd)]!;
                            Push(pinOf.TryGetValue(s.Name, out int pi) ? KPinBase + pi : KNum);
                            break;
                        }
                        case JsOp.PrepAssign: break;
                        case JsOp.StorePrepared:
                        {
                            int t = Top(); Pop(1); Push(t); break;        // result = the stored value
                        }
                        case JsOp.StName or JsOp.StNameNoSync: Pop(1); break;
                        case JsOp.UpdateName: Pop(0); Push(KNum); break;
                        case JsOp.Binary or JsOp.Compound:
                        {
                            var sub = (JsBinOp)buf[opnd];
                            bool numeric = sub is JsBinOp.Add or JsBinOp.Sub or JsBinOp.Mul or JsBinOp.Div or JsBinOp.Mod
                                or JsBinOp.BitAnd or JsBinOp.BitOr or JsBinOp.BitXor or JsBinOp.Shl or JsBinOp.Shr or JsBinOp.UShr;
                            bool cmp = sub is JsBinOp.Eq or JsBinOp.Ne or JsBinOp.Seq or JsBinOp.Sne
                                or JsBinOp.Lt or JsBinOp.Gt or JsBinOp.Le or JsBinOp.Ge;
                            int a = sp >= 2 ? kinds[sp - 2] : KTagged, b = sp >= 2 ? kinds[sp - 1] : KTagged;
                            BadIfPin(a); BadIfPin(b);
                            Pop(2);
                            if (a == KNum && b == KNum && (numeric || cmp))
                                Push(cmp ? KBool : KNum);
                            else
                            {
                                deopt.Add(p);
                                Push(KTagged);
                            }
                            break;
                        }
                        case JsOp.AddI32:
                        {
                            int t = Top(); BadIfPin(t); Pop(1);
                            if (t == KNum) Push(KNum); else { deopt.Add(p); Push(KTagged); }
                            break;
                        }
                        case JsOp.Unary:
                        {
                            var sub = (JsBinOp)buf[opnd];
                            int t = Top(); BadIfPin(t); Pop(1);
                            if (sub == JsBinOp.Not) Push(KBool);
                            else if (t == KNum) Push(KNum);
                            else { deopt.Add(p); Push(KTagged); }
                            break;
                        }
                        case JsOp.Dup: { int t = Top(); Push(t); break; }
                        case JsOp.Pop: Pop(1); break;
                        case JsOp.SpillValue or JsOp.StashResult: Pop(1); break;
                        case JsOp.LoadValue or JsOp.UnstashResult: Pop(0); Push(KTagged); break;
                        case JsOp.Checkpoint: break;
                        case JsOp.DebugIfTest: BadIfPin(Top()); break;
                        case JsOp.Jmp:
                        {
                            int t = I32At(buf, opnd);
                            if (t == head)
                            {
                                // continue-style re-entry: a `continue` in a
                                // while loop jumps to the test at the head.
                                // Legal at statement depth (sp == 0 — the
                                // recorded head state), re-merged like a
                                // back-edge. The while head's own Checkpoint
                                // still guards the timeout budget.
                                if (sp != 0) return RunResult.Fail;
                                goto doneOp;
                            }
                            if (t < p) return RunResult.Fail;                // backward jump
                            if (t > backedge) goto doneOp;                    // break-style exit
                            work.Push((t, sp, kinds));
                            goto doneOp;   // path ends
                        }
                        case JsOp.JmpTrue or JsOp.JmpFalse:
                        {
                            int t = I32At(buf, opnd);
                            if (t < head) return RunResult.Fail;
                            BadIfPin(Top()); Pop(1);
                            if (t <= backedge)
                            {
                                if (t <= p) return RunResult.Fail;
                                work.Push((t, sp, kinds));
                            }
                            // target beyond the region: an exit branch — the
                            // emitter materializes and spills, no work item
                            break;
                        }
                        case JsOp.GetProp:
                        {
                            int r = At(0); Pop(1);
                            if (r >= KPinBase)
                            {
                                useNamed.Add(r - KPinBase);
                                // A Math-builtin property name on a pinned
                                // receiver pushes the callee kind instead of
                                // the numeric-read kind — the CallMethod below
                                // turns [pin, KMathFn, KNum] into a direct
                                // System.Math call. The runtime identity
                                // check lives in the emitter (miss/replacement
                                // deopts to the template).
                                int mprop = MathPropId((string)code.Constants[U16At(buf, opnd)]!);
                                Push(mprop >= 0 ? KMathBase + mprop : KNum);
                            }
                            else Push(KTagged);
                            break;
                        }
                        case JsOp.SetProp:
                        {
                            int r = At(1); int t = At(0);
                            Pop(2); Push(t);
                            if (r >= KPinBase)
                            {
                                useNamed.Add(r - KPinBase);
                                useNamedWrite.Add(r - KPinBase);
                            }
                            break;
                        }
                        case JsOp.GetPropDyn:
                        {
                            int r = At(1); int k = At(0); Pop(2);
                            if (r >= KPinBase)
                            {
                                int pi = r - KPinBase;
                                if (k == KNum) { useElem.Add(pi); Push(KNum); }
                                else Push(KTagged);
                            }
                            else Push(KTagged);
                            break;
                        }
                        case JsOp.SetPropDyn:
                        {
                            int r = At(2); int k = At(1); int t = At(0);
                            Pop(3); Push(t);
                            if (r >= KPinBase)
                            {
                                int pi = r - KPinBase;
                                if (k == KNum) { useElem.Add(pi); useElemWrite.Add(pi); }
                            }
                            break;
                        }
                        case JsOp.GetPropDynKeep:
                        {
                            int r = At(1); int k = At(0); Pop(1);
                            if (r >= KPinBase)
                            {
                                int pi = r - KPinBase;
                                if (k == KNum) { useElem.Add(pi); Push(KNum); }
                                else Push(KTagged);
                            }
                            else Push(KTagged);
                            break;
                        }
                        case JsOp.GetIndexName:
                        {
                            var objSite = (JsNameSite)code.Constants[U16At(buf, opnd)]!;
                            var idxSite = (JsNameSite)code.Constants[U16At(buf, opnd + 2)]!;
                            Pop(0);
                            if (pinOf.TryGetValue(objSite.Name, out int pi))
                            {
                                useElem.Add(pi);
                                Push(KNum);        // LICM read: integral in-window present Number element
                            }
                            else Push(KTagged);
                            break;
                        }
                        case JsOp.SetPropCells:
                        {
                            int t = Top(); Pop(1); Push(t); break;
                        }
                        case JsOp.JmpTrueKeep or JsOp.JmpFalseKeep:
                        {
                            int t = I32At(buf, opnd);
                            if (t < head) return RunResult.Fail;
                            BadIfPin(Top());
                            if (t <= backedge)
                            {
                                if (t <= p) return RunResult.Fail;
                                var taken = (int[])kinds.Clone();
                                Array.Resize(ref taken, sp - 1);
                                work.Push((t, sp - 1, taken));
                            }
                            // keep-exit beyond the region: taken path leaves with
                            // the tested value consumed (sp-1) — emitted as exit
                            break;   // fallthrough keeps the value
                        }
                        case JsOp.CheckFlow:
                        {
                            int t = I32At(buf, opnd);
                            if (t < head) return RunResult.Fail;
                            if (t <= backedge)
                            {
                                if (t <= p) return RunResult.Fail;
                                work.Push((t, sp, kinds));
                            }
                            break;
                        }
                        case JsOp.ExitsLoop:
                        {
                            // Loop tail in a dynamic-flow function (guards
                            // not elided). Inside a region the flow state is
                            // provably None — no FlowBreak/FlowContinue/
                            // FlowReturn op can appear in the safe set, and
                            // the guard refuses entry with pending flow — so
                            // the op is a no-op here; the emitter still emits
                            // the live check (defence in depth) with its
                            // exit branch beyond the region.
                            int t = I32At(buf, opnd + 2);
                            if (t < head) return RunResult.Fail;
                            break;
                        }
                        case JsOp.ConsumeBreak:
                            // Labeled-break landing tail: reads/consumes the
                            // flow state, never taken in-region (see above).
                            break;
                        case JsOp.CallMethod:
                        {
                            // The only member call a region can inline:
                            // <pinned>.<mathBuiltin>(unboxedArg). Everything
                            // else (wider argc, other callees, tagged args)
                            // deopts to the template's full CallMethod.
                            int argc = U16At(buf, opnd);
                            if (argc == 1 && At(2) >= KPinBase &&
                                At(1) >= KMathBase && At(0) == KNum)
                            {
                                Pop(3); Push(KNum);
                                break;
                            }
                            deopt.Add(p);
                            Pop(argc + 2); Push(KTagged);
                            break;
                        }
                        case JsOp.LoopBackedge:
                        {
                            int t = I32At(buf, opnd);
                            if (t != head) return RunResult.Fail;            // only the canonical edge
                            if (sp != 0) return RunResult.Fail;               // region restarts at sp 0
                            goto doneOp;
                        }
                        case JsOp.Return:
                            Pop(1);
                            goto doneOp;   // deopt-exit (emitted per-pc)
                        default:
                            return RunResult.Fail;
                    }

                    maxDepth = Math.Max(maxDepth, sp);
                    p = opnd + size;
                    continue;
                doneOp:
                    break;
                }
                if (maxDepth > 16) return RunResult.Fail;
            }
            return new RunResult(entry, deopt, maxDepth, bad, useNamed, useNamedWrite, useElem, useElemWrite);
        }

        // run 1: provisional pins; demote bad/unused ones; re-run if changed
        var provMap = new Dictionary<string, int>();
        for (int i = 0; i < provPin.Count; i++) provMap[provPin[i]] = i;
        var r1 = Run(provMap);
        if (r1.IsFail) return null;
        var finalPin = new List<string>();
        var finalMap = new Dictionary<string, int>();
        for (int i = 0; i < provPin.Count; i++)
        {
            bool bad = r1.Bad.Contains(i);
            bool used = r1.UseNamed.Contains(i) || r1.UseElem.Contains(i) || siteElemRecv.Contains(provPin[i]);
            if (bad || !used) continue;             // demote → owned (numeric probe)
            finalMap[provPin[i]] = finalPin.Count;
            finalPin.Add(provPin[i]);
        }
        var run = r1;
        if (finalPin.Count != provPin.Count)
        {
            if (finalPin.Count == 0) { /* no pins — plain owned run */ }
            run = Run(finalMap);
            if (run.IsFail) return null;
        }

        // Only REACHABLE pcs join the plan. The compiler emits dead-code
        // tails after a static break/continue jump (the stack-accounting
        // LdUndef fallbacks in EmitBreak/EmitContinue) — those pcs have no
        // recorded entry state, and nothing inside the region can branch
        // to them (no in-edges is what "dead" means), so they are simply
        // omitted from the spec emission instead of refusing the region.
        // This was the gap that kept every while-with-break/continue loop
        // on the template path.
        var pcs = new List<int>();
        pc = head;
        while (pc <= backedge)
        {
            if (run.Entry!.ContainsKey(pc))
                pcs.Add(pc);
            pc += 1 + JsBytecode.OperandSize((JsOp)buf[pc]);
        }

        // pin role assembly: stack-based uses from the final run, site-based
        // element roles from the fused superinstructions
        var pins = new RegionPin[finalPin.Count];
        for (int i = 0; i < finalPin.Count; i++)
        {
            pins[i] = new RegionPin
            {
                Name = finalPin[i],
                ProbeSite = probeSites[nameIndex[finalPin[i]]],
                NeedsElement = run.UseElem.Contains(i),
                NeedsElementWrite = run.UseElemWrite.Contains(i),
                NeedsNamedDict = run.UseNamed.Contains(i),
                NeedsNamedWrite = run.UseNamedWrite.Contains(i),
            };
        }
        foreach (var (_, objName, _) in ginSites)
            if (finalMap.TryGetValue(objName, out int gi))
                pins[gi].NeedsElement = true;
        foreach (var spc in spcSites)
        {
            if (spc.ObjName != null && finalMap.TryGetValue(spc.ObjName, out int si))
            {
                pins[si].NeedsElement = true;
                pins[si].NeedsElementWrite = true;
            }
        }

        // Aliased-write safety: a LICM element write caches (fe, present,
        // length) for the region's lifetime; a write through a receiver we
        // cannot prove is not the same array (tagged receiver, or a
        // SetPropCells object cell with no identifier provenance) runs the
        // inline helper and could resize/replace the backing store or
        // rewrite 'length', making the cached state stale. Refuse the
        // region when both shapes coexist — the template runs it exactly as
        // the pre-pin engine did.
        bool anyElemWritePin = false;
        foreach (var pin in pins)
            if (pin.NeedsElementWrite) { anyElemWritePin = true; break; }
        if (anyElemWritePin)
        {
            foreach (var spc in spcSites)
                if (spc.ObjName is null || !finalMap.ContainsKey(spc.ObjName))
                    return null;
            foreach (int dp in spdynPcs)
            {
                int[] k = run.Entry![dp];
                if (k.Length >= 3 && k[^3] == KTagged) return null;
            }
            foreach (var (lp, nameK) in setPropSites)
            {
                if ((string)code.Constants[nameK]! != "length") continue;
                int[] k = run.Entry![lp];
                if (k.Length >= 2 && k[^2] == KTagged) return null;
            }
        }

        // SetPropCells alias resolution: the key cell provably still holds
        // the identifier's value when nothing re-spilled it, no store hit
        // the name, and no join target landed between the spill and the
        // use (a jump into the middle could reach the store without the
        // spill — the boxed cell read then matches template semantics).
        var spcAliases = new Dictionary<int, (string ObjName, string? KeyName)>();
        foreach (var spc in spcSites)
        {
            string? keyName = spc.KeyName;
            if (keyName != null)
            {
                if (storePcs.TryGetValue(keyName, out var stores))
                    foreach (int sp in stores)
                        if (sp > spc.KeySpillPc && sp < spc.Pc) { keyName = null; break; }
                if (keyName != null)
                    foreach (int tgt in run.Entry!.Keys)
                        if (tgt > spc.KeySpillPc && tgt < spc.Pc) { keyName = null; break; }
            }
            spcAliases[spc.Pc] = (spc.ObjName ?? "", keyName);
        }

        return new RegionPlan
        {
            Head = head,
            Backedge = backedge,
            Names = names.ToArray(),
            ProbeSites = probeSites.ToArray(),
            Stores = storeFlags.ToArray(),
            PrepConsts = prepConsts.ToArray(),
            Pcs = pcs.ToArray(),
            EntryKinds = run.Entry!,
            DeoptPcs = run.Deopt,
            Pins = pins,
            CellSpills = cellSpill,
            SpcAliases = spcAliases,
            MaxDepth = run.MaxDepth,
        };
    }

    /// <summary>One abstract-interpretation pass over a region (see
    /// AnalyzeRegion). Fail = the shape cannot be specialized (the null
    /// of the old single-pass code).</summary>
    private sealed class RunResult
    {
        public static readonly RunResult Fail = new();
        public bool IsFail => Entry is null;
        public Dictionary<int, int[]>? Entry;
        public HashSet<int> Deopt = new();
        public int MaxDepth;
        public HashSet<int> Bad = new();          // pin indices seen in non-receiver positions
        public HashSet<int> UseNamed = new();
        public HashSet<int> UseNamedWrite = new();
        public HashSet<int> UseElem = new();
        public HashSet<int> UseElemWrite = new();
        public RunResult() { }
        public RunResult(Dictionary<int, int[]> entry, HashSet<int> deopt, int maxDepth,
            HashSet<int> bad, HashSet<int> useNamed, HashSet<int> useNamedWrite,
            HashSet<int> useElem, HashSet<int> useElemWrite)
        {
            Entry = entry; Deopt = deopt; MaxDepth = maxDepth; Bad = bad;
            UseNamed = useNamed; UseNamedWrite = useNamedWrite;
            UseElem = useElem; UseElemWrite = useElemWrite;
        }
    }

    private static int U16At(byte[] buf, int at) => buf[at] | (buf[at + 1] << 8);
    private static int I32At(byte[] buf, int at) =>
        buf[at] | (buf[at + 1] << 8) | (buf[at + 2] << 16) | (buf[at + 3] << 24);

    // ═══════════════════════════════════════════════════════════════════════
    // Compilation
    // ═══════════════════════════════════════════════════════════════════════

    private static readonly bool _fallbackLogEnabled =
        Environment.GetEnvironmentVariable("RETRO96_VM_FALLBACK_LOG") == "1";

    private static readonly string? _dumpDir =
        Environment.GetEnvironmentVariable("RETRO96_JIT_DUMP");
    private static int _dumpIndex;


    /// <summary>Cached compile: null after a refusal (never retried).
    /// Loop-free LEAF units (small bodies, no back-edges) stay on the VM —
    /// measured on the JsBench calls shape, the per-op emission does not
    /// beat the optimised switch there, while loop-carried work does.</summary>
    internal static JsJitEntry? GetOrCompile(JsFunctionCode code)
    {
        if (code.JitEntry is { } have) return have;
        if (code.JitTried) return null;
        // Giant programs (the eval-bomb regressions build single 60k-op
        // expressions; real 1996 functions are under ~2k ops) compile into
        // megabyte DynamicMethods whose JIT alone spikes gigabytes — the VM
        // dispatch wins by orders of magnitude there.
        if (code.Code.Length > MaxCompilableCodeBytes)
        {
            code.JitTried = true;
            code.JitRefusal = $"function too large ({code.Code.Length}B > {MaxCompilableCodeBytes}B) — the VM wins on giant programs";
            System.Threading.Interlocked.Increment(ref StatRefused);
            RecordRefusal(code);
            if (_fallbackLogEnabled)
                Retro96.DebugLog.JsWrite($"JIT_REFUSED {code.DebugName}: {code.JitRefusal}");
            return null;
        }
        if (IsSmallLeaf(code))
        {
            code.JitTried = true;
            code.JitRefusal = "small loop-free unit — the VM dispatch wins on leaf code";
            System.Threading.Interlocked.Increment(ref StatSmallLeaf);
            if (_fallbackLogEnabled)
                Retro96.DebugLog.JsWrite($"JIT_REFUSED {code.DebugName}: {code.JitRefusal}");
            return null;
        }
        code.JitTried = true;
        System.Threading.Interlocked.Increment(ref StatCompiles);
        JsJitEntry? entry;
        using (Retro96.DebugLog.Time("jit-compile " + code.DebugName))
            entry = TryCompile(code);
        if (entry is null)
        {
            System.Threading.Interlocked.Increment(ref StatRefused);
            RecordRefusal(code);
            if (_fallbackLogEnabled)
                Retro96.DebugLog.JsWrite($"JIT_REFUSED {code.DebugName}: {code.JitRefusal}");
        }
        else
        {
            System.Threading.Interlocked.Increment(ref StatCompiled);
        }
        code.JitEntry = entry;
        return entry;
    }

    /// <summary>No back-edge and a tiny body: tiering it buys nothing (the
    /// whole frame is cheaper than the tier bookkeeping) — leave it on the
    /// VM. Bigger loop-free units (a try/catch test body, a straight-line
    /// program) still compile.</summary>
    private static bool IsSmallLeaf(JsFunctionCode code)
    {
        var buf = code.Code;
        if (buf.Length > 64) return false;   // > ~32 ops: compile
        int pc = 0;
        while (pc < buf.Length)
        {
            var op = (JsOp)buf[pc];
            if (op == JsOp.LoopBackedge) return false;   // has a loop → compile
            pc += 1 + JsBytecode.OperandSize(op);
        }
        return true;
    }

    private static JsJitEntry? TryCompile(JsFunctionCode code)
    {
        try
        {
            var frameType = typeof(JsVm).GetNestedType("Frame",
                BindingFlags.NonPublic | BindingFlags.Public)!;
            var dm = new DynamicMethod(
                $"jit:{code.DebugName}",
                typeof(void),
                new[] { typeof(JsInterpreter), frameType },
                typeof(JsVm).Module,
                true);   // skipVisibility: access internals (Frame fields,
                        // internal helpers, interp state)
            var il = dm.GetILGenerator();
            using (Retro96.DebugLog.Time("jit-emit"))
                new Emitter(code, il).Compile();
            if (_dumpDir is { } dir)
            {
                try
                {
                    var an = $"JitDump{System.Threading.Interlocked.Increment(ref _dumpIndex)}";
                    var ab = new System.Reflection.Emit.PersistedAssemblyBuilder(
                        new AssemblyName(an),
                        typeof(object).Assembly);
                    var mb = ab.DefineDynamicModule(an + ".dll");
                    var tb = mb.DefineType("JitDump", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract);
                    var name = new string(code.DebugName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                    var fb = tb.DefineMethod("M_" + name,
                        System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static,
                        typeof(void), new[] { typeof(JsInterpreter), frameType });
                    new Emitter(code, fb.GetILGenerator()).Compile();
                    tb.CreateType();
                    ab.Save(System.IO.Path.Combine(dir, an + ".dll"));
                }
                catch (Exception dex)
                {
                    Console.Error.WriteLine($"JIT_DUMP_FAIL {dex.GetType().Name}: {dex.Message}");
                }
            }
            var entry = dm.CreateDelegate(typeof(JsJitEntry)) as JsJitEntry;
            if (entry is null) return null;

            // SELF-VERIFICATION: force a full JIT of the emitted IL NOW,
            // while a refusal is still cheap. The quick tier-0 JIT tolerates
            // IL defects (wrong call argument types, stack shape errors)
            // that later surface as InvalidProgramException when the runtime
            // tiers the method up mid-execution — i.e. a page crash minutes
            // after the code "worked". PrepareDelegate JIT-compiles the
            // delegate's target on the strict path; a defective compilation
            // becomes a logged refusal and the function keeps running on
            // the VM. (PrepareMethod does not support DynamicMethod —
            // PrepareDelegate does, and throws InvalidProgramException for
            // exactly this defect class: verified with a mismatched-argument
            // probe before trusting it.)
            //
            // SKIPPED in test mode (JitHotThreshold == 1): the verification
            // costs ~5ms of forced compilation per method, and test mode
            // force-compiles EVERY function — 200k one-shot `new Function`
            // bodies (js1_5 regress-451322) would burn >15 minutes on it.
            // There a defective compilation fails LOUDLY (the sweep reports
            // CRASH) instead of silently refusing — exactly what a
            // differential test configuration wants.
            if (JsEngineOptions.JitHotThreshold != 1)
            {
                try
                {
                    using (Retro96.DebugLog.Time("jit-native"))
                        System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(entry);
                }
                catch (Exception vex)
                {
                    code.JitRefusal = $"self-verify: {vex.GetType().Name}: {vex.Message}";
                    return null;
                }
            }
            return entry;
        }
        catch (Exception ex)
        {
            code.JitRefusal = $"{ex.GetType().Name}: {ex.Message}";
            if (Environment.GetEnvironmentVariable("RETRO96_JIT_DEBUG") == "1")
                code.JitRefusal += "\n" + ex.StackTrace;
            return null;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // IL emission — one block per bytecode pc; f.Pc is stored before every
    // op that can throw so exception dispatch lands on the failing op; sp
    // is cached in an IL local and synced around frame-helpers only.
    // ═══════════════════════════════════════════════════════════════════════

    private sealed class Emitter
    {
        private const int NumT = 3;    // JsType.Number

        private readonly JsFunctionCode _code;
        private readonly byte[] _buf;
        private readonly ILGenerator _il;
        private readonly Dictionary<int, EmitLabel> _labels = new();
        private readonly LocalBuilder _consts, _stack, _cells, _sp, _t, _v1, _v2, _v3;
        private readonly LocalBuilder _obj, _d, _i, _fe, _args, _fn, _callIc;
        private readonly LocalBuilder _a0, _a1, _a2;   // fast-call argument slots

        // inline-cache slot ranges handed out at emission time. The counts
        // are pre-computed by a scan (see Compile) so the pools are final
        // before any IL referencing them exists.
        private int _propIcBase, _propIcCursor, _propIcLimit;
        private int _callIcBase, _callIcCursor, _callIcLimit;

        /// <summary>Diagnostics switch: RETRO96_JIT_IC=0 emits the pre-IC
        /// helper-only property paths (A/B perf isolation).</summary>
        private static readonly bool _icDisabled =
            Environment.GetEnvironmentVariable("RETRO96_JIT_IC") == "0";

        private int NextPropIc()
        {
            if (_propIcCursor >= _propIcLimit)
                throw new NotSupportedException("prop IC pool overflow");
            return _propIcBase + _propIcCursor++;
        }

        private int NextCallIc()
        {
            if (_callIcCursor >= _callIcLimit)
                throw new NotSupportedException("call IC pool overflow");
            return _callIcBase + _callIcCursor++;
        }

        // ── region specialization state ──────────────────────────────────
        private sealed class RegionSpec
        {
            public required RegionPlan Plan;
            public required Dictionary<int, EmitLabel> SpecLabels;
            public required EmitLabel Guard;        // == _labels[head]
            public required EmitLabel TemplateHead;  // probe-fail / deopt target
            /// <summary>Index among this function's regions — the frame
            /// ObjCell for this region's state is base + RegionIndex.</summary>
            public required int RegionIndex;
        }

        private readonly List<RegionSpec> _regions = new();
        private readonly Dictionary<int, RegionSpec> _regionByHead = new();
        private LocalBuilder[] _specD = Array.Empty<LocalBuilder>();
        private LocalBuilder[] _specB = Array.Empty<LocalBuilder>();
        /// <summary>CallMethod pc → Math propId for template-level
        /// System.Math inlining (discovered by the marker scan in
        /// Compile).</summary>
        private Dictionary<int, int> _mathInlineByPc = new();
        /// <summary>True when the function's constant pool contains a
        /// string literal — gates the Binary-Add string-concat fast path.
        /// The fast path costs ~30 bytes of IL per Add SITE; emitting it in
        /// stringless functions (the arrays shape) grows the whole
        /// DynamicMethod past a tiering cliff and leaves it stuck on
        /// tier-0 code — a 2× regression measured on JsBench arrays — so
        /// only functions that plausibly concat get it.</summary>
        private bool _fnHasStringConsts;

        internal Emitter(JsFunctionCode code, ILGenerator il)
        {
            _code = code;
            _buf = code.Code;
            _il = il;
            _consts = il.DeclareLocal(typeof(object[]));
            _stack = il.DeclareLocal(typeof(JsValue[]));
            _cells = il.DeclareLocal(typeof(JsValue[]));
            _sp = il.DeclareLocal(typeof(int));
            _t = il.DeclareLocal(typeof(int));
            _v1 = il.DeclareLocal(typeof(JsValue));
            _v2 = il.DeclareLocal(typeof(JsValue));
            _v3 = il.DeclareLocal(typeof(JsValue));
            _obj = il.DeclareLocal(typeof(JsObject));
            _d = il.DeclareLocal(typeof(double));
            _i = il.DeclareLocal(typeof(int));
            _fe = il.DeclareLocal(typeof(JsValue[]));
            _args = il.DeclareLocal(typeof(JsValue[]));
            _fn = il.DeclareLocal(typeof(JsFunction));
            _callIc = il.DeclareLocal(typeof(JsCallIC));
            _a0 = il.DeclareLocal(typeof(JsValue));
            _a1 = il.DeclareLocal(typeof(JsValue));
            _a2 = il.DeclareLocal(typeof(JsValue));
        }

        internal void Compile()
        {
            // pass 1: labels for branch targets, handler entries, loop heads
            var targets = new HashSet<int>();
            var entries = new SortedSet<int> { 0 };
            int scan = 0;
            while (scan < _buf.Length)
            {
                var op = (JsOp)_buf[scan];
                int opnd = scan + 1;
                switch (op)
                {
                    case JsOp.Jmp or JsOp.JmpTrue or JsOp.JmpFalse or JsOp.JmpTrueKeep
                        or JsOp.JmpFalseKeep or JsOp.CheckFlow or JsOp.LoopBackedge:
                    {
                        int t = I32(opnd); AddIfValid(targets, t); AddIfValid(entries, t); break; // heads included (OSR)
                    }
                    case JsOp.ExitsLoop: { int e = I32(opnd + 2); AddIfValid(targets, e); break; }
                    case JsOp.ForInNext: { int e = I32(opnd + 2); AddIfValid(targets, e); break; }
                    case JsOp.NavMemberIfString: { int e = I32(opnd + 2); AddIfValid(targets, e); break; }
                    case JsOp.NavMemberDynIfString or JsOp.NavIfString: { int e = I32(opnd); AddIfValid(targets, e); break; }
                }
                scan = opnd + JsBytecode.OperandSize(op);
            }
            foreach (var h in _code.Handlers)
            {
                if (h.CatchPc >= 0) { AddIfValid(targets, h.CatchPc); entries.Add(h.CatchPc); }
                if (h.FinallyPc >= 0) { AddIfValid(targets, h.FinallyPc); entries.Add(h.FinallyPc); }
            }

            // ── region specialization discovery: loop regions whose body is
            // purely the safe op set get a second, unboxed emission. The
            // head's label is redirected to the region GUARD so every entry
            // (fallthrough, OSR transfer, outside continue-branches) probes
            // before specializing. The template blocks for the same pcs stay
            // as the fallback. ─────────────────────────────────────────────
            var backedges = new Dictionary<int, int>();   // head → backedge op pc
            bool nested = false;
            {
                int scan2 = 0;
                while (scan2 < _buf.Length)
                {
                    var op = (JsOp)_buf[scan2];
                    if (op == JsOp.LoopBackedge)
                    {
                        int t = I32(scan2 + 1);
                        if (backedges.TryGetValue(t, out var prev) && prev != scan2)
                            nested = true;   // two edges to one head: multi-continue
                        else
                            backedges[t] = scan2;
                    }
                    scan2 += 1 + JsBytecode.OperandSize(op);
                }
            }
            if (!nested && Environment.GetEnvironmentVariable("RETRO96_JIT_REGIONS") != "0")
            {
                foreach (var (head2, be) in backedges.OrderBy(kv => kv.Key))
                {
                    var plan = AnalyzeRegion(_code, head2, be);
                    if (_fallbackLogEnabled)
                        LogRegion($"REGION_{(plan is null ? "REJECTED" : "PLANNED")} {_code.DebugName} head={head2} backedge={be}");
                    if (plan is null) continue;
                    var specLabels = plan.Pcs.ToDictionary(p => p, _ => (EmitLabel)_il.DefineLabel());
                    var guard = _il.DefineLabel();
                    var templateHead = _il.DefineLabel();
                    var spec = new RegionSpec
                    {
                        Plan = plan,
                        SpecLabels = specLabels,
                        Guard = guard,
                        TemplateHead = templateHead,
                        RegionIndex = _regions.Count,
                    };
                    _regions.Add(spec);
                    _regionByHead[plan.Head] = spec;
                    System.Threading.Interlocked.Increment(ref StatRegions);
                    _labels[plan.Head] = guard;   // all entries into the loop go through the probe
                    if (plan.MaxDepth > _specD.Length)
                    {
                        Array.Resize(ref _specD, plan.MaxDepth);
                        Array.Resize(ref _specB, plan.MaxDepth);
                    }
                }
                for (int i = 0; i < _specD.Length; i++)
                {
                    _specD[i] ??= _il.DeclareLocal(typeof(double));
                    _specB[i] ??= _il.DeclareLocal(typeof(int));
                }
            }

            // ── Math-builtin call-site discovery (template path): the member
            // call callee setup is always [receiver][Dup][GetProp prop]
            // (bare-identifier receiver) or [.. GetPropDynKeep] (computed),
            // and the arg expression between it and its CallMethod is a
            // balanced sub-language (nested member calls close their own
            // markers first). A marker stack over the linear op stream
            // therefore nests exactly like parentheses; an inline site is
            // a CallMethod argc==1 closing a MATH marker — a bare-identifier
            // receiver whose GetProp loaded sin/cos/sqrt/abs/floor. The
            // runtime guard re-verifies callee identity (the engine's own
            // tagged builtin) and a Number argument on every execution, so
            // replaced callees and coercion shapes run the normal path.
            var mathInlineByPc = new Dictionary<int, int>();
            {
                var pending = new List<int>();   // -1 = non-math marker, ≥0 = Math propId
                int scan3 = 0;
                while (scan3 < _buf.Length)
                {
                    var o = (JsOp)_buf[scan3];
                    int opnd3 = scan3 + 1;
                    if (o == JsOp.Dup && opnd3 < _buf.Length && (JsOp)_buf[opnd3] == JsOp.GetProp)
                    {
                        bool bareReceiver = scan3 >= 3 && (JsOp)_buf[scan3 - 3] == JsOp.LdName;
                        int propId = bareReceiver
                            ? MathPropId((string)_code.Constants[U16(opnd3 + 1)]!)
                            : -1;
                        pending.Add(propId);
                    }
                    else if (o == JsOp.GetPropDynKeep)
                    {
                        pending.Add(-1);   // computed member call: all[k](…)
                    }
                    else if (o == JsOp.CallMethod)
                    {
                        if (pending.Count > 0)
                        {
                            int marker = pending[^1];
                            pending.RemoveAt(pending.Count - 1);
                            if (marker >= 0 && U16(opnd3) == 1)
                                mathInlineByPc[scan3] = marker;
                        }
                    }
                    scan3 += 1 + JsBytecode.OperandSize(o);
                }
            }
            _mathInlineByPc = mathInlineByPc;

            // Binary-Add concat fast-path gate (see _fnHasStringConsts):
            // only functions whose constant pool carries a string literal
            // can plausibly hit string + string at runtime.
            foreach (var c in _code.Constants)
                if (c is JsValue { Type: JsType.String }) { _fnHasStringConsts = true; break; }

            // inline-cache budget: property ICs exist for every template
            // GetProp/SetProp plus one per specialized emission of the same
            // ops inside a region (spec and template are separate sites);
            // call ICs for every Call op. Reserved in one shot so the pool
            // arrays are final before any emitted code can run.
            int propIcNeed = 0, callIcNeed = 0;
            {
                var regionPcs = new HashSet<int>();
                foreach (var r in _regions)
                    foreach (var p in r.Plan.Pcs) regionPcs.Add(p);
                int scanIc = 0;
                while (scanIc < _buf.Length)
                {
                    var o = (JsOp)_buf[scanIc];
                    bool isPropName = o is JsOp.GetProp or JsOp.SetProp;
                    if (isPropName) propIcNeed++;
                    if (isPropName && regionPcs.Contains(scanIc)) propIcNeed++;
                    if (o == JsOp.Call) callIcNeed++;
                    scanIc += 1 + JsBytecode.OperandSize(o);
                }
            }
            _propIcBase = AllocPropICs(propIcNeed);
            _propIcLimit = _propIcBase + propIcNeed;
            _callIcBase = AllocCallICs(callIcNeed);
            _callIcLimit = _callIcBase + callIcNeed;

            // prologue: cache consts/stack/cells, sp = f.Sp
            LdFrame(); Ld(FrameCode); Ld(CodeConstants); _il.Emit(OpCodes.Stloc, _consts);
            LdFrame(); Ld(FrameStack); _il.Emit(OpCodes.Stloc, _stack);
            LdFrame(); Ld(FrameCells); _il.Emit(OpCodes.Stloc, _cells);
            LdFrame(); Ld(FrameSp); _il.Emit(OpCodes.Stloc, _sp);

            // entry dispatch. BUG FIX #5: the old emission fed `f.Pc - min`
            // into an N-case switch, but the cases were POSITIONAL (0..N-1),
            // so entering at any entry pc other than 0 jumped to a wrong or
            // missing case and died in BadEntry. Every OSR transfer at a loop
            // head (pc != 0) crashed — masked until now because test probes
            // compiled on the first entry (threshold=1), which never OSRs.
            //
            // Correct dispatch: map pc → pc's label. Dense switch over
            // [min..max] when the range is reasonable, else an if-chain.
            var entryList = new List<int>(entries);
            var bad = _il.DefineLabel();
            if (entryList[^1] - entryList[0] + 1 <= 1024 &&
                entryList[^1] - entryList[0] + 1 <= 8 * entryList.Count)
            {
                // dense switch: one case per pc value in [min..max]; entries
                // jump to their block, everything else falls to BadEntry.
                int min = entryList[0], max = entryList[^1];
                var cases = new EmitLabel[max - min + 1];
                for (int pc2 = min; pc2 <= max; pc2++)
                    cases[pc2 - min] = entries.Contains(pc2) ? LabelFor(pc2) : bad;
                LdFrame(); Ld(FramePc);
                _il.Emit(OpCodes.Ldc_I4, min);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Switch, cases);
            }
            else
            {
                // sparse entries over a wide pc range: if-chain on a temp
                LdFrame(); Ld(FramePc); _il.Emit(OpCodes.Stloc, _t);
                foreach (int e in entryList)
                {
                    _il.Emit(OpCodes.Ldloc, _t); _il.Emit(OpCodes.Ldc_I4, e);
                    _il.Emit(OpCodes.Beq, LabelFor(e));
                }
            }
            _il.MarkLabel(bad);
            LdFrame(); Call(MiBadEntry);

            // pass 2: emit
            int pc = 0;
            while (pc < _buf.Length)
            {
                var op = (JsOp)_buf[pc];
                int opnd = pc + 1;
                if (_regionByHead.TryGetValue(pc, out var reg))
                {
                    // the specialized emission sits BEFORE the template
                    // block: the preceding template op falls through into the
                    // guard, and the guard's failure path lands on TemplateHead
                    // (the template emission of the same op, below).
                    EmitSpecRegion(reg);
                    _il.MarkLabel(reg.TemplateHead);
                }
                else if (_labels.TryGetValue(pc, out var lab))
                    _il.MarkLabel(lab);
                EmitOp(op, opnd, pc);
                pc = opnd + JsBytecode.OperandSize(op);
            }
            _il.Emit(OpCodes.Ret);
        }

        // ── per-op emitters ────────────────────────────────────────────────

        private void EmitOp(JsOp op, int pc, int opPc)
        {
            switch (op)
            {
                case JsOp.Ldc:
                {
                    ConstToV1(U16(pc));
                    PushV1();
                    break;
                }
                case JsOp.LdcI32:
                {
                    _il.Emit(OpCodes.Ldc_R8, (double)I32(pc));
                    Call(MiFromDouble); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.LdUndef: LdsfldValue("Undefined"); break;
                case JsOp.LdNull: LdsfldValue("Null"); break;
                case JsOp.LdTrue: LdsfldValue("True"); break;
                case JsOp.LdFalse: LdsfldValue("False"); break;
                case JsOp.Pop: SpAdd(-1); break;
                case JsOp.Dup: PeekTo(_v1, 1); PushV1(); break;
                case JsOp.SpillValue:
                {
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                    break;
                }
                case JsOp.LoadValue:
                {
                    _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    LdelemValue(); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.This:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); Call(MiLoadThis); Stloc(_v1);
                    PushV1();
                    break;
                }

                // names
                case JsOp.LdName:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); Call(MiLoadNameSite); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.TypeofName:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); Call(MiTypeofNameSite); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.PrepAssign:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); SiteToStack(U16(pc)); Call(MiPrepAssignSite);
                    break;
                }
                case JsOp.StorePrepared:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); SiteToStack(U16(pc));
                    _il.Emit(OpCodes.Ldloc, _v1); Call(MiStorePreparedSite); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.StName:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); _il.Emit(OpCodes.Ldloc, _v1); Call(MiStoreNameSite);
                    break;
                }
                case JsOp.StNameNoSync:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); _il.Emit(OpCodes.Ldloc, _v1); Call(MiStoreNameNoSyncSite);
                    break;
                }
                case JsOp.DelName:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); Call(MiDeleteNameSite); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.DeclVar:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); Call(MiDeclareNameSite);
                    break;
                }

                // properties
                case JsOp.GetProp:
                {
                    StorePc(opPc);
                    // .length on a String receiver: O(1) even for a rope
                    // (the cons stores its length) — no property helper, no
                    // dictionary, no flatten
                    if ((string)_code.Constants[U16(pc)]! == "length")
                    {
                        PeekTo(_v1, 1);
                        var notStr = _il.DefineLabel();
                        var doneLen = _il.DefineLabel();
                        Ldloca(_v1); Call(MiGetType);
                        _il.Emit(OpCodes.Ldc_I4, (int)JsType.String);
                        _il.Emit(OpCodes.Bne_Un, notStr);
                        SpAdd(-1);
                        Ldloca(_v1); Call(MiStringLength);
                        _il.Emit(OpCodes.Conv_R8); Call(MiFromDouble); Stloc(_v1);
                        PushV1();
                        _il.Emit(OpCodes.Br, doneLen);
                        // non-string receiver: the regular path (target
                        // already in _v1, popped from the stack)
                        _il.MarkLabel(notStr);
                        SpAdd(-1);
                        if (_icDisabled)
                        {
                            _il.Emit(OpCodes.Ldloc, _v1); ConstStringToStack(U16(pc));
                            Call(MiGetProperty); Stloc(_v1);
                            PushV1();
                        }
                        else
                        {
                            EmitPropGetIC(U16(pc), NextPropIc());
                            PushLocal(_v2);
                        }
                        _il.MarkLabel(doneLen);
                        break;
                    }
                    if (_icDisabled)
                    {
                        PopTo(_v1);
                        _il.Emit(OpCodes.Ldloc, _v1); ConstStringToStack(U16(pc)); Call(MiGetProperty); Stloc(_v1);
                        PushV1();
                    }
                    else
                    {
                        PopTo(_v1);
                        EmitPropGetIC(U16(pc), NextPropIc());
                        PushLocal(_v2);
                    }
                    break;
                }
                case JsOp.GetPropDyn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    EmitArrayGetFast();
                    PushLocal(_v3);
                    break;
                }
                case JsOp.GetPropDynKeep:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    PeekTo(_v2, 1);
                    EmitArrayGetFast();
                    PushLocal(_v3);
                    break;
                }
                case JsOp.SetProp:
                {
                    StorePc(opPc);
                    if (_icDisabled)
                    {
                        PopTo(_v1); PopTo(_v2);
                        _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _v2); ConstStringToStack(U16(pc));
                        _il.Emit(OpCodes.Ldloc, _v1); Call(MiSetPropVals);
                        PushV1();
                    }
                    else
                    {
                        PopTo(_v1); PopTo(_v2);
                        EmitPropSetIC(U16(pc), NextPropIc());
                        PushLocal(_v1);
                    }
                    break;
                }
                case JsOp.SetPropDyn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2); PopTo(_v3);
                    EmitArraySetFast();
                    PushLocal(_v1);
                    break;
                }
                case JsOp.DelProp:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldloc, _v1); ConstStringToStack(U16(pc)); Call(MiDeleteMember); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.DelPropDyn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1); Call(MiDelPropDynVals); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.GetIndexName:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc)); SiteToStack(U16(pc + 2));
                    Call(MiGetIndexNameSiteOp); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.AddI32:
                {
                    StorePc(opPc);
                    int n = I32(pc);
                    PeekTo(_v1, 1);
                    var next = _il.DefineLabel();
                    var slow = _il.DefineLabel();
                    Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT);
                    _il.Emit(OpCodes.Bne_Un, slow);
                    _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                    Ldloca(_v1); Call(MiGetNumber); _il.Emit(OpCodes.Ldc_R8, (double)n); _il.Emit(OpCodes.Add);
                    Call(MiFromDouble); StelemValue();
                    _il.Emit(OpCodes.Br, next);
                    _il.MarkLabel(slow);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _v1); _il.Emit(OpCodes.Ldc_I4, n);
                    Call(MiAddI32Op); StoreAt(1);
                    _il.MarkLabel(next);
                    break;
                }
                case JsOp.SetPropCells:
                {
                    StorePc(opPc);
                    PeekTo(_v1, 1);
                    _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldc_I4, U16(pc + 2)); _il.Emit(OpCodes.Ldloc, _v1); Call(MiSetPropCellsOp);
                    break;
                }
                case JsOp.NavMemberIfString:
                {
                    StorePc(opPc);
                    EmitFrameBranchOp(MiNavMemberIfStringOp, U16(pc), I32(pc + 2), takesArgK: true);
                    break;
                }
                case JsOp.NavMemberDynIfString:
                {
                    StorePc(opPc);
                    EmitFrameBranchOp(MiNavMemberDynIfStringOp, -1, I32(pc), takesArgK: false);
                    break;
                }
                case JsOp.NavIfString:
                {
                    StorePc(opPc);
                    EmitFrameBranchOp(MiNavIfStringOp, -1, I32(pc), takesArgK: false);
                    break;
                }
                case JsOp.SetPropForIn:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc)); Call(MiSetPropForInOp);
                    SpIn();
                    break;
                }
                case JsOp.SetPropDynForIn:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); Call(MiSetPropDynForInOp);
                    SpIn();
                    break;
                }

                // calls & construction
                case JsOp.Call:
                {
                    StorePc(opPc);
                    EmitCallIC(opPc, U16(pc), U16(pc + 2));
                    break;
                }
                case JsOp.CallMethod:
                {
                    StorePc(opPc);
                    if (_mathInlineByPc.TryGetValue(opPc, out int mprop))
                    {
                        EmitMathCallInline(mprop);
                        break;
                    }
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc)); Call(MiCallMethodOp);
                    SpIn();
                    break;
                }
                case JsOp.New:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc)); _il.Emit(OpCodes.Ldc_I4, U16(pc + 2));
                    Call(MiNewOp);
                    SpIn();
                    break;
                }
                case JsOp.MakeFunc:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsFunctionInfo));
                    Call(MiMakeFuncValue); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.FuncDecl:
                {
                    StorePc(opPc);
                    // BUG FIX #6: FuncDeclOp takes the constant INDEX (it
                    // reads Constants[k] itself), but this used to load and
                    // castclass the FuncDeclInfo OBJECT and push that in the
                    // int32 slot — a call whose stack types disagree with the
                    // signature. Tier-0 executes it anyway; the runtime's
                    // tier-up rejects the method mid-loop with
                    // InvalidProgramException (only visible in long-running
                    // compiled loops with a top-level function declaration).
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc)); Call(MiFuncDeclOp);
                    break;
                }

                // literals
                case JsOp.NewArray:
                {
                    StorePc(opPc);
                    Call(MiNewArrayValue); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.ArrayPut:
                {
                    StorePc(opPc);
                    PeekTo(_v1, 1); PeekTo(_v2, 2);
                    _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiArrayPutVals);
                    SpAdd(-1);
                    break;
                }
                case JsOp.ArrayFinish:
                {
                    StorePc(opPc);
                    PeekTo(_v1, 1);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _v1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiArrayFinishVals);
                    break;
                }
                case JsOp.NewObject:
                {
                    StorePc(opPc);
                    Call(MiNewObjectValue); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.PutProp:
                {
                    StorePc(opPc);
                    PopTo(_v1); PeekTo(_v2, 1);
                    _il.Emit(OpCodes.Ldloc, _v2); ConstStringToStack(U16(pc)); _il.Emit(OpCodes.Ldloc, _v1);
                    Call(MiPutPropVals);
                    break;
                }
                case JsOp.PutPropDyn:
                {
                    // BUG FIX (latent, from the Phase 4 emitter): the old
                    // body did SpAdd(-2) BEFORE reading the operands, then
                    // read stack[sp-1] into all three locals — i.e. it
                    // called PutPropDynVals(obj, obj, obj), storing the
                    // object under its own stringification and popping one
                    // value too many. Any JIT'd object literal with computed
                    // keys ({ 0: "zero" }) silently built
                    // { "[object Object]": obj } and smashed the stack depth.
                    // The real op (see the VM): pop value, pop key, PEEK the
                    // object — it stays for the next literal property.
                    StorePc(opPc);
                    PopTo(_v1);      // value
                    PopTo(_v2);      // key
                    PeekTo(_v3, 1);  // obj stays on the stack
                    _il.Emit(OpCodes.Ldloc, _v3); _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1);
                    Call(MiPutPropDynVals);
                    break;
                }
                case JsOp.NewRegex:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsRegexInfo));
                    Call(MiNewRegexValue); Stloc(_v1);
                    PushV1();
                    break;
                }

                // operators
                case JsOp.Binary:
                {
                    StorePc(opPc);
                    EmitBinary(pc, compound: false);
                    break;
                }
                case JsOp.Compound:
                {
                    StorePc(opPc);
                    EmitBinary(pc, compound: true);
                    break;
                }
                case JsOp.UpdateName:
                {
                    StorePc(opPc);
                    var sub = (JsBinOp)_buf[pc]; bool pre = _buf[pc + 1] != 0;
                    _il.Emit(OpCodes.Ldarg_0); SiteToStack(U16(pc + 2));
                    _il.Emit(OpCodes.Ldc_I4, (int)sub); _il.Emit(pre ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    Call(MiUpdateNameSite); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.UpdateProp:
                {
                    StorePc(opPc);
                    var sub = (JsBinOp)_buf[pc]; bool pre = _buf[pc + 1] != 0;
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, (int)sub); _il.Emit(pre ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc + 2)); Call(MiUpdatePropOp);
                    SpIn();
                    break;
                }
                case JsOp.Unary:
                {
                    StorePc(opPc);
                    var sub = (JsBinOp)_buf[pc];
                    PeekTo(_v1, 1);
                    _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Ldc_I4, (int)sub); _il.Emit(OpCodes.Ldloc, _v1);
                    Call(MiUnaryOp); StelemValue();
                    break;
                }
                case JsOp.OpIn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1); Call(MiInOp); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.OpInstanceof:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1); Call(MiInstanceofOp); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.Throw:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldloc, _v1); Call(MiThrowJs);
                    break;
                }
                case JsOp.RuntimeError:
                {
                    StorePc(opPc);
                    ConstStringToStack(U16(pc)); Call(MiThrowRuntimeError);
                    break;
                }

                // control flow
                case JsOp.Jmp: _il.Emit(OpCodes.Br, LabelFor(I32(pc))); break;
                case JsOp.JmpTrue:
                {
                    PopTo(_v1);
                    Ldloca(_v1); Call(MiToBoolean);
                    _il.Emit(OpCodes.Brtrue, LabelFor(I32(pc)));
                    break;
                }
                case JsOp.JmpFalse:
                {
                    PopTo(_v1);
                    Ldloca(_v1); Call(MiToBoolean);
                    _il.Emit(OpCodes.Brfalse, LabelFor(I32(pc)));
                    break;
                }
                case JsOp.JmpTrueKeep:
                {
                    PeekTo(_v1, 1);
                    Ldloca(_v1); Call(MiToBoolean);
                    var next = _il.DefineLabel();
                    _il.Emit(OpCodes.Brfalse, next);
                    SpAdd(-1);
                    _il.Emit(OpCodes.Br, LabelFor(I32(pc)));
                    _il.MarkLabel(next);
                    break;
                }
                case JsOp.JmpFalseKeep:
                {
                    PeekTo(_v1, 1);
                    Ldloca(_v1); Call(MiToBoolean);
                    var next = _il.DefineLabel();
                    _il.Emit(OpCodes.Brtrue, next);
                    SpAdd(-1);
                    _il.Emit(OpCodes.Br, LabelFor(I32(pc)));
                    _il.MarkLabel(next);
                    break;
                }
                case JsOp.CheckFlow:
                {
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldfld, FiFlow);
                    _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Bne_Un, LabelFor(I32(pc)));
                    break;
                }
                case JsOp.Checkpoint:
                {
                    StorePc(opPc);
                    EmitCountdown();
                    break;
                }
                case JsOp.LoopBackedge:
                {
                    StorePc(opPc);
                    EmitCountdown();
                    _il.Emit(OpCodes.Br, LabelFor(I32(pc)));
                    break;
                }
                case JsOp.ExitsLoop:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiExitsLoopOp);
                    _il.Emit(OpCodes.Brtrue, LabelFor(I32(pc + 2)));
                    break;
                }
                case JsOp.ConsumeBreak:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiConsumeBreakOp);
                    break;
                }

                // with / for-in
                case JsOp.WithEnter:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); Call(MiWithEnterOp);
                    SpIn();
                    break;
                }
                case JsOp.WithExit:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); Call(MiWithExitOp);
                    break;
                }
                case JsOp.ForInPrep:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiForInPrepOp);
                    SpIn();
                    break;
                }
                case JsOp.ForInNext:
                {
                    StorePc(opPc);
                    SpOut();
                    var next = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiForInNextOp);
                    _il.Emit(OpCodes.Brtrue, next);
                    SpIn();
                    _il.Emit(OpCodes.Br, LabelFor(I32(pc + 2)));
                    _il.MarkLabel(next);
                    SpIn();
                    break;
                }
                case JsOp.ForInDone:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiForInDoneOp);
                    SpIn();
                    break;
                }

                // try/catch/finally
                case JsOp.CatchEnter:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiCatchEnterOp);
                    SpIn();
                    break;
                }
                case JsOp.FinallyEnter:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiFinallyEnterOp);
                    break;
                }
                case JsOp.FinallyEnd:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiFinallyEndOp);
                    break;
                }
                case JsOp.FlowBreak:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiSetFlowBreakOp);
                    break;
                }
                case JsOp.FlowContinue:
                {
                    StorePc(opPc);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    Call(MiSetFlowContinueOp);
                    break;
                }
                case JsOp.FlowReturn:
                {
                    StorePc(opPc);
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _v1); Call(MiSetFlowReturnOp);
                    break;
                }

                // statement plumbing
                case JsOp.StashResult:
                {
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                    break;
                }
                case JsOp.UnstashResult:
                {
                    _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, U16(pc));
                    LdelemValue(); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.DebugIfTest:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_1); Call(MiDebugIfTestOp);
                    SpIn();
                    break;
                }
                case JsOp.Return:
                {
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldloc, _v1);
                    _il.Emit(OpCodes.Stfld, FrameResult);
                    _il.Emit(OpCodes.Ret);
                    break;
                }

                default:
                    throw new NotSupportedException($"JIT: unsupported opcode {op}");
            }
        }

        // ═════════════════════════════════════════════════════════════════
        // Region specialization emission — the unboxed tier. Emitted before
        // the template block of the region head; every entry into the loop
        // goes through the guard (probe), every failure path lands in the
        // template emission of the same pcs.
        // ═════════════════════════════════════════════════════════════════

        private void EmitSpecRegion(RegionSpec reg)
        {
            var plan = reg.Plan;
            int head = plan.Head;
            int stateCell = _code.RefSlotCount + _code.SiteSlotCount + reg.RegionIndex;   // per-region cell

            var own = new LocalBuilder[plan.Names.Length];
            for (int i = 0; i < own.Length; i++) own[i] = _il.DeclareLocal(typeof(double));
            var stLocal = _il.DeclareLocal(typeof(RegionState));
            var okLocal = _il.DeclareLocal(typeof(bool));
            var tD1 = _il.DeclareLocal(typeof(double));
            var tD2 = _il.DeclareLocal(typeof(double));

            // pinned-receiver locals: the guard verifies each pin once per
            // region ENTRY and caches the object, its live slot stores (the
            // Properties dictionary / fast element arrays) and the bounds
            // the LICM accesses check against. Pins are never stored to
            // inside the region, so the object cannot change mid-loop; the
            // dictionary reference is immutable for the object's lifetime,
            // and element writes below the cached bounds can never resize
            // the backing store.
            var pinObj = new LocalBuilder[plan.Pins.Length];
            var pinVal = new LocalBuilder[plan.Pins.Length];
            var pinDict = new LocalBuilder[plan.Pins.Length];
            var pinFe = new LocalBuilder[plan.Pins.Length];
            var pinPresent = new LocalBuilder[plan.Pins.Length];
            var pinLen = new LocalBuilder[plan.Pins.Length];
            var pinFeLen = new LocalBuilder[plan.Pins.Length];
            for (int i = 0; i < plan.Pins.Length; i++)
            {
                pinObj[i] = _il.DeclareLocal(typeof(JsObject));
                pinVal[i] = _il.DeclareLocal(typeof(JsValue));
                pinDict[i] = plan.Pins[i].NeedsNamedDict ? _il.DeclareLocal(typeof(Dictionary<string, JsValue>)) : null!;
                pinFe[i] = plan.Pins[i].NeedsElement ? _il.DeclareLocal(typeof(JsValue[])) : null!;
                pinPresent[i] = plan.Pins[i].NeedsElement ? _il.DeclareLocal(typeof(bool[])) : null!;
                pinLen[i] = plan.Pins[i].NeedsElementWrite ? _il.DeclareLocal(typeof(int)) : null!;
                pinFeLen[i] = plan.Pins[i].NeedsElement ? _il.DeclareLocal(typeof(int)) : null!;
            }

            // ── guard: sp == 0, sticky-deopt check, per-site probe, seed the unboxed locals ──
            _il.MarkLabel(reg.Guard);
            {
                var spBad = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _sp);
                _il.Emit(OpCodes.Brtrue, spBad);

                // pending flow (a break/continue/return unwinding toward the
                // region) must run the template — no op inside a specialized
                // region can observe or consume it.
                _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldfld, FiFlow);
                _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Bne_Un, spBad);

                // sticky deopt: a frame that already deoptimized out of
                // this region (or whose probe already failed once) goes
                // straight to the template — no re-probe, no per-iteration
                // guard cost. Without this a loop that can never specialize
                // (an object-typed candidate, a tagged value feeding
                // arithmetic) pays probe-or-deopt on every back-edge.
                var goProbe = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, stateCell);
                Call(MiIsRegionDeopted);
                _il.Emit(OpCodes.Brtrue, reg.TemplateHead);
                _il.MarkLabel(goProbe);

                // the (sites, stores) constants live in the region pool —
                // the guard used to rebuild both arrays per entry
                int regionConstIdx = AllocRegionArrays(plan.ProbeSites, plan.Stores);
                LdFrame(); _il.Emit(OpCodes.Ldc_I4, stateCell);
                _il.Emit(OpCodes.Ldsfld, FiRegionSitesPool);
                _il.Emit(OpCodes.Ldc_I4, regionConstIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldsfld, FiRegionStoresPool);
                _il.Emit(OpCodes.Ldc_I4, regionConstIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                Call(MiEnsureRegionState);
                _il.Emit(OpCodes.Stloc, stLocal);

                // probe failures turn sticky after MaxProbeFailures. Pin names are
                // skipped here — they are verified by the pin probes below
                // (a pinned object would always fail a numeric probe and
                // kill the region it is supposed to serve).
                var probeFail = _il.DefineLabel();
                for (int i = 0; i < plan.ProbeSites.Length; i++)
                {
                    if (plan.PinIndexOf(plan.Names[i]) >= 0) continue;   // pin, not owned
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, FindSiteConst(plan.ProbeSites[i]));
                    _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsNameSite));
                    _il.Emit(OpCodes.Ldloca_S, okLocal);
                    Call(MiProbeSite);
                    _il.Emit(OpCodes.Stloc, own[i]);
                    _il.Emit(OpCodes.Ldloc, okLocal);
                    _il.Emit(OpCodes.Brfalse, probeFail);
                }

                // pin probes: verify the loop-invariant receivers once per
                // entry and hoist their slot stores. Element roles require a
                // dense Array (live FastElements + cached length, no ReadOnly
                // attrs for LICM writes); named roles require a non-Arguments
                // plain object (Arguments index properties write through to
                // mapped parameters — never cached) with no ReadOnly attrs
                // when the region writes. No call inside a region can add
                // attributes mid-loop, so the entry-time check is sound for
                // the region's lifetime.
                for (int i = 0; i < plan.Pins.Length; i++)
                {
                    var pin = plan.Pins[i];
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, FindSiteConst(pin.ProbeSite));
                    _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsNameSite));
                    Call(MiProbePinSite);
                    _il.Emit(OpCodes.Stloc, pinObj[i]);
                    _il.Emit(OpCodes.Ldloc, pinObj[i]);
                    _il.Emit(OpCodes.Brfalse, probeFail);
                    if (pin.NeedsElement)
                    {
                        _il.Emit(OpCodes.Ldloc, pinObj[i]); Call(MiGetClass);
                        _il.Emit(OpCodes.Ldstr, "Array"); Call(MiStringEq);
                        _il.Emit(OpCodes.Brfalse, probeFail);
                        _il.Emit(OpCodes.Ldloc, pinObj[i]); _il.Emit(OpCodes.Ldfld, FiFastElements);
                        _il.Emit(OpCodes.Stloc, pinFe[i]);
                        _il.Emit(OpCodes.Ldloc, pinFe[i]);
                        _il.Emit(OpCodes.Brfalse, probeFail);
                        _il.Emit(OpCodes.Ldloc, pinObj[i]); _il.Emit(OpCodes.Ldfld, FiFastElementPresent);
                        _il.Emit(OpCodes.Stloc, pinPresent[i]);
                        _il.Emit(OpCodes.Ldloc, pinPresent[i]);
                        _il.Emit(OpCodes.Brfalse, probeFail);
                        _il.Emit(OpCodes.Ldloc, pinFe[i]); _il.Emit(OpCodes.Ldlen); _il.Emit(OpCodes.Conv_I4);
                        _il.Emit(OpCodes.Stloc, pinFeLen[i]);
                        if (pin.NeedsElementWrite)
                        {
                            _il.Emit(OpCodes.Ldloc, pinObj[i]); _il.Emit(OpCodes.Ldfld, FiFastLength);
                            _il.Emit(OpCodes.Stloc, pinLen[i]);
                            _il.Emit(OpCodes.Ldloc, pinLen[i]); _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Blt, probeFail);
                            _il.Emit(OpCodes.Ldloc, pinObj[i]); _il.Emit(OpCodes.Ldfld, FiObjHasReadOnly);
                            _il.Emit(OpCodes.Brtrue, probeFail);
                        }
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldloc, pinObj[i]); Call(MiGetClass);
                        _il.Emit(OpCodes.Ldstr, "Arguments"); Call(MiStringEq);
                        _il.Emit(OpCodes.Brtrue, probeFail);
                        if (pin.NeedsNamedWrite)
                        {
                            _il.Emit(OpCodes.Ldloc, pinObj[i]); _il.Emit(OpCodes.Ldfld, FiObjHasReadOnly);
                            _il.Emit(OpCodes.Brtrue, probeFail);
                        }
                    }
                    _il.Emit(OpCodes.Ldloc, pinObj[i]); Call(MiFromObject);
                    _il.Emit(OpCodes.Stloc, pinVal[i]);
                    if (pin.NeedsNamedDict)
                    {
                        _il.Emit(OpCodes.Ldloc, pinObj[i]); Call(MiGetProperties);
                        _il.Emit(OpCodes.Stloc, pinDict[i]);
                    }
                }

                // resolve the region's assign sinks ONCE per entry: the
                // region's ops cannot change the scope chain, so a sink
                // resolved here stays valid for the whole region — and a
                // deopt at StorePrepared lands in the template emission
                // which reads it. (Doing this per PrepAssign op instead
                // cost a scope walk per iteration; doing it NOT AT ALL made
                // that deopt read a null sink and crash — regress-466262.)
                foreach (int prepK in plan.PrepConsts)
                {
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    SiteToStack(prepK);
                    Call(MiPrepAssignSite);
                }

                EmitRegionLog($"REGION_ENTER {_code.DebugName} head={head}");
                _il.Emit(OpCodes.Br, reg.SpecLabels[head]);

                _il.MarkLabel(probeFail);
                _il.Emit(OpCodes.Ldloc, stLocal); Call(MiNoteProbeFailure);
                _il.Emit(OpCodes.Br, reg.TemplateHead);

                _il.MarkLabel(spBad);
                EmitRegionLog($"REGION_SKIP {_code.DebugName} head={head}: stack not empty or flow pending");
                _il.Emit(OpCodes.Br, reg.TemplateHead);
            }

            // ── spec body ────────────────────────────────────────────────
            int sp = 0;
            int[] kinds = Array.Empty<int>();

            void SetKinds(int[] k) { kinds = k; }
            int[] Push(int kind)
            {
                var r = new int[sp + 1];
                Array.Copy(kinds, r, sp);
                r[sp] = kind;
                return r;
            }

            void MaterializeDepth(int depth, int kind)
            {
                // depth is the ABSTRACT SLOT INDEX (kinds[depth],
                // _specD[depth]) — and slot i lives at frame stack[i]
                // (both arrays are bottom-indexed). This used to compute
                // _sp - depth - 1 (a depth-from-top mirror), so every
                // materialization wrote the value into the WRONG frame
                // slot: a deopt like `s += a + 'x'` (unboxed s, a below a
                // tagged 'x') clobbered 'x' with boxed s and left a's
                // slot stale, and the template then computed NaN for the
                // first iteration (verified: interpreter "00x3x…" vs jit
                // "NaN3x…" on a 5-iteration differential probe).
                if (kind >= KMathBase)
                    return;   // Math callee: already tagged on the frame slot
                _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldc_I4, depth);
                if (kind == KNum) { _il.Emit(OpCodes.Ldloc, _specD[depth]); Call(MiFromDouble); }
                else if (kind == KBool) { _il.Emit(OpCodes.Ldloc, _specB[depth]); Call(MiFromBool); }
                else { _il.Emit(OpCodes.Ldloc, pinVal[kind - KPinBase]); }
                StelemValue();
            }

            void MaterializeAll()
            {
                for (int i = 0; i < sp; i++)
                    if (kinds[i] != KTagged)
                        MaterializeDepth(i, kinds[i]);
            }

            void SpillOwned()
            {
                for (int i = 0; i < plan.Names.Length; i++)
                {
                    if (!plan.Stores[i]) continue;
                    _il.Emit(OpCodes.Ldloc, stLocal); _il.Emit(OpCodes.Ldfld, FiRegionValues);
                    _il.Emit(OpCodes.Ldc_I4, i); _il.Emit(OpCodes.Ldloc, own[i]);
                    _il.Emit(OpCodes.Stelem_R8);
                }
                _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, stLocal);
                Call(MiSpillRegion);
            }

            void DeoptTo(int opPc)
            {
                EmitRegionLog($"REGION_DEOPT {_code.DebugName} head={head} pc={opPc} op={(JsOp)_buf[opPc]} kinds=[{string.Join(",", kinds)}]");
                // sticky: this frame never re-enters the region
                _il.Emit(OpCodes.Ldloc, stLocal); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stfld, FiRegionDeopted);
                MaterializeAll(); SpillOwned(); _il.Emit(OpCodes.Br, LabelFor(opPc));
            }
            void ExitTo(int targetPc) { MaterializeAll(); SpillOwned(); _il.Emit(OpCodes.Br, LabelFor(targetPc)); }

            void ReconcileTo(int targetPc)
            {
                var target = plan.EntryKinds[targetPc];
                for (int i = 0; i < sp; i++)
                    if (kinds[i] != KTagged && target[i] == KTagged)
                        MaterializeDepth(i, kinds[i]);
                _il.Emit(OpCodes.Br, reg.SpecLabels[targetPc]);
            }

            // the debug hooks take a JsValue, and the call is verified even when
            // logging is off, so a raw double here invalidates the whole method
            void LoadBoxed(LocalBuilder number)
            {
                _il.Emit(OpCodes.Ldloc, number); Call(MiFromDouble);
            }

            void EmitDebugVar(string name, Action loadValue, MethodInfo mi)
            {
                var skip = _il.DefineLabel();
                _il.Emit(OpCodes.Ldsfld, FiJsDebugEnabled);
                _il.Emit(OpCodes.Brfalse_S, skip);
                _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldstr, name);
                loadValue(); Call(mi);
                _il.MarkLabel(skip);
            }

            // ── LICM helpers: reads/writes on a pinned array's cached
            // backing store. Every check failure deopts (sticky) with the
            // operands still tracked, so MaterializeAll boxes them into
            // the frame slots the template op at opPc reads. The window
            // cap (DenseWindowLimit) also guarantees Conv_I4 cannot
            // overflow. ────────────────────────────────────────────────

            // integral in-window key → int index in _i; anything else deopts
            void EmitKeyIntChecks(int opPcOfMiss, Action loadKeyDouble)
            {
                var deoptL = _il.DefineLabel();
                loadKeyDouble();
                _il.Emit(OpCodes.Stloc, tD1);
                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ldc_R8, 0.0); _il.Emit(OpCodes.Blt, deoptL);
                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ldc_R8, (double)JsObject.DenseWindowLimit); _il.Emit(OpCodes.Bge, deoptL);
                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Conv_R8);
                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);
                _il.Emit(OpCodes.Brtrue, deoptL);
                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Stloc, _i);
                var doneL = _il.DefineLabel();
                _il.Emit(OpCodes.Br_S, doneL);
                _il.MarkLabel(deoptL);
                DeoptTo(opPcOfMiss);
                _il.MarkLabel(doneL);
            }

            // after EmitKeyIntChecks: bounds + hole check + element load;
            // a non-Number element deopts. Leaves the element's double on
            // the IL eval stack.
            void EmitPinnedElemReadTail(int pi, int opPcOfMiss)
            {
                // A boolean element may stay unboxed only if a branch consumes
                // it at once: anywhere else `true` would turn into 1.
                int next = opPcOfMiss + 1 + JsBytecode.OperandSize((JsOp)_buf[opPcOfMiss]);
                if ((JsOp)_buf[next] == JsOp.DebugIfTest) next++;   // sits between an `if` test and its jump
                bool feedsBranch = (JsOp)_buf[next] is JsOp.JmpTrue or JsOp.JmpFalse;
                var deoptL = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, pinFeLen[pi]); _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, deoptL);
                _il.Emit(OpCodes.Ldloc, pinPresent[pi]); _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ldelem, typeof(bool));
                _il.Emit(OpCodes.Brfalse, deoptL);
                _il.Emit(OpCodes.Ldloc, pinFe[pi]); _il.Emit(OpCodes.Ldloc, _i); LdelemValue(); _il.Emit(OpCodes.Stloc, _v1);
                var typeOk = _il.DefineLabel();
                Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Beq, typeOk);
                if (feedsBranch)
                {
                    Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, (int)JsType.Boolean); _il.Emit(OpCodes.Beq, typeOk);
                }
                _il.Emit(OpCodes.Br, deoptL);
                _il.MarkLabel(typeOk);
                Ldloca(_v1); Call(feedsBranch ? MiToNumber : MiGetNumber);
                var doneL = _il.DefineLabel();
                _il.Emit(OpCodes.Br_S, doneL);
                _il.MarkLabel(deoptL);
                DeoptTo(opPcOfMiss);
                _il.MarkLabel(doneL);
            }

            // after EmitKeyIntChecks: in-bounds write (below the cached
            // array length AND the flat capacity — never a growth, never a
            // length bump) + present-bit store.
            void EmitPinnedElemWriteTail(int pi, int opPcOfMiss, Action loadBoxedValue)
            {
                var deoptL = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, pinLen[pi]); _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, deoptL);
                _il.Emit(OpCodes.Ldloc, pinFeLen[pi]); _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, deoptL);
                _il.Emit(OpCodes.Ldloc, pinFe[pi]); _il.Emit(OpCodes.Ldloc, _i);
                loadBoxedValue();
                StelemValue();
                _il.Emit(OpCodes.Ldloc, pinPresent[pi]); _il.Emit(OpCodes.Ldloc, _i);
                _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stelem, typeof(bool));
                var doneL = _il.DefineLabel();
                _il.Emit(OpCodes.Br_S, doneL);
                _il.MarkLabel(deoptL);
                DeoptTo(opPcOfMiss);
                _il.MarkLabel(doneL);
            }

            /// <summary>Box the abstract stack value at slot index `slot`
            /// (the KNum/KBool payload or the tagged frame slot) onto the
            /// IL eval stack.</summary>
            void LoadBoxedSlotValue(int slot, int kind)
            {
                if (kind == KNum) { _il.Emit(OpCodes.Ldloc, _specD[slot]); Call(MiFromDouble); }
                else if (kind == KBool) { _il.Emit(OpCodes.Ldloc, _specB[slot]); Call(MiFromBool); }
                else if (kind >= KPinBase) { _il.Emit(OpCodes.Ldloc, pinVal[kind - KPinBase]); }
                else
                {
                    _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                    _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                    LdelemValue();
                }
            }

            foreach (int opPc in plan.Pcs)
            {
                _il.MarkLabel(reg.SpecLabels[opPc]);

                // join: fallthrough and branched-in paths align to the
                // analysis' recorded entry state; a degraded depth means this
                // path holds it unboxed while the join expects it in the
                // frame array — materialize before continuing.
                var entryKinds = plan.EntryKinds[opPc];
                if (entryKinds.Length == sp)
                {
                    for (int i = 0; i < sp; i++)
                        if (kinds[i] != KTagged && entryKinds[i] == KTagged)
                            MaterializeDepth(i, kinds[i]);
                }
                else
                {
                    // fallthrough from a keep-branch (value stays) or a
                    // shorter path — realign to the recorded state
                    sp = entryKinds.Length;
                }
                SetKinds(entryKinds);

                var op = (JsOp)_buf[opPc];
                int opnd = opPc + 1;
                if (Environment.GetEnvironmentVariable("RETRO96_JIT_DEBUG") == "1")
                    Console.Error.WriteLine($"SPEC op={op} pc={opPc} sp={sp} kinds=[{string.Join(",", kinds)}]");
                try
                {
                switch (op)
                {
                    case JsOp.LdcI32:
                        _il.Emit(OpCodes.Ldc_R8, (double)I32(opnd));
                        _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                        kinds = Push(KNum); sp++;
                        break;

                    case JsOp.Ldc:
                    {
                        int k = U16(opnd);
                        if (_code.Constants[k] is JsValue { Type: JsType.Number } num)
                        {
                            _il.Emit(OpCodes.Ldc_R8, num.GetNumber());
                            _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                            kinds = Push(KNum); sp++;
                        }
                        else
                        {
                            ConstToV1(k); PushV1();   // writes the array + SpAdd
                            kinds = Push(KTagged); sp++;
                        }
                        break;
                    }
                    case JsOp.LdUndef: LdsfldValue("Undefined"); kinds = Push(KTagged); sp++; break;
                    case JsOp.LdNull: LdsfldValue("Null"); kinds = Push(KTagged); sp++; break;
                    case JsOp.LdTrue: LdsfldValue("True"); kinds = Push(KTagged); sp++; break;
                    case JsOp.LdFalse: LdsfldValue("False"); kinds = Push(KTagged); sp++; break;

                    case JsOp.LdName:
                    {
                        var site = (JsNameSite)_code.Constants[U16(opnd)]!;
                        int pinIdx = plan.PinIndexOf(site.Name);
                        if (pinIdx >= 0)
                        {
                            // pinned receiver: no unboxed local — the object
                            // lives in pinObj/pinVal and materializes lazily
                            SpAdd(1);
                            EmitDebugVar(site.Name, () => _il.Emit(OpCodes.Ldloc, pinVal[pinIdx]), MiDebugVariableRead);
                            kinds = Push(KPinBase + pinIdx); sp++;
                            break;
                        }
                        int idx = plan.SiteIndex(site);
                        _il.Emit(OpCodes.Ldloc, own[idx]);
                        _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                        EmitDebugVar(site.Name, () => LoadBoxed(_specD[sp]), MiDebugVariableRead);
                        kinds = Push(KNum); sp++;
                        break;
                    }
                    case JsOp.PrepAssign:
                        // a no-op in spec mode — the guard resolved this
                        // region's assign sinks once at entry (see
                        // RegionPlan.PrepConsts); the scope chain cannot
                        // change inside a region, so the sink stays valid
                        // for the region's lifetime, including deopts.
                        break;

                    case JsOp.DeclVar:
                        break;

                    case JsOp.StorePrepared:
                    {
                        var site = (JsNameSite)_code.Constants[U16(opnd)]!;
                        int idx = plan.SiteIndex(site);
                        if (kinds[sp - 1] != KNum) { DeoptTo(opPc); break; }
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        _il.Emit(OpCodes.Stloc, own[idx]);
                        EmitDebugVar(site.Name, () => LoadBoxed(_specD[sp - 1]), MiDebugVariableWrite);
                        // pop+push the same value: the slot stays live
                        break;
                    }
                    case JsOp.StName or JsOp.StNameNoSync:
                    {
                        var site = (JsNameSite)_code.Constants[U16(opnd)]!;
                        int idx = plan.SiteIndex(site);
                        if (kinds[sp - 1] != KNum) { DeoptTo(opPc); break; }
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        _il.Emit(OpCodes.Stloc, own[idx]);
                        EmitDebugVar(site.Name, () => LoadBoxed(_specD[sp - 1]), MiDebugVariableWrite);
                        SpAdd(-1); sp--;
                        break;
                    }
                    case JsOp.UpdateName:
                    {
                        var site = (JsNameSite)_code.Constants[U16(opnd + 2)]!;
                        int idx = plan.SiteIndex(site);
                        bool prefix = _buf[opnd + 1] != 0;
                        var sub = (JsBinOp)_buf[opnd];
                        double delta = sub == JsBinOp.Inc ? 1.0 : -1.0;
                        // own = own + delta; push = prefix ? own : own - delta
                        _il.Emit(OpCodes.Ldloc, own[idx]);
                        _il.Emit(OpCodes.Ldc_R8, delta);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Stloc, own[idx]);
                        if (prefix)
                        {
                            _il.Emit(OpCodes.Ldloc, own[idx]);
                        }
                        else
                        {
                            _il.Emit(OpCodes.Ldloc, own[idx]);
                            _il.Emit(OpCodes.Ldc_R8, delta);
                            _il.Emit(OpCodes.Sub);
                        }
                        _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                        EmitDebugVar(site.Name, () => LoadBoxed(own[idx]), MiDebugVariableWrite);
                        kinds = Push(KNum); sp++;
                        break;
                    }

                    case JsOp.Binary or JsOp.Compound:
                    {
                        var sub = (JsBinOp)_buf[opnd];
                        if (kinds[sp - 1] != KNum || kinds[sp - 2] != KNum || plan.DeoptPcs.Contains(opPc))
                        {
                            DeoptTo(opPc);
                            break;
                        }
                        // IL stack: left, right
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 2]);
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        int resultKind = KNum;
                        switch (sub)
                        {
                            case JsBinOp.Add: _il.Emit(OpCodes.Add); break;
                            case JsBinOp.Sub: _il.Emit(OpCodes.Sub); break;
                            case JsBinOp.Mul: _il.Emit(OpCodes.Mul); break;
                            case JsBinOp.Div: _il.Emit(OpCodes.Div); break;
                            case JsBinOp.Mod: _il.Emit(OpCodes.Rem); break;
                            case JsBinOp.Lt: _il.Emit(OpCodes.Clt); resultKind = KBool; break;
                            case JsBinOp.Gt: _il.Emit(OpCodes.Cgt); resultKind = KBool; break;
                            case JsBinOp.Eq or JsBinOp.Seq: _il.Emit(OpCodes.Ceq); resultKind = KBool; break;
                            case JsBinOp.Ne or JsBinOp.Sne:
                                _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);
                                resultKind = KBool; break;
                            case JsBinOp.Le:
                                _il.Emit(OpCodes.Clt);
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 2]);
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                                _il.Emit(OpCodes.Ceq);
                                _il.Emit(OpCodes.Or); resultKind = KBool; break;
                            case JsBinOp.Ge:
                                _il.Emit(OpCodes.Cgt);
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 2]);
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                                _il.Emit(OpCodes.Ceq);
                                _il.Emit(OpCodes.Or); resultKind = KBool; break;
                            default:
                                // §9.5 through the shared ToInt32 math
                                _il.Emit(OpCodes.Stloc, tD2);
                                _il.Emit(OpCodes.Stloc, tD1);
                                _il.Emit(OpCodes.Ldloc, tD1); Call(MiToInt32D);
                                _il.Emit(OpCodes.Ldloc, tD2); Call(MiToInt32D);
                                switch (sub)
                                {
                                    case JsBinOp.BitAnd: _il.Emit(OpCodes.And); break;
                                    case JsBinOp.BitOr: _il.Emit(OpCodes.Or); break;
                                    case JsBinOp.BitXor: _il.Emit(OpCodes.Xor); break;
                                    case JsBinOp.Shl:
                                        _il.Emit(OpCodes.Ldc_I4, 31); _il.Emit(OpCodes.And);
                                        _il.Emit(OpCodes.Shl); break;
                                    case JsBinOp.Shr:
                                        _il.Emit(OpCodes.Ldc_I4, 31); _il.Emit(OpCodes.And);
                                        _il.Emit(OpCodes.Shr); break;
                                    case JsBinOp.UShr:
                                        _il.Emit(OpCodes.Ldc_I4, 31); _il.Emit(OpCodes.And);
                                        _il.Emit(OpCodes.Shr_Un); break;
                                }
                                _il.Emit(OpCodes.Conv_R8);
                                break;
                        }
                        if (resultKind == KNum) _il.Emit(OpCodes.Stloc, _specD[sp - 2]);
                        else _il.Emit(OpCodes.Stloc, _specB[sp - 2]);
                        SpAdd(-1); sp--;
                        kinds = kinds[..^1];
                        kinds[^1] = resultKind;
                        break;
                    }

                    case JsOp.AddI32:
                    {
                        int n = I32(opnd);
                        if (kinds[sp - 1] != KNum) { DeoptTo(opPc); break; }
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        _il.Emit(OpCodes.Ldc_R8, (double)n);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                        break;
                    }

                    case JsOp.Unary:
                    {
                        var sub = (JsBinOp)_buf[opnd];
                        if (plan.DeoptPcs.Contains(opPc)) { DeoptTo(opPc); break; }
                        int kind = kinds[sp - 1];
                        switch (sub)
                        {
                            case JsBinOp.Minus:
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 1]); _il.Emit(OpCodes.Neg);
                                _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                                break;
                            case JsBinOp.Plus:
                                break;   // ToNumber of a Number is identity
                            case JsBinOp.BitNot:
                                _il.Emit(OpCodes.Ldloc, _specD[sp - 1]); Call(MiToInt32D);
                                _il.Emit(OpCodes.Not); _il.Emit(OpCodes.Conv_R8);
                                _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                                break;
                            case JsBinOp.Not:
                                EmitTruthyTest(sp - 1, kinds, sp);
                                _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);
                                _il.Emit(OpCodes.Stloc, _specB[sp - 1]);
                                kinds = kinds[..^1].Concat(new[] { KBool }).ToArray();
                                break;
                        }
                        break;
                    }

                    case JsOp.Dup:
                        if (kinds[sp - 1] >= KPinBase)
                        {
                            // same pin, one more abstract slot — no copy needed
                            SpAdd(1);
                            kinds = Push(kinds[sp - 1]); sp++;
                        }
                        else if (kinds[sp - 1] == KNum)
                        {
                            _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                            _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                            kinds = Push(KNum); sp++;
                        }
                        else if (kinds[sp - 1] == KBool)
                        {
                            _il.Emit(OpCodes.Ldloc, _specB[sp - 1]);
                            _il.Emit(OpCodes.Stloc, _specB[sp]); SpAdd(1);
                            kinds = Push(KBool); sp++;
                        }
                        else { PeekTo(_v1, 1); PushV1(); kinds = Push(KTagged); sp++; }
                        break;

                    // ── property/array accesses inside the unboxed region:
                    // the same IC/array emission the template uses, wrapped
                    // by materialization of the (possibly unboxed) operand
                    // into the frame stack and tagged-kind tracking. An
                    // unboxed target is boxed for the access; the result
                    // is a tagged value on the frame stack.
                    case JsOp.GetProp:
                    {
                        if (kinds[sp - 1] >= KPinBase)
                        {
                            // pinned receiver: hoisted-dictionary read with
                            // no per-access identity checks. Own hit + Number
                            // → unboxed; own miss → the shared GetProperty
                            // (prototype walk — read-only, safe inline); a
                            // non-Number result deopts to the template.
                            // The abstract receiver slot is REUSED for the
                            // result (pop 1 push 1 → net zero).
                            int pi = kinds[sp - 1] - KPinBase;
                            int nameK = U16(opnd);
                            int mprop = MathPropId((string)_code.Constants[nameK]!);
                            if (mprop >= 0)
                            {
                                // Math-builtin callee load: read the property
                                // LIVE from the hoisted dictionary every
                                // iteration and verify it is still the engine's
                                // genuine builtin (identity via NativeTag). A
                                // replaced Math.sin or a plain object's own
                                // `sin` data property deopts to the template's
                                // GetProp, which loads whatever is installed.
                                // The function value is written to the frame
                                // slot eagerly so any later deopt (e.g. the
                                // CallMethod with a tagged arg) materializes
                                // the real callee for the template call.
                                StorePc(opPc);
                                var mMiss = _il.DefineLabel();
                                var mDone = _il.DefineLabel();
                                _il.Emit(OpCodes.Ldloc, pinDict[pi]);
                                ConstStringToStack(nameK);
                                _il.Emit(OpCodes.Ldloca_S, _v1); Call(MiDictTryGetValue);
                                _il.Emit(OpCodes.Brfalse, mMiss);
                                Ldloca(_v1); _il.Emit(OpCodes.Ldc_I4, mprop);
                                Call(MiIsMathBuiltin);
                                _il.Emit(OpCodes.Brfalse, mMiss);
                                _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldc_I4, sp - 1);
                                _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                                _il.Emit(OpCodes.Br_S, mDone);
                                _il.MarkLabel(mMiss);
                                DeoptTo(opPc);
                                _il.MarkLabel(mDone);
                                kinds[^1] = KMathBase + mprop;
                                break;
                            }
                            StorePc(opPc);
                            var miss = _il.DefineLabel();
                            var deoptL = _il.DefineLabel();
                            var doneL = _il.DefineLabel();
                            _il.Emit(OpCodes.Ldloc, pinDict[pi]);
                            ConstStringToStack(nameK);
                            _il.Emit(OpCodes.Ldloca_S, _v1);
                            Call(MiDictTryGetValue);
                            _il.Emit(OpCodes.Brfalse, miss);
                            Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Bne_Un, deoptL);
                            Ldloca(_v1); Call(MiGetNumber); _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                            _il.Emit(OpCodes.Br_S, doneL);
                            _il.MarkLabel(miss);
                            _il.Emit(OpCodes.Ldloc, pinVal[pi]);
                            ConstStringToStack(nameK);
                            Call(MiGetProperty); Stloc(_v1);
                            Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Bne_Un, deoptL);
                            Ldloca(_v1); Call(MiGetNumber); _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                            _il.Emit(OpCodes.Br_S, doneL);
                            _il.MarkLabel(deoptL);
                            DeoptTo(opPc);
                            _il.MarkLabel(doneL);
                            kinds[^1] = KNum;
                            break;
                        }
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);
                        StorePc(opPc);
                        // target → _v1 from the frame stack, then pop
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v1);
                        SpAdd(-1); sp--; kinds = kinds[..^1];
                        EmitPropGetIC(U16(opnd), NextPropIc());
                        PushLocal(_v2);
                        kinds = Push(KTagged); sp++;
                        break;
                    }
                    case JsOp.SetProp:
                    {
                        if (kinds[sp - 2] >= KPinBase)
                        {
                            // pinned receiver: hoisted-dictionary write.
                            // 'length' on a pinned ARRAY would need
                            // WriteArrayLength semantics → deopt. The
                            // guard already verified no ReadOnly attrs
                            // (nothing inside a region can add them).
                            int pi = kinds[sp - 2] - KPinBase;
                            int valKind = kinds[sp - 1];
                            if ((string)_code.Constants[U16(opnd)]! == "length")
                            {
                                DeoptTo(opPc);
                                break;
                            }
                            StorePc(opPc);
                            _il.Emit(OpCodes.Ldloc, pinDict[pi]);
                            ConstStringToStack(U16(opnd));
                            LoadBoxedSlotValue(sp - 1, valKind);
                            Call(MiDictSetItem);
                            // pop 2 push 1: the value becomes the new top
                            SpAdd(-1); sp--;
                            kinds = kinds[..^1];
                            kinds[^1] = valKind;
                            if (valKind == KNum)
                            {
                                // old value index == sp (post-decrement); new top == sp-1
                                _il.Emit(OpCodes.Ldloc, _specD[sp]);
                                _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                            }
                            else if (valKind == KBool)
                            {
                                _il.Emit(OpCodes.Ldloc, _specB[sp]);
                                _il.Emit(OpCodes.Stloc, _specB[sp - 1]);
                            }
                            break;
                        }
                        int valKindT = kinds[sp - 1];
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);   // value
                        if (kinds[sp - 2] != KTagged) MaterializeDepth(sp - 2, kinds[sp - 2]);   // target
                        StorePc(opPc);
                        // value → _v1 (stack[Sp-1]); target → _v2 (stack[Sp-2])
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v1);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_2); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v2);
                        SpAdd(-1); sp--;
                        kinds = kinds[..^1];
                        kinds[^1] = valKindT;   // result kind = the stored value's kind
                        EmitPropSetIC(U16(opnd), NextPropIc());
                        // the result (the value) becomes the new top: write
                        // the boxed value to the frame slot and move the
                        // unboxed payload down one position
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                        if (valKindT != KTagged)
                        {
                            _il.Emit(OpCodes.Ldloc, valKindT == KNum ? _specD[sp] : _specB[sp]);
                            _il.Emit(OpCodes.Stloc, valKindT == KNum ? _specD[sp - 1] : _specB[sp - 1]);
                        }
                        break;
                    }
                    case JsOp.GetPropDyn:
                    {
                        if (kinds[sp - 2] >= KPinBase && kinds[sp - 1] == KNum)
                        {
                            // pinned array element read, unboxed key — the
                            // LICM path: checks + ldelem on the cached
                            // backing store, no VM helper.
                            // NET STACK EFFECT: pops 2 pushes 1 → -1 (the
                            // pre-pin spec emission netted 0 — unreachable
                            // dead code until pins existed)
                            int pi = kinds[sp - 2] - KPinBase;
                            StorePc(opPc);
                            EmitKeyIntChecks(opPc, () => _il.Emit(OpCodes.Ldloc, _specD[sp - 1]));
                            EmitPinnedElemReadTail(pi, opPc);
                            // NET -1: the frame pops two slots but the
                            // unboxed RESULT still occupies one physical
                            // frame slot (lazily materialized) — SpAdd(-2)
                            // desynced _sp from the abstract depth by one
                            // and every later materialization wrote the
                            // wrong slots (regress-452008 crash)
                            SpAdd(-1); sp -= 2; kinds = kinds[..^2];
                            _il.Emit(OpCodes.Stloc, _specD[sp]);
                            kinds = Push(KNum); sp++;
                            break;
                        }
                        if (kinds[sp - 2] >= KPinBase && kinds[sp - 1] != KNum)
                        {
                            // pinned receiver, tagged key: the shared live
                            // read (read-only — no cached state involved)
                            int pi = kinds[sp - 2] - KPinBase;
                            if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);
                            StorePc(opPc);
                            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                            _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                            LdelemValue(); Stloc(_v1);
                            SpAdd(-2); sp -= 2; kinds = kinds[..^2];
                            _il.Emit(OpCodes.Ldloc, pinVal[pi]);
                            _il.Emit(OpCodes.Ldloc, _v1);
                            Call(MiGetPropDynVals); Stloc(_v1);
                            PushV1();
                            kinds = Push(KTagged); sp++;
                            break;
                        }
                        if (kinds[sp - 2] != KTagged) MaterializeDepth(sp - 2, kinds[sp - 2]);   // target
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);   // key
                        StorePc(opPc);
                        // key → _v1 (stack[Sp-1]); target → _v2 (stack[Sp-2])
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v1);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_2); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v2);
                        SpAdd(-2); sp -= 2; kinds = kinds[..^2];
                        EmitArrayGetFast();
                        PushLocal(_v3);
                        kinds = Push(KTagged); sp++;
                        break;
                    }
                    case JsOp.GetPropDynKeep:
                    {
                        if (kinds[sp - 2] >= KPinBase && kinds[sp - 1] == KNum)
                        {
                            // LICM read on the pinned array; the pinned
                            // receiver stays on the abstract stack
                            int pi = kinds[sp - 2] - KPinBase;
                            StorePc(opPc);
                            EmitKeyIntChecks(opPc, () => _il.Emit(OpCodes.Ldloc, _specD[sp - 1]));
                            EmitPinnedElemReadTail(pi, opPc);
                            SpAdd(-1); sp--; kinds = kinds[..^1];
                            _il.Emit(OpCodes.Stloc, _specD[sp]);
                            SpAdd(1);
                            kinds = Push(KNum); sp++;
                            break;
                        }
                        if (kinds[sp - 2] >= KPinBase && kinds[sp - 1] != KNum)
                        {
                            // pinned receiver, tagged key: shared live read
                            int pi = kinds[sp - 2] - KPinBase;
                            if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);
                            StorePc(opPc);
                            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                            _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                            LdelemValue(); Stloc(_v1);
                            SpAdd(-1); sp--; kinds = kinds[..^1];
                            _il.Emit(OpCodes.Ldloc, pinVal[pi]);
                            _il.Emit(OpCodes.Ldloc, _v1);
                            Call(MiGetPropDynVals); Stloc(_v1);
                            PushV1();
                            kinds = Push(KTagged); sp++;
                            break;
                        }
                        // both operands must reach the frame: the key is
                        // consumed by the inline read, the TARGET stays on
                        // the stack and EmitArrayGetFast's slow path reads
                        // it from the frame (an unboxed target left a stale
                        // slot there before this materialized it)
                        if (kinds[sp - 2] != KTagged) MaterializeDepth(sp - 2, kinds[sp - 2]);   // target
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);   // key
                        StorePc(opPc);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v1);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_2); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v2);
                        SpAdd(-1); sp--; kinds = kinds[..^1];
                        EmitArrayGetFast();
                        PushLocal(_v3);
                        kinds = Push(KTagged); sp++;
                        break;
                    }
                    case JsOp.SetPropDyn:
                    {
                        if (kinds[sp - 3] >= KPinBase)
                        {
                            int pi = kinds[sp - 3] - KPinBase;
                            int valKindD = kinds[sp - 1];
                            if (kinds[sp - 2] == KNum)
                            {
                                // LICM write on the pinned array (in-bounds
                                // stelem + present bit; growth/OOB/hole
                                // shapes deopt to the template's SetElement).
                                // NET: pops 3 pushes 1 → -2. A tagged value
                                // is captured first so the result write can
                                // replay it at the new top.
                                if (valKindD == KTagged) PeekTo(_v1, 1);
                                StorePc(opPc);
                                EmitKeyIntChecks(opPc, () => _il.Emit(OpCodes.Ldloc, _specD[sp - 2]));
                                EmitPinnedElemWriteTail(pi, opPc,
                                    () => LoadBoxedSlotValue(sp - 1, valKindD));
                                SpAdd(-2); sp -= 2; kinds = kinds[..^2];
                                kinds[^1] = valKindD;
                                if (valKindD == KNum)
                                {
                                    _il.Emit(OpCodes.Ldloc, _specD[sp + 1]);
                                    _il.Emit(OpCodes.Stloc, _specD[sp - 1]);
                                }
                                else if (valKindD == KBool)
                                {
                                    _il.Emit(OpCodes.Ldloc, _specB[sp + 1]);
                                    _il.Emit(OpCodes.Stloc, _specB[sp - 1]);
                                }
                                else
                                {
                                    _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                                    _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                                    _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                                }
                                break;
                            }
                            // pinned receiver, non-numeric key: the key may
                            // be 'length' or a huge index — an inline store
                            // could mutate the cached state → deopt (sticky)
                            DeoptTo(opPc);
                            break;
                        }
                        int valKindD2 = kinds[sp - 1];
                        if (kinds[sp - 3] != KTagged) MaterializeDepth(sp - 3, kinds[sp - 3]);   // target
                        if (kinds[sp - 2] != KTagged) MaterializeDepth(sp - 2, kinds[sp - 2]);   // key
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);   // value
                        StorePc(opPc);
                        // value → _v1 (Sp-1); key → _v2 (Sp-2); target → _v3 (Sp-3)
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v1);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_2); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v2);
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_3); _il.Emit(OpCodes.Sub);
                        LdelemValue(); Stloc(_v3);
                        SpAdd(-2); sp -= 2;
                        kinds = kinds[..^2];
                        kinds[^1] = valKindD2;
                        EmitArraySetFast();
                        // result (the value) at the new top
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                        if (valKindD2 != KTagged)
                        {
                            _il.Emit(OpCodes.Ldloc, valKindD2 == KNum ? _specD[sp + 1] : _specB[sp + 1]);
                            _il.Emit(OpCodes.Stloc, valKindD2 == KNum ? _specD[sp - 1] : _specB[sp - 1]);
                        }
                        break;
                    }

                    case JsOp.GetIndexName:
                    {
                        var objSite = (JsNameSite)_code.Constants[U16(opnd)]!;
                        var idxSite = (JsNameSite)_code.Constants[U16(opnd + 2)]!;
                        int pi = plan.PinIndexOf(objSite.Name);
                        int keyIdx = plan.SiteIndex(idxSite);   // idx names are always owned (key role)
                        if (pi >= 0 && keyIdx >= 0)
                        {
                            // LICM read: identifier[index] on a pinned dense
                            // array, the index straight from the owned unboxed
                            // local — no scope read, no VM helper
                            StorePc(opPc);
                            EmitKeyIntChecks(opPc, () => _il.Emit(OpCodes.Ldloc, own[keyIdx]));
                            EmitPinnedElemReadTail(pi, opPc);
                            _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                            kinds = Push(KNum); sp++;
                            break;
                        }
                        // generic: the fused op reads receiver and key from
                        // name sites — the shared TryFastIndex +
                        // GetElementOrDefault / GetProperty chain. Owned
                        // values are sourced from the unboxed locals (the
                        // scope is stale for them inside the region).
                        StorePc(opPc);
                        if (pi >= 0) _il.Emit(OpCodes.Ldloc, pinVal[pi]);
                        else
                        {
                            int ri = plan.SiteIndex(objSite);
                            _il.Emit(OpCodes.Ldloc, own[ri]); Call(MiFromDouble);
                        }
                        if (keyIdx >= 0)
                        {
                            _il.Emit(OpCodes.Ldloc, own[keyIdx]); Call(MiFromDouble);
                        }
                        else
                        {
                            // key is a pinned name (object index): the live
                            // boxed value from the pin local
                            int ki = plan.PinIndexOf(idxSite.Name);
                            _il.Emit(OpCodes.Ldloc, pinVal[ki]);
                        }
                        Call(MiGetPropDynVals); Stloc(_v1);
                        PushV1();
                        kinds = Push(KTagged); sp++;
                        break;
                    }
                    case JsOp.SetPropCells:
                    {
                        int objCell = U16(opnd), keyCell = U16(opnd + 2);
                        int valKind = kinds[sp - 1];
                        if (plan.SpcAliases.TryGetValue(opPc, out var alias) &&
                            plan.PinIndexOf(alias.ObjName) is int pinIdx && pinIdx >= 0)
                        {
                            // LICM write on the pinned array. The obj cell's
                            // identifier is provably still the pinned array
                            // (pins are never stored inside the region), and
                            // a fresh key alias reads the unboxed index
                            // local; a boxed key falls back to the cell.
                            if (valKind == KTagged) PeekTo(_v1, 1);
                            StorePc(opPc);
                            if (alias.KeyName != null)
                            {
                                int keyOwnIdx = Array.IndexOf(plan.Names, alias.KeyName);
                                EmitKeyIntChecks(opPc, () => _il.Emit(OpCodes.Ldloc, own[keyOwnIdx]));
                            }
                            else
                            {
                                // boxed key from the cell: Number + integral
                                // + in-window checks → _i, else deopt
                                var deoptL = _il.DefineLabel();
                                _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, keyCell);
                                LdelemValue(); Stloc(_v2);
                                Ldloca(_v2); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Bne_Un, deoptL);
                                Ldloca(_v2); Call(MiGetNumber); Stloc(tD1);
                                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ldc_R8, 0.0); _il.Emit(OpCodes.Blt, deoptL);
                                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ldc_R8, (double)JsObject.DenseWindowLimit); _il.Emit(OpCodes.Bge, deoptL);
                                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Conv_R8);
                                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);
                                _il.Emit(OpCodes.Brtrue, deoptL);
                                _il.Emit(OpCodes.Ldloc, tD1); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Stloc, _i);
                                var doneK = _il.DefineLabel();
                                _il.Emit(OpCodes.Br_S, doneK);
                                _il.MarkLabel(deoptL);
                                DeoptTo(opPc);
                                _il.MarkLabel(doneK);
                            }
                            EmitPinnedElemWriteTail(pinIdx, opPc, () => LoadBoxedSlotValue(sp - 1, valKind));
                            // NET: SetPropCells peeks the value — no abstract change
                            break;
                        }
                        // generic: materialize an unboxed value, then the
                        // shared helper reads obj/key from the cells the
                        // spec SpillValues already wrote
                        if (valKind != KTagged) MaterializeDepth(sp - 1, valKind);
                        StorePc(opPc);
                        PeekTo(_v1, 1);
                        _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, objCell); _il.Emit(OpCodes.Ldc_I4, keyCell);
                        _il.Emit(OpCodes.Ldloc, _v1);
                        Call(MiSetPropCellsOp);
                        break;
                    }

                    case JsOp.Pop: SpAdd(-1); sp--; kinds = kinds[..^1]; break;

                    case JsOp.SpillValue or JsOp.StashResult:
                    {
                        int cell = U16(opnd);
                        int kind = kinds[sp - 1];
                        _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, cell);
                        if (kind == KNum) { _il.Emit(OpCodes.Ldloc, _specD[sp - 1]); Call(MiFromDouble); }
                        else if (kind == KBool) { _il.Emit(OpCodes.Ldloc, _specB[sp - 1]); Call(MiFromBool); }
                        else if (kind >= KPinBase) { _il.Emit(OpCodes.Ldloc, pinVal[kind - KPinBase]); }
                        else
                        {
                            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                            _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                            LdelemValue();
                        }
                        StelemValue();
                        SpAdd(-1); sp--; kinds = kinds[..^1];
                        break;
                    }
                    case JsOp.LoadValue or JsOp.UnstashResult:
                    {
                        int cell = U16(opnd);
                        _il.Emit(OpCodes.Ldloc, _cells); _il.Emit(OpCodes.Ldc_I4, cell);
                        LdelemValue(); Stloc(_v1);
                        PushV1();   // array + SpAdd
                        kinds = Push(KTagged); sp++;
                        break;
                    }

                    case JsOp.Jmp:
                    {
                        int t = I32(opnd);
                        if (t > plan.Backedge) ExitTo(t);
                        else ReconcileTo(t);
                        break;
                    }

                    case JsOp.JmpTrue or JsOp.JmpFalse:
                    {
                        int t = I32(opnd);
                        var taken = _il.DefineLabel();
                        var cont = _il.DefineLabel();
                        EmitTruthyTest(sp - 1, kinds, sp);
                        SpAdd(-1); sp--; kinds = kinds[..^1];   // both paths pop
                        if (op == JsOp.JmpTrue) _il.Emit(OpCodes.Brtrue, taken);
                        else _il.Emit(OpCodes.Brfalse, taken);
                        _il.Emit(OpCodes.Br, cont);
                        _il.MarkLabel(taken);
                        if (t > plan.Backedge) ExitTo(t);
                        else ReconcileTo(t);
                        _il.MarkLabel(cont);
                        break;
                    }

                    case JsOp.JmpTrueKeep or JsOp.JmpFalseKeep:
                    {
                        int t = I32(opnd);
                        var taken = _il.DefineLabel();
                        var cont = _il.DefineLabel();
                        EmitTruthyTest(sp - 1, kinds, sp);
                        if (op == JsOp.JmpTrueKeep) _il.Emit(OpCodes.Brtrue, taken);
                        else _il.Emit(OpCodes.Brfalse, taken);
                        _il.Emit(OpCodes.Br, cont);
                        _il.MarkLabel(taken);
                        SpAdd(-1);   // the taken path consumes the tested copy
                        var savedKinds = kinds;
                        var savedSp = sp;
                        sp--;
                        kinds = kinds[..^1];
                        if (t > plan.Backedge) ExitTo(t);
                        else ReconcileTo(t);
                        _il.MarkLabel(cont);
                        // not taken: the value stays on the stack
                        kinds = savedKinds;
                        sp = savedSp;
                        break;
                    }

                    case JsOp.CheckFlow:
                    {
                        int t = I32(opnd);
                        var taken = _il.DefineLabel();
                        var cont = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldfld, FiFlow);
                        _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Bne_Un, taken);
                        _il.Emit(OpCodes.Br, cont);
                        _il.MarkLabel(taken);
                        if (t > plan.Backedge) ExitTo(t);
                        else ReconcileTo(t);
                        _il.MarkLabel(cont);
                        break;
                    }

                    case JsOp.ExitsLoop:
                    {
                        // loop tail of a dynamic-flow function: live check +
                        // exit branch (never taken in-region — the guard
                        // refused entry with pending flow and nothing inside
                        // a region can set it — but emitted live for safety).
                        int t = I32(opnd + 2);
                        StorePc(opPc);
                        var taken = _il.DefineLabel();
                        var cont = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldc_I4, U16(opnd)); Call(MiExitsLoopOp);
                        _il.Emit(OpCodes.Brtrue, taken);
                        _il.Emit(OpCodes.Br, cont);
                        _il.MarkLabel(taken);
                        if (t > plan.Backedge) ExitTo(t);
                        else ReconcileTo(t);
                        _il.MarkLabel(cont);
                        break;
                    }

                    case JsOp.ConsumeBreak:
                        // labeled-break landing tail: reads (and possibly
                        // consumes) the flow state — a no-op in-region, but
                        // kept live exactly like the template's op.
                        StorePc(opPc);
                        _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldc_I4, U16(opnd)); Call(MiConsumeBreakOp);
                        break;

                    case JsOp.CallMethod:
                    {
                        // [pin, Math-builtin callee, unboxed arg] → direct
                        // System.Math CLR call, zero boxing. The callee is
                        // re-verified against the engine's builtin identity
                        // every iteration (it was loaded live from the pinned
                        // dictionary by this iteration's GetProp), so a
                        // mid-loop replacement takes the deopt path and the
                        // template calls whatever is installed.
                        int argc = U16(opnd);
                        if (argc == 1 && kinds[sp - 3] >= KPinBase &&
                            kinds[sp - 2] >= KMathBase && kinds[sp - 1] == KNum)
                        {
                            int mprop = kinds[sp - 2] - KMathBase;
                            StorePc(opPc);
                            var deoptL = _il.DefineLabel();
                            var doneL = _il.DefineLabel();
                            PeekTo(_v1, 2);                       // the callee slot
                            Ldloca(_v1); _il.Emit(OpCodes.Ldc_I4, mprop);
                            Call(MiIsMathBuiltin);
                            _il.Emit(OpCodes.Brfalse, deoptL);
                            _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);  // the arg
                            switch (mprop)
                            {
                                case 0: Call(MiMathSin); break;
                                case 1: Call(MiMathCos); break;
                                case 2: Call(MiMathSqrt); break;
                                case 3: Call(MiMathAbs); break;
                                default: Call(MiMathFloor); break;
                            }
                            _il.Emit(OpCodes.Stloc, _specD[sp - 3]);  // result at the receiver slot
                            _il.Emit(OpCodes.Br_S, doneL);
                            _il.MarkLabel(deoptL);
                            DeoptTo(opPc);
                            _il.MarkLabel(doneL);
                            // pop 3 push 1: recv+callee slots vanish, the arg
                            // slot becomes the (still unboxed) result slot
                            SpAdd(-2); sp -= 2; kinds = kinds[..^2];
                            kinds[^1] = KNum;
                            break;
                        }
                        DeoptTo(opPc);
                        break;
                    }

                    case JsOp.Checkpoint:
                        SpecCheckpoint(opPc, SpillOwned);
                        break;

                    case JsOp.LoopBackedge:
                        SpecCheckpoint(opPc, SpillOwned);
                        _il.Emit(OpCodes.Br, reg.SpecLabels[head]);
                        break;

                    case JsOp.DebugIfTest:
                    {
                        if (sp > 0 && kinds[sp - 1] != KTagged)
                            MaterializeDepth(sp - 1, kinds[sp - 1]);
                        StorePc(opPc);
                        SpOut();
                        _il.Emit(OpCodes.Ldarg_1); Call(MiDebugIfTestOp);
                        SpIn();
                        break;
                    }

                    case JsOp.Return:
                        DeoptTo(opPc);
                        break;

                    default:
                        throw new NotSupportedException($"spec region op {op} at {opPc}");
                }
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"spec emission failed: op={op} pc={opPc} sp={sp} kinds=[{string.Join(",", kinds)}]: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}", ex);
                }
            }
        }

        /// <summary>Truthiness of the value at stack depth d, as an int32 on
        /// the IL stack (ToBoolean semantics: Num → !(x==0 || NaN), Bool →
        /// the value, Tagged → the array value's ToBoolean — never user
        /// code).</summary>
        private void EmitTruthyTest(int depth, int[] kinds, int sp)
        {
            int kind = kinds[depth];
            if (kind == KBool)
            {
                _il.Emit(OpCodes.Ldloc, _specB[depth]);
            }
            else if (kind == KNum)
            {
                // truthy = !(x==0 || x!=x) — the NaN test is x != x (NaN is
                // the only value unequal to itself), NOT x == x.
                _il.Emit(OpCodes.Ldloc, _specD[depth]);
                _il.Emit(OpCodes.Ldc_R8, 0.0); _il.Emit(OpCodes.Ceq);      // a = (x==0)
                _il.Emit(OpCodes.Ldloc, _specD[depth]);
                _il.Emit(OpCodes.Ldloc, _specD[depth]); _il.Emit(OpCodes.Ceq);  // (x==x)
                _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);         // b = (x!=x)
                _il.Emit(OpCodes.Or);
                _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);          // truthy
            }
            else
            {
                PeekTo(_v1, depth + 1);
                _il.Emit(OpCodes.Ldloca_S, _v1); Call(MiToBoolean);
            }
        }

        private void EmitRegionLog(string message)
        {
            if (!_fallbackLogEnabled) return;
            _il.Emit(OpCodes.Ldstr, message); Call(MiLogRegion);
        }

        private void SpecCheckpoint(int opPc, Action spill)
        {
            StorePc(opPc);
            _il.BeginExceptionBlock();
            EmitCountdown();
            _il.BeginCatchBlock(typeof(object));
            spill();
            _il.Emit(OpCodes.Rethrow);
            _il.EndExceptionBlock();
        }

        private void EmitSiteArray(RegionPlan plan)
        {
            _il.Emit(OpCodes.Ldc_I4, plan.ProbeSites.Length);
            _il.Emit(OpCodes.Newarr, typeof(JsNameSite));
            for (int i = 0; i < plan.ProbeSites.Length; i++)
            {
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4, i);
                _il.Emit(OpCodes.Ldloc, _consts);
                _il.Emit(OpCodes.Ldc_I4, FindSiteConst(plan.ProbeSites[i]));
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Castclass, typeof(JsNameSite));
                _il.Emit(OpCodes.Stelem_Ref);
            }
        }

        private void EmitStoreArray(RegionPlan plan)
        {
            _il.Emit(OpCodes.Ldc_I4, plan.Stores.Length);
            _il.Emit(OpCodes.Newarr, typeof(bool));
            for (int i = 0; i < plan.Stores.Length; i++)
            {
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4, i);
                if (plan.Stores[i]) _il.Emit(OpCodes.Ldc_I4_1); else _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stelem_I1);
            }
        }

        private int FindSiteConst(JsNameSite site)
        {
            for (int i = 0; i < _code.Constants.Length; i++)
                if (ReferenceEquals(_code.Constants[i], site)) return i;
            throw new NotSupportedException("site not in constant pool");
        }

        // ═════════════════════════════════════════════════════════════════
        // Inline-cache emission. Every fast path performs the LIVE operation
        // — no value caching — so mutations are always visible; the cache
        // only binds receiver identity (implying exact plain-JsObject
        // semantics) and, for calls, the callee/this derivation for the
        // current scope chain. Misses fall through to the very helper the
        // template used before ICs existed (identical semantics), then
        // repopulate through the miss handlers above.
        // ═════════════════════════════════════════════════════════════════

        /// <summary>if (v.Type is Object or Function) goto ok; else goto miss.</summary>
        private void EmitTypeObjectOrFunction(LocalBuilder v, EmitLabel ok, EmitLabel miss)
        {
            Ldloca(v); Call(MiGetType);
            _il.Emit(OpCodes.Ldc_I4, (int)JsType.Object); _il.Emit(OpCodes.Beq_S, ok);
            Ldloca(v); Call(MiGetType);
            _il.Emit(OpCodes.Ldc_I4, (int)JsType.Function); _il.Emit(OpCodes.Bne_Un, miss);
        }

        /// <summary>Property GET with a two-entry identity IC. Requires the
        /// target JsValue in _v1; leaves the result JsValue in _v2 (also
        /// uses _obj). Fast path: Type Object/Function + receiver == ic.A
        /// (or B) + own-property dictionary hit. Everything else —
        /// prototype chains, primitives, DOM wrappers, JsFunctions, holes —
        /// runs GetProperty (the full shared semantics) and repopulates.
        /// Semantics: an own-hit fast load equals base JsObject.Get's own
        /// branch exactly; the own-miss path defers to the full helper
        /// (prototype walk included).</summary>
        private void EmitPropGetIC(int nameConstK, int icIdx)
        {
            var typeOk = _il.DefineLabel();
            var fastB = _il.DefineLabel();
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            EmitTypeObjectOrFunction(_v1, typeOk, slow);
            _il.MarkLabel(typeOk);

            // receiver → _obj; identity == ic.A?
            _il.Emit(OpCodes.Ldloca, _v1); Call(MiGetObjectOrFunction); Stloc(_obj);
            _il.Emit(OpCodes.Ldloc, _obj);
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldfld, FiIcA);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, fastB);

            // own-hit load on A
            Ldloc(_obj); Call(MiGetProperties);
            ConstStringToStack(nameConstK);
            _il.Emit(OpCodes.Ldloca, _v2); Call(MiDictTryGetValue);
            _il.Emit(OpCodes.Brfalse, fastB);
            _il.Emit(OpCodes.Br, done);

            // B: same receiver (already in _obj), identity == ic.B?
            _il.MarkLabel(fastB);
            _il.Emit(OpCodes.Ldloc, _obj);
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldfld, FiIcB);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, slow);

            Ldloc(_obj); Call(MiGetProperties);
            ConstStringToStack(nameConstK);
            _il.Emit(OpCodes.Ldloca, _v2); Call(MiDictTryGetValue);
            _il.Emit(OpCodes.Brfalse, slow);

            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldloc, _v1);
            ConstStringToStack(nameConstK);
            Call(MiGetProperty); Stloc(_v2);
            // repopulate (pool slot is never null)
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiPropICMissGet);

            _il.MarkLabel(done);
        }

        /// <summary>Property SET with a two-entry identity IC. Requires the
        /// target JsValue in _v2 and the value in _v1 (the value stays in
        /// _v1 as the expression result). Fast path: identity + no ReadOnly
        /// attribute anywhere on the receiver + direct dictionary store —
        /// exactly base JsObject.Set for a plain object (the populate
        /// handler excluded Array/Arguments classes, whose Set has element
        /// / write-through semantics).</summary>
        private void EmitPropSetIC(int nameConstK, int icIdx)
        {
            var typeOk = _il.DefineLabel();
            var fastB = _il.DefineLabel();
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            EmitTypeObjectOrFunction(_v2, typeOk, slow);
            _il.MarkLabel(typeOk);

            // receiver → _obj; identity == ic.A?
            _il.Emit(OpCodes.Ldloca, _v2); Call(MiGetObjectOrFunction); Stloc(_obj);
            _il.Emit(OpCodes.Ldloc, _obj);
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldfld, FiIcA);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, fastB);

            // live ReadOnly guard — a later freeze must still be honoured
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiObjHasReadOnly);
            _il.Emit(OpCodes.Brtrue, fastB);

            Ldloc(_obj); Call(MiGetProperties);
            ConstStringToStack(nameConstK);
            _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiDictSetItem);
            _il.Emit(OpCodes.Br, done);

            // B
            _il.MarkLabel(fastB);
            _il.Emit(OpCodes.Ldloc, _obj);
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldfld, FiIcB);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, slow);

            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiObjHasReadOnly);
            _il.Emit(OpCodes.Brtrue, slow);

            Ldloc(_obj); Call(MiGetProperties);
            ConstStringToStack(nameConstK);
            _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiDictSetItem);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldarg_0); Ldloc(_v2);
            ConstStringToStack(nameConstK);
            _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiSetPropVals);
            _il.Emit(OpCodes.Ldsfld, FiPropIcPool);
            _il.Emit(OpCodes.Ldc_I4, icIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsPropIC));
            _il.Emit(OpCodes.Ldloc, _v2);
            Call(MiPropICMissSet);

            _il.MarkLabel(done);
        }

        /// <summary>Dense-array indexed GET. Requires the key JsValue in _v1
        /// and the target JsValue in _v2; leaves the result in _v3. Fast
        /// path: integral key inside the dense window + exact plain
        /// Array-class receiver + present flat slot ⇒ ldelem load. Every
        /// miss (hole, out of window, negative/fractional/huge index,
        /// non-array, prototype lookup, strings) runs GetPropDynVals —
        /// the shared TryFastIndex + GetElementOrDefault + GetProperty
        /// chain the VM runs.</summary>
        private void EmitArrayGetFast()
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            // key must be an in-window integer
            Ldloca(_v1); Call(MiGetType);
            _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Bne_Un, slow);
            _il.Emit(OpCodes.Ldloca, _v1); Call(MiGetNumber); Stloc(_d);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ldc_R8, 0.0); _il.Emit(OpCodes.Blt, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ldc_R8, (double)JsObject.DenseWindowLimit); _il.Emit(OpCodes.Bge, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Conv_R8);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Conv_I4); Stloc(_i);

            // receiver: exact plain JsObject of Array class
            var typeOk = _il.DefineLabel();
            EmitTypeObjectOrFunction(_v2, typeOk, slow);
            _il.MarkLabel(typeOk);
            _il.Emit(OpCodes.Ldloca, _v2); Call(MiGetObjectOrFunction); Stloc(_obj);
            _il.Emit(OpCodes.Ldloc, _obj); Call(MiObjGetType);
            _il.Emit(OpCodes.Ldsfld, FiPlainObjectType);
            _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _obj); Call(MiGetClass);
            _il.Emit(OpCodes.Ldstr, "Array"); Call(MiStringEq);
            _il.Emit(OpCodes.Brfalse, slow);

            // bounds-checked present-slot load
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiFastElements); Stloc(_fe);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Ldlen); _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, slow);
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiFastElementPresent);
            _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ldelem, typeof(bool));
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Ldloc, _i);
            LdelemValue(); Stloc(_v3);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiGetPropDynVals); Stloc(_v3);

            _il.MarkLabel(done);
        }

        /// <summary>Dense-array indexed SET. Requires the value in _v1, the
        /// key in _v2 and the target in _v3; the value stays in _v1 as the
        /// expression result. Fast path: integral in-window key + plain
        /// Array receiver + no ReadOnly attrs + index below both the flat
        /// length and the cached array length ⇒ plain stelem (an in-bounds
        /// write never changes the length). Growth, holes past the cached
        /// length, sparse indices and everything else run SetPropDynVals
        /// (TryFastIndex + SetElement + SetProperty).</summary>
        private void EmitArraySetFast()
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            // key must be an in-window integer
            Ldloca(_v2); Call(MiGetType);
            _il.Emit(OpCodes.Ldc_I4, NumT); _il.Emit(OpCodes.Bne_Un, slow);
            _il.Emit(OpCodes.Ldloca, _v2); Call(MiGetNumber); Stloc(_d);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ldc_R8, 0.0); _il.Emit(OpCodes.Blt, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ldc_R8, (double)JsObject.DenseWindowLimit); _il.Emit(OpCodes.Bge, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Conv_I4); _il.Emit(OpCodes.Conv_R8);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _d); _il.Emit(OpCodes.Conv_I4); Stloc(_i);

            // receiver: exact plain JsObject of Array class
            var typeOk = _il.DefineLabel();
            EmitTypeObjectOrFunction(_v3, typeOk, slow);
            _il.MarkLabel(typeOk);
            _il.Emit(OpCodes.Ldloca, _v3); Call(MiGetObjectOrFunction); Stloc(_obj);
            _il.Emit(OpCodes.Ldloc, _obj); Call(MiObjGetType);
            _il.Emit(OpCodes.Ldsfld, FiPlainObjectType);
            _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _obj); Call(MiGetClass);
            _il.Emit(OpCodes.Ldstr, "Array"); Call(MiStringEq);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiObjHasReadOnly);
            _il.Emit(OpCodes.Brtrue, slow);

            // in-bounds present-or-hole write (below cached length ⇒ no
            // length change, below flat length ⇒ no growth)
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiFastLength);
            _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, slow);
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiFastElements); Stloc(_fe);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Ldlen); _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ble, slow);
            _il.Emit(OpCodes.Ldloc, _fe); _il.Emit(OpCodes.Ldloc, _i);
            _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
            _il.Emit(OpCodes.Ldloc, _obj); _il.Emit(OpCodes.Ldfld, FiFastElementPresent);
            _il.Emit(OpCodes.Ldloc, _i); _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Stelem, typeof(bool));
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            _il.Emit(OpCodes.Ldloc, _v3); _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1);
            Call(MiSetPropDynVals);

            _il.MarkLabel(done);
        }

        /// <summary>IC-guarded direct call for JsOp.Call. Guard: callee is
        /// the cached script function AND the caller's scope chain is the
        /// cached one (the this-derivation is scope-sensitive). Fast path
        /// for 0-3 arguments: the args ride the CIL stack into the
        /// interpreter's zero-array fast entries (pooled activation scope,
        /// no JsValue[] build); wider calls build the array inline and run
        /// the shared CallScriptFunction — the exact CallFunction script
        /// tail, on a pooled frame. Misses run the CallOp helper (which
        /// also handles natives, indirect eval, and ThisFor) and
        /// repopulate.</summary>
        private void EmitCallIC(int opPc, int argc, int nameK)
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            // callee → _v3 (peeked below the arguments); ic → _callIc first
            // so the slow path's repopulate always has a valid cache handle
            PeekTo(_v3, argc + 1);
            _il.Emit(OpCodes.Ldsfld, FiCallIcPool);
            _il.Emit(OpCodes.Ldc_I4, NextCallIc());
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Castclass, typeof(JsCallIC)); Stloc(_callIc);
            Ldloca(_v3); Call(MiGetType);
            _il.Emit(OpCodes.Ldc_I4, (int)JsType.Function); _il.Emit(OpCodes.Bne_Un, slow);
            _il.Emit(OpCodes.Ldloca, _v3); Call(MiGetFunction); Stloc(_fn);

            // ic.Fn == callee. The scope-chain guard only applies when the
            // cached this WAS derived from a specific scope (HasThis — a
            // with-object owner or the function-object-as-this host rule);
            // a global-this call derives `this` live per call, and the
            // callee itself is identity-checked, so recursion through
            // POOLED activation scopes (a fresh scope object per depth
            // level) keeps hitting the fast path instead of missing on
            // every other call.
            _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcFn);
            _il.Emit(OpCodes.Ldloc, _fn); _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, slow);
            var noScopeCheck = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcHasThis);
            _il.Emit(OpCodes.Brfalse_S, noScopeCheck);
            _il.Emit(OpCodes.Ldarg_0); Call(MiGetCurrentScope);
            _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcScope);
            _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);
            _il.MarkLabel(noScopeCheck);

            if (argc <= 3)
            {
                // zero-array fast entry: args peeked straight into locals
                // (arg0 is the deepest — stack[sp - argc])
                if (argc >= 1) PeekTo(_a0, argc);
                if (argc >= 2) PeekTo(_a1, argc - 1);
                if (argc >= 3) PeekTo(_a2, argc - 2);
                SpAdd(-(argc + 1));

                // this: the cached owner this, or the live global
                var globalThis = _il.DefineLabel();
                var callIt = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcHasThis);
                _il.Emit(OpCodes.Brfalse_S, globalThis);
                _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcThis);
                Stloc(_v2);
                _il.Emit(OpCodes.Br_S, callIt);

                _il.MarkLabel(globalThis);
                _il.Emit(OpCodes.Ldarg_0); Call(MiGlobalThis); Stloc(_v2);

                _il.MarkLabel(callIt);
                _il.Emit(OpCodes.Ldarg_0); Ldloc(_fn); Ldloc(_v2);
                if (argc >= 1) Ldloc(_a0);
                if (argc >= 2) Ldloc(_a1);
                if (argc >= 3) Ldloc(_a2);
                Call(argc switch { 0 => MiFastCall0, 1 => MiFastCall1, 2 => MiFastCall2, _ => MiFastCall3 });
                Stloc(_v1);
                PushLocal(_v1);
                _il.Emit(OpCodes.Br, done);
            }
            else
            {
                // args array built inline from the frame stack
                _il.Emit(OpCodes.Ldc_I4, argc);
                _il.Emit(OpCodes.Newarr, typeof(JsValue)); Stloc(_args);
                for (int a = 0; a < argc; a++)
                {
                    _il.Emit(OpCodes.Ldloc, _args); _il.Emit(OpCodes.Ldc_I4, a);
                    _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                    _il.Emit(OpCodes.Ldc_I4, argc - a); _il.Emit(OpCodes.Sub);
                    LdelemValue();
                    StelemValue();
                }
                SpAdd(-(argc + 1));

                // this: the cached owner this, or the live global
                var globalThis = _il.DefineLabel();
                var callIt = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcHasThis);
                _il.Emit(OpCodes.Brfalse_S, globalThis);
                _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcThis);
                Stloc(_v2);
                _il.Emit(OpCodes.Br_S, callIt);

                _il.MarkLabel(globalThis);
                _il.Emit(OpCodes.Ldarg_0); Call(MiGlobalThis); Stloc(_v2);

                _il.MarkLabel(callIt);
                _il.Emit(OpCodes.Ldarg_0); Ldloc(_fn); Ldloc(_v2); Ldloc(_args);
                Call(MiCallScriptFunction); Stloc(_v1);
                PushLocal(_v1);
                _il.Emit(OpCodes.Br, done);
            }

            _il.MarkLabel(slow);
            SpOut();
            _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, argc); _il.Emit(OpCodes.Ldc_I4, nameK);
            Call(MiCallOp);
            SpIn();
            // repopulate (callee still in the _v3 local)
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, _callIc);
            _il.Emit(OpCodes.Ldloc, _v3);
            ConstStringToStack(nameK);
            Call(MiCallICMiss);

            _il.MarkLabel(done);
        }

        /// <summary>Guarded direct System.Math call for a discovered
        /// Math.sin/cos/sqrt/abs/floor member-call site (argc == 1, the
        /// callee loaded by this execution's GetProp). Guards: the callee
        /// IS the engine's tagged builtin (identity — a replaced Math.sin or
        /// a same-named user function runs the normal CallMethod) and the
        /// argument is a Number (the builtin's Arg() ToNumber coercion is
        /// the identity only then). Net stack effect identical to
        /// CallMethod: pops argc+2 = 3, pushes 1.</summary>
        private void EmitMathCallInline(int mprop)
        {
            var slow = _il.DefineLabel();
            var done = _il.DefineLabel();

            // callee → _v1 (stack[sp-2]); identity against the builtin
            PeekTo(_v1, 2);
            Ldloca(_v1); _il.Emit(OpCodes.Ldc_I4, mprop); Call(MiIsMathBuiltin);
            _il.Emit(OpCodes.Brfalse, slow);

            // argument must be a Number (no coercion inline)
            PeekTo(_v1, 1);
            Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT);
            _il.Emit(OpCodes.Bne_Un, slow);
            Ldloca(_v1); Call(MiGetNumber);
            switch (mprop)
            {
                case 0: Call(MiMathSin); break;
                case 1: Call(MiMathCos); break;
                case 2: Call(MiMathSqrt); break;
                case 3: Call(MiMathAbs); break;
                default: Call(MiMathFloor); break;
            }
            Call(MiFromDouble); Stloc(_v1);
            SpAdd(-3);
            PushLocal(_v1);
            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(slow);
            SpOut();
            _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4, 1); Call(MiCallMethodOp);
            SpIn();
            _il.MarkLabel(done);
        }

        private void PushLocal(LocalBuilder v)
        {
            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
            _il.Emit(OpCodes.Ldloc, v); StelemValue();
            SpAdd(1);
        }

        /// <summary>Binary/Compound with a both-numbers fast path (the era
        /// loop shapes); every other shape and sub-op runs the shared
        /// helper — identical to the VM's Binary/Compound bodies.</summary>
        private void EmitBinary(int pc, bool compound)
        {
            var sub = (JsBinOp)_buf[pc];
            // BUG FIX #4: operand order. The VM's Binary/Compound do
            //   right = stack[--sp]; left = stack[sp-1]; stack[sp-1] = op(left, right);
            // — the RIGHT operand is read BEFORE the pop. The old emission
            // (SpAdd(-1); TopTo; PeekTo) read stack[sp-1] into BOTH locals,
            // so every binary op computed left OP left.
            TopTo(_v1);   // v1 = right (top, before the pop)
            SpAdd(-1);
            TopTo(_v2);   // v2 = left

            bool fast = sub is JsBinOp.Add or JsBinOp.Sub or JsBinOp.Mul or JsBinOp.Div
                or JsBinOp.Mod or JsBinOp.Eq or JsBinOp.Ne or JsBinOp.Lt or JsBinOp.Gt;
            var next = _il.DefineLabel();
            if (fast)
            {
                var slow = _il.DefineLabel();
                Ldloca(_v2); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT);
                _il.Emit(OpCodes.Bne_Un, slow);
                Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, NumT);
                _il.Emit(OpCodes.Bne_Un, slow);

                _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                Ldloca(_v2); Call(MiGetNumber);
                Ldloca(_v1); Call(MiGetNumber);
                bool boolResult = false;
                switch (sub)
                {
                    case JsBinOp.Add: _il.Emit(OpCodes.Add); break;
                    case JsBinOp.Sub: _il.Emit(OpCodes.Sub); break;
                    case JsBinOp.Mul: _il.Emit(OpCodes.Mul); break;
                    case JsBinOp.Div: _il.Emit(OpCodes.Div); break;
                    case JsBinOp.Mod: _il.Emit(OpCodes.Rem); break;
                    case JsBinOp.Lt: boolResult = true; _il.Emit(OpCodes.Clt); break;
                    case JsBinOp.Gt: boolResult = true; _il.Emit(OpCodes.Cgt); break;
                    case JsBinOp.Eq: boolResult = true; _il.Emit(OpCodes.Ceq); break;
                    case JsBinOp.Ne:
                        boolResult = true;
                        _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq);
                        break;
                }
                Call(boolResult ? MiFromBool : MiFromDouble);
                StelemValue();
                _il.Emit(OpCodes.Br, next);
                _il.MarkLabel(slow);
            }

            // string + string Add: the shared concat helper (rope over the
            // threshold, flat String.Concat below it) — skips the generic
            // Add's ToPrimitive prologue for the already-primitive shape.
            // Any other operand mix falls through to the generic op. Gated
            // on string literals in the function (per-site IL cost — see
            // _fnHasStringConsts).
            if (sub == JsBinOp.Add && !compound && _fnHasStringConsts)
            {
                var slow = _il.DefineLabel();
                Ldloca(_v2); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, (int)JsType.String);
                _il.Emit(OpCodes.Bne_Un, slow);
                Ldloca(_v1); Call(MiGetType); _il.Emit(OpCodes.Ldc_I4, (int)JsType.String);
                _il.Emit(OpCodes.Bne_Un, slow);
                _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                Ldloca(_v2); Ldloca(_v1); Call(MiConcatOp);
                StelemValue();
                _il.Emit(OpCodes.Br, next);
                _il.MarkLabel(slow);
            }

            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
            // BUG FIX #3: the argument order must match the helper signature
            // (interp, JsBinOp op, JsValue left, JsValue right). The sub
            // operand used to be pushed LAST, producing a call whose stack
            // types disagreed with the signature — RyuJIT rejects the whole
            // method with InvalidProgramException, so every function
            // containing a Binary/Compound op was silently refused.
            _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldc_I4, (int)sub);
            _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1);
            Call(compound ? MiCompoundOp : MiBinaryOp);
            StelemValue();
            _il.MarkLabel(next);
        }

        /// <summary>Frame helper returning "navigation taken": on true
        /// the IL branches to the op's end target (past the store); on
        /// false it falls through. sp reloads on both paths — the helper
        /// may have dropped stack values when navigating.</summary>
        private void EmitFrameBranchOp(MethodInfo mi, int argK, int endPc, bool takesArgK)
        {
            SpOut();
            _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
            if (takesArgK) _il.Emit(OpCodes.Ldc_I4, argK);
            Call(mi);
            var cont = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, cont);   // not taken → fall through
            SpIn();
            _il.Emit(OpCodes.Br, LabelFor(endPc));
            _il.MarkLabel(cont);
            SpIn();
        }

        private void EmitCountdown()
        {
            var next = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldfld, FrameCheckCountdown);
            _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub); _il.Emit(OpCodes.Stloc, _t);
            _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldloc, _t); _il.Emit(OpCodes.Stfld, FrameCheckCountdown);
            _il.Emit(OpCodes.Ldloc, _t); _il.Emit(OpCodes.Brtrue, next);
            _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4_S, (byte)32);
            _il.Emit(OpCodes.Stfld, FrameCheckCountdown);
            _il.Emit(OpCodes.Ldarg_0); Call(MiCheckTimeout);
            _il.MarkLabel(next);
        }

        // ── operand readers (compile-time) ────────────────────────────────

        private int U16(int at) => _buf[at] | (_buf[at + 1] << 8);
        private int I32(int at) => _buf[at] | (_buf[at + 1] << 8) | (_buf[at + 2] << 16) | (_buf[at + 3] << 24);

        private void AddIfValid(ISet<int> set, int pc)
        {
            if (pc >= 0 && pc < _buf.Length) set.Add(pc);
            else throw new NotSupportedException($"JIT: branch target {pc} outside code");
        }

        // ── small emit utilities ───────────────────────────────────────────

        private EmitLabel LabelFor(int pc)
        {
            if (!_labels.TryGetValue(pc, out var l))
            {
                l = _il.DefineLabel();
                _labels[pc] = l;
            }
            return l;
        }

        private void LdFrame() => _il.Emit(OpCodes.Ldarg_1);

        private void StorePc(int pc)
        {
            _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldc_I4, pc);
            _il.Emit(OpCodes.Stfld, FramePc);
        }

        private void SpAdd(int d)
        {
            if (d == 0) return;
            _il.Emit(OpCodes.Ldloc, _sp);
            // short-form opcodes take NO operand — Emit(OpCode, int) would
            // blindly append four operand bytes after them and corrupt the
            // stream (that byte soup decodes as 0xFF… = InvalidProgram)
            if (d == 1) _il.Emit(OpCodes.Ldc_I4_1);
            else if (d == -1) _il.Emit(OpCodes.Ldc_I4_M1);
            else _il.Emit(OpCodes.Ldc_I4, d);
            _il.Emit(OpCodes.Add); _il.Emit(OpCodes.Stloc, _sp);
        }

        /// <summary>stack[sp + d - 1] → local (peek at depth d; d=1 top).</summary>
        private void PeekTo(LocalBuilder v, int d)
        {
            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
            _il.Emit(OpCodes.Ldc_I4, d); _il.Emit(OpCodes.Sub);
            LdelemValue(); Stloc(v);
        }

        private void TopTo(LocalBuilder v) => PeekTo(v, 1);

        /// <summary>Pop the top into v: read stack[sp-1], then sp-- — the
        /// tree-walker's `stack[--sp]` idiom, NOT SpAdd followed by a
        /// peek (that reads one slot too deep).</summary>
        private void PopTo(LocalBuilder v)
        {
            PeekTo(v, 1);
            SpAdd(-1);
        }

        private void PushV1()
        {
            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
            _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
            SpAdd(1);
        }

        /// <summary>local v1 → stack[sp - d].</summary>
        private void StoreAt(int d)
        {
            _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
            _il.Emit(OpCodes.Ldc_I4, d); _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
        }

        private void SpOut() { _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldloc, _sp); _il.Emit(OpCodes.Stfld, FrameSp); }
        private void SpIn() { _il.Emit(OpCodes.Ldarg_1); _il.Emit(OpCodes.Ldfld, FrameSp); _il.Emit(OpCodes.Stloc, _sp); }

        private void ConstToV1(int k)
        {
            _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, k);
            _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Unbox_Any, typeof(JsValue)); Stloc(_v1);
        }

        private void ConstStringToStack(int k)
        {
            _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, k);
            _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(string));
        }

        private void SiteToStack(int k)
        {
            _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, k);
            _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsNameSite));
        }

        // BUG FIX #2: Undefined/Null/True/False are static PROPERTIES on
        // JsValue, not fields — GetField returned null and
        // Emit(OpCodes.Ldsfld, null) threw ArgumentNullException, refusing
        // the compilation (the same silent-total-refusal failure class as
        // the MiGetNumber bug). Load them through their getter instead.
        private void LdsfldValue(string name)
        {
            _il.Emit(OpCodes.Call, typeof(JsValue).GetProperty(name)!.GetGetMethod()!); Stloc(_v1);
            PushV1();
        }

        private void Ldloca(LocalBuilder v) => _il.Emit(OpCodes.Ldloca_S, v);
        private void Stloc(LocalBuilder v) => _il.Emit(OpCodes.Stloc, v);
        private void Ldloc(LocalBuilder v) => _il.Emit(OpCodes.Ldloc, v);
        private void LdelemValue() => _il.Emit(OpCodes.Ldelem, typeof(JsValue));
        private void StelemValue() => _il.Emit(OpCodes.Stelem, typeof(JsValue));
        private void Call(MethodInfo mi) => _il.Emit(OpCodes.Call, mi);
        private void Ld(FieldInfo f) => _il.Emit(OpCodes.Ldfld, f);

        // ── reflection handles ────────────────────────────────────────────

        private static readonly BindingFlags NPS = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        private static readonly Type FrameType = typeof(JsVm).GetNestedType("Frame",
            BindingFlags.NonPublic | BindingFlags.Public)!;
        private static readonly Type JsCompilerFuncDeclInfo =
            typeof(JsCompiler).GetNestedType("FuncDeclInfo", NPS)!;

        private static FieldInfo Frame(string name) => FrameType.GetField(name)!;
        private static readonly FieldInfo FrameCode = Frame("Code");
        private static readonly FieldInfo FramePc = Frame("Pc");
        private static readonly FieldInfo FrameSp = Frame("Sp");
        private static readonly FieldInfo FrameStack = Frame("Stack");
        private static readonly FieldInfo FrameCells = Frame("Cells");
        private static readonly FieldInfo FrameCheckCountdown = Frame("CheckCountdown");
        private static readonly FieldInfo FrameResult = Frame("Result");
        private static readonly FieldInfo CodeConstants = typeof(JsFunctionCode).GetField("Constants")!;

        private static MethodInfo Mi(string name) => typeof(JsJit).GetMethod(name, NPS)!;
        private static readonly MethodInfo MiLoadNameSite = Mi(nameof(LoadNameSite));
        private static readonly MethodInfo MiTypeofNameSite = Mi(nameof(TypeofNameSite));
        private static readonly MethodInfo MiPrepAssignSite = Mi(nameof(PrepAssignSite));
        private static readonly MethodInfo MiStorePreparedSite = Mi(nameof(StorePreparedSite));
        private static readonly MethodInfo MiStoreNameSite = Mi(nameof(StoreNameSite));
        private static readonly MethodInfo MiStoreNameNoSyncSite = Mi(nameof(StoreNameNoSyncSite));
        private static readonly MethodInfo MiDeleteNameSite = Mi(nameof(DeleteNameSite));
        private static readonly MethodInfo MiDeclareNameSite = Mi(nameof(DeclareNameSite));
        private static readonly MethodInfo MiLoadThis = Mi(nameof(LoadThis));
        private static readonly MethodInfo MiGetPropDynVals = Mi(nameof(GetPropDynVals));
        private static readonly MethodInfo MiSetPropDynVals = Mi(nameof(SetPropDynVals));
        private static readonly MethodInfo MiDelPropDynVals = Mi(nameof(DelPropDynVals));
        private static readonly MethodInfo MiSetPropVals = Mi(nameof(SetPropVals));
        private static readonly MethodInfo MiGetPropDynKeepOp = Mi(nameof(GetPropDynKeepOp));
        private static readonly MethodInfo MiGetIndexNameSiteOp = Mi(nameof(GetIndexNameSiteOp));
        private static readonly MethodInfo MiAddI32Op = Mi(nameof(AddI32Op));
        private static readonly MethodInfo MiSetPropCellsOp = Mi(nameof(SetPropCellsOp));
        private static readonly MethodInfo MiNavMemberIfStringOp = Mi(nameof(NavMemberIfStringOp));
        private static readonly MethodInfo MiNavMemberDynIfStringOp = Mi(nameof(NavMemberDynIfStringOp));
        private static readonly MethodInfo MiNavIfStringOp = Mi(nameof(NavIfStringOp));
        private static readonly MethodInfo MiSetPropForInOp = Mi(nameof(SetPropForInOp));
        private static readonly MethodInfo MiSetPropDynForInOp = Mi(nameof(SetPropDynForInOp));
        private static readonly MethodInfo MiCallOp = Mi(nameof(CallOp));
        private static readonly MethodInfo MiCallMethodOp = Mi(nameof(CallMethodOp));
        private static readonly MethodInfo MiNewOp = Mi(nameof(NewOp));
        private static readonly MethodInfo MiMakeFuncValue = Mi(nameof(MakeFuncValue));
        private static readonly MethodInfo MiFuncDeclOp = Mi(nameof(FuncDeclOp));
        private static readonly MethodInfo MiNewArrayValue = Mi(nameof(NewArrayValue));
        private static readonly MethodInfo MiArrayPutVals = Mi(nameof(ArrayPutVals));
        private static readonly MethodInfo MiArrayFinishVals = Mi(nameof(ArrayFinishVals));
        private static readonly MethodInfo MiNewObjectValue = Mi(nameof(NewObjectValue));
        private static readonly MethodInfo MiPutPropVals = Mi(nameof(PutPropVals));
        private static readonly MethodInfo MiPutPropDynVals = Mi(nameof(PutPropDynVals));
        private static readonly MethodInfo MiNewRegexValue = Mi(nameof(NewRegexValue));
        private static readonly MethodInfo MiUpdateNameSite = Mi(nameof(UpdateNameSite));
        private static readonly MethodInfo MiUpdatePropOp = Mi(nameof(UpdatePropOp));
        private static readonly MethodInfo MiUnaryOp = Mi(nameof(UnaryOp));
        private static readonly MethodInfo MiInOp = Mi(nameof(InOp));
        private static readonly MethodInfo MiInstanceofOp = Mi(nameof(InstanceofOp));
        private static readonly MethodInfo MiThrowJs = Mi(nameof(ThrowJs));
        private static readonly MethodInfo MiThrowRuntimeError = Mi(nameof(ThrowRuntimeError));
        private static readonly MethodInfo MiExitsLoopOp = Mi(nameof(ExitsLoopOp));
        private static readonly MethodInfo MiConsumeBreakOp = Mi(nameof(ConsumeBreakOp));
        private static readonly MethodInfo MiWithEnterOp = Mi(nameof(WithEnterOp));
        private static readonly MethodInfo MiWithExitOp = Mi(nameof(WithExitOp));
        private static readonly MethodInfo MiForInPrepOp = Mi(nameof(ForInPrepOp));
        private static readonly MethodInfo MiForInNextOp = Mi(nameof(ForInNextOp));
        private static readonly MethodInfo MiForInDoneOp = Mi(nameof(ForInDoneOp));
        private static readonly MethodInfo MiCatchEnterOp = Mi(nameof(CatchEnterOp));
        private static readonly MethodInfo MiFinallyEnterOp = Mi(nameof(FinallyEnterOp));
        private static readonly MethodInfo MiFinallyEndOp = Mi(nameof(FinallyEndOp));
        private static readonly MethodInfo MiSetFlowBreakOp = Mi(nameof(SetFlowBreakOp));
        private static readonly MethodInfo MiSetFlowContinueOp = Mi(nameof(SetFlowContinueOp));
        private static readonly MethodInfo MiSetFlowReturnOp = Mi(nameof(SetFlowReturnOp));
        private static readonly MethodInfo MiDebugIfTestOp = Mi(nameof(DebugIfTestOp));
        private static readonly MethodInfo MiBinaryOp = Mi(nameof(BinaryOp));
        private static readonly MethodInfo MiCompoundOp = Mi(nameof(CompoundOp));
        private static readonly MethodInfo MiBadEntry = Mi(nameof(BadEntry));

        private static readonly MethodInfo MiGetProperty = typeof(JsInterpreter).GetMethod("GetProperty",
            NPS, binder: null, new[] { typeof(JsValue), typeof(string) }, modifiers: null)!;
        private static readonly MethodInfo MiDeleteMember = typeof(JsVm).GetMethod("DeleteMember",
            NPS, binder: null, new[] { typeof(JsValue), typeof(string) }, modifiers: null)!;
        private static readonly MethodInfo MiCheckTimeout = typeof(JsInterpreter).GetMethod("CheckTimeout",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly FieldInfo FiFlow = typeof(JsInterpreter).GetField("_flow",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static readonly MethodInfo MiGetType = typeof(JsValue).GetMethod("get_Type")!;
        // BUG FIX: this used to resolve "get_Number" — JsValue has no Number
        // property (only GetNumber()), so the field was null. Every emitter
        // that touched a numeric fast path (AddI32, EmitBinary) then threw
        // ArgumentNullException inside ILGenerator.Emit, TryCompile caught
        // it and recorded a PERMANENT SILENT REFUSAL — no function with
        // + - * / % < > == != ever ran a single compiled instruction, and
        // the 'jit' tier was the bytecode VM plus doomed-compile overhead.
        private static readonly MethodInfo MiGetNumber = typeof(JsValue).GetMethod(nameof(JsValue.GetNumber))!;
        private static readonly MethodInfo MiToNumber = typeof(JsValue).GetMethod(nameof(JsValue.ToNumber), Type.EmptyTypes)!;
        private static readonly MethodInfo MiToBoolean = typeof(JsValue).GetMethod(nameof(JsValue.ToBoolean))!;
        private static readonly MethodInfo MiFromDouble = typeof(JsValue).GetMethod("From", new[] { typeof(double) })!;
        private static readonly MethodInfo MiFromBool = typeof(JsValue).GetMethod("From", new[] { typeof(bool) })!;

        // ── inline-cache emission handles ────────────────────────────────
        private static readonly MethodInfo MiGetObjectOrFunction = typeof(JsValue).GetMethod(nameof(JsValue.GetObjectOrFunction))!;
        private static readonly MethodInfo MiGetFunction = typeof(JsValue).GetMethod(nameof(JsValue.GetFunction))!;
        private static readonly MethodInfo MiObjGetType = typeof(object).GetMethod(nameof(object.GetType), Type.EmptyTypes)!;
        private static readonly MethodInfo MiGetProperties = typeof(JsObject).GetProperty(nameof(JsObject.Properties))!.GetGetMethod()!;
        private static readonly MethodInfo MiGetClass = typeof(JsObject).GetProperty(nameof(JsObject.Class))!.GetGetMethod()!;
        private static readonly MethodInfo MiStringEq = typeof(string).GetMethod("op_Equality",
            new[] { typeof(string), typeof(string) })!;
        private static readonly MethodInfo MiDictTryGetValue = typeof(Dictionary<string, JsValue>).GetMethod(
            "TryGetValue", new[] { typeof(string), typeof(JsValue).MakeByRefType() })!;
        private static readonly MethodInfo MiDictSetItem = typeof(Dictionary<string, JsValue>).GetMethod(
            "set_Item", new[] { typeof(string), typeof(JsValue) })!;
        private static readonly MethodInfo MiCallScriptFunction = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.CallScriptFunction), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo MiFastCall0 = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.FastCall0), NPS | BindingFlags.Instance)!;
        private static readonly MethodInfo MiFastCall1 = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.FastCall1), NPS | BindingFlags.Instance)!;
        private static readonly MethodInfo MiFastCall2 = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.FastCall2), NPS | BindingFlags.Instance)!;
        private static readonly MethodInfo MiFastCall3 = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.FastCall3), NPS | BindingFlags.Instance)!;
        private static readonly MethodInfo MiGetCurrentScope = typeof(JsInterpreter).GetProperty(
            nameof(JsInterpreter.CurrentScope), BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetGetMethod(true)!;
        private static readonly MethodInfo MiGlobalThis = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.GlobalThis), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo MiPropICMissGet = typeof(JsJit).GetMethod(nameof(PropICMissGet), NPS)!;
        private static readonly MethodInfo MiPropICMissSet = typeof(JsJit).GetMethod(nameof(PropICMissSet), NPS)!;
        private static readonly MethodInfo MiCallICMiss = typeof(JsJit).GetMethod(nameof(CallICMiss), NPS)!;
        private static readonly MethodInfo MiIsMathBuiltin = typeof(JsJit).GetMethod(nameof(IsMathBuiltin),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
            binder: null, new[] { typeof(JsValue).MakeByRefType(), typeof(int) }, modifiers: null)!;
        private static readonly MethodInfo MiConcatOp = typeof(JsJit).GetMethod(nameof(ConcatOp),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
            binder: null, new[] { typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType() }, modifiers: null)!;
        private static readonly MethodInfo MiStringLength = typeof(JsValue).GetMethod(nameof(JsValue.StringLength),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
            binder: null, new[] { typeof(JsValue).MakeByRefType() }, modifiers: null)!;
        private static readonly MethodInfo MiMathSin = typeof(Math).GetMethod(nameof(Math.Sin), new[] { typeof(double) })!;
        private static readonly MethodInfo MiMathCos = typeof(Math).GetMethod(nameof(Math.Cos), new[] { typeof(double) })!;
        private static readonly MethodInfo MiMathSqrt = typeof(Math).GetMethod(nameof(Math.Sqrt), new[] { typeof(double) })!;
        private static readonly MethodInfo MiMathAbs = typeof(Math).GetMethod(nameof(Math.Abs), new[] { typeof(double) })!;
        private static readonly MethodInfo MiMathFloor = typeof(Math).GetMethod(nameof(Math.Floor), new[] { typeof(double) })!;
        private static readonly FieldInfo FiPropIcPool = typeof(JsJit).GetField(nameof(PropIcPool), NPS)!;
        private static readonly FieldInfo FiCallIcPool = typeof(JsJit).GetField(nameof(CallIcPool), NPS)!;
        private static readonly FieldInfo FiPlainObjectType = typeof(JsJit).GetField(nameof(PlainObjectType), NPS)!;
        private const BindingFlags NPI = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        private static readonly FieldInfo FiIcA = typeof(JsPropIC).GetField(nameof(JsPropIC.A), NPI)!;
        private static readonly FieldInfo FiIcB = typeof(JsPropIC).GetField(nameof(JsPropIC.B), NPI)!;
        private static readonly FieldInfo FiObjHasReadOnly = typeof(JsObject).GetField(nameof(JsObject.HasReadOnlyAttr), NPI)!;
        private static readonly FieldInfo FiFastElements = typeof(JsObject).GetField(nameof(JsObject.FastElements), NPI)!;
        private static readonly FieldInfo FiFastElementPresent = typeof(JsObject).GetField(nameof(JsObject.FastElementPresent), NPI)!;
        private static readonly FieldInfo FiFastLength = typeof(JsObject).GetField(nameof(JsObject.FastLength), NPI)!;
        private static readonly FieldInfo FiCallIcFn = typeof(JsCallIC).GetField(nameof(JsCallIC.Fn), NPI)!;
        private static readonly FieldInfo FiCallIcScope = typeof(JsCallIC).GetField(nameof(JsCallIC.Scope), NPI)!;
        private static readonly FieldInfo FiCallIcThis = typeof(JsCallIC).GetField(nameof(JsCallIC.ThisValue), NPI)!;
        private static readonly FieldInfo FiCallIcHasThis = typeof(JsCallIC).GetField(nameof(JsCallIC.HasThis), NPI)!;

        // ── region specialization handles ──────────────────────────────
        private static readonly MethodInfo MiProbeSite = typeof(JsJit).GetMethod(nameof(ProbeSite),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiProbePinSite = typeof(JsJit).GetMethod(nameof(ProbePinSite),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiFromObject = typeof(JsValue).GetMethod("FromObject", new[] { typeof(JsObject) })!;
        private static readonly MethodInfo MiEnsureRegionState = typeof(JsJit).GetMethod(nameof(EnsureRegionState),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiSpillRegion = typeof(JsJit).GetMethod(nameof(SpillRegion),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiLogRegion = typeof(JsJit).GetMethod(nameof(LogRegion),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiNoteProbeFailure = typeof(JsJit).GetMethod(nameof(NoteProbeFailure),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiToInt32D = typeof(JsJit).GetMethod(nameof(ToInt32D),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly FieldInfo FiRegionValues = typeof(RegionState).GetField(nameof(RegionState.Values))!;
        private static readonly FieldInfo FiRegionDeopted = typeof(RegionState).GetField(nameof(RegionState.Deopted))!;
        private static readonly MethodInfo MiIsRegionDeopted = typeof(JsJit).GetMethod(nameof(IsRegionDeopted), NPS)!;
        private static readonly FieldInfo FiRegionSitesPool = typeof(JsJit).GetField(nameof(RegionSitesPool), NPS)!;
        private static readonly FieldInfo FiRegionStoresPool = typeof(JsJit).GetField(nameof(RegionStoresPool), NPS)!;
        private static readonly FieldInfo FiJsDebugEnabled = typeof(Retro96.DebugLog).GetField("JsEnabled")!;
        private static readonly MethodInfo MiDebugVariableRead = typeof(JsInterpreter).GetMethod(nameof(JsInterpreter.DebugVariableRead),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
        private static readonly MethodInfo MiDebugVariableWrite = typeof(JsInterpreter).GetMethod(nameof(JsInterpreter.DebugVariableWrite),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
    }
}
