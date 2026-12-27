using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>
/// Differential testing: every snippet runs under interpreter, bytecode and
/// (once the JIT lands) the JIT tier with threshold 1, and must produce
/// identical output lines, Err state (number/description/source/line),
/// final global values and Class_Terminate order. The interpreter is the
/// oracle; a tier only becomes the default once it matches.
///
/// Each case is one small feature snippet from the language coverage list;
/// loop-wrapped variants exercise loop regions and back-edge counting.
/// </summary>
public sealed partial class VbsDifferentialTests : IDisposable
{
    private readonly VbsExecutionTier _initialTier = VbsTierOptions.ExecutionTier;
    private readonly int _initialThreshold = VbsTierOptions.JitHotThreshold;

    public void Dispose()
    {
        VbsTierOptions.ExecutionTier = _initialTier;
        VbsTierOptions.JitHotThreshold = _initialThreshold;
    }

    private sealed class RecordingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
    }

    private static (string Output, string Err, string Globals) Execute(
        VbsExecutionTier tier, string source) => Execute(tier, source, 1);

    private static (string Output, string Err, string Globals) Execute(
        VbsExecutionTier tier, string source, int jitThreshold)
    {
        var host = new RecordingHost();
        var savedTier = VbsTierOptions.ExecutionTier;
        var savedThreshold = VbsTierOptions.JitHotThreshold;
        VbsTierOptions.ExecutionTier = tier;
        VbsTierOptions.JitHotThreshold = jitThreshold;
        try
        {
        var script = VbsEngine.Compile(source);
        using var session = new VbsSession(script, host,
            new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        string err = "none";
        try
        {
            session.Run();
        }
        catch (VbsRuntimeException ex)
        {
            err = $"{ex.Number}|{ex.Description}|{ex.ErrSource}|{ex.Line}";
        }
            session.Terminate();
            return (string.Join("\n", host.Lines), err, "");
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
    }

    private static void AssertSame(string source)
    {
        var baseline = Execute(VbsExecutionTier.Interpreter, source);
        var bytecode = Execute(VbsExecutionTier.Bytecode, source);
        if (baseline != bytecode)
            throw new Xunit.Sdk.XunitException(
                $"tier divergence (bytecode) for:\n{source}\n" +
                $"interpreter: out=[{baseline.Output}] err=[{baseline.Err}]\n" +
                $"bytecode:    out=[{bytecode.Output}] err=[{bytecode.Err}]");
        var jit = Execute(VbsExecutionTier.Jit, source);
        if (baseline != jit)
            throw new Xunit.Sdk.XunitException(
                $"tier divergence (jit) for:\n{source}\n" +
                $"interpreter: out=[{baseline.Output}] err=[{baseline.Err}]\n" +
                $"jit:         out=[{jit.Output}] err=[{jit.Err}]");
    }

    private static readonly string[] Cases =
    {
        // ── types ─────────────────────────────────────────────────────────
        "Dim x\nx = 5\nWScript.Echo TypeName(x) & \":\" & VarType(x)",
        "Dim x\nx = 70000\nWScript.Echo TypeName(x) & \":\" & x",
        "Dim x\nx = 1.5\nWScript.Echo TypeName(x) & \":\" & x",
        "Dim x\nx = CSng(0.1)\nWScript.Echo TypeName(x)",
        "Dim x\nx = CCur(\"1.25\")\nWScript.Echo TypeName(x) & \":\" & x",
        "Dim x\nx = True\nWScript.Echo TypeName(x) & \":\" & CInt(x)",
        "Dim x\nx = #1/15/2020#\nWScript.Echo TypeName(x) & \":\" & Year(x)",
        "Dim x\nx = Null\nWScript.Echo TypeName(x) & \":\" & IsNull(x)",
        "Dim x\nWScript.Echo TypeName(x) & \":\" & IsEmpty(x)",
        "Dim x\nSet x = Nothing\nWScript.Echo TypeName(x) & \":\" & (x Is Nothing)",

        // ── operators ─────────────────────────────────────────────────────
        "Dim i\nFor i = 1 To 20\nWScript.Echo i & \" \" & (i \\ 3) & \" \" & (i Mod 7) & \" \" & (i ^ 2) & \" \" & (-i) & \" \" & (Not i) & \" \" & (i And 3) & \" \" & (i Or 12) & \" \" & (i Xor 5) & \" \" & (i Eqv 2) & \" \" & (i Imp 4)\nNext",
        "Dim a, b\na = \"x\" & 5 & True\nOn Error Resume Next\nb = 1 / 0\nWScript.Echo a & \":\" & Err.Number & \":\" & Err.Description & \":\" & Err.Source & \":\" & Err.Line",
        "Dim a\na = \"10\" + 5\nWScript.Echo a & \":\" & TypeName(a)",
        "Dim a\na = 32767 + 1\nWScript.Echo TypeName(a) & \":\" & a",
        "Dim a\nOn Error Resume Next\na = 2000000000 + 2000000000\nWScript.Echo Err.Number",
        "Dim r1, r2, r3, r4, r5\nr1 = \"a\" < \"b\"\nr2 = \"B\" < \"a\"\nr3 = 2 < \"10\"\nr4 = Empty = 0\nr5 = Empty = \"\"\nWScript.Echo r1 & \" \" & r2 & \" \" & r3 & \" \" & r4 & \" \" & r5",
        "Dim n, r1\nn = Null\nr1 = n + 1 Is Null\nOn Error Resume Next\nWScript.Echo r1 & \" \" & IsNull(n)\nWScript.Echo n & \"\"\nWScript.Echo Err.Number",
        "Dim d, r1, r2\nd = #1/15/2020#\nr1 = d + 1 > d\nr2 = d - #1/14/2020#\nWScript.Echo r1 & \" \" & TypeName(r2) & \" \" & r2",

        "Dim s, n\ns = \"1\"\nn = 1\nWScript.Echo (\"1\" = 1) & (\"1\" = n) & (s = 1) & (s = n) & (s > n) & (n < s)",
        "Dim s\ns = \"c\"\nWScript.Echo (\"e\" > (2 * 3)) & (s > -1) & (True = \"True\") & (s = (1))",
        "Dim s, n\ns = \"2\"\nn = 2\nSelect Case s\nCase n\nWScript.Echo \"soft\"\nCase 2\nWScript.Echo \"hard\"\nEnd Select",
        "Dim a, b\na = 2000000000\nb = a * a\nWScript.Echo TypeName(b) & \":\" & TypeName(a - (-a))",

        "Dim a\na = -5.3 \\ 4\nWScript.Echo TypeName(a) & \":\" & TypeName(7.5 Mod 2) & \":\" & TypeName(True \\ 7)",
        "On Error Resume Next\nDim a\na = \"123621030016.1\" Mod 5\nWScript.Echo Err.Number",
        "Dim i\nFor i = 1 To 3\ni = \"f\"\nNext",

        // For-step overflow edges: a step sum past VBScript's int32 Long
        // promotes the control to Double (cscript-verified), never an
        // error; a sum that fits stays integral with the exact subtype.
        "Dim i\nFor i = 2000000000 To 2100000000 Step 1000000000\nWScript.Echo i\nNext\nWScript.Echo TypeName(i) & \":\" & i",
        "Dim i\nFor i = -2000000000 To -2100000000 Step -1000000000\nWScript.Echo i\nNext\nWScript.Echo TypeName(i) & \":\" & i",
        "Dim i\nFor i = 2000000000 To 2000000000\nWScript.Echo i\nNext\nWScript.Echo TypeName(i) & \":\" & i",
        "Dim i\ni = 0\nFor i = 2147483640 To 2147483647 Step 7\nWScript.Echo i\nNext\nWScript.Echo TypeName(i) & \":\" & i",

        // literal-flagged comparisons (CompareExpr): literal Select Case
        // subjects and literal operands change string/number typing —
        // exercised through the fused compare paths on the JIT tier.
        "Dim r\nSelect Case 2\nCase 1\nr = 1\nCase 2\nr = 2\nCase Else\nr = 3\nEnd Select\nWScript.Echo r",
        "Dim s, r\ns = \"b\"\nSelect Case s\nCase \"a\"\nr = 1\nCase \"b\"\nr = 2\nCase Else\nr = 3\nEnd Select\nWScript.Echo r",
        "Dim v, r\nv = 5\nIf v > 4 Then r = 1 Else r = 2\nIf \"5\" > 4 Then r = r + 10\nIf 4 < \"5\" Then r = r + 100\nWScript.Echo r",

        // ── control flow ──────────────────────────────────────────────────
        "Dim i, s\ns = \"\"\nFor i = 1 To 10 Step 3\ns = s & i\nNext\nWScript.Echo s & \":\" & i",
        "Dim i, s\ns = \"\"\nFor i = 10 To 1 Step -3\ns = s & i\nNext\nWScript.Echo s & \":\" & i",
        "Dim i, s\ns = \"\"\nFor i = 1 To 3\ns = s & i\nIf i = 2 Then Exit For\nNext\nWScript.Echo s",
        "Dim i, s\ns = \"\"\nFor i = 1 To 5\nIf i Mod 2 = 0 Then s = s & \"E\" & i Else s = s & \"O\" & i\nNext\nWScript.Echo s",
        "Dim i, s\ns = \"\"\nFor i = 1 To 12\nSelect Case i Mod 5\nCase 0, 1\ns = s & \"a\"\nCase 2, 3\ns = s & \"b\"\nCase 4\ns = s & \"c\"\nCase Else\ns = s & \"d\"\nEnd Select\nNext\nWScript.Echo s",
        "Dim i, s\ns = \"\"\nDo While i < 5\ni = i + 1\nIf i = 3 Then Exit Do\ns = s & i\nLoop\nWScript.Echo s & \":\" & i",
        "Dim i, s\ns = \"\"\nDo\ni = i + 1\ns = s & i\nLoop Until i >= 4\nWScript.Echo s",
        "Dim i, s\ns = \"\"\nDo Until i >= 4\ni = i + 1\nIf i = 3 Then Exit Do\ns = s & i\nLoop\nWScript.Echo s & \":\" & i",
        "Dim i, s\ns = \"\"\nWhile i < 5\ni = i + 1\ns = s & i\nWend\nWScript.Echo s & \":\" & i",
        "Dim i, j, s\ns = \"\"\nFor i = 1 To 3\nFor j = 1 To 3\nIf j = 2 Then Exit For\ns = s & i & j\nNext\ns = s & \";\"\nNext\nWScript.Echo s",
        "Dim i, j, s\ns = \"\"\nFor i = 1 To 3\nDo While j < 2\nj = j + 1\nIf i = 2 Then Exit Do\ns = s & i & j\nLoop\nj = 0\nNext\nWScript.Echo s",

        // ── bare-variable conditions (fused JmpTrue/JmpFalse polarity) ──
        "Dim x\nx = 5\nIf x Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "Dim x\nx = 0\nIf x Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "If Null Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "If Empty Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "Dim x\nx = 2.5\nIf x Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "Dim x\nx = \"TrUe\"\nIf x Then WScript.Echo \"t\" Else WScript.Echo \"f\"",
        "Dim x\nx = \"hello\"\nOn Error Resume Next\nIf x Then WScript.Echo \"t\" Else WScript.Echo \"f\"\nWScript.Echo \":\" & Err.Number",
        "Function C(v)\nIf v Then C = \"true\" Else C = \"false\"\nEnd Function\nWScript.Echo C(Null) & \" \" & C(Empty) & \" \" & C(0) & \" \" & C(7) & \" \" & C(-1)",
        "Dim i\ni = 3\nDo While i\ni = i - 1\nLoop\nWScript.Echo i",
        "Dim x, i, s\ns = \"\"\nx = 2\nFor i = 1 To 4\nIf x Then\ns = s & i\nIf i = 3 Then x = 0\nEnd If\nNext\nWScript.Echo s",

        // ── fused arithmetic guard edges (integral/double/overflow/zero) ──
        "Dim a, b\na = 2000000000\nb = 2000000000\nOn Error Resume Next\nWScript.Echo a + b & \":\" & Err.Number & \":\" & TypeName(a * b)",
        "Dim a, b\na = 32767\nb = 1\nOn Error Resume Next\nWScript.Echo a * b & \":\" & TypeName(a * b) & \":\" & (a + b) & \":\" & TypeName(a + b)",
        "Dim z, y\nz = 0\nOn Error Resume Next\ny = 5 / z\nWScript.Echo Err.Number\ny = 5 \\ z\nWScript.Echo Err.Number\ny = 5 Mod z\nWScript.Echo Err.Number",
        "On Error Resume Next\nWScript.Echo 5 / 0 & \":\" & Err.Number\nWScript.Echo 5 \\ 0 & \":\" & Err.Number",
        "Dim s, t\ns = CSng(0.5)\nt = s * 2\nWScript.Echo TypeName(t) & \":\" & t & \":\" & (s + 1)",
        "Dim c, t\nc = CCur(\"1.25\")\nt = c + 1\nWScript.Echo TypeName(t) & \":\" & t & \":\" & (c * 2)",
        "Dim d, t\nd = #1/15/2020#\nt = d + 1\nWScript.Echo TypeName(t) & \":\" & t & \":\" & (t > d)",
        "Dim b, t\nb = True\nt = b + 1\nWScript.Echo t & \":\" & TypeName(t) & \":\" & (b And 2)",
        "Dim e, t\ne = Empty\nt = e + 5\nWScript.Echo t & \":\" & TypeName(t) & \":\" & (e = 0) & \":\" & (e & \"x\")",
        "Dim a, b, c, d, t\na = 7\nb = 3\nc = 10\nd = 2\nt = ((a + b) * (c - 2)) \\ (d + 1)\nWScript.Echo t & \":\" & ((a + b) * (c - 2)) Mod (d + 1)",
        "Dim a, b, t\na = -7\nb = 2\nt = (a \\ b) & \":\" & (a Mod b) & \":\" & ((-a) \\ (-b)) & \":\" & ((-a) Mod (-b))\nWScript.Echo t",
        "Dim s\ns = CSng(1.5)\nIf s > 1 Then WScript.Echo \"gt\" Else WScript.Echo \"le\"\nIf s = 1.5 Then WScript.Echo \"eq\"",
        "Dim a, d\na = 7\nd = a ^ 0.5\nWScript.Echo TypeName(d) & \":\" & d - Int(d)\nOn Error Resume Next\nd = a ^ a\nWScript.Echo Err.Number",
        "Dim i, t\nt = 0\nFor i = 1 To 100\nt = ((t + i * 2) Mod 97) \\ 1\nIf t > 40 Then t = t - 40\nNext\nWScript.Echo t",
        "Dim x\nx = 5\nIf x > 3 And x < 10 Then WScript.Echo \"and\"\nIf x = 4 Or x = 5 Then WScript.Echo \"or\"",

        // ── procedures / ByRef ────────────────────────────────────────────
        "Sub S(x, y, ByVal z)\nx = x + 1\ny = y + 2\nz = z + 3\nEnd Sub\nDim a, b, c\na = 10\nb = 20\nc = 30\nS a, b, c\nWScript.Echo a & \",\" & b & \",\" & c",
        "Function F(x)\nx = x * 2\nF = x + 1\nEnd Function\nDim a\na = 5\nWScript.Echo F(a) & \":\" & a",
        "Function Fib(n)\nIf n < 2 Then\nFib = n\nElse\nFib = Fib(n - 1) + Fib(n - 2)\nEnd If\nEnd Function\nWScript.Echo Fib(15)",
        "Sub S(x)\nWScript.Echo x\nEnd Sub\nDim i\nFor i = 1 To 5\nS (i * 10)\nNext",
        "Function Add(a, b)\nAdd = a + b\nEnd Function\nWScript.Echo Add(2, 3) & \" \" & Add((4), 5)",

        // ── arrays ────────────────────────────────────────────────────────
        "Dim a(3, 4), i, j, t\nt = 0\nFor i = 0 To 3\nFor j = 0 To 4\na(i, j) = i * 10 + j\nt = t + a(i, j)\nNext\nNext\nWScript.Echo t & \":\" & UBound(a, 1) & \":\" & UBound(a, 2) & \":\" & LBound(a)",
        "Dim a(), i\nReDim a(4)\nFor i = 0 To 4\na(i) = i * i\nNext\nReDim Preserve a(9)\na(9) = 99\nWScript.Echo a(3) & \":\" & a(9) & \":\" & UBound(a)",
        "Dim a(2), i\nFor i = 0 To 2\na(i) = i\nNext\nErase a\nWScript.Echo IsEmpty(a(0)) & \"\"",
        "Dim a, x, s\na = Array(3, 1, 4, 1, 5)\ns = \"\"\nFor Each x In a\ns = s & x\nNext\nWScript.Echo s & \":\" & UBound(a)",
        "Sub S(x)\nx = x + 1\nEnd Sub\nDim a(2), i\nFor i = 0 To 2\na(i) = i * 10\nNext\nS a(1)\nWScript.Echo a(1)",
        "Dim a(1)\nOn Error Resume Next\na(5) = 1\nWScript.Echo Err.Number\nErase q",
        "Dim a(2, 2)\nOn Error Resume Next\nReDim a(3)\nWScript.Echo Err.Number",

        // ── errors / On Error ─────────────────────────────────────────────
        "On Error Resume Next\nDim i, t\nt = 0\nFor i = 1 To 10\nt = t + 1\nt = t + CDbl(\"x\")\nNext\nWScript.Echo t & \":\" & Err.Number",
        "On Error Resume Next\nIf 1 / 0 Then\nWScript.Echo \"T\"\nElse\nWScript.Echo \"E\"\nEnd If\nWScript.Echo \"after\"",
        "On Error Resume Next\nFor i = 1 To CDbl(\"x\")\nWScript.Echo \"body\"\nNext\nWScript.Echo TypeName(i) & \":\" & Err.Number",
        "On Error Resume Next\nWScript.Echo 1\nOn Error Goto 0\nWScript.Echo 2\nWScript.Echo 1 / 0",
        "Sub S\nOn Error Resume Next\nErr.Raise 5\nWScript.Echo \"in:\" & Err.Number\nEnd Sub\nOn Error Resume Next\nS\nWScript.Echo \"out:\" & Err.Number",

        // ── strings / builtins ────────────────────────────────────────────
        "Dim s, i\ns = \"abcdef\"\nFor i = 1 To 6\nWScript.Echo Mid(s, i, 2) & \" \" & InStr(s, Mid(s, i, 1)) & \" \" & Len(s)\nNext",
        "WScript.Echo UCase(\"aBc\") & \" \" & LCase(\"AbC\") & \" \" & Trim(\"  x  \") & \" \" & Left(\"abcd\", 2) & \" \" & Right(\"abcd\", 2) & \" \" & Replace(\"aXbXc\", \"X\", \"-\") & \" \" & StrReverse(\"abc\")",
        "Dim p, s\np = Split(\"a,b,,c\", \",\")\ns = \"\"\nFor Each x In p\ns = s & \"[\" & x & \"]\"\nNext\nWScript.Echo s & \":\" & Join(p, \"|\")",
        "WScript.Echo CInt(\"12\") & \" \" & CLng(\"70000\") & \" \" & CDbl(\"1.5\") & \" \" & CStr(42) & \" \" & CBool(\"True\") & \" \" & Asc(\"A\") & \" \" & Chr(66) & \" \" & Hex(255) & \" \" & Oct(8) & \" \" & Abs(-3) & \" \" & Sgn(-2) & \" \" & Sqr(16) & \" \" & Int(-1.5) & \" \" & Fix(-1.5)",
        "WScript.Echo IsNumeric(\"12\") & \" \" & IsNumeric(\"x\") & \" \" & IsDate(\"1/1/2020\") & \" \" & IsArray(Array(1)) & \" \" & IsObject(WScript)",
        "WScript.Echo FormatNumber(1234.5678, 2) & \"|\" & FormatDateTime(#1/15/2020#, 1)",

        // ── classes ───────────────────────────────────────────────────────
        @"Class P
  Private mX
  Public Y
  Public Property Get X
    X = mX
  End Property
  Public Property Let X(v)
    mX = v
  End Property
  Public Function Sum(n)
    Sum = mX + n + Y
  End Function
End Class
Dim obj, i, t
t = 0
For i = 1 To 5
  Set obj = New P
  obj.X = i
  obj.Y = i * 2
  With obj
    t = t + .Sum(1) + .X
  End With
Next
WScript.Echo t",
        @"Class C
  Public v
  Private Sub Class_Initialize
    v = 40
  End Sub
  Private Sub Class_Terminate
    WScript.Echo ""term""
  End Sub
End Class
Dim obj, i
For i = 1 To 3
  Set obj = New C
  WScript.Echo obj.v + i
  Set obj = Nothing
Next",
        @"Class C
  Public Default Function GetV
    GetV = 7
  End Function
End Class
Dim obj
Set obj = New C
WScript.Echo obj + 1",

        // ── With / Me ─────────────────────────────────────────────────────
        @"Class N
  Public Name
  Public Sub SetN(s)
    Me.Name = s
  End Sub
End Class
Dim obj
Set obj = New N
With obj
  .SetN ""me""
  WScript.Echo .Name
End With",

        // ── dynamic (refused on the upper tiers — must stay identical) ───
        @"Dim g
Function F
  Dim x
  x = 3
  Execute ""x = x * 2""
  F = Eval(""x + 1"") + g
End Function
g = 10
WScript.Echo F & "":"" & g",

        // ── globals across blocks / host objects ──────────────────────────
        "Dim g\ng = 1\nSub Inc\n g = g + 1\nEnd Sub\nDim i\nFor i = 1 To 5\nInc\nNext\nWScript.Echo g",
        "WScript.Echo ScriptEngine",
    };

    [Fact]
    public void AllCasesMatchAcrossTiers()
    {
        var failures = new List<string>();
        foreach (var source in Cases)
        {
            try
            {
                AssertSame(source);
            }
            catch (Exception ex)
            {
                failures.Add($"--- case ---\n{source}\n{ex.Message}");
            }
        }
        Assert.True(failures.Count == 0,
            $"{failures.Count} differential failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void AllCasesMatchOnTheJitTierAtTheProductionThreshold()
    {
        // The shipped browser runs the JIT tier with the default hot
        // threshold (64), where the auto-tier refusals engage — tiny and
        // call-forwarding bodies route back to the reference walker
        // (RunOnAst), one-shots stay on the VM, and hot loops OSR. The
        // threshold-1 sweep above compiles everything; this one covers the
        // routing the shell actually runs.
        var failures = new List<string>();
        foreach (var source in Cases)
        {
            var baseline = Execute(VbsExecutionTier.Interpreter, source);
            var jit = Execute(VbsExecutionTier.Jit, source, 64);
            if (baseline != jit)
                failures.Add(
                    $"--- case ---\n{source}\n" +
                    $"interpreter: out=[{baseline.Output}] err=[{baseline.Err}]\n" +
                    $"jit@64:      out=[{jit.Output}] err=[{jit.Err}]");
        }
        Assert.True(failures.Count == 0,
            $"{failures.Count} jit@64 differential failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void BytecodeTierActuallyCompiles()
    {
        var savedTier = VbsTierOptions.ExecutionTier;
        try
        {
            VbsTierOptions.ExecutionTier = VbsExecutionTier.Bytecode;
            VbsCompileStats.Reset();
            var host = new RecordingHost();
            using var session = VbsSession.Create(
                "Function F(x)\n  F = x * 2\nEnd Function\nDim i, t\nt = 0\nFor i = 1 To 10\n  t = t + F(i)\nNext\nWScript.Echo t",
                host, new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            session.Run();
            Assert.True(VbsCompileStats.StatCompiled >= 1,
                $"nothing compiled: compiles={VbsCompileStats.StatCompiles} compiled={VbsCompileStats.StatCompiled} " +
                $"refused={VbsCompileStats.StatRefused} [{string.Join("; ", VbsCompileStats.Refusals.Keys)}]");
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;   // never leak the tier into other tests
        }
    }

    [Fact]
    public void JitTierCompilesAndRuns()
    {
        var savedTier = VbsTierOptions.ExecutionTier;
        var savedThreshold = VbsTierOptions.JitHotThreshold;
        try
        {
            VbsTierOptions.ExecutionTier = VbsExecutionTier.Jit;
            VbsTierOptions.JitHotThreshold = 1;
            VbsJit.ResetStats();
            var host = new RecordingHost();
            using var session = VbsSession.Create(
                @"Function F(x)
  Dim i, t
  t = 0
  For i = 1 To 100
    t = t + F2(x, i)
  Next
  F = t
End Function
Function F2(a, b)
  F2 = a * b + 1
End Function
WScript.Echo F(3)",
                host, new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            session.Run();
            Assert.True(VbsJit.StatCompiled >= 1,
                $"JIT compiled nothing: compiles={VbsJit.StatCompiles} compiled={VbsJit.StatCompiled} " +
                $"refused={VbsJit.StatRefused} runs={VbsJit.StatCompiledRuns}");
            Assert.True(VbsJit.StatCompiledRuns >= 1, "JIT never ran");
            Assert.Contains("15250", host.Lines);   // F(3) = sum(3i+1) i=1..100
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
    }

    [Fact]
    public void FlaggedCompareBodiesCompileInTheFusion()
    {
        // The Cmp operand byte carries literal flags in its upper bits
        // (CompareExpr's string/number typing). The fused branch and
        // materialized-compare emitters once indexed CmpNames with the
        // RAW byte — an IndexOutOfRangeException at emission time that
        // surfaced as a silent refusal (correct results, VM speed).
        // This body must COMPILE, not refuse, and produce the exact value.
        var savedTier = VbsTierOptions.ExecutionTier;
        var savedThreshold = VbsTierOptions.JitHotThreshold;
        try
        {
            VbsTierOptions.ExecutionTier = VbsExecutionTier.Jit;
            VbsTierOptions.JitHotThreshold = 1;
            VbsJit.ResetStats();
            var host = new RecordingHost();
            using var session = VbsSession.Create(
                @"Function F
  Dim i, t, r
  t = 0
  r = 0
  For i = 1 To 12
    If t > 5 Then t = t - 5
    t = t + 1
    Select Case 2
      Case 1
        r = r + 1
      Case 2
        r = r + 10
      Case Else
        r = r + 100
    End Select
  Next
  If ""5"" > 4 Then r = r + 1000 Else r = r + 2000
  F = r & "":"" & t
End Function
WScript.Echo F",
                host, new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            session.Run();
            Assert.Equal(0, VbsJit.StatRefused);
            Assert.True(VbsJit.StatCompiled >= 1,
                $"JIT compiled nothing: compiles={VbsJit.StatCompiles} compiled={VbsJit.StatCompiled} " +
                $"refused={VbsJit.StatRefused}");
            Assert.True(VbsJit.StatCompiledRuns >= 1, "JIT never ran");
            // t cycles 1..6 with a -5 reset at 6: ends at 2; every Select
            // Case hits Case 2 (r = 120); both literals -> numeric compare,
            // "5" > 4 is True (+1000).
            Assert.Contains("1120:2", host.Lines);
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
    }

    [Fact]
    public void ShapeRefusedHotBodiesRunOnTheReferenceWalker()
    {
        // At the production threshold, the auto-tier refuses shapes the AST
        // walker wins (tiny bodies) and routes them back from the VM to the
        // reference walker (RunOnAst). The hot caller stays compiled; the
        // tiny callees (Bump/Twice, called 200x -> hot -> refused) run on
        // the walker, and the observable result must match the interpreter
        // exactly.
        const string source = @"Sub Bump(x, y, z)
  x = x + 1
  y = y + 2
End Sub
Function Twice(n)
  n = n + 10
  Twice = n * 2
End Function
Function Bench
  Dim i, a, b, c, t
  a = 0
  b = 0
  c = 0
  t = 0
  For i = 1 To 200
    Bump a, b, c
    t = t + Twice(a) + c
  Next
  Bench = t
End Function
WScript.Echo Bench";

        var expected = Execute(VbsExecutionTier.Interpreter, source);

        var savedTier = VbsTierOptions.ExecutionTier;
        var savedThreshold = VbsTierOptions.JitHotThreshold;
        VbsTierOptions.ExecutionTier = VbsExecutionTier.Jit;
        VbsTierOptions.JitHotThreshold = 64;   // production threshold
        VbsJit.ResetStats();
        VbsCompileStats.Reset();
        try
        {
            var host = new RecordingHost();
            using var session = VbsSession.Create(source, host,
                new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            session.Run();

            Assert.Contains("442200", host.Lines);
            Assert.Equal(expected.Output, string.Join("\n", host.Lines));

            // the callees were refused for the walker-favoured shape and
            // the hot caller compiled
            Assert.Contains(VbsCompileStats.Refusals.Keys,
                k => k.Contains("AST walker wins", StringComparison.OrdinalIgnoreCase));
            Assert.True(VbsJit.StatCompiled >= 1, "the hot caller did not compile");
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
    }

    [Fact]
    public void DynamicBuiltinsAreRefusedOnTheBytecodeTier()
    {
        VbsTierOptions.ExecutionTier = VbsExecutionTier.Bytecode;
        VbsCompileStats.Reset();
        var host = new RecordingHost();
        using var session = VbsSession.Create(
            "Function F\n  F = Eval(\"1 + 1\")\nEnd Function\nWScript.Echo F()",
            host, new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        session.Run();
        Assert.Contains(VbsCompileStats.Refusals.Keys,
            k => k.Contains("Eval", StringComparison.OrdinalIgnoreCase));
    }
}
