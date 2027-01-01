using System;
using System.Runtime;
using System.Threading;

namespace LoopDPI.Core;

/// <summary>
/// Tracks active <see cref="StreamingArchiveRangeSource"/> buffer leases and schedules
/// a single debounced, background .NET 8 <see cref="GCCollectionMode.Aggressive"/>
/// collection once all active leases drop to zero.
/// </summary>
public sealed class ArchiveIdleMemoryReclaimer : IDisposable
{
    /// <summary>
    /// Default idle debounce delay (longer than the ~3 s BGFT handoff gap between
    /// consecutive multi-archive queue items).
    /// </summary>
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromSeconds(6);

    /// <summary>Shared process-wide reclaimer used by production streaming archive sources.</summary>
    public static ArchiveIdleMemoryReclaimer Default { get; } = new();

    private readonly TimeSpan _debounceDelay;
    private readonly Action _reclaimAction;
    private readonly object _lock = new();

    private int _activeCount;
    private long _scheduleGeneration;
    private long _pendingFollowUpGeneration;
    private Timer? _timer;
    private bool _reclaimInFlight;
    private bool _disposed;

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
                return _activeCount;
        }
    }

    /// <summary>
    /// Runs a single blocking, compacting full GC with one-shot LOH compaction so
    /// released streaming ring/prefix buffers are decommitted cleanly in .NET 8.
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

            _activeCount++;
            _scheduleGeneration++;
            _pendingFollowUpGeneration = 0;
            timerToDispose = _timer;
            _timer = null;
        }

        DisposeTimerQuietly(timerToDispose);
    }

    public void Release()
    {
        Timer? timerToDispose = null;
        lock (_lock)
        {
            if (_disposed || _activeCount <= 0)
                return;

            _activeCount--;
            if (_activeCount > 0)
                return;

            long gen = ++_scheduleGeneration;
            timerToDispose = _timer;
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
        }

        DisposeTimerQuietly(timerToDispose);
    }

    private void OnDebounceElapsed(object? state)
    {
        long gen = state is long g ? g : -1;
        Timer? timerToDispose;
        lock (_lock)
        {
            if (_disposed || _activeCount != 0 || gen != _scheduleGeneration)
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

        while (true)
        {
            try
            {
                _reclaimAction();
            }
            catch
            {
                // Swallow exceptions so a background timer callback can never crash the app.
            }

            lock (_lock)
            {
                long followUp = _pendingFollowUpGeneration;
                _pendingFollowUpGeneration = 0;
                if (!_disposed && _activeCount == 0 && followUp != 0 && followUp == _scheduleGeneration)
                    continue;

                _reclaimInFlight = false;
                return;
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
            _scheduleGeneration++;
            _pendingFollowUpGeneration = 0;
            timerToDispose = _timer;
            _timer = null;
        }

        DisposeTimerQuietly(timerToDispose);
    }

    private static void DisposeTimerQuietly(Timer? timer)
    {
        if (timer == null)
            return;
        try { timer.Dispose(); } catch { }
    }
}
