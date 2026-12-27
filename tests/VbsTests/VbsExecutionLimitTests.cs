using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>Engine execution limits: the loop back-edge / call countdown
/// with its time check. All tiers (interpreter today, VM and JIT later)
/// share the same budget.</summary>
public sealed class VbsExecutionLimitTests
{
    private sealed class NullHost : SandboxedVbsHost { }

    [Fact]
    public void InfiniteDoLoopIsCutOff()
    {
        using var session = VbsSession.Create("Dim x\nx = 0\nDo\n  x = x + 1\nLoop\n", new NullHost());
        SetTimeLimit(session, 250);
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
        Assert.Contains("timed out", error!.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InfiniteWhileWendIsCutOff()
    {
        using var session = VbsSession.Create("While True\nWend\n", new NullHost());
        SetTimeLimit(session, 250);
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void InfiniteForIsCutOff()
    {
        // For with Step 0 never advances the control variable.
        using var session = VbsSession.Create(
            "Dim i, t\nt = 0\nFor i = 2 To 3 Step 0\n  t = t + 1\nNext\n", new NullHost());
        SetTimeLimit(session, 250);
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void InfiniteForEachIsNotPossibleButRecursionIsCutByDepth()
    {
        // Deep recursion hits the call-depth / stack guard (error 28), not
        // the timeout — but the countdown still ticks on every call entry.
        using var session = VbsSession.Create(
            "Function R(n)\n  R = R(n + 1)\nEnd Function\nDim x\nx = R(1)\n", new NullHost());
        SetTimeLimit(session, 60_000);
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
        Assert.Equal(28, error!.Number);
    }

    [Fact]
    public void TimeoutIsNotSwallowedByResumeNext()
    {
        using var session = VbsSession.Create(
            "On Error Resume Next\nDo\nLoop\nWScript.Echo \"unreachable\"\n", new NullHost());
        SetTimeLimit(session, 250);
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
        Assert.Contains("timed out", error!.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LongButFiniteLoopsFinish()
    {
        // A few million iterations in well under the budget.
        using var session = VbsSession.Create(
            "Dim i, t\nt = 0\nFor i = 1 To 2000000\n  t = t + 1\nNext\n",
            new NullHost());
        SetTimeLimit(session, 60_000);
        Assert.True(session.TryRun(out var error), error?.ToString());
    }

    /// <summary>The interpreter's time budget is host-configurable; the
    /// session facade forwards to it.</summary>
    private static void SetTimeLimit(VbsSession session, int ms) =>
        session.TimeLimitMs = ms;
}
