using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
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

    private const int CacheVersion = 11; // bump when parsing changes (icons/formats/LIH/archives/headers/PS5 DLC type)
    private static readonly object CacheWriteLock = new();

    public static List<string> LoadRoots()
    {
        try
        {
            if (File.Exists(CachePath))
            {
                var c = ReadCacheStreaming(CachePath, rootsOnly: true);
                if (c.Roots != null)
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
            lock (CacheWriteLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                var (games, archives) = LoadCache();
                WriteCacheStreaming(CachePath, new CacheFile(roots, games, CacheVersion, archives));
            }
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
                var c = ReadCacheStreaming(CachePath, rootsOnly: false);
                if (c.Games != null && c.Version == CacheVersion)
                    return (c.Games, c.Archives ?? new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase));
            }
        }
        catch
        {
        }
        return (new Dictionary<string, CachedGame>(), new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Non-pooled IBufferWriter backed by a single GC-collectible byte[] that flushes
    /// directly to a FileStream so Utf8JsonWriter never rents LOH buffers from ArrayPool.Shared.
    /// </summary>
    private sealed class NonPooledStreamBufferWriter : IBufferWriter<byte>
    {
        private readonly Stream _stream;
        private byte[] _buffer;
        private int _written;

        public NonPooledStreamBufferWriter(Stream stream, int initialCapacity = 64 * 1024)
        {
            _stream = stream;
            _buffer = new byte[initialCapacity];
        }

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        public void FlushToStream()
        {
            if (_written > 0)
            {
                _stream.Write(_buffer, 0, _written);
                _written = 0;
            }
        }

        private void EnsureCapacity(int sizeHint)
        {
            int need = Math.Max(sizeHint, 4096);
            if (_buffer.Length - _written >= need)
                return;
            FlushToStream();
            if (_buffer.Length < need)
                _buffer = new byte[Math.Max(need, _buffer.Length * 2)];
        }
    }

    private static int HexDigit(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => 0,
    };

    private static int ParseHex4(ReadOnlySpan<byte> src, int offset) =>
        (HexDigit(src[offset]) << 12) |
        (HexDigit(src[offset + 1]) << 8) |
        (HexDigit(src[offset + 2]) << 4) |
        HexDigit(src[offset + 3]);

    /// <summary>
    /// Decodes a JSON string token without renting large char[] buffers from ArrayPool.Shared.
    /// Small escaped strings delegate to Utf8JsonReader.GetString(); large escaped strings
    /// (such as legacy \u002B Base64 IconB64 payloads) decode into a reusable GC-collectible byte[].
    /// </summary>
    private static string ReadJsonStringNoPool(ref Utf8JsonReader reader, ref byte[]? scratch)
    {
        if (!reader.ValueIsEscaped)
            return Encoding.UTF8.GetString(reader.ValueSpan);
        if (reader.ValueSpan.Length < 40_000)
            return reader.GetString() ?? "";

        ReadOnlySpan<byte> src = reader.ValueSpan;
        if (scratch == null || scratch.Length < src.Length)
            scratch = new byte[src.Length];

        byte[] dst = scratch;
        int o = 0;
        Span<char> charBuf = stackalloc char[2];
        for (int i = 0; i < src.Length; i++)
        {
            byte b = src[i];
            if (b == (byte)'\\' && i + 1 < src.Length)
            {
                byte n = src[++i];
                switch (n)
                {
                    case (byte)'"': dst[o++] = (byte)'"'; break;
                    case (byte)'\\': dst[o++] = (byte)'\\'; break;
                    case (byte)'/': dst[o++] = (byte)'/'; break;
                    case (byte)'b': dst[o++] = (byte)'\b'; break;
                    case (byte)'f': dst[o++] = (byte)'\f'; break;
                    case (byte)'n': dst[o++] = (byte)'\n'; break;
                    case (byte)'r': dst[o++] = (byte)'\r'; break;
                    case (byte)'t': dst[o++] = (byte)'\t'; break;
                    case (byte)'u' when i + 4 < src.Length:
                        int code = ParseHex4(src, i + 1);
                        i += 4;
                        if (code < 0x80)
                        {
                            dst[o++] = (byte)code;
                        }
                        else if (char.IsHighSurrogate((char)code) &&
                                 i + 6 < src.Length &&
                                 src[i + 1] == (byte)'\\' &&
                                 src[i + 2] == (byte)'u')
                        {
                            int low = ParseHex4(src, i + 3);
                            if (char.IsLowSurrogate((char)low))
                            {
                                i += 6;
                                charBuf[0] = (char)code;
                                charBuf[1] = (char)low;
                                o += Encoding.UTF8.GetBytes(charBuf, dst.AsSpan(o));
                            }
                            else
                            {
                                charBuf[0] = (char)code;
                                o += Encoding.UTF8.GetBytes(charBuf.Slice(0, 1), dst.AsSpan(o));
                            }
                        }
                        else
                        {
                            charBuf[0] = (char)code;
                            o += Encoding.UTF8.GetBytes(charBuf.Slice(0, 1), dst.AsSpan(o));
                        }
                        break;
                    default:
                        dst[o++] = n;
                        break;
                }
            }
            else
            {
                dst[o++] = b;
            }
        }
        return Encoding.UTF8.GetString(dst, 0, o);
    }

    private static CacheFile ReadCacheStreaming(string path, bool rootsOnly)
    {
        var roots = new List<string>();
        var games = new Dictionary<string, CachedGame>();
        var archives = new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase);
        int version = 0;

        using var fs = File.OpenRead(path);
        byte[] buf = new byte[64 * 1024];
        byte[]? unescapeScratch = null;
        int filled = 0;
        bool checkedBom = false;
        var state = new JsonReaderState();

        // 0=top, 1=Roots, 2=Games, 3=Version, 4=Archives
        int section = 0;
        string? curKey = null;
        string? curProp = null;

        long gSize = 0, gMtime = 0;
        string gTitle = "", gCid = "", gTid = "", gPlat = "", gDesc = "", gIcon = "", gFmt = "", gVer = "", gCType = "";
        bool gFolder = false, gDlc = false, gComp = false, gEnc = false, gPwd = false, gSolid = false;
        string? gAPath = null, gAKey = null, gAFmt = null, gDigest = null;

        long aSize = 0, aMtime = 0;
        int aVols = 0;
        bool aPwd = false;
        List<string>? aKeys = null;
        bool inEntryKeys = false;

        while (true)
        {
            int read = fs.Read(buf, filled, buf.Length - filled);
            filled += read;
            bool isFinal = read == 0;
            if (filled == 0)
                break;

            int startOffset = 0;
            if (!checkedBom && (filled >= 3 || isFinal))
            {
                checkedBom = true;
                if (filled >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                    startOffset = 3;
            }
            else if (!checkedBom)
            {
                continue;
            }

            var reader = new Utf8JsonReader(buf.AsSpan(startOffset, filled - startOffset), isFinal, state);
            bool stopEarly = false;
            while (reader.Read())
            {
                JsonTokenType tt = reader.TokenType;
                int depth = reader.CurrentDepth;

                if (depth == 1 && tt == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("Roots"u8)) section = 1;
                    else if (reader.ValueTextEquals("Games"u8)) section = 2;
                    else if (reader.ValueTextEquals("Version"u8)) section = 3;
                    else if (reader.ValueTextEquals("Archives"u8)) section = 4;
                    else section = 0;
                    curKey = null;
                    curProp = null;
                    inEntryKeys = false;
                    continue;
                }

                if (section == 1)
                {
                    if (tt == JsonTokenType.String && depth == 2)
                    {
                        string s = ReadJsonStringNoPool(ref reader, ref unescapeScratch);
                        if (!string.IsNullOrEmpty(s))
                            roots.Add(s);
                    }
                    else if (depth == 1 && (tt == JsonTokenType.EndArray || tt == JsonTokenType.Null))
                    {
                        section = 0;
                        if (rootsOnly)
                        {
                            stopEarly = true;
                            break;
                        }
                    }
                }
                else if (section == 3 && !rootsOnly)
                {
                    if (depth == 1 && (tt == JsonTokenType.Number || tt == JsonTokenType.Null))
                    {
                        if (tt == JsonTokenType.Number)
                            version = reader.GetInt32();
                        section = 0;
                    }
                }
                else if (section == 2 && !rootsOnly)
                {
                    if (depth == 2 && tt == JsonTokenType.PropertyName)
                    {
                        curKey = ReadJsonStringNoPool(ref reader, ref unescapeScratch);
                        curProp = null;
                        gSize = 0;
                        gMtime = 0;
                        gTitle = gCid = gTid = gPlat = gDesc = gIcon = gFmt = gVer = gCType = "";
                        gFolder = gDlc = gComp = gEnc = gPwd = gSolid = false;
                        gAPath = gAKey = gAFmt = gDigest = null;
                    }
                    else if (depth == 3 && tt == JsonTokenType.PropertyName)
                    {
                        curProp = ReadJsonStringNoPool(ref reader, ref unescapeScratch);
                    }
                    else if (depth == 3 && curProp != null)
                    {
                        if (tt is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            curProp = null;
                            continue;
                        }
                        switch (curProp)
                        {
                            case "Size": if (tt == JsonTokenType.Number) gSize = reader.GetInt64(); break;
                            case "Mtime": if (tt == JsonTokenType.Number) gMtime = reader.GetInt64(); break;
                            case "Title": if (tt == JsonTokenType.String) gTitle = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "ContentId": if (tt == JsonTokenType.String) gCid = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "TitleId": if (tt == JsonTokenType.String) gTid = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "Platform": if (tt == JsonTokenType.String) gPlat = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "Description": if (tt == JsonTokenType.String) gDesc = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "IconB64": if (tt == JsonTokenType.String) gIcon = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "Format": if (tt == JsonTokenType.String) gFmt = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "IsFolder": if (tt is JsonTokenType.True or JsonTokenType.False) gFolder = reader.GetBoolean(); break;
                            case "Version": if (tt == JsonTokenType.String) gVer = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "ContentType": if (tt == JsonTokenType.String) gCType = ReadJsonStringNoPool(ref reader, ref unescapeScratch); break;
                            case "IsDlc": if (tt is JsonTokenType.True or JsonTokenType.False) gDlc = reader.GetBoolean(); break;
                            case "ArchivePath": gAPath = tt == JsonTokenType.String ? ReadJsonStringNoPool(ref reader, ref unescapeScratch) : null; break;
                            case "ArchiveEntryKey": gAKey = tt == JsonTokenType.String ? ReadJsonStringNoPool(ref reader, ref unescapeScratch) : null; break;
                            case "ArchiveFormat": gAFmt = tt == JsonTokenType.String ? ReadJsonStringNoPool(ref reader, ref unescapeScratch) : null; break;
                            case "IsArchiveCompressed": if (tt is JsonTokenType.True or JsonTokenType.False) gComp = reader.GetBoolean(); break;
                            case "IsEncrypted": if (tt is JsonTokenType.True or JsonTokenType.False) gEnc = reader.GetBoolean(); break;
                            case "PasswordRequired": if (tt is JsonTokenType.True or JsonTokenType.False) gPwd = reader.GetBoolean(); break;
                            case "IsSolidDeferred": if (tt is JsonTokenType.True or JsonTokenType.False) gSolid = reader.GetBoolean(); break;
                            case "Digest": gDigest = tt == JsonTokenType.String ? ReadJsonStringNoPool(ref reader, ref unescapeScratch) : null; break;
                        }
                        curProp = null;
                    }
                    else if (depth == 2 && tt == JsonTokenType.EndObject && curKey != null)
                    {
                        games[curKey] = new CachedGame(gSize, gMtime, gTitle, gCid, gTid, gPlat, gDesc, gIcon, gFmt,
                            gFolder, gVer, gCType, gDlc, gAPath, gAKey, gAFmt, gComp, gEnc, gPwd, gSolid, gDigest);
                        curKey = null;
                    }
                    else if (depth == 1 && (tt == JsonTokenType.EndObject || tt == JsonTokenType.Null))
                    {
                        section = 0;
                    }
                }
                else if (section == 4 && !rootsOnly)
                {
                    if (depth == 2 && tt == JsonTokenType.PropertyName)
                    {
                        curKey = ReadJsonStringNoPool(ref reader, ref unescapeScratch);
                        curProp = null;
                        aSize = 0;
                        aMtime = 0;
                        aVols = 0;
                        aPwd = false;
                        aKeys = new List<string>();
                        inEntryKeys = false;
                    }
                    else if (depth == 3 && tt == JsonTokenType.PropertyName)
                    {
                        curProp = ReadJsonStringNoPool(ref reader, ref unescapeScratch);
                        inEntryKeys = curProp == "EntryKeys";
                    }
                    else if (inEntryKeys)
                    {
                        if (depth == 4 && tt == JsonTokenType.String)
                        {
                            aKeys!.Add(ReadJsonStringNoPool(ref reader, ref unescapeScratch));
                        }
                        else if (depth == 3 && (tt == JsonTokenType.EndArray || tt == JsonTokenType.Null))
                        {
                            inEntryKeys = false;
                            curProp = null;
                        }
                    }
                    else if (depth == 3 && curProp != null)
                    {
                        if (tt is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            curProp = null;
                            continue;
                        }
                        switch (curProp)
                        {
                            case "CombinedSize": if (tt == JsonTokenType.Number) aSize = reader.GetInt64(); break;
                            case "CombinedMtime": if (tt == JsonTokenType.Number) aMtime = reader.GetInt64(); break;
                            case "VolumeCount": if (tt == JsonTokenType.Number) aVols = reader.GetInt32(); break;
                            case "PasswordRequired": if (tt is JsonTokenType.True or JsonTokenType.False) aPwd = reader.GetBoolean(); break;
                        }
                        curProp = null;
                    }
                    else if (depth == 2 && tt == JsonTokenType.EndObject && curKey != null)
                    {
                        archives[curKey] = new CachedArchive(aSize, aMtime, aVols, aPwd, aKeys ?? new List<string>());
                        curKey = null;
                    }
                    else if (depth == 1 && (tt == JsonTokenType.EndObject || tt == JsonTokenType.Null))
                    {
                        section = 0;
                    }
                }
            }

            if (stopEarly)
                break;

            int consumed = startOffset + (int)reader.BytesConsumed;
            state = reader.CurrentState;
            int leftover = filled - consumed;
            if (leftover > 0)
                Buffer.BlockCopy(buf, consumed, buf, 0, leftover);
            filled = leftover;
            if (isFinal)
                break;
            if (filled == buf.Length)
                Array.Resize(ref buf, buf.Length * 2);
        }

        return new CacheFile(roots, games, version, archives);
    }

    private static void WriteCacheStreaming(string path, CacheFile c)
    {
        lock (CacheWriteLock)
        {
            string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
            bool moved = false;
            try
            {
                using (var fs = File.Create(tmpPath))
                {
                    var bw = new NonPooledStreamBufferWriter(fs);
                    using var w = new Utf8JsonWriter(bw, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

                    w.WriteStartObject();
                    w.WritePropertyName("Roots"u8);
                    w.WriteStartArray();
                    foreach (var r in c.Roots)
                        w.WriteStringValue(r);
                    w.WriteEndArray();

                    w.WritePropertyName("Games"u8);
                    w.WriteStartObject();
                    foreach (var (k, g) in c.Games)
                    {
                        w.WritePropertyName(k);
                        w.WriteStartObject();
                        w.WriteNumber("Size"u8, g.Size);
                        w.WriteNumber("Mtime"u8, g.Mtime);
                        w.WriteString("Title"u8, g.Title);
                        w.WriteString("ContentId"u8, g.ContentId);
                        w.WriteString("TitleId"u8, g.TitleId);
                        w.WriteString("Platform"u8, g.Platform);
                        w.WriteString("Description"u8, g.Description);
                        w.WriteString("IconB64"u8, g.IconB64);
                        w.WriteString("Format"u8, g.Format);
                        w.WriteBoolean("IsFolder"u8, g.IsFolder);
                        w.WriteString("Version"u8, g.Version);
                        w.WriteString("ContentType"u8, g.ContentType);
                        w.WriteBoolean("IsDlc"u8, g.IsDlc);
                        if (g.ArchivePath != null) w.WriteString("ArchivePath"u8, g.ArchivePath); else w.WriteNull("ArchivePath"u8);
                        if (g.ArchiveEntryKey != null) w.WriteString("ArchiveEntryKey"u8, g.ArchiveEntryKey); else w.WriteNull("ArchiveEntryKey"u8);
                        if (g.ArchiveFormat != null) w.WriteString("ArchiveFormat"u8, g.ArchiveFormat); else w.WriteNull("ArchiveFormat"u8);
                        w.WriteBoolean("IsArchiveCompressed"u8, g.IsArchiveCompressed);
                        w.WriteBoolean("IsEncrypted"u8, g.IsEncrypted);
                        w.WriteBoolean("PasswordRequired"u8, g.PasswordRequired);
                        w.WriteBoolean("IsSolidDeferred"u8, g.IsSolidDeferred);
                        if (g.Digest != null) w.WriteString("Digest"u8, g.Digest); else w.WriteNull("Digest"u8);
                        w.WriteEndObject();
                        w.Flush();
                        bw.FlushToStream();
                    }
                    w.WriteEndObject();

                    w.WriteNumber("Version"u8, c.Version);
                    w.WritePropertyName("Archives"u8);
                    if (c.Archives == null)
                    {
                        w.WriteNullValue();
                    }
                    else
                    {
                        w.WriteStartObject();
                        foreach (var (k, a) in c.Archives)
                        {
                            w.WritePropertyName(k);
                            w.WriteStartObject();
                            w.WriteNumber("CombinedSize"u8, a.CombinedSize);
                            w.WriteNumber("CombinedMtime"u8, a.CombinedMtime);
                            w.WriteNumber("VolumeCount"u8, a.VolumeCount);
                            w.WriteBoolean("PasswordRequired"u8, a.PasswordRequired);
                            w.WritePropertyName("EntryKeys"u8);
                            w.WriteStartArray();
                            foreach (var ek in a.EntryKeys)
                                w.WriteStringValue(ek);
                            w.WriteEndArray();
                            w.WriteEndObject();
                            w.Flush();
                            bw.FlushToStream();
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                    w.Flush();
                    bw.FlushToStream();
                }

                File.Move(tmpPath, path, overwrite: true);
                moved = true;
            }
            finally
            {
                if (!moved)
                {
                    try
                    {
                        if (File.Exists(tmpPath))
                            File.Delete(tmpPath);
                    }
                    catch
                    {
                    }
                }
            }
        }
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
                WriteCacheStreaming(CachePath, new CacheFile(roots, cache, CacheVersion, archiveCache));
            }
            catch
            {
            }
            return result.OrderBy(g => g.Info.Title).ToList();
        }, ct);
    }
}
