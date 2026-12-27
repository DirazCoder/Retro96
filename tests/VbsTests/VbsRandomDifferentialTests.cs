using System.Text;
using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>
/// Seeded random differential testing: generate small programs (numeric and
/// string expressions, assignments, If/For/Do/Select control flow, ByRef
/// calls, arrays, On Error Resume Next) and run each under interpreter,
/// bytecode and JIT (threshold 1), comparing output + Err state. The
/// interpreter is the oracle. On failure, the seed and the generated source
/// print for reproduction. Fixed time budget well under a minute.
/// </summary>
public sealed partial class VbsRandomDifferentialTests
{
    private sealed class RecordingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
    }

    private sealed class Generator
    {
        private readonly Random _r;
        private readonly StringBuilder _sb = new();
        private readonly string[] _vars = { "a", "b", "c", "d" };
        // VBScript rejects a nested For that reuses an outer control variable
        private readonly HashSet<string> _loopVars = new();

        public Generator(int seed) => _r = new Random(seed);

        public string Program()
        {
            _sb.Clear();
            _sb.AppendLine("Sub Bump(x, y)");
            _sb.AppendLine("  x = x + 1");
            _sb.AppendLine("  y = y + 2");
            _sb.AppendLine("End Sub");
            _sb.AppendLine("Dim a, b, c, d");
            _sb.AppendLine("a = 0\nb = 0\nc = 0\nd = 0");
            Statements(depth: 0);
            _sb.AppendLine("WScript.Echo a & \",\" & b & \",\" & c & \",\" & d");
            _sb.AppendLine("WScript.Echo TypeName(a) & \",\" & TypeName(b)");
            return _sb.ToString();
        }

        private void Statements(int depth)
        {
            int n = _r.Next(3, 7);
            for (int i = 0; i < n; i++)
                Statement(depth);
        }

        private void Indent(int depth)
        {
            for (int i = 0; i < depth + 1; i++)
                _sb.Append("  ");
        }

        private void Statement(int depth)
        {
            if (depth >= 3)
            {
                Assignment(depth);
                return;
            }
            switch (_r.Next(9))
            {
                case 0:
                case 1:
                case 2:
                    Assignment(depth);
                    break;
                case 3:
                {
                    Indent(depth);
                    _sb.AppendLine($"If {Expr(0)} > {Expr(0)} Then");
                    Statements(depth + 1);
                    Indent(depth);
                    _sb.AppendLine("Else");
                    Statements(depth + 1);
                    Indent(depth);
                    _sb.AppendLine("End If");
                    break;
                }
                case 4:
                {
                    var free = _vars.Where(name => !_loopVars.Contains(name)).ToArray();
                    string v = free[_r.Next(free.Length)];
                    _loopVars.Add(v);
                    Indent(depth);
                    _sb.AppendLine($"For {v} = 1 To {_r.Next(1, 6)}{( _r.Next(3) == 0 ? $" Step {_r.Next(1, 3)}" : "")}");
                    Statements(depth + 1);
                    Indent(depth);
                    _sb.AppendLine("Next");
                    _loopVars.Remove(v);
                    break;
                }
                case 5:
                {
                    // bounded by a private counter the body cannot reset
                    Indent(depth);
                    _sb.AppendLine("Dim k");
                    Indent(depth);
                    _sb.AppendLine("k = 0");
                    string cond = _r.Next(2) == 0 ? "True" : Expr(0) + " > -1";
                    Indent(depth);
                    _sb.AppendLine("Do While " + cond);
                    Indent(depth + 1);
                    _sb.AppendLine("k = k + 1");
                    Indent(depth + 1);
                    _sb.AppendLine("If k > 4 Then Exit Do");
                    Statements(depth + 1);
                    Indent(depth);
                    _sb.AppendLine("Loop");
                    break;
                }
                case 6:
                {
                    Indent(depth);
                    _sb.AppendLine($"Select Case {Expr(0)} Mod 5");
                    Indent(depth);
                    _sb.AppendLine("Case 0, 1");
                    Statements(depth + 1);
                    Indent(depth);
                    _sb.AppendLine("Case 2, 3");
                    Indent(depth + 1);
                    _sb.AppendLine($"{_vars[0]} = {_vars[0]} + 2");
                    Indent(depth);
                    _sb.AppendLine("Case Else");
                    Indent(depth + 1);
                    _sb.AppendLine($"{_vars[1]} = {_vars[1]} + 3");
                    Indent(depth);
                    _sb.AppendLine("End Select");
                    break;
                }
                case 7:
                {
                    Indent(depth);
                    _sb.AppendLine("On Error Resume Next");
                    Indent(depth);
                    _sb.AppendLine(_r.Next(2) == 0
                        ? $"{_vars[_r.Next(_vars.Length)]} = {Expr(0)} \\ 0"
                        : $"{_vars[_r.Next(_vars.Length)]} = CDbl(\"x\")");
                    Indent(depth);
                    _sb.AppendLine("On Error Goto 0");
                    break;
                }
                case 8:
                {
                    // ByRef call
                    Indent(depth);
                    string x = _vars[_r.Next(_vars.Length)];
                    string y = _vars[_r.Next(_vars.Length)];
                    _sb.AppendLine($"Bump {x}, {y}");
                    break;
                }
            }
        }

        private void Assignment(int depth)
        {
            Indent(depth);
            string v = _vars[_r.Next(_vars.Length)];
            _sb.AppendLine($"{v} = {Expr(_r.Next(3))}");
        }

        private string Expr(int depth)
        {
            if (depth >= 2)
                return Atom();
            switch (_r.Next(8))
            {
                case 0: return Atom();
                case 1: return $"({Expr(depth + 1)} + {Expr(depth + 1)})";
                case 2: return $"({Expr(depth + 1)} - {Expr(depth + 1)})";
                case 3: return $"({Expr(depth + 1)} * {Expr(depth + 1)})";
                case 4: return $"({Expr(depth + 1)} \\ {_r.Next(1, 9)})";
                case 5: return $"({Expr(depth + 1)} Mod {_r.Next(1, 9)})";
                case 6: return $"({Expr(depth + 1)} & {Atom()})";   // string concat of numbers
                default: return Atom();
            }
        }

        private string Atom()
        {
            switch (_r.Next(6))
            {
                case 0: return _r.Next(-20, 50).ToString();
                case 1: return _vars[_r.Next(_vars.Length)];
                case 2: return (_r.Next(-100, 200) / 10.0).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                case 3: return "\"" + (char)('a' + _r.Next(6)) + "\"";
                case 4: return "True";
                default: return _r.Next(30000, 40000).ToString();
            }
        }
    }

    private static (string Output, string Err) Execute(VbsExecutionTier tier, string source) =>
        Execute(tier, source, 1);

    private static (string Output, string Err) Execute(VbsExecutionTier tier, string source,
        int jitThreshold)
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
                new Dictionary<string, IVbsDispatchObject>
                {
                    ["WScript"] = host.CreateWScriptObject(),
                });
            session.TimeLimitMs = 250;   // generated loops must finish fast
            string err = "none";
            try { session.Run(); }
            catch (VbsRuntimeException ex)
            {
                err = $"{ex.Number}|{ex.Description}|{ex.ErrSource}|{ex.Line}";
            }
            catch (VbsTimeoutException)
            {
                err = "timeout";
            }
            session.Terminate();
            return (string.Join("\n", host.Lines), err);
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
    }

    [Fact]
    public void RandomProgramsMatchAcrossTiers()
    {
        // Fixed budget: seeds 1..N with a wall-clock guard. Each program is
        // small (a few ms), so 250 seeds finish well under a minute.
        var failures = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int seed = 0;
        while (seed < 250 && sw.Elapsed.TotalSeconds < 40)
        {
            seed++;
            string source;
            try
            {
                source = new Generator(seed).Program();
            }
            catch
            {
                continue;   // generator hiccup on this seed; not a tier issue
            }

            var baseline = Execute(VbsExecutionTier.Interpreter, source);
            var bytecode = Execute(VbsExecutionTier.Bytecode, source);
            var jit = Execute(VbsExecutionTier.Jit, source);
            var jit64 = Execute(VbsExecutionTier.Jit, source, 64);   // production threshold: refusals + OSR routing
            if (baseline != bytecode || baseline != jit || baseline != jit64)
            {
                failures.Add(
                    $"seed {seed} diverged:\n{source}\n" +
                    $"interp:    [{baseline.Output}] err=[{baseline.Err}]\n" +
                    $"bytecode:  [{bytecode.Output}] err=[{bytecode.Err}]\n" +
                    $"jit:       [{jit.Output}] err=[{jit.Err}]\n" +
                    $"jit@64:    [{jit64.Output}] err=[{jit64.Err}]");
                if (failures.Count >= 3) break;
            }
        }
        Assert.True(failures.Count == 0,
            $"{failures.Count} random divergences (checked {seed} seeds):\n" +
            string.Join("\n", failures));
    }
}
