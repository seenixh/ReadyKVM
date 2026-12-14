using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using ReadyKvm.App.Services;
using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private readonly string? _profile;
    private bool? _lockScreenChanging; // what the switch was turned to, while Windows sets it up
    private string? _lockScreenProblem;

    public SettingsViewModel(ReadyKvmHost host, string? profile, UpdatesModel updates)
    {
        _host = host;
        _profile = profile;
        Updates = updates;

        OpenLogsCommand = new RelayCommand(() =>
        {
            var folder = Path.GetDirectoryName(Log.FilePath);
            if (folder is not null)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
        });
    }

    /// <summary>The Updates and source code card.</summary>
    public UpdatesModel Updates { get; }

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

    /// <summary>
    /// The input helper (a Windows service) is installed and running. Turning it on or off asks Windows for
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
                return "Your other PCs can use this PC's lock screen (for example to enter your PIN), UAC prompts and windows running as administrator.";
            }

            return ServiceSetup.CanInstallFromHere()
                ? "Off. Turn it on so your other PCs can use this PC's lock screen, UAC prompts and windows running as administrator. Windows asks for permission, since it adds a small Windows service."
                : "This copy of Ready KVM isn't in a protected folder such as Program Files, so it can't add the input helper. Install Ready KVM with its installer to use this.";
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
                Log.Info(on ? "Input helper turned on" : "Input helper turned off");
            }
            else
            {
                Log.Warn($"Turning the input helper {(on ? "on" : "off")} failed with code {code}");
                _lockScreenProblem = $"Windows couldn't {(on ? "add" : "remove")} the input helper (error {code}).";
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // "No" to Windows' question: nothing changes.
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Warn($"Turning the input helper {(on ? "on" : "off")} failed: {ex.Message}");
            _lockScreenProblem = $"Windows couldn't {(on ? "add" : "remove")} the input helper ({ex.Message}).";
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

    public string Version => $"Ready KVM {Updates.CurrentVersionText}";

    public ICommand OpenLogsCommand { get; }

    public void Refresh()
    {
        RaiseAll();
        Updates.SettingsChanged(); // "Check for updates automatically" may have changed in settings.json
    }
}
