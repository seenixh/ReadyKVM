using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Trust;

namespace ReadyKvm.Core.Platform;

/// <summary>
/// Everything Ready KVM needs from the operating system. The rest of Ready KVM (networking, encryption,
/// pairing, the switching logic, clipboard and file sharing) is the same on every system.
/// Implemented by ReadyKvm.Windows and ReadyKvm.Linux.
/// </summary>
public interface IPlatform
{
    /// <summary>Replays input received from other PCs.</summary>
    IInputInjector Injector { get; }

    /// <summary>Protects the security key and identity key stored in the settings file.</summary>
    ISecretProtector Secrets { get; }

    /// <summary>
    /// Watches this PC's own mouse and keyboard. Handlers return true to swallow an event (it is forwarded to
    /// another PC instead). A system that can't capture input returns a capture that never reports anything:
    /// the PC can then be controlled from other PCs but can't control them.
    /// </summary>
    IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey);

    /// <summary>The monitors in this PC's screen coordinates, the primary monitor first.</summary>
    IReadOnlyList<ScreenRect> GetMonitors();

    ScreenPoint GetCursorPosition();

    void SetCursorPosition(ScreenPoint point);

    /// <summary>The networks this PC is connected to (for trusted-network pairing).</summary>
    IReadOnlyList<NetworkDescriptor> GetConnectedNetworks();

    /// <summary>File name (e.g. "game.exe") of the app in the foreground, or null if unknown.</summary>
    string? GetForegroundExeName();

    /// <summary>Locks this PC (shows its lock screen). False where that can't be done.</summary>
    bool LockScreen() => false;
}

/// <summary>Replays input. Keys and buttons pressed through it are tracked so they can always be released.</summary>
public interface IInputInjector
{
    bool IsKeyDown(ushort vk);

    bool IsButtonDown(MouseButton button);

    /// <summary>Moves the pointer to an absolute position in this PC's screen coordinates.</summary>
    void MoveTo(int x, int y);

    void Button(MouseButton button, bool down);

    /// <summary>Sends a button event without tracking it (to end a drag that started with the physical mouse).</summary>
    void SendButtonRaw(MouseButton button, bool down);

    /// <summary>Forgets a tracked button without sending anything (the physical button already released it).</summary>
    void ForgetButton(MouseButton button);

    /// <summary>Scrolls by <paramref name="delta"/> (120 per wheel notch; positive is up, or right when horizontal).</summary>
    void Wheel(int delta, bool horizontal);

    /// <summary>Presses or releases a key given as a Windows virtual-key code and scan code.</summary>
    void Key(ushort vk, ushort scan, bool extended, bool up);

    /// <summary>Releases everything pressed through the injector.</summary>
    void ReleaseAll();
}

public interface IInputCapture
{
    bool IsRunning { get; }

    /// <summary>
    /// Whether every movement against the edge of the screen is reported. Where the desktop only says once that the
    /// pointer reached an edge, turning that down to wait for a firmer push would make the pointer get stuck.
    /// </summary>
    bool SeesEveryMove => false;

    void Start();

    void Stop();

    /// <summary>
    /// The pointer moved on to another PC and was parked at <paramref name="park"/>: from now on, this PC's mouse
    /// and keyboard drive that PC only. Windows' hooks already block what they report, so they ignore this; on
    /// Linux the desktop has to be asked to hand over the mouse and keyboard.
    /// </summary>
    void Hold(ScreenPoint park)
    {
    }

    /// <summary>The pointer is back on this PC: give the mouse and keyboard back to the desktop.</summary>
    void Release()
    {
    }
}

/// <summary>Encrypts secrets at rest (Windows: DPAPI for the current user).</summary>
public interface ISecretProtector
{
    string Protect(byte[] value);

    /// <summary>Returns null if the value can't be read back (e.g. protected by another user).</summary>
    byte[]? Unprotect(string value);
}

/// <summary>For systems that can't capture input: never reports anything.</summary>
public sealed class NoInputCapture : IInputCapture
{
    public bool IsRunning { get; private set; }

    public void Start() => IsRunning = true;

    public void Stop() => IsRunning = false;
}

/// <summary>
/// Stores secrets as plain base64. Only for systems that protect the settings file by its permissions instead
/// (Linux keeps it in a folder only its owner can open), and for tests.
/// </summary>
public sealed class FilePermissionSecretProtector : ISecretProtector
{
    public string Protect(byte[] value) => "plain:" + Convert.ToBase64String(value);

    public byte[]? Unprotect(string value)
    {
        if (!value.StartsWith("plain:", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(value["plain:".Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
