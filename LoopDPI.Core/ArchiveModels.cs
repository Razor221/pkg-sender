using System;
using System.Collections.Generic;

namespace LoopDPI.Core;

public enum ArchiveKind
{
    None,
    Zip,
    Rar,
    SevenZip,
}

public enum ArchiveStatus
{
    Ok,
    PasswordRequired,
    WrongPassword,
    IncompleteVolumes,
    NoPkgFound,
    CorruptOrUnsupported,
}

public sealed record ArchiveEntryRef(
    string ArchivePath,
    string EntryKey,
    ArchiveKind Kind,
    IReadOnlyList<string> VolumePaths);

public sealed record ArchiveEntryInfo(
    string ArchivePath,
    string EntryKey,
    string EntryFileName,
    ArchiveKind Kind,
    long UncompressedSize,
    long CompressedSize,
    bool IsCompressed,
    bool IsEncrypted,
    bool IsSolidDeferred,
    IReadOnlyList<string> VolumePaths,
    PkgInfo? PkgInfo);

public sealed record ArchiveInspectResult(
    string ArchivePath,
    ArchiveKind Kind,
    ArchiveStatus Status,
    IReadOnlyList<string> VolumePaths,
    IReadOnlyList<ArchiveEntryInfo> Entries,
    string? ErrorMessage = null);

public sealed record ScannedEntry(string VirtualPath, PkgInfo Info);

public static class ArchivePathHelper
{
    public const string Separator = "::";

    public static string NormalizeEntryKey(string entryKey)
    {
        if (string.IsNullOrEmpty(entryKey))
            return "";
        return entryKey.Replace('\\', '/').TrimStart('/');
    }

    public static string MakeVirtualPath(string archivePath, string entryKey) =>
        $"{archivePath}{Separator}{NormalizeEntryKey(entryKey)}";

    public static bool TryParseVirtualPath(string path, out string archivePath, out string entryKey)
    {
        archivePath = "";
        entryKey = "";
        if (string.IsNullOrEmpty(path))
            return false;
        int searchFrom = Math.Min(2, path.Length);
        while (searchFrom < path.Length)
        {
            int idx = path.IndexOf(Separator, searchFrom, StringComparison.Ordinal);
            if (idx <= 0 || idx + Separator.Length >= path.Length)
                return false;
            string left = path[..idx];
            string right = NormalizeEntryKey(path[(idx + Separator.Length)..]);
            if (!string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right)
                && ArchiveVolumeResolver.DetectKindFromPath(left) != ArchiveKind.None)
            {
                archivePath = left;
                entryKey = right;
                return true;
            }
            searchFrom = idx + Separator.Length;
        }
        return false;
    }

    public static bool IsVirtualPath(string path) =>
        TryParseVirtualPath(path, out _, out _);

    public static string GetPhysicalPath(string path) =>
        TryParseVirtualPath(path, out var archivePath, out _) ? archivePath : path;

    public static string FormatName(ArchiveKind kind) => kind switch
    {
        ArchiveKind.Zip => "zip",
        ArchiveKind.Rar => "rar",
        ArchiveKind.SevenZip => "7z",
        _ => "",
    };
}
