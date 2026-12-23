using System.Buffers.Binary;
using System.Collections.Concurrent;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Native;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// This PC's mouse and keyboard on a Wayland desktop. Wayland doesn't let an app watch the pointer, so Ready KVM
/// puts an invisible strip, one pixel thin, along each screen edge that leads to another PC (layer-shell, as
/// panels use). When the pointer touches one, the engine decides whether it moves on. If it does, the pointer is
/// locked in place there and hidden (pointer-constraints), its movement read as it happens (relative-pointer), and
/// the keyboard given to the strip; all of it goes to the other PC until the pointer comes back. KDE Plasma, Sway,
/// Hyprland and other wlroots desktops offer these; GNOME doesn't.
/// </summary>
internal sealed class WaylandCapture : ICaptureBackend
{
    public const string LayerShell = "zwlr_layer_shell_v1";
    public const string Constraints = "zwp_pointer_constraints_v1";
    public const string RelativePointers = "zwp_relative_pointer_manager_v1";
    public const string XdgOutputs = "zxdg_output_manager_v1";
    public const string ShortcutsInhibitor = "zwp_keyboard_shortcuts_inhibit_manager_v1";

    // Opcodes, numbered in the order the protocol files list them (requests and events separately).
    internal const ushort DisplaySync = 0, DisplayGetRegistry = 1;
    internal const ushort DisplayError = 0, DisplayDeleteId = 1;
    internal const ushort RegistryBind = 0;
    internal const ushort RegistryGlobal = 0, RegistryGlobalRemove = 1;
    internal const ushort CallbackDone = 0;
    internal const ushort CompositorCreateSurface = 0;
    internal const ushort SurfaceDestroy = 0, SurfaceAttach = 1, SurfaceDamage = 2, SurfaceCommit = 6;
    internal const ushort ShmCreatePool = 0;
    internal const ushort PoolCreateBuffer = 0, PoolDestroy = 1;
    internal const ushort BufferDestroy = 0;
    internal const ushort SeatGetPointer = 0, SeatGetKeyboard = 1;
    internal const ushort SeatCapabilities = 0;
    internal const ushort PointerSetCursor = 0, PointerRelease = 1;
    internal const ushort PointerEnter = 0, PointerLeave = 1, PointerMotion = 2, PointerButton = 3, PointerAxis = 4, PointerFrame = 5;
    internal const ushort PointerAxisDiscrete = 8, PointerAxisValue120 = 9;
    internal const ushort KeyboardRelease = 0;
    internal const ushort KeyboardKeymap = 0, KeyboardEnter = 1, KeyboardLeave = 2, KeyboardKey = 3, KeyboardModifiers = 4, KeyboardRepeatInfo = 5;
    internal const ushort OutputGeometry = 0, OutputMode = 1, OutputDone = 2, OutputScale = 3;
    internal const ushort XdgManagerGetOutput = 1;
    internal const ushort XdgOutputDestroy = 0;
    internal const ushort XdgLogicalPosition = 0, XdgLogicalSize = 1, XdgDone = 2;
    internal const ushort ShellGetLayerSurface = 0;
    internal const ushort LayerSetSize = 0, LayerSetAnchor = 1, LayerSetExclusiveZone = 2, LayerSetMargin = 3;
    internal const ushort LayerSetKeyboardInteractivity = 4, LayerAckConfigure = 6, LayerDestroy = 7;
    internal const ushort LayerConfigure = 0, LayerClosed = 1;
    internal const ushort ConstraintsLockPointer = 1;
    internal const ushort LockedDestroy = 0;
    internal const ushort LockedLocked = 0, LockedUnlocked = 1;
    internal const ushort RelativeManagerGetPointer = 1;
    internal const ushort RelativeDestroy = 0;
    internal const ushort RelativeMotion = 0;
    internal const ushort InhibitManagerInhibit = 1;
    internal const ushort InhibitorDestroy = 0;

    internal const uint OverlayLayer = 3;
    internal const uint AnchorTop = 1, AnchorBottom = 2, AnchorLeft = 4, AnchorRight = 8;
    internal const uint LockOneShot = 1;
    internal const uint DisplayId = 1;
    internal const uint FirstServerId = 0xFF000000;

    private const uint SeatPointer = 1, SeatKeyboard = 2;
    private const uint ShmArgb8888 = 0;

    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly Func<IWaylandSocket> _connect;
    private readonly Func<int, int> _createMemory;
    private readonly Action<int> _closeFd;
    private readonly CaptureCore _core;
    private readonly CaptureContext _context;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly object _startGate = new();
    private readonly object _wireGate = new();
    private readonly Dictionary<uint, WaylandObject> _objects = [];
    private readonly Stack<uint> _freeIds = new();
    private readonly Queue<int> _receivedFds = new();
    private readonly Dictionary<uint, (string Interface, uint Version)> _globals = [];
    private readonly List<Output> _outputs = [];
    private readonly List<Strip> _strips = [];
    private readonly XkbKeymap _keymap = new();
    private readonly bool[] _skipAxis = new bool[2];
    private readonly ManualResetEventSlim _stopped = new();
    private readonly byte[] _buffer = new byte[WaylandRequest.MaxSize * 4];
    private int _filled;
    private IWaylandSocket? _socket;
    private Thread? _thread;
    private volatile bool _disposed;
    private volatile string? _problem;
    private bool _enabled;
    private volatile bool _ready;
    private bool _stripsDirty;
    private uint _nextId = DisplayId + 1;
    private uint _registry, _compositor, _shm, _seat, _layerShell, _xdgManager, _constraints, _relativeManager, _inhibitManager;
    private uint _seatVersion;
    private uint _pointer, _keyboard, _relativePointer;
    private Strip? _focus;
    private double _focusX, _focusY;
    private uint _enterSerial;
    private Strip? _holding;
    private uint _lockedPointer, _inhibitor;

    public WaylandCapture(
        CaptureCore core,
        CaptureContext context,
        Func<IWaylandSocket> connect,
        Func<int, int>? createMemory = null,
        Action<int>? closeFd = null)
    {
        _core = core;
        _context = context;
        _connect = connect;
        _createMemory = createMemory ?? CreateMemory;
        _closeFd = closeFd ?? (fd => Libc.close(fd));
    }

    public string Name => "Wayland";

    public string? Problem => _problem;

    /// <summary>The edges watched now, for messages and tests.</summary>
    public IReadOnlyList<Edge> WatchedEdges
    {
        get
        {
            lock (_strips)
            {
                return _strips.Select(s => s.Edge).Distinct().Order().ToList();
            }
        }
    }

    /// <summary>The Wayland socket of the desktop this service belongs to, or null if there is none.</summary>
    public static string? FindSocket()
    {
        var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (string.IsNullOrEmpty(display))
        {
            return null;
        }

        if (!display.StartsWith('/'))
        {
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            display = Path.Combine(string.IsNullOrEmpty(runtimeDir) ? $"/run/user/{Libc.getuid()}" : runtimeDir, display);
        }

        return File.Exists(display) ? display : null;
    }

    public void Start()
    {
        lock (_startGate)
        {
            if (_thread is null && !_disposed)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "Wayland input capture" };
                _thread.Start();
            }
        }

        Post(() =>
        {
            _enabled = true;
            _stripsDirty = true;
        });
    }

    public void Stop() => Post(() =>
    {
        _enabled = false;
        if (_holding is not null || _core.Mode != CaptureMode.Free)
        {
            ReleaseNow();
        }

        _stripsDirty = true;
    });

    public void RequestHold() => Post(HoldNow);

    public void RequestRelease() => Post(ReleaseNow);

    public void MovePointer(ScreenPoint point) => _context.InjectMove(point);

    public void Refresh() => Post(() => _stripsDirty = true);

    public void Dispose()
    {
        _disposed = true;
        _stopped.Set();
        lock (_wireGate)
        {
            _socket?.Shutdown();
        }

        if (_thread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _keymap.Dispose();
    }

    // ---- the connection's thread ----------------------------------------------------------------------------

    private void Run()
    {
        while (!_disposed)
        {
            try
            {
                using var socket = _connect();
                lock (_wireGate)
                {
                    _socket = socket;
                }

                Setup();
                _problem = null;
                Log.Info("Wayland: watching the screen edges that lead to other PCs");
                Loop();
            }
            catch (NotSupportedException ex)
            {
                _problem = ex.Message;
                Log.Warn($"This PC's mouse and keyboard can't control other PCs: {ex.Message}");
                return; // the desktop won't start offering it
            }
            catch (Exception ex) when (!_disposed)
            {
                _problem = $"the connection to the desktop ended ({ex.Message})";
                Log.Warn($"Wayland input capture: {ex.Message}");
            }
            finally
            {
                Reset();
            }

            _stopped.Wait(RetryDelay);
        }
    }

    private void Setup()
    {
        _registry = Add(new Registry());
        Send([new WaylandRequest(DisplayId, DisplayGetRegistry).Uint(_registry)]);
        Roundtrip(); // the desktop lists what it offers

        uint Need(string name, uint version) => BindGlobal(name, version) ?? throw new NotSupportedException(MissingProtocol(name));
        _compositor = Need("wl_compositor", 4);
        _shm = Need("wl_shm", 1);
        _layerShell = Need(LayerShell, 3);
        _constraints = Need(Constraints, 1);
        _relativeManager = Need(RelativePointers, 1);
        _seat = BindGlobal("wl_seat", 8, out _seatVersion) ?? throw new NotSupportedException("this desktop has no mouse or keyboard to share");
        _xdgManager = BindGlobal(XdgOutputs, 3) ?? 0;
        _inhibitManager = BindGlobal(ShortcutsInhibitor, 1) ?? 0;
        foreach (var name in _globals.Where(g => g.Value.Interface == "wl_output").Select(g => g.Key).Order().ToList())
        {
            AddOutput(name);
        }

        Roundtrip(); // the seat's devices, the screens' places
        Roundtrip(); // and what was asked for as a result
        _ready = true;
        _stripsDirty = true;
    }

    private static string MissingProtocol(string name) =>
        $"this desktop doesn't offer what's needed to take the mouse at the screen's edge ({name})";

    /// <summary>True if a desktop offering <paramref name="globals"/> lets Ready KVM watch its edges this way.</summary>
    public static bool CanCapture(IReadOnlySet<string> globals) =>
        globals.Contains(LayerShell) && globals.Contains(Constraints) && globals.Contains(RelativePointers);

    /// <summary>
    /// What the desktop offers (the names of its globals), or null if it couldn't be asked in time. Used to choose
    /// between edge strips and the input capture portal (GNOME).
    /// </summary>
    public static IReadOnlySet<string>? ProbeGlobals(Func<IWaylandSocket> connect, TimeSpan timeout)
    {
        IWaylandSocket? socket = null;
        try
        {
            socket = connect();
            var connected = socket;
            var work = Task.Run(() => ReadGlobals(connected));
            return work.Wait(timeout) ? work.Result : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or AggregateException)
        {
            Log.Info($"Wayland: couldn't ask the desktop what it offers: {ex.Message}");
            return null;
        }
        finally
        {
            socket?.Dispose(); // a read still waiting ends
        }
    }

    private static HashSet<string> ReadGlobals(IWaylandSocket socket)
    {
        const uint registry = DisplayId + 1, callback = DisplayId + 2;
        socket.Send(
            [.. new WaylandRequest(DisplayId, DisplayGetRegistry).Uint(registry).ToBytes(), .. new WaylandRequest(DisplayId, DisplaySync).Uint(callback).ToBytes()],
            []);
        var names = new HashSet<string>();
        var buffer = new byte[WaylandRequest.MaxSize * 4];
        var filled = 0;
        while (true)
        {
            var fds = new List<int>();
            var count = socket.Receive(buffer.AsSpan(filled), fds);
            foreach (var fd in fds)
            {
                Libc.close(fd);
            }

            if (count <= 0)
            {
                throw new IOException("the desktop closed the connection");
            }

            filled += count;
            var offset = 0;
            while (filled - offset >= 8)
            {
                var id = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset));
                var word = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 4));
                var size = (int)(word >> 16);
                if (size < 8 || size % 4 != 0)
                {
                    throw new InvalidDataException($"bad Wayland message size {size}");
                }

                if (filled - offset < size)
                {
                    break;
                }

                var opcode = (ushort)(word & 0xFFFF);
                if (id == registry && opcode == RegistryGlobal)
                {
                    var args = new WaylandArgs(buffer.AsSpan(offset + 8, size - 8));
                    args.Uint(); // name
                    if (args.String() is { } name)
                    {
                        names.Add(name);
                    }
                }
                else if (id == callback && opcode == CallbackDone)
                {
                    return names;
                }
                else if (id == DisplayId && opcode == DisplayError)
                {
                    throw new IOException("the desktop refused the question");
                }

                offset += size;
            }

            buffer.AsSpan(offset, filled - offset).CopyTo(buffer);
            filled -= offset;
        }
    }

    private void Loop()
    {
        while (true)
        {
            RunCommands();
            if (_stripsDirty)
            {
                _stripsDirty = false;
                ApplyStrips();
            }

            ReceiveAndDispatch();
        }
    }

    private void RunCommands()
    {
        while (_commands.TryDequeue(out var command))
        {
            command();
        }
    }

    private void Reset()
    {
        var held = _holding is not null || _core.Mode != CaptureMode.Free;
        lock (_wireGate)
        {
            _socket = null;
            _objects.Clear();
            _freeIds.Clear();
            _nextId = DisplayId + 1;
            while (_receivedFds.TryDequeue(out var fd))
            {
                _closeFd(fd);
            }
        }

        lock (_strips)
        {
            _strips.Clear();
        }

        _globals.Clear();
        _outputs.Clear();
        _commands.Clear();
        _filled = 0;
        _ready = false;
        _registry = _compositor = _shm = _seat = _layerShell = _xdgManager = _constraints = _relativeManager = _inhibitManager = 0;
        _pointer = _keyboard = _relativePointer = _lockedPointer = _inhibitor = 0;
        _focus = _holding = null;
        if (held)
        {
            LostHold("the connection to the desktop ended");
        }
    }

    private void Post(Action command)
    {
        _commands.Enqueue(command);
        Wake();
    }

    /// <summary>Makes the connection's thread look at its commands: the desktop's answer to a sync wakes it.</summary>
    private void Wake()
    {
        if (Thread.CurrentThread == _thread)
        {
            return; // it looks before it waits
        }

        try
        {
            lock (_wireGate)
            {
                if (_socket is null || !_ready)
                {
                    return;
                }

                Send([new WaylandRequest(DisplayId, DisplaySync).Uint(Add(new Callback(null)))]);
            }
        }
        catch (IOException)
        {
            // The connection is ending; the thread sees that itself.
        }
    }

    private void Roundtrip()
    {
        var done = false;
        Send([new WaylandRequest(DisplayId, DisplaySync).Uint(Add(new Callback(() => done = true)))]);
        var deadline = DateTime.UtcNow + SetupTimeout;
        while (!done)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the desktop didn't answer");
            }

            ReceiveAndDispatch();
        }
    }

    private void ReceiveAndDispatch()
    {
        var fds = new List<int>();
        var socket = _socket ?? throw new IOException("not connected");
        var count = socket.Receive(_buffer.AsSpan(_filled), fds);
        lock (_wireGate)
        {
            foreach (var fd in fds)
            {
                _receivedFds.Enqueue(fd);
            }
        }

        if (count <= 0)
        {
            throw new IOException("the desktop closed the connection");
        }

        _filled += count;
        var offset = 0;
        while (_filled - offset >= 8)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset));
            var word = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset + 4));
            var size = (int)(word >> 16);
            if (size < 8 || size % 4 != 0)
            {
                throw new InvalidDataException($"bad Wayland message size {size}");
            }

            if (_filled - offset < size)
            {
                break; // the rest of it hasn't arrived yet
            }

            // Copied: handling an event can take a while (it goes to the engine), and the buffer is reused.
            var body = _buffer.AsSpan(offset + 8, size - 8).ToArray();
            offset += size;
            Dispatch(id, (ushort)(word & 0xFFFF), body);
        }

        _buffer.AsSpan(offset, _filled - offset).CopyTo(_buffer);
        _filled -= offset;
    }

    // ---- objects and requests -------------------------------------------------------------------------------

    private uint Add(WaylandObject item)
    {
        lock (_wireGate)
        {
            // libwayland only accepts a new id that is free and no higher than the next unused one.
            var id = _freeIds.Count > 0 ? _freeIds.Pop() : _nextId++;
            _objects[id] = item;
            item.Id = id;
            return id;
        }
    }

    /// <summary>Forgets an object this client destroyed; its id is reused once the desktop confirms (delete_id).</summary>
    private void Forget(uint id)
    {
        if (id == 0)
        {
            return;
        }

        lock (_wireGate)
        {
            if (_objects.ContainsKey(id))
            {
                _objects[id] = Dead.Instance;
            }
        }
    }

    private void Send(IReadOnlyList<WaylandRequest> requests)
    {
        var bytes = requests.SelectMany(r => r.ToBytes()).ToArray();
        var fds = requests.SelectMany(r => r.Fds).ToArray();
        lock (_wireGate)
        {
            (_socket ?? throw new IOException("not connected")).Send(bytes, fds);
        }
    }

    private uint? BindGlobal(string name, uint maxVersion) => BindGlobal(name, maxVersion, out _);

    private uint? BindGlobal(string name, uint maxVersion, out uint version)
    {
        version = 0;
        var found = _globals.Where(g => g.Value.Interface == name).OrderBy(g => g.Key).Select(g => (KeyValuePair<uint, (string, uint)>?)g).FirstOrDefault();
        if (found is not { } global)
        {
            return null;
        }

        version = Math.Min(global.Value.Item2, maxVersion);
        var id = Add(new Plain(name));
        Send([Bind(global.Key, name, version, id)]);
        return id;
    }

    private WaylandRequest Bind(uint name, string type, uint version, uint id) =>
        // An untyped new_id: the interface's name, the version wanted, then the id.
        new WaylandRequest(_registry, RegistryBind).Uint(name).String(type).Uint(version).Uint(id);

    private void AddOutput(uint name)
    {
        var version = Math.Min(_globals[name].Version, 3);
        var output = new Output(name);
        var id = Add(output);
        var requests = new List<WaylandRequest> { Bind(name, "wl_output", version, id) };
        if (_xdgManager != 0)
        {
            output.Xdg = Add(new XdgOutput(output));
            requests.Add(new WaylandRequest(_xdgManager, XdgManagerGetOutput).Uint(output.Xdg).Uint(id));
        }

        Send(requests);
        _outputs.Add(output);
    }

    // ---- events ---------------------------------------------------------------------------------------------

    private void Dispatch(uint id, ushort opcode, byte[] bytes)
    {
        var args = new WaylandArgs(bytes);
        if (id == DisplayId)
        {
            if (opcode == DisplayError)
            {
                var objectId = args.Uint();
                var code = args.Uint();
                var message = args.String();
                throw new IOException($"the desktop reported error {code} on object {objectId}: {message}");
            }

            if (opcode == DisplayDeleteId)
            {
                var deleted = args.Uint();
                Action? done = null;
                lock (_wireGate)
                {
                    if (_objects.Remove(deleted, out var item) && item is Callback callback)
                    {
                        done = callback.TakeDone();
                    }

                    if (deleted < FirstServerId)
                    {
                        _freeIds.Push(deleted);
                    }
                }

                done?.Invoke();
            }

            return;
        }

        WaylandObject? target;
        lock (_wireGate)
        {
            target = _objects.GetValueOrDefault(id);
        }

        switch (target)
        {
            case Callback callback when opcode == CallbackDone:
                callback.TakeDone()?.Invoke();
                break;

            case Registry:
                OnRegistry(opcode, ref args);
                break;

            case Plain { Interface: "wl_seat" } when opcode == SeatCapabilities:
                OnSeatCapabilities(args.Uint());
                break;

            case Output output:
                OnOutput(output, opcode, ref args);
                break;

            case XdgOutput xdg:
                OnXdgOutput(xdg.Output, opcode, ref args);
                break;

            case LayerSurface layer:
                OnLayerSurface(layer.Strip, opcode, ref args);
                break;

            case Plain { Interface: "wl_pointer" }:
                OnPointer(opcode, ref args);
                break;

            case Plain { Interface: "zwp_relative_pointer_v1" } when opcode == RelativeMotion:
            {
                args.Uint(); // time, high
                args.Uint(); // time, low
                OnRelativeMotion(args.Fixed(), args.Fixed());
                break;
            }

            case Plain { Interface: "wl_keyboard" }:
                OnKeyboard(opcode, ref args);
                break;

            case Plain { Interface: "zwp_locked_pointer_v1" } when opcode == LockedUnlocked && id == _lockedPointer:
                LostHold("the desktop let go of the pointer");
                break;

            // Everything else (the shm formats, surfaces entering screens, buffers released, the lock taking
            // hold) needs nothing.
        }
    }

    private void OnRegistry(ushort opcode, ref WaylandArgs args)
    {
        if (opcode == RegistryGlobal)
        {
            var name = args.Uint();
            var type = args.String();
            var version = args.Uint();
            if (type is null)
            {
                return;
            }

            _globals[name] = (type, version);
            if (_ready && type == "wl_output")
            {
                AddOutput(name);
            }
        }
        else if (opcode == RegistryGlobalRemove)
        {
            var name = args.Uint();
            _globals.Remove(name);
            if (_outputs.FirstOrDefault(o => o.Name == name) is { } gone)
            {
                _outputs.Remove(gone);
                foreach (var strip in StripsSnapshot().Where(s => s.Output == gone && s != _holding))
                {
                    DestroyStrip(strip);
                }

                if (gone.Xdg != 0)
                {
                    Send([new WaylandRequest(gone.Xdg, XdgOutputDestroy)]);
                    Forget(gone.Xdg);
                }

                Forget(gone.Id);
                _stripsDirty = true;
            }
        }
    }

    private void OnSeatCapabilities(uint capabilities)
    {
        var requests = new List<WaylandRequest>();
        if ((capabilities & SeatPointer) != 0 && _pointer == 0)
        {
            _pointer = Add(new Plain("wl_pointer"));
            _relativePointer = Add(new Plain("zwp_relative_pointer_v1"));
            requests.Add(new WaylandRequest(_seat, SeatGetPointer).Uint(_pointer));
            requests.Add(new WaylandRequest(_relativeManager, RelativeManagerGetPointer).Uint(_relativePointer).Uint(_pointer));
        }
        else if ((capabilities & SeatPointer) == 0 && _pointer != 0)
        {
            requests.Add(new WaylandRequest(_relativePointer, RelativeDestroy));
            if (_seatVersion >= 3)
            {
                requests.Add(new WaylandRequest(_pointer, PointerRelease));
            }

            Forget(_relativePointer);
            Forget(_pointer);
            _pointer = _relativePointer = 0;
            _focus = null;
        }

        if ((capabilities & SeatKeyboard) != 0 && _keyboard == 0)
        {
            _keyboard = Add(new Plain("wl_keyboard"));
            requests.Add(new WaylandRequest(_seat, SeatGetKeyboard).Uint(_keyboard));
        }
        else if ((capabilities & SeatKeyboard) == 0 && _keyboard != 0)
        {
            if (_seatVersion >= 3)
            {
                requests.Add(new WaylandRequest(_keyboard, KeyboardRelease));
            }

            Forget(_keyboard);
            _keyboard = 0;
        }

        if (requests.Count > 0)
        {
            Send(requests);
        }
    }

    private void OnOutput(Output output, ushort opcode, ref WaylandArgs args)
    {
        switch (opcode)
        {
            case OutputGeometry:
                output.X = args.Int();
                output.Y = args.Int();
                break;

            case OutputMode:
                if ((args.Uint() & 1) != 0) // the mode in use
                {
                    output.ModeWidth = args.Int();
                    output.ModeHeight = args.Int();
                }

                break;

            case OutputScale:
                output.Scale = Math.Max(1, args.Int());
                break;

            case OutputDone:
                _stripsDirty = true;
                break;
        }
    }

    private void OnXdgOutput(Output output, ushort opcode, ref WaylandArgs args)
    {
        switch (opcode)
        {
            case XdgLogicalPosition:
                output.LogicalX = args.Int();
                output.LogicalY = args.Int();
                break;

            case XdgLogicalSize:
                output.LogicalWidth = args.Int();
                output.LogicalHeight = args.Int();
                break;

            case XdgDone:
                _stripsDirty = true;
                break;
        }
    }

    private void OnLayerSurface(Strip strip, ushort opcode, ref WaylandArgs args)
    {
        if (opcode == LayerConfigure)
        {
            var serial = args.Uint();
            var width = Math.Max(1, (int)args.Uint());
            var height = Math.Max(1, (int)args.Uint());
            var requests = new List<WaylandRequest> { new WaylandRequest(strip.Layer, LayerAckConfigure).Uint(serial) };
            uint oldBuffer = 0;
            if (width != strip.Width || height != strip.Height || strip.Buffer == 0)
            {
                oldBuffer = strip.Buffer;
                strip.Width = width;
                strip.Height = height;
                strip.Buffer = CreateBuffer(width, height);
                requests.Add(new WaylandRequest(strip.Surface, SurfaceAttach).Uint(strip.Buffer).Int(0).Int(0));
                requests.Add(new WaylandRequest(strip.Surface, SurfaceDamage).Int(0).Int(0).Int(width).Int(height));
            }

            requests.Add(new WaylandRequest(strip.Surface, SurfaceCommit));
            if (oldBuffer != 0)
            {
                requests.Add(new WaylandRequest(oldBuffer, BufferDestroy));
            }

            Send(requests);
            Forget(oldBuffer);
        }
        else if (opcode == LayerClosed)
        {
            // The desktop removed it (its screen went away): make it again if it's still wanted.
            if (strip == _holding)
            {
                LostHold("the edge's screen went away");
            }

            DestroyStrip(strip);
            _stripsDirty = true;
        }
    }

    private void OnPointer(ushort opcode, ref WaylandArgs args)
    {
        switch (opcode)
        {
            case PointerEnter:
            {
                _enterSerial = args.Uint();
                var surface = args.Uint();
                _focusX = args.Fixed();
                _focusY = args.Fixed();
                _focus = StripsSnapshot().FirstOrDefault(s => s.Surface == surface);
                if (_focus is not null && _holding is null)
                {
                    Push();
                }

                break;
            }

            case PointerLeave:
            {
                args.Uint(); // serial
                var surface = args.Uint();
                if (_holding is not null && _holding.Surface == surface)
                {
                    LostHold("the pointer left the edge");
                }

                _focus = null;
                break;
            }

            case PointerMotion:
                args.Uint(); // time
                _focusX = args.Fixed();
                _focusY = args.Fixed();
                break;

            case PointerButton when _holding is not null:
            {
                args.Uint(); // serial
                args.Uint(); // time
                var button = args.Uint();
                var pressed = args.Uint() == 1;
                if (ToButton(button) is { } mouseButton)
                {
                    _core.Button(mouseButton, pressed);
                }

                break;
            }

            case PointerAxis when _holding is not null:
            {
                args.Uint(); // time
                var axis = args.Uint();
                var value = args.Fixed();
                if (axis > 1)
                {
                    break;
                }

                if (_skipAxis[axis])
                {
                    _skipAxis[axis] = false; // already sent in notches
                    break;
                }

                // Touchpads scroll smoothly, in pixels: about 15 make a wheel notch.
                Wheel(axis, (int)Math.Round(value * 8));
                break;
            }

            case PointerAxisDiscrete or PointerAxisValue120 when _holding is not null:
            {
                var axis = args.Uint();
                var amount = args.Int();
                if (axis > 1)
                {
                    break;
                }

                _skipAxis[axis] = true;
                Wheel(axis, opcode == PointerAxisDiscrete ? amount * 120 : amount);
                break;
            }

            case PointerFrame:
                _skipAxis[0] = _skipAxis[1] = false;
                break;
        }
    }

    private void Wheel(uint axis, int amount)
    {
        // Wayland counts down and right as positive; Windows counts up and right.
        _core.Wheel(axis == 0 ? -amount : amount, horizontal: axis == 1);
    }

    private void OnRelativeMotion(double dx, double dy)
    {
        if (_holding is not null)
        {
            _core.RelativeMove(dx, dy);
            return;
        }

        if (_focus is not { } strip)
        {
            return;
        }

        // Pushing against the edge: the pointer can't go further, but the mouse still moves.
        var (ox, oy) = CaptureCore.Outward(strip.Edge);
        if ((ox * dx) + (oy * dy) > 0)
        {
            Push();
        }
    }

    private void OnKeyboard(ushort opcode, ref WaylandArgs args)
    {
        switch (opcode)
        {
            case KeyboardKeymap:
            {
                var format = args.Uint();
                var size = args.Uint();
                int fd;
                lock (_wireGate)
                {
                    fd = _receivedFds.TryDequeue(out var received) ? received : -1;
                }

                if (fd >= 0)
                {
                    _keymap.Load(format, fd, size);
                }

                break;
            }

            case KeyboardLeave:
                _core.StopRepeat();
                break;

            case KeyboardKey when _holding is not null:
            {
                args.Uint(); // serial
                args.Uint(); // time
                var key = args.Uint();
                var state = args.Uint();
                if (key <= ushort.MaxValue && state is 0 or 1)
                {
                    _core.Key((ushort)key, state == 1, _keymap.Keysym((ushort)key));
                }

                break;
            }

            case KeyboardModifiers:
                args.Uint(); // serial
                args.Uint(); // held
                args.Uint(); // latched
                args.Uint(); // locked
                _keymap.Layout = args.Uint();
                break;

            case KeyboardRepeatInfo:
            {
                var rate = args.Int();
                var delay = args.Int();
                _core.RepeatDelay = rate > 0 ? TimeSpan.FromMilliseconds(Math.Clamp(delay, 50, 5000)) : Timeout.InfiniteTimeSpan;
                _core.RepeatInterval = TimeSpan.FromMilliseconds(rate > 0 ? Math.Clamp(1000 / rate, 5, 1000) : 1000);
                break;
            }
        }
    }

    // ---- taking and giving back the mouse and keyboard ------------------------------------------------------

    /// <summary>The pointer is on a strip: tell the engine where, exactly on the edge.</summary>
    private void Push()
    {
        if (_focus is not { } strip || strip.Output.Logical is not { } output)
        {
            return;
        }

        var along = strip.Edge is Edge.Top or Edge.Bottom ? _focusX : _focusY;
        var outputs = _outputs.Select(o => o.Logical).OfType<ScreenRect>().ToList();
        var point = EdgeStrips.ToScreen(outputs, output, strip.Edge, along, strip.Margin, _context.Monitors());
        _core.EdgePush(point, strip.Edge);
    }

    private void HoldNow()
    {
        if (_holding is not null)
        {
            return;
        }

        if (_core.Mode != CaptureMode.Held)
        {
            return; // it came back already
        }

        if (_focus is not { } strip || _pointer == 0)
        {
            LostHold("the pointer isn't at a watched edge");
            return;
        }

        _holding = strip;
        _lockedPointer = Add(new Plain("zwp_locked_pointer_v1"));
        var requests = new List<WaylandRequest>
        {
            new WaylandRequest(_constraints, ConstraintsLockPointer).Uint(_lockedPointer).Uint(strip.Surface).Uint(_pointer).Uint(0).Uint(LockOneShot),
            new WaylandRequest(_pointer, PointerSetCursor).Uint(_enterSerial).Uint(0).Int(0).Int(0), // hidden
            new WaylandRequest(strip.Layer, LayerSetKeyboardInteractivity).Uint(1), // the keyboard comes here
            new WaylandRequest(strip.Surface, SurfaceCommit),
        };
        if (_inhibitManager != 0)
        {
            // The desktop's own shortcuts (Alt+Tab, the Windows key) go to the other PC too, where it allows that.
            _inhibitor = Add(new Plain("zwp_keyboard_shortcuts_inhibitor_v1"));
            requests.Add(new WaylandRequest(_inhibitManager, InhibitManagerInhibit).Uint(_inhibitor).Uint(strip.Surface).Uint(_seat));
        }

        Send(requests);
    }

    private void ReleaseNow()
    {
        if (_holding is null)
        {
            FinishRelease();
            return;
        }

        LetGo();

        // Put the pointer back once the desktop has let go of it (before that, it would stay locked).
        Send([new WaylandRequest(DisplayId, DisplaySync).Uint(Add(new Callback(FinishRelease)))]);
    }

    private void FinishRelease()
    {
        if (_core.FinishRelease() is { } target)
        {
            _context.InjectMove(target);
        }
    }

    /// <summary>Gives the pointer and keyboard back to the desktop.</summary>
    private void LetGo()
    {
        if (_holding is not { } strip)
        {
            return;
        }

        _holding = null;
        var requests = new List<WaylandRequest>();
        if (_lockedPointer != 0)
        {
            requests.Add(new WaylandRequest(_lockedPointer, LockedDestroy));
        }

        if (_inhibitor != 0)
        {
            requests.Add(new WaylandRequest(_inhibitor, InhibitorDestroy));
        }

        if (strip.Layer != 0)
        {
            requests.Add(new WaylandRequest(strip.Layer, LayerSetKeyboardInteractivity).Uint(0));
            requests.Add(new WaylandRequest(strip.Surface, SurfaceCommit));
        }

        Forget(_lockedPointer);
        Forget(_inhibitor);
        _lockedPointer = _inhibitor = 0;
        _core.StopRepeat();
        if (requests.Count > 0 && _socket is not null)
        {
            try
            {
                Send(requests);
            }
            catch (IOException)
            {
                // The connection ended; the desktop let go itself.
            }
        }
    }

    /// <summary>The mouse and keyboard couldn't be taken, or the desktop took them back: the pointer is here after all.</summary>
    private void LostHold(string reason)
    {
        LetGo();
        if (_core.Mode == CaptureMode.Free)
        {
            return;
        }

        _core.HoldFailed();
        Log.Warn($"Wayland: the pointer stays on this PC: {reason}");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                _context.HoldLost();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bringing the pointer back failed: {ex.Message}");
            }
        });
    }

    // ---- the strips -----------------------------------------------------------------------------------------

    private List<Strip> StripsSnapshot()
    {
        lock (_strips)
        {
            return [.. _strips];
        }
    }

    /// <summary>Puts strips on the edges that lead to other PCs now, and removes the others.</summary>
    private void ApplyStrips()
    {
        if (!_ready)
        {
            return;
        }

        var edges = _enabled ? _context.LinkedEdges() : [];
        var blockCorners = _context.BlockCorners();
        var corner = _context.CornerPixels();
        var placed = _outputs.Where(o => o.Logical is not null).ToList();
        var outputs = placed.Select(o => o.Logical!.Value).ToList();
        var wanted = new List<(Output Output, Edge Edge, int Margin)>();
        foreach (var output in placed)
        {
            var rect = output.Logical!.Value;
            foreach (var edge in edges.Distinct())
            {
                if (EdgeStrips.IsOuter(outputs, rect, edge))
                {
                    var length = edge is Edge.Top or Edge.Bottom ? rect.Width : rect.Height;
                    wanted.Add((output, edge, EdgeStrips.Margin(length, blockCorners, corner)));
                }
            }
        }

        foreach (var strip in StripsSnapshot())
        {
            if (strip != _holding && !wanted.Contains((strip.Output, strip.Edge, strip.Margin)))
            {
                DestroyStrip(strip);
            }
        }

        var existing = StripsSnapshot();
        foreach (var (output, edge, margin) in wanted)
        {
            if (!existing.Any(s => s.Output == output && s.Edge == edge))
            {
                CreateStrip(output, edge, margin);
            }
        }
    }

    private void CreateStrip(Output output, Edge edge, int margin)
    {
        var strip = new Strip(output, edge, margin);
        strip.Surface = Add(new Plain("wl_surface"));
        strip.Layer = Add(new LayerSurface(strip));
        var horizontal = edge is Edge.Top or Edge.Bottom;
        var anchor = edge switch
        {
            Edge.Top => AnchorTop | AnchorLeft | AnchorRight,
            Edge.Bottom => AnchorBottom | AnchorLeft | AnchorRight,
            Edge.Left => AnchorLeft | AnchorTop | AnchorBottom,
            _ => AnchorRight | AnchorTop | AnchorBottom,
        };
        Send(
        [
            new WaylandRequest(_compositor, CompositorCreateSurface).Uint(strip.Surface),
            new WaylandRequest(_layerShell, ShellGetLayerSurface).Uint(strip.Layer).Uint(strip.Surface).Uint(output.Id).Uint(OverlayLayer).String("readykvm"),
            new WaylandRequest(strip.Layer, LayerSetSize).Uint(horizontal ? 0u : 1u).Uint(horizontal ? 1u : 0u), // the whole edge, 1 thin
            new WaylandRequest(strip.Layer, LayerSetAnchor).Uint(anchor),
            new WaylandRequest(strip.Layer, LayerSetExclusiveZone).Int(-1), // right at the edge, over panels
            new WaylandRequest(strip.Layer, LayerSetMargin).Int(horizontal ? 0 : margin).Int(horizontal ? margin : 0).Int(horizontal ? 0 : margin).Int(horizontal ? margin : 0),
            new WaylandRequest(strip.Layer, LayerSetKeyboardInteractivity).Uint(0),
            new WaylandRequest(strip.Surface, SurfaceCommit),
        ]);
        lock (_strips)
        {
            _strips.Add(strip);
        }
    }

    private void DestroyStrip(Strip strip)
    {
        lock (_strips)
        {
            _strips.Remove(strip);
        }

        if (_focus == strip)
        {
            _focus = null;
        }

        var requests = new List<WaylandRequest> { new WaylandRequest(strip.Layer, LayerDestroy), new WaylandRequest(strip.Surface, SurfaceDestroy) };
        if (strip.Buffer != 0)
        {
            requests.Add(new WaylandRequest(strip.Buffer, BufferDestroy));
        }

        Send(requests);
        Forget(strip.Layer);
        Forget(strip.Surface);
        Forget(strip.Buffer);
        strip.Layer = strip.Surface = strip.Buffer = 0;
    }

    /// <summary>A see-through picture for a strip, in memory shared with the desktop.</summary>
    private uint CreateBuffer(int width, int height)
    {
        var size = width * height * 4;
        var fd = _createMemory(size);
        try
        {
            var pool = Add(new Plain("wl_shm_pool"));
            var buffer = Add(new Plain("wl_buffer"));
            Send(
            [
                new WaylandRequest(_shm, ShmCreatePool).Uint(pool).Fd(fd).Int(size),
                new WaylandRequest(pool, PoolCreateBuffer).Uint(buffer).Int(0).Int(width).Int(height).Int(width * 4).Uint(ShmArgb8888),
                new WaylandRequest(pool, PoolDestroy), // the buffer keeps the memory
            ]);
            Forget(pool);
            return buffer;
        }
        finally
        {
            _closeFd(fd); // the desktop has its own copy now
        }
    }

    private static int CreateMemory(int size)
    {
        var fd = Libc.memfd_create("readykvm-edge", Libc.MFD_CLOEXEC);
        if (fd < 0)
        {
            throw Libc.Error("making shared memory");
        }

        if (Libc.ftruncate(fd, size) != 0)
        {
            var error = Libc.Error("sizing shared memory");
            Libc.close(fd);
            throw error;
        }

        return fd; // zero-filled: see-through
    }

    internal static MouseButton? ToButton(uint code) => code switch
    {
        0x110 => MouseButton.Left,    // BTN_LEFT
        0x111 => MouseButton.Right,   // BTN_RIGHT
        0x112 => MouseButton.Middle,  // BTN_MIDDLE
        0x113 or 0x116 => MouseButton.X1, // BTN_SIDE, BTN_BACK
        0x114 or 0x115 => MouseButton.X2, // BTN_EXTRA, BTN_FORWARD
        _ => null,
    };

    private abstract class WaylandObject
    {
        public uint Id { get; set; }
    }

    /// <summary>An object destroyed by this client, until the desktop confirms; its events are ignored.</summary>
    private sealed class Dead : WaylandObject
    {
        public static readonly Dead Instance = new();
    }

    private sealed class Registry : WaylandObject;

    /// <summary>An object told apart by its interface only.</summary>
    private sealed class Plain(string type) : WaylandObject
    {
        public string Interface { get; } = type;
    }

    private sealed class Callback(Action? done) : WaylandObject
    {
        private Action? _done = done;

        /// <summary>What to do once (done and delete_id both end a callback).</summary>
        public Action? TakeDone() => Interlocked.Exchange(ref _done, null);
    }

    /// <summary>A screen, and where the desktop places it.</summary>
    private sealed class Output(uint name) : WaylandObject
    {
        public uint Name { get; } = name;

        public uint Xdg { get; set; }

        public int X { get; set; }

        public int Y { get; set; }

        public int ModeWidth { get; set; }

        public int ModeHeight { get; set; }

        public int Scale { get; set; } = 1;

        public int? LogicalX { get; set; }

        public int? LogicalY { get; set; }

        public int LogicalWidth { get; set; }

        public int LogicalHeight { get; set; }

        /// <summary>Its place in the desktop's coordinates, once known.</summary>
        public ScreenRect? Logical =>
            LogicalX is { } x && LogicalY is { } y && LogicalWidth > 0 && LogicalHeight > 0
                ? ScreenRect.FromSize(x, y, LogicalWidth, LogicalHeight)
                : ModeWidth > 0 && ModeHeight > 0 ? ScreenRect.FromSize(X, Y, ModeWidth / Scale, ModeHeight / Scale) : null;
    }

    private sealed class XdgOutput(Output output) : WaylandObject
    {
        public Output Output { get; } = output;
    }

    private sealed class LayerSurface(Strip strip) : WaylandObject
    {
        public Strip Strip { get; } = strip;
    }

    /// <summary>One edge of one screen being watched.</summary>
    private sealed class Strip(Output output, Edge edge, int margin)
    {
        public Output Output { get; } = output;

        public Edge Edge { get; } = edge;

        public int Margin { get; } = margin;

        public uint Surface { get; set; }

        public uint Layer { get; set; }

        public uint Buffer { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }
    }
}
