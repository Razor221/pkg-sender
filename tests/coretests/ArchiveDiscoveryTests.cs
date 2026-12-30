using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LoopDPI.Core;
using SharpCompress.Common;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchiveDiscoveryTests : IDisposable
{
    private readonly string _dir;

    public ArchiveDiscoveryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_archtest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static byte[] MakeBytes(int length, int seed = 7)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private string CreateZip(string fileName, CompressionLevel level, params (string EntryPath, byte[] Content)[] entries)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (entryPath, content) in entries)
        {
            var e = zip.CreateEntry(entryPath, level);
            using var es = e.Open();
            es.Write(content, 0, content.Length);
        }
        return path;
    }

    private string CreateSevenZip(string fileName, params (string EntryPath, byte[] Content)[] entries)
    {
        string path = Path.Combine(_dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        var opts = new SevenZipWriterOptions(CompressionType.LZMA2);
        using var writer = SevenZipWriter.OpenWriter(fs, opts);
        foreach (var (entryPath, content) in entries)
        {
            using var ms = new MemoryStream(content);
            writer.Write(entryPath, ms, DateTime.UtcNow);
        }
        return path;
    }

    // ---------------- ArchivePathHelper ----------------

    [Fact]
    public void ArchivePathHelper_RoundTripsWindowsAndPosixVirtualPaths()
    {
        string winArchive = @"E:\Games\Bundle.rar";
        string winVirtual = ArchivePathHelper.MakeVirtualPath(winArchive, @"sub\game.pkg");
        Assert.True(ArchivePathHelper.TryParseVirtualPath(winVirtual, out var parsedArchive, out var parsedEntry));
        Assert.Equal(winArchive, parsedArchive);
        Assert.Equal("sub/game.pkg", parsedEntry);
        Assert.True(ArchivePathHelper.IsVirtualPath(winVirtual));
        Assert.Equal(winArchive, ArchivePathHelper.GetPhysicalPath(winVirtual));

        string posixArchive = "/mnt/games/bundle.7z";
        string posixVirtual = ArchivePathHelper.MakeVirtualPath(posixArchive, "/update/patch.pkg");
        Assert.True(ArchivePathHelper.TryParseVirtualPath(posixVirtual, out parsedArchive, out parsedEntry));
        Assert.Equal(posixArchive, parsedArchive);
        Assert.Equal("update/patch.pkg", parsedEntry);

        Assert.False(ArchivePathHelper.TryParseVirtualPath(@"E:\Games\plain.pkg", out _, out _));
        Assert.False(ArchivePathHelper.IsVirtualPath(@"E:\Games\plain.pkg"));
        Assert.Equal(@"E:\Games\plain.pkg", ArchivePathHelper.GetPhysicalPath(@"E:\Games\plain.pkg"));
    }

    // ---------------- MultiVolumeStream ----------------

    [Fact]
    public void MultiVolumeStream_ReadsAcrossBoundariesAndHandlesEofSeek()
    {
        var a = MakeBytes(100, 1);
        var b = MakeBytes(150, 2);
        var c = MakeBytes(77, 3);
        var expected = a.Concat(b).Concat(c).ToArray();

        using var mvs = new MultiVolumeStream(new Stream[]
        {
            new MemoryStream(a),
            new MemoryStream(b),
            new MemoryStream(c),
        });

        Assert.Equal(expected.Length, mvs.Length);

        var full = new byte[expected.Length];
        int read = mvs.Read(full, 0, full.Length);
        Assert.Equal(expected.Length, read);
        Assert.Equal(expected, full);

        // Seek right across boundary a->b.
        mvs.Seek(80, SeekOrigin.Begin);
        var slice = new byte[120];
        Assert.Equal(120, mvs.Read(slice, 0, slice.Length));
        Assert.Equal(expected.AsSpan(80, 120).ToArray(), slice);

        // Seek using Current and End.
        Assert.Equal(expected.Length - 20, mvs.Seek(-20, SeekOrigin.End));
        var tail = new byte[40];
        Assert.Equal(20, mvs.Read(tail, 0, tail.Length));
        Assert.Equal(expected.AsSpan(expected.Length - 20, 20).ToArray(), tail.AsSpan(0, 20).ToArray());

        // Seeking exactly to Length (EOF) must succeed and return 0 bytes.
        Assert.Equal(expected.Length, mvs.Seek(expected.Length, SeekOrigin.Begin));
        Assert.Equal(0, mvs.Read(tail, 0, tail.Length));
    }

    // ---------------- ArchiveVolumeResolver ----------------

    [Fact]
    public void VolumeResolver_MixedCaseRarParts_SortNumericallyAndIgnoreNoise()
    {
        string sub = Path.Combine(_dir, "rar_mixed");
        Directory.CreateDirectory(sub);
        for (int i = 1; i <= 10; i++)
        {
            string name = i switch
            {
                1 => "Game.Part01.rar",
                2 => "GAME.PART02.RAR",
                10 => "game.part10.Rar",
                _ => $"game.part{i:00}.rar",
            };
            File.WriteAllBytes(Path.Combine(sub, name), new byte[] { 1 });
        }
        // Unrelated sibling files that must be ignored.
        File.WriteAllText(Path.Combine(sub, "game.nfo"), "info");
        File.WriteAllText(Path.Combine(sub, "game.sfv"), "crc");
        File.WriteAllText(Path.Combine(sub, "readme.txt"), "notes");
        File.WriteAllBytes(Path.Combine(sub, "other.part01.rar"), new byte[] { 1 });

        Assert.True(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "Game.Part01.rar")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "GAME.PART02.RAR")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "game.nfo")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "game.sfv")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "readme.txt")));

        var res = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(sub, "Game.Part01.rar"));
        Assert.Equal(ArchiveKind.Rar, res.Kind);
        Assert.True(res.IsMultiVolume);
        Assert.True(res.IsComplete);
        Assert.Equal(10, res.Volumes.Count);
        Assert.EndsWith("Game.Part01.rar", res.Volumes[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("GAME.PART02.RAR", res.Volumes[1], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("game.part10.Rar", res.Volumes[9], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VolumeResolver_OldStyleRar_MixedCaseAndPrimaryFilter()
    {
        string sub = Path.Combine(_dir, "rar_old");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(sub, "Dump.RAR"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(sub, "dump.R00"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(sub, "DUMP.r01"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(sub, "Dump.nfo"), "ignore");

        Assert.True(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "Dump.RAR")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "dump.R00")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "DUMP.r01")));

        var res = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(sub, "Dump.RAR"));
        Assert.Equal(ArchiveKind.Rar, res.Kind);
        Assert.True(res.IsMultiVolume);
        Assert.True(res.IsComplete);
        Assert.Equal(3, res.Volumes.Count);
        Assert.EndsWith("Dump.RAR", res.Volumes[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("dump.R00", res.Volumes[1], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("DUMP.r01", res.Volumes[2], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VolumeResolver_DetectsMissingPartAndSplit7zAndZipZ01()
    {
        string sub = Path.Combine(_dir, "gaps");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(sub, "a.part1.rar"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(sub, "a.part3.rar"), new byte[] { 1 });
        var gapRes = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(sub, "a.part1.rar"));
        Assert.False(gapRes.IsComplete);
        Assert.Contains("2", gapRes.MissingHint ?? "");

        File.WriteAllBytes(Path.Combine(sub, "b.7Z.001"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(sub, "b.7z.002"), new byte[] { 1 });
        Assert.True(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "b.7Z.001")));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(Path.Combine(sub, "b.7z.002")));
        var szRes = ArchiveVolumeResolver.ResolveVolumes(Path.Combine(sub, "b.7Z.001"));
        Assert.Equal(ArchiveKind.SevenZip, szRes.Kind);
        Assert.True(szRes.IsComplete);
        Assert.Equal(2, szRes.Volumes.Count);

        // .z01 must be classified as Zip, never Rar.
        string z01 = Path.Combine(sub, "c.z01");
        Assert.Equal(ArchiveKind.Zip, ArchiveVolumeResolver.DetectKindFromPath(z01));
        Assert.False(ArchiveVolumeResolver.IsPrimaryArchiveFile(z01));
    }

    // ---------------- Zip Discovery ----------------

    [Fact]
    public void ReadArchive_ZipStoreAndDeflate_MultiPkgNormalizedKeys()
    {
        var storeData = MakeBytes(4096, 11);
        var deflateData = new byte[8192]; // compressible zeros
        string storeZip = CreateZip("store.zip", CompressionLevel.NoCompression,
            ("CUSA11111_Game.pkg", storeData));
        string multiZip = CreateZip("multi.zip", CompressionLevel.Optimal,
            (@"base\CUSA22222_Base.pkg", deflateData),
            (@"dlc/CUSA22222_DLC.pkg", storeData),
            ("readme.txt", new byte[] { 1, 2, 3 }));

        var sRes = GameReader.ReadArchive(storeZip);
        Assert.Equal(ArchiveStatus.Ok, sRes.Status);
        Assert.Equal(ArchiveKind.Zip, sRes.Kind);
        Assert.Single(sRes.Entries);
        Assert.False(sRes.Entries[0].IsCompressed);
        Assert.Equal(storeData.Length, sRes.Entries[0].UncompressedSize);
        Assert.Equal("pkg", sRes.Entries[0].PkgInfo!.Format);
        Assert.Equal("CUSA11111", sRes.Entries[0].PkgInfo!.TitleId);

        var mRes = GameReader.ReadArchive(multiZip);
        Assert.Equal(ArchiveStatus.Ok, mRes.Status);
        Assert.Equal(2, mRes.Entries.Count);
        Assert.Equal("base/CUSA22222_Base.pkg", mRes.Entries[0].EntryKey);
        Assert.Equal("dlc/CUSA22222_DLC.pkg", mRes.Entries[1].EntryKey);
        Assert.True(mRes.Entries[0].IsCompressed);
        Assert.Equal(deflateData.Length, mRes.Entries[0].UncompressedSize);

        var all = GameReader.ReadAll(multiZip);
        Assert.Equal(2, all.Count);
        Assert.All(all, x => Assert.True(ArchivePathHelper.IsVirtualPath(x.VirtualPath)));
    }

    [Fact]
    public void ReadArchive_NoPkgFound()
    {
        string zip = CreateZip("empty_nopkg.zip", CompressionLevel.NoCompression,
            ("notes.txt", new byte[] { 65, 66, 67 }));
        var res = GameReader.ReadArchive(zip);
        Assert.Equal(ArchiveStatus.NoPkgFound, res.Status);
    }

    // ---------------- 7z Discovery (programmatic + encrypted fixtures) ----------------

    [Fact]
    public void ReadArchive_SevenZipSingleMultiAndSplit()
    {
        var p1 = MakeBytes(4096, 21);
        var p2 = MakeBytes(3072, 22);
        string sz = CreateSevenZip("bundle.7z",
            ("base/PPSA00100_Game.pkg", p1),
            ("upd/PPSA00100_Patch.pkg", p2));

        var res = GameReader.ReadArchive(sz);
        Assert.Equal(ArchiveStatus.Ok, res.Status);
        Assert.Equal(ArchiveKind.SevenZip, res.Kind);
        Assert.Equal(2, res.Entries.Count);
        Assert.Equal(p1.Length, res.Entries[0].UncompressedSize);
        Assert.Equal(p2.Length, res.Entries[1].UncompressedSize);

        // Split the .7z bytes across .7z.001 + .7z.002 and verify discovery.
        byte[] raw = File.ReadAllBytes(sz);
        int mid = raw.Length / 2;
        string splitDir = Path.Combine(_dir, "sz_split");
        Directory.CreateDirectory(splitDir);
        string part1 = Path.Combine(splitDir, "game.7z.001");
        File.WriteAllBytes(part1, raw.AsSpan(0, mid).ToArray());
        File.WriteAllBytes(Path.Combine(splitDir, "game.7z.002"), raw.AsSpan(mid).ToArray());

        var splitRes = GameReader.ReadArchive(part1);
        Assert.Equal(ArchiveStatus.Ok, splitRes.Status);
        Assert.Equal(2, splitRes.VolumePaths.Count);
        Assert.Equal(2, splitRes.Entries.Count);
    }

    [Theory]
    [InlineData("encrypted_content.7z")]
    [InlineData("encrypted_header.7z")]
    public void ReadArchive_SevenZipEncrypted_PasswordFlow(string fixture)
    {
        string path = FixturePath(fixture);
        Assert.True(File.Exists(path), $"Missing fixture: {path}");

        var noPwd = GameReader.ReadArchive(path);
        Assert.Equal(ArchiveStatus.PasswordRequired, noPwd.Status);

        var wrongPwd = GameReader.ReadArchive(path, password: "wrong");
        Assert.Equal(ArchiveStatus.WrongPassword, wrongPwd.Status);

        var ok = GameReader.ReadArchive(path, password: "secret123");
        Assert.Equal(ArchiveStatus.Ok, ok.Status);
        Assert.Single(ok.Entries);
        Assert.Equal("CUSA00001_Sample.pkg", ok.Entries[0].EntryFileName);
    }

    // ---------------- RAR Discovery (committed deterministic fixtures) ----------------

    [Fact]
    public void ReadArchive_RarSingleMultiAndMultipart()
    {
        var single = GameReader.ReadArchive(FixturePath("ps4_single.rar"));
        Assert.Equal(ArchiveStatus.Ok, single.Status);
        Assert.Equal(ArchiveKind.Rar, single.Kind);
        Assert.Single(single.Entries);
        Assert.Equal("CUSA00001", single.Entries[0].PkgInfo!.TitleId);

        var multi = GameReader.ReadArchive(FixturePath("multi_pkg.rar"));
        Assert.Equal(ArchiveStatus.Ok, multi.Status);
        Assert.Equal(2, multi.Entries.Count);
        Assert.Contains(multi.Entries, e => e.EntryKey == "base/CUSA00010_Base.pkg");
        Assert.Contains(multi.Entries, e => e.EntryKey == "update/CUSA00010_Patch.pkg");

        var mp = GameReader.ReadArchive(FixturePath("multipart.part1.rar"));
        Assert.Equal(ArchiveStatus.Ok, mp.Status);
        Assert.Equal(2, mp.VolumePaths.Count);
        Assert.Single(mp.Entries);
        Assert.Equal(12000, mp.Entries[0].UncompressedSize);

        // Missing part2 -> IncompleteVolumes
        string partialDir = Path.Combine(_dir, "rar_incomplete");
        Directory.CreateDirectory(partialDir);
        string onlyPart1 = Path.Combine(partialDir, "multipart.part1.rar");
        File.Copy(FixturePath("multipart.part1.rar"), onlyPart1);
        var incomplete = GameReader.ReadArchive(onlyPart1);
        Assert.Equal(ArchiveStatus.IncompleteVolumes, incomplete.Status);
    }

    [Theory]
    [InlineData("encrypted_content.rar")]
    [InlineData("encrypted_header.rar")]
    public void ReadArchive_RarEncrypted_PasswordFlow(string fixture)
    {
        string path = FixturePath(fixture);
        Assert.True(File.Exists(path), $"Missing fixture: {path}");

        var noPwd = GameReader.ReadArchive(path);
        Assert.Equal(ArchiveStatus.PasswordRequired, noPwd.Status);

        var wrongPwd = GameReader.ReadArchive(path, password: "wrong");
        Assert.Equal(ArchiveStatus.WrongPassword, wrongPwd.Status);

        var ok = GameReader.ReadArchive(path, password: "secret123");
        Assert.Equal(ArchiveStatus.Ok, ok.Status);
        Assert.Single(ok.Entries);
        Assert.Equal("CUSA00001_Sample.pkg", ok.Entries[0].EntryFileName);
    }

    // ---------------- AppSettings ----------------

    [Fact]
    public void AppSettings_RoundTripsTempDirAndExtractFlag_DefaultsToLiveStreaming()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.ExtractArchiveToTemp);
        Assert.Equal("", defaults.TempDir);
        Assert.Contains("PkgSender", defaults.GetEffectiveTempDir());

        string cfg = Path.Combine(_dir, "settings.json");
        defaults.TempDir = Path.Combine(_dir, "custom-cache");
        defaults.ExtractArchiveToTemp = true;
        defaults.Save(cfg);

        var loaded = AppSettings.Load(cfg);
        Assert.True(loaded.ExtractArchiveToTemp);
        Assert.Equal(defaults.TempDir, loaded.TempDir);
        Assert.Equal(defaults.TempDir, loaded.GetEffectiveTempDir());
    }
}
