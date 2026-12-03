using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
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
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Display;
using ReadyKvm.Linux.Input;

namespace ReadyKvm.Linux;

/// <summary>
/// The "readykvm" command. With no arguments it runs Ready KVM (normally as a background service started at
/// login); the other commands show or change its settings.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class Program
{
    private const string ServiceName = "readykvm.service";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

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
        var dataDir = DataDirectory();

        try
        {
            return command switch
            {
                "run" => await RunAsync(dataDir).ConfigureAwait(false),
                "status" => Status(dataDir),
                "key" => Key(dataDir, rest),
                "name" => Name(dataDir, rest),
                "screen" => Screen(dataDir, rest),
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
        Log.Info($"Ready KVM {Version} for Linux ({RuntimeInformation.OSDescription}, {Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "unknown desktop"}, {(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null ? "X11" : "Wayland")})");

        using var platform = new LinuxPlatform(ScreenFile(dataDir));
        Log.Info($"Screen layout {platform.MonitorSource}: {string.Join(", ", platform.GetMonitors())}");
        platform.Injector.Start();

        using var clipboard = new LinuxClipboard();
        var host = new ReadyKvmHost(dataDir, platform);
        var statusFile = Path.Combine(dataDir, "status.txt");
        try
        {
            host.Start(new ConsoleBridge(), clipboard);
            clipboard.Start();

            // When the pointer leaves this PC, whatever was just copied here may be pasted on the next PC within a
            // moment: check the clipboard now rather than at the next once-a-second check.
            var controlGate = new object();
            var wasControlled = false;
            host.Engine.StateChanged += () =>
            {
                bool left;
                lock (controlGate)
                {
                    var controlled = host.Engine.ControlledBy != Guid.Empty;
                    left = wasControlled && !controlled;
                    wasControlled = controlled;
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
                var report = string.Join("\n", host.Peers.Peers.Select(p => $"{p.Name}: {Describe(p)}"));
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

            Log.Info("Stopping Ready KVM");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            TryDelete(statusFile);
            Log.Flush(TimeSpan.FromSeconds(2));
        }

        return 0;
    }

    private static void PrintBanner(ReadyKvmHost host, LinuxPlatform platform, LinuxClipboard clipboard)
    {
        var settings = host.Settings.Current;
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine($"Ready KVM {Version} is running on {settings.MachineName}.");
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

        if (host.Peers.StartupError is { } error)
        {
            text.AppendLine();
            text.AppendLine($"  {error}");
        }

        text.AppendLine();
        text.AppendLine("To pair: in Ready KVM on Windows, open Devices, click Pair on this PC, and enter this PC's security key");
        text.AppendLine($"({(UnderSystemd ? "'readykvm key' shows it" : "shown above")}). Then drag its tile to where this PC sits on your desk.");
        if (!UnderSystemd)
        {
            text.AppendLine("Press Ctrl+C to stop.");
        }

        Console.WriteLine(text.ToString());
    }

    private static string Describe(Peer peer) => peer.State switch
    {
        PeerState.Connected when peer.Suspended => $"connected, paused ({peer.SuspendReason ?? "paused"})",
        PeerState.Connected => $"connected ({peer.Address})",
        PeerState.Connecting => "connecting",
        PeerState.KeyMismatch => "uses a different security key",
        PeerState.Unreachable => "can't be reached",
        PeerState.Blocked => "blocked",
        PeerState.AwaitingYourApproval or PeerState.AwaitingTheirApproval or PeerState.Declined or PeerState.NotApproved =>
            "wants to pair over a trusted network, which Linux doesn't support yet: use the security key instead",
        PeerState.IdentityMismatch => "refused: its identity changed since it was paired",
        _ => "seen on the network",
    };

    // ---- status ------------------------------------------------------------------------------------------

    private static int Status(string dataDir)
    {
        var settings = ReadSettings(dataDir, out var running);
        var monitors = LinuxDisplays.Detect(ScreenFile(dataDir), out var source);
        var service = ServiceState();

        Console.WriteLine($"Ready KVM {Version}");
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
            foreach (var line in TailLines(log, 12))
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
            Console.WriteLine("To pair, click Pair on this PC under Devices in Ready KVM on Windows, and enter this key.");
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

    private static string DataDirectory()
    {
        // XDG_CONFIG_HOME, or ~/.config.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "readykvm");
        Directory.CreateDirectory(dir, PrivateDirectory);

        // The settings hold the security key, so only this user may read them.
        if (File.GetUnixFileMode(dir) != PrivateDirectory)
        {
            File.SetUnixFileMode(dir, PrivateDirectory);
        }

        return dir;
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

        var (_, enabled) = Tools.Run(systemctl, "--user", "is-enabled", ServiceName);
        if (enabled is not ("enabled" or "disabled" or "static" or "linked"))
        {
            return null;
        }

        var (_, active) = Tools.Run(systemctl, "--user", "is-active", ServiceName);
        return active.Length > 0 ? active : null;
    }

    private static void Systemctl(string verb)
    {
        if (Tools.Find("systemctl") is { } systemctl)
        {
            Tools.Run(systemctl, "--user", verb, ServiceName);
        }
    }

    private static string AddressText() => string.Join(", ", Addresses()) is { Length: > 0 } text ? text : "no network";

    private static IEnumerable<string> Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Where(n => !n.Name.StartsWith("docker", StringComparison.Ordinal) && !n.Name.StartsWith("veth", StringComparison.Ordinal) && !n.Name.StartsWith("br-", StringComparison.Ordinal))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static IEnumerable<string> TailLines(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(Math.Max(0, stream.Length - 16_384), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Skip(Math.Max(1, lines.Length - count)).ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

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

    // ---- version / help ----------------------------------------------------------------------------------

    private static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    private static int PrintVersion()
    {
        Console.WriteLine($"Ready KVM {Version} for Linux");
        return 0;
    }

    private static int Help()
    {
        Console.WriteLine($"""
            Ready KVM {Version} for Linux: use this PC from your other PCs' mouse and keyboard.

            Usage: readykvm [command]

              (none) or run     Run Ready KVM (the installer starts it in the background when you log in)
              status            Show this PC's name, key, screen, connected PCs and recent activity
              key               Show the security key
              key XXXX-XXXX-…   Use another PC's security key (every PC must use the same one)
              key new           Make a new security key
              name [NAME]       Show or change the name other PCs see (--reset uses the computer's name)
              screen [SIZE]     Show or set the screen layout, if the pointer lands in the wrong place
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
