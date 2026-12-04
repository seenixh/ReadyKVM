using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Net;

/// <summary>A PC waiting for this PC's owner to approve it (trusted network pairing).</summary>
public sealed class PendingApproval
{
    public PendingApproval(Guid peerId)
    {
        PeerId = peerId;
    }

    public Guid PeerId { get; }

    public string PeerName { get; internal set; } = string.Empty;

    public string Address { get; internal set; } = string.Empty;

    /// <summary>The code both PCs show. If they differ, something is intercepting the connection.</summary>
    public string Code { get; internal set; } = string.Empty;
}

/// <summary>
/// Owns every connection to other PCs: listens for incoming connections, discovers PCs on the LAN,
/// connects to paired / trusted PCs automatically, admits them (approval), and routes messages.
/// </summary>
/// <remarks>
/// Admission: after the secure handshake, each PC sends an <see cref="AuthorizationMessage"/>. A PC that
/// knows the security key, or that was approved before (same identity key), is accepted automatically. A new
/// PC arriving over the trusted network waits until this PC's owner approves it. Nothing else flows over the
/// connection until both PCs have accepted each other.
/// </remarks>
public sealed class PeerManager : IHandshakePolicy, IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);
    private const string ApprovedHere = "Approved on this PC";
    private const string PairedWithKey = "Paired with the security key";

    private readonly SettingsStore _settings;
    private readonly LocalIdentity _identity;
    private readonly Func<bool> _trustedActive;
    private readonly Func<PeerInfoMessage> _localInfo;
    private readonly ConcurrentDictionary<Guid, Peer> _peers = new();
    private readonly object _gate = new();
    private readonly Dictionary<PeerConnection, Admission> _admissions = new();
    private readonly Dictionary<Guid, PendingApproval> _approvals = new();
    private readonly HashSet<Guid> _notNow = new();
    private readonly HashSet<Guid> _mismatchWarned = new();

    /// <summary>PCs this PC's user chose to reconnect to: the other PC is told, until the connection is made.</summary>
    private readonly HashSet<Guid> _reconnecting = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private DiscoveryService? _discovery;
    private Timer? _maintenance;

    public PeerManager(SettingsStore settings, LocalIdentity identity, Func<bool> trustedActive, Func<PeerInfoMessage> localInfo)
    {
        _settings = settings;
        _identity = identity;
        _trustedActive = trustedActive;
        _localInfo = localInfo;
    }

    public LocalIdentity Identity => _identity;

    public int ListenPort { get; private set; }

    /// <summary>Set when the TCP port could not be opened.</summary>
    public string? StartupError { get; private set; }

    public event Action? PeersChanged;

    public event Action<Peer, IMessage>? MessageReceived;

    public event Action<Peer>? PeerConnected;

    public event Action<Peer>? PeerDisconnected;

    /// <summary>A new PC asks to connect and this PC's owner has to approve or decline it.</summary>
    public event Action<PendingApproval>? ApprovalRequested;

    /// <summary>The set of pending approvals changed (approved, declined, or the PC went away).</summary>
    public event Action? ApprovalsChanged;

    /// <summary>Something security-relevant happened that the user should know about (title, message).</summary>
    public event Action<string, string>? SecurityWarning;

    public IReadOnlyList<Peer> Peers => _peers.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public IReadOnlyList<PendingApproval> PendingApprovals
    {
        get
        {
            lock (_gate)
            {
                return _approvals.Values.ToList();
            }
        }
    }

    public Peer? Get(Guid id) => _peers.TryGetValue(id, out var peer) ? peer : null;

    /// <param name="enableDiscovery">Broadcast and listen for other PCs on the LAN.</param>
    /// <param name="listenAddress">Interface to accept connections on (default: all). Loopback is used for tests.</param>
    public void Start(bool enableDiscovery = true, IPAddress? listenAddress = null)
    {
        var port = _settings.Current.TcpPort;
        try
        {
            _listener = new TcpListener(listenAddress ?? IPAddress.Any, port);
            _listener.Start();
            ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
            Log.Info($"Listening on TCP {ListenPort}");
        }
        catch (SocketException ex)
        {
            StartupError = $"Port {port} is already in use. Another copy of Ready KVM may be running.";
            Log.Error(StartupError, ex);
        }

        foreach (var known in _settings.Current.KnownPeers)
        {
            var peer = _peers.GetOrAdd(known.Id, id => new Peer(id));
            peer.Name = known.Name;
            peer.Port = known.Port > 0 ? known.Port : _settings.Current.TcpPort;
            if (IPAddress.TryParse(known.LastAddress, out var address))
            {
                peer.Address = address;
            }

            if (known.Disconnected)
            {
                peer.State = PeerState.Disconnected;
                peer.DisconnectedThere = known.DisconnectedThere;
            }
        }

        if (enableDiscovery)
        {
            _discovery = new DiscoveryService(_settings.Current.DiscoveryPort, BuildAnnouncement);
            _discovery.PeerAnnounced += OnAnnounced;
            _discovery.Start();
        }

        _maintenance = new Timer(_ => Maintain(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    }

    public bool Send(Guid peerId, IMessage message) =>
        _peers.TryGetValue(peerId, out var peer) && peer.Connection is { } c && c.Send(message);

    public ValueTask<bool> SendBulkAsync(Guid peerId, IMessage message, CancellationToken ct) =>
        _peers.TryGetValue(peerId, out var peer) && peer.Connection is { } c
            ? c.SendBulkAsync(message, ct)
            : ValueTask.FromResult(false);

    public void Broadcast(IMessage message)
    {
        foreach (var peer in _peers.Values)
        {
            peer.Connection?.Send(message);
        }
    }

    /// <summary>Re-sends this PC's info to everyone (after a pause/resume or display change).</summary>
    public void BroadcastLocalInfo()
    {
        Broadcast(_localInfo());
        _discovery?.AnnounceSoon();
    }

    public void AnnounceSoon() => _discovery?.AnnounceSoon();

    /// <summary>
    /// Connects to a PC by host name or IP (optionally "host:port"). Returns null when the connection was made
    /// (it may still be waiting for approval) or an error message.
    /// </summary>
    /// <param name="pairingKey">
    /// The other PC's security key, to pair with it without changing this PC's own key. Once paired, this PC
    /// remembers that key for that PC only.
    /// </param>
    public async Task<string?> ConnectManualAsync(string target, string? pairingKey = null)
    {
        if (pairingKey is not null && !SecurityKey.IsValid(pairingKey))
        {
            return $"A security key needs at least {SecurityKey.MinimumLength} letters or digits.";
        }

        target = target.Trim();
        var port = _settings.Current.TcpPort;
        var host = target;
        var colon = target.LastIndexOf(':');
        if (colon > 0 && int.TryParse(target[(colon + 1)..], out var parsedPort))
        {
            host = target[..colon];
            port = parsedPort;
        }

        IPAddress? address;
        try
        {
            address = IPAddress.TryParse(host, out var ip)
                ? ip
                : (await Dns.GetHostAddressesAsync(host).ConfigureAwait(false))
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (SocketException)
        {
            return $"Could not find a PC called \"{host}\" on the network.";
        }

        if (address is null)
        {
            return $"Could not find a PC called \"{host}\" on the network.";
        }

        var attempts = new List<(AuthMode Mode, HandshakeSecret Secret)>();
        if (pairingKey is not null)
        {
            attempts.Add((AuthMode.SecurityKey, HandshakeSecret.FromKey(pairingKey)));
        }
        else
        {
            if (_trustedActive())
            {
                attempts.Add((AuthMode.TrustedNetwork, HandshakeSecret.TrustedNetwork));
            }

            // A PC already paired at that address may use the key it was paired with.
            var known = _peers.Values.FirstOrDefault(p => address.Equals(p.Address) && (p.Port == port || p.Port == 0));
            attempts.AddRange(GetSecrets(AuthMode.SecurityKey, known?.Id ?? Guid.Empty).Select(s => (AuthMode.SecurityKey, s)));
        }

        string? error = null;
        foreach (var (mode, secret) in attempts)
        {
            try
            {
                var connection = await ConnectToAsync(new IPEndPoint(address, port), mode, secret, _cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    _notNow.Remove(connection.RemoteId); // connecting on purpose means "ask me again"
                }

                if (IsDisconnected(connection.RemoteId))
                {
                    // ... and "reconnect" to a PC that was disconnected (here or there).
                    EndDisconnect(connection.RemoteId);
                    lock (_gate)
                    {
                        _reconnecting.Add(connection.RemoteId);
                    }
                }

                Admit(connection, address, port);
                return null;
            }
            catch (HandshakeException ex)
            {
                error = ex.Message;
                if (ex.Reason is not (HandshakeFailure.TrustedNetworkUnavailable or HandshakeFailure.AuthenticationFailed))
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
            {
                error = $"Could not reach {host}:{port}. Check that Ready KVM is running there and the firewall allows it.";
                break;
            }
        }

        return error;
    }

    /// <summary>Approves a PC that is waiting for approval. It is remembered by its identity key from now on.</summary>
    public void Approve(Guid peerId)
    {
        Admission? admission;
        lock (_gate)
        {
            _notNow.Remove(peerId);
            admission = _admissions.Values.FirstOrDefault(a => a.PeerId == peerId && !a.Completed);
            _approvals.Remove(peerId);
        }

        ApprovalsChanged?.Invoke();
        if (admission is null)
        {
            RetryApproval(peerId);
            return;
        }

        RecordApproval(admission.Connection, ApprovedHere);
        Log.Info($"Approved {admission.Connection.RemoteName} (code {admission.Connection.VerificationCode})");

        bool complete;
        lock (admission)
        {
            admission.LocalApproved = true;
            complete = admission.RemoteApproved;
        }

        // Tell the other PC first: our PeerInfo (sent on completion) must arrive after our "accepted".
        admission.Connection.Send(new AuthorizationMessage(AuthorizationStatus.Accepted, null));
        if (complete)
        {
            Complete(admission);
        }
        else if (Get(peerId) is { } peer)
        {
            peer.State = PeerState.AwaitingTheirApproval;
            PeersChanged?.Invoke();
        }
    }

    /// <summary>Declines a PC waiting for approval: "Not now" (until Ready KVM restarts) or block it for good.</summary>
    public void Decline(Guid peerId, bool block)
    {
        Admission? admission;
        lock (_gate)
        {
            admission = _admissions.Values.FirstOrDefault(a => a.PeerId == peerId && !a.Completed);
            _approvals.Remove(peerId);
            if (!block)
            {
                _notNow.Add(peerId);
            }
        }

        if (admission is not null)
        {
            RejectAndClose(admission.Connection, $"{_identity.MachineName} didn't approve this PC.");
        }

        if (Get(peerId) is { } peer)
        {
            peer.State = block ? PeerState.Blocked : PeerState.NotApproved;
        }

        if (block)
        {
            Block(peerId);
        }

        ApprovalsChanged?.Invoke();
        PeersChanged?.Invoke();
    }

    /// <summary>Clears "Not now" / "declined" for a PC and connects to it again, so approval can be asked again.</summary>
    public void RetryApproval(Guid peerId)
    {
        lock (_gate)
        {
            _notNow.Remove(peerId);
        }

        if (Get(peerId) is not { } peer)
        {
            return;
        }

        peer.State = PeerState.Available;
        peer.StatusMessage = null;
        peer.NextAttemptTicks = 0;
        if (peer.Address is not null)
        {
            _ = ConnectPeerAsync(peer, force: true);
        }

        PeersChanged?.Invoke();
    }

    /// <summary>
    /// Disconnects a PC and keeps it disconnected: neither PC connects to the other again, even after a restart,
    /// until one of them reconnects (<see cref="Reconnect"/>). The other PC is told, so it stops connecting too.
    /// </summary>
    public void Disconnect(Guid peerId)
    {
        if (Get(peerId) is not { } peer)
        {
            return;
        }

        lock (_gate)
        {
            _reconnecting.Remove(peerId);
        }

        MarkDisconnected(peer, there: false);
        Log.Info($"Disconnected {peer.Name}: it stays disconnected until one of the two PCs reconnects");
        var reason = DisconnectedReason;
        if (peer.Connection is { } connection)
        {
            RejectAndClose(connection, reason, ConnectionIntent.Disconnect);
        }

        foreach (var admission in AdmissionsFor(peerId))
        {
            RejectAndClose(admission.Connection, reason, ConnectionIntent.Disconnect);
        }

        PeersChanged?.Invoke();
    }

    /// <summary>
    /// Ends a disconnect, whichever PC made it, and connects again. The other PC is told, so it ends its side too.
    /// </summary>
    public void Reconnect(Guid peerId)
    {
        EndDisconnect(peerId);
        lock (_gate)
        {
            _reconnecting.Add(peerId);
        }

        if (Get(peerId) is { } peer)
        {
            peer.Failures = 0;
            peer.NextAttemptTicks = 0;
            if (peer.Address is not null)
            {
                _ = ConnectPeerAsync(peer, force: true);
            }
        }

        PeersChanged?.Invoke();
    }

    /// <summary>The PC was disconnected on purpose, here or there (see <see cref="Disconnect"/>).</summary>
    public bool IsDisconnected(Guid peerId) => _settings.Current.KnownPeers.Any(k => k.Id == peerId && k.Disconnected);

    public void Block(Guid peerId)
    {
        var peer = Get(peerId);
        _settings.Update(s =>
        {
            s.KnownPeers.RemoveAll(k => k.Id == peerId);
            s.ApprovedPeers.RemoveAll(a => a.Id == peerId);
            if (s.BlockedPeers.All(b => b.Id != peerId))
            {
                s.BlockedPeers.Add(new BlockedPeer { Id = peerId, Name = peer?.Name ?? "Unknown PC" });
            }
        });

        if (peer is not null)
        {
            peer.State = PeerState.Blocked;
            peer.Connection?.Close("Blocked");
        }

        PeersChanged?.Invoke();
    }

    public void Unblock(Guid peerId)
    {
        _settings.Update(s => s.BlockedPeers.RemoveAll(b => b.Id == peerId));
        if (Get(peerId) is { } peer)
        {
            peer.State = PeerState.Available;
            peer.StatusMessage = null;
            peer.NextAttemptTicks = 0;
        }

        PeersChanged?.Invoke();
    }

    /// <summary>
    /// Forgets a PC: stops auto-connecting, withdraws its approval and lifts a block, so it shows up again as a PC
    /// never seen before (it can be paired again later).
    /// </summary>
    public void Forget(Guid peerId)
    {
        _settings.Update(s =>
        {
            s.KnownPeers.RemoveAll(k => k.Id == peerId);
            s.ApprovedPeers.RemoveAll(a => a.Id == peerId);
            s.BlockedPeers.RemoveAll(b => b.Id == peerId);
        });

        lock (_gate)
        {
            _notNow.Remove(peerId);
            _mismatchWarned.Remove(peerId);
            _reconnecting.Remove(peerId);
        }

        if (_peers.TryRemove(peerId, out var peer))
        {
            peer.Connection?.Close("Forgotten");
        }

        foreach (var admission in AdmissionsFor(peerId))
        {
            admission.Connection.Close("Forgotten");
        }

        PeersChanged?.Invoke();
    }

    /// <summary>Called when the trusted-network state changes: drops trust-based connections that are no longer allowed.</summary>
    public void OnTrustChanged()
    {
        if (!_trustedActive())
        {
            foreach (var peer in _peers.Values)
            {
                if (peer.Connection is { Mode: AuthMode.TrustedNetwork } c)
                {
                    c.Close("Left the trusted network");
                }
            }

            List<Admission> trusted;
            lock (_gate)
            {
                trusted = _admissions.Values.Where(a => a.Connection.Mode == AuthMode.TrustedNetwork).ToList();
            }

            foreach (var admission in trusted)
            {
                admission.Connection.Close("Left the trusted network");
            }
        }

        ResetBackoff();
        _discovery?.AnnounceSoon();
    }

    /// <summary>
    /// Called after this PC's security key changes: drops connections made with the old key. PCs paired with a
    /// key of their own stay connected.
    /// </summary>
    public void OnSecurityKeyChanged()
    {
        foreach (var peer in _peers.Values)
        {
            if (peer.Connection is { Mode: AuthMode.SecurityKey } c && !KeysFor(peer.Id).Any(k => SecurityKey.AreSame(k, c.UsedKey)))
            {
                c.Close("Security key changed");
            }
        }

        ResetBackoff();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _maintenance?.Dispose();
        _discovery?.Dispose();
        _listener?.Stop();

        List<PeerConnection> pending;
        lock (_gate)
        {
            pending = _admissions.Keys.ToList();
        }

        foreach (var connection in pending)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var peer in _peers.Values)
        {
            if (peer.Connection is { } c)
            {
                await c.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // IHandshakePolicy
    public IReadOnlyList<HandshakeSecret> GetSecrets(AuthMode mode, Guid peerId) => mode switch
    {
        AuthMode.SecurityKey => KeysFor(peerId).Select(HandshakeSecret.FromKey).ToList(),
        AuthMode.TrustedNetwork when _trustedActive() => [HandshakeSecret.TrustedNetwork],
        _ => [],
    };

    public bool IsBlocked(Guid peerId) => _settings.Current.BlockedPeers.Any(b => b.Id == peerId);

    /// <summary>The security keys that work with a PC: the key it was paired with, if that isn't this PC's own key, then this PC's own key.</summary>
    private List<string> KeysFor(Guid peerId)
    {
        var settings = _settings.Current;
        var keys = new List<string>(2);
        if (peerId != Guid.Empty
            && settings.ApprovedPeers.FirstOrDefault(a => a.Id == peerId)?.PairingKey is { } paired
            && SecurityKey.IsValid(paired))
        {
            keys.Add(paired);
        }

        if (SecurityKey.IsValid(settings.SecurityKey) && !keys.Any(k => SecurityKey.AreSame(k, settings.SecurityKey)))
        {
            keys.Add(settings.SecurityKey);
        }

        return keys;
    }

    internal async Task<PeerConnection> ConnectToAsync(IPEndPoint endPoint, AuthMode mode, HandshakeSecret secret, CancellationToken ct)
    {
        var client = new TcpClient(endPoint.AddressFamily) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(endPoint, timeout.Token).ConfigureAwait(false);
            var channel = await SecureChannel.ConnectAsync(client.GetStream(), _identity, mode, secret, this, timeout.Token).ConfigureAwait(false);
            return new PeerConnection(client, channel);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ admission

    /// <summary>Starts admitting a freshly authenticated connection (see the class remarks).</summary>
    private void Admit(PeerConnection connection, IPAddress? address, int port)
    {
        var id = connection.RemoteId;
        var peer = _peers.GetOrAdd(id, i => new Peer(i));
        var remoteAddress = address is not null && address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var identityKey = Convert.ToBase64String(connection.RemoteIdentityKey);
        var approved = _settings.Current.ApprovedPeers.FirstOrDefault(a => a.Id == id);

        // A device using the id of a PC you approved, but with a different identity key, is an impersonator
        // (or that PC was reinstalled). Refuse it either way, without touching what we know about the real PC.
        if (approved is not null && approved.IdentityKey.Length > 0 && approved.IdentityKey != identityKey)
        {
            RejectAndClose(connection, "This PC's identity doesn't match the one the other PC approved.");
            if (!peer.IsConnected)
            {
                peer.State = PeerState.IdentityMismatch;
                peer.StatusMessage = "Identity doesn't match the approved PC";
                peer.NextAttemptTicks = Environment.TickCount64 + 300_000;
            }

            Log.Warn($"Refused {connection.RemoteName} at {remoteAddress}: its identity key differs from the approved one");
            bool first;
            lock (_gate)
            {
                first = _mismatchWarned.Add(id);
            }

            if (first)
            {
                SecurityWarning?.Invoke(
                    "Connection refused",
                    $"A PC calling itself {connection.RemoteName} ({remoteAddress}) has a different identity than the {connection.RemoteName} you approved. "
                    + "If you reinstalled Ready KVM on it, forget it on the Devices page and approve it again.");
            }

            PeersChanged?.Invoke();
            return;
        }

        peer.Name = connection.RemoteName;
        if (remoteAddress is not null)
        {
            peer.Address = remoteAddress;
        }

        if (port > 0)
        {
            peer.Port = port;
        }

        var localApproved = approved is not null || connection.Mode == AuthMode.SecurityKey;
        bool notNow;
        lock (_gate)
        {
            notNow = _notNow.Contains(id);
        }

        if (!localApproved && notNow)
        {
            RejectAndClose(connection, $"{_identity.MachineName} didn't approve this PC.");
            return;
        }

        // Disconnected on purpose: wait for the other PC's first message, which says whether its user reconnects.
        var disconnected = IsDisconnected(id);
        var admission = new Admission(connection, address, port) { LocalApproved = localApproved, Disconnected = disconnected };
        Admission? replaced = null;
        PendingApproval? newPrompt = null;
        var dropNew = false;
        lock (_gate)
        {
            var existing = _admissions.Values.FirstOrDefault(a => a.PeerId == id && !a.Completed);
            if (existing is not null)
            {
                // Both PCs dialled each other at once: keep the connection opened by the PC with the smaller id.
                if (Opener(connection).CompareTo(Opener(existing.Connection)) > 0)
                {
                    dropNew = true;
                }
                else
                {
                    replaced = existing;
                    _admissions.Remove(existing.Connection);
                }
            }

            if (!dropNew)
            {
                _admissions[connection] = admission;
                peer.VerificationCode = connection.VerificationCode;
                if (disconnected)
                {
                    // It stays disconnected unless the other PC's user reconnects (see OnAuthorization).
                }
                else if (!localApproved)
                {
                    if (!_approvals.TryGetValue(id, out var approval))
                    {
                        approval = new PendingApproval(id);
                        _approvals[id] = approval;
                        newPrompt = approval;
                    }

                    approval.PeerName = connection.RemoteName;
                    approval.Address = peer.Address?.ToString() ?? string.Empty;
                    approval.Code = connection.VerificationCode;
                    if (!peer.IsConnected)
                    {
                        peer.State = PeerState.AwaitingYourApproval;
                    }
                }
                else if (!peer.IsConnected)
                {
                    peer.State = PeerState.Connecting;
                }
            }
        }

        if (dropNew)
        {
            _ = connection.DisposeAsync();
            return;
        }

        if (replaced is not null)
        {
            replaced.Connection.MessageReceived -= OnMessage;
            replaced.Connection.Closed -= OnClosed;
            _ = replaced.Connection.DisposeAsync();
        }

        bool reconnecting;
        lock (_gate)
        {
            reconnecting = _reconnecting.Contains(id);
        }

        connection.MessageReceived += OnMessage;
        connection.Closed += OnClosed;
        connection.Start();
        connection.Send(disconnected
            ? new AuthorizationMessage(AuthorizationStatus.Pending, null) // the answer depends on the other PC's message
            : new AuthorizationMessage(
                localApproved ? AuthorizationStatus.Accepted : AuthorizationStatus.Pending,
                null,
                reconnecting ? ConnectionIntent.Reconnect : ConnectionIntent.None));

        PeersChanged?.Invoke();
        if (newPrompt is not null)
        {
            Log.Info($"{connection.RemoteName} asks to connect over the trusted network (code {connection.VerificationCode})");
            ApprovalRequested?.Invoke(newPrompt);
            ApprovalsChanged?.Invoke();
        }
    }

    private void OnMessage(PeerConnection connection, IMessage message)
    {
        if (message is AuthorizationMessage authorization)
        {
            OnAuthorization(connection, authorization);
            return;
        }

        Admission? admission;
        lock (_gate)
        {
            _admissions.TryGetValue(connection, out admission);
        }

        if (admission is not null)
        {
            lock (admission)
            {
                if (!admission.Completed)
                {
                    // Not admitted yet. Keep it (it can only be data sent right after the other PC accepted us).
                    if (admission.Buffer.Count < 1000)
                    {
                        admission.Buffer.Add(message);
                    }

                    return;
                }
            }
        }

        Deliver(connection, message);
    }

    private void OnAuthorization(PeerConnection connection, AuthorizationMessage authorization)
    {
        Admission? admission;
        lock (_gate)
        {
            _admissions.TryGetValue(connection, out admission);
        }

        var peer = Get(connection.RemoteId);
        if (admission is { Disconnected: true } && authorization.Status != AuthorizationStatus.Rejected)
        {
            if (authorization.Intent != ConnectionIntent.Reconnect)
            {
                // It stays disconnected until one of the two PCs reconnects. Older versions see a refusal and try
                // again later; newer ones stop connecting.
                RejectAndClose(connection, DisconnectedReason, ConnectionIntent.Disconnect);
                return;
            }

            Log.Info($"{connection.RemoteName} reconnected");
            EndDisconnect(connection.RemoteId);
            lock (admission)
            {
                admission.Disconnected = false;
            }

            if (!admission.LocalApproved)
            {
                connection.Close("Reconnected: approval is asked again"); // the next connection asks as usual
                PeersChanged?.Invoke();
                return;
            }

            if (peer is { IsConnected: false })
            {
                peer.State = PeerState.Connecting;
            }

            connection.Send(new AuthorizationMessage(AuthorizationStatus.Accepted, null));
            PeersChanged?.Invoke();

            // Then handle what the other PC said (accepted, or waiting for its owner), as for any connection.
        }

        switch (authorization.Status)
        {
            case AuthorizationStatus.Accepted when admission is not null:
            {
                bool complete;
                lock (admission)
                {
                    admission.RemoteApproved = true;
                    complete = admission.LocalApproved;
                }

                if (complete)
                {
                    Complete(admission);
                }

                break;
            }

            case AuthorizationStatus.Pending when admission is { LocalApproved: true } && peer is not null:
                peer.State = PeerState.AwaitingTheirApproval;
                peer.StatusMessage = null;
                PeersChanged?.Invoke();
                break;

            case AuthorizationStatus.Rejected when authorization.Intent == ConnectionIntent.Disconnect && peer is not null:
                lock (_gate)
                {
                    _reconnecting.Remove(peer.Id);
                }

                MarkDisconnected(peer, there: true);
                Log.Info($"{connection.RemoteName} disconnected from this PC: it stays disconnected until one of the two PCs reconnects");
                connection.Close("Disconnected by the other PC");
                PeersChanged?.Invoke();
                break;

            case AuthorizationStatus.Rejected:
                if (peer is not null)
                {
                    peer.State = PeerState.Declined;
                    peer.StatusMessage = authorization.Reason;
                    peer.NextAttemptTicks = Environment.TickCount64 + 600_000;
                }

                Log.Info($"{connection.RemoteName} refused the connection: {authorization.Reason}");
                connection.Close("Declined by the other PC");
                PeersChanged?.Invoke();
                break;
        }
    }

    /// <summary>Both PCs accepted: the connection becomes a normal, active connection.</summary>
    private void Complete(Admission admission)
    {
        var approvalsChanged = false;
        lock (admission)
        {
            if (admission.Completed)
            {
                return;
            }

            admission.Completed = true;
            lock (_gate)
            {
                _admissions.Remove(admission.Connection);
                approvalsChanged = _approvals.Remove(admission.PeerId);
            }

            if (admission.Connection.Mode == AuthMode.SecurityKey)
            {
                RecordApproval(admission.Connection, PairedWithKey);
            }

            Register(admission.Connection, admission.Address, admission.Port);

            // Deliver anything that arrived in the moment between the other PC accepting and us registering.
            foreach (var message in admission.Buffer)
            {
                Deliver(admission.Connection, message);
            }

            admission.Buffer.Clear();
        }

        if (approvalsChanged)
        {
            ApprovalsChanged?.Invoke();
        }
    }

    private void OnClosed(PeerConnection connection, string? reason)
    {
        Admission? admission;
        var approvalsChanged = false;
        lock (_gate)
        {
            if (_admissions.Remove(connection, out admission)
                && !_admissions.Values.Any(a => a.PeerId == connection.RemoteId))
            {
                approvalsChanged = _approvals.Remove(connection.RemoteId);
            }
        }

        if (admission is null)
        {
            OnConnectionClosed(connection, reason);
            return;
        }

        if (Get(connection.RemoteId) is { IsConnected: false } peer
            && peer.State is PeerState.AwaitingYourApproval or PeerState.AwaitingTheirApproval or PeerState.Connecting)
        {
            peer.State = PeerState.Available;
            peer.NextAttemptTicks = Environment.TickCount64 + 3000;
        }

        if (approvalsChanged)
        {
            ApprovalsChanged?.Invoke();
        }

        PeersChanged?.Invoke();
    }

    /// <summary>
    /// Remembers a PC as approved, pinned to the identity key it just proved. For a connection made with a
    /// security key other than this PC's own (the other PC's key, entered to pair with it), it also remembers that
    /// key for this PC, so pairing another PC or changing this PC's key doesn't break this pairing.
    /// </summary>
    private void RecordApproval(PeerConnection connection, string method)
    {
        var key = Convert.ToBase64String(connection.RemoteIdentityKey);
        var usedKey = connection.Mode == AuthMode.SecurityKey ? connection.UsedKey : null;
        _settings.Update(s =>
        {
            var entry = s.ApprovedPeers.FirstOrDefault(a => a.Id == connection.RemoteId);
            if (entry is null)
            {
                entry = new ApprovedPeer { Id = connection.RemoteId, ApprovedUtc = DateTime.UtcNow, Method = method };
                s.ApprovedPeers.Add(entry);
            }

            entry.Name = connection.RemoteName;
            entry.IdentityKey = key;
            if (usedKey is not null)
            {
                // Connected with this PC's own key: the other PC uses that key now, so an older pairing key is stale.
                entry.PairingKey = SecurityKey.AreSame(usedKey, s.SecurityKey) ? null : usedKey;
            }
        });
    }

    /// <summary>Tells the other PC why it is refused, then closes the connection.</summary>
    private static void RejectAndClose(PeerConnection connection, string reason, ConnectionIntent intent = ConnectionIntent.None)
    {
        try
        {
            if (!connection.IsStarted)
            {
                connection.Start();
            }

            connection.Send(new AuthorizationMessage(AuthorizationStatus.Rejected, reason, intent));
        }
        catch
        {
            // Closing anyway.
        }

        _ = Task.Delay(500).ContinueWith(_ => connection.Close(reason), TaskScheduler.Default);
    }

    /// <summary>What the other PC hears when this PC disconnected it (older versions show it as a refusal).</summary>
    private string DisconnectedReason => $"{_identity.MachineName} disconnected from this PC.";

    /// <summary>
    /// Remembers that a PC was disconnected on purpose: here, or <paramref name="there"/> by the other PC's user.
    /// Neither PC connects to the other until one of them reconnects.
    /// </summary>
    private void MarkDisconnected(Peer peer, bool there)
    {
        var disconnectedThere = there;
        _settings.Update(s =>
        {
            var entry = s.KnownPeers.FirstOrDefault(k => k.Id == peer.Id);
            if (entry is null)
            {
                entry = new KnownPeer { Id = peer.Id, Name = peer.Name, LastAddress = peer.Address?.ToString(), Port = peer.Port };
                s.KnownPeers.Add(entry);
            }

            // A disconnect made here stays this PC's own, even if the other PC says it disconnected too.
            entry.DisconnectedThere = there && (!entry.Disconnected || entry.DisconnectedThere);
            entry.Disconnected = true;
            disconnectedThere = entry.DisconnectedThere;
        });

        peer.State = PeerState.Disconnected;
        peer.DisconnectedThere = disconnectedThere;
        peer.StatusMessage = null;
    }

    /// <summary>Ends a disconnect made on either PC, so the two connect to each other again.</summary>
    private void EndDisconnect(Guid peerId)
    {
        if (IsDisconnected(peerId))
        {
            _settings.Update(s =>
            {
                foreach (var entry in s.KnownPeers.Where(k => k.Id == peerId))
                {
                    entry.Disconnected = false;
                    entry.DisconnectedThere = false;
                }
            });
        }

        if (Get(peerId) is { } peer)
        {
            peer.DisconnectedThere = false;
            if (peer.State == PeerState.Disconnected)
            {
                peer.State = PeerState.Available;
                peer.StatusMessage = null;
            }
        }
    }

    private Guid Opener(PeerConnection connection) => connection.IsInitiator ? _identity.MachineId : connection.RemoteId;

    private List<Admission> AdmissionsFor(Guid peerId)
    {
        lock (_gate)
        {
            return _admissions.Values.Where(a => a.PeerId == peerId).ToList();
        }
    }

    private bool IsAdmitting(Guid peerId)
    {
        lock (_gate)
        {
            return _admissions.Values.Any(a => a.PeerId == peerId);
        }
    }

    // ------------------------------------------------------------------ connections

    private void ResetBackoff()
    {
        foreach (var peer in _peers.Values)
        {
            peer.NextAttemptTicks = 0;
            peer.Failures = 0;
        }
    }

    private DiscoveryAnnouncement BuildAnnouncement() => new(
        DiscoveryService.AppTag,
        SecureChannel.ProtocolVersion,
        _identity.MachineId,
        _identity.MachineName,
        ListenPort > 0 ? ListenPort : _settings.Current.TcpPort,
        _trustedActive(),
        _localInfo().Suspended);

    private void OnAnnounced(DiscoveryAnnouncement announcement, IPAddress address)
    {
        var isNew = false;
        var peer = _peers.GetOrAdd(announcement.Id, id =>
        {
            isNew = true;
            return new Peer(id);
        });

        peer.LastSeenUtc = DateTime.UtcNow;
        peer.Address = address;
        peer.Port = announcement.Port;
        peer.AdvertisesTrusted = announcement.Trusted;
        if (!peer.IsConnected)
        {
            peer.Name = announcement.Name;
            peer.Suspended = announcement.Suspended;
            if (IsBlocked(peer.Id))
            {
                peer.State = PeerState.Blocked;
            }
        }

        if (isNew)
        {
            Log.Info($"Discovered {announcement.Name} at {address} (trusted: {announcement.Trusted})");
            _discovery?.AnnounceSoon();
            PeersChanged?.Invoke();
            if (IsEligibleForAutoConnect(peer))
            {
                _ = ConnectPeerAsync(peer);
            }
        }
    }

    private bool IsEligibleForAutoConnect(Peer peer)
    {
        bool notNow;
        lock (_gate)
        {
            notNow = _notNow.Contains(peer.Id);
        }

        return !IsBlocked(peer.Id)
            && !IsDisconnected(peer.Id)
            && !notNow
            && !IsAdmitting(peer.Id)
            && ((_trustedActive() && peer.AdvertisesTrusted) || _settings.Current.KnownPeers.Any(k => k.Id == peer.Id));
    }

    private void Maintain()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        var now = Environment.TickCount64;
        var changed = false;
        foreach (var peer in _peers.Values)
        {
            if (peer.IsConnected || IsAdmitting(peer.Id))
            {
                continue;
            }

            var known = _settings.Current.KnownPeers.Any(k => k.Id == peer.Id);
            if (!known && DateTime.UtcNow - peer.LastSeenUtc > StaleAfter)
            {
                _peers.TryRemove(peer.Id, out _);
                changed = true;
                continue;
            }

            if (peer.Address is not null && now >= peer.NextAttemptTicks && IsEligibleForAutoConnect(peer))
            {
                _ = ConnectPeerAsync(peer);
            }
        }

        if (changed)
        {
            PeersChanged?.Invoke();
        }
    }

    private async Task ConnectPeerAsync(Peer peer, bool force = false)
    {
        if (peer.Address is null || Interlocked.CompareExchange(ref peer.ConnectingFlag, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (peer.IsConnected || (!force && IsAdmitting(peer.Id)))
            {
                return;
            }

            var mode = _trustedActive() && peer.AdvertisesTrusted ? AuthMode.TrustedNetwork : AuthMode.SecurityKey;
            peer.State = PeerState.Connecting;
            PeersChanged?.Invoke();
            var port = peer.Port > 0 ? peer.Port : _settings.Current.TcpPort;

            // Try each key that may work with this PC (the one it was paired with, then this PC's own).
            PeerConnection? connection = null;
            HandshakeException? failure = null;
            foreach (var secret in GetSecrets(mode, peer.Id))
            {
                try
                {
                    connection = await ConnectToAsync(new IPEndPoint(peer.Address, port), mode, secret, _cts.Token).ConfigureAwait(false);
                    break;
                }
                catch (HandshakeException ex) when (ex.Reason == HandshakeFailure.AuthenticationFailed)
                {
                    failure = ex;
                }
            }

            if (connection is null)
            {
                throw failure ?? new HandshakeException(
                    mode == AuthMode.TrustedNetwork ? HandshakeFailure.TrustedNetworkUnavailable : HandshakeFailure.AuthenticationFailed,
                    mode == AuthMode.TrustedNetwork ? "This PC is not on a trusted network." : "No security key is set.");
            }

            Admit(connection, peer.Address, port);
        }
        catch (HandshakeException ex)
        {
            peer.Failures++;
            peer.State = ex.Reason switch
            {
                HandshakeFailure.AuthenticationFailed => PeerState.KeyMismatch,
                HandshakeFailure.Blocked => PeerState.Blocked,
                _ => PeerState.Unreachable,
            };
            peer.StatusMessage = ex.Message;
            peer.NextAttemptTicks = Environment.TickCount64 + 20_000;
            Log.Warn($"Handshake with {peer.Name} failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            peer.Failures++;
            peer.State = PeerState.Unreachable;
            peer.StatusMessage = "Not reachable";
            peer.NextAttemptTicks = Environment.TickCount64 + Math.Min(30_000, 1000L << Math.Min(peer.Failures, 5));
        }
        catch (Exception ex)
        {
            peer.Failures++;
            peer.State = PeerState.Unreachable;
            peer.StatusMessage = ex.Message;
            peer.NextAttemptTicks = Environment.TickCount64 + 30_000;
            Log.Error($"Connecting to {peer.Name} failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref peer.ConnectingFlag, 0);
            PeersChanged?.Invoke();
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Log.Warn($"Accept failed: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleIncomingAsync(client));
        }
    }

    private async Task HandleIncomingAsync(TcpClient client)
    {
        client.NoDelay = true;
        var remote = client.Client.RemoteEndPoint as IPEndPoint;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            var channel = await SecureChannel.AcceptAsync(client.GetStream(), _identity, this, timeout.Token).ConfigureAwait(false);
            var port = _peers.TryGetValue(channel.RemoteId, out var known) && known.Port > 0 ? known.Port : _settings.Current.TcpPort;
            Admit(new PeerConnection(client, channel), remote?.Address, port);
        }
        catch (HandshakeException ex)
        {
            Log.Warn($"Rejected connection from {remote}: {ex.Message}");
            client.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"Incoming connection from {remote} failed: {ex.Message}");
            client.Dispose();
        }
    }

    /// <summary>Makes an admitted connection the active connection for its PC.</summary>
    private void Register(PeerConnection connection, IPAddress? address, int port)
    {
        Peer peer;
        PeerConnection? replaced = null;
        lock (_gate)
        {
            peer = _peers.GetOrAdd(connection.RemoteId, id => new Peer(id));
            var existing = peer.Connection;
            if (existing is { IsClosed: false })
            {
                // Keep exactly one connection per pair of PCs: the one opened by the PC with the smaller id.
                // Both sides apply the same rule, so they agree on which one survives.
                if (Opener(connection).CompareTo(Opener(existing)) > 0)
                {
                    connection.MessageReceived -= OnMessage;
                    connection.Closed -= OnClosed;
                    _ = connection.DisposeAsync();
                    return;
                }

                replaced = existing;
            }

            peer.Connection = connection;
            _reconnecting.Remove(peer.Id);
            peer.Name = connection.RemoteName;
            peer.State = PeerState.Connected;
            peer.StatusMessage = null;
            peer.Failures = 0;
            peer.LastSeenUtc = DateTime.UtcNow;
            peer.VerificationCode = connection.VerificationCode;
            if (address is not null)
            {
                peer.Address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            }

            if (port > 0)
            {
                peer.Port = port;
            }
        }

        if (replaced is not null)
        {
            replaced.MessageReceived -= OnMessage;
            replaced.Closed -= OnClosed;
            _ = replaced.DisposeAsync();
        }

        connection.Send(_localInfo());
        Log.Info($"Connected to {peer.Name} via {connection.Mode} ({(connection.IsInitiator ? "outgoing" : "incoming")})");

        _settings.Update(s =>
        {
            var entry = s.KnownPeers.FirstOrDefault(k => k.Id == peer.Id);
            if (entry is null)
            {
                entry = new KnownPeer { Id = peer.Id };
                s.KnownPeers.Add(entry);
            }

            entry.Name = peer.Name;
            entry.LastAddress = peer.Address?.ToString();
            entry.Port = peer.Port;
            entry.LastConnectedUtc = DateTime.UtcNow;
        });

        PeerConnected?.Invoke(peer);
        PeersChanged?.Invoke();
    }

    private void Deliver(PeerConnection connection, IMessage message)
    {
        if (!_peers.TryGetValue(connection.RemoteId, out var peer) || !ReferenceEquals(peer.Connection, connection))
        {
            return;
        }

        if (message is PeerInfoMessage info)
        {
            peer.Name = info.Name;
            peer.Monitors = info.Monitors;
            peer.Suspended = info.Suspended;
            peer.SuspendReason = info.SuspendReason;
            PeersChanged?.Invoke();
        }

        MessageReceived?.Invoke(peer, message);
    }

    private void OnConnectionClosed(PeerConnection connection, string? reason)
    {
        if (!_peers.TryGetValue(connection.RemoteId, out var peer))
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(peer.Connection, connection))
            {
                return;
            }

            peer.Connection = null;
            if (peer.State == PeerState.Connected)
            {
                peer.State = PeerState.Available;
            }

            if (peer.State != PeerState.Disconnected)
            {
                peer.StatusMessage = reason;
            }

            peer.NextAttemptTicks = Environment.TickCount64 + 1500;
            peer.LastSeenUtc = DateTime.UtcNow; // it was there until now: a PC not found on the network stays listed a while
        }

        Log.Info($"Disconnected from {peer.Name}: {reason}");
        PeerDisconnected?.Invoke(peer);
        PeersChanged?.Invoke();
    }

    /// <summary>A connection that has passed the handshake but not yet admission.</summary>
    private sealed class Admission(PeerConnection connection, IPAddress? address, int port)
    {
        public PeerConnection Connection { get; } = connection;

        public Guid PeerId => Connection.RemoteId;

        public IPAddress? Address { get; } = address;

        public int Port { get; } = port;

        public bool LocalApproved { get; set; }

        public bool RemoteApproved { get; set; }

        /// <summary>The PC was disconnected on purpose: it's let in only if the other PC's user reconnects.</summary>
        public bool Disconnected { get; set; }

        public bool Completed { get; set; }

        public List<IMessage> Buffer { get; } = new();
    }
}
