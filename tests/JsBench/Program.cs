// JsBench — Release-mode performance harness for the Retro96 JavaScript
// engine. Measures engine execution time and managed allocations for the
// era's dominant script shapes:
//
//   arithmetic  integer-ish loops (|0 masks, adds, compares)
//   calls       small function call throughput
//   recursion   fib() tree recursion (call-depth pressure)
//   closures    two live closures per loop iteration
//   properties  object property get/set round-trips
//   globals     bare global variable read/write
//   arrays      indexed array reads + writes
//   strings     bounded string building (s += 'x'; substring)
//   dom         DOM-0 wrapper property get/set over document.images/links
//
// Every script returns a checksum; the harness carries an independent C#
// twin of each loop and refuses to report numbers unless the engine result
// matches the twin. Timing covers interpreter.ExecuteString only (parse is
// outside the timer); each timed run gets a fresh scope/interpreter.
//
//   JsBench                          run all, current tier
//   JsBench --tier bytecode          select tier (interpreter|bytecode|jit)
//   JsBench --filter strings         substring filter
//   JsBench --runs 7 --warmup 2       sample counts
//   JsBench --json out.json          machine-readable results
using System.Diagnostics;
using System.Text.Json;
using Retro96;
using Retro96.Engine;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Js;
using Retro96.Engine.Network;

namespace JsBench;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--page" && args.Length > 1)
        {
            // headless page runner: parse an HTML file with the real
            // DOM bindings (the JsPageTests PageHarness shape), execute
            // its inline scripts, print their print() output + the JIT
            // activity counters — DOM-facing probes without the WinForms host.
            var scope = new Retro96.Engine.Js.JsScope();
            Retro96.Engine.Js.JsRuntime.PopulateGlobalScope(scope);
            var canvas = new BrowserCanvas();
            var interp = new Retro96.Engine.Js.JsInterpreter(scope, null, _ => { }, _ => { },
                timeLimitMs: 300_000);
            interp.RegisterRuntimeBuiltins();
            var state = new DocumentBindingsState { Interpreter = interp, Canvas = canvas };
            interp.ElementWrapperHook = e => DomBindings.WrapElement(e, state);
            var output = new System.Text.StringBuilder();
            scope.Define("print", Retro96.Engine.Js.JsValue.FromFunction(
                new Retro96.Engine.Js.JsFunction((self, a) =>
                {
                    output.AppendLine(string.Join(" ", a.Select(x => x.ToJsString())));
                    return Retro96.Engine.Js.JsValue.Undefined;
                }, scope, "print")));
            var errors = new List<string>();
            var document = HtmlParser.Parse(File.ReadAllText(args[1]),
                ParsedUrl.Parse("file://" + Path.GetFullPath(args[1])), new CookieStore(),
                (doc, src, _) =>
                {
                    state.Document = doc;
                    DomBindings.RegisterAll(scope, doc, new NavigationHistory(), canvas, state);
                    interp.RegisterRuntimeBuiltins();
                    try { interp.ExecuteString(src); }
                    catch (Exception ex) { errors.Add(ex.Message); }
                    string written = state.WriteBuffer.ToString();
                    state.WriteBuffer.Clear();
                    return written;
                });
            state.Document = document;
            Console.WriteLine("OUTPUT:");
            Console.WriteLine(output.ToString());
            foreach (var e in errors) Console.WriteLine("SCRIPT ERROR: " + e);
            if (Retro96.Engine.Js.JsEngineOptions.ExecutionTier == JsExecutionTier.Jit)
                Console.WriteLine($"jit: compiled={Retro96.Engine.Js.JsJit.StatCompiled} refused={Retro96.Engine.Js.JsJit.StatRefused} " +
                                  $"attempts={Retro96.Engine.Js.JsJit.StatCompiles} regions={Retro96.Engine.Js.JsJit.StatRegions} " +
                                  $"runs={Retro96.Engine.Js.JsJit.StatCompiledRuns} osr={Retro96.Engine.Js.JsJit.StatOsr}");
            return 0;
        }

        if (args.Length > 0 && args[0] == "--execstats" && args.Length > 1)
        {
            Retro96.Engine.Js.JsVm._opStatsEnabled = true;
        }
        if (args.Length > 0 && args[0] is "--exec" or "--execstats" && args.Length > 1)
        {
            // harness chain: root shell.js + per-dir shell.js (jstests -f order)
            string root = FindRepoRoot();
            string rel = Path.GetRelativePath(Path.Combine(root, "tests/es3-conformance"), Path.GetFullPath(args[1])).Replace('\\', '/');
            var chain = new List<string> { Path.Combine(root, "tests/es3-conformance/shell.js") };
            string[] parts = rel.Split('/');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string dirShell = Path.Combine(root, "tests/es3-conformance", string.Join('/', parts[..(i + 1)]), "shell.js");
                if (File.Exists(dirShell)) chain.Add(dirShell);
            }
            chain.Add(args[1]);

            var scope = new Retro96.Engine.Js.JsScope();
            Retro96.Engine.Js.JsRuntime.PopulateGlobalScope(scope);
            var interp = new Retro96.Engine.Js.JsInterpreter(scope, null, _ => { }, _ => { },
                timeLimitMs: 30_000);
            interp.PropagateTopLevelExceptions = true;
            interp.RegisterRuntimeBuiltins();
            var output = new System.Text.StringBuilder();
            scope.Define("print", Retro96.Engine.Js.JsValue.FromFunction(
                new Retro96.Engine.Js.JsFunction((self, a) =>
                {
                    string text = string.Join(" ", a.Select(x => x.ToJsString()));
                    output.AppendLine(text);
                    return Retro96.Engine.Js.JsValue.Undefined;
                }, scope, "print")));
            try
            {
                foreach (string file in chain)
                    interp.ExecuteString(File.ReadAllText(file));
                Console.WriteLine("OUTPUT:");
                Console.WriteLine(output.ToString());
            }
            catch (Exception ex)
            {
                Console.WriteLine("EXCEPTION: " + ex);
                Console.WriteLine("OUTPUT:");
                Console.WriteLine(output.ToString());
            }
            if (Retro96.Engine.Js.JsVm._opStatsEnabled)
                Retro96.Engine.Js.JsVm.DumpOpStats();
            if (Retro96.Engine.Js.JsEngineOptions.ExecutionTier == JsExecutionTier.Jit)
                Console.WriteLine($"jit: compiled={Retro96.Engine.Js.JsJit.StatCompiled} refused={Retro96.Engine.Js.JsJit.StatRefused} " +
                                  $"attempts={Retro96.Engine.Js.JsJit.StatCompiles} regions={Retro96.Engine.Js.JsJit.StatRegions} " +
                                  $"runs={Retro96.Engine.Js.JsJit.StatCompiledRuns} osr={Retro96.Engine.Js.JsJit.StatOsr}");
            return 0;
        }

        if (args.Length > 0 && args[0] == "--disasm" && args.Length > 1)
        {
            var program = Retro96.Engine.Js.JsParser.Parse(File.ReadAllText(args[1]));
            var code = Retro96.Engine.Js.JsCompiler.CompileProgram(program, false);
            Console.WriteLine(Retro96.Engine.Js.JsBytecode.Disassemble(code));
            DisasmFunctions(code, 0);
            return 0;
        }

        string? filter = null;
        string? jsonPath = null;
        int runs = 5, warmup = 1;
        bool steady = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tier" when i + 1 < args.Length:
                    if (!Enum.TryParse(args[++i], ignoreCase: true, out JsExecutionTier tier))
                    { Console.Error.WriteLine($"unknown tier: {args[i]}"); return 2; }
                    JsEngineOptions.ExecutionTier = tier;
                    break;
                case "--filter" when i + 1 < args.Length: filter = args[++i]; break;
                case "--runs" when i + 1 < args.Length: runs = int.Parse(args[++i]); break;
                case "--warmup" when i + 1 < args.Length: warmup = int.Parse(args[++i]); break;
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--mode" when i + 1 < args.Length:
                    switch (args[++i])
                    {
                        case "cold": steady = false; break;
                        case "steady": steady = true; break;
                        default: Console.Error.WriteLine($"unknown mode: {args[i]}"); return 2;
                    }
                    break;
                default:
                    Console.Error.WriteLine($"unknown argument: {args[i]}");
                    Console.Error.WriteLine("usage: JsBench [--tier interpreter|bytecode|jit] [--mode cold|steady] [--filter s] [--runs n] [--warmup n] [--json path]");
                    return 2;
            }
        }

        if (steady && JsEngineOptions.ExecutionTier == JsExecutionTier.Jit)
        {
            // Steady state by construction: compile on the first warmup call,
            // then every timed call runs already-compiled code with zero
            // parse/compile/tiering inside the measurement.
            JsEngineOptions.JitHotThreshold = 1;
        }

        Console.WriteLine($"JsBench — tier={JsEngineOptions.ExecutionTier} jit-threshold={JsEngineOptions.JitHotThreshold} " +
                          $"mode={(steady ? "steady" : "cold")} runs={runs} warmup={warmup}");
        Console.WriteLine();
        JsJit.ResetStats();

        var results = new List<(string Name, double MedianMs, double MinMs, double MaxMs, double AllocMb)>();
        var benches = new List<Benchmark>
        {
            Benchmarks.Arithmetic(), Benchmarks.Calls(), Benchmarks.Recursion(), Benchmarks.Closures(),
            Benchmarks.Properties(), Benchmarks.Globals(), Benchmarks.Arrays(), Benchmarks.Strings(),
            Benchmarks.Dom(),
        };

        foreach (var bench in benches)
        {
            if (filter != null &&
                !filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(part => bench.Name.Contains(part, StringComparison.OrdinalIgnoreCase)))
                continue;
            var (ok, median, min, max, allocMb) = steady ? RunBenchmarkSteady(bench, runs, warmup) : RunBenchmark(bench, runs, warmup);
            if (!ok)
            {
                Console.WriteLine($"{bench.Name,-12} CHECKSUM MISMATCH — numbers not reported");
                return 1;
            }
            results.Add((bench.Name, median, min, max, allocMb));
            Console.WriteLine($"{bench.Name,-12} {median,9:F2} ms  (min {min,8:F2}  max {max,8:F2})  {allocMb,9:F2} MB");
        }

        Console.WriteLine();
        if (JsEngineOptions.ExecutionTier == JsExecutionTier.Jit)
        {
            // Transparency: these numbers are meaningless if the tier never
            // ran compiled code. The six-silent-refusals bug shipped a 'JIT'
            // that was the VM plus overhead — identical checksums, honest-
            // looking timings, zero compiled instructions executed.
            Console.WriteLine($"jit activity: compiled={JsJit.StatCompiled} refused={JsJit.StatRefused} " +
                              $"small-leaf={JsJit.StatSmallLeaf} attempts={JsJit.StatCompiles} " +
                              $"compiled-runs={JsJit.StatCompiledRuns} osr={JsJit.StatOsr} " +
                              $"spec-regions={JsJit.StatRegions}");
            foreach (var (reason, count) in JsJit.Refusals.OrderByDescending(r => r.Value).Take(10))
                Console.WriteLine($"  refused ×{count}: {reason}");
        }
        Console.WriteLine("All checksums verified against independent C# twins.");

        if (jsonPath != null)
        {
            var payload = results.Select(r => new Dictionary<string, object>
            {
                ["name"] = r.Name,
                ["medianMs"] = Math.Round(r.MedianMs, 3),
                ["minMs"] = Math.Round(r.MinMs, 3),
                ["maxMs"] = Math.Round(r.MaxMs, 3),
                ["allocMb"] = Math.Round(r.AllocMb, 3),
                ["tier"] = JsEngineOptions.ExecutionTier.ToString(),
            });
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"json: {jsonPath}");
        }
        return 0;
    }

    // ─────────────────────────────────────────────────────────────────────

    private static (bool Ok, double Median, double Min, double Max, double AllocMb)
        RunBenchmark(Benchmark bench, int runs, int warmup)
    {
        var setup = bench.MakeSetup;

        for (int w = 0; w < warmup; w++)
        {
            using var warm = setup();
            double got = warm.Interpreter.ExecuteString(bench.Script).ToNumber();
            if (!bench.Verify(got)) return (false, 0, 0, 0, 0);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();

        var samples = new List<double>();
        for (int r = 0; r < runs; r++)
        {
            using var run = setup();
            var sw = Stopwatch.StartNew();
            double got = run.Interpreter.ExecuteString(bench.Script).ToNumber();
            sw.Stop();
            if (!bench.Verify(got)) return (false, 0, 0, 0, 0);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        double allocMb = allocDelta / (1024.0 * 1024.0) / runs;
        samples.Sort();
        double median = samples.Count % 2 == 1
            ? samples[samples.Count / 2]
            : (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2;
        return (true, median, samples[0], samples[^1], allocMb);
    }

    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Steady-state measurement: ONE setup, ONE parse, ONE
    /// compile — then timed calls of the benchmark body through the
    /// engine's own call path. Nothing that belongs to the tiering decision
    /// (parse, bytecode compile, IL emission, delegate creation) is inside
    /// the timed region, so 'jit' numbers here are pure compiled-code
    /// throughput and cannot be flattered or dragged by startup costs.
    /// The body scripts are self-initializing, so every call computes the
    /// same checksum.</summary>
    private static (bool Ok, double Median, double Min, double Max, double AllocMb)
        RunBenchmarkSteady(Benchmark bench, int runs, int warmup)
    {
        using var run = bench.MakeSetup();
        run.Interpreter.ExecuteString(bench.FnScript);
        var fnValue = run.Scope.Get("__benchFn");
        if (fnValue.Type != JsType.Function)
            return (false, 0, 0, 0, 0);
        var fn = fnValue.GetFunction();
        var args = Array.Empty<JsValue>();
        var thisValue = run.Interpreter.GlobalThis();

        // .NET tiered compilation: DynamicMethods (and the engine's own C#
        // helpers) start at tier-0 and only promote to the optimizing
        // compiler after ~30 invocations. Steady state means EVERYTHING
        // warmed — measuring 4 calls captures tier-0 code (verified: the
        // properties shape at 74ms tier-0 vs 21ms tier-1, same emitted IL).
        if (warmup < 40) warmup = 40;
        for (int w = 0; w < warmup; w++)
        {
            double got = run.Interpreter.CallFunction(fn, thisValue, args).ToNumber();
            if (!bench.Verify(got)) return (false, 0, 0, 0, 0);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();

        var samples = new List<double>();
        for (int r = 0; r < runs; r++)
        {
            var sw = Stopwatch.StartNew();
            double got = run.Interpreter.CallFunction(fn, thisValue, args).ToNumber();
            sw.Stop();
            if (!bench.Verify(got)) return (false, 0, 0, 0, 0);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        double allocMb = allocDelta / (1024.0 * 1024.0) / runs;
        samples.Sort();
        double median = samples.Count % 2 == 1
            ? samples[samples.Count / 2]
            : (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2;
        return (true, median, samples[0], samples[^1], allocMb);
    }

    private sealed class BenchInstance : IDisposable
    {
        public JsScope Scope = null!;
        public JsInterpreter Interpreter = null!;

        public void Dispose()
        {
            // Drop engine references deterministically between runs so the
            // allocation meter never charges one benchmark's garbage to
            // another. The DOM setup shares nothing with the pure setup.
            Scope = null!;
            Interpreter = null!;
        }
    }

    private sealed class Benchmark
    {
        public string Name = "";
        public string Script = "";
        /// <summary>Function form for steady mode: defines __benchFn wrapping
        /// the same body and returning the same checksum expression.</summary>
        public string FnScript = "";
        public Func<double, bool> Verify = _ => false;
        public Func<BenchInstance> MakeSetup = () => throw new InvalidOperationException();
    }

    /// <summary>Builds both forms from one source of truth: `body` (the
    /// statements) and `result` (the checksum expression). The program form
    /// ends with the expression as the program completion value; the fn form
    /// returns it.</summary>
    private static Benchmark Pure(string name, string body, string result, double expected) => new()
    {
        Name = name,
        Script = body + "\n" + result + ";",
        FnScript = "function __benchFn(){\n" + body + "\nreturn (" + result + ");\n}",
        Verify = got => Math.Abs(got - expected) < 1e-6 && !double.IsNaN(got),
        MakeSetup = () =>
        {
            var scope = new JsScope();
            JsRuntime.PopulateGlobalScope(scope);
            var instance = new BenchInstance
            {
                Scope = scope,
                Interpreter = new JsInterpreter(scope, null, _ => { }, _ => { },
                    timeLimitMs: 300_000, heapLimitBytes: 1_000_000_000, maxCallDepth: 2000),
            };
            instance.Interpreter.RegisterRuntimeBuiltins();
            return instance;
        },
    };

    private static string FindRepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "tests", "es3-conformance", "ecma")))
                return d.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    private static void DisasmFunctions(Retro96.Engine.Js.JsFunctionCode code, int depth)
    {
        string pad = new(' ', depth * 2);
        foreach (var c in code.Constants)
        {
            if (c is Retro96.Engine.Js.JsFunctionInfo info)
            {
                try
                {
                    var fn = Retro96.Engine.Js.JsCompiler.CompileFunction(info.Body);
                    Console.WriteLine($"{pad}── nested {fn.DebugName} ──");
                    Console.WriteLine(Retro96.Engine.Js.JsBytecode.Disassemble(fn));
                    DisasmFunctions(fn, depth + 1);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{pad}── nested COMPILE ERROR: {ex.Message} ──");
                }
            }
            else if (c is Retro96.Engine.Js.JsCompiler.FuncDeclInfo decl)
            {
                try
                {
                    var fn = Retro96.Engine.Js.JsCompiler.CompileFunction(decl.Body);
                    Console.WriteLine($"{pad}── nested {fn.DebugName} ──");
                    Console.WriteLine(Retro96.Engine.Js.JsBytecode.Disassemble(fn));
                    DisasmFunctions(fn, depth + 1);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{pad}── nested COMPILE ERROR: {ex.Message} ──");
                }
            }
        }
    }

    private static string IntToJs(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static class Benchmarks
    {
        // ── arithmetic: |0 loops ──────────────────────────────────────────
        public const int ArithN = 200_000;

        public static Benchmark Arithmetic()
        {
            int n = ArithN;
            double s = 0;
            for (int i = 0; i < n; i++)
            {
                s = Math.Truncate(s + i * 3.0 - 1.0);
                if (s > 1_000_000) s -= 1_000_000;
            }
            return Pure("arithmetic", $@"
var s = 0;
for (var i = 0; i < {IntToJs(n)}; i++) {{
  s = (s + i * 3 - 1) | 0;
  if (s > 1000000) s = s - 1000000;
}}", "s", s);
        }

        // ── calls: small function throughput ────────────────────────────
        public const int CallsN = 200_000;

        public static Benchmark Calls()
        {
            int n = CallsN;
            double t = 0;
            for (int i = 0; i < n; i++) t = t + i + 1;
            return Pure("calls", $@"
function add3(a, b, c) {{ return a + b + c; }}
var t = 0;
for (var i = 0; i < {IntToJs(n)}; i++) t = add3(t, i, 1);", "t", t);
        }

        // ── recursion: fib tree ──────────────────────────────────────────
        public static Benchmark Recursion()
        {
            const int fibN = 19, reps = 8;
            double fib(int k) => k < 2 ? k : fib(k - 1) + fib(k - 2);
            double expected = fib(fibN) * reps;
            return Pure("recursion", $@"
function fib(n) {{ return n < 2 ? n : fib(n - 1) + fib(n - 2); }}
var r = 0;
for (var k = 0; k < {IntToJs(reps)}; k++) r += fib({IntToJs(fibN)});", "r", expected);
        }

        // ── closures: two live closures per iteration ────────────────────
        public const int ClosureN = 150_000;

        public static Benchmark Closures()
        {
            int n = ClosureN;
            double s = 0;
            for (int i = 0; i < n; i++) s += (2.0 * (i + 1)) + (500_000 - (i + 1));
            return Pure("closures", $@"
function mk(start) {{
  var x = start;
  return function(d) {{ x = x + d; return x; }};
}}
var c1 = mk(0), c2 = mk(500000);
var s = 0;
for (var i = 0; i < {IntToJs(n)}; i++) s += c1(2) + c2(-1);", "s", s);
        }

        // ── properties: object get/set round-trips ──────────────────────
        public const int PropN = 150_000;

        public static Benchmark Properties()
        {
            int n = PropN;
            double a = 1, b = 2, c = 3, s = 0;
            for (int i = 0; i < n; i++)
            {
                a = b + i; b = a - 1; c = b + a; s += c;
            }
            return Pure("properties", $@"
function Pt() {{ this.a = 1; this.b = 2; this.c = 3; }}
var o = new Pt();
var s = 0;
for (var i = 0; i < {IntToJs(n)}; i++) {{
  o.a = o.b + i;
  o.b = o.a - 1;
  o.c = o.b + o.a;
  s += o.c;
}}", "s", s);
        }

        // ── globals: bare global read/write ──────────────────────────────
        public const int GlobalN = 200_000;

        public static Benchmark Globals()
        {
            int n = GlobalN;
            double gv = 1, t = 0;
            for (int i = 0; i < n; i++) { gv = gv + i; t = t + gv; }
            return Pure("globals", $@"
var gv = 1;
var t = 0;
for (var i = 0; i < {IntToJs(n)}; i++) {{ gv = gv + i; t = t + gv; }}", "t", t);
        }

        // ── arrays: indexed reads + writes ───────────────────────────────
        // NOTE: sized so the tree-walker finishes in a few seconds; the
        // per-element cost is dominated by the string-keyed property map
        // (parse + format of every index), which Phase 3 targets.
        public const int ArrayN = 20_000;

        public static Benchmark Arrays()
        {
            const int size = 256;
            int n = ArrayN;
            var arr = new double[size];
            for (int i = 0; i < size; i++) arr[i] = i;
            double s = 0;
            for (int k = 0; k < n; k++)
                for (int i = 0; i < size; i++)
                {
                    s += arr[i];
                    arr[i] = arr[i] + 1;
                }
            return Pure("arrays", $@"
var n = {IntToJs(size)};
var arr = new Array(n);
for (var i = 0; i < n; i++) arr[i] = i;
var s = 0;
for (var k = 0; k < {IntToJs(ArrayN)}; k++)
  for (var i = 0; i < n; i++) {{
    s += arr[i];
    arr[i] = arr[i] + 1;
  }}", "s", s);
        }

        // ── strings: bounded building ────────────────────────────────────
        public const int StringN = 60_000;

        public static Benchmark Strings()
        {
            int n = StringN;
            string s = "";
            double csum = 0;
            for (int i = 0; i < n; i++)
            {
                s += "x";
                if (s.Length > 48) s = s.Substring(1);
                csum += s.Length;
            }
            return Pure("strings", $@"
var s = '';
var csum = 0;
for (var i = 0; i < {IntToJs(n)}; i++) {{
  s += 'x';
  if (s.length > 48) s = s.substring(1);
  csum += s.length;
}}", "csum", csum);
        }

        // ── dom: DOM-0 wrapper loops (live bindings) ─────────────────────
        public const int DomN = 1_500;
        public const int DomImages = 20;
        public const int DomLinks = 12;

        public static Benchmark Dom() => new()
        {
            Name = "dom",
            Script = DomBody + "\ns;",
            FnScript = "function __benchFn(){\n" + DomBody + "\nreturn (s);\n}",
            Verify = got => Math.Abs(got - ExpectedDom()) < 1e-6 && !double.IsNaN(got),
            MakeSetup = MakeDomSetup,
        };

        private const string DomBody = @"
var imgs = document.images;
var links = document.links;
var s = 0;
for (var k = 0; k < 1500; k++) {
  for (var i = 0; i < imgs.length; i++) {
    var w = imgs[i].width;
    imgs[i].width = w;
    s += imgs[i].width;
  }
  for (var i = 0; i < links.length; i++) {
    s += links[i].href.length;
  }
  document.title = 'tick' + (k % 10);
}";

        private static double _domExpected = double.NaN;
        private static double ExpectedDom()
        {
            if (!double.IsNaN(_domExpected)) return _domExpected;
            double widthSum = 0;
            for (int i = 0; i < DomImages; i++) widthSum += 32 + (i % 8);
            double hrefSum = 0;
            for (int i = 0; i < DomLinks; i++) hrefSum += DomHref(i).Length;
            _domExpected = DomN * (widthSum + hrefSum);
            return _domExpected;
        }

        private static string DomHref(int i) => $"http://bench.test/page{i}/index.html";

        private static BenchInstance MakeDomSetup()
        {
            var html = new System.Text.StringBuilder();
            html.Append("<html><head><title>bench</title></head><body>");
            for (int i = 0; i < DomImages; i++)
                html.Append($"<img src=\"http://bench.test/img{i}.gif\" width=\"{32 + (i % 8)}\" height=\"8\" name=\"im{i}\">");
            for (int i = 0; i < DomLinks; i++)
                html.Append($"<a href=\"{DomHref(i)}\">link {i}</a> ");
            html.Append("<form name=\"f\"><input type=\"text\" name=\"q\" value=\"\"></form>");
            html.Append("</body></html>");

            var scope = new JsScope();
            JsRuntime.PopulateGlobalScope(scope);
            var canvas = new BrowserCanvas();
            var interpreter = new JsInterpreter(scope, null, _ => { }, _ => { },
                timeLimitMs: 300_000, heapLimitBytes: 1_000_000_000, maxCallDepth: 2000);
            interpreter.RegisterRuntimeBuiltins();
            var state = new DocumentBindingsState { Interpreter = interpreter, Canvas = canvas };
            interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, state);

            var document = HtmlParser.Parse(html.ToString(),
                ParsedUrl.Parse("http://bench.test/"), new CookieStore());
            state.Document = document;
            DomBindings.RegisterAll(scope, document, new NavigationHistory(), canvas, state);
            interpreter.RegisterRuntimeBuiltins();

            return new BenchInstance { Scope = scope, Interpreter = interpreter };
        }
    }
}
