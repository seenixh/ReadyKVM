using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using ReadyKvm.App.ViewModels;
using ReadyKvm.App.Views;

namespace ReadyKvm.App;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell;
    private readonly Dictionary<RadioButton, UserControl> _pages;
    private bool _allowClose;

    public MainWindow(ShellViewModel shell)
    {
        InitializeComponent();
        _shell = shell;
        DataContext = shell;

        _pages = new Dictionary<RadioButton, UserControl>
        {
            [NavDevices] = new DevicesView { DataContext = shell.Devices },
            [NavSharing] = new SharingView { DataContext = shell.Sharing },
            [NavAutoDisable] = new AutoDisableView { DataContext = shell.AutoDisable },
            [NavSecurity] = new SecurityView { DataContext = shell.Security },
            [NavSettings] = new SettingsView { DataContext = shell.Settings },
        };

        shell.Refreshed += UpdateStatusDot;
        UpdateStatusDot();
        NavDevices.IsChecked = true;
    }

    /// <summary>Raised when the user closes the window (it hides to the tray instead).</summary>
    public event Action? HiddenToTray;

    public void ShowPage(string name)
    {
        var target = name switch
        {
            "security" => NavSecurity,
            "autodisable" => NavAutoDisable,
            "sharing" => NavSharing,
            "settings" => NavSettings,
            _ => NavDevices,
        };
        target.IsChecked = true;
    }

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke();
        }

        base.OnClosing(e);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton button && _pages is not null && _pages.TryGetValue(button, out var page))
        {
            PageHost.Content = page;
            PageScroller.ScrollToTop();
        }
    }

    private void Update_Click(object sender, RoutedEventArgs e) => ShowPage("settings");

    private void UpdateStatusDot()
    {
        var key = _shell.StatusKind switch
        {
            "paused" => "SystemFillColorNeutralBrush",
            "auto" => "SystemFillColorCautionBrush",
            "error" => "SystemFillColorCriticalBrush",
            _ => "SystemFillColorSuccessBrush",
        };
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, key);
    }
}
