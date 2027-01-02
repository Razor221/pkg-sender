using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LoopDPI.Core.Tests;

public class Ps4InstallerGoldHenTests
{
    private static readonly byte[] PayloadMarker = { 0xB4, 0xB4, 0xB4, 0xB4, 0xB4, 0xB4 };

    private static PkgInfo CreateSamplePkg(byte[]? iconData = null) => new()
    {
        Title = "GoldHEN Test Game",
        TitleId = "CUSA99999",
        ContentId = "UP0001-CUSA99999_00-GOLDHENTEST00001",
        ContentType = "gd",
        PackageSize = 123_456_789L,
        IconData = iconData ?? new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
    };

    private static int ReserveAndReleaseLoopbackPort()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sock.LocalEndPoint!).Port;
        return port;
    }

    private static void AssertPortIsReleased(int port)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.ExclusiveAddressUse = true;
        probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
        probe.Listen(1);
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return i;
        }
        return -1;
    }

    private static (byte[] IpBytes, int CallbackPort) ReadPatchedEndpoint(byte[] payload)
    {
        var asm = typeof(Ps4Installer).Assembly;
        byte[]? original = null;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith("ps4_dpi_payload.bin", StringComparison.OrdinalIgnoreCase))
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                original = ms.ToArray();
                break;
            }
        }
        Assert.NotNull(original);
        int marker = IndexOf(original!, PayloadMarker);
        Assert.True(marker >= 0);
        Assert.True(payload.Length >= marker + 6);
        byte[] ipBytes = payload[marker..(marker + 4)];
        int port = (payload[marker + 4] << 8) | payload[marker + 5];
        return (ipBytes, port);
    }

    private static async Task<byte[]> ReadAllAsync(Socket sock, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        while (true)
        {
            int n = await sock.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static (uint Cmd, string Url, string Name, string ContentId, string Type, long Size, byte[] Icon)
        ParseCallbackFrame(byte[] frame)
    {
        using var ms = new MemoryStream(frame);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        string ReadBlobString()
        {
            uint len = br.ReadUInt32();
            byte[] bytes = br.ReadBytes(checked((int)len));
            Assert.Equal((int)len, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }

        uint cmd = br.ReadUInt32();
        string url = ReadBlobString();
        string name = ReadBlobString();
        string contentId = ReadBlobString();
        string type = ReadBlobString();
        long size = br.ReadInt64();
        uint iconLen = br.ReadUInt32();
        byte[] icon = iconLen == 0 ? Array.Empty<byte>() : br.ReadBytes(checked((int)iconLen));
        Assert.Equal((int)iconLen, icon.Length);
        Assert.Equal(ms.Length, ms.Position);
        return (cmd, url, name, contentId, type, size, icon);
    }

    private sealed class MockBinLoaderServer : IDisposable
    {
        private readonly Socket _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;
        private readonly TaskCompletionSource _payloadReceivedTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connectCount;
        private byte[] _lastPayload = Array.Empty<byte>();

        public int Port { get; }
        public int ConnectCount => Volatile.Read(ref _connectCount);
        public byte[] LastPayload => Volatile.Read(ref _lastPayload);
        public Task PayloadReceived => _payloadReceivedTcs.Task;

        public MockBinLoaderServer(Func<byte[], CancellationToken, Task>? onPayloadReceived = null)
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(4);
            Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
            _loopTask = Task.Run(() => AcceptLoopAsync(onPayloadReceived, _cts.Token));
        }

        private async Task AcceptLoopAsync(Func<byte[], CancellationToken, Task>? onPayloadReceived, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    return;
                }

                Interlocked.Increment(ref _connectCount);
                byte[] received;
                using (client)
                {
                    try
                    {
                        received = await ReadAllAsync(client, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        continue;
                    }
                }

                Volatile.Write(ref _lastPayload, received);
                _payloadReceivedTcs.TrySetResult();
                if (onPayloadReceived != null)
                {
                    try
                    {
                        await onPayloadReceived(received, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore test teardown cancellation.
                    }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Dispose(); } catch { }
            try { _loopTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task PushGoldHenAsync_CancelDuringCallbackAccept_AbortsPromptlyWithoutRetryAndReleasesPort()
    {
        using var mockBinLoader = new MockBinLoaderServer();
        using var cts = new CancellationTokenSource();
        var waitingTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attemptCount = 0;

        var pushTask = Ps4Installer.PushGoldHenCoreAsync(
            psIp: "127.0.0.1",
            pcIp: "127.0.0.1",
            fileUrl: "http://127.0.0.1:9898/json/test",
            pkg: CreateSamplePkg(),
            fileServerPort: 9898,
            acceptTimeout: TimeSpan.FromSeconds(15),
            attempts: 3,
            payloadPorts: new[] { mockBinLoader.Port },
            connectTimeoutMs: 500,
            retryDelayBaseMs: 200,
            callbackBindAddress: IPAddress.Loopback,
            onAttempt: _ => Interlocked.Increment(ref attemptCount),
            onWaitingForCallback: port => waitingTcs.TrySetResult(port),
            ct: cts.Token);

        int cbPort = await waitingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(cbPort, 1, 65535);

        await mockBinLoader.PayloadReceived.WaitAsync(TimeSpan.FromSeconds(5));
        var (ipBytes, patchedPort) = ReadPatchedEndpoint(mockBinLoader.LastPayload);
        Assert.Equal(IPAddress.Loopback.GetAddressBytes(), ipBytes);
        Assert.Equal(cbPort, patchedPort);

        await Task.Delay(30);
        var sw = Stopwatch.StartNew();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pushTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected prompt cancel, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(1, Volatile.Read(ref attemptCount));
        Assert.Equal(1, mockBinLoader.ConnectCount);
        AssertPortIsReleased(cbPort);
    }

    [Fact]
    public async Task PushGoldHenAsync_CancelDuringRetryDelay_AbortsPromptlyWithZeroExtraConnects()
    {
        int closedPort = ReserveAndReleaseLoopbackPort();
        using var cts = new CancellationTokenSource();
        var retryDelayTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attemptCount = 0;

        var pushTask = Ps4Installer.PushGoldHenCoreAsync(
            psIp: "127.0.0.1",
            pcIp: "127.0.0.1",
            fileUrl: "http://127.0.0.1:9898/json/test",
            pkg: CreateSamplePkg(),
            fileServerPort: 9898,
            acceptTimeout: TimeSpan.FromSeconds(15),
            attempts: 3,
            payloadPorts: new[] { closedPort },
            connectTimeoutMs: 150,
            retryDelayBaseMs: 10_000,
            callbackBindAddress: IPAddress.Loopback,
            onAttempt: _ => Interlocked.Increment(ref attemptCount),
            onRetryDelay: attempt => retryDelayTcs.TrySetResult(attempt),
            ct: cts.Token);

        int delayAfterAttempt = await retryDelayTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, delayAfterAttempt);

        await Task.Delay(30);
        var sw = Stopwatch.StartNew();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pushTask);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected prompt cancel, took {sw.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(1, Volatile.Read(ref attemptCount));
    }

    [Fact]
    public async Task PushGoldHenAsync_PreCanceledToken_AbortsImmediatelyWithZeroConnectAttempts()
    {
        using var mockBinLoader = new MockBinLoaderServer();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int attemptCount = 0;

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Ps4Installer.PushGoldHenCoreAsync(
                psIp: "127.0.0.1",
                pcIp: "127.0.0.1",
                fileUrl: "http://127.0.0.1:9898/json/test",
                pkg: CreateSamplePkg(),
                fileServerPort: 9898,
                acceptTimeout: TimeSpan.FromSeconds(15),
                attempts: 3,
                payloadPorts: new[] { mockBinLoader.Port },
                connectTimeoutMs: 500,
                retryDelayBaseMs: 200,
                callbackBindAddress: IPAddress.Loopback,
                onAttempt: _ => Interlocked.Increment(ref attemptCount),
                ct: cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(0, Volatile.Read(ref attemptCount));
        Assert.Equal(0, mockBinLoader.ConnectCount);
    }

    [Fact]
    public async Task PushGoldHenAsync_CallbackAcceptTimeout_ReturnsFailureWithoutThrowingCancellationOrRetrying()
    {
        using var mockBinLoader = new MockBinLoaderServer();
        int attemptCount = 0;
        int cbPort = 0;

        var (ok, reply) = await Ps4Installer.PushGoldHenCoreAsync(
            psIp: "127.0.0.1",
            pcIp: "127.0.0.1",
            fileUrl: "http://127.0.0.1:9898/json/test",
            pkg: CreateSamplePkg(),
            fileServerPort: 9898,
            acceptTimeout: TimeSpan.FromMilliseconds(200),
            attempts: 3,
            payloadPorts: new[] { mockBinLoader.Port },
            connectTimeoutMs: 500,
            retryDelayBaseMs: 50,
            callbackBindAddress: IPAddress.Loopback,
            onAttempt: _ => Interlocked.Increment(ref attemptCount),
            onWaitingForCallback: port => Volatile.Write(ref cbPort, port),
            ct: CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("did not call back", reply, StringComparison.OrdinalIgnoreCase);
        await mockBinLoader.PayloadReceived.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref attemptCount));
        Assert.Equal(1, mockBinLoader.ConnectCount);
        Assert.InRange(cbPort, 1, 65535);
        AssertPortIsReleased(cbPort);
    }

    [Fact]
    public async Task PushGoldHenAsync_ConnectFailuresWithoutCancellation_RetriesAllAttemptsAndReturnsFailure()
    {
        int closedPort = ReserveAndReleaseLoopbackPort();
        int attemptCount = 0;

        var (ok, reply) = await Ps4Installer.PushGoldHenCoreAsync(
            psIp: "127.0.0.1",
            pcIp: "127.0.0.1",
            fileUrl: "http://127.0.0.1:9898/json/test",
            pkg: CreateSamplePkg(),
            fileServerPort: 9898,
            acceptTimeout: TimeSpan.FromMilliseconds(200),
            attempts: 2,
            payloadPorts: new[] { closedPort },
            connectTimeoutMs: 100,
            retryDelayBaseMs: 25,
            callbackBindAddress: IPAddress.Loopback,
            onAttempt: _ => Interlocked.Increment(ref attemptCount),
            ct: CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("after 2 tries", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, Volatile.Read(ref attemptCount));
    }

    [Fact]
    public async Task AnswerGoldHenCallback_ConfiguresBoundedSendTimeoutAndCompletesLoopbackExchange()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> acceptTask = listener.AcceptAsync();
        await client.ConnectAsync(IPAddress.Loopback, port);
        Socket serverSide = await acceptTask;

        Assert.Equal(0, serverSide.SendTimeout);

        const string manifestUrl = "http://127.0.0.1:9898/json/sample-manifest";
        var pkg = CreateSamplePkg();
        bool observedNoDelay = false;
        int observedSendTimeout = 0;

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<byte[]> readTask = ReadAllAsync(client, readCts.Token);

        var res = await Task.Run(() =>
            Ps4Installer.AnswerGoldHenCallback(serverSide, manifestUrl, pkg, s =>
            {
                observedNoDelay = s.NoDelay;
                observedSendTimeout = s.SendTimeout;
            }));

        byte[] frame = await readTask;

        Assert.True(res.Ok);
        Assert.Equal("Package Sent via GoldHEN", res.Reply);
        Assert.True(observedNoDelay);
        Assert.Equal(Ps4Installer.CallbackSendTimeoutMs, observedSendTimeout);
        Assert.InRange(observedSendTimeout, 1, 30_000);
        Assert.Throws<ObjectDisposedException>(() => _ = serverSide.SendTimeout);

        var parsed = ParseCallbackFrame(frame);
        Assert.Equal(1u, parsed.Cmd);
        Assert.Equal(manifestUrl, parsed.Url);
        Assert.Equal(pkg.Title, parsed.Name);
        Assert.Equal(pkg.ContentId, parsed.ContentId);
        Assert.Equal("PS4GD", parsed.Type);
        Assert.Equal(pkg.PackageSize, parsed.Size);
        Assert.Equal(pkg.IconData, parsed.Icon);
    }

    [Fact]
    public async Task PushGoldHenAsync_EndToEndLoopback_InjectsAndCompletesCallbackCleanly()
    {
        const string manifestUrl = "http://127.0.0.1:9898/json/e2e-manifest";
        var pkg = CreateSamplePkg();
        var frameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var mockBinLoader = new MockBinLoaderServer(async (payload, ct) =>
        {
            var (ipBytes, cbPort) = ReadPatchedEndpoint(payload);
            using var cbClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await cbClient.ConnectAsync(new IPAddress(ipBytes), cbPort, ct).ConfigureAwait(false);
            byte[] data = await ReadAllAsync(cbClient, ct).ConfigureAwait(false);
            frameTcs.TrySetResult(data);
        });

        int attemptCount = 0;
        int cbPortObserved = 0;
        int observedSendTimeout = 0;

        var res = await Ps4Installer.PushGoldHenCoreAsync(
            psIp: "127.0.0.1",
            pcIp: "127.0.0.1",
            fileUrl: manifestUrl,
            pkg: pkg,
            fileServerPort: 9898,
            acceptTimeout: TimeSpan.FromSeconds(5),
            attempts: 3,
            payloadPorts: new[] { mockBinLoader.Port },
            connectTimeoutMs: 500,
            retryDelayBaseMs: 50,
            callbackBindAddress: IPAddress.Loopback,
            onAttempt: _ => Interlocked.Increment(ref attemptCount),
            onWaitingForCallback: port => Volatile.Write(ref cbPortObserved, port),
            onCallbackSocketConfigured: s => Volatile.Write(ref observedSendTimeout, s.SendTimeout),
            ct: CancellationToken.None);

        byte[] frame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(res.Ok);
        Assert.Equal("Package Sent via GoldHEN", res.Reply);
        Assert.Equal(1, Volatile.Read(ref attemptCount));
        Assert.Equal(1, mockBinLoader.ConnectCount);
        Assert.Equal(Ps4Installer.CallbackSendTimeoutMs, Volatile.Read(ref observedSendTimeout));
        Assert.InRange(cbPortObserved, 1, 65535);
        AssertPortIsReleased(cbPortObserved);

        var parsed = ParseCallbackFrame(frame);
        Assert.Equal(1u, parsed.Cmd);
        Assert.Equal(manifestUrl, parsed.Url);
        Assert.Equal(pkg.Title, parsed.Name);
        Assert.Equal(pkg.ContentId, parsed.ContentId);
        Assert.Equal("PS4GD", parsed.Type);
        Assert.Equal(pkg.PackageSize, parsed.Size);
        Assert.Equal(pkg.IconData, parsed.Icon);
    }
}
