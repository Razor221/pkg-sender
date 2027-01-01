using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace LoopDPI.Core;

/// <summary>
/// Raised by <see cref="StreamingArchiveRangeSource.OpenAt"/> when a far-ahead seek or
/// concurrent probe would deadlock or force a wasteful full-archive forward skip behind
/// the active rolling ring window. Mapped by <see cref="RangeFileServer"/> to HTTP 503
/// with <c>Retry-After</c> before writing 206 headers.
/// </summary>
public sealed class StreamingBackpressureException : IOException
{
    public long RequestedOffset { get; }
    public int RetryAfterSeconds { get; }

    public StreamingBackpressureException(long requestedOffset, string message, int retryAfterSeconds = 2)
        : base(message)
    {
        RequestedOffset = requestedOffset;
        RetryAfterSeconds = Math.Max(1, retryAfterSeconds);
    }
}

/// <summary>
/// Zero-temp, bounded-RAM live-streaming <see cref="IRangeSource"/> for compressed
/// archive entries (.zip Deflate, .rar incl. solid, .7z, multi-part, encrypted).
/// Uses:
/// 1) A lazy-allocated pinned RAM prefix (default 16 MiB) so PS4 header/digest/icon
///    probes and offset-0 restarts never reset decompression.
/// 2) A bounded rolling RAM ring buffer (default 96 MiB: 48 MiB read-ahead + 48 MiB
///    retry/rollback history reserve) with lazy eviction and backpressure so memory stays
///    bounded (~112 MiB total) while keeping recent retry history cached behind
///    the slowest reader.
/// 3) Generation-guarded transparent reopen + fast-forward on backward seeks behind
///    the ring window and bounded recovery from transient I/O errors.
/// </summary>
public sealed class StreamingArchiveRangeSource : IRangeSource, IDisposable
{
    public const int DefaultPrefixCapacity = 16 * 1024 * 1024;
    public const int DefaultRingCapacity = 96 * 1024 * 1024;
    public const long DefaultMaxForwardSkipBytes = 64L * 1024 * 1024;
    public const long DefaultSingleReaderForwardSkipBytes = 1L << 30;

    private const int PrefixBlockSize = 64 * 1024;
    private const int DecompressChunkSize = 64 * 1024;
    private const int MaxTransientRetries = 3;
    private const long LastReaderPinMs = 15_000;

    private readonly ArchiveEntryRef _entry;
    private readonly string? _password;
    private readonly long _length;
    private readonly int _prefixCapacity;
    private readonly int _ringCapacity;
    private readonly long _maxForwardSkipBytes;
    private long _singleReaderForwardSkipBytes;
    private readonly bool _isMultiVolume;

    private readonly object _sync = new();
    private readonly List<byte[]> _prefixBlocks = new();
    private long _prefixFilled;

    private byte[]? _ring;
    private long _ringStart;
    private long _writtenBytes;
    private long _lastReaderPosition = -1;
    private long _lastReaderUnregisteredTickMs = -1;
    private bool _readAheadPaused;

    private readonly List<ReaderState> _activeReaders = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposeCtsDisposed;
    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private Task? _reopenTask;
    private long _workerGen;
    private bool _started;
    private bool _reopenInProgress;
    private long _reopenTargetOffset;
    private bool _eof;
    private Exception? _error;
    private Exception? _recoveringError;
    private int _transientRetryCount;
    private long _lastErrorStreamPos = -1;
    private long _workerProgressBytes;
    private bool _disposed;
    private int _reopenCount;
    private readonly ArchiveIdleMemoryReclaimer _reclaimer;
    private bool _reclaimerAcquired;

    private TaskCompletionSource<bool> _dataSignal = NewSignal();
    private TaskCompletionSource<bool> _spaceSignal = NewSignal();

    internal Func<Stream, Stream>? EntryStreamFilter { get; set; }

    private sealed class ReaderState
    {
        public long InitialPosition;
        public long Position;
        public bool ConsumedFromRingStart;
        public bool IsDisposed;
    }

    public StreamingArchiveRangeSource(
        ArchiveEntryRef entry,
        long uncompressedLength,
        string? password = null,
        int prefixCapacityBytes = DefaultPrefixCapacity,
        int ringCapacityBytes = DefaultRingCapacity,
        long maxForwardSkipBytes = DefaultMaxForwardSkipBytes,
        long? singleReaderForwardSkipBytes = null)
        : this(
            entry,
            uncompressedLength,
            password,
            prefixCapacityBytes,
            ringCapacityBytes,
            maxForwardSkipBytes,
            singleReaderForwardSkipBytes,
            reclaimer: null)
    {
    }

    internal StreamingArchiveRangeSource(
        ArchiveEntryRef entry,
        long uncompressedLength,
        string? password,
        int prefixCapacityBytes,
        int ringCapacityBytes,
        long maxForwardSkipBytes,
        long? singleReaderForwardSkipBytes,
        ArchiveIdleMemoryReclaimer? reclaimer)
    {
        _entry = entry ?? throw new ArgumentNullException(nameof(entry));
        if (uncompressedLength < 0)
            throw new ArgumentOutOfRangeException(nameof(uncompressedLength));
        if (prefixCapacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(prefixCapacityBytes));
        if (ringCapacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(ringCapacityBytes));
        if (maxForwardSkipBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxForwardSkipBytes));
        if (singleReaderForwardSkipBytes.HasValue && singleReaderForwardSkipBytes.Value <= 0)
            throw new ArgumentOutOfRangeException(nameof(singleReaderForwardSkipBytes));

        _length = uncompressedLength;
        _password = password;
        _prefixCapacity = (int)Math.Min(uncompressedLength, prefixCapacityBytes);
        _ringCapacity = ringCapacityBytes;
        _maxForwardSkipBytes = maxForwardSkipBytes;
        _singleReaderForwardSkipBytes = singleReaderForwardSkipBytes
            ?? Math.Max(maxForwardSkipBytes, DefaultSingleReaderForwardSkipBytes);
        _ringStart = _prefixCapacity;
        _isMultiVolume = entry.VolumePaths.Count > 1;
        _reclaimer = reclaimer ?? ArchiveIdleMemoryReclaimer.Default;
    }

    public long Length => _length;
    public long PrefixCapacity => _prefixCapacity;
    public long RingCapacity => _ringCapacity;
    public long MaxForwardSkipBytes => _maxForwardSkipBytes;
    public long PrefixFilledBytes => Volatile.Read(ref _prefixFilled);
    public long RingStartOffset => Volatile.Read(ref _ringStart);
    public long BytesDecompressed => Volatile.Read(ref _writtenBytes);
    public long WorkerProgressBytes => Volatile.Read(ref _workerProgressBytes);
    public int ReopenCount => Volatile.Read(ref _reopenCount);
    public bool IsCompleted => Volatile.Read(ref _eof);
    public Exception? Error { get { lock (_sync) return _error; } }
    public int ActiveReaderCount { get { lock (_sync) return _activeReaders.Count; } }
    public bool IsReadAheadPaused { get { lock (_sync) return _readAheadPaused; } }

    public void PauseReadAhead()
    {
        lock (_sync)
            _readAheadPaused = true;
    }

    public void ResumeReadAhead()
    {
        lock (_sync)
        {
            if (!_readAheadPaused)
                return;
            _readAheadPaused = false;
            PulseSpaceLocked();
        }
    }

    internal void EnsureSingleReaderForwardSkipBudget(long targetOffset)
    {
        lock (_sync)
        {
            if (targetOffset > _singleReaderForwardSkipBytes)
                _singleReaderForwardSkipBytes = targetOffset;
        }
    }

    private long GetHistoryReserve() => Math.Min(48L * 1024 * 1024, _ringCapacity / 2);

    /// <summary>
    /// Starts decompression and waits until the pinned RAM prefix is filled up to
    /// <paramref name="targetBytes"/> (default: full prefix capacity or EOF).
    /// Useful for solid/deferred archives before sending the install request to PS4.
    /// </summary>
    public async Task WarmUpPrefixAsync(int? targetBytes = null, CancellationToken ct = default)
    {
        long target = targetBytes.HasValue
            ? Math.Min(_length, Math.Max(0, targetBytes.Value))
            : _prefixCapacity;

        if (target == 0)
            return;

        if (!TryCreateLinkedTokenSource(ct, out var linked) || linked == null)
            return;

        using (linked)
        {
            while (true)
            {
                Task? waitTask = null;
                Task? reopenTask = null;
                lock (_sync)
                {
                    if (_disposed)
                        return;
                    if (_error != null)
                    {
                        if (!TryScheduleTransientRecoveryLocked(_prefixFilled, out reopenTask))
                            throw new IOException(_error.Message, _error);
                    }
                    else if (_eof || _prefixFilled >= target)
                    {
                        return;
                    }
                    else
                    {
                        if (_readAheadPaused)
            {
                _readAheadPaused = false;
                PulseSpaceLocked();
            }

            EnsureStartedLocked();
                        waitTask = _dataSignal.Task;
                    }
                }

                if (reopenTask != null)
                {
                    await reopenTask.WaitAsync(linked.Token).ConfigureAwait(false);
                    continue;
                }

                if (waitTask != null)
                    await waitTask.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Parses PKG header metadata/digest/icon strictly from the pinned RAM prefix
    /// (zero extra decompression and fail-fast on far offsets).
    /// </summary>
    public PkgInfo? ReadWarmPkgInfo()
    {
        using var s = new StreamingReaderStream(this, initialOffset: 0, prefixOnly: true);
        return PkgReader.Read(s, _length);
    }

    public Stream OpenAt(long offset)
    {
        if (offset < 0 || offset > _length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        lock (_sync)
        {
            if (_disposed)
                throw new IOException("Streaming archive source has been disposed.");
            if (_error != null && offset >= _prefixFilled
                && !(IsTransientIoError(_error) && _transientRetryCount < MaxTransientRetries))
                throw new IOException(_error.Message, _error);

            if (offset >= _prefixCapacity)
            {
                long minActive = GetMinActiveRingReaderLocked();
                if (minActive != long.MaxValue)
                {
                    long pinnedFloor = Math.Max(_prefixCapacity, Math.Min(minActive, _writtenBytes) - GetHistoryReserve());
                    long maxWindowEnd = pinnedFloor + _ringCapacity;
                    if (offset >= maxWindowEnd && offset >= _writtenBytes)
                    {
                        throw new StreamingBackpressureException(
                            offset,
                            $"Seek to {offset} is beyond the active ring window pinned by reader at {minActive}.");
                    }
                }

                long baseline = _reopenInProgress ? _reopenTargetOffset : _writtenBytes;
                long skipBudget = _activeReaders.Count > 0 ? _maxForwardSkipBytes : _singleReaderForwardSkipBytes;
                if (offset > baseline + skipBudget)
                {
                    throw new StreamingBackpressureException(
                        offset,
                        $"Seek to {offset} exceeds forward-skip budget ({skipBudget} bytes ahead of {baseline}).");
                }
            }

            if (_readAheadPaused)
            {
                _readAheadPaused = false;
                PulseSpaceLocked();
            }

            EnsureStartedLocked();
        }

        return new StreamingReaderStream(this, offset, prefixOnly: false);
    }

    private long GetMinActiveRingReaderLocked()
    {
        long minReader = long.MaxValue;
        foreach (var r in _activeReaders)
        {
            if (r.IsDisposed)
                continue;
            if (r.Position >= _prefixCapacity && r.Position < minReader)
                minReader = r.Position;
        }
        return minReader;
    }

    private void EnsureStartedLocked()
    {
        if (_started || _disposed)
            return;
        _started = true;
        if (!_reclaimerAcquired)
        {
            _reclaimer.Acquire();
            _reclaimerAcquired = true;
        }
        _eof = false;
        _error = null;
        long gen = ++_workerGen;
        _workerCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var ct = _workerCts.Token;
        _workerTask = Task.Factory.StartNew(
            () => RunDecompressor(startRingAt: _prefixCapacity, gen, isReopen: false, ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void RunDecompressor(long startRingAt, long gen, bool isReopen, CancellationToken ct)
    {
        var ownedDisposables = new List<IDisposable>(_entry.VolumePaths.Count + 2);
        IArchive? archive = null;
        IReader? solidReader = null;
        Stream? entryStream = null;
        byte[] buf = new byte[DecompressChunkSize];
        long streamPos = 0;
        bool reachedTarget = !isReopen || startRingAt <= _prefixCapacity;
        bool reopenPending = isReopen;

        try
        {
            archive = ArchiveReader.OpenArchiveForVolumes(
                _entry.Kind, _entry.VolumePaths, _isMultiVolume, _password, ownedDisposables, ct);
            Stream rawEntryStream;
            (rawEntryStream, solidReader) = ArchiveReader.OpenEntryStream(archive, _entry.EntryKey, ct);
            entryStream = EntryStreamFilter != null ? EntryStreamFilter(rawEntryStream) : rawEntryStream;

            while (!ct.IsCancellationRequested)
            {
                int read = entryStream.Read(buf, 0, buf.Length);
                if (read <= 0)
                    break;
                Interlocked.Add(ref _workerProgressBytes, read);

                int bufOff = 0;
                int bufRem = read;

                // Phase 1: Fill pinned prefix [0, _prefixCapacity) if not yet filled.
                if (streamPos < _prefixCapacity)
                {
                    int prefixTake = (int)Math.Min(bufRem, _prefixCapacity - streamPos);
                    if (!WriteToPrefix(buf, bufOff, prefixTake, streamPos, gen, ct))
                        return;
                    streamPos += prefixTake;
                    bufOff += prefixTake;
                    bufRem -= prefixTake;

                    if (reopenPending && startRingAt <= _prefixCapacity && streamPos >= _prefixFilled)
                    {
                        lock (_sync)
                        {
                            if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                                return;
                            if (_reopenInProgress)
                            {
                                _reopenInProgress = false;
                                PulseDataLocked();
                            }
                        }
                        reopenPending = false;
                    }
                }

                // Phase 2 (after backward reopen): discard bytes between _prefixCapacity and startRingAt.
                if (!reachedTarget && bufRem > 0)
                {
                    long skipNeed = startRingAt - streamPos;
                    if (skipNeed > 0)
                    {
                        int skipTake = (int)Math.Min(bufRem, skipNeed);
                        streamPos += skipTake;
                        bufOff += skipTake;
                        bufRem -= skipTake;
                    }
                    if (streamPos >= startRingAt)
                    {
                        reachedTarget = true;
                        reopenPending = false;
                        lock (_sync)
                        {
                            if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                                return;
                            _ringStart = startRingAt;
                            _writtenBytes = startRingAt;
                            _reopenInProgress = false;
                            PulseDataLocked();
                        }
                    }
                }

                // Ensure reopen flag clears cleanly if we hit startRingAt right on the prefix boundary.
                if (reopenPending && streamPos >= startRingAt)
                {
                    reachedTarget = true;
                    reopenPending = false;
                    lock (_sync)
                    {
                        if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                            return;
                        if (startRingAt >= _prefixCapacity)
                        {
                            _ringStart = startRingAt;
                            _writtenBytes = startRingAt;
                        }
                        _reopenInProgress = false;
                        PulseDataLocked();
                    }
                }

                // Phase 3: Write bytes past _prefixCapacity into bounded rolling ring with backpressure.
                if (bufRem > 0 && reachedTarget)
                {
                    WriteToRingWithBackpressure(buf, bufOff, bufRem, gen, ct);
                    streamPos += bufRem;
                }
            }

            if (!ct.IsCancellationRequested)
            {
                lock (_sync)
                {
                    if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                        return;
                    if (!reachedTarget || reopenPending)
                    {
                        if (startRingAt >= _prefixCapacity || streamPos >= _prefixCapacity)
                        {
                            _ringStart = streamPos;
                            _writtenBytes = streamPos;
                        }
                        _reopenInProgress = false;
                    }
                    _eof = true;
                    PulseDataLocked();
                    PulseSpaceLocked();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown or backward-seek reopen cancellation.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                lock (_sync)
                {
                    if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                        return;
                    _error = ex;
                    _lastErrorStreamPos = Math.Max(_lastErrorStreamPos, streamPos);
                    _reopenInProgress = false;
                    PulseDataLocked();
                    PulseSpaceLocked();
                }
            }
        }
        finally
        {
            try { entryStream?.Dispose(); } catch { }
            try { solidReader?.Dispose(); } catch { }
            try { archive?.Dispose(); } catch { }
            for (int i = ownedDisposables.Count - 1; i >= 0; i--)
            {
                try { ownedDisposables[i].Dispose(); } catch { }
            }
        }
    }

    private bool WriteToPrefix(byte[] src, int srcOff, int count, long streamPos, long gen, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                return false;

            int copied = 0;
            while (copied < count)
            {
                long absPos = streamPos + copied;
                int blockIdx = (int)(absPos / PrefixBlockSize);
                int blockOff = (int)(absPos % PrefixBlockSize);
                while (blockIdx >= _prefixBlocks.Count)
                    _prefixBlocks.Add(new byte[PrefixBlockSize]);

                int take = Math.Min(count - copied, PrefixBlockSize - blockOff);
                // If prefix was already filled (reopen case), simply skip rewriting identical bytes.
                if (absPos + take > _prefixFilled)
                {
                    Buffer.BlockCopy(src, srcOff + copied, _prefixBlocks[blockIdx], blockOff, take);
                    if (absPos + take > _prefixFilled)
                        _prefixFilled = absPos + take;
                }
                copied += take;
            }

            if (!_reopenInProgress && streamPos + count > _writtenBytes)
                _writtenBytes = streamPos + count;
            if (streamPos + count > _lastErrorStreamPos)
            {
                _transientRetryCount = 0;
                _recoveringError = null;
            }
            PulseDataLocked();
            return true;
        }
    }

    private void WriteToRingWithBackpressure(byte[] src, int srcOff, int count, long gen, CancellationToken ct)
    {
        int remaining = count;
        int offset = srcOff;

        while (remaining > 0)
        {
            Task waitSpace;
            int waitTimeoutMs = Timeout.Infinite;
            lock (_sync)
            {
                if (_disposed || ct.IsCancellationRequested || gen != _workerGen)
                    return;

                if (_readAheadPaused && _activeReaders.Count == 0)
                {
                    waitSpace = _spaceSignal.Task;
                }
                else
                {
                    _ring ??= new byte[_ringCapacity];

                    long used = _writtenBytes - _ringStart;
                    // Lazy eviction: only advance _ringStart when the ring is full, and evict
                    // only enough to absorb the incoming chunk so retry history stays cached.
                    if (used >= _ringCapacity && !_readAheadPaused)
                    {
                        long floor = ComputeSafeRingFloorLocked();
                        long maxAdvance = Math.Min(remaining, _ringCapacity);
                        long targetStart = Math.Min(floor, _ringStart + maxAdvance);
                        if (targetStart > _ringStart)
                        {
                            _ringStart = Math.Min(targetStart, _writtenBytes);
                            used = _writtenBytes - _ringStart;
                        }
                    }

                    long free = _ringCapacity - used;
                    if (free > 0 && !_readAheadPaused)
                    {
                        int take = (int)Math.Min(remaining, free);
                        int ringIdx = (int)(_writtenBytes % _ringCapacity);
                        int first = Math.Min(take, _ringCapacity - ringIdx);
                        Buffer.BlockCopy(src, offset, _ring, ringIdx, first);
                        int second = take - first;
                        if (second > 0)
                            Buffer.BlockCopy(src, offset + first, _ring, 0, second);

                        _writtenBytes += take;
                        if (_writtenBytes > _lastErrorStreamPos)
                        {
                            _transientRetryCount = 0;
                            _recoveringError = null;
                        }
                        offset += take;
                        remaining -= take;
                        PulseDataLocked();
                        continue;
                    }

                    long minActive = GetMinActiveRingReaderLocked();
                    if (!_readAheadPaused
                        && minActive != long.MaxValue
                        && _lastReaderPosition >= _prefixCapacity
                        && _lastReaderPosition < minActive
                        && _lastReaderUnregisteredTickMs >= 0)
                    {
                        long rem = LastReaderPinMs - (Environment.TickCount64 - _lastReaderUnregisteredTickMs);
                        waitTimeoutMs = rem > 0 ? (int)Math.Min(rem + 10, int.MaxValue) : 1;
                    }

                    waitSpace = _spaceSignal.Task;
                }
            }

            if (waitTimeoutMs == Timeout.Infinite)
                waitSpace.Wait(ct);
            else
                waitSpace.Wait(waitTimeoutMs, ct);
        }
    }

    private long ComputeSafeRingFloorLocked()
    {
        long historyReserve = GetHistoryReserve();
        long minActive = GetMinActiveRingReaderLocked();
        long pin = minActive;

        bool hasLastPin = _lastReaderPosition >= _prefixCapacity
            && (minActive == long.MaxValue
                || (_lastReaderUnregisteredTickMs >= 0
                    && Environment.TickCount64 - _lastReaderUnregisteredTickMs < LastReaderPinMs));
        if (hasLastPin)
        {
            // Yield the post-unregister pin if the slowest active reader is strictly beyond
            // the window reachable from _lastReaderPosition (e.g., an admitted single-reader
            // forward jump waiting in Branch 6), otherwise it would stall for up to 15 s.
            long lastPinFloor = Math.Max(_prefixCapacity, Math.Min(_lastReaderPosition, _writtenBytes) - historyReserve);
            if (minActive == long.MaxValue || minActive < lastPinFloor + _ringCapacity)
                pin = Math.Min(pin, _lastReaderPosition);
        }

        if (pin == long.MaxValue)
            return _prefixCapacity;

        return Math.Max(_prefixCapacity, Math.Min(pin, _writtenBytes) - historyReserve);
    }

    private static bool IsTransientIoError(Exception ex)
    {
        if (ex is not IOException
            || ex is FileNotFoundException
            || ex is DirectoryNotFoundException
            || ex is InvalidDataException
            || ex is EndOfStreamException)
            return false;

        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SharpCompress.Common.CryptographicException
                or System.Security.Cryptography.CryptographicException
                or ArchiveException
                or InvalidFormatException)
                return false;
        }
        return true;
    }

    private bool TryScheduleTransientRecoveryLocked(long reopenTarget, out Task? reopenTask)
    {
        if (_error == null || !IsTransientIoError(_error))
        {
            reopenTask = null;
            return false;
        }

        if (ReferenceEquals(_error, _recoveringError) && _reopenInProgress && _reopenTask != null)
        {
            reopenTask = _reopenTask;
            return true;
        }

        if (_transientRetryCount >= MaxTransientRetries)
        {
            reopenTask = null;
            return false;
        }

        _recoveringError = _error;
        _transientRetryCount++;
        reopenTask = EnsureReopenCoreLocked(Math.Max(_prefixCapacity, reopenTarget));
        return true;
    }

    private Task EnsureReopenCoreLocked(long targetOffset)
    {
        if (_disposed)
            return Task.CompletedTask;

        if (_reopenInProgress && _reopenTask != null && _reopenTargetOffset <= targetOffset)
            return _reopenTask;

        var oldCts = _workerCts;
        var oldWorker = _workerTask;
        var prevReopen = _reopenTask;

        // Cancel old worker synchronously BEFORE mutating ring/written state so it
        // cannot observe reset indices while still running.
        try { oldCts?.Cancel(); } catch { }
        long gen = ++_workerGen;

        _reopenInProgress = true;
        _reopenTargetOffset = targetOffset;
        _eof = false;
        _error = null;
        _ringStart = targetOffset;
        _writtenBytes = Math.Min(_writtenBytes, _prefixFilled);
        _lastReaderPosition = targetOffset >= _prefixCapacity ? targetOffset : -1;
        _lastReaderUnregisteredTickMs = targetOffset >= _prefixCapacity ? Environment.TickCount64 : -1;
        Interlocked.Increment(ref _reopenCount);

        if (_disposeCtsDisposed)
        {
            _reopenInProgress = false;
            PulseDataLocked();
            PulseSpaceLocked();
            return Task.CompletedTask;
        }

        CancellationTokenSource newCts;
        try
        {
            newCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            _reopenInProgress = false;
            PulseDataLocked();
            PulseSpaceLocked();
            return Task.CompletedTask;
        }

        _workerCts = newCts;
        PulseDataLocked();
        PulseSpaceLocked();

        // Never schedule with a caller's per-read CancellationToken: a cancelled
        // caller must not abort the shared reopen and strand _reopenInProgress = true.
        _reopenTask = Task.Run(async () =>
        {
            try
            {
                if (prevReopen != null)
                {
                    try { await prevReopen.ConfigureAwait(false); } catch { }
                }
                if (oldWorker != null)
                {
                    try { await oldWorker.ConfigureAwait(false); } catch { }
                }
            }
            finally
            {
                try { oldCts?.Dispose(); } catch { }
            }

            lock (_sync)
            {
                if (_disposed || newCts.IsCancellationRequested || gen != _workerGen)
                    return;
                _workerTask = Task.Factory.StartNew(
                    () => RunDecompressor(startRingAt: targetOffset, gen, isReopen: true, newCts.Token),
                    newCts.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
        }, CancellationToken.None);

        return _reopenTask;
    }

    private bool TryCreateLinkedTokenSource(CancellationToken ct, out CancellationTokenSource? linked)
    {
        lock (_sync)
        {
            if (_disposed || _disposeCtsDisposed)
            {
                linked = null;
                return false;
            }
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                return true;
            }
            catch (ObjectDisposedException)
            {
                linked = null;
                return false;
            }
        }
    }

    private void RegisterReader(ReaderState state)
    {
        lock (_sync)
        {
            _activeReaders.Add(state);
            if (state.Position >= _prefixCapacity && state.Position >= _writtenBytes)
                PulseSpaceLocked();
        }
    }

    private void UnregisterReader(ReaderState state)
    {
        lock (_sync)
        {
            state.IsDisposed = true;
            _activeReaders.Remove(state);
            // Do not jump _lastReaderPosition forward on isolated high-offset probes
            // that never consumed from the contiguous ring frontier.
            if (state.ConsumedFromRingStart && state.Position >= _prefixCapacity && state.Position >= _lastReaderPosition)
            {
                _lastReaderPosition = state.Position;
                _lastReaderUnregisteredTickMs = Environment.TickCount64;
            }
            PulseSpaceLocked();
        }
    }

    private int CopyFromPrefixLocked(long pos, Span<byte> dest)
    {
        int avail = (int)Math.Min(dest.Length, _prefixFilled - pos);
        if (avail <= 0)
            return 0;

        int copied = 0;
        while (copied < avail)
        {
            long abs = pos + copied;
            int blockIdx = (int)(abs / PrefixBlockSize);
            int blockOff = (int)(abs % PrefixBlockSize);
            int take = Math.Min(avail - copied, PrefixBlockSize - blockOff);
            _prefixBlocks[blockIdx].AsSpan(blockOff, take).CopyTo(dest.Slice(copied, take));
            copied += take;
        }
        return copied;
    }

    private int CopyFromRingLocked(long pos, Span<byte> dest)
    {
        if (_ring == null || pos < _ringStart || pos >= _writtenBytes)
            return 0;

        int avail = (int)Math.Min(dest.Length, _writtenBytes - pos);
        if (avail <= 0)
            return 0;

        int ringIdx = (int)(pos % _ringCapacity);
        int first = Math.Min(avail, _ringCapacity - ringIdx);
        _ring.AsSpan(ringIdx, first).CopyTo(dest[..first]);
        int second = avail - first;
        if (second > 0)
            _ring.AsSpan(0, second).CopyTo(dest.Slice(first, second));
        return avail;
    }

    private void PulseDataLocked()
    {
        var old = _dataSignal;
        _dataSignal = NewSignal();
        old.TrySetResult(true);
    }

    private void PulseSpaceLocked()
    {
        var old = _spaceSignal;
        _spaceSignal = NewSignal();
        old.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        Task? worker;
        Task? reopen;
        CancellationTokenSource? workerCts;
        bool releaseReclaimer = false;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _workerGen++;
            worker = _workerTask;
            reopen = _reopenTask;
            workerCts = _workerCts;
            _workerCts = null;
            PulseDataLocked();
            PulseSpaceLocked();
        }

        try { _disposeCts.Cancel(); } catch { }
        try { workerCts?.Cancel(); } catch { }

        try
        {
            if (reopen != null)
                reopen.Wait(TimeSpan.FromSeconds(3));
        }
        catch { }

        try
        {
            if (worker != null)
                worker.Wait(TimeSpan.FromSeconds(3));
        }
        catch { }

        try { workerCts?.Dispose(); } catch { }

        lock (_sync)
        {
            _disposeCtsDisposed = true;
            try { _disposeCts.Dispose(); } catch { }
            _prefixBlocks.Clear();
            _prefixBlocks.TrimExcess();
            _ring = null;
            _workerTask = null;
            _reopenTask = null;
            _error = null;
            _recoveringError = null;
            EntryStreamFilter = null;
            _activeReaders.Clear();
            releaseReclaimer = _reclaimerAcquired;
            _reclaimerAcquired = false;
        }

        if (releaseReclaimer)
            _reclaimer.Release();
    }

    private sealed class StreamingReaderStream : Stream
    {
        private readonly StreamingArchiveRangeSource _owner;
        private readonly ReaderState _state;
        private readonly bool _prefixOnly;
        private bool _disposed;

        public StreamingReaderStream(StreamingArchiveRangeSource owner, long initialOffset, bool prefixOnly)
        {
            _owner = owner;
            _prefixOnly = prefixOnly;
            _state = new ReaderState { InitialPosition = initialOffset, Position = initialOffset };
            if (!prefixOnly)
                _owner.RegisterReader(_state);
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ThrowIfDisposed();
                return _owner._length;
            }
        }

        public override long Position
        {
            get
            {
                ThrowIfDisposed();
                return Volatile.Read(ref _state.Position);
            }
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long cur = Volatile.Read(ref _state.Position);
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => cur + offset,
                SeekOrigin.End => _owner._length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            if (target < 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "Cannot seek before beginning of stream.");

            if (_prefixOnly && target > _owner._prefixCapacity)
                throw new PrefixBudgetExceededException(target, 0, _owner._prefixCapacity);

            lock (_owner._sync)
            {
                if (target != _state.Position)
                {
                    _state.InitialPosition = target;
                    _state.ConsumedFromRingStart = false;
                }
                _state.Position = target;
                _owner.PulseSpaceLocked();
            }
            return target;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0)
                return 0;
            byte[] tmp = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                int got = Read(tmp, 0, buffer.Length);
                if (got > 0)
                    tmp.AsSpan(0, got).CopyTo(buffer);
                return got;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tmp);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (buffer.Length == 0)
                return 0;

            if (!_owner.TryCreateLinkedTokenSource(cancellationToken, out var linked) || linked == null)
                return 0;

            using (linked)
            {
                try
                {
                    while (true)
                    {
                        linked.Token.ThrowIfCancellationRequested();

                        Task? waitTask = null;
                        Task? reopenTask = null;

                        lock (_owner._sync)
                        {
                            if (_disposed || _owner._disposed)
                                return 0;

                            long pos = _state.Position;
                            if (pos >= _owner._length)
                                return 0;

                            if (_prefixOnly && pos + Math.Min(buffer.Length, _owner._length - pos) > _owner._prefixCapacity)
                                throw new PrefixBudgetExceededException(pos, buffer.Length, _owner._prefixCapacity);

                            int want = (int)Math.Min(buffer.Length, _owner._length - pos);

                            // 1) Serve directly from pinned prefix if available.
                            if (pos < _owner._prefixFilled)
                            {
                                int got = _owner.CopyFromPrefixLocked(pos, buffer.Span[..want]);
                                _state.Position = pos + got;
                                return got;
                            }

                            // 2) Wait if still waiting for pinned prefix bytes.
                            if (pos < _owner._prefixCapacity)
                            {
                                if (_owner._error != null)
                                {
                                    if (!_owner.TryScheduleTransientRecoveryLocked(pos, out reopenTask))
                                        throw new IOException(_owner._error.Message, _owner._error);
                                }
                                else if (_owner._eof)
                                {
                                    return 0;
                                }
                                else
                                {
                                    waitTask = _owner._dataSignal.Task;
                                }
                            }
                            // 3) Reopen in progress: wait for fast-forward to reach target.
                            else if (_owner._reopenInProgress)
                            {
                                waitTask = _owner._dataSignal.Task;
                            }
                            // 4) Serve directly from rolling ring window.
                            else if (pos >= _owner._ringStart && pos < _owner._writtenBytes)
                            {
                                long contiguousEdge = Math.Max(_owner._ringStart, _owner._lastReaderPosition);
                                int got = _owner.CopyFromRingLocked(pos, buffer.Span[..want]);
                                long newPos = pos + got;
                                _state.Position = newPos;

                                bool startedContiguous = _state.InitialPosition <= contiguousEdge;
                                bool sustained = newPos - _state.InitialPosition >= 1024L * 1024;
                                if (pos <= contiguousEdge
                                    || (_owner._ringStart > _owner._prefixCapacity
                                        && (_owner._lastReaderPosition < _owner._prefixCapacity || startedContiguous || sustained))
                                    || sustained)
                                {
                                    _state.ConsumedFromRingStart = true;
                                }

                                // Clear/advance post-unregister pin as soon as a contiguous reader consumes past it
                                // so open-ended readers can never stall or deadlock.
                                if (_state.ConsumedFromRingStart
                                    && _owner._lastReaderPosition >= _owner._prefixCapacity
                                    && newPos > _owner._lastReaderPosition)
                                {
                                    _owner._lastReaderPosition = newPos;
                                    _owner._lastReaderUnregisteredTickMs = -1;
                                }

                                if (_state.ConsumedFromRingStart)
                                    _owner.PulseSpaceLocked();
                                return got;
                            }
                            // 5) Rare backward seek behind the ring window -> trigger transparent reopen.
                            else if (pos < _owner._ringStart)
                            {
                                if (_owner._error != null)
                                {
                                    if (!_owner.TryScheduleTransientRecoveryLocked(pos, out reopenTask))
                                        throw new IOException(_owner._error.Message, _owner._error);
                                }
                                else
                                {
                                    reopenTask = _owner.EnsureReopenCoreLocked(pos);
                                }
                            }
                            // 6) Ahead of decompressor -> wait for new bytes (or EOF/error).
                            else
                            {
                                if (_owner._error != null)
                                {
                                    long recoveryTarget = Math.Max(_owner._prefixCapacity, Math.Min(pos, _owner._ringStart));
                                    if (!_owner.TryScheduleTransientRecoveryLocked(recoveryTarget, out reopenTask))
                                        throw new IOException(_owner._error.Message, _owner._error);
                                }
                                else if (_owner._eof)
                                {
                                    return 0;
                                }
                                else
                                {
                                    if (_owner._writtenBytes - _owner._ringStart >= _owner._ringCapacity)
                                        _owner.PulseSpaceLocked();
                                    waitTask = _owner._dataSignal.Task;
                                }
                            }
                        }

                        if (reopenTask != null)
                        {
                            await reopenTask.WaitAsync(linked.Token).ConfigureAwait(false);
                            continue;
                        }

                        if (waitTask != null)
                            await waitTask.WaitAsync(linked.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _owner._disposed)
                {
                    return 0;
                }
            }
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(StreamingReaderStream));
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (!_prefixOnly)
                    _owner.UnregisterReader(_state);
            }
            base.Dispose(disposing);
        }
    }
}
