using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace LoopDPI.Core;

/// <summary>
/// Pure-managed archive inspector backed by SharpCompress 0.50.12.
/// Supports .zip, .rar (RAR4/RAR5, single &amp; multi-part), and .7z (single &amp; split)
/// with structured password/completeness/error reporting and deterministic stream cleanup.
/// </summary>
public static class ArchiveReader
{
    private const long MaxSolidSkipBytes = 32L * 1024 * 1024;

    public static ArchiveInspectResult Inspect(
        string archivePath,
        string? password = null,
        bool parseHeaders = true,
        int maxHeaderReadBytes = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var resolution = ArchiveVolumeResolver.ResolveVolumes(archivePath);
        if (resolution.Kind == ArchiveKind.None)
        {
            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                ArchiveKind.None,
                ArchiveStatus.CorruptOrUnsupported,
                Array.Empty<string>(),
                Array.Empty<ArchiveEntryInfo>(),
                "Unsupported archive format.");
        }

        if (!resolution.IsComplete || resolution.Volumes.Count == 0 || resolution.Volumes.Any(v => !File.Exists(v)))
        {
            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                resolution.Kind,
                ArchiveStatus.IncompleteVolumes,
                resolution.Volumes,
                Array.Empty<ArchiveEntryInfo>(),
                resolution.MissingHint ?? "Archive volume(s) missing.");
        }

        var ownedStreams = new List<Stream>(resolution.Volumes.Count);
        IArchive? archive = null;
        try
        {
            archive = OpenArchiveInternal(resolution, password, ownedStreams);

            var allEntries = archive.Entries.ToList();
            if (!archive.IsComplete)
            {
                return new ArchiveInspectResult(
                    resolution.PrimaryPath,
                    resolution.Kind,
                    ArchiveStatus.IncompleteVolumes,
                    resolution.Volumes,
                    Array.Empty<ArchiveEntryInfo>(),
                    "Archive is incomplete or missing continuation volume(s).");
            }

            var pkgItems = new List<(IArchiveEntry Entry, long PrecedingBytes)>();
            long cumulativeBytes = 0;
            bool anyEntryEncrypted = false;
            foreach (var e in allEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsDirectory || string.IsNullOrWhiteSpace(e.Key))
                    continue;
                if (e.IsEncrypted)
                    anyEntryEncrypted = true;
                if (e.Key.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
                    pkgItems.Add((e, cumulativeBytes));
                if (e.Size > 0)
                    cumulativeBytes += e.Size;
            }

            if (pkgItems.Count == 0)
            {
                if (anyEntryEncrypted && string.IsNullOrEmpty(password))
                {
                    return new ArchiveInspectResult(
                        resolution.PrimaryPath,
                        resolution.Kind,
                        ArchiveStatus.PasswordRequired,
                        resolution.Volumes,
                        Array.Empty<ArchiveEntryInfo>(),
                        "Archive is encrypted.");
                }
                return new ArchiveInspectResult(
                    resolution.PrimaryPath,
                    resolution.Kind,
                    ArchiveStatus.NoPkgFound,
                    resolution.Volumes,
                    Array.Empty<ArchiveEntryInfo>(),
                    "No .pkg entries found in archive.");
            }

            string archiveFmt = ArchivePathHelper.FormatName(resolution.Kind);
            string fmtUpper = archiveFmt.ToUpperInvariant();
            bool isSolid = archive.IsSolid;
            bool allPkgEncrypted = pkgItems.All(x => x.Entry.IsEncrypted);
            bool needPasswordCheck = !string.IsNullOrEmpty(password) && pkgItems.Any(x => x.Entry.IsEncrypted);
            bool validatedPassword = false;
            var infos = new List<ArchiveEntryInfo>(pkgItems.Count);
            byte[]? passwordProbeBuf = null;

            if (allPkgEncrypted && string.IsNullOrEmpty(password))
            {
                foreach (var (entry, precedingBytes) in pkgItems)
                {
                    string normalizedKey = ArchivePathHelper.NormalizeEntryKey(entry.Key!);
                    string fileName = Path.GetFileName(normalizedKey);
                    bool isCompressed = SafeIsCompressed(entry);
                    bool isSolidDeferred = isSolid && precedingBytes > MaxSolidSkipBytes;
                    var stub = BuildEntryStub(resolution, archiveFmt, fmtUpper, normalizedKey, fileName,
                        entry.Size, isCompressed, isEncrypted: true, passwordRequired: true, isSolidDeferred);
                    infos.Add(new ArchiveEntryInfo(
                        resolution.PrimaryPath,
                        normalizedKey,
                        fileName,
                        resolution.Kind,
                        entry.Size,
                        entry.CompressedSize,
                        isCompressed,
                        true,
                        isSolidDeferred,
                        resolution.Volumes,
                        stub));
                }
                return new ArchiveInspectResult(
                    resolution.PrimaryPath,
                    resolution.Kind,
                    ArchiveStatus.PasswordRequired,
                    resolution.Volumes,
                    infos,
                    "Archive requires a password.");
            }

            for (int i = 0; i < pkgItems.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (entry, precedingBytes) = pkgItems[i];
                string normalizedKey = ArchivePathHelper.NormalizeEntryKey(entry.Key!);
                string fileName = Path.GetFileName(normalizedKey);
                bool isCompressed = SafeIsCompressed(entry);
                bool isEncrypted = entry.IsEncrypted;
                bool entryNeedsPassword = isEncrypted && string.IsNullOrEmpty(password);
                bool isSolidDeferred = isSolid && (precedingBytes > MaxSolidSkipBytes || (i > 0 && precedingBytes > maxHeaderReadBytes));
                long size = entry.Size;
                long compressedSize = entry.CompressedSize;

                PkgInfo? parsed = null;
                bool usedStoreFastPath = false;

                // Fast path 1: zero-copy Store ZIP entry (single-volume, uncompressed, unencrypted).
                if (parseHeaders && resolution.Kind == ArchiveKind.Zip && !resolution.IsMultiVolume
                    && !isCompressed && !isEncrypted
                    && StoreZipOffsetResolver.TryResolveStoreEntry(resolution.PrimaryPath, normalizedKey, out var loc))
                {
                    usedStoreFastPath = true;
                    try
                    {
                        using var fs = OpenReadStream(resolution.PrimaryPath);
                        using var sub = new BoundedSubStream(fs, loc.DataOffset, loc.UncompressedSize, leaveOpen: true);
                        parsed = PkgReader.Read(sub, loc.UncompressedSize);
                    }
                    catch
                    {
                        parsed = null;
                        usedStoreFastPath = false;
                    }
                }

                // Path 2: compressed / RAR / 7z / encrypted / Store ZIP fallback.
                // Always open an encrypted entry stream at most once to avoid SharpCompress
                // WinZip AES state corruption on repeated OpenEntryStream() calls.
                if (!usedStoreFastPath && !entryNeedsPassword && !isSolidDeferred
                    && (parseHeaders || (isEncrypted && !string.IsNullOrEmpty(password))))
                {
                    Stream? entryStream = null;
                    IReader? solidReader = null;
                    try
                    {
                        (entryStream, solidReader) = OpenEntryStream(archive, normalizedKey, ct);
                        if (parseHeaders)
                        {
                            using var prefix = new PrefixBufferedSeekStream(entryStream, size, maxHeaderReadBytes, leaveOpen: true);
                            parsed = PkgReader.Read(prefix, size);

                            if (isEncrypted && !string.IsNullOrEmpty(password))
                            {
                                int probeLen = (int)Math.Min(4, size);
                                if (probeLen > 0)
                                {
                                    passwordProbeBuf ??= new byte[16];
                                    var magic = passwordProbeBuf.AsSpan(0, probeLen);
                                    prefix.Position = 0;
                                    int got = ReadUpTo(prefix, magic);
                                    if (got < probeLen || (parsed == null && probeLen == 4 && !IsValidPkgMagic(magic)))
                                    {
                                        return new ArchiveInspectResult(
                                            resolution.PrimaryPath,
                                            resolution.Kind,
                                            ArchiveStatus.WrongPassword,
                                            resolution.Volumes,
                                            infos,
                                            "Incorrect archive password.");
                                    }
                                }
                                validatedPassword = true;
                            }
                        }
                        else if (isEncrypted && !string.IsNullOrEmpty(password))
                        {
                            passwordProbeBuf ??= new byte[16];
                            int read = ReadUpTo(entryStream, passwordProbeBuf);
                            if (size > 0 && read == 0)
                            {
                                return new ArchiveInspectResult(
                                    resolution.PrimaryPath,
                                    resolution.Kind,
                                    ArchiveStatus.WrongPassword,
                                    resolution.Volumes,
                                    infos,
                                    "Incorrect archive password.");
                            }
                            validatedPassword = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (isEncrypted && (IsPasswordError(ex) || IsDecryptionStreamError(ex)))
                    {
                        return new ArchiveInspectResult(
                            resolution.PrimaryPath,
                            resolution.Kind,
                            ArchiveStatus.WrongPassword,
                            resolution.Volumes,
                            infos,
                            ex.Message);
                    }
                    catch
                    {
                        // Degrade gracefully to filename stub if header parse fails on one entry.
                        parsed = null;
                    }
                    finally
                    {
                        try { entryStream?.Dispose(); } catch { }
                        try { solidReader?.Dispose(); } catch { }
                    }
                }

                var pkgInfo = parsed != null
                    ? MergeArchiveMetadata(parsed, resolution, archiveFmt, normalizedKey, size, isCompressed, isEncrypted, entryNeedsPassword)
                    : BuildEntryStub(resolution, archiveFmt, fmtUpper, normalizedKey, fileName,
                        size, isCompressed, isEncrypted, entryNeedsPassword, isSolidDeferred);

                infos.Add(new ArchiveEntryInfo(
                    resolution.PrimaryPath,
                    normalizedKey,
                    fileName,
                    resolution.Kind,
                    size,
                    compressedSize,
                    isCompressed,
                    isEncrypted,
                    isSolidDeferred && parsed == null,
                    resolution.Volumes,
                    pkgInfo));
            }

            // Fallback password check when every encrypted entry was deferred (e.g. deep solid block).
            if (needPasswordCheck && !validatedPassword)
            {
                var probe = pkgItems.First(x => x.Entry.IsEncrypted).Entry;
                string probeKey = ArchivePathHelper.NormalizeEntryKey(probe.Key!);
                Stream? s = null;
                IReader? solidReader = null;
                try
                {
                    (s, solidReader) = OpenEntryStream(archive, probeKey, ct);
                    Span<byte> buf = stackalloc byte[16];
                    int read = ReadUpTo(s, buf);
                    if ((probe.Size > 0 && read == 0)
                        || (parseHeaders && probe.Size >= 4 && (read < 4 || !IsValidPkgMagic(buf))))
                    {
                        return new ArchiveInspectResult(
                            resolution.PrimaryPath,
                            resolution.Kind,
                            ArchiveStatus.WrongPassword,
                            resolution.Volumes,
                            infos,
                            "Incorrect archive password.");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsPasswordError(ex) || IsDecryptionStreamError(ex))
                {
                    return new ArchiveInspectResult(
                        resolution.PrimaryPath,
                        resolution.Kind,
                        ArchiveStatus.WrongPassword,
                        resolution.Volumes,
                        infos,
                        ex.Message);
                }
                finally
                {
                    try { s?.Dispose(); } catch { }
                    try { solidReader?.Dispose(); } catch { }
                }
            }

            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                resolution.Kind,
                ArchiveStatus.Ok,
                resolution.Volumes,
                infos);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsPasswordError(ex))
        {
            var status = string.IsNullOrEmpty(password)
                ? ArchiveStatus.PasswordRequired
                : ArchiveStatus.WrongPassword;
            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                resolution.Kind,
                status,
                resolution.Volumes,
                Array.Empty<ArchiveEntryInfo>(),
                ex.Message);
        }
        catch (IncompleteArchiveException ex)
        {
            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                resolution.Kind,
                ArchiveStatus.IncompleteVolumes,
                resolution.Volumes,
                Array.Empty<ArchiveEntryInfo>(),
                ex.Message);
        }
        catch (Exception ex)
        {
            // Encrypted 7z/RAR headers without password sometimes raise generic Archive/InvalidFormat errors.
            if (resolution.Kind == ArchiveKind.SevenZip && LooksLikeEncryptedHeaderFailure(ex))
            {
                var status = string.IsNullOrEmpty(password)
                    ? ArchiveStatus.PasswordRequired
                    : ArchiveStatus.WrongPassword;
                return new ArchiveInspectResult(
                    resolution.PrimaryPath,
                    resolution.Kind,
                    status,
                    resolution.Volumes,
                    Array.Empty<ArchiveEntryInfo>(),
                    ex.Message);
            }

            return new ArchiveInspectResult(
                resolution.PrimaryPath,
                resolution.Kind,
                ArchiveStatus.CorruptOrUnsupported,
                resolution.Volumes,
                Array.Empty<ArchiveEntryInfo>(),
                ex.Message);
        }
        finally
        {
            try { archive?.Dispose(); } catch { }
            foreach (var s in ownedStreams)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    private static PkgInfo BuildEntryStub(
        VolumeResolution resolution,
        string archiveFmt,
        string fmtUpper,
        string normalizedKey,
        string fileName,
        long size,
        bool isCompressed,
        bool isEncrypted,
        bool passwordRequired,
        bool isSolidDeferred)
    {
        string titleId = GameReader.TitleIdFromName(fileName);
        string platform = titleId.StartsWith("CUSA", StringComparison.OrdinalIgnoreCase) ? "PS4"
            : titleId.StartsWith("PPSA", StringComparison.OrdinalIgnoreCase) ? "PS5"
            : "";
        return new PkgInfo
        {
            Title = Path.GetFileNameWithoutExtension(fileName),
            TitleId = titleId,
            Platform = platform,
            PackageSize = size,
            Format = "pkg",
            Description = $"[{fmtUpper}] {fileName}",
            ArchivePath = resolution.PrimaryPath,
            ArchiveEntryKey = normalizedKey,
            ArchiveFormat = archiveFmt,
            IsArchiveCompressed = isCompressed,
            IsEncrypted = isEncrypted,
            PasswordRequired = passwordRequired,
            IsSolidDeferred = isSolidDeferred,
            ArchiveVolumes = resolution.Volumes,
        };
    }

    private static PkgInfo MergeArchiveMetadata(
        PkgInfo parsed,
        VolumeResolution resolution,
        string archiveFmt,
        string normalizedKey,
        long size,
        bool isCompressed,
        bool isEncrypted,
        bool passwordRequired)
    {
        return new PkgInfo
        {
            Title = parsed.Title,
            ContentId = parsed.ContentId,
            TitleId = parsed.TitleId,
            ContentType = parsed.ContentType,
            Version = parsed.Version,
            IsDlc = parsed.IsDlc,
            Platform = parsed.Platform,
            Description = parsed.Description,
            PackageSize = size,
            Format = "pkg",
            IsFolder = false,
            Digest = parsed.Digest,
            IconData = parsed.IconData,
            Params = parsed.Params,
            ArchivePath = resolution.PrimaryPath,
            ArchiveEntryKey = normalizedKey,
            ArchiveFormat = archiveFmt,
            IsArchiveCompressed = isCompressed,
            IsEncrypted = isEncrypted,
            PasswordRequired = passwordRequired,
            IsSolidDeferred = false,
            ArchiveVolumes = resolution.Volumes,
        };
    }

    public static PkgInfo BuildLockedStub(string primaryPath, ArchiveKind kind, IReadOnlyList<string> volumes)
    {
        string fmt = ArchivePathHelper.FormatName(kind);
        string name = Path.GetFileName(primaryPath);
        string tid = GameReader.TitleIdFromName(name);
        return new PkgInfo
        {
            Title = name,
            TitleId = tid,
            Platform = tid.StartsWith("CUSA", StringComparison.OrdinalIgnoreCase) ? "PS4"
                : tid.StartsWith("PPSA", StringComparison.OrdinalIgnoreCase) ? "PS5"
                : "",
            PackageSize = 0,
            Format = "pkg",
            Description = $"[{fmt.ToUpperInvariant()} LOCKED] {name}",
            ArchivePath = primaryPath,
            ArchiveFormat = fmt,
            IsEncrypted = true,
            PasswordRequired = true,
            ArchiveVolumes = volumes,
        };
    }

    internal static IArchive OpenArchiveForVolumes(
        ArchiveKind kind,
        IReadOnlyList<string> volumes,
        bool isMultiVolume,
        string? password,
        List<Stream> ownedStreams)
    {
        string primary = kind == ArchiveKind.Zip
            ? volumes.FirstOrDefault(v => v.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ?? volumes[0]
            : volumes[0];
        var resolution = new VolumeResolution(kind, primary, volumes, isMultiVolume, true);
        return OpenArchiveInternal(resolution, password, ownedStreams);
    }

    /// <summary>
    /// Opens an entry stream safely. For solid RAR archives where the target entry is not
    /// the first non-directory entry, sequentially drains preceding entries via
    /// <see cref="IArchive.ExtractAllEntries"/> so the LZ sliding dictionary stays intact.
    /// Callers must dispose both the returned stream and <c>SolidReader</c> (if non-null).
    /// </summary>
    internal static (Stream EntryStream, IReader? SolidReader) OpenEntryStream(
        IArchive archive,
        string normalizedEntryKey,
        CancellationToken ct = default)
    {
        var targetEntry = FindEntry(archive, normalizedEntryKey);
        string targetKey = ArchivePathHelper.NormalizeEntryKey(targetEntry.Key!);

        if (archive is IRarArchive && archive.IsSolid)
        {
            string? firstKey = null;
            foreach (var e in archive.Entries)
            {
                if (e.IsDirectory || string.IsNullOrWhiteSpace(e.Key))
                    continue;
                firstKey = ArchivePathHelper.NormalizeEntryKey(e.Key);
                break;
            }

            if (string.Equals(firstKey, targetKey, StringComparison.Ordinal))
                return (targetEntry.OpenEntryStream(), null);

            IReader reader = archive.ExtractAllEntries();
            byte[] drainBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);
            bool handedOff = false;
            try
            {
                while (reader.MoveToNextEntry())
                {
                    ct.ThrowIfCancellationRequested();
                    var cur = reader.Entry;
                    if (cur.IsDirectory || string.IsNullOrWhiteSpace(cur.Key))
                        continue;

                    string curKey = ArchivePathHelper.NormalizeEntryKey(cur.Key);
                    Stream es = reader.OpenEntryStream();
                    if (string.Equals(curKey, targetKey, StringComparison.Ordinal))
                    {
                        handedOff = true;
                        return (es, reader);
                    }

                    try
                    {
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            int got = es.Read(drainBuf, 0, drainBuf.Length);
                            if (got <= 0)
                                break;
                        }
                    }
                    finally
                    {
                        try { es.Dispose(); } catch { }
                    }
                }

                throw new FileNotFoundException($"Archive entry not found in solid stream: {targetKey}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(drainBuf);
                if (!handedOff)
                {
                    try { reader.Dispose(); } catch { }
                }
            }
        }

        return (targetEntry.OpenEntryStream(), null);
    }

    internal static IArchiveEntry FindEntry(IArchive archive, string normalizedEntryKey)
    {
        string want = ArchivePathHelper.NormalizeEntryKey(normalizedEntryKey);
        IArchiveEntry? ciFallback = null;
        foreach (var e in archive.Entries)
        {
            if (e.IsDirectory || string.IsNullOrWhiteSpace(e.Key))
                continue;
            string ek = ArchivePathHelper.NormalizeEntryKey(e.Key);
            if (string.Equals(ek, want, StringComparison.Ordinal))
                return e;
            if (ciFallback == null && string.Equals(ek, want, StringComparison.OrdinalIgnoreCase))
                ciFallback = e;
        }
        return ciFallback ?? throw new FileNotFoundException($"Archive entry not found: {want}");
    }

    private static IArchive OpenArchiveInternal(
        VolumeResolution resolution,
        string? password,
        List<Stream> ownedStreams)
    {
        var streamOpts = new ReaderOptions
        {
            Password = password,
            LeaveStreamOpen = true,
            DisableCheckIncomplete = resolution.IsMultiVolume,
        };
        var fileOpts = new ReaderOptions
        {
            Password = password,
            LeaveStreamOpen = false,
            DisableCheckIncomplete = resolution.IsMultiVolume,
        };

        switch (resolution.Kind)
        {
            case ArchiveKind.Zip:
            {
                if (resolution.Volumes.Count == 1)
                {
                    Stream stream = OpenReadStream(resolution.Volumes[0]);
                    ownedStreams.Add(stream);
                    return ZipArchive.OpenArchive(stream, streamOpts);
                }

                // Multi-volume ZIP (legacy .z01+.zip or numeric .zip.001+):
                // SharpCompress ZipArchive.OpenArchive(IReadOnlyList<FileInfo>, ...) requires
                // the .zip file (containing EOCD/Central Directory) at index 0 for legacy split ZIPs.
                bool isLegacySplit = resolution.Volumes.Any(ArchiveVolumeResolver.IsLegacySplitZipPart);
                var fileInfos = new List<FileInfo>(resolution.Volumes.Count);
                if (isLegacySplit)
                {
                    string? zipVol = resolution.Volumes.FirstOrDefault(v =>
                        v.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                    if (zipVol != null)
                        fileInfos.Add(new FileInfo(zipVol));
                    foreach (var v in resolution.Volumes)
                    {
                        if (!string.Equals(v, zipVol, StringComparison.Ordinal))
                            fileInfos.Add(new FileInfo(v));
                    }
                }
                else
                {
                    foreach (var v in resolution.Volumes)
                        fileInfos.Add(new FileInfo(v));
                }
                return ZipArchive.OpenArchive(fileInfos, fileOpts);
            }
            case ArchiveKind.Rar:
            {
                if (resolution.Volumes.Count == 1)
                {
                    Stream stream = OpenReadStream(resolution.Volumes[0]);
                    ownedStreams.Add(stream);
                    return RarArchive.OpenArchive(stream, streamOpts);
                }

                // Lazy FileInfo volume loading avoids EMFILE on 800+ part RAR archives.
                var fileInfos = new List<FileInfo>(resolution.Volumes.Count);
                foreach (var v in resolution.Volumes)
                    fileInfos.Add(new FileInfo(v));
                return RarArchive.OpenArchive(fileInfos, fileOpts);
            }
            case ArchiveKind.SevenZip:
            {
                Stream stream = resolution.Volumes.Count == 1
                    ? OpenReadStream(resolution.Volumes[0])
                    : MultiVolumeStream.OpenFiles(resolution.Volumes);
                ownedStreams.Add(stream);
                return SevenZipArchive.OpenArchive(stream, streamOpts);
            }
            default:
                throw new NotSupportedException($"Unsupported archive kind: {resolution.Kind}");
        }
    }

    private static bool IsValidPkgMagic(ReadOnlySpan<byte> magic) =>
        magic.Length >= 4
        && magic[0] == 0x7F
        && ((magic[1] == (byte)'C' && magic[2] == (byte)'N' && magic[3] == (byte)'T')
            || (magic[1] == (byte)'F' && magic[2] == (byte)'I' && magic[3] == (byte)'H')
            || (magic[1] == (byte)'L' && magic[2] == (byte)'I' && magic[3] == (byte)'H'));

    private static int ReadUpTo(Stream s, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer[total..]);
            if (n <= 0)
                break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// Reads CompressionType safely. On encrypted 7z entries (7zAES coder),
    /// SharpCompress 0.50.12 throws InvalidFormatException from get_CompressionType()
    /// even though OpenEntryStream() decrypts normally — treat those as compressed.
    /// </summary>
    private static bool SafeIsCompressed(IArchiveEntry entry)
    {
        try
        {
            return entry.CompressionType != CompressionType.None;
        }
        catch
        {
            return true;
        }
    }

    private static FileStream OpenReadStream(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.RandomAccess);

    private static bool IsPasswordError(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SharpCompress.Common.CryptographicException
                or System.Security.Cryptography.CryptographicException)
                return true;

            string msg = cur.Message ?? "";
            if (msg.Contains("password", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("decrypt", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("encrypted", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsDecryptionStreamError(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is InvalidFormatException or ArchiveException or InvalidDataException or EndOfStreamException)
                return true;
            string msg = cur.Message ?? "";
            if (msg.Contains("crc", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("corrupt", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("invalid data", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("padding", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool LooksLikeEncryptedHeaderFailure(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            string msg = cur.Message ?? "";
            if (msg.Contains("7zAES", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("cipher", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("AES", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
