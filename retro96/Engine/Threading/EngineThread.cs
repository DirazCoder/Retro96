namespace Retro96.Engine.Threading;

using System;
using System.Collections.Concurrent;
using System.Threading;
using Retro96;

/// <summary>
/// One dedicated engine thread per tab: owns DOM, JS, VBScript, style,
/// layout, timers and display-list recording. Same-window frames share it.
/// NOT Task.Run and not the thread pool — a stable, long-lived thread with
/// a message loop, so thread-bound resources (COM apartments, cached
/// JIT state, Skia recordings) keep their identity.
///
/// Apartment: STA is requested for COM/ActiveX compatibility (the VBS
/// host's CreateObject currently whitelists only Scripting.Dictionary, but
/// STA is the safe default for anything added later). On platforms that
/// cannot honor STA the thread still runs (MTA) — recorded here, not a
/// silent difference.
///
/// The pump is a blocking work queue (FIFO). The UI thread never blocks on
/// the engine: it Post()s and moves on. Engine→UI is the caller's concern
/// (Control.InvokeAsync in the shell, a delegate in tests).
///
/// Shutdown is cooperative: Dispose drains queued work, completes adding,
/// and joins. Long-running engine work MUST observe a cancellation token
/// (JsInterpreter.RequestCancel unwinds within 32-64 nodes) so the join
/// returns promptly; nothing here ever aborts a thread.
/// </summary>
public sealed class EngineThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = new(new ConcurrentQueue<Action>());
    private readonly Thread _thread;
    private volatile bool _disposed;
    public bool StaApartmentGranted { get; }

    public EngineThread(string name = "Retro96-Engine")
    {
        _thread = new Thread(Run)
        {
            Name = name,
            IsBackground = true,
        };
        try
        {
            _thread.SetApartmentState(ApartmentState.STA);
            StaApartmentGranted = true;
        }
        catch (PlatformNotSupportedException)
        {
            // Non-Windows runtime: threads are MTA-only. The engine has no
            // COM dependencies today; documented rather than worked around.
            StaApartmentGranted = false;
        }
        _thread.Start();
    }

    public bool IsAlive => !_disposed && _thread.IsAlive;

    /// <summary>Thread id of the engine thread. Dispatchers use this to
    /// run nested engine work INLINE when the caller is already the
    /// engine thread (re-entrancy preserves ordering: a posted batch that
    /// calls SetPage then fires onload must not have SetPage deferred to
    /// the NEXT queue item while onload runs first).</summary>
    public int ManagedThreadId => _thread.ManagedThreadId;

    /// <summary>Queues work for the engine thread. Returns false once the
    /// thread is shutting down (the work will not run).</summary>
    public bool Post(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_disposed) return false;
        try { _work.Add(work); return true; }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }   // CompleteAdding raced us
    }

    /// <summary>Queues work and waits for it to finish. UI code must NOT
    /// call this — it exists for startup/teardown paths that genuinely
    /// need ordering (tests, initialization before the first message).</summary>
    public bool Send(Action work)
    {
        if (!Post(work)) return false;
        // FIFO queue: our item will run; waiting via a gate the item sets.
        using var done = new ManualResetEventSlim();
        if (!Post(() => done.Set())) return false;   // sentinel behind the work
        done.Wait();
        return true;
    }

    public bool Send<T>(Func<T> work, out T result)
    {
        result = default!;
        var box = new T[1];
        bool ran = Send(() => box[0] = work());
        if (ran) result = box[0];
        return ran;
    }

    private void Run()
    {
        // await continuations posted by engine work resume HERE, in FIFO
        // order, never on the thread pool.
        EngineSynchronizationContext.Install(this);
        foreach (var action in _work.GetConsumingEnumerable())
            SafeRun(action);
    }

    private static void SafeRun(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            DebugLog.WriteException("EngineThread", ex);
        }
    }

    /// <summary>Cooperative shutdown: stop accepting work, let queued items
    /// finish (each long item must observe its cancellation token), then
    /// join the thread. Engine work must be cancellable or this joins for
    /// as long as the current script's own time limit.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _work.CompleteAdding(); } catch (ObjectDisposedException) { }
        if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
            _thread.Join();
        _work.Dispose();
    }
}
