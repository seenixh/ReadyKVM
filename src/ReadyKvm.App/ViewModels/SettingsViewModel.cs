using System.ComponentModel;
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
    private bool? _lockScreenChanging; // what the switch was turned to, while Windows sets it up
    private string? _lockScreenProblem;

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

    /// <summary>
    /// The lock screen helper (a Windows service) is installed and running. Turning it on or off asks Windows for
    /// permission; meanwhile the switch shows what was asked for.
    /// </summary>
    public bool LockScreenOn
    {
        get => _lockScreenChanging ?? ServiceSetup.IsRunning();
        set
        {
            if (_lockScreenChanging is null && value != ServiceSetup.IsRunning())
            {
                _ = ChangeLockScreenAsync(value);
            }
        }
    }

    /// <summary>Off can always be chosen; on only from an installed copy (see <see cref="ServiceSetup.CanInstallFromHere"/>).</summary>
    public bool CanChangeLockScreen => _lockScreenChanging is null && (ServiceSetup.IsRunning() || ServiceSetup.CanInstallFromHere());

    public string LockScreenStatus
    {
        get
        {
            if (_lockScreenChanging is { } on)
            {
                return on ? "Turning it on…" : "Turning it off…";
            }

            if (_lockScreenProblem is { } problem)
            {
                return problem;
            }

            if (ServiceSetup.IsRunning())
            {
                return "While this PC is locked, your other PCs can still move the pointer and type on its lock screen, for example to enter your PIN.";
            }

            return ServiceSetup.CanInstallFromHere()
                ? "Off. Turn it on so your other PCs can move the pointer and type on this PC's lock screen while it's locked. Windows asks for permission, since it adds a small Windows service."
                : "This copy of Ready KVM isn't in a protected folder such as Program Files, so it can't add the lock screen helper. Install Ready KVM with its installer to use this.";
        }
    }

    private async Task ChangeLockScreenAsync(bool on)
    {
        _lockScreenChanging = on;
        _lockScreenProblem = null;
        RaiseAll();
        try
        {
            var code = await ServiceSetup.ChangeAsync(on);
            if (code == 0)
            {
                Log.Info(on ? "Lock screen helper turned on" : "Lock screen helper turned off");
            }
            else
            {
                Log.Warn($"Turning the lock screen helper {(on ? "on" : "off")} failed with code {code}");
                _lockScreenProblem = $"Windows couldn't {(on ? "add" : "remove")} the lock screen helper (error {code}).";
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // "No" to Windows' question: nothing changes.
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Warn($"Turning the lock screen helper {(on ? "on" : "off")} failed: {ex.Message}");
            _lockScreenProblem = $"Windows couldn't {(on ? "add" : "remove")} the lock screen helper ({ex.Message}).";
        }
        finally
        {
            _lockScreenChanging = null;
            RaiseAll();
        }
    }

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
