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
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Refusals =
        new(System.StringComparer.Ordinal);

    internal static void ResetStats()
    {
        StatCompiles = StatCompiled = StatRefused = StatSmallLeaf = StatCompiledRuns = StatOsr = 0;
        Refusals.Clear();
    }

    internal static void RecordRefusal(JsFunctionCode code)
    {
        string key = code.DebugName + ": " + (code.JitRefusal ?? "?");
        Refusals.AddOrUpdate(key, 1, (_, n) => n + 1);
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
            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(entry);
            }
            catch (Exception vex)
            {
                code.JitRefusal = $"self-verify: {vex.GetType().Name}: {vex.Message}";
                return null;
            }
            return entry;
        }
        catch (Exception ex)
        {
            code.JitRefusal = $"{ex.GetType().Name}: {ex.Message}";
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
                if (_labels.TryGetValue(pc, out var lab))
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
                    PopTo(_v1);
                    _il.Emit(OpCodes.Ldloc, _v1); ConstStringToStack(U16(pc)); Call(MiGetProperty); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.GetPropDyn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1); Call(MiGetPropDynVals); Stloc(_v1);
                    PushV1();
                    break;
                }
                case JsOp.GetPropDynKeep:
                {
                    StorePc(opPc);
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1); Call(MiGetPropDynKeepOp);
                    SpIn();
                    break;
                }
                case JsOp.SetProp:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2);
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldloc, _v2); ConstStringToStack(U16(pc));
                    _il.Emit(OpCodes.Ldloc, _v1); Call(MiSetPropVals);
                    PushV1();
                    break;
                }
                case JsOp.SetPropDyn:
                {
                    StorePc(opPc);
                    PopTo(_v1); PopTo(_v2); PopTo(_v3);
                    _il.Emit(OpCodes.Ldloc, _v3); _il.Emit(OpCodes.Ldloc, _v2); _il.Emit(OpCodes.Ldloc, _v1);
                    Call(MiSetPropDynVals);
                    PushV1();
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
                    SpOut();
                    _il.Emit(OpCodes.Ldarg_0); _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldc_I4, U16(pc)); _il.Emit(OpCodes.Ldc_I4, U16(pc + 2));
                    Call(MiCallOp);
                    SpIn();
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
                    StorePc(opPc);
                    SpAdd(-2); TopTo(_v1); TopTo(_v2); PeekTo(_v3, 1);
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
    }
}
