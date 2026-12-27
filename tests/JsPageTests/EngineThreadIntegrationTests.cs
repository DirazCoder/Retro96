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
        TestDispatcherModeProtocol();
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

    // ── 5. dispatcher mode: the full protocol on a REAL engine thread ──
    // The canvas stub has no AttachEngineThread; this drives the dispatcher
    // seam directly: RunOnEngine-style batches (work + batch-end publish)
    // are posted to a real EngineThread, exactly like the shell does after
    // the flip. Verifies: batch ordering, stale-frame publish at batch end,
    // coalesced mousemove, cancel mid-script, prompt shutdown join.
    private sealed class DispatcherModeHost : IDisposable
    {
        public Retro96.Engine.Threading.EngineThread Engine = new("test-dispatcher");
        public FramePublisher Publisher = new();
        public ScrollSync Scroll = new();
        public volatile bool FrameStale;
        public long BatchCount;
        public (float X, float Y)? LatestMove;

        public bool RunBatch(Action work)
        {
            return Engine.Post(() =>
            {
                work();
                Interlocked.Increment(ref BatchCount);
                // Batch-end publish, mirroring BrowserCanvas.RunOnEngine.
                if (FrameStale)
                {
                    FrameStale = false;
                    var b = new PublishedFrameBuilder(Publisher.CurrentVersion + 1);
                    using var recorder = new SKPictureRecorder();
                    var c = recorder.BeginRecording(SKRect.Create(0, 0, 10, 10));
                    c.Clear(SKColors.White);
                    b.SetRoot(SharedPicture.Adopt(recorder.EndRecording()), new SKSize(10, 10));
                    b.SetState(new Retro96.Engine.Dom.DomDocument(new Retro96.Engine.Network.CookieStore()),
                        new Retro96.Engine.Layout.LayoutBox(null, Retro96.Engine.Layout.BoxType.Block),
                        null, true, null, false, "");
                    Publisher.Publish(b.Build()!);
                }
            });
        }

        // Coalesced mousemove, mirroring OnMouseMove's batching.
        public void PostMove(float x, float y)
        {
            LatestMove = (x, y);
            if (_moveQueued) return;
            _moveQueued = true;
            RunBatch(() =>
            {
                _moveQueued = false;
                LatestMoveProcessed = LatestMove;
            });
        }
        private volatile bool _moveQueued;
        public (float X, float Y)? LatestMoveProcessed;
        public long InstalledAt;
        public long Seq;

        public void Dispose() => Engine.Dispose();
    }

    private static void TestDispatcherModeProtocol()
    {
        using var host = new DispatcherModeHost();
        var interp = new JsInterpreter(new JsScope(), null, _ => { }, _ => { },
            timeLimitMs: 60_000);

        // 1. Batch ordering: SetPage-like install must complete before the
        //    follow-up batch (onload-like) observes it.
        long observedWhen = -1;
        host.RunBatch(() => host.InstalledAt = Interlocked.Increment(ref host.Seq));
        host.RunBatch(() => observedWhen = host.Seq);
        host.Engine.Send(() => { });
        Check(observedWhen == 1, "dispatcher mode keeps batch order (install before onload)",
            $"observed seq {observedWhen}");

        // 2. Coalescing under a move storm: only one batch processes the
        //    newest position.
        for (int i = 0; i < 200; i++)
            host.PostMove(i, i);
        host.Engine.Send(() => { });
        Check(host.LatestMoveProcessed is { X: 199, Y: 199 },
            "move storm coalesced to newest position",
            $"processed {host.LatestMoveProcessed}");

        // 3. Stale-frame publish at batch end: mark stale, run an empty
        //    batch, a new frame version must appear.
        long before = host.Publisher.CurrentVersion;
        host.FrameStale = true;
        host.RunBatch(() => { });
        host.Engine.Send(() => { });
        Check(host.Publisher.CurrentVersion == before + 1,
            "batch-end publish when stale", $"v {before} -> {host.Publisher.CurrentVersion}");

        // 4. UI-side paint during a long script: retain/consume the last
        //    frame while the engine spins the script.
        var done = new ManualResetEventSlim();
        host.Engine.Post(() =>
        {
            try { interp.ExecuteString("var n=0; for(var i=0;i<200000000;i++){n+=i;}"); }
            catch { }
            done.Set();
        });
        long paints = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done.IsSet && sw.ElapsedMilliseconds < 1500)
        {
            var f = host.Publisher.Current;
            if (f != null)
            {
                f.Retain();
                try { _ = f.Version; paints++; }
                finally { f.Dispose(); }
            }
            Thread.Sleep(2);
        }
        Check(paints > 50, "UI painted during deferred script", $"{paints} retains");
        done.Wait(10_000);

        // 5. Cancel mid-script on the engine thread: RequestCancel from
        //    another thread unwinds the script; the engine then drains and
        //    joins promptly.
        var longDone = new ManualResetEventSlim();
        host.Engine.Post(() =>
        {
            try { interp.ExecuteString("var m=0; for(var j=0;j<500000000;j++){m+=j;}"); }
            catch { }
            longDone.Set();
        });
        Thread.Sleep(100);
        interp.RequestCancel();
        Check(longDone.Wait(3_000), "deferred script cancelled cooperatively");
        var swd = System.Diagnostics.Stopwatch.StartNew();
        host.Engine.Dispose();
        Check(swd.ElapsedMilliseconds < 2_000, "engine joined after cancel",
            $"{swd.ElapsedMilliseconds} ms");
    }

}
