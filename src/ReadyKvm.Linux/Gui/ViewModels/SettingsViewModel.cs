using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Updates;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>
/// The Settings page: starting at login, notifications, this PC's mouse and keyboard, sleeping and locking, updates,
/// the screen layout, and problems and logs.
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
    private bool _anyway;
    private string? _updateProblem;
    private string? _outcome;
    private UpdateProgress _progress;
    private UpdateMemory _memory;
    private CancellationTokenSource? _download;
    private string? _savedLogs;

    /// <summary>The sizes of a corner to choose from, in pixels.</summary>
    private static readonly int[] Corners = [10, AppSettings.DefaultCornerPixels, 80];
    private string _screenText = string.Empty;
    private string? _shownOverride;
    private string _activity = string.Empty;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        if (main.Updates.TakeOutcome() is { } outcome)
        {
            _outcome = outcome.Installed ? outcome.Text : null;
            _updateProblem = outcome.Installed ? null : outcome.Text;
        }

        _memory = main.Updates.Memory;
        SkipCommand = main.Act(ToggleSkip, () => _update is not null && !_installing && !_installed);
        CancelDownloadCommand = new Command(() => _download?.Cancel());
        OpenReleasesCommand = main.Act(() => _main.Desktop.Open(AppLinks.ReleasesUrl));
        OpenIssuesCommand = main.Act(() => _main.Desktop.Open(AppLinks.IssuesUrl));
        SaveLogsCommand = main.Act(async () => await SaveLogsAsync());
        ReportProblemCommand = main.Act(ReportProblemAsync);
        ShowSavedLogsCommand = main.Act(() => _main.Desktop.Open(Path.GetDirectoryName(_savedLogs)!));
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

    /// <summary>How big the corners are: small, normal or large.</summary>
    public int CornerSizeIndex
    {
        get
        {
            var pixels = _shown?.CornerPixels ?? AppSettings.DefaultCornerPixels;
            return Array.IndexOf(Corners, Corners.MinBy(c => Math.Abs(c - pixels)));
        }
        set
        {
            if (value >= 0 && value < Corners.Length && value != CornerSizeIndex)
            {
                Change(o => o with { CornerPixels = Corners[value] });
            }
        }
    }

    public int EdgeResistanceIndex
    {
        get => (int)(_shown?.EdgeResistance ?? EdgeResistance.Light);
        set
        {
            if (Enum.IsDefined((EdgeResistance)value))
            {
                Change(o => o with { EdgeResistance = (EdgeResistance)value });
            }
        }
    }

    // ---- sleeping and locking ------------------------------------------------------------------------------

    public bool WakeSleepingPcs
    {
        get => _shown?.WakeSleepingPcs ?? false;
        set => Change(o => o with { WakeSleepingPcs = value });
    }

    public bool LockTogether
    {
        get => _shown?.LockTogether ?? false;
        set => Change(o => o with { LockTogether = value });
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

    /// <summary>Something that went wrong, or why the update waits.</summary>
    public string? UpdateProblem
    {
        get => _updateProblem;
        private set
        {
            if (Set(ref _updateProblem, value))
            {
                Raise(nameof(HasUpdateProblem));
            }
        }
    }

    public bool HasUpdateProblem => _updateProblem is not null;

    /// <summary>"Updated to version 0.10.1.", in the window an update opened again.</summary>
    public string? UpdatedText => _outcome;

    public bool WasUpdated => _outcome is not null;

    /// <summary>This window was opened by an update, and the page says how it went.</summary>
    public bool HasOutcome => _outcome is not null || _updateProblem is not null;

    /// <summary>"Last checked today at 14:05."</summary>
    public string LastCheckedText => _memory.LastCheckUtc is { } t ? $"Last checked {When(t.ToLocalTime())}." : "Not checked yet.";

    /// <summary>The newer version found, e.g. "0.6.1".</summary>
    public string? FoundVersion => _update?.Version.ToString(3);

    /// <summary>The newer version found, unless it's skipped.</summary>
    public string? NewVersion => _update is not null && !Skipped ? FoundVersion : null;

    public bool IsSkipped(string version) => _memory.SkipVersion == version;

    public bool Skipped => _update is not null && _memory.SkipVersion == FoundVersion;

    public string SkipText => Skipped ? "Don't skip it" : "Skip this version";

    public bool HasUpdate => _update is not null && !_installed;

    public string UpdateTitle => _update is null ? string.Empty : $"Version {FoundVersion} is available{(Skipped ? " (skipped)" : string.Empty)}";

    public string InstallText => _anyway ? "Install anyway" : "Download and install";

    /// <summary>How far the download is, from 0 to 1.</summary>
    public double Progress => _progress.Fraction ?? 0;

    public bool ProgressUnknown => _progress.Fraction is null;

    public bool CanCancelDownload => _installing && _progress.CanCancel;

    /// <summary>The first lines of the release notes, as plain text.</summary>
    public string UpdateNotes => _update?.Notes is { } notes ? PlainNotes(notes) : string.Empty;

    public bool HasUpdateNotes => UpdateNotes.Length > 0;

    public bool Installing => _installing;

    /// <summary>The update is installed (the window restarts to finish).</summary>
    public bool Installed => _installed;

    public Command CheckCommand { get; }

    public Command InstallCommand { get; }

    public Command ReleaseNotesCommand { get; }

    public Command SkipCommand { get; }

    public Command CancelDownloadCommand { get; }

    public Command OpenReleasesCommand { get; }

    public Command OpenIssuesCommand { get; }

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

    // ---- problems and logs -----------------------------------------------------------------------------------

    public Command SaveLogsCommand { get; }

    public Command ReportProblemCommand { get; }

    public Command ShowSavedLogsCommand { get; }

    /// <summary>Where the logs were last saved to, while the window is open.</summary>
    public string SavedLogsText => _savedLogs is null ? string.Empty
        : $"The logs are saved in one file: {_savedLogs}\nSend it to whoever is looking into the problem, or attach it to a report on GitHub.";

    public bool HasSavedLogs => _savedLogs is not null;

    /// <summary>Asks where, and saves the logs there in one file. False if it was canceled.</summary>
    private async Task<bool> SaveLogsAsync()
    {
        if (await _main.Desktop.PickSaveFileAsync("Save Ready KVM's logs", LogReport.FileName) is not { } path)
        {
            return false;
        }

        var service = await _main.AskReportAsync();
        await _main.Desktop.SaveLogsAsync(path, service);
        _savedLogs = path;
        Raise(nameof(SavedLogsText));
        Raise(nameof(HasSavedLogs));
        return true;
    }

    /// <summary>Saves the logs, then opens GitHub's form for a new issue, with the version and system filled in.</summary>
    private async Task ReportProblemAsync()
    {
        if (await SaveLogsAsync())
        {
            _main.Desktop.Open(LinuxReports.IssueUrl);
        }
    }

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

        if (_anyway && !_installing && status?.UpdateWaits is null)
        {
            // The reason to wait is over.
            _anyway = false;
            UpdateProblem = null;
            Raise(nameof(InstallText));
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
        UpdateProblem = null;
        UpdateStatus = "Checking GitHub for a new version…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            SetUpdate(await _main.Updates.CheckAsync(timeout.Token));
            UpdateStatus = _update is null ? "This is the newest version."
                : _update.InstallerUrl is null ? $"Version {FoundVersion} is out, but it has no Linux download yet."
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            UpdateStatus = null;
            UpdateProblem = "Couldn't reach GitHub. Check the internet connection and try again.";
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
        _memory = _main.Updates.Memory;
        RaiseUpdate();
    }

    private void RaiseUpdate()
    {
        Raise(nameof(LastCheckedText));
        Raise(nameof(FoundVersion));
        Raise(nameof(HasUpdate));
        Raise(nameof(UpdateTitle));
        Raise(nameof(UpdateNotes));
        Raise(nameof(HasUpdateNotes));
        Raise(nameof(SkipText));
        InstallCommand.Refresh();
        SkipCommand.Refresh();
        _main.RaiseStatus();
    }

    private void ToggleSkip()
    {
        var skip = !Skipped;
        _main.Updates.Skip(skip ? FoundVersion : null);
        _memory = _main.Updates.Memory;
        UpdateStatus = skip ? $"No more reminders about version {FoundVersion}. It stays here if you change your mind." : null;
        RaiseUpdate();
    }

    private void Show(UpdateProgress progress)
    {
        _progress = progress;
        UpdateStatus = progress.Text;
        Raise(nameof(Progress));
        Raise(nameof(ProgressUnknown));
        Raise(nameof(CanCancelDownload));
    }

    /// <summary>"today at 14:05", "yesterday at 09:30" or "2026-12-03 at 09:30".</summary>
    private static string When(DateTime local) =>
        (local.Date == DateTime.Today ? "today" : local.Date == DateTime.Today.AddDays(-1) ? "yesterday" : local.ToString("yyyy-MM-dd")) + $" at {local:HH:mm}";

    private async Task InstallAsync()
    {
        if (_update is not { } update)
        {
            return;
        }

        // In the middle of using the PCs together, it says so first; a second click installs it anyway.
        await _main.RefreshAsync();
        if (!_anyway && _main.Status?.UpdateWaits is { } reason)
        {
            _anyway = true;
            UpdateProblem = $"{reason} Click Install anyway, or install it later.";
            Raise(nameof(InstallText));
            return;
        }

        var anyway = _anyway;
        _installing = true;
        UpdateProblem = null;
        Raise(nameof(Installing));
        InstallCommand.Refresh();
        CheckCommand.Refresh();
        SkipCommand.Refresh();
        using var download = _download = new CancellationTokenSource();
        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (_installing && !_installed)
                {
                    Show(p);
                }
            });
            await _main.Updates.InstallAsync(update, progress, anyway ? null : WaitsAsync, download.Token);
            _installed = true;
            UpdateStatus = $"Ready KVM is updated to {FoundVersion}. Restarting this window…";
            Raise(nameof(Installed));
            Raise(nameof(HasUpdate));
            _main.RaiseStatus();
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            _main.Desktop.Restart();
        }
        catch (UpdateWaitsException ex)
        {
            _anyway = true;
            UpdateStatus = null;
            UpdateProblem = $"The update is downloaded and waits. {ex.Message} Click Install anyway, or install it later.";
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            UpdateStatus = "The download was canceled.";
        }
        catch (Exception ex)
        {
            Log.Error("The update didn't install", ex);
            UpdateStatus = null;
            UpdateProblem = $"The update didn't install: {ex.Message}";
        }
        finally
        {
            _installing = false;
            _download = null;
            Raise(nameof(Installing));
            Raise(nameof(InstallText));
            Raise(nameof(CanCancelDownload));
            InstallCommand.Refresh();
            CheckCommand.Refresh();
            SkipCommand.Refresh();
        }

        async Task<string?> WaitsAsync()
        {
            var answer = await _main.AskStatusAsync();
            return answer?.UpdateWaits;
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

    /// <summary>Release notes without Markdown's marks.</summary>
    internal static string PlainNotes(string markdown)
    {
        var lines = markdown.Replace("\r", string.Empty).Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Select(l => l.TrimStart('#', ' ').Replace("**", string.Empty).Replace("`", string.Empty))
            .Select(l => l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("* ", StringComparison.Ordinal) ? "• " + l[2..] : l)
            .Take(60)
            .ToList();
        return string.Join("\n", lines);
    }
}
