using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;
using Xunit;
using Xunit.Abstractions;

namespace LoopDPI.Core.Tests;

public class RangeFileServerTests : IDisposable
{
    private static int _nextPort = 20200;
    internal static int AllocPort() => Interlocked.Increment(ref _nextPort);

    private readonly string _dir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public RangeFileServerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_rfstest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
        _http.Dispose();
    }

    private static readonly string[] UnsafeTitles =
    {
        "Game \"quoted\"",                 // breaks JSON strings when unescaped
        "Back\\slash",                     // breaks JSON escapes
        "Ctrl\x01\x02chars",               // control bytes from pkg SFO data
        "New\r\nLine",                     // was space-substituted, now \uXXXX
        "Tab\tHere",
    };

    [Fact]
    public async Task Catalog_EscapesHostileTitles_StillValidJson()
    {
        string pkg = Path.Combine(_dir, "hostile.pkg");
        await File.WriteAllBytesAsync(pkg, new byte[] { 1, 2, 3, 4 });
        var entries = UnsafeTitles.Select((t, i) => new CatalogEntry
        {
            Id = i.ToString(),
            Title = t,
            TitleId = "PPSA0000" + i,
            Size = 4,
            File = "hostile.pkg",
        }).ToList();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["0"] = pkg }, 19899)
        {
            CatalogProvider = () => entries,
        };
        server.Start();
        try
        {
            string json = await _http.GetStringAsync("http://127.0.0.1:19899/catalog");
            using var doc = JsonDocument.Parse(json); // must parse
            var rows = doc.RootElement.EnumerateArray().ToList();
            Assert.Equal(UnsafeTitles.Length, rows.Count);
            for (int i = 0; i < UnsafeTitles.Length; i++)
                Assert.Equal(UnsafeTitles[i], rows[i].GetProperty("title").GetString());
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task Catalog_UnknownPathAndMethod_Rejected()
    {
        string pkg = Path.Combine(_dir, "a.pkg");
        await File.WriteAllBytesAsync(pkg, new byte[] { 1 });
        using var server = new RangeFileServer(new Dictionary<string, string> { ["0"] = pkg }, 19899);
        server.Start();
        try
        {
            Assert.Equal(404, (int)(await _http.GetAsync("http://127.0.0.1:19899/nope")).StatusCode);
            // /pkg/{unknown-id} must not fall through to the registered file
            Assert.Equal(404, (int)(await _http.GetAsync("http://127.0.0.1:19899/pkg/other")).StatusCode);
            var resp = await _http.GetAsync("http://127.0.0.1:19899/pkg/0");
            Assert.Equal(200, (int)resp.StatusCode);
        }
        finally
        {
            server.Dispose();
        }
    }

    internal static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
                return;
            await Task.Delay(20);
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(NetworkStream ns, CancellationToken ct)
    {
        var buf = new byte[1];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await ns.ReadAsync(buf.AsMemory(0, 1), ct);
            if (n == 0)
                throw new IOException("Unexpected EOF while reading HTTP headers.");
            sb.Append((char)buf[0]);
            if (sb.Length > 16384)
                throw new IOException("HTTP headers exceeded limit.");
        }
        return sb.ToString();
    }

    [Fact]
    public async Task PauseStream_Trickle_Keeps206Open_DeliversExactBytes_AndCompletesOnResume()
    {
        byte[] payload = new byte[256 * 1024];
        new Random(42).NextBytes(payload);
        string pkg = Path.Combine(_dir, "trickle.pkg");
        await File.WriteAllBytesAsync(pkg, payload);

        var logs = new List<string>();
        var logLock = new object();
        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["g1"] = pkg }, port)
        {
            PauseTrickleInterval = TimeSpan.FromMilliseconds(50),
            WriteTimeout = TimeSpan.FromMilliseconds(250),
            RequestLog = line => { lock (logLock) logs.Add(line); },
        };
        server.Start();
        try
        {
            server.PauseStream("g1", StreamPauseMode.Trickle);
            Assert.True(server.IsStreamPaused("g1"));
            Assert.True(server.IsStreamPaused("g1.p0"));
            Assert.True(server.IsStreamPaused("g1.p31"));

            const int rangeStart = 1024;
            int rangeEnd = payload.Length - 1;
            int expectedLen = rangeEnd - rangeStart + 1;

            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/g1.pkg");
            req.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            Assert.Equal(expectedLen, resp.Content.Headers.ContentLength);

            using var stream = await resp.Content.ReadAsStreamAsync();
            var received = new MemoryStream(expectedLen);
            var tmp = new byte[64 * 1024];

            // Receive at least 6 trickled bytes (~300 ms, exceeding WriteTimeout = 250 ms).
            var trickleSw = Stopwatch.StartNew();
            while (received.Length < 6)
            {
                int n = await stream.ReadAsync(tmp.AsMemory(0, tmp.Length));
                Assert.True(n > 0, "Stream closed unexpectedly during Trickle pause.");
                received.Write(tmp, 0, n);
            }
            trickleSw.Stop();

            Assert.True(trickleSw.ElapsedMilliseconds >= 200, $"Trickle finished too quickly: {trickleSw.ElapsedMilliseconds} ms");
            Assert.True(received.Length < 1024, $"Too many bytes sent while paused: {received.Length}");
            Assert.Equal(1, server.ActiveRequestsFor("g1"));

            server.ResumeStream("g1");
            Assert.False(server.IsStreamPaused("g1"));
            Assert.False(server.IsStreamPaused("g1.p0"));

            var resumeSw = Stopwatch.StartNew();
            while (true)
            {
                int n = await stream.ReadAsync(tmp.AsMemory(0, tmp.Length));
                if (n == 0)
                    break;
                received.Write(tmp, 0, n);
            }
            resumeSw.Stop();

            Assert.True(resumeSw.Elapsed < TimeSpan.FromSeconds(5), $"Resume drain took too long: {resumeSw.Elapsed}");
            Assert.Equal(expectedLen, received.Length);
            Assert.Equal(payload.AsSpan(rangeStart, expectedLen).ToArray(), received.ToArray());

            await WaitUntilAsync(() => server.ActiveRequestsFor("g1") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(0, server.ActiveRequestsFor("g1"));

            string joinedLogs;
            lock (logLock) joinedLogs = string.Join("\n", logs);
            Assert.Contains("pause id=g1 mode=Trickle", joinedLogs);
            Assert.Contains("pause-wait@", joinedLogs);
            Assert.Contains("resume id=g1 from=Trickle", joinedLogs);
            Assert.Contains("pause-wake@", joinedLogs);
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task PauseStream_Hold_SuspendsWithZeroBytes_ResumesExactBytes_AndHandlesClientDisconnect()
    {
        byte[] payload = new byte[128 * 1024];
        new Random(99).NextBytes(payload);
        string pkg = Path.Combine(_dir, "hold.pkg");
        await File.WriteAllBytesAsync(pkg, payload);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["g2"] = pkg }, port)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(250),
        };
        server.Start();
        try
        {
            // Part A: Hold suspends with 0 bytes past WriteTimeout, then resumes exact bytes.
            server.PauseStream("g2", StreamPauseMode.Hold);
            const int rangeStart = 4096;
            int rangeEnd = payload.Length - 1;
            int expectedLen = rangeEnd - rangeStart + 1;

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/g2.pkg"))
            {
                req.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(expectedLen, resp.Content.Headers.ContentLength);

                using var stream = await resp.Content.ReadAsStreamAsync();
                var probe = new byte[16];
                var firstRead = stream.ReadAsync(probe, 0, probe.Length);

                await Task.Delay(400);
                Assert.False(firstRead.IsCompleted);
                Assert.Equal(0, server.ServedFor("g2"));
                Assert.Equal(1, server.ActiveRequestsFor("g2"));

                server.ResumeStream("g2");
                var received = new MemoryStream(expectedLen);
                int first = await firstRead;
                Assert.True(first > 0);
                received.Write(probe, 0, first);
                await stream.CopyToAsync(received);

                Assert.Equal(expectedLen, received.Length);
                Assert.Equal(payload.AsSpan(rangeStart, expectedLen).ToArray(), received.ToArray());
            }

            await WaitUntilAsync(() => server.ActiveRequestsFor("g2") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(0, server.ActiveRequestsFor("g2"));

            // Part B: Client disconnect during Hold exits cleanly with ActiveRequestsFor == 0.
            server.PauseStream("g2", StreamPauseMode.Hold);
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var ns = client.GetStream();
                byte[] reqBytes = Encoding.ASCII.GetBytes(
                    $"GET /pkg/g2.pkg HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nRange: bytes=0-65535\r\nConnection: close\r\n\r\n");
                await ns.WriteAsync(reqBytes);

                using var hdrCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                string hdr = await ReadHttpHeadersAsync(ns, hdrCts.Token);
                Assert.StartsWith("HTTP/1.1 206 Partial Content\r\n", hdr);
                Assert.Equal(1, server.ActiveRequestsFor("g2"));
                Assert.False(ns.DataAvailable);
                client.Close();
            }

            await WaitUntilAsync(() => server.ActiveRequestsFor("g2") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(0, server.ActiveRequestsFor("g2"));
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task PauseStream_ServiceUnavailable_Returns503WithRetryAfter5_AbortsInFlight_AndResumes206()
    {
        byte[] payload = new byte[128 * 1024];
        new Random(123).NextBytes(payload);
        string pkg = Path.Combine(_dir, "unavail.pkg");
        await File.WriteAllBytesAsync(pkg, payload);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["g3"] = pkg }, port);
        server.Start();
        try
        {
            // Abort an in-flight Hold request on PauseStream(ServiceUnavailable).
            server.PauseStream("g3", StreamPauseMode.Hold);
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var ns = client.GetStream();
                byte[] reqBytes = Encoding.ASCII.GetBytes(
                    $"GET /pkg/g3.pkg HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nRange: bytes=0-65535\r\nConnection: close\r\n\r\n");
                await ns.WriteAsync(reqBytes);

                using var hdrCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                string hdr = await ReadHttpHeadersAsync(ns, hdrCts.Token);
                Assert.StartsWith("HTTP/1.1 206 Partial Content\r\n", hdr);
                Assert.Equal(1, server.ActiveRequestsFor("g3"));

                server.PauseStream("g3", StreamPauseMode.ServiceUnavailable);

                using var eofCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var buf = new byte[64];
                int n = await ns.ReadAsync(buf, eofCts.Token);
                Assert.Equal(0, n);
            }

            await WaitUntilAsync(() => server.ActiveRequestsFor("g3") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(0, server.ActiveRequestsFor("g3"));
            Assert.True(server.IsStreamPaused("g3.p0"));

            // New request while paused returns 503 with Retry-After: 5 and Content-Length: 0.
            using (var req503 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/g3.pkg"))
            {
                req503.Headers.Range = new RangeHeaderValue(0, 1023);
                using var resp503 = await _http.SendAsync(req503);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp503.StatusCode);
                Assert.True(resp503.Headers.TryGetValues("Retry-After", out var raValues));
                Assert.Equal("5", raValues.Single());
                Assert.Equal(0, resp503.Content.Headers.ContentLength);
                Assert.Empty(await resp503.Content.ReadAsByteArrayAsync());
            }
            Assert.Equal(0, server.ActiveRequestsFor("g3"));

            // Resume restores 206 with exact bytes.
            server.ResumeStream("g3");
            Assert.False(server.IsStreamPaused("g3"));

            using (var req206 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/g3.pkg"))
            {
                req206.Headers.Range = new RangeHeaderValue(512, 4095);
                using var resp206 = await _http.SendAsync(req206);
                Assert.Equal(HttpStatusCode.PartialContent, resp206.StatusCode);
                byte[] body = await resp206.Content.ReadAsByteArrayAsync();
                Assert.Equal(payload.AsSpan(512, 3584).ToArray(), body);
            }
        }
        finally
        {
            server.Dispose();
        }
    }

    private sealed class GatedRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        private readonly int _gateAfterBytes;
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedRangeSource(byte[] data, int gateAfterBytes)
        {
            _data = data;
            _gateAfterBytes = gateAfterBytes;
        }

        public void ReleaseGate() => _gate.TrySetResult(true);

        public long Length => _data.Length;

        public Stream OpenAt(long offset) => new GatedStream(_data, (int)offset, _gateAfterBytes, _gate.Task);

        private sealed class GatedStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _gateAfterBytes;
            private readonly Task _gate;
            private int _pos;

            public GatedStream(byte[] data, int startOffset, int gateAfterBytes, Task gate)
            {
                _data = data;
                _pos = startOffset;
                _gateAfterBytes = gateAfterBytes;
                _gate = gate;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_pos >= _data.Length || buffer.Length == 0)
                    return 0;

                if (_pos < _gateAfterBytes)
                {
                    int take = Math.Min(buffer.Length, _gateAfterBytes - _pos);
                    _data.AsMemory(_pos, take).CopyTo(buffer);
                    _pos += take;
                    return take;
                }

                if (!_gate.IsCompleted)
                    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                int want = Math.Min(buffer.Length, _data.Length - _pos);
                _data.AsMemory(_pos, want).CopyTo(buffer);
                _pos += want;
                return want;
            }
        }
    }

    [Fact]
    public async Task PauseStream_Trickle_MidChunkPause_AndResume_DeliversExactBytes()
    {
        byte[] payload = new byte[512 * 1024];
        new Random(77).NextBytes(payload);
        var source = new GatedRangeSource(payload, gateAfterBytes: 64 * 1024);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = 64 * 1024,
            PauseTrickleInterval = TimeSpan.FromMilliseconds(50),
            WriteTimeout = TimeSpan.FromMilliseconds(250),
        };
        server.RegisterSource("mid", source);
        server.Start();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/mid.pkg");
            req.Headers.Range = new RangeHeaderValue(0, payload.Length - 1);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            Assert.Equal(payload.Length, resp.Content.Headers.ContentLength);

            using var stream = await resp.Content.ReadAsStreamAsync();
            var received = new MemoryStream(payload.Length);
            var buf = new byte[64 * 1024];

            // Read first 64 KiB at normal speed before pausing mid-chunk.
            while (received.Length < 64 * 1024)
            {
                int n = await stream.ReadAsync(buf);
                Assert.True(n > 0);
                received.Write(buf, 0, n);
            }

            server.PauseStream("mid", StreamPauseMode.Trickle);
            Assert.True(server.IsStreamPaused("mid"));
            source.ReleaseGate();

            // Wait past WriteTimeout (250 ms) while trickling.
            await Task.Delay(350);
            Assert.Equal(1, server.ActiveRequestsFor("mid"));

            server.ResumeStream("mid");
            Assert.False(server.IsStreamPaused("mid"));

            while (true)
            {
                int n = await stream.ReadAsync(buf);
                if (n == 0) break;
                received.Write(buf, 0, n);
            }

            Assert.Equal(payload.Length, received.Length);
            Assert.Equal(payload, received.ToArray());
        }
        finally
        {
            source.ReleaseGate();
            server.Dispose();
        }
    }

    [Fact]
    public async Task Revoke_CancelsActiveTrickleAndPieceStreams_AndReturns404ForManifest()
    {
        byte[] payload = new byte[256 * 1024];
        new Random(202).NextBytes(payload);
        string pkg = Path.Combine(_dir, "revoke_test.pkg");
        await File.WriteAllBytesAsync(pkg, payload);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["rev"] = pkg }, port)
        {
            PauseTrickleInterval = TimeSpan.FromSeconds(30),
        };
        server.RegisterPieces("rev", pkg, 2);
        server.RegisterManifest("rev", "{\"originalFileSize\":262144}");
        server.Start();
        try
        {
            // Manifest initially returns 200.
            using (var m1 = await _http.GetAsync($"http://127.0.0.1:{port}/json/rev.json"))
                Assert.Equal(HttpStatusCode.OK, m1.StatusCode);

            server.PauseStream("rev", StreamPauseMode.Trickle);
            Assert.True(server.IsStreamPaused("rev"));

            using var c1 = new TcpClient();
            using var c2 = new TcpClient();
            await c1.ConnectAsync(IPAddress.Loopback, port);
            await c2.ConnectAsync(IPAddress.Loopback, port);
            using var ns1 = c1.GetStream();
            using var ns2 = c2.GetStream();

            await ns1.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /pkg/rev.pkg HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nRange: bytes=0-262143\r\nConnection: close\r\n\r\n"));
            await ns2.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /pkg/rev.p0 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nRange: bytes=0-131071\r\nConnection: close\r\n\r\n"));

            using var hdrCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            string h1 = await ReadHttpHeadersAsync(ns1, hdrCts.Token);
            string h2 = await ReadHttpHeadersAsync(ns2, hdrCts.Token);
            Assert.StartsWith("HTTP/1.1 206 Partial Content\r\n", h1);
            Assert.StartsWith("HTTP/1.1 206 Partial Content\r\n", h2);
            await WaitUntilAsync(() => server.ActiveRequestsFor("rev") == 2, TimeSpan.FromSeconds(2));
            Assert.Equal(2, server.ActiveRequestsFor("rev"));

            var sw = Stopwatch.StartNew();
            server.Revoke("rev");
            Assert.False(server.IsStreamPaused("rev"));
            Assert.False(server.IsStreamPaused("rev.p0"));

            // Both sockets must exit immediately (far faster than 30s PauseTrickleInterval).
            await WaitUntilAsync(() => server.ActiveRequestsFor("rev") == 0, TimeSpan.FromSeconds(2));
            sw.Stop();
            Assert.Equal(0, server.ActiveRequestsFor("rev"));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Revoke took too long: {sw.Elapsed}");

            // Manifest returns 404 while revoked, 200 again after Unrevoke.
            using (var m2 = await _http.GetAsync($"http://127.0.0.1:{port}/json/rev.json"))
                Assert.Equal(HttpStatusCode.NotFound, m2.StatusCode);

            server.Unrevoke("rev");
            using (var m3 = await _http.GetAsync($"http://127.0.0.1:{port}/json/rev.json"))
                Assert.Equal(HttpStatusCode.OK, m3.StatusCode);
        }
        finally
        {
            server.Dispose();
        }
    }

    private sealed class TrackingRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        private int _maxReadRequestSize;

        public TrackingRangeSource(byte[] data) => _data = data;

        public int MaxReadRequestSize => Volatile.Read(ref _maxReadRequestSize);
        public void ResetMaxReadRequestSize() => Volatile.Write(ref _maxReadRequestSize, 0);

        public long Length => _data.Length;

        public Stream OpenAt(long offset) => new TrackingStream(this, (int)offset);

        private void RecordRead(int count)
        {
            while (true)
            {
                int current = Volatile.Read(ref _maxReadRequestSize);
                if (count <= current)
                    return;
                if (Interlocked.CompareExchange(ref _maxReadRequestSize, count, current) == current)
                    return;
            }
        }

        private sealed class TrackingStream : Stream
        {
            private readonly TrackingRangeSource _owner;
            private int _pos;

            public TrackingStream(TrackingRangeSource owner, int pos)
            {
                _owner = owner;
                _pos = pos;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _owner._data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                _owner.RecordRead(count);
                int take = Math.Min(count, _owner._data.Length - _pos);
                if (take <= 0) return 0;
                _owner._data.AsSpan(_pos, take).CopyTo(buffer.AsSpan(offset, take));
                _pos += take;
                return take;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _owner.RecordRead(buffer.Length);
                int take = Math.Min(buffer.Length, _owner._data.Length - _pos);
                if (take <= 0) return ValueTask.FromResult(0);
                _owner._data.AsMemory(_pos, take).CopyTo(buffer);
                _pos += take;
                return ValueTask.FromResult(take);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
    }

    private sealed class StuckReadRangeSource : IRangeSource
    {
        private readonly int _length;
        private readonly TaskCompletionSource<bool> _readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _poisonWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StuckReadRangeSource(int length) => _length = length;

        public Task ReadEntered => _readEntered.Task;
        public Task PoisonWritten => _poisonWritten.Task;
        public void Release() => _releaseRead.TrySetResult(true);

        public long Length => _length;

        public Stream OpenAt(long offset) => new StuckStream(this, (int)offset);

        private sealed class StuckStream : Stream
        {
            private readonly StuckReadRangeSource _owner;
            private int _pos;

            public StuckStream(StuckReadRangeSource owner, int pos)
            {
                _owner = owner;
                _pos = pos;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _owner._length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_pos >= _owner._length || buffer.Length == 0)
                    return 0;

                // Deliberately ignore cancellationToken to simulate an uncancelable in-flight read holding buffer.
                _owner._readEntered.TrySetResult(true);
                await _owner._releaseRead.Task.ConfigureAwait(false);
                buffer.Span.Fill(0xAA);
                _owner._poisonWritten.TrySetResult(true);
                int take = Math.Min(buffer.Length, _owner._length - _pos);
                _pos += take;
                return take;
            }
        }
    }

    private sealed class InterleavingRangeSource : IRangeSource
    {
        private readonly byte[] _data;
        private readonly StuckReadRangeSource _stuck;
        private int _triggered;

        public InterleavingRangeSource(byte[] data, StuckReadRangeSource stuck)
        {
            _data = data;
            _stuck = stuck;
        }

        public long Length => _data.Length;

        public Stream OpenAt(long offset) => new InterleavingStream(this, (int)offset);

        private sealed class InterleavingStream : Stream
        {
            private readonly InterleavingRangeSource _owner;
            private int _pos;

            public InterleavingStream(InterleavingRangeSource owner, int pos)
            {
                _owner = owner;
                _pos = pos;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _owner._data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int want = Math.Min(buffer.Length, _owner._data.Length - _pos);
                if (want <= 0)
                    return 0;

                _owner._data.AsMemory(_pos, want).CopyTo(buffer);
                _pos += want;

                if (Interlocked.Exchange(ref _owner._triggered, 1) == 0)
                {
                    _owner._stuck.Release();
                    await _owner._stuck.PoisonWritten.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }

                return want;
            }
        }
    }

    [Fact]
    public async Task CopyBuffer_NonPowerOfTwoSize_ExactBytes_ForFull200_Partial206_AndTrickleResume()
    {
        const int copyBufSize = 100_000;
        var rentedSample = ArrayPool<byte>.Shared.Rent(copyBufSize);
        try
        {
            Assert.True(rentedSample.Length > copyBufSize, $"Expected oversized bucket for {copyBufSize}, got {rentedSample.Length}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedSample);
        }

        byte[] payload = new byte[350_000];
        new Random(314159).NextBytes(payload);
        var source = new TrackingRangeSource(payload);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = copyBufSize,
            PauseTrickleInterval = TimeSpan.FromMilliseconds(40),
            WriteTimeout = TimeSpan.FromMilliseconds(250),
        };
        server.RegisterSource("npot", source);
        server.Start();
        try
        {
            // Full 200 OK GET.
            source.ResetMaxReadRequestSize();
            using (var resp200 = await _http.GetAsync($"http://127.0.0.1:{port}/pkg/npot.pkg"))
            {
                Assert.Equal(HttpStatusCode.OK, resp200.StatusCode);
                Assert.Equal(payload.Length, resp200.Content.Headers.ContentLength);
                byte[] body = await resp200.Content.ReadAsByteArrayAsync();
                Assert.Equal(payload, body);
            }
            await WaitUntilAsync(() => server.ActiveRequestsFor("npot") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(copyBufSize, source.MaxReadRequestSize);

            // Multi-chunk 206 Range GET (12345..262344 = 250,000 bytes).
            source.ResetMaxReadRequestSize();
            using (var reqMulti = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/npot.pkg"))
            {
                reqMulti.Headers.Range = new RangeHeaderValue(12345, 262344);
                using var respMulti = await _http.SendAsync(reqMulti);
                Assert.Equal(HttpStatusCode.PartialContent, respMulti.StatusCode);
                Assert.Equal(250_000, respMulti.Content.Headers.ContentLength);
                byte[] body = await respMulti.Content.ReadAsByteArrayAsync();
                Assert.Equal(payload.AsSpan(12345, 250_000).ToArray(), body);
            }
            await WaitUntilAsync(() => server.ActiveRequestsFor("npot") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(copyBufSize, source.MaxReadRequestSize);

            // Sub-chunk 206 Range GET (250000..299999 = 50,000 bytes).
            source.ResetMaxReadRequestSize();
            using (var reqSub = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/npot.pkg"))
            {
                reqSub.Headers.Range = new RangeHeaderValue(250_000, 299_999);
                using var respSub = await _http.SendAsync(reqSub);
                Assert.Equal(HttpStatusCode.PartialContent, respSub.StatusCode);
                Assert.Equal(50_000, respSub.Content.Headers.ContentLength);
                byte[] body = await respSub.Content.ReadAsByteArrayAsync();
                Assert.Equal(payload.AsSpan(250_000, 50_000).ToArray(), body);
            }
            await WaitUntilAsync(() => server.ActiveRequestsFor("npot") == 0, TimeSpan.FromSeconds(2));
            Assert.True(source.MaxReadRequestSize <= 50_000, $"Sub-chunk read exceeded remaining length: {source.MaxReadRequestSize}");

            // Trickle-paused 206 Range GET (7777..349999 = 342,223 bytes) and resume.
            source.ResetMaxReadRequestSize();
            server.PauseStream("npot", StreamPauseMode.Trickle);
            const int rangeStart = 7777;
            int expectedLen = payload.Length - rangeStart;
            using (var reqTrickle = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/npot.pkg"))
            {
                reqTrickle.Headers.Range = new RangeHeaderValue(rangeStart, payload.Length - 1);
                using var respTrickle = await _http.SendAsync(reqTrickle, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.PartialContent, respTrickle.StatusCode);
                Assert.Equal(expectedLen, respTrickle.Content.Headers.ContentLength);

                using var stream = await respTrickle.Content.ReadAsStreamAsync();
                var received = new MemoryStream(expectedLen);
                var tmp = new byte[64 * 1024];

                while (received.Length < 4)
                {
                    int n = await stream.ReadAsync(tmp.AsMemory(0, tmp.Length));
                    Assert.True(n > 0, "Stream closed unexpectedly during Trickle pause.");
                    received.Write(tmp, 0, n);
                }

                server.ResumeStream("npot");
                while (true)
                {
                    int n = await stream.ReadAsync(tmp.AsMemory(0, tmp.Length));
                    if (n == 0)
                        break;
                    received.Write(tmp, 0, n);
                }

                Assert.Equal(expectedLen, received.Length);
                Assert.Equal(payload.AsSpan(rangeStart, expectedLen).ToArray(), received.ToArray());
            }
            await WaitUntilAsync(() => server.ActiveRequestsFor("npot") == 0, TimeSpan.FromSeconds(2));
            Assert.Equal(0, server.ActiveRequestsFor("npot"));
            Assert.Equal(copyBufSize, source.MaxReadRequestSize);
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task CopyBuffer_AbandonedInFlightRead_IsNotReturnedToPool_NoCorruptionOnSubsequentRequest()
    {
        const int copyBufSize = 100_000;
        var stuck = new StuckReadRangeSource(copyBufSize);

        byte[] cleanPayload = new byte[copyBufSize];
        var rng = new Random(4242);
        rng.NextBytes(cleanPayload);
        for (int i = 0; i < cleanPayload.Length; i++)
        {
            if (cleanPayload[i] == 0xAA)
                cleanPayload[i] = 0x55;
        }
        var clean = new InterleavingRangeSource(cleanPayload, stuck);

        int port = AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = copyBufSize,
        };
        server.RegisterSource("hung", stuck);
        server.RegisterSource("clean", clean);
        server.Start();

        Task<HttpResponseMessage>? hungTask = null;
        try
        {
            hungTask = _http.GetAsync($"http://127.0.0.1:{port}/pkg/hung.pkg");
            await stuck.ReadEntered.WaitAsync(TimeSpan.FromSeconds(5));

            server.Revoke("hung");
            await WaitUntilAsync(() => server.ActiveRequestsFor("hung") == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(0, server.ActiveRequestsFor("hung"));

            using var cleanResp = await _http.GetAsync($"http://127.0.0.1:{port}/pkg/clean.pkg");
            Assert.Equal(HttpStatusCode.OK, cleanResp.StatusCode);
            byte[] cleanBody = await cleanResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(cleanPayload, cleanBody);
            await stuck.PoisonWritten.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            stuck.Release();
            if (hungTask != null)
            {
                try { using var _ = await hungTask; } catch { }
            }
            server.Dispose();
        }
    }

}

[Collection(ProcessWideMemoryCollection.Name)]
public class RangeFileServerAllocationTests : IDisposable
{
    private readonly string _dir;
    private readonly ITestOutputHelper _output;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public RangeFileServerAllocationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_rfsalloc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
        _http.Dispose();
    }

    private sealed class MemoryRangeSource : IRangeSource
    {
        private readonly byte[] _data;

        public MemoryRangeSource(byte[] data) => _data = data;

        public long Length => _data.Length;

        public Stream OpenAt(long offset) =>
            new MemoryStream(_data, (int)offset, _data.Length - (int)offset, writable: false);
    }

    [Fact]
    public async Task CopyBuffer_1MiB_PooledAcrossSequentialRangeGets_AvoidsPerRequestLohChurn()
    {
        const int copyBufSize = 1024 * 1024;
        const int rangeLen = 1536 * 1024;
        const int requestCount = 32;
        const long maxAllowedAllocated = 16L * 1024 * 1024;

        byte[] payload = new byte[4 * 1024 * 1024];
        new Random(1337).NextBytes(payload);
        var source = new MemoryRangeSource(payload);

        int[] offsets = { 0, 512 * 1024, 1024 * 1024, 1536 * 1024, 2 * 1024 * 1024 };
        var clientBuf = new byte[64 * 1024];

        int port = RangeFileServerTests.AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = copyBufSize,
        };
        server.RegisterSource("pool", source);
        server.Start();
        try
        {
            async Task RunRangeGetAsync(int index)
            {
                int start = offsets[index % offsets.Length];
                int end = start + rangeLen - 1;
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/pool.pkg");
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(rangeLen, resp.Content.Headers.ContentLength);

                using var stream = await resp.Content.ReadAsStreamAsync();
                int totalRead = 0;
                while (true)
                {
                    int n = await stream.ReadAsync(clientBuf.AsMemory(0, clientBuf.Length));
                    if (n == 0)
                        break;
                    Assert.True(
                        clientBuf.AsSpan(0, n).SequenceEqual(payload.AsSpan(start + totalRead, n)),
                        $"Byte mismatch on req={index} offset={start + totalRead}");
                    totalRead += n;
                }
                Assert.Equal(rangeLen, totalRead);
            }

            // Warm up JIT, keep-alive connection, and ArrayPool<byte>.Shared's 1 MiB bucket.
            await RunRangeGetAsync(0);
            await RunRangeGetAsync(1);
            await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("pool") == 0, TimeSpan.FromSeconds(2));

            long minAllocated = long.MaxValue;
            int attemptUsed = 0;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                attemptUsed = attempt;
                long before = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < requestCount; i++)
                    await RunRangeGetAsync(i);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                if (allocated < minAllocated)
                    minAllocated = allocated;

                await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("pool") == 0, TimeSpan.FromSeconds(2));
                if (minAllocated < maxAllowedAllocated)
                    break;
                if (attempt < 3)
                    await Task.Delay(100);
            }

            _output.WriteLine(
                $"CopyBuffer 1 MiB pool test: minAllocated={minAllocated:N0} bytes ({minAllocated / (1024.0 * 1024.0):F2} MiB) over {requestCount} x 1.5 MiB Range GETs (attempt {attemptUsed})");
            Assert.True(
                minAllocated < maxAllowedAllocated,
                $"Expected < {maxAllowedAllocated:N0} bytes allocated across {requestCount} Range GETs, got {minAllocated:N0} bytes.");
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task PlainFile_OpenFileAt_1MiBCopyBuffer_AvoidsPerRequestFileStreamLohChurn_AndSupportsTrickleResume()
    {
        const int copyBufSize = 1024 * 1024;
        const int rangeLen = 1536 * 1024;
        const int requestCount = 32;
        const long maxAllowedAllocated = 16L * 1024 * 1024;

        byte[] payload = new byte[2 * 1024 * 1024];
        new Random(202701).NextBytes(payload);
        string pkgPath = Path.Combine(_dir, "plain_loh_regression.pkg");
        await File.WriteAllBytesAsync(pkgPath, payload);

        int[] offsets = { 0, 128 * 1024, 256 * 1024, 384 * 1024, 512 * 1024 };
        var clientBuf = new byte[64 * 1024];

        int port = RangeFileServerTests.AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string> { ["plain"] = pkgPath }, port)
        {
            CopyBufferSize = copyBufSize,
            PauseTrickleInterval = TimeSpan.FromMilliseconds(40),
            WriteTimeout = TimeSpan.FromMilliseconds(250),
        };
        server.Start();
        try
        {
            async Task RunRangeGetAsync(int index)
            {
                int start = offsets[index % offsets.Length];
                int end = start + rangeLen - 1;
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/plain.pkg");
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(rangeLen, resp.Content.Headers.ContentLength);

                using var stream = await resp.Content.ReadAsStreamAsync();
                int totalRead = 0;
                while (true)
                {
                    int n = await stream.ReadAsync(clientBuf.AsMemory(0, clientBuf.Length));
                    if (n == 0)
                        break;
                    Assert.True(
                        clientBuf.AsSpan(0, n).SequenceEqual(payload.AsSpan(start + totalRead, n)),
                        $"Byte mismatch on req={index} offset={start + totalRead}");
                    totalRead += n;
                }
                Assert.Equal(rangeLen, totalRead);
            }

            await RunRangeGetAsync(0);
            await RunRangeGetAsync(1);
            await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("plain") == 0, TimeSpan.FromSeconds(2));

            long minAllocated = long.MaxValue;
            int attemptUsed = 0;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                attemptUsed = attempt;
                long before = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < requestCount; i++)
                    await RunRangeGetAsync(i);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                if (allocated < minAllocated)
                    minAllocated = allocated;

                await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("plain") == 0, TimeSpan.FromSeconds(2));
                if (minAllocated < maxAllowedAllocated)
                    break;
                if (attempt < 3)
                    await Task.Delay(100);
            }

            _output.WriteLine(
                $"PlainFile OpenFileAt 1 MiB test: minAllocated={minAllocated:N0} bytes ({minAllocated / (1024.0 * 1024.0):F2} MiB) over {requestCount} x 1.5 MiB Range GETs (attempt {attemptUsed})");
            Assert.True(
                minAllocated < maxAllowedAllocated,
                $"Expected < {maxAllowedAllocated:N0} bytes allocated across {requestCount} plain Range GETs, got {minAllocated:N0} bytes.");

            // Verify 1-byte Trickle pause/resume on unbuffered OpenFileAt FileStream at non-zero seek offset.
            server.PauseStream("plain", StreamPauseMode.Trickle);
            const int trickleStart = 4096;
            const int trickleLen = 128 * 1024;
            using var tReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/plain.pkg");
            tReq.Headers.Range = new RangeHeaderValue(trickleStart, trickleStart + trickleLen - 1);
            using var tResp = await _http.SendAsync(tReq, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.PartialContent, tResp.StatusCode);
            Assert.Equal(trickleLen, tResp.Content.Headers.ContentLength);

            using var tStream = await tResp.Content.ReadAsStreamAsync();
            var received = new MemoryStream(trickleLen);
            while (received.Length < 4)
            {
                int n = await tStream.ReadAsync(clientBuf.AsMemory(0, clientBuf.Length));
                Assert.True(n > 0, "Stream closed unexpectedly during Trickle pause.");
                received.Write(clientBuf, 0, n);
            }
            Assert.Equal(1, server.ActiveRequestsFor("plain"));

            server.ResumeStream("plain");
            while (true)
            {
                int n = await tStream.ReadAsync(clientBuf.AsMemory(0, clientBuf.Length));
                if (n == 0)
                    break;
                received.Write(clientBuf, 0, n);
            }
            Assert.Equal(trickleLen, received.Length);
            Assert.Equal(payload.AsSpan(trickleStart, trickleLen).ToArray(), received.ToArray());
            await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("plain") == 0, TimeSpan.FromSeconds(2));
        }
        finally
        {
            server.Dispose();
            try { File.Delete(pkgPath); } catch { }
        }
    }

    [Fact]
    public async Task StoreZipRangeSource_1MiBCopyBuffer_AvoidsPerRequestFileStreamLohChurn()
    {
        const int copyBufSize = 1024 * 1024;
        const int rangeLen = 1536 * 1024;
        const int requestCount = 32;
        const long maxAllowedAllocated = 16L * 1024 * 1024;

        byte[] payload = new byte[2 * 1024 * 1024];
        new Random(202702).NextBytes(payload);
        string zipPath = Path.Combine(_dir, "store_loh_regression.zip");
        using (var zipFs = File.Create(zipPath))
        using (var zip = new ZipArchive(zipFs, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("game.pkg", CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            entryStream.Write(payload, 0, payload.Length);
        }

        Assert.True(StoreZipRangeSource.TryCreate(zipPath, "game.pkg", out var store));
        Assert.NotNull(store);
        Assert.Equal(payload.Length, store!.Length);

        int[] offsets = { 0, 128 * 1024, 256 * 1024, 384 * 1024, 512 * 1024 };
        var clientBuf = new byte[64 * 1024];

        int port = RangeFileServerTests.AllocPort();
        using var server = new RangeFileServer(new Dictionary<string, string>(), port)
        {
            CopyBufferSize = copyBufSize,
        };
        server.RegisterSource("storezip", store!);
        server.Start();
        try
        {
            async Task RunRangeGetAsync(int index)
            {
                int start = offsets[index % offsets.Length];
                int end = start + rangeLen - 1;
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/pkg/storezip.pkg");
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(rangeLen, resp.Content.Headers.ContentLength);

                using var stream = await resp.Content.ReadAsStreamAsync();
                int totalRead = 0;
                while (true)
                {
                    int n = await stream.ReadAsync(clientBuf.AsMemory(0, clientBuf.Length));
                    if (n == 0)
                        break;
                    Assert.True(
                        clientBuf.AsSpan(0, n).SequenceEqual(payload.AsSpan(start + totalRead, n)),
                        $"Byte mismatch on req={index} offset={start + totalRead}");
                    totalRead += n;
                }
                Assert.Equal(rangeLen, totalRead);
            }

            await RunRangeGetAsync(0);
            await RunRangeGetAsync(1);
            await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("storezip") == 0, TimeSpan.FromSeconds(2));

            long minAllocated = long.MaxValue;
            int attemptUsed = 0;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                attemptUsed = attempt;
                long before = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < requestCount; i++)
                    await RunRangeGetAsync(i);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                if (allocated < minAllocated)
                    minAllocated = allocated;

                await RangeFileServerTests.WaitUntilAsync(() => server.ActiveRequestsFor("storezip") == 0, TimeSpan.FromSeconds(2));
                if (minAllocated < maxAllowedAllocated)
                    break;
                if (attempt < 3)
                    await Task.Delay(100);
            }

            _output.WriteLine(
                $"StoreZipRangeSource 1 MiB test: minAllocated={minAllocated:N0} bytes ({minAllocated / (1024.0 * 1024.0):F2} MiB) over {requestCount} x 1.5 MiB Range GETs (attempt {attemptUsed})");
            Assert.True(
                minAllocated < maxAllowedAllocated,
                $"Expected < {maxAllowedAllocated:N0} bytes allocated across {requestCount} Store ZIP Range GETs, got {minAllocated:N0} bytes.");
        }
        finally
        {
            server.Dispose();
            try { File.Delete(zipPath); } catch { }
        }
    }
}
