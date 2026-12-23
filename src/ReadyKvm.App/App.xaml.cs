using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using ReadyKvm.App.Overlays;
using ReadyKvm.App.Services;
using ReadyKvm.App.ViewModels;
using ReadyKvm.Core;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;
using ReadyKvm.Windows;
using ReadyKvm.Windows.Updates;
using Microsoft.Win32;

namespace ReadyKvm.App;

/// <summary>
/// Command line:
///   --minimized            start in the notification area
///   --profile NAME         separate settings (lets two copies run on one PC for testing)
///   --port N               TCP port for connections (default 51900)
///   --discovery-port N     UDP port for discovery (default 51901)
///   --local-only           accept connections from this PC only, no LAN discovery (diagnostics)
///   --page NAME            open on a page: devices, sharing, autodisable, security, settings
///   --after-update         Setup opened Ready KVM again after Download and install: say how it went
/// A copy with a profile keeps its options in READYKVM_PROFILE, READYKVM_LOCAL_ONLY, READYKVM_PORT and
/// READYKVM_DISCOVERY_PORT, which Setup passes on to the copy it opens again after an update.
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private ReadyKvmHost? _host;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private ShellViewModel? _shell;
    private WpfClipboard? _clipboard;
    private string? _profile;
    private bool _toldAboutTray;
    private readonly Dictionary<Guid, ApprovalWindow> _approvalWindows = new();
    private UpdatesModel? _updates;
    private DispatcherTimer? _updateTimer;
    private ReadyKvm.Windows.LockScreen.LockScreenInputClient? _lockScreen;
    private PowerEvents? _power;
    private TransferWindow? _transferWindow;
    private long _transferShownTicks;
    private readonly ReadyKvm.Windows.WindowsPlatform _platform = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        System.Windows.Forms.Application.EnableVisualStyles(); // for the message boxes with buttons of their own (Reports.Say)

        var minimized = false;
        var localOnly = false;
        var afterUpdate = false;
        string? startPage = null;
        int? port = null, discoveryPort = null;
        for (var i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i].ToLowerInvariant())
            {
                case "--minimized":
                    minimized = true;
                    break;
                case "--local-only":
                    localOnly = true;
                    break;
                case "--after-update":
                    afterUpdate = true;
                    break;
                case "--page" when i + 1 < e.Args.Length:
                    startPage = e.Args[++i].ToLowerInvariant();
                    break;
                case "--profile" when i + 1 < e.Args.Length:
                    _profile = string.Concat(e.Args[++i].Where(char.IsLetterOrDigit));
                    break;
                case "--port" when i + 1 < e.Args.Length && int.TryParse(e.Args[i + 1], out var p):
                    port = p;
                    i++;
                    break;
                case "--discovery-port" when i + 1 < e.Args.Length && int.TryParse(e.Args[i + 1], out var d):
                    discoveryPort = d;
                    i++;
                    break;
            }
        }

        if (string.IsNullOrEmpty(_profile))
        {
            _profile = null;
        }

        KeepTestCopyOptions(ref localOnly, ref port, ref discoveryPort);

        var instance = "Ready KVM-" + (_profile ?? "default");
        _singleInstance = new Mutex(true, $"Local\\{instance}", out var isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\{instance}-show");
        if (!isFirst)
        {
            // Already running: bring the existing window forward instead.
            _showSignal.Set();
            Shutdown();
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(localAppData, "Ready KVM");
        string? migrationNote = null;
        if (!localOnly) // diagnostic runs leave the real installation alone
        {
            LegacyMigration.OfferToCloseOldVersion();
            migrationNote = LegacyMigration.MigrateData(localAppData, root);
        }
        var dataDirectory = _profile is null ? root : Path.Combine(root, "profiles", _profile);
        Log.Initialize(Path.Combine(dataDirectory, "logs"));
        var version = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
        Log.Info($"Started: Ready KVM {version.ToString(3)}{(_profile is null ? string.Empty : " (a test copy)")} on {WindowsInfo.Text}");
        if (migrationNote is not null)
        {
            Log.Info(migrationNote);
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI error", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Error("Fatal error: Ready KVM closes", args.ExceptionObject as Exception);
            Log.Flush(TimeSpan.FromSeconds(2)); // the process ends right after this
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Background task error", args.Exception);
            args.SetObserved();
        };

        var bridge = new DesktopBridge(Dispatcher);
        _clipboard = new WpfClipboard();
        _clipboard.Attach();

        _host = new ReadyKvmHost(dataDirectory, _platform);
        try
        {
            _host.Start(bridge, _clipboard, enableDiscovery: true, configure: port is null && discoveryPort is null ? null : s =>
            {
                if (port is int tcp)
                {
                    s.TcpPort = tcp;
                }

                if (discoveryPort is int udp)
                {
                    s.DiscoveryPort = udp;
                }
            }, localOnly: localOnly);
        }
        catch (Exception ex)
        {
            Log.Error("Ready KVM could not start", ex);
            MessageBox.Show($"Ready KVM could not start:\n\n{ex.Message}", "Ready KVM", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        bridge.Engine = _host.Engine;

        // Input from other PCs goes through the input helper (installed as a service) when it's there, so it also
        // reaches the lock screen, UAC prompts and windows running as administrator.
        _lockScreen = new ReadyKvm.Windows.LockScreen.LockScreenInputClient(
            ReadyKvm.Windows.LockScreen.LockScreenProtocol.PipeName(ReadyKvm.Windows.LockScreen.SessionInfo.CurrentSessionId));
        _platform.Injector.Redirect = _lockScreen.TrySend;

        bridge.NotificationHandler = (title, message, path) => Dispatcher.BeginInvoke(() =>
        {
            if (_host.Settings.Current.ShowNotifications || path is not null)
            {
                _tray?.ShowNotification(title, message, path);
            }
        });

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _power = new PowerEvents(OnGoingToSleep, () => _host.Peers.OnAwake());
        _host.Clipboard.TransferChanged += OnTransferChanged;

        if (!localOnly)
        {
            StartupRegistration.Refresh(_profile); // keeps the path current if the app moved
        }

        _updates = new UpdatesModel(new GitHubUpdates("ReadyKVM", version.ToString(3), ProjectLinks.InstallerPrefix), new KvmUpdatesHost(_host));
        _shell = new ShellViewModel(_host, Dispatcher, _profile, _updates);
        _tray = new TrayIcon(ShowWindow, paused => _host.SetManualPause(paused), () => _host.Engine.ReturnHome(), _host.LockAll, ExitApp);
        _updates.Notice += (title, text) => Dispatcher.BeginInvoke(() => _tray?.ShowNotification(title, text, null, ShowUpdates));
        _updates.ShowRequested += () => Dispatcher.BeginInvoke(ShowUpdates);
        // Setup has its administrator rights and asks Ready KVM to close; it opens it again when it's done.
        _updates.ExitRequested += () => Dispatcher.BeginInvoke(ExitApp);
        if (!localOnly || ProjectLinks.TestFeed is not null) // diagnostic runs don't look for updates, unless testing them
        {
            _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _updateTimer.Tick += (_, _) => _updates.Tick();
            _updateTimer.Start();
        }
        _shell.Refreshed += () => _tray.SetStatus(_shell.TrayStatus, _shell.IsPaused);
        _tray.SetStatus(_shell.TrayStatus, _shell.IsPaused);

        _window = new MainWindow(_shell);
        if (_profile is not null)
        {
            _window.Title = $"Ready KVM ({_profile})";
        }

        if (startPage is not null)
        {
            _window.ShowPage(startPage);
        }

        _window.HiddenToTray += () =>
        {
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.ShowNotification("Ready KVM is still running", "Sharing keeps working in the background. Open Ready KVM from the notification area.", null);
            }
        };

        // New PCs on the trusted network must be approved here once.
        _host.Peers.ApprovalRequested += approval => Dispatcher.BeginInvoke(() => ShowApproval(approval));
        _host.Peers.ApprovalsChanged += () => Dispatcher.BeginInvoke(SyncApprovalWindows);
        foreach (var approval in _host.Peers.PendingApprovals)
        {
            ShowApproval(approval);
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showSignal, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        if (!minimized && !_host.Settings.Current.StartMinimized)
        {
            ShowWindow();
        }

        if (_host.Settings.LoadProblem is { } problem)
        {
            Dispatcher.BeginInvoke(() => Reports.Say("Ready KVM's settings file was damaged", problem, null));
        }

        // After Download and install: say how it went, on the Updates card.
        _updates.Start(afterUpdate);

#if DEBUG
        if (e.Args.Contains("--preview-approval"))
        {
            // Design check only: the prompt with sample data. Buttons act on a PC id that doesn't exist.
            new ApprovalWindow(new ReadyKvm.Core.Net.PendingApproval(Guid.NewGuid()), _host.Peers)
                .ShowPreview("LIVING-ROOM-PC", "192.168.1.50", "482 913");
        }

        if (e.Args.Contains("--preview-copy"))
        {
            // Design check only: the copy window, going up to 90%.
            var copied = 0.0;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (_, _) => OnTransferChanged(new ClipboardTransfer("LIVING-ROOM-PC", "Holiday photos and 12 more", 1_840_000_000, copied = Math.Min(0.9, copied + 0.02), false));
            timer.Start();
        }

        if (e.Args.Contains("--preview-update"))
        {
            // Design check only: the warning before an update that interrupts PCs in use.
            _ = Dispatcher.BeginInvoke(() => new KvmUpdatesHost(_host).Confirm(UpdateWarning.Write("LIVING-ROOM-PC", null, true, "about a minute")!),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        if (e.Args.Contains("--test-cursor-hider"))
        {
            // Check that the pointer really disappears over the hiding window (3 seconds, then exit).
            bridge.NudgeAfterShowingHider = !e.Args.Contains("--no-nudge");
            bridge.ShowCursorHider(ReadyKvm.Windows.Input.DisplayInfo.GetCursorPosition());
            _ = Task.Delay(3000).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                bridge.HideCursorHider();
                ExitApp();
            }));
        }
#endif
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _power?.Dispose();
        _showWait?.Unregister(null);
        _updateTimer?.Stop();
        _tray?.Dispose();
        try
        {
            _host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            Log.Error("Shutdown error", ex);
        }

        _clipboard?.Dispose();
        _lockScreen?.Dispose();
        Log.Info("Ready KVM stopped");
        Log.Flush(TimeSpan.FromSeconds(1));
        base.OnExit(e);
    }

    private void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    /// <summary>Settings, at the Updates card.</summary>
    private void ShowUpdates()
    {
        ShowWindow();
        _window?.ShowPage("settings");
        Views.SettingsView.ShowCard("UpdatesCard");
    }

    /// <summary>
    /// A copy with a profile (a second copy for testing) sets its options in its environment, which Setup passes on to
    /// the copy it opens again after an update (with only --after-update): that one takes them back from there, so it
    /// stays a test copy with its own settings, ports and update folder.
    /// </summary>
    private void KeepTestCopyOptions(ref bool localOnly, ref int? port, ref int? discoveryPort)
    {
        if (_profile is null && Environment.GetEnvironmentVariable("READYKVM_PROFILE") is { Length: > 0 } inherited)
        {
            _profile = string.Concat(inherited.Where(char.IsLetterOrDigit));
            if (_profile.Length == 0)
            {
                _profile = null;
                return;
            }

            localOnly |= Environment.GetEnvironmentVariable("READYKVM_LOCAL_ONLY") == "1";
            port ??= int.TryParse(Environment.GetEnvironmentVariable("READYKVM_PORT"), out var p) ? p : null;
            discoveryPort ??= int.TryParse(Environment.GetEnvironmentVariable("READYKVM_DISCOVERY_PORT"), out var d) ? d : null;
        }

        if (_profile is not null)
        {
            Environment.SetEnvironmentVariable("READYKVM_PROFILE", _profile);
            Environment.SetEnvironmentVariable("READYKVM_LOCAL_ONLY", localOnly ? "1" : null);
            Environment.SetEnvironmentVariable("READYKVM_PORT", port?.ToString());
            Environment.SetEnvironmentVariable("READYKVM_DISCOVERY_PORT", discoveryPort?.ToString());
        }
    }

    private void ShowApproval(ReadyKvm.Core.Net.PendingApproval approval)
    {
        if (_host is null)
        {
            return;
        }

        if (_approvalWindows.TryGetValue(approval.PeerId, out var open))
        {
            open.Activate();
            return;
        }

        if (_host.Peers.PendingApprovals.All(p => p.PeerId != approval.PeerId))
        {
            return; // already handled
        }

        var window = new ApprovalWindow(approval, _host.Peers);
        window.Closed += (_, _) => _approvalWindows.Remove(approval.PeerId);
        _approvalWindows[approval.PeerId] = window;
        window.Show();
        window.Activate();
        _tray?.ShowNotification(
            "A new PC wants to connect",
            $"{approval.PeerName} is asking to connect. Check that both PCs show the same code, then allow or block it.",
            null);
    }

    /// <summary>Closes prompts that were answered elsewhere (Devices page) or whose PC went away.</summary>
    private void SyncApprovalWindows()
    {
        if (_host is null)
        {
            return;
        }

        var pending = _host.Peers.PendingApprovals.Select(p => p.PeerId).ToHashSet();
        foreach (var (id, window) in _approvalWindows.ToList())
        {
            if (!pending.Contains(id))
            {
                window.Dismiss();
            }
        }
    }

    private void ExitApp()
    {
        _window?.CloseForExit();
        Shutdown();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => _host?.Engine.RefreshDisplays();

    /// <summary>Windows waits for this (two seconds at most): long enough for the other PCs to be told.</summary>
    private void OnGoingToSleep()
    {
        _host?.Peers.OnGoingToSleep();
        Thread.Sleep(200);
    }

    private void OnTransferChanged(ClipboardTransfer transfer)
    {
        // Every bit that arrives is reported, faster than anyone can read.
        var now = Environment.TickCount64;
        if (!transfer.Done && transfer.Progress > 0 && now - Interlocked.Read(ref _transferShownTicks) < 100)
        {
            return;
        }

        Interlocked.Exchange(ref _transferShownTicks, now);
        Dispatcher.BeginInvoke(() =>
        {
            _transferWindow ??= new TransferWindow(() => _host?.Clipboard.CancelTransfer());
            _transferWindow.Update(transfer);
        });
    }

    /// <summary>
    /// "Lock all PCs together": the others lock too when it's the user who locked this one, here. Not when Windows locks it
    /// after a while without use or because it's going to sleep, or when it's locked from another PC: that one is in use.
    /// </summary>
    private async Task LockOthersAsync()
    {
        var byUser = WindowsInfo.IdleTime < TimeSpan.FromSeconds(10) && _host is { } host && host.Engine.ControlledBy == Guid.Empty;
        var locked = Environment.TickCount64;
        await Task.Delay(1500); // sleep, if that's the reason, starts just after locking
        if (_host is { } running && Environment.TickCount64 - locked < 5_000)
        {
            running.OnLocked(byUser && !running.Peers.IsGoingToSleep);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        // Locking the PC: bring the pointer home so input isn't left going to another PC.
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteConnect)
        {
            _host?.Engine.ReturnHome();
        }

        // Other PCs can keep using this one while it's locked, through the input helper.
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
        {
            var locked = e.Reason == SessionSwitchReason.SessionLock;
            var helper = _lockScreen?.IsConnected == true ? "through the input helper" : "but the input helper isn't connected";
            if (locked)
            {
                _ = LockOthersAsync();
            }

            Log.Info(locked ? $"This PC is locked: input from other PCs goes to the lock screen, {helper}" : "This PC is unlocked");
        }
    }
}
