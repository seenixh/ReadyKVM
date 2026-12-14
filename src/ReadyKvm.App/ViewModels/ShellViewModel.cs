using System.ComponentModel;
using System.Windows.Threading;
using ReadyKvm.Core;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.App.ViewModels;

/// <summary>Root view model: page view models plus the sidebar status card.</summary>
public sealed class ShellViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private readonly UiThrottle _refresh;
    private readonly UpdatesModel _updates;

    public ShellViewModel(ReadyKvmHost host, Dispatcher dispatcher, string? profile, UpdatesModel updates)
    {
        _host = host;
        _updates = updates;
        Devices = new DevicesViewModel(host);
        Sharing = new SharingViewModel(host);
        AutoDisable = new AutoDisableViewModel(host);
        Security = new SecurityViewModel(host);
        Settings = new SettingsViewModel(host, profile, updates);

        _refresh = new UiThrottle(dispatcher, TimeSpan.FromMilliseconds(120), Refresh);
        updates.PropertyChanged += OnUpdatesChanged;
        host.StatusChanged += _refresh.Request;
        host.LayoutChanged += _refresh.Request;
        host.Settings.Changed += _refresh.Request;
        host.Watcher.Changed += _ => _refresh.Request();
        host.Trust.Changed += _refresh.Request;
        host.Peers.ApprovalsChanged += _refresh.Request;
        Refresh();
    }

    public event Action? Refreshed;

    public DevicesViewModel Devices { get; }

    public SharingViewModel Sharing { get; }

    public AutoDisableViewModel AutoDisable { get; }

    public SecurityViewModel Security { get; }

    public SettingsViewModel Settings { get; }

    /// <summary>"active", "paused", "auto" or "error".</summary>
    public string StatusKind { get; private set; } = "active";

    /// <summary>A newer version is on GitHub and isn't skipped (shown as a link in the sidebar).</summary>
    public bool UpdateAvailable => _updates.ShowBadge;

    public string UpdateHint => _updates.Available is { } update ? $"Update available: {update.VersionText}" : string.Empty;

    private void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UpdatesModel.ShowBadge) or nameof(UpdatesModel.Available))
        {
            OnPropertyChanged(nameof(UpdateAvailable));
            OnPropertyChanged(nameof(UpdateHint));
        }
    }

    public string StatusTitle { get; private set; } = string.Empty;

    public string StatusDetail { get; private set; } = string.Empty;

    /// <summary>Short status for the tray tooltip.</summary>
    public string TrayStatus { get; private set; } = string.Empty;

    public bool IsPaused
    {
        get => _host.Status == SharingStatus.PausedByUser;
        set => _host.SetManualPause(value);
    }

    public void Refresh()
    {
        var connected = _host.Peers.Peers.Count(p => p.IsConnected);
        var active = _host.Engine.ActiveMachine;
        var controlledBy = _host.Engine.ControlledBy;

        if (_host.Peers.StartupError is { } error)
        {
            StatusKind = "error";
            StatusTitle = "Can't accept connections";
            StatusDetail = error;
        }
        else
        {
            switch (_host.Status)
            {
                case SharingStatus.PausedByUser:
                    StatusKind = "paused";
                    StatusTitle = "Sharing paused";
                    StatusDetail = "Turn it back on to use your other PCs from here.";
                    break;
                case SharingStatus.PausedByApp:
                    StatusKind = "auto";
                    StatusTitle = $"Paused for {_host.PausedByApp}";
                    StatusDetail = "Sharing resumes when it closes.";
                    break;
                default:
                    StatusKind = "active";
                    StatusTitle = "Sharing is on";
                    StatusDetail = active != _host.LocalId
                        ? $"Pointer is on {_host.Peers.Get(active)?.Name ?? "another PC"}"
                        : controlledBy != Guid.Empty
                            ? $"Controlled from {_host.Peers.Get(controlledBy)?.Name ?? "another PC"}"
                            : connected switch
                            {
                                0 => "No other PCs connected",
                                1 => "1 other PC connected",
                                _ => $"{connected} other PCs connected",
                            };
                    break;
            }
        }

        TrayStatus = StatusKind == "active" ? StatusDetail : StatusTitle;
        RaiseAll();

        Devices.Refresh();
        Sharing.Refresh();
        AutoDisable.Refresh();
        Security.Refresh();
        Settings.Refresh();
        Refreshed?.Invoke();
    }
}
