using System;
using System.IO;

namespace LoopDPI.Core;

public sealed class InsufficientDiskSpaceException : IOException
{
    public long RequiredBytes { get; }
    public long AvailableBytes { get; }
    public string TempDirectory { get; }

    public InsufficientDiskSpaceException(long requiredBytes, long availableBytes, string tempDirectory)
        : base($"Insufficient disk space in '{tempDirectory}': need {requiredBytes} bytes, {availableBytes} bytes available.")
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
        TempDirectory = tempDirectory;
    }
}

public static class DiskSpaceHelper
{
    public static long? GetAvailableFreeSpace(string directoryPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                return null;
            string full = Path.GetFullPath(directoryPath);
            string? target;
            if (OperatingSystem.IsWindows())
            {
                target = Path.GetPathRoot(full);
            }
            else
            {
                // On POSIX/mobile platforms, pass an existing directory path (not just "/")
                // so mounted volumes report their own free space rather than rootfs.
                target = full;
                while (!string.IsNullOrEmpty(target) && !Directory.Exists(target))
                    target = Path.GetDirectoryName(target);
                if (string.IsNullOrEmpty(target))
                    target = Path.GetPathRoot(full);
            }
            if (string.IsNullOrEmpty(target))
                return null;
            var di = new DriveInfo(target);
            return di.IsReady ? di.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    public static long CalculateRequiredBytes(long uncompressedSize)
    {
        long margin = Math.Clamp(uncompressedSize / 20, 4L * 1024 * 1024, 128L * 1024 * 1024);
        return uncompressedSize + margin;
    }
}
