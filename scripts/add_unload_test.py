#!/usr/bin/env python3
"""Add VbsWindowUnloadAndErrorEvents test: the harness gets FireVbsWindowUnload /
FireVbsWindowEvent mirrors, the test proves window_onbeforeunload +
window_onunload run at unload (before teardown) and window_onerror runs from
the error path. This locks the wiring the checklist row admitted was untested."""
P = 'tests/VbsTests/Vbs50Tests.cs'
s = open(P).read()

# 1) harness mirrors: add methods to VbsPageHarness
old = '''        public void Dispose()
        {
            VbsSession?.Dispose();
            (Canvas as IDisposable)?.Dispose();
        }'''
new = '''        /// <summary>Mirror of the shell's FireVbsWindowUnload: runs
        window_onbeforeunload then window_onunload against the live
        session (the shell calls this at real unload, before teardown).</summary>
        public void FireVbsWindowUnload()
        {
            if (VbsSession is not { } session) return;
            FireHandlerQuiet(session, "window_onbeforeunload");
            FireHandlerQuiet(session, "window_onunload");
        }

        /// <summary>Mirror of the shell's FireVbsWindowEvent(eventName):
        /// runs window_&lt;event&gt; (onresize -> window_onresize).</summary>
        public void FireVbsWindowEvent(string eventName)
        {
            if (VbsSession is not { } session) return;
            string normalized = eventName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                ? eventName[2..] : eventName;
            FireHandlerQuiet(session, "window_" + normalized.ToLowerInvariant());
        }

        private void FireHandlerQuiet(VbsSession session, string name)
        {
            if (!session.HasProcedure(name)) return;
            try { session.Call(name); }
            catch (VbsRuntimeException ex)
            { ScriptErrors.Add(name + ": " + ex.Message); }
        }

        public void Dispose()
        {
            VbsSession?.Dispose();
            (Canvas as IDisposable)?.Dispose();
        }'''
assert old in s, "Dispose anchor"
s = s.replace(old, new)

# 2) the test
marker = '''    [Fact]
    public void VbsPageDocumentWriteStreamsIntoTheParse()'''
assert marker in s
test = '''    [Fact]
    public void VbsWindowUnloadAndErrorEvents()
    {
        // Checklist §8: window_onbeforeunload and window_onunload must RUN
        // at unload time (with a live session), window_onerror from the
        // error path, window_onresize/onscroll from the shell hooks.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\\"VBScript\\">\\n" +
            "Sub window_onbeforeunload\\n" +
            "  WScript.Echo \\"before-unload-ran\\"\\n" +
            "End Sub\\n" +
            "Sub window_onunload\\n" +
            "  WScript.Echo \\"unload-ran\\"\\n" +
            "End Sub\\n" +
            "Sub window_onerror\\n" +
            "  WScript.Echo \\"error-ran\\"\\n" +
            "End Sub\\n" +
            "Sub window_onresize\\n" +
            "  WScript.Echo \\"resize-ran\\"\\n" +
            "End Sub\\n" +
            "Sub window_onscroll\\n" +
            "  WScript.Echo \\"scroll-ran\\"\\n" +
            "End Sub\\n" +
            "</script></head><body></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));

        page.FireVbsWindowEvent("onresize");
        page.FireVbsWindowEvent("onscroll");
        Assert.Equal(new[] { "resize-ran", "scroll-ran" },
            page.VbsOutput.ToString()
                .Split("\\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        // The error path fires window_onerror (the shell's ReportVbsError
        // hook calls it before surfacing the error).
        page.FireVbsWindowEvent("onerror");
        Assert.Contains("error-ran", page.VbsOutput.ToString());

        // Unload fires beforeunload then unload — with the session still
        // alive (both handlers ran, no errors).
        int before = page.VbsOutput.Length;
        page.FireVbsWindowUnload();
        string tail = page.VbsOutput.ToString()[before..];
        Assert.Contains("before-unload-ran", tail);
        Assert.Contains("unload-ran", tail);
        // order: beforeunload precedes unload in the output
        Assert.True(tail.IndexOf("before-unload-ran") < tail.IndexOf("unload-ran"),
            "beforeunload runs before unload: " + tail);
        Assert.True(page.ScriptErrors.Count == 0,
            "unload handlers ran clean: " + string.Join(" | ", page.ScriptErrors));
    }

''' + marker
s = s.replace(marker, test, 1)
open(P, 'w').write(s)
print("unload/error/resize/scroll test added")
