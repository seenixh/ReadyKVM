using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Core.LockScreen;

/// <summary>
/// The Ready KVM app's end of the lock-screen channel. While the PC is locked (<see cref="Enabled"/>), input from
/// other PCs is sent to the lock-screen helper instead of SendInput, which Windows blocks on the lock screen.
/// <para>
/// Before sending anything it checks that the pipe belongs to the SYSTEM account. Another program running as
/// the user can't create a SYSTEM-owned pipe, so it can't pose as the helper to capture a PIN typed remotely.
/// </para>
/// </summary>
public sealed class LockScreenInputClient : IDisposable
{
    private readonly string _pipeName;
    private readonly Func<SafePipeHandle, bool> _verifyServer;
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private long _nextAttemptTicks;
    private volatile bool _enabled;

    public LockScreenInputClient(string pipeName, Func<SafePipeHandle, bool>? verifyServer = null)
    {
        _pipeName = pipeName;
        _verifyServer = verifyServer ?? IsOwnedBySystem;
    }

    /// <summary>Set while this PC is locked.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            lock (_gate)
            {
                _nextAttemptTicks = 0;
                if (!value)
                {
                    ClosePipe();
                }
            }
        }
    }

    /// <summary>Sends one frame to the helper. Returns false if it isn't available (the caller then uses SendInput).</summary>
    public bool TrySend(byte[] frame)
    {
        if (!_enabled)
        {
            return false;
        }

        lock (_gate)
        {
            if (_pipe is not { IsConnected: true } && !TryConnect())
            {
                return false;
            }

            try
            {
                _pipe!.Write(frame);
                return true;
            }
            catch (IOException)
            {
                ClosePipe();
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            ClosePipe();
        }
    }

    /// <summary>True when the pipe's owner is the SYSTEM account.</summary>
    public static bool IsOwnedBySystem(SafePipeHandle handle)
    {
        if (GetSecurityInfo(handle, SeKernelObject, OwnerSecurityInformation, out var owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
        {
            return false;
        }

        try
        {
            return owner != IntPtr.Zero && new SecurityIdentifier(owner).IsWellKnown(WellKnownSidType.LocalSystemSid);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    private bool TryConnect()
    {
        // While the helper isn't there (it starts a moment after locking), don't retry on every mouse move.
        var now = Environment.TickCount64;
        if (now < _nextAttemptTicks)
        {
            return false;
        }

        _nextAttemptTicks = now + 500;
        ClosePipe();
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.None);
        try
        {
            pipe.Connect(100);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            return false;
        }

        if (!_verifyServer(pipe.SafePipeHandle))
        {
            Log.Warn("Lock screen: the pipe isn't owned by the Ready KVM service; not sending input to it");
            pipe.Dispose();
            _nextAttemptTicks = now + 10_000;
            return false;
        }

        _pipe = pipe;
        Log.Info("Lock screen: connected to the lock screen helper");
        return true;
    }

    private void ClosePipe()
    {
        try
        {
            _pipe?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        _pipe = null;
    }

    private const int SeKernelObject = 6;
    private const int OwnerSecurityInformation = 1;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(
        SafeHandle handle, int objectType, int securityInfo, out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
