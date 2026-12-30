using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchiveTransferManagerTests : IDisposable
{
    private readonly string _dir;

    public ArchiveTransferManagerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_tmtest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class MockReceiverServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public ConcurrentDictionary<string, MemoryStream> Files { get; } = new(StringComparer.Ordinal);
        private long _failWriteOnceAtOffset = -1;
        private int _failedWriteOnce;

        public void FailWriteOnceAt(long offset)
        {
            _failWriteOnceAtOffset = offset;
            Interlocked.Exchange(ref _failedWriteOnce, 0);
        }

        public MockReceiverServer(int port = 12800)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start(16);
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient cl;
                try { cl = await _listener.AcceptTcpClientAsync(ct); }
                catch { return; }
                _ = Task.Run(() => HandleAsync(cl, ct));
            }
        }

        private async Task HandleAsync(TcpClient cl, CancellationToken ct)
        {
            using (cl)
            using (var ns = cl.GetStream())
            {
                var headerBuf = new byte[16384];
                int hLen = 0;
                int headerEnd = -1;
                while (headerEnd < 0 && hLen < headerBuf.Length)
                {
                    int n = await ns.ReadAsync(headerBuf.AsMemory(hLen), ct);
                    if (n == 0) return;
                    hLen += n;
                    string s = Encoding.ASCII.GetString(headerBuf, 0, hLen);
                    headerEnd = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                }
                if (headerEnd < 0) return;

                string header = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                string first = header[..header.IndexOf("\r\n", StringComparison.Ordinal)];
                var parts = first.Split(' ');
                string method = parts[0];
                string rawTarget = parts[1];

                int contentLength = 0;
                foreach (var line in header.Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line[15..].Trim(), out contentLength);
                }

                int bodyStart = headerEnd + 4;
                int already = hLen - bodyStart;
                byte[] body = new byte[contentLength];
                if (already > 0)
                    Array.Copy(headerBuf, bodyStart, body, 0, Math.Min(already, contentLength));
                int read = Math.Min(already, contentLength);
                while (read < contentLength)
                {
                    int n = await ns.ReadAsync(body.AsMemory(read, contentLength - read), ct);
                    if (n == 0) break;
                    read += n;
                }

                int qi = rawTarget.IndexOf('?');
                string path = qi >= 0 ? rawTarget[..qi] : rawTarget;
                var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (qi >= 0)
                {
                    foreach (var kv in rawTarget[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eq = kv.IndexOf('=');
                        if (eq > 0)
                            q[Uri.UnescapeDataString(kv[..eq])] = Uri.UnescapeDataString(kv[(eq + 1)..]);
                    }
                }

                string json;
                if (path == "/api/files/mkdir")
                {
                    json = "{\"ok\":true}";
                }
                else if (path == "/api/files/stat")
                {
                    string p = q.GetValueOrDefault("path", "");
                    if (Files.TryGetValue(p, out var ms))
                        json = $"{{\"exists\":true,\"size\":{ms.Length}}}";
                    else
                        json = "{\"exists\":false,\"size\":0}";
                }
                else if (method == "POST" && path == "/api/files/write")
                {
                    string p = q.GetValueOrDefault("path", "");
                    long off = long.TryParse(q.GetValueOrDefault("offset", "0"), out var o) ? o : 0;
                    if (_failWriteOnceAtOffset >= 0 && off == _failWriteOnceAtOffset
                        && Interlocked.CompareExchange(ref _failedWriteOnce, 1, 0) == 0)
                    {
                        byte[] errBody = Encoding.UTF8.GetBytes("{\"error\":\"transient drop\"}");
                        byte[] errHdr = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/json\r\nContent-Length: {errBody.Length}\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(errHdr, ct);
                        await ns.WriteAsync(errBody, ct);
                        return;
                    }
                    var ms = Files.GetOrAdd(p, _ => new MemoryStream());
                    lock (ms)
                    {
                        ms.Position = off;
                        ms.Write(body, 0, body.Length);
                    }
                    json = "{\"ok\":true}";
                }
                else if (method == "POST" && path == "/api/files/done")
                {
                    using var doc = JsonDocument.Parse(body);
                    string p = doc.RootElement.GetProperty("path").GetString() ?? "";
                    long want = doc.RootElement.GetProperty("size").GetInt64();
                    json = Files.TryGetValue(p, out var ms) && ms.Length == want
                        ? $"{{\"ok\":true,\"size\":{want}}}"
                        : "{\"error\":\"size mismatch\"}";
                }
                else
                {
                    json = "{\"error\":\"unknown\"}";
                }

                byte[] jb = Encoding.UTF8.GetBytes(json);
                byte[] respHdr = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {jb.Length}\r\nConnection: close\r\n\r\n");
                await ns.WriteAsync(respHdr, ct);
                await ns.WriteAsync(jb, ct);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private string CreateDeflateZip(string fileName, string entryName, byte[] content)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var e = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var es = e.Open();
        es.Write(content, 0, content.Length);
        return path;
    }

    [Fact]
    public async Task TransferManager_EnqueueArchiveEntry_LiveStreamAndOptInCache()
    {
        var payload = new byte[180 * 1024];
        new Random(77).NextBytes(payload);
        string zipPath = CreateDeflateZip("tm.zip", "game.pkg", payload);
        string cacheDir = Path.Combine(_dir, "tm_cache");
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var mock = new MockReceiverServer(12800);

        // 1) Default live-stream mode: zero temp files created.
        using (var client = new ReceiverClient("127.0.0.1", timeoutSeconds: 15))
        using (var mgr = new TransferManager(client, 64 * 1024)
        {
            ExtractArchiveToTemp = false,
            TempDirectory = cacheDir,
        })
        {
            mgr.EnqueueArchiveEntry(entry, payload.Length, "/data/homebrew/LIVE/game.pkg");
            await mgr.RunAsync();
            Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
            Assert.Equal(payload, mock.Files["/data/homebrew/LIVE/game.pkg"].ToArray());
            Assert.False(Directory.Exists(cacheDir));
        }

        // 2) Opt-in temp cache mode: emits Extracting + ExtractionProgressChanged before Done, then deletes temp file.
        bool sawExtracting = false;
        bool sawExtractProgress = false;
        using (var client = new ReceiverClient("127.0.0.1", timeoutSeconds: 15))
        using (var mgr = new TransferManager(client, 64 * 1024)
        {
            ExtractArchiveToTemp = true,
            TempDirectory = cacheDir,
        })
        {
            mgr.ItemChanged += ti =>
            {
                if (ti.State == TransferState.Extracting)
                    sawExtracting = true;
            };
            mgr.ExtractionProgressChanged += ep =>
            {
                if (ep.TotalBytes == payload.Length)
                    sawExtractProgress = true;
            };

            mgr.EnqueueArchiveEntry(entry, payload.Length, "/data/homebrew/CACHE/game.pkg");
            await mgr.RunAsync();
            Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
            Assert.True(sawExtracting);
            Assert.True(sawExtractProgress);
            Assert.Equal(payload, mock.Files["/data/homebrew/CACHE/game.pkg"].ToArray());
            Assert.True(!Directory.Exists(cacheDir) || Directory.GetFiles(cacheDir, "*.pkg.tmp").Length == 0);
        }
    }

    [Fact]
    public async Task TransferManager_MidFileChunkRetry_LiveStream_ZeroReopens()
    {
        var payload = new byte[512 * 1024];
        for (int i = 0; i + 4 <= payload.Length; i += 4)
        {
            uint v = (uint)(i / 4);
            payload[i] = (byte)(v & 0xFF);
            payload[i + 1] = (byte)((v >> 8) & 0xFF);
            payload[i + 2] = (byte)((v >> 16) & 0xFF);
            payload[i + 3] = (byte)((v >> 24) ^ 0x5A);
        }
        string zipPath = CreateDeflateZip("tm_retry.zip", "game.pkg", payload);
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(
            entry, payload.Length, prefixCapacityBytes: 64 * 1024, ringCapacityBytes: 256 * 1024);
        using var mock = new MockReceiverServer(12800);
        mock.FailWriteOnceAt(256 * 1024);

        using var client = new ReceiverClient("127.0.0.1", timeoutSeconds: 15);
        using var mgr = new TransferManager(client, 64 * 1024)
        {
            ExtractArchiveToTemp = false,
        };
        mgr.EnqueueSource(src, "game.pkg", "/data/homebrew/RETRY/game.pkg");
        await mgr.RunAsync();

        Assert.True(mgr.Items[0].State == TransferState.Done, $"state={mgr.Items[0].State} msg={mgr.Items[0].Message}");
        Assert.Equal(payload, mock.Files["/data/homebrew/RETRY/game.pkg"].ToArray());
        Assert.Equal(0, src.ReopenCount);
    }
}
