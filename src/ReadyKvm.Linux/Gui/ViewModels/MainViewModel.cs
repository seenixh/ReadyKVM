using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

internal enum GuiPage
{
    Devices,
    Sharing,
    Security,
    Settings,
}

/// <summary>
/// The window: asks the background service for its status about once a second, shows it on four pages, and
/// sends it the changes made there. The window holds no settings of its own, so it can close at any time.
/// </summary>
internal sealed class MainViewModel : ViewModel
{
    private readonly IServiceLink _link;
    private ServiceStatus? _status;
    private bool _loaded;
    private bool _refreshing;
    private string? _problem;
    private GuiPage _page = GuiPage.Devices;
    private ServiceOptions? _pendingOptions;
    private int _optionChanges;

    public MainViewModel(IServiceLink link, IDesktop desktop, IUpdates updates)
    {
        _link = link;
        Desktop = desktop;
        Updates = updates;
        PauseCommand = Act(() => SendAsync(new ControlRequest(ControlCommand.Pause) { Flag = !Paused }), () => Running);
        StartServiceCommand = Act(StartServiceAsync, () => NotRunning);
        DismissProblemCommand = new Command(() => Problem = null);
        ShowSettingsCommand = new Command(() => Page = GuiPage.Settings);
        Devices = new DevicesViewModel(this);
        Sharing = new SharingViewModel(this);
        Security = new SecurityViewModel(this);
        Settings = new SettingsViewModel(this);
        if (Settings.HasOutcome)
        {
            _page = GuiPage.Settings; // opened again by an update: say how it went
        }
    }

    public IDesktop Desktop { get; }

    public IUpdates Updates { get; }

    public DevicesViewModel Devices { get; }

    public SharingViewModel Sharing { get; }

    public SecurityViewModel Security { get; }

    public SettingsViewModel Settings { get; }

    public Command PauseCommand { get; }

    public Command StartServiceCommand { get; }

    public Command DismissProblemCommand { get; }

    public Command ShowSettingsCommand { get; }

    /// <summary>The latest status, or null when the service isn't running (or hasn't answered yet).</summary>
    public ServiceStatus? Status => _status;

    public bool Running => _status is not null;

    /// <summary>The service was asked and isn't running.</summary>
    public bool NotRunning => _loaded && _status is null;

    public bool Paused => _status?.Paused == true;

    /// <summary>The "isn't running" note covers the page (except Settings, which works without the service).</summary>
    public bool CoverPage => NotRunning && _page != GuiPage.Settings;

    /// <summary>A settings change is on its way, so the status may still show the settings from before it.</summary>
    public bool OptionsPending => _pendingOptions is not null;

    // ---- pages ---------------------------------------------------------------------------------------------

    public GuiPage Page
    {
        get => _page;
        set
        {
            if (Set(ref _page, value))
            {
                Raise(nameof(ShowDevices));
                Raise(nameof(ShowSharing));
                Raise(nameof(ShowSecurity));
                Raise(nameof(ShowSettings));
                Raise(nameof(CoverPage));
                if (value == GuiPage.Settings)
                {
                    Settings.Opened();
                }
            }
        }
    }

    public bool ShowDevices
    {
        get => _page == GuiPage.Devices;
        set => Show(GuiPage.Devices, value);
    }

    public bool ShowSharing
    {
        get => _page == GuiPage.Sharing;
        set => Show(GuiPage.Sharing, value);
    }

    public bool ShowSecurity
    {
        get => _page == GuiPage.Security;
        set => Show(GuiPage.Security, value);
    }

    public bool ShowSettings
    {
        get => _page == GuiPage.Settings;
        set => Show(GuiPage.Settings, value);
    }

    // ---- the status card -----------------------------------------------------------------------------------

    public string StatusTitle => Summary().Title;

    public string StatusDetail => Summary().Detail;

    public bool StatusGood => Summary().Tone == Tone.Good;

    public bool StatusWarn => Summary().Tone == Tone.Warn;

    public bool StatusBad => Summary().Tone == Tone.Bad;

    public string PauseText => Paused ? "Resume" : "Pause";

    /// <summary>"Version 0.6.1 is available", when the service or the Settings page found one.</summary>
    public string? UpdateHint => (Settings.NewVersion ?? _status?.UpdateAvailable) is { } version && !Settings.IsSkipped(version) ? $"Version {version} is available" : null;

    public bool HasUpdateHint => UpdateHint is not null && !Settings.Installed;

    // ---- problems ------------------------------------------------------------------------------------------

    /// <summary>Why the last change didn't work, shown above the page until dismissed.</summary>
    public string? Problem
    {
        get => _problem;
        set
        {
            if (Set(ref _problem, value))
            {
                Raise(nameof(HasProblem));
            }
        }
    }

    public bool HasProblem => _problem is not null;

    /// <summary>A button's action whose failure is shown above the page.</summary>
    public Command Act(Func<Task> run, Func<bool>? canRun = null) => new(run, canRun) { OnFailed = m => Problem = m };

    public Command Act(Action run, Func<bool>? canRun = null) => new(run, canRun) { OnFailed = m => Problem = m };

    // ---- talking to the service ----------------------------------------------------------------------------

    /// <summary>Asks the service for its status (skipped while the last ask is still out).</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var response = await _link.SendAsync(new ControlRequest(ControlCommand.Status));
            if (response is null || response.Status is not null)
            {
                Apply(response?.Status);
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>The service's status now, without showing it (from any thread).</summary>
    public async Task<ServiceStatus?> AskStatusAsync() =>
        (await _link.SendAsync(new ControlRequest(ControlCommand.Status)).ConfigureAwait(false))?.Status;

    /// <summary>What the service says about itself for a report, or null if it isn't running.</summary>
    public async Task<IReadOnlyList<string>?> AskReportAsync() =>
        (await _link.SendAsync(new ControlRequest(ControlCommand.Report)))?.Report;

    /// <summary>Sends a change; true if the service made it. Otherwise the reason is shown.</summary>
    public async Task<bool> SendAsync(ControlRequest request)
    {
        if (await TrySendAsync(request) is { } error)
        {
            Problem = error;
            return false;
        }

        return true;
    }

    /// <summary>Sends a change; null if the service made it, otherwise why not (for the page to show where it fits).</summary>
    public async Task<string?> TrySendAsync(ControlRequest request)
    {
        var response = await _link.SendAsync(request);
        if (response is null)
        {
            Apply(null);
            return "Ready KVM isn't running in the background, so that couldn't be changed. Start it first.";
        }

        if (response.Status is { } status)
        {
            Apply(status);
        }

        return response.Error;
    }

    /// <summary>Changes some of the clipboard, file and notification settings (several quick changes all count).</summary>
    public async Task ChangeOptionsAsync(Func<ServiceOptions, ServiceOptions> change)
    {
        if ((_pendingOptions ?? _status?.Options) is not { } current)
        {
            return;
        }

        var options = change(current);
        _pendingOptions = options;
        var number = ++_optionChanges;
        var done = false;
        try
        {
            done = await SendAsync(new ControlRequest(ControlCommand.SetOptions) { Options = options });
        }
        finally
        {
            if (number == _optionChanges)
            {
                _pendingOptions = null;
                if (!done)
                {
                    // Show the settings as they really are again.
                    Apply(_status, force: true);
                }
            }
        }
    }

    private async Task StartServiceAsync()
    {
        await Desktop.StartServiceAsync();
        for (var i = 0; i < 20 && !Running; i++)
        {
            await Task.Delay(250);
            await RefreshAsync();
        }

        if (!Running)
        {
            Problem = "Ready KVM didn't start. Recent activity on the Settings page may say why.";
        }
    }

    private void Apply(ServiceStatus? status, bool force = false)
    {
        var changed = force || !_loaded || !Equals(status, _status);
        _status = status;
        _loaded = true;
        if (!changed)
        {
            return;
        }

        if (status is not null && _problem?.StartsWith("Ready KVM isn't running", StringComparison.Ordinal) == true)
        {
            Problem = null;
        }

        Devices.Apply(status);
        Sharing.Apply(status, force);
        Security.Apply(status);
        Settings.Apply(status, force);
        RaiseStatus();
    }

    /// <summary>The status card and everything that depends on whether the service runs.</summary>
    internal void RaiseStatus()
    {
        Raise(nameof(Status));
        Raise(nameof(Running));
        Raise(nameof(NotRunning));
        Raise(nameof(CoverPage));
        Raise(nameof(Paused));
        Raise(nameof(StatusTitle));
        Raise(nameof(StatusDetail));
        Raise(nameof(StatusGood));
        Raise(nameof(StatusWarn));
        Raise(nameof(StatusBad));
        Raise(nameof(PauseText));
        Raise(nameof(UpdateHint));
        Raise(nameof(HasUpdateHint));
        PauseCommand.Refresh();
        StartServiceCommand.Refresh();
    }

    private void Show(GuiPage page, bool show)
    {
        if (show)
        {
            Page = page;
        }
    }

    private enum Tone
    {
        Idle,
        Good,
        Warn,
        Bad,
    }

    private (string Title, string Detail, Tone Tone) Summary()
    {
        if (!_loaded)
        {
            return ("Starting…", "Looking for Ready KVM's background service.", Tone.Idle);
        }

        if (_status is not { } s)
        {
            return ("Not running", "Other PCs can't use this PC until Ready KVM starts.", Tone.Bad);
        }

        if (s.Paused)
        {
            return ("Paused", "Mouse and keyboard sharing is off on this PC until you resume.", Tone.Warn);
        }

        if (s.PointerOn is { } pointerOn)
        {
            return ("Controlling", $"This PC's mouse and keyboard are on {pointerOn}.", Tone.Good);
        }

        if (s.InputProblem is not null)
        {
            return ("Needs permission", "Other PCs can't control this PC yet. Devices says how to fix it.", Tone.Bad);
        }

        if (s.NetworkProblem is not null)
        {
            return ("Network problem", "Ready KVM can't use the network. Devices says why.", Tone.Bad);
        }

        if (s.Transfer is { } transfer)
        {
            return ("Copying files", $"{transfer.Text}.", Tone.Good);
        }

        if (s.ControlledBy is { } controller)
        {
            return ("In use", $"{controller} is using this PC.", Tone.Good);
        }

        var connected = s.Peers.Where(p => p.Connected).ToList();
        return connected.Count switch
        {
            0 => ("Ready", "No other PCs are connected yet.", Tone.Idle),
            1 => ("Ready", $"Connected to {connected[0].Name}.", Tone.Good),
            _ => ("Ready", $"Connected to {connected.Count} PCs.", Tone.Good),
        };
    }
}
