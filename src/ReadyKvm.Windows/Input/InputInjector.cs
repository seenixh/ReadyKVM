using System.Runtime.InteropServices;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Windows.Native;

namespace ReadyKvm.Windows.Input;

/// <summary>
/// Replays mouse and keyboard input with SendInput. Every injected event is tagged with
/// <see cref="Signature"/> so our own hook can recognise and ignore it. Keys and buttons that are
/// pressed through the injector are tracked so they can always be released (no stuck keys).
/// </summary>
public sealed class InputInjector : IInputInjector
{
    public static readonly IntPtr Signature = InputSignature.Value;

    private static readonly int InputSize = Marshal.SizeOf<Win32.INPUT>();
    private readonly object _gate = new();
    private readonly Dictionary<ushort, (ushort Scan, bool Extended)> _keysDown = new();
    private readonly HashSet<MouseButton> _buttonsDown = new();

    /// <summary>
    /// While this PC is locked, Windows won't accept input from normal apps on the lock screen. If set, every
    /// injected event is first offered to this redirect (the lock-screen helper); when it returns true the event
    /// was delivered there and is not sent with SendInput.
    /// </summary>
    public Func<byte[], bool>? Redirect { get; set; }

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

    /// <summary>Moves the cursor to an absolute position in this PC's physical screen coordinates.</summary>
    public void MoveTo(int x, int y)
    {
        if (Redirect?.Invoke(LockScreen.LockScreenProtocol.MoveTo(x, y)) == true)
        {
            return;
        }

        var vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        var vw = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
        var nx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        var ny = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        SendMouse(Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535), 0,
            Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);
    }

    public void MoveRelative(int dx, int dy) => SendMouse(dx, dy, 0, Win32.MOUSEEVENTF_MOVE);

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

    /// <summary>Sends a button event without tracking (used to end a drag that started with the physical mouse).</summary>
    public void SendButtonRaw(MouseButton button, bool down)
    {
        if (Redirect?.Invoke(LockScreen.LockScreenProtocol.Button(button, down)) == true)
        {
            return;
        }

        var (flags, data) = button switch
        {
            MouseButton.Left => (down ? Win32.MOUSEEVENTF_LEFTDOWN : Win32.MOUSEEVENTF_LEFTUP, 0u),
            MouseButton.Right => (down ? Win32.MOUSEEVENTF_RIGHTDOWN : Win32.MOUSEEVENTF_RIGHTUP, 0u),
            MouseButton.Middle => (down ? Win32.MOUSEEVENTF_MIDDLEDOWN : Win32.MOUSEEVENTF_MIDDLEUP, 0u),
            MouseButton.X1 => (down ? Win32.MOUSEEVENTF_XDOWN : Win32.MOUSEEVENTF_XUP, 1u),
            _ => (down ? Win32.MOUSEEVENTF_XDOWN : Win32.MOUSEEVENTF_XUP, 2u),
        };
        SendMouse(0, 0, data, flags);
    }

    /// <summary>Forgets a tracked button without sending anything (the physical button already released it).</summary>
    public void ForgetButton(MouseButton button)
    {
        lock (_gate)
        {
            _buttonsDown.Remove(button);
        }
    }

    public void Wheel(int delta, bool horizontal)
    {
        if (Redirect?.Invoke(LockScreen.LockScreenProtocol.Wheel(delta, horizontal)) == true)
        {
            return;
        }

        SendMouse(0, 0, unchecked((uint)delta), horizontal ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL);
    }

    public void Key(ushort vk, ushort scan, bool extended, bool up)
    {
        lock (_gate)
        {
            if (up)
            {
                _keysDown.Remove(vk);
            }
            else
            {
                _keysDown[vk] = (scan, extended);
            }
        }

        SendKey(vk, scan, extended, up);
    }

    /// <summary>Releases everything pressed through the injector.</summary>
    public void ReleaseAll()
    {
        List<KeyValuePair<ushort, (ushort Scan, bool Extended)>> keys;
        List<MouseButton> buttons;
        lock (_gate)
        {
            keys = _keysDown.ToList();
            buttons = _buttonsDown.ToList();
            _keysDown.Clear();
            _buttonsDown.Clear();
        }

        foreach (var key in keys)
        {
            SendKey(key.Key, key.Value.Scan, key.Value.Extended, up: true);
        }

        foreach (var button in buttons)
        {
            SendButtonRaw(button, down: false);
        }
    }

    private void SendKey(ushort vk, ushort scan, bool extended, bool up)
    {
        if (Redirect?.Invoke(LockScreen.LockScreenProtocol.Key(vk, scan, extended, up)) == true)
        {
            return;
        }

        var input = new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            U = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = (extended ? Win32.KEYEVENTF_EXTENDEDKEY : 0) | (up ? Win32.KEYEVENTF_KEYUP : 0),
                    dwExtraInfo = Signature,
                },
            },
        };
        Win32.SendInput(1, [input], InputSize);
    }

    private static void SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            U = new Win32.InputUnion
            {
                mi = new Win32.MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = data,
                    dwFlags = flags,
                    dwExtraInfo = Signature,
                },
            },
        };
        Win32.SendInput(1, [input], InputSize);
    }
}
