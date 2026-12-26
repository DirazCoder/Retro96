using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Retro96.Engine.Vbs;

/// <summary>
/// Shared runtime state handed to every builtin: the host (output, dialogs,
/// object creation), the RNG (Rnd/Randomize), the Err object, the last Rnd
/// value (Rnd(0) repeats it), and — for the VBScript 5.0 builtins that call
/// back into the runtime — the owning interpreter and the frame active at
/// the call site (Eval/Execute run in the caller's scope; GetRef needs the
/// procedure table).
/// </summary>
public sealed class VbsRuntimeContext
{
    public IVbsScriptHost Host { get; }
    public Random Random { get; set; }
    public VbsErrObject Err { get; }
    internal double LastRnd;

    /// <summary>The interpreter invoking the builtin (set by the interpreter;
    /// builtins are never called without one).</summary>
    internal VbsInterpreter? Interpreter { get; set; }

    /// <summary>The frame active at the builtin call site — the caller scope
    /// of Eval/Execute. Maintained by the interpreter.</summary>
    internal VbsFrame? CallerFrame { get; set; }

    /// <summary>Cached Debug object (Write buffering is per-session).</summary>
    internal VbsDebugObject? Debug { get; set; }

    public VbsRuntimeContext(IVbsScriptHost host, Random random, VbsErrObject err)
    {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        Random = random ?? throw new ArgumentNullException(nameof(random));
        Err = err ?? throw new ArgumentNullException(nameof(err));
    }
}

public delegate VbsVariant VbsBuiltinFunction(VbsRuntimeContext ctx, VbsVariant[] args);

/// <summary>
/// The VBScript 5.0 intrinsic library: conversions, string functions, math,
/// dates, type information, the host-routed MsgBox/InputBox/CreateObject/
/// GetObject — plus the 5.0 additions (Array, Filter, RGB, Eval, Execute,
/// ExecuteGlobal, GetRef, Escape/Unescape, ScriptEngine*, Debug) and the
/// vb* named constants.
///
/// The tables are case-insensitive (VBScript identifiers are), and the
/// interpreter checks procedure locals/globals BEFORE the builtin table for
/// bare-name reads, so user variables may shadow builtins.
/// </summary>
public static class VbsBuiltins
{
    // Engine version reported by ScriptEngine*/WScript probes.
    // Build 6325: a plausible IE5.0-era VBScript 5.0 build number (IE5.0 in
    // 1999 shipped v5.0; Windows 2000's later 5.1 reported build 5010).
    public const int EngineMajor = 5;
    public const int EngineMinor = 0;
    public const int EngineBuild = 6325;

    public static readonly Dictionary<string, VbsVariant> Constants =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Script locale for GetLocale/SetLocale and locale-aware
    /// string conversion (FormatNumber etc.). Starts invariant; SetLocale
    /// (LCID or name) swaps it. ThreadStatic: sessions must not share it.</summary>
    [ThreadStatic]
    private static System.Globalization.CultureInfo? _localeField;
    private static System.Globalization.CultureInfo _locale =>
        _localeField ??= System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>Current script locale — used by the Variant string
    /// conversion paths (FormatNumber, month/day names).</summary>
    public static System.Globalization.CultureInfo Locale => _locale;

    /// <summary>Adopts the user's Windows locale, as IE did. The engine alone
    /// stays invariant so its results don't depend on the machine.</summary>
    public static void UseSystemLocale()
    {
        var system = System.Globalization.CultureInfo.CurrentCulture;
        // Custom cultures have no real LCID (same range SetLocale rejects).
        _localeField = system.LCID is >= 0x1000 and <= 0x2FFF
            ? System.Globalization.CultureInfo.GetCultureInfo("en-US")
            : system;
    }

    public static readonly Dictionary<string, VbsBuiltinFunction> Table =
        new(StringComparer.OrdinalIgnoreCase);

    static VbsBuiltins()
    {
        RegisterConstants();
        RegisterConversions();
        RegisterStrings();
        RegisterMath();
        RegisterDates();
        RegisterTypeInformation();
        RegisterHostFunctions();
        RegisterVbs50Functions();
    }

    // ── Argument helpers ───────────────────────────────────────────────────

    private static VbsVariant Need1(VbsVariant[] a)
    {
        if (a.Length < 1)
            throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
                "Invalid procedure call or argument");
        return a[0];
    }

    private static VbsRuntimeException Err5() =>
        new(VbsErrorNumbers.InvalidProcedureCall, "Invalid procedure call or argument");

    private static VbsRuntimeException Err13() =>
        new(VbsErrorNumbers.TypeMismatch, "Type mismatch");

    /// <summary>String form; Empty renders as "" (Null is handled by callers).</summary>
    private static string S(VbsVariant v) =>
        v.Type == VbVarType.Empty ? "" : v.ToStringVariant();

    /// <summary>Optional numeric argument, or the default when absent/Empty.</summary>
    private static long L(VbsVariant[] a, int i, long def) =>
        i < a.Length && a[i].Type != VbVarType.Empty ? a[i].ToLongMath() : def;

    /// <summary>TriState argument (-1 True / 0 False / -2 vbUseDefault → default).</summary>
    private static bool Tri(VbsVariant[] a, int i, bool def)
    {
        if (i >= a.Length || a[i].Type == VbVarType.Empty) return def;
        return a[i].ToLongMath() switch { -1 => true, 0 => false, _ => def };
    }

    /// <summary>vbBinaryCompare / vbTextCompare argument → StringComparison.</summary>
    private static StringComparison Cmp(VbsVariant[] a, int i)
    {
        if (i >= a.Length || a[i].Type == VbVarType.Empty)
            return StringComparison.Ordinal;
        long mode = a[i].ToLongMath();
        return mode switch
        {
            0 => StringComparison.Ordinal,
            1 => StringComparison.OrdinalIgnoreCase,
            _ => throw Err5()
        };
    }

    // ── Constants ───────────────────────────────────────────────────────────

    private static void RegisterConstants()
    {
        void C(string n, short v) => Constants[n] = VbsVariant.Of(v);
        void CL(string n, int v) => Constants[n] = VbsVariant.Of(v);
        void CS(string n, string v) => Constants[n] = VbsVariant.Of(v);

        // Control characters
        CS("vbCr", "\r"); CS("vbLf", "\n"); CS("vbCrLf", "\r\n"); CS("vbNewLine", "\r\n");
        CS("vbTab", "\t"); CS("vbFormFeed", "\f"); CS("vbVerticalTab", "\v");
        CS("vbNullChar", "\0"); CS("vbNullString", "");

        // Compare modes
        C("vbBinaryCompare", 0); C("vbTextCompare", 1);

        // Days of week
        C("vbUseSystemDayOfWeek", 0);
        C("vbSunday", 1); C("vbMonday", 2); C("vbTuesday", 3); C("vbWednesday", 4);
        C("vbThursday", 5); C("vbFriday", 6); C("vbSaturday", 7);

        // First week of year
        C("vbUseSystem", 0); C("vbFirstJan1", 1);
        C("vbFirstFourDays", 2); C("vbFirstFullWeek", 3);

        // MsgBox buttons & options
        C("vbOKOnly", 0); C("vbOKCancel", 1); C("vbAbortRetryIgnore", 2);
        C("vbYesNoCancel", 3); C("vbYesNo", 4); C("vbRetryCancel", 5);
        C("vbCritical", 16); C("vbQuestion", 32); C("vbExclamation", 48); C("vbInformation", 64);
        C("vbDefaultButton1", 0); C("vbDefaultButton2", 256);
        C("vbDefaultButton3", 512); C("vbDefaultButton4", 768);
        C("vbApplicationModal", 0); C("vbSystemModal", 4096);
        CL("vbMsgBoxHelpButton", 16384);
        CL("vbMsgBoxRight", 524288);
        CL("vbMsgBoxRtlReading", 1048576);

        // MsgBox results
        C("vbOK", 1); C("vbCancel", 2); C("vbAbort", 3); C("vbRetry", 4);
        C("vbIgnore", 5); C("vbYes", 6); C("vbNo", 7);

        // VarType codes
        C("vbEmpty", 0); C("vbNull", 1); C("vbInteger", 2); C("vbLong", 3);
        C("vbSingle", 4); C("vbDouble", 5); C("vbCurrency", 6); C("vbDate", 7);
        C("vbString", 8); C("vbObject", 9); C("vbError", 10); C("vbBoolean", 11);
        C("vbVariant", 12); C("vbDataObject", 13); C("vbDecimal", 14);
        C("vbArray", 8192); C("vbByte", 17);

        // FormatDateTime named formats
        C("vbGeneralDate", 0); C("vbLongDate", 1); C("vbShortDate", 2);
        C("vbLongTime", 3); C("vbShortTime", 4);

        // File attributes
        C("vbNormal", 0); C("vbReadOnly", 1); C("vbHidden", 2); C("vbSystem", 4);
        C("vbVolume", 8); C("vbDirectory", 16); C("vbArchive", 32);

        // CallByName call types
        C("vbMethod", 1); C("vbGet", 2); C("vbLet", 4); C("vbSet", 8);

        // TriState
        C("vbUseDefault", -2); C("vbTrue", -1); C("vbFalse", 0);

        // Colour constants (RGB of the eight basic colours + black/white)
        CL("vbBlack", 0x000000); CL("vbRed", 0xFF); CL("vbGreen", 0xFF00);
        CL("vbYellow", 0xFFFF); CL("vbBlue", 0xFF0000);
        CL("vbMagenta", 0xFF00FF); CL("vbCyan", 0xFFFF00);
        CL("vbWhite", 0xFFFFFF);

        // Base for user-defined Err.Raise numbers (&H80040000)
        Constants["vbObjectError"] = VbsVariant.Of(unchecked((int)0x80040000));
    }

    // ── Conversions ─────────────────────────────────────────────────────────

    private static void RegisterConversions()
    {
        Table["CBool"] = (ctx, a) => VbsVariant.Of(Need1(a).ToBoolVariant());
        Table["CByte"] = (ctx, a) => Need1(a).ToByteVariant();
        Table["CCur"] = (ctx, a) => Need1(a).ToCurrencyVariant();
        Table["CDate"] = (ctx, a) => Need1(a).ToDateVariant();
        Table["CDbl"] = (ctx, a) => Need1(a).ToDoubleVariant();
        Table["CInt"] = (ctx, a) => Need1(a).ToIntVariant();
        Table["CLng"] = (ctx, a) => Need1(a).ToLongVariant();
        Table["CSng"] = (ctx, a) => Need1(a).ToSingleVariant();
        Table["CStr"] = (ctx, a) => VbsVariant.Of(Need1(a).ToStringVariant());

        Table["Hex"] = (ctx, a) => VbsVariant.Of(ToRadixString(Need1(a), 16));
        Table["Oct"] = (ctx, a) => VbsVariant.Of(ToRadixString(Need1(a), 8));

        Table["Asc"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            if (s.Length == 0) throw Err5();
            return VbsVariant.Of((short)s[0]);
        };

        // ── Byte variants (1.0): operate on BYTE counts, not characters.
        // VBScript strings were ANSI-era byte sequences here; the engine
        // stores them as UTF-16, so B-variants measure UTF-8 bytes — the
        // closest faithful behaviour for era pages (ASCII inputs agree).
        static int Utf8Len(string s) => System.Text.Encoding.UTF8.GetByteCount(s);

        Table["AscB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            if (s.Length == 0) throw Err5();
            return VbsVariant.Of((short)System.Text.Encoding.UTF8.GetBytes(s)[0]);
        };

        Table["AscW"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            if (s.Length == 0) throw Err5();
            // AscW is a full UNICODE code point (introduced 1.0 on W2K-era
            // hosts; a superset of Asc's ANSI behaviour and always defined).
            return VbsVariant.Of((short)(int)s[0]);
        };

        Table["ChrB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            short code = (short)v.ToLongMath();
            if (code < 0 || code > 255) throw Err5();
            return VbsVariant.Of(System.Text.Encoding.Latin1.GetString(new[] { (byte)code }));
        };

        Table["ChrW"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            int code = (int)v.ToLongMath();
            if (code < 0 || code > 65535) throw Err5();
            return VbsVariant.Of(((char)code).ToString());
        };

        Table["LenB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.FromLong(Utf8Len(S(v)));
        };

        Table["InStrB"] = (ctx, a) =>
        {
            // InStrB(start, s1, s2): byte offsets, 0 when absent.
            if (a.Length < 2) throw Err5();
            if (a.AnyNull()) return VbsVariant.Null;
            int start = 1;
            int argi = 0;
            if (a.Length >= 3 && a[0].IsIntegralSubtype)
            {
                start = (int)a[0].ToLongMath();
                argi = 1;
                if (start < 1) throw Err5();
            }
            byte[] bytes1 = System.Text.Encoding.UTF8.GetBytes(S(a[argi]));
            byte[] bytes2 = System.Text.Encoding.UTF8.GetBytes(S(a[argi + 1]));
            if (start > bytes1.Length + 1) return VbsVariant.Of(0);
            // Byte-subsequence search (0-based byte result, like InStrB's
            // documented 1-based... actually InStrB returns the byte offset
            // 1-based like InStr; empty needle -> start).
            if (bytes2.Length == 0) return VbsVariant.FromLong(start);
            for (int i = Math.Max(0, start - 1); i + bytes2.Length <= bytes1.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < bytes2.Length; j++)
                    if (bytes1[i + j] != bytes2[j]) { match = false; break; }
                if (match) return VbsVariant.FromLong(i + 1);
            }
            return VbsVariant.Of(0);
        };

        Table["LeftB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            int n = (int)a[1].ToLongMath();
            if (n < 0) throw Err5();
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            return VbsVariant.Of(System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(n, bytes.Length)));
        };

        Table["RightB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            int n = (int)a[1].ToLongMath();
            if (n < 0) throw Err5();
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            int skip = Math.Max(0, bytes.Length - n);
            return VbsVariant.Of(System.Text.Encoding.UTF8.GetString(bytes, skip, bytes.Length - skip));
        };

        Table["MidB"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string s = S(v);
            int start = (int)a[1].ToLongMath();
            if (start < 1) throw Err5();
            int length = a.Length >= 3 ? (int)a[2].ToLongMath() : int.MaxValue;
            if (length < 0) throw Err5();
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            int skip = Math.Min(start - 1, bytes.Length);
            int take = Math.Min(length, bytes.Length - skip);
            return VbsVariant.Of(System.Text.Encoding.UTF8.GetString(bytes, skip, take));
        };

        Table["Chr"] = (ctx, a) =>
        {
            long c = Need1(a).ToLongMath();
            if (c < 0 || c > 255) throw Err5();
            return VbsVariant.Of(((char)c).ToString());
        };
    }

    /// <summary>Hex/Oct: negatives render in two's complement at the operand's
    /// natural width (Integer → 16-bit, Long → 32-bit); Hex(-1) = "FFFF".</summary>
    private static string ToRadixString(VbsVariant v, int radix)
    {
        long n = v.ToLongMath();
        if (n < 0)
        {
            if (v.Type == VbVarType.Integer)
            {
                ushort u16 = (ushort)(short)Math.Clamp(n, short.MinValue, short.MaxValue);
                return radix == 16
                    ? u16.ToString("X")
                    : Convert.ToString(u16, 8).ToUpperInvariant();
            }

            uint u32 = (uint)(int)Math.Clamp(n, int.MinValue, int.MaxValue);
            return radix == 16
                ? u32.ToString("X")
                : Convert.ToString(u32, 8).ToUpperInvariant();
        }
        return radix == 16
            ? n.ToString("X")
            : Convert.ToString(n, radix).ToUpperInvariant();
    }

    // ── Strings ─────────────────────────────────────────────────────────────

    private static void RegisterStrings()
    {
        Table["Len"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of(S(v).Length);
        };

        Table["Left"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a[0].Type == VbVarType.Null || a[1].Type == VbVarType.Null)
                return VbsVariant.Null;
            string s = S(a[0]);
            long n = a[1].ToLongMath();
            if (n < 0) throw Err5();
            int take = n < s.Length ? (int)n : s.Length;
            return VbsVariant.Of(s[..take]);
        };

        Table["Right"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a[0].Type == VbVarType.Null || a[1].Type == VbVarType.Null)
                return VbsVariant.Null;
            string s = S(a[0]);
            long n = a[1].ToLongMath();
            if (n < 0) throw Err5();
            int skip = n >= s.Length ? 0 : s.Length - (int)n;
            return VbsVariant.Of(s[skip..]);
        };

        Table["Mid"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a[0].Type == VbVarType.Null || a[1].Type == VbVarType.Null)
                return VbsVariant.Null;
            string s = S(a[0]);
            long start = a[1].ToLongMath();
            if (start < 1) throw Err5();
            if (start > s.Length) return VbsVariant.Of("");
            int begin = (int)(start - 1);
            long len = a.Length > 2 && a[2].Type != VbVarType.Empty
                ? a[2].ToLongMath()
                : s.Length - begin;
            if (len < 0) throw Err5();
            int count = (int)Math.Min(len, s.Length - begin);
            return VbsVariant.Of(s.Substring(begin, count));
        };

        // InStr([start,] s1, s2 [, compare]) — when 3 args are passed and the
        // 1st arg is a string, treat as (s1, s2, compare); otherwise (start, s1, s2).
        Table["InStr"] = (ctx, a) =>
        {
            long start = 1;
            string s1, s2;
            StringComparison cmp = StringComparison.Ordinal;

            switch (a.Length)
            {
                case 2:
                    s1 = S(a[0]); s2 = S(a[1]);
                    break;
                case 3:
                    if (a[0].Type == VbVarType.String)
                    {
                        s1 = S(a[0]); s2 = S(a[1]); cmp = Cmp(a, 2);
                    }
                    else
                    {
                        start = a[0].ToLongMath(); s1 = S(a[1]); s2 = S(a[2]);
                    }
                    break;
                case 4:
                    start = a[0].ToLongMath(); s1 = S(a[1]); s2 = S(a[2]); cmp = Cmp(a, 3);
                    break;
                default:
                    throw Err5();
            }

            if (a.AnyNull()) return VbsVariant.Null;
            if (start < 1) throw Err5();
            if (start > s1.Length) return VbsVariant.FromLong(0);
            int idx = s1.IndexOf(s2, (int)(start - 1), cmp);
            return VbsVariant.FromLong(idx < 0 ? 0 : idx + 1);
        };

        // InStrRev(s1, s2 [, start] [, compare]) — start is 1-based; -1 (or
        // omitted) searches from the end; 0 or < -1 raises Invalid procedure call.
        Table["InStrRev"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a.AnyNull()) return VbsVariant.Null;
            string s1 = S(a[0]);
            string s2 = S(a[1]);
            long start = -1;
            StringComparison cmp = StringComparison.Ordinal;

            if (a.Length == 3)
            {
                start = a[2].Type == VbVarType.Empty ? -1 : a[2].ToLongMath();
                if (start == 0 || start < -1) throw Err5();
            }
            else if (a.Length >= 4)
            {
                start = L(a, 2, -1);
                if (start == 0 || start < -1) throw Err5();
                cmp = Cmp(a, 3);
            }

            int limit = start < 0 ? s1.Length : (int)Math.Min(start, s1.Length);
            if (s2.Length == 0)
                return VbsVariant.FromLong(Math.Max(0, limit));
            int begin = limit - s2.Length;
            if (begin < 0) return VbsVariant.FromLong(0);
            int idx = s1.LastIndexOf(s2, begin, cmp);
            return VbsVariant.FromLong(idx < 0 ? 0 : idx + 1);
        };

        // Replace(expr, find, repl [, start] [, count] [, compare])
        Table["Replace"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            if (a.AnyNull()) return VbsVariant.Null;
            string expr = S(a[0]);
            string find = S(a[1]);
            string repl = S(a[2]);
            long start = L(a, 3, 1);
            long count = L(a, 4, -1);
            StringComparison cmp = Cmp(a, 5);
            if (start < 1 || count < -1) throw Err5();
            if (start > expr.Length) return VbsVariant.Of("");

            string head = expr[..(int)(start - 1)];
            string body = expr[(int)(start - 1)..];
            return VbsVariant.Of(head + ReplaceCount(body, find, repl, count, cmp));
        };

        // Split(expr [, delim] [, count] [, compare])
        Table["Split"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            string expr = S(v);
            string delim = a.Length > 1 && a[1].Type != VbVarType.Empty ? S(a[1]) : " ";
            long count = L(a, 2, -1);
            StringComparison cmp = Cmp(a, 3);
            if (count < -1) throw Err5();

            if (expr.Length == 0 || count == 0)
                return VbsVariant.Of(VbsArray.Allocate(true, 0));

            var parts = new List<string>();
            if (delim.Length == 0)
            {
                foreach (char c in expr) parts.Add(c.ToString());
            }
            else
            {
                int pos = 0, added = 0;
                while (count < 0 || added < count - 1)
                {
                    int idx = expr.IndexOf(delim, pos, cmp);
                    if (idx < 0) break;
                    parts.Add(expr[pos..idx]);
                    pos = idx + delim.Length;
                    added++;
                }
                parts.Add(expr[pos..]);
            }

            var arr = VbsArray.Allocate(true, parts.Count);
            for (int i = 0; i < parts.Count; i++)
                arr.Set(new[] { i }, VbsVariant.Of(parts[i]));
            return VbsVariant.Of(arr);
        };

        Table["Join"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            if (v.Type != VbVarType.Array) throw Err13();
            string delim = a.Length > 1 && a[1].Type != VbVarType.Empty ? S(a[1]) : " ";
            var sb = new StringBuilder();
            bool first = true;
            foreach (var e in v.AsArray().Elements())
            {
                if (!first) sb.Append(delim);
                first = false;
                if (e.Type is not (VbVarType.Null or VbVarType.Empty))
                    sb.Append(e.ToStringVariant());
            }
            return VbsVariant.Of(sb.ToString());
        };

        Table["StrComp"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a[0].Type == VbVarType.Null || a[1].Type == VbVarType.Null)
                return VbsVariant.Null;
            int c = string.Compare(S(a[0]), S(a[1]), Cmp(a, 2));
            return VbsVariant.Of((short)Math.Sign(c));
        };

        Table["Space"] = (ctx, a) =>
        {
            long n = Need1(a).ToLongMath();
            if (n < 0 || n > 1_000_000) throw Err5();
            return VbsVariant.Of(new string(' ', (int)n));
        };

        Table["String"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            long n = a[0].ToLongMath();
            if (n < 0 || n > 1_000_000) throw Err5();
            char c;
            if (a[1].Type == VbVarType.String)
            {
                string t = a[1].AsString();
                if (t.Length == 0) throw Err5();
                c = t[0];
            }
            else
            {
                long code = a[1].ToLongMath();
                if (code < 0 || code > 255) throw Err5();
                c = (char)code;
            }
            return VbsVariant.Of(new string(c, (int)n));
        };

        // Null-propagating string transforms
        VbsVariant StrFunc(VbsVariant[] args, Func<string, string> f) =>
            args.Length == 0 ? throw Err5()
            : args[0].Type == VbVarType.Null ? VbsVariant.Null
            : VbsVariant.Of(f(S(args[0])));

        Table["UCase"] = (ctx, a) => StrFunc(a, s => s.ToUpperInvariant());
        Table["LCase"] = (ctx, a) => StrFunc(a, s => s.ToLowerInvariant());
        Table["Trim"] = (ctx, a) => StrFunc(a, s => s.Trim(' '));
        Table["LTrim"] = (ctx, a) => StrFunc(a, s => s.TrimStart(' '));
        Table["RTrim"] = (ctx, a) => StrFunc(a, s => s.TrimEnd(' '));
        Table["StrReverse"] = (ctx, a) => StrFunc(a, s =>
        {
            var sb = new StringBuilder(s.Length);
            for (int i = s.Length - 1; i >= 0; i--) sb.Append(s[i]);
            return sb.ToString();
        });
    }

    private static string ReplaceCount(string s, string find, string repl,
                                       long count, StringComparison cmp)
    {
        if (find.Length == 0 || count == 0) return s;
        var sb = new StringBuilder(s.Length);
        int pos = 0, replaced = 0;
        while (count < 0 || replaced < count)
        {
            int idx = s.IndexOf(find, pos, cmp);
            if (idx < 0) break;
            sb.Append(s, pos, idx - pos).Append(repl);
            pos = idx + find.Length;
            replaced++;
        }
        sb.Append(s, pos, s.Length - pos);
        return sb.ToString();
    }

    // ── Math ────────────────────────────────────────────────────────────────

    private static void RegisterMath()
    {
        Table["Abs"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return v.Type switch
            {
                VbVarType.Currency => VbsVariant.Of(Math.Abs(v.AsDecimal())),
                VbVarType.Single => VbsVariant.Of(Math.Abs(v.AsSingle())),
                VbVarType.Double => VbsVariant.Of(Math.Abs(v.AsDouble())),
                VbVarType.Byte or VbVarType.Integer or VbVarType.Long
                    or VbVarType.Boolean or VbVarType.Empty =>
                    VbsVariant.FromLong(Math.Abs(v.IntegralValue())),
                _ => VbsVariant.Of(Math.Abs(v.ToDoubleMath()))
            };
        };

        Table["Atn"] = (ctx, a) => VbsVariant.Of(Math.Atan(Need1(a).ToDoubleMath()));
        Table["Cos"] = (ctx, a) => VbsVariant.Of(Math.Cos(Need1(a).ToDoubleMath()));
        Table["Sin"] = (ctx, a) => VbsVariant.Of(Math.Sin(Need1(a).ToDoubleMath()));
        Table["Tan"] = (ctx, a) => VbsVariant.Of(Math.Tan(Need1(a).ToDoubleMath()));

        Table["Exp"] = (ctx, a) =>
        {
            double r = Math.Exp(Need1(a).ToDoubleMath());
            if (double.IsInfinity(r))
                throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow");
            return VbsVariant.Of(r);
        };

        Table["Log"] = (ctx, a) =>
        {
            double d = Need1(a).ToDoubleMath();
            if (d <= 0) throw Err5();
            return VbsVariant.Of(Math.Log(d));
        };

        Table["Sqr"] = (ctx, a) =>
        {
            double d = Need1(a).ToDoubleMath();
            if (d < 0) throw Err5();
            return VbsVariant.Of(Math.Sqrt(d));
        };

        Table["Fix"] = (ctx, a) => FloorOrTrunc(Need1(a), truncate: true);
        Table["Int"] = (ctx, a) => FloorOrTrunc(Need1(a), truncate: false);

        Table["Sgn"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            double d = v.ToDoubleMath();
            return VbsVariant.Of((short)(d > 0 ? 1 : d < 0 ? -1 : 0));
        };

        // Round — banker's rounding (MidpointRounding.ToEven):
        // Round(2.5) = 2, Round(3.5) = 4, CInt-family behaviour.
        Table["Round"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            int places = (int)L(a, 1, 0);
            if (places < 0 || places > 15) throw Err5();
            if (v.IsIntegralSubtype) return v;
            double d = Math.Round(v.ToDoubleMath(), places, MidpointRounding.ToEven);
            return v.Type == VbVarType.Single ? VbsVariant.Of((float)d) : VbsVariant.Of(d);
        };

        // Rnd([number]): omitted/positive → next value; 0 → repeat last;
        // negative → deterministic value for that seed.
        Table["Rnd"] = (ctx, a) =>
        {
            if (a.Length > 0 && a[0].Type != VbVarType.Empty)
            {
                double n = a[0].ToDoubleMath();
                if (n == 0) return VbsVariant.Of(ctx.LastRnd);
                if (n < 0)
                {
                    ctx.LastRnd = new Random((int)n).NextDouble();
                    return VbsVariant.Of(ctx.LastRnd);
                }
            }
            ctx.LastRnd = ctx.Random.NextDouble();
            return VbsVariant.Of(ctx.LastRnd);
        };

        Table["Randomize"] = (ctx, a) =>
        {
            int seed = a.Length > 0 && a[0].Type != VbVarType.Empty
                ? (int)a[0].ToDoubleMath()
                : Environment.TickCount;
            ctx.Random = new Random(seed);
            return VbsVariant.Empty;
        };
    }

    private static VbsVariant FloorOrTrunc(VbsVariant v, bool truncate)
    {
        if (v.Type == VbVarType.Null) return VbsVariant.Null;
        if (v.IsIntegralSubtype) return v;
        double d = v.ToDoubleMath();
        double r = truncate ? (d < 0 ? Math.Ceiling(d) : Math.Floor(d)) : Math.Floor(d);
        return v.Type switch
        {
            VbVarType.Single => VbsVariant.Of((float)r),
            VbVarType.Currency => VbsVariant.Of(Math.Round((decimal)r, 4,
                MidpointRounding.ToEven)),
            _ => VbsVariant.Of(r)
        };
    }

    // ── Dates ───────────────────────────────────────────────────────────────

    private static void RegisterDates()
    {
        Table["Now"] = (ctx, a) => VbsVariant.Of(DateTime.Now);
        Table["Date"] = (ctx, a) => VbsVariant.Of(DateTime.Today);
        // Time-only Date variant — the OLE "time base" 1899-12-30 + now-time.
        Table["Time"] = (ctx, a) =>
            VbsVariant.Of(VbsDateUtil.TimeBase.Add(DateTime.Now.TimeOfDay));
        Table["Timer"] = (ctx, a) =>
            VbsVariant.Of((DateTime.Now - DateTime.Today).TotalSeconds);

        // DatePart-style component getters (Null-propagating, Integer results)
        VbsVariant PartFunc(VbsVariant[] a, Func<DateTime, int> part)
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of((short)part(v.ToDateVariant().AsDateTime()));
        }

        Table["Year"] = (ctx, a) => PartFunc(a, d => d.Year);
        Table["Month"] = (ctx, a) => PartFunc(a, d => d.Month);
        Table["Day"] = (ctx, a) => PartFunc(a, d => d.Day);
        Table["Hour"] = (ctx, a) => PartFunc(a, d => d.Hour);
        Table["Minute"] = (ctx, a) => PartFunc(a, d => d.Minute);
        Table["Second"] = (ctx, a) => PartFunc(a, d => d.Second);

        Table["Weekday"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            DateTime d = v.ToDateVariant().AsDateTime();
            int first = (int)L(a, 1, 1);
            if (first is < 1 or > 7) throw Err5();
            int wd = (((int)d.DayOfWeek - (first - 1)) % 7 + 7) % 7 + 1;
            return VbsVariant.Of((short)wd);
        };

        Table["MonthName"] = (ctx, a) =>
        {
            long m = Need1(a).ToLongMath();
            bool abbrev = Tri(a, 1, false);
            if (m < 1 || m > 12) throw Err5();
            var fmt = CultureInfo.CurrentCulture.DateTimeFormat;
            return VbsVariant.Of(abbrev
                ? fmt.GetAbbreviatedMonthName((int)m)
                : fmt.GetMonthName((int)m));
        };

        Table["WeekdayName"] = (ctx, a) =>
        {
            long wd = Need1(a).ToLongMath();
            if (wd < 1 || wd > 7) throw Err5();
            bool abbrev = Tri(a, 1, false);
            int firstDay = (int)L(a, 2, 1);
            if (firstDay is < 1 or > 7) throw Err5();
            var dow = (DayOfWeek)((wd - 1 + (firstDay - 1)) % 7);
            var fmt = CultureInfo.CurrentCulture.DateTimeFormat;
            return VbsVariant.Of(abbrev ? fmt.GetAbbreviatedDayName(dow)
                                        : fmt.GetDayName(dow));
        };

        // DateAdd(interval, number, date)
        Table["DateAdd"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            if (a[1].Type == VbVarType.Null || a[2].Type == VbVarType.Null)
                return VbsVariant.Null;
            string iv = S(a[0]).ToLowerInvariant();
            long n = a[1].ToLongMath();
            DateTime d = a[2].ToDateVariant().AsDateTime();
            try
            {
                DateTime r = iv switch
                {
                    "yyyy" => d.AddYears(checked((int)n)),
                    "q" => d.AddMonths(checked((int)(3L * n))),
                    "m" => d.AddMonths(checked((int)n)),
                    "y" or "d" or "w" => d.AddDays(n),
                    "ww" => d.AddDays(7.0 * n),
                    "h" => d.AddHours(n),
                    "n" => d.AddMinutes(n),
                    "s" => d.AddSeconds(n),
                    _ => throw Err5()
                };
                return VbsVariant.Of(r);
            }
            catch (ArgumentOutOfRangeException)
            { throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow"); }
            catch (OverflowException)
            { throw new VbsRuntimeException(VbsErrorNumbers.Overflow, "Overflow"); }
            catch (ArgumentException)
            { throw Err5(); }
        };

        // DateDiff(interval, d1, d2 [, firstdayofweek] [, firstweekofyear])
        Table["DateDiff"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            if (a[1].Type == VbVarType.Null || a[2].Type == VbVarType.Null)
                return VbsVariant.Null;
            string iv = S(a[0]).ToLowerInvariant();
            DateTime d1 = a[1].ToDateVariant().AsDateTime();
            DateTime d2 = a[2].ToDateVariant().AsDateTime();
            int firstDay = (int)L(a, 3, 1);
            if (firstDay is < 1 or > 7) throw Err5();

            long result = iv switch
            {
                "yyyy" => d2.Year - d1.Year,
                "q" => (d2.Year - d1.Year) * 4 +
                       ((d2.Month - 1) / 3 - (d1.Month - 1) / 3),
                "m" => (d2.Year - d1.Year) * 12 + (d2.Month - d1.Month),
                "y" or "d" => (long)(d2.Date - d1.Date).TotalDays,
                // "w": occurrences of date1's weekday strictly after d1 up to d2.
                "w" => CountWeekday(d1.DayOfWeek, d1, d2),
                // "ww": calendar weeks between start-of-week boundaries.
                "ww" => CountCalendarWeeks(d1, d2, (DayOfWeek)((firstDay - 1) % 7)),
                "h" => (long)(d2 - d1).TotalHours,
                "n" => (long)(d2 - d1).TotalMinutes,
                "s" => (long)(d2 - d1).TotalSeconds,
                _ => throw Err5()
            };
            return VbsVariant.FromLong(result);
        };

        // DatePart(interval, date [, firstdayofweek] [, firstweekofyear])
        Table["DatePart"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            if (a[1].Type == VbVarType.Null) return VbsVariant.Null;
            string iv = S(a[0]).ToLowerInvariant();
            DateTime d = a[1].ToDateVariant().AsDateTime();
            int firstDay = (int)L(a, 2, 1);
            int firstWeek = (int)L(a, 3, 1);
            if (firstDay is < 1 or > 7) throw Err5();

            int result = iv switch
            {
                "yyyy" => d.Year,
                "q" => (d.Month - 1) / 3 + 1,
                "m" => d.Month,
                "y" => d.DayOfYear,
                "d" => d.Day,
                "w" => (((int)d.DayOfWeek - (firstDay - 1)) % 7 + 7) % 7 + 1,
                "ww" => WeekOfYear(d, firstDay, firstWeek),
                "h" => d.Hour,
                "n" => d.Minute,
                "s" => d.Second,
                _ => throw Err5()
            };
            return VbsVariant.Of((short)result);
        };

        Table["DateSerial"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            long y = a[0].ToLongMath();
            long m = a[1].ToLongMath();
            long dd = a[2].ToLongMath();
            if (y >= 0 && y <= 99) y += 1900;   // two-digit years are 19xx
            try
            {
                return VbsVariant.Of(
                    new DateTime((int)Math.Clamp(y, 1, 9999), 1, 1)
                        .AddMonths((int)m - 1)
                        .AddDays(dd - 1));
            }
            catch (ArgumentOutOfRangeException)
            { throw Err5(); }
        };

        Table["TimeSerial"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            long h = a[0].ToLongMath();
            long m = a[1].ToLongMath();
            long s = a[2].ToLongMath();
            try
            {
                return VbsVariant.Of(
                    VbsDateUtil.TimeBase.AddHours(h).AddMinutes(m).AddSeconds(s));
            }
            catch (ArgumentOutOfRangeException)
            { throw Err5(); }
        };

        Table["DateValue"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of(v.ToDateVariant().AsDateTime().Date);
        };

        Table["TimeValue"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of(
                VbsDateUtil.TimeBase.Add(v.ToDateVariant().AsDateTime().TimeOfDay));
        };

        // FormatDateTime(date [, namedformat])
        Table["FormatDateTime"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            DateTime d = v.ToDateVariant().AsDateTime();
            int fmt = (int)L(a, 1, 0);
            string s = fmt switch
            {
                1 => d.ToString("D", CultureInfo.CurrentCulture),
                2 => d.ToString("d", CultureInfo.CurrentCulture),
                3 => d.ToString("T", CultureInfo.CurrentCulture),
                4 => d.ToString("HH:mm", CultureInfo.InvariantCulture),
                _ => FormatGeneral(d)
            };
            return VbsVariant.Of(s);
        };

        // FormatNumber(expr [, decimals [, leadingzero [, negparens [, group]]]])
        Table["FormatNumber"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            double x = v.ToDoubleMath();
            int decimals = (int)L(a, 1, -1);
            if (decimals < -1 || decimals > 99) throw Err5();
            if (decimals < 0) decimals = 2;
            bool leading = Tri(a, 2, true);
            bool parens = Tri(a, 3, false);
            bool group = Tri(a, 4, true);
            return VbsVariant.Of(FormatNumeric(x, decimals, leading, parens, group));
        };

        Table["FormatCurrency"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            double x = v.ToDoubleMath();
            int decimals = (int)L(a, 1, -1);
            if (decimals < -1 || decimals > 99) throw Err5();
            if (decimals < 0) decimals = 2;
            return VbsVariant.Of(x.ToString("C" + decimals, CultureInfo.CurrentCulture));
        };

        Table["FormatPercent"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            double x = v.ToDoubleMath();
            int decimals = (int)L(a, 1, -1);
            if (decimals < -1 || decimals > 99) throw Err5();
            if (decimals < 0) decimals = 2;
            // VBScript writes "25%"; the invariant culture would add a space.
            var format = (System.Globalization.NumberFormatInfo)_locale.NumberFormat.Clone();
            if (_locale.Equals(CultureInfo.InvariantCulture))
                format.PercentPositivePattern = format.PercentNegativePattern = 1;
            return VbsVariant.Of(x.ToString("P" + decimals, format));
        };
    }

    private static string FormatGeneral(DateTime d)
    {
        bool hasDate = d.Date != VbsDateUtil.TimeBase.Date;
        bool hasTime = d.TimeOfDay != TimeSpan.Zero;
        if (hasDate && hasTime)
            return d.ToString("M/d/yyyy h:mm:ss tt", CultureInfo.InvariantCulture);
        if (hasDate)
            return d.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
        return d.ToString("h:mm:ss tt", CultureInfo.InvariantCulture);
    }

    private static string FormatNumeric(double x, int decimals,
                                        bool leading, bool parens, bool group)
    {
        string pattern = group ? "N" + decimals : "F" + decimals;
        string s = x.ToString(pattern, _locale);
        if (parens && x < 0)
            s = "(" + s.TrimStart('-') + ")";
        if (!leading && Math.Abs(x) < 1 && x != 0)
            s = s.Replace("0.", ".");
        return s;
    }

    /// <summary>Occurrences of `target` weekday STRICTLY after d1 and up to d2.</summary>
    private static long CountWeekday(DayOfWeek target, DateTime d1, DateTime d2)
    {
        int days = (int)(d2.Date - d1.Date).TotalDays;
        if (days <= 0) return 0;
        int offset = ((int)target - (int)d1.DayOfWeek + 7) % 7;
        if (offset == 0) offset = 7;
        if (days < offset) return 0;
        return 1 + (days - offset) / 7;
    }

    private static DateTime StartOfWeek(DateTime d, DayOfWeek firstDay)
    {
        int diff = ((int)d.DayOfWeek - (int)firstDay + 7) % 7;
        return d.Date.AddDays(-diff);
    }

    private static long CountCalendarWeeks(DateTime d1, DateTime d2, DayOfWeek firstDay)
    {
        DateTime w1 = StartOfWeek(d1, firstDay);
        DateTime w2 = StartOfWeek(d2, firstDay);
        return (long)((w2 - w1).TotalDays / 7);
    }

    private static int WeekOfYear(DateTime d, int firstDayOfWeek, int firstWeekRule)
    {
        var cal = CultureInfo.CurrentCulture.Calendar;
        var rule = firstWeekRule switch
        {
            2 => CalendarWeekRule.FirstFourDayWeek,
            3 => CalendarWeekRule.FirstFullWeek,
            _ => CalendarWeekRule.FirstDay
        };
        var dow = (DayOfWeek)((firstDayOfWeek - 1 + 7) % 7);
        return cal.GetWeekOfYear(d, rule, dow);
    }

    // ── Type information ────────────────────────────────────────────────────

    private static void RegisterTypeInformation()
    {
        Table["TypeName"] = (ctx, a) => VbsVariant.Of(Need1(a).TypeNameOf());
        Table["VarType"] = (ctx, a) => VbsVariant.Of(Need1(a).VarTypeOf());

        Table["IsNull"] = (ctx, a) => VbsVariant.Of(Need1(a).Type == VbVarType.Null);
        Table["IsEmpty"] = (ctx, a) => VbsVariant.Of(Need1(a).Type == VbVarType.Empty);
        Table["IsArray"] = (ctx, a) => VbsVariant.Of(Need1(a).Type == VbVarType.Array);
        Table["IsObject"] = (ctx, a) => VbsVariant.Of(Need1(a).Type == VbVarType.Object);
        Table["IsDate"] = (ctx, a) => VbsVariant.Of(Need1(a).IsDateVariant());
        Table["IsNumeric"] = (ctx, a) => VbsVariant.Of(IsNumericValue(Need1(a)));

        Table["LBound"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            if (v.Type != VbVarType.Array) throw Err13();
            var arr = v.AsArray();
            if (arr.Erased)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range");
            int dim = (int)L(a, 1, 1);
            if (dim < 1 || dim > arr.Rank)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range");
            return VbsVariant.FromLong(0);   // LBound is always 0 in VBScript
        };

        Table["UBound"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            if (v.Type != VbVarType.Array) throw Err13();
            var arr = v.AsArray();
            if (arr.Erased)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range");
            int dim = (int)L(a, 1, 1);
            if (dim < 1 || dim > arr.Rank)
                throw new VbsRuntimeException(VbsErrorNumbers.SubscriptOutOfRange,
                    "Subscript out of range");
            return VbsVariant.FromLong(arr.GetLength(dim - 1) - 1);
        };
    }

    private static bool IsNumericValue(VbsVariant v) => v.Type switch
    {
        VbVarType.Byte or VbVarType.Integer or VbVarType.Long or VbVarType.Single
            or VbVarType.Double or VbVarType.Currency or VbVarType.Empty => true,
        VbVarType.String => VbsVariant.TryParseNumeric(v.AsString(), out _),
        VbVarType.Object => v.TryDefault(out var d) && IsNumericValue(d),
        _ => false
    };

    // ── Host-routed functions ───────────────────────────────────────────────

    private static void RegisterHostFunctions()
    {
        // The Err object itself — Err.Number, Err.Clear, Err.Raise …
        Table["Err"] = (ctx, a) => VbsVariant.Of(ctx.Err);

        Table["MsgBox"] = (ctx, a) =>
        {
            string prompt = Need1(a).ToStringVariant();
            int buttons = (int)L(a, 1, 0);
            string title = a.Length > 2 ? S(a[2]) : "";
            var result = ctx.Host.MsgBox(prompt, (VbsMsgBoxButtons)buttons, title);
            return VbsVariant.Of((int)result);
        };

        Table["InputBox"] = (ctx, a) =>
        {
            string prompt = Need1(a).ToStringVariant();
            string title = a.Length > 1 ? S(a[1]) : "";
            string def = a.Length > 2 ? S(a[2]) : "";
            return VbsVariant.Of(ctx.Host.InputBox(prompt, title, def) ?? "");
        };

        Table["CreateObject"] = (ctx, a) =>
        {
            string progId = Need1(a).ToStringVariant();
            var obj = ctx.Host.CreateObject(progId);
            if (obj == null)
                throw new VbsRuntimeException(VbsErrorNumbers.ActiveXCantCreateObject,
                    $"ActiveX component can't create object: '{progId}'");
            return VbsVariant.Of(obj);
        };

        Table["GetObject"] = (ctx, a) =>
        {
            string path = a.Length > 0 ? S(a[0]) : "";
            string progId = a.Length > 1 ? S(a[1]) : "";
            if (path.Length == 0 && progId.Length == 0) throw Err5();
            var obj = ctx.Host.GetObject(path, progId);
            if (obj == null)
                throw new VbsRuntimeException(VbsErrorNumbers.ActiveXCantCreateObject,
                    "ActiveX component can't create object");
            return VbsVariant.Of(obj);
        };
    }

    // ── VBScript 5.0 additions ──────────────────────────────────────────────

    private static VbsInterpreter Runtime(VbsRuntimeContext ctx) =>
        ctx.Interpreter ??
        throw new VbsRuntimeException(VbsErrorNumbers.InvalidProcedureCall,
            "Invalid procedure call or argument");

    private static void RegisterVbs50Functions()
    {
        // Array(arglist) — zero-based fixed Variant array.
        Table["Array"] = (ctx, a) =>
        {
            var arr = VbsArray.Allocate(false, a.Length);
            for (int i = 0; i < a.Length; i++)
                arr.Set(new[] { i }, a[i]);
            return VbsVariant.Of(arr);
        };

        // Filter(InputStrings, Value[, Include[, Compare]])
        Table["Filter"] = (ctx, a) =>
        {
            if (a.Length < 2) throw Err5();
            var input = a[0];
            if (input.Type != VbVarType.Array) throw Err13();
            var arr = input.AsArray();
            string value = a[1].Type == VbVarType.Null ? "" : S(a[1]);
            bool include = Tri(a, 2, true);
            StringComparison cmp = Cmp(a, 3);
            var kept = new List<VbsVariant>();
            foreach (var el in arr.Elements())
            {
                string s = el.Type == VbVarType.Null ? "" : S(el);
                bool contains = s.IndexOf(value, cmp) >= 0;
                if (contains == include)
                    kept.Add(VbsVariant.Of(s));
            }
            var result = VbsArray.Allocate(false, kept.Count);
            for (int i = 0; i < kept.Count; i++)
                result.Set(new[] { i }, kept[i]);
            return VbsVariant.Of(result);
        };

        // RGB(red, green, blue) — the classic BGR-packed color value.
        Table["RGB"] = (ctx, a) =>
        {
            if (a.Length < 3) throw Err5();
            long r = a[0].ToLongMath(), g = a[1].ToLongMath(), b = a[2].ToLongMath();
            if (r is < 0 or > 255 || g is < 0 or > 255 || b is < 0 or > 255) throw Err5();
            return VbsVariant.FromLong(r + g * 256 + b * 65536);
        };

        // Eval(exprString) — expression evaluation in the CALLER's scope;
        // `=` inside is comparison, never assignment.
        Table["Eval"] = (ctx, a) =>
        {
            var v = Need1(a);
            return Runtime(ctx).EvalText(S(v), ctx.CallerFrame);
        };

        // Execute(statements) — runs in the CALLER's scope, returns nothing.
        Table["Execute"] = (ctx, a) =>
        {
            var v = Need1(a);
            Runtime(ctx).ExecuteText(S(v), ctx.CallerFrame);
            return VbsVariant.Empty;
        };

        // ExecuteGlobal(statements) — runs in the GLOBAL scope.
        Table["ExecuteGlobal"] = (ctx, a) =>
        {
            var v = Need1(a);
            Runtime(ctx).ExecuteGlobalText(S(v));
            return VbsVariant.Empty;
        };

        // GetRef(procname) → callable reference.
        // GetLocale() — the current LCID (an engine-side locale id, since a
        // real LCID table isn't shipped; era scripts compared against
        // GetLocale()'s own return value or passed it to SetLocale).
        Table["GetLocale"] = (ctx, a) =>
            VbsVariant.FromLong(_locale.LCID);

        // SetLocale(lcid | "locale-name") — applies to CStr/FormatNumber
        // string conversions; returns the PREVIOUS locale id, as documented.
        Table["SetLocale"] = (ctx, a) =>
        {
            if (a.Length == 0) throw Err5();
            int previous = _locale.LCID;
            if (a[0].Type == VbVarType.String)
            {
                try
                {
                    var wanted = System.Globalization.CultureInfo.GetCultureInfo(
                        a[0].ToStringVariant());
                    // ICU synthesizes cultures for bare language-REGION pairs
                    // ("xx-ZZ") flagged UserCustomCulture with LCID 4096;
                    // era VBScript only knew real Windows locales.
                    if (wanted.LCID is >= 0x1000 and <= 0x2FFF)
                        throw Err5();
                    _localeField = wanted;
                }
                catch (System.Globalization.CultureNotFoundException)
                {
                    throw Err5();
                }
            }
            else
            {
                int lcid = (int)a[0].ToLongMath();
                try
                {
                    _localeField = lcid == 2048 || lcid == 1024
                        ? System.Globalization.CultureInfo.InvariantCulture
                        : new System.Globalization.CultureInfo(lcid);
                }
                catch (System.Globalization.CultureNotFoundException)
                {
                    throw Err5();
                }
            }
            return VbsVariant.FromLong(previous);
        };

        Table["GetRef"] = (ctx, a) =>
            VbsVariant.Of(Runtime(ctx).CreateGetRef(S(Need1(a))));

        // The Debug object (Write buffers, WriteLine flushes through the host).
        Table["Debug"] = (ctx, a) =>
            VbsVariant.Of(ctx.Debug ??= new VbsDebugObject(ctx.Host));

        // ScriptEngine* version surface.
        Table["ScriptEngine"] = (ctx, a) => VbsVariant.Of("VBScript");
        Table["ScriptEngineMajorVersion"] = (ctx, a) => VbsVariant.Of((short)EngineMajor);
        Table["ScriptEngineMinorVersion"] = (ctx, a) => VbsVariant.Of((short)EngineMinor);
        Table["ScriptEngineBuildVersion"] = (ctx, a) => VbsVariant.FromLong(EngineBuild);

        Table["Escape"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of(EscapeString(S(v)));
        };

        Table["Unescape"] = (ctx, a) =>
        {
            var v = Need1(a);
            if (v.Type == VbVarType.Null) return VbsVariant.Null;
            return VbsVariant.Of(UnescapeString(S(v)));
        };
    }

    /// <summary>JScript-compatible escape: [A-Za-z0-9*@_+-.] pass through,
    /// chars ≤ 0xFF become %XX, above become %uXXXX (uppercase hex).</summary>
    private static string EscapeString(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                or '@' or '*' or '_' or '+' or '-' or '.')
            {
                sb.Append(c);
            }
            else if (c <= 0xFF)
            {
                sb.Append('%').Append(((int)c).ToString("X2"));
            }
            else
            {
                sb.Append("%u").Append(((int)c).ToString("X4"));
            }
        }
        return sb.ToString();
    }

    /// <summary>JScript-compatible unescape: %uXXXX and %XX decode; malformed
    /// escapes are passed through literally.</summary>
    private static string UnescapeString(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '%')
            {
                if (i + 5 < s.Length && (s[i + 1] is 'u' or 'U') && IsHex(s, i + 2, 4))
                {
                    sb.Append((char)Convert.ToInt32(s.Substring(i + 2, 4), 16));
                    i += 5;
                    continue;
                }
                if (i + 2 < s.Length && IsHex(s, i + 1, 2))
                {
                    sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 2), 16));
                    i += 2;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsHex(string s, int start, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!Uri.IsHexDigit(s[start + i])) return false;
        }
        return true;
    }
}

/// <summary>Small extension used by the string builtins for Null checks.</summary>
internal static class VbsArgExtensions
{
    public static bool AnyNull(this VbsVariant[] a)
    {
        foreach (var v in a)
            if (v.Type == VbVarType.Null)
                return true;
        return false;
    }
}
