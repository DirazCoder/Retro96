using System;
using System.Threading;
using System.Threading.Tasks;

namespace Retro96;

/// <summary>
/// Per-process security context. In worker mode all privileged operations are
/// delegated to the trusted host broker; the OS AppContainer/Job Object is the
/// enforcement boundary, not this class.
/// </summary>
internal static class SandboxContext
{
    private static readonly object _stateLock = new();
    private static UserSettings? _settingsOverride;
    private static string? _pipeName;
    private static SandboxBrokerClient? _broker;
    private static int _isWorker;
    private static int _workerTrustMode = (int)TrustMode.High; // safe default: strictest tier

    public static bool IsWorker => Volatile.Read(ref _isWorker) != 0;

    public static TrustMode WorkerTrustMode => (TrustMode)Volatile.Read(ref _workerTrustMode);

    public static string? PipeName => Volatile.Read(ref _pipeName);

    public static SandboxBrokerClient? Broker => Volatile.Read(ref _broker);

    public static bool IsOsIsolated =>
        IsWorker &&
        WorkerTrustMode is (TrustMode.High or TrustMode.Medium) &&
        WindowsSecurity.IsCurrentProcessAppContainer();

    public static bool BrokerAllNetwork =>
        IsWorker && (WorkerTrustMode is TrustMode.High or TrustMode.Medium);

    public static bool BrokerImages =>
        IsWorker && BrowserRuntime.HostImageChecking;

    public static bool DirectNetworkAllowed =>
        IsWorker && WorkerTrustMode == TrustMode.Low;

    public static bool DirectPageFileAccessAllowed =>
        IsWorker && WorkerTrustMode == TrustMode.Low;

    public static UserSettings InitialSettings =>
        Volatile.Read(ref _settingsOverride)?.Clone() ?? UserSettings.Load();

    public static void InitializeWorker(
        string pipeName,
        TrustMode trustMode,
        UserSettings settings,
        SandboxBrokerClient broker)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Worker pipe name is required.", nameof(pipeName));
        if (!Enum.IsDefined(trustMode))
            throw new ArgumentOutOfRangeException(nameof(trustMode));
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(broker);

        SandboxBrokerClient? previousBroker;
        UserSettings clonedSettings = settings.Clone();

        lock (_stateLock)
        {
            previousBroker = Interlocked.Exchange(ref _broker, broker);

            // Publish the worker flag last (volatile write = release fence) so any
            // reader that observes IsWorker == true also observes every other
            // field of the worker context.
            Volatile.Write(ref _pipeName, pipeName);
            Volatile.Write(ref _workerTrustMode, (int)trustMode);
            Volatile.Write(ref _settingsOverride, clonedSettings);
            Volatile.Write(ref _isWorker, 1);
        }

        if (previousBroker != null && !ReferenceEquals(previousBroker, broker))
        {
            try { previousBroker.Dispose(); } catch { }
        }

        BrowserRuntime.Apply(clonedSettings);
    }

    public static async Task<bool> SaveSettingsThroughBrokerAsync(
        UserSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        SandboxBrokerClient? broker = Broker;
        if (!IsWorker || broker is null)
            return false;

        try
        {
            return await broker.SaveSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySaveSettingsSynchronously(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        SandboxBrokerClient? broker = Broker;
        if (!IsWorker || broker is null)
            return false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Blocking is safe here: every await inside the broker client uses
            // ConfigureAwait(false), so completing this call never needs to
            // re-enter the calling thread's synchronization context.
            return broker.SaveSettingsAsync(settings, cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            return false;
        }
    }

    public static void Reset()
    {
        SandboxBrokerClient? broker;
        lock (_stateLock)
        {
            // Unpublish first so no new caller starts using the broker while it is
            // being torn down.
            Volatile.Write(ref _isWorker, 0);
            Volatile.Write(ref _workerTrustMode, (int)TrustMode.High);

            broker = Interlocked.Exchange(ref _broker, null);
            Volatile.Write(ref _pipeName, null);
            Volatile.Write(ref _settingsOverride, null);
        }

        try { broker?.Dispose(); } catch { }
    }
}