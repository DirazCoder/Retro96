namespace Retro96.Engine.Threading;

using System;

/// <summary>
/// Where engine work runs. The default is inline (same thread) — the
/// headless tests and every existing code path keep their single-threaded
/// behaviour and their ordering guarantees. The shell installs an
/// EngineThread-backed dispatcher at startup: after that, everything
/// routed through RunOnEngine executes on the engine thread, in FIFO
/// order, and the UI thread only touches published frames.
///
/// This seam is what makes the flip reviewable: every engine entry point
/// routes through ONE method, and the behavioural change is which
/// delegate is installed — not a rewrite of each call site.
///
/// Post semantics: fire-and-forget, never blocks the UI thread. If the
/// engine is shutting down the work is dropped (return false) — stale
/// engine work after close must never run against a torn-down tab.
/// </summary>
public sealed class EngineDispatcher
{
    private readonly Func<Action, bool> _post;
    // Thread id whose nested calls run inline (re-entrancy). -1 = none.
    private readonly int _inlineThreadId;

    private EngineDispatcher(Func<Action, bool> post, int inlineThreadId)
    {
        _post = post;
        _inlineThreadId = inlineThreadId;
    }

    /// <summary>Inline dispatcher: work runs immediately on the caller
    /// (single-threaded semantics; the default everywhere except the
    /// shell).</summary>
    public static EngineDispatcher Inline { get; } = new(_ => { _(); return true; }, -1);

    /// <summary>Engine-thread dispatcher: work is queued to the given
    /// EngineThread. Nested calls made ON the engine thread run inline so
    /// a posted batch keeps its internal ordering (SetPage before onload,
    /// install before use).</summary>
    public static EngineDispatcher ForEngine(EngineThread engine) =>
        new(engine.Post, engine.ManagedThreadId);

    /// <summary>True when work is deferred (engine-thread mode).</summary>
    public bool IsDeferred { get; private init; }

    public static EngineDispatcher DeferredForTesting(Func<Action, bool> post) =>
        new(post, -1) { IsDeferred = true };

    private EngineDispatcher(Func<Action, bool> post, int inlineThreadId, bool isDeferred)
    {
        _post = post;
        _inlineThreadId = inlineThreadId;
        IsDeferred = isDeferred;
    }

    /// <summary>True when the caller may read engine-owned state directly.</summary>
    public bool OwnsCurrentThread =>
        _inlineThreadId < 0 || Environment.CurrentManagedThreadId == _inlineThreadId;

    /// <summary>Runs work on the engine (or inline). Re-entrant calls from
    /// the engine thread itself execute immediately, preserving batch
    /// ordering. Returns false when the work will not run (engine shut
    /// down).</summary>
    public bool Run(Action work)
    {
        if (_inlineThreadId >= 0 &&
            Environment.CurrentManagedThreadId == _inlineThreadId)
        {
            work();
            return true;
        }
        return _post(work);
    }
}
