using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>Slot resolution invariants (name→slot tier). Every edge that
/// slots could plausibly break is locked here: un-executed Dim shadowed by
/// a global, Execute creating locals in a slotted frame, For variables,
/// name shadowing between procedures, and Eval seeing caller locals.</summary>
public sealed class VbsSlotTests
{
    private sealed class RecordingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
    }

    private static List<string> Run(string source)
    {
        var host = new RecordingHost();
        using var session = VbsSession.Create(source, host,
            new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        Assert.True(session.TryRun(out var error), error?.ToString());
        return host.Lines;
    }

    [Fact]
    public void AssignmentBeforeDimFindsTheGlobal()
    {
        // The Dim never executes, so x = 1 must create a local only if no
        // global exists — here the global wins for the write, and the later
        // Dim (in dead code) never redefines anything.
        var lines = Run(@"Dim x
x = 100
Sub Probe
  If False Then
    Dim x
  End If
  x = 5
End Sub
Probe
WScript.Echo x");
        Assert.Equal(new[] { "5" }, lines);
    }

    [Fact]
    public void ExecutedDimShadowsTheGlobal()
    {
        var lines = Run(@"Dim x
x = 100
Sub Probe
  Dim x
  x = 5
End Sub
Probe
WScript.Echo x");
        Assert.Equal(new[] { "100" }, lines);
    }

    [Fact]
    public void ImplicitLocalCreationThenDimErrors()
    {
        // Writing x (implicit local) and then executing Dim x must raise
        // Name redefined, with or without slots.
        var host = new RecordingHost();
        using var session = VbsSession.Create(@"Sub Probe
  x = 1
  Dim x
End Sub
Probe", host,
            new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
        Assert.Equal(1041, error!.Number);
    }

    [Fact]
    public void DimInsideLoopErrorsOnSecondExecution()
    {
        // Dim is a runtime statement: executing it twice must re-raise
        // Name redefined (existing behaviour slots must preserve).
        var host = new RecordingHost();
        using var session = VbsSession.Create(@"Dim i
For i = 1 To 2
  Dim y
Next", host,
            new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        Assert.False(session.TryRun(out var error));
        Assert.Equal(1041, error!.Number);
    }

    [Fact]
    public void ExecuteCreatesLocalsInSlottedFrame()
    {
        var lines = Run(@"Sub Probe
  Dim a
  a = 1
  Execute ""Dim b: b = 2: a = a + b""
  WScript.Echo a & "","" & b
End Sub
Probe");
        Assert.Equal(new[] { "3,2" }, lines);
    }

    [Fact]
    public void EvalSeesCallerLocalsAndWritesBackViaExecute()
    {
        var lines = Run(@"Function F
  Dim x
  x = 10
  If Eval(""x + 5"") = 15 Then WScript.Echo ""eval-ok""
  Execute ""x = 99""
  F = x
End Function
WScript.Echo F()");
        Assert.Equal(new[] { "eval-ok", "99" }, lines);
    }

    [Fact]
    public void SameNameDifferentFramesStaysSeparate()
    {
        var lines = Run(@"Dim g
g = 1
Function A
  Dim v
  v = 10
  A = v
End Function
Function B
  Dim v
  v = 20
  B = v + g
End Function
WScript.Echo A() + B() + v");
        // v at global level is undeclared -> Empty -> "" in concatenation.
        Assert.Equal(new[] { "31" }, lines);
    }

    [Fact]
    public void ForVariableGetsSlotAndPersists()
    {
        var lines = Run(@"Dim i, total
total = 0
For i = 1 To 5
  total = total + i
Next
WScript.Echo i & "" "" & total
For i = 1 To 2
  total = total + 10
Next
WScript.Echo i & "" "" & total");
        // After a For loop the control variable holds the first out-of-range
        // value (VBScript semantics); the second For reuses the same cell.
        Assert.Equal(new[] { "6 15", "3 35" }, lines);
    }

    [Fact]
    public void ClassFieldsAndLocalsWithSameName()
    {
        // A parameter shadows a like-named field inside the method; the
        // field stays untouched (Me.Member write is a separate fix).
        var lines = Run(@"Class C
  Public v
  Sub S(v)
    WScript.Echo ""param "" & v
  End Sub
End Class
Dim c
Set c = New C
c.v = 1
c.S 7
WScript.Echo ""member "" & c.v");
        Assert.Equal(new[] { "param 7", "member 1" }, lines);
    }

    [Fact]
    public void ConstInProcedure()
    {
        var lines = Run(@"Function F
  Const K = 40
  F = K + 2
End Function
WScript.Echo F()");
        Assert.Equal(new[] { "42" }, lines);
    }

    [Fact]
    public void GlobalConstAndModuleVar()
    {
        var lines = Run(@"Const G = 5
Public P
P = G * 2
WScript.Echo P");
        Assert.Equal(new[] { "10" }, lines);
    }
}
