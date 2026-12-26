using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Retro96.Engine.Vbs;

/// <summary>
/// The dispatch surface every host object must implement — property get/set,
/// method invoke, default property, and For Each enumeration. All member
/// names arrive exactly as written; implementations match case-insensitively.
/// </summary>
public interface IVbsDispatchObject
{
    string VbsTypeName { get; }

    bool TryGetMember(string name, out VbsVariant value);
    bool TrySetMember(string name, VbsVariant value);
    bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result);

    /// <summary>Default property (implicit Let / `obj(x)` / `CStr(obj)`).</summary>
    bool TryGetDefault(out VbsVariant value);
    bool TrySetDefault(VbsVariant value);
    bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result);

    /// <summary>For Each over the object; false when not enumerable.</summary>
    bool TryEnumerate(out IEnumerable<VbsVariant> items);
}

/// <summary>
/// OPTIONAL dispatch extension for objects that support ByRef arguments on
/// their methods (script class instances, GetRef targets). The interpreter
/// probes for this interface before falling back to IVbsDispatchObject's
/// value-only TryInvoke; args carry one cell per argument — a non-null cell
/// is written back into the caller's storage after the call, exactly like a
/// plain procedure call. Objects that don't implement it keep the
/// value-only semantics (documented deviation for foreign host objects).
/// </summary>
public interface IVbsInvokeWithCells
{
    bool TryInvokeWithCells(string name, VbsCell?[] args, out VbsVariant result);
}

/// <summary>
/// The VBScript Err object: Number / Description / Source / HelpFile /
/// HelpContext, Raise and Clear. The interpreter writes the last error into
/// it; scripts read and raise.
/// </summary>
public sealed class VbsErrObject : IVbsDispatchObject
{
    public int Number { get; set; }
    public string Description { get; set; } = "";
    public string Source { get; set; } = "";
    /// <summary>Help file associated with the error (read/write).</summary>
    public string HelpFile { get; set; } = "";
    /// <summary>Help context ID associated with the error (read/write).</summary>
    public int HelpContext { get; set; }

    public void Clear()
    {
        Number = 0;
        Description = "";
        Source = "";
        HelpFile = "";
        HelpContext = 0;
    }

    public string VbsTypeName => "ErrObject";

    private static int ToInt32Checked(VbsVariant v)
    {
        long val = v.ToLongMath();
        if (val is < int.MinValue or > int.MaxValue)
            throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow");
        return (int)val;
    }

    public bool TryGetMember(string name, out VbsVariant value)
    {
        if (name.Equals("Number", StringComparison.OrdinalIgnoreCase))
        { value = VbsVariant.FromLong(Number); return true; }
        if (name.Equals("Description", StringComparison.OrdinalIgnoreCase))
        { value = VbsVariant.Of(Description); return true; }
        if (name.Equals("Source", StringComparison.OrdinalIgnoreCase))
        { value = VbsVariant.Of(Source); return true; }
        if (name.Equals("HelpFile", StringComparison.OrdinalIgnoreCase))
        { value = VbsVariant.Of(HelpFile); return true; }
        if (name.Equals("HelpContext", StringComparison.OrdinalIgnoreCase))
        { value = VbsVariant.FromLong(HelpContext); return true; }

        value = default;
        return false;
    }

    public bool TrySetMember(string name, VbsVariant value)
    {
        if (name.Equals("Number", StringComparison.OrdinalIgnoreCase))
        { Number = ToInt32Checked(value); return true; }
        if (name.Equals("Description", StringComparison.OrdinalIgnoreCase))
        { Description = value.ToStringVariant(); return true; }
        if (name.Equals("Source", StringComparison.OrdinalIgnoreCase))
        { Source = value.ToStringVariant(); return true; }
        if (name.Equals("HelpFile", StringComparison.OrdinalIgnoreCase))
        { HelpFile = value.ToStringVariant(); return true; }
        if (name.Equals("HelpContext", StringComparison.OrdinalIgnoreCase))
        { HelpContext = ToInt32Checked(value); return true; }

        return false;
    }

    public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
    {
        result = VbsVariant.Empty;
        if (name.Equals("Clear", StringComparison.OrdinalIgnoreCase))
        {
            Clear();
            return true;
        }

        if (name.Equals("Raise", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length == 0)
                throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                    "Invalid procedure call or argument");

            int number = ToInt32Checked(args[0]);
            string source = args.Length > 1 && args[1].Type != VbVarType.Empty
                ? args[1].ToStringVariant() : "";
            string desc = args.Length > 2 && args[2].Type != VbVarType.Empty
                ? args[2].ToStringVariant()
                : VbsErrorNumbers.Describe(number);
            string helpFile = args.Length > 3 && args[3].Type != VbVarType.Empty
                ? args[3].ToStringVariant() : "";
            int helpContext = args.Length > 4 && args[4].Type != VbVarType.Empty
                ? ToInt32Checked(args[4]) : 0;

            Number = number;
            Description = desc;
            Source = source;
            HelpFile = helpFile;
            HelpContext = helpContext;
            throw new VbsRuntimeException(number, desc, errSource: source);
        }

        return false;
    }

    public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
    public bool TrySetDefault(VbsVariant value) => false;
    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
    { result = default; return false; }
    public bool TryEnumerate(out IEnumerable<VbsVariant> items)
    { items = Array.Empty<VbsVariant>(); return false; }
}

// ── Host abstraction ────────────────────────────────────────────────────────

public enum VbsMsgBoxButtons
{
    OkOnly = 0, OkCancel = 1, AbortRetryIgnore = 2, YesNoCancel = 3,
    YesNo = 4, RetryCancel = 5
}

public enum VbsMsgBoxResult
{
    Ok = 1, Cancel = 2, Abort = 3, Retry = 4, Ignore = 5, Yes = 6, No = 7
}

/// <summary>
/// Host interface: output, dialogs (MsgBox/InputBox), and object creation.
/// The engine is sandboxed by default — CreateObject returns null unless the
/// host opts in, which surfaces as error 429.
/// </summary>
public interface IVbsScriptHost
{
    void WriteLine(string text);
    VbsMsgBoxResult MsgBox(string prompt, VbsMsgBoxButtons buttons, string title);
    string? InputBox(string prompt, string title, string defaultValue);
    IVbsDispatchObject? CreateObject(string progId);
    IVbsDispatchObject? GetObject(string path, string progId);
}

/// <summary>
/// Default sandboxed host: output via event, MsgBox auto-answers Ok,
/// InputBox returns "" (cancel), all object creation denied.
/// </summary>
public class SandboxedVbsHost : IVbsScriptHost
{
    public event Action<string>? Output;

    public virtual void WriteLine(string text) => Output?.Invoke(text);

    public virtual VbsMsgBoxResult MsgBox(string prompt, VbsMsgBoxButtons buttons, string title) =>
        VbsMsgBoxResult.Ok;

    public virtual string? InputBox(string prompt, string title, string defaultValue) => "";

    public virtual IVbsDispatchObject? CreateObject(string progId) => null;

    public virtual IVbsDispatchObject? GetObject(string path, string progId) => null;
}

/// <summary>WScript.Quit(code) terminates the script cleanly.</summary>
public sealed class VbsQuitException : Exception
{
    public int ExitCode { get; }
    public VbsQuitException(int exitCode) : base("WScript.Quit") => ExitCode = exitCode;
}

/// <summary>
/// GetRef("procname") — a callable reference to a script procedure. Invoking
/// the object (default dispatch) calls the procedure; a Function's result
/// comes back. Callable via `f(args)`, `f arg`, `Call f(args)` and passable
/// as an argument to other procedures.
/// </summary>
public sealed class VbsGetRefObject : IVbsDispatchObject, IVbsInvokeWithCells
{
    private readonly VbsInterpreter _interpreter;
    private readonly VbsProcedure _proc;

    internal VbsGetRefObject(VbsInterpreter interpreter, VbsProcedure proc)
    {
        _interpreter = interpreter ?? throw new ArgumentNullException(nameof(interpreter));
        _proc = proc ?? throw new ArgumentNullException(nameof(proc));
    }

    /// <summary>The referenced procedure's name.</summary>
    public string ProcedureName => _proc.Name;

    public string VbsTypeName => "Function";

    public bool TryGetMember(string name, out VbsVariant value)
    {
        if (name.Equals("Name", StringComparison.OrdinalIgnoreCase))
        {
            value = VbsVariant.Of(_proc.Name);
            return true;
        }
        value = default;
        return false;
    }

    public bool TrySetMember(string name, VbsVariant value) => false;

    public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
    { result = default; return false; }

    public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
    public bool TrySetDefault(VbsVariant value) => false;

    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
    {
        result = _interpreter.CallProcedure(_proc.Name, args);
        return true;
    }

    /// <summary>Cell-carrying default invoke: ByRef arguments of the
    /// referenced procedure write back into the caller's storage.</summary>
    public bool TryInvokeWithCells(string name, VbsCell?[] args, out VbsVariant result)
    {
        var values = new VbsVariant[args.Length];
        for (int i = 0; i < args.Length; i++)
            values[i] = args[i]?.Value ?? VbsVariant.Empty;
        result = _interpreter.CallProcedureCells(_proc, args);
        return true;
    }

    public bool TryEnumerate(out IEnumerable<VbsVariant> items)
    { items = Array.Empty<VbsVariant>(); return false; }
}

/// <summary>
/// Scripting.Dictionary — the one safe CreateObject target the browser host
/// allows. IE-era pages used it as a keyed map: Add / Exists / Items /
/// Keys / Remove / RemoveAll / Count, Item(key) default read+write, and
/// Key(key) rename. CompareMode is accepted and applied to lookups
/// (vbBinaryCompare/vbTextCompare).
/// </summary>
public sealed class VbsDictionaryObject : IVbsDispatchObject, IVbsIndexedPropertyAssign
{
    private readonly Dictionary<string, VbsVariant> _items;
    private StringComparison _compare = StringComparison.Ordinal;

    public VbsDictionaryObject()
    {
        _items = new Dictionary<string, VbsVariant>(StringComparer.Ordinal);
    }

    private void RebuildComparer()
    {
        var old = _items;
        _items.Clear();
        foreach (var (key, value) in old)
            _items[ApplyCompare(key)] = value;
    }

    private string ApplyCompare(string key) => key;

    internal IEnumerable<VbsVariant> Values => _items.Values;

    public string VbsTypeName => "Dictionary";

    public bool TryGetMember(string name, out VbsVariant value)
    {
        // d.Items / d.Keys / d.RemoveAll without parens: the era's own MSDN
        // examples call the parameterless methods as member reads.
        if (name.Equals("Items", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Keys", StringComparison.OrdinalIgnoreCase))
            return TryInvoke(name, Array.Empty<VbsVariant>(), out value);
        switch (name.ToLowerInvariant())
        {
            case "count":
                value = VbsVariant.FromLong(_items.Count);
                return true;
            case "comparemode":
                value = VbsVariant.FromLong(
                    _compare == StringComparison.OrdinalIgnoreCase ? 1 : 0);
                return true;
        }
        value = default;
        return false;
    }

    public bool TrySetMember(string name, VbsVariant value)
    {
        if (name.Equals("CompareMode", StringComparison.OrdinalIgnoreCase))
        {
            long mode = value.ToLongMath();
            if (_items.Count > 0 && mode != (_compare == StringComparison.OrdinalIgnoreCase ? 1 : 0))
                throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                    "Invalid procedure call or argument");
            _compare = mode == 1
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            RebuildComparer();
            return true;
        }
        return false;
    }

    private string ArgKey(VbsVariant[] args, int i = 0)
    {
        if (i >= args.Length)
            throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                "Invalid procedure call or argument");
        return args[i].Type == VbVarType.Null ? "" : args[i].ToStringVariant();
    }

    private bool TryFind(string key, out VbsVariant value)
    {
        if (_compare == StringComparison.OrdinalIgnoreCase)
        {
            foreach (var (k, v) in _items)
            {
                if (string.Equals(k, key, _compare))
                {
                    value = v;
                    return true;
                }
            }
        }
        return _items.TryGetValue(key, out value);
    }

    public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
    {
        result = VbsVariant.Empty;
        switch (name.ToLowerInvariant())
        {
            case "add":
            {
                string key = ArgKey(args, 0);
                if (args.Length < 2)
                    throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                        "Invalid procedure call or argument");
                if (TryFind(key, out _))
                    throw new VbsRuntimeException(VbsErrorNumbers.KeyAlreadyExists,
                        "This key is already associated with an element of this object");
                _items[key] = args[1];
                return true;
            }
            case "exists":
            {
                string key = ArgKey(args, 0);
                result = VbsVariant.Of(TryFind(key, out _));
                return true;
            }
            case "item":
            {
                if (args.Length == 0)
                    throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                        "Invalid procedure call or argument");
                string key = ArgKey(args, 0);
                if (!TryFind(key, out var current))
                    _items[key] = current = VbsVariant.Empty;
                result = current;
                return true;
            }
            case "items":
            {
                var arr = VbsArray.Allocate(false, _items.Count);
                int i = 0;
                foreach (var v in _items.Values)
                    arr.Set(new[] { i++ }, v);
                result = VbsVariant.Of(arr);
                return true;
            }
            case "keys":
            {
                var arr = VbsArray.Allocate(false, _items.Count);
                int i = 0;
                foreach (var k in _items.Keys)
                    arr.Set(new[] { i++ }, VbsVariant.Of(k));
                result = VbsVariant.Of(arr);
                return true;
            }
            case "remove":
            {
                string key = ArgKey(args, 0);
                if (!TryFind(key, out _))
                    throw new VbsRuntimeException(VbsErrorNumbers.ElementNotFound,
                        "Element not found");
                foreach (var k in _items.Keys)
                    if (string.Equals(k, key, _compare))
                    {
                        _items.Remove(k);
                        break;
                    }
                return true;
            }
            case "removeall":
                _items.Clear();
                return true;
            case "key":
            {
                string oldKey = ArgKey(args, 0);
                if (args.Length < 2 || !TryFind(oldKey, out var existing))
                    throw new VbsRuntimeException(VbsErrorNumbers.ElementNotFound,
                        "Element not found");
                string newKey = ArgKey(args, 1);
                foreach (var k in _items.Keys)
                    if (string.Equals(k, oldKey, _compare))
                    {
                        _items.Remove(k);
                        _items[newKey] = existing;
                        break;
                    }
                return true;
            }
        }
        return false;
    }

    public bool TryGetDefault(out VbsVariant value)
    { value = default; return false; }
    public bool TrySetDefault(VbsVariant value) => false;

    /// <summary>d(key) — default indexed read (same as d.Item(key)).</summary>
    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        => TryInvoke("Item", args, out result);

    /// <summary>d(key) = v — the default Item put through the assignment
    /// path. Creating a missing key with Empty first matches the real
    /// object (assignment auto-adds the key).</summary>
    public bool TryAssignIndexed(string name, VbsVariant[] indices, VbsVariant value, bool isSet)
    {
        // d.Key(oldKey) = newKey — the rename form used by era scripts.
        if (name is not null && name.Equals("Key", StringComparison.OrdinalIgnoreCase) &&
            indices.Length == 1)
            return TryInvoke("Key", new[] { indices[0], value }, out _);
        if (name is not null &&
            !name.Equals("Item", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("", StringComparison.Ordinal))
            return false;
        if (indices.Length == 0)
            return false;
        string key = indices[0].Type == VbVarType.Null ? "" : indices[0].ToStringVariant();
        if (_compare == StringComparison.OrdinalIgnoreCase)
            foreach (var k in _items.Keys)
                if (string.Equals(k, key, _compare))
                {
                    _items[k] = value;
                    return true;
                }
        _items[key] = value;
        return true;
    }

    public bool TryEnumerate(out IEnumerable<VbsVariant> items)
    { items = _items.Values; return true; }
}

/// <summary>
/// The VBScript Debug object: Write appends without a newline, WriteLine
/// flushes the pending buffer plus the text as one host output line (no
/// debugger attach — hosts route WriteLine to the console/document).
/// Debug.Print is aliased to WriteLine, classic-VB style.
/// </summary>
public sealed class VbsDebugObject : IVbsDispatchObject
{
    private readonly IVbsScriptHost _host;
    private readonly StringBuilder _pending = new();

    internal VbsDebugObject(IVbsScriptHost host) =>
        _host = host ?? throw new ArgumentNullException(nameof(host));

    public string VbsTypeName => "Debug";

    private static string ArgText(VbsVariant[] args) =>
        args.Length == 0 ? "" :
        args[0].Type == VbVarType.Null ? "" : args[0].ToStringVariant();

    public bool TryGetMember(string name, out VbsVariant value)
    { value = default; return false; }

    public bool TrySetMember(string name, VbsVariant value) => false;

    public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
    {
        result = VbsVariant.Empty;
        if (name.Equals("Write", StringComparison.OrdinalIgnoreCase))
        {
            _pending.Append(ArgText(args));
            return true;
        }
        if (name.Equals("WriteLine", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Print", StringComparison.OrdinalIgnoreCase))
        {
            _pending.Append(ArgText(args));
            _host.WriteLine(_pending.ToString());
            _pending.Clear();
            return true;
        }
        return false;
    }

    public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
    public bool TrySetDefault(VbsVariant value) => false;
    public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
    { result = default; return false; }
    public bool TryEnumerate(out IEnumerable<VbsVariant> items)
    { items = Array.Empty<VbsVariant>(); return false; }
}

/// <summary>
/// Optional WSH-style adapter: exposes a `WScript` object with Echo, Quit,
/// Sleep and the ScriptEngine* probes, routed through the host.
/// </summary>
public class WshStyleVbsHost : SandboxedVbsHost
{
    public IVbsDispatchObject CreateWScriptObject() => new WshScriptObject(this);

    /// <summary>WSH pages could create Scripting.Dictionary; like the
    /// browser host, everything else stays denied.</summary>
    public override IVbsDispatchObject? CreateObject(string progId) =>
        progId is not null &&
        progId.Equals("Scripting.Dictionary", StringComparison.OrdinalIgnoreCase)
            ? new VbsDictionaryObject()
            : null;

    private sealed class WshScriptObject : IVbsDispatchObject
    {
        private readonly IVbsScriptHost _host;
        public WshScriptObject(IVbsScriptHost host) =>
            _host = host ?? throw new ArgumentNullException(nameof(host));

        public string VbsTypeName => "WScript";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("ScriptEngine", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of("VBScript"); return true; }
            if (name.Equals("ScriptEngineMajorVersion", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of(VbsBuiltins.EngineMajor); return true; }
            if (name.Equals("ScriptEngineMinorVersion", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of(VbsBuiltins.EngineMinor); return true; }
            if (name.Equals("ScriptEngineBuildVersion", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of(VbsBuiltins.EngineBuild); return true; }

            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value) => false;

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            if (name.Equals("Echo", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length == 0)
                {
                    _host.WriteLine("");
                }
                else
                {
                    var parts = new string[args.Length];
                    for (int i = 0; i < args.Length; i++)
                        parts[i] = args[i].Type == VbVarType.Null ? "" : args[i].ToStringVariant();
                    _host.WriteLine(string.Join(" ", parts));
                }
                return true;
            }

            if (name.Equals("Quit", StringComparison.OrdinalIgnoreCase))
            {
                int code = args.Length > 0 ? ToInt32Checked(args[0]) : 0;
                throw new VbsQuitException(code);
            }

            if (name.Equals("Sleep", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length > 0)
                {
                    long ms = args[0].ToLongMath();
                    if (ms < 0)
                        throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                            "Invalid procedure call or argument");
                    Thread.Sleep((int)Math.Min(ms, 10_000));
                }
                return true;
            }

            return false;
        }

        private static int ToInt32Checked(VbsVariant v)
        {
            long val = v.ToLongMath();
            if (val is < int.MinValue or > int.MaxValue)
                throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow");
            return (int)val;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }
}
