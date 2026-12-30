using System;
using System.IO;

namespace LoopDPI.Core;

/// <summary>
/// Zero-copy, thread-safe <see cref="IRangeSource"/> backed directly by an uncompressed (Store),
/// unencrypted, single-volume ZIP entry. Never writes to disk and supports full multi-piece
/// Range serving.
/// </summary>
public sealed class StoreZipRangeSource : IRangeSource
{
    private readonly string _zipPath;
    private readonly long _dataOffset;
    private readonly long _length;

    private StoreZipRangeSource(string zipPath, long dataOffset, long length)
    {
        _zipPath = zipPath;
        _dataOffset = dataOffset;
        _length = length;
    }

    public static bool TryCreate(string zipPath, string entryKey, out StoreZipRangeSource? source)
    {
        source = null;
        if (!StoreZipOffsetResolver.TryResolveStoreEntry(zipPath, entryKey, out var loc))
            return false;

        source = new StoreZipRangeSource(zipPath, loc.DataOffset, loc.UncompressedSize);
        return true;
    }

    public long DataOffset => _dataOffset;
    public long Length => _length;

    public Stream OpenAt(long offset)
    {
        if (offset < 0 || offset > _length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var fs = new FileStream(_zipPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        try
        {
            var sub = new BoundedSubStream(fs, _dataOffset, _length, leaveOpen: false)
            {
                Position = offset,
            };
            return sub;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }
}
