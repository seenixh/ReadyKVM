using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using ReadyKvm.Core.Updates;

namespace ReadyKvm.Windows.Updates;

// Ported from Ready Data Backup: the same card and steps, for an app that installs updates only after a click. It
// depends on nothing of WPF.

/// <summary>What the Updates card needs from the app it's in.</summary>
public interface IUpdatesHost
{
    /// <summary>"Ready KVM", for the texts.</summary>
    string AppName { get; }
    /// <summary>The app's data folder: updates.json goes there (and a test copy's downloads).</summary>
    string DataFolder { get; }
    /// <summary>"Check for updates automatically", kept in the app's own settings.</summary>
    bool CheckForUpdates { get; set; }
    /// <summary>
    /// What installing an update right now would interrupt (another PC is using this one, the keyboard and mouse are on
    /// another PC, files are being copied), or null.
    /// </summary>
    UpdateWarning? WouldInterrupt();
    /// <summary>Shows the warning and asks whether to update anyway.</summary>
    bool Confirm(UpdateWarning warning);
    /// <summary>Whether Windows asks for administrator approval when Setup starts (not when the app has it already).</summary>
    bool AsksForApproval { get; }
    /// <summary>Where the tray's "Update available" sends you.</summary>
    string NoticeWhere { get; }
    /// <summary>What Download and install does, under the new version's notes.</summary>
    string HowText { get; }
    void Log(string text, bool warning = false);
}

/// <summary>
/// The Updates card: checks GitHub for a new version (a minute after start and about once a day, unless turned off),
/// shows it with its notes, and installs it only when Download and install is clicked: the installer is downloaded,
/// verified and run with /UPDATE=click. Once Setup has its administrator rights it asks the app to close (the event
/// <see cref="CloseEventName"/>), and at the end it opens the app again on this card, which then says how it went
/// (once). A skipped version is shown but not offered by the tray.
/// </summary>
public sealed class UpdatesModel : INotifyPropertyChanged
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(20);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(30);

    private readonly GitHubUpdates _updates;
    private readonly IUpdatesHost _host;
    private readonly string _stateFile;
    private readonly UpdateState _state;
    private readonly bool _quick = ProjectLinks.TestSetting("QUICK") == "1";
    private DateTime _nextTryUtc;
    private bool _checkSoon;
    private bool _checkedThisRun;
    private CancellationTokenSource? _download;
    private bool _downloadCanceled;
    private string? _loggedVersion;
    private bool _testActionDone;
    private bool _restartedBySetup;

    private ReleaseInfo? _available;
    private string? _updated;
    private string? _pendingRender;
    private string? _status;
    private string? _problem;
    private bool _checking, _downloading, _installing;
    private double _progress;

    public UpdatesModel(GitHubUpdates updates, IUpdatesHost host)
    {
        _updates = updates;
        _host = host;
        _stateFile = Path.Combine(host.DataFolder, UpdateState.FileName);
        _state = UpdateState.Load(_stateFile);
        _nextTryUtc = DateTime.UtcNow + (_quick ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>For the tray (title, text): a new version, said once per version (not for a skipped one).</summary>
    public event Action<string, string>? Notice;
    /// <summary>Setup has started: close the app completely. Setup opens it again afterwards.</summary>
    public event Action? ExitRequested;
    /// <summary>Show this card: after an update, or for a test.</summary>
    public event Action? ShowRequested;
    /// <summary>A test copy's request to draw the card into a PNG file.</summary>
    public event Action<string>? RenderRequested;

    // ---- What the card shows --------------------------------------------------------------------------

    public string AppName => _host.AppName;
    public string VersionText => "Version " + CurrentVersionText;
    public string CurrentVersionText => GitHubUpdates.ParseVersion(_updates.CurrentVersion) is { } v ? GitHubUpdates.Format(v) : _updates.CurrentVersion;
    public string LastCheckedText => _state.LastCheckUtc is { } t ? "Last checked " + When(t.ToLocalTime()) + "." : "Not checked yet.";
    public string IntroText => $"New versions of {_host.AppName} are published on GitHub. The app can look for them and install one when you click.";

    /// <summary>"Updated to version X." after Setup opened the app again (kept while it runs).</summary>
    public string? UpdatedText { get => _updated; private set => Set(ref _updated, value); }
    /// <summary>A line under the version: checking, up to date, downloading, skipped.</summary>
    public string? Status { get => _status; private set => Set(ref _status, value); }
    /// <summary>Something that went wrong (shown in red).</summary>
    public string? Problem { get => _problem; private set => Set(ref _problem, value); }

    public ReleaseInfo? Available
    {
        get => _available;
        private set
        {
            _available = value;
            Changed(nameof(Available), nameof(HasUpdate), nameof(ShowBadge), nameof(NewTitle), nameof(Notes), nameof(IsSkipped),
                nameof(SkipText), nameof(CanInstall), nameof(ReleasePageUrl));
        }
    }

    public bool HasUpdate => _available != null;
    /// <summary>The badge in the navigation pane and the banner: a new version that isn't skipped.</summary>
    public bool ShowBadge => _available != null && !IsSkipped;
    public string NewTitle => _available == null ? "" : $"Version {_available.VersionText} is available" + (IsSkipped ? " (skipped)" : "");
    public string Notes => _available == null ? "" : GitHubUpdates.NotesToPlainText(_available.Notes) is { Length: > 0 } n ? n : "No notes were published for this version.";
    public bool IsSkipped => _available != null && _state.IsSkipped(_available);
    public string SkipText => IsSkipped ? "Don't skip it" : "Skip this version";
    public string ReleasePageUrl => _available?.PageUrl ?? ProjectLinks.ReleasesUrl;

    public bool IsChecking { get => _checking; private set { if (Set(ref _checking, value)) ChangedButtons(); } }
    public bool IsDownloading { get => _downloading; private set { if (Set(ref _downloading, value)) ChangedButtons(); } }
    public bool IsInstalling { get => _installing; private set { if (Set(ref _installing, value)) ChangedButtons(); } }
    /// <summary>The download, 0 to 100.</summary>
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    public string InstallText => _downloading ? "Cancel" : _installing ? "Installing…" : "Download and install";
    public bool CanInstall => _available != null && !_checking && !_installing;
    public bool CanCheck => !_checking && !_downloading && !_installing;
    public bool CanSkip => _available != null && !_installing;
    public string HowText => _host.HowText;

    public bool CheckForUpdates
    {
        get => _host.CheckForUpdates;
        set
        {
            if (value == _host.CheckForUpdates) return;
            _host.CheckForUpdates = value;
            _host.Log("Updates: check automatically " + (value ? "on" : "off") + ".");
            // Turned on: a check happens shortly.
            if (value)
            {
                _checkSoon = true;
                _nextTryUtc = DateTime.UtcNow;
            }
            Changed(nameof(CheckForUpdates));
        }
    }

    public string ClickOnlyText =>
        "Updates are installed only when you click Download and install, because Setup needs administrator rights. If your PCs are using " +
        $"each other or copying files right then, {_host.AppName} says what that interrupts and asks first.";
    public string CheckSendsText =>
        "Only a request to GitHub for the newest release, like opening the releases page in a browser. Nothing about you or your PCs.";
    public string RepositoryUrl => ProjectLinks.RepositoryUrl;
    public string RepositoryText => ProjectLinks.RepositoryUrl.Replace("https://", "");
    public string ReleasesUrl => ProjectLinks.ReleasesUrl;
    public string IssuesUrl => ProjectLinks.IssuesUrl;

    // ---- Starting --------------------------------------------------------------------------------------

    /// <summary>
    /// Says how an update started last time went (<paramref name="restartedBySetup"/>: Setup opened this copy at its
    /// end), then checks on <see cref="Tick"/>. Shows the card when there's something to say.
    /// </summary>
    public void Start(bool restartedBySetup)
    {
        _restartedBySetup = restartedBySetup;
        var outcome = _state.AfterStart(_updates.CurrentVersion, restartedBySetup, UpdateState.IsSetupRunning, out var version, out var reason);
        if (outcome != UpdateOutcome.None) Save();
        if (outcome == UpdateOutcome.Installed)
        {
            UpdatedText = $"Updated to version {CurrentVersionText}.";
            _host.Log($"Updated to version {CurrentVersionText}.");
        }
        else if (outcome == UpdateOutcome.NotInstalled)
        {
            Problem = $"Version {version} wasn't installed, so this is still version {CurrentVersionText}." + (reason is { } r ? " " + r : "");
            _host.Log($"{Problem} Setup's log: {_state.InstallerLog}", warning: true);
        }
        if (outcome != UpdateOutcome.None || restartedBySetup) ShowRequested?.Invoke();
    }

    /// <summary>Called every second or so by the app.</summary>
    public void Tick()
    {
        if (_checking || _downloading || _installing) return;
        var now = DateTime.UtcNow;
        if (now < _nextTryUtc) return;
        _nextTryUtc = now + TimeSpan.FromMinutes(1);
        // A minute after start (so a new version found before shows again), then about once a day.
        bool due = _checkSoon || _host.CheckForUpdates &&
                   (!_checkedThisRun || _state.LastCheckUtc is not { } last || last > now || now - last >= CheckEvery);
        if (!due) return;
        _checkSoon = false;
        _checkedThisRun = true;
        _ = CheckAsync(manual: false);
    }

    // ---- Checking --------------------------------------------------------------------------------------

    public async Task CheckAsync(bool manual)
    {
        if (!CanCheck) return;
        IsChecking = true;
        if (manual) Problem = null;
        Status = "Checking GitHub for a new version…";
        bool ok = false;
        try
        {
            var r = await _updates.CheckAsync();
            var now = DateTime.UtcNow;
            switch (r.Outcome)
            {
                case UpdateCheckOutcome.UpdateAvailable:
                    ok = true;
                    _state.LastCheckUtc = now;
                    Available = r.Release;
                    var v = r.Release!.VersionText;
                    Status = null; // the new version's box says it
                    if (_loggedVersion != v) _host.Log($"Update check: version {v} is available (this is {CurrentVersionText}).");
                    _loggedVersion = v;
                    if (!IsSkipped && _state.Announced != v)
                    {
                        _state.Announced = v;
                        if (!manual) Notice?.Invoke("Update available", $"{_host.AppName} {v} is available. {_host.NoticeWhere}");
                    }
                    Save();
                    break;
                case UpdateCheckOutcome.UpToDate:
                case UpdateCheckOutcome.NoReleases:
                    ok = true;
                    _state.LastCheckUtc = now;
                    _loggedVersion = "";
                    Save();
                    Available = null;
                    Status = r.Outcome == UpdateCheckOutcome.NoReleases ? "No versions have been published on GitHub yet." : "This is the newest version.";
                    if (manual) _host.Log($"Update check: version {CurrentVersionText} is the newest.");
                    break;
                default:
                    _nextTryUtc = now + RetryAfterError;
                    Status = null;
                    if (manual) Problem = r.Error ?? "The update check didn't work. Try again later.";
                    _host.Log("Update check failed: " + r.Error, warning: manual);
                    break;
            }
        }
        catch (Exception ex)
        {
            Status = null;
            if (manual) Problem = "The update check didn't work: " + ex.Message;
            _host.Log("Update check failed: " + ex.Message, warning: manual);
        }
        finally
        {
            IsChecking = false;
            Changed(nameof(LastCheckedText));
        }
        if (ok) RunTestAction();
    }

    /// <summary>Skip this version (or stop skipping it).</summary>
    public void ToggleSkip()
    {
        if (_available is not { } u || _installing) return;
        bool skip = !IsSkipped;
        _state.SkipVersion = skip ? u.VersionText : null;
        Save();
        _host.Log(skip ? $"Version {u.VersionText} is skipped." : $"Version {u.VersionText} isn't skipped any more.");
        Status = skip ? $"No more reminders about version {u.VersionText}. It stays here if you change your mind." : null;
        Changed(nameof(IsSkipped), nameof(SkipText), nameof(NewTitle), nameof(ShowBadge));
    }

    // ---- Installing ------------------------------------------------------------------------------------

    /// <summary>
    /// Download and install (Cancel while downloading): downloads and verifies the installer, then starts Setup
    /// (Windows asks for administrator approval) and asks the app to close; Setup opens it again afterwards.
    /// </summary>
    public async Task InstallOrCancelAsync()
    {
        if (_downloading)
        {
            _downloadCanceled = true;
            _download?.Cancel();
            return;
        }
        if (_available is not { } release || !CanInstall) return;
        UpdateWarning? agreed = null;
        if (!GoAhead(ref agreed)) return;

        Problem = null;
        Progress = 0;
        Status = $"Downloading version {release.VersionText}…";
        _downloadCanceled = false;
        _download = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        IsDownloading = true;
        string path;
        try
        {
            var progress = new Progress<double>(p => Progress = p * 100);
            var folder = ProjectLinks.IsTestCopy ? Path.Combine(_host.DataFolder, "Updates") : null;
            path = await _updates.DownloadInstallerAsync(release, progress, _download.Token, folder);
        }
        catch (OperationCanceledException) when (_downloadCanceled)
        {
            Status = "The download was canceled.";
            return;
        }
        catch (Exception ex)
        {
            Status = null;
            Problem = ex switch
            {
                InvalidOperationException => ex.Message,
                OperationCanceledException => "The download took too long. Try again.",
                _ => "The download didn't work. Check the internet connection and try again.",
            };
            _host.Log($"Downloading version {release.VersionText} didn't work: {ex.Message}", warning: true);
            return;
        }
        finally
        {
            IsDownloading = false;
            _download?.Dispose();
            _download = null;
        }

        // (The PCs may be using each other by now. If not: the verified download is used again next time.)
        if (!GoAhead(ref agreed))
        {
            Status = UpdateWarning.Downloaded;
            return;
        }

        IsInstalling = true;
        Status = _host.AsksForApproval ? "Starting Setup. Windows asks for administrator approval…" : "Starting Setup…";
        _state.Installing = release.VersionText;
        _state.InstallerLog = GitHubUpdates.SetupLogPath(path);
        _state.InstallerPid = 0;
        Save();
        // Setup sets this once it has its administrator rights: then the app closes, and Setup opens it again at the end.
        using var close = new EventWaitHandle(false, EventResetMode.ManualReset, CloseEventName(Environment.ProcessId));
        Process? setup;
        try
        {
            setup = GitHubUpdates.StartInstaller(path);
        }
        catch (Exception ex)
        {
            setup = null;
            Problem = "Setup couldn't be started: " + ex.Message;
        }
        if (setup == null)
        {
            NotStarted(Problem ?? "The update wasn't installed: Windows' administrator prompt was declined.");
            return;
        }
        using (setup)
        {
            try { _state.InstallerPid = setup.Id; } catch (InvalidOperationException) { }
            Save();
            _host.Log($"Installing update {release.VersionText} from {path}.");
            if (_host.AsksForApproval) Status = "Waiting for Windows' administrator approval…";

            using var stopWaiting = new CancellationTokenSource();
            var asked = WaitAsync(close, stopWaiting.Token);
            var ended = setup.WaitForExitAsync();
            if (await Task.WhenAny(asked, ended) == asked)
            {
                Status = $"Setup is installing version {release.VersionText}. {_host.AppName} closes now and opens again when it's done.";
                _host.Log("Setup asked the app to close for the update.");
                ExitRequested?.Invoke();
                return;
            }
            // Setup ended without asking: the administrator prompt was declined, or Setup stopped first.
            stopWaiting.Cancel();
            int code = -1;
            try { code = setup.ExitCode; } catch (InvalidOperationException) { }
            NotStarted("The update wasn't installed. " + (code is 7 or 8 ? GitHubUpdates.DescribeSetupExit(code, path)
                : $"Setup ended before it started installing, for example because Windows' administrator prompt was declined (code {code})."));
        }
    }

    /// <summary>
    /// Asks first if the update would interrupt something the user didn't agree to yet (<paramref name="agreed"/>: the
    /// warning they went ahead after).
    /// </summary>
    private bool GoAhead(ref UpdateWarning? agreed)
    {
        if (_host.WouldInterrupt() is not { } warning || agreed?.Covers(warning) == true) return true;
        var yes = _host.Confirm(warning);
        _host.Log($"The update would interrupt PCs that are in use{(warning.CutsOffCopy ? " and a copy of files" : "")}: {(yes ? "installing it anyway" : "not now")}.");
        if (yes) agreed = warning;
        return yes;
    }

    /// <summary>The event Setup sets to ask the app (this process ID) to close for the update it started.</summary>
    public static string CloseEventName(int processId) => @"Local\ReadyKVM.UpdateClose." + processId;

    private void NotStarted(string problem)
    {
        Problem = problem;
        Status = null;
        _state.Installing = null;
        _state.InstallerPid = 0;
        Save();
        IsInstalling = false;
        _host.Log(problem, warning: true);
    }

    private static Task WaitAsync(WaitHandle handle, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => done.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        var canceling = ct.Register(() => done.TrySetCanceled());
        done.Task.ContinueWith(_ =>
        {
            registration.Unregister(null);
            canceling.Dispose();
        }, TaskScheduler.Default);
        return done.Task;
    }

    // ---- Links -----------------------------------------------------------------------------------------

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------

    /// <summary>
    /// A test copy's test step, after its first check: READYKVM_TEST_ACTION=install, skip or render:file.png;
    /// READYKVM_TEST_AFTER instead in the copy Setup opens again (which inherits the first one's environment).
    /// </summary>
    private void RunTestAction()
    {
        if (_testActionDone || ProjectLinks.TestSetting(_restartedBySetup ? "AFTER" : "ACTION") is not { } action) return;
        _testActionDone = true;
        _host.Log("Test: " + action);
        if (action == "install" && _available != null) _ = InstallOrCancelAsync();
        else if (action == "skip" && _available != null) ToggleSkip();
        else if (action.StartsWith("render:", StringComparison.Ordinal))
        {
            // The card may only be created now (ShowRequested): it takes the request when it's loaded.
            _pendingRender = action[7..];
            ShowRequested?.Invoke();
            RenderRequested?.Invoke(_pendingRender);
        }
    }

    /// <summary>The app's settings changed: show the switch as it is now.</summary>
    public void SettingsChanged() => Changed(nameof(CheckForUpdates));

    /// <summary>A test copy's picture request that's waiting for the card (null if none).</summary>
    public string? TakePendingRender()
    {
        var file = _pendingRender;
        _pendingRender = null;
        return file;
    }

    private void Save()
    {
        try { _state.Save(_stateFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host.Log("Couldn't save the update state: " + ex.Message, warning: true);
        }
    }

    private static string When(DateTime local)
    {
        var day = local.Date == DateTime.Today ? "today" : local.Date == DateTime.Today.AddDays(-1) ? "yesterday" : local.ToString("MMMM d");
        return $"{day} at {local:t}";
    }

    private void ChangedButtons() =>
        Changed(nameof(InstallText), nameof(CanInstall), nameof(CanCheck), nameof(CanSkip));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void Changed(params string[] names)
    {
        foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }
}
