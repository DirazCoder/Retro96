using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>
/// On Error Resume Next semantics around conditions and loop headers,
/// verified against real VBScript references:
///
///  - If/ElseIf condition error → the condition counts as MET
///    (productiverage.com "…blaming it on VBScript").
///  - For header error (From/To/Step) → resumes INTO the body: the body
///    runs once with the control variable unwritten, then the Next raises
///    a suppressed error 92 and the loop exits
///    (developer.rhino3d.com error-handling guide: prints Empty / Goodbye).
///
/// Do/While/Select-condition behaviour has no reference we could find and
/// keeps the engine's existing statement-skip semantics, marked
/// (unverified) — see the cscript checklist for these cases.
/// </summary>
public sealed class VbsResumeNextTests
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
    public void IfConditionErrorEntersThenBlock()
    {
        var lines = Run(@"On Error Resume Next
Dim log
log = """"
If 1 / 0 Then
  log = log & ""T""
Else
  log = log & ""E""
End If
WScript.Echo log
WScript.Echo Err.Number");
        // Verified: the suppressed error makes the condition count as met.
        Assert.Equal(new[] { "T", "11" }, lines);
    }

    [Fact]
    public void ElseIfConditionErrorEntersThatBlock()
    {
        var lines = Run(@"On Error Resume Next
Dim log
log = """"
If 1 = 2 Then
  log = log & ""A""
ElseIf 1 / 0 Then
  log = log & ""B""
End If
WScript.Echo log");
        // Same mechanism as If: the considered condition counts as met.
        Assert.Equal(new[] { "B" }, lines);
    }

    [Fact]
    public void IfConditionErrorWithoutResumeNextStillThrows()
    {
        var host = new RecordingHost();
        using var session = VbsSession.Create(@"WScript.Echo ""before""
If 1 / 0 Then
  WScript.Echo ""T""
End If
WScript.Echo ""after""", host,
            new Dictionary<string, IVbsDispatchObject> { ["WScript"] = host.CreateWScriptObject() });
        Assert.False(session.TryRun(out var error));
        Assert.NotNull(error);
        Assert.Equal(11, error!.Number);
        Assert.Equal(new[] { "before" }, host.Lines);
    }

    [Fact]
    public void ForHeaderErrorRunsBodyOnceThenExits()
    {
        var lines = Run(@"On Error Resume Next
Dim log, i, cnt
cnt = 0
For i = 1 To CDbl(""x"")
  cnt = cnt + 1
  log = log & TypeName(i)
Next
log = log & ""|"" & cnt
WScript.Echo log
WScript.Echo ""Goodbye""");
        // Verified against the Rhino guide's observed output: the body runs
        // once with the control variable unwritten (Empty), then the loop
        // exits; execution continues after the For.
        Assert.Equal(new[] { "Empty|1", "Goodbye" }, lines);
    }

    [Fact]
    public void ForHeaderErrorSetsErr92AtTheNext()
    {
        var lines = Run(@"On Error Resume Next
Dim i
For i = 1 To CDbl(""x"")
  i = 99
Next
WScript.Echo Err.Number");
        // The back-edge is a Next on an uninitialized For loop -> error 92,
        // suppressed (the Err number itself is unverified; see checklist).
        Assert.Equal(new[] { "92" }, lines);
    }

    [Fact]
    public void ForHeaderErrorWithExitForExitsQuietly()
    {
        var lines = Run(@"On Error Resume Next
Dim i, log
log = """"
For i = 1 To CDbl(""x"")
  log = log & ""body""
  Exit For
Next
WScript.Echo log
WScript.Echo ""done""");
        Assert.Equal(new[] { "body", "done" }, lines);
    }

    [Fact]
    public void UnhandledCalleeErrorResumesAfterCallingStatement()
    {
        var lines = Run(@"On Error Resume Next
Dim log
log = """"
Sub MayFail
  Err.Clear
  Dim x
  x = 1 / 0
  WScript.Echo ""unreachable""
End Sub
log = log & ""a""
MayFail
log = log & ""b""
Call MayFail()
log = log & ""c""
WScript.Echo log
WScript.Echo Err.Number");
        // Resume Next is per procedure: the callee dies, the caller
        // resumes after each calling statement.
        Assert.Equal(new[] { "abc", "11" }, lines);
    }

    // ── (unverified) locks for shapes no reference covers ────────────────

    [Fact]
    public void DoWhileConditionErrorSkipsLoop_Unverified()
    {
        // (unverified vs cscript) No reference covers Do-loop condition
        // errors; the engine keeps statement-skip semantics.
        var lines = Run(@"On Error Resume Next
Dim cnt
cnt = 0
Do While 1 / 0
  cnt = cnt + 1
Loop
WScript.Echo cnt
WScript.Echo ""after""");
        Assert.Equal(new[] { "0", "after" }, lines);
    }

    [Fact]
    public void WhileConditionErrorSkipsLoop_Unverified()
    {
        // (unverified vs cscript)
        var lines = Run(@"On Error Resume Next
Dim cnt
cnt = 0
While 1 / 0
  cnt = cnt + 1
Wend
WScript.Echo cnt
WScript.Echo ""after""");
        Assert.Equal(new[] { "0", "after" }, lines);
    }

    [Fact]
    public void SelectSubjectErrorSkipsWholeSelect_Unverified()
    {
        // (unverified vs cscript)
        var lines = Run(@"On Error Resume Next
Dim log
log = """"
Select Case CDbl(""x"")
  Case 1
    log = log & ""1""
  Case Else
    log = log & ""E""
End Select
WScript.Echo log
WScript.Echo ""after""");
        Assert.Equal(new[] { "", "after" }, lines);
    }
}
