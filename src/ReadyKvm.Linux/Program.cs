using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Display;
using ReadyKvm.Linux.Gui;
using ReadyKvm.Linux.Gui.ViewModels;
using ReadyKvm.Linux.Input;
using ReadyKvm.Linux.Updates;

namespace ReadyKvm.Linux;

/// <summary>
/// The "readykvm" command. With no arguments it runs Ready KVM (normally as a background service started at
/// login); "gui" opens its window, and the other commands show or change its settings.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class Program
{
    private static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(20);
    private static readonly TimeSpan UpdateRetryAfter = TimeSpan.FromMinutes(30);
    private static readonly bool UnderSystemd = Environment.GetEnvironmentVariable("INVOCATION_ID") is not null;

    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("This is the Linux version of Ready KVM.");
            return 1;
        }

        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "run";
        var rest = args.Skip(1).ToArray();
        var dataDir = AppInfo.DataDirectory();

        try
        {
            return command switch
            {
                "run" => await RunAsync(dataDir).ConfigureAwait(false),
                "gui" or "window" => GuiLauncher.Run(dataDir, rest),
                "status" => Status(dataDir),
                "key" => Key(dataDir, rest),
                "name" => Name(dataDir, rest),
                "screen" => Screen(dataDir, rest),
                "update" => await UpdateAsync(dataDir, rest).ConfigureAwait(false),
                "logs" => await LogsAsync(dataDir, rest).ConfigureAwait(false),
                "version" or "--version" or "-v" => PrintVersion(),
                "help" or "--help" or "-h" => Help(),
                _ => Unknown(command),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ready KVM: {ex.Message}");
            return 1;
        }
    }

    // ---- run ---------------------------------------------------------------------------------------------

    private static async Task<int> RunAsync(string dataDir)
    {
        using var lockFile = TryLock(dataDir);
        if (lockFile is null)
        {
            Console.Error.WriteLine(ServiceState() == "active"
                ? "Ready KVM is already running in the background. 'readykvm status' shows what it's doing."
                : "Ready KVM is already running on this PC (in another terminal?).");
            return 1;
        }

        Log.Initialize(Path.Combine(dataDir, "logs"));
        Log.Echo = Console.WriteLine;
        CrashGuard.Install();
        Log.Info($"Started: Ready KVM {AppInfo.Version} for Linux on {LinuxReports.SystemText}");

        using var platform = new LinuxPlatform(ScreenFile(dataDir));
        Log.Info($"Screen layout {platform.MonitorSource}: {string.Join(", ", platform.GetMonitors())}");
        platform.Injector.Start();

        using var clipboard = new LinuxClipboard();
        var host = new ReadyKvmHost(dataDir, platform);
        var statusFile = Path.Combine(dataDir, "status.txt");
        using var stopUpdateChecks = new CancellationTokenSource();
        try
        {
            var ui = new ConsoleBridge(() => host.Settings.Current.ShowNotifications);
            host.Start(ui, clipboard);
            clipboard.Start();
            WireCapture(host, platform);

            // The window ("readykvm gui") shows and changes what the service does through this socket.
            string? updateAvailable = null;
            var control = new ServiceControl(host, platform, clipboard, ScreenFile(dataDir),
                () => Volatile.Read(ref updateAvailable) is { } v && UpdateMemory.Load(dataDir).SkipVersion != v ? v : null);
            using var controlServer = StartControlServer(dataDir, control);
            _ = WatchForUpdatesAsync(dataDir, host, ui, version => Volatile.Write(ref updateAvailable, version), stopUpdateChecks.Token);

            var starting = LogindEvents.StartAsync(host.Peers.OnGoingToSleep, host.Peers.OnAwake);
            if (host.Settings.LoadProblem is { } settingsProblem)
            {
                ui.Notify("Ready KVM's settings file was damaged", settingsProblem);
            }

            // When the pointer leaves this PC, whatever was just copied here may be pasted on the next PC within a
            // moment: check the clipboard now rather than at the next once-a-second check.
            var controlGate = new object();
            var wasControlled = false;
            var wasHere = true;
            host.Engine.StateChanged += () =>
            {
                bool left;
                lock (controlGate)
                {
                    var controlled = host.Engine.ControlledBy != Guid.Empty;
                    var here = host.Engine.IsCursorHere;
                    left = (wasControlled && !controlled) || (wasHere && !here);
                    wasControlled = controlled;
                    wasHere = here;
                }

                if (left)
                {
                    clipboard.CheckNow();
                }
            };

            var reportGate = new object();
            string? lastReport = null;
            void Report()
            {
                var report = string.Join("\n", host.Peers.Peers.Select(p => $"{p.Name}: {AppInfo.Describe(p, host.Peers.IsBlocked(p.Id))}"));
                lock (reportGate)
                {
                    if (report == lastReport)
                    {
                        return;
                    }

                    lastReport = report;
                    Log.Info(report.Length == 0 ? "No other PCs found yet" : "Other PCs:\n  " + report.Replace("\n", "\n  "));
                    TryWrite(statusFile, report);
                }
            }

            host.StatusChanged += Report;
            Report();
            PrintBanner(host, platform, clipboard);

            var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
            using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            var tick = timer.WaitForNextTickAsync().AsTask();
            while (await Task.WhenAny(stop.Task, tick).ConfigureAwait(false) != stop.Task)
            {
                tick = timer.WaitForNextTickAsync().AsTask();
                if (platform.RefreshMonitors())
                {
                    host.Engine.RefreshDisplays();
                }

                // Permission may arrive later (e.g. after the udev rule is added and the device is reloaded).
                if (platform.Injector.Problem is not null && UinputDevice.CheckAccess() is null)
                {
                    platform.Injector.Start();
                }
            }

            CrashGuard.Stopping = true;
            Log.Info("Stopping Ready KVM");
            if (starting.IsCompletedSuccessfully)
            {
                starting.Result?.Dispose();
            }
        }
        finally
        {
            CrashGuard.Stopping = true; // from here on, a stray error ends Ready KVM quietly instead of crashing it
            await stopUpdateChecks.CancelAsync().ConfigureAwait(false);
            await host.DisposeAsync().ConfigureAwait(false);
            TryDelete(statusFile);
            Log.Flush(TimeSpan.FromSeconds(2));
        }

        return 0;
    }

    /// <summary>Tells this PC's mouse and keyboard capture what it needs from the engine and the settings.</summary>
    private static void WireCapture(ReadyKvmHost host, LinuxPlatform platform)
    {
        if (platform.Capture is not { } capture)
        {
            return;
        }

        capture.Context.LinkedEdges = host.Engine.LinkedEdges;
        capture.Context.BlockCorners = () => host.Settings.Current.BlockCornerSwitching;
        capture.Context.CornerPixels = () => host.Settings.Current.CornerPixels;
        capture.Context.Enabled = () => host.Settings.Current.ControlOtherPcs;
        capture.Context.HoldLost = host.Engine.ReturnHome;
        host.StatusChanged += capture.Refresh;
        host.LayoutChanged += capture.Refresh;
        host.Settings.Changed += capture.Refresh;
        capture.Refresh();
    }

    private static void PrintBanner(ReadyKvmHost host, LinuxPlatform platform, LinuxClipboard clipboard)
    {
        var settings = host.Settings.Current;
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine($"Ready KVM {AppInfo.Version} is running on {settings.MachineName}.");
        if (!UnderSystemd)
        {
            // Not in the service's output: that ends up in the system journal.
            text.AppendLine($"  Security key: {settings.SecurityKey}");
        }

        text.AppendLine($"  Address:      {AddressText()} (port {host.Peers.ListenPort})");
        text.AppendLine($"  Screen:       {string.Join(", ", platform.GetMonitors())}");
        text.AppendLine($"  Clipboard:    {clipboard.BackendName ?? "off (install xclip or wl-clipboard)"}");
        if (platform.Injector.Problem is { } problem)
        {
            text.AppendLine();
            text.AppendLine($"  Other PCs can't control this one yet: {problem}");
        }

        if (platform.Capture?.Problem is { } captureProblem && captureProblem != "starting")
        {
            text.AppendLine();
            text.AppendLine($"  This PC's mouse and keyboard can't control other PCs: {captureProblem}");
        }

        if (host.Peers.StartupError is { } error)
        {
            text.AppendLine();
            text.AppendLine($"  {error}");
        }

        text.AppendLine();
        text.AppendLine("PCs that use this PC's security key connect by themselves. To pair with one that uses another key, open");
        text.AppendLine("Ready KVM's window (readykvm gui), click Pair on that PC under Devices, and enter its key. Then drag the PCs");
        text.AppendLine("in the layout to where they sit on your desk.");
        if (!UnderSystemd)
        {
            text.AppendLine("Press Ctrl+C to stop.");
        }

        // As a service, this ends up in the system journal: like the log, it leaves personal details out.
        Console.WriteLine(UnderSystemd ? LogPrivacy.Scrub(text.ToString()) : text.ToString());
    }

    private static ControlServer? StartControlServer(string dataDir, ServiceControl control)
    {
        try
        {
            return ControlServer.Start(ControlProtocol.SocketPath(dataDir), control.Handle);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Ready KVM's window won't be able to reach it: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks GitHub for a newer version a minute after starting and then about once a day, if allowed (and soon after it's
    /// turned on). Each version is announced once, and a skipped one isn't.
    /// </summary>
    private static async Task WatchForUpdatesAsync(string dataDir, ReadyKvmHost host, ConsoleBridge ui, Action<string?> found, CancellationToken ct)
    {
        var updater = new LinuxUpdater(dataDir);
        var next = DateTime.UtcNow; // the first check is due as soon as the minute is over
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                if (!host.Settings.Current.CheckForUpdates)
                {
                    found(null);
                    next = DateTime.UtcNow;
                    continue;
                }

                if (DateTime.UtcNow < next)
                {
                    continue;
                }

                try
                {
                    var update = await updater.CheckAsync(ct).ConfigureAwait(false);
                    next = DateTime.UtcNow + UpdateCheckEvery;
                    var version = update?.InstallerUrl is null ? null : update.Version.ToString(3);
                    found(version);
                    if (version is not null && updater.Memory is var memory && memory.Announced != version && memory.SkipVersion != version)
                    {
                        UpdateMemory.Change(dataDir, m => m with { Announced = version });
                        Log.Info($"Ready KVM {version} is available ({update!.ReleaseUrl})");
                        ui.Notify("Ready KVM update", $"Version {version} is available. Open Ready KVM to see what's new and install it.");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
                {
                    next = DateTime.UtcNow + UpdateRetryAfter;
                    Log.InfoRepeating("update-check", $"Couldn't check for updates: {ex.Message}", TimeSpan.FromHours(6));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    // ---- status ------------------------------------------------------------------------------------------

    private static int Status(string dataDir)
    {
        var settings = ReadSettings(dataDir, out var running);
        var monitors = LinuxDisplays.Detect(ScreenFile(dataDir), out var source);
        var service = ServiceState();

        Console.WriteLine($"Ready KVM {AppInfo.Version}");
        Console.WriteLine($"  This PC:       {settings.MachineName}");
        Console.WriteLine($"  Security key:  {settings.SecurityKey}");
        Console.WriteLine($"  Address:       {AddressText()} (port {settings.TcpPort})");
        Console.WriteLine($"  Screen:        {string.Join(", ", monitors)} ({source})");
        Console.WriteLine($"  Virtual input: {UinputDevice.CheckAccess() ?? "ready"}");
        using (var clipboard = new LinuxClipboard())
        {
            Console.WriteLine($"  Clipboard:     {clipboard.DescribeAsync().GetAwaiter().GetResult()}");
        }

        Console.WriteLine($"  Running:       {(running ? "yes" : "no")}{(service is null ? string.Empty : $" (background service: {service})")}");
        Console.WriteLine($"  Settings:      {dataDir}");

        if (running && ReadText(Path.Combine(dataDir, "status.txt")) is { } peers)
        {
            Console.WriteLine();
            Console.WriteLine(peers.Length == 0 ? "No other PCs found yet." : "Other PCs:\n  " + peers.Replace("\n", "\n  "));
        }

        var log = Path.Combine(dataDir, "logs", "readykvm.log");
        if (File.Exists(log))
        {
            Console.WriteLine();
            Console.WriteLine($"Latest from {log}:");
            foreach (var line in AppInfo.TailLines(log, 12))
            {
                Console.WriteLine("  " + line);
            }
        }

        return 0;
    }

    // ---- key / name / screen -----------------------------------------------------------------------------

    private static int Key(string dataDir, string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(ReadSettings(dataDir, out _).SecurityKey);
            Console.WriteLine();
            Console.WriteLine("PCs that use this key connect by themselves. A PC that uses another key can pair with this one: click");
            Console.WriteLine("Pair on this PC under Devices in Ready KVM on that PC, and enter this key.");
            Console.WriteLine("'readykvm key XXXX-XXXX-XXXX-XXXX' switches to another PC's key instead.");
            Console.WriteLine("'readykvm key new' makes a new key (PCs paired with the old one then need pairing again).");
            return 0;
        }

        var key = args is ["new"] ? SecurityKey.Generate() : string.Join(string.Empty, args);
        if (!SecurityKey.IsValid(key))
        {
            Console.Error.WriteLine($"That isn't a valid key: it needs at least {SecurityKey.MinimumLength} letters or digits, like XXXX-XXXX-XXXX-XXXX.");
            return 1;
        }

        key = SecurityKey.Format(key);
        if (!ChangeSettings(dataDir, s => s.SecurityKey = key))
        {
            return 1;
        }

        Console.WriteLine($"Security key set to {key}.");
        return 0;
    }

    private static int Name(string dataDir, string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(ReadSettings(dataDir, out _).MachineName);
            return 0;
        }

        var name = args is ["--reset"] ? null : string.Join(' ', args).Trim();
        if (name is { Length: > 64 })
        {
            Console.Error.WriteLine("Please use a name of 64 characters or fewer.");
            return 1;
        }

        if (!ChangeSettings(dataDir, s => s.MachineNameOverride = string.IsNullOrWhiteSpace(name) ? null : name))
        {
            return 1;
        }

        Console.WriteLine($"This PC is now called {name ?? Environment.MachineName}.");
        return 0;
    }

    private static int Screen(string dataDir, string[] args)
    {
        var file = ScreenFile(dataDir);
        if (args.Length == 0)
        {
            var monitors = LinuxDisplays.Detect(file, out var source);
            Console.WriteLine($"{string.Join(", ", monitors)} ({source})");
            Console.WriteLine();
            Console.WriteLine("If the pointer lands in the wrong place, set the screen size (as the desktop uses it, after scaling):");
            Console.WriteLine("  readykvm screen 1920x1080");
            Console.WriteLine("  readykvm screen 2560x1440+0+0 1920x1080+2560+0    (several monitors: size+left+top)");
            Console.WriteLine("  readykvm screen auto                              (detect it again)");
            return 0;
        }

        if (args is ["auto"])
        {
            TryDelete(file);
            var monitors = LinuxDisplays.Detect(file, out var source);
            Console.WriteLine($"Screen: {string.Join(", ", monitors)} ({source})");
            return 0;
        }

        var text = string.Join(' ', args);
        if (LinuxDisplays.Parse(text) is not { } parsed)
        {
            Console.Error.WriteLine("Write the size as WIDTHxHEIGHT, e.g. 1920x1080, or WIDTHxHEIGHT+LEFT+TOP for each monitor.");
            return 1;
        }

        File.WriteAllText(file, text + "\n");
        Console.WriteLine($"Screen set to {string.Join(", ", parsed)}. Ready KVM picks this up within a few seconds.");
        return 0;
    }

    // ---- settings helpers --------------------------------------------------------------------------------

    /// <summary>
    /// Reads the settings. If Ready KVM is running they're read without being saved (the running app owns
    /// the file); otherwise they're loaded normally, which creates them on first use.
    /// </summary>
    private static AppSettings ReadSettings(string dataDir, out bool running)
    {
        var secrets = new FilePermissionSecretProtector();
        var store = new SettingsStore(dataDir, secrets);
        using (var lockFile = TryLock(dataDir))
        {
            running = lockFile is null;
            if (!running)
            {
                store.Load();
                return store.Current;
            }
        }

        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(store.FilePath), AppSettings.JsonOptions) ?? new AppSettings();
        settings.SecurityKey = settings.ProtectedSecurityKey is { } p && secrets.Unprotect(p) is { } bytes ? Encoding.UTF8.GetString(bytes) : "(unknown)";
        return settings;
    }

    /// <summary>Changes a setting, stopping and restarting the background service around the change.</summary>
    private static bool ChangeSettings(string dataDir, Action<AppSettings> change)
    {
        var restart = ServiceState() == "active";
        if (restart)
        {
            Systemctl("stop");
        }

        try
        {
            using var lockFile = TryLock(dataDir);
            if (lockFile is null)
            {
                Console.Error.WriteLine("Ready KVM is running in another terminal. Stop it with Ctrl+C, then try again.");
                return false;
            }

            var store = new SettingsStore(dataDir, new FilePermissionSecretProtector());
            store.Load();
            store.Update(change);
            return true;
        }
        finally
        {
            if (restart)
            {
                Systemctl("start");
            }
        }
    }

    private static string ScreenFile(string dataDir) => Path.Combine(dataDir, "screen.txt");

    /// <summary>Holds a lock on the data folder while Ready KVM runs, so only one copy uses it.</summary>
    private static FileStream? TryLock(string dataDir)
    {
        try
        {
            return new FileStream(Path.Combine(dataDir, "readykvm.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // ---- system helpers ----------------------------------------------------------------------------------

    /// <summary>"active", "inactive", "failed"... or null if the background service isn't installed.</summary>
    private static string? ServiceState()
    {
        if (Tools.Find("systemctl") is not { } systemctl)
        {
            return null;
        }

        var (_, enabled) = Tools.Run(systemctl, "--user", "is-enabled", AppInfo.ServiceName);
        if (enabled is not ("enabled" or "disabled" or "static" or "linked"))
        {
            return null;
        }

        var (_, active) = Tools.Run(systemctl, "--user", "is-active", AppInfo.ServiceName);
        return active.Length > 0 ? active : null;
    }

    private static void Systemctl(string verb)
    {
        if (Tools.Find("systemctl") is { } systemctl)
        {
            Tools.Run(systemctl, "--user", verb, AppInfo.ServiceName);
        }
    }

    private static string AddressText() => string.Join(", ", AppInfo.Addresses()) is { Length: > 0 } text ? text : "no network";

    private static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void TryWrite(string path, string text)
    {
        try
        {
            File.WriteAllText(path, text);
        }
        catch (IOException)
        {
            // Only used by "readykvm status".
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    // ---- update ------------------------------------------------------------------------------------------

    private static async Task<int> UpdateAsync(string dataDir, string[] args)
    {
        var checkOnly = args is ["--check"];
        var now = args is ["--now"];
        if (args.Length > 0 && !checkOnly && !now)
        {
            return Unknown("update " + string.Join(' ', args));
        }

        Log.Initialize(Path.Combine(dataDir, "logs"), "update.log");
        var updater = new LinuxUpdater(dataDir);
        Console.WriteLine($"Ready KVM {AppInfo.Version}: checking for a newer version...");
        var update = await updater.CheckAsync(CancellationToken.None).ConfigureAwait(false);
        if (update is null)
        {
            Console.WriteLine("This is the latest version.");
            return 0;
        }

        var version = update.Version.ToString(3);
        if (update.InstallerUrl is null)
        {
            Console.WriteLine($"Version {version} is out, but it has no Linux download yet.");
            return 0;
        }

        if (checkOnly)
        {
            Console.WriteLine($"Version {version} is available. 'readykvm update' installs it.");
            return 0;
        }

        Console.WriteLine($"Version {version} is available.");
        UpdateWarning? agreed = null;
        if (!await GoAheadAsync().ConfigureAwait(false))
        {
            Console.WriteLine("Not updated. Run 'readykvm update' again when you're ready ('readykvm update --now' doesn't ask).");
            return 1;
        }

        Console.WriteLine($"Installing version {version} (settings and paired PCs are kept)...");
        var progress = new ConsoleProgress();
        try
        {
            await updater.InstallAsync(update, progress, GoAheadAsync, CancellationToken.None).ConfigureAwait(false);
            UpdateMemory.Change(dataDir, m => m with { Installing = null }); // it's said right here
        }
        catch (UpdateNotNowException)
        {
            progress.Done();
            Console.WriteLine("Not updated. The update is downloaded; run 'readykvm update' again when you're ready.");
            return 1;
        }
        finally
        {
            progress.Done();
            Log.Flush(TimeSpan.FromSeconds(2));
        }

        Console.WriteLine($"Ready KVM is updated to {version}. If its window is open, close and reopen it.");
        return 0;

        // While the PCs are using each other: says what the update interrupts, and asks (no, if nobody can answer).
        async Task<bool> GoAheadAsync()
        {
            if (now || (await AskServiceAsync(dataDir, ControlCommand.Status).ConfigureAwait(false))?.Status?.UpdateWarning is not { } warning
                || agreed?.Covers(warning) == true)
            {
                return true;
            }

            Console.WriteLine();
            Console.WriteLine(warning.Text);
            if (Console.IsInputRedirected)
            {
                return false;
            }

            Console.Write("Update now? [y/N] ");
            if (Console.ReadLine()?.Trim() is not { } answer || !(answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            agreed = warning;
            return true;
        }
    }

    // ---- logs --------------------------------------------------------------------------------------------

    /// <summary>Saves the logs to one file, to send with a report about a problem.</summary>
    private static async Task<int> LogsAsync(string dataDir, string[] args)
    {
        if (args.Length > 1)
        {
            return Unknown("logs " + string.Join(' ', args));
        }

        var path = Path.GetFullPath(args.Length == 1 ? args[0] : LogReport.FileName);
        if (Directory.Exists(path))
        {
            path = Path.Combine(path, LogReport.FileName);
        }

        var service = await AskServiceAsync(dataDir, ControlCommand.Report).ConfigureAwait(false);
        LinuxReports.Save(dataDir, path, service?.Report);
        Console.WriteLine($"The logs are saved in one file: {path}");
        Console.WriteLine("Your personal details are masked in it. Send it to whoever is looking into the problem, or attach it to a report:");
        Console.WriteLine($"  {AppLinks.IssuesUrl}");
        return 0;
    }

    /// <summary>The background service's answer, or null if it isn't running.</summary>
    private static async Task<ControlResponse?> AskServiceAsync(string dataDir, ControlCommand command) =>
        await new Gui.ViewModels.SocketServiceLink(ControlProtocol.SocketPath(dataDir)).SendAsync(new ControlRequest(command)).ConfigureAwait(false);

    /// <summary>Shows the updater's progress on one line per step.</summary>
    private sealed class ConsoleProgress : IProgress<UpdateProgress>
    {
        private readonly object _gate = new();
        private string? _step;
        private bool _done;

        public void Report(UpdateProgress progress)
        {
            var value = progress.Text;
            lock (_gate)
            {
                if (_done)
                {
                    return;
                }

                // "Downloading version 0.10.1… 42%": the same step, so rewrite the line.
                var step = value.Split('…')[0];
                Console.Write(step == _step ? "\r  " + value : (_step is null ? "  " : "\n  ") + value);
                _step = step;
            }
        }

        public void Done()
        {
            lock (_gate)
            {
                if (_step is not null && !_done)
                {
                    Console.WriteLine();
                }

                _done = true;
            }
        }
    }

    // ---- version / help ----------------------------------------------------------------------------------

    private static int PrintVersion()
    {
        Console.WriteLine($"Ready KVM {AppInfo.Version} for Linux");
        return 0;
    }

    private static int Help()
    {
        Console.WriteLine($"""
            Ready KVM {AppInfo.Version} for Linux: one mouse and keyboard for all your PCs, Linux and Windows.

            Usage: readykvm [command]

              (none) or run     Run Ready KVM (the installer starts it in the background when you log in)
              gui               Open Ready KVM's window (also in your app menu)
              status            Show this PC's name, key, screen, connected PCs and recent activity
              key               Show the security key
              key XXXX-XXXX-…   Use another PC's security key (or pair with it under Devices in the window)
              key new           Make a new security key
              name [NAME]       Show or change the name other PCs see (--reset uses the computer's name)
              screen [SIZE]     Show or set the screen layout, if the pointer lands in the wrong place
              update            Install the latest version (--check only looks for one, --now doesn't ask first while PCs are in use)
              logs [FILE]       Save the logs to one file, to send with a report about a problem
              version           Show the version

            Background service: systemctl --user status|restart|stop readykvm
            Settings and logs:  ~/.config/readykvm
            """);
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'. 'readykvm help' lists the commands.");
        return 2;
    }
}
