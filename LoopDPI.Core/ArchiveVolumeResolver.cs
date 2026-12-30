using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LoopDPI.Core;

public sealed record VolumeResolution(
    ArchiveKind Kind,
    string PrimaryPath,
    IReadOnlyList<string> Volumes,
    bool IsMultiVolume,
    bool IsComplete,
    string? MissingHint = null);

public sealed record ArchiveFingerprint(
    long CombinedSize,
    long CombinedMtimeTicks,
    int VolumeCount);

/// <summary>
/// Discovers, classifies, groups, and validates single- and multi-volume archives
/// with strict case-insensitive matching (e.g. .RAR, .Part01.rar, .R00, .7Z.001)
/// while ignoring unrelated sibling files (.nfo, .sfv, .txt, etc.).
/// </summary>
public static class ArchiveVolumeResolver
{
    private static readonly Regex RarPartRx =
        new(@"^(?<base>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Restrict old-style RAR continuation letters to r..y by default so .z01/.z02
    // are never misclassified as RAR when they belong to a split ZIP archive.
    private static readonly Regex RarOldPartRx =
        new(@"^(?<base>.+)\.(?<letter>[r-y])(?<num>\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RarOldPartWithZRx =
        new(@"^(?<base>.+)\.(?<letter>[r-z])(?<num>\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RarOldZOnlyRx =
        new(@"^(?<base>.+)\.z(?<num>\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SevenZipSplitRx =
        new(@"^(?<base>.+\.7z)\.(?<num>\d{3,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZipSplitNumericRx =
        new(@"^(?<base>.+\.zip)\.(?<num>\d{3,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZipSplitLegacyRx =
        new(@"^(?<base>.+)\.z(?<num>\d{2,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsLegacySplitZipPart(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string name = Path.GetFileName(path);
        var m = ZipSplitLegacyRx.Match(name);
        return m.Success && int.TryParse(m.Groups["num"].Value, out int num) && num >= 1;
    }

    private static bool HasSibling(string[] siblings, string fileName)
    {
        foreach (var s in siblings)
        {
            if (string.Equals(Path.GetFileName(s), fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsPrimaryArchiveFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
            return false;

        var m = RarPartRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n == 1;

        if (RarOldPartRx.IsMatch(name) || ZipSplitLegacyRx.IsMatch(name))
            return false;

        m = SevenZipSplitRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n == 1;

        m = ZipSplitNumericRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n == 1;

        string ext = Path.GetExtension(name);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsContinuationVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
            return false;

        var m = RarPartRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n > 1;

        if (RarOldPartRx.IsMatch(name) || ZipSplitLegacyRx.IsMatch(name))
            return true;

        m = SevenZipSplitRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n > 1;

        m = ZipSplitNumericRx.Match(name);
        if (m.Success)
            return int.TryParse(m.Groups["num"].Value, out int n) && n > 1;

        return false;
    }

    public static ArchiveKind DetectKindFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return ArchiveKind.None;
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
            return ArchiveKind.None;

        if (RarPartRx.IsMatch(name) || RarOldPartRx.IsMatch(name))
            return ArchiveKind.Rar;
        if (SevenZipSplitRx.IsMatch(name))
            return ArchiveKind.SevenZip;
        if (ZipSplitNumericRx.IsMatch(name) || ZipSplitLegacyRx.IsMatch(name))
            return ArchiveKind.Zip;

        string ext = Path.GetExtension(name);
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return ArchiveKind.Zip;
        if (ext.Equals(".rar", StringComparison.OrdinalIgnoreCase))
            return ArchiveKind.Rar;
        if (ext.Equals(".7z", StringComparison.OrdinalIgnoreCase))
            return ArchiveKind.SevenZip;
        return ArchiveKind.None;
    }

    public static VolumeResolution ResolveVolumes(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new VolumeResolution(ArchiveKind.None, path ?? "", Array.Empty<string>(), false, false, "empty path");

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { fullPath = path; }

        string name = Path.GetFileName(fullPath);
        string? dir = Path.GetDirectoryName(fullPath);
        ArchiveKind kind = DetectKindFromPath(fullPath);
        if (kind == ArchiveKind.None)
            return new VolumeResolution(ArchiveKind.None, fullPath, Array.Empty<string>(), false, false, "unsupported extension");

        string[] siblings = Array.Empty<string>();
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            try { siblings = Directory.GetFiles(dir); }
            catch { siblings = Array.Empty<string>(); }
        }

        // Case 1: New-style RAR (<base>.part<N>.rar)
        var rarPart = RarPartRx.Match(name);
        if (rarPart.Success)
        {
            string baseName = rarPart.Groups["base"].Value;
            return ResolveNumericSeries(ArchiveKind.Rar, fullPath, siblings, RarPartRx, baseName, "part");
        }

        // Case 2: Split 7z (<base>.7z.<NNN>)
        var szSplit = SevenZipSplitRx.Match(name);
        if (szSplit.Success)
        {
            string baseName = szSplit.Groups["base"].Value;
            return ResolveNumericSeries(ArchiveKind.SevenZip, fullPath, siblings, SevenZipSplitRx, baseName, "volume");
        }

        // Case 3: Split ZIP (<base>.zip.<NNN>)
        var zipSplit = ZipSplitNumericRx.Match(name);
        if (zipSplit.Success)
        {
            string baseName = zipSplit.Groups["base"].Value;
            return ResolveNumericSeries(ArchiveKind.Zip, fullPath, siblings, ZipSplitNumericRx, baseName, "volume");
        }

        // Case 4: Old-style RAR (<base>.rar + <base>.r00/.r01/.../.y99/.z00..z99)
        var rarOld = RarOldPartRx.Match(name);
        if (rarOld.Success || name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            string baseName = rarOld.Success
                ? rarOld.Groups["base"].Value
                : name[..^4];
            return ResolveOldStyleRar(fullPath, siblings, baseName);
        }

        // Disambiguate .z00..z99 as old-style RAR when <base>.rar + <base>.r00 exist.
        var rarOldZ = RarOldZOnlyRx.Match(name);
        if (rarOldZ.Success)
        {
            string zBase = rarOldZ.Groups["base"].Value;
            if (HasSibling(siblings, zBase + ".rar") && HasSibling(siblings, zBase + ".r00"))
                return ResolveOldStyleRar(fullPath, siblings, zBase);
        }

        // Case 5: Legacy split ZIP (<base>.z01/.z02 + <base>.zip)
        var zipLegacy = ZipSplitLegacyRx.Match(name);
        if (zipLegacy.Success)
        {
            string baseName = zipLegacy.Groups["base"].Value;
            return ResolveLegacySplitZip(fullPath, siblings, baseName);
        }

        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string baseName = name[..^4];
            bool isOldRarBase = HasSibling(siblings, baseName + ".rar") && HasSibling(siblings, baseName + ".r00");
            if (!isOldRarBase && HasLegacySplitZipSibling(siblings, baseName))
                return ResolveLegacySplitZip(fullPath, siblings, baseName);
        }

        // Case 6: Single .zip or .7z
        bool exists = File.Exists(fullPath);
        return new VolumeResolution(kind, fullPath, exists ? new[] { fullPath } : Array.Empty<string>(),
            IsMultiVolume: false, IsComplete: exists, exists ? null : "file not found");
    }

    private static VolumeResolution ResolveNumericSeries(
        ArchiveKind kind,
        string fallbackPath,
        string[] siblings,
        Regex rx,
        string baseName,
        string label)
    {
        var parts = new List<(int Num, string Path)>();
        foreach (var s in siblings)
        {
            string sName = Path.GetFileName(s);
            var m = rx.Match(sName);
            if (!m.Success)
                continue;
            if (!string.Equals(m.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(m.Groups["num"].Value, out int num))
                parts.Add((num, s));
        }

        if (parts.Count == 0)
        {
            bool exists = File.Exists(fallbackPath);
            return new VolumeResolution(kind, fallbackPath, exists ? new[] { fallbackPath } : Array.Empty<string>(),
                IsMultiVolume: true, IsComplete: false, MissingHint: "archive volume not found");
        }

        parts.Sort((a, b) =>
        {
            int cmp = a.Num.CompareTo(b.Num);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });

        // Deduplicate by part number if case-only duplicates ever exist on POSIX.
        var dedup = new List<(int Num, string Path)>(parts.Count);
        int lastNum = -1;
        foreach (var p in parts)
        {
            if (p.Num != lastNum)
            {
                dedup.Add(p);
                lastNum = p.Num;
            }
        }

        string primary = dedup[0].Path;
        var orderedPaths = dedup.Select(p => p.Path).ToList();

        if (dedup[0].Num != 1)
            return new VolumeResolution(kind, primary, orderedPaths, IsMultiVolume: true, IsComplete: false, MissingHint: $"missing {label} 1");

        for (int i = 0; i < dedup.Count; i++)
        {
            int expected = i + 1;
            if (dedup[i].Num != expected)
                return new VolumeResolution(kind, primary, orderedPaths, IsMultiVolume: true, IsComplete: false, MissingHint: $"missing {label} {expected}");
        }

        return new VolumeResolution(kind, primary, orderedPaths, IsMultiVolume: true, IsComplete: true);
    }

    private static bool HasLegacySplitZipSibling(string[] siblings, string baseName)
    {
        foreach (var s in siblings)
        {
            var m = ZipSplitLegacyRx.Match(Path.GetFileName(s));
            if (m.Success
                && string.Equals(m.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(m.Groups["num"].Value, out int num) && num >= 1)
                return true;
        }
        return false;
    }

    private static VolumeResolution ResolveOldStyleRar(string fallbackPath, string[] siblings, string baseName)
    {
        string? rarFile = null;
        var continuations = new List<(char Letter, int Num, string Path)>();
        string wantRar = baseName + ".rar";
        bool includeZ = HasSibling(siblings, wantRar) && HasSibling(siblings, baseName + ".r00");
        var partRx = includeZ ? RarOldPartWithZRx : RarOldPartRx;

        foreach (var s in siblings)
        {
            string sName = Path.GetFileName(s);
            if (string.Equals(sName, wantRar, StringComparison.OrdinalIgnoreCase))
            {
                rarFile ??= s;
                continue;
            }

            var m = partRx.Match(sName);
            if (!m.Success)
                continue;
            if (!string.Equals(m.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase))
                continue;

            char letter = char.ToLowerInvariant(m.Groups["letter"].Value[0]);
            if (int.TryParse(m.Groups["num"].Value, out int num))
                continuations.Add((letter, num, s));
        }

        if (continuations.Count == 0)
        {
            string primary = rarFile ?? fallbackPath;
            bool exists = File.Exists(primary);
            return new VolumeResolution(ArchiveKind.Rar, primary, exists ? new[] { primary } : Array.Empty<string>(),
                IsMultiVolume: false, IsComplete: exists, exists ? null : "file not found");
        }

        continuations.Sort((a, b) =>
        {
            int c = a.Letter.CompareTo(b.Letter);
            if (c != 0) return c;
            c = a.Num.CompareTo(b.Num);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });

        // Deduplicate by (Letter, Num) in case of case-only POSIX duplicates.
        var dedup = new List<(char Letter, int Num, string Path)>(continuations.Count);
        foreach (var item in continuations)
        {
            if (dedup.Count == 0 || dedup[^1].Letter != item.Letter || dedup[^1].Num != item.Num)
                dedup.Add(item);
        }

        var ordered = new List<string>(dedup.Count + (rarFile != null ? 1 : 0));
        if (rarFile != null)
            ordered.Add(rarFile);
        foreach (var c in dedup)
            ordered.Add(c.Path);

        string resolvedPrimary = rarFile ?? ordered[0];
        if (rarFile == null)
            return new VolumeResolution(ArchiveKind.Rar, resolvedPrimary, ordered, IsMultiVolume: true, IsComplete: false, MissingHint: $"missing {baseName}.rar");

        // Verify contiguous r00..r99, s00..s99, ..., z00..z99
        int expectedSeq = 0;
        foreach (var c in dedup)
        {
            int seq = (c.Letter - 'r') * 100 + c.Num;
            if (seq != expectedSeq)
            {
                char el = (char)('r' + (expectedSeq / 100));
                int en = expectedSeq % 100;
                return new VolumeResolution(ArchiveKind.Rar, resolvedPrimary, ordered, IsMultiVolume: true, IsComplete: false,
                    MissingHint: $"missing .{el}{en:00}");
            }
            expectedSeq++;
        }

        return new VolumeResolution(ArchiveKind.Rar, resolvedPrimary, ordered, IsMultiVolume: true, IsComplete: true);
    }

    private static VolumeResolution ResolveLegacySplitZip(string fallbackPath, string[] siblings, string baseName)
    {
        string? zipFile = null;
        string wantZip = baseName + ".zip";
        var parts = new List<(int Num, string Path)>();

        foreach (var s in siblings)
        {
            string sName = Path.GetFileName(s);
            if (string.Equals(sName, wantZip, StringComparison.OrdinalIgnoreCase))
            {
                zipFile ??= s;
                continue;
            }
            var m = ZipSplitLegacyRx.Match(sName);
            if (!m.Success)
                continue;
            if (!string.Equals(m.Groups["base"].Value, baseName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(m.Groups["num"].Value, out int num) && num >= 1)
                parts.Add((num, s));
        }

        parts.Sort((a, b) =>
        {
            int c = a.Num.CompareTo(b.Num);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });

        var dedup = new List<(int Num, string Path)>(parts.Count);
        foreach (var p in parts)
        {
            if (dedup.Count == 0 || dedup[^1].Num != p.Num)
                dedup.Add(p);
        }

        var ordered = dedup.Select(p => p.Path).ToList();
        if (zipFile != null)
            ordered.Add(zipFile);

        string primary = zipFile ?? fallbackPath;
        bool complete = zipFile != null && dedup.Count > 0 && dedup[0].Num == 1;
        string? hint = null;
        if (zipFile == null)
        {
            complete = false;
            hint = $"missing {wantZip}";
        }
        else if (dedup.Count == 0 || dedup[0].Num != 1)
        {
            complete = false;
            hint = "missing .z01";
        }
        else
        {
            for (int i = 0; i < dedup.Count; i++)
            {
                if (dedup[i].Num != i + 1)
                {
                    complete = false;
                    hint = $"missing .z{i + 1:00}";
                    break;
                }
            }
        }
        return new VolumeResolution(ArchiveKind.Zip, primary, ordered, IsMultiVolume: true, IsComplete: complete, MissingHint: hint);
    }

    public static ArchiveFingerprint ComputeFingerprint(IReadOnlyList<string> volumes)
    {
        long totalSize = 0;
        ulong hash = 14695981039346656037UL; // FNV-1a 64-bit
        const ulong prime = 1099511628211UL;

        foreach (var v in volumes)
        {
            long len = 0;
            long ticks = 0;
            try
            {
                var fi = new FileInfo(v);
                if (fi.Exists)
                {
                    len = fi.Length;
                    ticks = fi.LastWriteTimeUtc.Ticks;
                }
            }
            catch
            {
            }

            totalSize += len;
            unchecked
            {
                hash ^= (ulong)ticks;
                hash *= prime;
                hash ^= (ulong)len;
                hash *= prime;
            }
        }

        return new ArchiveFingerprint(totalSize, unchecked((long)hash), volumes.Count);
    }
}
