using System.Collections.Generic;

namespace Retro96.Engine.Js;

/// <summary>
/// Lexical scope chain for the interpreter.  JS 1.1 semantics: var is
/// function-scoped (blocks share their function's scope), assignment to an
/// undeclared name becomes a property of the global object, and reading an
/// undeclared identifier raises ReferenceError (except under typeof).
///
/// The ROOT scope can carry a GlobalFallback object (the window): in real
/// JS the global scope and the window object are the same thing, so bare
/// alert()/confirm()/status reads resolve through the fallback, and
/// implicit global writes (status = "…") land on it where both window.status
/// and bare reads find them. The interpreter distinguishes missing bindings
/// from declared bindings whose value is undefined when evaluating identifiers.
///
/// Storage: most scopes hold a handful of names (params, this, arguments),
/// so lookups use a linear array scan and only build a name index past
/// IndexThreshold entries. Values always live in the arrays, which lets an
/// identifier remember its slot and skip the search next time.
///
/// TryGetOwn/Put/Define/Delete are virtual so object environments (the
/// with statement, §12.10) can delegate to their object's property chain.
/// </summary>
public class JsScope
{
    private const int SmallCapacity = 6;
    // Separate from SmallCapacity so small scopes don't allocate bigger arrays.
    private const int IndexThreshold = 12;

    public JsScope? Parent { get; }

    /// <summary>Set on the root scope only — the global object (window).</summary>
    public JsObject? GlobalFallback { get; set; }

    /// <summary>§10.2: var and function declarations bind in the nearest
    /// VARIABLE environment (function/program scope) — with and catch
    /// introduce only lexical object environments in between.</summary>
    public bool IsVariableEnvironment { get; set; } = true;

    /// <summary>Set when this scope's function has an arguments object
    /// whose index properties are mapped to the parameters (§10.1.8) —
    /// lets assignment paths sync cheaply without a table probe.</summary>
    public bool HasArgumentsBinding;

    private string[] _names = System.Array.Empty<string>();
    private JsValue[] _values = System.Array.Empty<JsValue>();
    private int _count;
    private Dictionary<string, int>? _index;
    /// <summary>Names declared via Define (var/function/params) — these
    /// carry DontDelete (§10.5.3/§11.4.1); implicit globals created by bare
    /// assignment do not and can be deleted.</summary>
    private HashSet<string>? _declared;

    public JsScope(JsScope? parent = null)
    {
        Parent = parent;
    }

    private int IndexOf(string name)
    {
        if (_index != null)
            return _index.TryGetValue(name, out int found) ? found : -1;
        var names = _names;
        for (int i = 0; i < _count; i++)
            if (string.Equals(names[i], name))
                return i;
        return -1;
    }

    private void BuildIndex()
    {
        _index = new Dictionary<string, int>(_count, StringComparer.Ordinal);
        for (int i = 0; i < _count; i++)
            _index[_names[i]] = i;
    }

    /// <summary>Own-binding lookup — virtual so object scopes (with) can
    /// delegate to their object's property chain (§10.2.3, §12.10).</summary>
    protected virtual bool TryGetOwn(string name, out JsValue value)
    {
        int idx = IndexOf(name);
        if (idx >= 0) { value = _values[idx]; return true; }
        value = default;
        return false;
    }

    /// <summary>Reads a local through the slot an identifier cached. The name
    /// is checked every time, so a stale slot (eval, delete, another scope) only
    /// costs a fresh search. The root scope is excluded because the window
    /// object takes precedence there.</summary>
    internal bool TryGetSlot(string name, ref int slot, out JsValue value)
    {
        value = default;
        if (Parent == null) return false;
        if ((uint)slot >= (uint)_count || !string.Equals(_names[slot], name))
        {
            int found = IndexOf(name);
            if (found < 0) return false;
            slot = found;
        }
        value = _values[slot];
        return true;
    }

    /// <summary>True when an assignment from this scope lands in its own
    /// slot, so no <see cref="JsAssignRef"/> is needed. The root scope (window
    /// sync) and with scopes (object writes) take the general path.</summary>
    internal bool CanStoreToSlot(string name, ref int slot) =>
        this is not JsWithScope && TryGetSlot(name, ref slot, out _);

    /// <summary>Write half of <see cref="CanStoreToSlot"/>. The name is checked
    /// again because the right-hand side may have moved or removed it.</summary>
    internal void StoreToSlot(string name, int slot, JsValue value)
    {
        if ((uint)slot < (uint)_count && string.Equals(_names[slot], name))
            _values[slot] = value;
        else
            PutLocal(name, value);
    }

    internal bool HasOwn(string name) => TryGetOwn(name, out _);

    /// <summary>Own-binding write — virtual so object scopes (with) can
    /// route assignment to their object instead of a local slot.</summary>
    internal protected virtual void Put(string name, JsValue value) => PutLocal(name, value);

    /// <summary>Internal raw write used by eval hoisting (§10.2.2): no
    /// DontDelete bookkeeping, later declarations overwrite.</summary>
    internal void PutBinding(string name, JsValue value) => Put(name, value);

    private void PutLocal(string name, JsValue value)
    {
        int idx = IndexOf(name);
        if (idx >= 0) { _values[idx] = value; return; }
        if (_count == _names.Length)
        {
            int capacity = Math.Max(SmallCapacity, _count * 2);
            System.Array.Resize(ref _names, capacity);
            System.Array.Resize(ref _values, capacity);
        }
        _names[_count] = name;
        _values[_count] = value;
        _count++;
        if (_index != null) _index[name] = _count - 1;
        else if (_count > IndexThreshold) BuildIndex();
    }

    private bool RemoveOwn(string name)
    {
        int idx = IndexOf(name);
        if (idx < 0) return false;
        System.Array.Copy(_names, idx + 1, _names, idx, _count - idx - 1);
        System.Array.Copy(_values, idx + 1, _values, idx, _count - idx - 1);
        _count--;
        _names[_count] = null!;
        _values[_count] = default;
        // Later slots moved down.
        if (_index != null) BuildIndex();
        return true;
    }

    /// <summary>
    /// Get a variable by walking up the scope chain.  Unresolved names
    /// consult the root's global fallback (window) before giving up —
    /// period scripts probe for optional globals and call alert() bare.
    /// The fallback is checked BEFORE the root's own dictionary so a direct
    /// window.foo write (which bypasses the scope) stays authoritative for
    /// both bare and window-qualified reads; scope writes keep the two in
    /// sync anyway (see Set/Define). Unresolved names return Undefined here;
    /// identifier evaluation applies the JavaScript ReferenceError rule.
    /// </summary>
    public JsValue Get(string name)
    {
        var scope = this;
        while (scope != null)
        {
            if (scope.Parent == null && scope.GlobalFallback != null && scope.GlobalFallback.Has(name))
                return scope.GlobalFallback.Get(name);
            if (scope.TryGetOwn(name, out var value))
                return value;
            if (scope.Parent == null)
                return JsValue.Undefined;
            scope = scope.Parent;
        }
        return JsValue.Undefined;
    }

    /// <summary>One walk for "is it declared, and what is it": the same
    /// precedence as <see cref="Get"/>.</summary>
    public bool TryGet(string name, out JsValue value)
    {
        for (var scope = this; scope != null; scope = scope.Parent)
        {
            if (scope.Parent == null && scope.GlobalFallback != null && scope.GlobalFallback.Has(name))
            {
                value = scope.GlobalFallback.Get(name);
                return true;
            }
            if (scope.TryGetOwn(name, out value))
                return true;
        }
        value = JsValue.Undefined;
        return false;
    }

    /// <summary>
    /// Set a variable, writing to the scope where it was declared; if it
    /// exists nowhere, it becomes a property of the global object (the
    /// root's fallback when present, the root dict otherwise).
    /// </summary>
    public void Set(string name, JsValue value)
    {
        var scope = this;
        while (scope != null)
        {
            if (scope.HasOwn(name))
            {
                scope.Put(name, value);
                // The root scope and the window/global object represent the
                // same global binding in legacy JavaScript.  Keep the
                // fallback synchronized when a global `var` is reassigned;
                // otherwise Get() can read a stale window property instead
                // of the newly assigned variable value.
                if (scope.Parent == null)
                    scope.GlobalFallback?.Set(name, value);
                return;
            }
            if (scope.Parent == null)
            {
                scope.Put(name, value);
                scope.GlobalFallback?.Set(name, value);       // root global and window share bindings
                return;
            }
            scope = scope.Parent;
        }
    }

    /// <summary>
    /// Capture where an assignment to <paramref name="name"/> lands by
    /// resolving the reference NOW (§11.13.1: the left-hand Reference is
    /// evaluated before the right-hand expression). The returned writer
    /// stores through the exact scope/with-object chosen at resolution
    /// time, so a binding that appears later — e.g. a with-object property
    /// created by the RHS itself (`with(o) x = o.x = 2` must set the OUTER
    /// x, not o.x) — cannot redirect the store.
    /// </summary>
    public System.Action<JsValue> ResolveAssignmentSink(string name)
    {
        var scope = this;
        while (scope != null)
        {
            if (scope.HasOwn(name))
            {
                var target = scope;
                return target.Parent == null
                    ? v => { target.Put(name, v); target.GlobalFallback?.Set(name, v); }
                    : v => target.Put(name, v);
            }
            if (scope.Parent == null)
            {
                var root = scope;
                return v => { root.Put(name, v); root.GlobalFallback?.Set(name, v); };
            }
            scope = scope.Parent;
        }
        return v => Set(name, v);
    }

    /// <summary>Define a variable in THIS scope (var declarations, params).
    /// Virtual: var/function declarations inside a with body bind in the
    /// enclosing variable environment (§10.2.2/§12.10), never the object.</summary>
    public virtual void Define(string name, JsValue value)
    {
        PutLocal(name, value);
        (_declared ??= new HashSet<string>()).Add(name);
        if (Parent == null)
            GlobalFallback?.Set(name, value);
    }

    /// <summary>§10.1.3/§12.2: route var (and for-in var) bindings past
    /// with/catch scopes into the enclosing variable environment.</summary>
    public void DefineInVariableEnv(string name, JsValue value)
    {
        var scope = this;
        while (scope != null && !scope.IsVariableEnvironment)
            scope = scope.Parent;
        (scope ?? this).Define(name, value);
    }

    /// <summary>Declare a var WITHOUT DontDelete — §10.2.2/§10.1.2: bindings
    /// created by EVAL code are ordinary properties of the variable object,
    /// so `eval("var x = 1"); delete x` is true. Like DeclareInVariableEnv
    /// this never clobbers an existing binding (eval's `var t` after a
    /// hoisted `function t` must not reset it — §10.1.3 "left unchanged").
    /// </summary>
    public void DefineInVariableEnvEval(string name, JsValue value)
    {
        var scope = this;
        while (scope != null && !scope.IsVariableEnvironment)
            scope = scope.Parent;
        scope = scope ?? this;
        if (!scope.HasOwn(name))
        {
            scope.PutBinding(name, value);
            if (scope.Parent == null)
                scope.GlobalFallback?.Set(name, value);
        }
    }

    /// <summary>Bind a hoisted name in eval mode: no DontDelete (§10.2.2),
    /// routed into the enclosing VARIABLE environment past with scopes.</summary>
    public void DefineEvalHoisted(string name, JsValue value)
    {
        var scope = this;
        while (scope != null && !scope.IsVariableEnvironment)
            scope = scope.Parent;
        scope = scope ?? this;
        if (!scope.HasOwn(name))
        {
            scope.Put(name, value);
            if (scope.Parent == null)
                scope.GlobalFallback?.Set(name, value);
        }
    }

    /// <summary>Declare a var WITHOUT clobbering an existing binding —
    /// the hoist already pre-bound the name; only absent names are
    /// introduced (as undefined, carrying DontDelete).</summary>
    public void DeclareInVariableEnv(string name)
    {
        var scope = this;
        while (scope != null && !scope.IsVariableEnvironment)
            scope = scope.Parent;
        scope = scope ?? this;
        if (!scope.HasOwn(name))
            scope.Define(name, JsValue.Undefined);
    }

    /// <summary>True if the name is visible from this scope (own, ancestor,
    /// or — at the root — the global fallback object).</summary>
    public bool Has(string name)
    {
        var scope = this;
        while (scope != null)
        {
            if (scope.HasOwn(name))
                return true;
            if (scope.Parent == null)
                return scope.GlobalFallback != null && scope.GlobalFallback.Has(name);
            scope = scope.Parent;
        }
        return false;
    }

    public JsScope NewChild() => new(this);

    // ── fast function-scope pooling (see JsInterpreter.FastCallN) ───────
    // A script function whose body provably never aliases its activation
    // scope (no closures, no arguments object, no with, no direct eval)
    // can REUSE one scope object across calls: the binding layout is a
    // per-function constant, only the values change. This is the scope
    // half of that pooling — JsInterpreter owns the eligibility check
    // and the call sequence.

    /// <summary>Clone sharing the immutable layout (names, declared set)
    /// with fresh value storage and a copied name index. Safe to share:
    /// eligible bodies never add bindings after entry, and a grow replaces
    /// the arrays instead of editing them in place.</summary>
    private JsScope(JsScope? parent, string[] names, HashSet<string>? declared,
        Dictionary<string, int>? index, int count)
    {
        Parent = parent;
        _names = names;
        _declared = declared;
        _index = index;
        _count = count;
        _values = new JsValue[Math.Max(count, 1)];
    }

    internal JsScope FastClone() =>
        new(Parent, _names, _declared, _index != null ? new Dictionary<string, int>(_index) : null, _count);

    internal int FastCount => _count;

    /// <summary>Slot index of an own binding (-1 when absent) — used by
    /// the template snapshot to locate params/this.</summary>
    internal int FastSlotOf(string name) => IndexOf(name);

    /// <summary>Write an own slot directly (template reset path — the
    /// slot is known valid).</summary>
    internal void FastSetSlot(int slot, JsValue value) => _values[slot] = value;

    /// <summary>Reset for the next call: every binding to undefined, the
    /// this binding to the converted receiver, the named-function-
    /// expression self binding back to its constant. Returns false when
    /// the binding count changed since the snapshot (impossible for
    /// eligible bodies — defensive: the caller drops the scope).</summary>
    internal bool FastReset(int count, int thisSlot, int idSlot, JsValue convertedThis, JsValue idValue)
    {
        if (_count != count) return false;
        Array.Clear(_values, 0, _count);
        _values[thisSlot] = convertedThis;
        if (idSlot >= 0) _values[idSlot] = idValue;
        return true;
    }

    /// <summary>
    /// Receiver for a bare-name call (§10.2.3): the object of the first
    /// with-environment that has the name — null when the name resolves as
    /// a plain binding (or not at all), where `this` is the global.
    /// </summary>
    public virtual JsObject? ThisFor(string name) =>
        HasOwn(name) ? null : Parent?.ThisFor(name);

    /// <summary>Own variable names of this scope (introspection).</summary>
    public IEnumerable<string> OwnKeys()
    {
        for (int i = 0; i < _count; i++)
            yield return _names[i];
    }

    /// <summary>Delete from this scope only. Declared bindings (var,
    /// function declarations, params) carry DontDelete and refuse; implicit
    /// globals created by bare assignment delete (§11.4.1).</summary>
    public virtual bool Delete(string name)
    {
        if (_declared != null && _declared.Contains(name)) return false;
        bool removed = RemoveOwn(name);
        if (Parent == null && GlobalFallback != null)
            removed |= GlobalFallback.Delete(name);
        return removed;
    }
}

/// <summary>
/// Object environment for the with statement (§12.10). Identifier lookup
/// walks the with object's PROPERTY chain — including DontEnum builtins
/// like Date.prototype.getUTCMonth — instead of snapshotting enumerable
/// keys at entry. var/function declarations still bind in the enclosing
/// scope (§10.2.2), and assignment to names visible on the object writes
/// to the object itself.
/// </summary>
public sealed class JsWithScope : JsScope
{
    public JsObject Object { get; }

    public JsWithScope(JsScope parent, JsObject obj) : base(parent)
    {
        Object = obj ?? throw new ArgumentNullException(nameof(obj));
        IsVariableEnvironment = false;   // §12.10: object environment
    }

    protected override bool TryGetOwn(string name, out JsValue value)
    {
        // HasProperty walks the object's prototype chain (§8.6.1.2)
        if (Object.Has(name))
        {
            value = Object.Get(name);
            return true;
        }
        value = default;
        return false;
    }

    internal protected override void Put(string name, JsValue value)
    {
        // Assignment through the with scope lands on the object (§10.2.3)
        Object.Set(name, value);
    }

    public override void Define(string name, JsValue value) =>
        Parent!.Define(name, value);   // §10.2.2: var binds in the variable environment

    public override bool Delete(string name) =>
        Object.Has(name) ? Object.Delete(name) : base.Delete(name);

    public override JsObject? ThisFor(string name) =>
        Object.Has(name) ? Object : Parent?.ThisFor(name);
}
