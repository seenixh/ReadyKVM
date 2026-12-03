using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Linux.Native;
using static ReadyKvm.Linux.Input.Capture.X11Native;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// This PC's mouse and keyboard on an X11 desktop. XInput 2 reports every movement, click and key ("raw" events,
/// which every app may read), so the engine sees the pointer as it does on Windows. While the pointer is on
/// another PC, Ready KVM grabs the mouse and keyboard (as a game or a screen locker does), so the apps here get
/// nothing, and reads the mouse's movement from the raw events. Ready KVM's own virtual devices are ignored.
/// </summary>
internal sealed unsafe class X11Capture : ICaptureBackend
{
    public const string OwnPointer = "Ready KVM pointer";
    public const string OwnKeyboard = "Ready KVM keyboard";

    private static readonly ErrorHandler IgnoreErrors = (_, _) => 0; // kept alive: Xlib holds on to it
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly CaptureCore _core;
    private readonly CaptureContext _context;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly object _startGate = new();
    private readonly ManualResetEventSlim _stopped = new();
    private readonly HashSet<int> _ownDevices = [];
    private readonly HashSet<int> _absoluteDevices = [];
    private readonly Dictionary<int, List<(int Axis, bool Vertical, double Increment)>> _scrollAxes = [];
    private readonly HashSet<ushort> _keysDown = [];
    private readonly double[] _scrollRest = new double[2];
    private Thread? _thread;
    private volatile bool _disposed;
    private volatile string? _problem = "starting";
    private volatile int _wakeWrite = -1;
    private IntPtr _display;
    private nuint _root;
    private nuint _blankCursor;
    private int _xiOpcode;
    private bool _enabled;
    private bool _holding;
    private ScreenPoint? _last;

    public X11Capture(CaptureCore core, CaptureContext context)
    {
        _core = core;
        _context = context;
    }

    public string Name => "X11";

    public string? Problem => _problem;

    public void Start()
    {
        lock (_startGate)
        {
            if (_thread is null && !_disposed)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "X11 input capture" };
                _thread.Start();
            }
        }

        Post(() => _enabled = true);
    }

    public void Stop() => Post(() =>
    {
        _enabled = false;
        ReleaseNow();
    });

    public void RequestHold() => Post(HoldNow);

    public void RequestRelease() => Post(ReleaseNow);

    public void MovePointer(ScreenPoint point)
    {
        _core.NotePosition(point);
        Post(() => Warp(point));
    }

    public void Refresh()
    {
        // Every edge is watched on X11.
    }

    public void Dispose()
    {
        _disposed = true;
        _stopped.Set();
        Wake();
        if (_thread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    // ---- the thread -----------------------------------------------------------------------------------------

    private void Run()
    {
        var wake = stackalloc int[2];
        while (!_disposed)
        {
            wake[0] = wake[1] = -1;
            try
            {
                Open();
                if (Libc.pipe2(wake, Libc.O_CLOEXEC | Libc.O_NONBLOCK) != 0)
                {
                    throw Libc.Error("making a pipe");
                }

                _wakeWrite = wake[1];
                _problem = null;
                Log.Info("X11: watching this PC's mouse and keyboard");
                Loop(wake[0]);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _problem = "the X11 libraries Ready KVM needs (libX11 and libXi) aren't installed";
                Log.Warn($"This PC's mouse and keyboard can't control other PCs: {_problem}");
                return;
            }
            catch (NotSupportedException ex)
            {
                _problem = ex.Message;
                Log.Warn($"This PC's mouse and keyboard can't control other PCs: {ex.Message}");
                return;
            }
            catch (Exception ex) when (!_disposed)
            {
                _problem = $"the connection to the X server ended ({ex.Message})";
                Log.Warn($"X11 input capture: {ex.Message}");
            }
            finally
            {
                _wakeWrite = -1;
                foreach (var fd in new[] { wake[0], wake[1] })
                {
                    if (fd >= 0)
                    {
                        Libc.close(fd);
                    }
                }

                Close();
            }

            _stopped.Wait(RetryDelay);
        }
    }

    private void Open()
    {
        XSetErrorHandler(IgnoreErrors);
        _display = XOpenDisplay(null);
        if (_display == IntPtr.Zero)
        {
            throw new IOException("can't reach the X server");
        }

        _root = XDefaultRootWindow(_display);
        if (XQueryExtension(_display, "XInputExtension", out _xiOpcode, out _, out _) == 0)
        {
            throw new NotSupportedException("the X server has no XInput extension");
        }

        int major = 2, minor = 2;
        if (XIQueryVersion(_display, ref major, ref minor) != 0 || (major * 10) + minor < 21)
        {
            throw new NotSupportedException("the X server is too old (XInput 2.1 is needed)");
        }

        // Raw events from every device (through the master devices, so each comes once), and device changes.
        var raw = stackalloc byte[4];
        var devices = stackalloc byte[4];
        foreach (var type in new[] { XI_RawMotion, XI_RawButtonPress, XI_RawButtonRelease, XI_RawKeyPress, XI_RawKeyRelease })
        {
            raw[type >> 3] |= (byte)(1 << (type & 7));
        }

        devices[XI_HierarchyChanged >> 3] |= 1 << (XI_HierarchyChanged & 7);
        var masks = stackalloc XIEventMask[2];
        masks[0] = new XIEventMask { DeviceId = XIAllMasterDevices, MaskLength = 4, Mask = raw };
        masks[1] = new XIEventMask { DeviceId = XIAllDevices, MaskLength = 4, Mask = devices };
        XISelectEvents(_display, _root, masks, 2);

        // A blank pointer, shown while the mouse is grabbed.
        var bits = stackalloc byte[1];
        var pixmap = XCreateBitmapFromData(_display, _root, bits, 1, 1);
        var black = default(XColor);
        _blankCursor = XCreatePixmapCursor(_display, pixmap, pixmap, ref black, ref black, 0, 0);
        XFreePixmap(_display, pixmap);

        if (XkbGetAutoRepeatRate(_display, XkbUseCoreKbd, out var delay, out var interval) != 0 && delay > 0 && interval > 0)
        {
            _core.RepeatDelay = TimeSpan.FromMilliseconds(Math.Clamp(delay, 50, 5000));
            _core.RepeatInterval = TimeSpan.FromMilliseconds(Math.Clamp(interval, 5, 1000));
        }

        LoadDevices();
        _last = QueryPointer();
        XFlush(_display);
    }

    private void Close()
    {
        if (_holding || _core.Mode != CaptureMode.Free)
        {
            LostHold("the connection to the X server ended");
        }

        if (_display != IntPtr.Zero)
        {
            XCloseDisplay(_display);
            _display = IntPtr.Zero;
        }

        _commands.Clear();
    }

    private void Loop(int wakeRead)
    {
        var xfd = XConnectionNumber(_display);
        var poll = stackalloc Libc.PollFd[2];
        var drain = stackalloc byte[64];
        var xevent = stackalloc byte[XEventSize];
        while (!_disposed)
        {
            RunCommands();
            while (XPending(_display) > 0)
            {
                XNextEvent(_display, xevent);
                Handle(xevent);
                RunCommands();
            }

            poll[0] = new Libc.PollFd { Fd = xfd, Events = Libc.POLLIN };
            poll[1] = new Libc.PollFd { Fd = wakeRead, Events = Libc.POLLIN };
            if (Libc.poll(poll, 2, 1000) < 0 && Marshal.GetLastPInvokeError() != Libc.EINTR)
            {
                throw Libc.Error("waiting for the X server");
            }

            if ((poll[0].Returned & ~Libc.POLLIN) != 0)
            {
                throw new IOException("the X server closed the connection");
            }

            while (Libc.read(wakeRead, drain, 64) > 0)
            {
            }
        }
    }

    private void RunCommands()
    {
        while (_commands.TryDequeue(out var command))
        {
            command();
        }
    }

    private void Post(Action command)
    {
        _commands.Enqueue(command);
        if (Thread.CurrentThread != _thread)
        {
            Wake();
        }
    }

    private void Wake()
    {
        var fd = _wakeWrite;
        if (fd >= 0)
        {
            byte one = 1;
            Libc.write(fd, &one, 1);
        }
    }

    // ---- events ---------------------------------------------------------------------------------------------

    private void Handle(byte* xevent)
    {
        // Core events (sent to Ready KVM while it holds the grab) aren't needed: the raw ones say it all.
        if (*(int*)xevent != GenericEvent || *(int*)(xevent + CookieExtension) != _xiOpcode || XGetEventData(_display, xevent) == 0)
        {
            return;
        }

        try
        {
            var data = *(byte**)(xevent + CookieData);
            switch (*(int*)(xevent + CookieEvtype))
            {
                case XI_HierarchyChanged:
                    LoadDevices();
                    break;
                case XI_RawMotion:
                    OnMotion(data);
                    break;
                case XI_RawButtonPress or XI_RawButtonRelease:
                    OnButton(data, *(int*)(xevent + CookieEvtype) == XI_RawButtonPress);
                    break;
                case XI_RawKeyPress or XI_RawKeyRelease:
                    OnKey(data, *(int*)(xevent + CookieEvtype) == XI_RawKeyPress);
                    break;
            }
        }
        finally
        {
            XFreeEventData(_display, xevent);
        }
    }

    private void OnMotion(byte* raw)
    {
        var source = *(int*)(raw + RawSourceId);
        if (_ownDevices.Contains(source))
        {
            // Ready KVM moved the pointer for another PC: not this PC's mouse, but the pointer is elsewhere now.
            if (!_holding && QueryPointer() is { } moved)
            {
                _last = moved;
                _core.NotePosition(moved);
            }

            return;
        }

        if (!_enabled)
        {
            return;
        }

        // The values given, in axis order: x and y movement, then any scrolling.
        double dx = 0, dy = 0;
        var wheel = new double[2];
        var maskLength = *(int*)(raw + RawMaskLength);
        var mask = *(byte**)(raw + RawMask);
        var values = *(double**)(raw + RawValues);
        var scrolls = _scrollAxes.GetValueOrDefault(source);
        var next = 0;
        for (var axis = 0; axis < maskLength * 8; axis++)
        {
            if ((mask[axis >> 3] & (1 << (axis & 7))) == 0)
            {
                continue;
            }

            var value = values[next++];
            if (axis == 0)
            {
                dx = value;
            }
            else if (axis == 1)
            {
                dy = value;
            }
            else if (scrolls?.FirstOrDefault(s => s.Axis == axis) is { Increment: not 0 } scroll)
            {
                wheel[scroll.Vertical ? 0 : 1] += value / scroll.Increment;
            }
        }

        var absolute = _absoluteDevices.Contains(source);
        if (_holding)
        {
            if (!absolute)
            {
                _core.RelativeMove(dx, dy);
            }

            Scroll(wheel);
            return;
        }

        if (QueryPointer() is not { } now)
        {
            return;
        }

        var from = _last ?? now;
        _last = now;
        int pushX = 0, pushY = 0;
        var monitors = _context.Monitors();
        var index = CursorGeometry.FindMonitor(monitors, now.X, now.Y);
        if (!absolute && index >= 0)
        {
            // At the edge and still moving out: the pointer can't follow, but the engine must know.
            var m = monitors[index];
            pushX = dx < 0 && now.X == m.Left ? -1 : dx > 0 && now.X == m.Right - 1 ? 1 : 0;
            pushY = dy < 0 && now.Y == m.Top ? -1 : dy > 0 && now.Y == m.Bottom - 1 ? 1 : 0;
        }

        _core.Moved(from, now, pushX, pushY, injected: false);
    }

    private void Scroll(double[] wheel)
    {
        for (var i = 0; i < 2; i++)
        {
            if (wheel[i] == 0)
            {
                continue;
            }

            // In notches, down and right positive; Windows counts up as positive.
            _scrollRest[i] += wheel[i] * 120;
            var whole = (int)Math.Truncate(_scrollRest[i]);
            _scrollRest[i] -= whole;
            _core.Wheel(i == 0 ? -whole : whole, horizontal: i == 1);
        }
    }

    private void OnButton(byte* raw, bool pressed)
    {
        var source = *(int*)(raw + RawSourceId);
        if (_ownDevices.Contains(source) || !_enabled)
        {
            return;
        }

        var button = *(int*)(raw + RawDetail);
        if (button is >= 4 and <= 7)
        {
            // Wheel notches as buttons: devices that report scrolling as movement (above) also send these.
            if (!pressed || !_holding || _scrollAxes.ContainsKey(source) || (*(int*)(raw + RawFlags) & XIPointerEmulated) != 0)
            {
                return;
            }

            _core.Wheel(button switch { 4 => 120, 5 => -120, 6 => -120, _ => 120 }, horizontal: button >= 6);
            return;
        }

        MouseButton? which = button switch
        {
            1 => MouseButton.Left,
            2 => MouseButton.Middle,
            3 => MouseButton.Right,
            8 => MouseButton.X1,
            9 => MouseButton.X2,
            _ => null,
        };
        if (which is { } b)
        {
            _core.Button(b, pressed);
        }
    }

    private void OnKey(byte* raw, bool pressed)
    {
        var source = *(int*)(raw + RawSourceId);
        var keycode = *(int*)(raw + RawDetail);
        if (_ownDevices.Contains(source) || keycode is < 8 or > 255)
        {
            return;
        }

        var code = (ushort)(keycode - 8); // X key codes are the Linux ones plus 8
        if (pressed ? !_keysDown.Add(code) : !_keysDown.Remove(code))
        {
            return; // a repeat: Ready KVM repeats held keys itself
        }

        if (_enabled)
        {
            _core.Key(code, pressed, _holding ? Keysym((byte)keycode) : null);
        }
    }

    private uint? Keysym(byte keycode)
    {
        var state = stackalloc byte[32];
        var group = XkbGetState(_display, XkbUseCoreKbd, state) == 0 ? state[0] : 0;
        var sym = XkbKeycodeToKeysym(_display, keycode, group, 0);
        return sym is > 0 and <= uint.MaxValue ? (uint)sym : null;
    }

    private void LoadDevices()
    {
        _ownDevices.Clear();
        _absoluteDevices.Clear();
        _scrollAxes.Clear();
        var info = XIQueryDevice(_display, XIAllDevices, out var count);
        if (info is null)
        {
            return;
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                var device = info + (i * DeviceInfoSize);
                var id = *(int*)(device + DeviceId);
                var name = Marshal.PtrToStringUTF8((IntPtr)(*(byte**)(device + DeviceName))) ?? string.Empty;
                if (name is OwnPointer or OwnKeyboard)
                {
                    _ownDevices.Add(id);
                }

                var classes = *(byte***)(device + DeviceClasses);
                for (var c = 0; c < *(int*)(device + DeviceNumClasses); c++)
                {
                    var item = classes[c];
                    var type = *(int*)(item + ClassType);
                    var number = *(int*)(item + ClassNumber);
                    if (type == XIValuatorClass && number is 0 or 1 && *(int*)(item + ValuatorMode) == XIModeAbsolute)
                    {
                        _absoluteDevices.Add(id); // a touchscreen or tablet: it says where, not how far
                    }
                    else if (type == XIScrollClass)
                    {
                        if (!_scrollAxes.TryGetValue(id, out var axes))
                        {
                            _scrollAxes[id] = axes = [];
                        }

                        axes.Add((number, *(int*)(item + ScrollType) == XIScrollTypeVertical, *(double*)(item + ScrollIncrement)));
                    }
                }
            }
        }
        finally
        {
            XIFreeDeviceInfo(info);
        }
    }

    // ---- taking and giving back the mouse and keyboard ------------------------------------------------------

    private void HoldNow()
    {
        if (_holding || _core.Mode != CaptureMode.Held || _display == IntPtr.Zero)
        {
            return;
        }

        // Something else may hold them for a moment (an open menu): try for a second.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var pointer = XGrabPointer(_display, _root, 0, ButtonPressMask | ButtonReleaseMask | PointerMotionMask, GrabModeAsync, GrabModeAsync, 0, _blankCursor, 0);
            var keyboard = XGrabKeyboard(_display, _root, 0, GrabModeAsync, GrabModeAsync, 0);
            if (pointer == GrabSuccess && keyboard == GrabSuccess)
            {
                _holding = true;
                _scrollRest[0] = _scrollRest[1] = 0;
                XFlush(_display);
                return;
            }

            if (pointer == GrabSuccess)
            {
                XUngrabPointer(_display, 0);
            }

            if (keyboard == GrabSuccess)
            {
                XUngrabKeyboard(_display, 0);
            }

            XFlush(_display);
            Thread.Sleep(50);
        }

        LostHold("another app is holding the mouse or keyboard");
    }

    private void ReleaseNow()
    {
        if (_holding && _display != IntPtr.Zero)
        {
            XUngrabKeyboard(_display, 0);
            XUngrabPointer(_display, 0);
            XFlush(_display);
        }

        _holding = false;
        _core.StopRepeat();
        if (_core.FinishRelease() is { } target)
        {
            Warp(target);
        }
    }

    private void LostHold(string reason)
    {
        if (_holding && _display != IntPtr.Zero)
        {
            XUngrabKeyboard(_display, 0);
            XUngrabPointer(_display, 0);
            XFlush(_display);
        }

        _holding = false;
        if (_core.Mode == CaptureMode.Free)
        {
            return;
        }

        _core.HoldFailed();
        Log.Warn($"X11: the pointer stays on this PC: {reason}");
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

    private void Warp(ScreenPoint point)
    {
        if (_display == IntPtr.Zero)
        {
            return;
        }

        XWarpPointer(_display, 0, _root, 0, 0, 0, 0, point.X, point.Y);
        XFlush(_display);
        _last = point;
    }

    private ScreenPoint? QueryPointer() =>
        XQueryPointer(_display, _root, out _, out _, out var x, out var y, out _, out _, out _) != 0 ? new ScreenPoint(x, y) : null;
}
