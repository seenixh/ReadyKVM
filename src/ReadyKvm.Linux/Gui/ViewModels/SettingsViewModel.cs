using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>
/// The Settings page: starting at login, notifications, this PC's mouse and keyboard, updates, the screen layout,
/// and recent activity.
/// </summary>
internal sealed class SettingsViewModel : ViewModel
{
    private const int ActivityLines = 14;
    private readonly MainViewModel _main;
    private ServiceStatus? _status;
    private ServiceOptions? _shown;
    private bool? _startsAtLogin;
    private bool _checkedStartup;
    private UpdateInfo? _update;
    private string? _updateStatus;
    private bool _checking;
    private bool _installing;
    private bool _installed;
    private bool _autoChecked;
    private string _screenText = string.Empty;
    private string? _shownOverride;
    private string _activity = string.Empty;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        CheckCommand = main.Act(CheckAsync, () => !_checking && !_installing && !_installed);
        InstallCommand = main.Act(InstallAsync, () => _update?.InstallerUrl is not null && !_installing && !_installed);
        ReleaseNotesCommand = main.Act(() => _main.Desktop.Open(_update?.ReleaseUrl ?? AppLinks.ReleasesUrl));
        SetScreenCommand = main.Act(() => SetScreenAsync(ScreenText), () => HasStatus && !string.IsNullOrWhiteSpace(ScreenText));
        AutoScreenCommand = main.Act(() => SetScreenAsync(null), () => _status?.ScreenOverride is not null);
        RestartServiceCommand = main.Act(RestartServiceAsync);
        OpenLogsCommand = main.Act(() => _main.Desktop.Open(_main.Desktop.LogFolder));
        OpenWebsiteCommand = main.Act(() => _main.Desktop.Open(AppLinks.RepositoryUrl));
        RefreshActivityCommand = main.Act(RefreshActivity);
    }

    public bool HasStatus => _status is not null;

    // ---- startup and notifications -------------------------------------------------------------------------

    /// <summary>Whether the background service is installed (so it can start at login).</summary>
    public bool CanStartAtLogin => _startsAtLogin is not null;

    public bool StartAtLogin
    {
        get => _startsAtLogin == true;
        set
        {
            if (_startsAtLogin is null || _startsAtLogin == value)
            {
                return;
            }

            _startsAtLogin = value;
            Raise();
            _ = SetStartAtLoginAsync(value);
        }
    }

    public string StartAtLoginDetail => CanStartAtLogin
        ? "Ready KVM runs in the background whenever you log in, so other PCs can use this one without opening this window."
        : "The background service isn't installed. Run install.sh from the Ready KVM download to install it.";

    public bool ShowNotifications
    {
        get => _shown?.ShowNotifications ?? false;
        set => Change(o => o with { ShowNotifications = value });
    }

    public bool CheckForUpdates
    {
        get => _shown?.CheckForUpdates ?? false;
        set => Change(o => o with { CheckForUpdates = value });
    }

    // ---- this PC's mouse and keyboard ----------------------------------------------------------------------

    public bool ControlOtherPcs
    {
        get => _shown?.ControlOtherPcs ?? false;
        set => Change(o => o with { ControlOtherPcs = value });
    }

    public bool BlockCorners
    {
        get => _shown?.BlockCorners ?? false;
        set => Change(o => o with { BlockCorners = value });
    }

    public bool Hotkeys
    {
        get => _shown?.Hotkeys ?? false;
        set => Change(o => o with { Hotkeys = value });
    }

    /// <summary>How this PC's mouse and keyboard reach other PCs, or why they can't.</summary>
    public string ControlDetail => _status switch
    {
        { ControlProblem: { } problem } => $"They can't now: {problem}",
        { ControlMethod: { } method, ControlHint: not null } =>
            $"Push the pointer past the edge of the screen that has another PC beside it in the layout (under Devices). Works through {method}. This PC is a virtual machine: Devices says which of its mouse settings this needs.",
        { ControlMethod: { } method } => $"Push the pointer past the edge of the screen that has another PC beside it in the layout (under Devices). Works through {method}.",
        _ => "Push the pointer past the edge of the screen that has another PC beside it in the layout (under Devices).",
    };

    // ---- updates -------------------------------------------------------------------------------------------

    public string VersionText => $"Ready KVM {_main.Updates.CurrentVersion} for Linux";

    public string? UpdateStatus
    {
        get => _updateStatus;
        private set
        {
            if (Set(ref _updateStatus, value))
            {
                Raise(nameof(HasUpdateStatus));
            }
        }
    }

    public bool HasUpdateStatus => _updateStatus is not null;

    /// <summary>The newer version found, e.g. "0.6.1".</summary>
    public string? FoundVersion => _update?.Version.ToString(3);

    public bool HasUpdate => _update is not null && !_installed;

    public string UpdateTitle => _update is null ? string.Empty : $"Version {FoundVersion} is available";

    /// <summary>The first lines of the release notes, as plain text.</summary>
    public string UpdateNotes => _update?.Notes is { } notes ? PlainNotes(notes) : string.Empty;

    public bool HasUpdateNotes => UpdateNotes.Length > 0;

    public bool Installing => _installing;

    /// <summary>The update is installed (the window restarts to finish).</summary>
    public bool Installed => _installed;

    public Command CheckCommand { get; }

    public Command InstallCommand { get; }

    public Command ReleaseNotesCommand { get; }

    // ---- screen ----------------------------------------------------------------------------------------------

    public string Screen => _status?.Screen ?? string.Empty;

    public string ScreenText
    {
        get => _screenText;
        set
        {
            if (Set(ref _screenText, value ?? string.Empty))
            {
                SetScreenCommand.Refresh();
            }
        }
    }

    public bool ScreenIsManual => _status?.ScreenOverride is not null;

    public Command SetScreenCommand { get; }

    public Command AutoScreenCommand { get; }

    // ---- about and activity ----------------------------------------------------------------------------------

    public string Activity
    {
        get => _activity;
        private set
        {
            if (Set(ref _activity, value))
            {
                Raise(nameof(HasActivity));
            }
        }
    }

    public bool HasActivity => _activity.Length > 0;

    public string SettingsFolder => _main.Desktop.SettingsFolder;

    public string Website => AppLinks.RepositoryUrl;

    public Command RestartServiceCommand { get; }

    public Command OpenLogsCommand { get; }

    public Command OpenWebsiteCommand { get; }

    public Command RefreshActivityCommand { get; }

    // ---- updating from the service -----------------------------------------------------------------------------

    internal void Apply(ServiceStatus? status, bool force)
    {
        var before = _status;
        _status = status;
        if (force || (before is null) != (status is null) || before?.Screen != status?.Screen
            || before?.ScreenOverride != status?.ScreenOverride || (!_main.OptionsPending && status?.Options != _shown))
        {
            _shown = status?.Options;
            if (status?.ScreenOverride != _shownOverride)
            {
                _shownOverride = status?.ScreenOverride;
                ScreenText = _shownOverride ?? string.Empty;
            }

            RaiseAll();
            SetScreenCommand.Refresh();
            AutoScreenCommand.Refresh();
        }

        // The service found an update: look at it here too, so it can be installed.
        if (status?.UpdateAvailable is not null && _update is null && !_autoChecked)
        {
            _autoChecked = true;
            _ = CheckQuietlyAsync();
        }

        if (!_checkedStartup)
        {
            _checkedStartup = true;
            _ = LoadStartupAsync();
        }
    }

    /// <summary>The page was opened.</summary>
    internal void Opened() => RefreshActivity();

    private void Change(Func<ServiceOptions, ServiceOptions> change)
    {
        if (_shown is null || change(_shown) == _shown)
        {
            return;
        }

        _shown = change(_shown);
        RaiseAll();
        _ = _main.ChangeOptionsAsync(change);
    }

    private async Task LoadStartupAsync()
    {
        _startsAtLogin = await _main.Desktop.StartsAtLoginAsync();
        Raise(nameof(CanStartAtLogin));
        Raise(nameof(StartAtLogin));
        Raise(nameof(StartAtLoginDetail));
    }

    private async Task SetStartAtLoginAsync(bool enabled)
    {
        try
        {
            await _main.Desktop.SetStartsAtLoginAsync(enabled);
        }
        catch (Exception ex)
        {
            _main.Problem = ex.Message;
        }

        await LoadStartupAsync();
    }

    private async Task CheckAsync()
    {
        _checking = true;
        CheckCommand.Refresh();
        UpdateStatus = "Checking for updates…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            SetUpdate(await _main.Updates.CheckAsync(timeout.Token));
            UpdateStatus = _update is null ? $"Ready KVM {_main.Updates.CurrentVersion} is the latest version."
                : _update.InstallerUrl is null ? $"Version {FoundVersion} is out, but it has no Linux download yet."
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            UpdateStatus = "Couldn't reach GitHub to check for updates. Check the network and try again.";
        }
        finally
        {
            _checking = false;
            CheckCommand.Refresh();
        }
    }

    private async Task CheckQuietlyAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            SetUpdate(await _main.Updates.CheckAsync(timeout.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // The Check button says why.
        }
    }

    private void SetUpdate(UpdateInfo? update)
    {
        _update = update;
        Raise(nameof(FoundVersion));
        Raise(nameof(HasUpdate));
        Raise(nameof(UpdateTitle));
        Raise(nameof(UpdateNotes));
        Raise(nameof(HasUpdateNotes));
        InstallCommand.Refresh();
        _main.RaiseStatus();
    }

    private async Task InstallAsync()
    {
        if (_update is not { } update)
        {
            return;
        }

        _installing = true;
        Raise(nameof(Installing));
        InstallCommand.Refresh();
        CheckCommand.Refresh();
        try
        {
            var progress = new Progress<string>(text => UpdateStatus = text);
            await _main.Updates.InstallAsync(update, progress, CancellationToken.None);
            _installed = true;
            UpdateStatus = $"Ready KVM is updated to {FoundVersion}. Restarting this window…";
            Raise(nameof(Installed));
            Raise(nameof(HasUpdate));
            _main.RaiseStatus();
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            _main.Desktop.Restart();
        }
        catch (Exception ex)
        {
            UpdateStatus = $"The update didn't install: {ex.Message}";
        }
        finally
        {
            _installing = false;
            Raise(nameof(Installing));
            InstallCommand.Refresh();
            CheckCommand.Refresh();
        }
    }

    private async Task SetScreenAsync(string? layout)
    {
        if (await _main.SendAsync(new ControlRequest(ControlCommand.SetScreen) { Text = layout }))
        {
            await Task.Delay(TimeSpan.FromSeconds(5.5)); // it reads the layout every 5 seconds
            await _main.RefreshAsync();
        }
    }

    private async Task RestartServiceAsync()
    {
        await _main.Desktop.StartServiceAsync(restart: true);
        await Task.Delay(TimeSpan.FromSeconds(2));
        await _main.RefreshAsync();
        RefreshActivity();
    }

    private void RefreshActivity() => Activity = string.Join("\n", _main.Desktop.RecentActivity(ActivityLines));

    /// <summary>Release notes without Markdown's marks, cut to a few lines.</summary>
    internal static string PlainNotes(string markdown)
    {
        var lines = markdown.Replace("\r", string.Empty).Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Select(l => l.TrimStart('#', ' ').Replace("**", string.Empty).Replace("`", string.Empty))
            .Select(l => l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("* ", StringComparison.Ordinal) ? "• " + l[2..] : l)
            .Take(8)
            .ToList();
        return string.Join("\n", lines);
    }
}
