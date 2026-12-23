using System.Text.Json;
using System.Text.Json.Serialization;
using ReadyKvm.Core.Layout;

namespace ReadyKvm.Core.Settings;

public sealed class TrustedNetwork
{
    /// <summary>Windows network profile id (or a gateway fingerprint as fallback).</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class KnownPeer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? LastAddress { get; set; }

    public int Port { get; set; }

    public DateTime LastConnectedUtc { get; set; }

    /// <summary>
    /// Disconnected on purpose (on this PC or on that one): neither PC connects to the other until one of them
    /// reconnects, even after a restart.
    /// </summary>
    public bool Disconnected { get; set; }

    /// <summary>With <see cref="Disconnected"/>: it was the other PC's user who disconnected.</summary>
    public bool DisconnectedThere { get; set; }

    /// <summary>It used trusted-network pairing when it was last connected: how to connect before it announces itself.</summary>
    public bool Trusted { get; set; }

    /// <summary>The hardware addresses of its network adapters (hex), to wake it when it sleeps.</summary>
    public List<string> WakeAddresses { get; set; } = new();
}

/// <summary>How hard the pointer has to be pushed against the edge of a screen to move on to the next PC.</summary>
public enum EdgeResistance
{
    /// <summary>Touching the edge is enough.</summary>
    Off,

    /// <summary>A touch doesn't cross; an ordinary push does.</summary>
    Light,

    /// <summary>Takes a firm push.</summary>
    Firm,
}

/// <summary>A PC allowed to connect without asking, pinned to its identity key.</summary>
public sealed class ApprovedPeer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Base64 identity public key. A device presenting the same id with another key is refused.</summary>
    public string IdentityKey { get; set; } = string.Empty;

    public DateTime ApprovedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>How it was approved, e.g. "Approved on this PC" or "Paired with the security key".</summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>The pairing key, encrypted like the security key.</summary>
    public string? ProtectedPairingKey { get; set; }

    /// <summary>
    /// The security key this PC was paired with when it isn't this PC's own key (for example the other PC's key,
    /// entered on the Devices page). It keeps working when this PC's own key changes or another PC is paired.
    /// </summary>
    [JsonIgnore]
    public string? PairingKey { get; set; }
}

public sealed class BlockedPeer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public enum DisableTrigger
{
    /// <summary>Pause sharing whenever the app is running.</summary>
    WhileRunning,

    /// <summary>Pause sharing only while the app is the active (foreground) window.</summary>
    WhileFocused,
}

public sealed class DisableRule
{
    /// <summary>Executable file name, e.g. "eldenring.exe". Matched case-insensitively.</summary>
    public string ExeName { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? ExecutablePath { get; set; }

    public bool Enabled { get; set; } = true;

    public DisableTrigger Trigger { get; set; } = DisableTrigger.WhileRunning;
}

/// <summary>All persisted settings. Treat instances from <see cref="SettingsStore.Current"/> as read-only snapshots.</summary>
public sealed class AppSettings
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public const int DefaultCornerPixels = 24;

    public int SchemaVersion { get; set; } = 2;

    public Guid MachineId { get; set; } = Guid.NewGuid();

    public string? MachineNameOverride { get; set; }

    /// <summary>The security key, encrypted for the current Windows user with DPAPI.</summary>
    public string? ProtectedSecurityKey { get; set; }

    [JsonIgnore]
    public string SecurityKey { get; set; } = string.Empty;

    /// <summary>This PC's identity private key (PKCS#8), encrypted for the current Windows user with DPAPI.</summary>
    public string? ProtectedIdentityKey { get; set; }

    [JsonIgnore]
    public byte[] IdentityKey { get; set; } = Array.Empty<byte>();

    public int TcpPort { get; set; } = 51900;

    public int DiscoveryPort { get; set; } = 51901;

    // Trusted network
    public bool TrustedNetworkEnabled { get; set; }

    public List<TrustedNetwork> TrustedNetworks { get; set; } = new();

    // Peers
    public List<KnownPeer> KnownPeers { get; set; } = new();

    public List<BlockedPeer> BlockedPeers { get; set; } = new();

    public List<ApprovedPeer> ApprovedPeers { get; set; } = new();

    public LayoutState Layout { get; set; } = new();

    /// <summary>What the PCs in the layout are called that this PC itself was never connected to (other PCs said so).</summary>
    public Dictionary<Guid, string> LayoutNames { get; set; } = new();

    // Sharing
    public bool ShareClipboard { get; set; } = true;

    public bool ShareClipboardText { get; set; } = true;

    public bool ShareClipboardImages { get; set; } = true;

    public bool ShareClipboardFiles { get; set; } = true;

    public int MaxClipboardFilesMb { get; set; } = 500;

    /// <summary>Copies marked as private (password managers mark theirs) stay on the PC they're made on.</summary>
    public bool KeepPrivateCopies { get; set; } = true;

    public bool DragDropEnabled { get; set; } = true;

    public int MaxDragDropMb { get; set; } = 4096;

    public string? ReceivedFilesFolder { get; set; }

    // Auto-disable
    public bool AutoDisableEnabled { get; set; } = true;

    public List<DisableRule> DisableRules { get; set; } = new();

    // General
    public bool StartWithWindows { get; set; }

    public bool StartMinimized { get; set; }

    public bool HotkeysEnabled { get; set; } = true;

    public bool BlockCornerSwitching { get; set; } = true;

    /// <summary>How far from the corner of a screen <see cref="BlockCornerSwitching"/> reaches.</summary>
    public int CornerPixels { get; set; } = DefaultCornerPixels;

    public EdgeResistance EdgeResistance { get; set; } = EdgeResistance.Light;

    /// <summary>Pushing the pointer against the edge towards a sleeping PC wakes that PC.</summary>
    public bool WakeSleepingPcs { get; set; } = true;

    /// <summary>When the user locks this PC, the others lock too (and the other way round).</summary>
    public bool LockTogether { get; set; } = true;

    /// <summary>
    /// Linux: use this PC's own mouse and keyboard to control other PCs (Windows always does). Off, other PCs can
    /// still control this one.
    /// </summary>
    public bool ControlOtherPcs { get; set; } = true;

    public bool ShowNotifications { get; set; } = true;

    /// <summary>Ask GitHub twice a day whether a newer version exists.</summary>
    public bool CheckForUpdates { get; set; } = true;

    [JsonIgnore]
    public string MachineName => string.IsNullOrWhiteSpace(MachineNameOverride) ? Environment.MachineName : MachineNameOverride!;

    [JsonIgnore]
    public string EffectiveReceivedFolder => string.IsNullOrWhiteSpace(ReceivedFilesFolder)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Ready KVM")
        : ReceivedFilesFolder!;

    public AppSettings Clone()
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
        copy.SecurityKey = SecurityKey;
        copy.IdentityKey = IdentityKey;
        for (var i = 0; i < ApprovedPeers.Count; i++)
        {
            copy.ApprovedPeers[i].PairingKey = ApprovedPeers[i].PairingKey;
        }

        return copy;
    }
}
