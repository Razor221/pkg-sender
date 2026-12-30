using System;
using System.Collections.Generic;
using System.IO;

namespace LoopDPI.Core;

internal sealed class PrefixBudgetExceededException : IOException
{
    public long RequestedOffset { get; }
    public int RequestedCount { get; }
    public int MaxBufferBytes { get; }

    public PrefixBudgetExceededException(long offset, int count, int maxBufferBytes)
        : base($"Read/seek request (offset={offset}, count={count}) exceeds scan prefix budget of {maxBufferBytes} bytes.")
    {
        RequestedOffset = offset;
        RequestedCount = count;
        MaxBufferBytes = maxBufferBytes;
    }
}

/// <summary>
/// Bounded, chunked in-memory prefix cache that gives forward-only archive entry streams
/// seekability for PKG header/icon parsing with zero disk writes.
/// Strictly fails fast (throws <see cref="PrefixBudgetExceededException"/>) before pulling
/// any bytes from the inner stream whenever a seek or read targets beyond <see cref="MaxBufferBytes"/>.
/// </summary>
public sealed class PrefixBufferedSeekStream : Stream
{
    private const int BlockSize = 64 * 1024;

    private readonly Stream _inner;
    private readonly long _declaredLength;
    private readonly int _maxBufferBytes;
    private readonly bool _leaveOpen;
    private readonly List<byte[]> _blocks = new();
    private long _bufferedLength;
    private long _position;
    private bool _innerEof;
    private bool _disposed;

    public PrefixBufferedSeekStream(
        Stream inner,
        long declaredLength,
        int maxBufferBytes = 16 * 1024 * 1024,
        bool leaveOpen = false)
    {
        if (inner == null)
            throw new ArgumentNullException(nameof(inner));
        if (!inner.CanRead)
            throw new ArgumentException("Inner stream must be readable.", nameof(inner));
        if (declaredLength < 0)
            throw new ArgumentOutOfRangeException(nameof(declaredLength));
        if (maxBufferBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBufferBytes));

        _inner = inner;
        _declaredLength = declaredLength;
        _maxBufferBytes = maxBufferBytes;
        _leaveOpen = leaveOpen;
    }

    public bool BudgetExceeded { get; private set; }
    public long BytesConsumedFromInner => _bufferedLength;
    public int MaxBufferBytes => _maxBufferBytes;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _declaredLength;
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

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _declaredLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Cannot seek before the beginning of the stream.");

        // Fail fast immediately without reading/decompressing a single byte from _inner.
        if (target > _maxBufferBytes)
        {
            BudgetExceeded = true;
            throw new PrefixBudgetExceededException(target, 0, _maxBufferBytes);
        }

        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0 || _position >= _declaredLength)
            return 0;

        int want = (int)Math.Min(buffer.Length, _declaredLength - _position);
        long neededEnd = _position + want;

        // Fail fast immediately BEFORE draining _inner if the requested end exceeds the cap.
        if (neededEnd > _maxBufferBytes)
        {
            BudgetExceeded = true;
            throw new PrefixBudgetExceededException(_position, want, _maxBufferBytes);
        }

        EnsureBuffered(neededEnd);

        long available = _bufferedLength - _position;
        if (available <= 0)
            return 0;

        int toCopy = (int)Math.Min(want, available);
        int copied = 0;
        while (copied < toCopy)
        {
            int blockIndex = (int)((_position + copied) / BlockSize);
            int blockOffset = (int)((_position + copied) % BlockSize);
            int take = Math.Min(toCopy - copied, BlockSize - blockOffset);
            _blocks[blockIndex].AsSpan(blockOffset, take).CopyTo(buffer.Slice(copied, take));
            copied += take;
        }

        _position += copied;
        return copied;
    }

    private void EnsureBuffered(long neededEnd)
    {
        long target = Math.Min(neededEnd, _declaredLength);
        while (_bufferedLength < target && !_innerEof)
        {
            int blockIndex = (int)(_bufferedLength / BlockSize);
            int blockOffset = (int)(_bufferedLength % BlockSize);
            if (blockIndex >= _blocks.Count)
                _blocks.Add(new byte[BlockSize]);

            int remainingInBlock = BlockSize - blockOffset;
            int remainingCap = (int)Math.Min(remainingInBlock, _maxBufferBytes - _bufferedLength);
            int remainingTarget = (int)Math.Min(remainingCap, target - _bufferedLength);
            if (remainingTarget <= 0)
                break;

            int got = _inner.Read(_blocks[blockIndex], blockOffset, remainingTarget);
            if (got <= 0)
            {
                _innerEof = true;
                break;
            }
            _bufferedLength += got;
        }
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(PrefixBufferedSeekStream));
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            _blocks.Clear();
            if (disposing && !_leaveOpen)
            {
                try { _inner.Dispose(); } catch { }
            }
        }
        base.Dispose(disposing);
    }
}
