using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace LoopDPI.Core.Tests;

public sealed class ArchiveIdleMemoryReclaimerTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public ArchiveIdleMemoryReclaimerTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender_idlegc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CreateCompressedZip(string zipName, long uncompressedSize)
    {
        string path = Path.Combine(_dir, zipName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("game.pkg", CompressionLevel.Fastest);
        using var es = entry.Open();

        byte[] chunk = new byte[16 * 1024];
        for (int i = 0; i < chunk.Length; i++)
            chunk[i] = (byte)((i * 31) & 0xFF);

        long written = 0;
        while (written < uncompressedSize)
        {
            int take = (int)Math.Min(chunk.Length, uncompressedSize - written);
            es.Write(chunk, 0, take);
            written += take;
        }
        return path;
    }

    private StreamingArchiveRangeSource CreateStreamingSource(
        string zipName,
        long uncompressedSize,
        int prefixCap,
        int ringCap,
        ArchiveIdleMemoryReclaimer reclaimer)
    {
        string zipPath = CreateCompressedZip(zipName, uncompressedSize);
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });
        return new StreamingArchiveRangeSource(
            entry,
            uncompressedSize,
            password: null,
            prefixCapacityBytes: prefixCap,
            ringCapacityBytes: ringCap,
            maxForwardSkipBytes: StreamingArchiveRangeSource.DefaultMaxForwardSkipBytes,
            singleReaderForwardSkipBytes: null,
            reclaimer: reclaimer);
    }

    [Fact]
    public async Task SingleLease_AcquireThenRelease_ReclaimsExactlyOnceAfterDebounce()
    {
        int count = 0;
        var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(100),
            reclaimAction: () =>
            {
                Interlocked.Increment(ref count);
                fired.TrySetResult(true);
            });

        reclaimer.Acquire();
        Assert.Equal(1, reclaimer.ActiveCount);

        reclaimer.Release();
        Assert.Equal(0, reclaimer.ActiveCount);

        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref count));

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public async Task BackToBackLeases_ReacquireBeforeDebounce_CancelsFirstAndReclaimsOnceAfterSecond()
    {
        int count = 0;
        var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(250),
            reclaimAction: () =>
            {
                Interlocked.Increment(ref count);
                fired.TrySetResult(true);
            });

        reclaimer.Acquire();
        reclaimer.Release();
        await Task.Delay(50);

        reclaimer.Acquire();
        Assert.Equal(1, reclaimer.ActiveCount);

        await Task.Delay(350);
        Assert.Equal(0, Volatile.Read(ref count));

        reclaimer.Release();
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref count));

        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public async Task OverlappingLeases_ReclaimsOnlyAfterFinalReleaseDropsCountToZero()
    {
        int count = 0;
        var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(100),
            reclaimAction: () =>
            {
                Interlocked.Increment(ref count);
                fired.TrySetResult(true);
            });

        reclaimer.Acquire();
        reclaimer.Acquire();
        Assert.Equal(2, reclaimer.ActiveCount);

        reclaimer.Release();
        Assert.Equal(1, reclaimer.ActiveCount);

        await Task.Delay(250);
        Assert.Equal(0, Volatile.Read(ref count));

        reclaimer.Release();
        Assert.Equal(0, reclaimer.ActiveCount);

        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public async Task DoubleRelease_Underflow_AndStreamingSourceDoubleDispose_NeverUnderflowsOrSpuriouslyReclaims()
    {
        // Part A: Reclaimer underflow & extra releases.
        int count = 0;
        var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(80),
            reclaimAction: () =>
            {
                Interlocked.Increment(ref count);
                fired.TrySetResult(true);
            }))
        {
            reclaimer.Release();
            reclaimer.Release();
            Assert.Equal(0, reclaimer.ActiveCount);
            await Task.Delay(200);
            Assert.Equal(0, Volatile.Read(ref count));

            reclaimer.Acquire();
            reclaimer.Release();
            reclaimer.Release();
            reclaimer.Release();
            Assert.Equal(0, reclaimer.ActiveCount);

            await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref count));

            reclaimer.Acquire();
            Assert.Equal(1, reclaimer.ActiveCount);
            reclaimer.Release();
            Assert.Equal(0, reclaimer.ActiveCount);
        }

        // Part B: Unstarted StreamingArchiveRangeSource double-Dispose.
        int unstartedCount = 0;
        using (var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(80),
            reclaimAction: () => Interlocked.Increment(ref unstartedCount)))
        {
            var src = CreateStreamingSource("unstarted.zip", 128 * 1024, 32 * 1024, 64 * 1024, reclaimer);
            src.Dispose();
            src.Dispose();
            Assert.Equal(0, reclaimer.ActiveCount);

            await Task.Delay(200);
            Assert.Equal(0, Volatile.Read(ref unstartedCount));
        }

        // Part C: Started StreamingArchiveRangeSource double-Dispose.
        int startedCount = 0;
        var startedFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(80),
            reclaimAction: () =>
            {
                Interlocked.Increment(ref startedCount);
                startedFired.TrySetResult(true);
            }))
        {
            var src = CreateStreamingSource("started.zip", 128 * 1024, 32 * 1024, 64 * 1024, reclaimer);
            using (var s = src.OpenAt(0))
            {
                byte[] buf = new byte[4096];
                await s.ReadExactlyAsync(buf);
            }
            Assert.Equal(1, reclaimer.ActiveCount);

            src.Dispose();
            src.Dispose();
            Assert.Equal(0, reclaimer.ActiveCount);

            await startedFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            Assert.Equal(1, Volatile.Read(ref startedCount));
        }
    }

    [Fact]
    public async Task ReclaimCallbackGuard_SerializesOverlapAndSwallowsExceptions()
    {
        // Subtest A: Exception resilience.
        int exCalls = 0;
        var firstDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(50),
            reclaimAction: () =>
            {
                int n = Interlocked.Increment(ref exCalls);
                if (n == 1)
                {
                    firstDone.TrySetResult(true);
                    throw new InvalidOperationException("simulated reclaim failure");
                }
                secondDone.TrySetResult(true);
            }))
        {
            reclaimer.Acquire();
            reclaimer.Release();
            await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            reclaimer.Acquire();
            reclaimer.Release();
            await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref exCalls));
        }

        // Subtest B: No concurrent overlap; follow-up runs sequentially.
        int inFlight = 0;
        int maxConcurrent = 0;
        int calls = 0;
        var firstEntered = new ManualResetEventSlim(false);
        var releaseFirst = new ManualResetEventSlim(false);
        var secondFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var reclaimer = new ArchiveIdleMemoryReclaimer(
            debounceDelay: TimeSpan.FromMilliseconds(50),
            reclaimAction: () =>
            {
                int cur = Interlocked.Increment(ref inFlight);
                int prevMax = Volatile.Read(ref maxConcurrent);
                while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrent, cur, prevMax) != prevMax)
                    prevMax = Volatile.Read(ref maxConcurrent);
                try
                {
                    int n = Interlocked.Increment(ref calls);
                    if (n == 1)
                    {
                        firstEntered.Set();
                        releaseFirst.Wait(TimeSpan.FromSeconds(5));
                    }
                    else
                    {
                        secondFinished.TrySetResult(true);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }))
        {
            reclaimer.Acquire();
            reclaimer.Release();
            Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

            // Trigger a second cycle whose debounce elapses while the first reclaim is still blocked.
            reclaimer.Acquire();
            reclaimer.Release();
            await Task.Delay(180);
            Assert.Equal(1, Volatile.Read(ref maxConcurrent));
            Assert.Equal(1, Volatile.Read(ref calls));

            releaseFirst.Set();
            await secondFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref maxConcurrent));
            Assert.Equal(2, Volatile.Read(ref calls));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocateReadAndDispose96MiBStreamingSource(
        string zipPath,
        long totalSize,
        ArchiveIdleMemoryReclaimer reclaimer)
    {
        var entry = new ArchiveEntryRef(zipPath, "game.pkg", ArchiveKind.Zip, new[] { zipPath });
        var src = new StreamingArchiveRangeSource(
            entry,
            totalSize,
            password: null,
            prefixCapacityBytes: 64 * 1024,
            ringCapacityBytes: StreamingArchiveRangeSource.DefaultRingCapacity,
            maxForwardSkipBytes: StreamingArchiveRangeSource.DefaultMaxForwardSkipBytes,
            singleReaderForwardSkipBytes: null,
            reclaimer: reclaimer);

        try
        {
            using var s = src.OpenAt(64 * 1024);
            byte[] buf = new byte[64 * 1024];
            s.ReadExactly(buf);

            // Force a snapshot GC while src and its 96 MiB _ring are still strongly rooted;
            // GC.GetGCMemoryInfo() only refreshes after a GC runs.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            long committedBefore = GC.GetGCMemoryInfo().TotalCommittedBytes;
            GC.KeepAlive(src);
            return committedBefore;
        }
        finally
        {
            src.Dispose();
        }
    }

    [Fact]
    public async Task RealAggressiveGcDecommit_Disposed96MiBStreamingSource_ReducesTotalCommittedBytes()
    {
        const long totalSize = 128 * 1024;
        const long minCommittedBefore = 96L * 1024 * 1024;
        const long minReclaimed = 48L * 1024 * 1024;

        string zipPath = CreateCompressedZip("decommit_96m.zip", totalSize);

        long committedBefore = 0;
        long committedAfter = 0;
        long reclaimedBytes = 0;
        Exception? reclaimEx = null;

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            // Wait briefly if another parallel archive test currently holds a default lease.
            for (int w = 0; w < 50 && ArchiveIdleMemoryReclaimer.Default.ActiveCount > 0; w++)
                await Task.Delay(100);

            reclaimEx = null;
            using var done = new ManualResetEventSlim(false);
            using var reclaimer = new ArchiveIdleMemoryReclaimer(
                debounceDelay: TimeSpan.FromMilliseconds(80),
                reclaimAction: () =>
                {
                    try
                    {
                        ArchiveIdleMemoryReclaimer.ReclaimManagedMemory();
                    }
                    catch (Exception ex)
                    {
                        reclaimEx = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                });

            committedBefore = AllocateReadAndDispose96MiBStreamingSource(zipPath, totalSize, reclaimer);
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting for aggressive GC reclaim callback.");
            Assert.Null(reclaimEx);

            committedAfter = GC.GetGCMemoryInfo().TotalCommittedBytes;
            reclaimedBytes = committedBefore - committedAfter;
            _output.WriteLine(
                $"Attempt {attempt}: TotalCommittedBytes before={committedBefore:N0} ({committedBefore / (1024.0 * 1024.0):F2} MiB), " +
                $"after={committedAfter:N0} ({committedAfter / (1024.0 * 1024.0):F2} MiB), " +
                $"reclaimed={reclaimedBytes:N0} ({reclaimedBytes / (1024.0 * 1024.0):F2} MiB)");

            if (committedBefore >= minCommittedBefore && reclaimedBytes >= minReclaimed)
                break;

            await Task.Delay(250);
        }

        Assert.True(committedBefore >= minCommittedBefore,
            $"Expected TotalCommittedBytes before dispose to be >= {minCommittedBefore:N0}, got {committedBefore:N0}.");
        Assert.True(reclaimedBytes >= minReclaimed,
            $"Expected TotalCommittedBytes drop >= {minReclaimed:N0}, got {reclaimedBytes:N0} (before={committedBefore:N0}, after={committedAfter:N0}).");
    }
}
