using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using LoopDPI.Core;

namespace PkgSender.Views;

public partial class UpdateDialog : Window
{
    private readonly UpdateService.Release _info;

    public UpdateDialog(UpdateService.Release info)
    {
        _info = info;
        AvaloniaXamlLoader.Load(this);

        string heading = string.IsNullOrWhiteSpace(info.Name)
            || string.Equals(info.Name.Trim(), info.Tag.Trim(), StringComparison.OrdinalIgnoreCase)
            ? $"{UpdateService.AppVersion} → {info.Tag}"
            : $"{info.Name}  ({UpdateService.AppVersion} → {info.Tag})";

        if (this.FindControl<TextBlock>("VersionText") is { } versionText)
            versionText.Text = heading;

        string[] lines = (info.Body ?? "").Split('\n');
        if (this.FindControl<TextBox>("NotesBox") is { } notesBox)
            notesBox.Text = string.Join('\n', lines.Length > 12 ? lines[..12] : lines);

        if (this.FindControl<Button>("LaterButton") is { } laterBtn)
            laterBtn.Click += (_, _) => Close();

        if (this.FindControl<Button>("OpenReleaseButton") is { } openBtn)
            openBtn.Click += (_, _) => OpenReleasePage();
    }

    private void OpenReleasePage()
    {
        string url = UpdateService.GetReleasePageUrl(_info);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Close();
        }
        catch (Exception ex)
        {
            if (this.FindControl<TextBlock>("ErrorText") is { } errText)
                errText.Text = $"Could not open the release page ({url}): {ex.Message}";
            if (this.FindControl<Border>("ErrorBanner") is { } errBanner)
                errBanner.IsVisible = true;
        }
    }
}
