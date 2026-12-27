// VbsBench — Release-mode performance harness for the Retro96 VBScript 5.0
// engine, built around VBScript's own feature shapes (not a port of JsBench):
//
//   numeric   Integer/Long/Double arithmetic with \, Mod, ^ (operator cost)
//   byref     Sub/Function call throughput with ByRef + ByVal arguments
//   arrays    fixed 2D arrays, nested loops, UBound, For Each
//   redim     ReDim Preserve growth loops
//   strings   &, Mid, InStr, Replace, Split, Join
//   classes   Property Get/Let, methods, With, New, Class_Terminate
//   branches  Select Case (lists, To, Else), And/Or conditions (no short-circuit)
//   errors    On Error Resume Next with errors raised
//   errors2   On Error Resume Next, no errors raised (guard cost only)
//   dynamic   Eval + Execute + ExecuteGlobal in the loop
//   builtins  conversions (CInt/CLng/CDbl/CStr), RegExp, date parts
//   dom       host-object property get/set and method calls
//   cold      one-shot script: parse + create + run + teardown per iteration
//             (the case where compile time counts against the JIT)
//
// Every case computes a checksum that must match an independent C# twin
// before any timing is reported. Steady-state timing covers session.Call /
// session.Run only — parse is outside the timer; the cold case times the
// whole pipeline on purpose.
//
//   VbsBench                                  run all, current tier
//   VbsBench --tier jit                       select tier (interpreter|bytecode|jit)
//   VbsBench --tier all                       fair 3-way comparison: every case
//                                           runs on all three tiers, interleaved
//                                           round-robin so environment drift
//                                           (CPU contention, runtime deopt) hits
//                                           every tier equally; min of rounds wins
//   VbsBench --filter strings                 substring filter
//   VbsBench --runs 7 --warmup 40             sample counts
//   VbsBench --rounds 3                       rounds per tier in --tier all
//   VbsBench --json out.json                  machine-readable results
using System.Diagnostics;
using System.Text.Json;
using Retro96.Engine.Vbs;

namespace VbsBench;

public static class Program
{
    public static int Main(string[] args)
    {
        string? tier = null, filter = null, jsonPath = null;
        int runs = 7, warmup = 40, rounds = 3;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tier" when i + 1 < args.Length: tier = args[++i]; break;
                case "--filter" when i + 1 < args.Length: filter = args[++i]; break;
                case "--runs" when i + 1 < args.Length: runs = int.Parse(args[++i]); break;
                case "--warmup" when i + 1 < args.Length: warmup = int.Parse(args[++i]); break;
                case "--rounds" when i + 1 < args.Length: rounds = int.Parse(args[++i]); break;
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                default:
                    Console.WriteLine($"unknown argument: {args[i]}");
                    return 2;
            }
        }
        bool allTiers = tier == "all";
        if (tier != null && !allTiers)
            Environment.SetEnvironmentVariable("RETRO96_VBS_TIER", tier);

        var cases = BuildCases();
        if (!string.IsNullOrEmpty(filter))
            cases = cases.Where(c => c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (cases.Count == 0) { Console.WriteLine("no cases matched"); return 2; }

        // Warm the engine's static tables once so the first case doesn't pay
        // for class-constructor costs inside its timing.
        VbsEngine.Compile("Dim x\nx = 1");

        if (allTiers)
            return RunAllTiers(cases, runs, warmup, rounds, jsonPath);

        Console.WriteLine($"tier={Environment.GetEnvironmentVariable("RETRO96_VBS_TIER") ?? "interpreter"} " +
                          $"runs={runs} warmup={warmup}");
        Console.WriteLine($"{"case",-12} {"median ms",10} {"min ms",10} {"max ms",10} {"alloc/run",12}  verified");
        Console.WriteLine(new string('-', 66));

        var results = new List<(string Name, double Median, double Min, double Max, double Alloc, bool Ok)>();
        foreach (var c in cases)
        {
            var (ok, median, min, max, alloc) = c.Cold ? RunCold(c, runs) : RunSteady(c, runs, warmup);
            results.Add((c.Name, median, min, max, alloc, ok));
            Console.WriteLine($"{c.Name,-12} {median,10:0.000} {min,10:0.000} {max,10:0.000} {alloc,10:0.00}MB  {(ok ? "ok" : "FAILED")}");
        }
        bool allOk = results.All(r => r.Ok);
        Console.WriteLine(allOk
            ? "All checksums verified against independent C# twins."
            : "CHECKSUM MISMATCH — numbers above are NOT valid.");

        if (jsonPath != null)
        {
            var payload = results.Select(r => new Dictionary<string, object>
            {
                ["name"] = r.Name,
                ["medianMs"] = Math.Round(r.Median, 3),
                ["minMs"] = Math.Round(r.Min, 3),
                ["maxMs"] = Math.Round(r.Max, 3),
                ["allocMb"] = Math.Round(r.Alloc, 3),
                ["tier"] = Environment.GetEnvironmentVariable("RETRO96_VBS_TIER") ?? "interpreter",
                ["verified"] = r.Ok,
            });
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"json: {jsonPath}");
        }
        return allOk ? 0 : 1;
    }

    // ── fair 3-way comparison ─────────────────────────────────────────
    //
    // Machine-level noise (other tenants, CPU migration, the runtime
    // deoptimising when it sees fewer processors) can slow a WHOLE process
    // by 2-5x, which makes separate `--tier X` invocations incomparable.
    // This mode measures all three tiers on every case inside ONE process,
    // interleaved round-robin with rotating order, and keeps the MIN
    // median per tier — the least-contaminated sample each tier achieved
    // under identical conditions. Speedups are ratios of those minima.
    private static int RunAllTiers(List<BenchCase> cases, int runs, int warmup, int rounds,
        string? jsonPath)
    {
        if (runs < 5) runs = 5;
        if (rounds < 2) rounds = 2;
        var tiers = new[]
        {
            (Tier: VbsExecutionTier.Interpreter, Name: "interp"),
            (Tier: VbsExecutionTier.Bytecode, Name: "bytecode"),
            (Tier: VbsExecutionTier.Jit, Name: "jit"),
        };
        Console.WriteLine($"tier=all (interleaved, min of {rounds} rounds) " +
                          $"runs={runs} warmup={warmup}");
        Console.WriteLine(
            $"{"case",-10} {"interp ms",10} {"bytecode",10} {"jit ms",10} {"vm×int",8} {"jit×int",8} {"jit×vm",8}  verified");
        Console.WriteLine(new string('-', 78));

        var savedTier = VbsTierOptions.ExecutionTier;
        var savedThreshold = VbsTierOptions.JitHotThreshold;
        var jsonRows = new List<Dictionary<string, object>>();
        bool allOk = true;
        try
        {
            foreach (var c in cases)
            {
                VbsJit.ResetStats();
                VbsCompileStats.Reset();
                var best = new double[tiers.Length];
                var bestAlloc = new double[tiers.Length];
                bool ok = true;
                for (int r = 0; r < rounds && ok; r++)
                {
                    for (int k = 0; k < tiers.Length; k++)
                    {
                        // rotate the starting tier each round so ordering
                        // effects (heap state, runtime warmup) even out
                        var t = tiers[(k + r) % tiers.Length].Tier;
                        VbsTierOptions.ExecutionTier = t;
                        var res = c.Cold ? RunCold(c, runs) : RunSteady(c, runs, warmup);
                        if (!res.Ok) { ok = false; break; }
                        int idx = Array.FindIndex(tiers, x => x.Tier == t);
                        if (best[idx] == 0 || res.Median < best[idx])
                        {
                            best[idx] = res.Median;
                            bestAlloc[idx] = res.Alloc;
                        }
                    }
                }
                VbsTierOptions.ExecutionTier = savedTier;
                if (!ok)
                {
                    allOk = false;
                    Console.WriteLine($"{c.Name,-10} CHECKSUM FAILED");
                    continue;
                }
                double vi = best[0], vb = best[1], vj = best[2];
                string Ratio(double a, double b) =>
                    b <= 0 ? "  n/a" : (a / b).ToString("0.00") + "×";
                Console.WriteLine($"{c.Name,-10} {vi,10:0.000} {vb,10:0.000} {vj,10:0.000} " +
                                  $"{Ratio(vi, vb),8} {Ratio(vi, vj),8} {Ratio(vb, vj),8}  ok");
                if (Environment.GetEnvironmentVariable("VBSBENCH_STATS") == "1")
                {
                    Console.WriteLine($"           [vm compiled={VbsCompileStats.StatCompiled} " +
                        $"refused={VbsCompileStats.StatRefused} | jit compiled={VbsJit.StatCompiled} " +
                        $"refused={VbsJit.StatRefused} runs={VbsJit.StatCompiledRuns} osr={VbsJit.StatOsr}]");
                    foreach (var kv in VbsCompileStats.Refusals)
                        Console.WriteLine($"             refuse: {kv.Key} x{kv.Value}");
                }
                jsonRows.Add(new Dictionary<string, object>
                {
                    ["name"] = c.Name,
                    ["interpMs"] = Math.Round(vi, 3),
                    ["bytecodeMs"] = Math.Round(vb, 3),
                    ["jitMs"] = Math.Round(vj, 3),
                    ["vmSpeedup"] = vi > 0 ? Math.Round(vi / vb, 2) : 0,
                    ["jitSpeedup"] = vi > 0 ? Math.Round(vi / vj, 2) : 0,
                    ["allocInterpMb"] = Math.Round(bestAlloc[0], 3),
                    ["allocBytecodeMb"] = Math.Round(bestAlloc[1], 3),
                    ["allocJitMb"] = Math.Round(bestAlloc[2], 3),
                });
            }
        }
        finally
        {
            VbsTierOptions.ExecutionTier = savedTier;
            VbsTierOptions.JitHotThreshold = savedThreshold;
        }
        Console.WriteLine(allOk
            ? "All checksums verified against independent C# twins on every tier."
            : "CHECKSUM MISMATCH — numbers above are NOT valid.");
        Console.WriteLine("vm×int / jit×int / jit×vm: speedup (>1 = the right-hand tier is faster).");
        if (jsonPath != null)
        {
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(jsonRows,
                new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"json: {jsonPath}");
        }
        return allOk ? 0 : 1;
    }

    // ── harness ──────────────────────────────────────────────────────────

    private sealed class RecordingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
    }

    /// <summary>Steady-state: ONE parse, ONE session (globals initialized by
    /// Run once), then timed calls of the Bench function. Tiering costs
    /// (bytecode compile, IL emission) sit outside the timer — this measures
    /// throughput only. Warmup is forced to at least 40 calls so the CLR's
    /// own tiered compilation of engine helpers settles first.</summary>
    private static (bool Ok, double Median, double Min, double Max, double Alloc)
        RunSteady(BenchCase c, int runs, int warmup)
    {
        if (warmup < 40) warmup = 40;
        var script = VbsEngine.Compile(c.Source);
        var host = new RecordingHost();
        var named = new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() };
        if (c.HostObject != null) named["host"] = c.HostObject();
        using var session = new VbsSession(script, host, named);
        session.Run();

        for (int w = 0; w < warmup; w++)
            if (!c.Verify(session.Call("Bench"))) return (false, 0, 0, 0, 0);

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();

        var samples = new List<double>();
        for (int r = 0; r < runs; r++)
        {
            var sw = Stopwatch.StartNew();
            var got = session.Call("Bench");
            sw.Stop();
            if (!c.Verify(got)) return (false, 0, 0, 0, 0);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        return (true, Median(samples), samples.Min(), samples.Max(), allocDelta / 1048576.0 / runs);
    }

    /// <summary>Cold pipeline: parse + session + run + teardown, a fresh one
    /// per iteration — the shape where JIT compile time can lose to the
    /// interpreter. The checksum is echoed by the script itself.</summary>
    private static (bool Ok, double Median, double Min, double Max, double Alloc)
        RunCold(BenchCase c, int runs)
    {
        for (int w = 0; w < 3; w++)
        {
            var host = new RecordingHost();
            using var s = VbsSession.Create(c.Source, host,
                new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            s.Run();
            s.Terminate();
            if (!c.VerifyOutput(host.Lines)) return (false, 0, 0, 0, 0);
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();

        var samples = new List<double>();
        for (int r = 0; r < runs; r++)
        {
            var host = new RecordingHost();
            var sw = Stopwatch.StartNew();
            var script = VbsEngine.Compile(c.Source);
            using var session = new VbsSession(script, host,
                new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
            session.Run();
            session.Terminate();
            sw.Stop();
            if (!c.VerifyOutput(host.Lines)) return (false, 0, 0, 0, 0);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        return (true, Median(samples), samples.Min(), samples.Max(), allocDelta / 1048576.0 / runs);
    }

    private static double Median(List<double> samples)
    {
        samples.Sort();
        return samples.Count % 2 == 1
            ? samples[samples.Count / 2]
            : (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2;
    }

    // ── cases ────────────────────────────────────────────────────────────

    private sealed class BenchCase
    {
        public string Name = "";
        public string Source = "";
        public bool Cold;
        public Func<VbsVariant, bool> Verify = _ => false;
        public Func<List<string>, bool> VerifyOutput = _ => false;
        public Func<IVbsDispatchObject>? HostObject;
    }

    private sealed class BenchHostObject : IVbsDispatchObject
    {
        public long Value;
        public bool Flag = true;

        public string VbsTypeName => "BenchHost";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "value": value = VbsVariant.Of(Value); return true;
                case "flag": value = VbsVariant.Of(Flag); return true;
                default: value = default; return false;
            }
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("Value", StringComparison.OrdinalIgnoreCase))
            {
                Value = value.ToLongMath();
                return true;
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            if (name.Equals("Double", StringComparison.OrdinalIgnoreCase) && args.Length == 1)
            {
                result = VbsVariant.Of(args[0].ToLongMath() * 2);
                return true;
            }
            result = default;
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result) { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items) { items = Array.Empty<VbsVariant>(); return false; }
    }

    private static List<BenchCase> BuildCases()
    {
        var list = new List<BenchCase>();

        // numeric — Integer/Long/Double arithmetic with \, Mod, ^
        {
            double total = 0, big = 100000;
            for (int i = 1; i <= 3000; i++)
            {
                long a = i * 3L + 7;
                total += a / 5;
                total += a % 7;
                total += (long)big / 1000;
                double d = Math.Pow(i, 0.5);
                total += d - Math.Floor(d);
                if (total > 500000) total -= 100000;
            }
            double expected = total;
            list.Add(new BenchCase
            {
                Name = "numeric",
                Source = @"Function Bench
  Dim i, a, total, big, d
  total = 0
  big = 100000
  For i = 1 To 3000
    a = i * 3 + 7
    total = total + a \ 5
    total = total + a Mod 7
    total = total + big \ 1000
    d = i ^ 0.5
    total = total + d - Int(d)
    If total > 500000 Then total = total - 100000
  Next
  Bench = CDbl(total)
End Function",
                Verify = v => v.Type == VbVarType.Double && v.AsDouble() == expected,
            });
        }

        // byref — Sub/Function calls with ByRef and ByVal arguments
        // (Twice's ByRef parameter n mutates the caller's a: a += 10 per call)
        {
            long a = 0, b = 0, c = 0, t = 0;
            for (int i = 1; i <= 2000; i++)
            {
                a += 1; b += 2;          // Bump x, y (ByRef write-back)
                a += 10;                 // Twice(a): n = n + 10 writes back
                t += a * 2 + c;          // t + Twice(a) + c   (c ByVal: never changes)
            }
            long expected = t;
            list.Add(new BenchCase
            {
                Name = "byref",
                Source = @"Sub Bump(x, y, ByVal z)
  x = x + 1
  y = y + 2
  z = z + 3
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
  For i = 1 To 2000
    Bump a, b, c
    t = t + Twice(a) + c
  Next
  Bench = t
End Function",
                Verify = v => v.Type is VbVarType.Integer or VbVarType.Long && v.ToLongMath() == expected,
            });
        }

        // arrays — fixed 2D, nested loops, UBound, For Each
        // (flat is only written; the For Each subtracts 1 per element)
        {
            long t = 0;
            for (int i = 0; i <= 9; i++)
                for (int j = 0; j <= 19; j++)
                    t += i * 20 + j;
            for (int i = 0; i <= 99; i++) t -= 1;
            long expected = t;
            list.Add(new BenchCase
            {
                Name = "arrays",
                Source = @"Function Bench
  Dim a(9, 19), flat(99), i, j, t, x
  t = 0
  For i = 0 To 9
    For j = 0 To 19
      a(i, j) = i * 20 + j
    Next
  Next
  For i = 0 To 99
    flat(i) = i * 3
  Next
  For i = 0 To UBound(a, 1)
    For j = 0 To UBound(a, 2)
      t = t + a(i, j)
    Next
  Next
  For Each x In flat
    t = t - 1
  Next
  Bench = t
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // redim — ReDim Preserve growth
        {
            long t = 0;
            for (int i = 1; i <= 300; i++) t += (long)(i * i) % 97;
            long expected = t + 300;
            list.Add(new BenchCase
            {
                Name = "redim",
                Source = @"Function Bench
  Dim a(), i, t
  t = 0
  For i = 1 To 300
    ReDim Preserve a(i)
    a(i) = i * i
    t = t + a(i) Mod 97
  Next
  Bench = t + UBound(a)
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // strings — &, Mid, InStr, Replace, Split, Join
        {
            string s = "abcde";
            long t = 0;
            for (int i = 1; i <= 300; i++)
            {
                s = s + s.Substring(1, 3);
                if (s.Length > 40) s = s.Substring(s.Length - 20);
                t += s.IndexOf("cd", StringComparison.Ordinal) + 1;
                t += s.IndexOf("de", 1, StringComparison.Ordinal) + 1;
                s = s.Replace("bc", "cb");
            }
            for (int i = 1; i <= 100; i++)
                s = string.Join("-", s.Split('c'));
            string expected = t + "/" + s;
            list.Add(new BenchCase
            {
                Name = "strings",
                Source = @"Function Bench
  Dim s, i, t, parts
  s = ""abcde""
  t = 0
  For i = 1 To 300
    s = s & Mid(s, 2, 3)
    If Len(s) > 40 Then s = Right(s, 20)
    t = t + InStr(s, ""cd"")
    t = t + InStr(2, s, ""de"")
    s = Replace(s, ""bc"", ""cb"")
  Next
  For i = 1 To 100
    parts = Split(s, ""c"")
    s = Join(parts, ""-"")
  Next
  Bench = t & ""/"" & s
End Function",
                Verify = v => v.Type == VbVarType.String && v.AsString() == expected,
            });
        }

        // classes — Property Get/Let, methods, With, New, Class_Terminate
        {
            long t = 0;
            for (int i = 1; i <= 300; i++)
            {
                long val = i;        // .Value = i
                long bumped = val + 2;
                t += bumped + bumped;   // .Bump(2) + .Value
            }
            long expected = t + 300;    // + TermCount (300 terminates)
            list.Add(new BenchCase
            {
                Name = "classes",
                Source = @"Dim TermCount
Class Counter
  Private mValue
  Public Property Get Value
    Value = mValue
  End Property
  Public Property Let Value(v)
    mValue = v
  End Property
  Public Function Bump(n)
    mValue = mValue + n
    Bump = mValue
  End Function
  Private Sub Class_Terminate
    TermCount = TermCount + 1
  End Sub
End Class
Function Bench
  Dim c, i, t
  TermCount = 0
  t = 0
  For i = 1 To 300
    Set c = New Counter
    With c
      .Value = i
      t = t + .Bump(2) + .Value
    End With
    Set c = Nothing
  Next
  Bench = t + TermCount
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // branches — Select Case (list, To, Else), And/Or (no short-circuit)
        {
            long t = 0;
            for (int i = 1; i <= 2000; i++)
            {
                long x = i % 10;
                t += x is 0 or 1 or 2 ? 1 : x is >= 3 and <= 5 ? 2 : 3;
                if (x > 5 && i < 1900) t += 4;
                if (x == 3 || x == 7) t += 8;
            }
            long expected = t;
            list.Add(new BenchCase
            {
                Name = "branches",
                Source = @"Function Bench
  Dim i, t, x
  t = 0
  For i = 1 To 2000
    x = i Mod 10
    Select Case x
      Case 0, 1, 2
        t = t + 1
      Case 3 To 5
        t = t + 2
      Case Else
        t = t + 3
    End Select
    If x > 5 And i < 1900 Then t = t + 4
    If x = 3 Or x = 7 Then t = t + 8
  Next
  Bench = t
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // errors — On Error Resume Next with errors raised
        {
            long t = 0;
            for (int i = 1; i <= 3000; i++)
            {
                t += 1;
                // CDbl("x") -> error 13, statement skipped
                // 1 \ (i Mod 3): i%3==0 -> error 11 (skipped);
                // i%3==1 -> 1\1=1; i%3==2 -> 1\2=0
                if (i % 3 == 1) t += 1;
            }
            string expected = t + ":11";
            list.Add(new BenchCase
            {
                Name = "errors",
                Source = @"Function Bench
  Dim i, t
  t = 0
  On Error Resume Next
  For i = 1 To 3000
    t = t + 1
    t = t + CDbl(""x"")
    t = t + 1 \ (i Mod 3)
  Next
  Bench = t & "":"" & Err.Number
End Function",
                Verify = v => v.Type == VbVarType.String && v.AsString() == expected,
            });
        }

        // errors2 — On Error Resume Next, no errors raised (guard cost only)
        {
            long t = 0;
            for (int i = 1; i <= 3000; i++)
            {
                t += 1;
                if (i % 3 == 0) t += 2;
            }
            long expected = t;
            list.Add(new BenchCase
            {
                Name = "errors2",
                Source = @"Function Bench
  Dim i, t
  t = 0
  On Error Resume Next
  For i = 1 To 3000
    t = t + 1
    If i Mod 3 = 0 Then t = t + 2
  Next
  Bench = t
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // dynamic — Eval + Execute + ExecuteGlobal inside the loop
        {
            double t = 0;
            double x = 5;
            for (int i = 1; i <= 400; i++)
            {
                t += x + i;
                x += 1;
            }
            double expected = t + x + 400;   // + gCount
            list.Add(new BenchCase
            {
                Name = "dynamic",
                Source = @"Dim gCount
Function Bench
  Dim i, t, x
  gCount = 0
  t = 0
  x = 5
  For i = 1 To 400
    t = t + Eval(""x + "" & i)
    Execute ""x = x + 1""
    ExecuteGlobal ""gCount = gCount + 1""
  Next
  Bench = t + x + gCount
End Function",
                Verify = v => v.ToDoubleMath() == expected,
            });
        }

        // builtins — conversions, RegExp, date parts
        {
            long t = 0;
            for (int i = 1; i <= 300; i++)
            {
                t += int.Parse("12" + (i % 10));
                t += (long)i * 100000;
                t += Math.Abs(-i) + (long)Math.Truncate(i / 2.0) + (long)Math.Floor(i / 2.0);
                string s = (i % 7).ToString();
                t += s.Length + 65;      // Len(s) + Asc("A")
            }
            for (int i = 1; i <= 200; i++)
            {
                t += 2;                  // m.Count for "a(b+)c" over "xabcbc yabbbc"
                t += 1;                  // re.Test("zzabc") = True
            }
            t += 15 + 1 + 2020;          // Day/Month/Year of #1/15/2020#
            long expected = t;
            list.Add(new BenchCase
            {
                Name = "builtins",
                Source = @"Function Bench
  Dim i, t, re, m, s
  t = 0
  For i = 1 To 300
    t = t + CInt(""12"" & (i Mod 10))
    t = t + CLng(i * 100000)
    t = t + Abs(-i) + Fix(i / 2) + Int(i / 2)
    s = CStr(i Mod 7)
    t = t + Len(s) + Asc(""A"")
  Next
  Set re = New RegExp
  re.Pattern = ""a(b+)c""
  re.Global = True
  For i = 1 To 200
    Set m = re.Execute(""xabcbc yabbbc"")
    t = t + m.Count
    If re.Test(""zzabc"") Then t = t + 1
  Next
  t = t + Day(#1/15/2020#) + Month(#1/15/2020#) + Year(#1/15/2020#)
  Bench = t
End Function",
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // dom — host-object property get/set and method calls
        {
            long t = 0;
            long hostValue = 0;
            for (int i = 1; i <= 1500; i++)
            {
                hostValue += 1;
                t += i * 2;         // host.Double(i)
                t += 1;             // host.Flag
            }
            long expected = t + hostValue;
            list.Add(new BenchCase
            {
                Name = "dom",
                Source = @"Function Bench
  Dim i, t
  t = 0
  host.Value = 0
  For i = 1 To 1500
    host.Value = host.Value + 1
    t = t + host.Double(i)
    If host.Flag Then t = t + 1
  Next
  Bench = t + host.Value
End Function",
                HostObject = () => new BenchHostObject(),
                Verify = v => v.ToLongMath() == expected,
            });
        }

        // cold — one-shot script; parse + create + run + teardown per iteration
        {
            long x = 0;
            for (int i = 1; i <= 30; i++) x += i + 2;
            string expected = x.ToString();
            list.Add(new BenchCase
            {
                Name = "cold",
                Cold = true,
                Source = @"Function Add(a, b)
  Add = a + b
End Function
Dim x, i
x = 0
For i = 1 To 30
  x = x + Add(i, 2)
Next
WScript.Echo x",
                VerifyOutput = lines => lines.Count == 1 && lines[0] == expected,
            });
        }

        return list;
    }
}
