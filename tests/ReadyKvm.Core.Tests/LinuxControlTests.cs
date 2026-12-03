using System.Collections.Concurrent;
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
using ReadyKvm.Linux.Input;
using ReadyKvm.Linux.Input.Capture;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// A Linux PC's own mouse and keyboard controlling other PCs: the key map, where the edge strips go, the capture
/// core, and a real engine driven through the Wayland and X11 paths, talking to another PC over loopback.
/// </summary>
public sealed class LinuxControlTests : IAsyncDisposable
{
    private static readonly ScreenRect DeckScreen = new(0, 0, 1280, 800);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "readykvm-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _cleanup = [];
    private readonly List<IDisposable> _dispose = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var item in _dispose)
        {
            item.Dispose();
        }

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

    // ---- keys ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(30, 0x41, 0x1E, false)]  // A
    [InlineData(28, 0x0D, 0x1C, false)]  // Enter
    [InlineData(96, 0x0D, 0x1C, true)]   // keypad Enter
    [InlineData(29, 0xA2, 0x1D, false)]  // left Ctrl
    [InlineData(97, 0xA3, 0x1D, true)]   // right Ctrl
    [InlineData(56, 0xA4, 0x38, false)]  // left Alt
    [InlineData(100, 0xA5, 0x38, true)]  // right Alt (AltGr)
    [InlineData(42, 0xA0, 0x2A, false)]  // left Shift
    [InlineData(54, 0xA1, 0x36, false)]  // right Shift
    [InlineData(125, 0x5B, 0x5B, true)]  // the Windows key
    [InlineData(105, 0x25, 0x4B, true)]  // Left arrow
    [InlineData(102, 0x24, 0x47, true)]  // Home
    [InlineData(59, 0x70, 0x3B, false)]  // F1
    [InlineData(79, 0x61, 0x4F, false)]  // keypad 1
    [InlineData(119, 0x13, 0x45, false)] // Pause
    [InlineData(69, 0x90, 0x45, true)]   // Num Lock
    [InlineData(99, 0x2C, 0x37, true)]   // Print Screen
    public void Linux_keys_become_Windows_keys(int code, int vk, int scan, bool extended)
    {
        var key = KeyMap.FromLinux((ushort)code);
        Assert.Equal(((ushort)vk, (ushort)scan, extended), key);
    }

    [Fact]
    public void Every_key_Ready_KVM_can_type_on_Linux_can_be_sent_to_Windows_and_back()
    {
        foreach (var code in KeyMap.AllKeys())
        {
            if (KeyMap.FromLinux(code) is not var (vk, scan, extended))
            {
                continue;
            }

            Assert.Equal(code, KeyMap.ToLinux(vk, scan, extended));
        }

        Assert.Null(KeyMap.FromLinux(0));
        Assert.Null(KeyMap.FromLinux(0x2FF));
    }

    [Fact]
    public void Letters_follow_the_keyboard_layout()
    {
        // On a French (AZERTY) keyboard, the key where Q sits on a US one types A: Windows gets an A.
        var (vk, scan, _) = KeyMap.FromLinux(16, keysym: 'a')!.Value;
        Assert.Equal(0x41, vk);
        Assert.Equal(0x10, scan); // the key's place stays the same
        Assert.Equal(0x5A, KeyMap.FromLinux(21, keysym: 'Z')!.Value.Vk); // German: Y's place types Z
        Assert.Equal(0x31, KeyMap.FromLinux(2, keysym: 0x26)!.Value.Vk); // '&' on AZERTY's 1 key stays 1
    }

    [Fact]
    public void Modifier_keys_are_known()
    {
        Assert.True(KeyMap.IsModifier(29));
        Assert.True(KeyMap.IsModifier(125));
        Assert.False(KeyMap.IsModifier(30));
    }

    // ---- where the strips go ---------------------------------------------------------------------------------

    [Fact]
    public void Only_edges_with_no_screen_beyond_are_watched()
    {
        var left = new ScreenRect(0, 0, 1920, 1080);
        var right = new ScreenRect(1920, 0, 3200, 1440);
        ScreenRect[] outputs = [left, right];
        Assert.False(EdgeStrips.IsOuter(outputs, left, Edge.Right));
        Assert.True(EdgeStrips.IsOuter(outputs, left, Edge.Left));
        Assert.True(EdgeStrips.IsOuter(outputs, right, Edge.Right));
        Assert.False(EdgeStrips.IsOuter(outputs, right, Edge.Left));
        Assert.True(EdgeStrips.IsOuter(outputs, right, Edge.Bottom));
        Assert.Equal(24, EdgeStrips.Margin(1080, blockCorners: true));
        Assert.Equal(0, EdgeStrips.Margin(1080, blockCorners: false));
    }

    [Fact]
    public void A_spot_on_a_strip_maps_to_the_screen_other_pcs_see()
    {
        // The desktop scales a 2560x1600 screen by 2 (1280x800 for apps); other PCs know it as 2560x1600.
        var output = new ScreenRect(0, 0, 1280, 800);
        ScreenRect[] monitors = [new ScreenRect(0, 0, 2560, 1600)];
        var point = EdgeStrips.ToScreen([output], output, Edge.Right, along: 376, margin: 24, monitors);
        Assert.Equal(new ScreenPoint(2559, 800), point);

        var top = EdgeStrips.ToScreen([output], output, Edge.Top, along: 616, margin: 24, monitors);
        Assert.Equal(new ScreenPoint(1280, 0), top);

        // Two screens, matched left to right.
        var a = new ScreenRect(0, 0, 1920, 1080);
        var b = new ScreenRect(1920, 0, 3840, 1080);
        var onB = EdgeStrips.ToScreen([a, b], b, Edge.Bottom, along: 100, margin: 0, [new ScreenRect(0, 0, 1920, 1080), new ScreenRect(1920, 0, 3840, 1080)]);
        Assert.Equal(new ScreenPoint(2020, 1079), onB);
    }

    // ---- the capture core ------------------------------------------------------------------------------------

    [Fact]
    public void Reaching_an_edge_says_the_pointer_came_from_inside_then_pushes_past_it()
    {
        var events = new List<MouseHookEvent>();
        long now = 10_000;
        using var core = new CaptureCore(e => { events.Add(e); return false; }, _ => false, () => [DeckScreen], () => now);

        Assert.False(core.EdgePush(new ScreenPoint(1279, 400), Edge.Right));
        Assert.Equal(2, events.Count);
        Assert.Equal((1279 - CaptureCore.GuardClearPixels, 400), (events[0].X, events[0].Y));
        Assert.Equal((1280, 400), (events[1].X, events[1].Y));
        Assert.Equal(new ScreenPoint(1279, 400), core.Position);
        Assert.All(events, e => Assert.False(e.Injected));

        // Right after Ready KVM's own mouse moved, it's marked as such, and the pre-event is left out.
        events.Clear();
        core.NoteInjectorMove(new ScreenPoint(1270, 300));
        Assert.False(core.EdgePush(new ScreenPoint(1279, 300), Edge.Right));
        Assert.True(Assert.Single(events).Injected);
    }

    [Fact]
    public void While_held_the_pointer_stands_still_and_movement_adds_up()
    {
        var events = new List<MouseHookEvent>();
        using var core = new CaptureCore(e => { events.Add(e); return true; }, _ => true, () => [DeckScreen]) { ReturnInset = 24 };
        var park = new ScreenPoint(640, 400);
        Assert.True(core.Hold(park));
        Assert.False(core.Hold(park)); // already held
        Assert.True(core.TrySetPosition(park));

        core.RelativeMove(0.6, 0);
        Assert.Empty(events); // less than a pixel so far
        core.RelativeMove(0.6, -2.5);
        var move = Assert.Single(events);
        Assert.Equal((641, 398), (move.X, move.Y));
        Assert.Equal(park, core.Position); // the engine moves the remote pointer; this one stays parked

        Assert.True(core.Wheel(-120, horizontal: false));
        Assert.Equal(InputMessages.WM_MOUSEWHEEL, events[^1].Message);
        Assert.Equal(-120, (short)(events[^1].MouseData >> 16));

        // Coming back: the engine says where; it's put a little inside, clear of the strip.
        Assert.True(core.Release());
        Assert.True(core.TrySetPosition(new ScreenPoint(1276, 500)));
        Assert.Equal(new ScreenPoint(1255, 500), core.FinishRelease());
        Assert.Equal(CaptureMode.Free, core.Mode);
        Assert.False(core.TrySetPosition(new ScreenPoint(10, 10))); // the real pointer moves now
    }

    [Fact]
    public void A_held_key_repeats_on_the_other_pc()
    {
        var keys = new ConcurrentQueue<KeyHookEvent>();
        using var core = new CaptureCore(_ => true, e => { keys.Enqueue(e); return true; }, () => [DeckScreen])
        {
            RepeatDelay = TimeSpan.FromMilliseconds(40),
            RepeatInterval = TimeSpan.FromMilliseconds(10),
        };
        core.Hold(new ScreenPoint(640, 400));
        core.Key(30, down: true);
        Thread.Sleep(150);
        core.Key(30, down: false);
        var count = keys.Count;
        Assert.True(count >= 4, $"only {count} key events");
        Assert.All(keys.Take(count - 1), k => Assert.Equal((ushort)0x41, k.VirtualKey));
        Assert.True(keys.Last().Up);
        Thread.Sleep(60);
        Assert.Equal(count, keys.Count); // stopped

        // Modifiers don't repeat.
        keys.Clear();
        core.Key(29, down: true);
        Thread.Sleep(100);
        Assert.Single(keys);
    }

    // ---- a real engine, through the X11 path -----------------------------------------------------------------

    [Fact]
    public async Task On_X11_the_pointer_crosses_to_the_other_pc_and_comes_back()
    {
        var backend = new ScriptedBackend();
        var rig = await CreateRigAsync((core, context) =>
        {
            backend.Core = core;
            backend.Context = context;
            return backend;
        }, returnInset: 0);
        var core = rig.Capture.Core;

        // Moving within the screen goes nowhere.
        Assert.False(core.Moved(new ScreenPoint(600, 400), new ScreenPoint(1200, 400), 0, 0, injected: false));

        // Pushing past the right edge, beside the PC: it moves there.
        Assert.True(core.Moved(new ScreenPoint(1200, 400), new ScreenPoint(1279, 400), 6, 0, injected: false));
        Assert.Equal(CaptureMode.Held, core.Mode);
        Assert.Equal(1, backend.Holds);
        var activate = await rig.Next<ActivateMessage>();
        Assert.Equal(CursorGeometry.EntryInset, activate.X);

        core.RelativeMove(40, 10); // away from the edge it came in through, so that edge leads back again
        var move = await rig.Next<MouseMoveMessage>();
        Assert.True(move.X > activate.X && move.Y > activate.Y);

        Assert.True(core.Key(30, down: true, keysym: 'a'));
        Assert.Equal((ushort)0x41, (await rig.Next<KeyMessage>()).VirtualKey);
        Assert.True(core.Key(30, down: false, keysym: 'a'));
        Assert.True((await rig.Next<KeyMessage>()).Up);

        // Back through the PC's left edge.
        await Task.Delay(150);
        for (var i = 0; i < 6 && core.Mode == CaptureMode.Held; i++)
        {
            core.RelativeMove(-400, 0);
        }

        Assert.Equal(1, backend.Releases);
        Assert.Equal(CaptureMode.Free, core.Mode);
        Assert.NotNull(backend.PutBack);
        Assert.Equal(1279 - CursorGeometry.EntryInset, backend.PutBack!.Value.X);
        await rig.Next<DeactivateMessage>();

        // Wobbling at the edge it came in through doesn't go straight back; moving away and back again does.
        await Task.Delay(150);
        var back = backend.PutBack.Value;
        Assert.False(core.Moved(back, back with { X = 1279 }, 3, 0, injected: false));
        Assert.False(core.Moved(back with { X = 1279 }, back with { X = 1200 }, 0, 0, injected: false));
        Assert.True(core.Moved(back with { X = 1200 }, back with { X = 1279 }, 4, 0, injected: false));
        Assert.Equal(2, backend.Holds);
    }

    // ---- a real engine, through the Wayland path -------------------------------------------------------------

    [Fact]
    public async Task On_Wayland_the_edge_strip_takes_the_mouse_and_keyboard_to_the_other_pc()
    {
        var desktop = new FakeEdgeDesktop([DeckScreen]);
        WaylandCapture? wayland = null;
        var rig = await CreateRigAsync((core, context) =>
        {
            var inject = context.InjectMove;
            context.InjectMove = p =>
            {
                inject(p);
                desktop.Warp(p.X, p.Y); // Ready KVM's virtual mouse moves the real pointer
            };
            return wayland = new WaylandCapture(core, context, () => desktop, desktop.CreateMemory, _ => { });
        }, returnInset: EdgeStrips.CornerMargin);
        var core = rig.Capture.Core;

        // A strip on the right edge only (the PC is to the right), clear of the corners.
        await WaitUntil(() => desktop.Strips.Count == 1);
        var strip = Assert.Single(desktop.Strips);
        Assert.Equal(new ScreenRect(1279, 24, 1280, 776), strip.Area);
        Assert.Equal(WaylandCapture.AnchorRight | WaylandCapture.AnchorTop | WaylandCapture.AnchorBottom, strip.Anchor);
        Assert.Equal(-1, strip.ExclusiveZone);
        Assert.Equal(WaylandCapture.OverlayLayer, strip.Layer);
        Assert.Equal([Edge.Right], wayland!.WatchedEdges);
        Assert.Null(rig.Capture.Problem);

        // The user moves the mouse to the right edge, and on.
        desktop.MoveMouse(800, 0);
        var activate = await rig.Next<ActivateMessage>();
        Assert.Equal(CursorGeometry.EntryInset, activate.X);
        await WaitUntil(() => desktop.Locked && desktop.HasKeyboard);
        Assert.True(desktop.CursorHidden);
        Assert.True(desktop.ShortcutsInhibited);
        Assert.Equal(CaptureMode.Held, core.Mode);
        var (lockedX, lockedY) = desktop.Pointer;

        // Everything goes to the other PC; the pointer here stays put.
        desktop.MoveMouse(30, 12);
        var move = await rig.Next<MouseMoveMessage>();
        Assert.Equal((activate.X + 30, activate.Y + 12), (move.X, move.Y));
        Assert.Equal((lockedX, lockedY), desktop.Pointer);

        desktop.Key(30, down: true);
        Assert.Equal(new KeyMessage(0x41, 0x1E, false, false), await rig.Next<KeyMessage>());
        desktop.Key(30, down: false);
        Assert.True((await rig.Next<KeyMessage>()).Up);

        desktop.Button(0x110, down: true);
        Assert.Equal(new MouseButtonMessage(MouseButton.Left, true), await rig.Next<MouseButtonMessage>());
        desktop.Button(0x110, down: false);
        Assert.Equal(new MouseButtonMessage(MouseButton.Left, false), await rig.Next<MouseButtonMessage>());

        desktop.Scroll(120); // a notch down
        Assert.Equal(new MouseWheelMessage(-120, false), await rig.Next<MouseWheelMessage>());
        await Task.Delay(50);
        Assert.Empty(rig.Received.OfType<MouseWheelMessage>()); // the smooth value of the same notch isn't sent again

        // Back through the PC's left edge: the desktop gets the mouse and keyboard back, and the pointer is put
        // just inside the screen, clear of the strip.
        for (var i = 0; i < 6 && core.Mode == CaptureMode.Held; i++)
        {
            desktop.MoveMouse(-400, 0);
            desktop.Settle();
        }

        await rig.Next<DeactivateMessage>();
        await WaitUntil(() => !desktop.Locked && !desktop.HasKeyboard && core.Mode == CaptureMode.Free);
        await WaitUntil(() => desktop.Pointer.X < 1279);
        Assert.Equal(1279 - EdgeStrips.CornerMargin, (int)desktop.Pointer.X);
        Assert.False(desktop.ShortcutsInhibited);
        Assert.False(desktop.CursorHidden);

        // Straight back to the edge works again (once the return guard is over), though only the edge is seen.
        await Task.Delay(CaptureCore.ReturnGuardMs + 50);
        desktop.MoveMouse(100, 0);
        await rig.Next<ActivateMessage>();
        await WaitUntil(() => desktop.Locked);

        // The desktop takes the pointer back (its own shortcut): the pointer comes home.
        desktop.BreakLock();
        await rig.Next<DeactivateMessage>();
        await WaitUntil(() => core.Mode == CaptureMode.Free && rig.Engine.IsCursorHere);
        Assert.Empty(desktop.Errors);
    }

    [Fact]
    public async Task On_Wayland_the_strips_follow_the_layout_and_the_setting()
    {
        var desktop = new FakeEdgeDesktop([DeckScreen]);
        var rig = await CreateRigAsync((core, context) => new WaylandCapture(core, context, () => desktop, desktop.CreateMemory, _ => { }), returnInset: 24);
        await WaitUntil(() => desktop.Strips.Count == 1 && desktop.Strips[0].Area.Left == 1279);

        // The PC goes below this one.
        rig.Layout.Resize(2, 1);
        rig.Layout.Place(rig.PcId, 1, 0);
        rig.Capture.Refresh();
        await WaitUntil(() => desktop.Strips.Count == 1 && desktop.Strips[0].Area.Top == 799);
        Assert.Equal(new ScreenRect(24, 799, 1256, 800), desktop.Strips[0].Area);

        // Corners allowed: the whole edge.
        rig.Settings.Update(s => s.BlockCornerSwitching = false);
        rig.Capture.Refresh();
        await WaitUntil(() => desktop.Strips.Count == 1 && desktop.Strips[0].Area.Left == 0);

        // Turned off: no strips.
        rig.Settings.Update(s => s.ControlOtherPcs = false);
        rig.Capture.Refresh();
        await WaitUntil(() => desktop.Strips.Count == 0);
        Assert.False(rig.Capture.IsActive);

        rig.Settings.Update(s => s.ControlOtherPcs = true);
        rig.Capture.Refresh();
        await WaitUntil(() => desktop.Strips.Count == 1);
        Assert.Empty(desktop.Errors);
    }

    [Fact]
    public async Task A_desktop_without_edge_strips_says_why()
    {
        var desktop = new FakeEdgeDesktop([DeckScreen], layerShell: false);
        var core = new CaptureCore(_ => false, _ => false, () => [DeckScreen]);
        using var capture = new LinuxInputCapture(core, new CaptureContext(), new WaylandCapture(core, new CaptureContext(), () => desktop, desktop.CreateMemory, _ => { }));
        capture.Start();
        await WaitUntil(() => capture.Problem is not null);
        Assert.Contains(WaylandCapture.LayerShell, capture.Problem);
        Assert.Empty(desktop.Errors);
    }

    // ---- the rig: this PC (a Steam Deck) with its engine, and a PC to its right ----------------------------------

    private async Task<Rig> CreateRigAsync(Func<CaptureCore, CaptureContext, ICaptureBackend> backend, int returnInset)
    {
        var key = SecurityKey.Generate();
        var (deck, deckSettings) = CreatePeer("Deck", key, DeckScreen);
        var (pc, _) = CreatePeer("PC", key, new ScreenRect(0, 0, 1920, 1080));
        var received = new ConcurrentQueue<IMessage>();
        pc.MessageReceived += (_, m) => received.Enqueue(m);
        Assert.Null(await deck.ConnectManualAsync($"127.0.0.1:{pc.ListenPort}"));
        var pcId = pc.Identity.MachineId;
        await WaitUntil(() => deck.Get(pcId)?.IsRoutable == true);

        var deckId = deck.Identity.MachineId;
        var layout = new MachineLayout(1, 2);
        layout.Place(deckId, 0, 0);
        layout.Place(pcId, 0, 1);

        var context = new CaptureContext { Monitors = () => [DeckScreen] };
        var platform = new FakePlatform([DeckScreen], (onMouse, onKey) =>
        {
            var core = new CaptureCore(onMouse, onKey, () => [DeckScreen]) { ReturnInset = returnInset };
            return new LinuxInputCapture(core, context, backend(core, context));
        });
        var engine = new KvmEngine(deckId, deck, new FileTransferService(deck), new FakeUi(), () => layout, () => deckSettings.Current, Path.Combine(_root, "staging"), platform);
        context.LinkedEdges = engine.LinkedEdges;
        context.Enabled = () => deckSettings.Current.ControlOtherPcs;
        context.BlockCorners = () => deckSettings.Current.BlockCornerSwitching;
        context.HoldLost = engine.ReturnHome;
        engine.Start();
        _dispose.Add(engine);
        _dispose.Add(platform.Capture!);
        return new Rig(engine, platform.Capture!, layout, deckSettings, pcId, received);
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
        var info = new PeerInfoMessage(name, "test", [screen], false, null);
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
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition not met in time.");
            }

            await Task.Delay(10);
        }
    }

    private sealed record Rig(
        KvmEngine Engine,
        LinuxInputCapture Capture,
        MachineLayout Layout,
        SettingsStore Settings,
        Guid PcId,
        ConcurrentQueue<IMessage> Received)
    {
        /// <summary>The next message of a kind the other PC received (skipping others before it).</summary>
        public async Task<T> Next<T>()
            where T : IMessage
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                while (Received.TryDequeue(out var message))
                {
                    if (message is T found)
                    {
                        return found;
                    }
                }

                await Task.Delay(5);
            }

            throw new TimeoutException($"The other PC got no {typeof(T).Name}.");
        }
    }

    /// <summary>Plays an X11 desktop: holding and giving back take effect straight away.</summary>
    private sealed class ScriptedBackend : ICaptureBackend
    {
        public CaptureCore? Core { get; set; }

        public CaptureContext? Context { get; set; }

        public int Holds { get; private set; }

        public int Releases { get; private set; }

        public ScreenPoint? PutBack { get; private set; }

        public string Name => "X11";

        public string? Problem => null;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void RequestHold() => Holds++;

        public void RequestRelease()
        {
            Releases++;
            PutBack = Core!.FinishRelease();
        }

        public void MovePointer(ScreenPoint point) => Core!.NotePosition(point);

        public void Refresh()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakePlatform(IReadOnlyList<ScreenRect> monitors, Func<Func<MouseHookEvent, bool>, Func<KeyHookEvent, bool>, LinuxInputCapture> create) : IPlatform
    {
        public LinuxInputCapture? Capture { get; private set; }

        public IInputInjector Injector { get; } = new FakeInjector();

        public ISecretProtector Secrets { get; } = new FilePermissionSecretProtector();

        public IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey) =>
            Capture = create(onMouse, onKey);

        public IReadOnlyList<ScreenRect> GetMonitors() => monitors;

        public ScreenPoint GetCursorPosition() => Capture!.Core.Position;

        public void SetCursorPosition(ScreenPoint point) => Capture!.SetPosition(point);

        public IReadOnlyList<NetworkDescriptor> GetConnectedNetworks() => [];

        public string? GetForegroundExeName() => null;
    }

    private sealed class FakeInjector : IInputInjector
    {
        public bool IsKeyDown(ushort vk) => false;

        public bool IsButtonDown(MouseButton button) => false;

        public void MoveTo(int x, int y)
        {
        }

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

    private sealed class FakeUi : IUiBridge
    {
        public void ShowCursorHider(ScreenPoint at)
        {
        }

        public void HideCursorHider()
        {
        }

        public Task<IReadOnlyList<string>> CaptureDraggedFilesAsync(ScreenPoint at, TimeSpan timeout) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public void ShowIncomingDrag(IncomingDrag drag)
        {
        }

        public void Notify(string title, string message, string? openPath = null)
        {
        }
    }
}
