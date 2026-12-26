#!/usr/bin/env python3
"""Runtime side of Public Default: VbsClass tracks the default member; the
instance implements TryGetDefault/TrySetDefault/TryInvokeDefault."""
P = 'retro96/Engine/Vbs/VbsClasses.cs'
s = open(P).read()

# 1) VbsClass: default-member fields.
old = '''    public VbsProcedure? Initialize { get; private set; }
    public VbsProcedure? Terminate { get; private set; }'''
new = '''    public VbsProcedure? Initialize { get; private set; }
    public VbsProcedure? Terminate { get; private set; }

    /// <summary>The 'Public Default' member: a default Function (no-arg or
    /// parameterised) or a default Property. Exactly one per class (era
    /// rule); duplicates raise at build time.</summary>
    public VbsClassMethod? DefaultMethod { get; private set; }
    public VbsClassProperty? DefaultProperty { get; private set; }'''
assert old in s, "class fields"
s = s.replace(old, new)

# 2) record the defaults in Build.
old2 = '''                        cls.Methods[m.Name] = new VbsClassMethod(proc, m.IsPublic);
                    }
                    break;
                }'''
new2 = '''                        var methodSlot = new VbsClassMethod(proc, m.IsPublic);
                        cls.Methods[m.Name] = methodSlot;
                        if (m.IsDefault)
                        {
                            if (cls.DefaultMethod != null || cls.DefaultProperty != null)
                                throw new VbsRuntimeException(VbsErrorNumbers.SyntaxError,
                                    "A class can have only one Default member", m.Line);
                            cls.DefaultMethod = methodSlot;
                        }
                    }
                    break;
                }'''
assert old2 in s, "methods build"
s = s.replace(old2, new2)

old3 = '''                    var slot = new VbsClassMethod(proc, p.IsPublic);'''
new3 = '''                    var slot = new VbsClassMethod(proc, p.IsPublic);
                    if (p.IsDefault)
                    {
                        if (p.Kind != VbsPropertyKind.Get)
                            throw new VbsRuntimeException(VbsErrorNumbers.SyntaxError,
                                "'Default' must mark a Function or Property Get", p.Line);
                        if (cls.DefaultMethod != null || cls.DefaultProperty != null)
                            throw new VbsRuntimeException(VbsErrorNumbers.SyntaxError,
                                "A class can have only one Default member", p.Line);
                        cls.DefaultProperty = prop;
                    }'''
assert old3 in s, "property build"
s = s.replace(old3, new3)

# 3) Instance default dispatch. Replace the three stubs.
old4 = '''    public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
    public bool TrySetDefault(VbsVariant value) => false;
    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
    { result = default; return false; }'''
new4 = '''    // ── 'Public Default' dispatch (VBScript 5.0) ─────────────────────────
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
    }'''
assert old4 in s, "stubs"
s = s.replace(old4, new4)
open(P, 'w').write(s)
print("runtime default dispatch implemented")
