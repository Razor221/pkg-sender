using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ConsoleClientTests
{
    private const string ReceiverApiJson =
        "{\"status\":\"fail\",\"error\":\"Unsupported method: use POST /api/install\"}";

    private const string StatusJson =
        "{\"busy\":true,\"active\":1,\"pull\":true,\"pullName\":\"game.pkg\",\"pullGot\":1234,\"pullWant\":5678,\"pullPaused\":true}";

    private const string VersionJson =
        "{\"build\":\"test\",\"last_install_rc\":-998}";

    private const string PullCancelOkJson =
        "{\"ok\":true,\"cancelled\":true}";

    private sealed record RecordedRequest(string Method, string Path, string ContentType, string Body);

    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)>> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();
        private int _acceptedConnections;
        private bool _disposed;

        public int Port { get; }
        public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);
        public RecordedRequest[] Requests => _requests.ToArray();

        public LoopbackHttpServer(Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)>> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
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
                Interlocked.Increment(ref _acceptedConnections);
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
                        string path = startParts.Length > 1 ? startParts[1] : "/";

                        int contentLength = 0;
                        string contentType = "";
                        bool closeAfter = false;
                        foreach (string line in lines.Skip(1))
                        {
                            int colon = line.IndexOf(':');
                            if (colon <= 0) continue;
                            string name = line[..colon].Trim();
                            string val = line[(colon + 1)..].Trim();
                            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(val, out contentLength);
                            else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                                contentType = val;
                            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                                     val.Equals("close", StringComparison.OrdinalIgnoreCase))
                                closeAfter = true;
                        }

                        var bodyBytes = new byte[contentLength];
                        int got = 0;
                        while (got < contentLength)
                        {
                            int n = await ns.ReadAsync(bodyBytes.AsMemory(got, contentLength - got), _cts.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            got += n;
                        }
                        string body = Encoding.UTF8.GetString(bodyBytes, 0, got);

                        var req = new RecordedRequest(method, path, contentType, body);
                        _requests.Enqueue(req);

                        var (status, respBody) = await _handler(req, _cts.Token).ConfigureAwait(false);
                        byte[] payload = Encoding.UTF8.GetBytes(respBody);
                        string reason = status switch
                        {
                            200 => "OK",
                            400 => "Bad Request",
                            404 => "Not Found",
                            500 => "Internal Server Error",
                            _ => "Status"
                        };
                        string connection = closeAfter ? "close" : "keep-alive";
                        string head = $"HTTP/1.1 {status} {reason}\r\n" +
                                      "Content-Type: application/json\r\n" +
                                      $"Content-Length: {payload.Length}\r\n" +
                                      $"Connection: {connection}\r\n\r\n";
                        await ns.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token).ConfigureAwait(false);
                        await ns.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
                        await ns.FlushAsync(_cts.Token).ConfigureAwait(false);

                        if (closeAfter)
                            return;
                    }
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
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

    private static LoopbackHttpServer CreateHealthyConsoleServer() =>
        new((req, _) => Task.FromResult(req.Path switch
        {
            "/api" => (200, ReceiverApiJson),
            "/api/status" => (200, StatusJson),
            "/api/version" => (200, VersionJson),
            "/api/pull/cancel" when req.Method == "POST" => (200, PullCancelOkJson),
            _ => (404, "{\"status\":\"fail\"}")
        }));

    [Fact]
    public void SharedHttpClient_UsesInfiniteTimeoutAndDefaultPortOrder()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, ConsoleClient.SharedHttp.Timeout);
        Assert.Equal(new[] { 12800, 9090 }, ConsoleClient.DefaultPorts.ToArray());
    }

    [Fact]
    public async Task PollingMethods_RepeatedCalls_ReuseSharedHttpClientAndSucceedCleanly()
    {
        using var server = CreateHealthyConsoleServer();
        int[] ports = { server.Port };
        var timeout = TimeSpan.FromSeconds(3);

        for (int i = 0; i < 8; i++)
        {
            Assert.True(await ConsoleClient.IsOnlineAsync("127.0.0.1", ports, timeout));
            Assert.Equal((true, true), await ConsoleClient.GetStatusAsync("127.0.0.1", ports, timeout));
            Assert.Equal(-998, await ConsoleClient.GetInstallRcAsync("127.0.0.1", ports, timeout));
            Assert.Equal((true, "game.pkg", 1234L, 5678L, true),
                await ConsoleClient.GetPullAsync("127.0.0.1", ports, timeout));
        }

        Assert.Equal(32, server.Requests.Length);
        Assert.InRange(server.AcceptedConnections, 1, 4);
        Assert.Equal(Timeout.InfiniteTimeSpan, ConsoleClient.SharedHttp.Timeout);
    }

    [Fact]
    public async Task PollingMethods_StalledListener_HonorsPerCallTimeoutWithoutHanging()
    {
        using var stalled = new LoopbackHttpServer(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (200, "{}");
        });
        int[] ports = { stalled.Port };
        var timeout = TimeSpan.FromMilliseconds(250);

        var sw = Stopwatch.StartNew();
        bool online = await ConsoleClient.IsOnlineAsync("127.0.0.1", ports, timeout);
        var status = await ConsoleClient.GetStatusAsync("127.0.0.1", ports, timeout);
        int? rc = await ConsoleClient.GetInstallRcAsync("127.0.0.1", ports, timeout);
        var pull = await ConsoleClient.GetPullAsync("127.0.0.1", ports, timeout);
        sw.Stop();

        Assert.False(online);
        Assert.Equal((false, false), status);
        Assert.Null(rc);
        Assert.Equal((false, "", 0L, -1L, false), pull);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"Expected bounded timeout, took {sw.Elapsed}");

        using var healthy = CreateHealthyConsoleServer();
        Assert.True(await ConsoleClient.IsOnlineAsync("127.0.0.1", new[] { healthy.Port }, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task PollingMethods_PrimaryFailsOrTimesOut_FallsBackToSecondaryPort()
    {
        int deadPort = AllocateUnusedLoopbackPort();
        using var secondary = CreateHealthyConsoleServer();
        int[] refusedPorts = { deadPort, secondary.Port };
        var refusedTimeout = TimeSpan.FromSeconds(5);

        Assert.True(await ConsoleClient.IsOnlineAsync("127.0.0.1", refusedPorts, refusedTimeout));
        Assert.Equal((true, true), await ConsoleClient.GetStatusAsync("127.0.0.1", refusedPorts, refusedTimeout));
        Assert.Equal(-998, await ConsoleClient.GetInstallRcAsync("127.0.0.1", refusedPorts, refusedTimeout));
        Assert.Equal((true, "game.pkg", 1234L, 5678L, true),
            await ConsoleClient.GetPullAsync("127.0.0.1", refusedPorts, refusedTimeout));

        using var stalledPrimary = new LoopbackHttpServer(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (200, "{}");
        });
        using var healthySecondary = new LoopbackHttpServer((_, _) =>
            Task.FromResult((200, "{\"busy\":false,\"active\":0}")));

        var status = await ConsoleClient.GetStatusAsync(
            "127.0.0.1",
            new[] { stalledPrimary.Port, healthySecondary.Port },
            TimeSpan.FromMilliseconds(250));

        Assert.Equal((true, false), status);
        Assert.Single(stalledPrimary.Requests);
        Assert.Single(healthySecondary.Requests);
    }

    [Fact]
    public async Task PollingMethods_ExplicitCallerCancellation_DoesNotFallBackToSecondaryPort()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        using var primary = new LoopbackHttpServer(async (_, ct) =>
        {
            received.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (200, "{}");
        });
        using var fallback = new LoopbackHttpServer((_, _) =>
            Task.FromResult((200, "{\"busy\":false}")));

        var task = ConsoleClient.GetStatusAsync(
            "127.0.0.1",
            new[] { primary.Port, fallback.Port },
            TimeSpan.FromSeconds(10),
            cts.Token);

        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task PullCancelAsync_PrimarySucceeds_DoesNotTouchFallbackPort()
    {
        using var primary = CreateHealthyConsoleServer();
        using var fallback = CreateHealthyConsoleServer();

        bool ok = await ConsoleClient.PullCancelAsync(
            "127.0.0.1",
            new[] { primary.Port, fallback.Port },
            TimeSpan.FromSeconds(3));

        Assert.True(ok);
        var req = Assert.Single(primary.Requests);
        Assert.Equal("POST", req.Method);
        Assert.Equal("/api/pull/cancel", req.Path);
        Assert.Equal("{}", req.Body);
        Assert.StartsWith("application/json", req.ContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fallback.Requests);
    }

    [Fact]
    public async Task PullCancelAsync_PrimaryRefusesOrFails_FallsBackToSecondaryPort()
    {
        // Case A: primary refuses TCP
        int deadPort = AllocateUnusedLoopbackPort();
        using var fallbackRefused = CreateHealthyConsoleServer();
        bool okRefused = await ConsoleClient.PullCancelAsync(
            "127.0.0.1",
            new[] { deadPort, fallbackRefused.Port },
            TimeSpan.FromSeconds(5));

        Assert.True(okRefused);
        var reqRefused = Assert.Single(fallbackRefused.Requests);
        Assert.Equal("POST", reqRefused.Method);
        Assert.Equal("/api/pull/cancel", reqRefused.Path);
        Assert.Equal("{}", reqRefused.Body);

        // Case B: primary answers HTTP 500
        using var failingPrimary = new LoopbackHttpServer((_, _) =>
            Task.FromResult((500, "{\"ok\":false}")));
        using var fallback500 = CreateHealthyConsoleServer();
        bool ok500 = await ConsoleClient.PullCancelAsync(
            "127.0.0.1",
            new[] { failingPrimary.Port, fallback500.Port },
            TimeSpan.FromSeconds(3));

        Assert.True(ok500);
        Assert.Single(failingPrimary.Requests);
        Assert.Single(fallback500.Requests);

        // Case C: explicit caller cancellation does not fall back
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        using var stalledPrimary = new LoopbackHttpServer(async (_, ct) =>
        {
            received.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return (200, PullCancelOkJson);
        });
        using var fallbackCancel = CreateHealthyConsoleServer();

        var cancelTask = ConsoleClient.PullCancelAsync(
            "127.0.0.1",
            new[] { stalledPrimary.Port, fallbackCancel.Port },
            TimeSpan.FromSeconds(10),
            cts.Token);

        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
        Assert.Empty(fallbackCancel.Requests);
    }
}
