using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Linux.Input;

/// <summary>
/// Replays input from other PCs through two virtual devices: an absolute pointer (like the "tablet" mouse of a
/// virtual machine, so the pointer lands exactly where the other PC says) and a keyboard. They work on X11,
/// Wayland, the lock screen and the login screen, because the desktop sees them as real hardware.
/// </summary>
internal sealed class LinuxInputInjector : IInputInjector, IDisposable
{
    /// <summary>Resolution of the pointer's absolute axes; positions are scaled to the screen.</summary>
    public const int AbsMax = 65535;

    private readonly object _gate = new();
    private readonly Func<ScreenRect> _desktopBounds;
    private readonly Dictionary<ushort, ushort> _keysDown = new(); // virtual key -> Linux key code
    private readonly HashSet<MouseButton> _buttonsDown = new();
    private readonly HashSet<ushort> _unmapped = new();
    private UinputDevice? _pointer;
    private UinputDevice? _keyboard;
    private int _wheelRemainder;
    private int _hwheelRemainder;
    private ScreenPoint _position;

    /// <param name="desktopBounds">The area covered by all monitors (the pointer's axes are mapped onto it).</param>
    public LinuxInputInjector(Func<ScreenRect> desktopBounds)
    {
        _desktopBounds = desktopBounds;
    }

    /// <summary>Why input can't be replayed, or null when the virtual devices are working.</summary>
    public string? Problem { get; private set; }

    /// <summary>Where this injector last put the pointer (Linux doesn't let apps read the pointer on Wayland).</summary>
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

    /// <summary>Creates the virtual devices. Returns false (and sets <see cref="Problem"/>) if that isn't allowed.</summary>
    public bool Start()
    {
        try
        {
            _keyboard = UinputDevice.Create("Ready KVM keyboard", 0x4b01, KeyMap.AllKeys(), [], []);
            _pointer = UinputDevice.Create(
                "Ready KVM pointer",
                0x4b02,
                [Ev.BTN_LEFT, Ev.BTN_RIGHT, Ev.BTN_MIDDLE, Ev.BTN_SIDE, Ev.BTN_EXTRA],
                [Ev.REL_WHEEL, Ev.REL_HWHEEL, Ev.REL_WHEEL_HI_RES, Ev.REL_HWHEEL_HI_RES],
                [(Ev.ABS_X, AbsMax), (Ev.ABS_Y, AbsMax)]);
            Problem = null;
            Log.Info("Virtual mouse and keyboard created");
            return true;
        }
        catch (Exception ex) when (ex is UinputUnavailableException or DllNotFoundException or EntryPointNotFoundException)
        {
            _keyboard?.Dispose();
            _keyboard = null;
            Problem = ex.Message;
            Log.Error($"Other PCs can't control this one: {ex.Message}");
            return false;
        }
    }

    public bool IsKeyDown(ushort vk)
    {
        lock (_gate)
        {
            return _keysDown.ContainsKey(vk);
        }
    }

    public bool IsButtonDown(MouseButton button)
    {
        lock (_gate)
        {
            return _buttonsDown.Contains(button);
        }
    }

    /// <summary>The pointer was moved (for another PC, or to put it back after coming home).</summary>
    public event Action<ScreenPoint>? Moved;

    public void MoveTo(int x, int y)
    {
        var (ax, ay) = ToAbsolute(_desktopBounds(), x, y);
        lock (_gate)
        {
            _position = new ScreenPoint(x, y);
        }

        _pointer?.Send([(Ev.EV_ABS, Ev.ABS_X, ax), (Ev.EV_ABS, Ev.ABS_Y, ay)]);
        Moved?.Invoke(new ScreenPoint(x, y));
    }

    public void Button(MouseButton button, bool down)
    {
        lock (_gate)
        {
            if (down)
            {
                _buttonsDown.Add(button);
            }
            else
            {
                _buttonsDown.Remove(button);
            }
        }

        SendButtonRaw(button, down);
    }

    public void SendButtonRaw(MouseButton button, bool down) =>
        _pointer?.Send([(Ev.EV_KEY, ButtonCode(button), down ? 1 : 0)]);

    public void ForgetButton(MouseButton button)
    {
        lock (_gate)
        {
            _buttonsDown.Remove(button);
        }
    }

    public void Wheel(int delta, bool horizontal)
    {
        // Linux has the same 120-per-notch "high resolution" scale as Windows, and the same directions.
        // The classic axis must also get whole notches for apps that only read that one.
        int notches;
        lock (_gate)
        {
            ref var remainder = ref horizontal ? ref _hwheelRemainder : ref _wheelRemainder;
            remainder += delta;
            notches = remainder / 120;
            remainder -= notches * 120;
        }

        var hiRes = horizontal ? Ev.REL_HWHEEL_HI_RES : Ev.REL_WHEEL_HI_RES;
        var classic = horizontal ? Ev.REL_HWHEEL : Ev.REL_WHEEL;
        if (notches != 0)
        {
            _pointer?.Send([(Ev.EV_REL, hiRes, delta), (Ev.EV_REL, classic, notches)]);
        }
        else
        {
            _pointer?.Send([(Ev.EV_REL, hiRes, delta)]);
        }
    }

    public void Key(ushort vk, ushort scan, bool extended, bool up)
    {
        ushort code;
        lock (_gate)
        {
            if (up)
            {
                if (!_keysDown.Remove(vk, out code))
                {
                    return;
                }
            }
            else
            {
                if (_keysDown.ContainsKey(vk))
                {
                    // Windows repeats key-downs while a key is held. Linux desktops repeat keys themselves,
                    // so passing these on would type the key twice as fast.
                    return;
                }

                code = KeyMap.ToLinux(vk, scan, extended);
                if (code == 0)
                {
                    if (_unmapped.Add(vk))
                    {
                        Log.Warn($"A key from another PC has no Linux equivalent (virtual key 0x{vk:X2}, scan 0x{scan:X2})");
                    }

                    return;
                }

                _keysDown[vk] = code;
            }
        }

        _keyboard?.Send([(Ev.EV_KEY, code, up ? 0 : 1)]);
    }

    public void ReleaseAll()
    {
        List<ushort> keys;
        List<MouseButton> buttons;
        lock (_gate)
        {
            keys = _keysDown.Values.ToList();
            buttons = _buttonsDown.ToList();
            _keysDown.Clear();
            _buttonsDown.Clear();
        }

        foreach (var code in keys)
        {
            _keyboard?.Send([(Ev.EV_KEY, code, 0)]);
        }

        foreach (var button in buttons)
        {
            SendButtonRaw(button, down: false);
        }
    }

    public void Dispose()
    {
        ReleaseAll();
        _pointer?.Dispose();
        _keyboard?.Dispose();
    }

    /// <summary>Maps a screen position onto the pointer's 0..<see cref="AbsMax"/> axes.</summary>
    internal static (int X, int Y) ToAbsolute(ScreenRect bounds, int x, int y)
    {
        var width = Math.Max(2, bounds.Width);
        var height = Math.Max(2, bounds.Height);
        var ax = (int)Math.Round((x - bounds.Left) * (double)AbsMax / (width - 1));
        var ay = (int)Math.Round((y - bounds.Top) * (double)AbsMax / (height - 1));
        return (Math.Clamp(ax, 0, AbsMax), Math.Clamp(ay, 0, AbsMax));
    }

    private static ushort ButtonCode(MouseButton button) => button switch
    {
        MouseButton.Left => Ev.BTN_LEFT,
        MouseButton.Right => Ev.BTN_RIGHT,
        MouseButton.Middle => Ev.BTN_MIDDLE,
        MouseButton.X1 => Ev.BTN_SIDE,
        _ => Ev.BTN_EXTRA,
    };
}
