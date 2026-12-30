using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LoopDPI.Core;

public sealed record ZipStoreEntryLocation(
    string EntryKey,
    long DataOffset,
    long UncompressedSize);

/// <summary>
/// Pure-managed ZIP / ZIP64 Central Directory and Local File Header parser that locates
/// the exact raw byte offset of an uncompressed (Store), unencrypted single-disk entry.
/// Rejects unusual SFX/multi-disk/encrypted/compressed layouts cleanly so callers can
/// fall back to stream-based decompression.
/// </summary>
public static class StoreZipOffsetResolver
{
    private const uint EocdSignature = 0x06054B50;
    private const uint Zip64LocatorSignature = 0x07064B50;
    private const uint Zip64EocdSignature = 0x06064B50;
    private const uint CentralDirSignature = 0x02014B50;
    private const uint LocalHeaderSignature = 0x04034B50;
    private const int MinEocdSize = 22;
    private const int MaxEocdSearchSize = 65535 + MinEocdSize; // 65557

    public static bool TryResolveStoreEntry(
        string zipPath,
        string normalizedEntryKey,
        out ZipStoreEntryLocation location)
    {
        location = null!;
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
            return TryResolveStoreEntry(fs, normalizedEntryKey, out location);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResolveStoreEntry(
        Stream stream,
        string normalizedEntryKey,
        out ZipStoreEntryLocation location)
    {
        location = null!;
        try
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek || stream.Length < MinEocdSize)
                return false;

            string wantKey = ArchivePathHelper.NormalizeEntryKey(normalizedEntryKey);
            if (string.IsNullOrEmpty(wantKey))
                return false;

            long eocdOffset = FindEocdOffset(stream);
            if (eocdOffset < 0)
                return false;

            Span<byte> eocd = stackalloc byte[MinEocdSize];
            stream.Position = eocdOffset;
            if (!ReadExact(stream, eocd))
                return false;

            ushort diskNum = BinaryPrimitives.ReadUInt16LittleEndian(eocd[4..]);
            ushort cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd[6..]);
            ulong cdEntries = BinaryPrimitives.ReadUInt16LittleEndian(eocd[10..]);
            ulong cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd[12..]);
            ulong cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd[16..]);

            long sfxDelta;
            bool isZip64 = cdEntries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF
                || diskNum == 0xFFFF || cdDisk == 0xFFFF;

            if (isZip64)
            {
                if (eocdOffset < 20)
                    return false;
                Span<byte> loc64 = stackalloc byte[20];
                stream.Position = eocdOffset - 20;
                if (!ReadExact(stream, loc64))
                    return false;
                if (BinaryPrimitives.ReadUInt32LittleEndian(loc64) != Zip64LocatorSignature)
                    return false;
                ulong eocd64Offset = BinaryPrimitives.ReadUInt64LittleEndian(loc64[8..]);
                uint totalDisks = BinaryPrimitives.ReadUInt32LittleEndian(loc64[16..]);
                if (totalDisks != 1 || eocd64Offset > (ulong)(stream.Length - 56))
                    return false;

                Span<byte> eocd64 = stackalloc byte[56];
                stream.Position = (long)eocd64Offset;
                if (!ReadExact(stream, eocd64))
                    return false;
                if (BinaryPrimitives.ReadUInt32LittleEndian(eocd64) != Zip64EocdSignature)
                    return false;

                uint disk64 = BinaryPrimitives.ReadUInt32LittleEndian(eocd64[16..]);
                uint cdDisk64 = BinaryPrimitives.ReadUInt32LittleEndian(eocd64[20..]);
                if (disk64 != 0 || cdDisk64 != 0)
                    return false;

                cdEntries = BinaryPrimitives.ReadUInt64LittleEndian(eocd64[32..]);
                cdSize = BinaryPrimitives.ReadUInt64LittleEndian(eocd64[40..]);
                cdOffset = BinaryPrimitives.ReadUInt64LittleEndian(eocd64[48..]);

                if (cdOffset > (ulong)long.MaxValue || cdSize > (ulong)long.MaxValue)
                    return false;
                long expectedEnd = checked((long)cdOffset + (long)cdSize);
                sfxDelta = (long)eocd64Offset - expectedEnd;
            }
            else
            {
                if (diskNum != 0 || cdDisk != 0)
                    return false;
                long expectedEnd = (long)cdOffset + (long)cdSize;
                sfxDelta = eocdOffset - expectedEnd;
            }

            // Strict SFX / layout check: reject negative or out-of-bounds Central Directory ranges.
            if (sfxDelta < 0)
                return false;
            long absCdOffset = (long)cdOffset + sfxDelta;
            if (absCdOffset < 0 || (long)cdSize > stream.Length - absCdOffset)
                return false;

            long pos = absCdOffset;
            long cdEnd = absCdOffset + (long)cdSize;
            Span<byte> cdHdr = stackalloc byte[46];
            ZipStoreEntryLocation? ciFallback = null;

            for (ulong i = 0; i < cdEntries && pos + 46 <= cdEnd; i++)
            {
                stream.Position = pos;
                if (!ReadExact(stream, cdHdr))
                    return false;
                if (BinaryPrimitives.ReadUInt32LittleEndian(cdHdr) != CentralDirSignature)
                    return false;

                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[8..]);
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[10..]);
                uint compSize32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr[20..]);
                uint uncompSize32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr[24..]);
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[28..]);
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[30..]);
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[32..]);
                ushort diskStart = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr[34..]);
                uint localOff32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr[42..]);

                long nextPos = pos + 46L + nameLen + extraLen + commentLen;
                if (nextPos > cdEnd)
                    return false;

                byte[] nameBytes = new byte[nameLen];
                if (nameLen > 0 && !ReadExact(stream, nameBytes))
                    return false;

                bool utf8 = (flags & 0x0800) != 0;
                string rawName = utf8
                    ? Encoding.UTF8.GetString(nameBytes)
                    : DecodeNonUtf8(nameBytes);
                string entryKey = ArchivePathHelper.NormalizeEntryKey(rawName);

                bool exactMatch = string.Equals(entryKey, wantKey, StringComparison.Ordinal);
                bool ciMatch = !exactMatch && string.Equals(entryKey, wantKey, StringComparison.OrdinalIgnoreCase);

                if (exactMatch || (ciMatch && ciFallback == null))
                {
                    if (diskStart != 0 && diskStart != 0xFFFF)
                        return false;
                    if (method != 0 || (flags & 0x0001) != 0)
                        return false;

                    ulong compSize = compSize32;
                    ulong uncompSize = uncompSize32;
                    ulong localOff = localOff32;
                    uint diskStart64 = diskStart;

                    bool needUncomp = uncompSize32 == 0xFFFFFFFF;
                    bool needComp = compSize32 == 0xFFFFFFFF;
                    bool needLocalOff = localOff32 == 0xFFFFFFFF;
                    bool needDiskStart = diskStart == 0xFFFF;

                    if (needUncomp || needComp || needLocalOff || needDiskStart)
                    {
                        if (extraLen == 0)
                            return false;
                        byte[] extra = new byte[extraLen];
                        if (!ReadExact(stream, extra))
                            return false;
                        if (!TryParseZip64Extra(extra, ref uncompSize, ref compSize, ref localOff, ref diskStart64,
                                needUncomp, needComp, needLocalOff, needDiskStart))
                            return false;
                    }

                    if (needDiskStart && diskStart64 != 0)
                        return false;

                    if (compSize != uncompSize || uncompSize > (ulong)long.MaxValue || localOff > (ulong)long.MaxValue)
                        return false;

                    long absLocalOff = checked((long)localOff + sfxDelta);
                    if (!TryValidateLocalHeader(stream, absLocalOff, (long)uncompSize, out long dataOffset))
                        return false;

                    var hit = new ZipStoreEntryLocation(entryKey, dataOffset, (long)uncompSize);
                    if (exactMatch)
                    {
                        location = hit;
                        return true;
                    }
                    ciFallback = hit;
                }

                pos = nextPos;
            }

            if (ciFallback != null)
            {
                location = ciFallback;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryValidateLocalHeader(Stream stream, long absLocalOff, long uncompSize, out long dataOffset)
    {
        dataOffset = 0;
        if (absLocalOff < 0 || absLocalOff > stream.Length - 30)
            return false;

        Span<byte> lfh = stackalloc byte[30];
        stream.Position = absLocalOff;
        if (!ReadExact(stream, lfh))
            return false;

        if (BinaryPrimitives.ReadUInt32LittleEndian(lfh) != LocalHeaderSignature)
            return false;

        ushort localFlags = BinaryPrimitives.ReadUInt16LittleEndian(lfh[6..]);
        ushort localMethod = BinaryPrimitives.ReadUInt16LittleEndian(lfh[8..]);
        if (localMethod != 0 || (localFlags & 0x0001) != 0)
            return false;

        ushort localNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh[26..]);
        ushort localExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh[28..]);
        long offset = absLocalOff + 30L + localNameLen + localExtraLen;
        if (offset < 0 || offset > stream.Length || uncompSize > stream.Length - offset)
            return false;

        dataOffset = offset;
        return true;
    }

    private static bool TryParseZip64Extra(
        ReadOnlySpan<byte> extra,
        ref ulong uncompSize,
        ref ulong compSize,
        ref ulong localOff,
        ref uint diskStart,
        bool needUncomp,
        bool needComp,
        bool needLocalOff,
        bool needDiskStart)
    {
        int p = 0;
        while (p + 4 <= extra.Length)
        {
            ushort headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra[p..]);
            ushort dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra[(p + 2)..]);
            p += 4;
            if (p + dataSize > extra.Length)
                return false;

            if (headerId == 0x0001)
            {
                int q = p;
                int end = p + dataSize;
                if (needUncomp)
                {
                    if (q + 8 > end) return false;
                    uncompSize = BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                    q += 8;
                }
                if (needComp)
                {
                    if (q + 8 > end) return false;
                    compSize = BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                    q += 8;
                }
                if (needLocalOff)
                {
                    if (q + 8 > end) return false;
                    localOff = BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                    q += 8;
                }
                if (needDiskStart)
                {
                    if (q + 4 > end) return false;
                    diskStart = BinaryPrimitives.ReadUInt32LittleEndian(extra[q..]);
                    q += 4;
                }
                return true;
            }
            p += dataSize;
        }
        return false;
    }

    private static long FindEocdOffset(Stream stream)
    {
        int searchLen = (int)Math.Min(stream.Length, MaxEocdSearchSize);
        long start = stream.Length - searchLen;
        byte[] buf = new byte[searchLen];
        stream.Position = start;
        if (!ReadExact(stream, buf))
            return -1;

        for (int i = buf.Length - MinEocdSize; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i, 4)) != EocdSignature)
                continue;
            ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 20, 2));
            if (i + MinEocdSize + commentLen == buf.Length)
                return start + i;
        }
        return -1;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Portable CP437 high-byte mapping (0x80..0xFF) so Android/iOS/Linux need no CodePages provider.
    private static readonly char[] Cp437High =
    {
        '\u00C7','\u00FC','\u00E9','\u00E2','\u00E4','\u00E0','\u00E5','\u00E7',
        '\u00EA','\u00EB','\u00E8','\u00EF','\u00EE','\u00EC','\u00C4','\u00C5',
        '\u00C9','\u00E6','\u00C6','\u00F4','\u00F6','\u00F2','\u00FB','\u00F9',
        '\u00FF','\u00D6','\u00DC','\u00A2','\u00A3','\u00A5','\u20A7','\u0192',
        '\u00E1','\u00ED','\u00F3','\u00FA','\u00F1','\u00D1','\u00AA','\u00BA',
        '\u00BF','\u2310','\u00AC','\u00BD','\u00BC','\u00A1','\u00AB','\u00BB',
        '\u2591','\u2592','\u2593','\u2502','\u2524','\u2561','\u2562','\u2556',
        '\u2555','\u2563','\u2551','\u2557','\u255D','\u255C','\u255B','\u2510',
        '\u2514','\u2534','\u252C','\u251C','\u2500','\u253C','\u255E','\u255F',
        '\u255A','\u2554','\u2569','\u2566','\u2560','\u2550','\u256C','\u2567',
        '\u2568','\u2564','\u2565','\u2559','\u2558','\u2552','\u2553','\u256B',
        '\u256A','\u2518','\u250C','\u2588','\u2584','\u258C','\u2590','\u2580',
        '\u03B1','\u00DF','\u0393','\u03C0','\u03A3','\u03C3','\u00B5','\u03C4',
        '\u03A6','\u0398','\u03A9','\u03B4','\u221E','\u03C6','\u03B5','\u2229',
        '\u2261','\u00B1','\u2265','\u2264','\u2320','\u2321','\u00F7','\u2248',
        '\u00B0','\u2219','\u00B7','\u221A','\u207F','\u00B2','\u25A0','\u00A0',
    };

    private static string DecodeNonUtf8(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var chars = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i] = b < 0x80 ? (char)b : Cp437High[b - 0x80];
            }
            return new string(chars);
        }
    }

    private static bool ReadExact(Stream s, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer[total..]);
            if (n <= 0)
                return false;
            total += n;
        }
        return true;
    }
}
