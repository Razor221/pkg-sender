using System;
using System.Threading;

namespace LoopDPI.Core;

public enum ArchiveServeMode
{
    StoreDirect,
    LiveStream,
    TempCache,
}

public sealed class ArchiveSourceLease : IDisposable
{
    private IDisposable? _owned;
    private int _disposed;

    public IRangeSource Source { get; }
    public ArchiveServeMode Mode { get; }
    public int RecommendedSplitCount { get; }
    public StreamingArchiveRangeSource? StreamingSource => Source as StreamingArchiveRangeSource;
    public CachedArchiveRangeSource? CachedSource => Source as CachedArchiveRangeSource;

    internal ArchiveSourceLease(IRangeSource source, ArchiveServeMode mode, int recommendedSplitCount, IDisposable? owned)
    {
        Source = source;
        Mode = mode;
        RecommendedSplitCount = recommendedSplitCount;
        _owned = owned;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            IDisposable? owned = Interlocked.Exchange(ref _owned, null);
            owned?.Dispose();
        }
    }
}

/// <summary>
/// Selects the optimal <see cref="IRangeSource"/> strategy for an archive entry:
/// 1) Zero-copy <see cref="StoreZipRangeSource"/> for uncompressed unencrypted Store ZIPs
///    (falls back automatically to LiveStream on unusual SFX/header layouts).
/// 2) Opt-in <see cref="CachedArchiveRangeSource"/> ONLY when <see cref="AppSettings.ExtractArchiveToTemp"/> is true.
/// 3) Default zero-temp <see cref="StreamingArchiveRangeSource"/> with <c>SplitCount = 1</c>.
/// </summary>
public static class ArchiveSourceFactory
{
    public static ArchiveSourceLease Create(
        ArchiveEntryRef entry,
        long uncompressedSize,
        AppSettings settings,
        ArchiveCacheManager? cacheManager = null,
        string? password = null,
        int prefixCapacityBytes = StreamingArchiveRangeSource.DefaultPrefixCapacity,
        int ringCapacityBytes = StreamingArchiveRangeSource.DefaultRingCapacity,
        long? singleReaderForwardSkipBytes = null)
    {
        if (entry == null)
            throw new ArgumentNullException(nameof(entry));
        if (settings == null)
            throw new ArgumentNullException(nameof(settings));

        // 1) Zero-copy Store ZIP direct serving (multi-piece safe).
        // StoreZipOffsetResolver already rejects encrypted entries (flag bit 0x0001),
        // so unencrypted Store entries in password-known mixed ZIPs still qualify.
        if (entry.Kind == ArchiveKind.Zip
            && entry.VolumePaths.Count == 1
            && StoreZipRangeSource.TryCreate(entry.ArchivePath, entry.EntryKey, out var store)
            && store != null)
        {
            return new ArchiveSourceLease(store, ArchiveServeMode.StoreDirect, Ps4Installer.SplitCount(uncompressedSize), owned: null);
        }

        // 2) Opt-in temp cache extraction (only when explicitly enabled).
        if (settings.ExtractArchiveToTemp && cacheManager != null)
        {
            var lease = cacheManager.Acquire(entry, uncompressedSize, password);
            return new ArchiveSourceLease(lease.Source, ArchiveServeMode.TempCache, Ps4Installer.SplitCount(uncompressedSize), owned: lease);
        }

        // 3) Default: zero-temp bounded-RAM live streaming (forced single piece).
        var streaming = new StreamingArchiveRangeSource(
            entry,
            uncompressedSize,
            password,
            prefixCapacityBytes,
            ringCapacityBytes,
            singleReaderForwardSkipBytes: singleReaderForwardSkipBytes);
        return new ArchiveSourceLease(streaming, ArchiveServeMode.LiveStream, recommendedSplitCount: 1, owned: streaming);
    }
}
