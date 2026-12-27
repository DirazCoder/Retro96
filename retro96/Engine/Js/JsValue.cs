using System;
using System.Collections.Generic;
using System.Globalization;

namespace Retro96.Engine.Js;

public enum JsType
{
    Undefined,
    Null,
    Boolean,
    Number,
    String,
    Object,
    Function
}

/// <summary>
/// A JavaScript 1999 value.  Conversions follow the era's rules:
/// numbers stringify with the classic integer/exponent split, strings
/// parse as octal when they look octal (decimal fallback for 8/9), and
/// abstract (loose) equality implements the full conversion table.
/// Objects carrying a numeric "value" property (Date, Number wrappers)
/// convert to numbers through it — valueOf semantics, so +new Date() is
/// the epoch milliseconds instead of NaN parsed off the formatted string.
///
/// REPRESENTATION: a tagged struct — 24 bytes, no heap allocation per
/// value (this used to be a class, which put every loop counter outside
/// a small-int instance cache on the GC heap). The boolean payload rides
/// in _number (1.0/0.0); strings/objects/functions ride in _payload.
///
/// Equality operators are deliberately NOT defined: with the old class,
/// == was reference equality against shared singletons (never an
/// observable identity), and a struct without operators turns every
/// accidental ==/!= into a compile error so no caller can silently
/// change meaning. Compare .Type, use StrictEquals/AbstractEquals, or
/// the IsUndefined/IsNull helpers.
/// </summary>
public readonly struct JsValue : IEquatable<JsValue>
{
    public JsType Type { get; }

    private readonly double _numberValue;
    private readonly object? _payload;

    private JsValue(JsType type, double number, object? payload)
    {
        Type = type;
        _numberValue = number;
        _payload = payload;
    }

    public static JsValue Undefined { get; } = new(JsType.Undefined, 0, null);
    public static JsValue Null      { get; } = new(JsType.Null, 0, null);
    public static JsValue True      { get; } = new(JsType.Boolean, 1, null);
    public static JsValue False     { get; } = new(JsType.Boolean, 0, null);

    public bool IsUndefined() => Type == JsType.Undefined;
    public bool IsNull() => Type == JsType.Null;

    public static JsValue From(bool v)      => v ? True : False;
    public static JsValue From(double v)   => new(JsType.Number, v, null);
    public static JsValue From(int v)      => new(JsType.Number, v, null);
    public static JsValue From(string v)   => new(JsType.String, 0, v ?? "");
    /// <summary>String value backed by a rope — the payload is flattened
    /// lazily by GetString/ToJsString (see JsConsString).</summary>
    public static JsValue From(JsConsString v) => new(JsType.String, 0, v);

    /// <summary>The 128 single-character ASCII strings, pre-built as
    /// JsValues so charAt(i) and single-character indexing never allocate
    /// (charAt on an ASCII source is the era's most common string
    /// operation after +).</summary>
    private static readonly JsValue[] AsciiChars = BuildAsciiChars();
    private static JsValue[] BuildAsciiChars()
    {
        var a = new JsValue[128];
        for (int i = 0; i < 128; i++)
            a[i] = new JsValue(JsType.String, 0, ((char)i).ToString());
        return a;
    }

    /// <summary>Single-character string value: cached for ASCII, allocated
    /// only for the non-ASCII tail.</summary>
    public static JsValue FromChar(char c) =>
        c < 128 ? AsciiChars[c] : new JsValue(JsType.String, 0, c.ToString());

    /// <summary>Character length of a String-typed payload without
    /// flattening a rope (cons nodes store it in O(1)).</summary>
    internal static int PayloadStringLength(object? payload) => payload switch
    {
        string s => s.Length,
        JsConsString cons => cons.Length,
        _ => 0,
    };

    /// <summary>String value length without flattening a rope (0 for
    /// non-Strings).</summary>
    public static int StringLength(in JsValue v) =>
        v.Type == JsType.String ? PayloadStringLength(v._payload) : 0;

    /// <summary>The raw String payload object (string or JsConsString) —
    /// for building rope nodes without a flattening round-trip.</summary>
    internal object RawStringPayload() => _payload!;

    internal static string PayloadString(object? payload) => payload switch
    {
        string s => s,
        JsConsString cons => cons.Flatten(),
        _ => "",
    };
    public static JsValue FromObject(JsObject o)    => new(JsType.Object, 0, o ?? throw new ArgumentNullException(nameof(o)));
    public static JsValue FromFunction(JsFunction f) => new(JsType.Function, 0, f ?? throw new ArgumentNullException(nameof(f)));

    public double GetNumber() =>
        Type == JsType.Number ? _numberValue
        : throw new InvalidOperationException("JsValue is not a Number");

    public string GetString() =>
        Type == JsType.String ? PayloadString(_payload)
        : throw new InvalidOperationException("JsValue is not a String");

    public bool GetBool() =>
        Type == JsType.Boolean ? _numberValue != 0.0
        : throw new InvalidOperationException("JsValue is not a Boolean");

    public JsObject GetObject() =>
        Type == JsType.Object && _payload is JsObject obj ? obj
        : throw new InvalidOperationException("JsValue is not an Object");

    public JsFunction GetFunction() =>
        Type == JsType.Function && _payload is JsFunction fn ? fn
        : throw new InvalidOperationException("JsValue is not a Function");

    /// <summary>The object behind an Object OR Function value (functions are objects).</summary>
    public JsObject GetObjectOrFunction() => Type switch
    {
        JsType.Object   => (JsObject)(_payload ?? throw new InvalidOperationException("Object value is null")),
        JsType.Function => (JsFunction)(_payload ?? throw new InvalidOperationException("Function value is null")),
        _ => throw new InvalidOperationException($"Cannot use {Type} as an object")
    };

    // ── Structural equality (payload-aware; used by Equals and any boxed
    //    comparisons). NaN compares unequal to itself here just like
    //    StrictEquals; this is NOT the JS == operator.
    // ───────────────────────────────────────────────────────────────────

    public bool Equals(JsValue other) => StrictEquals(other);
    public override bool Equals(object? obj) => obj is JsValue v && StrictEquals(v);

    public override int GetHashCode() => Type switch
    {
        JsType.Undefined or JsType.Null => (int)Type,
        JsType.Boolean => HashCode.Combine(Type, _numberValue != 0.0),
        JsType.Number  => HashCode.Combine(Type, _numberValue),
        // a rope and its flat form hash identically (equal strings must
        // hash equal wherever a JsValue is boxed into a dictionary)
        JsType.String  => HashCode.Combine(Type, PayloadString(_payload).GetHashCode()),
        _ => HashCode.Combine(Type, _payload)
    };

    // ── Conversions ─────────────────────────────────────────────────────────

    public double ToNumber() => Type switch
    {
        JsType.Undefined => double.NaN,
        JsType.Null      => 0.0,
        JsType.Boolean   => _numberValue != 0.0 ? 1.0 : 0.0,
        JsType.Number    => _numberValue,
        JsType.String    => StringToNumber(PayloadString(_payload)),
        JsType.Object or JsType.Function => ToPrimitive().ToNumber(),
        _ => double.NaN
    };

    public string ToJsString() => Type switch
    {
        JsType.Undefined => "undefined",
        JsType.Null      => "null",
        JsType.Boolean   => _numberValue != 0.0 ? "true" : "false",
        JsType.Number    => NumberToString(_numberValue),
        JsType.String    => PayloadString(_payload),
        JsType.Object or JsType.Function => ToPrimitive(preferString: true).ToJsString(),
        _ => "undefined"
    };

    public bool ToBoolean() => Type switch
    {
        JsType.Undefined or JsType.Null => false,
        JsType.Boolean  => _numberValue != 0.0,
        JsType.Number   => !(_numberValue == 0.0 || double.IsNaN(_numberValue)),
        JsType.String   => PayloadStringLength(_payload) != 0,   // rope-aware, no flatten
        JsType.Object or JsType.Function => true,
        _ => false
    };

    /// <summary>
    /// ToPrimitive: primitives stay as they are; objects go through the
    /// interpreter-registered stringifier (arrays join, dates stringify) —
    /// the STRING form, so "" + date is the formatted date while date - 1
    /// (numeric context) uses ToNumber's valueOf path.
    /// </summary>
    public JsValue ToPrimitive() => ToPrimitive(preferString: false);

    private JsValue ToPrimitive(bool preferString)
    {
        if (Type is not (JsType.Object or JsType.Function))
            return this;

        var obj = GetObjectOrFunction();
        // This engine-level shortcut is used for STRING/NUMBER hinted
        // conversions only. The no-hint Date-prefers-string rule (§11.6.1)
        // lives in the interpreter's Add, not here — a bare ToPrimitive must
        // be valueOf-first (ms for a Date, so d2 - dateObject stays numeric).
        if (obj.TryConvertToPrimitive(preferString, out var primitive))
            return primitive;
        if (JsObject.Stringifier != null)
            return JsValue.From(JsObject.Stringifier(obj));
        return JsValue.From(obj.Class.Length > 0
            ? $"[object {obj.Class}]"
            : "function() { ... }");
    }

    // ── Equality ───────────────────────────────────────────────────────────

    public bool AbstractEquals(JsValue other)
    {
        if (Type == other.Type)
            return StrictEquals(other);

        // null == undefined
        if ((Type == JsType.Null && other.Type == JsType.Undefined) ||
            (Type == JsType.Undefined && other.Type == JsType.Null))
            return true;

        // boolean on either side → number, retry
        if (Type == JsType.Boolean)
            return From(ToNumber()).AbstractEquals(other);
        if (other.Type == JsType.Boolean)
            return AbstractEquals(From(other.ToNumber()));

        // number vs string → number
        if (Type == JsType.Number && other.Type == JsType.String)
            return _numberValue == other.ToNumber();
        if (Type == JsType.String && other.Type == JsType.Number)
            return ToNumber() == other._numberValue;

        // object vs string → string form of the object
        if (IsObjectLike(Type) && other.Type == JsType.String)
            return ToPrimitive().AbstractEquals(other);
        if (Type == JsType.String && IsObjectLike(other.Type))
            return AbstractEquals(other.ToPrimitive());

        // object vs number → valueOf (date == ms works)
        if (IsObjectLike(Type) && other.Type == JsType.Number)
            return ToNumber() == other.GetNumber();
        if (Type == JsType.Number && IsObjectLike(other.Type))
            return GetNumber() == other.ToNumber();

        return false;   // two unrelated object references
    }

    private static bool IsObjectLike(JsType t) =>
        t is JsType.Object or JsType.Function;

    public bool StrictEquals(JsValue other)
    {
        if (Type != other.Type) return false;

        return Type switch
        {
            JsType.Undefined or JsType.Null => true,
            JsType.Boolean  => (_numberValue != 0.0) == (other._numberValue != 0.0),
            JsType.Number   => NumberEquals(_numberValue, other._numberValue),
            JsType.String   => string.Equals(PayloadString(_payload), PayloadString(other._payload), StringComparison.Ordinal),
            JsType.Object   => ReferenceEquals(_payload, other._payload),
            JsType.Function => ReferenceEquals(_payload, other._payload),
            _ => false
        };
    }

    private static bool NumberEquals(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b)) return false;
        return a == b;
    }

    // ── Number formatting (classic JavaScript rules) ────────────────────────

    /// <summary>
    /// ECMAScript-era number-to-string: integers print in full digits up to
    /// 1e21, above that (and below 1e-6) switch to "1e+21" style exponent
    /// form with no leading zeros in the exponent.
    /// </summary>
    public static string NumberToString(double n)
    {
        if (double.IsNaN(n))          return "NaN";
        if (double.IsPositiveInfinity(n)) return "Infinity";
        if (double.IsNegativeInfinity(n)) return "-Infinity";
        if (n == 0.0)                 return "0";   // covers -0 too

        bool neg = n < 0;
        double a = Math.Abs(n);

        // §9.8.1: print the SHORTEST decimal digits that round-trip —
        // ToString(123456789012345664) is "123456789012345660", not the
        // exact double digits. "R" on .NET Core is shortest round-trip.
        string s = a.ToString("R", CultureInfo.InvariantCulture);
        if (!s.Contains('E'))
            return neg ? "-" + s : s;

        // "1.05E+21" → digits "105", leading-digit exponent E=21
        int e = s.IndexOf('E');
        string mantissa = s[..e];
        string expRaw   = s[(e + 1)..];
        bool expNeg = expRaw.StartsWith('-');
        string expDigits = expRaw.TrimStart('-', '+').TrimStart('0');
        if (expDigits.Length == 0) expDigits = "0";

        string digits = mantissa.Replace(".", "");
        int k = digits.Length;                       // significant digits
        int bigE = (expNeg ? -1 : 1) * int.Parse(expDigits, CultureInfo.InvariantCulture);
        int pointPos = bigE + 1;                     // decimal-point position (§9.8.1)

        // §9.8.1: decimal forms when the decimal point sits within (−6, 21]
        if (k <= pointPos && pointPos <= 21)
        {
            string dec = digits + new string('0', pointPos - k);
            return neg ? "-" + dec : dec;
        }
        if (0 < pointPos && pointPos <= 21)
        {
            string dec = digits[..pointPos] + "." + digits[pointPos..];
            return neg ? "-" + dec : dec;
        }
        if (-6 < pointPos && pointPos <= 0)
        {
            string dec = "0." + new string('0', -pointPos) + digits;
            return neg ? "-" + dec : dec;
        }

        // Exponential form: d[.ddd]e±X with the exponent (n−1)
        string exp = "e" + (pointPos - 1 >= 0 ? "+" : "-") + Math.Abs(pointPos - 1).ToString(CultureInfo.InvariantCulture);
        string sci = k == 1 ? digits + exp : digits[..1] + "." + digits[1..] + exp;
        return neg ? "-" + sci : sci;
    }

    /// <summary>
    /// String-to-number per JS 1.1: whitespace-trimmed, hex with 0x, octal
    /// for 0-prefixed all-digit strings (falling back to decimal when the
    /// digits contain 8 or 9), "Infinity" accepted, otherwise NaN.
    /// </summary>
    public static double StringToNumber(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0.0;
        string t = s.Trim().Trim('\uFEFF');   // §7.2: the BOM is whitespace
        if (t.Length == 0) return 0.0;

        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("0X", StringComparison.OrdinalIgnoreCase))
        {
            string hex = t[2..];
            if (hex.Length == 0) return double.NaN;
            // §9.3.1: derive the exact mathematical value, then round once
            if (hex.Length <= 15)
            {
                long val = 0;
                foreach (char c in hex)
                {
                    int d = c switch
                    {
                        >= '0' and <= '9' => c - '0',
                        >= 'a' and <= 'f' => c - 'a' + 10,
                        >= 'A' and <= 'F' => c - 'A' + 10,
                        _ => -1
                    };
                    if (d < 0) return double.NaN;
                    val = val * 16 + d;
                }
                return val;
            }
            var bi = System.Numerics.BigInteger.Zero;
            foreach (char c in hex)
            {
                int d = c switch
                {
                    >= '0' and <= '9' => c - '0',
                    >= 'a' and <= 'f' => c - 'a' + 10,
                    >= 'A' and <= 'F' => c - 'A' + 10,
                    _ => -1
                };
                if (d < 0) return double.NaN;
                bi = bi * 16 + d;
            }
            return (double)bi;   // round-to-nearest; > DBL_MAX saturates to ∞
        }

        if (t == "Infinity" || t == "+Infinity") return double.PositiveInfinity;
        if (t == "-Infinity") return double.NegativeInfinity;

        // §9.3.1: the ENTIRE trimmed string must be a StrDecimalLiteral —
        // trailing junk ("1234\0") is NaN, not a parsed prefix
        if (!IsStrDecimalLiteral(t)) return double.NaN;

        // §9.3.1: leading-zero digit runs are DECIMAL here (Math.abs('077')
        // is 77 — octal parsing belongs to parseInt and to the lexer's
        // integer-literal grammar, not ToNumber).
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
            return num;

        return double.NaN;
    }

    /// <summary>§9.3.1 StrDecimalLiteral shape: optional sign, digits with
    /// optional fraction and exponent (".5" allowed, bare "." not).
    /// Whitespace was already trimmed.</summary>
    private static bool IsStrDecimalLiteral(string t)
    {
        int i = 0;
        if (i < t.Length && (t[i] == '+' || t[i] == '-')) i++;
        int digits = 0;
        while (i < t.Length && t[i] >= '0' && t[i] <= '9') { i++; digits++; }
        if (i < t.Length && t[i] == '.') { i++; while (i < t.Length && t[i] >= '0' && t[i] <= '9') { i++; digits++; } }
        if (digits == 0) return false;
        if (i < t.Length && (t[i] == 'e' || t[i] == 'E'))
        {
            i++;
            if (i < t.Length && (t[i] == '+' || t[i] == '-')) i++;
            int expDigits = 0;
            while (i < t.Length && t[i] >= '0' && t[i] <= '9') { i++; expDigits++; }
            if (expDigits == 0) return false;
        }
        return i == t.Length;
    }

    private static bool AllDigits(string s)
    {
        foreach (char c in s)
            if (!char.IsDigit(c)) return false;
        return true;
    }
}

/// <summary>
/// A JavaScript object.  Get/Set are virtual so the DOM bindings can
/// subclass this and route property access to a live DomElement
/// (document.images[0].src = "..." must hit the real element and
/// invalidate layout — the single most common script of 1996 pages).
/// </summary>
public class JsObject
{
    /// <summary>ECMA-262 property attributes (§8.6.1). Only populated for
    /// properties whose attributes differ from the plain-object default
    /// (writable, enumerable, deletable) — i.e. builtins.</summary>
    [System.Flags]
    internal enum PropAttr : byte
    {
        None = 0,
        ReadOnly = 1,
        DontEnum = 2,
        DontDelete = 4,
        Builtin = ReadOnly | DontEnum | DontDelete   // §15 prelude default for builtins
    }

    internal System.Collections.Generic.Dictionary<string, PropAttr>? Attrs;

    /// <summary>True once ANY property of this object carries the ReadOnly
    /// attribute — maintained by the attribute write sites so the array and
    /// property fast paths can bail with a single field check instead of a
    /// dictionary probe. Never cleared: attrs are only ever added, never
    /// removed, so once read-only always read-only.</summary>
    internal bool HasReadOnlyAttr;

    internal bool HasAttr(string name, PropAttr attr) =>
        Attrs != null && Attrs.TryGetValue(name, out var a) && (a & attr) != 0;

    /// <summary>Marks the object's current own properties with the given
    /// attribute set (see <see cref="PropAttr.Builtin"/> for the §15
    /// built-in defaults).</summary>
    internal void FreezeBuiltins() =>
        MarkAll(PropAttr.Builtin);

    /// <summary>Marks the object's current own properties with the given
    /// attribute set.</summary>
    internal void MarkAll(PropAttr attrs)
    {
        Attrs ??= new System.Collections.Generic.Dictionary<string, PropAttr>();
        foreach (var key in Properties.Keys)
            Attrs[key] = attrs;
        if ((attrs & PropAttr.ReadOnly) != 0)
            HasReadOnlyAttr = true;
    }

    /// <summary>
    /// Internal class tag ("Array", "Date", "Error", "" for plain) used by
    /// stringification and type checks.
    /// </summary>
    public string Class { get; set; } = "";

    public Dictionary<string, JsValue> Properties { get; } = new(StringComparer.Ordinal);
    public JsObject? Prototype { get; set; }
    internal Func<JsObject, bool, JsValue>? PrimitiveConverter { get; set; }

    // ── fast element storage (array objects) ─────────────────────────────
    // Array-class objects keep dense indices 0..cap-1 in struct slots
    // instead of the string-keyed dictionary — the era's hottest
    // property pattern (image/form loops touch arr[i] millions of
    // times). Indices beyond the dense window live in the dictionary
    // (sparse fallback); the dictionary remains the source of truth for
    // "length" and non-index properties. Enabled lazily per object on
    // the first indexed write; reads consult both stores.
    internal JsValue[]? FastElements;
    internal bool[]? FastElementPresent;
    /// <summary>Cached array length in sync with the dictionary's
    /// "length" property when this object uses element storage (-1 =
    /// not cached; read the property).</summary>
    internal int FastLength = -1;

    // Any index below InitialDenseCap is stored densely. Past it the window
    // only grows for writes near its end, so a lone a[1000000] stays sparse.
    private const int InitialDenseCap = 4096;
    internal const int DenseWindowLimit = 1 << 20;

    /// <summary>Canonical array-index name (digits, no leading zero,
    /// &lt; uint.MaxValue). Fast manual parse — no TryFormat allocations.</summary>
    internal static bool IsElementIndex(string name, out uint index)
    {
        int len = name.Length;
        if (len == 0 || len > 10) { index = 0; return false; }
        char c0 = name[0];
        if (c0 < '0' || c0 > '9') { index = 0; return false; }
        if (len > 1 && c0 == '0') { index = 0; return false; }   // canonical only
        uint v = 0;
        for (int i = 0; i < len; i++)
        {
            uint d = (uint)(name[i] - '0');
            if (d > 9) { index = 0; return false; }
            // reject anything that would overflow uint (the 10-digit
            // "5000000000" class of names is a plain property, not an
            // array index — silent wrap-around corrupted lengths)
            if (v > (uint.MaxValue - d) / 10) { index = 0; return false; }
            v = v * 10 + d;
        }
        if (v >= uint.MaxValue) { index = 0; return false; }
        index = v;
        return true;
    }

    /// <summary>Cached canonical index strings for the dense window.</summary>
    private static readonly string[] IndexStrings = BuildIndexStrings();
    private static string[] BuildIndexStrings()
    {
        var a = new string[1024];
        for (int i = 0; i < a.Length; i++)
            a[i] = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return a;
    }

    internal static string IndexString(uint index) =>
        index < (uint)IndexStrings.Length ? IndexStrings[index]
            : index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void EnsureFastElements(uint forIndex)
    {
        if (FastElements != null) return;
        double length = ReadArrayLength();
        // Sized from the declared length so filling `new Array(n)` never
        // resizes mid-loop, which would knock the JIT off its fast path.
        int cap = (int)Math.Min(length, DenseWindowLimit);
        cap = Math.Max(cap, 8);
        if (forIndex < (uint)cap) cap = Math.Max(cap, (int)forIndex + 1);
        FastElements = new JsValue[cap];
        FastElementPresent = new bool[cap];
        FastLength = length >= 0 && length <= 1_000_000_000 ? (int)length : -1;
        MigrateSparseElements();
    }

    // An index must never live in both stores below FastElements.Length, or
    // deleting the dense slot would bring back the stale dictionary value.
    private void MigrateSparseElements()
    {
        var elements = FastElements!;
        var present = FastElementPresent!;
        List<uint>? migrate = null;
        foreach (var k in Properties.Keys)
        {
            if (IsElementIndex(k, out uint idx) && idx < (uint)elements.Length)
                (migrate ??= new List<uint>()).Add(idx);
        }
        if (migrate != null)
        {
            foreach (uint idx in migrate)
            {
                if (Properties.TryGetValue(IndexString(idx), out var v))
                {
                    elements[idx] = v;
                    present[idx] = true;
                    Properties.Remove(IndexString(idx));
                }
            }
        }
    }

    private double ReadArrayLength()
    {
        if (FastLength >= 0) return FastLength;
        // full uint length range — sparse arrays near uint.MaxValue are
        // legal (their indices stay in the sparse dictionary store)
        if (Properties.TryGetValue("length", out var l) && l.Type == JsType.Number)
        {
            double d = l.GetNumber();
            if (d >= 0 && d <= uint.MaxValue && d == Math.Truncate(d)) return d;
        }
        return 0;
    }

    /// <summary>Write through the fast element path (array objects):
    /// dense slot inside the window, dictionary slot beyond it.</summary>
    internal void SetElement(uint index, JsValue value)
    {
        var fe = FastElements;
        if (fe is null)
        {
            if (index >= InitialDenseCap)
            {
                Properties[IndexString(index)] = value;   // sparse fallback
                BumpLengthFor(index);
                return;
            }
            EnsureFastElements(index);
            fe = FastElements!;
        }
        if (index < (uint)fe.Length)
        {
            fe[index] = value;
            FastElementPresent![index] = true;
        }
        else if (index < InitialDenseCap ||
                 (index < DenseWindowLimit && index < (uint)(fe.Length * 2 + 8)))
        {
            int newCap = Math.Max((int)index + 1, Math.Min(fe.Length * 2, DenseWindowLimit));
            Array.Resize(ref FastElements, newCap);
            Array.Resize(ref FastElementPresent, newCap);
            MigrateSparseElements();
            FastElements[index] = value;
            FastElementPresent[index] = true;
        }
        else
        {
            Properties[IndexString(index)] = value;   // sparse fallback
        }
        BumpLengthFor(index);
    }

    private void BumpLengthFor(uint index)
    {
        double length = FastLength >= 0 ? FastLength : ReadArrayLength();
        if (index >= length)
        {
            uint newLen = index + 1;
            Properties["length"] = JsValue.From((double)newLen);
            FastLength = newLen <= 1_000_000_000 ? (int)newLen : -1;
        }
    }

    /// <summary>True when this object owns a value at a numeric index
    /// through EITHER storage.</summary>
    internal bool TryGetElement(uint index, out JsValue value)
    {
        var fe = FastElements;
        if (fe != null && index < (uint)fe.Length && FastElementPresent![index])
        {
            value = fe[index];
            return true;
        }
        // sparse dictionary fallback (or the index was never migrated)
        if (Properties.TryGetValue(IndexString(index), out value))
            return true;
        value = JsValue.Undefined;
        return false;
    }

    /// <summary>Element read for the VM's numeric fast path: dense slot,
    /// sparse dictionary entry, then the prototype chain.</summary>
    internal JsValue GetElementOrDefault(uint index)
    {
        if (TryGetElement(index, out var v)) return v;
        if (Prototype != null) return Prototype.Get(IndexString(index));
        return JsValue.Undefined;
    }

    /// <summary>Ascending present element indices &lt; len across both
    /// stores (array algorithms enumerate EXISTING elements so
    /// billion-length holey arrays never materialize).</summary>
    internal List<long> OwnElementIndices(long len)
    {
        var indices = new List<long>();
        var fe = FastElements;
        if (fe != null)
        {
            int limit = (int)Math.Min((uint)fe.Length, len);
            for (int i = 0; i < limit; i++)
                if (FastElementPresent![i]) indices.Add(i);
        }
        foreach (var k in Properties.Keys)
        {
            if (IsElementIndex(k, out uint idx) && idx < (uint)len)
            {
                if (fe == null || idx >= (uint)fe.Length)
                    indices.Add(idx);
                else if (!FastElementPresent![idx])
                    indices.Add(idx);   // sparse copy stored in the dictionary
            }
        }
        indices.Sort();
        return indices;
    }

    /// <summary>Unconditional write used by the engine for its own bookkeeping.</summary>
    internal void SetWritable(string name, JsValue value) => Properties[name] = value;

    /// <summary>
    /// Hook the interpreter installs so arrays join and dates stringify
    /// correctly wherever a JsValue must become a string ("" + [1,2]).
    /// </summary>
    public static Func<JsObject, string>? Stringifier { get; set; }

    internal bool TryConvertToPrimitive(bool preferString, out JsValue primitive)
    {
        for (JsObject? current = this; current != null; current = current.Prototype)
        {
            if (current.PrimitiveConverter is { } converter)
            {
                primitive = converter(this, preferString);
                return true;
            }
        }

        primitive = JsValue.Undefined;
        return false;
    }

    /// <summary>
    /// String coercion for object values.  Objects use the interpreter's
    /// registered stringifier when present (arrays join, dates format),
    /// otherwise the classic `[object Type]` fallback used by JS engines.
    /// </summary>
    public virtual string ToJsString()
    {
        if (Stringifier != null)
            return Stringifier(this);

        if (!string.IsNullOrEmpty(Class))
            return $"[object {Class}]";

        return "[object Object]";
    }

    public virtual JsValue Get(string name)
    {
        if (Class == "Array" && IsElementIndex(name, out uint idx))
        {
            var fe = FastElements;
            if (fe != null && idx < (uint)fe.Length && FastElementPresent![idx])
                return fe[idx];
            // sparse dictionary entry or a hole → dictionary, then prototype
            if (Properties.TryGetValue(name, out var dense))
                return dense;
            if (Prototype != null)
                return Prototype.Get(name);
            return JsValue.Undefined;
        }
        if (Properties.TryGetValue(name, out var value))
            return value;
        if (Prototype != null)
            return Prototype.Get(name);
        return JsValue.Undefined;
    }

    public virtual void Set(string name, JsValue value)
    {
        // §8.6.2.2: a plain assignment to a ReadOnly property changes nothing
        if (Attrs != null && Attrs.TryGetValue(name, out var attr) && (attr & PropAttr.ReadOnly) != 0)
            return;
        if (Class == "Array")
        {
            if (name == "length")
            {
                double newLength = value.ToNumber();
                if (double.IsNaN(newLength) || double.IsInfinity(newLength) ||
                    newLength < 0 || newLength > uint.MaxValue ||
                    newLength != Math.Truncate(newLength))
                    throw new JsRangeErrorException("invalid array length");

                uint length = (uint)newLength;
                double current = FastLength >= 0 ? FastLength : 0;
                if (FastLength < 0 &&
                    Properties.TryGetValue("length", out var currentLength) &&
                    currentLength.Type == JsType.Number)
                    current = currentLength.GetNumber();
                if (length < current)
                {
                    // shrink: remove elements at or beyond the new length
                    var fe = FastElements;
                    if (fe != null)
                    {
                        int limit = (int)Math.Min((uint)fe.Length, length);
                        for (int i = limit; i < fe.Length; i++)
                        {
                            FastElementPresent![i] = false;
                            fe[i] = JsValue.Undefined;
                        }
                    }
                    foreach (string key in Properties.Keys.ToArray())
                        if (IsArrayIndex(key) && uint.Parse(key, CultureInfo.InvariantCulture) >= length)
                            Properties.Remove(key);
                }
                Properties[name] = JsValue.From((double)length);
                FastLength = length <= 1_000_000_000 ? (int)length : -1;
                return;
            }

            if (IsElementIndex(name, out uint elemIndex))
            {
                SetElement(elemIndex, value);
                return;
            }
        }
        Properties[name] = value;
    }

    private static bool IsArrayIndex(string name) =>
        uint.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out uint index) &&
        index < uint.MaxValue &&
        index.ToString(CultureInfo.InvariantCulture) == name;

    public virtual bool Has(string name)
    {
        if (Class == "Array" && IsElementIndex(name, out uint idx))
        {
            var fe = FastElements;
            if (fe != null && idx < (uint)fe.Length && FastElementPresent![idx])
                return true;
            if (Properties.ContainsKey(name))
                return true;
            if (Prototype != null)
                return Prototype.Has(name);
            return false;
        }
        if (Properties.ContainsKey(name))
            return true;
        if (Prototype != null)
            return Prototype.Has(name);
        return false;
    }

    public virtual bool HasOwn(string name)
    {
        if (Class == "Array" && IsElementIndex(name, out uint idx))
        {
            var fe = FastElements;
            if (fe != null && idx < (uint)fe.Length && FastElementPresent![idx])
                return true;
            return Properties.ContainsKey(name);
        }
        return Properties.ContainsKey(name);
    }

    /// <summary>Delete honouring the DontDelete attribute (§8.6.2.5).</summary>
    public virtual bool Delete(string name)
    {
        if (HasAttr(name, PropAttr.DontDelete)) return false;
        if (Class == "Array" && IsElementIndex(name, out uint idx))
        {
            var fe = FastElements;
            if (fe != null && idx < (uint)fe.Length && FastElementPresent![idx])
            {
                FastElementPresent[idx] = false;
                fe[idx] = JsValue.Undefined;
                return true;
            }
            return Properties.Remove(name);
        }
        return Properties.Remove(name);
    }

    /// <summary>
    /// Snapshot of the own enumerable keys — for-in bodies may DELETE
    /// properties while iterating, which threw InvalidOperationException
    /// when this was a live Dictionary view.
    /// </summary>
    public IEnumerable<string> OwnEnumerableKeys()
    {
        if (Class == "Array" && FastElements != null)
        {
            // ascending present element indices, then non-index keys
            var names = new List<string>();
            var fe = FastElements;
            for (int i = 0; i < fe.Length; i++)
                if (FastElementPresent![i]) names.Add(IndexString((uint)i));
            foreach (var k in Properties.Keys)
            {
                if (k == "length") continue;
                if (IsElementIndex(k, out uint idx))
                {
                    // sparse dictionary entries beyond the dense window
                    if (idx < (uint)fe.Length) continue;   // superseded by the dense scan
                    names.Add(k);
                }
                else if (Attrs == null || !HasAttr(k, PropAttr.DontEnum))
                {
                    names.Add(k);
                }
            }
            if (Attrs != null)
                return names.Where(k => !HasAttr(k, PropAttr.DontEnum) || !IsElementIndex(k, out _)).ToArray();
            return names.ToArray();
        }
        if (Attrs == null) return Properties.Keys.ToArray();
        return Properties.Keys.Where(k => !HasAttr(k, PropAttr.DontEnum)).ToArray();
    }
}

/// <summary>A JavaScript function — either native C# or interpreted AST.</summary>
public class JsFunction : JsObject
{
    public string? Name { get; }
    public IReadOnlyList<string> Params { get; }
    public FunctionExpr? Body { get; }
    public Func<JsValue, JsValue[], JsValue>? Native { get; }
    public JsScope ClosureScope { get; }

    /// <summary>Original source text (§15.3.4.2) — null for builtins.</summary>
    public string? SourceText { get; }

    // ── zero-array fast-call template (see JsInterpreter.FastCallN) ─────
    internal JsInterpreter.FastScopeTemplate? _fastScopeTemplate;
    internal bool _fastScopeTried;

    /// <summary>Stable identity tag for native builtins the JIT recognises
    /// (the Math.sin/cos/sqrt/abs/floor family — values match JsJit.
    /// MathPropId). A user function or a replaced builtin never carries a
    /// matching tag, so an inline can only ever replace the genuine
    /// builtin. Null for everything else.</summary>
    internal object? NativeTag;

    /// <summary>Eligibility check + template, computed once per function:
    /// null keeps the generic CallScriptFunction path. Eligible = a
    /// compiled body that never aliases its activation scope (no closures
    /// — MakeFunc/FuncDecl, no arguments object, no with, no direct eval —
    /// UsesArgumentsObject covers the last two conservatively).</summary>
    internal JsInterpreter.FastScopeTemplate? EnsureFastScopeTemplate(JsInterpreter interp)
    {
        if (_fastScopeTried) return _fastScopeTemplate;
        _fastScopeTried = true;
        if (Body is null) return null;
        if (JsInterpreter.UsesArgumentsObject(Body)) return null;
        var plan = JsInterpreter.GetHoistPlan(Body);
        foreach (var item in plan.Items)
            if (item is not string) return null;   // nested function declarations
        var code = interp.GetCompiledFunctionCode(Body);
        if (code is null) return null;
        var buf = code.Code;
        int p = 0;
        while (p < buf.Length)
        {
            var op = (JsOp)buf[p];
            if (op is JsOp.MakeFunc or JsOp.FuncDecl or JsOp.WithEnter) return null;
            p += 1 + JsBytecode.OperandSize(op);
        }
        _fastScopeTemplate = new JsInterpreter.FastScopeTemplate(interp, this, code);
        return _fastScopeTemplate;
    }

    /// <summary>
    /// Some legacy host callables are themselves callable collection objects.
    /// Old IE treated document.all(...) / element.all(...) as invoking the
    /// collection object, rather than using the containing object/global as
    /// the JavaScript <c>this</c> value. The interpreter opts into that host
    /// behaviour only for such functions so ordinary object methods keep the
    /// normal JavaScript receiver rules.
    /// </summary>
    public bool UseFunctionObjectAsThis { get; }

    public JsFunction(Func<JsValue, JsValue[], JsValue> native, JsScope closureScope,
                      string? name = null, bool useFunctionObjectAsThis = false,
                      int? length = null)
    {
        Native = native ?? throw new ArgumentNullException(nameof(native));
        ClosureScope = closureScope ?? throw new ArgumentNullException(nameof(closureScope));
        Prototype = JsInterpreter.FunctionPrototype;
        Params = Array.Empty<string>();
        Body = null;
        Name = name;
        UseFunctionObjectAsThis = useFunctionObjectAsThis;
        SourceText = null;
        Class = "Function";
        Set("length", JsValue.From(length ?? Params.Count));
        if (name != null) Set("name", JsValue.From(name));
        MarkInstancePropsDontEnum();
    }

    public JsFunction(FunctionExpr body, IReadOnlyList<string> @params, JsScope closureScope, string? name = null)
    {
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Params = @params ?? throw new ArgumentNullException(nameof(@params));
        ClosureScope = closureScope ?? throw new ArgumentNullException(nameof(closureScope));
        Prototype = JsInterpreter.FunctionPrototype;
        Native = null;
        Name = name ?? body.Id?.Name;
        SourceText = body.SourceText;
        Class = "Function";
        Set("length", JsValue.From(Params.Count));
        Set("name", JsValue.From(Name ?? ""));
        var instancePrototype = new JsObject
        {
            Class = "Object",
            Prototype = JsInterpreter.ObjectPrototype
        };
        instancePrototype.Set("constructor", JsValue.FromFunction(this));
        // §13.1.2/§15.2.3.1: constructor on the auto-created prototype is
        // DontEnum — for-in over instances must not see it
        instancePrototype.Attrs ??= new System.Collections.Generic.Dictionary<string, PropAttr>();
        instancePrototype.Attrs["constructor"] = PropAttr.DontEnum | PropAttr.DontDelete;
        Set("prototype", JsValue.FromObject(instancePrototype));
        MarkInstancePropsDontEnum();
    }

    /// <summary>length/name/prototype properties are DontEnum (§13/§15.3.5);
    /// length is additionally ReadOnly+DontDelete (§15.3.5.1) — assigning
    /// fn.length = 0 changes nothing.</summary>
    private void MarkInstancePropsDontEnum()
    {
        Attrs ??= new System.Collections.Generic.Dictionary<string, PropAttr>();
        Attrs["length"] = PropAttr.Builtin;
        Attrs["name"] = PropAttr.DontEnum;
        Attrs["prototype"] = PropAttr.DontEnum;
        HasReadOnlyAttr = true;   // length is ReadOnly (§15.3.5.1)
    }
}