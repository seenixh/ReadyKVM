using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>Whether this PC's mouse and keyboard drive this PC, another PC, or are on their way back.</summary>
internal enum CaptureMode
{
    /// <summary>The pointer is on this PC; the desktop has the mouse and keyboard.</summary>
    Free,

    /// <summary>The pointer is on another PC; Ready KVM holds the mouse and keyboard and the pointer stands still.</summary>
    Held,

    /// <summary>The pointer is coming back; the desktop is being given the mouse and keyboard back.</summary>
    Releasing,
}

/// <summary>
/// What the Wayland and X11 capture share. The engine was written around Windows' keyboard and mouse hooks: every
/// event says where the pointer would go, and the engine compares that with where it is now. This turns what the
/// Linux desktop reports into those events, and keeps the pointer position the engine sees, which is virtual
/// while the pointer is on another PC (the real one is held still).
/// </summary>
internal sealed class CaptureCore : IDisposable
{
    /// <summary>A pointer move made by Ready KVM's own virtual mouse is reported as injected for this long.</summary>
    public const int InjectedWindowMs = 250;

    /// <summary>After coming back through an edge, pushing against it doesn't go straight back for this long.</summary>
    public const int ReturnGuardMs = 400;

    /// <summary>
    /// How far inside the screen the pointer is said to have been before it reached a watched edge. More than the
    /// engine's entry guard (32 pixels), which otherwise only clears once it sees the pointer move away from the
    /// edge it came in through: on Wayland, only the edges are watched.
    /// </summary>
    public const int GuardClearPixels = 40;

    private readonly object _gate = new();
    private readonly object _keyGate = new();
    private readonly Func<MouseHookEvent, bool> _onMouse;
    private readonly Func<KeyHookEvent, bool> _onKey;
    private readonly Func<IReadOnlyList<ScreenRect>> _monitors;
    private readonly Func<long> _now;
    private readonly Timer _repeatTimer;
    private CaptureMode _mode;
    private ScreenPoint _position;
    private ScreenPoint? _returnTarget;
    private long _lastInjected = long.MinValue / 2;
    private long _released = long.MinValue / 2;
    private double _restX;
    private double _restY;
    private KeyHookEvent? _repeating;
    private ushort _repeatingCode;

    public CaptureCore(
        Func<MouseHookEvent, bool> onMouse,
        Func<KeyHookEvent, bool> onKey,
        Func<IReadOnlyList<ScreenRect>> monitors,
        Func<long>? now = null)
    {
        _onMouse = onMouse;
        _onKey = onKey;
        _monitors = monitors;
        _now = now ?? (() => Environment.TickCount64);
        _repeatTimer = new Timer(_ => Repeat());
    }

    /// <summary>
    /// How far from the edge the pointer is put when it comes back (Wayland: clear of the strip that watches the
    /// edge). 0 puts it where the engine says.
    /// </summary>
    public int ReturnInset { get; set; }

    public TimeSpan RepeatDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RepeatInterval { get; set; } = TimeSpan.FromMilliseconds(33);

    public CaptureMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
    }

    /// <summary>Where the engine thinks the pointer is (on this PC, or the parked spot while on another PC).</summary>
    public ScreenPoint Position
    {
        get
        {
            lock (_gate)
            {
                return _position;
            }
        }
    }

    // ---- from the engine (it holds its own lock: nothing here may wait for the capture's thread) ------------

    /// <summary>The pointer went to another PC. True if the mouse and keyboard must be taken now.</summary>
    public bool Hold(ScreenPoint park)
    {
        lock (_gate)
        {
            var changed = _mode != CaptureMode.Held;
            _mode = CaptureMode.Held;
            _position = park;
            _returnTarget = null;
            _restX = _restY = 0;
            return changed;
        }
    }

    /// <summary>The pointer is coming back. True if the mouse and keyboard must be given back now.</summary>
    public bool Release()
    {
        StopRepeat();
        lock (_gate)
        {
            if (_mode != CaptureMode.Held)
            {
                return false;
            }

            _mode = CaptureMode.Releasing;
            _returnTarget = null;
            return true;
        }
    }

    /// <summary>
    /// The engine moves the pointer. While the mouse is held (or being given back) that only changes where the
    /// engine thinks it is, and where it goes once given back. False: move the real pointer.
    /// </summary>
    public bool TrySetPosition(ScreenPoint point)
    {
        lock (_gate)
        {
            switch (_mode)
            {
                case CaptureMode.Held:
                    _position = point;
                    return true;

                case CaptureMode.Releasing:
                    _position = point;
                    _returnTarget = point;
                    return true;

                default:
                    return false;
            }
        }
    }

    /// <summary>Ready KVM's virtual mouse moved the pointer (for another PC, or to put it back).</summary>
    public void NoteInjectorMove(ScreenPoint point)
    {
        lock (_gate)
        {
            _lastInjected = _now();
            if (_mode == CaptureMode.Free)
            {
                _position = point;
            }
        }
    }

    // ---- from the capture backends (on their own thread) ----------------------------------------------------

    /// <summary>
    /// The desktop gave the mouse and keyboard back. Returns where to put the pointer, or null if it went to
    /// another PC again in the meantime (nothing to do).
    /// </summary>
    public ScreenPoint? FinishRelease()
    {
        lock (_gate)
        {
            if (_mode != CaptureMode.Releasing)
            {
                return null;
            }

            _mode = CaptureMode.Free;
            _released = _now();
            _position = Inset(_returnTarget ?? _position);
            _returnTarget = null;
            return _position;
        }
    }

    /// <summary>The mouse and keyboard couldn't be taken (or were taken away): the pointer is on this PC after all.</summary>
    public void HoldFailed()
    {
        StopRepeat();
        lock (_gate)
        {
            if (_mode != CaptureMode.Free)
            {
                _mode = CaptureMode.Free;
                _returnTarget = null;
                _released = _now();
            }
        }
    }

    /// <summary>Where the pointer really is, when the desktop says (X11).</summary>
    public void NotePosition(ScreenPoint point)
    {
        lock (_gate)
        {
            if (_mode == CaptureMode.Free)
            {
                _position = point;
            }
        }
    }

    /// <summary>
    /// The pointer moved on this PC (X11, where every move is seen) from <paramref name="from"/> to
    /// <paramref name="to"/>, pushing past the edge by (<paramref name="pushX"/>, <paramref name="pushY"/>).
    /// </summary>
    public bool Moved(ScreenPoint from, ScreenPoint to, int pushX, int pushY, bool injected)
    {
        if (from == to && pushX == 0 && pushY == 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (_mode != CaptureMode.Free)
            {
                return false;
            }
        }

        return Deliver(from, new ScreenPoint(to.X + pushX, to.Y + pushY), to, injected);
    }

    /// <summary>
    /// The pointer reached (or pushed against) a watched edge of this PC's screen at <paramref name="onEdge"/>
    /// (Wayland, where only the edges are seen). True if the engine took the pointer to another PC.
    /// </summary>
    public bool EdgePush(ScreenPoint onEdge, Edge edge)
    {
        bool injected, guarded;
        lock (_gate)
        {
            if (_mode != CaptureMode.Free)
            {
                return false;
            }

            var now = _now();
            injected = now - _lastInjected < InjectedWindowMs;
            guarded = now - _released < ReturnGuardMs;
        }

        var (ox, oy) = Outward(edge);
        if (!injected && !guarded)
        {
            // It got here from inside the screen: say so, so the engine's guard for the edge it last came in
            // through doesn't stop it.
            var inside = new ScreenPoint(onEdge.X - (ox * GuardClearPixels), onEdge.Y - (oy * GuardClearPixels));
            if (Deliver(onEdge, inside, inside, injected: false))
            {
                return true;
            }
        }

        return Deliver(onEdge, new ScreenPoint(onEdge.X + ox, onEdge.Y + oy), onEdge, injected);
    }

    /// <summary>The mouse moved while the pointer is on another PC (device movement, with the desktop's acceleration).</summary>
    public void RelativeMove(double dx, double dy)
    {
        ScreenPoint from;
        int ix, iy;
        lock (_gate)
        {
            if (_mode != CaptureMode.Held)
            {
                return;
            }

            _restX += dx;
            _restY += dy;
            ix = (int)Math.Truncate(_restX);
            iy = (int)Math.Truncate(_restY);
            if (ix == 0 && iy == 0)
            {
                return;
            }

            _restX -= ix;
            _restY -= iy;
            from = _position;
        }

        Deliver(from, new ScreenPoint(from.X + ix, from.Y + iy), from, injected: false);
    }

    public bool Button(MouseButton button, bool down)
    {
        var message = (button, down) switch
        {
            (MouseButton.Left, true) => InputMessages.WM_LBUTTONDOWN,
            (MouseButton.Left, false) => InputMessages.WM_LBUTTONUP,
            (MouseButton.Right, true) => InputMessages.WM_RBUTTONDOWN,
            (MouseButton.Right, false) => InputMessages.WM_RBUTTONUP,
            (MouseButton.Middle, true) => InputMessages.WM_MBUTTONDOWN,
            (MouseButton.Middle, false) => InputMessages.WM_MBUTTONUP,
            (_, true) => InputMessages.WM_XBUTTONDOWN,
            _ => InputMessages.WM_XBUTTONUP,
        };
        var data = button switch
        {
            MouseButton.X1 => 1u << 16,
            MouseButton.X2 => 2u << 16,
            _ => 0u,
        };
        return Send(message, data);
    }

    /// <summary>Scrolls by <paramref name="delta"/> (120 per wheel notch; positive is up, or right when horizontal).</summary>
    public bool Wheel(int delta, bool horizontal)
    {
        if (delta == 0)
        {
            return false;
        }

        delta = Math.Clamp(delta, short.MinValue, short.MaxValue);
        return Send(horizontal ? InputMessages.WM_MOUSEHWHEEL : InputMessages.WM_MOUSEWHEEL, (uint)(ushort)(short)delta << 16);
    }

    /// <summary>
    /// A key went down or up (<paramref name="code"/> is the Linux key code; <paramref name="keysym"/> what it types
    /// in the layout in use, if known). While the pointer is on another PC, a held key repeats there.
    /// </summary>
    public bool Key(ushort code, bool down, uint? keysym = null)
    {
        if (KeyMap.FromLinux(code, keysym) is not { } key)
        {
            return false;
        }

        var (vk, scan, extended) = key;
        var e = new KeyHookEvent(down ? InputMessages.WM_KEYDOWN : InputMessages.WM_KEYUP, vk, scan, extended, !down, false, IntPtr.Zero);
        lock (_keyGate)
        {
            var swallowed = _onKey(e);
            lock (_gate)
            {
                if (down && _mode == CaptureMode.Held && !KeyMap.IsModifier(code))
                {
                    // The desktop repeats a held key for the app it's typing in; the other PC needs the repeats too.
                    _repeating = e;
                    _repeatingCode = code;
                    _repeatTimer.Change(RepeatDelay, RepeatInterval);
                }
                else if (!down && _repeating is not null && code == _repeatingCode)
                {
                    StopRepeatLocked();
                }
            }

            return swallowed;
        }
    }

    public void StopRepeat()
    {
        lock (_gate)
        {
            StopRepeatLocked();
        }
    }

    public void Dispose() => _repeatTimer.Dispose();

    internal static (int X, int Y) Outward(Edge edge) => edge switch
    {
        Edge.Left => (-1, 0),
        Edge.Right => (1, 0),
        Edge.Top => (0, -1),
        _ => (0, 1),
    };

    private void StopRepeatLocked()
    {
        _repeating = null;
        _repeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void Repeat()
    {
        lock (_keyGate)
        {
            KeyHookEvent e;
            lock (_gate)
            {
                if (_repeating is not { } repeating || _mode != CaptureMode.Held)
                {
                    StopRepeatLocked();
                    return;
                }

                e = repeating;
            }

            _onKey(e);
        }
    }

    private bool Send(int message, uint data)
    {
        ScreenPoint at;
        bool injected;
        lock (_gate)
        {
            at = _position;
            injected = _mode == CaptureMode.Free && _now() - _lastInjected < InjectedWindowMs;
        }

        return _onMouse(new MouseHookEvent(message, at.X, at.Y, data, injected, IntPtr.Zero));
    }

    /// <summary>
    /// Tells the engine the pointer is at <paramref name="from"/> and would move to <paramref name="to"/> (which can
    /// be past the edge). If the engine lets it, and the pointer is still on this PC, it is at <paramref name="settled"/>.
    /// </summary>
    private bool Deliver(ScreenPoint from, ScreenPoint to, ScreenPoint settled, bool injected)
    {
        lock (_gate)
        {
            if (_mode == CaptureMode.Free)
            {
                _position = from;
            }
        }

        var swallowed = _onMouse(new MouseHookEvent(InputMessages.WM_MOUSEMOVE, to.X, to.Y, 0, injected, IntPtr.Zero));
        if (!swallowed)
        {
            lock (_gate)
            {
                if (_mode == CaptureMode.Free)
                {
                    _position = settled;
                }
            }
        }

        return swallowed;
    }

    private ScreenPoint Inset(ScreenPoint point)
    {
        var monitors = _monitors();
        if (monitors.Count == 0)
        {
            return point;
        }

        var index = CursorGeometry.FindMonitor(monitors, point.X, point.Y);
        var m = monitors[index >= 0 ? index : CursorGeometry.NearestMonitor(monitors, point.X, point.Y)];
        var insetX = Math.Min(ReturnInset, m.Width / 4);
        var insetY = Math.Min(ReturnInset, m.Height / 4);
        return new ScreenPoint(Math.Clamp(point.X, m.Left + insetX, m.Right - 1 - insetX), Math.Clamp(point.Y, m.Top + insetY, m.Bottom - 1 - insetY));
    }
}
