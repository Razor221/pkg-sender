using System;
using System.Collections.Concurrent;
using System.IO;

namespace LoopDPI.Core;

/// <summary>
/// Session-only, in-memory archive password store. Never writes passwords to disk or logs.
/// </summary>
public sealed class ArchivePasswordStore
{
    private readonly ConcurrentDictionary<string, string> _passwords = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private static string NormalizeKey(string archivePath)
    {
        try { return Path.GetFullPath(archivePath); }
        catch { return archivePath; }
    }

    public void Set(string archivePath, string password)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || password == null)
            return;
        _passwords[NormalizeKey(archivePath)] = password;
    }

    public bool TryGet(string archivePath, out string? password)
    {
        password = null;
        if (string.IsNullOrWhiteSpace(archivePath))
            return false;
        return _passwords.TryGetValue(NormalizeKey(archivePath), out password);
    }

    public void Remove(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
            return;
        _passwords.TryRemove(NormalizeKey(archivePath), out _);
    }

    public void Clear() => _passwords.Clear();
}
