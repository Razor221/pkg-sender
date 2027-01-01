using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ArchivePauseResumeTests : IDisposable
{
    private static int _nextPort = 20400;
    private static int AllocPort() => Interlocked.Increment(ref _nextPort);

    private readonly string _dir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public ArchivePauseResumeTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_archpause_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static void FillDeterministicBlock(byte[] buf, long offset)
    {
        // Unique 4-byte block index every 4 KiB; remaining bytes repeat a simple pattern
        // so even 96 MiB compresses to a few hundred KiB and verifies quickly.
        const int blockSize = 4096;
        for (int i = 0; i < buf.Length; i++)
        {
            long abs = offset + i;
            long blockIdx = abs / blockSize;
            int inBlock = (int)(abs % blockSize);
            buf[i] = inBlock switch
            {
                0 => (byte)(blockIdx & 0xFF),
                1 => (byte)((blockIdx >> 8) & 0xFF),
                2 => (byte)((blockIdx >> 16) & 0xFF),
                3 => (byte)((blockIdx >> 24) & 0xFF),
                _ => (byte)((inBlock * 7 + blockIdx) & 0x0F),
            };
        }
    }

    private string CreateBlockPatternZip(string name, string entryName, long totalBytes, CompressionLevel level = CompressionLevel.Fastest)
    {
        string path = Path.Combine(_dir, name);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry(entryName, level);
        using var es = entry.Open();
        byte[] buf = new byte[1024 * 1024];
        long written = 0;
        while (written < totalBytes)
        {
            int chunk = (int)Math.Min(buf.Length, totalBytes - written);
            var slice = chunk == buf.Length ? buf : new byte[chunk];
            FillDeterministicBlock(slice, written);
            es.Write(slice, 0, chunk);
            written += chunk;
        }
        return path;
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_PauseReadAhead_Preserves44MiBRollback_ZeroReopens()
    {
        const long totalSize = 176L * 1024 * 1024;
        const long pauseAt = 120L * 1024 * 1024;
        const long resumeAt = pauseAt - 44L * 1024 * 1024; // 76 MiB (44 MiB rollback)

        string zipPath = CreateBlockPatternZip("pause_rollback_176m.zip", "game.pkg", totalSize);
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(entry, totalSize);
        Assert.Equal(96L * 1024 * 1024, src.RingCapacity);

        byte[] readBuf = new byte[1024 * 1024];
        byte[] expectedBuf = new byte[1024 * 1024];

        // Read sequentially from 0 to 120 MiB so the ring wraps past default prefix (16 MiB) + ring (96 MiB).
        using (var r1 = src.OpenAt(0))
        {
            long pos = 0;
            while (pos < pauseAt)
            {
                int want = (int)Math.Min(readBuf.Length, pauseAt - pos);
                await r1.ReadExactlyAsync(readBuf.AsMemory(0, want));
                pos += want;
            }
            src.PauseReadAhead();
            Assert.True(src.IsReadAheadPaused);
        }

        await Task.Delay(200);
        long ringStartPaused = src.RingStartOffset;
        long decompPaused = src.BytesDecompressed;
        Assert.False(src.IsCompleted);
        Assert.True(ringStartPaused > src.PrefixCapacity,
            $"Expected ring wraparound past prefix ({src.PrefixCapacity}): ringStart={ringStartPaused}");
        Assert.True(ringStartPaused <= pauseAt - 48L * 1024 * 1024,
            $"Expected >= 48 MiB rollback reserve while paused: pauseAt={pauseAt}, ringStart={ringStartPaused}");
        Assert.True(ringStartPaused <= resumeAt,
            $"Resume offset {resumeAt} must remain inside ring window (ringStart={ringStartPaused})");

        // While paused with no readers, RingStartOffset and BytesDecompressed must remain frozen.
        await Task.Delay(150);
        Assert.Equal(ringStartPaused, src.RingStartOffset);
        Assert.Equal(decompPaused, src.BytesDecompressed);

        // Even after resuming read-ahead up to backpressure, the 48 MiB reserve still protects the 44 MiB rollback.
        src.ResumeReadAhead();
        Assert.False(src.IsReadAheadPaused);
        await Task.Delay(150);
        Assert.True(src.RingStartOffset <= pauseAt - 48L * 1024 * 1024,
            $"Expected >= 48 MiB rollback reserve after ResumeReadAhead: pauseAt={pauseAt}, ringStart={src.RingStartOffset}");
        Assert.True(src.RingStartOffset <= resumeAt,
            $"Resume offset {resumeAt} must remain inside ring window after ResumeReadAhead (ringStart={src.RingStartOffset})");

        // Pause again and verify OpenAt(resumeAt) auto-resumes read-ahead and reads exact bytes with 0 reopens.
        src.PauseReadAhead();
        Assert.True(src.IsReadAheadPaused);
        using (var r2 = src.OpenAt(resumeAt))
        {
            Assert.False(src.IsReadAheadPaused);
            long pos = resumeAt;
            while (pos < totalSize)
            {
                int want = (int)Math.Min(readBuf.Length, totalSize - pos);
                await r2.ReadExactlyAsync(readBuf.AsMemory(0, want));
                FillDeterministicBlock(want == expectedBuf.Length ? expectedBuf : expectedBuf[..want], pos);
                for (int i = 0; i < want; i++)
                {
                    if (readBuf[i] != expectedBuf[i])
                        Assert.Fail($"Mismatch at offset {pos + i}: expected {expectedBuf[i]}, got {readBuf[i]}");
                }
                pos += want;
            }
        }

        Assert.Equal(0, src.ReopenCount);
    }

    [Fact]
    public async Task StreamingArchiveRangeSource_PauseAndResumeReadAhead_HaltsAndRestartsBackgroundWorker()
    {
        const long totalSize = 2L * 1024 * 1024;
        const int prefixCap = 64 * 1024;
        const int ringCap = 128 * 1024;
        string zipPath = CreateBlockPatternZip("pause_halt.zip", "h.pkg", totalSize);
        var entry = new ArchiveEntryRef(zipPath, "h.pkg", ArchiveKind.Zip, new[] { zipPath });

        using var src = new StreamingArchiveRangeSource(
            entry, totalSize,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap);
        Assert.Equal(ringCap, src.RingCapacity);

        await src.WarmUpPrefixAsync();
        src.PauseReadAhead();
        Assert.True(src.IsReadAheadPaused);

        await Task.Delay(120);
        long frozenAt = src.BytesDecompressed;
        await Task.Delay(150);
        Assert.Equal(frozenAt, src.BytesDecompressed);
        Assert.True(frozenAt < totalSize);

        src.ResumeReadAhead();
        Assert.False(src.IsReadAheadPaused);

        // Once resumed, reader past frozenAt reads cleanly to EOF.
        byte[] tail = new byte[64 * 1024];
        using (var r = src.OpenAt(frozenAt))
            await r.ReadExactlyAsync(tail);
        byte[] expected = new byte[64 * 1024];
        FillDeterministicBlock(expected, frozenAt);
        Assert.Equal(expected, tail);
    }

    [Fact]
    public async Task LazyCatalogArchiveSource_EvictedPastForwardSkipBudget_ResumesWith206_AndSetPausedBlocksEviction()
    {
        const int totalSize = 20 * 1024 * 1024; // > DefaultPrefixCapacity (16 MiB)
        const int singleSkipBudget = 1 * 1024 * 1024;
        const int highWater = 18 * 1024 * 1024;
        const int resumeStart = 17 * 1024 * 1024; // > singleSkipBudget (1 MiB) and > prefix (16 MiB)
        string zipPath = CreateBlockPatternZip("lazy_resume_skip.zip", "cat.pkg", totalSize, CompressionLevel.Fastest);
        var entry = new ArchiveEntryRef(zipPath, "cat.pkg", ArchiveKind.Zip, new[] { zipPath });

        string cacheDir = Path.Combine(_dir, "lazy_cache");
        using var cacheMgr = new ArchiveCacheManager(cacheDir, _ => 10L * 1024 * 1024 * 1024);
        var settings = new AppSettings { ExtractArchiveToTemp = false, TempDir = cacheDir };

        using var lazy = new LazyCatalogArchiveSource(
            entry,
            totalSize,
            password: null,
            settingsProvider: () => settings,
            cacheProvider: _ => cacheMgr,
            singleReaderForwardSkipBytes: singleSkipBudget);

        // Cold far-ahead probe past prefix and single-reader budget must still fail with StreamingBackpressureException.
        Assert.Throws<StreamingBackpressureException>(() => lazy.OpenAt(highWater));

        // Stream sequentially past 18 MiB to establish high-water offset.
        using (var s = lazy.OpenAt(0))
        {
            byte[] buf = new byte[1024 * 1024];
            int remaining = highWater;
            while (remaining > 0)
            {
                int want = Math.Min(buf.Length, remaining);
                await s.ReadExactlyAsync(buf.AsMemory(0, want));
                remaining -= want;
            }
        }

        // SetPaused(true) must suppress idle eviction even far past IdleTimeout.
        lazy.SetPaused(true);
        Assert.Null(lazy.DetachIfIdle(DateTime.UtcNow.AddHours(1)));

        // Unpause and detach inner lease (simulating eviction).
        lazy.SetPaused(false);
        var detached = lazy.DetachInnerLease(force: false);
        Assert.NotNull(detached);
        detached!.Dispose();
        Assert.False(lazy.HasInnerLease);

        // Serve through RangeFileServer and request range starting at 17 MiB (> 1 MiB cold skip budget).
        int port = AllocPort();
        using var srv = new RangeFileServer(new Dictionary<string, string>(), port);
        srv.RegisterSource("cat", lazy);
        srv.Start();

        const int end = totalSize - 1;
        using var req = new HttpRequestMessage(HttpMethod.Get, srv.UrlForPkg("127.0.0.1", "cat"));
        req.Headers.Range = new RangeHeaderValue(resumeStart, end);
        using var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);

        byte[] body = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(end - resumeStart + 1, body.Length);
        byte[] expected = new byte[1024 * 1024];
        for (int off = 0; off < body.Length; off += expected.Length)
        {
            int chunk = Math.Min(expected.Length, body.Length - off);
            FillDeterministicBlock(chunk == expected.Length ? expected : expected[..chunk], resumeStart + off);
            for (int i = 0; i < chunk; i++)
            {
                if (body[off + i] != expected[i])
                    Assert.Fail($"Mismatch at offset {resumeStart + off + i}: expected {expected[i]}, got {body[off + i]}");
            }
        }
    }
}
