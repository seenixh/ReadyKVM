using System.Text.Json;
using System.Text.Json.Serialization;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Updates;

namespace ReadyKvm.Linux.Control;

/// <summary>
/// How the window ("readykvm gui") talks to the background service: one JSON request per connection over a Unix
/// socket in the settings folder, which only this user can open. The service answers with its status.
/// </summary>
internal static class ControlProtocol
{
    public const string SocketName = "control.sock";

    /// <summary>The biggest request or answer accepted (the status, with a few dozen PCs, is a few KB).</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SocketPath(string dataDir) => Path.Combine(dataDir, SocketName);
}

internal enum ControlCommand
{
    /// <summary>Just the status.</summary>
    Status,

    /// <summary>Text: the name other PCs see, or null for the computer's own name.</summary>
    Rename,

    /// <summary>Text: a security key (another PC's, to share one key).</summary>
    SetKey,

    NewKey,

    /// <summary>Peer: forget a PC (and its approval or pairing).</summary>
    Forget,

    /// <summary>Peer: unblock a PC.</summary>
    Unblock,

    /// <summary>Flag: pause or resume being controlled.</summary>
    Pause,

    /// <summary>Options: the clipboard, file and notification settings.</summary>
    SetOptions,

    /// <summary>Text: the screen layout ("1920x1080", "2560x1440+0+0 1920x1080+2560+0"), or null to detect it.</summary>
    SetScreen,

    /// <summary>Peer and Key: pair with a PC that uses another security key (this PC keeps its own).</summary>
    Pair,

    /// <summary>Text: connect to a PC by its address ("192.168.1.20" or "name:port"), with Key if it uses another one.</summary>
    Connect,

    /// <summary>Peer, Row and Column: put a PC (this one too) in that place of the layout (no place: the first free one).</summary>
    Place,

    /// <summary>Peer: take a PC out of the layout.</summary>
    Unplace,

    /// <summary>Row and Column: the layout's new number of rows and columns.</summary>
    ResizeLayout,

    /// <summary>Flag: whether the pointer wraps around from the last PC to the first.</summary>
    WrapAround,

    /// <summary>Peer: disconnect a PC. Both PCs stay disconnected until one of them reconnects.</summary>
    Disconnect,

    /// <summary>Peer: reconnect to a PC that was disconnected (on either PC).</summary>
    Reconnect,

    /// <summary>Peer: wake a PC that's asleep (Wake-on-LAN).</summary>
    Wake,

    /// <summary>Lock this PC and the connected ones.</summary>
    LockAll,

    /// <summary>Stop fetching copied files.</summary>
    CancelTransfer,

    /// <summary>How the service is set up, for a report about a problem (<see cref="ControlResponse.Report"/>).</summary>
    Report,
}

internal sealed record ControlRequest(ControlCommand Command)
{
    public string? Text { get; init; }

    public Guid? Peer { get; init; }

    public bool? Flag { get; init; }

    public ServiceOptions? Options { get; init; }

    /// <summary>A security key (for <see cref="ControlCommand.Pair"/> and <see cref="ControlCommand.Connect"/>).</summary>
    public string? Key { get; init; }

    public int? Row { get; init; }

    public int? Column { get; init; }
}

/// <summary>The answer: the status after the request was carried out, or why it couldn't be.</summary>
internal sealed record ControlResponse(ServiceStatus? Status, string? Error = null)
{
    /// <summary>The answer to <see cref="ControlCommand.Report"/>, with personal details masked.</summary>
    public IReadOnlyList<string>? Report { get; init; }
}

/// <summary>The settings the window changes as a whole.</summary>
internal sealed record ServiceOptions(
    bool ShareClipboard,
    bool ShareText,
    bool ShareImages,
    bool ShareFiles,
    int MaxClipboardFilesMb,
    bool DragDrop,
    int MaxDragDropMb,
    string? ReceivedFilesFolder,
    bool ShowNotifications,
    bool CheckForUpdates,
    bool ControlOtherPcs = true,
    bool BlockCorners = true,
    bool Hotkeys = true,
    bool KeepPrivateCopies = true,
    int CornerPixels = AppSettings.DefaultCornerPixels,
    EdgeResistance EdgeResistance = EdgeResistance.Light,
    bool WakeSleepingPcs = true,
    bool LockTogether = true);

/// <summary>Everything the window shows about the running service.</summary>
internal sealed record ServiceStatus
{
    public required string Version { get; init; }

    public required string MachineName { get; init; }

    /// <summary>True when the name was changed from the computer's own.</summary>
    public bool Renamed { get; init; }

    public Guid MachineId { get; init; }

    public required string SecurityKey { get; init; }

    public IReadOnlyList<string> Addresses { get; init; } = [];

    public int TcpPort { get; init; }

    public int DiscoveryPort { get; init; }

    /// <summary>The screen layout and where it came from, e.g. "1280x800 (from the X server)".</summary>
    public required string Screen { get; init; }

    /// <summary>The layout set by hand, if any.</summary>
    public string? ScreenOverride { get; init; }

    /// <summary>Why other PCs can't control this one, if they can't.</summary>
    public string? InputProblem { get; init; }

    /// <summary>Why Ready KVM can't use the network, if it can't.</summary>
    public string? NetworkProblem { get; init; }

    /// <summary>How the clipboard is shared ("Wayland clipboard"), or null if it isn't.</summary>
    public string? Clipboard { get; init; }

    public bool Paused { get; init; }

    /// <summary>The PC using this one's screen right now, if any.</summary>
    public string? ControlledBy { get; init; }

    public IReadOnlyList<PeerStatus> Peers { get; init; } = [];

    public IReadOnlyList<ApprovedStatus> Approved { get; init; } = [];

    public IReadOnlyList<BlockedStatus> Blocked { get; init; } = [];

    public required ServiceOptions Options { get; init; }

    /// <summary>A newer version the service found on GitHub (it checks about once a day when allowed), unless it's skipped.</summary>
    public string? UpdateAvailable { get; init; }

    /// <summary>Why this isn't the moment to install an update, if it isn't: installing one restarts the service.</summary>
    public UpdateWarning? UpdateWarning { get; init; }

    /// <summary>Copied files on their way to this PC's clipboard, if any.</summary>
    public TransferStatus? Transfer { get; init; }

    /// <summary>How this PC's mouse and keyboard are read ("Wayland", "X11"), or null if they can't be.</summary>
    public string? ControlMethod { get; init; }

    /// <summary>Why this PC's mouse and keyboard can't control other PCs, if they can't (and it's turned on).</summary>
    public string? ControlProblem { get; init; }

    /// <summary>Something to change for this PC's mouse and keyboard to reach other PCs (a virtual machine's mouse).</summary>
    public string? ControlHint { get; init; }

    /// <summary>The edges of this PC's screen that lead to other PCs now.</summary>
    public IReadOnlyList<string> LinkedEdges { get; init; } = [];

    /// <summary>The PC the pointer is on now, if it isn't this one.</summary>
    public string? PointerOn { get; init; }

    public LayoutStatus? Layout { get; init; }
}

internal sealed record PeerStatus(Guid Id, string Name, string? Address, bool Connected, string Description, bool Known)
{
    /// <summary>It can be paired with its security key now.</summary>
    public bool CanPair { get; init; }

    public bool InLayout { get; init; }

    /// <summary>This PC blocked it: it can't connect until it's unblocked.</summary>
    public bool Blocked { get; init; }

    /// <summary>Disconnected on purpose (on either PC): it stays disconnected until one of them reconnects.</summary>
    public bool Disconnected { get; init; }

    /// <summary>It isn't connected, and it said earlier how it can be woken.</summary>
    public bool CanWake { get; init; }
}

/// <summary>"3 items from Desk PC, 42% of 1.2 GB", and how far it is, from 0 to 1.</summary>
internal sealed record TransferStatus(string Text, double Progress);

/// <summary>Where the PCs sit, as a grid shared by every PC.</summary>
internal sealed record LayoutStatus(int Rows, int Columns, bool WrapAround, IReadOnlyList<LayoutCell> Cells);

/// <summary>One place in the layout: empty (no Id) or a PC.</summary>
internal sealed record LayoutCell(int Row, int Column, Guid? Id, string Name, string Detail, string Kind, bool IsSelf, bool HasPointer);

internal sealed record ApprovedStatus(Guid Id, string Name, DateTime ApprovedUtc, bool OwnKey);

internal sealed record BlockedStatus(Guid Id, string Name);
