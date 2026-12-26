#!/usr/bin/env python3
"""VbsPublicDefaultMember test in VbsTests: default Function read/call,
default Property Get+Let implicit read/write, duplicate Default rejected."""
P = 'tests/VbsTests/Vbs50Tests.cs'
s = open(P).read()

marker = '''    [Fact]
    public void VbsPageDocumentWriteStreamsIntoTheParse()'''
assert marker in s and 'VbsPublicDefaultMember' not in s

test = '''    [Fact]
    public void VbsPublicDefaultMember()
    {
        // VBScript 5.0 'Public Default' (checklist §12c): a class marks ONE
        // Function or Property Get as its default; implicit reads, calls and
        // writes route through it.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Greeter\\n" +
            "  Public Default Function Greet(who)\\n" +
            "    Greet = \\"hi \\" & who\\n" +
            "  End Function\\n" +
            "End Class\\n" +
            "Dim g\\n" +
            "Set g = New Greeter\\n" +
            "WScript.Echo g(\\"bob\\")\\n" +
            "\\n" +
            "Class Box\\n" +
            "  Public v\\n" +
            "  Public Default Property Get Value\\n" +
            "    Value = v\\n" +
            "  End Property\\n" +
            "  Public Property Let Value(nv)\\n" +
            "    v = nv\\n" +
            "  End Property\\n" +
            "End Class\\n" +
            "Dim b\\n" +
            "Set b = New Box\\n" +
            "b.v = 7\\n" +
            "Dim got\\n" +
            "got = b\\n" +
            "WScript.Echo got\\n" +
            "b = 42\\n" +
            "WScript.Echo b.v\\n",
            host);
        Run(session);
        Assert.Equal(new[] { "hi bob", "7", "42" }, host.Lines);

        // Duplicate Default members are a syntax error.
        host = new RecordingHost();
        session = CreateSession(
            "Class Bad\\n" +
            "  Public Default Function A()\\n" +
            "    A = 1\\n" +
            "  End Function\\n" +
            "  Public Default Function B()\\n" +
            "    B = 2\\n" +
            "  End Function\\n" +
            "End Class",
            host);
        bool failed = false;
        try { Run(session); }
        catch (VbsSyntaxException) { failed = true; }
        Assert.True(failed, "duplicate Default members must be rejected");
    }

''' + marker
s = s.replace(marker, test, 1)
open(P, 'w').write(s)
print("VbsPublicDefaultMember added")
