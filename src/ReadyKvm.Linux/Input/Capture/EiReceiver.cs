using System.Buffers.Binary;
using System.Text;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Clipboard;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>What the desktop's captured mouse and keyboard do, as <see cref="EiReceiver"/> reads them.</summary>
internal interface IEiSink
{
    /// <summary>The mouse moved (logical pixels).</summary>
    void Motion(double dx, double dy);

    /// <summary>A button (Linux code, BTN_LEFT is 0x110) went down or up.</summary>
    void Button(uint code, bool down);

    /// <summary>Scrolling in one frame, in wheel units (120 a notch; down and right are positive).</summary>
    void Scroll(int x120, int y120);

    /// <summary>A key (Linux key code) went down or up.</summary>
    void Key(ushort code, bool down);

    /// <summary>The keyboard layout (an XKB keymap in a file). Takes ownership of <paramref name="fd"/>.</summary>
    void Keymap(int fd, uint size);

    /// <summary>The layout in use changed (several can be set up).</summary>
    void Group(uint group);

    /// <summary>The connection ended (not called after <see cref="EiReceiver.Dispose"/>).</summary>
    void Ended(string reason);
}

/// <summary>
/// The receiving end of an EI connection (libei's protocol), which the input capture portal hands over: the
/// desktop sends the mouse and keyboard it captured through it. Messages are a header (the object's 64-bit id, the
/// length with the header, the opcode) and arguments in the computer's byte order; strings are their length with
/// the closing NUL, the bytes and that NUL, padded to 4; ids the app makes count up from 1, the desktop's start at
/// 0xff00000000000000. Object 0 is the handshake.
/// </summary>
internal sealed class EiReceiver : IDisposable
{
    public const int HeaderSize = 16;
    public const int MaxMessage = 1024 * 1024;
    public const uint ProtocolVersion = 1;
    public const uint ContextReceiver = 1;

    // Requests (from Ready KVM), numbered in the order the protocol lists them.
    public const uint HandshakeVersion = 0, HandshakeFinish = 1, HandshakeContextType = 2, HandshakeName = 3, HandshakeInterfaceVersion = 4;
    public const uint ConnectionSync = 0, ConnectionDisconnect = 1;
    public const uint PingpongDone = 0;
    public const uint SeatRelease = 0, SeatBind = 1;

    // Events (from the desktop).
    public const uint HandshakeVersionEvent = 0, HandshakeInterfaceVersionEvent = 1, HandshakeConnection = 2;
    public const uint ConnectionDisconnected = 0, ConnectionSeat = 1, ConnectionInvalidObject = 2, ConnectionPing = 3;
    public const uint CallbackDone = 0;
    public const uint SeatDestroyed = 0, SeatName = 1, SeatCapability = 2, SeatDone = 3, SeatDevice = 4;
    public const uint DeviceDestroyed = 0, DeviceName = 1, DeviceType = 2, DeviceDimensions = 3, DeviceRegion = 4, DeviceInterface = 5;
    public const uint DeviceDone = 6, DeviceResumed = 7, DevicePaused = 8, DeviceStartEmulating = 9, DeviceStopEmulating = 10, DeviceFrame = 11;
    public const uint Destroyed = 0; // every interface's first event
    public const uint PointerMotionRelative = 1;
    public const uint ButtonButton = 1;
    public const uint ScrollScroll = 1, ScrollDiscrete = 2, ScrollStop = 3;
    public const uint KeyboardKeymap = 1, KeyboardKey = 2, KeyboardModifiers = 3;
    public const uint KeymapXkb = 1;

    /// <summary>The interfaces Ready KVM speaks, all at version 1.</summary>
    public static readonly string[] Interfaces =
    [
        "ei_connection", "ei_callback", "ei_pingpong", "ei_seat", "ei_device", "ei_pointer", "ei_button", "ei_scroll", "ei_keyboard",
    ];

    /// <summary>What Ready KVM binds a seat for.</summary>
    private static readonly string[] Wanted = ["ei_pointer", "ei_button", "ei_scroll", "ei_keyboard"];

    private readonly IWaylandSocket _socket;
    private readonly IEiSink _sink;
    private readonly string _name;
    private readonly Action<int> _closeFd;
    private readonly object _sendGate = new();
    private readonly Dictionary<ulong, EiObject> _objects = [];
    private readonly Queue<int> _fds = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _filled;
    private Thread? _thread;
    private volatile bool _disposed;
    private double _smoothX, _smoothY;
    private int _discreteX, _discreteY;
    private bool _hasDiscreteX, _hasDiscreteY;

    public EiReceiver(IWaylandSocket socket, IEiSink sink, string name = "Ready KVM", Action<int>? closeFd = null)
    {
        _socket = socket;
        _sink = sink;
        _name = name;
        _closeFd = closeFd ?? (fd => Native.Libc.close(fd));
        _objects[0] = new EiObject("ei_handshake", 1);
    }

    /// <summary>The devices the desktop gave Ready KVM (pointer, keyboard...), once set up. For messages and tests.</summary>
    public IReadOnlyList<string> Devices
    {
        get
        {
            lock (_objects)
            {
                return _objects.Values.Where(o => o.Interface == "ei_device" && o.Done).Select(o => o.Name ?? "?").ToList();
            }
        }
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "GNOME input (EI)" };
        _thread.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Find(o => o.Interface == "ei_connection") is { } connection)
            {
                Send(new EiRequest(connection, ConnectionDisconnect));
            }
        }
        catch (IOException)
        {
        }

        _socket.Shutdown();
        if (_thread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _socket.Dispose();
        lock (_fds)
        {
            while (_fds.TryDequeue(out var fd))
            {
                _closeFd(fd);
            }
        }
    }

    private void Run()
    {
        string reason;
        try
        {
            while (true)
            {
                ReceiveAndDispatch();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            reason = ex.Message;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            Log.Warn($"GNOME input: {ex}");
        }

        if (!_disposed)
        {
            _sink.Ended(reason);
        }
    }

    private void ReceiveAndDispatch()
    {
        var fds = new List<int>();
        var count = _socket.Receive(_buffer.AsSpan(_filled), fds);
        lock (_fds)
        {
            foreach (var fd in fds)
            {
                _fds.Enqueue(fd);
            }
        }

        if (count <= 0)
        {
            throw new IOException("the desktop closed the input connection");
        }

        _filled += count;
        var offset = 0;
        while (_filled - offset >= HeaderSize)
        {
            var id = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.AsSpan(offset));
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset + 8));
            var opcode = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset + 12));
            if (length < HeaderSize || length % 4 != 0 || length > _buffer.Length)
            {
                throw new InvalidDataException($"bad EI message length {length}");
            }

            if (_filled - offset < length)
            {
                break; // the rest of it hasn't arrived yet
            }

            var body = _buffer.AsSpan(offset + HeaderSize, length - HeaderSize).ToArray();
            offset += length;
            Dispatch(id, opcode, body);
        }

        _buffer.AsSpan(offset, _filled - offset).CopyTo(_buffer);
        _filled -= offset;
    }

    private void Dispatch(ulong id, uint opcode, byte[] body)
    {
        EiObject? item;
        lock (_objects)
        {
            _objects.TryGetValue(id, out item);
        }

        if (item is null)
        {
            return; // one Ready KVM let go of, or doesn't use
        }

        var args = new EiArgs(body);
        switch (item.Interface)
        {
            case "ei_handshake":
                OnHandshake(opcode, ref args);
                break;
            case "ei_connection":
                OnConnection(opcode, ref args);
                break;
            case "ei_seat":
                OnSeat(id, item, opcode, ref args);
                break;
            case "ei_device":
                OnDevice(id, item, opcode, ref args);
                break;
            case "ei_pointer" when opcode == PointerMotionRelative:
                _sink.Motion(args.Float(), args.Float());
                break;
            case "ei_button" when opcode == ButtonButton:
            {
                var button = args.Uint();
                _sink.Button(button, args.Uint() == 1);
                break;
            }

            case "ei_scroll" when opcode != Destroyed:
                OnScroll(opcode, ref args);
                break;
            case "ei_keyboard" when opcode != Destroyed:
                OnKeyboard(opcode, ref args);
                break;
            case "ei_callback" when opcode == CallbackDone:
                Remove(id);
                break;
            default:
                if (opcode == Destroyed && item.Interface != "ei_handshake")
                {
                    Remove(id);
                }

                break;
        }
    }

    private void OnHandshake(uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case HandshakeVersionEvent:
            {
                var version = Math.Min(args.Uint(), ProtocolVersion);
                var requests = new List<EiRequest>
                {
                    new EiRequest(0, HandshakeVersion).Uint(version),
                    new EiRequest(0, HandshakeContextType).Uint(ContextReceiver),
                    new EiRequest(0, HandshakeName).String(_name),
                };
                requests.AddRange(Interfaces.Select(name => new EiRequest(0, HandshakeInterfaceVersion).String(name).Uint(1)));
                requests.Add(new EiRequest(0, HandshakeFinish));
                Send([.. requests]);
                break;
            }

            case HandshakeConnection:
            {
                args.Uint(); // serial
                var connection = args.Ulong();
                Add(connection, new EiObject("ei_connection", args.Uint()));
                Remove(0); // the handshake is over
                break;
            }
        }
    }

    private void OnConnection(uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case ConnectionDisconnected:
            {
                args.Uint(); // last serial
                var reason = args.Uint();
                var explanation = args.String();
                throw new IOException(string.IsNullOrEmpty(explanation) ? $"the desktop ended the input connection ({reason})" : $"the desktop ended the input connection: {explanation}");
            }

            case ConnectionSeat:
            {
                var seat = args.Ulong();
                Add(seat, new EiObject("ei_seat", args.Uint()));
                break;
            }

            case ConnectionInvalidObject:
                args.Uint(); // last serial
                Log.Info($"GNOME input: the desktop didn't know object {args.Ulong():x}");
                break;

            case ConnectionPing:
            {
                // The desktop checks Ready KVM is still listening.
                var ping = args.Ulong();
                Send(new EiRequest(ping, PingpongDone).Ulong(0));
                break;
            }
        }
    }

    private void OnSeat(ulong id, EiObject seat, uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case SeatDestroyed:
                Remove(id);
                break;

            case SeatName:
                seat.Name = args.String();
                break;

            case SeatCapability:
            {
                var mask = args.Ulong();
                if (args.String() is { } name)
                {
                    seat.Capabilities[name] = mask;
                }

                break;
            }

            case SeatDone:
            {
                var mask = Wanted.Aggregate(0ul, (all, name) => all | seat.Capabilities.GetValueOrDefault(name));
                Send(new EiRequest(id, SeatBind).Ulong(mask));
                break;
            }

            case SeatDevice:
            {
                var device = args.Ulong();
                Add(device, new EiObject("ei_device", args.Uint()));
                break;
            }
        }
    }

    private void OnDevice(ulong id, EiObject device, uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case DeviceDestroyed:
                Remove(id);
                break;

            case DeviceName:
                device.Name = args.String();
                break;

            case DeviceInterface:
            {
                var child = args.Ulong();
                var name = args.String() ?? string.Empty;
                Add(child, new EiObject(name, args.Uint()));
                break;
            }

            case DeviceDone:
                device.Done = true;
                Log.Info($"GNOME input: got {device.Name ?? "a device"}");
                break;

            case DeviceStartEmulating or DeviceStopEmulating or DevicePaused:
                ClearScroll();
                break;

            case DeviceFrame:
                FlushScroll();
                break;
        }
    }

    private void OnScroll(uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case ScrollScroll:
                _smoothX += args.Float();
                _smoothY += args.Float();
                break;

            case ScrollDiscrete:
            {
                var x = args.Int();
                var y = args.Int();
                _discreteX += x;
                _discreteY += y;
                _hasDiscreteX |= x != 0;
                _hasDiscreteY |= y != 0;
                break;
            }
        }
    }

    /// <summary>One frame's scrolling: wheel notches where there are any, else the smooth amount (about 15 pixels a notch).</summary>
    private void FlushScroll()
    {
        var x = _hasDiscreteX ? _discreteX : (int)Math.Round(_smoothX * 8);
        var y = _hasDiscreteY ? _discreteY : (int)Math.Round(_smoothY * 8);
        ClearScroll();
        if (x != 0 || y != 0)
        {
            _sink.Scroll(x, y);
        }
    }

    private void ClearScroll()
    {
        _smoothX = _smoothY = 0;
        _discreteX = _discreteY = 0;
        _hasDiscreteX = _hasDiscreteY = false;
    }

    private void OnKeyboard(uint opcode, ref EiArgs args)
    {
        switch (opcode)
        {
            case KeyboardKeymap:
            {
                var type = args.Uint();
                var size = args.Uint();
                int fd;
                lock (_fds)
                {
                    fd = _fds.TryDequeue(out var received) ? received : -1;
                }

                if (fd < 0)
                {
                    break;
                }

                if (type == KeymapXkb)
                {
                    _sink.Keymap(fd, size);
                }
                else
                {
                    _closeFd(fd);
                }

                break;
            }

            case KeyboardKey:
            {
                var key = args.Uint();
                var state = args.Uint();
                if (key <= ushort.MaxValue)
                {
                    _sink.Key((ushort)key, state == 1);
                }

                break;
            }

            case KeyboardModifiers:
                args.Uint(); // serial
                args.Uint(); // held
                args.Uint(); // locked
                args.Uint(); // latched
                _sink.Group(args.Uint());
                break;
        }
    }

    private void Add(ulong id, EiObject item)
    {
        lock (_objects)
        {
            _objects[id] = item;
        }
    }

    private void Remove(ulong id)
    {
        lock (_objects)
        {
            _objects.Remove(id);
        }
    }

    private ulong? Find(Func<EiObject, bool> match)
    {
        lock (_objects)
        {
            foreach (var (id, item) in _objects)
            {
                if (match(item))
                {
                    return id;
                }
            }
        }

        return null;
    }

    private void Send(params EiRequest[] requests)
    {
        var bytes = requests.SelectMany(r => r.ToBytes()).ToArray();
        lock (_sendGate)
        {
            _socket.Send(bytes, []);
        }
    }

    private sealed class EiObject(string @interface, uint version)
    {
        public string Interface { get; } = @interface;

        public uint Version { get; } = version;

        public string? Name { get; set; }

        public bool Done { get; set; }

        public Dictionary<string, ulong> Capabilities { get; } = [];
    }
}

/// <summary>One EI request: the header, then the arguments (see <see cref="EiReceiver"/>).</summary>
internal sealed class EiRequest(ulong objectId, uint opcode)
{
    private readonly MemoryStream _body = new();

    public ulong ObjectId { get; } = objectId;

    public uint Opcode { get; } = opcode;

    public EiRequest Uint(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        _body.Write(bytes);
        return this;
    }

    public EiRequest Int(int value) => Uint(unchecked((uint)value));

    public EiRequest Ulong(ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        _body.Write(bytes);
        return this;
    }

    public EiRequest Float(float value) => Uint(BitConverter.SingleToUInt32Bits(value));

    public EiRequest String(string? value)
    {
        if (value is null)
        {
            return Uint(0);
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        Uint((uint)bytes.Length + 1);
        _body.Write(bytes);
        _body.Write(new byte[WaylandRequest.Pad(bytes.Length + 1) - bytes.Length]); // the NUL, then padding
        return this;
    }

    public byte[] ToBytes()
    {
        var length = EiReceiver.HeaderSize + (int)_body.Length;
        var bytes = new byte[length];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, ObjectId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), Opcode);
        _body.ToArray().CopyTo(bytes, EiReceiver.HeaderSize);
        return bytes;
    }
}

/// <summary>Reads an EI message's arguments in order.</summary>
internal ref struct EiArgs(ReadOnlySpan<byte> body)
{
    private readonly ReadOnlySpan<byte> _body = body;
    private int _offset;

    public uint Uint()
    {
        if (_offset + 4 > _body.Length)
        {
            throw new InvalidDataException("EI message too short");
        }

        var value = BinaryPrimitives.ReadUInt32LittleEndian(_body[_offset..]);
        _offset += 4;
        return value;
    }

    public int Int() => unchecked((int)Uint());

    public ulong Ulong()
    {
        if (_offset + 8 > _body.Length)
        {
            throw new InvalidDataException("EI message too short");
        }

        var value = BinaryPrimitives.ReadUInt64LittleEndian(_body[_offset..]);
        _offset += 8;
        return value;
    }

    public float Float() => BitConverter.UInt32BitsToSingle(Uint());

    public string? String()
    {
        var length = Uint();
        if (length == 0)
        {
            return null;
        }

        if (length > _body.Length - _offset)
        {
            throw new InvalidDataException("EI string too long");
        }

        var padded = Math.Min(WaylandRequest.Pad((int)length), _body.Length - _offset);

        var value = Encoding.UTF8.GetString(_body.Slice(_offset, (int)length - 1));
        _offset += padded;
        return value;
    }
}
