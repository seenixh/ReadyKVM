using System.Buffers.Binary;
using System.Text;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Input.Capture;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// A pretend GNOME for testing Ready KVM's use of the input capture portal: pointer barriers along screen edges,
/// handing the mouse and keyboard over when the pointer pushes against one, and getting them back. It checks the
/// portal's rules (barriers on the outer edges of the screens, releases for the capture under way) and plays the
/// user moving the mouse and typing; while captured, input goes out over a pretend EI connection (<see cref="FakeEis"/>).
/// Coordinates are GNOME's, which here are the screen's pixels.
/// </summary>
internal sealed class FakeGnomeDesktop(IReadOnlyList<ScreenRect> zones) : IInputCapturePortal
{
    private readonly object _gate = new();
    private readonly List<ScreenRect> _zones = [.. zones];
    private bool _session;
    private uint _zoneSet = 1;

    public event Action<PortalSignal>? Signal;

    /// <summary>False plays a GNOME without input capture.</summary>
    public bool Available { get; set; } = true;

    /// <summary>What the user answers when GNOME asks.</summary>
    public bool Allow { get; set; } = true;

    public uint Version { get; set; } = 1;

    /// <summary>A token GNOME gives to skip its question next time (version 2).</summary>
    public string? IssueToken { get; set; }

    /// <summary>The token Ready KVM offered with the last session.</summary>
    public string? OfferedToken { get; private set; }

    public int Sessions { get; private set; }

    /// <summary>What the real portal would have refused.</summary>
    public List<string> Errors { get; } = [];

    public List<PortalBarrier> Barriers { get; private set; } = [];

    public bool Enabled { get; private set; }

    /// <summary>How often barriers were set and capturing turned on.</summary>
    public int BarrierSets { get; private set; }

    public int Enables { get; private set; }

    public bool Active { get; private set; }

    public uint ActivationId { get; private set; }

    public List<(uint ActivationId, (double X, double Y)? Cursor)> Releases { get; } = [];

    public (double X, double Y) Pointer { get; private set; } = (zones[0].Left + (zones[0].Width / 2), zones[0].Top + (zones[0].Height / 2));

    public FakeEis? Eis { get; private set; }

    // ---- IInputCapturePortal ------------------------------------------------------------------------------------

    public uint Connect() => Available ? Version : throw new PortalUnavailableException(PortalCapture.NoPortalMessage);

    public PortalSession CreateSession(uint capabilities, string? restoreToken, CancellationToken cancel)
    {
        lock (_gate)
        {
            Sessions++;
            OfferedToken = restoreToken;
            if (capabilities != (PortalCapture.KeyboardCapability | PortalCapture.PointerCapability))
            {
                Errors.Add($"asked for capabilities {capabilities}");
            }

            if (!Allow)
            {
                throw new PortalDeniedException(PortalCapture.DeniedMessage);
            }

            _session = true;
            return new PortalSession(capabilities, IssueToken);
        }
    }

    public IWaylandSocket ConnectToEis()
    {
        lock (_gate)
        {
            Need("ConnectToEIS");
            if (Enabled)
            {
                Errors.Add("ConnectToEIS after Enable");
            }

            Eis = new FakeEis();
            return Eis;
        }
    }

    public PortalZones GetZones()
    {
        lock (_gate)
        {
            Need("GetZones");
            return new PortalZones([.. _zones], _zoneSet);
        }
    }

    public IReadOnlyList<uint> SetPointerBarriers(IReadOnlyList<PortalBarrier> barriers, uint zoneSet)
    {
        lock (_gate)
        {
            Need("SetPointerBarriers");
            if (zoneSet != _zoneSet)
            {
                Errors.Add($"barriers for zone set {zoneSet}, not {_zoneSet}");
            }

            // As GNOME does: the old barriers go, then each new one is added, which only works while disabled.
            Barriers = [];
            if (Enabled)
            {
                Errors.Add("barriers set while enabled (GNOME: \"Session already enabled\")");
                return barriers.Select(b => b.Id).ToList();
            }

            var failed = barriers.Where(b => Check(b) is not null).Select(b => b.Id).ToList();
            foreach (var barrier in barriers)
            {
                if (Check(barrier) is { } problem)
                {
                    Errors.Add($"barrier {barrier}: {problem}");
                }
            }

            Barriers = barriers.Where(b => !failed.Contains(b.Id)).ToList();
            BarrierSets++;
            return failed;
        }
    }

    public void Enable()
    {
        lock (_gate)
        {
            Need("Enable");
            if (Eis is null)
            {
                Errors.Add("Enable before ConnectToEIS");
            }

            if (Enabled)
            {
                Errors.Add("Enable while enabled");
                throw new IOException("Already enabled"); // the portal answers 2
            }

            Enabled = true;
            Enables++;
        }
    }

    public void Disable()
    {
        lock (_gate)
        {
            Need("Disable");
            if (!Enabled)
            {
                throw new IOException("Session not enabled"); // the portal answers 2
            }

            Enabled = false;
            EndCaptureLocked();
        }
    }

    public void Release(uint activationId, (double X, double Y)? cursor)
    {
        lock (_gate)
        {
            Need("Release");
            if (!Active || activationId != ActivationId)
            {
                Errors.Add($"Release({activationId}) while {(Active ? $"capture {ActivationId}" : "not capturing")}");
            }

            Releases.Add((activationId, cursor));
            if (cursor is { } c)
            {
                if (!_zones.Any(z => c.X >= z.Left && c.X < z.Right && c.Y >= z.Top && c.Y < z.Bottom))
                {
                    Errors.Add($"cursor {c} outside the screens");
                }

                Pointer = c;
            }

            Active = false;
            Eis?.StopEmulating();
        }

        // GNOME says the capture ended, though the app ended it.
        Signal?.Invoke(new PortalDeactivated(activationId));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _session = false;
            Enabled = false;
            Active = false;
            Barriers = [];
            Eis?.Disconnect();
            Signal = null;
        }
    }

    // ---- the user and GNOME ---------------------------------------------------------------------------------

    /// <summary>
    /// The user moves the mouse. Captured, it goes to Ready KVM; otherwise the pointer follows, stops at the screens'
    /// edges, and pushing against a barrier hands the mouse and keyboard over.
    /// </summary>
    public void MoveMouse(double dx, double dy)
    {
        PortalActivated? activated = null;
        lock (_gate)
        {
            if (Active)
            {
                Eis!.Motion(dx, dy);
                return;
            }

            var (x, y) = Pointer;
            var (nx, ny) = (x + dx, y + dy);
            var hit = Enabled ? Barriers.FirstOrDefault(b => Crosses(b, x, y, nx, ny)) : null;
            if (hit is not null)
            {
                Active = true;
                ActivationId++;
                Pointer = Clamp(nx, ny); // held at the edge
                activated = new PortalActivated(ActivationId, nx, ny, hit.Id); // where it would have gone
                Eis!.StartEmulating();
            }
            else
            {
                Pointer = Clamp(nx, ny);
            }
        }

        if (activated is not null)
        {
            Signal?.Invoke(activated);
        }
    }

    /// <summary>Ready KVM's virtual mouse moves the pointer (it isn't captured input).</summary>
    public void Warp(double x, double y)
    {
        lock (_gate)
        {
            if (!Active)
            {
                Pointer = Clamp(x, y);
            }
        }
    }

    public void Button(uint code, bool down) => WhileActive(eis => eis.Button(code, down));

    /// <summary>A notch of the wheel (down is positive, as EI counts).</summary>
    public void Scroll(int value120) => WhileActive(eis => eis.Scroll(value120));

    public void Key(uint code, bool down) => WhileActive(eis => eis.Key(code, down));

    /// <summary>GNOME takes the mouse and keyboard back (its own shortcut).</summary>
    public void BreakCapture()
    {
        uint id;
        lock (_gate)
        {
            if (!Active)
            {
                return;
            }

            id = ActivationId;
            EndCaptureLocked();
        }

        Signal?.Invoke(new PortalDeactivated(id));
    }

    /// <summary>GNOME stops capturing until it's enabled again.</summary>
    public void DisableCapture()
    {
        lock (_gate)
        {
            Enabled = false;
            EndCaptureLocked();
        }

        Signal?.Invoke(new PortalDisabled());
    }

    /// <summary>The screens change.</summary>
    public void ChangeZones(IReadOnlyList<ScreenRect> zones)
    {
        uint set;
        lock (_gate)
        {
            _zones.Clear();
            _zones.AddRange(zones);
            set = ++_zoneSet;
            Barriers = []; // GNOME keeps them, but they're for screens that are gone
            Enabled = false; // without saying so
            EndCaptureLocked();
        }

        Signal?.Invoke(new PortalZonesChanged(set));
    }

    /// <summary>GNOME ends the session.</summary>
    public void CloseSession()
    {
        lock (_gate)
        {
            _session = false;
            Enabled = false;
            EndCaptureLocked();
        }

        Signal?.Invoke(new PortalClosed("closed by the test"));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private void WhileActive(Action<FakeEis> action)
    {
        lock (_gate)
        {
            if (Active)
            {
                action(Eis!);
            }
        }
    }

    private void EndCaptureLocked()
    {
        if (Active)
        {
            Active = false;
            Eis?.StopEmulating();
        }
    }

    private void Need(string what)
    {
        if (!_session)
        {
            Errors.Add($"{what} without a session");
        }
    }

    /// <summary>Why the portal would refuse a barrier, or null.</summary>
    private string? Check(PortalBarrier b)
    {
        if (b.Id == 0)
        {
            return "id 0";
        }

        if (b.X1 == b.X2 && b.Y1 <= b.Y2)
        {
            var zone = _zones.FirstOrDefault(z => (b.X1 == z.Left || b.X1 == z.Right) && b.Y1 >= z.Top && b.Y2 <= z.Bottom - 1);
            if (zone == default)
            {
                return "not along a screen's left or right edge";
            }

            return _zones.Any(o => o != zone && (o.Right == b.X1 || o.Left == b.X1) && o.Top <= b.Y2 && b.Y1 < o.Bottom)
                ? "another screen is beyond it"
                : null;
        }

        if (b.Y1 == b.Y2 && b.X1 <= b.X2)
        {
            var zone = _zones.FirstOrDefault(z => (b.Y1 == z.Top || b.Y1 == z.Bottom) && b.X1 >= z.Left && b.X2 <= z.Right - 1);
            if (zone == default)
            {
                return "not along a screen's top or bottom edge";
            }

            return _zones.Any(o => o != zone && (o.Bottom == b.Y1 || o.Top == b.Y1) && o.Left <= b.X2 && b.X1 < o.Right)
                ? "another screen is beyond it"
                : null;
        }

        return "neither upright nor level";
    }

    /// <summary>True if moving from (x, y) to (nx, ny) goes through the barrier.</summary>
    private static bool Crosses(PortalBarrier b, double x, double y, double nx, double ny)
    {
        if (b.X1 == b.X2)
        {
            if ((x < b.X1) == (nx < b.X1))
            {
                return false; // stays on one side
            }

            var at = y + ((ny - y) * (b.X1 - x) / (nx - x));
            return at >= b.Y1 && at < b.Y2 + 1;
        }

        if ((y < b.Y1) == (ny < b.Y1))
        {
            return false;
        }

        var atX = x + ((nx - x) * (b.Y1 - y) / (ny - y));
        return atX >= b.X1 && atX < b.X2 + 1;
    }

    private (double X, double Y) Clamp(double x, double y)
    {
        var inside = _zones.FirstOrDefault(z => x >= z.Left && x < z.Right && y >= z.Top && y < z.Bottom);
        var zone = inside != default ? inside : _zones.MinBy(z => Math.Abs(Math.Clamp(x, z.Left, z.Right - 1) - x) + Math.Abs(Math.Clamp(y, z.Top, z.Bottom - 1) - y));
        return (Math.Clamp(x, zone.Left, zone.Right - 1), Math.Clamp(y, zone.Top, zone.Bottom - 1));
    }
}

/// <summary>
/// A pretend EI server (as GNOME runs for input capture), spoken over the wire format with its own encoder: it
/// checks the handshake, offers a seat with a pointer and a keyboard, and sends captured input.
/// </summary>
internal sealed class FakeEis : IWaylandSocket
{
    public const ulong ConnectionId = 0xff00000000000001, SeatId = 0xff00000000000002;
    public const ulong PointerDevice = 0xff00000000000003, PointerId = 0xff00000000000004, ButtonId = 0xff00000000000005, ScrollId = 0xff00000000000006;
    public const ulong KeyboardDevice = 0xff00000000000007, KeyboardId = 0xff00000000000008;

    private static readonly Dictionary<string, ulong> Masks = new()
    {
        ["ei_pointer"] = 0x2, ["ei_pointer_absolute"] = 0x4, ["ei_button"] = 0x8, ["ei_scroll"] = 0x10, ["ei_keyboard"] = 0x20, ["ei_touchscreen"] = 0x40,
    };

    private readonly object _gate = new();
    private readonly Queue<byte[]> _out = new();
    private ulong _nextId = 0xff00000000000010;
    private uint _serial = 1;
    private bool _closed;
    private bool _versionSeen;

    public FakeEis()
    {
        lock (_gate)
        {
            Queue(Event(0, 0).U32(1)); // handshake_version: the server speaks first
        }
    }

    public List<string> Errors { get; } = [];

    public string? ClientName { get; private set; }

    public uint? ContextType { get; private set; }

    public Dictionary<string, uint> Interfaces { get; } = [];

    public ulong? BoundMask { get; private set; }

    public int Pongs { get; private set; }

    public bool ClientDisconnected { get; private set; }

    /// <summary>The devices are set up and resumed.</summary>
    public bool Ready { get; private set; }

    public bool Closed
    {
        get { lock (_gate) return _closed; }
    }

    // ---- what GNOME sends -----------------------------------------------------------------------------------

    public void StartEmulating()
    {
        lock (_gate)
        {
            Queue(Event(PointerDevice, 9).U32(++_serial).U32(1));
            Queue(Event(KeyboardDevice, 9).U32(++_serial).U32(1));
        }
    }

    public void StopEmulating()
    {
        lock (_gate)
        {
            Queue(Event(PointerDevice, 10).U32(++_serial));
            Queue(Event(KeyboardDevice, 10).U32(++_serial));
        }
    }

    public void Motion(double dx, double dy)
    {
        lock (_gate)
        {
            Queue(Event(PointerId, 1).F32((float)dx).F32((float)dy));
            FrameLocked(PointerDevice);
        }
    }

    public void Button(uint code, bool down)
    {
        lock (_gate)
        {
            Queue(Event(ButtonId, 1).U32(code).U32(down ? 1u : 0u));
            FrameLocked(PointerDevice);
        }
    }

    /// <summary>A wheel notch: the smooth amount and the notches, in one frame.</summary>
    public void Scroll(int value120)
    {
        lock (_gate)
        {
            Queue(Event(ScrollId, 1).F32(0).F32(value120 / 120f * 15));
            Queue(Event(ScrollId, 2).I32(0).I32(value120));
            FrameLocked(PointerDevice);
        }
    }

    /// <summary>A touchpad scrolls smoothly (pixels, no notches).</summary>
    public void TouchpadScroll(float pixels)
    {
        lock (_gate)
        {
            Queue(Event(ScrollId, 1).F32(0).F32(pixels));
            FrameLocked(PointerDevice);
        }
    }

    public void Key(uint code, bool down)
    {
        lock (_gate)
        {
            Queue(Event(KeyboardId, 2).U32(code).U32(down ? 1u : 0u));
            FrameLocked(KeyboardDevice);
        }
    }

    /// <summary>GNOME checks the app is still there.</summary>
    public void Ping()
    {
        lock (_gate)
        {
            Queue(Event(ConnectionId, 3).U64(_nextId++).U32(1));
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

    // ---- IWaylandSocket -------------------------------------------------------------------------------------

    public void Send(ReadOnlySpan<byte> data, ReadOnlySpan<int> fds)
    {
        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException("the connection is closed");
            }

            var offset = 0;
            while (offset < data.Length)
            {
                var id = BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 8)..]);
                var opcode = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 12)..]);
                if (length < 16 || length % 4 != 0 || offset + length > data.Length)
                {
                    Errors.Add($"bad message length {length}");
                    return;
                }

                Handle(id, opcode, data.Slice(offset + 16, length - 16).ToArray());
                offset += length;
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

    // ---- the requests ---------------------------------------------------------------------------------------

    private void Handle(ulong id, uint opcode, byte[] body)
    {
        var args = new Reader(body);
        if (id == 0)
        {
            switch (opcode)
            {
                case 0:
                    var version = args.U32();
                    if (version != 1 || _versionSeen)
                    {
                        Errors.Add($"handshake_version {version}");
                    }

                    _versionSeen = true;
                    return;
                case 2:
                    ContextType = args.U32();
                    return;
                case 3:
                    ClientName = args.Str();
                    return;
                case 4:
                    var name = args.Str() ?? "?";
                    if (!Interfaces.TryAdd(name, args.U32()))
                    {
                        Errors.Add($"{name} announced twice");
                    }

                    return;
                case 1:
                    Finish();
                    return;
            }
        }
        else if (id == ConnectionId && opcode == 1)
        {
            ClientDisconnected = true;
            return;
        }
        else if (id == SeatId && opcode == 1)
        {
            Bind(args.U64());
            return;
        }
        else if (id >= 0xff00000000000010 && id < _nextId && opcode == 0)
        {
            if (args.U64() != 0)
            {
                Errors.Add("pingpong.done with data");
            }

            Pongs++;
            return;
        }

        Errors.Add($"unexpected request {opcode} on {id:x}");
    }

    private void Finish()
    {
        if (!_versionSeen)
        {
            Errors.Add("finish before handshake_version");
        }

        if (ContextType != 1)
        {
            Errors.Add($"context type {ContextType} (a receiver is 1)");
        }

        if (!Interfaces.ContainsKey("ei_connection"))
        {
            Errors.Add("ei_connection wasn't announced");
            return;
        }

        Queue(Event(0, 2).U32(++_serial).U64(ConnectionId).U32(1));
        Queue(Event(ConnectionId, 1).U64(SeatId).U32(1));
        Queue(Event(SeatId, 1).Str("default"));
        foreach (var (name, mask) in Masks)
        {
            if (Interfaces.ContainsKey(name))
            {
                Queue(Event(SeatId, 2).U64(mask).Str(name)); // only what the app speaks is offered
            }
        }

        Queue(Event(SeatId, 3));
    }

    private void Bind(ulong mask)
    {
        BoundMask = mask;
        var wanted = Masks["ei_pointer"] | Masks["ei_button"] | Masks["ei_scroll"] | Masks["ei_keyboard"];
        if (mask != wanted)
        {
            Errors.Add($"bound {mask:x}, expected {wanted:x}");
        }

        Queue(Event(SeatId, 4).U64(PointerDevice).U32(1));
        Queue(Event(PointerDevice, 1).Str("captured pointer"));
        Queue(Event(PointerDevice, 2).U32(1)); // virtual
        Queue(Event(PointerDevice, 5).U64(PointerId).Str("ei_pointer").U32(1));
        Queue(Event(PointerDevice, 5).U64(ButtonId).Str("ei_button").U32(1));
        Queue(Event(PointerDevice, 5).U64(ScrollId).Str("ei_scroll").U32(1));
        Queue(Event(PointerDevice, 6));
        Queue(Event(PointerDevice, 7).U32(++_serial));

        Queue(Event(SeatId, 4).U64(KeyboardDevice).U32(1));
        Queue(Event(KeyboardDevice, 1).Str("captured keyboard"));
        Queue(Event(KeyboardDevice, 2).U32(1));
        Queue(Event(KeyboardDevice, 5).U64(KeyboardId).Str("ei_keyboard").U32(1));
        Queue(Event(KeyboardDevice, 6));
        Queue(Event(KeyboardDevice, 7).U32(++_serial));
        Ready = true;
    }

    private void FrameLocked(ulong device) => Queue(Event(device, 11).U32(++_serial).U64(1234));

    private void Queue(Message message)
    {
        _out.Enqueue(message.ToBytes());
        Monitor.PulseAll(_gate);
    }

    private static Message Event(ulong id, uint opcode) => new(id, opcode);

    private sealed class Message(ulong id, uint opcode)
    {
        private readonly List<byte> _body = [];

        public Message U32(uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _body.AddRange(bytes);
            return this;
        }

        public Message I32(int value) => U32(unchecked((uint)value));

        public Message U64(ulong value)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            _body.AddRange(bytes);
            return this;
        }

        public Message F32(float value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
            _body.AddRange(bytes);
            return this;
        }

        public Message Str(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + "\0");
            U32((uint)bytes.Length);
            _body.AddRange(bytes);
            while (_body.Count % 4 != 0)
            {
                _body.Add(0);
            }

            return this;
        }

        public byte[] ToBytes()
        {
            var bytes = new byte[16 + _body.Count];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, id);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)bytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), opcode);
            _body.CopyTo(bytes, 16);
            return bytes;
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> body)
    {
        private readonly ReadOnlySpan<byte> _body = body;
        private int _offset;

        public uint U32()
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(_body[_offset..]);
            _offset += 4;
            return value;
        }

        public ulong U64()
        {
            var value = BinaryPrimitives.ReadUInt64LittleEndian(_body[_offset..]);
            _offset += 8;
            return value;
        }

        public string? Str()
        {
            var length = (int)U32();
            if (length == 0)
            {
                return null;
            }

            if (_body[_offset + length - 1] != 0)
            {
                throw new InvalidDataException("string without its NUL");
            }

            var value = Encoding.UTF8.GetString(_body.Slice(_offset, length - 1));
            _offset += (length + 3) & ~3;
            return value;
        }
    }
}
