using System;
using System.IO;
using System.Text.Json;

namespace LoopDPI.Core;

public sealed class AppSettings
{
    public string PsIp { get; set; } = "192.168.1.105";
    public string PcIp { get; set; } = "192.168.1.100";
    public string RemoteDir { get; set; } = "/data/homebrew";
    public int ChunkSize { get; set; } = 2 * 1024 * 1024;
    public bool UpdateCheck { get; set; } = true;
    public bool AboutShown { get; set; } = false;
    /// <summary>Last folder-picker location (parent of the last pick) — the picker reopens there.</summary>
    public string LastPickFolder { get; set; } = "";
    /// <summary>Optional temp directory for opt-in archive extraction cache (empty = OS temp default).</summary>
    public string TempDir { get; set; } = "";
    /// <summary>Opt-in: extract compressed archives to TempDir instead of live RAM streaming (default false).</summary>
    public bool ExtractArchiveToTemp { get; set; } = false;

    public string GetEffectiveTempDir() =>
        !string.IsNullOrWhiteSpace(TempDir)
            ? TempDir
            : Path.Combine(Path.GetTempPath(), "PkgSender", "archive-cache");

    public AppSettings()
    {
    }

    public AppSettings(string psIp, string pcIp)
    {
        PsIp = psIp;
        PcIp = pcIp;
    }

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LoopDPI-Sender", "settings.json");

    public static AppSettings Load() => Load(FilePath);

    public static AppSettings Load(string filePath)
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(filePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(filePath));
                if (loaded == null)
                    return s;
                if (!string.IsNullOrWhiteSpace(loaded.PsIp))
                    s.PsIp = loaded.PsIp.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.PcIp))
                    s.PcIp = loaded.PcIp.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.RemoteDir))
                    s.RemoteDir = loaded.RemoteDir.Trim();
                if (loaded.ChunkSize >= 64 * 1024 && loaded.ChunkSize <= 64 * 1024 * 1024)
                    s.ChunkSize = loaded.ChunkSize;
                s.UpdateCheck = loaded.UpdateCheck;
                s.AboutShown = loaded.AboutShown;
                if (!string.IsNullOrWhiteSpace(loaded.LastPickFolder))
                    s.LastPickFolder = loaded.LastPickFolder.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.TempDir))
                    s.TempDir = loaded.TempDir.Trim();
                s.ExtractArchiveToTemp = loaded.ExtractArchiveToTemp;
                return s;
            }
        }
        catch
        {
        }
        return s;
    }

    public void Save() => Save(FilePath);

    public void Save(string filePath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, JsonSerializer.Serialize(this));
        }
        catch
        {
        }
    }
}
