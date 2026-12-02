using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using ReadyKvm.App.Services;
using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;

namespace ReadyKvm.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private readonly string? _profile;
    private readonly UpdateService _updates;

    public SettingsViewModel(ReadyKvmHost host, string? profile, UpdateService updates, Dispatcher dispatcher)
    {
        _host = host;
        _profile = profile;
        _updates = updates;
        updates.Changed += () => dispatcher.BeginInvoke(RaiseAll);

        OpenLogsCommand = new RelayCommand(() =>
        {
            var folder = Path.GetDirectoryName(Log.FilePath);
            if (folder is not null)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
        });
        CheckUpdatesCommand = new RelayCommand(async () => await _updates.CheckAsync(manual: true), () => !_updates.IsBusy);
        InstallUpdateCommand = new RelayCommand(async () => await _updates.InstallAsync(), () => !_updates.IsBusy && _updates.Available is not null);
        OpenReleaseCommand = new RelayCommand(() => UpdateService.OpenUrl(_updates.Available?.ReleaseUrl ?? AppLinks.ReleasesUrl));
        OpenRepositoryCommand = new RelayCommand(() => UpdateService.OpenUrl(AppLinks.RepositoryUrl));
    }

    public bool StartWithWindows
    {
        // Read from Windows itself: the installer may have turned this on.
        get => StartupRegistration.IsEnabled(_profile);
        set
        {
            StartupRegistration.Apply(value, _profile);
            _host.Settings.Update(s => s.StartWithWindows = value);
        }
    }

    public bool StartMinimized
    {
        get => _host.Settings.Current.StartMinimized;
        set => _host.Settings.Update(s => s.StartMinimized = value);
    }

    public bool ShowNotifications
    {
        get => _host.Settings.Current.ShowNotifications;
        set => _host.Settings.Update(s => s.ShowNotifications = value);
    }

    public bool HotkeysEnabled
    {
        get => _host.Settings.Current.HotkeysEnabled;
        set => _host.Settings.Update(s => s.HotkeysEnabled = value);
    }

    public bool BlockCornerSwitching
    {
        get => _host.Settings.Current.BlockCornerSwitching;
        set => _host.Settings.Update(s => s.BlockCornerSwitching = value);
    }

    public bool CheckForUpdates
    {
        get => _host.Settings.Current.CheckForUpdates;
        set => _host.Settings.Update(s => s.CheckForUpdates = value);
    }

    /// <summary>The lock-screen service is installed and running.</summary>
    public bool LockScreenOn => ServiceSetup.IsRunning();

    public string LockScreenState => LockScreenOn ? "On" : "Off";

    public string LockScreenStatus => LockScreenOn
        ? "While this PC is locked, your other PCs can still move the pointer and type on its lock screen, for example to enter your PIN."
        : "To turn this on, run the Ready KVM installer on this PC and keep “Let my other PCs use this PC's lock screen” selected.";

    public string MachineName => _host.Settings.Current.MachineName;

    public string MachineId => _host.LocalId.ToString();

    public string Ports => $"TCP {_host.Peers.ListenPort} (connections) · UDP {_host.Settings.Current.DiscoveryPort} (discovery)";

    public string? PortError => _host.Peers.StartupError;

    public bool HasPortError => PortError is not null;

    public string Version => $"Ready KVM {_updates.CurrentVersion}";

    public string UpdateStatus => _updates.Status;

    public bool UpdateAvailable => _updates.Available is not null;

    public string UpdateTitle => _updates.Available is { } update ? $"Ready KVM {update.Version.ToString(3)} is available" : string.Empty;

    public string RepositoryLabel => AppLinks.RepositoryUrl.Replace("https://", string.Empty);

    public ICommand OpenLogsCommand { get; }

    public ICommand CheckUpdatesCommand { get; }

    public ICommand InstallUpdateCommand { get; }

    public ICommand OpenReleaseCommand { get; }

    public ICommand OpenRepositoryCommand { get; }

    public void Refresh() => RaiseAll();
}
