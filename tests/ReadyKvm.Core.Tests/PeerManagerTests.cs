using System.Collections.Concurrent;
using System.Net;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Tests;

/// <summary>Real PeerManagers talking over loopback TCP (no discovery, no firewall prompts).</summary>
public sealed class PeerManagerTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
    private readonly List<PeerManager> _managers = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var manager in _managers)
        {
            await manager.DisposeAsync();
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task Matching_keys_connect_without_prompts_and_deliver_messages()
    {
        var key = SecurityKey.Generate();
        var (a, settingsA) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        var prompts = 0;
        a.ApprovalRequested += _ => Interlocked.Increment(ref prompts);
        b.ApprovalRequested += _ => Interlocked.Increment(ref prompts);

        var received = new TaskCompletionSource<KeyMessage>();
        b.MessageReceived += (_, m) =>
        {
            if (m is KeyMessage k)
            {
                received.TrySetResult(k);
            }
        };

        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);

        var bId = b.Identity.MachineId;
        Assert.True(a.Send(bId, new KeyMessage(0x41, 0x1E, false, false)));
        Assert.Equal(0x41, (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).VirtualKey);

        // Each side learns the other's screens from the PeerInfo sent on connect.
        await WaitUntil(() => b.Get(a.Identity.MachineId)?.Monitors.Count == 1);
        Assert.Equal(AuthMode.SecurityKey, a.Get(bId)!.ConnectedVia);
        Assert.Contains(settingsA.Current.KnownPeers, k => k.Id == bId);
        Assert.Equal(0, prompts);

        // Pairing with the key also pins the other PC's identity.
        var pinned = Assert.Single(settingsA.Current.ApprovedPeers);
        Assert.Equal(Convert.ToBase64String(b.Identity.PublicKey), pinned.IdentityKey);
        Assert.Single(settingsB.Current.ApprovedPeers);

        // Both use their own (shared) key, so there is no separate pairing key to remember.
        Assert.Null(pinned.PairingKey);
    }

    [Fact]
    public async Task Pcs_paired_with_their_own_keys_all_stay_paired()
    {
        // A Windows PC pairs two Linux PCs, each with the key it shows. Before, pairing the second switched this
        // PC to the second key and broke the first pairing.
        var ownKey = SecurityKey.Generate();
        var deckKey = SecurityKey.Generate();
        var ubuntuKey = SecurityKey.Generate();
        var (pc, settingsPc) = Create("PC", ownKey, trusted: false);
        var (deck, settingsDeck) = Create("Deck", deckKey, trusted: false);
        var (ubuntu, _) = Create("Ubuntu", ubuntuKey, trusted: false);

        Assert.Null(await pc.ConnectManualAsync($"127.0.0.1:{ubuntu.ListenPort}", ubuntuKey));
        await BothConnected(pc, ubuntu);
        Assert.Null(await pc.ConnectManualAsync($"127.0.0.1:{deck.ListenPort}", deckKey));
        await BothConnected(pc, deck);

        Assert.True(pc.Get(ubuntu.Identity.MachineId)!.IsConnected);
        Assert.Equal(ownKey, settingsPc.Current.SecurityKey);
        Assert.Equal(ubuntuKey, settingsPc.Current.ApprovedPeers.Single(a => a.Id == ubuntu.Identity.MachineId).PairingKey);
        Assert.Equal(deckKey, settingsPc.Current.ApprovedPeers.Single(a => a.Id == deck.Identity.MachineId).PairingKey);
        Assert.Null(Assert.Single(settingsDeck.Current.ApprovedPeers).PairingKey); // the Deck used its own key

        // Dropped connections come back by themselves with the remembered keys. (Not Disconnect: that one stays.)
        var before = pc.Get(deck.Identity.MachineId)!.Connection;
        before!.Close("Connection lost");
        await WaitUntil(() => pc.Get(deck.Identity.MachineId)!.Connection is { IsClosed: false } c && !ReferenceEquals(c, before));

        // Changing this PC's own key leaves both pairings alone.
        var ubuntuConnection = pc.Get(ubuntu.Identity.MachineId)!.Connection;
        var deckConnection = pc.Get(deck.Identity.MachineId)!.Connection;
        settingsPc.Update(s => s.SecurityKey = SecurityKey.Generate());
        pc.OnSecurityKeyChanged();
        await Task.Delay(300);
        Assert.Same(ubuntuConnection, pc.Get(ubuntu.Identity.MachineId)!.Connection);
        Assert.Same(deckConnection, pc.Get(deck.Identity.MachineId)!.Connection);
        Assert.False(ubuntuConnection!.IsClosed);
    }

    [Fact]
    public async Task Pc_that_restarts_accepts_the_key_it_was_paired_with()
    {
        var ownKey = SecurityKey.Generate();
        var linuxKey = SecurityKey.Generate();
        var (pc, _) = Create("PC", ownKey, trusted: false);
        var (linux, _) = Create("Linux", linuxKey, trusted: false);
        Assert.Null(await pc.ConnectManualAsync($"127.0.0.1:{linux.ListenPort}", linuxKey));
        await BothConnected(pc, linux);

        // Restart the PC (new port). The Linux PC, which only knows its own key, connects to it.
        await pc.DisposeAsync();
        _managers.Remove(pc);
        var (pc2, _) = Create("PC", ownKey, trusted: false);
        Assert.Null(await linux.ConnectManualAsync($"127.0.0.1:{pc2.ListenPort}"));
        await BothConnected(pc2, linux);
    }

    [Fact]
    public async Task Wrong_pairing_key_is_refused_and_changes_nothing()
    {
        var ownKey = SecurityKey.Generate();
        var (a, settingsA) = Create("A", ownKey, trusted: false);
        var (b, _) = Create("B", SecurityKey.Generate(), trusted: false);

        var error = await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}", SecurityKey.Generate());
        Assert.Contains("Security keys do not match", error);
        Assert.Equal(ownKey, settingsA.Current.SecurityKey);
        Assert.Empty(settingsA.Current.ApprovedPeers);
    }

    [Fact]
    public void Pairing_keys_are_stored_encrypted_and_survive_a_restart()
    {
        var directory = Path.Combine(_root, "Store");
        var store = new SettingsStore(directory, new ReadyKvm.Windows.DpapiSecretProtector());
        store.Load();
        var id = Guid.NewGuid();
        var key = SecurityKey.Generate();
        store.Update(s => s.ApprovedPeers.Add(new ApprovedPeer { Id = id, Name = "Deck", PairingKey = key }));
        store.Update(s => s.ShowNotifications = false); // a later change keeps it
        Assert.Equal(key, store.Current.ApprovedPeers.Single().PairingKey);
        Assert.DoesNotContain(key, File.ReadAllText(store.FilePath));

        var reloaded = new SettingsStore(directory, new ReadyKvm.Windows.DpapiSecretProtector());
        reloaded.Load();
        Assert.Equal(key, reloaded.Current.ApprovedPeers.Single().PairingKey);
    }

    [Fact]
    public async Task Different_keys_are_refused_with_a_clear_message()
    {
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: false);
        var (b, _) = Create("B", SecurityKey.Generate(), trusted: false);

        var error = await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}");
        Assert.NotNull(error);
        Assert.Contains("Security keys do not match", error);
        Assert.False(a.Get(b.Identity.MachineId)?.IsConnected ?? false);
    }

    [Fact]
    public async Task New_pc_on_trusted_network_must_be_approved_on_both_sides()
    {
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: true);
        var (b, settingsB) = Create("B", SecurityKey.Generate(), trusted: true);
        var promptsA = new ConcurrentBag<PendingApproval>();
        var promptsB = new ConcurrentBag<PendingApproval>();
        a.ApprovalRequested += promptsA.Add;
        b.ApprovalRequested += promptsB.Add;

        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await WaitUntil(() => promptsA.Count == 1 && promptsB.Count == 1);

        // Both PCs show the same verification code, and nothing is connected yet.
        Assert.Equal(promptsA.Single().Code, promptsB.Single().Code);
        Assert.Equal("B", promptsA.Single().PeerName);
        Assert.False(a.Get(b.Identity.MachineId)!.IsConnected);
        Assert.Equal(PeerState.AwaitingYourApproval, b.Get(a.Identity.MachineId)!.State);

        // Approving on one side is not enough.
        a.Approve(b.Identity.MachineId);
        await WaitUntil(() => a.Get(b.Identity.MachineId)!.State == PeerState.AwaitingTheirApproval);
        Assert.False(b.Get(a.Identity.MachineId)!.IsConnected);

        b.Approve(a.Identity.MachineId);
        await BothConnected(a, b);
        Assert.Equal(AuthMode.TrustedNetwork, a.Get(b.Identity.MachineId)!.ConnectedVia);
        Assert.Empty(a.PendingApprovals);
        Assert.Empty(b.PendingApprovals);
        Assert.Equal("Approved on this PC", Assert.Single(settingsB.Current.ApprovedPeers).Method);
    }

    [Fact]
    public async Task Approved_pc_reconnects_without_asking_again()
    {
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: true);
        var (b, _) = Create("B", SecurityKey.Generate(), trusted: true);
        await ConnectAndApproveAsync(a, b);
        foreach (var manager in _managers)
        {
            await manager.DisposeAsync();
        }

        _managers.Clear();

        // Same settings folders: same ids, same identity keys, same approvals.
        var (a2, _) = Create("A", SecurityKey.Generate(), trusted: true);
        var (b2, _) = Create("B", SecurityKey.Generate(), trusted: true);
        var prompts = 0;
        a2.ApprovalRequested += _ => Interlocked.Increment(ref prompts);
        b2.ApprovalRequested += _ => Interlocked.Increment(ref prompts);

        Assert.Null(await a2.ConnectManualAsync($"127.0.0.1:{b2.ListenPort}"));
        await BothConnected(a2, b2);
        Assert.Equal(0, prompts);
    }

    [Fact]
    public async Task Declining_tells_the_other_pc_and_stops_asking()
    {
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: true);
        var (b, _) = Create("B", SecurityKey.Generate(), trusted: true);
        var promptsB = 0;
        b.ApprovalRequested += _ => Interlocked.Increment(ref promptsB);

        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await WaitUntil(() => promptsB == 1);
        b.Decline(a.Identity.MachineId, block: false);

        await WaitUntil(() => a.Get(b.Identity.MachineId)!.State == PeerState.Declined);
        Assert.False(a.Get(b.Identity.MachineId)!.IsConnected);
        Assert.Equal(PeerState.NotApproved, b.Get(a.Identity.MachineId)!.State);
    }

    [Fact]
    public async Task Impostor_using_an_approved_pcs_id_is_refused()
    {
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: true);
        var (b, settingsB) = Create("B", SecurityKey.Generate(), trusted: true);
        await ConnectAndApproveAsync(a, b);

        // A different device claims to be B: same machine id, but its own identity key.
        var (impostor, _) = Create("Impostor", SecurityKey.Generate(), trusted: true, machineId: settingsB.Current.MachineId);
        var warnings = new ConcurrentBag<string>();
        a.SecurityWarning += (title, _) => warnings.Add(title);
        var prompts = 0;
        a.ApprovalRequested += _ => Interlocked.Increment(ref prompts);

        await impostor.ConnectManualAsync($"127.0.0.1:{a.ListenPort}");
        await WaitUntil(() => !warnings.IsEmpty);
        Assert.Equal(0, prompts); // no chance to trick the user into approving it either
        await WaitUntil(() => impostor.Get(a.Identity.MachineId)?.State == PeerState.Declined);
        Assert.False(impostor.Get(a.Identity.MachineId)!.IsConnected);
        Assert.True(a.Get(b.Identity.MachineId)!.IsConnected); // the real B stays connected
    }

    [Fact]
    public async Task Trusted_only_on_one_side_falls_back_to_the_key()
    {
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key, trusted: true);
        var (b, _) = Create("B", key, trusted: false);

        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);
        Assert.Equal(AuthMode.SecurityKey, a.Get(b.Identity.MachineId)!.ConnectedVia);
    }

    [Fact]
    public async Task Blocked_pc_cannot_connect()
    {
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        settingsB.Update(s => s.BlockedPeers.Add(new BlockedPeer { Id = a.Identity.MachineId, Name = "A" }));

        var error = await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}");
        Assert.NotNull(error);
        Assert.Contains("blocked", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unblocked_pc_can_connect_again()
    {
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);

        b.Block(a.Identity.MachineId);
        await WaitUntil(() => a.Get(b.Identity.MachineId)?.IsConnected == false);
        Assert.Equal(PeerState.Blocked, b.Get(a.Identity.MachineId)!.State);
        Assert.NotNull(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));

        b.Unblock(a.Identity.MachineId);
        Assert.Empty(settingsB.Current.BlockedPeers);
        Assert.Equal(PeerState.Available, b.Get(a.Identity.MachineId)!.State);
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);
    }

    [Fact]
    public async Task Forgetting_a_blocked_pc_lifts_the_block_too()
    {
        // Forget means this PC no longer remembers anything about it: it shows up again like a PC never seen before.
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);
        b.Block(a.Identity.MachineId);
        await WaitUntil(() => a.Get(b.Identity.MachineId)?.IsConnected == false);
        Assert.Single(settingsB.Current.BlockedPeers);

        b.Forget(a.Identity.MachineId);
        Assert.Empty(settingsB.Current.BlockedPeers);
        Assert.Null(b.Get(a.Identity.MachineId));
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);
    }

    [Fact]
    public async Task A_disconnected_pc_stays_disconnected_on_both_sides_until_one_reconnects()
    {
        var key = SecurityKey.Generate();
        var (a, settingsA) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        Assert.Null(await b.ConnectManualAsync($"127.0.0.1:{a.ListenPort}")); // so B knows where to find A
        await BothConnected(a, b);
        var aId = a.Identity.MachineId;
        var bId = b.Identity.MachineId;

        a.Disconnect(bId);
        await WaitUntil(() => b.Get(aId)!.State == PeerState.Disconnected && !b.Get(aId)!.IsConnected && !a.Get(bId)!.IsConnected);
        Assert.Equal(PeerState.Disconnected, a.Get(bId)!.State);
        Assert.False(a.Get(bId)!.DisconnectedThere); // A did it
        Assert.True(b.Get(aId)!.DisconnectedThere); // and B knows it was A
        Assert.Contains(settingsA.Current.KnownPeers, k => k.Id == bId && k is { Disconnected: true, DisconnectedThere: false });
        Assert.Contains(settingsB.Current.KnownPeers, k => k.Id == aId && k is { Disconnected: true, DisconnectedThere: true });

        // Neither connects again by itself (B used to dial A again within two seconds).
        await Task.Delay(4500);
        Assert.False(a.Get(bId)!.IsConnected || b.Get(aId)!.IsConnected);
        Assert.Equal(PeerState.Disconnected, b.Get(aId)!.State);

        // Either PC can reconnect, B too: they connect, and both forget the disconnect.
        b.Reconnect(aId);
        await BothConnected(a, b);
        Assert.Equal(PeerState.Connected, a.Get(bId)!.State);
        Assert.DoesNotContain(settingsA.Current.KnownPeers, k => k.Disconnected);
        Assert.DoesNotContain(settingsB.Current.KnownPeers, k => k.Disconnected);
    }

    [Fact]
    public async Task A_pc_that_missed_the_disconnect_is_told_when_it_connects_again()
    {
        // For example an older version, or a PC that was off: it connects by itself, and is turned away and told why.
        var key = SecurityKey.Generate();
        var (a, settingsA) = Create("A", key, trusted: false);
        var (b, settingsB) = Create("B", key, trusted: false);
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(a, b);
        var aId = a.Identity.MachineId;
        var bId = b.Identity.MachineId;
        b.Disconnect(aId);
        await WaitUntil(() => a.Get(bId)?.State == PeerState.Disconnected);

        // A restarts, having somehow not heard: it connects to B by itself.
        await a.DisposeAsync();
        _managers.Remove(a);
        settingsA.Update(s => s.KnownPeers.ForEach(k => k.Disconnected = k.DisconnectedThere = false));
        var (restarted, settingsRestarted) = Create("A", key, trusted: false);
        Assert.Equal(aId, restarted.Identity.MachineId);
        await WaitUntil(() => restarted.Get(bId)?.State == PeerState.Disconnected);
        Assert.True(restarted.Get(bId)!.DisconnectedThere);
        Assert.False(b.Get(aId)!.IsConnected);
        Assert.Contains(settingsRestarted.Current.KnownPeers, k => k.Id == bId && k.Disconnected);
        Assert.Contains(settingsB.Current.KnownPeers, k => k.Id == aId && k is { Disconnected: true, DisconnectedThere: false });

        // Connecting on purpose counts as reconnecting.
        Assert.Null(await restarted.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await BothConnected(restarted, b);
        Assert.DoesNotContain(settingsB.Current.KnownPeers, k => k.Disconnected);
    }

    [Fact]
    public async Task Leaving_the_trusted_network_drops_trusted_connections()
    {
        var trustedA = true;
        var (a, _) = Create("A", SecurityKey.Generate(), trusted: true, trustedFunc: () => trustedA);
        var (b, _) = Create("B", SecurityKey.Generate(), trusted: true);
        await ConnectAndApproveAsync(a, b);

        trustedA = false;
        a.OnTrustChanged();
        await WaitUntil(() => b.Get(a.Identity.MachineId)?.IsConnected == false);
    }

    private static async Task ConnectAndApproveAsync(PeerManager a, PeerManager b)
    {
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await WaitUntil(() => a.PendingApprovals.Count == 1 && b.PendingApprovals.Count == 1);
        a.Approve(b.Identity.MachineId);
        b.Approve(a.Identity.MachineId);
        await BothConnected(a, b);
    }

    private static Task BothConnected(PeerManager a, PeerManager b) => WaitUntil(() =>
        a.Get(b.Identity.MachineId)?.IsConnected == true && b.Get(a.Identity.MachineId)?.IsConnected == true);

    private (PeerManager Manager, SettingsStore Settings) Create(
        string name, string key, bool trusted, Func<bool>? trustedFunc = null, Guid? machineId = null)
    {
        var settings = new SettingsStore(Path.Combine(_root, name));
        settings.Load();
        settings.Update(s =>
        {
            s.TcpPort = 0; // any free port
            s.SecurityKey = key;
            if (machineId is Guid id)
            {
                s.MachineId = id;
            }
        });

        var identity = new LocalIdentity(settings.Current.MachineId, name == "Impostor" ? "B" : name, settings.Current.IdentityKey);
        var info = new PeerInfoMessage(identity.MachineName, "test", [new ScreenRect(0, 0, 1920, 1080)], false, null);
        var manager = new PeerManager(settings, identity, trustedFunc ?? (() => trusted), () => info);
        manager.Start(enableDiscovery: false, listenAddress: IPAddress.Loopback);
        _managers.Add(manager);
        return (manager, settings);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition not met in time.");
            }

            await Task.Delay(25);
        }
    }
}
