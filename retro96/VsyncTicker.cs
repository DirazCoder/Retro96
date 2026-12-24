namespace Retro96;

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

/// <summary>
/// Raises <see cref="Tick"/> on the owner's UI thread once per composed frame.
/// A WinForms timer only lands on ~15.6 ms steps, which judders on most displays.
/// </summary>
internal sealed class VsyncTicker(Control owner) : IDisposable
{
    private readonly ManualResetEventSlim _running = new(false);
    private Thread? _thread;
    private int _pending;
    private volatile bool _disposed;

    public event EventHandler? Tick;

    public bool Enabled => _running.IsSet;

    public void Start()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pending, 0);
        _running.Set();
        if (_thread != null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "vsync ticker" };
        _thread.Start();
    }

    public void Stop() => _running.Reset();

    public void Dispose()
    {
        _disposed = true;
        // Wake the thread so it can exit; the event must stay usable until it does.
        _running.Set();
    }

    private void Run()
    {
        int instantReturns = 0;
        while (true)
        {
            _running.Wait();
            if (_disposed) return;

            long start = Stopwatch.GetTimestamp();
            bool failed = DwmFlush() < 0;
            instantReturns = Stopwatch.GetElapsedTime(start).TotalMilliseconds < 1
                ? instantReturns + 1
                : 0;
            // Without a working compositor wait, don't spin a core.
            if (failed || instantReturns >= 3)
                Thread.Sleep(15);

            // One frame in flight at most, so a slow paint can't flood the queue.
            if (!owner.IsHandleCreated || Interlocked.Exchange(ref _pending, 1) != 0)
                continue;
            try
            {
                owner.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref _pending, 0);
                    if (Enabled && !_disposed) Tick?.Invoke(this, EventArgs.Empty);
                });
            }
            catch (InvalidOperationException)
            {
                // The handle went away between the check and the post.
                Interlocked.Exchange(ref _pending, 0);
            }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
