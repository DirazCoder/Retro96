using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Retro96.Engine.Vbs;
using Xunit;
using Xunit.Abstractions;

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

    // ERROR_VIRUS_INFECTED. Antivirus sometimes flags a generated script and
    // cscript then refuses to load it. Windows localizes the text.
    public static readonly string AntivirusBlock = new Win32Exception(225).Message.Trim();

    // The two engines name different things after these errors (a variable on
    // one side, its value on the other), so that suffix is not compared.
    private static string Normalize(string description) =>
        Regex.Replace(description.Trim(), @"^(Type mismatch|Overflow): '.*'$", "$1");

    public static (string Output, string Err) Run(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"retro96-{Guid.NewGuid():N}.vbs");
        var outPath = path + ".out";
        var errPath = path + ".err";
        File.WriteAllText(path, source, Encoding.Unicode);
        try
        {
            // //U is documented for output redirected to a file. Reading it
            // through a .NET pipe came back empty for every script.
            var psi = new ProcessStartInfo("cmd.exe",
                $"/d /s /c \"\"{Exe}\" //NoLogo //U //T:10 \"{path}\" > \"{outPath}\" 2> \"{errPath}\"\"")
            {
                UseShellExecute = false,
            };

            using var process = Process.Start(psi)!;
            if (!process.WaitForExit(15_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return ("", "timeout");
            }

            var output = File.ReadAllText(outPath, Encoding.Unicode).Replace("\r\n", "\n");
            if (output.EndsWith('\n')) output = output[..^1];

            var error = File.ReadAllText(errPath, Encoding.Unicode).Trim();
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
                : match.Success ? $"{match.Groups[1].Value}|{Normalize(match.Groups[2].Value)}"
                : error;
            return (output, err);
        }
        finally
        {
            File.Delete(path);
            File.Delete(outPath);
            File.Delete(errPath);
        }
    }

    // Fails once with a clear cause instead of once per case.
    public static void AssertCapturesOutput() =>
        Assert.Equal(("ok", "none"), Run("WScript.Echo \"ok\""));

    public static string? Compare(string source, string output, string err)
    {
        // Retro96 reports number|description|source|line
        if (err != "none" && err != "timeout")
        {
            var parts = err.Split('|');
            err = $"{parts[^1]}|{Normalize(string.Join('|', parts[1..^2]))}";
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
        Cscript.AssertCapturesOutput();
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
    private readonly ITestOutputHelper _log;

    public VbsRandomDifferentialTests(ITestOutputHelper log) => _log = log;

    [CscriptFact]
    public void RandomProgramsMatchCscript()
    {
        Cscript.AssertCapturesOutput();
        var failures = new List<string>();
        var blockedSeeds = new List<int>();
        for (int seed = 1; seed <= 250 && failures.Count < 3; seed++)
        {
            // The generator can emit "Dim k" twice, which VBScript rejects as
            // "Name redefined". Hoist it, keeping line numbers unchanged.
            var source = Regex.Replace(new Generator(seed).Program(), @"(?m)^ *Dim k(?=\r?$)", "")
                .Replace("Dim a, b, c, d", "Dim a, b, c, d, k");
            var ours = Execute(VbsExecutionTier.Interpreter, source);
            if (ours.Err == "timeout") continue;
            if (Cscript.Compare(source, ours.Output, ours.Err) is not { } diff) continue;
            if (diff.Contains(Cscript.AntivirusBlock))
                blockedSeeds.Add(seed);
            else
                failures.Add($"seed {seed}:\n{diff}");
        }
        var blocked = $"antivirus blocked seeds: {string.Join(", ", blockedSeeds)}";
        if (blockedSeeds.Count > 0) _log.WriteLine(blocked);
        Assert.True(failures.Count == 0, string.Join("\n---\n", failures));
        // A few false positives are tolerable; many would leave nothing compared.
        Assert.True(blockedSeeds.Count <= 5, blocked);
    }
}
