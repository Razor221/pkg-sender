using System;
using System.Collections.Generic;
using System.IO;

namespace LoopDPI.Core;

/// <summary>
/// Seekable read-only concatenation of ordered volume streams (e.g. .7z.001/.7z.002).
/// Properly supports EOF seeks (Position == Length) and overrides Dispose(bool).
/// </summary>
public sealed class MultiVolumeStream : Stream
{
    private readonly List<Stream> _volumes;
    private readonly long[] _offsets;
    private readonly long[] _lengths;
    private readonly long _totalLength;
    private readonly bool _leaveOpen;
    private int _index;
    private long _position;
    private bool _disposed;

    public MultiVolumeStream(IReadOnlyList<Stream> volumes, bool leaveOpen = false)
    {
        if (volumes == null || volumes.Count == 0)
            throw new ArgumentException("At least one volume stream is required.", nameof(volumes));

        _volumes = new List<Stream>(volumes.Count);
        _offsets = new long[volumes.Count];
        _lengths = new long[volumes.Count];
        _leaveOpen = leaveOpen;

        long offset = 0;
        for (int i = 0; i < volumes.Count; i++)
        {
            var s = volumes[i] ?? throw new ArgumentNullException(nameof(volumes), $"Volume stream at index {i} is null.");
            if (!s.CanRead || !s.CanSeek)
                throw new ArgumentException($"Volume stream at index {i} must be readable and seekable.", nameof(volumes));
            long len = s.Length;
            _volumes.Add(s);
            _offsets[i] = offset;
            _lengths[i] = len;
            offset += len;
        }
        _totalLength = offset;
    }

    public static MultiVolumeStream OpenFiles(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0)
            throw new ArgumentException("At least one volume path is required.", nameof(paths));

        var streams = new List<Stream>(paths.Count);
        try
        {
            foreach (var p in paths)
            {
                streams.Add(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.RandomAccess));
            }
            return new MultiVolumeStream(streams, leaveOpen: false);
        }
        catch
        {
            foreach (var s in streams)
            {
                try { s.Dispose(); } catch { }
            }
            throw;
        }
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _totalLength;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0 || _position >= _totalLength)
            return 0;

        int totalRead = 0;
        while (totalRead < buffer.Length && _position < _totalLength)
        {
            EnsureStreamPositioned();
            long remainingInVolume = _lengths[_index] - (_position - _offsets[_index]);
            if (remainingInVolume <= 0)
            {
                if (_index + 1 >= _volumes.Count)
                    break;
                _index++;
                continue;
            }

            int want = (int)Math.Min(buffer.Length - totalRead, remainingInVolume);
            int got = _volumes[_index].Read(buffer.Slice(totalRead, want));
            if (got <= 0)
            {
                // Underlying stream ended earlier than its recorded length.
                break;
            }
            totalRead += got;
            _position += got;
        }
        return totalRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _totalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Cannot seek before the beginning of the stream.");

        _position = target;
        if (target >= _totalLength)
        {
            _index = _volumes.Count - 1;
            var last = _volumes[_index];
            long lastLen = _lengths[_index];
            if (last.Position != lastLen)
                last.Position = lastLen;
            return _position;
        }

        // Binary search for volume index containing target.
        int lo = 0, hi = _volumes.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            long start = _offsets[mid];
            long end = start + _lengths[mid];
            if (target < start)
                hi = mid - 1;
            else if (target >= end)
                lo = mid + 1;
            else
            {
                _index = mid;
                long localPos = target - start;
                if (_volumes[_index].Position != localPos)
                    _volumes[_index].Position = localPos;
                return _position;
            }
        }

        // Handle zero-length trailing edge gracefully.
        _index = Math.Clamp(lo, 0, _volumes.Count - 1);
        EnsureStreamPositioned();
        return _position;
    }

    private void EnsureStreamPositioned()
    {
        while (_index < _volumes.Count - 1 && _position >= _offsets[_index] + _lengths[_index])
            _index++;
        long localPos = _position - _offsets[_index];
        if (localPos < 0)
            localPos = 0;
        if (localPos > _lengths[_index])
            localPos = _lengths[_index];
        var vol = _volumes[_index];
        if (vol.Position != localPos)
            vol.Position = localPos;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(MultiVolumeStream));
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !_leaveOpen)
            {
                foreach (var s in _volumes)
                {
                    try { s.Dispose(); } catch { }
                }
            }
        }
        base.Dispose(disposing);
    }
}
