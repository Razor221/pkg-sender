using System;
using System.IO;

namespace LoopDPI.Core;

/// <summary>
/// Seekable read-only view bounded to [baseOffset, baseOffset + length) inside an underlying seekable stream.
/// Used for zero-copy PKG header reads from uncompressed (Store) ZIP entries.
/// </summary>
public sealed class BoundedSubStream : Stream
{
    private readonly Stream _inner;
    private readonly long _baseOffset;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private long _position;
    private bool _disposed;

    public BoundedSubStream(Stream inner, long baseOffset, long length, bool leaveOpen = false)
    {
        if (inner == null)
            throw new ArgumentNullException(nameof(inner));
        if (!inner.CanRead || !inner.CanSeek)
            throw new ArgumentException("Underlying stream must be readable and seekable.", nameof(inner));
        if (baseOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(baseOffset));
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (baseOffset > inner.Length || length > inner.Length - baseOffset)
            throw new ArgumentOutOfRangeException(nameof(length), "Bounded slice exceeds underlying stream length.");

        _inner = inner;
        _baseOffset = baseOffset;
        _length = length;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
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
        if (buffer.Length == 0 || _position >= _length)
            return 0;

        int want = (int)Math.Min(buffer.Length, _length - _position);
        long absPos = _baseOffset + _position;
        if (_inner.Position != absPos)
            _inner.Position = absPos;

        int got = _inner.Read(buffer[..want]);
        _position += got;
        return got;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Cannot seek before the beginning of the stream.");

        _position = target;
        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BoundedSubStream));
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !_leaveOpen)
            {
                try { _inner.Dispose(); } catch { }
            }
        }
        base.Dispose(disposing);
    }
}
