using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace PkgSender;

public partial class MainWindow : Window
{
    private bool _cleanupCompleted;
    private bool _cleanupRunning;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Closing += OnWindowClosing;
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_cleanupCompleted)
            return;

        var view = this.FindControl<Views.LibraryView>("MainLibraryView");
        if (view == null)
        {
            _cleanupCompleted = true;
            return;
        }

        e.Cancel = true;
        if (_cleanupRunning)
            return;
        _cleanupRunning = true;

        try
        {
            Hide();
            await Task.WhenAny(view.CleanupOnExitAsync(), Task.Delay(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _cleanupCompleted = true;
            Dispatcher.UIThread.Post(Close);
        }
    }
}
