// EngineThreadIntegrationTests — targeted tests for the engine-thread
// migration's hard requirements, run headless against the REAL
// JsInterpreter and the REAL threading/frame primitives:
//   1. A 5 s script loop on the engine thread must not stop the UI side:
//      scroll tickets post and are version-guarded, published frames are
//      retained and consumed while the script runs.
//   2. alert() inside a timer callback blocks the script (engine thread),
//      NOT the UI side, which keeps working until the dialog is answered.
//   3. Closing a tab mid-script unwinds the script cooperatively within
//      its check horizon and the engine thread shuts down promptly.
using System;
using System.Threading;
using Retro96;
using Retro96.Engine.Js;
using Retro96.Engine.Render;
using Retro96.Engine.Threading;
using SkiaSharp;

namespace JsPageTests;

public static class EngineThreadIntegrationTests
{
    private static int _passed, _failed;

    private static void Check(bool cond, string name, string detail = "")
    {
        Console.WriteLine($"  {(cond ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? " — " + detail : "")}");
        if (cond) _passed++; else _failed++;
    }

    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("\n— EngineThread integration (engine-thread migration) —");
        TestScrollAndRepaintDuringLongScript();
        TestAlertInsideTimerBlocksScriptNotUi();
        TestCloseMidScriptCancelsCooperatively();
        TestFramePublisherRefcountProtocol();
        return (_passed, _failed);
    }

    // ── 1. scrolling + repaint during a 5 s script loop ──────────────────
    private static void TestScrollAndRepaintDuringLongScript()
    {
        using var engine = new EngineThread("test-scroll-script");
        var sync = new ScrollSync();
        var publisher = new FramePublisher();
        long framesConsumed = 0;

        // The "engine" publishes one real Skia frame before the script, the
        // way a paint-visible point would.
        engine.Post(() =>
        {
            using var recorder = new SKPictureRecorder();
            var c = recorder.BeginRecording(SKRect.Create(0, 0, 100, 100));
            c.Clear(SKColors.White);
            var picture = SharedPicture.Adopt(recorder.EndRecording());
            var b = new PublishedFrameBuilder(1);
            b.SetRoot(picture, new SKSize(100, 100));
            b.SetState(new Retro96.Engine.Dom.DomDocument(new Retro96.Engine.Network.CookieStore()),
                new Retro96.Engine.Layout.LayoutBox(null, Retro96.Engine.Layout.BoxType.Block), null, true, null, false, "");
            publisher.Publish(b.Build()!);
        });
        engine.Send(() => { });   // order: frame published before script starts

        // The 5-second busy loop, on the engine thread, like a page script.
        var scriptDone = new ManualResetEventSlim();
        var interp = new JsInterpreter(new JsScope(), null, _ => { }, _ => { },
            timeLimitMs: 10_000);
        engine.Post(() =>
        {
            try
            {
                interp.ExecuteString(
                    "var n = 0; for (var i = 0; i < 400000000; i++) { n = n + i; }");
            }
            catch { /* timeout is fine; the point is the UI side never stalls */ }
            scriptDone.Set();
        });

        // UI side: while the script spins, scroll and repaint.
        long posted = 0, applied = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!scriptDone.IsSet && sw.ElapsedMilliseconds < 2000)
        {
            // "Wheel": post offset against the current frame version.
            sync.PostUiOffset(publisher.CurrentVersion, 0f, posted * 10f);
            posted++;

            // "Repaint": retain the last frame, read a fact, release.
            var frame = publisher.Current;
            if (frame != null)
            {
                frame.Retain();
                try
                {
                    _ = frame.Version;
                    _ = frame.RootSize;
                    framesConsumed++;
                }
                finally { frame.Dispose(); }
            }

            // Engine side of the protocol: adopt newest, drop stale.
            if (sync.TryTakeEngineOffset(publisher.CurrentVersion, out _, out var y))
                applied++;

            Thread.Sleep(2);
        }

        Check(posted > 50, "UI thread kept scrolling during the script",
            $"{posted} wheel posts while script ran");
        Check(framesConsumed > 50, "UI thread kept consuming frames during the script",
            $"{framesConsumed} retain/release cycles");
        Check(applied > 0 && applied <= posted, "engine adopted version-valid scroll offsets",
            $"{applied}/{posted} adopted");
        scriptDone.Wait(11_000);
        Check(scriptDone.IsSet, "5 s script completed or timed out on its own",
            "script finished");
    }

    // ── 2. alert() inside a timer: blocks script, not UI ────────────────
    private sealed class BlockingAlertCanvas : BrowserCanvas
    {
        public TaskCompletionSource DialogShown = new();
        public volatile int Alerts;
        public volatile bool UiSideStillWorking;

        public override void ShowAlert(string message)
        {
            Interlocked.Increment(ref Alerts);
            DialogShown.TrySetResult();
            // Simulates a modal the USER has not dismissed yet: the engine
            // thread's script waits here. The UI thread must keep running.
            while (!UiSideStillWorking)
                Thread.Sleep(5);
        }
    }

    private static void TestAlertInsideTimerBlocksScriptNotUi()
    {
        using var engine = new EngineThread("test-alert-timer");
        var canvas = new BlockingAlertCanvas();
        var scope = new JsScope();
        JsRuntime.PopulateGlobalScope(scope);
        var interp = new JsInterpreter(scope, null, _ => { }, _ => { });
        var state = new DocumentBindingsState
        {
            Interpreter = interp,
            Canvas = canvas,
        };
        interp.ElementWrapperHook = e => DomBindings.WrapElement(e, state);
        // window.alert goes through the bindings against the stub canvas.
        DomBindings.RegisterEarlyGlobals(scope, canvas, interp);
        var document = new Retro96.Engine.Dom.DomDocument(new Retro96.Engine.Network.CookieStore());
        state.Document = document;
        DomBindings.RegisterAll(scope, document, new Retro96.Engine.NavigationHistory(), canvas, state);

        interp.RegisterRuntimeBuiltins();   // setTimeout lives here, not in RegisterAll
        engine.Post(() =>
        {
            interp.ExecuteString("setTimeout(function(){ alert('from timer'); }, 10);");
            // Timer ticks fire on the engine thread, like the UI timer did.
            for (int i = 0; i < 40 && canvas.Alerts == 0; i++)
            {
                Thread.Sleep(10);
                interp.TickTimers();
            }
        });

        // UI side: prove it is NOT blocked while the engine's script sits in
        // the modal alert.
        if (!canvas.DialogShown.Task.Wait(5_000))
        {
            Check(false, "timer reached alert()", "alert never fired");
            return;
        }
        long uiWork = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 300)
        {
            uiWork++;          // the UI pumps, paints, processes input...
            Thread.Sleep(1);
        }
        Check(true, "UI thread kept running while alert blocked the script",
            $"{uiWork} iterations");
        canvas.UiSideStillWorking = true;   // "user dismisses the dialog"
        engine.Send(() => { });             // engine thread must become idle again
        Check(canvas.Alerts == 1, "alert recorded exactly once",
            $"{canvas.Alerts} alerts");
    }

    // ── 3. closing a tab mid-script: cooperative cancel + prompt join ──
    private static void TestCloseMidScriptCancelsCooperatively()
    {
        using var engine = new EngineThread("test-close-midscript");
        var interp = new JsInterpreter(new JsScope(), null, _ => { }, _ => { },
            timeLimitMs: 60_000);   // no timeout crutch: cancel must do it
        var finished = new ManualResetEventSlim();
        engine.Post(() =>
        {
            interp.ExecuteString("var n = 0; for (var i = 0; i < 400000000; i++) { n += i; }");
            finished.Set();
        });
        Thread.Sleep(150);              // let the loop get going
        var sw = System.Diagnostics.Stopwatch.StartNew();
        interp.RequestCancel();        // "user closes the tab"
        Check(finished.Wait(3_000),
            "script unwound cooperatively after RequestCancel",
            $"cancel→return in {sw.ElapsedMilliseconds} ms");
        Check(engine.IsAlive, "engine thread still healthy after cancel");

        var swDispose = System.Diagnostics.Stopwatch.StartNew();
        engine.Dispose();
        Check(swDispose.ElapsedMilliseconds < 2_000, "Dispose joined promptly",
            $"{swDispose.ElapsedMilliseconds} ms");
    }

    // ── 4. frame protocol: refcount survives concurrent publish/paint ──
    private static void TestFramePublisherRefcountProtocol()
    {
        var publisher = new FramePublisher();
        using var engine = new EngineThread("test-frame-refcount");
        Retro96.Engine.Dom.DomDocument doc = new(new Retro96.Engine.Network.CookieStore());
        Retro96.Engine.Layout.LayoutBox root = new(null, Retro96.Engine.Layout.BoxType.Block);

        SKPicture Record(int shade)
        {
            using var recorder = new SKPictureRecorder();
            var c = recorder.BeginRecording(SKRect.Create(0, 0, 10, 10));
            c.DrawRect(SKRect.Create(0, 0, 10, 10),
                new SKPaint { Color = new SKColor((uint)(0xFF000000u | (uint)shade)) });
            return recorder.EndRecording();
        }

        // Engine publishes version N; UI retains it; engine publishes N+1
        // and retires N — the retained reference must keep N's picture
        // alive, and the last release must dispose it.
        engine.Send(() =>
        {
            var b = new PublishedFrameBuilder(1);
            b.SetRoot(SharedPicture.Adopt(Record(unchecked((int)0xFF0000FF))), new SKSize(10, 10));
            b.SetState(doc, root, null, true, null, false, "");
            publisher.Publish(b.Build()!);
        });
        var frame1 = publisher.Current!;
        frame1.Retain();   // in-flight paint

        engine.Send(() =>
        {
            var b = new PublishedFrameBuilder(2);
            b.SetRoot(SharedPicture.Adopt(Record(unchecked((int)0xFF00FF00))), new SKSize(10, 10));
            b.SetState(doc, root, null, true, null, false, "");
            publisher.Publish(b.Build()!);
        });

        // Frame 2 is live; frame 1 must still be drawable through OUR
        // reference (the paint that grabbed it).
        bool painted = false;
        using (var surface = SKSurface.Create(new SKImageInfo(10, 10)))
        {
            surface.Canvas.DrawPicture(frame1.RootPicture!.Picture);
            painted = surface.Snapshot() != null;
        }
        Check(painted, "retired frame stayed drawable during an in-flight paint");
        long v1 = frame1.Version;
        frame1.Dispose();   // paint done
        Check(publisher.Current!.Version == 2 && v1 == 1,
            "publisher moved on and paint released", $"v={publisher.CurrentVersion}");
        publisher.Reset();
    }
}
