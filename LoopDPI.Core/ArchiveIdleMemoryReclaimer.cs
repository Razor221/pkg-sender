using System;
using System.Runtime;
using System.Threading;

namespace LoopDPI.Core;

/// <summary>
/// Coordinates active streaming archive leases, library scans, and active transfers so a single
/// debounced, background .NET 8 <see cref="GCCollectionMode.Aggressive"/> collection with one-shot
/// LOH compaction fires only after all blocking work reaches zero.
/// </summary>
public sealed class ArchiveIdleMemoryReclaimer : IDisposable
{
    /// <summary>
    /// Default idle debounce delay (longer than the ~3 s BGFT handoff gap between
    /// consecutive multi-archive queue items).
    /// </summary>
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromSeconds(6);

    /// <summary>Shared process-wide reclaimer used by production streaming archive sources and desktop lifecycle.</summary>
    public static ArchiveIdleMemoryReclaimer Default { get; } = new();

    private readonly TimeSpan _debounceDelay;
    private readonly Action _reclaimAction;
    private readonly object _lock = new();

    private int _activeArchiveLeases;
    private int _activeScans;
    private int _activeTransfers;
    private bool _reclaimNeeded;
    private long _scheduleGeneration;
    private long _pendingFollowUpGeneration;
    private Timer? _timer;
    private bool _reclaimInFlight;
    private bool _disposed;

    private int TotalActiveLocked => _activeArchiveLeases + _activeScans + _activeTransfers;

    public ArchiveIdleMemoryReclaimer(TimeSpan? debounceDelay = null, Action? reclaimAction = null)
    {
        TimeSpan delay = debounceDelay ?? DefaultDebounceDelay;
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(debounceDelay), delay, "Debounce delay cannot be negative.");

        _debounceDelay = delay;
        _reclaimAction = reclaimAction ?? ReclaimManagedMemory;
    }

    public TimeSpan DebounceDelay => _debounceDelay;

    public int ActiveCount
    {
        get
        {
            lock (_lock)
                return TotalActiveLocked;
        }
    }

    public int ActiveArchiveLeaseCount
    {
        get
        {
            lock (_lock)
                return _activeArchiveLeases;
        }
    }

    public int ActiveScanCount
    {
        get
        {
            lock (_lock)
                return _activeScans;
        }
    }

    public int ActiveTransferCount
    {
        get
        {
            lock (_lock)
                return _activeTransfers;
        }
    }

    public bool IsReclaimPending
    {
        get
        {
            lock (_lock)
                return _reclaimNeeded;
        }
    }

    /// <summary>
    /// Runs a single blocking, compacting full GC with one-shot LOH compaction so
    /// released streaming ring/prefix buffers and scan garbage are decommitted cleanly in .NET 8.
    /// </summary>
    public static void ReclaimManagedMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void Acquire()
    {
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed)
                return;

            _activeArchiveLeases++;
            timerToDispose = CancelScheduledLocked();
        }

        DisposeTimerQuietly(timerToDispose);
    }

    public void Release()
    {
        Timer? timerToDispose = null;
        lock (_lock)
        {
            if (_disposed || _activeArchiveLeases <= 0)
                return;

            _activeArchiveLeases--;
            _reclaimNeeded = true;
            if (TotalActiveLocked > 0)
                return;

            timerToDispose = ArmTimerLocked();
        }

        DisposeTimerQuietly(timerToDispose);
    }

    /// <summary>
    /// Marks a library scan as active, immediately cancelling any pending reclaim timer.
    /// Disposing the returned scope marks reclaim needed and arms the single-shot debounce
    /// once all active blocking work reaches zero.
    /// </summary>
    public IDisposable BeginScanScope()
    {
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed)
                return NoOpDisposable.Instance;

            _activeScans++;
            timerToDispose = CancelScheduledLocked();
        }

        DisposeTimerQuietly(timerToDispose);
        return new ActivityScope(this, isScan: true);
    }

    /// <summary>
    /// Marks a transfer/push lifecycle as active, immediately cancelling any pending reclaim timer.
    /// Disposing the returned scope never triggers a reclaim on its own, but re-arms the debounce
    /// if a prior scan or archive lease already requested one and total active work reaches zero.
    /// </summary>
    public IDisposable BeginTransferScope()
    {
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed)
                return NoOpDisposable.Instance;

            _activeTransfers++;
            timerToDispose = CancelScheduledLocked();
        }

        DisposeTimerQuietly(timerToDispose);
        return new ActivityScope(this, isScan: false);
    }

    private void EndScan()
    {
        Timer? timerToDispose = null;
        lock (_lock)
        {
            if (_disposed || _activeScans <= 0)
                return;

            _activeScans--;
            _reclaimNeeded = true;
            if (TotalActiveLocked > 0)
                return;

            timerToDispose = ArmTimerLocked();
        }

        DisposeTimerQuietly(timerToDispose);
    }

    private void EndTransfer()
    {
        Timer? timerToDispose = null;
        lock (_lock)
        {
            if (_disposed || _activeTransfers <= 0)
                return;

            _activeTransfers--;
            if (TotalActiveLocked > 0 || !_reclaimNeeded)
                return;

            timerToDispose = ArmTimerLocked();
        }

        DisposeTimerQuietly(timerToDispose);
    }

    private Timer? CancelScheduledLocked()
    {
        _scheduleGeneration++;
        _pendingFollowUpGeneration = 0;
        Timer? old = _timer;
        _timer = null;
        return old;
    }

    private Timer? ArmTimerLocked()
    {
        long gen = ++_scheduleGeneration;
        Timer? old = _timer;
        _timer = null;

        Timer newTimer;
        bool restoreFlow = false;
        AsyncFlowControl flow = default;
        try
        {
            if (!ExecutionContext.IsFlowSuppressed())
            {
                flow = ExecutionContext.SuppressFlow();
                restoreFlow = true;
            }
            newTimer = new Timer(OnDebounceElapsed, gen, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (restoreFlow)
                flow.Undo();
        }

        _timer = newTimer;
        try
        {
            newTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            if (ReferenceEquals(_timer, newTimer))
                _timer = null;
        }

        return old;
    }

    private void OnDebounceElapsed(object? state)
    {
        long gen = state is long g ? g : -1;
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed || TotalActiveLocked != 0 || !_reclaimNeeded || gen != _scheduleGeneration)
                return;

            timerToDispose = _timer;
            _timer = null;

            if (_reclaimInFlight)
            {
                _pendingFollowUpGeneration = gen;
                goto DisposeOnly;
            }

            _reclaimInFlight = true;
        }

        DisposeTimerQuietly(timerToDispose);

        bool firstPass = true;
        while (true)
        {
            lock (_lock)
            {
                long followUp = _pendingFollowUpGeneration;
                _pendingFollowUpGeneration = 0;

                bool canRun = !_disposed && TotalActiveLocked == 0 && _reclaimNeeded &&
                    (firstPass
                        ? (gen == _scheduleGeneration || (followUp != 0 && followUp == _scheduleGeneration))
                        : (followUp != 0 && followUp == _scheduleGeneration));
                firstPass = false;

                if (!canRun)
                {
                    _reclaimInFlight = false;
                    return;
                }

                _reclaimNeeded = false;
            }

            try
            {
                _reclaimAction();
            }
            catch
            {
                // Swallow exceptions so a background timer callback can never crash the app.
            }
        }

    DisposeOnly:
        DisposeTimerQuietly(timerToDispose);
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _reclaimNeeded = false;
            timerToDispose = CancelScheduledLocked();
        }

        DisposeTimerQuietly(timerToDispose);
    }

    private static void DisposeTimerQuietly(Timer? timer)
    {
        if (timer == null)
            return;
        try { timer.Dispose(); } catch { }
    }

    private sealed class ActivityScope : IDisposable
    {
        private readonly ArchiveIdleMemoryReclaimer _owner;
        private readonly bool _isScan;
        private int _disposed;

        public ActivityScope(ArchiveIdleMemoryReclaimer owner, bool isScan)
        {
            _owner = owner;
            _isScan = isScan;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (_isScan)
                _owner.EndScan();
            else
                _owner.EndTransfer();
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
