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
    private readonly object _lock = new();
    private ArchiveSourceLease? _inner;
    private DateTime _lastAccessUtc = DateTime.UtcNow;
    private int _activeStreamCount;
    private bool _disposed;

    public LazyCatalogArchiveSource(
        ArchiveEntryRef entry,
        long length,
        string? password,
        Func<AppSettings> settingsProvider,
        Func<AppSettings, ArchiveCacheManager> cacheProvider)
    {
        _entry = entry;
        _length = length;
        _password = password;
        _settingsProvider = settingsProvider;
        _cacheProvider = cacheProvider;
    }

    public long Length => _length;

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
        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LazyCatalogArchiveSource));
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

        if (lease == null)
        {
            // Never hold _lock across ArchiveSourceFactory.Create (can hit disk/cache creation).
            var settings = _settingsProvider();
            var cache = settings.ExtractArchiveToTemp ? _cacheProvider(settings) : null;
            var created = ArchiveSourceFactory.Create(_entry, _length, settings, cache, _password);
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

        try
        {
            Stream innerStream = lease.Source.OpenAt(offset);
            return new TrackedStream(innerStream, OnStreamDisposed);
        }
        catch
        {
            OnStreamDisposed();
            throw;
        }
    }

    private void OnStreamDisposed()
    {
        lock (_lock)
        {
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
            if (_activeStreamCount > 0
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
        private readonly Action _onDispose;
        private int _disposed;

        public TrackedStream(Stream inner, Action onDispose)
        {
            _inner = inner;
            _onDispose = onDispose;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override int ReadByte() => _inner.ReadByte();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { if (disposing) _inner.Dispose(); }
                finally { _onDispose(); }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { await _inner.DisposeAsync().ConfigureAwait(false); }
                finally { _onDispose(); }
            }
        }
    }
}
