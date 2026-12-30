using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using LoopDPI.Core;
using ReactiveUI;

namespace PkgSender.Views;

public sealed class ArchiveEntryChoice : ReactiveObject
{
    public ArchiveEntryInfo Entry { get; init; } = null!;
    public string Title { get; init; } = "";
    public string Meta { get; init; } = "";
    public string EntryKey { get; init; } = "";
    public string SizeText { get; init; } = "";

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }
}

/// <summary>Multi-PKG picker dialog for selecting entries inside a .zip/.rar/.7z archive.</summary>
public partial class ArchivePickerDialog : Window
{
    public ObservableCollection<ArchiveEntryChoice> Choices { get; } = new();

    public ArchivePickerDialog()
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = this;
        this.FindControl<Button>("BtnSelectAll")!.Click += (_, _) =>
        {
            foreach (var c in Choices) c.IsSelected = true;
            UpdateOkButton();
        };
        this.FindControl<Button>("BtnSelectNone")!.Click += (_, _) =>
        {
            foreach (var c in Choices) c.IsSelected = false;
            UpdateOkButton();
        };
        this.FindControl<Button>("BtnOk")!.Click += (_, _) =>
            Close(Choices.Where(c => c.IsSelected).Select(c => c.Entry).ToList());
        this.FindControl<Button>("BtnCancel")!.Click += (_, _) => Close(null);
    }

    public ArchivePickerDialog(string archivePath, IReadOnlyList<ArchiveEntryInfo> entries) : this()
    {
        var titleText = this.FindControl<TextBlock>("ArchiveTitleText")!;
        titleText.Text = Path.GetFileName(archivePath);
        ToolTip.SetTip(titleText, archivePath);
        this.FindControl<TextBlock>("SubtitleText")!.Text =
            $"{entries.Count} PKG file{(entries.Count == 1 ? "" : "s")} found inside archive";

        foreach (var e in entries)
        {
            var info = e.PkgInfo;
            string role = info == null ? "Game"
                : info.IsDlc ? "DLC"
                : info.ContentType.Equals("gp", StringComparison.OrdinalIgnoreCase) ? "Update"
                : "Game";
            string id = !string.IsNullOrWhiteSpace(info?.TitleId) ? info!.TitleId : info?.ContentId ?? "";
            string ver = !string.IsNullOrWhiteSpace(info?.Version) ? $" • v{info!.Version.TrimStart('v', 'V')}" : "";
            string plat = !string.IsNullOrWhiteSpace(info?.Platform) ? info!.Platform + " • " : "";
            string meta = $"{plat}{role}" + (string.IsNullOrEmpty(id) ? "" : $" • {id}") + ver;

            var choice = new ArchiveEntryChoice
            {
                Entry = e,
                Title = !string.IsNullOrWhiteSpace(info?.Title) ? info!.Title : e.EntryFileName,
                Meta = meta,
                EntryKey = e.EntryKey,
                SizeText = Program.FormatSize(e.UncompressedSize),
                IsSelected = true,
            };
            choice.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ArchiveEntryChoice.IsSelected))
                    UpdateOkButton();
            };
            Choices.Add(choice);
        }
        UpdateOkButton();
    }

    private void UpdateOkButton()
    {
        int n = Choices.Count(c => c.IsSelected);
        var btn = this.FindControl<Button>("BtnOk")!;
        btn.Content = n > 0 ? $"Queue selected ({n})" : "Queue selected";
        btn.IsEnabled = n > 0;
    }
}
