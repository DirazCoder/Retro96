namespace Retro96.Engine.Render;

using System;
using System.Threading;

/// <summary>
/// Publishing side of the frame protocol. The engine (whatever thread that
/// is) builds a PublishedFrame, calls Publish, and the UI reads Current.
///
/// Lifetime rules (see PublishedFrame):
///   • Publish drops the publisher's reference to the RETIRED frame, not
///     to the new one. A concurrent consumer that already Retained the
///     retired frame keeps it alive; the frame self-disposes on its last
///     Release.
///   • Current is returned WITHOUT an extra reference: the caller must
///     Retain before reading and Dispose (release) in a finally block.
///     Reading the reference itself is always safe — the field is never
///     nulled after the first publish.
///
/// Kept free of any WinForms dependency so the headless engine-thread
/// tests can exercise the exact publish/consume protocol.
/// </summary>
public sealed class FramePublisher
{
    private PublishedFrame? _current;
    private long _publishedVersion;

    /// <summary>Version of the most recently published frame (0 before the
    /// first publish).</summary>
    public long CurrentVersion => Volatile.Read(ref _publishedVersion);

    /// <summary>The newest frame, or null before the first publish.
    /// Retain it before touching its data.</summary>
    public PublishedFrame? Current => Volatile.Read(ref _current);

    /// <summary>Swap in a new frame. Takes over the publisher's reference
    /// of the new frame; releases the reference held on the retired one.
    /// Frames must be published with strictly increasing versions.</summary>
    public void Publish(PublishedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var retired = Interlocked.Exchange(ref _current, frame);
        Volatile.Write(ref _publishedVersion, frame.Version);
        retired?.Dispose();
    }

    /// <summary>Releases the publisher's reference to the live frame.
    /// Used at teardown so an idle publisher does not pin the last page's
    /// pictures after the UI has stopped painting.</summary>
    public void Reset()
    {
        var retired = Interlocked.Exchange(ref _current, null);
        retired?.Dispose();
    }
}
