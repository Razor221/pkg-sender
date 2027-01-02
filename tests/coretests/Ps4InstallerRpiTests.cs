using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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

public class Ps4InstallerRpiTests
{
    private const string NexHenRawUrlErrorJson =
        "{\"status\":\"fail\",\"error\":\"Expected an absolute .pkg path or an http(s) link\"}";

    private sealed record RecordedRequest(string Method, string Path, string Body);

    private sealed class RpiMockServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();
        private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();
        private readonly Task _acceptTask;
        private int _acceptedConnections;

        public int Port { get; }
        public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);
        public RecordedRequest[] Requests => _requests.ToArray();

        public RpiMockServer(Func<RecordedRequest, (int Status, string Body)> respond)
            : this((req, _) => Task.FromResult<(int Status, string Body)?>(respond(req)))
        {
        }

        public RpiMockServer(Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)?>> respondAsync)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptLoopAsync(respondAsync, _cts.Token);
        }

        private async Task AcceptLoopAsync(
            Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)?>> respondAsync,
            CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch { return; }
                Interlocked.Increment(ref _acceptedConnections);
                _activeClients.TryAdd(client, 0);
                _ = HandleAsync(client, respondAsync, ct);
            }
        }

        private async Task HandleAsync(
            TcpClient client,
            Func<RecordedRequest, CancellationToken, Task<(int Status, string Body)?>> respondAsync,
            CancellationToken ct)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    using var ms = new MemoryStream();
                    var buf = new byte[4096];
                    int headerEnd = -1;

                    while (headerEnd < 0)
                    {
                        int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                        if (read == 0) return;
                        ms.Write(buf, 0, read);
                        headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
                    }

                    byte[] initial = ms.ToArray();
                    string headerText = Encoding.ASCII.GetString(initial, 0, headerEnd);
                    string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
                    string[] startParts = lines[0].Split(' ');
                    string method = startParts.Length > 0 ? startParts[0] : "";
                    string path = startParts.Length > 1 ? startParts[1] : "/";

                    int contentLength = 0;
                    foreach (string line in lines.Skip(1))
                    {
                        int colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line[(colon + 1)..].Trim(), out int len))
                        {
                            contentLength = len;
                            break;
                        }
                    }

                    int bodyStart = headerEnd + 4;
                    int bodyBytesHave = initial.Length - bodyStart;
                    while (bodyBytesHave < contentLength)
                    {
                        int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                        if (read == 0) break;
                        ms.Write(buf, 0, read);
                        bodyBytesHave += read;
                    }

                    byte[] all = ms.ToArray();
                    int bodyLen = Math.Min(contentLength, Math.Max(0, all.Length - bodyStart));
                    string body = Encoding.UTF8.GetString(all, bodyStart, bodyLen);

                    var req = new RecordedRequest(method, path, body);
                    _requests.Enqueue(req);

                    var reply = await respondAsync(req, ct).ConfigureAwait(false);
                    if (reply == null)
                        return;

                    var (status, respBody) = reply.Value;
                    byte[] payload = Encoding.UTF8.GetBytes(respBody);
                    string reason = status switch
                    {
                        200 => "OK",
                        400 => "Bad Request",
                        404 => "Not Found",
                        405 => "Method Not Allowed",
                        500 => "Internal Server Error",
                        _ => "Error"
                    };
                    string head = $"HTTP/1.1 {status} {reason}\r\n" +
                                  "Content-Type: application/json\r\n" +
                                  $"Content-Length: {payload.Length}\r\n" +
                                  "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
                    await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                _activeClients.TryRemove(client, out _);
            }
        }

        private static int FindHeaderEnd(byte[] data, int length)
        {
            for (int i = 0; i + 3 < length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            foreach (var client in _activeClients.Keys)
            {
                try { client.Dispose(); } catch { }
            }
            try { _acceptTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task PushRpiAsync_FlatzMock_SucceedsOnFirstAttemptWithEncodedUrls()
    {
        const string pkgUrl = "http://10.0.0.10:9898/pkg/My Game.pkg";
        const string iconUrl = "http://10.0.0.10:9898/icon/My Cover.png";
        const string gameName = "Test \"Game\"";

        using var server = new RpiMockServer(req =>
        {
            if (req.Method != "POST" || req.Path != "/api/install")
                return (404, "{\"status\":\"fail\",\"error\":\"Not found\"}");

            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            string type = root.GetProperty("type").GetString() ?? "";
            string firstPkg = root.GetProperty("packages")[0].GetString() ?? "";
            string icon = root.GetProperty("icon_url").GetString() ?? "";
            string name = root.GetProperty("name").GetString() ?? "";

            bool valid = type == "direct" &&
                         firstPkg.StartsWith("http%3A%2F%2F", StringComparison.Ordinal) &&
                         firstPkg == Uri.EscapeDataString(pkgUrl) &&
                         icon == Uri.EscapeDataString(iconUrl) &&
                         name == gameName;

            return valid
                ? (200, "{\"status\":\"success\",\"task_id\":1}")
                : (400, "{\"status\":\"fail\",\"error\":\"Bad encoded payload\"}");
        });

        var res = await Ps4Installer.PushRpiAsync(
            "127.0.0.1", pkgUrl, gameName, iconUrl, port: server.Port);

        Assert.True(res.Ok);
        Assert.Contains("\"success\"", res.Reply);
        Assert.Equal(Ps4InstallMethod.FlatzRpi, res.Method);
        Assert.Equal(1L, res.TaskId);
        Assert.Null(res.TargetUrl);
        Assert.Single(server.Requests);
        Assert.Equal("POST", server.Requests[0].Method);
        Assert.Equal("/api/install", server.Requests[0].Path);
    }

    [Fact]
    public async Task PushRpiAsync_NexHenMock_RetriesOnceWithRawSchemeUrlsAndSucceeds()
    {
        const string pkgUrl = "http://10.0.0.10:9898/pkg/My Game.pkg";
        const string iconUrl = "http://10.0.0.10:9898/icon/My Cover.png";
        const string gameName = "NexHEN Game";

        using var server = new RpiMockServer(req =>
        {
            if (req.Method != "POST" || req.Path != "/api/install")
                return (404, "{\"status\":\"fail\",\"error\":\"Not found\"}");

            using var doc = JsonDocument.Parse(req.Body);
            string firstPkg = doc.RootElement.GetProperty("packages")[0].GetString() ?? "";
            bool isRawHttp = (firstPkg.StartsWith("http://", StringComparison.Ordinal) ||
                              firstPkg.StartsWith("https://", StringComparison.Ordinal)) &&
                             !firstPkg.Contains(' ');

            return isRawHttp
                ? (200, "{\"status\":\"success\",\"task_id\":42}")
                : (400, NexHenRawUrlErrorJson);
        });

        var res = await Ps4Installer.PushRpiAsync(
            "127.0.0.1", pkgUrl, gameName, iconUrl, port: server.Port);

        Assert.True(res.Ok);
        Assert.Contains("\"success\"", res.Reply);
        Assert.Equal(Ps4InstallMethod.NexHen, res.Method);
        Assert.Null(res.TaskId);
        Assert.Equal("http://10.0.0.10:9898/pkg/My%20Game.pkg", res.TargetUrl);
        Assert.Equal(2, server.Requests.Length);

        using (var firstDoc = JsonDocument.Parse(server.Requests[0].Body))
        {
            var root = firstDoc.RootElement;
            Assert.StartsWith("http%3A%2F%2F", root.GetProperty("packages")[0].GetString());
            Assert.StartsWith("http%3A%2F%2F", root.GetProperty("icon_url").GetString());
        }

        using (var secondDoc = JsonDocument.Parse(server.Requests[1].Body))
        {
            var root = secondDoc.RootElement;
            Assert.Equal("http://10.0.0.10:9898/pkg/My%20Game.pkg", root.GetProperty("packages")[0].GetString());
            Assert.Equal("http://10.0.0.10:9898/icon/My%20Cover.png", root.GetProperty("icon_url").GetString());
            Assert.Equal(gameName, root.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task PushRpiAsync_NexHenMock_PreservesHttpsSchemeOnRetry()
    {
        const string pkgUrl = "https://10.0.0.10:9898/pkg/My Game.pkg";
        const string iconUrl = "https://10.0.0.10:9898/icon/My Cover.png";

        using var server = new RpiMockServer(req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            string firstPkg = doc.RootElement.GetProperty("packages")[0].GetString() ?? "";
            bool isRawHttp = (firstPkg.StartsWith("http://", StringComparison.Ordinal) ||
                              firstPkg.StartsWith("https://", StringComparison.Ordinal)) &&
                             !firstPkg.Contains(' ');

            return isRawHttp
                ? (200, "{\"status\":\"success\",\"task_id\":99}")
                : (400, NexHenRawUrlErrorJson);
        });

        var res = await Ps4Installer.PushRpiAsync(
            "127.0.0.1", pkgUrl, "HTTPS Game", iconUrl, port: server.Port);

        Assert.True(res.Ok);
        Assert.Contains("\"success\"", res.Reply);
        Assert.Equal(Ps4InstallMethod.NexHen, res.Method);
        Assert.Null(res.TaskId);
        Assert.Equal("https://10.0.0.10:9898/pkg/My%20Game.pkg", res.TargetUrl);
        Assert.Equal(2, server.Requests.Length);

        using (var firstDoc = JsonDocument.Parse(server.Requests[0].Body))
        {
            Assert.StartsWith("http%3A%2F%2F", firstDoc.RootElement.GetProperty("packages")[0].GetString());
        }

        using (var secondDoc = JsonDocument.Parse(server.Requests[1].Body))
        {
            var root = secondDoc.RootElement;
            Assert.Equal("https://10.0.0.10:9898/pkg/My%20Game.pkg", root.GetProperty("packages")[0].GetString());
            Assert.Equal("https://10.0.0.10:9898/icon/My%20Cover.png", root.GetProperty("icon_url").GetString());
        }
    }

    [Theory]
    [InlineData(500, "{\"status\":\"fail\",\"error\":\"Internal error\"}")]
    [InlineData(400, "{\"status\":\"fail\",\"error\":\"Invalid JSON\"}")]
    [InlineData(200, NexHenRawUrlErrorJson)]
    public async Task PushRpiAsync_UnrelatedErrors_DoesNotRetry(int status, string responseBody)
    {
        using var server = new RpiMockServer(_ => (status, responseBody));

        var res = await Ps4Installer.PushRpiAsync(
            "127.0.0.1", "http://10.0.0.10:9898/pkg/Game.pkg", "Game", port: server.Port);

        Assert.False(res.Ok);
        Assert.Equal(responseBody, res.Reply);
        Assert.Equal(Ps4InstallMethod.Unknown, res.Method);
        Assert.Null(res.TaskId);
        Assert.Null(res.TargetUrl);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(200, "{\"status\":\"fail\",\"error\":\"Unsupported method\"}", true)]
    [InlineData(500, "{\"status\":\"fail\",\"error\":\"Unsupported method\"}", true)]
    [InlineData(405, "{\"status\":\"fail\",\"error\":\"This request must be a POST\"}", true)]
    [InlineData(200, "<html>not rpi</html>", false)]
    [InlineData(404, "{\"status\":\"fail\",\"error\":\"Not found\"}", false)]
    [InlineData(200, "{\"status\":\"fail\",\"error\":\"This request must be a POST\"}", false)]
    [InlineData(405, "{\"error\":\"This request must be a POST\"}", false)]
    public async Task IsRpiOnlineAsync_RecognizesFlatzAndNexHenAndRejectsNonRpi(
        int status, string responseBody, bool expected)
    {
        using var server = new RpiMockServer(_ => (status, responseBody));

        bool online = await Ps4Installer.IsRpiOnlineAsync("127.0.0.1", port: server.Port);

        Assert.Equal(expected, online);
        Assert.Single(server.Requests);
        Assert.Equal("GET", server.Requests[0].Method);
        Assert.Equal("/api", server.Requests[0].Path);
    }

    [Fact]
    public async Task PushRpiAsync_NexHenDirectQueuedWithoutTaskId_ClassifiesAsNexHen()
    {
        const string pkgUrl = "http://10.0.0.10:9898/pkg/My Game.pkg";
        using var server = new RpiMockServer(_ =>
            (200, "{\"status\":\"success\",\"message\":\"Queued\",\"already_queued\":false}"));

        var res = await Ps4Installer.PushRpiAsync("127.0.0.1", pkgUrl, "Game", port: server.Port);

        Assert.True(res.Ok);
        Assert.Equal(Ps4InstallMethod.NexHen, res.Method);
        Assert.Null(res.TaskId);
        Assert.Equal("http://10.0.0.10:9898/pkg/My%20Game.pkg", res.TargetUrl);
    }

    [Fact]
    public async Task NexHenControls_FindPauseResumeRetryCancel_AndControlLog()
    {
        const string targetUrl = "http://10.0.0.10:9898/pkg/lib-abc123.pkg";
        var logs = new ConcurrentQueue<string>();
        var prevLog = Ps4Installer.ControlLog;
        Ps4Installer.ControlLog = line => logs.Enqueue(line);

        using var server = new RpiMockServer(req =>
        {
            if (req.Method == "GET" && req.Path == "/state")
            {
                return (200, "{\"deleteAfter\":true,\"items\":[" +
                    "{\"id\":2,\"target\":\"HTTP://10.0.0.10:9898/pkg/lib-abc123.pkg \",\"state\":\"done\"}," +
                    "{\"id\":5,\"target\":\"http://10.0.0.10:9898/pkg/other.pkg\",\"state\":\"installing\"}," +
                    "{\"id\":7,\"target\":\"http://10.0.0.10:9898/pkg/lib-abc123.pkg\",\"state\":\"installing\"}]}");
            }
            if (req.Method == "POST" && req.Path == "/pause?id=7")
                // Mirror live nexHEN: immediate response still reports pre-transition "installing".
                return (200, "{\"deleteAfter\":true,\"items\":[{\"id\":7,\"target\":\"" + targetUrl + "\",\"state\":\"installing\"}]}");
            if (req.Method == "POST" && req.Path == "/resume?id=7")
                return (200, "{\"deleteAfter\":true,\"items\":[{\"id\":7,\"target\":\"" + targetUrl + "\",\"state\":\"paused\"}]}");
            if (req.Method == "POST" && req.Path == "/retry?id=7")
                return (200, "{\"deleteAfter\":true,\"items\":[{\"id\":7,\"target\":\"" + targetUrl + "\",\"state\":\"error\"}]}");
            if (req.Method == "POST" && req.Path == "/cancel?id=7")
                return (200, "{\"deleteAfter\":true,\"items\":[]}");
            return (404, "{\"error\":\"not found\"}");
        });

        try
        {
            long? found = await Ps4Installer.FindNexHenTaskIdAsync("127.0.0.1", targetUrl, port: server.Port);
            Assert.Equal(7L, found);

            string? state = await Ps4Installer.GetNexHenTaskStateAsync("127.0.0.1", 7, port: server.Port);
            Assert.Equal("installing", state);

            var pause = await Ps4Installer.PauseNexHenTaskAsync("127.0.0.1", 7, port: server.Port);
            Assert.True(pause.Ok);
            Assert.Contains("\"installing\"", pause.Reply);

            var resume = await Ps4Installer.ResumeNexHenTaskAsync("127.0.0.1", 7, port: server.Port);
            Assert.True(resume.Ok);

            var retry = await Ps4Installer.RetryNexHenTaskAsync("127.0.0.1", 7, port: server.Port);
            Assert.True(retry.Ok);

            var cancel = await Ps4Installer.CancelNexHenTaskAsync("127.0.0.1", 7, port: server.Port);
            Assert.True(cancel.Ok);

            var missing = await Ps4Installer.PauseNexHenTaskAsync("127.0.0.1", 999, port: server.Port);
            Assert.False(missing.Ok);

            foreach (var post in server.Requests.Where(r => r.Method == "POST"))
                Assert.Empty(post.Body);

            Assert.Contains(logs, l => l.Contains("[rpi-ctrl]") && l.Contains("/pause?id=7"));
            Assert.Contains(logs, l => l.Contains("[rpi-ctrl]") && l.Contains("/resume?id=7"));
            Assert.Contains(logs, l => l.Contains("[rpi-ctrl]") && l.Contains("/cancel?id=7"));
        }
        finally
        {
            Ps4Installer.ControlLog = prevLog;
        }
    }

    [Fact]
    public async Task FlatzControls_PauseAndResumeTask_SendsTaskIdJson()
    {
        var logs = new ConcurrentQueue<string>();
        var prevLog = Ps4Installer.ControlLog;
        Ps4Installer.ControlLog = line => logs.Enqueue(line);

        using var server = new RpiMockServer(req =>
        {
            if (req.Method == "POST" && (req.Path == "/api/pause_task" || req.Path == "/api/resume_task"))
            {
                using var doc = JsonDocument.Parse(req.Body);
                long tid = doc.RootElement.GetProperty("task_id").GetInt64();
                return tid == 42
                    ? (200, "{\"status\":\"success\"}")
                    : (200, "{\"status\":\"fail\",\"error\":\"Unknown task\"}");
            }
            return (404, "{\"status\":\"fail\"}");
        });

        try
        {
            var pauseOk = await Ps4Installer.PauseFlatzTaskAsync("127.0.0.1", 42, port: server.Port);
            Assert.True(pauseOk.Ok);

            var resumeOk = await Ps4Installer.ResumeFlatzTaskAsync("127.0.0.1", 42, port: server.Port);
            Assert.True(resumeOk.Ok);

            var pauseFail = await Ps4Installer.PauseFlatzTaskAsync("127.0.0.1", 99, port: server.Port);
            Assert.False(pauseFail.Ok);

            Assert.Contains(logs, l => l.Contains("[rpi-ctrl]") && l.Contains("/api/pause_task"));
            Assert.Contains(logs, l => l.Contains("[rpi-ctrl]") && l.Contains("/api/resume_task"));
        }
        finally
        {
            Ps4Installer.ControlLog = prevLog;
        }
    }

    [Fact]
    public async Task PushRpiAsync_PreCanceledToken_AbortsImmediatelyWithZeroConnectAttempts()
    {
        using var server = new RpiMockServer(_ => (200, "{\"status\":\"success\"}"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Ps4Installer.PushRpiAsync(
                "127.0.0.1", "http://10.0.0.10:9898/pkg/Game.pkg", "Game",
                port: server.Port, ct: cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected immediate cancel, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(0, server.AcceptedConnections);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task PushRpiAsync_CancelDuringStalledRequest_AbortsPromptlyWithoutWaitingForHttpTimeout()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new RpiMockServer(async (_, serverCt) =>
        {
            arrived.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, serverCt).ConfigureAwait(false);
            return null;
        });
        using var cts = new CancellationTokenSource();

        var pushTask = Ps4Installer.PushRpiAsync(
            "127.0.0.1", "http://10.0.0.10:9898/pkg/Game.pkg", "Game",
            port: server.Port, ct: cts.Token);

        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sw = Stopwatch.StartNew();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pushTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected prompt cancel, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task PushRpiAsync_CancelDuringNexHenRetryStall_AbortsPromptly()
    {
        var attempt2Arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;
        using var server = new RpiMockServer(async (_, serverCt) =>
        {
            int n = Interlocked.Increment(ref call);
            if (n == 1)
                return (400, NexHenRawUrlErrorJson);
            attempt2Arrived.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, serverCt).ConfigureAwait(false);
            return null;
        });
        using var cts = new CancellationTokenSource();

        var pushTask = Ps4Installer.PushRpiAsync(
            "127.0.0.1", "http://10.0.0.10:9898/pkg/Game.pkg", "Game",
            port: server.Port, ct: cts.Token);

        await attempt2Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sw = Stopwatch.StartNew();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pushTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected prompt cancel on retry, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(2, server.Requests.Length);
    }

    [Fact]
    public async Task PushRpiCoreAsync_TimeoutWithoutCancellation_ReturnsFailureWithoutThrowing()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new RpiMockServer(async (_, serverCt) =>
        {
            arrived.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, serverCt).ConfigureAwait(false);
            return null;
        });

        var sw = Stopwatch.StartNew();
        var res = await Ps4Installer.PushRpiCoreAsync(
            "127.0.0.1", "http://10.0.0.10:9898/pkg/Game.pkg", "Game",
            port: server.Port, requestTimeout: TimeSpan.FromMilliseconds(250), ct: CancellationToken.None);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected bounded timeout, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.False(res.Ok);
        Assert.Equal(Ps4InstallMethod.Unknown, res.Method);
        Assert.Null(res.TaskId);
        Assert.Null(res.TargetUrl);
        Assert.False(string.IsNullOrWhiteSpace(res.Reply));
        Assert.Single(server.Requests);
    }
}
