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

        // The shipped browser runs the JIT tier everywhere (bytecode VM
        // underneath, unboxed loop regions + inline caches on top), falling
        // back to the bytecode VM only when the runtime refuses dynamic
        // code, and honouring an explicit RETRO96_JS_TIER override. Applied
        // before any host process (browser or plugin worker) can touch the
        // engine so no page-facing subsystem starts on the reference tier.
        Engine.Js.JsEngineOptions.ApplyShellDefaults();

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
}
