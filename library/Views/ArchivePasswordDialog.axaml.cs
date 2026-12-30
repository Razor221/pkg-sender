using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using LoopDPI.Core;

namespace PkgSender.Views;

/// <summary>Graphite modal password prompt with inline async archive validation.</summary>
public partial class ArchivePasswordDialog : Window
{
    private readonly Func<string, CancellationToken, Task<ArchiveInspectResult>>? _validateAsync;
    private readonly CancellationTokenSource _cts = new();
    private bool _checking;

    public bool Confirmed { get; private set; }
    public string? Password { get; private set; }
    public ArchiveInspectResult? Result { get; private set; }

    public ArchivePasswordDialog()
    {
        AvaloniaXamlLoader.Load(this);
        var pwdBox = this.FindControl<TextBox>("PasswordBox")!;
        var showBox = this.FindControl<CheckBox>("ShowPwdBox")!;
        var unlockBtn = this.FindControl<Button>("UnlockButton")!;
        var cancelBtn = this.FindControl<Button>("CancelButton")!;

        showBox.IsCheckedChanged += (_, _) =>
            pwdBox.PasswordChar = showBox.IsChecked == true ? '\0' : '•';

        unlockBtn.Click += async (_, _) => await TryUnlockAsync();
        cancelBtn.Click += (_, _) => CancelAndClose();
        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelAndClose();
            }
            else if (e.Key == Key.Enter && !_checking)
            {
                e.Handled = true;
                await TryUnlockAsync();
            }
        };
        Opened += (_, _) => pwdBox.Focus();
        Closed += (_, _) =>
        {
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
        };
    }

    public ArchivePasswordDialog(
        string archivePath,
        Func<string, CancellationToken, Task<ArchiveInspectResult>> validateAsync) : this()
    {
        _validateAsync = validateAsync;
        var nameText = this.FindControl<TextBlock>("ArchiveNameText")!;
        nameText.Text = Path.GetFileName(archivePath);
        ToolTip.SetTip(nameText, archivePath);
    }

    private void CancelAndClose()
    {
        try { _cts.Cancel(); } catch { }
        Confirmed = false;
        Close(false);
    }

    private void ShowError(string message)
    {
        var banner = this.FindControl<Border>("ErrorBanner")!;
        var text = this.FindControl<TextBlock>("ErrorText")!;
        text.Text = message;
        banner.IsVisible = true;
    }

    private void HideError()
    {
        this.FindControl<Border>("ErrorBanner")!.IsVisible = false;
    }

    private async Task TryUnlockAsync()
    {
        if (_checking)
            return;

        var pwdBox = this.FindControl<TextBox>("PasswordBox")!;
        var unlockBtn = this.FindControl<Button>("UnlockButton")!;
        var cancelBtn = this.FindControl<Button>("CancelButton")!;
        string pwd = pwdBox.Text ?? "";

        if (string.IsNullOrEmpty(pwd))
        {
            ShowError("Please enter a password.");
            pwdBox.Focus();
            return;
        }

        if (_validateAsync == null)
        {
            Password = pwd;
            Confirmed = true;
            Close(true);
            return;
        }

        _checking = true;
        HideError();
        unlockBtn.IsEnabled = false;
        cancelBtn.IsEnabled = false;
        unlockBtn.Content = "Checking…";
        pwdBox.IsEnabled = false;

        try
        {
            var res = await _validateAsync(pwd, _cts.Token);
            if (res.Status == ArchiveStatus.Ok)
            {
                Password = pwd;
                Result = res;
                Confirmed = true;
                Close(true);
                return;
            }

            if (res.Status == ArchiveStatus.WrongPassword)
                ShowError("Incorrect password — please try again.");
            else
                ShowError(string.IsNullOrWhiteSpace(res.ErrorMessage)
                    ? $"Could not open archive ({res.Status})."
                    : res.ErrorMessage);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowError("Error checking archive: " + ex.Message);
        }
        finally
        {
            _checking = false;
            unlockBtn.IsEnabled = true;
            cancelBtn.IsEnabled = true;
            unlockBtn.Content = "Unlock";
            pwdBox.IsEnabled = true;
            pwdBox.Focus();
            pwdBox.SelectAll();
        }
    }
}
