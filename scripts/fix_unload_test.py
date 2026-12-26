#!/usr/bin/env python3
"""Final fix + cleanup for the unload test: FireVbsWindowEvent must call
window_<full-event-name> (onresize -> window_onresize), matching the shell.
Also restore the strict catch in FireHandlerQuiet."""
P = 'tests/VbsTests/Vbs50Tests.cs'
s = open(P).read()

old = '''        public void FireVbsWindowEvent(string eventName)
        {
            if (VbsSession is not { } session) return;
            string normalized = eventName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                ? eventName[2..] : eventName;
            FireHandlerQuiet(session, "window_" + normalized.ToLowerInvariant());
        }'''
new = '''        public void FireVbsWindowEvent(string eventName)
        {
            if (VbsSession is not { } session) return;
            FireHandlerQuiet(session, "window_" + eventName.ToLowerInvariant());
        }'''
assert old in s, "event method"
s = s.replace(old, new)

old2 = '''            try { session.Call(name); }
            catch (Exception ex)
            { VbsOutput.AppendLine("CAUGHT:" + ex.GetType().Name + ":" + ex.Message); }'''
new2 = '''            try { session.Call(name); }
            catch (VbsRuntimeException ex)
            { ScriptErrors.Add(name + ": " + ex.Message); }'''
assert old2 in s, "catch"
s = s.replace(old2, new2)

# drop the diagnostic HasProcedure assert (keep it simple now)
old3 = '''        Assert.True(page.VbsSession!.HasProcedure("window_onresize"),
            "window_onresize defined; defined=" + string.Join(",",
                page.VbsSession.ProcedureNames));
        page.FireVbsWindowEvent("onresize");'''
new3 = '''        page.FireVbsWindowEvent("onresize");'''
assert old3 in s, "diag assert"
s = s.replace(old3, new3)

open(P, 'w').write(s)
print("fixed: full event name preserved")
