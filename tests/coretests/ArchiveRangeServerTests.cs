using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;
using SharpCompress.Common;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchiveRangeServerTests : IDisposable
{
    private static int _nextPort = 19910;
    private static int AllocPort() => Interlocked.Increment(ref _nextPort);

    private readonly string _dir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public ArchiveRangeServerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_archrfs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static byte[] MakeBytes(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static byte[] BuildCompressiblePattern(int length)
    {
        // Repeating structured pattern that compresses well with Deflate while remaining
        // uniquely verifiable across arbitrary offsets (every 4-byte word encodes its index).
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

    private string CreateZip(string fileName, CompressionLevel level, string entryName, byte[] content)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var e = zip.CreateEntry(entryName, level);
        using var es = e.Open();
        es.Write(content, 0, content.Length);
        return path;
    }

    private string CreateSevenZip(string fileName, string entryName, byte[] content)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var w = SevenZipWriter.OpenWriter(fs, new SevenZipWriterOptions(CompressionType.LZMA2));
        using var ms = new MemoryStream(content);
        w.Write(entryName, ms, DateTime.UtcNow);
        return path;
    }

    private static byte[] BuildPs4Pkg(string title, string titleId, string contentId, string category = "gd", byte digestSeed = 7, int totalSize = 8192)
    {
        static void W16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        static void W32LE(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        static void W32BE(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        var items = new[]
        {
            ("TITLE", title),
            ("CONTENT_ID", contentId),
            ("TITLE_ID", titleId),
            ("CATEGORY", category),
            ("APP_VER", "01.00"),
        };
        int keyTab = 0x14 + items.Length * 0x10;
        var keyBytes = new List<byte>();
        var keyOff = new List<int>();
        foreach (var (k, _) in items) { keyOff.Add(keyBytes.Count); keyBytes.AddRange(Encoding.ASCII.GetBytes(k)); keyBytes.Add(0); }
        while (keyBytes.Count % 4 != 0) keyBytes.Add(0);
        int dataTab = keyTab + keyBytes.Count;
        var dataBytes = new List<byte>();
        var dataOff = new List<int>();
        foreach (var (_, v) in items) { dataOff.Add(dataBytes.Count); dataBytes.AddRange(Encoding.UTF8.GetBytes(v)); dataBytes.Add(0); while (dataBytes.Count % 4 != 0) dataBytes.Add(0); }
        byte[] sfo = new byte[dataTab + dataBytes.Count];
        sfo[1] = (byte)'P'; sfo[2] = (byte)'S'; sfo[3] = (byte)'F';
        W32LE(sfo, 4, 0x101); W32LE(sfo, 8, (uint)keyTab); W32LE(sfo, 12, (uint)dataTab); W32LE(sfo, 16, (uint)items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            int o = 0x14 + i * 0x10;
            W16(sfo, o, (ushort)keyOff[i]); W16(sfo, o + 2, 0x0204);
            uint len = (uint)Encoding.UTF8.GetByteCount(items[i].Item2) + 1;
            W32LE(sfo, o + 4, len); W32LE(sfo, o + 8, len); W32LE(sfo, o + 12, (uint)dataOff[i]);
        }
        keyBytes.CopyTo(sfo, keyTab);
        dataBytes.CopyTo(sfo, dataTab);

        byte[] icon = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        var entries = new[] { (Id: 0x1000u, Name: "param.sfo", Data: sfo), (Id: 0x1200u, Name: "icon0.png", Data: icon) };
        const int headerSize = 0x5A0;
        int tableOff = headerSize;
        int count = entries.Length + 1;
        var nt = new List<byte>();
        var nameOff = new List<int>();
        foreach (var e in entries) { nameOff.Add(nt.Count); nt.AddRange(Encoding.ASCII.GetBytes(e.Name)); nt.Add(0); }
        int ntOff = tableOff + count * 0x20;
        int dataStart = ntOff + nt.Count;
        var data = new List<byte>();
        var dataOffs = new List<uint>();
        foreach (var e in entries) { dataOffs.Add((uint)data.Count); data.AddRange(e.Data); while (data.Count % 16 != 0) data.Add(0); }

        int total = Math.Max(totalSize, Math.Max(dataStart + data.Count, 0x1000));
        byte[] pkg = new byte[total];
        pkg[0] = 0x7F; pkg[1] = (byte)'C'; pkg[2] = (byte)'N'; pkg[3] = (byte)'T';
        W32BE(pkg, 0x10, (uint)count); W32BE(pkg, 0x18, (uint)tableOff);
        Array.Copy(Encoding.ASCII.GetBytes(contentId), 0, pkg, 0x40, Math.Min(contentId.Length, 0x30));
        int o2 = tableOff;
        W32BE(pkg, o2, 0x0200); W32BE(pkg, o2 + 0x10, (uint)ntOff); W32BE(pkg, o2 + 0x14, (uint)nt.Count);
        o2 += 0x20;
        for (int i = 0; i < entries.Length; i++)
        {
            W32BE(pkg, o2, entries[i].Id); W32BE(pkg, o2 + 4, (uint)nameOff[i]);
            W32BE(pkg, o2 + 0x10, (uint)(dataStart + dataOffs[i])); W32BE(pkg, o2 + 0x14, (uint)entries[i].Data.Length);
            o2 += 0x20;
        }
        nt.CopyTo(pkg, ntOff);
        data.CopyTo(pkg, dataStart);
        for (int i = 0; i < 32; i++) pkg[0xFE0 + i] = (byte)(i + digestSeed);
        if (total > 0x1000)
        {
            var tail = BuildCompressiblePattern(total - 0x1000);
            Array.Copy(tail, 0, pkg, 0x1000, tail.Length);
        }
        return pkg;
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

    private sealed class FailingRangeSource : IRangeSource
    {
        public long Length => 4096;
        public Stream OpenAt(long offset) => throw new InvalidOperationException("boom");
    }

    private static async Task WaitIdleAsync(RangeFileServer srv, string id)
    {
        for (int i = 0; i < 100 && srv.ActiveRequestsFor(id) > 0; i++)
            await Task.Delay(10);
    }

    // ---------------- RangeFileServer URL / completion / revoke / error tests ----------------

    [Fact]
    public async Task RangeFileServer_UrlForPkg_ResolvesBothPlainAndPkgSuffix()
    {
        var data = MakeBytes(4096, 10);
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("lib-abc123", new MemoryRangeSource(data));
        srv.Start();

        string plainUrl = srv.UrlFor("127.0.0.1", "lib-abc123");
        string pkgUrl = srv.UrlForPkg("127.0.0.1", "lib-abc123");
        Assert.EndsWith("/pkg/lib-abc123", plainUrl);
        Assert.EndsWith("/pkg/lib-abc123.pkg", pkgUrl);

        Assert.Equal(data, await _http.GetByteArrayAsync(plainUrl));
        Assert.Equal(data, await _http.GetByteArrayAsync(pkgUrl));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"http://127.0.0.1:{port}/pkg/unknown.pkg")).StatusCode);
    }

    [Fact]
    public async Task RangeFileServer_CompletionMetrics_RequiresMaxEndOffsetAndZeroActive()
    {
        var data = MakeBytes(16384, 20);
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("id1", new MemoryRangeSource(data));
        srv.Start();

        string url = srv.UrlForPkg("127.0.0.1", "id1");
        // Repeated reads of [0..4095] total 20480 >= 16384, but never reach EOF.
        for (int i = 0; i < 5; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 4095);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            var part = await resp.Content.ReadAsByteArrayAsync();
            Assert.Equal(4096, part.Length);
        }

        Assert.True(srv.ServedFor("id1") >= data.Length);
        Assert.Equal(4095, srv.MaxEndOffsetServed("id1"));
        Assert.False(srv.IsTransferComplete("id1", data.Length));

        // Reading to EOF (size - 1) makes IsTransferComplete true.
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Range = new RangeHeaderValue(4096, data.Length - 1);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            var tail = await resp.Content.ReadAsByteArrayAsync();
            Assert.Equal(data.Length - 4096, tail.Length);
        }

        await WaitIdleAsync(srv, "id1");
        Assert.Equal(data.Length - 1, srv.MaxEndOffsetServed("id1"));
        Assert.Equal(0, srv.ActiveRequestsFor("id1"));
        Assert.True(srv.IsTransferComplete("id1", data.Length));
    }

    [Fact]
    public async Task RangeFileServer_RevokePause_DoesNotDisposeSource_UnrevokeResumes()
    {
        var data = BuildCompressiblePattern(128 * 1024);
        string zipPath = CreateZip("pause.zip", CompressionLevel.Optimal, "game.pkg", data);
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });
        using var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 64 * 1024);

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("p1", src);
        srv.Start();
        string url = srv.UrlForPkg("127.0.0.1", "p1");

        // Read first 48 KiB.
        byte[] part1;
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Range = new RangeHeaderValue(0, 49151);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            part1 = await resp.Content.ReadAsByteArrayAsync();
        }
        Assert.Equal(data.AsSpan(0, 49152).ToArray(), part1);

        // Revoke (pause): returns 404, keeps source alive and registered.
        srv.Revoke("p1");
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(url)).StatusCode);
        Assert.True(srv.TryGetSource("p1", out var kept));
        Assert.Same(src, kept);

        // Unrevoke (resume): continues cleanly from byte 49152 to EOF.
        srv.Unrevoke("p1");
        byte[] part2;
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Range = new RangeHeaderValue(49152, data.Length - 1);
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            part2 = await resp.Content.ReadAsByteArrayAsync();
        }
        await WaitIdleAsync(srv, "p1");
        Assert.Equal(data.AsSpan(49152).ToArray(), part2);
        Assert.True(srv.IsTransferComplete("p1", data.Length));
    }

    [Fact]
    public async Task RangeFileServer_OpenFailure_Returns503BeforeWriting200()
    {
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("bad", new FailingRangeSource());
        srv.Start();

        var resp = await _http.GetAsync(srv.UrlFor("127.0.0.1", "bad"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    [Fact]
    public async Task RangeFileServer_RegisterPieces_OverIRangeSource_AndGoldHenManifest()
    {
        var data = MakeBytes(200_003, 33); // odd size to test uneven split boundaries
        string zipPath = CreateZip("store_pieces.zip", CompressionLevel.NoCompression, "game.pkg", data);
        Assert.True(StoreZipRangeSource.TryCreate(zipPath, "game.pkg", out var store));

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("g1", store!);
        srv.RegisterPieces("g1", store!, 4);
        string manifest = Ps4Installer.BuildManifest(
            i => srv.UrlFor("127.0.0.1", RangeFileServer.PieceId("g1", i)),
            data.Length, 4, "AABBCCDD");
        srv.RegisterManifest("g1", manifest);
        srv.Start();

        // TotalBytes must NOT double-count piece slices when parent id is also registered.
        Assert.Equal(data.Length, srv.TotalBytes());

        string json = await _http.GetStringAsync(srv.ManifestUrlFor("127.0.0.1", "g1"));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(4, doc.RootElement.GetProperty("numberOfSplitFiles").GetInt32());
        Assert.Equal(data.Length, doc.RootElement.GetProperty("originalFileSize").GetInt64());

        // Download all 4 pieces concurrently and reassemble.
        var tasks = Enumerable.Range(0, 4).Select(i =>
            _http.GetByteArrayAsync(srv.UrlFor("127.0.0.1", RangeFileServer.PieceId("g1", i)))).ToArray();
        var pieces = await Task.WhenAll(tasks);
        var combined = pieces.SelectMany(p => p).ToArray();
        Assert.Equal(data, combined);
        await WaitIdleAsync(srv, "g1");
        Assert.Equal(data.Length - 1, srv.MaxEndOffsetServed("g1"));
        Assert.Equal(data.Length, srv.ServedFor("g1"));
        Assert.True(srv.IsTransferComplete("g1", data.Length));
    }

    // ---------------- StoreZipRangeSource ----------------

    [Fact]
    public async Task StoreZipRangeSource_DirectRangeServing_ZeroTempAndSfxFallback()
    {
        var data = MakeBytes(65536, 44);
        string storeZip = CreateZip("direct.zip", CompressionLevel.NoCompression, "game.pkg", data);
        string deflateZip = CreateZip("deflate_fb.zip", CompressionLevel.Optimal, "game.pkg", data);

        var settings = new AppSettings { ExtractArchiveToTemp = false };
        var storeEntry = new ArchiveEntryRef(storeZip, "game.pkg", ArchiveKind.Zip, new[] { storeZip });
        using var storeLease = ArchiveSourceFactory.Create(storeEntry, data.Length, settings);
        Assert.Equal(ArchiveServeMode.StoreDirect, storeLease.Mode);

        // Deflate ZIP must fall back cleanly to LiveStream with SplitCount = 1.
        var deflateEntry = new ArchiveEntryRef(deflateZip, "game.pkg", ArchiveKind.Zip, new[] { deflateZip });
        using var deflateLease = ArchiveSourceFactory.Create(deflateEntry, data.Length, settings);
        Assert.Equal(ArchiveServeMode.LiveStream, deflateLease.Mode);
        Assert.Equal(1, deflateLease.RecommendedSplitCount);

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("s1", storeLease.Source);
        srv.Start();
        string url = srv.UrlForPkg("127.0.0.1", "s1");

        // HEAD check
        using (var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(data.Length, head.Content.Headers.ContentLength);
            Assert.Contains("bytes", head.Headers.AcceptRanges);
        }

        // Suffix range
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Add("Range", "bytes=-500");
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            Assert.Equal(data.AsSpan(data.Length - 500).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }

        // Open-ended range
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Add("Range", "bytes=65000-");
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            Assert.Equal(data.AsSpan(65000).ToArray(), await resp.Content.ReadAsByteArrayAsync());
        }

        // Unsatisfiable range
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Add("Range", $"bytes={data.Length}-");
            using var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, resp.StatusCode);
        }
    }

    // ---------------- StreamingArchiveRangeSource ----------------

    [Fact]
    public async Task StreamingArchiveRangeSource_ServesZip7zRarMultipartAndEncrypted_ZeroTemp()
    {
        var data = BuildCompressiblePattern(128 * 1024);
        string zipPath = CreateZip("stream.zip", CompressionLevel.Optimal, "g.pkg", data);
        string szPath = CreateSevenZip("stream.7z", "g.pkg", data);

        var cases = new List<(string Label, ArchiveEntryRef Entry, long Size, string? Password)>
        {
            ("zip", new ArchiveEntryRef(zipPath, "g.pkg", ArchiveKind.Zip, new[] { zipPath }), data.Length, null),
            ("7z", new ArchiveEntryRef(szPath, "g.pkg", ArchiveKind.SevenZip, new[] { szPath }), data.Length, null),
        };

        // Add committed RAR5, multipart RAR5, encrypted RAR5, and encrypted 7z fixtures.
        foreach (var (fix, pwd) in new[]
        {
            ("ps4_single.rar", (string?)null),
            ("multipart.part1.rar", null),
            ("encrypted_header.rar", "secret123"),
            ("encrypted_header.7z", "secret123"),
        })
        {
            var inspected = GameReader.ReadArchive(FixturePath(fix), password: pwd);
            Assert.Equal(ArchiveStatus.Ok, inspected.Status);
            var e = inspected.Entries[0];
            cases.Add((fix, new ArchiveEntryRef(e.ArchivePath, e.EntryKey, e.Kind, e.VolumePaths), e.UncompressedSize, pwd));
        }

        var settings = new AppSettings { ExtractArchiveToTemp = false };
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.Start();

        int idx = 0;
        foreach (var (label, entry, size, pwd) in cases)
        {
            string id = $"st{idx++}";
            using var lease = ArchiveSourceFactory.Create(entry, size, settings, password: pwd);
            Assert.Equal(ArchiveServeMode.LiveStream, lease.Mode);
            Assert.Equal(1, lease.RecommendedSplitCount);

            srv.RegisterSource(id, lease.Source);
            var got = await _http.GetByteArrayAsync(srv.UrlForPkg("127.0.0.1", id));
            Assert.Equal(size, got.Length);
            if (label is "zip" or "7z")
                Assert.Equal(data, got);
            else
                Assert.Equal(new byte[] { 0x7F, (byte)'C', (byte)'N', (byte)'T' }, got.AsSpan(0, 4).ToArray());

            srv.UnregisterSource(id);
        }
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_WarmUpAndReadWarmPkgInfo_ZeroExtraDecompression()
    {
        var pkg = BuildPs4Pkg("Warm Stream Game", "CUSA88888", "UP0001-CUSA88888_00-WARMSTREAMGAME01", "gp", digestSeed: 12, totalSize: 128 * 1024);
        string szPath = CreateSevenZip("warm.7z", "warm.pkg", pkg);
        var entry = new ArchiveEntryRef(szPath, "warm.pkg", ArchiveKind.SevenZip, new[] { szPath });

        using var src = new StreamingArchiveRangeSource(entry, pkg.Length, prefixCapacityBytes: 32 * 1024, ringCapacityBytes: 64 * 1024);
        await src.WarmUpPrefixAsync();

        // Both ReadWarmPkgInfo() and PkgReader.Read(source.OpenAt(0), source.Length) read real metadata from RAM.
        var info1 = src.ReadWarmPkgInfo();
        Assert.NotNull(info1);
        Assert.Equal("Warm Stream Game", info1!.Title);
        Assert.Equal("gp", info1.ContentType);
        Assert.Equal(64, info1.Digest.Length);
        Assert.NotNull(info1.IconData);

        using (var s0 = src.OpenAt(0))
        {
            var info2 = PkgReader.Read(s0, src.Length);
            Assert.NotNull(info2);
            Assert.Equal(info1.Digest, info2!.Digest);
            Assert.Equal(pkg.Length, info2.PackageSize);
        }

        // Now read entire file to EOF, then re-read offset 0 from pinned prefix with ZERO reopens.
        byte[] all = new byte[pkg.Length];
        using (var s = src.OpenAt(0))
            await s.ReadExactlyAsync(all);
        Assert.Equal(pkg, all);

        byte[] headAgain = new byte[16 * 1024];
        using (var s = src.OpenAt(0))
            await s.ReadExactlyAsync(headAgain);
        Assert.Equal(pkg.AsSpan(0, headAgain.Length).ToArray(), headAgain);
        Assert.Equal(0, src.ReopenCount);
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_RingBufferBackpressure_EvictionSafety_AndCleanDispose()
    {
        var data = BuildCompressiblePattern(1536 * 1024); // 1.5 MiB
        string zipPath = CreateZip("bp.zip", CompressionLevel.Optimal, "big.pkg", data);
        var entry = new ArchiveEntryRef(zipPath, "big.pkg", ArchiveKind.Zip, new[] { zipPath });

        const int prefixCap = 64 * 1024;
        const int ringCap = 128 * 1024;

        using (var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: prefixCap, ringCapacityBytes: ringCap))
        {
            await src.WarmUpPrefixAsync();
            // Let decompressor hit ring backpressure while no stream reader has passed prefix.
            await Task.Delay(150);
            long decompAtPause = src.BytesDecompressed;
            Assert.True(decompAtPause <= prefixCap + ringCap + 64 * 1024,
                $"Expected backpressure bound <= {prefixCap + ringCap + 64 * 1024}, got {decompAtPause}");

            // Open two concurrent readers at 100 KiB and 180 KiB (both inside ring).
            using var r1 = src.OpenAt(100 * 1024);
            using var r2 = src.OpenAt(180 * 1024);

            // Reader 2 advances slightly while reader 1 sits at 100 KiB -> 100 KiB must NOT be evicted.
            var r2Head = new byte[8192];
            await r2.ReadExactlyAsync(r2Head);
            Assert.Equal(data.AsSpan(180 * 1024, 8192).ToArray(), r2Head);
            await Task.Delay(50);
            Assert.True(src.RingStartOffset <= 100 * 1024,
                $"Ring evicted active reader! RingStart={src.RingStartOffset}");

            // Reader 1 reads its exact bytes and disposes cleanly.
            var r1Head = new byte[8192];
            await r1.ReadExactlyAsync(r1Head);
            Assert.Equal(data.AsSpan(100 * 1024, 8192).ToArray(), r1Head);
        }

        // Source disposed -> file handle MUST be released immediately.
        File.Delete(zipPath);
        Assert.False(File.Exists(zipPath));
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_BackwardSeekBehindRingWindow_TransparentlyReopens()
    {
        var data = BuildCompressiblePattern(512 * 1024);
        string zipPath = CreateZip("reopen.zip", CompressionLevel.Optimal, "r.pkg", data);
        var entry = new ArchiveEntryRef(zipPath, "r.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(entry, data.Length, prefixCapacityBytes: 64 * 1024, ringCapacityBytes: 128 * 1024);

        // Read all the way to EOF so ring window moves far past 100 KiB.
        byte[] all = new byte[data.Length];
        using (var s = src.OpenAt(0))
            await s.ReadExactlyAsync(all);
        Assert.Equal(data, all);
        Assert.True(src.RingStartOffset > 100 * 1024);

        // Open behind the ring window -> triggers transparent reopen & fast-forward.
        byte[] slice = new byte[16 * 1024];
        using (var s2 = src.OpenAt(100 * 1024))
            await s2.ReadExactlyAsync(slice);

        Assert.Equal(data.AsSpan(100 * 1024, slice.Length).ToArray(), slice);
        Assert.Equal(1, src.ReopenCount);
    }

    // ---------------- ArchiveCacheManager (opt-in temp cache) ----------------

    [Fact]
    public async Task ArchiveCacheManager_SingleFlightConcurrency_FreeSpace_AndCleanup()
    {
        var data = BuildCompressiblePattern(256 * 1024);
        string zipPath = CreateZip("cache.zip", CompressionLevel.Optimal, "c.pkg", data);
        string cacheDir = Path.Combine(_dir, "cache_tmp");
        var entry = new ArchiveEntryRef(zipPath, "c.pkg", ArchiveKind.Zip, new[] { zipPath });

        // Free-space rejection check.
        using (var lowSpaceMgr = new ArchiveCacheManager(cacheDir, _ => 1024))
        {
            Assert.Throws<InsufficientDiskSpaceException>(() => lowSpaceMgr.Acquire(entry, data.Length));
        }

        // Single-flight concurrent HTTP Range test (8 concurrent readers -> 1 extraction).
        using (var mgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024))
        {
            using (var lease = mgr.Acquire(entry, data.Length))
            {
                int port = AllocPort();
                using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
                srv.RegisterSource("c1", lease.Source);
                srv.Start();
                string url = srv.UrlFor("127.0.0.1", "c1");

                int chunk = data.Length / 8;
                var tasks = Enumerable.Range(0, 8).Select(async i =>
                {
                    int start = i * chunk;
                    int end = i == 7 ? data.Length - 1 : start + chunk - 1;
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new RangeHeaderValue(start, end);
                    using var resp = await _http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    Assert.Equal(data.AsSpan(start, end - start + 1).ToArray(), bytes);
                }).ToArray();

                await Task.WhenAll(tasks);
                Assert.Equal(1, mgr.TotalExtractionsStarted);
            }

            // Last lease disposed -> temp file must be deleted immediately.
            Assert.True(!Directory.Exists(cacheDir) || Directory.GetFiles(cacheDir, "*.pkg.tmp").Length == 0);
        }

        // Orphan sweep test.
        Directory.CreateDirectory(cacheDir);
        string orphan = Path.Combine(cacheDir, "stale.pkg.tmp");
        await File.WriteAllBytesAsync(orphan, new byte[] { 1, 2, 3 });
        ArchiveCacheManager.CleanupOrphans(cacheDir);
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public async Task RangeFileServer_Ps4NexHenSimulation_HeadProbesDisconnectThenSequentialEof()
    {
        var pkg = BuildPs4Pkg("nexHEN Live Test", "CUSA70001", "UP0001-CUSA70001_00-NEXHENLIVETEST01", "gd", digestSeed: 21, totalSize: 256 * 1024);
        string zipPath = CreateZip("nexhen_deflate.zip", CompressionLevel.Optimal, "nexhen.pkg", pkg);
        string szPath = CreateSevenZip("nexhen_lzma2.7z", "nexhen.pkg", pkg);
        string isolatedTemp = Path.Combine(_dir, "nexhen_must_stay_empty");

        var settings = new AppSettings { ExtractArchiveToTemp = false, TempDir = isolatedTemp };
        var cases = new[]
        {
            new ArchiveEntryRef(zipPath, "nexhen.pkg", ArchiveKind.Zip, new[] { zipPath }),
            new ArchiveEntryRef(szPath, "nexhen.pkg", ArchiveKind.SevenZip, new[] { szPath }),
        };

        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.Start();

        int idx = 0;
        foreach (var entry in cases)
        {
            string id = $"lib-nexhen{idx++}";
            using var lease = ArchiveSourceFactory.Create(entry, pkg.Length, settings);
            Assert.Equal(ArchiveServeMode.LiveStream, lease.Mode);
            Assert.Equal(1, lease.RecommendedSplitCount);

            await lease.StreamingSource!.WarmUpPrefixAsync();
            var warmInfo = lease.StreamingSource.ReadWarmPkgInfo();
            Assert.NotNull(warmInfo);
            Assert.Equal("nexHEN Live Test", warmInfo!.Title);
            Assert.Equal("UP0001-CUSA70001_00-NEXHENLIVETEST01", warmInfo.ContentId);
            Assert.Equal(64, warmInfo.Digest.Length);
            Assert.NotNull(warmInfo.IconData);

            srv.RegisterSource(id, lease.Source);
            string url = srv.UrlForPkg("127.0.0.1", id);
            Assert.EndsWith($"/pkg/{id}.pkg", url);

            // 1) HEAD /pkg/{id}.pkg
            using (var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)))
            {
                Assert.Equal(HttpStatusCode.OK, head.StatusCode);
                Assert.Equal(pkg.Length, head.Content.Headers.ContentLength);
                Assert.Contains("bytes", head.Headers.AcceptRanges);
            }

            // 2) Early header probe (bytes=0-65535) with immediate disconnect (Connection: close).
            using (var probeClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Range = new RangeHeaderValue(0, 65535);
                req.Headers.ConnectionClose = true;
                using var resp = await probeClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                var part = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(pkg.AsSpan(0, 65536).ToArray(), part);
            }
            Assert.False(srv.IsTransferComplete(id, pkg.Length));

            // 3) Early digest probe (bytes=4064-4095, CNT+0xFE0..0xFFF) with immediate disconnect.
            using (var probeClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Range = new RangeHeaderValue(0xFE0, 0xFFF);
                req.Headers.ConnectionClose = true;
                using var resp = await probeClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                var digest = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(pkg.AsSpan(0xFE0, 32).ToArray(), digest);
            }
            Assert.False(srv.IsTransferComplete(id, pkg.Length));
            Assert.Equal(0, lease.StreamingSource.ReopenCount);

            // 4) Full sequential GET /pkg/{id}.pkg (0 to EOF).
            var full = await _http.GetByteArrayAsync(url);
            Assert.Equal(pkg, full);
            await WaitIdleAsync(srv, id);
            Assert.Equal(pkg.Length - 1, srv.MaxEndOffsetServed(id));
            Assert.Equal(0, srv.ActiveRequestsFor(id));
            Assert.True(srv.IsTransferComplete(id, pkg.Length));
            Assert.Equal(0, lease.StreamingSource.ReopenCount);
            Assert.False(Directory.Exists(isolatedTemp));

            srv.UnregisterSource(id);
        }
    }
}
