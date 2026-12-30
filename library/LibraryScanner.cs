using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;

namespace PkgSender;

/// <summary>Recursive game scan (*.pkg/.exfat/.ffpfsc/.ffpkg + game folders) with a JSON cache.</summary>
public static class LibraryScanner
{
    private static readonly string[] GameExts = { ".pkg", ".exfat", ".ffpfsc", ".ffpkg" };    public static string CachePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PkgSender", "library.json");

    private sealed record CachedGame(
        long Size, long Mtime, string Title, string ContentId, string TitleId,
        string Platform, string Description, string IconB64, string Format,
        bool IsFolder, string Version, string ContentType, bool IsDlc,
        string? ArchivePath = null, string? ArchiveEntryKey = null,
        string? ArchiveFormat = null, bool IsArchiveCompressed = false,
        bool IsEncrypted = false, bool PasswordRequired = false,
        bool IsSolidDeferred = false, string? Digest = null);

    private sealed record CachedArchive(
        long CombinedSize, long CombinedMtime, int VolumeCount,
        bool PasswordRequired, List<string> EntryKeys);

    private sealed record CacheFile(
        List<string> Roots,
        Dictionary<string, CachedGame> Games,
        int Version,
        Dictionary<string, CachedArchive>? Archives = null);

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private const int CacheVersion = 10; // bump when parsing changes (icons/formats/LIH/archives/headers)

    public static List<string> LoadRoots()
    {
        try
        {
            if (File.Exists(CachePath))
            {
                var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));
                if (c?.Roots != null)
                    return c.Roots.Where(Directory.Exists).ToList();
            }
        }
        catch
        {
        }
        return new List<string>();
    }

    public static void SaveRoots(List<string> roots)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            var (games, archives) = LoadCache();
            File.WriteAllText(CachePath, JsonSerializer.Serialize(new CacheFile(roots, games, CacheVersion, archives)));
        }
        catch
        {
        }
    }

    /// <summary>Fresh start: drop cached games + scan roots. Files on disk are untouched.</summary>
    public static void ClearCache(string? cachePath = null)
    {
        try
        {
            string path = cachePath ?? CachePath;
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static (Dictionary<string, CachedGame> Games, Dictionary<string, CachedArchive> Archives) LoadCache()
    {
        try
        {
            if (File.Exists(CachePath))
            {
                var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));
                if (c?.Games != null && c.Version == CacheVersion)
                    return (c.Games, c.Archives ?? new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase));
            }
        }
        catch
        {
        }
        return (new Dictionary<string, CachedGame>(), new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase));
    }

    private static PkgInfo ToPkgInfo(CachedGame c, string key, long size, IReadOnlyList<string>? archiveVolumes = null)
    {
        byte[]? icon = null;
        try
        {
            if (!string.IsNullOrEmpty(c.IconB64))
                icon = Convert.FromBase64String(c.IconB64);
        }
        catch
        {
        }
        return new PkgInfo
        {
            Title = c.Title,
            ContentId = c.ContentId,
            TitleId = c.TitleId,
            Platform = c.Platform,
            Description = c.Description,
            PackageSize = size > 0 ? size : EstimateSize(key),
            Format = string.IsNullOrEmpty(c.Format) ? "pkg" : c.Format,
            IsFolder = c.IsFolder,
            IconData = icon,
            Version = c.Version ?? "",
            ContentType = c.ContentType ?? "",
            IsDlc = c.IsDlc,
            Digest = c.Digest ?? "",
            ArchivePath = c.ArchivePath,
            ArchiveEntryKey = c.ArchiveEntryKey,
            ArchiveFormat = c.ArchiveFormat ?? "",
            IsArchiveCompressed = c.IsArchiveCompressed,
            IsEncrypted = c.IsEncrypted,
            PasswordRequired = c.PasswordRequired,
            IsSolidDeferred = c.IsSolidDeferred,
            ArchiveVolumes = archiveVolumes,
        };
    }

    private static CachedGame ToCachedGame(long size, long mtime, PkgInfo info)
    {
        string b64 = "";
        try
        {
            if (info.IconData is { Length: > 0 and < 786432 })
                b64 = Convert.ToBase64String(info.IconData);
        }
        catch
        {
        }
        return new CachedGame(size, mtime, info.Title, info.ContentId, info.TitleId,
            info.Platform, info.Description, b64, info.Format, info.IsFolder,
            info.Version, info.ContentType, info.IsDlc,
            info.ArchivePath, info.ArchiveEntryKey, info.ArchiveFormat,
            info.IsArchiveCompressed, info.IsEncrypted, info.PasswordRequired,
            info.IsSolidDeferred, info.Digest);
    }

    private static PkgInfo? ReadOrCache(Dictionary<string, CachedGame> cache, string key,
        long size, long mtime, Func<PkgInfo?> read, Action report)
    {
        try
        {
            if (cache.TryGetValue(key, out var c) && c.Size == size && c.Mtime == mtime)
            {
                // Heal stale image stubs: entries cached without an icon
                // (bridge failed back then) are re-read until real data lands.
                string cfmt = string.IsNullOrEmpty(c.Format) ? "pkg" : c.Format;
                bool imageStub = cfmt != "pkg" && !c.IsFolder && string.IsNullOrEmpty(c.IconB64);
                if (!imageStub)
                    return ToPkgInfo(c, key, size);
            }
            report();
            var info = read();
            if (info == null)
                return null;
            cache[key] = ToCachedGame(size, mtime, info);
            return info;
        }
        catch
        {
            return null;
        }
    }

    private static long EstimateSize(string key)
    {
        // Folder cache stores size 0 (content shifts); recompute cheap stat.
        // Tolerant walk: skips denied dirs instead of aborting.
        try
        {
            if (!Directory.Exists(key))
                return 0;
            long total = 0;
            var stack = new Stack<string>();
            stack.Push(key);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                string[] entries;
                try
                {
                    entries = Directory.GetFileSystemEntries(dir);
                }
                catch
                {
                    continue;
                }
                foreach (var e in entries)
                {
                    try
                    {
                        var attr = File.GetAttributes(e);
                        if ((attr & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if ((attr & FileAttributes.Directory) != 0)
                            stack.Push(e);
                        else
                            total += new FileInfo(e).Length;
                    }
                    catch
                    {
                    }
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Iterative full-tree walk (drive-safe): per-directory error isolation,
    /// skips system/recycle/reparse dirs, collects game files by extension
    /// and game folders (sce_sys/param.json) at any depth. Does not descend
    /// into game folders themselves.
    /// </summary>
    private static void Walk(string root, List<string> files, List<string> folders, List<string> archives, IProgress<string>? progress, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        int dirs = 0;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(dir);
            }
            catch
            {
                continue; // denied / gone / too long — skip just this dir
            }
            if (++dirs % 500 == 0)
                progress?.Report($"Walking… {dirs} folders");
            foreach (var e in entries)
            {
                bool isDir;
                try
                {
                    var attr = File.GetAttributes(e);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        continue; // junctions/symlinks: no loops
                    if ((attr & FileAttributes.System) != 0)
                        continue;
                    isDir = (attr & FileAttributes.Directory) != 0;
                }
                catch
                {
                    continue;
                }
                if (isDir)
                {
                    string name = Path.GetFileName(e);
                    if (name.StartsWith("$") || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (GameReader.IsGameFolder(e))
                        folders.Add(e); // game folder: collect, do not descend
                    else
                        stack.Push(e);
                }
                else if (GameExts.Contains(Path.GetExtension(e).ToLowerInvariant()))
                {
                    files.Add(e);
                }
                else if (ArchiveVolumeResolver.IsPrimaryArchiveFile(e))
                {
                    archives.Add(e);
                }
            }
        }
    }

    public sealed record ScannedGame(string Path, PkgInfo Info);

    public static async Task<List<ScannedGame>> ScanAsync(
        List<string> roots,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Func<string, string?>? passwordLookup = null)
    {
        return await Task.Run(() =>
        {
            var (cache, archiveCache) = LoadCache();
            var result = new List<ScannedGame>();
            var seen = new HashSet<string>(PathComparer);
            var seenArchives = new HashSet<string>(PathComparer);
            var files = new List<string>();
            var folders = new List<string>();
            var archives = new List<string>();
            foreach (var root in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(root))
                    continue;
                progress?.Report($"Walking {root}…");
                Walk(root, files, folders, archives, progress, ct);
            }
            int done = 0;
            int total = files.Count + folders.Count + archives.Count;
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(f))
                    continue;
                done++;
                try
                {
                    var fi = new FileInfo(f);
                    var info = ReadOrCache(cache, f, fi.Length, fi.LastWriteTimeUtc.Ticks,
                        () => GameReader.Read(f),
                        () => progress?.Report($"Reading {done}/{total}: {Path.GetFileName(f)}"));
                    if (info != null)
                        result.Add(new ScannedGame(f, info));
                }
                catch
                {
                }
            }
            foreach (var d in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(d))
                    continue;
                done++;
                try
                {
                    string pj = Path.Combine(d, "sce_sys", "param.json");
                    var pi = new FileInfo(pj);
                    long key = pi.Exists ? pi.LastWriteTimeUtc.Ticks : 0;
                    var info = ReadOrCache(cache, d, 0, key,
                        () => GameReader.Read(d),
                        () => progress?.Report($"Reading {done}/{total}: {Path.GetFileName(d)}/"));
                    if (info != null)
                        result.Add(new ScannedGame(d, info));
                }
                catch
                {
                }
            }
            foreach (var a in archives)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                try
                {
                    var resolution = ArchiveVolumeResolver.ResolveVolumes(a);
                    if (resolution.Kind == ArchiveKind.None || string.IsNullOrEmpty(resolution.PrimaryPath))
                        continue;
                    if (!seenArchives.Add(resolution.PrimaryPath))
                        continue;

                    var fp = ArchiveVolumeResolver.ComputeFingerprint(resolution.Volumes);
                    string? sessionPassword = null;
                    if (passwordLookup != null)
                    {
                        try { sessionPassword = passwordLookup(resolution.PrimaryPath); }
                        catch { sessionPassword = null; }
                    }
                    bool hasSessionPassword = sessionPassword != null;
                    bool hasCached = archiveCache.TryGetValue(resolution.PrimaryPath, out var ca);
                    bool cachedLocked = hasCached && ca != null && (
                        ca.PasswordRequired ||
                        ca.EntryKeys.Any(ek => cache.TryGetValue(ek, out var cg0) && cg0.PasswordRequired));

                    if (!(cachedLocked && hasSessionPassword)
                        && hasCached && ca != null
                        && ca.CombinedSize == fp.CombinedSize
                        && ca.CombinedMtime == fp.CombinedMtimeTicks
                        && ca.VolumeCount == fp.VolumeCount)
                    {
                        bool allRestored = true;
                        var restored = new List<ScannedGame>(ca.EntryKeys.Count);
                        foreach (var ek in ca.EntryKeys)
                        {
                            if (cache.TryGetValue(ek, out var cg))
                            {
                                restored.Add(new ScannedGame(ek, ToPkgInfo(cg, ek, cg.Size, resolution.Volumes)));
                            }
                            else
                            {
                                allRestored = false;
                                break;
                            }
                        }
                        if (allRestored)
                        {
                            foreach (var ek in ca.EntryKeys)
                                seen.Add(ek);
                            result.AddRange(restored);
                            continue;
                        }
                    }

                    progress?.Report($"Reading {done}/{total}: {Path.GetFileName(resolution.PrimaryPath)}");
                    var res = GameReader.ReadArchive(resolution.PrimaryPath, password: sessionPassword, parseHeaders: true, ct: ct);
                    if (res.Status == ArchiveStatus.Ok)
                    {
                        bool keepEncryptedOffDisk = hasSessionPassword && res.Entries.Any(e => e.IsEncrypted);
                        var entryKeys = new List<string>(res.Entries.Count);
                        foreach (var e in res.Entries)
                        {
                            if (e.PkgInfo == null)
                                continue;
                            string vpath = ArchivePathHelper.MakeVirtualPath(res.ArchivePath, e.EntryKey);
                            entryKeys.Add(vpath);
                            if (!keepEncryptedOffDisk)
                            {
                                seen.Add(vpath);
                                cache[vpath] = ToCachedGame(e.UncompressedSize, fp.CombinedMtimeTicks, e.PkgInfo);
                            }
                            result.Add(new ScannedGame(vpath, e.PkgInfo));
                        }
                        if (keepEncryptedOffDisk)
                        {
                            // Never persist decrypted metadata from a session-password unlock into library.json;
                            // retain any existing locked stub keys in `seen` so cache pruning keeps them for next launch.
                            if (hasCached && ca != null)
                            {
                                foreach (var ek in ca.EntryKeys)
                                    seen.Add(ek);
                            }
                        }
                        else
                        {
                            archiveCache[resolution.PrimaryPath] = new CachedArchive(
                                fp.CombinedSize, fp.CombinedMtimeTicks, fp.VolumeCount, false, entryKeys);
                        }
                    }
                    else if (res.Status is ArchiveStatus.PasswordRequired or ArchiveStatus.WrongPassword)
                    {
                        var stub = ArchiveReader.BuildLockedStub(res.ArchivePath, res.Kind, res.VolumePaths);
                        seen.Add(res.ArchivePath);
                        cache[res.ArchivePath] = ToCachedGame(0, fp.CombinedMtimeTicks, stub);
                        archiveCache[resolution.PrimaryPath] = new CachedArchive(
                            fp.CombinedSize, fp.CombinedMtimeTicks, fp.VolumeCount, true, new List<string> { res.ArchivePath });
                        result.Add(new ScannedGame(res.ArchivePath, stub));
                    }
                    else if (res.Status == ArchiveStatus.NoPkgFound)
                    {
                        archiveCache[resolution.PrimaryPath] = new CachedArchive(
                            fp.CombinedSize, fp.CombinedMtimeTicks, fp.VolumeCount, false, new List<string>());
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                // Drop renamed/deleted entries so stale stubs never come back.
                foreach (var k in cache.Keys.Where(k => !seen.Contains(k)).ToList())
                    cache.Remove(k);
                foreach (var k in archiveCache.Keys.Where(k => !seenArchives.Contains(k)).ToList())
                    archiveCache.Remove(k);
                File.WriteAllText(CachePath, JsonSerializer.Serialize(new CacheFile(roots, cache, CacheVersion, archiveCache)));
            }
            catch
            {
            }
            return result.OrderBy(g => g.Info.Title).ToList();
        }, ct);
    }
}
