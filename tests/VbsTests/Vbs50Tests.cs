using System.Text;
using Retro96;
using Retro96.Engine.Dom;
using Retro96.Engine.Html;
using Retro96.Engine.Js;
using Retro96.Engine.Network;
using Retro96.Engine;
using Retro96.Engine.Vbs;
using Xunit;

namespace RetroTests;

/// <summary>VBScript 5.0 feature tests: With, Class/Property/Me/New,
/// Class_Initialize/Terminate, Array/Filter/RGB, Eval/Execute/ExecuteGlobal,
/// GetRef, Err.HelpFile/HelpContext, RegExp, Escape/Unescape, Debug,
/// ScriptEngine* version surface.</summary>
public sealed class Vbs50Tests
{
    private sealed class RecordingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
    }

    /// <summary>Host that opts into VBScript.RegExp only (the browser host
    /// denies all CreateObject — RegExp reaches pages via New RegExp).</summary>
    private sealed class RegExpAllowingHost : WshStyleVbsHost
    {
        public readonly List<string> Lines = new();
        public override void WriteLine(string text) => Lines.Add(text);
        public override IVbsDispatchObject? CreateObject(string progId) =>
            VbsRegExpObject.TryCreate(progId);
    }

    private static VbsSession CreateSession(string source, RecordingHost host) =>
        VbsSession.Create(source, host, new Dictionary<string, IVbsDispatchObject>
        {
            ["WScript"] = host.CreateWScriptObject()
        });

    private static void Run(VbsSession session)
    {
        Assert.True(session.TryRun(out var error), error?.ToString());
    }

    // ── ByRef on method calls / array elements (checklist: Procedures) ──────

    [Fact]
    public void ByRefWriteBackOnObjectMethodCalls()
    {
        // n = 1 before each call; only the unparenthesized ByRef forms write back.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Inc\n" +
            "    Public Sub Inc(x)\n" +
            "        x = x + 1\n" +
            "    End Sub\n" +
            "End Class\n" +
            "Dim o, n\n" +
            "Set o = New Inc\n" +
            "n = 1\n" +
            "o.Inc n\n" +
            "WScript.Echo n\n" +                      // 2  (ByRef)
            "n = 1\n" +
            "Call o.Inc(n)\n" +
            "WScript.Echo n\n" +                      // 2  (Call keeps ByRef)
            "n = 1\n" +
            "o.Inc (n)\n" +
            "WScript.Echo n\n" +                      // 1  (parens force ByVal)
            "n = 1\n" +
            "Call o.Inc((n))\n" +
            "WScript.Echo n",                          // 1  (double parens ByVal
            host);

        Run(session);

        Assert.Equal(new[] { "2", "2", "1", "1" }, host.Lines);
    }

    [Fact]
    public void ByRefWriteBackOnFunctionMethodsAndExpressionCalls()
    {
        // Function methods in expressions must also write back.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Math\n" +
            "    Public Function Bump(x)\n" +
            "        x = x + 10\n" +
            "        Bump = x * 2\n" +
            "    End Function\n" +
            "End Class\n" +
            "Dim m, n, total\n" +
            "Set m = New Math\n" +
            "n = 5\n" +
            "total = m.Bump(n)\n" +
            "WScript.Echo total, n\n" +               // 30 15
            "n = 1\n" +
            "total = m.Bump(n) + m.Bump(n)\n" +
            "WScript.Echo total, n",                    // 48 23 (chained, both run)
            host);

        Run(session);

        Assert.Equal(new[] { "30 15", "64 21" }, host.Lines);
    }

    [Fact]
    public void ByRefWriteBackBetweenMethodsOfOneClass()
    {
        // A method calling another method of the same instance passes ByRef.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Outer\n" +
            "    Public Sub Helper(x)\n" +
            "        x = x & \"-helped\"\n" +
            "    End Sub\n" +
            "    Public Sub DoIt(y)\n" +
            "        Helper y\n" +                      // plain Sub form: ByRef
            "    End Sub\n" +
            "End Class\n" +
            "Dim o, s\n" +
            "Set o = New Outer\n" +
            "s = \"seed\"\n" +
            "o.DoIt s\n" +
            "WScript.Echo s",                           // seed-helped
            host);

        Run(session);

        Assert.Equal(new[] { "seed-helped" }, host.Lines);
    }

    [Fact]
    public void ByValParametersAreNeverWrittenBack()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class C\n" +
            "    Public Sub ByValSub(ByVal x)\n" +
            "        x = 99\n" +
            "    End Sub\n" +
            "    Public Function ByValFun(ByVal x)\n" +
            "        x = 99\n" +
            "        ByValFun = x\n" +
            "    End Function\n" +
            "End Class\n" +
            "Dim c, a, arr(2)\n" +
            "Set c = New C\n" +
            "a = 1\n" +
            "c.ByValSub a\n" +
            "WScript.Echo a\n" +                       // 1 (ByVal: no write-back)
            "arr(0) = 1\n" +
            "c.ByValSub arr(0)\n" +
            "WScript.Echo arr(0)\n" +                   // 1
            "a = 2\n" +
            "WScript.Echo c.ByValFun(a), a",            // 99 2
            host);

        Run(session);

        Assert.Equal(new[] { "1", "1", "99 2" }, host.Lines);
    }

    [Fact]
    public void ByRefForArrayElementsIsLiveAlias()
    {
        // The parameter must ALIAS the element: arr(0) shows the new value
        // while the Sub is still running, and the change survives an error.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Probe\n" +
            "    Public Sub Show(a)\n" +
            "        a(0) = 41\n" +
            "        WScript.Echo a(0)\n" +             // 41 — visible DURING call
            "        a(0) = a(0) + 1\n" +
            "        Err.Raise 5\n" +                    // fail mid-call
            "    End Sub\n" +
            "End Class\n" +
            "Dim p, arr(2)\n" +
            "Set p = New Probe\n" +
            "arr(0) = 1\n" +
            "On Error Resume Next\n" +
            "p.Show arr\n" +
            "WScript.Echo arr(0), Err.Number",          // 42, 5 — survives the error
            host);

        Run(session);

        Assert.Equal(new[] { "41", "42 5" }, host.Lines);
    }

    [Fact]
    public void ByRefArrayElementsToPlainSubsAndMethods()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Sub BumpElem(a)\n" +
            "    a = a + 1\n" +
            "End Sub\n" +
            "Class C\n" +
            "    Public Sub Bump(x)\n" +
            "        x = x + 1\n" +
            "    End Sub\n" +
            "End Class\n" +
            "Dim c, fixed(1), dyn()\n" +
            "Set c = New C\n" +
            "ReDim dyn(1)\n" +
            "fixed(0) = 10\n" +
            "dyn(0) = 10\n" +
            "BumpElem fixed(0)\n" +
            "WScript.Echo fixed(0)\n" +                 // 11 — plain Sub, ByRef
            "BumpElem dyn(0)\n" +
            "WScript.Echo dyn(0)\n" +                   // 11 — dynamic array too
            "c.Bump fixed(0)\n" +
            "WScript.Echo fixed(0)\n" +                 // 12 — method, ByRef
            "c.Bump (fixed(0))\n" +
            "WScript.Echo fixed(0)\n" +                 // 12 — parens force ByVal
            "Call c.Bump(dyn(0))\n" +
            "WScript.Echo dyn(0)",                       // 13 — Call keeps ByRef
            host);

        Run(session);

        Assert.Equal(new[] { "11", "11", "12", "12", "12" }, host.Lines);
    }

    [Fact]
    public void ByRefWriteBackForGetRefCalls()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Sub Bump(x)\n" +
            "    x = x + 1\n" +
            "End Sub\n" +
            "Dim f, n, arr(1)\n" +
            "Set f = GetRef(\"Bump\")\n" +
            "n = 1\n" +
            "f n\n" +                                   // called via the ref: ByRef
            "WScript.Echo n\n" +
            "arr(0) = 5\n" +
            "f arr(0)\n" +
            "WScript.Echo arr(0)",
            host);

        Run(session);

        Assert.Equal(new[] { "2", "6" }, host.Lines);
    }

    [Fact]
    public void ClassFieldsPassedAsArgumentsAreNotWrittenBack()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Sub Bump(x)\n" +
            "    x = x + 1\n" +
            "End Sub\n" +
            "Class Holder\n" +
            "    Public Value\n" +
            "    Public Sub Pass()\n" +
            "        Bump Value\n" +                    // field: copy, no write-back
            "    End Sub\n" +
            "End Class\n" +
            "Dim h\n" +
            "Set h = New Holder\n" +
            "h.Value = 7\n" +
            "h.Pass\n" +
            "WScript.Echo h.Value",
            host);

        Run(session);

        Assert.Equal(new[] { "7" }, host.Lines);
    }

    // ── Page hosting: DOM bridge and event wiring (checklist §13) ────────────

    private sealed class VbsPageHarness : IDisposable
    {
        public readonly JsScope Scope = new();
        public JsInterpreter Interpreter = null!;
        public DocumentBindingsState State = new();
        public BrowserCanvas Canvas = new();
        public DomDocument Document = null!;
        public VbsSession? VbsSession;
        public readonly StringBuilder VbsOutput = new();
        public readonly StringBuilder DocumentWrite = new();
        public readonly List<string> VbsDialogs = new();
        public readonly List<string> StatusWrites = new();
        public readonly List<string> WindowCalls = new();
        public readonly List<string> ScriptErrors = new();
        public VbsPageDocument WindowDocument = null!;

        internal sealed class PageHost : WshStyleVbsHost
        {
            private readonly VbsPageHarness _h;
            public PageHost(VbsPageHarness h) => _h = h;
            public override void WriteLine(string text) =>
                _h.VbsOutput.AppendLine(text);
            public override VbsMsgBoxResult MsgBox(string prompt,
                VbsMsgBoxButtons buttons, string title)
            {
                _h.VbsDialogs.Add(prompt);
                return VbsMsgBoxResult.Ok;
            }
        }

        public DomDocument LoadHtml(string html)
        {
            var url = Retro96.Engine.Network.ParsedUrl.Parse("file:///C:/web/page.htm");
            JsRuntime.PopulateGlobalScope(Scope);
            Interpreter = new JsInterpreter(Scope, null, _ => { }, _ => { });
            Interpreter.RegisterRuntimeBuiltins();
            State = new DocumentBindingsState { Interpreter = Interpreter, Canvas = Canvas };
            Interpreter.ElementWrapperHook = e => DomBindings.WrapElement(e, State);

            Document = HtmlParser.Parse(html, url, new CookieStore(),
                (doc, src, isVbScript) => RunInlineScript(doc, src, isVbScript));
            State.Document = Document;
            DomBindings.RegisterAll(Scope, Document, new NavigationHistory(), Canvas, State);
            Interpreter.RegisterRuntimeBuiltins();
            return Document;
        }

        private string RunInlineScript(DomDocument document, string source, bool isVbScript)
        {
            if (!isVbScript)
            {
                State.Document = document;
                DomBindings.RegisterAll(Scope, document, new NavigationHistory(), Canvas, State);
                Interpreter.RegisterRuntimeBuiltins();
                try { Interpreter.ExecuteString(source); }
                catch (Exception ex) { ScriptErrors.Add(ex.Message); }
                string jsWritten = State.WriteBuffer.ToString();
                State.WriteBuffer.Clear();
                return jsWritten;
            }

            var host = new PageHost(this);
            try
            {
                if (VbsSession == null)
                {
                    WindowDocument = new VbsPageDocument(document, this);
                    var pageWindow = new VbsPageWindow(this);
                    VbsSession = VbsSession.Create(source, host,
                        new Dictionary<string, IVbsDispatchObject>
                        {
                            ["WScript"] = host.CreateWScriptObject(),
                            ["document"] = WindowDocument,
                            ["window"] = pageWindow,
                            ["navigator"] = new VbsPageNavigator(),
                            ["history"] = new VbsPageHistory()
                        });
                    if (!VbsSession.TryRun(out var err1) && err1 != null)
                        ScriptErrors.Add(err1.ToString());
                }
                else
                {
                    if (!VbsSession.TryRun(source, out var err2) && err2 != null)
                        ScriptErrors.Add(err2.ToString());
                }
                // Cross-language surface: VBS procedures become JS globals.
                foreach (string procedure in VbsSession.ProcedureNames)
                {
                    string name = procedure;
                    Interpreter.GlobalScope.Define(name, JsValue.FromFunction(
                        new JsFunction((_, args) =>
                        {
                            var vbsArgs = new VbsVariant[args.Length];
                            for (int i = 0; i < args.Length; i++)
                                vbsArgs[i] = args[i].Type switch
                                {
                                    JsType.Null => VbsVariant.Null,
                                    JsType.Boolean => VbsVariant.Of(args[i].GetBool()),
                                    JsType.Number => VbsVariant.Of(args[i].GetNumber()),
                                    JsType.String => VbsVariant.Of(args[i].GetString()),
                                    _ => VbsVariant.Empty
                                };
                            var result = VbsSession!.Call(name, vbsArgs);
                            return result.Type switch
                            {
                                VbVarType.Boolean => JsValue.From(result.AsBoolean()),
                                VbVarType.Byte => JsValue.From(result.AsByte()),
                                VbVarType.Integer => JsValue.From(result.AsInt16()),
                                VbVarType.Long => JsValue.From(result.AsInt32()),
                                VbVarType.Single => JsValue.From(result.AsSingle()),
                                VbVarType.Double => JsValue.From(result.AsDouble()),
                                VbVarType.String => JsValue.From(result.AsString()),
                                _ => JsValue.Undefined
                            };
                        }, Interpreter.GlobalScope, name)));
                }
            }
            catch (VbsSyntaxException ex) { ScriptErrors.Add(ex.Message); }
            // document.write output splices into the parse; WScript.Echo
            // lines accumulate in VbsOutput for the test to read.
            string written = DocumentWrite.ToString();
            DocumentWrite.Clear();
            return written;
        }

        /// <summary>Mirror of the shell's FireVbsWindowUnload: runs
        /// window_onbeforeunload then window_onunload against the live
        /// session (the shell calls this at real unload, before teardown).</summary>
        public void FireVbsWindowUnload()
        {
            if (VbsSession is not { } session) return;
            FireHandlerQuiet(session, "window_onbeforeunload");
            FireHandlerQuiet(session, "window_onunload");
        }

        /// <summary>Mirror of the shell's FireVbsWindowEvent(eventName):
        /// runs window_(onresize to window_onresize).</summary>
        public void FireVbsWindowEvent(string eventName)
        {
            if (VbsSession is not { } session) return;
            FireHandlerQuiet(session, "window_" + eventName.ToLowerInvariant());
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
        }
    }

    /// <summary>Harness mirror of the IE5 window surface for VBScript pages —
    /// same member semantics as BrowserCanvas's VbsWindowObject, without
    /// the WinForms shell hooks.</summary>
    private sealed class VbsPageWindow : IVbsDispatchObject
    {
        private readonly VbsPageHarness _page;
        private string _status = "";
        public VbsPageWindow(VbsPageHarness page) => _page = page;
        public string VbsTypeName => "Window";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "status":
                    value = VbsVariant.Of(_status);
                    return true;
                case "self":
                case "window":
                case "top":
                case "parent":
                    value = VbsVariant.Of(this);
                    return true;
                case "document":
                    value = VbsVariant.Of(_page.WindowDocument);
                    return true;
                case "navigator":
                    value = VbsVariant.Of(new VbsPageNavigator());
                    return true;
                case "history":
                    value = VbsVariant.Of(new VbsPageHistory());
                    return true;
                case "location":
                    value = VbsVariant.Of(new VbsPageLocation(_page));
                    return true;
                case "screen":
                    value = VbsVariant.Of(new VbsPageScreen());
                    return true;
            }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("status", StringComparison.OrdinalIgnoreCase))
            {
                _status = value.ToStringVariant();
                _page.StatusWrites.Add(_status);
                return true;
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "settimeout":
                case "setinterval":
                {
                    // Real timer queue, mirroring the shell's VbsWindowObject:
                    // a GetRef argument is invoked through its procedure; a
                    // string names a procedure when one exists, else runs as
                    // a line of VBS code. The shell's UI timer pumps the queue
                    // in the real browser; tests pump TickTimers() directly.
                    bool repeat = name.Equals("setinterval", StringComparison.OrdinalIgnoreCase);
                    VbsGetRefObject? getRef = null;
                    string? code = null;
                    if (args.Length > 0)
                    {
                        if (args[0].Type == VbVarType.Object &&
                            args[0].AsObject() is VbsGetRefObject gr)
                            getRef = gr;
                        else
                            code = args[0].ToStringVariant();
                    }
                    int delay = args.Length > 1 ? (int)args[1].ToDoubleMath() : 0;
                    if (getRef == null && code == null)
                    { result = VbsVariant.FromLong(0); return true; }
                    var page = _page;
                    var callback = new JsFunction((_, _) =>
                    {
                        if (page.VbsSession is { } live)
                        {
                            if (getRef != null) getRef.TryInvokeDefault(Array.Empty<VbsVariant>(), out _);
                            else if (code != null)
                            {
                                if (live.HasProcedure(code)) live.Call(code);
                                else live.TryRun(code, out _);
                            }
                        }
                        return JsValue.Undefined;
                    }, page.Interpreter.GlobalScope, "vbs-timer");
                    int id = page.Interpreter.SetTimeout(JsValue.FromFunction(callback), delay, repeat);
                    result = VbsVariant.FromLong(id);
                    return true;
                }
                case "cleartimeout":
                case "clearinterval":
                    if (args.Length > 0)
                        _page.Interpreter.ClearTimer((int)args[0].ToDoubleMath());
                    return true;
                case "execscript":
                {
                    string code = args.Length > 0 ? args[0].ToStringVariant() : "";
                    _page.VbsSession?.TryRun(code, out _);
                    return true;
                }
                case "moveto":
                case "moveby":
                case "resizeto":
                case "resizeby":
                    _page.WindowCalls.Add(name.ToLowerInvariant() + "(" +
                        string.Join(",", args.Select(a => a.ToStringVariant())) + ")");
                    return true;
                case "alert":
                    _page.VbsDialogs.Add(args.Length > 0 ? args[0].ToStringVariant() : "");
                    return true;
            }
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsPageHistory : IVbsDispatchObject
    {
        public string VbsTypeName => "history";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                value = VbsVariant.FromLong(0);
                return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsPageLocation : IVbsDispatchObject
    {
        private readonly VbsPageHarness _page;
        public VbsPageLocation(VbsPageHarness page) => _page = page;
        public string VbsTypeName => "location";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "href":
                    value = VbsVariant.Of("file:///C:/web/page.htm");
                    return true;
                case "protocol":
                    value = VbsVariant.Of("file:");
                    return true;
                case "host":
                case "hostname":
                    value = VbsVariant.Of("");
                    return true;
                case "pathname":
                    value = VbsVariant.Of("/C:/web/page.htm");
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value)
        {
            if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
            {
                _page.WindowCalls.Add("location.href=" + value.ToStringVariant());
                return true;
            }
            return false;
        }
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            result = VbsVariant.Empty;
            switch (name.ToLowerInvariant())
            {
                case "reload":
                case "replace":
                    _page.WindowCalls.Add(name.ToLowerInvariant());
                    return true;
            }
            return false;
        }
        public bool TryGetDefault(out VbsVariant value)
        { value = VbsVariant.Of("file:///C:/web/page.htm"); return true; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsPageScreen : IVbsDispatchObject
    {
        public string VbsTypeName => "screen";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "width":
                case "availwidth":
                    value = VbsVariant.FromLong(800);
                    return true;
                case "height":
                case "availheight":
                    value = VbsVariant.FromLong(600);
                    return true;
                case "colordepth":
                case "bufferdepth":
                    value = VbsVariant.FromLong(32);
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = VbsVariant.Empty; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsPageNavigator : IVbsDispatchObject
    {
        public string VbsTypeName => "navigator";
        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "appname":
                    value = VbsVariant.Of("Microsoft Internet Explorer");
                    return true;
                case "useragent":
                case "appversion":
                    value = VbsVariant.Of("Mozilla/4.0 (compatible; MSIE 5.0; Windows)");
                    return true;
                case "appcodename":
                    value = VbsVariant.Of("Mozilla");
                    return true;
                case "platform":
                    value = VbsVariant.Of("Win32");
                    return true;
            }
            value = default;
            return false;
        }
        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    /// <summary>Minimal VBScript document bridge for the page tests —
    /// getElementById, named forms, all-collection, write buffer.</summary>
    private sealed class VbsPageDocument : IVbsDispatchObject
    {
        private readonly DomDocument _doc;
        private readonly VbsPageHarness _page;
        public VbsPageDocument(DomDocument doc, VbsPageHarness page)
        {
            _doc = doc;
            _page = page;
        }
        public string VbsTypeName => "HTMLDocument";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("title", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of(_doc.Title); return true; }
            if (name.Equals("all", StringComparison.OrdinalIgnoreCase))
            { value = VbsVariant.Of(new VbsAll(_doc, _page)); return true; }
            var form = _doc.ElementDescendants().FirstOrDefault(e =>
                e.TagName == "form" &&
                (string.Equals(e.GetAttr("name"), name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.GetAttr("id"), name, StringComparison.OrdinalIgnoreCase)));
            if (form != null)
            { value = VbsVariant.Of(new VbsElement(form, _page)); return true; }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value) => false;

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            // `document.all("slot")` arrives here: resolve the member, then
            // index it with the call arguments.
            if (TryGetMember(name, out var member) &&
                member.Type == VbVarType.Object)
            {
                var coll = member.AsObject()!;
                if (args.Length == 1 && coll.TryInvoke(args[0].ToStringVariant(), args, out var hit))
                { result = hit; return true; }
            }
            if (name.Equals("getelementbyid", StringComparison.OrdinalIgnoreCase))
            {
                string id = args.Length > 0 ? args[0].ToStringVariant() : "";
                var el = _doc.GetElementByIdFast(id);
                result = el != null ? VbsVariant.Of(new VbsElement(el, _page)) : VbsVariant.Null;
                return true;
            }
            if (name.Equals("write", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("writeln", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var arg in args)
                    _page.DocumentWrite.Append(arg.Type == VbVarType.Null ? "" : arg.ToStringVariant());
                if (name.Equals("writeln", StringComparison.OrdinalIgnoreCase))
                    _page.DocumentWrite.Append("\r\n");
                result = VbsVariant.Empty;
                return true;
            }
            result = default;
            return false;
        }

        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsAll : IVbsDispatchObject
    {
        private readonly DomDocument _doc;
        private readonly VbsPageHarness _page;
        public VbsAll(DomDocument doc, VbsPageHarness page) { _doc = doc; _page = page; }
        public string VbsTypeName => "HTMLCollection";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            if (name.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                value = VbsVariant.FromLong(_doc.ElementDescendants().Count());
                return true;
            }
            var el = _doc.GetElementByIdFast(name) ??
                     _doc.ElementDescendants().FirstOrDefault(e =>
                         string.Equals(e.GetAttr("name"), name, StringComparison.Ordinal));
            if (el != null)
            { value = VbsVariant.Of(new VbsElement(el, _page)); return true; }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value) => false;
        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        {
            string key = args.Length > 0 ? args[0].ToStringVariant() : "";
            return TryGetMember(key, out result);
        }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    private sealed class VbsElement : IVbsDispatchObject
    {
        private readonly DomElement _el;
        private readonly VbsPageHarness _page;
        public VbsElement(DomElement el, VbsPageHarness page) { _el = el; _page = page; }
        public string VbsTypeName => "HTMLElement";

        public bool TryGetMember(string name, out VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "innertext":
                    value = VbsVariant.Of(_el.InnerText);
                    return true;
                case "value":
                    value = VbsVariant.Of(_el.GetAttrOrDefault("value", ""));
                    return true;
                case "id":
                    value = VbsVariant.Of(_el.GetAttrOrDefault("id", ""));
                    return true;
                case "name":
                    value = VbsVariant.Of(_el.GetAttrOrDefault("name", ""));
                    return true;
                case "tagname":
                    value = VbsVariant.Of(_el.TagName.ToUpperInvariant());
                    return true;
                case "classname":
                    value = VbsVariant.Of(_el.GetAttrOrDefault("class", ""));
                    return true;
            }
            var nested = _el.ElementDescendants().FirstOrDefault(e =>
                string.Equals(e.GetAttr("name"), name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.GetAttr("id"), name, StringComparison.OrdinalIgnoreCase));
            if (nested != null)
            { value = VbsVariant.Of(new VbsElement(nested, _page)); return true; }
            value = default;
            return false;
        }

        public bool TrySetMember(string name, VbsVariant value)
        {
            switch (name.ToLowerInvariant())
            {
                case "innertext":
                    foreach (var child in _el.Children.ToList())
                        _el.RemoveChild(child);
                    _el.AppendChild(new DomText(value.ToStringVariant()));
                    return true;
                case "value":
                    _el.SetAttr("value", value.ToStringVariant());
                    return true;
            }
            // on* event properties: store the handler through the JS wrapper
            // so the shared dispatch chain fires it (GetRef values resolve to
            // their procedure's JS global — VBS procs are registered as JS
            // functions by the harness after each block runs).
            if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase) &&
                name.Length > 2)
            {
                string procName;
                if (value.Type == VbVarType.Object &&
                    value.AsObject() is VbsGetRefObject gr)
                    procName = gr.ProcedureName;
                else
                    procName = value.ToStringVariant();
                var fn = _page.Interpreter.GlobalScope.Get(procName);
                if (fn.Type == Retro96.Engine.Js.JsType.Function)
                {
                    var wrapper = Retro96.Engine.Js.DomBindings.WrapElement(_el, _page.State);
                    wrapper.Set(name.ToLowerInvariant(), fn);
                    return true;
                }
            }
            return false;
        }

        public bool TryInvoke(string name, VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryGetDefault(out VbsVariant value) { value = default; return false; }
        public bool TrySetDefault(VbsVariant value) => false;
        public bool TryInvokeDefault(VbsVariant[] args, out VbsVariant result)
        { result = default; return false; }
        public bool TryEnumerate(out IEnumerable<VbsVariant> items)
        { items = Array.Empty<VbsVariant>(); return false; }
    }

    [Fact]
    public void VbsPageGetElementByIdAndNamedForms()
    {
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "Sub Window_OnLoad()\n" +
            "End Sub\n" +
            "</script></head><body>\n" +
            "<form name=\"mainform\"><input type=\"text\" name=\"field1\" value=\"one\"></form>\n" +
            "<p id=\"target\">original</p>\n" +
            "<script language=\"VBScript\">\n" +
            "Dim el\n" +
            "Set el = document.getElementById(\"target\")\n" +
            "el.innerText = \"rewritten\"\n" +
            "document.mainform.field1.value = \"two\"\n" +
            "WScript.Echo document.getElementById(\"target\").innerText\n" +
            "WScript.Echo document.mainform.field1.value\n" +
            "</script></body></html>");

        Assert.Empty(page.ScriptErrors);
        Assert.NotNull(page.VbsSession);
        Assert.Equal(new[] { "rewritten", "two" },
            page.VbsOutput.ToString().Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var target = page.Document.GetElementByIdFast("target");
        Assert.Equal("rewritten", target?.InnerText);
        var field = page.Document.ElementDescendants()
            .First(e => e.GetAttr("name") == "field1");
        Assert.Equal("two", field.GetAttr("value"));
    }

    [Fact]
    public void VbsPageAllCollectionAndSharedGlobalsAcrossBlocks()
    {
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><body>\n" +
            "<p id=\"slot\">x</p>\n" +
            "<script language=\"VBScript\">\n" +
            "SharedCounter = 5\n" +
            "</script>\n" +
            "<script language=\"VBScript\">\n" +
            "SharedCounter = SharedCounter + 1\n" +
            "document.all(\"slot\").innerText = \"c=\" & SharedCounter\n" +
            "</script>\n" +
            "<script language=\"VBScript\">\n" +
            "WScript.Echo document.all(\"slot\").innerText\n" +
            "</script>\n" +
            "</body></html>");

        Assert.Empty(page.ScriptErrors);
        Assert.Equal(new[] { "c=6" },
            page.VbsOutput.ToString().Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void VbsPageImplicitHandlersAndWindowOnload()
    {
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "Dim Hits\n" +
            "Sub Window_OnLoad()\n" +
            "    Hits = Hits + 1\n" +
            "End Sub\n" +
            "Sub btnGo_OnClick()\n" +
            "    Hits = Hits + 10\n" +
            "End Sub\n" +
            "Sub btnGo_MouseOver()\n" +
            "    Hits = Hits + 100\n" +
            "End Sub\n" +
            "Sub Probe()\n" +
            "    WScript.Echo \"hits=\" & Hits\n" +
            "End Sub\n" +
            "</script></head><body>\n" +
            "<input type=\"button\" id=\"btnGo\" value=\"go\">\n" +
            "</body></html>");

        Assert.Empty(page.ScriptErrors);
        Assert.NotNull(page.VbsSession);
        Assert.True(page.VbsSession.HasProcedure("btnGo_OnClick"));
        Assert.True(page.VbsSession.HasProcedure("Window_OnLoad"));

        // window_onload fires at parse-complete, id_OnClick on the click.
        page.VbsSession.Call("Window_OnLoad");
        page.VbsSession.Call("btnGo_OnClick");
        page.VbsSession.Call("btnGo_MouseOver");
        page.VbsSession.Call("Probe");

        Assert.Equal(new[] { "hits=111" },
            page.VbsOutput.ToString().Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void SafetyGatesHoldFromPageScript()
    {
        // 1) CreateObject: only Scripting.Dictionary; 429 for everything else.
        var host = new RecordingHost();
        var session = CreateSession(
            "On Error Resume Next\n" +
            "Set d = CreateObject(\"Scripting.Dictionary\")\n" +
            "WScript.Echo TypeName(d)\n" +
            "Set w = CreateObject(\"WScript.Shell\")\n" +
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "Set f = CreateObject(\"Scripting.FileSystemObject\")\n" +
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "Set x = CreateObject(\"MSXML2.XMLHttp\")\n" +
            "WScript.Echo Err.Number",
            host);
        Run(session);
        Assert.Equal(new[] { "Dictionary", "429", "429", "429" }, host.Lines);

        // 2) GetObject: always denied in the page host.
        host = new RecordingHost();
        session = CreateSession(
            "On Error Resume Next\n" +
            "Set o = GetObject(\"C:\\evil.txt\")\n" +
            "WScript.Echo Err.Number",
            host);
        Run(session);
        Assert.Equal(new[] { "429" }, host.Lines);
    }

    [Fact]
    public void VbsWindowSurfaceFromPageScript()
    {
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "WScript.Echo TypeName(window)\n" +
            "window.status = \"Loading done\"\n" +
            "WScript.Echo window.status\n" +
            "WScript.Echo window.self Is window.window\n" +
            "WScript.Echo window.document Is document\n" +
            "WScript.Echo navigator.appName = \"Microsoft Internet Explorer\"\n" +
            "WScript.Echo InStr(navigator.userAgent, \"Mozilla\") > 0\n" +
            "Dim rc\n" +
            "rc = window.setTimeout(\"WScript.Echo 1\", 100)\n" +
            "WScript.Echo rc > 0\n" +
            "window.execScript \"WScript.Echo 42\"\n" +
            "</script></head><body>\n" +
            "<input type=\"button\" id=\"btn1\" value=\"x\">\n" +
            "<script language=\"VBScript\">\n" +
            "Dim b\n" +
            "Set b = window.document.getElementById(\"btn1\")\n" +
            "b.value = \"clicked\"\n" +
            "WScript.Echo document.getElementById(\"btn1\").value\n" +
            "WScript.Echo b.tagName\n" +
            "</script></body></html>");

        Assert.Empty(page.ScriptErrors);
        var lines = page.VbsOutput.ToString()
            .Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            "Window",
            "Loading done",
            "True",
            "True",
            "True",
            "True",
            "True",
            "42",
            "clicked",
            "INPUT"
        }, lines);
    }

    [Fact]
    public void VbsTimersFireFromPageScript()
    {
        // setTimeout/setInterval callbacks must actually FIRE (checklist §11).
        // The harness registers into the JS interpreter's real timer queue;
        // pumping TickTimers() with the clock advanced runs the callbacks:
        // a GetRef argument invokes its procedure, a string argument runs as
        // a procedure name or a line of code. clear* removes the timer.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "Sub fired_sub\n" +
            "  WScript.Echo \"sub-ran\"\n" +
            "End Sub\n" +
            "Sub tick_now\n" +
            "  WScript.Echo \"tick\"\n" +
            "End Sub\n" +
            "Sub clear_it\n" +
            "  window.clearInterval(id2)\n" +
            "End Sub\n" +
            "Dim id1, id2\n" +
            "id1 = window.setTimeout(GetRef(\"fired_sub\"), 50)\n" +
            "id2 = window.setInterval(\"tick_now\", 50)\n" +
            "WScript.Echo id1 > 0\n" +
            "WScript.Echo id2 > 0\n" +
            "</script></head><body></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));

        System.Threading.Thread.Sleep(120);
        page.Interpreter.TickTimers();

        string output = page.VbsOutput.ToString();
        Assert.Contains("True", output.Split("\n", StringSplitOptions.TrimEntries));
        Assert.Contains("sub-ran", output);                       // GetRef fired
        Assert.Contains("tick", output);                          // string fired
        int ticks = output.Split("tick", StringSplitOptions.RemoveEmptyEntries).Length - 1;
        Assert.True(ticks >= 1, "interval fired at least once, ticks=" + ticks);

        // clear the interval, pump again past its period, assert no new tick.
        page.VbsSession!.Call("clear_it");
        System.Threading.Thread.Sleep(120);
        page.Interpreter.TickTimers();
        string output2 = page.VbsOutput.ToString();
        int ticks2 = output2.Split("tick", StringSplitOptions.RemoveEmptyEntries).Length - 1;
        Assert.True(ticks2 == ticks, "clearInterval stopped the repeats: before=" + ticks + " after=" + ticks2);
    }

    [Fact]
    public void VbsGetRefOnElementEventFires()
    {
        // Checklist §4 (GetRef on event properties): assigning GetRef to an
        // element's event property from VBScript must route through the JS
        // dispatch chain, and firing the event must run the VBS procedure.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "Sub btn_go_Click\n" +
            "  WScript.Echo \"vbs-click-ran\"\n" +
            "End Sub\n" +
            "Sub wire_it\n" +
            "  document.getElementById(\"btnGo\").onclick = GetRef(\"btn_go_Click\")\n" +
            "  WScript.Echo \"wired\"\n" +
            "End Sub\n" +
            "</script></head><body>\n" +
            "<input type=\"button\" id=\"btnGo\" value=\"Go\">\n" +
            "<script language=\"VBScript\">\n" +
            "wire_it\n" +
            "</script></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));
        Assert.Contains("wired", page.VbsOutput.ToString());

        // Fire the click through the same interpreter the page used.
        var btn = page.Document.GetElementByIdFast("btnGo");
        Assert.NotNull(btn);
        var wrapper = Retro96.Engine.Js.DomBindings.WrapElement(btn!, page.State);
        var onclick = wrapper.Get("onclick");
        Assert.True(onclick.Type == Retro96.Engine.Js.JsType.Function,
            "onclick is a function after GetRef assignment, was: " + onclick.Type);
        page.Interpreter.CallFunction(onclick.GetFunction(),
            Retro96.Engine.Js.JsValue.FromObject(wrapper),
            Array.Empty<Retro96.Engine.Js.JsValue>());

        Assert.Contains("vbs-click-ran", page.VbsOutput.ToString());
    }

    [Fact]
    public void VbsWindowLocationScreenHistorySurface()
    {
        // Checklist §6: the VBS window surface exposes location (an object:
        // href/protocol/pathname + href write navigates), screen (real
        // metrics), history (length + back/forward/go), and the four
        // window sizing methods are accepted and recorded by the host.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "WScript.Echo TypeName(window.location)\n" +
            "WScript.Echo window.location.protocol\n" +
            "WScript.Echo window.location.pathname\n" +
            "WScript.Echo window.screen.width\n" +
            "WScript.Echo window.screen.colorDepth\n" +
            "WScript.Echo window.history.length\n" +
            "window.moveTo 10, 20\n" +
            "window.resizeTo 640, 480\n" +
            "window.location.href = \"http://example.com/next.htm\"\n" +
            "WScript.Echo \"done\"\n" +
            "</script></head><body></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));
        var lines = page.VbsOutput.ToString()
            .Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            "location",
            "file:",
            "/C:/web/page.htm",
            "800",
            "32",
            "0",
            "done"
        }, lines);
        Assert.Equal(new[]
        {
            "moveto(10,20)",
            "resizeto(640,480)",
            "location.href=http://example.com/next.htm"
        }, page.WindowCalls);
    }

    [Fact]
    public void VbsWindowUnloadAndErrorEvents()
    {
        // Checklist §8: window_onbeforeunload and window_onunload must RUN
        // at unload time (with a live session), window_onerror from the
        // error path, window_onresize/onscroll from the shell hooks.
        using var page = new VbsPageHarness();
        page.LoadHtml(
            "<html><head><script language=\"VBScript\">\n" +
            "Sub window_onbeforeunload\n" +
            "  WScript.Echo \"before-unload-ran\"\n" +
            "End Sub\n" +
            "Sub window_onunload\n" +
            "  WScript.Echo \"unload-ran\"\n" +
            "End Sub\n" +
            "Sub window_onerror\n" +
            "  WScript.Echo \"error-ran\"\n" +
            "End Sub\n" +
            "Sub window_onresize\n" +
            "  WScript.Echo \"resize-ran\"\n" +
            "End Sub\n" +
            "Sub window_onscroll\n" +
            "  WScript.Echo \"scroll-ran\"\n" +
            "End Sub\n" +
            "</script></head><body></body></html>");
        Assert.True(page.ScriptErrors.Count == 0,
            "script errors: " + string.Join(" | ", page.ScriptErrors));

        page.FireVbsWindowEvent("onresize");
        page.FireVbsWindowEvent("onscroll");
        Assert.True(page.VbsOutput.ToString().Contains("resize-ran") &&
                    page.VbsOutput.ToString().Contains("scroll-ran"),
            "resize/scroll handlers ran, output=[" + page.VbsOutput.ToString() + "]");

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

    [Fact]
    public void VbsPublicDefaultMember()
    {
        // VBScript 5.0 'Public Default' (checklist §12c): a class marks ONE
        // Function or Property Get as its default; implicit reads, calls and
        // writes route through it.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Greeter\n" +
            "  Public Default Function Greet(who)\n" +
            "    Greet = \"hi \" & who\n" +
            "  End Function\n" +
            "End Class\n" +
            "Dim g\n" +
            "Set g = New Greeter\n" +
            "WScript.Echo g(\"bob\")\n" +
            "\n" +
            "Class Box\n" +
            "  Public v\n" +
            "  Public Default Property Get Value\n" +
            "    Value = v\n" +
            "  End Property\n" +
            "  Public Property Let Value(nv)\n" +
            "    v = nv\n" +
            "  End Property\n" +
            "End Class\n" +
            "Dim b\n" +
            "Set b = New Box\n" +
            "b.v = 7\n" +
            "Dim got\n" +
            "got = b\n" +
            "WScript.Echo got\n" +
            "b = 42\n" +
            "WScript.Echo b.v\n",
            host);
        Run(session);
        Assert.Equal(new[] { "hi bob", "7", "42" }, host.Lines);

        // Duplicate Default members are a compile error (at class build).
        host = new RecordingHost();
        bool failed = false;
        try
        {
            session = CreateSession(
                "Class Bad\n" +
                "  Public Default Function A()\n" +
                "    A = 1\n" +
                "  End Function\n" +
                "  Public Default Function B()\n" +
                "    B = 2\n" +
                "  End Function\n" +
                "End Class",
                host);
            Run(session);
        }
        catch (VbsSyntaxException) { failed = true; }
        Assert.True(failed, "duplicate Default members must be rejected");
    }

    [Fact]
    public void VbsPageDocumentWriteStreamsIntoTheParse()
    {
        using var page = new VbsPageHarness();
        var written = new StringBuilder();
        // The harness's inline executor returns the VBS write buffer as the
        // parse-time insertion, exactly like the shell's RunVbsScript.
        var html =
            "<html><body>\n" +
            "<script language=\"VBScript\">\n" +
            "document.write \"<p id='wrote'>from vbs</p>\"\n" +
            "</script>\n" +
            "</body></html>";
        // Run manually: parse with a write-splicing executor.
        var url = Retro96.Engine.Network.ParsedUrl.Parse("file:///C:/web/page.htm");
        DomDocument doc = null!;
        doc = HtmlParser.Parse(html, url, new CookieStore(),
            (d, src, isVbs) =>
            {
                if (!isVbs) return "";
                var host = new VbsPageHarness.PageHost(page);
                page.VbsSession = VbsSession.Create(src, host,
                    new Dictionary<string, IVbsDispatchObject>
                    {
                        ["WScript"] = host.CreateWScriptObject(),
                        ["document"] = new VbsPageDocument(d, page)
                    });
                page.VbsSession.TryRun(out _);
                return page.DocumentWrite.ToString();
            });
        Assert.NotNull(doc.GetElementByIdFast("wrote"));
        Assert.Equal("from vbs", doc.GetElementByIdFast("wrote")?.InnerText);
    }

    // ── With ─────────────────────────────────────────────────────────────────

    [Fact]
    public void WithBlockQualifiesMembersAgainstTheWithObject()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Point\n" +
            "    Public X, Y\n" +
            "End Class\n" +
            "Dim p\n" +
            "Set p = New Point\n" +
            "With p\n" +
            "    .X = 3\n" +
            "    .Y = .X + 1\n" +
            "End With\n" +
            "With WScript\n" +
            "    .Echo p.X & \",\" & p.Y\n" +
            "End With",
            host);

        Run(session);

        Assert.Equal(new[] { "3,4" }, host.Lines);
    }

    [Fact]
    public void NestedWithMasksOuterMembersUntilFullyQualified()
    {
        // Microsoft VBScript docs: "because members of outer With blocks are
        // masked within the inner With blocks, you must provide a fully
        // qualified object reference in an inner With block to any member of
        // an object in an outer With block." The unqualified .Name inside
        // the inner block must therefore FAIL with 438 (masked, not
        // resolved to the outer object), and the qualified a.Name succeeds.
        var host = new RecordingHost();
        var session = CreateSession(
            "Class A\n" +
            "    Public Name\n" +
            "End Class\n" +
            "Class B\n" +
            "    Public Title\n" +
            "End Class\n" +
            "Dim a, b\n" +
            "Set a = New A\n" +
            "Set b = New B\n" +
            "With a\n" +
            "    .Name = \"outer\"\n" +
            "    With b\n" +
            "        .Title = \"inner\"\n" +
            "        a.Name = \"outer2\"\n" +
            "    End With\n" +
            "End With\n" +
            "WScript.Echo a.Name, b.Title",
            host);

        Run(session);

        Assert.Equal(new[] { "outer2 inner" }, host.Lines);

        // Unqualified reference to the outer object's member inside the
        // inner block is masked -> error 438, not a silent outer fallback.
        var maskedHost = new RecordingHost();
        var maskedSession = CreateSession(
            "Class A\n" +
            "    Public Name\n" +
            "End Class\n" +
            "Class B\n" +
            "    Public Title\n" +
            "End Class\n" +
            "Dim a, b\n" +
            "Set a = New A\n" +
            "Set b = New B\n" +
            "With a\n" +
            "    With b\n" +
            "        .Name = \"n\"\n" +
            "    End With\n" +
            "End With",
            maskedHost);

        Assert.False(maskedSession.TryRun(out var error));
        Assert.Equal(VbsErrorNumbers.ObjectDoesntSupport, error?.Number);
        Assert.Contains("Name", error?.Description);
    }

    // ── Class / Property / Me / New ──────────────────────────────────────────

    [Fact]
    public void ClassFieldsMethodsAndReferenceSemantics()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Counter\n" +
            "    Private mCount\n" +
            "    Public Sub Increment()\n" +
            "        mCount = mCount + 1\n" +
            "    End Sub\n" +
            "    Public Function Describe(prefix)\n" +
            "        Describe = prefix & \":\" & mCount\n" +
            "    End Function\n" +
            "    Public Property Get Count()\n" +
            "        Count = mCount\n" +
            "    End Property\n" +
            "End Class\n" +
            "Dim c, d\n" +
            "Set c = New Counter\n" +
            "Set d = c\n" +
            "c.Increment\n" +
            "c.Increment\n" +
            "WScript.Echo c.Count, c.Describe(\"n\"), c Is d, TypeName(c), IsObject(c)",
            host);

        Run(session);

        Assert.Equal(new[] { "2 n:2 True Counter True" }, host.Lines);
    }

    [Fact]
    public void PropertyGetLetRoundTripAndMeInsideAccessors()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Vec\n" +
            "    Public X, Y\n" +
            "    Public Property Get Length()\n" +
            "        Length = Sqr(Me.X * Me.X + Me.Y * Me.Y)\n" +
            "    End Property\n" +
            "End Class\n" +
            "Class Temperature\n" +
            "    Private mCelsius\n" +
            "    Public Property Get Celsius()\n" +
            "        Celsius = mCelsius\n" +
            "    End Property\n" +
            "    Public Property Let Celsius(value)\n" +
            "        If value < -273 Then Err.Raise 5, \"Temp\", \"below absolute zero\"\n" +
            "        mCelsius = value\n" +
            "    End Property\n" +
            "End Class\n" +
            "Dim v, t\n" +
            "Set v = New Vec\n" +
            "v.X = 3\n" +
            "v.Y = 4\n" +
            "Set t = New Temperature\n" +
            "t.Celsius = 25\n" +
            "WScript.Echo v.Length, t.Celsius",
            host);

        Run(session);

        Assert.Equal(new[] { "5 25" }, host.Lines);

        var failHost = new RecordingHost();
        var failSession = CreateSession(
            "Class Temperature\n" +
            "    Private mCelsius\n" +
            "    Public Property Let Celsius(value)\n" +
            "        If value < -273 Then Err.Raise 5, \"Temp\", \"below absolute zero\"\n" +
            "        mCelsius = value\n" +
            "    End Property\n" +
            "End Class\n" +
            "Dim t\n" +
            "Set t = New Temperature\n" +
            "t.Celsius = -300",
            failHost);
        Assert.False(failSession.TryRun(out var error));
        Assert.Equal(5, error?.Number);
        Assert.Equal("below absolute zero", error?.Description);
    }

    [Fact]
    public void PropertySetReceivesObjectReference()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Point\n" +
            "    Public X\n" +
            "End Class\n" +
            "Class Holder\n" +
            "    Private mObj\n" +
            "    Private Sub Class_Initialize()\n" +
            "        Set mObj = Nothing\n" +
            "    End Sub\n" +
            "    Public Property Get Item()\n" +
            "        Set Item = mObj\n" +
            "    End Property\n" +
            "    Public Property Set Item(o)\n" +
            "        Set mObj = o\n" +
            "    End Property\n" +
            "    Public Function HasValue()\n" +
            "        HasValue = Not mObj Is Nothing\n" +
            "    End Function\n" +
            "End Class\n" +
            "Dim h, p, q\n" +
            "Set h = New Holder\n" +
            "WScript.Echo h.HasValue\n" +
            "Set p = New Point\n" +
            "Set h.Item = p\n" +
            "Set q = h.Item\n" +
            "WScript.Echo h.HasValue, q Is p, q.X",
            host);

        Run(session);

        Assert.Equal(new[] { "False", "True True " }, host.Lines);
    }

    [Fact]
    public void IndexedPropertyGetAndLet()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Stack\n" +
            "    Private mItems()\n" +
            "    Private mTop\n" +
            "    Private Sub Class_Initialize()\n" +
            "        mTop = -1\n" +
            "        ReDim mItems(9)\n" +
            "    End Sub\n" +
            "    Public Sub Push(v)\n" +
            "        mTop = mTop + 1\n" +
            "        If mTop > UBound(mItems) Then ReDim Preserve mItems(mTop + 9)\n" +
            "        mItems(mTop) = v\n" +
            "    End Sub\n" +
            "    Public Property Get Item(i)\n" +
            "        Item = mItems(i)\n" +
            "    End Property\n" +
            "    Public Property Let Item(i, v)\n" +
            "        mItems(i) = v\n" +
            "    End Property\n" +
            "    Public Property Get Top()\n" +
            "        Top = mTop\n" +
            "    End Property\n" +
            "End Class\n" +
            "Dim s\n" +
            "Set s = New Stack\n" +
            "s.Push 10\n" +
            "s.Push 20\n" +
            "s.Item(0) = 99\n" +
            "WScript.Echo s.Item(0), s.Item(1), s.Top",
            host);

        Run(session);

        Assert.Equal(new[] { "99 20 1" }, host.Lines);
    }

    [Fact]
    public void ExitPropertyLeavesTheAccessorEarly()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Sign\n" +
            "    Public Property Get Of(v)\n" +
            "        If v > 0 Then\n" +
            "            Of = \"pos\"\n" +
            "            Exit Property\n" +
            "        End If\n" +
            "        Of = \"nonpos\"\n" +
            "    End Property\n" +
            "End Class\n" +
            "Dim g\n" +
            "Set g = New Sign\n" +
            "WScript.Echo g.Of(5), g.Of(-5)",
            host);

        Run(session);

        Assert.Equal(new[] { "pos nonpos" }, host.Lines);
    }

    [Fact]
    public void ClassInitializeRunsDuringNew()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Widget\n" +
            "    Public Name\n" +
            "    Public Log\n" +
            "    Private Sub Class_Initialize()\n" +
            "        Name = \"widget\"\n" +
            "        Log = \"created:\" & Name\n" +
            "    End Sub\n" +
            "End Class\n" +
            "Dim w\n" +
            "Set w = New Widget\n" +
            "WScript.Echo w.Log, w.Name",
            host);

        Run(session);

        Assert.Equal(new[] { "created:widget widget" }, host.Lines);
    }

    [Fact]
    public void ClassTerminateRunsAtSessionTeardown()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Canary\n" +
            "    Private Sub Class_Terminate()\n" +
            "        TermCount = TermCount + 1\n" +
            "    End Sub\n" +
            "End Class\n" +
            "Dim TermCount\n" +
            "Dim a, b\n" +
            "Set a = New Canary\n" +
            "Set b = New Canary\n" +
            "WScript.Echo TermCount",
            host);

        Run(session);
        Assert.Equal(new[] { "" }, host.Lines);

        session.Terminate();
        Assert.True(session.TryRun("WScript.Echo TermCount", out var error), error?.ToString());
        Assert.Equal(new[] { "", "2" }, host.Lines);
    }

    [Fact]
    public void PrivateMembersAreInvisibleOutsideTheClass()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Secret\n" +
            "    Private Hidden\n" +
            "    Public Sub Seed()\n" +
            "        Hidden = 42\n" +
            "    End Sub\n" +
            "    Public Function Read()\n" +
            "        Read = Hidden\n" +
            "    End Function\n" +
            "End Class\n" +
            "Dim s\n" +
            "Set s = New Secret\n" +
            "s.Seed\n" +
            "On Error Resume Next\n" +
            "x = s.Hidden\n" +
            "WScript.Echo Err.Number\n" +
            "On Error GoTo 0\n" +
            "WScript.Echo s.Read()",
            host);

        Run(session);

        Assert.Equal(new[] { "438", "42" }, host.Lines);
    }

    [Fact]
    public void ClassesAreSharedAcrossScriptBlocks()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Point\n" +
            "    Public X\n" +
            "End Class",
            host);

        Run(session);
        Assert.True(session.TryRun(
            "Dim p\nSet p = New Point\np.X = 7\nWScript.Echo p.X", out var error),
            error?.ToString());

        Assert.Equal(new[] { "7" }, host.Lines);
    }

    [Fact]
    public void DuplicateClassMembersAreCompileError1041()
    {
        Assert.False(VbsEngine.TryCompile(
            "Class C\nPublic X\nPrivate X\nEnd Class", out _, out var fieldDup));
        Assert.Equal(1041, fieldDup?.Number);

        Assert.False(VbsEngine.TryCompile(
            "Class C\nPublic Property Get V()\nEnd Property\nPublic Function V()\nEnd Function\nEnd Class",
            out _, out var mixedDup));
        Assert.Equal(1041, mixedDup?.Number);
    }

    [Fact]
    public void PublicPrivateOnScriptLevelProceduresParses()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Public Sub Hello()\n" +
            "    WScript.Echo \"hello\"\n" +
            "End Sub\n" +
            "Private Function Add(a, b)\n" +
            "    Add = a + b\n" +
            "End Function\n" +
            "Hello\n" +
            "WScript.Echo Add(1, 2)",
            host);

        Run(session);

        Assert.Equal(new[] { "hello", "3" }, host.Lines);
    }

    // ── Array / Filter / RGB ─────────────────────────────────────────────────

    [Fact]
    public void ArrayFilterAndRgbBuiltins()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim a, f\n" +
            "a = Array(1, 2, 3)\n" +
            "WScript.Echo UBound(a), a(0), a(2)\n" +
            "f = Filter(Array(\"apple\", \"banana\", \"cherry\"), \"an\")\n" +
            "WScript.Echo UBound(f), Join(f, \";\")\n" +
            "f = Filter(Array(\"apple\", \"banana\", \"cherry\"), \"AN\", True, vbTextCompare)\n" +
            "WScript.Echo Join(f, \",\")\n" +
            "f = Filter(Array(\"apple\", \"banana\"), \"an\", False)\n" +
            "WScript.Echo Join(f, \",\")\n" +
            "f = Filter(Array(\"x\", \"y\"), \"zzz\")\n" +
            "WScript.Echo UBound(f)\n" +
            "WScript.Echo RGB(255, 0, 0), RGB(1, 2, 3), RGB(0, 0, 255)",
            host);

        Run(session);

        Assert.Equal(new[]
        {
            "2 1 3",
            "0 banana",
            "banana",
            "apple",
            "-1",
            "255 197121 16711680"
        }, host.Lines);
    }

    // ── Eval / Execute / ExecuteGlobal ───────────────────────────────────────

    [Fact]
    public void EvalTreatsAssignmentAsComparisonAndUsesCallerScope()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim x\n" +
            "x = 5\n" +
            "WScript.Echo Eval(\"x = 5\"), Eval(\"x = 6\"), Eval(\"x + 1\")\n" +
            "Function DoubleEval(n)\n" +
            "    Dim q\n" +
            "    q = n * 2\n" +
            "    DoubleEval = Eval(\"q + 1\")\n" +
            "End Function\n" +
            "WScript.Echo DoubleEval(10)\n" +
            "Execute \"x = 6\"\n" +
            "WScript.Echo x",
            host);

        Run(session);

        Assert.Equal(new[] { "True False 6", "21", "6" }, host.Lines);
    }

    [Fact]
    public void ExecuteRunsInCallerScopeWhileExecuteGlobalRunsInGlobalScope()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Sub Inner()\n" +
            "    Dim lv\n" +
            "    lv = 1\n" +
            "    Execute \"lv = lv + 41\"\n" +
            "    WScript.Echo lv\n" +
            "End Sub\n" +
            "Inner\n" +
            "Sub Outer()\n" +
            "    Dim marker\n" +
            "    marker = \"local\"\n" +
            "    ExecuteGlobal \"marker = \"\"global\"\"\"\n" +
            "End Sub\n" +
            "Dim marker\n" +
            "Call Outer()\n" +
            "WScript.Echo marker",
            host);

        Run(session);

        Assert.Equal(new[] { "42", "global" }, host.Lines);
    }

    [Fact]
    public void ExecuteDefinesCallableProceduresAndClassesGlobally()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Execute \"Function MadeUp(n)\" & vbCrLf & \"MadeUp = n * 3\" & vbCrLf & \"End Function\"\n" +
            "WScript.Echo MadeUp(4)\n" +
            "Execute \"Class Dyn\" & vbCrLf & \"Public V\" & vbCrLf & \"End Class\"\n" +
            "Dim d\n" +
            "Set d = New Dyn\n" +
            "d.V = 9\n" +
            "WScript.Echo d.V",
            host);

        Run(session);

        Assert.Equal(new[] { "12", "9" }, host.Lines);
    }

    // ── GetRef ───────────────────────────────────────────────────────────────

    [Fact]
    public void GetRefRoundTripAndUnknownName()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Function Twice(n)\n" +
            "    Twice = n * 2\n" +
            "End Function\n" +
            "Dim f\n" +
            "Set f = GetRef(\"Twice\")\n" +
            "WScript.Echo f(21), f(1) + f(2)\n" +
            "Sub Apply(fn, v)\n" +
            "    WScript.Echo fn(v)\n" +
            "End Sub\n" +
            "Apply GetRef(\"Twice\"), 5\n" +
            "On Error Resume Next\n" +
            "Set g = GetRef(\"DoesNotExist\")\n" +
            "WScript.Echo Err.Number",
            host);

        Run(session);

        Assert.Equal(new[] { "42 6", "10", "5" }, host.Lines);
    }

    // ── Err.HelpFile / HelpContext ───────────────────────────────────────────

    [Fact]
    public void ErrHelpFileAndHelpContextReadWriteAndRaise()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Err.HelpFile = \"vbs5.chm\"\n" +
            "Err.HelpContext = 4242\n" +
            "WScript.Echo Err.HelpFile, Err.HelpContext\n" +
            "On Error Resume Next\n" +
            "Err.Raise 5, \"src\", \"desc\", \"custom.chm\", 77\n" +
            "WScript.Echo Err.HelpFile, Err.HelpContext, Err.Number\n" +
            "Err.Clear\n" +
            "WScript.Echo Err.HelpFile, Err.HelpContext, Err.Number",
            host);

        Run(session);

        Assert.Equal(new[]
        {
            "vbs5.chm 4242",
            "custom.chm 77 5",
            " 0 0"
        }, host.Lines);
    }

    // ── RegExp ───────────────────────────────────────────────────────────────

    [Fact]
    public void ByteVariantAndMiscBuiltinsHaveTeeth()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            // Byte variants operate on bytes, not characters.
            "WScript.Echo AscB(\"A\"), AscW(ChrW(931)), ChrB(66), ChrW(931)\n" +
            "WScript.Echo InStrB(\"abc\", \"b\"), LeftB(\"abcdef\", 3), LenB(\"abc\")\n" +
            "WScript.Echo MidB(\"abcdef\", 2, 3), RightB(\"abcdef\", 2)\n" +
            // Misc strings and dates with edge shapes.
            "WScript.Echo StrReverse(\"abc\"), InStrRev(\"abcabc\", \"a\")\n" +
            "WScript.Echo WeekdayName(3), MonthName(12)\n" +
            // Timer ticks up; Eqv/Imp are bitwise on integers too.
            "WScript.Echo Timer > 0\n" +
            "WScript.Echo (5 Eqv 3), (5 Imp 0), (0 Imp 5), (5 Imp 5)",
            host);
        Run(session);
        Assert.Equal(new[]
        {
            "65 931 B Σ",
            "2 abc 3",
            "bcd ef",
            "cba 4",
            "Tuesday December",
            "True",
            "-7 -6 -1 -1"
        }, host.Lines);
    }

    [Fact]
    public void ColorConstantsMatchRGBValues()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "WScript.Echo vbBlack, vbRed, vbGreen, vbYellow\n" +
            "WScript.Echo vbBlue, vbMagenta, vbCyan, vbWhite\n" +
            "WScript.Echo vbRed = RGB(255, 0, 0), vbWhite = RGB(255, 255, 255)",
            host);
        Run(session);
        Assert.Equal(new[]
        {
            "0 255 65280 65535",
            "16711680 16711935 16776960 16777215",
            "True True"
        }, host.Lines);
    }

    [Fact]
    public void GetLocaleSetLocaleRoundTrip()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim prev\n" +
            "WScript.Echo GetLocale() = 127\n" +           // starts invariant (LCID 127)
            "prev = SetLocale(\"de-DE\")\n" +             // German: comma decimal
            "WScript.Echo prev, GetLocale()\n" +          // 127 then 1031
            "WScript.Echo FormatNumber(1234.5)\n" +         // 1.234,50 in de-DE
            "SetLocale prev\n" +
            "WScript.Echo FormatNumber(1234.5)\n" +         // back to invariant
            "On Error Resume Next\n" +
            "SetLocale(\"xx-ZZ\")\n" +                     // bogus name -> 5
            "WScript.Echo Err.Number",
            host);
        Run(session);
        string german = host.Lines[2];
        Assert.Contains("1.234,50", german);      // de-DE grouping + comma decimal
        Assert.Equal(new[]
        {
            "True",
            "127 1031",
            german,
            "1,234.50",                            // invariant default restored
            "5"
        }, host.Lines);
    }

    [Fact]
    public void ScriptingDictionaryFullMemberSurface()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim d, items, keys\n" +
            "Set d = CreateObject(\"Scripting.Dictionary\")\n" +
            "d.Add \"a\", 1\n" +
            "d.Add \"b\", 2\n" +
            "WScript.Echo d.Count, d.Exists(\"a\"), d.Exists(\"z\")\n" +
            "items = d.Items\n" +
            "keys = d.Keys\n" +
            "WScript.Echo items(0), keys(0), items(1), keys(1)\n" +
            "d(\"a\") = 41\n" +                      // default Item put
            "WScript.Echo d(\"a\")\n" +               // default Item get
            "d.Item(\"b\") = d.Item(\"b\") * 10\n" +
            "WScript.Echo d(\"b\")\n" +
            "d.Key(\"b\") = \"c\"\n" +               // rename
            "WScript.Echo d.Exists(\"b\"), d.Exists(\"c\"), d(\"c\")\n" +
            "d.Remove \"a\"\n" +
            "WScript.Echo d.Count\n" +
            "d.RemoveAll\n" +
            "WScript.Echo d.Count",
            host);
        Run(session);
        Assert.Equal(new[]
        {
            "2 True False",
            "1 a 2 b",
            "41",
            "20",
            "False True 20",
            "1",
            "0"
        }, host.Lines);
    }

    [Fact]
    public void ScriptingDictionaryDuplicateKeyAndCompareModeErrors()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim d\n" +
            "Set d = CreateObject(\"Scripting.Dictionary\")\n" +
            "d.CompareMode = 1\n" +                    // vbTextCompare BEFORE data
            "d.Add \"Key\", 1\n" +
            "WScript.Echo d.Exists(\"KEY\"), d(\"key\")\n" +
            "On Error Resume Next\n" +
            "d.Add \"key\", 2\n" +                    // duplicate under text compare
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "d.Remove \"nope\"\n" +                   // missing -> 32811
            "WScript.Echo Err.Number",
            host);
        Run(session);
        Assert.Equal(new[] { "True 1", "457", "32811" }, host.Lines);
    }

    [Fact]
    public void ScriptingDictionaryDeniesOtherProgIdsInPageHost()
    {
        // The browser host allows ONLY Scripting.Dictionary. The WSH test
        // host shares that policy (429 for everything else).
        var host = new RecordingHost();
        var session = CreateSession(
            "On Error Resume Next\n" +
            "Set sh = CreateObject(\"WScript.Shell\")\n" +
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "Set fso = CreateObject(\"Scripting.FileSystemObject\")\n" +
            "WScript.Echo Err.Number",
            host);
        Run(session);
        Assert.Equal(new[] { "429", "429" }, host.Lines);
    }

    [Fact]
    public void RegExpRejects55SyntaxWithSyntaxError5017()
    {
        // VBScript 5.0 shipped the RegExp 1.0 engine; lazy quantifiers,
        // {n,m} intervals, non-capturing groups and lookahead arrived with
        // the 5.5 engine and must fail with error 5017 here.
        string[] patterns =
        {
            "a*?", "a+?", "a??",           // lazy quantifiers (5.5)
            "a{2,4}", "a{2,}", "a{2}",     // {n,m} intervals (5.5)
            "(?:ab)+",                      // non-capturing groups (5.5)
            "a(?=b)", "a(?!b)",            // lookahead (5.5)
            "(?i)abc",                      // inline options (5.5)
            "\\Aabc", "abc\\Z",            // \\A/\\Z anchors (5.5)
            "\\u0041",                      // \\u escapes (5.5)
        };
        foreach (string pattern in patterns)
        {
            var host = new RecordingHost();
            var session = CreateSession(
                "Dim re\n" +
                "Set re = New RegExp\n" +
                "re.Pattern = \"" + pattern + "\"\n" +
                "On Error Resume Next\n" +
                "re.Test \"x\"\n" +
                "WScript.Echo Err.Number",
                host);
            Run(session);
            Assert.Equal(new[] { "5017" }, host.Lines);
        }
    }

    [Fact]
    public void RegExpAccepts50EraSyntax()
    {
        // Everything the 1.0 engine did support keeps working.
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim re\n" +
            "Set re = New RegExp\n" +
            "re.Global = True\n" +
            "re.Pattern = \"\\d+\"\n" +
            "WScript.Echo re.Test(\"ab12\")\n" +
            "re.Pattern = \"(ab)+c?\"\n" +
            "WScript.Echo re.Test(\"ababcx\")\n" +
            "re.Pattern = \"\\sc\\w+\"\n" +
            "WScript.Echo re.Test(\" big cat\")\n" +
            "re.Pattern = \"a|b|cd\"\n" +
            "WScript.Echo re.Test(\"cd\")\n" +
            "re.Pattern = \"(a)\\1\"\n" +
            "WScript.Echo re.Test(\"aa\")\n" +
            "re.Pattern = \"\\x41\"\n" +
            "WScript.Echo re.Test(\"A\")\n" +
            "re.Pattern = \"a{2\"\n" +        // literal brace, not an interval
            "WScript.Echo re.Test(\"a{2\")",
            host);
        Run(session);
        Assert.Equal(new[] { "True", "True", "True", "True", "True", "True", "True" },
            host.Lines);
    }

    [Fact]
    public void RegExpHasNoMultilineOrSubMatchesIn50()
    {
        // Multiline and SubMatches are 5.5; a 5.0 object answers 438.
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim re, ms\n" +
            "Set re = New RegExp\n" +
            "On Error Resume Next\n" +
            "re.Multiline = True\n" +
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "re.Pattern = \"(a)(b)\"\n" +
            "Set ms = re.Execute(\"ab\")\n" +
            "WScript.Echo ms(0).SubMatches.Count\n" +
            "WScript.Echo Err.Number\n" +
            "Err.Clear\n" +
            "WScript.Echo re.Test(\"ab\")",
            host);
        Run(session);
        // 438 = Object doesn't support this property or method; the last
        // line proves the object still works after the failed probes.
        Assert.Equal(new[] { "438", "438", "True" }, host.Lines);
    }

    [Fact]
    public void RegExpViaNewSupportsTestReplaceExecute()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim re, ms, m, total\n" +
            "Set re = New RegExp\n" +
            "re.Pattern = \"\\d+\"\n" +
            "re.Global = True\n" +
            "WScript.Echo re.Test(\"ab12cd\"), re.Test(\"abc\")\n" +
            "WScript.Echo re.Replace(\"a1b22c\", \"X\")\n" +
            "Set ms = re.Execute(\"a1b22c333\")\n" +
            "WScript.Echo ms.Count\n" +
            "WScript.Echo ms(0).Value, ms(0).FirstIndex, ms(0).Length\n" +
            "WScript.Echo ms(2).Value, ms(2).FirstIndex, ms(2).Length\n" +
            "WScript.Echo ms.Item(1).Value\n" +
            "total = 0\n" +
            "For Each m In ms\n" +
            "    total = total + m.Length\n" +
            "Next\n" +
            "WScript.Echo total",
            host);

        Run(session);

        Assert.Equal(new[]
        {
            "True False",
            "aXbXc",
            "3",
            "1 1 1",
            "333 6 3",
            "22",
            "6"
        }, host.Lines);
    }

    [Fact]
    public void RegExpGlobalFlagAndIgnoreCase()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim re, ms\n" +
            "Set re = New RegExp\n" +
            "re.Pattern = \"abc\"\n" +
            "re.Global = False\n" +
            "WScript.Echo re.Replace(\"abcabc\", \"!\")\n" +
            "Set ms = re.Execute(\"abcabc\")\n" +
            "WScript.Echo ms.Count\n" +
            "re.IgnoreCase = True\n" +
            "WScript.Echo re.Test(\"ABC\")\n" +
            "re.IgnoreCase = False\n" +
            "WScript.Echo re.Test(\"ABC\")",
            host);

        Run(session);

        Assert.Equal(new[] { "!abc", "1", "True", "False" }, host.Lines);
    }

    [Fact]
    public void RegExpViaCreateObjectWhenHostOptsIn()
    {
        var host = new RegExpAllowingHost();
        var session = VbsSession.Create(source:
            "Dim re\n" +
            "Set re = CreateObject(\"VBScript.RegExp\")\n" +
            "re.Pattern = \"world\"\n" +
            "re.IgnoreCase = True\n" +
            "WScript.Echo re.Test(\"Hello World\")",
            host, new Dictionary<string, IVbsDispatchObject>
            {
                ["WScript"] = host.CreateWScriptObject()
            });

        Assert.True(session.TryRun(out var error), error?.ToString());
        Assert.Equal(new[] { "True" }, host.Lines);
    }

    [Fact]
    public void RegExpBadPatternRaisesError5017()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim re\n" +
            "Set re = New RegExp\n" +
            "re.Pattern = \"(unclosed\"\n" +
            "WScript.Echo re.Test(\"x\")",
            host);

        Assert.False(session.TryRun(out var error));
        Assert.Equal(5017, error?.Number);
    }

    // ── Escape / Unescape ────────────────────────────────────────────────────

    [Fact]
    public void EscapeAndUnescapeFollowJScriptSemantics()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "WScript.Echo Escape(\"a b&c\")\n" +
            "WScript.Echo Unescape(\"a%20b%26c\")\n" +
            "WScript.Echo Escape(Chr(233))\n" +
            "WScript.Echo Unescape(\"%u00E9\") = Chr(233)\n" +
            "WScript.Echo Unescape(\"100%\")",
            host);

        Run(session);

        Assert.Equal(new[] { "a%20b%26c", "a b&c", "%E9", "True", "100%" }, host.Lines);
    }

    // ── Edge cases ───────────────────────────────────────────────────────────

    [Fact]
    public void NewOnUndefinedClassRaises424()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim x\nSet x = New NoSuchClass",
            host);

        Assert.False(session.TryRun(out var error));
        Assert.Equal(424, error?.Number);
    }

    [Fact]
    public void MeOutsideClassIsACompileError()
    {
        Assert.False(VbsEngine.TryCompile("Sub S()\nx = Me.Name\nEnd Sub", out _, out var error));
        Assert.Equal(1002, error?.Number);
    }

    [Fact]
    public void WithNothingRaises91()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim x\nSet x = Nothing\nWith x\nWScript.Echo \"unreachable\"\nEnd With",
            host);

        Assert.False(session.TryRun(out var error));
        Assert.Equal(91, error?.Number);
    }

    [Fact]
    public void UserProceduresShadowExecute()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Sub Execute(s)\n" +
            "    WScript.Echo \"shadow:\" & s\n" +
            "End Sub\n" +
            "Execute \"hi\"",
            host);

        Run(session);

        Assert.Equal(new[] { "shadow:hi" }, host.Lines);
    }

    [Fact]
    public void EmptyArrayAndEmptyEval()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Dim a\n" +
            "a = Array()\n" +
            "WScript.Echo UBound(a)\n" +
            "On Error Resume Next\n" +
            "x = Eval(\"\")\n" +
            "WScript.Echo Err.Number",
            host);

        Run(session);

        Assert.Equal(new[] { "-1", "1002" }, host.Lines);
    }

    // ── ScriptEngine* / Debug / Stop ─────────────────────────────────────────

    [Fact]
    public void ScriptEngineVersionSurfaceReportsVbScriptFive()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "WScript.Echo ScriptEngine(), ScriptEngineMajorVersion(), " +
            "ScriptEngineMinorVersion(), ScriptEngineBuildVersion()\n" +
            "WScript.Echo WScript.ScriptEngineMajorVersion, WScript.ScriptEngineBuildVersion",
            host);

        Run(session);

        Assert.Equal(new[] { "VBScript 5 0 6325", "5 6325" }, host.Lines);
    }

    [Fact]
    public void DebugWriteBuffersAndWriteLineFlushes()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Debug.Write \"ab\"\n" +
            "Debug.Write \"cd\"\n" +
            "Debug.WriteLine \"ef\"\n" +
            "Debug.WriteLine \"gh\"\n" +
            "Stop\n" +
            "WScript.Echo \"after stop\"",
            host);

        Run(session);

        Assert.Equal(new[] { "abcdef", "gh", "after stop" }, host.Lines);
    }

    [Fact]
    public void AssignmentThroughAMethodCallResultParsesAndRuns()
    {
        var host = new RecordingHost();
        var session = CreateSession(
            "Class Box\n" +
            "    Public Value\n" +
            "End Class\n" +
            "Class Doc\n" +
            "    Private mBox\n" +
            "    Public Function Find(id)\n" +
            "        If IsEmpty(mBox) Then Set mBox = New Box\n" +
            "        Set Find = mBox\n" +
            "    End Function\n" +
            "End Class\n" +
            "Dim d\n" +
            "Set d = New Doc\n" +
            "d.Find(\"x\").Value = \"hi\"\n" +
            "WScript.Echo d.Find(\"x\").Value",
            host);

        Run(session);

        Assert.Equal(new[] { "hi" }, host.Lines);
    }
}
