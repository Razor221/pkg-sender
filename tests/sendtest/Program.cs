using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LoopDPI.Core;

static class SendTest
{
    static async Task<int> Main(string[] args)
    {
        string psIp = "127.0.0.1";
        string? archivePath = null;
        string? entryKey = null;
        string? password = null;
        string? tempDir = null;
        string? remotePath = null;
        bool useTemp = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--archive" when i + 1 < args.Length: archivePath = args[++i]; break;
                case "--entry" when i + 1 < args.Length: entryKey = args[++i]; break;
                case "--password" when i + 1 < args.Length: password = args[++i]; break;
                case "--temp": useTemp = true; break;
                case "--tempdir" when i + 1 < args.Length: tempDir = args[++i]; break;
                case "--remote" when i + 1 < args.Length: remotePath = args[++i]; break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal))
                        psIp = args[i];
                    break;
            }
        }

        Console.WriteLine("online=" + await ConsoleClient.IsOnlineAsync(psIp));

        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            var res = GameReader.ReadArchive(archivePath, password, parseHeaders: true);
            if (res.Status != ArchiveStatus.Ok || res.Entries.Count == 0)
            {
                Console.WriteLine($"ARCHIVE FAIL status={res.Status} err={res.ErrorMessage}");
                return 2;
            }
            var entry = !string.IsNullOrWhiteSpace(entryKey)
                ? res.Entries.FirstOrDefault(e => string.Equals(e.EntryKey, ArchivePathHelper.NormalizeEntryKey(entryKey), StringComparison.OrdinalIgnoreCase))
                : res.Entries[0];
            if (entry == null)
            {
                Console.WriteLine($"ENTRY NOT FOUND: {entryKey}");
                return 3;
            }

            string targetRemote = remotePath ?? $"/data/homebrew/SENDTEST/{entry.EntryFileName}";
            var entryRef = new ArchiveEntryRef(entry.ArchivePath, entry.EntryKey, entry.Kind, entry.VolumePaths);

            using (var client = new ReceiverClient(psIp, timeoutSeconds: 30))
            using (var mgr = new TransferManager(client, 2 * 1024 * 1024)
            {
                ExtractArchiveToTemp = useTemp,
                TempDirectory = tempDir,
            })
            {
                mgr.ExtractionProgressChanged += ep =>
                    Console.WriteLine($"extract {ep.ExtractedBytes}/{ep.TotalBytes} {ep.Percent:F1}% done={ep.IsComplete}");
                mgr.ItemChanged += ti =>
                    Console.WriteLine($"item {ti.State} sent={ti.Sent}/{ti.Size} msg={ti.Message}");
                mgr.ProgressChanged += p =>
                    Console.WriteLine($"progress {p.DoneBytes}/{p.TotalBytes} {p.Percent:F1}% {p.CurrentFile}");
                mgr.EnqueueArchiveEntry(entryRef, entry.UncompressedSize, targetRemote, password);
                await mgr.RunAsync();
                bool ok = mgr.Items.Count > 0 && mgr.Items.All(it => it.State is TransferState.Done or TransferState.Skipped);
                foreach (var it in mgr.Items)
                    Console.WriteLine($"FINAL {it.State} {it.Message} size={it.Size}");
                if (!ok)
                    return 1;
            }

            if (!string.IsNullOrWhiteSpace(tempDir))
            {
                int leftovers = Directory.Exists(tempDir)
                    ? Directory.GetFiles(tempDir, "*.pkg.tmp", SearchOption.AllDirectories).Length
                    : 0;
                Console.WriteLine($"LEFTOVER_TMP={leftovers}");
                if (leftovers != 0)
                    return 4;
            }
            return 0;
        }

        // Default plain mode: 5MB temp file -> exercises multiple 2MB chunks + resume + verify.
        string tmp = Path.Combine(Path.GetTempPath(), "sendtest_" + Guid.NewGuid().ToString("N") + ".bin");
        var rnd = new Random(42);
        byte[] data = new byte[5 * 1024 * 1024 + 123];
        rnd.NextBytes(data);
        await File.WriteAllBytesAsync(tmp, data);

        using var plainClient = new ReceiverClient(psIp, timeoutSeconds: 30);
        using var plainMgr = new TransferManager(plainClient, 2 * 1024 * 1024);
        plainMgr.ItemChanged += ti => Console.WriteLine($"item {ti.State} sent={ti.Sent}/{ti.Size} msg={ti.Message}");
        plainMgr.ProgressChanged += p => Console.WriteLine($"progress {p.DoneBytes}/{p.TotalBytes} {p.Percent:F1}% {p.CurrentFile}");
        plainMgr.EnqueueFile(tmp, "/data/homebrew/SENDTEST/file.bin");
        await plainMgr.RunAsync();
        foreach (var it in plainMgr.Items)
            Console.WriteLine($"FINAL {it.State} {it.Message}");
        File.Delete(tmp);
        return 0;
    }
}
