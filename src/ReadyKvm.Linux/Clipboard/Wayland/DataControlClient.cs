using System.Buffers.Binary;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Linux.Clipboard;

/// <summary>
/// Reads and sets the desktop's clipboard over Wayland's data-control protocol (ext-data-control-v1, or the
/// older zwlr-data-control-unstable-v1, which has the same messages), as clipboard managers and wl-clipboard do.
/// It works from a background service, needs no other program, and handles every format: text, pictures and
/// copied files. KDE Plasma, Sway, Hyprland and other wlroots desktops offer it; GNOME doesn't.
/// </summary>
internal sealed class DataControlClient : IDisposable
{
    public const string ExtManager = "ext_data_control_manager_v1";
    public const string WlrManager = "zwlr_data_control_manager_v1";

    // Opcodes, numbered in the order the protocol files list them (requests and events separately).
    internal const ushort DisplaySync = 0, DisplayGetRegistry = 1;            // wl_display requests
    internal const ushort DisplayError = 0, DisplayDeleteId = 1;              // wl_display events
    internal const ushort RegistryBind = 0;                                    // wl_registry request
    internal const ushort RegistryGlobal = 0, RegistryGlobalRemove = 1;       // wl_registry events
    internal const ushort CallbackDone = 0;                                    // wl_callback event
    internal const ushort ManagerCreateDataSource = 0, ManagerGetDataDevice = 1;
    internal const ushort DeviceSetSelection = 0;
    internal const ushort DeviceDataOffer = 0, DeviceSelection = 1, DeviceFinished = 2, DevicePrimarySelection = 3;
    internal const ushort SourceOffer = 0, SourceDestroy = 1;                 // data source requests
    internal const ushort SourceSend = 0, SourceCancelled = 1;                // data source events
    internal const ushort OfferReceive = 0, OfferDestroy = 1;                 // data offer requests
    internal const ushort OfferOffer = 0;                                      // data offer event

    internal const uint DisplayId = 1;

    /// <summary>Ids from here up are made by the desktop (data offers); lower ones by this client.</summary>
    internal const uint FirstServerId = 0xFF000000;

    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly IWaylandSocket _socket;
    private readonly IPipes _pipes;
    private readonly object _gate = new();
    private readonly object _sendGate = new();
    private readonly Dictionary<uint, WaylandObject> _objects = [];
    private readonly Stack<uint> _freeIds = new();
    private readonly Queue<int> _receivedFds = new();
    private readonly Dictionary<uint, (string Interface, uint Version)> _globals = [];
    private readonly Thread _thread;
    private uint _nextId = DisplayId + 1;
    private uint _manager;
    private uint _device;
    private uint _selection;
    private bool _ready;
    private volatile bool _closed;
    private string? _problem;

    private DataControlClient(IWaylandSocket socket, IPipes pipes)
    {
        _socket = socket;
        _pipes = pipes;
        _thread = new Thread(Run) { IsBackground = true, Name = "Wayland clipboard" };
    }

    /// <summary>Something new was copied (on this PC, or put on the clipboard by Ready KVM).</summary>
    public event Action? SelectionChanged;

    /// <summary>"ext-data-control" or "wlr-data-control".</summary>
    public string Protocol { get; private set; } = string.Empty;

    public bool IsAlive => !_closed;

    /// <summary>Why the connection ended, or null while it works.</summary>
    public string? Problem
    {
        get
        {
            lock (_gate)
            {
                return _closed ? _problem ?? "the connection to the desktop closed" : null;
            }
        }
    }

    /// <summary>Connects to the desktop's Wayland socket. Throws (saying why) if its clipboard can't be used this way.</summary>
    public static DataControlClient Connect(string socketPath, TimeSpan timeout) =>
        Connect(UnixWaylandSocket.Connect(socketPath), UnixPipes.Instance, timeout);

    internal static DataControlClient Connect(IWaylandSocket socket, IPipes pipes, TimeSpan timeout)
    {
        var client = new DataControlClient(socket, pipes);
        try
        {
            client.Setup(timeout);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>The formats (MIME types) of what is copied now; empty when nothing is.</summary>
    public IReadOnlyList<string> SelectionTypes()
    {
        lock (_gate)
        {
            return !_closed && _objects.GetValueOrDefault(_selection) is Offer offer ? offer.Types.ToArray() : [];
        }
    }

    /// <summary>
    /// What is copied now, in one format: null if nothing is, it isn't offered in that format, or it's over
    /// <paramref name="maxBytes"/>.
    /// </summary>
    public async Task<byte[]?> ReceiveAsync(string type, int maxBytes, TimeSpan timeout)
    {
        var (read, write) = _pipes.Create();
        try
        {
            lock (_gate)
            {
                if (_closed || _objects.GetValueOrDefault(_selection) is not Offer offer || !offer.Types.Contains(type))
                {
                    return null;
                }

                // The app it was copied in writes it into the pipe.
                Send([new WaylandRequest(_selection, OfferReceive).String(type).Fd(write)]);
            }

            _pipes.Close(write);
            write = -1;
            return await Task.Run(() => _pipes.ReadAll(read, maxBytes, timeout)).ConfigureAwait(false);
        }
        finally
        {
            if (write >= 0)
            {
                _pipes.Close(write);
            }

            _pipes.Close(read);
        }
    }

    /// <summary>Puts something on the clipboard, in each of the given formats. Apps pasting it get it from this client.</summary>
    public void SetSelection(IReadOnlyList<(string Type, byte[] Data)> formats)
    {
        var data = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (type, bytes) in formats)
        {
            data.TryAdd(type, bytes);
        }

        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException(Problem);
            }

            var source = Add(new Source(data));
            var requests = new List<WaylandRequest> { new WaylandRequest(_manager, ManagerCreateDataSource).Uint(source) };
            requests.AddRange(data.Keys.Select(type => new WaylandRequest(source, SourceOffer).String(type)));
            requests.Add(new WaylandRequest(_device, DeviceSetSelection).Uint(source));
            Send(requests);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _problem ??= "closed";
            _closed = true;
        }

        _socket.Shutdown();
        if (_thread.IsAlive && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        _socket.Dispose();
        lock (_gate)
        {
            while (_receivedFds.TryDequeue(out var fd))
            {
                _pipes.Close(fd);
            }

            FailWaiters();
        }
    }

    private void Setup(TimeSpan timeout)
    {
        uint registry;
        lock (_gate)
        {
            registry = Add(new Registry());
            Send([new WaylandRequest(DisplayId, DisplayGetRegistry).Uint(registry)]);
        }

        _thread.Start();
        Roundtrip(timeout); // the desktop lists what it offers

        lock (_gate)
        {
            var manager = FindGlobal(ExtManager) ?? FindGlobal(WlrManager)
                ?? throw new NotSupportedException("this desktop doesn't let background apps use its clipboard (no data-control protocol)");
            var seat = FindGlobal("wl_seat") ?? throw new NotSupportedException("this desktop has no keyboard seat");
            Protocol = manager.Interface == ExtManager ? "ext-data-control" : "wlr-data-control";

            var seatId = Add(new Seat());
            _manager = Add(new Manager());
            _device = Add(new Device());
            Send(
            [
                Bind(registry, seat, seatId),
                Bind(registry, manager, _manager),
                new WaylandRequest(_manager, ManagerGetDataDevice).Uint(_device).Uint(seatId),
            ]);
        }

        Roundtrip(timeout); // the desktop says what is copied now
        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException(Problem);
            }

            _ready = true;
        }
    }

    private static WaylandRequest Bind(uint registry, (uint Name, string Interface) global, uint id) =>
        // An untyped new_id: the interface's name, the version wanted, then the id.
        new WaylandRequest(registry, RegistryBind).Uint(global.Name).String(global.Interface).Uint(1).Uint(id);

    private (uint Name, string Interface)? FindGlobal(string name) =>
        _globals.Where(g => g.Value.Interface == name).OrderBy(g => g.Key).Select(g => ((uint, string)?)(g.Key, g.Value.Interface)).FirstOrDefault();

    /// <summary>Waits until the desktop has handled everything sent so far.</summary>
    private void Roundtrip(TimeSpan timeout)
    {
        Callback callback;
        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException(Problem);
            }

            callback = new Callback();
            Send([new WaylandRequest(DisplayId, DisplaySync).Uint(Add(callback))]);
        }

        try
        {
            callback.Done.Task.WaitAsync(timeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("the desktop didn't answer");
        }
    }

    private uint Add(WaylandObject item)
    {
        // libwayland only accepts a new id that is free and no higher than the next unused one.
        var id = _freeIds.Count > 0 ? _freeIds.Pop() : _nextId++;
        _objects[id] = item;
        return id;
    }

    private void Send(IReadOnlyList<WaylandRequest> requests)
    {
        var bytes = requests.SelectMany(r => r.ToBytes()).ToArray();
        var fds = requests.SelectMany(r => r.Fds).ToArray();
        lock (_sendGate)
        {
            _socket.Send(bytes, fds);
        }
    }

    private void Run()
    {
        var buffer = new byte[WaylandRequest.MaxSize * 4];
        var filled = 0;
        var fds = new List<int>();
        try
        {
            while (true)
            {
                fds.Clear();
                var count = _socket.Receive(buffer.AsSpan(filled), fds);
                var changed = false;
                lock (_gate)
                {
                    foreach (var fd in fds)
                    {
                        _receivedFds.Enqueue(fd);
                    }

                    if (count <= 0)
                    {
                        Fail("the desktop closed the connection");
                        return;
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
                            break; // the rest of it hasn't arrived yet
                        }

                        changed |= Dispatch(id, (ushort)(word & 0xFFFF), buffer.AsSpan(offset + 8, size - 8));
                        offset += size;
                    }

                    buffer.AsSpan(offset, filled - offset).CopyTo(buffer);
                    filled -= offset;
                }

                if (changed)
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            SelectionChanged?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"Clipboard: handling a copy failed: {ex.Message}");
                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                Fail(ex.Message);
            }
        }
    }

    /// <summary>Handles one event. True when what is copied changed.</summary>
    private bool Dispatch(uint id, ushort opcode, ReadOnlySpan<byte> body)
    {
        var args = new WaylandArgs(body);
        if (id == DisplayId)
        {
            if (opcode == DisplayError)
            {
                var objectId = args.Uint();
                var code = args.Uint();
                var message = args.String();
                Fail($"the desktop reported error {code} on object {objectId}: {message}");
            }
            else if (opcode == DisplayDeleteId)
            {
                var deleted = args.Uint();
                if (_objects.Remove(deleted, out var item) && item is Callback callback)
                {
                    callback.Done.TrySetResult();
                }

                if (deleted < FirstServerId)
                {
                    _freeIds.Push(deleted);
                }
            }

            return false;
        }

        switch (_objects.GetValueOrDefault(id), opcode)
        {
            case (Callback callback, CallbackDone):
                callback.Done.TrySetResult();
                break;

            case (Registry, RegistryGlobal):
            {
                var name = args.Uint();
                var type = args.String();
                var version = args.Uint();
                if (type is not null)
                {
                    _globals[name] = (type, version);
                }

                break;
            }

            case (Registry, RegistryGlobalRemove):
                _globals.Remove(args.Uint());
                break;

            case (Device, DeviceDataOffer):
                _objects[args.Uint()] = new Offer();
                break;

            case (Offer offer, OfferOffer):
                if (args.String() is { } offered)
                {
                    offer.Types.Add(offered);
                }

                break;

            case (Device, DeviceSelection):
            {
                var previous = _selection;
                _selection = args.Uint();
                if (previous != 0 && previous != _selection)
                {
                    DestroyOffer(previous);
                }

                return _ready;
            }

            case (Device, DevicePrimarySelection):
            {
                // Text selected with the mouse: not shared.
                var primary = args.Uint();
                if (primary != 0 && primary != _selection)
                {
                    DestroyOffer(primary);
                }

                break;
            }

            case (Device, DeviceFinished):
                Fail("the desktop's clipboard went away");
                break;

            case (Source source, SourceSend):
            {
                var type = args.String();
                var fd = _receivedFds.TryDequeue(out var received) ? received : -1;
                if (fd >= 0)
                {
                    Serve(source, type, fd);
                }

                break;
            }

            case (Source source, SourceCancelled):
                // Something else was copied since: forget this one.
                if (source.Data is not null)
                {
                    source.Data = null;
                    Send([new WaylandRequest(id, SourceDestroy)]);
                }

                break;

            // Events Ready KVM doesn't need (the seat's), and events for offers already let go.
        }

        return false;
    }

    /// <summary>Hands what Ready KVM put on the clipboard to an app pasting it.</summary>
    private void Serve(Source source, string? type, int fd)
    {
        if (type is null || source.Data?.GetValueOrDefault(type) is not { } data)
        {
            _pipes.Close(fd);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _pipes.WriteAll(fd, data, WriteTimeout);
            }
            catch (Exception ex)
            {
                Log.Info($"Clipboard: an app stopped pasting what was copied ({type}): {ex.Message}");
            }
            finally
            {
                _pipes.Close(fd);
            }
        });
    }

    private void DestroyOffer(uint id)
    {
        if (_objects.Remove(id) && !_closed)
        {
            Send([new WaylandRequest(id, OfferDestroy)]);
        }
    }

    private void Fail(string problem)
    {
        _problem ??= problem;
        _closed = true;
        FailWaiters();
    }

    private void FailWaiters()
    {
        foreach (var callback in _objects.Values.OfType<Callback>())
        {
            callback.Done.TrySetException(new IOException(_problem));
        }
    }

    private abstract class WaylandObject;

    private sealed class Registry : WaylandObject;

    private sealed class Seat : WaylandObject;

    private sealed class Manager : WaylandObject;

    private sealed class Device : WaylandObject;

    private sealed class Callback : WaylandObject
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Something copied elsewhere, in the formats it's offered in.</summary>
    private sealed class Offer : WaylandObject
    {
        public List<string> Types { get; } = [];
    }

    /// <summary>Something Ready KVM put on the clipboard; Data is null once something else was copied.</summary>
    private sealed class Source(Dictionary<string, byte[]> data) : WaylandObject
    {
        public Dictionary<string, byte[]>? Data { get; set; } = data;
    }
}
