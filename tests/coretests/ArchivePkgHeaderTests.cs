using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using LoopDPI.Core;
using SharpCompress.Common;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchivePkgHeaderTests : IDisposable
{
    private readonly string _dir;

    public ArchivePkgHeaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_pkghdr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    // ---------------- synthetic PKG builders ----------------

    private static void W16(byte[] b, int o, ushort v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
    }

    private static void W32LE(byte[] b, int o, uint v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
        b[o + 2] = (byte)(v >> 16);
        b[o + 3] = (byte)(v >> 24);
    }

    private static void W32BE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }

    private static void W64LE(byte[] b, int o, ulong v)
    {
        for (int i = 0; i < 8; i++)
            b[o + i] = (byte)(v >> (8 * i));
    }

    private static byte[] FakePng() =>
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 };

    private static byte[] BuildSfo(params (string Key, string Value)[] items)
    {
        int count = items.Length;
        int entryEnd = 0x14 + count * 0x10;
        var keyBytes = new List<byte>();
        var keyOff = new List<int>();
        foreach (var (k, _) in items)
        {
            keyOff.Add(keyBytes.Count);
            keyBytes.AddRange(Encoding.ASCII.GetBytes(k));
            keyBytes.Add(0);
        }
        while (keyBytes.Count % 4 != 0) keyBytes.Add(0);
        int keyTab = entryEnd;
        int dataTab = keyTab + keyBytes.Count;
        var dataBytes = new List<byte>();
        var dataOff = new List<int>();
        foreach (var (_, v) in items)
        {
            dataOff.Add(dataBytes.Count);
            dataBytes.AddRange(Encoding.UTF8.GetBytes(v));
            dataBytes.Add(0);
            while (dataBytes.Count % 4 != 0) dataBytes.Add(0);
        }
        byte[] sfo = new byte[dataTab + dataBytes.Count];
        sfo[1] = (byte)'P';
        sfo[2] = (byte)'S';
        sfo[3] = (byte)'F';
        W32LE(sfo, 4, 0x101);
        W32LE(sfo, 8, (uint)keyTab);
        W32LE(sfo, 12, (uint)dataTab);
        W32LE(sfo, 16, (uint)count);
        for (int i = 0; i < count; i++)
        {
            int o = 0x14 + i * 0x10;
            W16(sfo, o, (ushort)keyOff[i]);
            W16(sfo, o + 2, 0x0204);
            uint len = (uint)Encoding.UTF8.GetByteCount(items[i].Value) + 1;
            W32LE(sfo, o + 4, len);
            W32LE(sfo, o + 8, len);
            W32LE(sfo, o + 12, (uint)dataOff[i]);
        }
        keyBytes.CopyTo(sfo, keyTab);
        dataBytes.CopyTo(sfo, dataTab);
        return sfo;
    }

    private sealed record CntEntry(uint Id, string Name, uint Flags, byte[] Data);

    private static byte[] BuildCnt(string contentId, uint contentFlags, byte digestSeed, params CntEntry[] entries)
    {
        const int headerSize = 0x5A0;
        int count = entries.Length + 1;
        int tableOff = headerSize;
        int tableSize = count * 0x20;
        var nt = new List<byte>();
        var nameOff = new List<int>();
        foreach (var e in entries)
        {
            nameOff.Add(nt.Count);
            nt.AddRange(Encoding.ASCII.GetBytes(e.Name));
            nt.Add(0);
        }
        int ntOff = tableOff + tableSize;
        int dataStart = ntOff + nt.Count;
        var data = new List<byte>();
        var dataOff = new List<uint>();
        foreach (var e in entries)
        {
            dataOff.Add((uint)data.Count);
            data.AddRange(e.Data);
            while (data.Count % 16 != 0) data.Add(0);
        }
        int total = Math.Max(dataStart + data.Count, 0xFE0 + 32);
        byte[] pkg = new byte[total];
        pkg[0] = 0x7F;
        pkg[1] = (byte)'C';
        pkg[2] = (byte)'N';
        pkg[3] = (byte)'T';
        W32BE(pkg, 0x10, (uint)count);
        W32BE(pkg, 0x18, (uint)tableOff);
        byte[] cid = Encoding.ASCII.GetBytes(contentId);
        Array.Copy(cid, 0, pkg, 0x40, Math.Min(cid.Length, 0x30));
        W32BE(pkg, 0x78, contentFlags);

        int o = tableOff;
        W32BE(pkg, o, 0x0200);
        W32BE(pkg, o + 4, 0);
        W32BE(pkg, o + 8, 0);
        W32BE(pkg, o + 0x10, (uint)ntOff);
        W32BE(pkg, o + 0x14, (uint)nt.Count);
        o += 0x20;
        for (int i = 0; i < entries.Length; i++)
        {
            W32BE(pkg, o, entries[i].Id);
            W32BE(pkg, o + 4, (uint)nameOff[i]);
            W32BE(pkg, o + 8, entries[i].Flags);
            W32BE(pkg, o + 0x10, (uint)(dataStart + dataOff[i]));
            W32BE(pkg, o + 0x14, (uint)entries[i].Data.Length);
            o += 0x20;
        }
        nt.CopyTo(pkg, ntOff);
        data.CopyTo(pkg, dataStart);
        for (int i = 0; i < 32; i++) pkg[0xFE0 + i] = (byte)(i + digestSeed);
        return pkg;
    }

    private static byte[] BuildPs4Pkg(string title, string titleId, string contentId, string category = "gd", string version = "01.00", byte digestSeed = 1) =>
        BuildCnt(contentId, 0, digestSeed,
            new CntEntry(0x1000, "param.sfo", 0, BuildSfo(
                ("TITLE", title),
                ("CONTENT_ID", contentId),
                ("TITLE_ID", titleId),
                ("CATEGORY", category),
                ("APP_VER", version))),
            new CntEntry(0x1200, "icon0.png", 0, FakePng()));

    private static byte[] BuildPs5Pkg(string magic, long embOffsetField, long embOffset, string title, string titleId, string contentId, string version, bool isUpdate = false)
    {
        string origin = isUpdate ? ",\"originContentVersion\":\"01.000.000\"" : "";
        string json = $"{{\"titleId\":\"{titleId}\",\"contentId\":\"{contentId}\",\"contentVersion\":\"{version}\"{origin}," +
                      $"\"localizedParameters\":{{\"defaultLanguage\":\"en-US\",\"en-US\":{{\"titleName\":\"{title}\"}}}}}}";
        byte[] cnt = BuildCnt(contentId, isUpdate ? 0x4A420000u : 0u, 9,
            new CntEntry(0x2000, "param.json", 0, Encoding.UTF8.GetBytes(json)),
            new CntEntry(0x1200, "icon0.png", 0, FakePng()));
        byte[] pkg = new byte[embOffset + cnt.Length];
        byte[] mg = Encoding.ASCII.GetBytes(magic);
        pkg[0] = 0x7F;
        pkg[1] = mg[0];
        pkg[2] = mg[1];
        pkg[3] = mg[2];
        W16(pkg, 6, 1);
        W64LE(pkg, (int)embOffsetField, (ulong)embOffset);
        Array.Copy(cnt, 0, pkg, embOffset, cnt.Length);
        return pkg;
    }

    // ---------------- non-seekable test streams ----------------

    private sealed class CountingNonSeekableStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _pos;

        public CountingNonSeekableStream(byte[] data, int maxChunk = int.MaxValue)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length)
                return 0;
            int take = Math.Min(Math.Min(count, _maxChunk), _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, take);
            _pos += take;
            BytesRead += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---------------- PrefixBufferedSeekStream tests ----------------

    [Fact]
    public void PrefixBufferedSeekStream_FailFast_OnSeekOriginEnd_ReadsZeroBytes()
    {
        var inner = new CountingNonSeekableStream(new byte[1024]);
        using var prefix = new PrefixBufferedSeekStream(inner, declaredLength: 50L * 1024 * 1024 * 1024, maxBufferBytes: 64 * 1024);

        var ex1 = Assert.ThrowsAny<IOException>(() => prefix.Seek(0, SeekOrigin.End));
        Assert.Equal("PrefixBudgetExceededException", ex1.GetType().Name);
        Assert.True(prefix.BudgetExceeded);
        Assert.Equal(0, inner.BytesRead);

        var ex2 = Assert.ThrowsAny<IOException>(() => prefix.Seek(-64, SeekOrigin.End));
        Assert.Equal("PrefixBudgetExceededException", ex2.GetType().Name);
        Assert.Equal(0, inner.BytesRead);
    }

    [Fact]
    public void PrefixBufferedSeekStream_FailFast_OnReadExceedingCap_DoesNotDrain()
    {
        var inner = new CountingNonSeekableStream(new byte[256 * 1024]);
        using var prefix = new PrefixBufferedSeekStream(inner, declaredLength: 10L * 1024 * 1024, maxBufferBytes: 64 * 1024);

        var first = new byte[128];
        Assert.Equal(128, prefix.Read(first, 0, first.Length));
        Assert.Equal(128, inner.BytesRead);

        // Jump to 60 KiB and attempt to read 8 KiB (68 KiB > 64 KiB cap).
        prefix.Seek(60 * 1024, SeekOrigin.Begin);
        var buf = new byte[8 * 1024];
        var ex = Assert.ThrowsAny<IOException>(() => prefix.Read(buf, 0, buf.Length));
        Assert.Equal("PrefixBudgetExceededException", ex.GetType().Name);
        Assert.True(prefix.BudgetExceeded);
        // Must NOT have drained the 60 KiB gap.
        Assert.Equal(128, inner.BytesRead);
    }

    [Fact]
    public void PrefixBufferedSeekStream_BackwardSeek_ServesFromRamWithoutReReading()
    {
        var data = new byte[8192];
        new Random(42).NextBytes(data);
        var inner = new CountingNonSeekableStream(data);
        using var prefix = new PrefixBufferedSeekStream(inner, declaredLength: data.Length, maxBufferBytes: 64 * 1024);

        var a = new byte[4096];
        var b = new byte[4096];
        Assert.Equal(4096, prefix.Read(a, 0, a.Length));
        Assert.Equal(4096, inner.BytesRead);

        prefix.Seek(0, SeekOrigin.Begin);
        Assert.Equal(4096, prefix.Read(b, 0, b.Length));
        Assert.Equal(4096, inner.BytesRead);
        Assert.Equal(a, b);
    }

    // ---------------- PkgReader.ReadHeaderPrefix tests ----------------

    [Fact]
    public void PkgReader_ReadHeaderPrefix_HandlesChunkedPartialReads_Ps4AndPs5()
    {
        const long fakeArchiveSize = 10_000_000_000L;

        var ps4Bytes = BuildPs4Pkg("Chunked PS4", "CUSA55555", "UP0001-CUSA55555_00-CHUNKEDTEST00001", "gd", "01.23", digestSeed: 5);
        using (var ps4Stream = new CountingNonSeekableStream(ps4Bytes, maxChunk: 13))
        {
            var info = PkgReader.ReadHeaderPrefix(ps4Stream, fakeArchiveSize);
            Assert.NotNull(info);
            Assert.Equal("Chunked PS4", info!.Title);
            Assert.Equal("CUSA55555", info.TitleId);
            Assert.Equal("UP0001-CUSA55555_00-CHUNKEDTEST00001", info.ContentId);
            Assert.Equal("01.23", info.Version);
            Assert.Equal("PS4", info.Platform);
            Assert.Equal(fakeArchiveSize, info.PackageSize);
            Assert.Equal(64, info.Digest.Length);
            Assert.NotNull(info.IconData);
            Assert.Equal(0x89, info.IconData![0]);
            Assert.Equal(0x50, info.IconData[1]);
        }

        var ps5Bytes = BuildPs5Pkg("FIH", 0x58, 0x1000, "Chunked PS5", "PPSA55555", "UP0001-PPSA55555_00-CHUNKEDPS5000001", "01.000.002");
        using (var ps5Stream = new CountingNonSeekableStream(ps5Bytes, maxChunk: 13))
        {
            var info = PkgReader.ReadHeaderPrefix(ps5Stream, fakeArchiveSize);
            Assert.NotNull(info);
            Assert.Equal("Chunked PS5", info!.Title);
            Assert.Equal("PPSA55555", info.TitleId);
            Assert.Equal("PS5", info.Platform);
            Assert.Equal(fakeArchiveSize, info.PackageSize);
            Assert.NotNull(info.IconData);
        }
    }

    [Fact]
    public void PkgReader_ReadHeaderPrefix_FarOffsetLih_FailsFastWithoutDraining()
    {
        // LIH header claiming CNT lives at 32 MiB.
        byte[] lih = new byte[4096];
        lih[0] = 0x7F;
        lih[1] = (byte)'L';
        lih[2] = (byte)'I';
        lih[3] = (byte)'H';
        W16(lih, 6, 1);
        W64LE(lih, 0x30, 32UL * 1024 * 1024);

        var inner = new CountingNonSeekableStream(lih, maxChunk: 16);
        var info = PkgReader.ReadHeaderPrefix(inner, uncompressedSize: 64L * 1024 * 1024, maxReadBytes: 64 * 1024);
        Assert.Null(info);
        Assert.True(inner.BytesRead <= 256, $"Expected fail-fast read <= 256 bytes, got {inner.BytesRead}");
    }

    // ---------------- StoreZipOffsetResolver tests ----------------

    [Fact]
    public void StoreZipOffsetResolver_ResolvesStoreEntry_RejectsDeflateAndBadSfx()
    {
        // Place CNT at 2 MiB — far past a 64 KiB prefix cap — to prove the Store fast path seeks directly.
        byte[] farFih = BuildPs5Pkg("FIH", 0x58, 2 * 1024 * 1024, "Far Offset PS5", "PPSA77777",
            "UP0001-PPSA77777_00-FAROFFSETPS50001", "01.000.001");

        string storeZip = Path.Combine(_dir, "far_store.zip");
        using (var fs = new FileStream(storeZip, FileMode.Create, FileAccess.ReadWrite))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("games/far.pkg", CompressionLevel.NoCompression);
            using var es = e.Open();
            es.Write(farFih, 0, farFih.Length);
        }

        Assert.True(StoreZipOffsetResolver.TryResolveStoreEntry(storeZip, "games/far.pkg", out var loc));
        Assert.Equal(farFih.Length, loc.UncompressedSize);

        var res = GameReader.ReadArchive(storeZip, maxHeaderReadBytes: 64 * 1024);
        Assert.Equal(ArchiveStatus.Ok, res.Status);
        Assert.Single(res.Entries);
        Assert.Equal("Far Offset PS5", res.Entries[0].PkgInfo!.Title);
        Assert.Equal("PPSA77777", res.Entries[0].PkgInfo!.TitleId);
        Assert.Equal(farFih.Length, res.Entries[0].PkgInfo!.PackageSize);
        Assert.NotNull(res.Entries[0].PkgInfo!.IconData);

        // Deflate ZIP must be rejected by StoreZipOffsetResolver.
        string deflateZip = Path.Combine(_dir, "deflate.zip");
        using (var fs = new FileStream(deflateZip, FileMode.Create, FileAccess.ReadWrite))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("games/far.pkg", CompressionLevel.Optimal);
            using var es = e.Open();
            es.Write(farFih, 0, farFih.Length);
        }
        Assert.False(StoreZipOffsetResolver.TryResolveStoreEntry(deflateZip, "games/far.pkg", out _));

        // Corrupt prefix / broken local header must fail cleanly without throwing.
        byte[] rawZip = File.ReadAllBytes(storeZip);
        var corruptLfh = (byte[])rawZip.Clone();
        corruptLfh[0] = 0xDE;
        corruptLfh[1] = 0xAD;
        using (var ms = new MemoryStream(corruptLfh))
            Assert.False(StoreZipOffsetResolver.TryResolveStoreEntry(ms, "games/far.pkg", out _));

        var badPrefixed = new byte[128 + rawZip.Length];
        Array.Copy(rawZip, 0, badPrefixed, 128, rawZip.Length);
        // Zero out local file header signature at shifted offset to simulate invalid layout.
        badPrefixed[128] = 0;
        using (var ms = new MemoryStream(badPrefixed))
            Assert.False(StoreZipOffsetResolver.TryResolveStoreEntry(ms, "games/far.pkg", out _));
    }

    // ---------------- End-to-end ReadArchive header parsing ----------------

    [Fact]
    public void ReadArchive_ParsesRealHeadersAndIcons_ZipDeflate_And_7z()
    {
        var ps4 = BuildPs4Pkg("Deflate PS4", "CUSA33333", "UP0001-CUSA33333_00-DEFLATEPS4000001", "gd", "01.02", digestSeed: 3);
        var ps5 = BuildPs5Pkg("FIH", 0x58, 0x1000, "Deflate PS5", "PPSA33333", "UP0001-PPSA33333_00-DEFLATEPS5000001", "01.000.005");
        var ps5Upd = BuildPs5Pkg("LIH", 0x30, 0x1000, "Deflate PS5 Update", "PPSA33333", "UP0001-PPSA33333_00-DEFLATEPS5000001", "01.000.006", isUpdate: true);

        string zipPath = Path.Combine(_dir, "headers_deflate.zip");
        using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in new[] { ("a.pkg", ps4), ("b.pkg", ps5), ("c.pkg", ps5Upd) })
            {
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var es = e.Open();
                es.Write(bytes, 0, bytes.Length);
            }
        }

        var zr = GameReader.ReadArchive(zipPath);
        Assert.Equal(ArchiveStatus.Ok, zr.Status);
        Assert.Equal(3, zr.Entries.Count);

        var e0 = zr.Entries[0].PkgInfo!;
        Assert.Equal("Deflate PS4", e0.Title);
        Assert.Equal("CUSA33333", e0.TitleId);
        Assert.Equal("01.02", e0.Version);
        Assert.Equal(64, e0.Digest.Length);
        Assert.NotNull(e0.IconData);
        Assert.Equal(ps4.Length, e0.PackageSize);

        var e1 = zr.Entries[1].PkgInfo!;
        Assert.Equal("Deflate PS5", e1.Title);
        Assert.Equal("PPSA33333", e1.TitleId);
        Assert.Equal("PS5", e1.Platform);
        Assert.NotNull(e1.IconData);

        var e2 = zr.Entries[2].PkgInfo!;
        Assert.Equal("Deflate PS5 Update", e2.Title);
        Assert.Equal("gp", e2.ContentType);
        Assert.Contains("Update", e2.Description);

        string szPath = Path.Combine(_dir, "headers.7z");
        using (var fs = new FileStream(szPath, FileMode.Create, FileAccess.ReadWrite))
        using (var w = SevenZipWriter.OpenWriter(fs, new SevenZipWriterOptions(CompressionType.LZMA2)))
        {
            using (var ms = new MemoryStream(ps4)) w.Write("ps4.pkg", ms, DateTime.UtcNow);
            using (var ms = new MemoryStream(ps5)) w.Write("ps5.pkg", ms, DateTime.UtcNow);
        }

        var sr = GameReader.ReadArchive(szPath);
        Assert.Equal(ArchiveStatus.Ok, sr.Status);
        Assert.Equal(2, sr.Entries.Count);
        Assert.Contains(sr.Entries, e => e.PkgInfo!.Title == "Deflate PS4" && e.PkgInfo.Digest.Length == 64 && e.PkgInfo.IconData != null);
        Assert.Contains(sr.Entries, e => e.PkgInfo!.Title == "Deflate PS5" && e.PkgInfo.IconData != null);
    }

    [Fact]
    public void ReadArchive_ParsesRealHeadersAndIcons_RarAndEncryptedFixtures()
    {
        var single = GameReader.ReadArchive(FixturePath("ps4_single.rar"));
        Assert.Equal(ArchiveStatus.Ok, single.Status);
        var si = single.Entries[0].PkgInfo!;
        Assert.Equal("Sample Game", si.Title);
        Assert.Equal("CUSA00001", si.TitleId);
        Assert.Equal("UP0001-CUSA00001_00-SAMPLEGAME000001", si.ContentId);
        Assert.Equal("01.00", si.Version);
        Assert.Equal("PS4", si.Platform);
        Assert.Equal(64, si.Digest.Length);
        Assert.NotNull(si.IconData);
        Assert.Equal(0x89, si.IconData![0]);
        Assert.Equal(0x50, si.IconData[1]);

        var multi = GameReader.ReadArchive(FixturePath("multi_pkg.rar"));
        Assert.Equal(ArchiveStatus.Ok, multi.Status);
        var basePkg = multi.Entries.Single(e => e.EntryKey == "base/CUSA00010_Base.pkg").PkgInfo!;
        var patchPkg = multi.Entries.Single(e => e.EntryKey == "update/CUSA00010_Patch.pkg").PkgInfo!;
        Assert.Equal("Base Game", basePkg.Title);
        Assert.Equal("gd", basePkg.ContentType);
        Assert.Equal("01.00", basePkg.Version);
        Assert.Equal("gp", patchPkg.ContentType);
        Assert.Equal("01.05", patchPkg.Version);
        Assert.Equal(64, patchPkg.Digest.Length);

        var mp = GameReader.ReadArchive(FixturePath("multipart.part1.rar"));
        Assert.Equal(ArchiveStatus.Ok, mp.Status);
        var mpi = mp.Entries[0].PkgInfo!;
        Assert.Equal("Split Game", mpi.Title);
        Assert.Equal("CUSA00002", mpi.TitleId);
        Assert.Equal(12000, mpi.PackageSize);
        Assert.Equal(64, mpi.Digest.Length);
        Assert.NotNull(mpi.IconData);

        foreach (var encFixture in new[] { "encrypted_content.rar", "encrypted_header.rar", "encrypted_content.7z", "encrypted_header.7z" })
        {
            var enc = GameReader.ReadArchive(FixturePath(encFixture), password: "secret123");
            Assert.Equal(ArchiveStatus.Ok, enc.Status);
            var ei = enc.Entries[0].PkgInfo!;
            Assert.Equal("Sample Game", ei.Title);
            Assert.Equal("UP0001-CUSA00001_00-SAMPLEGAME000001", ei.ContentId);
            Assert.Equal(64, ei.Digest.Length);
            Assert.NotNull(ei.IconData);
        }
    }

    [Fact]
    public void ReadArchive_SolidSevenZip_HandlesBudgetAndDeferredFlag()
    {
        // Build a solid 7z with two PKGs where entry 0 is larger than a small maxHeaderReadBytes budget.
        var first = BuildPs4Pkg("First Solid", "CUSA90001", "UP0001-CUSA90001_00-FIRSTSOLID000001", "gd", "01.00", 1);
        var paddedFirst = new byte[128 * 1024];
        Array.Copy(first, paddedFirst, first.Length);
        var second = BuildPs4Pkg("Second Solid", "CUSA90002", "UP0001-CUSA90002_00-SECONDSOLID00002", "gd", "01.00", 2);

        string szPath = Path.Combine(_dir, "solid_test.7z");
        using (var fs = new FileStream(szPath, FileMode.Create, FileAccess.ReadWrite))
        using (var w = SevenZipWriter.OpenWriter(fs, new SevenZipWriterOptions(CompressionType.LZMA2)))
        {
            using (var ms = new MemoryStream(paddedFirst)) w.Write("01_first.pkg", ms, DateTime.UtcNow);
            using (var ms = new MemoryStream(second)) w.Write("02_second.pkg", ms, DateTime.UtcNow);
        }

        // With 64 KiB budget: entry 0 still parses its header from the start of the stream;
        // if the 7z is marked solid, entry 1 (precedingBytes = 128 KiB > 64 KiB) is deferred.
        var res = GameReader.ReadArchive(szPath, maxHeaderReadBytes: 64 * 1024);
        Assert.Equal(ArchiveStatus.Ok, res.Status);
        Assert.Equal(2, res.Entries.Count);
        Assert.Equal("First Solid", res.Entries[0].PkgInfo!.Title);
        Assert.Equal(paddedFirst.Length, res.Entries[0].PkgInfo!.PackageSize);
        if (res.Entries[1].IsSolidDeferred)
            Assert.True(res.Entries[1].PkgInfo!.IsSolidDeferred);
        else
            Assert.Equal("Second Solid", res.Entries[1].PkgInfo!.Title);
    }
}
