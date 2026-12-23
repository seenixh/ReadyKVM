using System.Net;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Core.Net;

public enum PeerState
{
    /// <summary>Seen on the network but not connected (and not paired yet).</summary>
    Available,
    Connecting,
    Connected,

    /// <summary>The handshake failed because the security keys differ.</summary>
    KeyMismatch,
    Unreachable,

    /// <summary>
    /// Blocked: by this PC (it's in the settings' blocked list), or by the other PC, which refused this one.
    /// </summary>
    Blocked,

    /// <summary>It connected over the trusted network and is waiting for this PC's owner to approve it.</summary>
    AwaitingYourApproval,

    /// <summary>This PC approved it; waiting for the other PC's owner to approve this one.</summary>
    AwaitingTheirApproval,

    /// <summary>The other PC's owner did not approve this PC.</summary>
    Declined,

    /// <summary>This PC's owner chose "Not now" for it (until Ready KVM restarts or they ask again).</summary>
    NotApproved,

    /// <summary>It presented a different identity key than the PC that was approved under that id.</summary>
    IdentityMismatch,

    /// <summary>
    /// Disconnected on purpose, on this PC or on the other one (see <see cref="Peer.DisconnectedThere"/>). Neither PC
    /// connects to the other until one of them reconnects.
    /// </summary>
    Disconnected,
}

/// <summary>Everything this PC knows about another Ready KVM PC.</summary>
public sealed class Peer
{
    internal int ConnectingFlag;

    public Peer(Guid id)
    {
        Id = id;
    }

    public Guid Id { get; }

    public string Name { get; internal set; } = "Unknown PC";

    public IPAddress? Address { get; internal set; }

    public int Port { get; internal set; }

    /// <summary>The PC announces that trusted-network pairing is active on it.</summary>
    public bool AdvertisesTrusted { get; internal set; }

    public bool Suspended { get; internal set; }

    public string? SuspendReason { get; internal set; }

    public IReadOnlyList<ScreenRect> Monitors { get; internal set; } = Array.Empty<ScreenRect>();

    public DateTime LastSeenUtc { get; internal set; } = DateTime.UtcNow;

    public PeerState State { get; internal set; } = PeerState.Available;

    public string? StatusMessage { get; internal set; }

    /// <summary>With <see cref="PeerState.Disconnected"/>: the other PC's user disconnected (not this PC's).</summary>
    public bool DisconnectedThere { get; internal set; }

    /// <summary>Six-digit code shown on both PCs while approving a connection.</summary>
    public string? VerificationCode { get; internal set; }

    public AuthMode? ConnectedVia => Connection?.Mode;

    internal PeerConnection? Connection { get; set; }

    internal long NextAttemptTicks { get; set; }

    internal int Failures { get; set; }

    /// <summary>How many times in a row it turned this PC down (another key, blocked, not on a trusted network).</summary>
    internal int Refusals { get; set; }

    /// <summary>It announced itself on the network since this PC started, so <see cref="AdvertisesTrusted"/> is up to date.</summary>
    internal bool Announced { get; set; }

    /// <summary>The version it runs, once connected (for features older versions don't have).</summary>
    public Version? AppVersion { get; internal set; }

    /// <summary>It said it was going to sleep, and hasn't been heard from since.</summary>
    public bool Asleep { get; internal set; }

    /// <summary>The hardware addresses a wake-up call can be sent to.</summary>
    public IReadOnlyList<byte[]> WakeAddresses { get; internal set; } = [];

    internal long WakingUntilTicks { get; set; }

    /// <summary>A wake-up call was sent a moment ago, and it hasn't connected yet.</summary>
    public bool IsWaking => !IsConnected && Environment.TickCount64 < WakingUntilTicks;

    public bool IsConnected => Connection is { IsClosed: false };

    /// <summary>Connected, not paused, and its screen layout is known, so the pointer can move onto it.</summary>
    public bool IsRoutable => IsConnected && !Suspended && Monitors.Count > 0;
}
