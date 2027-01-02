using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ReceiverTransferHardeningTests : IDisposable
{
    private readonly string _dir;

    public ReceiverTransferHardeningTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_rth_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed record RecordedRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        byte[] Body);

    private sealed record WriteRecord(string RemotePath, long Offset, int Length);

    private sealed class LoopbackReceiverServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)?>>? _intercept;
        private readonly bool _recordBodies;
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();
        private readonly ConcurrentQueue<WriteRecord> _writes = new();
        private int _disposed;

        public int Port { get; }
        public ConcurrentDictionary<string, MemoryStream> Files { get; } = new(StringComparer.Ordinal);
        public RecordedRequest[] Requests => _requests.ToArray();
        public WriteRecord[] Writes => _writes.ToArray();

        public LoopbackReceiverServer(
            Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)?>>? intercept = null,
            bool recordBodies = true)
        {
            _intercept = intercept;
            _recordBodies = recordBodies;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(32);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { return; }
                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var closeOnStop = _cts.Token.Register(() =>
            {
                try { client.Dispose(); } catch { }
            });
            using (client)
            {
                try
                {
                    NetworkStream ns = client.GetStream();
                    var one = new byte[1];
                    while (!_cts.IsCancellationRequested)
                    {
                        using var headBuf = new MemoryStream();
                        bool eof = false;
                        while (true)
                        {
                            int n = await ns.ReadAsync(one.AsMemory(0, 1), _cts.Token).ConfigureAwait(false);
                            if (n <= 0)
                            {
                                eof = true;
                                break;
                            }
                            headBuf.WriteByte(one[0]);
                            if (headBuf.Length >= 4)
                            {
                                byte[] a = headBuf.GetBuffer();
                                int l = (int)headBuf.Length;
                                if (a[l - 4] == '\r' && a[l - 3] == '\n' && a[l - 2] == '\r' && a[l - 1] == '\n')
                                    break;
                            }
                        }
                        if (eof)
                            return;

                        string headerText = Encoding.ASCII.GetString(headBuf.GetBuffer(), 0, (int)headBuf.Length - 4);
                        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
                        string[] startParts = lines[0].Split(' ');
                        string method = startParts.Length > 0 ? startParts[0] : "";
                        string rawTarget = startParts.Length > 1 ? startParts[1] : "/";

                        int contentLength = 0;
                        bool closeAfter = false;
                        foreach (string line in lines.Skip(1))
                        {
                            int colon = line.IndexOf(':');
                            if (colon <= 0) continue;
                            string name = line[..colon].Trim();
                            string val = line[(colon + 1)..].Trim();
                            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(val, out contentLength);
                            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                                     val.Equals("close", StringComparison.OrdinalIgnoreCase))
                                closeAfter = true;
                        }

                        byte[]? rentedBody = contentLength > 0 ? ArrayPool<byte>.Shared.Rent(contentLength) : null;
                        try
                        {
                            byte[] bodyBuf = rentedBody ?? Array.Empty<byte>();
                            int read = 0;
                            while (read < contentLength)
                            {
                                int n = await ns.ReadAsync(bodyBuf.AsMemory(read, contentLength - read), _cts.Token).ConfigureAwait(false);
                                if (n <= 0) break;
                                read += n;
                            }

                            int qi = rawTarget.IndexOf('?');
                            string path = qi >= 0 ? rawTarget[..qi] : rawTarget;
                            var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            if (qi >= 0)
                            {
                                foreach (var kv in rawTarget[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    int eq = kv.IndexOf('=');
                                    if (eq > 0)
                                        q[Uri.UnescapeDataString(kv[..eq])] = Uri.UnescapeDataString(kv[(eq + 1)..]);
                                }
                            }

                            byte[] reqBody = _recordBodies && read > 0
                                ? bodyBuf.AsSpan(0, read).ToArray()
                                : Array.Empty<byte>();
                            var req = new RecordedRequest(method, path, q, reqBody);
                            _requests.Enqueue(req);

                            int status = 200;
                            string json;
                            if (_intercept != null)
                            {
                                var custom = await _intercept(req, _cts.Token).ConfigureAwait(false);
                                if (custom.HasValue)
                                {
                                    (status, json) = custom.Value;
                                    await WriteResponseAsync(ns, status, json, closeAfter, _cts.Token).ConfigureAwait(false);
                                    if (closeAfter) return;
                                    continue;
                                }
                            }

                            if (path == "/api/files/mkdir")
                            {
                                json = "{\"ok\":true}";
                            }
                            else if (path == "/api/files/stat")
                            {
                                string p = q.GetValueOrDefault("path", "");
                                if (Files.TryGetValue(p, out var ms))
                                {
                                    long len;
                                    lock (ms) len = ms.Length;
                                    json = $"{{\"exists\":true,\"size\":{len}}}";
                                }
                                else
                                {
                                    json = "{\"exists\":false,\"size\":0}";
                                }
                            }
                            else if (method == "POST" && path == "/api/files/write")
                            {
                                string p = q.GetValueOrDefault("path", "");
                                long off = long.TryParse(q.GetValueOrDefault("offset", "0"), out var o) ? o : 0;
                                _writes.Enqueue(new WriteRecord(p, off, read));
                                var ms = Files.GetOrAdd(p, _ => new MemoryStream());
                                lock (ms)
                                {
                                    ms.Position = off;
                                    ms.Write(bodyBuf, 0, read);
                                }
                                json = "{\"ok\":true}";
                            }
                            else if (method == "POST" && path == "/api/files/done")
                            {
                                using var doc = JsonDocument.Parse(bodyBuf.AsMemory(0, read));
                                string p = doc.RootElement.GetProperty("path").GetString() ?? "";
                                long want = doc.RootElement.GetProperty("size").GetInt64();
                                bool ok = false;
                                if (Files.TryGetValue(p, out var ms))
                                {
                                    lock (ms) ok = ms.Length == want;
                                }
                                json = ok
                                    ? $"{{\"ok\":true,\"size\":{want}}}"
                                    : "{\"error\":\"size mismatch\"}";
                                if (!ok) status = 500;
                            }
                            else
                            {
                                status = 404;
                                json = "{\"error\":\"unknown\"}";
                            }

                            await WriteResponseAsync(ns, status, json, closeAfter, _cts.Token).ConfigureAwait(false);
                            if (closeAfter) return;
                        }
                        finally
                        {
                            if (rentedBody != null)
                                ArrayPool<byte>.Shared.Return(rentedBody, clearArray: false);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static async Task WriteResponseAsync(
            NetworkStream ns, int status, string json, bool closeAfter, CancellationToken ct)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            string reason = status switch
            {
                200 => "OK",
                404 => "Not Found",
                500 => "Internal Server Error",
                _ => "Status"
            };
            string conn = closeAfter ? "close" : "keep-alive";
            string head = $"HTTP/1.1 {status} {reason}\r\n" +
                          "Content-Type: application/json\r\n" +
                          $"Content-Length: {payload.Length}\r\n" +
                          $"Connection: {conn}\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            await ns.WriteAsync(payload, ct).ConfigureAwait(false);
            await ns.FlushAsync(ct).ConfigureAwait(false);
        }

        public void SeedFile(string remotePath, byte[] data)
        {
            var ms = new MemoryStream();
            ms.Write(data, 0, data.Length);
            Files[remotePath] = ms;
        }

        public byte[] ReadFileBytes(string remotePath)
        {
            var ms = Files[remotePath];
            lock (ms) return ms.ToArray();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }

    private static int AllocateUnusedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private string CreateTempPayload(string fileName, int size, int seed)
    {
        string path = Path.Combine(_dir, fileName);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static void AssertFileUnlocked(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(fs.CanWrite);
    }

    [Fact]
    public async Task ReceiverClient_ExplicitCancellation_RethrowsAndSkipsFallbackPort()
    {
        var payload = new byte[] { 1, 2, 3, 4 };

        // Pre-canceled token: immediate OperationCanceledException with zero requests on either port.
        using (var primary = new LoopbackReceiverServer())
        using (var fallback = new LoopbackReceiverServer())
        using (var client = new ReceiverClient("127.0.0.1", new[] { primary.Port, fallback.Port }, TimeSpan.FromSeconds(10)))
        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.StatAsync("/data/a.pkg", preCanceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.MkdirAsync("/data/dir", preCanceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WriteChunkAsync("/data/a.pkg", 0, payload, payload.Length, preCanceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DoneAsync("/data/a.pkg", payload.Length, preCanceled.Token));
            Assert.Empty(primary.Requests);
            Assert.Empty(fallback.Requests);
        }

        // In-flight cancellation while primary stalls: rethrows OCE and never touches fallback for all 4 methods.
        Func<string, Func<ReceiverClient, CancellationToken, Task>, Task> verifyInFlight = async (expectedPath, invoke) =>
        {
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var primary = new LoopbackReceiverServer(async (req, ct) =>
            {
                if (req.Path == expectedPath)
                {
                    received.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return null;
            });
            using var fallback = new LoopbackReceiverServer();
            using var client = new ReceiverClient("127.0.0.1", new[] { primary.Port, fallback.Port }, TimeSpan.FromSeconds(15));
            using var cts = new CancellationTokenSource();

            var task = invoke(client, cts.Token);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Empty(fallback.Requests);
        };

        await verifyInFlight("/api/files/stat", (c, ct) => c.StatAsync("/data/a.pkg", ct));
        await verifyInFlight("/api/files/mkdir", (c, ct) => c.MkdirAsync("/data/dir", ct));
        await verifyInFlight("/api/files/write", (c, ct) => c.WriteChunkAsync("/data/a.pkg", 0, payload, payload.Length, ct));
        await verifyInFlight("/api/files/done", (c, ct) => c.DoneAsync("/data/a.pkg", payload.Length, ct));
    }

    [Fact]
    public async Task ReceiverClient_ConnectionRefusedAndTimeout_FailsOverToSecondaryPort()
    {
        // Case A: closed primary port refuses connection -> all 4 methods fail over to secondary.
        int deadPort = AllocateUnusedLoopbackPort();
        using (var secondary = new LoopbackReceiverServer())
        using (var client = new ReceiverClient("127.0.0.1", new[] { deadPort, secondary.Port }, TimeSpan.FromSeconds(10)))
        {
            var mkdir = await client.MkdirAsync("/data/test", CancellationToken.None);
            Assert.True(mkdir.Ok, mkdir.Reply);

            var data = Encoding.UTF8.GetBytes("failover-ok");
            var write = await client.WriteChunkAsync("/data/test/f.pkg", 0, data, data.Length, CancellationToken.None);
            Assert.True(write.Ok, write.Reply);

            var done = await client.DoneAsync("/data/test/f.pkg", data.Length, CancellationToken.None);
            Assert.True(done.Ok, done.Reply);

            var stat = await client.StatAsync("/data/test/f.pkg", CancellationToken.None);
            Assert.True(stat.Ok, stat.Reply);
            Assert.True(stat.Exists);
            Assert.Equal(data.Length, stat.Size);
            Assert.Equal(4, secondary.Requests.Length);
        }

        // Case B: stalled primary hits HttpClient.Timeout (not caller ct) -> fails over to secondary.
        using (var stalledPrimary = new LoopbackReceiverServer(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        }))
        using (var healthySecondary = new LoopbackReceiverServer())
        using (var client = new ReceiverClient(
            "127.0.0.1",
            new[] { stalledPrimary.Port, healthySecondary.Port },
            TimeSpan.FromMilliseconds(250)))
        {
            var stat = await client.StatAsync("/data/test/missing.pkg", CancellationToken.None);
            Assert.True(stat.Ok, stat.Reply);
            Assert.False(stat.Exists);
            Assert.Single(stalledPrimary.Requests);
            Assert.Single(healthySecondary.Requests);
        }
    }

    [Fact]
    public async Task TransferManager_CancelDuringActiveTransfer_ReportsCancelledAndUnlocksFile()
    {
        string localPath = CreateTempPayload("cancel_active.pkg", 256 * 1024, 11);
        var writeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = new LoopbackReceiverServer(async (req, ct) =>
        {
            if (req.Path == "/api/files/write")
            {
                writeArrived.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        });
        using var fallback = new LoopbackReceiverServer();
        using var client = new ReceiverClient("127.0.0.1", new[] { primary.Port, fallback.Port }, TimeSpan.FromSeconds(15));
        using var mgr = new TransferManager(client, 64 * 1024);

        mgr.EnqueueFile(localPath, "/data/homebrew/CANCEL/active.pkg");
        var runTask = mgr.RunAsync();

        await writeArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        mgr.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TransferState.Cancelled, mgr.Items[0].State);
        Assert.Empty(fallback.Requests);
        AssertFileUnlocked(localPath);
    }

    [Fact]
    public async Task TransferManager_CancelOnAttempt3Retry_ReportsCancelledNotFailedAndUnlocksFile()
    {
        string localPath = CreateTempPayload("cancel_attempt3.pkg", 128 * 1024, 22);
        int primaryWriteCalls = 0;
        int fallbackHitsAfterAttempt3 = 0;
        int attempt3Flag = 0;
        var attempt3Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = new LoopbackReceiverServer(async (req, ct) =>
        {
            if (req.Path == "/api/files/write")
            {
                int call = Interlocked.Increment(ref primaryWriteCalls);
                if (call <= 2)
                    return (500, "{\"error\":\"transient primary\"}");
                Volatile.Write(ref attempt3Flag, 1);
                attempt3Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        });
        using var fallback = new LoopbackReceiverServer((req, _) =>
        {
            if (Volatile.Read(ref attempt3Flag) != 0)
                Interlocked.Increment(ref fallbackHitsAfterAttempt3);
            if (req.Path == "/api/files/write")
                return Task.FromResult<(int, string)?>((500, "{\"error\":\"transient fallback\"}"));
            return Task.FromResult<(int, string)?>(null);
        });

        using var client = new ReceiverClient("127.0.0.1", new[] { primary.Port, fallback.Port }, TimeSpan.FromSeconds(15));
        using var mgr = new TransferManager(client, 64 * 1024);

        mgr.EnqueueFile(localPath, "/data/homebrew/CANCEL/attempt3.pkg");
        var runTask = mgr.RunAsync();

        await attempt3Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        mgr.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, Volatile.Read(ref primaryWriteCalls));
        Assert.Equal(TransferState.Cancelled, mgr.Items[0].State);
        Assert.Equal(0, Volatile.Read(ref fallbackHitsAfterAttempt3));
        AssertFileUnlocked(localPath);
    }

    [Fact]
    public async Task TransferManager_CancelDuringMkdir_ReportsCancelledCleanly()
    {
        string localPath = CreateTempPayload("cancel_mkdir.pkg", 64 * 1024, 33);
        var mkdirArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = new LoopbackReceiverServer(async (req, ct) =>
        {
            if (req.Path == "/api/files/mkdir")
            {
                mkdirArrived.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        });
        using var fallback = new LoopbackReceiverServer();
        using var client = new ReceiverClient("127.0.0.1", new[] { primary.Port, fallback.Port }, TimeSpan.FromSeconds(15));
        using var mgr = new TransferManager(client, 64 * 1024);

        mgr.EnqueueFile(localPath, "/data/homebrew/CANCEL/mkdir.pkg");
        var runTask = mgr.RunAsync();

        await mkdirArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        mgr.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TransferState.Cancelled, mgr.Items[0].State);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task TransferManager_Dispose_IsIdempotentSequentiallyAndConcurrently()
    {
        // Sequential triple Dispose()
        var seqClient = new ReceiverClient("127.0.0.1", new[] { 12800 }, TimeSpan.FromSeconds(5));
        var seqMgr = new TransferManager(seqClient, 64 * 1024);
        seqMgr.Dispose();
        seqMgr.Dispose();
        seqMgr.Dispose();

        // Concurrent Dispose() stress test
        for (int round = 0; round < 20; round++)
        {
            var client = new ReceiverClient("127.0.0.1", new[] { 12800 }, TimeSpan.FromSeconds(5));
            var mgr = new TransferManager(client, 64 * 1024);
            using var barrier = new Barrier(8);
            var tasks = Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    mgr.Dispose();
                }))
                .ToArray();
            await Task.WhenAll(tasks);
        }
    }

    [Fact]
    public async Task TransferManager_PooledBufferChunkedTransfer_NonMultiplePayload_ExactIntegrityAndFileUnlock()
    {
        // Subcase A: non-power-of-two chunk size (ArrayPool returns a larger array than requested)
        const int nonPow2Chunk = 100 * 1024;
        const int nonPow2Size = 250 * 1024 + 37;
        string pathA = CreateTempPayload("pool_nonpow2.pkg", nonPow2Size, 44);
        byte[] expectedA = File.ReadAllBytes(pathA);

        using (var server = new LoopbackReceiverServer())
        using (var client = new ReceiverClient("127.0.0.1", new[] { server.Port }, TimeSpan.FromSeconds(15)))
        using (var mgr = new TransferManager(client, nonPow2Chunk))
        {
            const string remoteA = "/data/homebrew/POOL/a.pkg";
            mgr.EnqueueFile(pathA, remoteA);
            await mgr.RunAsync();

            Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
            Assert.Equal(new[] { nonPow2Chunk, nonPow2Chunk, 50 * 1024 + 37 }, server.Writes.Select(w => w.Length).ToArray());
            Assert.Equal(expectedA, server.ReadFileBytes(remoteA));
            AssertFileUnlocked(pathA);
        }

        // Subcase B: default 2 MiB chunk size with non-multiple payload (pre-sized to avoid LOH churn)
        const int twoMiB = 2 * 1024 * 1024;
        const int twoMiBPayloadSize = twoMiB + 13_579;
        string pathB = CreateTempPayload("pool_2mib.pkg", twoMiBPayloadSize, 55);
        byte[] expectedB = File.ReadAllBytes(pathB);

        using (var server = new LoopbackReceiverServer(recordBodies: false))
        {
            const string remoteB = "/data/homebrew/POOL/b.pkg";
            server.Files[remoteB] = new MemoryStream(twoMiBPayloadSize);
            using var client = new ReceiverClient("127.0.0.1", new[] { server.Port }, TimeSpan.FromSeconds(15));
            using var mgr = new TransferManager(client, twoMiB);

            mgr.EnqueueFile(pathB, remoteB);
            await mgr.RunAsync();

            Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
            Assert.Equal(new[] { twoMiB, 13_579 }, server.Writes.Select(w => w.Length).ToArray());
            var msB = server.Files[remoteB];
            lock (msB)
            {
                Assert.Equal(twoMiBPayloadSize, (int)msB.Length);
                Assert.True(expectedB.AsSpan().SequenceEqual(msB.GetBuffer().AsSpan(0, (int)msB.Length)));
            }
            AssertFileUnlocked(pathB);
        }
    }

    [Fact]
    public async Task TransferManager_UnbufferedOpenLocalAt_ResumesFromNonAlignedOffsetWithExactIntegrity()
    {
        const int totalSize = 200_123;
        const int resumeOffset = 77_777;
        string localPath = CreateTempPayload("resume_unbuf.pkg", totalSize, 66);
        byte[] expected = File.ReadAllBytes(localPath);

        using var server = new LoopbackReceiverServer();
        const string remotePath = "/data/homebrew/RESUME/file.pkg";
        server.SeedFile(remotePath, expected[..resumeOffset]);

        using var client = new ReceiverClient("127.0.0.1", new[] { server.Port }, TimeSpan.FromSeconds(15));
        using var mgr = new TransferManager(client, 64 * 1024);

        mgr.EnqueueFile(localPath, remotePath);
        await mgr.RunAsync();

        Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
        Assert.Equal("resumed + done", mgr.Items[0].Message);
        Assert.NotEmpty(server.Writes);
        Assert.Equal(resumeOffset, server.Writes[0].Offset);
        Assert.Equal(expected, server.ReadFileBytes(remotePath));
        AssertFileUnlocked(localPath);
    }
}
