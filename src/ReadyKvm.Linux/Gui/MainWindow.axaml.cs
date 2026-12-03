using Avalonia.Controls;
using Avalonia.Threading;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Gui.ViewModels;

namespace ReadyKvm.Linux.Gui;

internal partial class MainWindow : Window
{
    private readonly DispatcherTimer? _timer;

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>The window, asking the service for its status every second while it's open.</summary>
    public MainWindow(MainViewModel model)
        : this()
    {
        DataContext = model;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await RefreshAsync(model);
        Opened += async (_, _) =>
        {
            await RefreshAsync(model);
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private static async Task RefreshAsync(MainViewModel model)
    {
        try
        {
            await model.RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Warn($"Window: couldn't get the status: {ex.Message}");
        }
    }
}
