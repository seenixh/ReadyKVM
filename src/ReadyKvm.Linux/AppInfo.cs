using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using ReadyKvm.Core.Net;

namespace ReadyKvm.Linux;

/// <summary>Facts about this copy of Ready KVM and this PC, shared by the command, the service and the window.</summary>
internal static class AppInfo
{
    public const string ServiceName = "readykvm.service";

    /// <summary>"0.5.4"</summary>
    public static string Version =>
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    public static Version ParsedVersion => System.Version.TryParse(Version, out var v) ? v : new Version(0, 0, 0);

    /// <summary>Where the settings (and the window's connection to the service) are: ~/.config/readykvm.</summary>
    public static string DataDirectory()
    {
        const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        // XDG_CONFIG_HOME, or ~/.config.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "readykvm");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return dir;
        }

        Directory.CreateDirectory(dir, PrivateDirectory);

        // The settings hold the security key, so only this user may read them.
        if (File.GetUnixFileMode(dir) != PrivateDirectory)
        {
            File.SetUnixFileMode(dir, PrivateDirectory);
        }

        return dir;
    }

    /// <summary>
    /// This program's file. (After an update replaced it, Linux reports the running copy as "... (deleted)"; the
    /// new copy is at the same path.)
    /// </summary>
    public static string ProgramPath()
    {
        var path = Environment.ProcessPath ?? "readykvm";
        const string Deleted = " (deleted)";
        return path.EndsWith(Deleted, StringComparison.Ordinal) ? path[..^Deleted.Length] : path;
    }

    /// <summary>Where install.sh puts the program (~/.local/share/readykvm/readykvm), if it's there.</summary>
    public static string? InstalledProgram()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome))
        {
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        var path = Path.Combine(dataHome, "readykvm", "readykvm");
        return File.Exists(path) ? path : null;
    }

    /// <summary>The last lines of a log file (which the service may be writing).</summary>
    public static IReadOnlyList<string> TailLines(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 16_384), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Skip(Math.Max(1, lines.Length - count)).Select(l => l.TrimEnd('\r')).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>This PC's IPv4 addresses on its networks.</summary>
    public static IReadOnlyList<string> Addresses()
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

    /// <summary>What another PC is doing, in a few words. <paramref name="blockedHere"/>: this PC blocked it.</summary>
    public static string Describe(Peer peer, bool blockedHere = false) => peer.State switch
    {
        _ when blockedHere => "blocked: it can't connect to this PC",
        PeerState.Disconnected when peer.DisconnectedThere => $"{peer.Name} disconnected from this PC",
        PeerState.Disconnected => "disconnected until you reconnect",
        PeerState.Connected when peer.Suspended => $"connected, paused ({peer.SuspendReason ?? "paused"})",
        PeerState.Connected => $"connected ({peer.Address})",
        PeerState.Unreachable or PeerState.Available or PeerState.Connecting when peer.IsWaking => "waking it up",
        PeerState.Unreachable or PeerState.Available or PeerState.Connecting when peer.Asleep => "asleep",
        PeerState.Connecting => "connecting",
        PeerState.KeyMismatch => "uses a different security key",
        PeerState.Unreachable => "can't be reached",
        PeerState.Blocked => $"{peer.Name} has blocked this PC", // over there: this PC didn't block it
        PeerState.AwaitingYourApproval or PeerState.AwaitingTheirApproval or PeerState.Declined or PeerState.NotApproved =>
            "wants to pair over a trusted network, which Linux doesn't support yet: use the security key instead",
        PeerState.IdentityMismatch => "refused: its identity changed since it was paired",
        _ => "seen on the network",
    };
}
