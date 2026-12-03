using System.Buffers.Binary;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Linux.Clipboard;
using W = ReadyKvm.Linux.Input.Capture.WaylandCapture;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// A pretend Wayland desktop (like KDE Plasma or Sway) for testing how Ready KVM takes the mouse and keyboard at a
/// screen edge: layer-shell surfaces, pointer locks, relative pointer motion and keyboard focus, spoken over the
/// wire protocol. It checks what a real one would refuse, and plays the user moving the mouse and typing.
/// Coordinates are the desktop's own (logical) ones, which here are the screen's pixels.
/// </summary>
internal sealed class FakeEdgeDesktop : IWaylandSocket
{
    private const uint FirstServerId = W.FirstServerId;

    private readonly object _gate = new();
    private readonly Queue<byte[]> _out = new();
    private readonly Dictionary<uint, Obj> _objects = [];
    private readonly List<(uint Name, string Interface, uint Version)> _globals = [];
    private readonly Dictionary<int, int> _memory = []; // fd → size
    private readonly List<ScreenRect> _outputs;
    private uint _highestId = 1;
    private uint _serial = 100;
    private bool _closed;
    private double _x;
    private double _y;
    private uint _pointerFocus;
    private uint _keyboardFocus;
    private uint _enterSerial;
    private bool _buttonDown;

    public FakeEdgeDesktop(IReadOnlyList<ScreenRect> outputs, bool layerShell = true, bool inhibitor = true)
    {
        _outputs = [.. outputs];
        _globals.Add((1, "wl_compositor", 6));
        _globals.Add((2, "wl_shm", 1));
        _globals.Add((3, "wl_seat", 9));
        if (layerShell)
        {
            _globals.Add((4, W.LayerShell, 4));
        }

        _globals.Add((5, W.Constraints, 1));
        _globals.Add((6, W.RelativePointers, 1));
        _globals.Add((7, W.XdgOutputs, 3));
        if (inhibitor)
        {
            _globals.Add((8, W.ShortcutsInhibitor, 1));
        }

        for (var i = 0; i < _outputs.Count; i++)
        {
            _globals.Add(((uint)(20 + i), "wl_output", 4));
        }

        _x = _outputs[0].Left + (_outputs[0].Width / 2);
        _y = _outputs[0].Top + (_outputs[0].Height / 2);
    }

    /// <summary>What a real desktop would have refused (it disconnects the app).</summary>
    public List<string> Errors { get; } = [];

    /// <summary>Where the pointer is.</summary>
    public (double X, double Y) Pointer
    {
        get { lock (_gate) return (_x, _y); }
    }

    public bool Locked
    {
        get { lock (_gate) return _objects.Values.Any(o => o is { Interface: "zwp_locked_pointer_v1", Active: true }); }
    }

    public bool CursorHidden { get; private set; }

    public bool ShortcutsInhibited
    {
        get { lock (_gate) return _objects.Values.Any(o => o.Interface == "zwp_keyboard_shortcuts_inhibitor_v1"); }
    }

    /// <summary>The app's surface has the keyboard (keys go to it).</summary>
    public bool HasKeyboard
    {
        get { lock (_gate) return _keyboardFocus != 0; }
    }

    public int DisplayErrors { get; private set; }

    /// <summary>The app's edge strips the desktop shows, with where they are.</summary>
    public List<(ScreenRect Area, uint Anchor, int ExclusiveZone, uint Layer)> Strips
    {
        get
        {
            lock (_gate)
            {
                return _objects.Values.Where(o => o is { Interface: "zwlr_layer_surface_v1" } && Mapped(o))
                    .Select(o => (Area(o), o.Anchor, o.ExclusiveZone, o.LayerNumber)).ToList();
            }
        }
    }

    public uint HighestClientId
    {
        get { lock (_gate) return _highestId; }
    }

    // ---- the user ----------------------------------------------------------------------------------------

    /// <summary>The user moves the mouse by (dx, dy): the pointer follows unless it's locked, and stops at the screens' edges.</summary>
    public void MoveMouse(double dx, double dy)
    {
        lock (_gate)
        {
            var locked = _objects.Values.Any(o => o is { Interface: "zwp_locked_pointer_v1", Active: true });
            if (!locked)
            {
                (_x, _y) = Clamp(_x + dx, _y + dy);
                UpdateFocusLocked(motion: true);
            }

            // The device moved, whether or not the pointer could: apps with the pointer hear it.
            if (_pointerFocus != 0)
            {
                foreach (var relative in _objects.Values.Where(o => o.Interface == "zwp_relative_pointer_v1").ToList())
                {
                    Queue(Event(relative.Id, W.RelativeMotion).Uint(0).Uint(1234).Int(Fixed(dx)).Int(Fixed(dy)).Int(Fixed(dx)).Int(Fixed(dy)));
                }

                FrameLocked();
            }
        }
    }

    /// <summary>Something moves the pointer straight to a spot (Ready KVM's virtual mouse does that).</summary>
    public void Warp(double x, double y)
    {
        lock (_gate)
        {
            if (_objects.Values.Any(o => o is { Interface: "zwp_locked_pointer_v1", Active: true }))
            {
                return; // a locked pointer stays put
            }

            (_x, _y) = Clamp(x, y);
            UpdateFocusLocked(motion: true);
            FrameLocked();
        }
    }

    public void Button(uint code, bool down)
    {
        lock (_gate)
        {
            _buttonDown = down;
            foreach (var pointer in PointersLocked())
            {
                if (_pointerFocus != 0)
                {
                    Queue(Event(pointer.Id, W.PointerButton).Uint(++_serial).Uint(1).Uint(code).Uint(down ? 1u : 0u));
                }
            }

            FrameLocked();
        }
    }

    /// <summary>A notch of the wheel (down is positive, as Wayland counts).</summary>
    public void Scroll(int value120)
    {
        lock (_gate)
        {
            foreach (var pointer in PointersLocked())
            {
                if (_pointerFocus != 0)
                {
                    if (pointer.Version >= 8)
                    {
                        Queue(Event(pointer.Id, W.PointerAxisValue120).Uint(0).Int(value120));
                    }

                    Queue(Event(pointer.Id, W.PointerAxis).Uint(1).Uint(0).Int(Fixed(value120 / 120.0 * 15)));
                }
            }

            FrameLocked();
        }
    }

    public void Key(uint code, bool down)
    {
        lock (_gate)
        {
            if (_keyboardFocus == 0)
            {
                return;
            }

            foreach (var keyboard in _objects.Values.Where(o => o.Interface == "wl_keyboard").ToList())
            {
                Queue(Event(keyboard.Id, W.KeyboardKey).Uint(++_serial).Uint(1).Uint(code).Uint(down ? 1u : 0u));
            }
        }
    }

    /// <summary>The desktop takes the pointer back (as with a shortcut of its own).</summary>
    public void BreakLock()
    {
        lock (_gate)
        {
            foreach (var lockObject in _objects.Values.Where(o => o is { Interface: "zwp_locked_pointer_v1", Active: true }).ToList())
            {
                lockObject.Active = false;
                lockObject.Defunct = true;
                Queue(Event(lockObject.Id, W.LockedUnlocked));
            }
        }
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Waits until nothing is waiting to be read and the app has had a moment to answer.</summary>
    public void Settle()
    {
        for (var i = 0; i < 200; i++)
        {
            lock (_gate)
            {
                if (_out.Count == 0)
                {
                    break;
                }
            }

            Thread.Sleep(5);
        }

        Thread.Sleep(30);
    }

    // ---- IWaylandSocket --------------------------------------------------------------------------------------

    public void Send(ReadOnlySpan<byte> data, ReadOnlySpan<int> fds)
    {
        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException("the connection is closed");
            }

            var received = new Queue<int>(fds.ToArray());
            var offset = 0;
            while (offset < data.Length)
            {
                var id = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
                var word = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
                var size = (int)(word >> 16);
                if (size < 8 || offset + size > data.Length)
                {
                    Fail($"message cut short at {offset}");
                    return;
                }

                Handle(id, (ushort)(word & 0xFFFF), data.Slice(offset + 8, size - 8), received);
                offset += size;
            }

            if (received.Count > 0)
            {
                Fail($"{received.Count} file descriptor(s) sent without a message for them");
            }
        }
    }

    public int Receive(Span<byte> buffer, List<int> fds)
    {
        lock (_gate)
        {
            while (_out.Count == 0 && !_closed)
            {
                Monitor.Wait(_gate);
            }

            if (_closed)
            {
                return 0;
            }

            var count = 0;
            while (_out.TryPeek(out var next) && count + next.Length <= buffer.Length)
            {
                next.CopyTo(buffer[count..]);
                count += next.Length;
                _out.Dequeue();
            }

            return count;
        }
    }

    public void Shutdown() => Disconnect();

    public void Dispose() => Disconnect();

    /// <summary>Shared memory the app makes for a strip's picture (stands in for memfd_create).</summary>
    public int CreateMemory(int size)
    {
        lock (_gate)
        {
            var fd = 500 + _memory.Count;
            _memory[fd] = size;
            return fd;
        }
    }

    // ---- the requests ----------------------------------------------------------------------------------------

    private void Handle(uint id, ushort opcode, ReadOnlySpan<byte> body, Queue<int> fds)
    {
        var args = new WaylandArgs(body);
        if (id == W.DisplayId)
        {
            switch (opcode)
            {
                case W.DisplaySync:
                {
                    var callback = NewId(ref args, "wl_callback", 1);
                    if (callback is not null)
                    {
                        Queue(Event(callback.Id, W.CallbackDone).Uint(++_serial));
                        Destroy(callback);
                    }

                    break;
                }

                case W.DisplayGetRegistry:
                {
                    var registry = NewId(ref args, "wl_registry", 1);
                    foreach (var (name, type, version) in _globals)
                    {
                        if (registry is not null)
                        {
                            Queue(Event(registry.Id, W.RegistryGlobal).Uint(name).String(type).Uint(version));
                        }
                    }

                    break;
                }

                default:
                    Fail($"wl_display has no request {opcode}");
                    break;
            }

            return;
        }

        if (!_objects.TryGetValue(id, out var target) || target.Defunct && target.Interface != "zwp_locked_pointer_v1")
        {
            Fail($"request {opcode} to unknown object {id}");
            return;
        }

        switch (target.Interface, opcode)
        {
            case ("wl_registry", W.RegistryBind):
                Bind(ref args);
                break;

            case ("wl_compositor", W.CompositorCreateSurface):
                NewId(ref args, "wl_surface", target.Version);
                break;

            case ("wl_shm", W.ShmCreatePool):
            {
                var pool = NewId(ref args, "wl_shm_pool", 1);
                var size = args.Int();
                if (!fds.TryDequeue(out var fd) || !_memory.TryGetValue(fd, out var real))
                {
                    Fail("create_pool without shared memory");
                }
                else if (size <= 0 || size > real)
                {
                    Fail($"create_pool of {size} bytes, but the memory has {real}");
                }

                if (pool is not null)
                {
                    pool.Size = size;
                }

                break;
            }

            case ("wl_shm_pool", W.PoolCreateBuffer):
            {
                var buffer = NewId(ref args, "wl_buffer", 1);
                var offset = args.Int();
                var width = args.Int();
                var height = args.Int();
                var stride = args.Int();
                var format = args.Uint();
                if (width <= 0 || height <= 0 || stride < width * 4 || offset + (stride * height) > target.Size || format > 1)
                {
                    Fail($"invalid buffer {width}x{height} stride {stride} in a pool of {target.Size}");
                }

                if (buffer is not null)
                {
                    (buffer.Width, buffer.Height) = (width, height);
                }

                break;
            }

            case ("wl_shm_pool", W.PoolDestroy):
            case ("wl_buffer", W.BufferDestroy):
            case ("xdg_output", W.XdgOutputDestroy):
            case ("zwp_relative_pointer_v1", W.RelativeDestroy):
            case ("zwp_keyboard_shortcuts_inhibitor_v1", W.InhibitorDestroy):
                Destroy(target);
                break;

            case ("wl_seat", W.SeatGetPointer):
                NewId(ref args, "wl_pointer", target.Version);
                break;

            case ("wl_seat", W.SeatGetKeyboard):
            {
                var keyboard = NewId(ref args, "wl_keyboard", target.Version);
                if (keyboard is not null && keyboard.Version >= 4)
                {
                    Queue(Event(keyboard.Id, W.KeyboardRepeatInfo).Int(25).Int(600));
                }

                break;
            }

            case ("wl_pointer", W.PointerSetCursor):
            {
                var serial = args.Uint();
                var surface = args.Uint();
                if (serial == _enterSerial && _pointerFocus != 0)
                {
                    CursorHidden = surface == 0;
                }

                break;
            }

            case ("wl_pointer", W.PointerRelease):
            case ("wl_keyboard", W.KeyboardRelease):
                Destroy(target);
                break;

            case ("zxdg_output_manager_v1", W.XdgManagerGetOutput):
            {
                var xdg = NewId(ref args, "xdg_output", target.Version);
                var output = Get(args.Uint(), "wl_output");
                if (xdg is not null && output is not null)
                {
                    var rect = _outputs[output.OutputIndex];
                    Queue(Event(xdg.Id, W.XdgLogicalPosition).Int(rect.Left).Int(rect.Top));
                    Queue(Event(xdg.Id, W.XdgLogicalSize).Int(rect.Width).Int(rect.Height));
                    Queue(Event(output.Id, W.OutputDone)); // version 3: the output's done ends it
                }

                break;
            }

            case ("zwp_relative_pointer_manager_v1", W.RelativeManagerGetPointer):
            {
                var relative = NewId(ref args, "zwp_relative_pointer_v1", 1);
                if (Get(args.Uint(), "wl_pointer") is null)
                {
                    Fail("get_relative_pointer for something that isn't a pointer");
                }

                _ = relative;
                break;
            }

            case ("zwlr_layer_shell_v1", W.ShellGetLayerSurface):
            {
                var layer = NewId(ref args, "zwlr_layer_surface_v1", target.Version);
                var surface = Get(args.Uint(), "wl_surface");
                var outputId = args.Uint();
                var number = args.Uint();
                var space = args.String();
                if (layer is null || surface is null)
                {
                    break;
                }

                if (surface.Role != 0 || surface.Buffer != 0)
                {
                    Fail("get_layer_surface for a surface that already has a role or a buffer");
                }

                if (number > 3 || space is null)
                {
                    Fail($"invalid layer {number}");
                }

                surface.Role = layer.Id;
                layer.Surface = surface.Id;
                layer.LayerNumber = number;
                layer.OutputIndex = outputId == 0 ? 0 : Get(outputId, "wl_output")?.OutputIndex ?? 0;
                break;
            }

            case ("zwlr_layer_surface_v1", W.LayerSetSize):
                target.Pending.Width = args.Int();
                target.Pending.Height = args.Int();
                break;

            case ("zwlr_layer_surface_v1", W.LayerSetAnchor):
                target.Pending.Anchor = args.Uint();
                break;

            case ("zwlr_layer_surface_v1", W.LayerSetExclusiveZone):
                target.Pending.ExclusiveZone = args.Int();
                break;

            case ("zwlr_layer_surface_v1", W.LayerSetMargin):
                target.Pending.Margin = (args.Int(), args.Int(), args.Int(), args.Int());
                break;

            case ("zwlr_layer_surface_v1", W.LayerSetKeyboardInteractivity):
            {
                var value = args.Uint();
                if (value > 2)
                {
                    Fail($"invalid keyboard interactivity {value}");
                }

                target.Pending.Keyboard = value;
                break;
            }

            case ("zwlr_layer_surface_v1", W.LayerAckConfigure):
            {
                var serial = args.Uint();
                if (serial != target.ConfigureSerial)
                {
                    Fail($"ack_configure {serial}, but {target.ConfigureSerial} was sent");
                }

                target.Acked = true;
                break;
            }

            case ("zwlr_layer_surface_v1", W.LayerDestroy):
            {
                if (_objects.GetValueOrDefault(target.Surface) is { } surface)
                {
                    surface.Role = 0;
                    surface.Buffer = 0;
                }

                LeaveIfFocusedLocked(target.Surface);
                Destroy(target);
                break;
            }

            case ("wl_surface", W.SurfaceAttach):
            {
                var buffer = args.Uint();
                if (buffer != 0 && Get(buffer, "wl_buffer") is null)
                {
                    break;
                }

                if (Role(target) is { } layer && !layer.Acked)
                {
                    Fail("a buffer was attached to a layer surface before it was configured");
                }

                target.PendingBuffer = buffer;
                break;
            }

            case ("wl_surface", W.SurfaceDamage):
                break;

            case ("wl_surface", W.SurfaceCommit):
                Commit(target);
                break;

            case ("wl_surface", W.SurfaceDestroy):
                if (target.Role != 0 && _objects.ContainsKey(target.Role))
                {
                    Fail("a surface was destroyed before its layer surface");
                }

                LeaveIfFocusedLocked(target.Id);
                Destroy(target);
                break;

            case ("zwp_pointer_constraints_v1", W.ConstraintsLockPointer):
            {
                var lockObject = NewId(ref args, "zwp_locked_pointer_v1", 1);
                var surface = Get(args.Uint(), "wl_surface");
                var pointer = Get(args.Uint(), "wl_pointer");
                var region = args.Uint();
                var lifetime = args.Uint();
                if (lockObject is null || surface is null || pointer is null)
                {
                    break;
                }

                if (region != 0 || lifetime is not (1 or 2))
                {
                    Fail("lock_pointer with a bad region or lifetime");
                }

                if (_objects.Values.Any(o => o is { Interface: "zwp_locked_pointer_v1", Defunct: false } && o != lockObject && o.Surface == surface.Id))
                {
                    Fail("the pointer is already locked on that surface");
                }

                lockObject.Surface = surface.Id;
                if (_pointerFocus == surface.Id)
                {
                    lockObject.Active = true;
                    Queue(Event(lockObject.Id, W.LockedLocked));
                }

                break;
            }

            case ("zwp_locked_pointer_v1", W.LockedDestroy):
                Destroy(target);
                break;

            case ("zwp_keyboard_shortcuts_inhibit_manager_v1", W.InhibitManagerInhibit):
            {
                var inhibitor = NewId(ref args, "zwp_keyboard_shortcuts_inhibitor_v1", 1);
                var surface = Get(args.Uint(), "wl_surface");
                Get(args.Uint(), "wl_seat");
                if (inhibitor is not null && surface is not null)
                {
                    if (_objects.Values.Any(o => o.Interface == "zwp_keyboard_shortcuts_inhibitor_v1" && o != inhibitor && o.Surface == surface.Id))
                    {
                        Fail("shortcuts are already inhibited for that surface");
                    }

                    inhibitor.Surface = surface.Id;
                }

                break;
            }

            default:
                Fail($"{target.Interface} has no request {opcode} (or it isn't expected)");
                break;
        }
    }

    private void Bind(ref WaylandArgs args)
    {
        var name = args.Uint();
        var type = args.String();
        var version = args.Uint();
        var global = _globals.FirstOrDefault(g => g.Name == name);
        if (global.Interface is null || global.Interface != type)
        {
            Fail($"bind to global {name} as {type}");
            return;
        }

        if (version == 0 || version > global.Version)
        {
            Fail($"bind {type} version {version}, but {global.Version} is offered");
            return;
        }

        var item = NewId(ref args, type, version);
        if (item is null)
        {
            return;
        }

        switch (type)
        {
            case "wl_shm":
                Queue(Event(item.Id, 0).Uint(0)); // format: argb8888
                Queue(Event(item.Id, 0).Uint(1)); // xrgb8888
                break;

            case "wl_seat":
                Queue(Event(item.Id, W.SeatCapabilities).Uint(3));
                break;

            case "wl_output":
            {
                item.OutputIndex = (int)name - 20;
                var rect = _outputs[item.OutputIndex];
                Queue(Event(item.Id, W.OutputGeometry).Int(rect.Left).Int(rect.Top).Int(300).Int(200).Int(0).String("Fake").String("Screen").Int(0));
                Queue(Event(item.Id, W.OutputMode).Uint(3).Int(rect.Width).Int(rect.Height).Int(60000));
                if (version >= 2)
                {
                    Queue(Event(item.Id, W.OutputScale).Int(1));
                    Queue(Event(item.Id, W.OutputDone));
                }

                break;
            }
        }
    }

    private void Commit(Obj surface)
    {
        surface.Buffer = surface.PendingBuffer;
        if (Role(surface) is not { } layer)
        {
            return;
        }

        var wasMapped = Mapped(layer);
        var keyboardBefore = layer.State.Keyboard;
        layer.State = layer.Pending with { };
        var horizontalStretch = (layer.State.Anchor & (W.AnchorLeft | W.AnchorRight)) == (W.AnchorLeft | W.AnchorRight);
        var verticalStretch = (layer.State.Anchor & (W.AnchorTop | W.AnchorBottom)) == (W.AnchorTop | W.AnchorBottom);
        if ((layer.State.Width == 0 && !horizontalStretch) || (layer.State.Height == 0 && !verticalStretch))
        {
            Fail("a layer surface with a size of 0 must be anchored to both opposite edges");
            return;
        }

        if (!layer.Configured)
        {
            if (surface.Buffer != 0)
            {
                Fail("the first commit of a layer surface had a buffer");
            }

            layer.Configured = true;
            SendConfigure(layer);
            return;
        }

        var buffer = _objects.GetValueOrDefault(surface.Buffer);
        if (buffer is not null && (buffer.Width, buffer.Height) != (layer.ConfiguredWidth, layer.ConfiguredHeight))
        {
            Fail($"a {buffer.Width}x{buffer.Height} buffer for a {layer.ConfiguredWidth}x{layer.ConfiguredHeight} layer surface");
        }

        // The keyboard follows "exclusive" on the overlay layer.
        if (Mapped(layer) && layer.State.Keyboard == 1 && keyboardBefore != 1)
        {
            FocusKeyboardLocked(surface.Id);
        }
        else if (layer.State.Keyboard != 1 && _keyboardFocus == surface.Id)
        {
            FocusKeyboardLocked(0);
        }

        if (!wasMapped && Mapped(layer))
        {
            UpdateFocusLocked(motion: false);
        }
    }

    private void SendConfigure(Obj layer)
    {
        var area = Area(layer);
        layer.ConfigureSerial = ++_serial;
        layer.ConfiguredWidth = area.Width;
        layer.ConfiguredHeight = area.Height;
        Queue(Event(layer.Id, W.LayerConfigure).Uint(layer.ConfigureSerial).Uint((uint)area.Width).Uint((uint)area.Height));
    }

    // ---- the pointer and keyboard ------------------------------------------------------------------------------

    private void UpdateFocusLocked(bool motion)
    {
        if (_buttonDown)
        {
            return; // the pointer stays with the surface it was pressed on
        }

        var under = _objects.Values.FirstOrDefault(o => o.Interface == "zwlr_layer_surface_v1" && Mapped(o) && Area(o).Contains((int)Math.Floor(_x), (int)Math.Floor(_y)));
        var surface = under?.Surface ?? 0;
        if (surface != _pointerFocus)
        {
            if (_pointerFocus != 0)
            {
                foreach (var pointer in PointersLocked())
                {
                    Queue(Event(pointer.Id, W.PointerLeave).Uint(++_serial).Uint(_pointerFocus));
                }

                CursorHidden = false;
            }

            _pointerFocus = surface;
            if (under is not null)
            {
                _enterSerial = ++_serial;
                var area = Area(under);
                foreach (var pointer in PointersLocked())
                {
                    Queue(Event(pointer.Id, W.PointerEnter).Uint(_enterSerial).Uint(surface).Int(Fixed(_x - area.Left)).Int(Fixed(_y - area.Top)));
                }

                // A lock asked for before the pointer got here takes hold now.
                foreach (var waiting in _objects.Values.Where(o => o is { Interface: "zwp_locked_pointer_v1", Active: false, Defunct: false } && o.Surface == surface).ToList())
                {
                    waiting.Active = true;
                    Queue(Event(waiting.Id, W.LockedLocked));
                }
            }
        }
        else if (under is not null && motion)
        {
            var area = Area(under);
            foreach (var pointer in PointersLocked())
            {
                Queue(Event(pointer.Id, W.PointerMotion).Uint(1).Int(Fixed(_x - area.Left)).Int(Fixed(_y - area.Top)));
            }
        }
    }

    private void LeaveIfFocusedLocked(uint surface)
    {
        if (_keyboardFocus == surface && surface != 0)
        {
            FocusKeyboardLocked(0);
        }

        foreach (var lockObject in _objects.Values.Where(o => o is { Interface: "zwp_locked_pointer_v1", Active: true } && o.Surface == surface).ToList())
        {
            lockObject.Active = false;
            lockObject.Defunct = true;
            Queue(Event(lockObject.Id, W.LockedUnlocked));
        }

        if (_pointerFocus == surface && surface != 0)
        {
            foreach (var pointer in PointersLocked())
            {
                Queue(Event(pointer.Id, W.PointerLeave).Uint(++_serial).Uint(surface));
            }

            _pointerFocus = 0;
            CursorHidden = false;
        }
    }

    private void FocusKeyboardLocked(uint surface)
    {
        foreach (var keyboard in _objects.Values.Where(o => o.Interface == "wl_keyboard").ToList())
        {
            if (_keyboardFocus != 0)
            {
                Queue(Event(keyboard.Id, W.KeyboardLeave).Uint(++_serial).Uint(_keyboardFocus));
            }

            if (surface != 0)
            {
                Queue(Event(keyboard.Id, W.KeyboardEnter).Uint(++_serial).Uint(surface).Uint(0)); // no keys held
            }
        }

        _keyboardFocus = surface;
    }

    private void FrameLocked()
    {
        if (_pointerFocus == 0)
        {
            return;
        }

        foreach (var pointer in PointersLocked())
        {
            if (pointer.Version >= 5)
            {
                Queue(Event(pointer.Id, W.PointerFrame));
            }
        }
    }

    private List<Obj> PointersLocked() => _objects.Values.Where(o => o.Interface == "wl_pointer").ToList();

    // ---- helpers -------------------------------------------------------------------------------------------

    private (double X, double Y) Clamp(double x, double y)
    {
        // Stay on a screen: the nearest spot on one.
        var best = _outputs.Select(o => (X: Math.Clamp(x, o.Left, o.Right - 0.01), Y: Math.Clamp(y, o.Top, o.Bottom - 0.01)))
            .MinBy(p => Math.Abs(p.X - x) + Math.Abs(p.Y - y));
        return best;
    }

    private ScreenRect Area(Obj layer)
    {
        var output = _outputs[layer.OutputIndex];
        var s = layer.State;
        var (top, right, bottom, left) = s.Margin;
        int x, y, w, h;
        if (s.Width == 0)
        {
            (x, w) = (output.Left + left, output.Width - left - right);
        }
        else
        {
            w = s.Width;
            x = (s.Anchor & W.AnchorRight) != 0 && (s.Anchor & W.AnchorLeft) == 0 ? output.Right - right - w
                : (s.Anchor & W.AnchorLeft) != 0 ? output.Left + left
                : output.Left + ((output.Width - w) / 2);
        }

        if (s.Height == 0)
        {
            (y, h) = (output.Top + top, output.Height - top - bottom);
        }
        else
        {
            h = s.Height;
            y = (s.Anchor & W.AnchorBottom) != 0 && (s.Anchor & W.AnchorTop) == 0 ? output.Bottom - bottom - h
                : (s.Anchor & W.AnchorTop) != 0 ? output.Top + top
                : output.Top + ((output.Height - h) / 2);
        }

        return ScreenRect.FromSize(x, y, w, h);
    }

    private bool Mapped(Obj layer) =>
        layer.Configured && layer.Acked && _objects.GetValueOrDefault(layer.Surface) is { Buffer: not 0 };

    private Obj? Role(Obj surface) => surface.Role != 0 ? _objects.GetValueOrDefault(surface.Role) : null;

    private Obj? Get(uint id, string type)
    {
        if (_objects.TryGetValue(id, out var item) && item.Interface == type && !item.Defunct)
        {
            return item;
        }

        Fail($"object {id} isn't a live {type}");
        return null;
    }

    private Obj? NewId(ref WaylandArgs args, string type, uint version)
    {
        var id = args.Uint();
        if (id == 0 || id >= FirstServerId || _objects.ContainsKey(id) || id > _highestId + 1)
        {
            Fail($"new {type} with id {id}, which isn't free (next new id is {_highestId + 1})");
            return null;
        }

        _highestId = Math.Max(_highestId, id);
        var item = new Obj { Id = id, Interface = type, Version = version };
        _objects[id] = item;
        return item;
    }

    private void Destroy(Obj item)
    {
        _objects.Remove(item.Id);
        Queue(Event(W.DisplayId, W.DisplayDeleteId).Uint(item.Id));
    }

    private void Fail(string message)
    {
        Errors.Add(message);
        DisplayErrors++;
    }

    private static WaylandRequest Event(uint id, ushort opcode) => new(id, opcode);

    private void Queue(WaylandRequest message)
    {
        _out.Enqueue(message.ToBytes());
        Monitor.PulseAll(_gate);
    }

    private static int Fixed(double value) => (int)Math.Round(value * 256);

    private sealed record LayerState
    {
        public int Width { get; set; }

        public int Height { get; set; }

        public uint Anchor { get; set; }

        public int ExclusiveZone { get; set; }

        public (int Top, int Right, int Bottom, int Left) Margin { get; set; }

        public uint Keyboard { get; set; }
    }

    private sealed class Obj
    {
        public uint Id { get; init; }

        public required string Interface { get; init; }

        public uint Version { get; init; }

        public int OutputIndex { get; set; }

        public int Size { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public uint Role { get; set; }

        public uint Surface { get; set; }

        public uint Buffer { get; set; }

        public uint PendingBuffer { get; set; }

        public uint LayerNumber { get; set; }

        public LayerState Pending { get; set; } = new();

        public LayerState State { get; set; } = new();

        public bool Configured { get; set; }

        public bool Acked { get; set; }

        public uint ConfigureSerial { get; set; }

        public int ConfiguredWidth { get; set; }

        public int ConfiguredHeight { get; set; }

        public bool Active { get; set; }

        public bool Defunct { get; set; }

        public uint Anchor => State.Anchor;

        public int ExclusiveZone => State.ExclusiveZone;
    }
}
