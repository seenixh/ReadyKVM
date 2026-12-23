using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using ReadyKvm.Core.Engine;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Transfer;
using ReadyKvm.Core.Trust;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// The pointer moving between PCs, as on Windows (every movement of the mouse is seen): a real engine, talking to another
/// PC over loopback. Two things must stay as they are: a push against an edge always gets through (0.8.7), and the PC the
/// pointer left doesn't keep showing its own pointer (0.3.1).
/// </summary>
public sealed class PointerTests : IAsyncDisposable
{
    private static readonly ScreenRect Screen = new(0, 0, 2560, 1440);
    private static readonly ScreenRect OtherScreen = new(0, 0, 3840, 2160);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _cleanup = [];
    private KvmEngine? _engine;

    public async ValueTask DisposeAsync()
    {
        _engine?.Dispose();
        foreach (var item in _cleanup)
        {
            await item.DisposeAsync();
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

    // ---- pushing through an edge -----------------------------------------------------------------------------

    [Fact]
    public async Task Without_resistance_a_touch_of_the_edge_crosses()
    {
        var rig = await CreateRigAsync(s => s.EdgeResistance = EdgeResistance.Off);
        rig.Mouse.Put(2559, 700);
        Assert.True(rig.Mouse.Move(1, 0));
        Assert.Equal(rig.PcId, rig.Engine.ActiveMachine);
    }

    [Theory]
    [InlineData(EdgeResistance.Light, 16)]
    [InlineData(EdgeResistance.Firm, 60)]
    public async Task With_resistance_a_touch_stays_and_a_push_crosses_at_once(EdgeResistance resistance, int push)
    {
        var rig = await CreateRigAsync(s => s.EdgeResistance = resistance);
        rig.Mouse.Put(2559, 700);
        rig.Mouse.Move(1, 0);
        Assert.Equal(rig.DeckId, rig.Engine.ActiveMachine);
        rig.Mouse.Move(push, 0);
        Assert.Equal(rig.PcId, rig.Engine.ActiveMachine);
    }

    [Theory]
    [InlineData(EdgeResistance.Off)]
    [InlineData(EdgeResistance.Light)]
    [InlineData(EdgeResistance.Firm)]
    public async Task The_slowest_push_gets_through_in_both_directions(EdgeResistance resistance)
    {
        var rig = await CreateRigAsync(s => s.EdgeResistance = resistance);
        rig.Mouse.Put(2559, 700);

        // A pixel at a time, over to the other PC...
        await PushUntil(rig, 1, rig.PcId, atMostMs: 350);

        // ...and straight back through the edge it just came in through, without moving away from it first. The edge holds
        // for 400 ms after a crossing; the resistance is over by then, so it doesn't add to that.
        await PushUntil(rig, -1, rig.DeckId, atMostMs: 400);

        // And again from this side: the edge it came back through.
        await PushUntil(rig, 1, rig.PcId, atMostMs: 400);
    }

    [Fact]
    public async Task Separate_touches_dont_add_up_to_a_push()
    {
        var rig = await CreateRigAsync(s => s.EdgeResistance = EdgeResistance.Firm);
        rig.Mouse.Put(2559, 700);
        for (var i = 0; i < 4; i++)
        {
            rig.Mouse.Move(20, 0);
            Assert.Equal(rig.DeckId, rig.Engine.ActiveMachine);
            rig.Mouse.Move(-200, 0); // away from the edge
            rig.Mouse.Move(200, 0);
        }
    }

    [Fact]
    public async Task The_corner_that_holds_the_pointer_is_as_big_as_the_setting_says()
    {
        var rig = await CreateRigAsync(s => (s.EdgeResistance, s.CornerPixels) = (EdgeResistance.Off, 60));
        rig.Mouse.Put(2559, 50);
        rig.Mouse.Move(40, 0);
        Assert.Equal(rig.DeckId, rig.Engine.ActiveMachine);

        rig.Settings.Update(s => s.CornerPixels = 10);
        rig.Mouse.Move(40, 0);
        Assert.Equal(rig.PcId, rig.Engine.ActiveMachine);
    }

    // ---- the pointer left behind -----------------------------------------------------------------------------

    [Fact]
    public async Task The_pc_the_pointer_left_hides_its_own_pointer_until_it_is_used()
    {
        var rig = await CreateRigAsync(_ => { });

        // The other PC moves its pointer onto this one, then on.
        rig.Pc.Send(rig.DeckId, new ActivateMessage(1000, 700));
        await WaitUntil(() => rig.Engine.ControlledBy == rig.PcId);
        Assert.False(rig.Ui.Hidden);
        rig.Pc.Send(rig.DeckId, new DeactivateMessage(false, Guid.Empty));
        await WaitUntil(() => rig.Ui.Hidden);
        Assert.Equal(Guid.Empty, rig.Engine.ControlledBy);

        // It comes back: shown again. It goes: hidden again.
        rig.Pc.Send(rig.DeckId, new ActivateMessage(1000, 700));
        await WaitUntil(() => !rig.Ui.Hidden);
        rig.Pc.Send(rig.DeckId, new DeactivateMessage(false, Guid.Empty));
        await WaitUntil(() => rig.Ui.Hidden);

        // A shake of the desk doesn't show it; using this PC's own mouse does.
        rig.Mouse.Put(1000, 700);
        rig.Mouse.Move(1, 0);
        Assert.True(rig.Ui.Hidden);
        rig.Mouse.Move(30, 0);
        Assert.False(rig.Ui.Hidden);
    }

    [Fact]
    public async Task While_the_pointer_is_on_the_other_pc_this_one_shows_none_and_it_comes_back()
    {
        var rig = await CreateRigAsync(s => s.EdgeResistance = EdgeResistance.Off);
        rig.Mouse.Put(2559, 700);
        rig.Mouse.Move(5, 0);
        Assert.True(rig.Ui.Hidden);
        Assert.Equal(Screen.Center, rig.Mouse.Position); // parked
        rig.Engine.ReturnHome();
        Assert.False(rig.Ui.Hidden);

        // Pausing never leaves it hidden either.
        rig.Pc.Send(rig.DeckId, new ActivateMessage(1000, 700));
        await WaitUntil(() => rig.Engine.ControlledBy == rig.PcId);
        rig.Pc.Send(rig.DeckId, new DeactivateMessage(false, Guid.Empty));
        await WaitUntil(() => rig.Ui.Hidden);
        rig.Engine.SetSuspended(true, "Paused");
        Assert.False(rig.Ui.Hidden);
    }

    // ---- a PC that sleeps ------------------------------------------------------------------------------------

    [Fact]
    public async Task Pushing_towards_a_sleeping_pc_wakes_it_and_a_touch_does_not()
    {
        var rig = await CreateRigAsync(_ => { });
        var calls = new ConcurrentQueue<IReadOnlyList<byte[]>>();
        rig.Deck.WakeUpSender = (addresses, _, _) =>
        {
            calls.Enqueue(addresses);
            return Task.CompletedTask;
        };

        var peer = rig.Deck.Get(rig.PcId)!;
        await rig.Pc.DisposeAsync();
        await WaitUntil(() => !peer.IsConnected);
        byte[] address = [2, 0, 0, 0, 0, 1];
        peer.WakeAddresses = [address];
        peer.Asleep = true;

        rig.Mouse.Put(2559, 700);
        rig.Mouse.Move(200, 0);
        await Task.Delay(50);
        Assert.Empty(calls); // bumped into the edge

        rig.Settings.Update(s => s.WakeSleepingPcs = false);
        await Push(rig, 700);
        Assert.Empty(calls); // turned off

        rig.Settings.Update(s => s.WakeSleepingPcs = true);
        await Task.Delay(600);
        await Push(rig, 1000);
        await WaitUntil(() => !calls.IsEmpty);
        await Task.Delay(50);
        Assert.Equal(address, Assert.Single(Assert.Single(calls))); // once, however long the push
        Assert.True(peer.IsWaking);
        Assert.Single(rig.Ui.Notices, n => n.StartsWith("Waking PC", StringComparison.Ordinal));
        Assert.Equal(rig.DeckId, rig.Engine.ActiveMachine);

        // One that was switched off (it didn't say it was going to sleep) stays off, unless it's asked for by name.
        peer.Asleep = false;
        peer.WakingUntilTicks = 0;
        calls.Clear();
        await Task.Delay(600);
        await Push(rig, 700);
        Assert.Empty(calls);
        rig.Engine.JumpTo(rig.PcId);
        await WaitUntil(() => !calls.IsEmpty);
    }

    // ---- the rig ---------------------------------------------------------------------------------------------

    private static async Task Push(Rig rig, int ms)
    {
        var time = Stopwatch.StartNew();
        while (time.ElapsedMilliseconds < ms)
        {
            rig.Mouse.Move(10, 0);
            await Task.Delay(15);
        }
    }

    private static async Task PushUntil(Rig rig, int dx, Guid target, int atMostMs)
    {
        // A busy test machine can stand still between two movements, for longer than the engine lets a push pause. A hand
        // doesn't, so the push counts from the start again after that. What the engine does with a movement does count.
        const int standstillMs = 50, marginMs = 200;
        var all = Stopwatch.StartNew();
        var push = Stopwatch.StartNew();
        var sinceLast = Stopwatch.StartNew();
        while (true)
        {
            if (sinceLast.ElapsedMilliseconds > standstillMs)
            {
                push.Restart();
            }

            rig.Mouse.Move(dx, 0);
            if (rig.Engine.ActiveMachine == target)
            {
                return;
            }

            Assert.True(push.ElapsedMilliseconds < atMostMs + marginMs, $"still held after a push of {push.ElapsedMilliseconds} ms");
            Assert.True(all.ElapsedMilliseconds < 15_000, "still held after 15 s of pushing with pauses");
            sinceLast.Restart();
            await Task.Delay(8);
        }
    }

    private async Task<Rig> CreateRigAsync(Action<AppSettings> configure)
    {
        var key = SecurityKey.Generate();
        var (deck, settings) = CreatePeer("Deck", key, Screen);
        var (pc, _) = CreatePeer("PC", key, OtherScreen);
        settings.Update(configure);
        Assert.Null(await deck.ConnectManualAsync($"127.0.0.1:{pc.ListenPort}"));
        Guid deckId = deck.Identity.MachineId, pcId = pc.Identity.MachineId;
        await WaitUntil(() => deck.Get(pcId)?.IsRoutable == true && pc.Get(deckId)?.IsConnected == true);

        var layout = new MachineLayout(1, 2);
        layout.Place(deckId, 0, 0);
        layout.Place(pcId, 0, 1);
        var mouse = new FakeMouse(Screen);
        var ui = new RecordingUi();
        var engine = _engine = new KvmEngine(deckId, deck, new FileTransferService(deck), ui, () => layout, () => settings.Current, Path.Combine(_root, "staging"), mouse);
        deck.MessageReceived += engine.HandlePeerMessage;
        deck.PeerDisconnected += engine.OnPeerDisconnected;
        engine.Start();
        return new Rig(engine, mouse, ui, settings, deck, pc, deckId, pcId);
    }

    private (PeerManager Manager, SettingsStore Settings) CreatePeer(string name, string key, ScreenRect screen)
    {
        var settings = new SettingsStore(Path.Combine(_root, name));
        settings.Load();
        settings.Update(s =>
        {
            s.TcpPort = 0;
            s.SecurityKey = key;
        });

        var identity = new LocalIdentity(settings.Current.MachineId, name, settings.Current.IdentityKey);
        var info = new PeerInfoMessage(name, "0.10.0", [screen], false, null);
        var manager = new PeerManager(settings, identity, () => false, () => info);
        manager.Start(enableDiscovery: false, listenAddress: IPAddress.Loopback);
        _cleanup.Add(manager);
        return (manager, settings);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(10);
        }
    }

    private sealed record Rig(
        KvmEngine Engine, FakeMouse Mouse, RecordingUi Ui, SettingsStore Settings, PeerManager Deck, PeerManager Pc, Guid DeckId, Guid PcId);

    /// <summary>A PC's mouse as Windows' hook reports it: where the pointer would go, before the screen's edge stops it.</summary>
    private sealed class FakeMouse(ScreenRect screen) : IPlatform, IInputCapture, IInputInjector
    {
        private Func<MouseHookEvent, bool> _onMouse = _ => false;

        public ScreenPoint Position { get; private set; }

        public bool IsRunning => true;

        public bool SeesEveryMove => true;

        public IInputInjector Injector => this;

        public ISecretProtector Secrets { get; } = new FilePermissionSecretProtector();

        public void Put(int x, int y) => Position = new ScreenPoint(x, y);

        /// <summary>True if the engine kept the movement from this PC.</summary>
        public bool Move(int dx, int dy)
        {
            int x = Position.X + dx, y = Position.Y + dy;
            if (_onMouse(new MouseHookEvent(InputMessages.WM_MOUSEMOVE, x, y, 0, false, 0)))
            {
                return true;
            }

            Position = screen.Clamp(x, y);
            return false;
        }

        public IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey)
        {
            _onMouse = onMouse;
            return this;
        }

        public IReadOnlyList<ScreenRect> GetMonitors() => [screen];

        public ScreenPoint GetCursorPosition() => Position;

        public void SetCursorPosition(ScreenPoint point) => Position = point;

        public IReadOnlyList<NetworkDescriptor> GetConnectedNetworks() => [];

        public string? GetForegroundExeName() => null;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public bool IsKeyDown(ushort vk) => false;

        public bool IsButtonDown(MouseButton button) => false;

        public void MoveTo(int x, int y) => Position = new ScreenPoint(x, y);

        public void Button(MouseButton button, bool down)
        {
        }

        public void SendButtonRaw(MouseButton button, bool down)
        {
        }

        public void ForgetButton(MouseButton button)
        {
        }

        public void Wheel(int delta, bool horizontal)
        {
        }

        public void Key(ushort vk, ushort scan, bool extended, bool up)
        {
        }

        public void ReleaseAll()
        {
        }
    }

    private sealed class RecordingUi : IUiBridge
    {
        private volatile bool _hidden;

        public bool Hidden => _hidden;

        public ConcurrentQueue<string> Notices { get; } = new();

        public void ShowCursorHider(ScreenPoint at) => _hidden = true;

        public void HideCursorHider() => _hidden = false;

        public Task<IReadOnlyList<string>> CaptureDraggedFilesAsync(ScreenPoint at, TimeSpan timeout) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public void ShowIncomingDrag(IncomingDrag drag)
        {
        }

        public void Notify(string title, string message, string? openPath = null) => Notices.Enqueue(title);
    }
}
