using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchiveHardeningTests : IDisposable
{
    private static int _nextPort = 20100;
    private static int AllocPort() => Interlocked.Increment(ref _nextPort);

    private readonly string _dir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public ArchiveHardeningTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_hardtest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static byte[] BuildPattern(int length)
    {
        var b = new byte[length];
        for (int i = 0; i + 4 <= length; i += 4)
        {
            uint v = (uint)(i / 4);
            b[i] = (byte)(v & 0xFF);
            b[i + 1] = (byte)((v >> 8) & 0xFF);
            b[i + 2] = (byte)((v >> 16) & 0xFF);
            b[i + 3] = (byte)((v >> 24) ^ 0xA5);
        }
        return b;
    }

    private string CreateZip(string fileName, CompressionLevel level, params (string EntryName, byte[] Content)[] entries)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var e = zip.CreateEntry(name, level);
            using var es = e.Open();
            es.Write(content, 0, content.Length);
        }
        return path;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private sealed class MemoryRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        public MemoryRangeSource(byte[] data) => _data = data;
        public long Length => _data.Length;
        public Stream OpenAt(long offset)
        {
            var ms = new MemoryStream(_data, writable: false);
            ms.Position = offset;
            return ms;
        }
    }

    private sealed class MidBodyThrowRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        private readonly int _throwAfter;
        public MidBodyThrowRangeSource(byte[] data, int throwAfter)
        {
            _data = data;
            _throwAfter = throwAfter;
        }
        public long Length => _data.Length;
        public Stream OpenAt(long offset) => new ThrowingStream(_data, (int)offset, _throwAfter);

        private sealed class ThrowingStream : Stream
        {
            private readonly byte[] _data;
            private int _pos;
            private int _remainingBeforeThrow;
            public ThrowingStream(byte[] data, int start, int throwAfter)
            {
                _data = data;
                _pos = start;
                _remainingBeforeThrow = throwAfter;
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_remainingBeforeThrow <= 0)
                    throw new IOException("simulated mid-body failure");
                int take = Math.Min(count, Math.Min(_remainingBeforeThrow, _data.Length - _pos));
                Array.Copy(_data, _pos, buffer, offset, take);
                _pos += take;
                _remainingBeforeThrow -= take;
                return take;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class ShortEofRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        private readonly int _truncateAt;
        public ShortEofRangeSource(byte[] data, int truncateAt)
        {
            _data = data;
            _truncateAt = truncateAt;
        }
        public long Length => _data.Length;
        public Stream OpenAt(long offset)
        {
            int avail = Math.Max(0, _truncateAt - (int)offset);
            return new MemoryStream(_data, (int)offset, avail, writable: false);
        }
    }

    private sealed class BlockingRangeSource : IRangeSource
    {
        public TaskCompletionSource<bool> ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReadCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Length => 64 * 1024;
        public Stream OpenAt(long offset) => new BlockingStream(this);

        private sealed class BlockingStream : Stream
        {
            private readonly BlockingRangeSource _owner;
            public BlockingStream(BlockingRangeSource owner) => _owner = owner;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _owner.Length;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _owner.ReadStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    _owner.ReadCanceled.TrySetResult(true);
                    throw;
                }
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class TransientFailStream : Stream
    {
        private readonly Stream _inner;
        private readonly Func<bool> _shouldFail;
        private readonly long _failAt;
        private long _pos;
        private bool _tripped;

        public TransientFailStream(Stream inner, long failAt, Func<bool> shouldFail)
        {
            _inner = inner;
            _failAt = failAt;
            _shouldFail = shouldFail;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_tripped && _pos >= _failAt && _shouldFail())
            {
                _tripped = true;
                throw new IOException("transient read error");
            }
            int got = _inner.Read(buffer, offset, count);
            _pos += got;
            return got;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SparseZip64Stream : Stream
    {
        private readonly long _totalLength;
        private readonly (long Offset, byte[] Data)[] _segments;
        private long _position;

        public SparseZip64Stream(long totalLength, params (long Offset, byte[] Data)[] segments)
        {
            _totalLength = totalLength;
            _segments = segments;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _totalLength;
        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _totalLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            if (target < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            _position = target;
            return _position;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _totalLength || count <= 0)
                return 0;
            int want = (int)Math.Min(count, _totalLength - _position);
            Array.Clear(buffer, offset, want);
            long rangeStart = _position;
            long rangeEnd = _position + want;
            foreach (var (segOff, segData) in _segments)
            {
                long segEnd = segOff + segData.Length;
                long copyStart = Math.Max(rangeStart, segOff);
                long copyEnd = Math.Min(rangeEnd, segEnd);
                if (copyEnd > copyStart)
                {
                    Array.Copy(segData, copyStart - segOff, buffer, offset + (copyStart - rangeStart), copyEnd - copyStart);
                }
            }
            _position += want;
            return want;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // 1) Lazy ring eviction: backward resume 256 KiB behind reader with ReopenCount == 0.
    [Fact]
    public async Task StreamingArchiveRangeSource_LazyRingEviction_BackwardResume256KiB_ZeroReopens()
    {
        var data = BuildPattern(1536 * 1024); // 1.5 MiB
        string zipPath = CreateZip("lazy_ring.zip", CompressionLevel.Optimal, ("game.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        const int prefixCap = 64 * 1024;
        const int ringCap = 1024 * 1024; // 1 MiB ring keeps recent 256 KiB+ retry history cached

        using var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: prefixCap, ringCapacityBytes: ringCap);
        var buf = new byte[512 * 1024];
        using (var r1 = src.OpenAt(0))
            await r1.ReadExactlyAsync(buf);

        // Read another 256 KiB forward (now at 768 KiB, still inside the 1 MiB ring).
        var mid = new byte[256 * 1024];
        using (var r2 = src.OpenAt(512 * 1024))
            await r2.ReadExactlyAsync(mid);

        // Backward resume 256 KiB behind current head (at 512 KiB) must hit cached ring with 0 reopens.
        var retry = new byte[128 * 1024];
        using (var r3 = src.OpenAt(512 * 1024))
            await r3.ReadExactlyAsync(retry);

        Assert.Equal(data.AsSpan(512 * 1024, retry.Length).ToArray(), retry);
        Assert.Equal(0, src.ReopenCount);
    }

    // 2) True solid multi-PKG RAR & 7z where entry #2 is patch_v1.05.pkg (no CUSA in name).
    [Theory]
    [InlineData("solid_multi.rar", ArchiveKind.Rar)]
    [InlineData("solid_multi.7z", ArchiveKind.SevenZip)]
    public async Task SolidArchives_RarAnd7z_Entry2_ExactBytes_StreamingCacheAndWarmPkgInfo(string fixtureName, ArchiveKind kind)
    {
        string path = FixturePath(fixtureName);
        byte[] expected = await File.ReadAllBytesAsync(FixturePath("solid_patch_expected.bin"));
        Assert.True(File.Exists(path), $"Missing fixture: {path}");

        // Confirm SharpCompress actually reports IsSolid == true on the fixture.
        if (kind == ArchiveKind.Rar)
        {
            using var arch = RarArchive.OpenArchive(path, new ReaderOptions());
            Assert.True(arch.IsSolid, $"{fixtureName} must be truly solid (IsSolid == true).");
        }
        else
        {
            using var arch = SevenZipArchive.OpenArchive(path, new ReaderOptions());
            Assert.True(arch.IsSolid, $"{fixtureName} must be truly solid (IsSolid == true).");
        }

        // Normal inspection: entry #2 parses cleanly via sequential solid drain.
        var inspect = GameReader.ReadArchive(path);
        Assert.Equal(ArchiveStatus.Ok, inspect.Status);
        var e2 = inspect.Entries.Single(e => e.EntryFileName == "patch_v1.05.pkg");
        Assert.Equal(expected.Length, e2.UncompressedSize);
        Assert.Equal("PS4", e2.PkgInfo!.Platform);
        Assert.Equal(64, e2.PkgInfo.Digest.Length);

        // Small header budget forces IsSolidDeferred on entry #2 (no CUSA token in filename).
        var deferred = GameReader.ReadArchive(path, maxHeaderReadBytes: 4096);
        var d2 = deferred.Entries.Single(e => e.EntryFileName == "patch_v1.05.pkg");
        Assert.True(d2.IsSolidDeferred);

        // StreamingArchiveRangeSource: exact bytes + ReadWarmPkgInfo() yields PS4 + 64-hex Digest.
        var entryRef = new ArchiveEntryRef(path, e2.EntryKey, kind, new[] { path });
        using (var src = new StreamingArchiveRangeSource(entryRef, expected.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 64 * 1024))
        {
            await src.WarmUpPrefixAsync();
            var warm = src.ReadWarmPkgInfo();
            Assert.NotNull(warm);
            Assert.Equal("PS4", warm!.Platform);
            Assert.Equal("Solid Patch", warm.Title);
            Assert.Equal("CUSA91001", warm.TitleId);
            Assert.Equal("gp", warm.ContentType);
            Assert.Equal(64, warm.Digest.Length);

            var got = new byte[expected.Length];
            using (var s = src.OpenAt(0))
                await s.ReadExactlyAsync(got);
            Assert.Equal(expected, got);
        }

        // ArchiveCacheManager: exact byte-for-byte extraction.
        string cacheDir = Path.Combine(_dir, "solid_cache_" + kind);
        using (var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024))
        using (var lease = mgr.Acquire(entryRef, expected.Length))
        {
            await lease.EnsureExtractedAsync();
            var got = new byte[expected.Length];
            using (var s = lease.Source.OpenAt(0))
                await s.ReadExactlyAsync(got);
            Assert.Equal(expected, got);
        }
    }

    // 3) EnsureReopenAsync with immediately cancelled per-reader token + near-EOF reopen race.
    [Fact]
    public async Task StreamingArchiveRangeSource_EnsureReopenAsync_CancelledCallerAndNearEof_ZeroCorruptionZeroDeadlock()
    {
        var data = BuildPattern(640 * 1024);
        string zipPath = CreateZip("reopen_race.zip", CompressionLevel.Optimal, ("r.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "r.pkg", ArchiveKind.Zip, new[] { zipPath });

        using (var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 64 * 1024, ringCapacityBytes: 128 * 1024))
        {
            // Fill to EOF so ring has moved past 80 KiB.
            var full = new byte[data.Length];
            using (var s = src.OpenAt(0))
                await s.ReadExactlyAsync(full);
            Assert.Equal(data, full);

            // Reader 1 triggers reopen with an already-cancelled per-read token.
            using (var r1 = src.OpenAt(80 * 1024))
            {
                using var canceledCts = new CancellationTokenSource();
                canceledCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    async () => await r1.ReadAsync(new byte[16 * 1024], canceledCts.Token));
            }

            // Reader 2 opens near target offset — must NOT deadlock or corrupt.
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using (var r2 = src.OpenAt(80 * 1024))
            {
                var slice = new byte[32 * 1024];
                await r2.ReadExactlyAsync(slice, timeoutCts.Token);
                Assert.Equal(data.AsSpan(80 * 1024, slice.Length).ToArray(), slice);
            }

            // Near-EOF reopen after another backward jump.
            var tailBuf = new byte[8192];
            using (var r3 = src.OpenAt(data.Length - tailBuf.Length))
                await r3.ReadExactlyAsync(tailBuf, timeoutCts.Token);
            Assert.Equal(data.AsSpan(data.Length - tailBuf.Length).ToArray(), tailBuf);

            // Trigger reopen back to prefix boundary (64 KiB) then read to EOF.
            var fromBoundary = new byte[data.Length - 64 * 1024];
            using (var r4 = src.OpenAt(64 * 1024))
                await r4.ReadExactlyAsync(fromBoundary, timeoutCts.Token);
            Assert.Equal(data.AsSpan(64 * 1024).ToArray(), fromBoundary);
        }

        File.Delete(zipPath);
        Assert.False(File.Exists(zipPath));
    }

    // 4) Multi-lap ring wraparound (10+ laps) with prime-sized reads.
    [Fact]
    public async Task StreamingArchiveRangeSource_MultiLapWraparound_PrimeSizedReads_ExactBytes()
    {
        const int ringCap = 64 * 1024;
        const int prefixCap = 32 * 1024;
        var data = BuildPattern(prefixCap + ringCap * 12 + 12345);
        string zipPath = CreateZip("multilap.zip", CompressionLevel.Optimal, ("lap.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "lap.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: prefixCap, ringCapacityBytes: ringCap);
        using var s = src.OpenAt(0);
        using var ms = new MemoryStream(data.Length);
        byte[] buf = new byte[7919]; // prime-sized reads
        while (true)
        {
            int got = await s.ReadAsync(buf);
            if (got == 0) break;
            ms.Write(buf, 0, got);
        }

        Assert.Equal(data, ms.ToArray());
        Assert.Equal(0, src.ReopenCount);
    }

    // 5) Isolated high-offset probe does NOT advance _lastReaderPosition or evict ring.
    [Fact]
    public async Task StreamingArchiveRangeSource_IsolatedHighOffsetProbe_DoesNotEvictRing_ZeroReopens()
    {
        const int prefixCap = 32 * 1024;
        const int ringCap = 128 * 1024;
        var data = BuildPattern(512 * 1024);
        string zipPath = CreateZip("iso_probe.zip", CompressionLevel.Optimal, ("p.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "p.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: prefixCap, ringCapacityBytes: ringCap);
        await src.WarmUpPrefixAsync();
        await Task.Delay(100);

        // Isolated probe at prefixCap + 64 KiB, closes immediately after reading 4 KiB.
        byte[] probe = new byte[4096];
        using (var ps = src.OpenAt(prefixCap + 64 * 1024))
            await ps.ReadExactlyAsync(probe);
        Assert.Equal(data.AsSpan(prefixCap + 64 * 1024, 4096).ToArray(), probe);

        // Now read sequentially from 0 to EOF -> must NOT have evicted [prefixCap .. prefixCap + 64 KiB).
        byte[] all = new byte[data.Length];
        using (var rs = src.OpenAt(0))
            await rs.ReadExactlyAsync(all);
        Assert.Equal(data, all);
        Assert.Equal(0, src.ReopenCount);
    }

    // 6) Two-connection far-ahead probe returns HTTP 503 + Retry-After without deadlocking Socket 1.
    [Fact]
    public async Task RangeFileServer_TwoConnectionFarAheadProbe_Returns503RetryAfter_WithoutDeadlockingSocket1()
    {
        const int prefixCap = 32 * 1024;
        const int ringCap = 64 * 1024;
        var data = BuildPattern(512 * 1024);
        string zipPath = CreateZip("two_conn.zip", CompressionLevel.Optimal, ("g.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "g.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(
            entry, data.Length,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap,
            maxForwardSkipBytes: 64 * 1024);
        await src.WarmUpPrefixAsync();

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("tc", src);
        srv.Start();
        string url = srv.UrlForPkg("127.0.0.1", "tc");

        // Hold Socket 1 open pinned at prefixCap + 8 KiB.
        using var s1 = src.OpenAt(prefixCap + 8 * 1024);
        var head1 = new byte[4096];
        await s1.ReadExactlyAsync(head1);
        Assert.Equal(data.AsSpan(prefixCap + 8 * 1024, 4096).ToArray(), head1);

        // Socket 2 probes far ahead near EOF -> must get 503 + Retry-After: 2 immediately.
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Range = new RangeHeaderValue(data.Length - 4096, data.Length - 1);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            Assert.True(resp.Headers.TryGetValues("Retry-After", out var ra));
            Assert.Equal("2", ra.First());
        }

        // Socket 1 remains completely healthy and finishes cleanly.
        var rest1 = new byte[data.Length - (prefixCap + 8 * 1024 + 4096)];
        await s1.ReadExactlyAsync(rest1);
        Assert.Equal(data.AsSpan(prefixCap + 8 * 1024 + 4096).ToArray(), rest1);
    }

    // 7) Abrupt TCP RST during blocked ReadAsync cancels reader and decrements ActiveRequestsFor cleanly.
    [Fact]
    public async Task RangeFileServer_AbruptTcpReset_DuringBlockedRead_DecrementsActiveCleanly()
    {
        var blocking = new BlockingRangeSource();
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("blk", blocking);
        srv.Start();

        using (var client = new TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", port);
            client.Client.LingerState = new LingerOption(enable: true, seconds: 0); // force TCP RST on close
            var ns = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("GET /pkg/blk HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(req);
            await blocking.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, srv.ActiveRequestsFor("blk"));
        } // closes with RST

        await blocking.ReadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 40 && srv.ActiveRequestsFor("blk") != 0; i++)
            await Task.Delay(50);
        Assert.Equal(0, srv.ActiveRequestsFor("blk"));
    }

    // 8) Keep-alive socket closes immediately on mid-body throw or short EOF.
    [Fact]
    public async Task RangeFileServer_KeepAlive_ClosesSocketOnMidBodyThrowAndShortEof()
    {
        var data = BuildPattern(128 * 1024);
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = 64 * 1024,
        };
        srv.RegisterSource("throw", new MidBodyThrowRangeSource(data, 32 * 1024));
        srv.RegisterSource("short", new ShortEofRangeSource(data, 32 * 1024));
        srv.Start();

        foreach (var id in new[] { "throw", "short" })
        {
            using var cl = new TcpClient();
            await cl.ConnectAsync("127.0.0.1", port);
            cl.ReceiveTimeout = 3000;
            using var ns = cl.GetStream();
            byte[] req = Encoding.ASCII.GetBytes($"GET /pkg/{id} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: keep-alive\r\n\r\n");
            await ns.WriteAsync(req);

            byte[] buf = new byte[16384];
            int total = 0;
            bool closed = false;
            try
            {
                while (true)
                {
                    int n = await ns.ReadAsync(buf);
                    if (n == 0)
                    {
                        closed = true;
                        break;
                    }
                    total += n;
                }
            }
            catch (IOException)
            {
                // TCP RST from server also counts as closed immediately.
                closed = true;
            }
            Assert.True(closed, $"Server kept keep-alive socket open after {id}!");
            Assert.True(total < data.Length);
        }
    }

    // 9) /icon/{id} and HEAD /pkg/{id} do NOT fire FileRequested; GET /pkg/{id} does.
    [Fact]
    public async Task RangeFileServer_IconAndHead_DoNotFireFileRequested_GetPkgDoes()
    {
        var requested = new List<string>();
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("g1", new MemoryRangeSource(new byte[1024]));
        srv.RegisterIcon("g1", new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });
        srv.FileRequested += id => { lock (requested) requested.Add(id); };
        srv.Start();

        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync(srv.IconUrlFor("127.0.0.1", "g1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, srv.UrlForPkg("127.0.0.1", "g1")))).StatusCode);
        Assert.Empty(requested);

        var bytes = await _http.GetByteArrayAsync(srv.UrlForPkg("127.0.0.1", "g1"));
        Assert.Equal(1024, bytes.Length);
        Assert.Equal(new[] { "g1" }, requested);
    }

    private static int AllocFreeLoopbackPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static async Task<(string StatusLine, Dictionary<string, string> Headers, byte[] Body)> SendKeepAliveRequestAsync(
        NetworkStream ns,
        string method,
        string path,
        string? extraHeaders,
        bool expectBody,
        CancellationToken ct)
    {
        var req = new StringBuilder();
        req.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        req.Append("Host: 127.0.0.1\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
            req.Append(extraHeaders);
        req.Append("\r\n");
        await ns.WriteAsync(Encoding.ASCII.GetBytes(req.ToString()), ct);

        var headerBuf = new StringBuilder();
        var one = new byte[1];
        while (headerBuf.Length < 4 ||
               headerBuf[headerBuf.Length - 4] != '\r' ||
               headerBuf[headerBuf.Length - 3] != '\n' ||
               headerBuf[headerBuf.Length - 2] != '\r' ||
               headerBuf[headerBuf.Length - 1] != '\n')
        {
            int n = await ns.ReadAsync(one, ct);
            if (n == 0)
                throw new IOException($"Unexpected EOF while reading headers for {method} {path}.");
            headerBuf.Append((char)one[0]);
            if (headerBuf.Length > 32768)
                throw new IOException($"Headers exceeded limit for {method} {path}.");
        }

        string rawHeaders = headerBuf.ToString();
        string[] lines = rawHeaders[..^4].Split("\r\n");
        string statusLine = lines[0];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (expectBody && headers.TryGetValue("Content-Length", out var clText))
            contentLength = int.Parse(clText);

        var body = contentLength > 0 ? new byte[contentLength] : Array.Empty<byte>();
        int offset = 0;
        while (offset < body.Length)
        {
            int n = await ns.ReadAsync(body.AsMemory(offset, body.Length - offset), ct);
            if (n == 0)
                throw new IOException($"Unexpected EOF while reading body ({offset}/{body.Length}) for {method} {path}.");
            offset += n;
        }

        return (statusLine, headers, body);
    }

    // 9b) Single TCP connection reuses keep-alive across HEAD, /icon, /catalog, /json, 404, 416, and GET 200/206.
    [Fact]
    public async Task RangeFileServer_KeepAlive_SingleTcpConnection_ReusesAcrossHeadIconCatalogManifestErrorsAndRangeGets()
    {
        var payload = BuildPattern(4096);
        var icon = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        const string manifest = "{\"originalFileSize\":4096,\"pieces\":[]}";
        var requested = new List<string>();
        int port = AllocFreeLoopbackPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CatalogProvider = () => new[]
            {
                new CatalogEntry { Id = "g1", Title = "Game One", TitleId = "CUSA00001", Size = payload.Length, HasIcon = true }
            }
        };
        srv.RegisterSource("g1", new MemoryRangeSource(payload));
        srv.RegisterIcon("g1", icon);
        srv.RegisterManifest("g1", manifest);
        srv.FileRequested += id => { lock (requested) requested.Add(id); };
        srv.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cl = new TcpClient();
        await cl.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        using var ns = cl.GetStream();

        var r1 = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r1.StatusLine);
        Assert.Equal("keep-alive", r1.Headers["Connection"]);
        Assert.Equal("4096", r1.Headers["Content-Length"]);
        Assert.Equal("bytes", r1.Headers["Accept-Ranges"]);
        Assert.Empty(requested);

        var r2 = await SendKeepAliveRequestAsync(ns, "GET", "/icon/g1", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r2.StatusLine);
        Assert.Equal("keep-alive", r2.Headers["Connection"]);
        Assert.Equal(icon, r2.Body);
        Assert.Empty(requested);

        var r3 = await SendKeepAliveRequestAsync(ns, "HEAD", "/icon/g1", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r3.StatusLine);
        Assert.Equal("keep-alive", r3.Headers["Connection"]);
        Assert.Equal("8", r3.Headers["Content-Length"]);
        Assert.Empty(requested);

        var r4 = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Range: bytes=100-199\r\nConnection: keep-alive\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 206 Partial Content", r4.StatusLine);
        Assert.Equal("keep-alive", r4.Headers["Connection"]);
        Assert.Equal("100", r4.Headers["Content-Length"]);
        Assert.Equal("bytes 100-199/4096", r4.Headers["Content-Range"]);
        Assert.Empty(requested);

        var r5 = await SendKeepAliveRequestAsync(ns, "GET", "/catalog", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r5.StatusLine);
        Assert.Equal("keep-alive", r5.Headers["Connection"]);
        Assert.Contains("\"g1\"", Encoding.UTF8.GetString(r5.Body));
        Assert.Empty(requested);

        var r6 = await SendKeepAliveRequestAsync(ns, "GET", "/json/g1.json", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r6.StatusLine);
        Assert.Equal("keep-alive", r6.Headers["Connection"]);
        Assert.Equal(manifest, Encoding.UTF8.GetString(r6.Body));
        Assert.Empty(requested);

        var r7 = await SendKeepAliveRequestAsync(ns, "HEAD", "/icon/missing", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 404 Not Found", r7.StatusLine);
        Assert.Equal("keep-alive", r7.Headers["Connection"]);
        Assert.Empty(requested);

        var r8 = await SendKeepAliveRequestAsync(ns, "GET", "/nope", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 404 Not Found", r8.StatusLine);
        Assert.Equal("keep-alive", r8.Headers["Connection"]);
        Assert.Equal("not found", Encoding.ASCII.GetString(r8.Body));
        Assert.Empty(requested);

        var r9 = await SendKeepAliveRequestAsync(ns, "GET", "/pkg/g1.pkg", "Range: bytes=99999-100000\r\nConnection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 416 Range Not Satisfiable", r9.StatusLine);
        Assert.Equal("keep-alive", r9.Headers["Connection"]);
        Assert.Equal("0", r9.Headers["Content-Length"]);
        Assert.Empty(requested);

        var r10 = await SendKeepAliveRequestAsync(ns, "GET", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r10.StatusLine);
        Assert.Equal("keep-alive", r10.Headers["Connection"]);
        Assert.Equal(payload, r10.Body);
        Assert.Equal(new[] { "g1" }, requested);

        var r11 = await SendKeepAliveRequestAsync(ns, "GET", "/pkg/g1.pkg", "Range: bytes=512-1535\r\nConnection: keep-alive\r\n", expectBody: true, cts.Token);
        Assert.Equal("HTTP/1.1 206 Partial Content", r11.StatusLine);
        Assert.Equal("keep-alive", r11.Headers["Connection"]);
        Assert.Equal("bytes 512-1535/4096", r11.Headers["Content-Range"]);
        Assert.Equal(payload.AsSpan(512, 1024).ToArray(), r11.Body);
        Assert.Equal(new[] { "g1", "g1" }, requested);

        // 5 rapid repeat cycles of HEAD -> icon -> HEAD -> GET 206 on the exact same TCP socket.
        var first256 = payload.AsSpan(0, 256).ToArray();
        for (int i = 0; i < 5; i++)
        {
            var h1 = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
            Assert.Equal("HTTP/1.1 200 OK", h1.StatusLine);
            Assert.Equal("keep-alive", h1.Headers["Connection"]);

            var ic = await SendKeepAliveRequestAsync(ns, "GET", "/icon/g1", "Connection: keep-alive\r\n", expectBody: true, cts.Token);
            Assert.Equal("HTTP/1.1 200 OK", ic.StatusLine);
            Assert.Equal("keep-alive", ic.Headers["Connection"]);
            Assert.Equal(icon, ic.Body);

            var h2 = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
            Assert.Equal("HTTP/1.1 200 OK", h2.StatusLine);
            Assert.Equal("keep-alive", h2.Headers["Connection"]);

            var g = await SendKeepAliveRequestAsync(ns, "GET", "/pkg/g1.pkg", "Range: bytes=0-255\r\nConnection: keep-alive\r\n", expectBody: true, cts.Token);
            Assert.Equal("HTTP/1.1 206 Partial Content", g.StatusLine);
            Assert.Equal("keep-alive", g.Headers["Connection"]);
            Assert.Equal(first256, g.Body);
        }
        Assert.Equal(7, requested.Count);

        var finalClose = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: close\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", finalClose.StatusLine);
        Assert.Equal("close", finalClose.Headers["Connection"]);
        Assert.Equal(0, await ns.ReadAsync(new byte[1], cts.Token));
    }

    // 9c) HttpClient rapid reuse across 250 requests (crossing the 200-reuse limit) + explicit Connection: close at limit.
    [Fact]
    public async Task RangeFileServer_KeepAlive_HttpClientRapidReuse_AndMaxReuseLimitSendsConnectionClose()
    {
        var payload = BuildPattern(4096);
        var slice = payload.AsSpan(256, 1024).ToArray();
        var icon = new byte[] { 0x89, 0x50, 0x4E, 0x47, 5, 6, 7, 8 };
        var requested = new List<string>();
        int port = AllocFreeLoopbackPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("g1", new MemoryRangeSource(payload));
        srv.RegisterIcon("g1", icon);
        srv.FileRequested += id => { lock (requested) requested.Add(id); };
        srv.Start();

        // Part A: SocketsHttpHandler with a single pooled connection running 50 cycles (250 total requests).
        using (var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 })
        using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) })
        {
            string iconUrl = srv.IconUrlFor("127.0.0.1", "g1");
            string pkgUrl = srv.UrlForPkg("127.0.0.1", "g1");
            string nopeUrl = $"http://127.0.0.1:{port}/nope";

            for (int i = 0; i < 50; i++)
            {
                using (var iconResp = await client.GetAsync(iconUrl))
                {
                    Assert.Equal(HttpStatusCode.OK, iconResp.StatusCode);
                    Assert.Equal(icon, await iconResp.Content.ReadAsByteArrayAsync());
                }
                using (var headResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, pkgUrl)))
                {
                    Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
                    Assert.Equal(payload.Length, headResp.Content.Headers.ContentLength);
                }
                using (var getResp = await client.GetAsync(pkgUrl))
                {
                    Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                    Assert.Equal(payload, await getResp.Content.ReadAsByteArrayAsync());
                }
                using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, pkgUrl))
                {
                    rangeReq.Headers.Range = new RangeHeaderValue(256, 1279);
                    using var rangeResp = await client.SendAsync(rangeReq);
                    Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
                    Assert.Equal(slice, await rangeResp.Content.ReadAsByteArrayAsync());
                }
                using (var nopeResp = await client.GetAsync(nopeUrl))
                {
                    Assert.Equal(HttpStatusCode.NotFound, nopeResp.StatusCode);
                    Assert.Equal("not found", await nopeResp.Content.ReadAsStringAsync());
                }
            }
        }
        Assert.Equal(100, requested.Count);

        // Part B: 201 sequential HEAD requests on one raw socket; 1..200 get keep-alive, 201 gets close + clean EOF.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cl = new TcpClient();
        await cl.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        using var ns = cl.GetStream();
        for (int i = 1; i <= 200; i++)
        {
            var r = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
            Assert.Equal("HTTP/1.1 200 OK", r.StatusLine);
            Assert.Equal("keep-alive", r.Headers["Connection"]);
        }
        var r201 = await SendKeepAliveRequestAsync(ns, "HEAD", "/pkg/g1.pkg", "Connection: keep-alive\r\n", expectBody: false, cts.Token);
        Assert.Equal("HTTP/1.1 200 OK", r201.StatusLine);
        Assert.Equal("close", r201.Headers["Connection"]);
        Assert.Equal(0, await ns.ReadAsync(new byte[1], cts.Token));
    }

    // 10) 0-byte suffix range returns 416 Range Not Satisfiable.
    [Fact]
    public async Task RangeFileServer_ZeroByteFile_SuffixRangeReturns416()
    {
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("empty", new MemoryRangeSource(Array.Empty<byte>()));
        srv.Start();

        using var req = new HttpRequestMessage(HttpMethod.Get, srv.UrlForPkg("127.0.0.1", "empty"));
        req.Headers.Add("Range", "bytes=-500");
        using var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, resp.StatusCode);
    }

    // 11) IsTransferComplete interval coverage, bounded CNT padding slack, and ResumeRow preservation.
    [Fact]
    public async Task RangeFileServer_IsTransferComplete_IntervalCoverage_PaddingSlack_AndResumePreservation()
    {
        const int size = 100_000;
        var data = BuildPattern(size);
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("cov", new MemoryRangeSource(data));
        srv.Start();
        string url = srv.UrlForPkg("127.0.0.1", "cov");

        async Task FetchRange(long s, long e)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(s, e);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            _ = await resp.Content.ReadAsByteArrayAsync();
            for (int i = 0; i < 40 && srv.ActiveRequestsFor("cov") != 0; i++)
                await Task.Delay(10);
        }

        // Duplicate header + tail with big middle gap: ServedFor >= size && MaxEnd == size-1, MUST be false!
        await FetchRange(0, 49_999);
        await FetchRange(0, 49_999);
        await FetchRange(90_000, size - 1);
        Assert.True(srv.ServedFor("cov") >= size);
        Assert.Equal(size - 1, srv.MaxEndOffsetServed("cov"));
        Assert.False(srv.IsTransferComplete("cov", size));

        // Reset with preserveCoverage == true keeps previously fetched intervals intact across ResumeRow.
        srv.ResetServed("cov", preserveCoverage: true);
        Assert.Equal(0, srv.ServedFor("cov"));
        Assert.Equal(60_000, srv.UniqueBytesServedFor("cov"));
        Assert.False(srv.IsTransferComplete("cov", size));

        // Fill middle leaving a small 512-byte CNT alignment padding gap -> MUST be accepted as complete.
        await FetchRange(50_512, 89_999);
        Assert.True(srv.IsTransferComplete("cov", size));

        // Full ResetServed wipes intervals cleanly.
        srv.ResetServed("cov");
        Assert.Equal(0, srv.UniqueBytesServedFor("cov"));
        Assert.False(srv.IsTransferComplete("cov", size));
    }

    // 12) GoldHEN 4 GiB max piece sizing up to 32-piece clamp (covers up to 128 GiB).
    [Fact]
    public void Ps4Installer_SplitCount_Enforces4GiBMaxPieceUpTo32()
    {
        const long MiB = 1L << 20;
        const long GiB = 1L << 30;
        Assert.Equal(1, Ps4Installer.SplitCount(0));
        Assert.Equal(1, Ps4Installer.SplitCount(100 * MiB));
        Assert.Equal(2, Ps4Installer.SplitCount(256 * MiB));
        Assert.Equal(4, Ps4Installer.SplitCount(1 * GiB));
        Assert.Equal(4, Ps4Installer.SplitCount(16 * GiB));
        Assert.Equal(5, Ps4Installer.SplitCount(17 * GiB));
        Assert.Equal(13, Ps4Installer.SplitCount(50 * GiB));
        Assert.Equal(16, Ps4Installer.SplitCount(64 * GiB));
        Assert.Equal(25, Ps4Installer.SplitCount(100 * GiB));
        Assert.Equal(32, Ps4Installer.SplitCount(128 * GiB));
        Assert.Equal(32, Ps4Installer.SplitCount(160 * GiB));

        string manifest = Ps4Installer.BuildManifest(i => $"http://127.0.0.1/pkg/p{i}", 100 * GiB, 25, "AABB");
        using var doc = System.Text.Json.JsonDocument.Parse(manifest);
        Assert.Equal(25, doc.RootElement.GetProperty("numberOfSplitFiles").GetInt32());
        Assert.Equal(25, doc.RootElement.GetProperty("pieces").GetArrayLength());

        string clamped = Ps4Installer.BuildManifest(i => $"http://127.0.0.1/pkg/p{i}", 160 * GiB, 40, "AABB");
        using var doc2 = System.Text.Json.JsonDocument.Parse(clamped);
        Assert.Equal(32, doc2.RootElement.GetProperty("numberOfSplitFiles").GetInt32());

        using var srv = new RangeFileServer(new Dictionary<string, string>(), AllocPort());
        srv.RegisterPieces("split32", new MemoryRangeSource(new byte[1024]), 40);
        Assert.True(srv.TryGetSource(RangeFileServer.PieceId("split32", 31), out _));
        Assert.False(srv.TryGetSource(RangeFileServer.PieceId("split32", 32), out _));
    }

    // 13) Store-encrypted (>128 KiB) wrong password returns WrongPassword + mixed Store ZIP fast path.
    [Theory]
    [InlineData("store_encrypted_big.rar")]
    [InlineData("store_encrypted_big.7z")]
    [InlineData("store_encrypted_big_zipcrypto.zip")]
    public void ArchiveReader_StoreEncryptedBig_WrongPasswordReturnsWrongPassword(string fixture)
    {
        string path = FixturePath(fixture);
        Assert.True(File.Exists(path), $"Missing fixture: {path}");

        var noPwd = GameReader.ReadArchive(path);
        Assert.Equal(ArchiveStatus.PasswordRequired, noPwd.Status);

        var wrong = GameReader.ReadArchive(path, password: "definitely-wrong-password");
        Assert.Equal(ArchiveStatus.WrongPassword, wrong.Status);

        var ok = GameReader.ReadArchive(path, password: "secret123");
        Assert.Equal(ArchiveStatus.Ok, ok.Status);
        Assert.Single(ok.Entries);
        Assert.Equal("CUSA92001", ok.Entries[0].PkgInfo!.TitleId);
    }

    [Fact]
    public void ArchiveSourceFactory_PasswordProvided_UnencryptedStoreZipStillUsesStoreDirect_AndCp437Filename()
    {
        var payload = BuildPattern(4096);
        // Build a Store ZIP with non-UTF-8 CP437 byte 0x82 ('é') in filename and UTF-8 flag bit cleared.
        byte[] nameBytes = new byte[] { (byte)'g', (byte)'a', (byte)'m', 0x82, (byte)'.', (byte)'p', (byte)'k', (byte)'g' };
        string expectedKey = "gam\u00E9.pkg";
        uint crc = ComputeCrc32(payload);

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(0x04034B50u);
            bw.Write((ushort)20);
            bw.Write((ushort)0); // flags (no UTF-8 bit)
            bw.Write((ushort)0); // Store
            bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(crc);
            bw.Write((uint)payload.Length);
            bw.Write((uint)payload.Length);
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0);
            bw.Write(nameBytes);
            bw.Write(payload);

            long cdOff = ms.Position;
            bw.Write(0x02014B50u);
            bw.Write((ushort)20); bw.Write((ushort)20);
            bw.Write((ushort)0); // flags
            bw.Write((ushort)0); // Store
            bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(crc);
            bw.Write((uint)payload.Length);
            bw.Write((uint)payload.Length);
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write(0u); // local offset
            bw.Write(nameBytes);
            long cdSize = ms.Position - cdOff;

            bw.Write(0x06054B50u);
            bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write((ushort)1); bw.Write((ushort)1);
            bw.Write((uint)cdSize);
            bw.Write((uint)cdOff);
            bw.Write((ushort)0);
        }

        string zipPath = Path.Combine(_dir, "cp437_store.zip");
        File.WriteAllBytes(zipPath, ms.ToArray());

        Assert.True(StoreZipOffsetResolver.TryResolveStoreEntry(zipPath, expectedKey, out var loc));
        Assert.Equal(payload.Length, loc.UncompressedSize);

        var entry = new ArchiveEntryRef(zipPath, expectedKey, ArchiveKind.Zip, new[] { zipPath });
        using var lease = ArchiveSourceFactory.Create(entry, payload.Length, new AppSettings(), password: "some-archive-password");
        Assert.Equal(ArchiveServeMode.StoreDirect, lease.Mode);
    }

    // 14) 12 GiB sparse in-memory ZIP64 stream test (LFH > 4 GiB, 0xFFFFFFFF/0xFFFF sentinels, non-zero diskStart64 rejected).
    [Fact]
    public void StoreZipOffsetResolver_Sparse12GiBZip64_ResolvesAndRejectsNonZeroDiskStart64()
    {
        const long totalLen = 12L * 1024 * 1024 * 1024;
        const long lfhOff = 5L * 1024 * 1024 * 1024; // > 4 GiB
        const long cdOff = totalLen - 1024;
        byte[] name = Encoding.UTF8.GetBytes("huge.pkg");
        const ulong entrySize = 1024;

        byte[] BuildZip64Cd(uint diskStart64Value)
        {
            var extra = new byte[4 + 8 + 8 + 8 + 4];
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(0, 2), 0x0001);
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2, 2), 28);
            BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(4, 8), entrySize);
            BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(12, 8), entrySize);
            BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(20, 8), (ulong)lfhOff);
            BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(28, 4), diskStart64Value);

            var cd = new byte[46 + name.Length + extra.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(0, 4), 0x02014B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(4, 2), 45);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(6, 2), 45);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(8, 2), 0x0800); // UTF-8
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(10, 2), 0); // Store
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(20, 4), 0xFFFFFFFFu); // sentinel
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(24, 4), 0xFFFFFFFFu); // sentinel
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(28, 2), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(30, 2), (ushort)extra.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(34, 2), 0xFFFF); // sentinel diskStart
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(42, 4), 0xFFFFFFFFu); // sentinel localOff
            name.CopyTo(cd.AsSpan(46));
            extra.CopyTo(cd.AsSpan(46 + name.Length));
            return cd;
        }

        var lfh = new byte[30 + name.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(0, 4), 0x04034B50u);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(4, 2), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(6, 2), 0x0800);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(8, 2), 0); // Store
        BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(26, 2), (ushort)name.Length);
        name.CopyTo(lfh.AsSpan(30));

        byte[] BuildTrailer(int cdLen)
        {
            long eocd64Off = cdOff + cdLen;
            long loc64Off = eocd64Off + 56;
            var trailer = new byte[56 + 20 + 22];

            // ZIP64 EOCD
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(0, 4), 0x06064B50u);
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(4, 8), 44);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(12, 2), 45);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(14, 2), 45);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(16, 4), 0); // disk 0
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(20, 4), 0); // cd disk 0
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(24, 8), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(32, 8), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(40, 8), (ulong)cdLen);
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(48, 8), (ulong)cdOff);

            // ZIP64 Locator
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(56, 4), 0x07064B50u);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(60, 4), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(trailer.AsSpan(64, 8), (ulong)eocd64Off);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(72, 4), 1);

            // Standard EOCD with sentinels (must sit right at stream.Length - 22)
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(76, 4), 0x06054B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(80, 2), 0xFFFF);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(82, 2), 0xFFFF);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(84, 2), 0xFFFF);
            BinaryPrimitives.WriteUInt16LittleEndian(trailer.AsSpan(86, 2), 0xFFFF);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(88, 4), 0xFFFFFFFFu);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(92, 4), 0xFFFFFFFFu);
            Assert.Equal(totalLen, loc64Off + 20 + 22 + (totalLen - (loc64Off + 20 + 22)));
            return trailer;
        }

        // Valid diskStart64 == 0
        byte[] cdOk = BuildZip64Cd(diskStart64Value: 0);
        byte[] trailerOk = BuildTrailer(cdOk.Length);
        using (var sOk = new SparseZip64Stream(cdOff + cdOk.Length + trailerOk.Length, (lfhOff, lfh), (cdOff, cdOk), (cdOff + cdOk.Length, trailerOk)))
        {
            Assert.True(StoreZipOffsetResolver.TryResolveStoreEntry(sOk, "huge.pkg", out var loc));
            Assert.Equal(lfhOff + lfh.Length, loc.DataOffset);
            Assert.Equal((long)entrySize, loc.UncompressedSize);
        }

        // Invalid diskStart64 == 1 MUST be rejected.
        byte[] cdBad = BuildZip64Cd(diskStart64Value: 1);
        byte[] trailerBad = BuildTrailer(cdBad.Length);
        using (var sBad = new SparseZip64Stream(cdOff + cdBad.Length + trailerBad.Length, (lfhOff, lfh), (cdOff, cdBad), (cdOff + cdBad.Length, trailerBad)))
        {
            Assert.False(StoreZipOffsetResolver.TryResolveStoreEntry(sBad, "huge.pkg", out _));
        }
    }

    // 15) Legacy split ZIP (.z01 + .z02 + .zip) & old-style RAR .z00 disambiguation.
    [Fact]
    public async Task ArchiveVolumeResolver_And_ArchiveReader_LegacySplitZip_ResolvesAndExtractsEndToEnd()
    {
        string splitDir = Path.Combine(_dir, "legacy_zip");
        Directory.CreateDirectory(splitDir);

        byte[] name = Encoding.ASCII.GetBytes("CUSA93001_Split.pkg");
        byte[] payload = BuildPattern(4000);
        payload[0] = 0x7F; payload[1] = (byte)'C'; payload[2] = (byte)'N'; payload[3] = (byte)'T';
        uint crc = ComputeCrc32(payload);

        byte[] lfh;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x04034B50u); bw.Write((ushort)20); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(crc);
            bw.Write((uint)payload.Length); bw.Write((uint)payload.Length);
            bw.Write((ushort)name.Length); bw.Write((ushort)0); bw.Write(name);
            lfh = ms.ToArray();
        }

        byte[] full = BitConverter.GetBytes(0x08074B50u).Concat(lfh).Concat(payload).ToArray();
        byte[] z01 = full[..1500];
        byte[] z02 = full[1500..3000];
        byte[] rem = full[3000..];

        byte[] cd;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x02014B50u); bw.Write((ushort)20); bw.Write((ushort)20); bw.Write((ushort)0);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(crc);
            bw.Write((uint)payload.Length); bw.Write((uint)payload.Length);
            bw.Write((ushort)name.Length); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(0u); bw.Write(4u); bw.Write(name);
            cd = ms.ToArray();
        }
        byte[] eocd;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x06054B50u); bw.Write((ushort)2); bw.Write((ushort)2);
            bw.Write((ushort)1); bw.Write((ushort)1);
            bw.Write((uint)cd.Length); bw.Write((uint)rem.Length); bw.Write((ushort)0);
            eocd = ms.ToArray();
        }

        string z01Path = Path.Combine(splitDir, "bundle.z01");
        string z02Path = Path.Combine(splitDir, "bundle.z02");
        string zipPath = Path.Combine(splitDir, "bundle.zip");
        await File.WriteAllBytesAsync(z01Path, z01);
        await File.WriteAllBytesAsync(z02Path, z02);
        await File.WriteAllBytesAsync(zipPath, rem.Concat(cd).Concat(eocd).ToArray());

        // Resolving from bundle.zip discovers .z01 + .z02 + .zip.
        var res = ArchiveVolumeResolver.ResolveVolumes(zipPath);
        Assert.Equal(ArchiveKind.Zip, res.Kind);
        Assert.True(res.IsMultiVolume);
        Assert.True(res.IsComplete);
        Assert.Equal(3, res.Volumes.Count);

        var inspect = GameReader.ReadArchive(zipPath);
        Assert.Equal(ArchiveStatus.Ok, inspect.Status);
        Assert.Single(inspect.Entries);
        Assert.Equal(payload.Length, inspect.Entries[0].UncompressedSize);

        // Extract end-to-end via StreamingArchiveRangeSource.
        var entry = new ArchiveEntryRef(zipPath, inspect.Entries[0].EntryKey, ArchiveKind.Zip, res.Volumes);
        using var src = new StreamingArchiveRangeSource(entry, payload.Length, prefixCapacityBytes: 1024, ringCapacityBytes: 8192);
        var got = new byte[payload.Length];
        using (var s = src.OpenAt(0))
            await s.ReadExactlyAsync(got);
        Assert.Equal(payload, got);
    }

    [Fact]
    public void ArchiveVolumeResolver_OldStyleRar_Z00Disambiguation()
    {
        string rarDir = Path.Combine(_dir, "old_rar_z");
        Directory.CreateDirectory(rarDir);
        File.WriteAllBytes(Path.Combine(rarDir, "big.rar"), new byte[] { 1 });
        for (char l = 'r'; l <= 'y'; l++)
        {
            for (int n = 0; n < 100; n++)
                File.WriteAllBytes(Path.Combine(rarDir, $"big.{l}{n:00}"), new byte[] { 1 });
        }
        File.WriteAllBytes(Path.Combine(rarDir, "big.z00"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(rarDir, "big.z01"), new byte[] { 1 });

        var fromRar = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(rarDir, "big.rar"));
        Assert.Equal(ArchiveKind.Rar, fromRar.Kind);
        Assert.True(fromRar.IsComplete);
        Assert.Equal(1 + 800 + 2, fromRar.Volumes.Count);

        var fromZ00 = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(rarDir, "big.z00"));
        Assert.Equal(ArchiveKind.Rar, fromZ00.Kind);
        Assert.True(fromZ00.IsComplete);
        Assert.Equal(803, fromZ00.Volumes.Count);
    }

    // 16) POSIX "::" paths preserved & PkgInfo overflow hardening + PS5 Digest.
    [Fact]
    public void ArchivePathHelper_PosixDoubleColonPaths_Preserved()
    {
        string plainPosix = "/mnt/games/PS4::Rips/game.pkg";
        Assert.False(ArchivePathHelper.TryParseVirtualPath(plainPosix, out _, out _));
        Assert.Equal(plainPosix, ArchivePathHelper.GetPhysicalPath(plainPosix));

        string virtualInColonDir = "/mnt/games/PS4::Rips/bundle.zip::sub/game.pkg";
        Assert.True(ArchivePathHelper.TryParseVirtualPath(virtualInColonDir, out var arch, out var key));
        Assert.Equal("/mnt/games/PS4::Rips/bundle.zip", arch);
        Assert.Equal("sub/game.pkg", key);
    }

    [Fact]
    public void PkgReader_OverflowHardening_And_Ps5Digest()
    {
        // 1) PS5 FIH package with real digest at CNT+0xFE0 must populate PkgInfo.Digest.
        const string cid = "UP0001-PPSA94001_00-PS5DIGESTTEST001";
        string json = $"{{\"titleId\":\"PPSA94001\",\"contentId\":\"{cid}\",\"contentVersion\":\"01.000.001\"," +
                      "\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"PS5 Digest\"}}}";
        byte[] jb = Encoding.UTF8.GetBytes(json);
        byte[] cnt = new byte[0x1000];
        cnt[0] = 0x7F; cnt[1] = (byte)'C'; cnt[2] = (byte)'N'; cnt[3] = (byte)'T';
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x10, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x18, 4), 0x5A0);
        Encoding.ASCII.GetBytes(cid).CopyTo(cnt, 0x40);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x5A0, 4), 0x2000);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x5B0, 4), 0x600);
        BinaryPrimitives.WriteUInt32BigEndian(cnt.AsSpan(0x5B4, 4), (uint)jb.Length);
        jb.CopyTo(cnt, 0x600);
        for (int i = 0; i < 32; i++) cnt[0xFE0 + i] = (byte)(0xA0 + i);

        byte[] fih = new byte[0x100 + cnt.Length];
        fih[0] = 0x7F; fih[1] = (byte)'F'; fih[2] = (byte)'I'; fih[3] = (byte)'H';
        fih[6] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(fih.AsSpan(0x58, 8), 0x100);
        cnt.CopyTo(fih, 0x100);

        using (var ms = new MemoryStream(fih))
        {
            var info = PkgReader.Read(ms);
            Assert.NotNull(info);
            Assert.Equal("PS5", info!.Platform);
            Assert.Equal(64, info.Digest.Length);
            Assert.Equal(Convert.ToHexString(cnt.AsSpan(0xFE0, 32)), info.Digest);
        }

        // 2) Crafted LIH with wrap-around inner + emb must fail cleanly returning null.
        byte[] badLih = new byte[0x1000];
        badLih[0] = 0x7F; badLih[1] = (byte)'L'; badLih[2] = (byte)'I'; badLih[3] = (byte)'H';
        badLih[6] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(badLih.AsSpan(0x20, 8), 0x100);
        badLih[0x100] = 0x7F; badLih[0x101] = (byte)'F'; badLih[0x102] = (byte)'I'; badLih[0x103] = (byte)'H';
        BinaryPrimitives.WriteUInt64LittleEndian(badLih.AsSpan(0x158, 8), ulong.MaxValue - 0x50);
        using (var ms = new MemoryStream(badLih))
            Assert.Null(PkgReader.Read(ms));

        // 3) Crafted PS4 SFO with huge string len (signed int overflow candidate) must fail cleanly.
        byte[] sfo = new byte[0x40];
        sfo[1] = (byte)'P'; sfo[2] = (byte)'S'; sfo[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(8, 4), 0x24);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(12, 4), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(16, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(sfo.AsSpan(0x16, 2), 0x0204);
        BinaryPrimitives.WriteInt32LittleEndian(sfo.AsSpan(0x18, 4), int.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(sfo.AsSpan(0x20, 4), 0x10);
        Encoding.ASCII.GetBytes("TITLE\0").CopyTo(sfo, 0x24);

        byte[] badCnt = new byte[0x1000];
        badCnt[0] = 0x7F; badCnt[1] = (byte)'C'; badCnt[2] = (byte)'N'; badCnt[3] = (byte)'T';
        BinaryPrimitives.WriteUInt32BigEndian(badCnt.AsSpan(0x10, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(badCnt.AsSpan(0x18, 4), 0x5A0);
        BinaryPrimitives.WriteUInt32BigEndian(badCnt.AsSpan(0x5A0, 4), 0x1000);
        BinaryPrimitives.WriteUInt32BigEndian(badCnt.AsSpan(0x5B0, 4), 0x600);
        BinaryPrimitives.WriteUInt32BigEndian(badCnt.AsSpan(0x5B4, 4), (uint)sfo.Length);
        sfo.CopyTo(badCnt, 0x600);
        using (var ms = new MemoryStream(badCnt))
            Assert.Null(PkgReader.Read(ms));
    }

    // 17) ArchiveCacheManager: Retire() preserves live leases, PruneUnreferenced concurrency,
    //     failed-slot re-acquire, pending free-space accounting, and active-aware orphan cleanup.
    [Fact]
    public async Task ArchiveCacheManager_Retire_PruneConcurrency_FailedSlotReAcquire_PendingSpace_AndOrphanProtection()
    {
        var data = BuildPattern(128 * 1024);
        string zipPath = CreateZip("cache_hard.zip", CompressionLevel.Optimal, ("a.pkg", data), ("b.pkg", data));
        string cacheDir = Path.Combine(_dir, "cache_hard_dir");
        var entryA = new ArchiveEntryRef(zipPath, "a.pkg", ArchiveKind.Zip, new[] { zipPath });
        var entryB = new ArchiveEntryRef(zipPath, "b.pkg", ArchiveKind.Zip, new[] { zipPath });

        // 1) Retire keeps live lease working, blocks new Acquire, deletes file only after last lease disposes.
        using (var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024))
        {
            string tempPath;
            using (var lease = mgr.Acquire(entryA, data.Length))
            {
                tempPath = lease.TempFilePath;
                mgr.Retire();
                Assert.True(mgr.IsRetired);
                Assert.Throws<ObjectDisposedException>(() => mgr.Acquire(entryB, data.Length));

                // Orphan cleanup must NEVER delete live temp files.
                string stale = Path.Combine(cacheDir, "stale_orphan.pkg.tmp");
                await File.WriteAllBytesAsync(stale, new byte[] { 1, 2, 3 });
                ArchiveCacheManager.CleanupOrphans(cacheDir);
                Assert.False(File.Exists(stale));
                Assert.True(File.Exists(tempPath));

                await lease.EnsureExtractedAsync();
                var got = new byte[data.Length];
                using (var s = lease.Source.OpenAt(0))
                    await s.ReadExactlyAsync(got);
                Assert.Equal(data, got);
            }
            Assert.False(File.Exists(tempPath));
        }

        // 2) Pending bytes of in-progress extraction reduce available space for second acquisition.
        long singleNeed = DiskSpaceHelper.CalculateRequiredBytes(data.Length);
        using (var tightMgr = new ArchiveCacheManager(cacheDir, _ => singleNeed + 1024))
        {
            using var leaseA = tightMgr.Acquire(entryA, data.Length);
            Assert.Throws<InsufficientDiskSpaceException>(() => tightMgr.Acquire(entryB, data.Length));
        }

        // 3) Failed slot is NOT reused when re-acquiring while an old lease still exists.
        var badEntry = new ArchiveEntryRef(zipPath, "does_not_exist.pkg", ArchiveKind.Zip, new[] { zipPath });
        using (var failMgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024))
        {
            using var oldLease = failMgr.Acquire(badEntry, 1024);
            await Assert.ThrowsAsync<IOException>(() => oldLease.EnsureExtractedAsync());

            using var freshLease = failMgr.Acquire(badEntry, 1024);
            Assert.NotEqual(oldLease.TempFilePath, freshLease.TempFilePath);
            Assert.NotSame(oldLease.Source, freshLease.Source);
        }

        // 4) PruneUnreferenced concurrency stress against Acquire/Dispose.
        using (var concMgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024))
        {
            var tasks = new List<Task>();
            for (int i = 0; i < 4; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    for (int j = 0; j < 25; j++)
                    {
                        using var l = concMgr.Acquire(entryA, data.Length);
                        Assert.True(File.Exists(l.TempFilePath));
                    }
                }));
            }
            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 50; j++)
                    concMgr.PruneUnreferenced();
            }));
            await Task.WhenAll(tasks);
        }
    }

    // 18) Transient IOException bounded reopen recovery + read-after-dispose never throws ObjectDisposedException.
    [Fact]
    public async Task StreamingArchiveRangeSource_TransientIoException_BoundedReopenRecovery()
    {
        var data = BuildPattern(384 * 1024);
        string zipPath = CreateZip("transient_io.zip", CompressionLevel.Optimal, ("t.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "t.pkg", ArchiveKind.Zip, new[] { zipPath });

        // Case A: Fails twice then succeeds -> completes with ReopenCount == 2.
        int attemptsA = 0;
        using (var srcA = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 128 * 1024))
        {
            srcA.EntryStreamFilter = s => new TransientFailStream(s, failAt: 100 * 1024, () => Interlocked.Increment(ref attemptsA) <= 2);
            var got = new byte[data.Length];
            using (var rs = srcA.OpenAt(0))
                await rs.ReadExactlyAsync(got);
            Assert.Equal(data, got);
            Assert.Equal(2, srcA.ReopenCount);
        }

        // Case B: Fails forever -> stops after 3 bounded retry reopens and throws IOException.
        using (var srcB = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 128 * 1024))
        {
            srcB.EntryStreamFilter = s => new TransientFailStream(s, failAt: 100 * 1024, () => true);
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                var got = new byte[data.Length];
                using var rs = srcB.OpenAt(0);
                await rs.ReadExactlyAsync(got);
            });
            Assert.Equal(3, srcB.ReopenCount);
        }
    }

    [Fact]
    public async Task ReadAfterDispose_ReturnsZeroNeverObjectDisposedException()
    {
        var data = BuildPattern(128 * 1024);
        string zipPath = CreateZip("post_dispose.zip", CompressionLevel.Optimal, ("d.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "d.pkg", ArchiveKind.Zip, new[] { zipPath });

        // StreamingArchiveRangeSource
        var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 64 * 1024);
        await src.WarmUpPrefixAsync();
        using (var reader = src.OpenAt(0))
        {
            src.Dispose();
            int n = await reader.ReadAsync(new byte[4096]);
            Assert.Equal(0, n);
        }

        // CachedArchiveRangeSource
        string cacheDir = Path.Combine(_dir, "post_dispose_cache");
        var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024);
        var lease = mgr.Acquire(entry, data.Length);
        await lease.EnsureExtractedAsync();
        using (var reader = lease.Source.OpenAt(0))
        {
            mgr.Dispose();
            int n = await reader.ReadAsync(new byte[4096]);
            Assert.Equal(0, n);
        }
    }

    // 19) Batch C — Opus H1: full-ring drop + backward retry inside historyReserve yields ReopenCount == 0.
    [Fact]
    public async Task StreamingArchiveRangeSource_FullRingDrop_BackwardRetryInsideHistoryReserve_ZeroReopens()
    {
        const int prefixCap = 64 * 1024;
        const int ringCap = 512 * 1024; // historyReserve = min(48 MiB, ringCap / 2) = 256 KiB
        const int historyReserve = ringCap / 2;
        var data = BuildPattern(prefixCap + ringCap * 4);
        string zipPath = CreateZip("h1_history.zip", CompressionLevel.Optimal, ("h1.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "h1.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(
            entry, data.Length,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap);

        int p = prefixCap + ringCap + 128 * 1024;
        using (var r1 = src.OpenAt(0))
        {
            byte[] buf = new byte[64 * 1024];
            int total = 0;
            while (total < p)
            {
                int want = Math.Min(buf.Length, p - total);
                await r1.ReadExactlyAsync(buf.AsMemory(0, want));
                total += want;
                await Task.Delay(5);
            }
        }

        // Let background worker fill the ring to backpressure behind P.
        await Task.Delay(150);

        // Even with a concurrent probe ahead of P, the 15s post-unregister pin protects P - historyReserve/2.
        using (var probe = src.OpenAt(p + 64 * 1024))
        {
            byte[] pb = new byte[4096];
            await probe.ReadExactlyAsync(pb);
            Assert.Equal(data.AsSpan(p + 64 * 1024, pb.Length).ToArray(), pb);
            await Task.Delay(100);
        }

        int retryOff = p - historyReserve / 2;
        byte[] retryBuf = new byte[data.Length - retryOff];
        using (var r2 = src.OpenAt(retryOff))
            await r2.ReadExactlyAsync(retryBuf);

        Assert.Equal(data.AsSpan(retryOff).ToArray(), retryBuf);
        Assert.Equal(0, src.ReopenCount);
    }

    // 20) Batch C — Carbon N-C1a: warm prefix, fill ring completely, OpenAt(prefixCap + ringCap + 16 KiB) -> no deadlock.
    [Fact]
    public async Task StreamingArchiveRangeSource_ForwardSeekPastFullRing_CompletesWithoutDeadlock()
    {
        const int prefixCap = 32 * 1024;
        const int ringCap = 64 * 1024;
        var data = BuildPattern(prefixCap + ringCap * 6);
        string zipPath = CreateZip("nc1a.zip", CompressionLevel.Optimal, ("a.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "a.pkg", ArchiveKind.Zip, new[] { zipPath });

        // Tight multi-reader maxForwardSkipBytes proves single-reader forward-skip budget also applies.
        using var src = new StreamingArchiveRangeSource(
            entry, data.Length,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap,
            maxForwardSkipBytes: 8 * 1024,
            singleReaderForwardSkipBytes: 256 * 1024);

        await src.WarmUpPrefixAsync();
        for (int i = 0; i < 40 && src.BytesDecompressed < prefixCap + ringCap; i++)
            await Task.Delay(15);
        await Task.Delay(100);

        int target = prefixCap + ringCap + 16 * 1024;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] tail = new byte[data.Length - target];
        using (var s = src.OpenAt(target))
            await s.ReadExactlyAsync(tail, cts.Token);

        Assert.Equal(data.AsSpan(target).ToArray(), tail);
        Assert.Equal(0, src.ReopenCount);
    }

    // 21) Batch C — Carbon N-C1b: start at prefixCap + 4 KiB, stream > ringCap + 16 KiB, close, continue to EOF -> 0 reopens.
    [Fact]
    public async Task StreamingArchiveRangeSource_PaddingOffsetPastPrefix_ChunkedContinuation_NoDeadlockZeroReopens()
    {
        const int prefixCap = 32 * 1024;
        const int ringCap = 64 * 1024;
        var data = BuildPattern(prefixCap + ringCap * 6);
        string zipPath = CreateZip("nc1b.zip", CompressionLevel.Optimal, ("b.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "b.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(
            entry, data.Length,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap);

        int start = prefixCap + 4 * 1024;
        int firstLen = ringCap + 16 * 1024;
        byte[] part1 = new byte[firstLen];
        using (var r1 = src.OpenAt(start))
            await r1.ReadExactlyAsync(part1);
        Assert.Equal(data.AsSpan(start, firstLen).ToArray(), part1);

        // Let worker refill to backpressure after reader 1 closes.
        await Task.Delay(150);

        int nextOff = start + firstLen;
        byte[] part2 = new byte[data.Length - nextOff];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var r2 = src.OpenAt(nextOff))
            await r2.ReadExactlyAsync(part2, cts.Token);

        Assert.Equal(data.AsSpan(nextOff).ToArray(), part2);
        Assert.Equal(0, src.ReopenCount);
    }

    // 22) Batch C — Carbon N-M1 / Opus M1: single transient IOException with 4 concurrent readers recovers on retry #1.
    private sealed class GatedFailOnceStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _failAt;
        private readonly Func<bool> _shouldFail;
        private readonly ManualResetEventSlim? _gate;
        private long _pos;

        public GatedFailOnceStream(Stream inner, long failAt, Func<bool> shouldFail, ManualResetEventSlim? gate)
        {
            _inner = inner;
            _failAt = failAt;
            _shouldFail = shouldFail;
            _gate = gate;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _failAt && _shouldFail())
            {
                _gate?.Wait(TimeSpan.FromSeconds(5));
                throw new IOException("simulated transient SMB hiccup");
            }
            int got = _inner.Read(buffer, offset, count);
            _pos += got;
            return got;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_SingleTransientIoException_FourConcurrentReaders_RecoversOnFirstRetry()
    {
        const int prefixCap = 32 * 1024;
        const int ringCap = 128 * 1024;
        var data = BuildPattern(384 * 1024);
        string zipPath = CreateZip("nm1_4readers.zip", CompressionLevel.Optimal, ("m1.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "m1.pkg", ArchiveKind.Zip, new[] { zipPath });

        int failCount = 0;
        using var gate = new ManualResetEventSlim(false);
        using var src = new StreamingArchiveRangeSource(
            entry, data.Length,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap);
        src.EntryStreamFilter = s => new GatedFailOnceStream(
            s,
            failAt: prefixCap + 16 * 1024,
            shouldFail: () => Interlocked.Increment(ref failCount) == 1,
            gate: gate);

        await src.WarmUpPrefixAsync();

        // Start 4 concurrent readers parked ahead of the failure point in Branch 6.
        int target = prefixCap + 32 * 1024;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readers = Enumerable.Range(0, 4).Select(_ => src.OpenAt(target)).ToArray();
        try
        {
            var tasks = readers.Select(async r =>
            {
                byte[] buf = new byte[64 * 1024];
                await r.ReadExactlyAsync(buf, cts.Token);
                return buf;
            }).ToArray();

            await Task.Delay(100);
            gate.Set();

            var results = await Task.WhenAll(tasks);
            var expected = data.AsSpan(target, 64 * 1024).ToArray();
            foreach (var got in results)
                Assert.Equal(expected, got);
            Assert.Equal(1, src.ReopenCount);
        }
        finally
        {
            foreach (var r in readers)
                r.Dispose();
        }
    }

    // 23) Batch C — Carbon N-H1 / Opus M3: bounded LazyFileStream handle pool, cancellable solid 7z,
    //     and clean Windows deletion immediately after corrupt multi-volume open failure.
    [Fact]
    public void ArchiveReader_LazyFileStream_BoundedHandles_CancellableSolid7z_AndCleanDeleteOnCorruptOpen()
    {
        // 1) Bounded LRU pool: 24 LazyFileStreams, pool max 8 -> 0 upfront handles, <= 8 ever open.
        string poolDir = Path.Combine(_dir, "lru_pool");
        Directory.CreateDirectory(poolDir);
        var files = new List<string>();
        for (int i = 0; i < 24; i++)
        {
            string p = Path.Combine(poolDir, $"vol_{i:00}.bin");
            File.WriteAllBytes(p, new byte[] { (byte)i, (byte)(i + 1), (byte)(i + 2), (byte)(i + 3) });
            files.Add(p);
        }
        using (var pool = new LazyFileHandlePool(maxOpenHandles: 8))
        {
            var streams = files.Select(f => new LazyFileStream(f, pool)).ToList();
            try
            {
                Assert.All(streams, s => Assert.Equal(4, s.Length));
                Assert.Equal(0, pool.OpenHandleCount);

                byte[] b = new byte[4];
                for (int round = 0; round < 2; round++)
                {
                    for (int i = 0; i < streams.Count; i++)
                    {
                        streams[i].Position = 0;
                        Assert.Equal(4, streams[i].Read(b, 0, 4));
                        Assert.Equal((byte)i, b[0]);
                        Assert.True(pool.OpenHandleCount <= 8);
                    }
                }
                Assert.InRange(pool.MaxObservedOpenHandles, 1, 8);
            }
            finally
            {
                foreach (var s in streams) s.Dispose();
            }
            Assert.Equal(0, pool.OpenHandleCount);
        }

        // 2) Pre-cancelled token aborts solid 7z open/skip immediately with OperationCanceledException.
        string solid7z = FixturePath("solid_multi.7z");
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => GameReader.ReadArchive(solid7z, ct: cts.Token));
        }

        // 3) Mid-read cancellation on LazyFileStream throws OperationCanceledException immediately.
        using (var pool = new LazyFileHandlePool())
        using (var cts = new CancellationTokenSource())
        using (var lfs = new LazyFileStream(files[0], pool, cts.Token))
        {
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => lfs.Read(new byte[4], 0, 4));
        }

        // 4) Corrupt multi-volume RAR & corrupt legacy split ZIP release all handles immediately on Windows.
        string corruptDir = Path.Combine(_dir, "corrupt_vols");
        Directory.CreateDirectory(corruptDir);
        string r1 = Path.Combine(corruptDir, "bad.part1.rar");
        string r2 = Path.Combine(corruptDir, "bad.part2.rar");
        File.WriteAllBytes(r1, Encoding.ASCII.GetBytes("not a valid rar volume 1"));
        File.WriteAllBytes(r2, Encoding.ASCII.GetBytes("not a valid rar volume 2"));
        var rarRes = GameReader.ReadArchive(r1);
        Assert.Equal(ArchiveStatus.CorruptOrUnsupported, rarRes.Status);
        File.Delete(r1);
        File.Delete(r2);
        Assert.False(File.Exists(r1));
        Assert.False(File.Exists(r2));

        string z1 = Path.Combine(corruptDir, "bad.z01");
        string zz = Path.Combine(corruptDir, "bad.zip");
        File.WriteAllBytes(z1, Encoding.ASCII.GetBytes("not a valid zip part 1"));
        File.WriteAllBytes(zz, Encoding.ASCII.GetBytes("not a valid zip central dir"));
        var zipRes = GameReader.ReadArchive(zz);
        Assert.Equal(ArchiveStatus.CorruptOrUnsupported, zipRes.Status);
        File.Delete(z1);
        File.Delete(zz);
        Assert.False(File.Exists(z1));
        Assert.False(File.Exists(zz));
    }

    // 24) Batch C — Carbon N-M2 / Opus L2 & M4: bounded tail slack, short-body send-buffer trim,
    //     and FileRequested suppressed when OpenAt throws 503 backpressure.
    private sealed class BackpressureRangeSource : IRangeSource
    {
        public long Length => 4096;
        public Stream OpenAt(long offset) => throw new StreamingBackpressureException(offset, "busy", retryAfterSeconds: 2);
    }

    [Fact]
    public async Task RangeFileServer_IsTransferComplete_BoundedTailSlack_ShortBodyTrim_AndNoFileRequestedOn503()
    {
        const int size = 200_000;
        var data = BuildPattern(size);
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = 64 * 1024,
            SendBufferSize = 64 * 1024,
        };
        srv.RegisterSource("tail", new MemoryRangeSource(data));
        srv.RegisterSource("shorttail", new ShortEofRangeSource(data, size - 512));
        srv.RegisterSource("bp", new BackpressureRangeSource());
        var requested = new List<string>();
        srv.FileRequested += id => { lock (requested) requested.Add(id); };
        srv.Start();

        async Task FetchRange(string id, long s, long e)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, srv.UrlForPkg("127.0.0.1", id));
            req.Headers.Range = new RangeHeaderValue(s, e);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            _ = await resp.Content.ReadAsByteArrayAsync();
            for (int i = 0; i < 40 && srv.ActiveRequestsFor(id) != 0; i++)
                await Task.Delay(10);
        }

        // maxTailSlack = min(64 KiB, 200_000 / 200) = 1_000 bytes.
        // Oversized tail gap (1_500 bytes) must be rejected.
        await FetchRange("tail", 0, size - 1501);
        Assert.False(srv.IsTransferComplete("tail", size));

        // Bounded trailing CNT padding gap (500 bytes) must be accepted.
        await FetchRange("tail", size - 1500, size - 501);
        Assert.True(srv.IsTransferComplete("tail", size));

        // Short/aborted final body inside tail-slack window MUST NOT falsely complete
        // because !bodyComplete trims committed interval back by SendBufferSize (64 KiB).
        using (var cl = new TcpClient())
        {
            await cl.ConnectAsync("127.0.0.1", port);
            using var ns = cl.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("GET /pkg/shorttail HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(req);
            byte[] buf = new byte[16384];
            while (await ns.ReadAsync(buf) > 0) { }
        }
        for (int i = 0; i < 40 && srv.ActiveRequestsFor("shorttail") != 0; i++)
            await Task.Delay(25);
        Assert.True(srv.ServedFor("shorttail") >= size - 1024);
        Assert.False(srv.IsTransferComplete("shorttail", size));

        // Backpressure 503 must NOT fire FileRequested.
        using (var resp = await _http.GetAsync(srv.UrlForPkg("127.0.0.1", "bp")))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        lock (requested)
            Assert.DoesNotContain("bp", requested);
    }

    // 25) Batch C — Carbon N-M3: failed CachedArchiveRangeSource.OpenAt throws IOException (HTTP 503), not 404.
    [Fact]
    public async Task CachedArchiveRangeSource_FailedExtraction_OpenAtThrowsIOException_MappedToHttp503()
    {
        var data = BuildPattern(64 * 1024);
        string zipPath = CreateZip("nm3_fail.zip", CompressionLevel.Optimal, ("ok.pkg", data));
        string cacheDir = Path.Combine(_dir, "nm3_cache");
        var missingEntry = new ArchiveEntryRef(zipPath, "missing.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024);
        using var lease = mgr.Acquire(missingEntry, 1024);
        await Assert.ThrowsAsync<IOException>(() => lease.EnsureExtractedAsync());
        Assert.NotNull(lease.Source.Error);

        var ex = Assert.Throws<IOException>(() => lease.Source.OpenAt(0));
        Assert.IsNotType<FileNotFoundException>(ex);

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("fail503", lease.Source);
        srv.Start();

        using var resp = await _http.GetAsync(srv.UrlForPkg("127.0.0.1", "fail503"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    // 26) Round 3 A1 + A2 / F-01: multi-piece Revoke -> UnregisterPieces -> Unrevoke -> RegisterPieces
    //     serves .p0 cleanly (200/206), RegisterPieces syncs revoked state, and ResetServed handles coverage.
    [Fact]
    public async Task RangeFileServer_MultiPiece_CancelResend_UnrevokesPieces_AndResetServedCoverage()
    {
        const int size = 64 * 1024;
        const int pieceCount = 4;
        const int pieceSize = size / pieceCount;
        var data = BuildPattern(size);
        var src = new MemoryRangeSource(data);
        string diskPath = Path.Combine(_dir, "mp_cancel_resend.pkg");
        File.WriteAllBytes(diskPath, data);

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.Start();

        const string id = "mp1";
        string p0Url = srv.UrlFor("127.0.0.1", RangeFileServer.PieceId(id, 0));

        // Initial register -> .p0 serves 200.
        srv.RegisterPieces(id, src, pieceCount);
        using (var resp = await _http.GetAsync(p0Url))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(data.AsSpan(0, pieceSize).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }
        Assert.True(srv.ServedFor(id) >= pieceSize);
        Assert.Equal(pieceSize, srv.UniqueBytesServedFor(id));

        // Cancel flow: Revoke (marks parent + .p0..p3) -> UnregisterPieces (clears piece _revoked, keeps stats).
        srv.Revoke(id);
        using (var resp = await _http.GetAsync(p0Url))
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        srv.UnregisterPieces(id);

        // Resume with preserveCoverage: true across UnregisterPieces + RegisterPieces keeps coverage while zeroing Served.
        srv.ResetServed(id, preserveCoverage: true);
        Assert.Equal(0, srv.ServedFor(id));
        srv.Unrevoke(id);
        srv.RegisterPieces(id, src, pieceCount);
        Assert.Equal(pieceSize, srv.UniqueBytesServedFor(id));

        // Re-send flow: fresh 200 and 206 on .p0.
        using (var resp = await _http.GetAsync(p0Url))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(data.AsSpan(0, pieceSize).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }
        using (var req = new HttpRequestMessage(HttpMethod.Get, p0Url))
        {
            req.Headers.Range = new RangeHeaderValue(0, 1023);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            Assert.Equal(data.AsSpan(0, 1024).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }

        // Preserve coverage while pieces remain registered (raw Served zeroes, coverage retained).
        srv.ResetServed(id, preserveCoverage: true);
        Assert.Equal(0, srv.ServedFor(id));
        Assert.Equal(pieceSize, srv.UniqueBytesServedFor(id));

        // Full ResetServed(id, false) while pieces are unregistered MUST wipe piece stats cleanly.
        srv.UnregisterPieces(id);
        srv.ResetServed(id, preserveCoverage: false);
        srv.RegisterPieces(id, src, pieceCount);
        Assert.Equal(0, srv.ServedFor(id));
        Assert.Equal(0, srv.UniqueBytesServedFor(id));
        Assert.Equal(-1, srv.MaxEndOffsetServed(id));
        Assert.False(srv.IsTransferComplete(id, size));

        // Revoke -> RegisterPieces (path overload) syncs piece revoked state until Unrevoke.
        const string pathId = "mp_path";
        string pathP0Url = srv.UrlFor("127.0.0.1", RangeFileServer.PieceId(pathId, 0));
        srv.Revoke(pathId);
        srv.RegisterPieces(pathId, diskPath, pieceCount);
        using (var resp = await _http.GetAsync(pathP0Url))
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        srv.Unrevoke(pathId);
        using (var resp = await _http.GetAsync(pathP0Url))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(data.AsSpan(0, pieceSize).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }
    }

    // 27) Round 3 F-03: Windows NTFS delete-on-close when CancelAndDelete runs while reader handle is open.
    [Fact]
    public async Task ArchiveCacheManager_CancelAndDelete_WithOpenReader_DeletesOnClose()
    {
        var data = BuildPattern(64 * 1024);
        string zipPath = CreateZip("f03_delete_on_close.zip", CompressionLevel.Optimal, ("game.pkg", data));
        string cacheDir = Path.Combine(_dir, "f03_cache");
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024);
        var lease = mgr.Acquire(entry, data.Length);
        string tempPath = lease.TempFilePath;
        await lease.EnsureExtractedAsync();
        Assert.True(File.Exists(tempPath));

        using (var reader = lease.Source.OpenAt(0))
        {
            var head = new byte[4096];
            int firstRead = await reader.ReadAsync(head);
            Assert.True(firstRead > 0);
            Assert.Equal(data.AsSpan(0, firstRead).ToArray(), head.AsSpan(0, firstRead).ToArray());

            // Dispose lease -> CancelAndDelete() while ProgressiveCacheReadStream holds an open handle.
            lease.Dispose();

            // Reading after disposal terminates cleanly with 0 bytes.
            int afterRead = await reader.ReadAsync(head);
            Assert.Equal(0, afterRead);
        }

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.GetFiles(cacheDir, "*.pkg.tmp", SearchOption.TopDirectoryOnly));
    }

    // 28) Round 3 F-04: LazyCatalogArchiveSource inner-lease detach leaves wrapper registered & serving fresh reads.
    [Fact]
    public async Task LazyCatalogArchiveSource_DetachInnerLease_ServesFreshReadsOnSubsequentOpenAt()
    {
        var data = BuildPattern(64 * 1024);
        string zipPath = CreateZip("f04_lazy_detach.zip", CompressionLevel.Optimal, ("game.pkg", data));
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        foreach (bool useTempCache in new[] { false, true })
        {
            string cacheDir = Path.Combine(_dir, useTempCache ? "f04_cache_tmp" : "f04_cache_live");
            using var cacheMgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024);
            var settings = new AppSettings { ExtractArchiveToTemp = useTempCache, TempDir = cacheDir };

            using var lazy = new LazyCatalogArchiveSource(
                entry,
                data.Length,
                password: null,
                settingsProvider: () => settings,
                cacheProvider: _ => cacheMgr);

            Assert.False(lazy.HasInnerLease);

            int port = AllocPort();
            using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
            srv.RegisterSource("cat", lazy);
            srv.Start();

            // First open creates inner lease; detach(force: false) must refuse while stream is active.
            using (var s1 = lazy.OpenAt(0))
            {
                Assert.True(lazy.HasInnerLease);
                Assert.Null(lazy.DetachInnerLease(force: false));
                var b1 = new byte[4096];
                int n1 = await s1.ReadAsync(b1);
                Assert.Equal(4096, n1);
                Assert.Equal(data.AsSpan(0, 4096).ToArray(), b1);
            }

            // Once idle, detach clears only _inner and leaves lazy registered on RangeFileServer.
            var detached = lazy.DetachInnerLease(force: false);
            Assert.NotNull(detached);
            Assert.False(lazy.HasInnerLease);
            detached!.Dispose();
            if (useTempCache)
                Assert.Empty(Directory.GetFiles(cacheDir, "*.pkg.tmp", SearchOption.TopDirectoryOnly));

            // Subsequent OpenAt and HTTP Range request succeed without re-registering.
            using (var s2 = lazy.OpenAt(8192))
            {
                Assert.True(lazy.HasInnerLease);
                var b2 = new byte[4096];
                int total = 0;
                while (total < b2.Length)
                {
                    int got = await s2.ReadAsync(b2.AsMemory(total));
                    if (got == 0) break;
                    total += got;
                }
                Assert.Equal(4096, total);
                Assert.Equal(data.AsSpan(8192, 4096).ToArray(), b2);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, srv.UrlForPkg("127.0.0.1", "cat")))
            {
                req.Headers.Range = new RangeHeaderValue(16384, 32767);
                using var resp = await _http.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                var body = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(data.AsSpan(16384, 16384).ToArray(), body);
            }
        }
    }
}
