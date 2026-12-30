using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LoopDPI.Core;

namespace PkgSender.Views;

/// <summary>Graphite settings dialog for archive streaming mode and temp cache directory.</summary>
public partial class SettingsDialog : Window
{
    public bool Saved { get; private set; }
    public AppSettings Settings { get; private set; }

    public SettingsDialog() : this(null) { }

    public SettingsDialog(Action<string>? clearCache)
    {
        AvaloniaXamlLoader.Load(this);
        Settings = AppSettings.Load();

        var extractBox = this.FindControl<CheckBox>("ExtractTempBox")!;
        var tempBox = this.FindControl<TextBox>("TempDirBox")!;
        var browseBtn = this.FindControl<Button>("BtnBrowse")!;
        var resetBtn = this.FindControl<Button>("BtnReset")!;
        var clearBtn = this.FindControl<Button>("BtnClearCache")!;
        var cancelBtn = this.FindControl<Button>("BtnCancel")!;
        var saveBtn = this.FindControl<Button>("BtnSave")!;

        string defaultDir = new AppSettings().GetEffectiveTempDir();
        extractBox.IsChecked = Settings.ExtractArchiveToTemp;
        tempBox.Watermark = defaultDir;
        tempBox.Text = Settings.TempDir;

        tempBox.TextChanged += (_, _) => RefreshDiskInfo();
        browseBtn.Click += async (_, _) => await BrowseTempDirAsync();
        resetBtn.Click += (_, _) =>
        {
            tempBox.Text = "";
            RefreshDiskInfo();
        };
        clearBtn.Click += async (_, _) =>
        {
            string eff = EffectiveDir();
            clearBtn.IsEnabled = false;
            try
            {
                await Task.Run(() =>
                {
                    if (clearCache != null)
                        clearCache(eff);
                    else
                        ArchiveCacheManager.CleanupOrphans(eff, activeTempFiles: null);
                });
            }
            finally
            {
                clearBtn.IsEnabled = true;
                RefreshDiskInfo();
            }
        };
        cancelBtn.Click += (_, _) => Close(false);
        saveBtn.Click += (_, _) =>
        {
            Settings.ExtractArchiveToTemp = extractBox.IsChecked == true;
            Settings.TempDir = (tempBox.Text ?? "").Trim();
            Settings.Save();
            Saved = true;
            Close(true);
        };

        RefreshDiskInfo();
    }

    private string EffectiveDir()
    {
        string raw = (this.FindControl<TextBox>("TempDirBox")!.Text ?? "").Trim();
        return string.IsNullOrWhiteSpace(raw) ? new AppSettings().GetEffectiveTempDir() : raw;
    }

    private async Task BrowseTempDirAsync()
    {
        var opts = new FolderPickerOpenOptions
        {
            Title = "Choose temp extraction folder",
            AllowMultiple = false,
        };
        try
        {
            string cur = EffectiveDir();
            if (Directory.Exists(cur))
            {
                var start = await StorageProvider.TryGetFolderFromPathAsync(cur);
                if (start != null)
                    opts.SuggestedStartLocation = start;
            }
        }
        catch
        {
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(opts);
        if (folders.Count > 0)
        {
            this.FindControl<TextBox>("TempDirBox")!.Text = folders[0].Path.LocalPath;
            RefreshDiskInfo();
        }
    }

    private void RefreshDiskInfo()
    {
        string eff = EffectiveDir();
        long? free = DiskSpaceHelper.GetAvailableFreeSpace(eff);
        long used = 0;
        try
        {
            if (Directory.Exists(eff))
            {
                foreach (var f in Directory.GetFiles(eff, "*.pkg.tmp", SearchOption.TopDirectoryOnly))
                {
                    try { used += new FileInfo(f).Length; } catch { }
                }
            }
        }
        catch
        {
        }

        string freeText = free.HasValue ? Program.FormatSize(free.Value) : "unknown";
        string usedText = used > 0 ? Program.FormatSize(used) : "0 B";
        this.FindControl<TextBlock>("DiskSpaceText")!.Text = $"Drive free: {freeText}  •  Cache used: {usedText}";
    }
}
