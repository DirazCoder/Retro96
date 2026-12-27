namespace Retro96.Engine.Threading;

using System;
using System.Threading;

/// <summary>
/// SynchronizationContext installed on the engine thread. `await`
/// continuations posted from engine work land back in the engine's FIFO
/// queue (same order discipline as everything else), never on the thread
/// pool.
///
/// Why this matters: the shell's navigation pipeline (NavigateAsync and
/// friends) is async. When it runs on the engine thread, its awaits must
/// resume on the engine thread — otherwise style/layout/DOM continuations
/// would hop to thread-pool threads and race the engine.
///
/// Post is fire-and-forget into the queue; Send blocks the CALLER until the
/// engine runs the work. Send must only be used by NON-UI threads (a UI
/// thread blocking on the engine violates the one-directional wait rule;
/// UI code uses the frame data or fire-and-forget requests instead).
/// </summary>
public sealed class EngineSynchronizationContext : SynchronizationContext
{
    private readonly EngineThread _engine;

    private EngineSynchronizationContext(EngineThread engine) => _engine = engine;

    /// <summary>Installs this context as Current on the calling thread.
    /// Call once at the top of the engine thread's pump.</summary>
    public static EngineSynchronizationContext Install(EngineThread engine)
    {
        var context = new EngineSynchronizationContext(engine);
        SetSynchronizationContext(context);
        return context;
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _engine.Post(() => callback(state));
    }

    public override void Send(SendOrPostCallback callback, object? state)
    {
        ArgumentNullException.ThrowIfNull(callback);
        // Runs the work on the engine and waits for it. Legal from any
        // thread EXCEPT the UI thread (which must never wait on the engine).
        _engine.Send(() => callback(state));
    }

    /// <summary>Copies the context to a new thread (ThreadPool threads
    /// inherit the engine context and would post back into the engine —
    /// correct for continuations, so the default copy is kept).</summary>
    public override SynchronizationContext CreateCopy() => this;
}
