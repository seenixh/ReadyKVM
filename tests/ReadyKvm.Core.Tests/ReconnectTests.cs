using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Tests;

/// <summary>Coming back after sleep, being turned down, wake-up calls, and keeping the pointer up to date on a slow network.</summary>
public sealed class ReconnectTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
    private readonly List<PeerManager> _managers = [];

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
    public async Task A_pc_that_keeps_saying_no_is_asked_less_and_less_until_something_changes()
    {
        var (a, settings) = Create("A", SecurityKey.Generate());
        var (b, _) = Create("B", SecurityKey.Generate());
        var id = b.Identity.MachineId;
        settings.Update(s => s.KnownPeers.Add(new KnownPeer { Id = id, Name = "B", LastAddress = "127.0.0.1", Port = b.ListenPort }));

        // It announces itself: tried at once, and refused (another security key).
        a.OnAnnounced(Announcement(b), IPAddress.Loopback);
        var peer = a.Get(id)!;
        await WaitUntil(() => peer.State == PeerState.KeyMismatch);
        Assert.Equal(1, peer.Refusals);
        var first = peer.NextAttemptTicks - Environment.TickCount64;
        Assert.InRange(first, 15_000, 20_000);

        // Its next announcements (every 3 seconds) don't bring the next attempt forward.
        a.OnAnnounced(Announcement(b), IPAddress.Loopback);
        await Task.Delay(100);
        Assert.Equal(1, peer.Refusals);

        // It comes back after being away: that may have changed something, so it's asked again.
        peer.LastSeenUtc = DateTime.UtcNow.AddMinutes(-1);
        a.OnAnnounced(Announcement(b), IPAddress.Loopback);
        await WaitUntil(() => peer.Refusals == 2);
        await WaitUntil(() => peer.NextAttemptTicks - Environment.TickCount64 > 30_000);
        Assert.InRange(peer.NextAttemptTicks - Environment.TickCount64, 30_000, 40_000);
    }

    [Fact]
    public async Task A_pc_that_comes_back_is_connected_at_once_instead_of_after_the_wait()
    {
        var key = SecurityKey.Generate();
        var (a, settings) = Create("A", key);
        var (b, _) = Create("B", key);
        var id = b.Identity.MachineId;
        settings.Update(s => s.KnownPeers.Add(new KnownPeer { Id = id, Name = "B" }));
        a.OnAnnounced(Announcement(b) with { Asleep = true }, IPAddress.Loopback);
        var peer = a.Get(id)!;
        await WaitUntil(() => peer.IsConnected);
        peer.Connection!.Close("Asleep");
        peer.Asleep = true;
        peer.NextAttemptTicks = Environment.TickCount64 + 60_000;
        await Task.Delay(300);
        a.OnAnnounced(Announcement(b), IPAddress.Loopback);
        await WaitUntil(() => peer.IsConnected);
        Assert.False(peer.Asleep);
    }

    [Fact]
    public async Task Connections_given_up_while_the_pc_slept_are_dropped_and_new_ones_work()
    {
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key);
        var (b, _) = Create("B", key);

        // Half of them send something and leave, half just leave; some hang and never say a word.
        var hanging = new List<TcpClient>();
        for (var i = 0; i < 30; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, b.ListenPort);
            if (i % 10 == 0)
            {
                hanging.Add(client);
                continue;
            }

            if (i % 2 == 0)
            {
                await client.GetStream().WriteAsync(new byte[] { 0, 0, 0, 200, 1, 2, 3 });
            }

            client.Dispose();
        }

        await WaitUntil(() => a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}").GetAwaiter().GetResult() is null);
        await WaitUntil(() => a.Get(b.Identity.MachineId)?.IsConnected == true);
        hanging.ForEach(h => h.Dispose());
    }

    [Fact]
    public async Task A_pc_says_how_to_wake_it_and_that_it_is_going_to_sleep()
    {
        var key = SecurityKey.Generate();
        var (a, settings) = Create("A", key);
        var (b, _) = Create("B", key);
        var id = b.Identity.MachineId;
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        await WaitUntil(() => a.Get(id)?.Monitors.Count == 1);
        var peer = a.Get(id)!;
        Assert.Equal(new Version(0, 10, 0), peer.AppVersion);

        byte[] address = [2, 0, 0, 0, 0, 7];
        b.Send(a.Identity.MachineId, new PeerInfoMessage("B", "0.10.0", [new ScreenRect(0, 0, 800, 600)], false, null) { Asleep = true, WakeAddresses = [address] });
        await WaitUntil(() => peer.Asleep);
        Assert.True(peer.IsConnected); // while the network still works, it can still be used
        Assert.False(a.CanWake(id)); // connected
        await WaitUntil(() => settings.Current.KnownPeers.Single().WakeAddresses is ["020000000007"]);

        var calls = new ConcurrentQueue<byte[]>();
        a.WakeUpSender = (addresses, targets, _) =>
        {
            Assert.Contains(IPAddress.Broadcast, targets);
            calls.Enqueue(addresses[0]);
            return Task.CompletedTask;
        };
        await b.DisposeAsync();
        await WaitUntil(() => !peer.IsConnected);
        Assert.True(a.CanWake(id));
        Assert.True(a.Wake(id));
        Assert.True(a.Wake(id)); // the same call, not another one
        await WaitUntil(() => !calls.IsEmpty);
        Assert.Equal(address, Assert.Single(calls));

        // Disconnected on purpose: it's left alone.
        a.Disconnect(id);
        Assert.False(a.CanWake(id));

        // Known again after a restart.
        await a.DisposeAsync();
        _managers.Remove(a);
        var (again, _) = Create("A", key);
        Assert.Equal(address, Assert.Single(again.Get(id)!.WakeAddresses));
    }

    [Fact]
    public void The_wake_up_call_is_the_packet_network_adapters_listen_for()
    {
        byte[] address = [0x02, 0x1A, 0x2B, 0x3C, 0x4D, 0x5E];
        var packet = WakeOnLan.Packet(address);
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (var i = 0; i < 16; i++)
        {
            Assert.Equal(address, packet[(6 + (i * 6))..(12 + (i * 6))]);
        }

        Assert.Throws<ArgumentException>(() => WakeOnLan.Packet([1, 2, 3]));
    }

    [Fact]
    public async Task Waiting_pointer_positions_make_way_for_the_newest_but_never_pass_a_click()
    {
        var key = SecurityKey.Generate();
        var (a, _) = Create("A", key);
        var (b, _) = Create("B", key);
        var received = new ConcurrentQueue<IMessage>();
        b.MessageReceived += (_, m) => received.Enqueue(m);
        Assert.Null(await a.ConnectManualAsync($"127.0.0.1:{b.ListenPort}"));
        var id = b.Identity.MachineId;
        await WaitUntil(() => a.Get(id)?.IsConnected == true && b.Get(a.Identity.MachineId)?.IsConnected == true);

        const int Rounds = 200, Moves = 50;
        for (var round = 0; round < Rounds; round++)
        {
            for (var i = 0; i < Moves; i++)
            {
                a.Send(id, new MouseMoveMessage(round, i));
            }

            a.Send(id, new MouseButtonMessage(MouseButton.Left, true));
            a.Send(id, new MouseButtonMessage(MouseButton.Left, false));
        }

        a.Send(id, new KeyMessage(0x41, 0, false, false));
        await WaitUntil(() => received.Any(m => m is KeyMessage));

        var round2 = 0;
        MouseMoveMessage? last = null;
        var moves = 0;
        foreach (var message in received)
        {
            switch (message)
            {
                case MouseMoveMessage move:
                    Assert.Equal(round2, move.X); // none came before the click ahead of it, or after the one behind it
                    Assert.True(last is null || move.Y > last.Y);
                    last = move;
                    moves++;
                    break;
                case MouseButtonMessage { Down: true }:
                    Assert.Equal(Moves - 1, last!.Y); // every click happens exactly where it was made
                    break;
                case MouseButtonMessage:
                    round2++;
                    last = null;
                    break;
            }
        }

        Assert.Equal(Rounds, round2);
        Assert.InRange(moves, Rounds, Rounds * Moves);
    }

    [Fact]
    public void Messages_from_newer_versions_can_be_recognized_and_skipped()
    {
        Assert.False(MessageCodec.IsKnown(new byte[] { 200, 1, 2 }));
        Assert.False(MessageCodec.IsKnown(Array.Empty<byte>()));
        Assert.True(MessageCodec.IsKnown(MessageCodec.Encode(LockMessage.Instance)));
        Assert.IsType<LockMessage>(MessageCodec.Decode(MessageCodec.Encode(LockMessage.Instance)));
    }

    [Fact]
    public void Older_versions_can_read_the_new_messages_and_the_other_way_round()
    {
        // What 0.9.0 sends: nothing after the reason or the cells.
        var w = new PacketWriter();
        w.U8((byte)MessageType.PeerInfo).String("OLD").String("0.9.0").I32(1).I32(0).I32(0).I32(1920).I32(1080).Bool(false).String(null);
        var old = Assert.IsType<PeerInfoMessage>(MessageCodec.Decode(w.ToArray()));
        Assert.False(old.Asleep);
        Assert.Empty(old.WakeAddresses);

        // What 0.9.0 reads is the start of what this version sends, byte for byte.
        var now = MessageCodec.Encode(new PeerInfoMessage("OLD", "0.9.0", [new ScreenRect(0, 0, 1920, 1080)], false, null) { Asleep = true, WakeAddresses = [[1, 2, 3, 4, 5, 6]] });
        Assert.Equal(w.ToArray(), now[..w.ToArray().Length]);

        Guid one = Guid.NewGuid(), two = Guid.NewGuid();
        var state = new LayoutState { Rows = 1, Columns = 2, Cells = [one, two], Version = 5 };
        var plain = MessageCodec.Encode(new LayoutUpdateMessage(state));
        var named = MessageCodec.Encode(new LayoutUpdateMessage(state, new Dictionary<Guid, string> { [two] = "STUDIO", [Guid.NewGuid()] = "not in it" }));
        Assert.Equal(plain, named[..plain.Length]);
        Assert.Null(Assert.IsType<LayoutUpdateMessage>(MessageCodec.Decode(plain)).Names);
        Assert.Equal("STUDIO", Assert.Single(Assert.IsType<LayoutUpdateMessage>(MessageCodec.Decode(named)).Names!).Value);
    }

    private static DiscoveryAnnouncement Announcement(PeerManager of) =>
        new(DiscoveryService.AppTag, SecureChannel.ProtocolVersion, of.Identity.MachineId, of.Identity.MachineName, of.ListenPort, false, false);

    private (PeerManager Manager, SettingsStore Settings) Create(string name, string key)
    {
        var settings = new SettingsStore(Path.Combine(_root, name));
        settings.Load();
        settings.Update(s =>
        {
            s.TcpPort = 0;
            s.SecurityKey = key;
        });
        var identity = new LocalIdentity(settings.Current.MachineId, name, settings.Current.IdentityKey);
        var info = new PeerInfoMessage(name, "0.10.0", [new ScreenRect(0, 0, 1920, 1080)], false, null);
        var manager = new PeerManager(settings, identity, () => false, () => info);
        manager.Start(enableDiscovery: false, listenAddress: IPAddress.Loopback);
        _managers.Add(manager);
        return (manager, settings);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(20);
        }
    }
}
