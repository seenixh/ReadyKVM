using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Native;

namespace ReadyKvm.Core.Input;

/// <summary>Raw mouse event delivered from the low-level hook.</summary>
public readonly record struct MouseHookEvent(int Message, int X, int Y, uint MouseData, bool Injected, IntPtr ExtraInfo);

/// <summary>Raw keyboard event delivered from the low-level hook.</summary>
public readonly record struct KeyHookEvent(int Message, ushort VirtualKey, ushort ScanCode, bool Extended, bool Up, bool Injected, IntPtr ExtraInfo);

/// <summary>
/// Installs WH_MOUSE_LL / WH_KEYBOARD_LL hooks on a dedicated thread with its own message loop.
/// Handlers return true to swallow an event (it is then forwarded to another PC instead).
/// Handlers must be fast: Windows silently removes hooks that take too long.
/// </summary>
public sealed class InputHook : IDisposable
{
    private readonly Func<MouseHookEvent, bool> _onMouse;
    private readonly Func<KeyHookEvent, bool> _onKey;
    private readonly Win32.LowLevelProc _mouseProc;
    private readonly Win32.LowLevelProc _keyboardProc;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private readonly ManualResetEventSlim _started = new();

    public InputHook(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey)
    {
        _onMouse = onMouse;
        _onKey = onKey;
        _mouseProc = MouseProc;
        _keyboardProc = KeyboardProc;
    }

    public bool IsRunning => _thread is not null;

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _started.Reset();
        _thread = new Thread(Run) { IsBackground = true, Name = "Ready KVM input hook", Priority = ThreadPriority.Highest };
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
    }

    public void Stop()
    {
        var thread = _thread;
        if (thread is null)
        {
            return;
        }

        Win32.PostThreadMessage(_threadId, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Run()
    {
        _threadId = Win32.GetCurrentThreadId();
        var module = Win32.GetModuleHandle(null);
        _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, module, 0);
        _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, module, 0);
        if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
        {
            Log.Error($"Failed to install input hooks (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
        }
        else
        {
            Log.Info("Input hooks installed");
        }

        _started.Set();
        while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        if (_mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyboardHook);
        }

        _mouseHook = _keyboardHook = IntPtr.Zero;
        Log.Info("Input hooks removed");
    }

    private unsafe IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = (Win32.MSLLHOOKSTRUCT*)lParam;
            var e = new MouseHookEvent(
                (int)wParam,
                data->pt.X,
                data->pt.Y,
                data->mouseData,
                (data->flags & Win32.LLMHF_INJECTED) != 0,
                data->dwExtraInfo);
            try
            {
                if (_onMouse(e))
                {
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Mouse hook handler failed", ex);
            }
        }

        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private unsafe IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = (Win32.KBDLLHOOKSTRUCT*)lParam;
            var e = new KeyHookEvent(
                (int)wParam,
                (ushort)data->vkCode,
                (ushort)data->scanCode,
                (data->flags & Win32.LLKHF_EXTENDED) != 0,
                (data->flags & Win32.LLKHF_UP) != 0,
                (data->flags & Win32.LLKHF_INJECTED) != 0,
                data->dwExtraInfo);
            try
            {
                if (_onKey(e))
                {
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Keyboard hook handler failed", ex);
            }
        }

        return Win32.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }
}
