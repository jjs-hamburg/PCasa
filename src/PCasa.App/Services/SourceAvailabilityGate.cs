using System.Collections.Concurrent;
using System.IO;

namespace PCasa.App.Services;

/// <summary>
/// Source reachability is a property of a physical drive/share, not of each
/// image. Scheduler-owned and shared by manual jobs, background monitor and
/// original-file writers. A lost VPN is probed once per cooldown for the WHOLE
/// source; other roots continue without waiting for the SMB timeout.
/// This is a readiness gate only: no worker, queue, retry timer or side effects.
/// The existing durable scheduler remains the sole retry coordinator.
/// </summary>
public sealed class SourceAvailabilityGate
{
    private readonly ConcurrentDictionary<string, SourceState> _sources =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool> _probeRoot;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _offlineInterval;
    private readonly TimeSpan _onlineInterval;
    private readonly TimeSpan _failedFileProbeInterval;
    private readonly TimeSpan _probeTimeout;

    public SourceAvailabilityGate(Func<string, bool>? probeRoot = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? offlineInterval = null,
        TimeSpan? onlineInterval = null, TimeSpan? probeTimeout = null)
    {
        _probeRoot = probeRoot ?? Directory.Exists;
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        _offlineInterval = offlineInterval ?? TimeSpan.FromSeconds(10);
        _onlineInterval = onlineInterval ?? TimeSpan.FromSeconds(30);
        _failedFileProbeInterval = TimeSpan.FromSeconds(30);
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(2);
    }

    private sealed class SourceState
    {
        internal bool HasResult;
        internal bool Reachable;
        internal bool Probing;
        internal long ObservationVersion;
        internal DateTimeOffset NextProbeUtc;
        internal DateTimeOffset NextErrorProbeUtc;
    }

    public static string RootOf(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetPathRoot(Path.GetFullPath(path))
            ?? throw new ArgumentException("Source has no filesystem root.", nameof(path));
    }

    // Drive classification is OS-local; it does not open a remote share.
    public static bool IsNetworkPath(string path)
    {
        var root = RootOf(path);
        return root.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(root).DriveType == DriveType.Network;
    }

    public static bool IsFixedLocalPath(string path)
    {
        var root = RootOf(path);
        return !root.StartsWith(@"\\", StringComparison.Ordinal) &&
            new DriveInfo(root).DriveType == DriveType.Fixed;
    }

    public bool CanAccess(string path, CancellationToken token = default,
        bool force = false)
    {
        token.ThrowIfCancellationRequested();
        var root = RootOf(path);
        var state = _sources.GetOrAdd(root, _ => new SourceState());
        Task<bool> probe;
        lock (state)
        {
            // A timed-out probe is not evidence that the source is online.
            // Never launch another blocked probe for the same root.
            if (state.Probing) return false;
            if (!force && state.HasResult && _now() < state.NextProbeUtc)
                return state.Reachable;
            state.Probing = true;
            var version = state.ObservationVersion;
            probe = Task.Run(() => ProbeAndPublish(root, state, version));
        }
        // Passive I/O can finish later; only the observer is bounded.
        // This NEVER abandons a mutating operation or releases a file lock.
        _ = probe.ContinueWith(task => PCasaDiagnostics.Write("Source.Probe", task.Exception!),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try { return probe.WaitAsync(_probeTimeout, token).GetAwaiter().GetResult(); }
        catch (TimeoutException) { return false; }
    }

    private bool ProbeAndPublish(string root, SourceState state, long version)
    {
        try
        {
            bool reachable;
            try { reachable = _probeRoot(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { reachable = false; }
            lock (state)
            {
                if (state.ObservationVersion != version)
                    return state.HasResult && state.Reachable;
                state.HasResult = true;
                state.Reachable = reachable;
                state.NextProbeUtc = _now() + (reachable ? _onlineInterval : _offlineInterval);
            }
            return reachable;
        }
        finally { lock (state) state.Probing = false; }
    }

    // Positive transport error, independent of a subsequent quick reconnect.
    public void MarkUnavailable(string path)
    {
        var state = _sources.GetOrAdd(RootOf(path), _ => new SourceState());
        lock (state)
        {
            state.ObservationVersion++;
            state.HasResult = true;
            state.Reachable = false;
            state.NextProbeUtc = _now() + _offlineInterval;
            state.NextErrorProbeUtc = _now() + _offlineInterval;
        }
    }

    // An original-file error does NOT by itself prove that the whole drive
    // is disconnected. Confirm its root, at most once per cooldown, before
    // suppressing all other operations against that root.
    public bool CheckAfterSourceError(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var root = RootOf(path);
        var state = _sources.GetOrAdd(root, _ => new SourceState());
        lock (state)
        {
            if (state.Probing) return false;
            if (state.HasResult && !state.Reachable &&
                _now() < state.NextProbeUtc)
                return false;
            if (_now() < state.NextErrorProbeUtc)
                return !state.HasResult || state.Reachable;
            state.NextErrorProbeUtc = _now() + _failedFileProbeInterval;
        }
        return CanAccess(path, token, force: true);
    }

    // Win32 transport failures can be reported after the server has already
    // reconnected. Preserve the interrupted work rather than parking it as a
    // permanent file error just because the next probe succeeds.
    public static bool IsTransientNetworkError(Exception error)
    {
        for(Exception? current=error;current is not null;current=current.InnerException)
        {
            uint hr=unchecked((uint)current.HResult);
            if((hr & 0xFFFF0000u)!=0x80070000u)continue;
            if((hr & 0xFFFFu) is 53 or 59 or 64 or 121 or 1222 or 1231 or 1232 or 1236 or 2250)return true;
        }
        return false;
    }

    // Win32 sharing/byte-range lock violations. Access denied, collisions
    // and malformed data do not qualify. Never parse localized error text.
    public static bool IsTemporaryFileLock(Exception error)
    {
        for(Exception? current=error;current is not null;current=current.InnerException)
        {
            uint hr=unchecked((uint)current.HResult);
            if(hr is 0x80070020u or 0x80070021u)return true;
        }
        return false;
    }

    public void ConfirmAvailable(string path)
    {
        var root = RootOf(path);
        var state = _sources.GetOrAdd(root, _ => new SourceState());
        lock (state)
        {
            state.ObservationVersion++;
            state.HasResult = true;
            state.Reachable = true;
            state.NextProbeUtc = _now() + _onlineInterval;
        }
    }
}
