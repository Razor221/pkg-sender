using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace LoopDPI.Core;

public sealed record ExtractionProgress(
    string ArchivePath,
    string EntryKey,
    long ExtractedBytes,
    long TotalBytes,
    double Percent,
    double BytesPerSec,
    bool IsComplete);

public sealed class CacheLease : IDisposable
{
    private readonly Action _onDispose;
    private int _disposed;

    public CachedArchiveRangeSource Source { get; }
    public string TempFilePath { get; }

    internal CacheLease(CachedArchiveRangeSource source, string tempFilePath, Action onDispose)
    {
        Source = source;
        TempFilePath = tempFilePath;
        _onDispose = onDispose;
    }

    public Task EnsureExtractedAsync(IProgress<ExtractionProgress>? progress = null, CancellationToken ct = default) =>
        Source.EnsureExtractedAsync(progress, ct);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _onDispose();
    }
}

/// <summary>
/// Opt-in seekable temp-file-backed <see cref="IRangeSource"/> shared across concurrent readers
/// for one archive entry. Used only when <see cref="AppSettings.ExtractArchiveToTemp"/> is true.
/// </summary>
public sealed class CachedArchiveRangeSource : IRangeSource
{
    private readonly ArchiveCacheManager.CacheSlot _slot;

    internal CachedArchiveRangeSource(ArchiveCacheManager.CacheSlot slot)
    {
        _slot = slot;
    }

    public long Length => _slot.ExpectedSize;
    public long ExtractedBytes => Volatile.Read(ref _slot.WrittenBytes);
    public bool IsCompleted => Volatile.Read(ref _slot.Completed);
    public Exception? Error => Volatile.Read(ref _slot.Error);

    public Task EnsureExtractedAsync(IProgress<ExtractionProgress>? progress = null, CancellationToken ct = default) =>
        _slot.EnsureExtractedAsync(progress, ct);

    public Stream OpenAt(long offset)
    {
        if (offset < 0 || offset > _slot.ExpectedSize)
            throw new ArgumentOutOfRangeException(nameof(offset));

        if (Volatile.Read(ref _slot.Error) is Exception err)
            throw new IOException(err.Message, err);
        if (Volatile.Read(ref _slot.Disposed))
            throw new IOException("Cache extraction has been disposed.");

        _slot.EnsureStarted();
        return new ProgressiveCacheReadStream(_slot, offset);
    }

    private sealed class ProgressiveCacheReadStream : Stream
    {
        private readonly ArchiveCacheManager.CacheSlot _slot;
        private readonly FileStream? _fs;
        private long _position;
        private bool _disposed;

        public ProgressiveCacheReadStream(ArchiveCacheManager.CacheSlot slot, long startOffset)
        {
            _slot = slot;
            _position = startOffset;
            if (!Volatile.Read(ref slot.Disposed))
            {
                try
                {
                    _fs = new FileStream(slot.TempFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                        256 * 1024, FileOptions.SequentialScan);
                }
                catch (FileNotFoundException) when (Volatile.Read(ref slot.Error) is Exception err)
                {
                    throw new IOException(err.Message, err);
                }
                catch (FileNotFoundException) when (Volatile.Read(ref slot.Disposed))
                {
                    _fs = null;
                }
            }
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _slot.ExpectedSize;
        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _slot.ExpectedSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            if (target < 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            _position = target;
            return _position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (buffer.Length == 0 || _position >= _slot.ExpectedSize)
                return 0;

            if (_fs == null || !_slot.TryCreateLinkedTokenSource(cancellationToken, out var linked) || linked == null)
                return 0;

            using (linked)
            {
                try
                {
                    while (true)
                    {
                        linked.Token.ThrowIfCancellationRequested();

                        if (Volatile.Read(ref _slot.Disposed))
                            return 0;

                        long written = Volatile.Read(ref _slot.WrittenBytes);
                        if (_position < written)
                        {
                            if (_fs.Position != _position)
                                _fs.Position = _position;
                            int want = (int)Math.Min(buffer.Length, Math.Min(written - _position, _slot.ExpectedSize - _position));
                            int got = await _fs.ReadAsync(buffer[..want], linked.Token).ConfigureAwait(false);
                            if (got > 0)
                            {
                                _position += got;
                                return got;
                            }
                        }

                        Exception? err = Volatile.Read(ref _slot.Error);
                        if (err != null)
                            throw new IOException(err.Message, err);

                        if (Volatile.Read(ref _slot.Completed))
                            return 0;

                        Task wait = _slot.GetDataSignal();
                        // Re-check after grabbing signal to avoid missed wakeups.
                        if (Volatile.Read(ref _slot.Disposed)
                            || Volatile.Read(ref _slot.WrittenBytes) > _position
                            || Volatile.Read(ref _slot.Completed)
                            || Volatile.Read(ref _slot.Error) != null)
                            continue;

                        await wait.WaitAsync(linked.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _slot.Disposed))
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
                throw new ObjectDisposedException(nameof(ProgressiveCacheReadStream));
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    try { _fs?.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Manages opt-in, single-flight temp-file extraction caches with free-space checks,
/// unique non-clobbering temp paths, graceful retirement, ref-counted deletion, and
/// active-aware orphan cleanup.
/// </summary>
public sealed class ArchiveCacheManager : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly ConcurrentDictionary<string, int> GlobalActiveTempFiles = new(PathComparer);

    private readonly string _tempDirectory;
    private readonly Func<string, long?> _freeSpaceProvider;
    private readonly ConcurrentDictionary<string, CacheSlot> _slots = new(StringComparer.Ordinal);
    private readonly HashSet<CacheSlot> _liveSlots = new();
    private readonly object _createLock = new();
    private int _totalExtractionsStarted;
    private bool _retired;
    private bool _disposed;

    public ArchiveCacheManager(string tempDirectory, Func<string, long?>? freeSpaceProvider = null)
    {
        if (string.IsNullOrWhiteSpace(tempDirectory))
            throw new ArgumentException("Temp directory is required.", nameof(tempDirectory));

        _tempDirectory = Path.GetFullPath(tempDirectory);
        _freeSpaceProvider = freeSpaceProvider ?? DiskSpaceHelper.GetAvailableFreeSpace;
    }

    public string TempDirectory => _tempDirectory;
    public int TotalExtractionsStarted => Volatile.Read(ref _totalExtractionsStarted);
    public bool IsRetired { get { lock (_createLock) return _retired; } }
    public int ActiveSlotCount { get { lock (_createLock) return _liveSlots.Count; } }

    internal sealed class CacheSlot
    {
        private readonly ArchiveCacheManager _mgr;
        private readonly object _sync = new();
        private TaskCompletionSource<bool> _dataSignal = NewSignal();
        private Task? _worker;
        private readonly CancellationTokenSource _cts = new();
        private bool _ctsDisposed;

        public string Key { get; }
        public ArchiveEntryRef Entry { get; }
        public string? Password { get; }
        public long ExpectedSize { get; }
        public string TempFilePath { get; }
        public int RefCount;
        public long WrittenBytes;
        public bool Completed;
        public Exception? Error;
        public bool Started;
        public bool Disposed;

        public CacheSlot(
            ArchiveCacheManager mgr,
            string key,
            ArchiveEntryRef entry,
            string? password,
            long expectedSize,
            string tempFilePath)
        {
            _mgr = mgr;
            Key = key;
            Entry = entry;
            Password = password;
            ExpectedSize = expectedSize;
            TempFilePath = tempFilePath;
        }

        public bool TryCreateLinkedTokenSource(CancellationToken ct, out CancellationTokenSource? linked)
        {
            lock (_sync)
            {
                if (Disposed || _ctsDisposed)
                {
                    linked = null;
                    return false;
                }
                try
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    linked = null;
                    return false;
                }
            }
        }

        public Task GetDataSignal()
        {
            lock (_sync)
                return _dataSignal.Task;
        }

        public void EnsureStarted()
        {
            lock (_sync)
            {
                if (Started || Disposed || _ctsDisposed)
                    return;
                Started = true;
                var ct = _cts.Token;
                Interlocked.Increment(ref _mgr._totalExtractionsStarted);
                _worker = Task.Factory.StartNew(
                    () => RunExtraction(ct),
                    ct,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
        }

        public async Task EnsureExtractedAsync(IProgress<ExtractionProgress>? progress, CancellationToken ct)
        {
            EnsureStarted();
            var sw = Stopwatch.StartNew();
            TimeSpan? lastReport = null;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                long written = Volatile.Read(ref WrittenBytes);
                bool done = Volatile.Read(ref Completed);
                Exception? err = Volatile.Read(ref Error);

                if (progress != null && (done || lastReport == null || sw.Elapsed - lastReport.Value >= TimeSpan.FromMilliseconds(100)))
                {
                    double elapsed = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    double pct = ExpectedSize <= 0 ? 100 : Math.Min(100, written * 100.0 / ExpectedSize);
                    progress.Report(new ExtractionProgress(
                        Entry.ArchivePath, Entry.EntryKey, written, ExpectedSize, pct, written / elapsed, done));
                    lastReport = sw.Elapsed;
                }

                if (err != null)
                    throw new IOException(err.Message, err);
                if (done)
                    return;
                if (Volatile.Read(ref Disposed))
                    throw new IOException("Cache extraction was cancelled.");

                Task wait = GetDataSignal();
                if (Volatile.Read(ref Disposed)
                    || Volatile.Read(ref WrittenBytes) > written
                    || Volatile.Read(ref Completed)
                    || Volatile.Read(ref Error) != null)
                    continue;

                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private void RunExtraction(CancellationToken ct)
        {
            var ownedDisposables = new List<IDisposable>(Entry.VolumePaths.Count + 2);
            IArchive? archive = null;
            IReader? solidReader = null;
            Stream? entryStream = null;
            FileStream? outFs = null;
            bool failed = false;

            try
            {
                Directory.CreateDirectory(_mgr._tempDirectory);
                outFs = new FileStream(TempFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
                    256 * 1024, FileOptions.SequentialScan);
                outFs.SetLength(0);

                bool isMultiVolume = Entry.VolumePaths.Count > 1;
                archive = ArchiveReader.OpenArchiveForVolumes(
                    Entry.Kind, Entry.VolumePaths, isMultiVolume, Password, ownedDisposables, ct);
                (entryStream, solidReader) = ArchiveReader.OpenEntryStream(archive, Entry.EntryKey, ct);

                byte[] buf = new byte[256 * 1024];
                long total = 0;
                while (!ct.IsCancellationRequested)
                {
                    int got = entryStream.Read(buf, 0, buf.Length);
                    if (got <= 0)
                        break;
                    outFs.Write(buf, 0, got);
                    outFs.Flush();
                    total += got;
                    Volatile.Write(ref WrittenBytes, total);
                    PulseData();
                }

                if (ct.IsCancellationRequested)
                {
                    failed = true;
                    return;
                }

                outFs.Flush();
                Volatile.Write(ref WrittenBytes, total);
                Volatile.Write(ref Completed, true);
                PulseData();
            }
            catch (OperationCanceledException)
            {
                failed = true;
            }
            catch (Exception ex)
            {
                failed = true;
                Volatile.Write(ref Error, ex);
                PulseData();
            }
            finally
            {
                try { outFs?.Dispose(); } catch { }
                try { entryStream?.Dispose(); } catch { }
                try { solidReader?.Dispose(); } catch { }
                try { archive?.Dispose(); } catch { }
                for (int i = ownedDisposables.Count - 1; i >= 0; i--)
                {
                    try { ownedDisposables[i].Dispose(); } catch { }
                }

                if (failed)
                    DeleteTempFileQuietly(TempFilePath);
            }
        }

        private void PulseData()
        {
            TaskCompletionSource<bool> old;
            lock (_sync)
            {
                old = _dataSignal;
                _dataSignal = NewSignal();
            }
            old.TrySetResult(true);
        }

        public void CancelAndDelete()
        {
            Task? w;
            bool shouldCancel;
            lock (_sync)
            {
                shouldCancel = !_ctsDisposed;
                Disposed = true;
                w = _worker;
                if (shouldCancel)
                {
                    try { _cts.Cancel(); } catch { }
                }
            }
            PulseData();
            try { w?.Wait(TimeSpan.FromSeconds(3)); } catch { }
            lock (_sync)
            {
                if (!_ctsDisposed)
                {
                    _ctsDisposed = true;
                    try { _cts.Dispose(); } catch { }
                }
            }
            DeleteTempFileQuietly(TempFilePath);
            UnregisterActiveTempFile(TempFilePath);
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public CacheLease Acquire(ArchiveEntryRef entry, long uncompressedSize, string? password = null)
    {
        if (entry == null)
            throw new ArgumentNullException(nameof(entry));
        if (uncompressedSize < 0)
            throw new ArgumentOutOfRangeException(nameof(uncompressedSize));

        var fp = ArchiveVolumeResolver.ComputeFingerprint(entry.VolumePaths);
        string key = BuildSlotKey(entry.ArchivePath, entry.EntryKey, fp);

        CacheSlot slot;
        while (true)
        {
            List<CacheSlot>? pruned = null;
            lock (_createLock)
            {
                if (_disposed || _retired)
                    throw new ObjectDisposedException(nameof(ArchiveCacheManager));

                if (_slots.TryGetValue(key, out slot!)
                    && !Volatile.Read(ref slot.Disposed)
                    && Volatile.Read(ref slot.Error) == null)
                {
                    Interlocked.Increment(ref slot.RefCount);
                    break;
                }

                pruned = CollectUnreferencedLocked();
                if (pruned.Count == 0)
                {
                    long otherPending = 0;
                    foreach (var live in _liveSlots)
                    {
                        if (Volatile.Read(ref live.Disposed)
                            || Volatile.Read(ref live.Completed)
                            || Volatile.Read(ref live.Error) != null)
                            continue;
                        long rem = live.ExpectedSize - Volatile.Read(ref live.WrittenBytes);
                        if (rem > 0)
                            otherPending += rem;
                    }

                    long required = DiskSpaceHelper.CalculateRequiredBytes(uncompressedSize) + otherPending;
                    long? avail = _freeSpaceProvider(_tempDirectory);
                    if (avail.HasValue && avail.Value < required)
                        throw new InsufficientDiskSpaceException(required, avail.Value, _tempDirectory);

                    Directory.CreateDirectory(_tempDirectory);
                    string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
                    string tmpFile = Path.Combine(_tempDirectory, $"{hash}_{Guid.NewGuid():N}.pkg.tmp");
                    RegisterActiveTempFile(tmpFile);
                    try
                    {
                        // Create placeholder so progressive readers can open immediately before worker writes byte 0.
                        using (var create = new FileStream(tmpFile, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
                    }
                    catch
                    {
                        UnregisterActiveTempFile(tmpFile);
                        throw;
                    }

                    slot = new CacheSlot(this, key, entry, password, uncompressedSize, tmpFile);
                    _slots[key] = slot;
                    _liveSlots.Add(slot);
                    Interlocked.Increment(ref slot.RefCount);
                    break;
                }
            }

            foreach (var p in pruned)
                p.CancelAndDelete();
        }

        var source = new CachedArchiveRangeSource(slot);
        return new CacheLease(source, slot.TempFilePath, () => ReleaseSlot(slot));
    }

    private void ReleaseSlot(CacheSlot slot)
    {
        bool shouldDelete = false;
        lock (_createLock)
        {
            if (Interlocked.Decrement(ref slot.RefCount) <= 0)
            {
                if (_slots.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                    _slots.TryRemove(slot.Key, out _);
                _liveSlots.Remove(slot);
                Volatile.Write(ref slot.Disposed, true);
                shouldDelete = true;

                if (_retired && _liveSlots.Count == 0)
                    _disposed = true;
            }
        }

        if (shouldDelete)
            slot.CancelAndDelete();
    }

    private List<CacheSlot> CollectUnreferencedLocked()
    {
        var toDelete = new List<CacheSlot>();
        foreach (var kv in _slots)
        {
            var slot = kv.Value;
            if (Volatile.Read(ref slot.RefCount) <= 0)
            {
                _slots.TryRemove(kv.Key, out _);
                _liveSlots.Remove(slot);
                Volatile.Write(ref slot.Disposed, true);
                toDelete.Add(slot);
            }
        }
        return toDelete;
    }

    public void PruneUnreferenced()
    {
        List<CacheSlot> toDelete;
        lock (_createLock)
        {
            toDelete = CollectUnreferencedLocked();
            if (_retired && _liveSlots.Count == 0)
                _disposed = true;
        }
        foreach (var slot in toDelete)
            slot.CancelAndDelete();
    }

    /// <summary>
    /// Marks this cache manager retired so no new leases are acquired while existing
    /// live leases continue operating uninterrupted until their RefCount reaches 0.
    /// </summary>
    public void Retire()
    {
        List<CacheSlot> toDelete;
        lock (_createLock)
        {
            _retired = true;
            toDelete = CollectUnreferencedLocked();
            if (_liveSlots.Count == 0)
                _disposed = true;
        }
        foreach (var slot in toDelete)
            slot.CancelAndDelete();
    }

    /// <summary>Returns temp file paths currently owned by live slots in this manager.</summary>
    public IReadOnlyCollection<string> GetActiveTempFiles()
    {
        lock (_createLock)
        {
            var list = new List<string>(_liveSlots.Count);
            foreach (var slot in _liveSlots)
                list.Add(slot.TempFilePath);
            return list;
        }
    }

    /// <summary>Sweeps stale *.pkg.tmp files in this manager's directory without touching active slots.</summary>
    public void CleanupOrphans() =>
        CleanupOrphans(_tempDirectory, GetActiveTempFiles());

    public static void CleanupOrphans(string tempDirectory) =>
        CleanupOrphans(tempDirectory, activeTempFiles: null);

    public static void CleanupOrphans(string tempDirectory, IEnumerable<string>? activeTempFiles)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(tempDirectory) || !Directory.Exists(tempDirectory))
                return;

            HashSet<string>? explicitActive = null;
            if (activeTempFiles != null)
            {
                explicitActive = new HashSet<string>(PathComparer);
                foreach (var p in activeTempFiles)
                {
                    if (!string.IsNullOrWhiteSpace(p))
                        explicitActive.Add(NormalizePath(p));
                }
            }

            foreach (var f in Directory.GetFiles(tempDirectory, "*.pkg.tmp", SearchOption.TopDirectoryOnly))
            {
                string full = NormalizePath(f);
                if (GlobalActiveTempFiles.ContainsKey(full))
                    continue;
                if (explicitActive != null && explicitActive.Contains(full))
                    continue;
                DeleteTempFileQuietly(f);
            }
        }
        catch
        {
        }
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static void RegisterActiveTempFile(string path)
    {
        string full = NormalizePath(path);
        GlobalActiveTempFiles.AddOrUpdate(full, 1, (_, c) => c + 1);
    }

    private static void UnregisterActiveTempFile(string path)
    {
        string full = NormalizePath(path);
        while (GlobalActiveTempFiles.TryGetValue(full, out int count))
        {
            if (count <= 1)
            {
                if (GlobalActiveTempFiles.TryRemove(new KeyValuePair<string, int>(full, count)))
                    break;
            }
            else if (GlobalActiveTempFiles.TryUpdate(full, count - 1, count))
            {
                break;
            }
        }
    }

    private static string BuildSlotKey(string archivePath, string entryKey, ArchiveFingerprint fp)
    {
        string normPath = OperatingSystem.IsLinux() ? archivePath : archivePath.ToLowerInvariant();
        return $"{normPath}|{ArchivePathHelper.NormalizeEntryKey(entryKey)}|{fp.CombinedSize}|{fp.CombinedMtimeTicks}|{fp.VolumeCount}";
    }

    private static void DeleteTempFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        List<CacheSlot> toDelete;
        lock (_createLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _retired = true;
            toDelete = new List<CacheSlot>(_liveSlots);
            _liveSlots.Clear();
            _slots.Clear();
            foreach (var slot in toDelete)
                Volatile.Write(ref slot.Disposed, true);
        }

        foreach (var slot in toDelete)
            slot.CancelAndDelete();
    }
}
