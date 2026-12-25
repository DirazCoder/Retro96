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
    internal static void PrepAssignSite(JsInterpreter interp, JsVm.Frame f, JsNameSite site) =>
        f.ObjCells[site.RefIndex] = JsVm.ResolveAssignmentSink(interp.CurrentScope, site.Name);

    internal static JsValue StorePreparedSite(JsInterpreter interp, JsVm.Frame f, JsNameSite site, JsValue value)
    {
        var sink = (JsAssignRef)f.ObjCells[site.RefIndex]!;
        sink.Target!.Put(sink.Name, value);
        if (sink.SyncGlobalFallback)
            sink.Target.GlobalFallback?.Set(sink.Name, value);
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
    /// guard after a deopt costs name resolutions, not allocations.</summary>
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
        if (value.Type != JsType.Number) return 0;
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
    /// reserved ObjCell. Sites array identity pins the cache: a frame only
    /// ever runs one specialization of a given region, so the cached state
    /// is reused across deopt re-entries and OSR transfers.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static RegionState EnsureRegionState(JsVm.Frame f, int cell, JsNameSite[] sites, bool[] stores)
    {
        if (f.ObjCells[cell] is RegionState st && ReferenceEquals(st.ProbeSites, sites)) return st;
        st = new RegionState { ProbeSites = sites, Stores = stores, Values = new double[sites.Length] };
        f.ObjCells[cell] = st;
        return st;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static bool IsRegionDeopted(JsVm.Frame f, int cell) =>
        f.ObjCells[cell] is RegionState { Deopted: true };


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

        // Owned variables, keyed by NAME: the compiler emits a distinct
        // JsNameSite object per occurrence, but a variable's loads and stores
        // must share one unboxed local. Collection maps each name op's site
        // to the name's index; store shapes mark the name as stored.
        // PrepAssign sites are collected separately: the guard resolves
        // their sinks once per entry (see RegionPlan.PrepConsts).
        var nameIndex = new Dictionary<string, int>();
        var names = new List<string>();
        var probeSites = new List<JsNameSite>();
        var storeFlags = new List<bool>();
        var prepConsts = new List<int>();
        var prepSeen = new HashSet<JsNameSite>();
        int pc = head;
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
            }
            pc = opnd + JsBytecode.OperandSize(op);
        }
        if (names.Count == 0 || names.Count > 16) return null;

        // abstract interpretation: (sp, kinds[]) from the head, joins at
        // branch targets; only the canonical back-edge may jump backward.
        var entry = new Dictionary<int, int[]>();
        var work = new Stack<(int Pc, int Sp, int[] Kinds)>();
        int[] HeadState() => Array.Empty<int>();
        work.Push((head, 0, HeadState()));
        var deopt = new HashSet<int>();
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
                    if (recorded.Length != sp) return null;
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

                switch (op)
                {
                    case JsOp.LdcI32: Pop(0); Push(KNum); break;
                    case JsOp.Ldc or JsOp.LdUndef or JsOp.LdNull or JsOp.LdTrue or JsOp.LdFalse:
                        Pop(0); Push(KTagged); break;
                    case JsOp.LdName: Pop(0); Push(KNum); break;   // owned ⇒ Number by the guard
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
                        int t = Top(); Pop(1);
                        if (t == KNum) Push(KNum); else { deopt.Add(p); Push(KTagged); }
                        break;
                    }
                    case JsOp.Unary:
                    {
                        var sub = (JsBinOp)buf[opnd];
                        int t = Top(); Pop(1);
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
                    case JsOp.DebugIfTest: break;
                    case JsOp.Jmp:
                    {
                        int t = I32At(buf, opnd);
                        if (t == head) return null;                       // continue-style re-entry
                        if (t < p) return null;                            // backward jump
                        if (t > backedge) goto doneOp;                      // break-style exit
                        work.Push((t, sp, kinds));
                        goto doneOp;   // path ends
                    }
                    case JsOp.JmpTrue or JsOp.JmpFalse:
                    {
                        int t = I32At(buf, opnd);
                        if (t < head) return null;
                        Pop(1);
                        if (t <= backedge)
                        {
                            if (t <= p) return null;
                            work.Push((t, sp, kinds));
                        }
                        // target beyond the region: an exit branch — the
                        // emitter materializes and spills, no work item
                        break;
                    }
                    case JsOp.GetProp: Pop(1); Push(KTagged); break;
                    case JsOp.SetProp: { int t = Top(); Pop(2); Push(t); break; }
                    case JsOp.GetPropDyn: Pop(2); Push(KTagged); break;
                    case JsOp.SetPropDyn: { int t = Top(); Pop(3); Push(t); break; }
                    case JsOp.GetPropDynKeep: Pop(1); Push(KTagged); break;
                    case JsOp.JmpTrueKeep or JsOp.JmpFalseKeep:
                    {
                        int t = I32At(buf, opnd);
                        if (t < head) return null;
                        if (t <= backedge)
                        {
                            if (t <= p) return null;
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
                        if (t < head) return null;
                        if (t <= backedge)
                        {
                            if (t <= p) return null;
                            work.Push((t, sp, kinds));
                        }
                        break;
                    }
                    case JsOp.LoopBackedge:
                    {
                        int t = I32At(buf, opnd);
                        if (t != head) return null;                        // only the canonical edge
                        if (sp != 0) return null;                         // region restarts at sp 0
                        goto doneOp;
                    }
                    case JsOp.Return:
                        Pop(1);
                        goto doneOp;   // deopt-exit (emitted per-pc)
                    default:
                        return null;
                }

                maxDepth = Math.Max(maxDepth, sp);
                p = opnd + size;
                continue;
            doneOp:
                break;
            }
            if (maxDepth > 16) return null;
        }

        // every region pc must be reachable with a recorded state
        var pcs = new List<int>();
        pc = head;
        while (pc <= backedge)
        {
            pcs.Add(pc);
            pc += 1 + JsBytecode.OperandSize((JsOp)buf[pc]);
        }
        foreach (var p2 in pcs)
            if (!entry.ContainsKey(p2))
                return null;

        return new RegionPlan
        {
            Head = head,
            Backedge = backedge,
            Names = names.ToArray(),
            ProbeSites = probeSites.ToArray(),
            Stores = storeFlags.ToArray(),
            PrepConsts = prepConsts.ToArray(),
            Pcs = pcs.ToArray(),
            EntryKinds = entry,
            DeoptPcs = deopt,
            MaxDepth = maxDepth,
        };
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
        var entry = TryCompile(code);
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
        }

        private readonly List<RegionSpec> _regions = new();
        private readonly Dictionary<int, RegionSpec> _regionByHead = new();
        private LocalBuilder[] _specD = Array.Empty<LocalBuilder>();
        private LocalBuilder[] _specB = Array.Empty<LocalBuilder>();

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
            int stateCell = _code.RefSlotCount + _code.SiteSlotCount;   // reserved slot

            var own = new LocalBuilder[plan.Names.Length];
            for (int i = 0; i < own.Length; i++) own[i] = _il.DeclareLocal(typeof(double));
            var stLocal = _il.DeclareLocal(typeof(RegionState));
            var okLocal = _il.DeclareLocal(typeof(bool));
            var tD1 = _il.DeclareLocal(typeof(double));
            var tD2 = _il.DeclareLocal(typeof(double));

            // ── guard: sp == 0, sticky-deopt check, per-site probe, seed the unboxed locals ──
            _il.MarkLabel(reg.Guard);
            {
                var spBad = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _sp);
                _il.Emit(OpCodes.Brtrue, spBad);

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

                // probe failure is sticky too (see above)
                var probeFail = _il.DefineLabel();
                for (int i = 0; i < plan.ProbeSites.Length; i++)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _consts); _il.Emit(OpCodes.Ldc_I4, FindSiteConst(plan.ProbeSites[i]));
                    _il.Emit(OpCodes.Ldelem_Ref); _il.Emit(OpCodes.Castclass, typeof(JsNameSite));
                    _il.Emit(OpCodes.Ldloca_S, okLocal);
                    Call(MiProbeSite);
                    _il.Emit(OpCodes.Stloc, own[i]);
                    _il.Emit(OpCodes.Ldloc, okLocal);
                    _il.Emit(OpCodes.Brfalse, probeFail);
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

                _il.Emit(OpCodes.Br, reg.SpecLabels[head]);

                _il.MarkLabel(probeFail);
                _il.Emit(OpCodes.Ldloc, stLocal); _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stfld, FiRegionDeopted);
                _il.Emit(OpCodes.Br, reg.TemplateHead);

                _il.MarkLabel(spBad);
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
                _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                _il.Emit(OpCodes.Ldc_I4, depth + 1); _il.Emit(OpCodes.Sub);
                if (kind == KNum) { _il.Emit(OpCodes.Ldloc, _specD[depth]); Call(MiFromDouble); }
                else { _il.Emit(OpCodes.Ldloc, _specB[depth]); Call(MiFromBool); }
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

            void EmitDebugVar(string name, Action loadValue, MethodInfo mi)
            {
                var skip = _il.DefineLabel();
                _il.Emit(OpCodes.Ldsfld, FiJsDebugEnabled);
                _il.Emit(OpCodes.Brfalse_S, skip);
                _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldstr, name);
                loadValue(); Call(mi);
                _il.MarkLabel(skip);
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
                        int idx = plan.SiteIndex(site);
                        _il.Emit(OpCodes.Ldloc, own[idx]);
                        _il.Emit(OpCodes.Stloc, _specD[sp]); SpAdd(1);
                        EmitDebugVar(site.Name, () => _il.Emit(OpCodes.Ldloc, _specD[sp]), MiDebugVariableRead);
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

                    case JsOp.StorePrepared:
                    {
                        var site = (JsNameSite)_code.Constants[U16(opnd)]!;
                        int idx = plan.SiteIndex(site);
                        if (kinds[sp - 1] != KNum) { DeoptTo(opPc); break; }
                        _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        _il.Emit(OpCodes.Stloc, own[idx]);
                        EmitDebugVar(site.Name, () => _il.Emit(OpCodes.Ldloc, _specD[sp - 1]), MiDebugVariableWrite);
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
                        EmitDebugVar(site.Name, () => _il.Emit(OpCodes.Ldloc, _specD[sp - 1]), MiDebugVariableWrite);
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
                        EmitDebugVar(site.Name, () => _il.Emit(OpCodes.Ldloc, own[idx]), MiDebugVariableWrite);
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
                        if (kinds[sp - 1] == KNum)
                            _il.Emit(OpCodes.Ldloc, _specD[sp - 1]);
                        else if (kinds[sp - 1] == KBool)
                            _il.Emit(OpCodes.Ldloc, _specB[sp - 1]);
                        else { PeekTo(_v1, 1); PushV1(); kinds = Push(KTagged); sp++; break; }
                        _il.Emit(OpCodes.Stloc, kinds[sp - 1] == KNum ? _specD[sp] : _specB[sp]);
                        SpAdd(1);
                        kinds = Push(kinds[sp - 1]); sp++;
                        break;

                    // ── property/array accesses inside the unboxed region:
                    // the same IC/array emission the template uses, wrapped
                    // by materialization of the (possibly unboxed) operand
                    // into the frame stack and tagged-kind tracking. An
                    // unboxed target is boxed for the access; the result
                    // is a tagged value on the frame stack.
                    case JsOp.GetProp:
                    {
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
                        int valKind = kinds[sp - 1];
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
                        kinds[^1] = valKind;   // result kind = the stored value's kind
                        EmitPropSetIC(U16(opnd), NextPropIc());
                        // the result (the value) becomes the new top: write
                        // the boxed value to the frame slot and move the
                        // unboxed payload down one position
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                        if (valKind != KTagged)
                        {
                            _il.Emit(OpCodes.Ldloc, valKind == KNum ? _specD[sp] : _specB[sp]);
                            _il.Emit(OpCodes.Stloc, valKind == KNum ? _specD[sp - 1] : _specB[sp - 1]);
                        }
                        break;
                    }
                    case JsOp.GetPropDyn:
                    {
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
                        SpAdd(-1); sp--; kinds = kinds[..^1];
                        EmitArrayGetFast();
                        PushLocal(_v3);
                        kinds = Push(KTagged); sp++;
                        break;
                    }
                    case JsOp.GetPropDynKeep:
                    {
                        if (kinds[sp - 1] != KTagged) MaterializeDepth(sp - 1, kinds[sp - 1]);   // key only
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
                        int valKindD = kinds[sp - 1];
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
                        kinds[^1] = valKindD;
                        EmitArraySetFast();
                        // result (the value) at the new top
                        _il.Emit(OpCodes.Ldloc, _stack); _il.Emit(OpCodes.Ldloc, _sp);
                        _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Ldloc, _v1); StelemValue();
                        if (valKindD != KTagged)
                        {
                            _il.Emit(OpCodes.Ldloc, valKindD == KNum ? _specD[sp + 1] : _specB[sp + 1]);
                            _il.Emit(OpCodes.Stloc, valKindD == KNum ? _specD[sp - 1] : _specB[sp - 1]);
                        }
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
        /// cached one (the this-derivation is scope-sensitive). Fast path:
        /// inline argument-array build + the shared CallScriptFunction —
        /// the exact CallFunction script tail, on a pooled frame. Misses
        /// run the CallOp helper (which also handles natives, indirect
        /// eval, and ThisFor) and repopulate.</summary>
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

            // ic.Fn == callee && interp.CurrentScope == ic.Scope
            _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcFn);
            _il.Emit(OpCodes.Ldloc, _fn); _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Brfalse, slow);
            _il.Emit(OpCodes.Ldarg_0); Call(MiGetCurrentScope);
            _il.Emit(OpCodes.Ldloc, _callIc); _il.Emit(OpCodes.Ldfld, FiCallIcScope);
            _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Brfalse, slow);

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
        private static readonly MethodInfo MiGetCurrentScope = typeof(JsInterpreter).GetProperty(
            nameof(JsInterpreter.CurrentScope), BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetGetMethod(true)!;
        private static readonly MethodInfo MiGlobalThis = typeof(JsInterpreter).GetMethod(
            nameof(JsInterpreter.GlobalThis), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo MiPropICMissGet = typeof(JsJit).GetMethod(nameof(PropICMissGet), NPS)!;
        private static readonly MethodInfo MiPropICMissSet = typeof(JsJit).GetMethod(nameof(PropICMissSet), NPS)!;
        private static readonly MethodInfo MiCallICMiss = typeof(JsJit).GetMethod(nameof(CallICMiss), NPS)!;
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
        private static readonly MethodInfo MiEnsureRegionState = typeof(JsJit).GetMethod(nameof(EnsureRegionState),
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        private static readonly MethodInfo MiSpillRegion = typeof(JsJit).GetMethod(nameof(SpillRegion),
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
