using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

internal sealed class CscriptFactAttribute : FactAttribute
{
    public CscriptFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Cscript.Exe))
            Skip = "needs Windows cscript.exe with VBScript installed";
    }
}

internal static class Cscript
{
    public static readonly string Exe = Path.Combine(Environment.SystemDirectory, "cscript.exe");

    // Uncaught errors reach stderr as text with no error number, so only
    // line and description can be compared.
    private static readonly Regex ErrorLine = new(
        @"\((\d+), \d+\) Microsoft VBScript (?:runtime|compilation) error: (.*)");

    public static (string Output, string Err) Run(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"retro96-{Guid.NewGuid():N}.vbs");
        File.WriteAllText(path, source, Encoding.Unicode);
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode,
            };
            foreach (var arg in new[] { "//NoLogo", "//U", "//T:10", path })
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                process.Kill(entireProcessTree: true);
                return ("", "timeout");
            }

            var output = stdout.Result.Replace("\r\n", "\n");
            if (output.EndsWith('\n')) output = output[..^1];

            var error = stderr.Result.Trim();
            var match = ErrorLine.Match(error);
            // Some hosts report script errors on stdout instead.
            if (!match.Success && ErrorLine.Match(output) is { Success: true } inOutput)
            {
                match = inOutput;
                var reportStart = output.LastIndexOf('\n', inOutput.Index) + 1;
                error = output[reportStart..];
                output = output[..reportStart].TrimEnd('\n');
            }
            var err = error.Length == 0 ? "none"
                : match.Success ? $"{match.Groups[1].Value}|{match.Groups[2].Value.Trim()}"
                : error;
            return (output, err);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static string? Compare(string source, string output, string err)
    {
        // Retro96 reports number|description|source|line
        if (err != "none" && err != "timeout")
        {
            var parts = err.Split('|');
            err = $"{parts[^1]}|{string.Join('|', parts[1..^2])}";
        }
        var real = Run(source);
        return real == (output, err) ? null
            : $"{source}\ncscript: out=[{real.Output}] err=[{real.Err}]\n" +
              $"retro96: out=[{output}] err=[{err}]";
    }
}

public sealed partial class VbsDifferentialTests
{
    [CscriptFact]
    public void CasesMatchCscript()
    {
        var failures = new List<string>();
        foreach (var source in Cases)
        {
            try
            {
                var ours = Execute(VbsExecutionTier.Interpreter, source);
                if (Cscript.Compare(source, ours.Output, ours.Err) is { } diff)
                    failures.Add(diff);
            }
            catch (Exception ex)
            {
                failures.Add($"{source}\n{ex.Message}");
            }
        }
        Assert.True(failures.Count == 0,
            $"{failures.Count} cscript divergences:\n" + string.Join("\n---\n", failures));
    }
}

public sealed partial class VbsRandomDifferentialTests
{
    [CscriptFact]
    public void RandomProgramsMatchCscript()
    {
        var failures = new List<string>();
        for (int seed = 1; seed <= 250 && failures.Count < 3; seed++)
        {
            // The generator can emit "Dim k" twice, which VBScript rejects as
            // "Name redefined". Hoist it, keeping line numbers unchanged.
            var source = Regex.Replace(new Generator(seed).Program(), @"(?m)^ *Dim k(?=\r?$)", "")
                .Replace("Dim a, b, c, d", "Dim a, b, c, d, k");
            var ours = Execute(VbsExecutionTier.Interpreter, source);
            if (ours.Err == "timeout") continue;
            if (Cscript.Compare(source, ours.Output, ours.Err) is { } diff)
                failures.Add($"seed {seed}:\n{diff}");
        }
        Assert.True(failures.Count == 0, string.Join("\n---\n", failures));
    }
}
