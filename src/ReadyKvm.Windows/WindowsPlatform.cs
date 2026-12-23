using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Trust;
using ReadyKvm.Windows.Input;
using ReadyKvm.Windows.Native;
using ReadyKvm.Windows.Trust;

namespace ReadyKvm.Windows;

/// <summary>Ready KVM on Windows: low-level hooks, SendInput, Network List Manager and DPAPI.</summary>
public sealed class WindowsPlatform : IPlatform
{
    /// <summary>The SendInput injector. Its <see cref="InputInjector.Redirect"/> sends input to the lock-screen helper while locked.</summary>
    public InputInjector Injector { get; } = new();

    IInputInjector IPlatform.Injector => Injector;

    public ISecretProtector Secrets { get; } = new DpapiSecretProtector();

    public IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey) => new InputHook(onMouse, onKey);

    public IReadOnlyList<ScreenRect> GetMonitors() => DisplayInfo.GetMonitors();

    public ScreenPoint GetCursorPosition() => DisplayInfo.GetCursorPosition();

    public void SetCursorPosition(ScreenPoint point) => DisplayInfo.SetCursorPosition(point);

    public IReadOnlyList<NetworkDescriptor> GetConnectedNetworks() => NetworkIdentity.GetConnectedNetworks();

    public bool LockScreen() => Win32.LockWorkStation();

    public string? GetForegroundExeName()
    {
        try
        {
            var window = Win32.GetForegroundWindow();
            if (window == IntPtr.Zero)
            {
                return null;
            }

            Win32.GetWindowThreadProcessId(window, out var pid);
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName + ".exe";
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Encrypts secrets with DPAPI for the current Windows user.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Keeps the app's original name: settings encrypted by earlier versions must still decrypt.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Glide.SecurityKey.v1");

    public string Protect(byte[] value) =>
        Convert.ToBase64String(ProtectedData.Protect(value, Entropy, DataProtectionScope.CurrentUser));

    public byte[]? Unprotect(string value)
    {
        try
        {
            return ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Log.Warn("A stored key could not be decrypted (different Windows user?); a new one was generated");
            return null;
        }
    }
}
