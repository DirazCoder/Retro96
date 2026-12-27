using System;
using System.Collections.Generic;
using System.Linq;

namespace Retro96.Engine.Vbs;

/// <summary>
/// Indexed property assignment (`obj.Prop(i) = v`, `Set obj.Prop(i) = o`) for
/// objects whose members take an index plus the assigned value — implemented
/// by VbsClassInstance (Property Let/Set with parameters). Kept internal and
/// OPTIONAL so host objects that don't know about it are unaffected.
/// </summary>
internal interface IVbsIndexedPropertyAssign
{
    bool TryAssignIndexed(string name, VbsVariant[] indices, VbsVariant value, bool isSet);
}

/// <summary>Compiled class layout: fields, methods, properties and the
/// Class_Initialize/Class_Terminate hooks. Immutable after registration.</summary>
internal sealed class VbsClass
{
    public string Name { get; private set; } = "";
    public List<VbsClassField> Fields { get; } = new();
    public Dictionary<string, VbsClassMethod> Methods { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VbsClassProperty> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
    public VbsProcedure? Initialize { get; private set; }
    public VbsProcedure? Terminate { get; private set; }

    /// <summary>The 'Public Default' member: a default Function (no-arg or
    /// parameterised) or a default Property. Exactly one per class (era
    /// rule); duplicates raise at build time.</summary>
    public VbsClassMethod? DefaultMethod { get; private set; }
    public VbsClassProperty? DefaultProperty { get; private set; }

    private VbsClass() { }

    public static VbsClass Build(VbsClassStatement decl)
    {
        ArgumentNullException.ThrowIfNull(decl);

        var cls = new VbsClass { Name = decl.Name };
        var declaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var member in decl.Members)
        {
            switch (member)
            {
                case VbsClassFieldDecl f:
                    foreach (var d in f.Fields)
                    {
                        if (!declaredNames.Add(d.Name))
                            Duplicate(d.Name, f.Line);
                        cls.Fields.Add(new VbsClassField(d.Name, d.Bounds.ToList(), d.IsArray, f.IsPublic));
                    }
                    break;

                case VbsClassMethodDecl m:
                {
                    var proc = new VbsProcedure(m, m.Name, m.IsFunction,
                        m.Params.Select(p => (p.Name, p.ByVal)).ToList(), m.Body.ToList());
                    if (m.Name.Equals("Class_Initialize", StringComparison.OrdinalIgnoreCase))
                    {
                        if (cls.Initialize != null)
                            Duplicate(m.Name, m.Line);
                        if (m.IsFunction || m.Params.Count > 0)
                            throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                                "Class_Initialize cannot take arguments or be a Function", m.Line);
                        cls.Initialize = proc;
                    }
                    else if (m.Name.Equals("Class_Terminate", StringComparison.OrdinalIgnoreCase))
                    {
                        if (cls.Terminate != null)
                            Duplicate(m.Name, m.Line);
                        if (m.IsFunction || m.Params.Count > 0)
                            throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                                "Class_Terminate cannot take arguments or be a Function", m.Line);
                        cls.Terminate = proc;
                    }
                    else
                    {
                        if (cls.Properties.ContainsKey(m.Name) || !declaredNames.Add(m.Name))
                            Duplicate(m.Name, m.Line);
                        var methodSlot = new VbsClassMethod(proc, m.IsPublic);
                        cls.Methods[m.Name] = methodSlot;
                        if (m.IsDefault)
                        {
                            if (cls.DefaultMethod != null || cls.DefaultProperty != null)
                                throw new VbsSyntaxException(VbsErrorNumbers.SyntaxError,
                                    "A class can have only one Default member", m.Line, 1);
                            cls.DefaultMethod = methodSlot;
                        }
                    }
                    break;
                }

                case VbsClassPropertyDecl p:
                {
                    if (cls.Methods.ContainsKey(p.Name))
                        Duplicate(p.Name, p.Line);
                    declaredNames.Add(p.Name);

                    if (!cls.Properties.TryGetValue(p.Name, out var prop))
                    {
                        prop = new VbsClassProperty();
                        cls.Properties[p.Name] = prop;
                    }
                    // A Get is function-like (the property name is its return
                    // variable); Let/Set are Sub-like, value as last parameter.
                    var proc = new VbsProcedure(p, p.Name, p.Kind == VbsPropertyKind.Get,
                        p.Params.Select(pr => (pr.Name, pr.ByVal)).ToList(), p.Body.ToList());
                    var slot = new VbsClassMethod(proc, p.IsPublic);
                    if (p.IsDefault)
                    {
                        if (p.Kind != VbsPropertyKind.Get)
                            throw new VbsSyntaxException(VbsErrorNumbers.SyntaxError,
                                "'Default' must mark a Function or Property Get", p.Line, 1);
                        if (cls.DefaultMethod != null || cls.DefaultProperty != null)
                            throw new VbsSyntaxException(VbsErrorNumbers.SyntaxError,
                                "A class can have only one Default member", p.Line, 1);
                        cls.DefaultProperty = prop;
                    }
                    switch (p.Kind)
                    {
                        case VbsPropertyKind.Get:
                            if (prop.Get != null) Duplicate(p.Name, p.Line);
                            prop.Get = slot;
                            break;
                        case VbsPropertyKind.Let:
                            if (prop.Let != null) Duplicate(p.Name, p.Line);
                            prop.Let = slot;
                            break;
                        case VbsPropertyKind.Set:
                            if (prop.Set != null) Duplicate(p.Name, p.Line);
                            prop.Set = slot;
                            break;
                    }
                    break;
                }
            }
        }
        return cls;
    }

    private static void Duplicate(string name, int line) =>
        throw new VbsRuntimeException(VbsErrorNumbers.NameRedefined,
            $"Name redefined: '{name}'", line);
}

internal sealed record VbsClassField(string Name, List<VbsExpr> Bounds, bool IsArray, bool IsPublic);

internal sealed record VbsClassMethod(VbsProcedure Proc, bool IsPublic);

internal sealed class VbsClassProperty
{
    public VbsClassMethod? Get, Let, Set;
}

/// <summary>
/// One live object of a script class. Fits the VbsVariant object slot via
/// IVbsDispatchObject: fields read/write through TryGet/TrySetMember, Property
/// Get via TryGetMember (zero-arg) / TryInvoke (indexed), Property Let/Set via
/// TrySetMember, methods via TryInvoke (and zero-arg invoke through member
/// read, like WScript.Echo WScript.ScriptEngine). Private members answer
/// "no such member" (error 438) unless a method of this instance is on the
/// stack (MethodDepth, maintained by the interpreter).
/// Also implements IVbsInvokeWithCells: ByRef parameters of methods and
/// property accessors alias the caller's storage (variable cell or a live
/// array-element cell), matching plain procedure calls.
/// </summary>
public sealed class VbsClassInstance : IVbsDispatchObject, IVbsInvokeWithCells,
    IVbsIndexedPropertyAssign
{
    private readonly VbsClass _class;
    private readonly VbsInterpreter _interpreter;
    private readonly Dictionary<string, bool> _fieldIsPublic = new(StringComparer.OrdinalIgnoreCase);
    private bool _terminated;

    /// <summary>Per-instance field storage; the interpreter consults this for
    /// unqualified names inside class code (methods see their fields).</summary>
    internal readonly Dictionary<string, VbsCell> Fields = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Depth of interpreter calls currently running inside methods of
    /// THIS instance — gates private member access.</summary>
    internal int MethodDepth;

    internal VbsClassInstance(VbsClass cls, VbsInterpreter interpreter)
    {
        _class = cls ?? throw new ArgumentNullException(nameof(cls));
        _interpreter = interpreter ?? throw new ArgumentNullException(nameof(interpreter));
    }

    public string VbsTypeName => _class.Name;

    private bool CanAccess(bool isPublic) => isPublic || MethodDepth > 0;

    /// <summary>Allocates declared fields and runs Class_Initialize.</summary>
    internal void Construct(VbsFrame frame)
    {
        foreach (var field in _class.Fields)
        {
            VbsVariant value = !field.IsArray ? VbsVariant.Empty
                : field.Bounds.Count == 0 ? VbsVariant.Of(VbsArray.Unallocated())
                : VbsVariant.Of(VbsArray.Allocate(false,
                    _interpreter.EvaluateArrayLengths(field.Bounds, frame, field.Name)));
            Fields[field.Name] = new VbsCell(value);
            _fieldIsPublic[field.Name] = field.IsPublic;
        }
        if (_class.Initialize != null)
            _interpreter.InvokeMethod(_class.Initialize, Array.Empty<VbsVariant>(), this);
    }

    /// <summary>Runs Class_Terminate once; errors inside
    /// the destructor are swallowed so it cannot derail the caller.</summary>
    internal bool HasPendingTerminate => !_terminated && _class.Terminate != null;

    internal void Terminate()
    {
        if (_terminated) return;
        _terminated = true;
        if (_class.Terminate == null) return;
        try { _interpreter.InvokeMethod(_class.Terminate, Array.Empty<VbsVariant>(), this); }
        catch (VbsRuntimeException) { /* documented: destructor errors are ignored */ }
    }

    public bool TryGetMember(string name, out VbsVariant value)
    {
        if (Fields.TryGetValue(name, out var cell))
        {
            if (!_fieldIsPublic.TryGetValue(name, out bool isPub) || !CanAccess(isPub))
            {
                value = default;
                return false;
            }
            value = cell.Value;
            return true;
        }
        if (_class.Properties.TryGetValue(name, out var prop) &&
            prop.Get is { } g && CanAccess(g.IsPublic) && g.Proc.Params.Count == 0)
        {
            value = _interpreter.InvokeMethod(g.Proc, Array.Empty<VbsVariant>(), this);
            return true;
        }
        // Zero-argument method read as a property — `x = obj.Method` and
        // `WScript.Echo obj.Prop` style member reads invoke the method.
        if (_class.Methods.TryGetValue(name, out var m) &&
            CanAccess(m.IsPublic) && m.Proc.Params.Count == 0)
        {
            value = _interpreter.InvokeMethod(m.Proc, Array.Empty<VbsVariant>(), this);
            return true;
        }
        value = default;
        return false;
    }

    public bool TrySetMember(string name, VbsVariant value)
    {
        if (Fields.TryGetValue(name, out var cell))
        {
            if (!_fieldIsPublic.TryGetValue(name, out bool isPub) || !CanAccess(isPub))
                return false;
            cell.Value = value;
            return true;
        }
        if (_class.Properties.TryGetValue(name, out var prop))
        {
            // Property Set when assigning an object reference, else Let.
            if (value.Type == VbVarType.Object && prop.Set is { } s &&
                CanAccess(s.IsPublic) && s.Proc.Params.Count == 1)
            {
                _interpreter.InvokeMethod(s.Proc, new[] { value }, this);
                return true;
            }
            if (prop.Let is { } l && CanAccess(l.IsPublic) && l.Proc.Params.Count == 1)
            {
                _interpreter.InvokeMethod(l.Proc, new[] { value }, this);
                return true;
            }
        }
        return false;
    }

    public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
    {
        result = VbsVariant.Empty;
        if (_class.Properties.TryGetValue(name, out var prop))
        {
            if (prop.Get is { } g && CanAccess(g.IsPublic) && g.Proc.Params.Count == args.Length)
            {
                result = _interpreter.InvokeMethod(g.Proc, args, this);
                return true;
            }
            return false;
        }
        if (_class.Methods.TryGetValue(name, out var m) &&
            CanAccess(m.IsPublic) && m.Proc.Params.Count == args.Length)
        {
            result = _interpreter.InvokeMethod(m.Proc, args, this);
            return true;
        }
        return false;
    }

    /// <summary>Cell-carrying invoke (ByRef write-back). A null cell means
    /// ByVal (evaluate-only); non-null cells alias the caller's storage.</summary>
    public bool TryInvokeWithCells(string name, VbsCell?[] args, out VbsVariant result)
    {
        result = VbsVariant.Empty;
        if (_class.Properties.TryGetValue(name, out var prop))
        {
            if (prop.Get is { } g && CanAccess(g.IsPublic) && g.Proc.Params.Count == args.Length)
            {
                result = _interpreter.InvokeMethod(g.Proc, args, this);
                return true;
            }
            return false;
        }
        if (_class.Methods.TryGetValue(name, out var m) &&
            CanAccess(m.IsPublic) && m.Proc.Params.Count == args.Length)
        {
            result = _interpreter.InvokeMethod(m.Proc, args, this);
            return true;
        }
        // The era's default-call idiom obj(args): the interpreter ALSO
        // surfaces 'CALL'/'INDEX' probes through here with a member name;
        // when no named member matches, the default member takes the call.
        if (name.Equals("CALL", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("INDEX", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("[DEFAULT]", StringComparison.OrdinalIgnoreCase))
        {
            var plain = args.Select(a => a?.Value ?? VbsVariant.Empty).ToArray();
            if (TryInvokeDefault(plain, out result))
                return true;
        }
        return false;
    }

    /// <summary>`obj.Prop(i) = v` / `Set obj.Prop(i) = o` -> Property Let/Set
    /// with indices; the value is the accessor's LAST parameter.</summary>
    public bool TryAssignIndexed(string name, VbsVariant[] indices, VbsVariant value, bool isSet)
    {
        if (!_class.Properties.TryGetValue(name, out var prop)) return false;
        var acc = isSet ? prop.Set : prop.Let;
        if (acc == null || !CanAccess(acc.IsPublic) || acc.Proc.Params.Count != indices.Length + 1)
            return false;
        var args = new VbsVariant[indices.Length + 1];
        indices.CopyTo(args, 0);
        args[^1] = value;
        _interpreter.InvokeMethod(acc.Proc, args, this);
        return true;
    }

    // No default property (the 5.0 Default keyword is deliberately omitted)
    // and no enumeration.
    // ── 'Public Default' dispatch (VBScript 5.0) ─────────────────────────
    // A default Function or Property Get answers implicit reads and calls;
    // a same-named Property Let/Set answers implicit writes.

    public bool TryGetDefault(out VbsVariant value)
    {
        // No-arg read: default Function/Get invoked with no arguments.
        if (_class.DefaultMethod is { } fn && CanAccess(fn.IsPublic) &&
            fn.Proc.Params.Count == 0)
        {
            value = _interpreter.InvokeMethod(fn.Proc, Array.Empty<VbsVariant>(), this);
            return true;
        }
        if (_class.DefaultProperty?.Get is { } get &&
            CanAccess(get.IsPublic) && get.Proc.Params.Count == 0)
        {
            value = _interpreter.InvokeMethod(get.Proc, Array.Empty<VbsVariant>(), this);
            return true;
        }
        value = default;
        return false;
    }

    public bool TrySetDefault(VbsVariant value)
    {
        // Implicit write: needs a Default Property Let whose (single)
        // parameter takes the value.
        if (_class.DefaultProperty?.Let is { } let &&
            CanAccess(let.IsPublic) && let.Proc.Params.Count == 1)
        {
            _interpreter.InvokeMethod(let.Proc, new[] { value }, this);
            return true;
        }
        return false;
    }

    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
    {
        // obj(args): the default member invoked with arguments. A default
        // Function takes the args directly; a default Property Get takes
        // them as its parameters (the indexed-default idiom, e.g. a collection
        // class with Default Property Get Item(i)).
        if (_class.DefaultMethod is { } fn && CanAccess(fn.IsPublic))
        {
            result = _interpreter.InvokeMethod(fn.Proc, args, this);
            return true;
        }
        if (_class.DefaultProperty?.Get is { } get &&
            CanAccess(get.IsPublic) && get.Proc.Params.Count == args.Length)
        {
            result = _interpreter.InvokeMethod(get.Proc, args, this);
            return true;
        }
        result = default;
        return false;
    }
    public bool TryEnumerate(out IEnumerable<VbsVariant> items)
    { items = Array.Empty<VbsVariant>(); return false; }
}
