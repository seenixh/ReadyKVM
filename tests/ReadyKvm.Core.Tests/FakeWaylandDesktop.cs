using System.Buffers.Binary;
using ReadyKvm.Linux.Clipboard;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// A pretend Wayland desktop with a clipboard, speaking the wire protocol, so the Wayland clipboard client can be
/// tested without Linux. It checks what a real one would refuse (ids, used sources, unknown objects) and plays
/// the apps that copy and paste. File descriptors are pretend too, with the kernel's rules: passing one over the
/// socket makes a copy, and a pipe ends when every copy of its write end is closed.
/// </summary>
internal sealed class FakeWaylandDesktop : IWaylandSocket, IPipes
{
    private const uint FirstServerId = DataControlClient.FirstServerId;

    private readonly object _gate = new();
    private readonly Queue<Pending> _out = new();
    private readonly Dictionary<int, (FakePipe Pipe, bool WriteEnd)> _fds = [];
    private readonly Dictionary<uint, string> _objects = [];
    private readonly Dictionary<uint, (Dictionary<string, byte[]>? App, uint Source)> _offers = [];
    private readonly Dictionary<uint, FakeSource> _sources = [];
    private readonly List<(uint Name, string Interface)> _globals = [];
    private readonly string? _manager;
    private Dictionary<string, byte[]>? _appSelection;
    private uint? _clientSource;
    private uint _device;
    private uint _highestId = 1;
    private uint _nextOffer = FirstServerId;
    private int _nextFd = 100;
    private bool _closed;
    private bool _closeWhenSent;

    public FakeWaylandDesktop(string? manager = DataControlClient.ExtManager, int chunkSize = int.MaxValue)
    {
        _manager = manager;
        ChunkSize = chunkSize;
        _globals.Add((1, "wl_compositor"));
        _globals.Add((2, "wl_seat"));
        if (manager is not null)
        {
            _globals.Add((7, manager));
        }
    }

    /// <summary>The most bytes handed over per read, to check messages that arrive in pieces are put back together.</summary>
    public int ChunkSize { get; }

    /// <summary>What a real desktop would have refused (it disconnects the app).</summary>
    public List<string> Errors { get; } = [];

    public bool Disposed { get; private set; }

    public uint HighestClientId
    {
        get { lock (_gate) return _highestId; }
    }

    public int LiveOffers
    {
        get { lock (_gate) return _offers.Count; }
    }

    public int LiveSources
    {
        get { lock (_gate) return _sources.Count; }
    }

    public int OpenFds
    {
        get { lock (_gate) return _fds.Count; }
    }

    public int PendingEvents
    {
        get { lock (_gate) return _out.Count; }
    }

    public bool HoldsReadyKvmsCopy
    {
        get { lock (_gate) return _clientSource is not null; }
    }

    // ---- the apps on the desktop --------------------------------------------------------------------------

    /// <summary>An app copies something.</summary>
    public void Copy(Dictionary<string, byte[]> formats)
    {
        lock (_gate)
        {
            if (_clientSource is { } source)
            {
                Queue(Event(source, DataControlClient.SourceCancelled));
                _clientSource = null;
            }

            _appSelection = formats;
            Announce();
        }
    }

    /// <summary>An app pastes, in one format.</summary>
    public byte[]? Paste(string type)
    {
        int read;
        lock (_gate)
        {
            if (_appSelection is not null)
            {
                return _appSelection.GetValueOrDefault(type);
            }

            if (_clientSource is not { } source)
            {
                return null;
            }

            var pipe = CreateLocked();
            Queue(Event(source, DataControlClient.SourceSend).String(type), DupLocked(pipe.Write));
            CloseLocked(pipe.Write);
            read = pipe.Read;
        }

        try
        {
            return ReadAll(read, int.MaxValue, TimeSpan.FromSeconds(5));
        }
        finally
        {
            Close(read);
        }
    }

    /// <summary>The desktop goes away (restarts or crashes).</summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }

    // ---- IWaylandSocket: what Ready KVM sends and receives ---------------------------------------------------

    public void Send(ReadOnlySpan<byte> data, ReadOnlySpan<int> fds)
    {
        lock (_gate)
        {
            if (_closed || _closeWhenSent)
            {
                throw new IOException("the connection is closed");
            }

            // The kernel gives the receiver its own copy of each file descriptor.
            var received = new Queue<int>();
            foreach (var fd in fds)
            {
                received.Enqueue(DupLocked(fd));
            }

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
            while (_out.Count == 0 && !_closed && !_closeWhenSent)
            {
                Monitor.Wait(_gate);
            }

            if (_closed || _out.Count == 0)
            {
                return 0;
            }

            var limit = Math.Min(buffer.Length, ChunkSize);
            var count = 0;
            while (count < limit && _out.TryPeek(out var next))
            {
                fds.AddRange(next.Fds);
                next.Fds.Clear();
                var n = Math.Min(limit - count, next.Data.Length - next.Offset);
                next.Data.AsSpan(next.Offset, n).CopyTo(buffer[count..]);
                next.Offset += n;
                count += n;
                if (next.Offset == next.Data.Length)
                {
                    _out.Dequeue();
                }
            }

            return count;
        }
    }

    public void Shutdown() => Disconnect();

    public void Dispose()
    {
        Disconnect();
        Disposed = true;
    }

    // ---- IPipes ------------------------------------------------------------------------------------------

    public (int Read, int Write) Create()
    {
        lock (_gate)
        {
            return CreateLocked();
        }
    }

    public byte[]? ReadAll(int fd, int maxBytes, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        lock (_gate)
        {
            var (pipe, writeEnd) = _fds[fd];
            Assert.False(writeEnd, "reading from a write end");
            while (pipe.Writers > 0)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left))
                {
                    throw new TimeoutException("nothing was written");
                }
            }

            var data = pipe.Data.ToArray();
            return data.Length > maxBytes ? null : data;
        }
    }

    public void WriteAll(int fd, byte[] data, TimeSpan timeout)
    {
        lock (_gate)
        {
            var (pipe, writeEnd) = _fds[fd];
            Assert.True(writeEnd, "writing to a read end");
            if (pipe.Readers == 0)
            {
                throw new IOException("the other side stopped reading");
            }

            pipe.Data.Write(data);
            Monitor.PulseAll(_gate);
        }
    }

    public void Close(int fd)
    {
        lock (_gate)
        {
            CloseLocked(fd);
        }
    }

    // ---- the desktop's side of the protocol --------------------------------------------------------------

    private void Handle(uint id, ushort opcode, ReadOnlySpan<byte> body, Queue<int> fds)
    {
        var args = new WaylandArgs(body);
        var type = id == DataControlClient.DisplayId ? "wl_display"
            : id >= FirstServerId ? (_offers.ContainsKey(id) ? "offer" : null)
            : _objects.GetValueOrDefault(id);
        switch (type, opcode)
        {
            case ("wl_display", DataControlClient.DisplaySync):
            {
                var callback = args.Uint();
                if (NewId(callback, "wl_callback"))
                {
                    Queue(Event(callback, DataControlClient.CallbackDone).Uint(42));
                    Delete(callback);
                }

                break;
            }

            case ("wl_display", DataControlClient.DisplayGetRegistry):
            {
                var registry = args.Uint();
                if (NewId(registry, "wl_registry"))
                {
                    foreach (var (name, iface) in _globals)
                    {
                        Queue(Event(registry, DataControlClient.RegistryGlobal).Uint(name).String(iface).Uint(iface == "wl_seat" ? 9u : 1u));
                    }
                }

                break;
            }

            case ("wl_registry", DataControlClient.RegistryBind):
            {
                var name = args.Uint();
                var iface = args.String();
                var version = args.Uint();
                var newId = args.Uint();
                var global = _globals.FirstOrDefault(g => g.Name == name);
                if (global.Interface != iface || version != 1)
                {
                    Fail($"bad bind of global {name} as {iface} version {version}");
                    break;
                }

                if (NewId(newId, iface == _manager ? "manager" : iface!) && iface == "wl_seat")
                {
                    Queue(Event(newId, 0).Uint(3)); // capabilities: pointer and keyboard
                }

                break;
            }

            case ("manager", DataControlClient.ManagerCreateDataSource):
            {
                var source = args.Uint();
                if (NewId(source, "source"))
                {
                    _sources[source] = new FakeSource();
                }

                break;
            }

            case ("manager", DataControlClient.ManagerGetDataDevice):
            {
                var device = args.Uint();
                var seat = args.Uint();
                if (_objects.GetValueOrDefault(seat) != "wl_seat")
                {
                    Fail($"get_data_device with {seat}, which isn't a seat");
                    break;
                }

                if (NewId(device, "device"))
                {
                    _device = device;
                    Announce();

                    // ext-data-control also reports text selected with the mouse.
                    if (_manager == DataControlClient.ExtManager)
                    {
                        var primary = _nextOffer++;
                        _offers[primary] = (new Dictionary<string, byte[]> { ["text/plain"] = "selected"u8.ToArray() }, 0);
                        Queue(Event(device, DataControlClient.DeviceDataOffer).Uint(primary));
                        Queue(Event(primary, DataControlClient.OfferOffer).String("text/plain"));
                        Queue(Event(device, DataControlClient.DevicePrimarySelection).Uint(primary));
                    }
                }

                break;
            }

            case ("device", DataControlClient.DeviceSetSelection):
            {
                var source = args.Uint();
                if (!_sources.TryGetValue(source, out var state))
                {
                    Fail($"set_selection with unknown source {source}");
                    break;
                }

                if (state.Used)
                {
                    Fail("used_source: the source was given to set_selection before");
                    break;
                }

                state.Used = true;
                if (_clientSource is { } previous)
                {
                    Queue(Event(previous, DataControlClient.SourceCancelled));
                }

                _clientSource = source;
                _appSelection = null;
                Announce();
                break;
            }

            case ("source", DataControlClient.SourceOffer):
            {
                var offered = args.String();
                if (_sources[id].Used)
                {
                    Fail("invalid_offer: offer after set_selection");
                    break;
                }

                _sources[id].Types.Add(offered!);
                break;
            }

            case ("source", DataControlClient.SourceDestroy):
                _sources.Remove(id);
                if (_clientSource == id)
                {
                    _clientSource = null;
                    Announce();
                }

                Delete(id);
                break;

            case ("offer", DataControlClient.OfferReceive):
            {
                var wanted = args.String()!;
                if (!fds.TryDequeue(out var fd))
                {
                    Fail("receive without a file descriptor");
                    break;
                }

                var (app, source) = _offers[id];
                if (app is not null)
                {
                    // The app that copied it writes it and closes the pipe.
                    if (app.TryGetValue(wanted, out var data))
                    {
                        _fds[fd].Pipe.Data.Write(data);
                    }

                    CloseLocked(fd);
                }
                else if (_sources.ContainsKey(source))
                {
                    Queue(Event(source, DataControlClient.SourceSend).String(wanted), DupLocked(fd));
                    CloseLocked(fd);
                }
                else
                {
                    CloseLocked(fd);
                }

                break;
            }

            case ("offer", DataControlClient.OfferDestroy):
                _offers.Remove(id);
                break;

            default:
                Fail($"request {opcode} on {type ?? "unknown object"} {id}");
                break;
        }
    }

    /// <summary>Tells Ready KVM what is copied now, with a new offer.</summary>
    private void Announce()
    {
        if (_device == 0)
        {
            return;
        }

        IEnumerable<string>? types = _clientSource is { } source ? _sources[source].Types : _appSelection?.Keys;
        if (types is null)
        {
            Queue(Event(_device, DataControlClient.DeviceSelection).Uint(0));
            return;
        }

        var offer = _nextOffer++;
        _offers[offer] = (_clientSource is null ? _appSelection : null, _clientSource ?? 0);
        Queue(Event(_device, DataControlClient.DeviceDataOffer).Uint(offer));
        foreach (var type in types)
        {
            Queue(Event(offer, DataControlClient.OfferOffer).String(type));
        }

        Queue(Event(_device, DataControlClient.DeviceSelection).Uint(offer));
    }

    /// <summary>libwayland's rule: a new id must be free and at most one above the highest used so far.</summary>
    private bool NewId(uint id, string type)
    {
        if (id <= DataControlClient.DisplayId || id >= FirstServerId || id > _highestId + 1 || _objects.ContainsKey(id))
        {
            Fail($"invalid new id {id} for {type}");
            return false;
        }

        _highestId = Math.Max(_highestId, id);
        _objects[id] = type;
        return true;
    }

    private void Delete(uint id)
    {
        _objects.Remove(id);
        Queue(Event(DataControlClient.DisplayId, DataControlClient.DisplayDeleteId).Uint(id));
    }

    private void Fail(string error)
    {
        Errors.Add(error);
        Queue(Event(DataControlClient.DisplayId, DataControlClient.DisplayError).Uint(1).Uint(1).String(error));
        _closeWhenSent = true;
    }

    private static WaylandRequest Event(uint id, ushort opcode) => new(id, opcode);

    private void Queue(WaylandRequest message, params int[] fds)
    {
        _out.Enqueue(new Pending(message.ToBytes(), [.. fds]));
        Monitor.PulseAll(_gate);
    }

    private (int Read, int Write) CreateLocked()
    {
        var pipe = new FakePipe { Readers = 1, Writers = 1 };
        var read = _nextFd++;
        var write = _nextFd++;
        _fds[read] = (pipe, false);
        _fds[write] = (pipe, true);
        return (read, write);
    }

    private int DupLocked(int fd)
    {
        var (pipe, writeEnd) = _fds.TryGetValue(fd, out var entry) ? entry : throw new InvalidOperationException($"fd {fd} isn't open");
        if (writeEnd)
        {
            pipe.Writers++;
        }
        else
        {
            pipe.Readers++;
        }

        var copy = _nextFd++;
        _fds[copy] = (pipe, writeEnd);
        return copy;
    }

    private void CloseLocked(int fd)
    {
        if (!_fds.Remove(fd, out var entry))
        {
            throw new InvalidOperationException($"fd {fd} closed twice (or never opened)");
        }

        if (entry.WriteEnd)
        {
            entry.Pipe.Writers--;
        }
        else
        {
            entry.Pipe.Readers--;
        }

        Monitor.PulseAll(_gate);
    }

    private sealed class Pending(byte[] data, List<int> fds)
    {
        public byte[] Data { get; } = data;

        public List<int> Fds { get; } = fds;

        public int Offset { get; set; }
    }

    private sealed class FakePipe
    {
        public MemoryStream Data { get; } = new();

        public int Readers { get; set; }

        public int Writers { get; set; }
    }

    private sealed class FakeSource
    {
        public List<string> Types { get; } = [];

        public bool Used { get; set; }
    }
}
