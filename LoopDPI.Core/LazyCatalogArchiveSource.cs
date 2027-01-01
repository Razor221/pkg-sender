using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LoopDPI.Core;

/// <summary>Zero-handle lazy catalog source: opens nothing until the console actually pulls /pkg/{id}.</summary>
public sealed class LazyCatalogArchiveSource : IRangeSource, IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

    private readonly ArchiveEntryRef _entry;
    private readonly long _length;
    private readonly string? _password;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<AppSettings, ArchiveCacheManager> _cacheProvider;
    private readonly long? _singleReaderForwardSkipBytes;
    private readonly object _lock = new();
    private ArchiveSourceLease? _inner;
    private DateTime _lastAccessUtc = DateTime.UtcNow;
    private int _activeStreamCount;
    private long _highWaterOffset;
    private bool _isPaused;
    private bool _disposed;

    public LazyCatalogArchiveSource(
        ArchiveEntryRef entry,
        long length,
        string? password,
        Func<AppSettings> settingsProvider,
        Func<AppSettings, ArchiveCacheManager> cacheProvider,
        long? singleReaderForwardSkipBytes = null)
    {
        _entry = entry;
        _length = length;
        _password = password;
        _settingsProvider = settingsProvider;
        _cacheProvider = cacheProvider;
        _singleReaderForwardSkipBytes = singleReaderForwardSkipBytes;
    }

    public long Length => _length;

    public void SetPaused(bool paused)
    {
        StreamingArchiveRangeSource? streaming;
        lock (_lock)
        {
            _isPaused = paused;
            _lastAccessUtc = DateTime.UtcNow;
            streaming = _inner?.StreamingSource;
        }
        if (streaming != null)
        {
            if (paused)
                streaming.PauseReadAhead();
            else
                streaming.ResumeReadAhead();
        }
    }

    internal bool HasInnerLease
    {
        get
        {
            lock (_lock)
                return _inner != null;
        }
    }

    private static bool HasSourceError(ArchiveSourceLease? lease) =>
        lease != null && (lease.StreamingSource?.Error != null || lease.CachedSource?.Error != null);

    private static void DisposeInBackground(IDisposable? item)
    {
        if (item == null)
            return;
        _ = Task.Run(() =>
        {
            try { item.Dispose(); } catch { }
        });
    }

    public Stream OpenAt(long offset)
    {
        ArchiveSourceLease? staleToDispose = null;
        ArchiveSourceLease? lease = null;
        long prevHighWater;
        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LazyCatalogArchiveSource));
            if (_isPaused)
                _isPaused = false;
            prevHighWater = _highWaterOffset;
            if (HasSourceError(_inner) && Volatile.Read(ref _activeStreamCount) == 0)
            {
                staleToDispose = _inner;
                _inner = null;
            }
            if (_inner != null)
            {
                _activeStreamCount++;
                _lastAccessUtc = DateTime.UtcNow;
                lease = _inner;
            }
        }
        if (staleToDispose != null)
            DisposeInBackground(staleToDispose);

        long baseSingleSkip = _singleReaderForwardSkipBytes ?? StreamingArchiveRangeSource.DefaultSingleReaderForwardSkipBytes;
        bool allowResumedSkip = prevHighWater > 0 && offset <= prevHighWater + StreamingArchiveRangeSource.DefaultMaxForwardSkipBytes;

        if (lease == null)
        {
            // Never hold _lock across ArchiveSourceFactory.Create (can hit disk/cache creation).
            var settings = _settingsProvider();
            var cache = settings.ExtractArchiveToTemp ? _cacheProvider(settings) : null;
            long? effectiveSingleSkip = _singleReaderForwardSkipBytes;
            if (allowResumedSkip && offset > baseSingleSkip)
                effectiveSingleSkip = Math.Min(_length, Math.Max(offset, prevHighWater) + StreamingArchiveRangeSource.DefaultMaxForwardSkipBytes);
            var created = ArchiveSourceFactory.Create(
                _entry, _length, settings, cache, _password,
                singleReaderForwardSkipBytes: effectiveSingleSkip);
            ArchiveSourceLease? duplicateToDispose = null;
            lock (_lock)
            {
                if (_disposed)
                {
                    duplicateToDispose = created;
                }
                else
                {
                    if (_inner == null || (HasSourceError(_inner) && Volatile.Read(ref _activeStreamCount) == 0))
                    {
                        duplicateToDispose = _inner;
                        _inner = created;
                    }
                    else
                    {
                        duplicateToDispose = created;
                    }
                    _activeStreamCount++;
                    _lastAccessUtc = DateTime.UtcNow;
                    lease = _inner;
                }
            }
            if (duplicateToDispose != null)
                DisposeInBackground(duplicateToDispose);
            if (lease == null)
                throw new ObjectDisposedException(nameof(LazyCatalogArchiveSource));
        }

        if (allowResumedSkip && offset > baseSingleSkip)
            lease.StreamingSource?.EnsureSingleReaderForwardSkipBudget(offset);

        try
        {
            Stream innerStream = lease.Source.OpenAt(offset);
            lock (_lock)
            {
                if (offset > _highWaterOffset)
                    _highWaterOffset = offset;
            }
            return new TrackedStream(innerStream, offset, OnStreamDisposed);
        }
        catch
        {
            OnStreamDisposed(0);
            throw;
        }
    }

    private void OnStreamDisposed(long maxPos)
    {
        lock (_lock)
        {
            if (maxPos > _highWaterOffset)
                _highWaterOffset = maxPos;
            if (_activeStreamCount > 0)
                _activeStreamCount--;
            _lastAccessUtc = DateTime.UtcNow;
        }
    }

    public ArchiveSourceLease? DetachInnerLease(bool force = false)
    {
        lock (_lock)
        {
            if (_disposed || _inner == null)
                return null;
            if (!force && (_activeStreamCount > 0
                || (_inner.StreamingSource != null && _inner.StreamingSource.ActiveReaderCount > 0)))
                return null;
            var lease = _inner;
            _inner = null;
            return lease;
        }
    }

    public ArchiveSourceLease? DetachIfIdle(DateTime utcNow)
    {
        if (!Monitor.TryEnter(_lock))
            return null;
        try
        {
            if (_disposed || _inner == null)
                return null;
            if (_isPaused || _activeStreamCount > 0
                || (_inner.StreamingSource != null && _inner.StreamingSource.ActiveReaderCount > 0))
            {
                _lastAccessUtc = utcNow;
                return null;
            }
            if (HasSourceError(_inner) || (utcNow - _lastAccessUtc) >= IdleTimeout)
            {
                var lease = _inner;
                _inner = null;
                return lease;
            }
            return null;
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    public void Dispose()
    {
        ArchiveSourceLease? inner;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            inner = _inner;
            _inner = null;
        }
        try { inner?.Dispose(); } catch { }
    }

    private sealed class TrackedStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<long> _onDispose;
        private long _pos;
        private long _maxPos;
        private int _disposed;

        public TrackedStream(Stream inner, long initialOffset, Action<long> onDispose)
        {
            _inner = inner;
            _pos = initialOffset;
            _maxPos = initialOffset;
            _onDispose = onDispose;
        }

        private void Advance(long count)
        {
            if (count <= 0)
                return;
            long next = _pos + count;
            _pos = next;
            if (next > _maxPos)
                _maxPos = next;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set
            {
                _inner.Position = value;
                _pos = value;
                if (value > _maxPos)
                    _maxPos = value;
            }
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            int got = _inner.Read(buffer, offset, count);
            Advance(got);
            return got;
        }

        public override int Read(Span<byte> buffer)
        {
            int got = _inner.Read(buffer);
            Advance(got);
            return got;
        }

        public override int ReadByte()
        {
            int b = _inner.ReadByte();
            if (b >= 0)
                Advance(1);
            return b;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int got = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Advance(got);
            return got;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int got = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(got);
            return got;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long pos = _inner.Seek(offset, origin);
            _pos = pos;
            if (pos > _maxPos)
                _maxPos = pos;
            return pos;
        }

        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { if (disposing) _inner.Dispose(); }
                finally { _onDispose(_maxPos); }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { await _inner.DisposeAsync().ConfigureAwait(false); }
                finally { _onDispose(_maxPos); }
            }
        }
    }
}
