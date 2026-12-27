using System;
using System.Text;
using System.Windows.Forms;

namespace Retro96;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Register legacy code-page encodings for both the browser host and
        // the isolated plugin worker.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // The shipped browser runs the fast tiers everywhere: the JS
        // engine and the VBScript engine both start on their JIT tier
        // (bytecode VM underneath, hot-procedure compilation on top),
        // falling back to the bytecode VM only when the runtime refuses
        // dynamic code, and honouring an explicit RETRO96_JS_TIER /
        // RETRO96_VBS_TIER override. Applied before any host process
        // (browser or plugin worker) can touch either engine so no
        // page-facing subsystem starts on the reference tier.
        Engine.Js.JsEngineOptions.ApplyShellDefaults();
        Engine.Vbs.VbsTierOptions.ApplyShellDefaults();

        if (Retro96.Plugins.PluginSandboxWorker.IsInvocation(args))
        {
            Retro96.Plugins.PluginSandboxWorker.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        // ISO-8859-1 and other legacy code pages are now registered above
        // before either the browser or plugin worker starts.

        Application.ThreadException += (sender, e) =>
        {
            MessageBox.Show(
                e.Exception.ToString(),
                "Unhandled UI Exception",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };

        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            try
            {
                MessageBox.Show(
                    e.ExceptionObject?.ToString() ?? "Unknown error",
                    "Unhandled Exception",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch
            {
                // No UI available during shutdown — nothing more we can do
            }
        };

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        // Select the process DPI context before creating any WinForms controls.
        // High-DPI mode is enabled by default and stored in UserSettings so
        // portable/legacy installs can explicitly opt out. PerMonitorV2 keeps
        // the Skia canvas and native shell controls in real device pixels on
        // each monitor; the compatibility mode below intentionally restores
        // Windows' legacy bitmap-scaled behaviour.
        var startupSettings = UserSettings.Load();
        Application.SetHighDpiMode(
            startupSettings.HighDpiScaleMode ? HighDpiMode.PerMonitorV2 : HighDpiMode.DpiUnaware);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        WarmUpJit();
        WarmUpVbsJit();

        try
        {
            var browser = new Form1(startupSettings);
            browser.Shown += (_, _) =>
                _ = System.Threading.Tasks.Task.Run(
                    WindowsSecurity.SweepStaleAppContainerProfiles);
            Application.Run(browser);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.ToString(),
                "Startup Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    // The first compile in a process also pays for .NET compiling our compiler. Pay it
    // here, not on the first page's click. Must run before any page has an engine: the
    // JS runtime has process-wide state, so never move this to a background thread.
    private static void WarmUpJit()
    {
        if (!Engine.Js.JsEngineOptions.JitEnabled) return;

        // Enough iterations to cross the hot threshold, with a global write and a
        // break so the loop-specializing emitter gets exercised too.
        const string hotLoop = @"
            var total = 0;
            function retro96JitWarmUp() {
                var i, j, x, y;
                for (i = 0; i < 4; i++) {
                    x = 0;
                    j = 0;
                    while (j < 50) {
                        y = x * x;
                        if (y > 4) break;
                        x = x * 0.5 + 0.5;
                        total = total + 1;
                        j = j + 1;
                    }
                }
                return total | 0;
            }
            retro96JitWarmUp();";

        try
        {
            var interpreter = new Engine.Js.JsInterpreter(
                new Engine.Js.JsScope(), null, _ => { }, _ => { });
            interpreter.ExecuteString(hotLoop);
        }
        catch (Exception ex)
        {
            // Only a speed-up: the browser must still start if it fails.
            DebugLog.WriteException("JIT warm-up", ex);
        }
    }

    // Same idea for the VBScript engine: the first hot procedure on the
    // first page would otherwise pay for .NET JIT-compiling the IL emitter,
    // the tier plumbing and the invoked helpers. One small procedure run
    // hot here crosses the threshold (call count plus loop back-edges)
    // with the shapes pages actually use — integral and double arithmetic,
    // locals, a branch with Exit Do and a global write — so the compile and
    // the fast paths settle before any page loads. Like the JS warm-up it
    // must run on the startup thread: the engine's tier state is
    // process-wide.
    private static void WarmUpVbsJit()
    {
        if (!Engine.Vbs.VbsTierOptions.JitEnabled) return;

        const string hotLoop = @"
            Dim total
            total = 0
            Function Retro96VbsJitWarmUp()
                Dim i, j, x, y
                For i = 1 To 31
                    x = 0
                    j = 0
                    Do While j < 50
                        y = x * x
                        If y > 4 Then Exit Do
                        x = x + 1
                        total = total + 1
                        j = j + 1
                    Loop
                Next
                Retro96VbsJitWarmUp = total
            End Function
            Retro96VbsJitWarmUp()";

        try
        {
            Engine.Vbs.VbsEngine.Run(hotLoop, new Engine.Vbs.SandboxedVbsHost());
        }
        catch (Exception ex)
        {
            // Only a speed-up: the browser must still start if it fails.
            DebugLog.WriteException("VBS JIT warm-up", ex);
        }
    }
}
