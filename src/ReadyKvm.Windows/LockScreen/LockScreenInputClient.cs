using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>
/// The Ready KVM app's end of the input helper's channel. When the helper is there (the service is installed),
/// input from other PCs is sent to it instead of SendInput: Windows turns SendInput away from the lock screen,
/// UAC prompts and windows running as administrator, but not the helper. Without the helper, SendInput is used.
/// <para>
/// Before sending anything it checks that the pipe belongs to the SYSTEM account. Another program running as
/// the user can't create a SYSTEM-owned pipe, so it can't pose as the helper to capture a PIN typed remotely.
/// </para>
/// </summary>
public sealed class LockScreenInputClient : IDisposable
{
    /// <summary>How long to wait between attempts to reach the helper while it isn't there.</summary>
    private const long RetryMs = 500;

    /// <summary>How long to leave a helper alone that stopped taking input.</summary>
    private const long StuckRetryMs = 1_000;

    /// <summary>How long the helper has to say it accepts this program.</summary>
    private const int AcceptTimeoutMs = 1000;

    /// <summary>
    /// How long the helper may take to accept input. It normally takes it at once, but can be slow just after the PC
    /// woke up, when a PIN may be on its way to the lock screen, so it gets a while. One that's really stuck would hold
    /// up this PC's own mouse and keyboard too, so it's given up on and input goes the ordinary way.
    /// </summary>
    internal const int WriteTimeoutMs = 1_500;

    private readonly string _pipeName;
    private readonly Func<SafePipeHandle, bool> _verifyServer;
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private long _nextAttemptTicks;
    private bool _connecting;
    private bool _disposed;

    public LockScreenInputClient(string pipeName, Func<SafePipeHandle, bool>? verifyServer = null)
    {
        _pipeName = pipeName;
        _verifyServer = verifyServer ?? IsOwnedBySystem;
    }

    /// <summary>True while connected to the helper.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _pipe is { IsConnected: true };
            }
        }
    }

    /// <summary>
    /// Sends one frame to the helper. Returns false if it isn't connected (the caller then uses SendInput); a
    /// connection is then attempted in the background, so input is never held up waiting for one.
    /// </summary>
    public bool TrySend(byte[] frame)
    {
        lock (_gate)
        {
            if (_pipe is not { IsConnected: true })
            {
                ConnectInBackgroundLocked();
                return false;
            }

            try
            {
                var write = _pipe.WriteAsync(frame);
                if (write.IsCompleted)
                {
                    write.GetAwaiter().GetResult();
                    return true;
                }

                var pending = write.AsTask();
                if (pending.Wait(WriteTimeoutMs))
                {
                    return true;
                }

                _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                Log.Warn("Input helper: it stopped taking input; sending input the ordinary way until it answers again");
                ClosePipe();
                _nextAttemptTicks = Environment.TickCount64 + StuckRetryMs;
                return false;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or AggregateException)
            {
                Log.Info("Input helper: connection lost");
                ClosePipe();
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ClosePipe();
        }
    }

    /// <summary>True when the pipe was created by the service (see <see cref="IsTrustedOwner"/>).</summary>
    public static bool IsOwnedBySystem(SafePipeHandle handle) => OwnerOf(handle) is { } owner && IsTrustedOwner(owner);

    /// <summary>
    /// Owners that only the service (or something already running with full administrator rights) can produce:
    /// SYSTEM, or the Administrators group, which Windows uses as the default owner for objects SYSTEM creates.
    /// A program running as the signed-in user without elevation creates objects owned by the user's own account,
    /// so it can never pass this check.
    /// </summary>
    public static bool IsTrustedOwner(SecurityIdentifier owner) =>
        owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    private static SecurityIdentifier? OwnerOf(SafePipeHandle handle)
    {
        if (GetSecurityInfo(handle, SeKernelObject, OwnerSecurityInformation, out var owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
        {
            return null;
        }

        try
        {
            return owner == IntPtr.Zero ? null : new SecurityIdentifier(owner);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>Starts one connection attempt off the input path, unless one is under way or was made just now.</summary>
    private void ConnectInBackgroundLocked()
    {
        var now = Environment.TickCount64;
        if (_connecting || _disposed || now < _nextAttemptTicks)
        {
            return;
        }

        _connecting = true;
        _nextAttemptTicks = now + RetryMs;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var pipe = Connect();
            lock (_gate)
            {
                _connecting = false;
                if (pipe is null)
                {
                    return;
                }

                if (_disposed)
                {
                    pipe.Dispose();
                    return;
                }

                ClosePipe();
                _pipe = pipe;
            }

            Log.Info("Input helper: connected");
        });
    }

    private NamedPipeClientStream? Connect()
    {
        // Asynchronous, so waiting for the helper's answer can time out.
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(200);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            return null;
        }

        if (!_verifyServer(pipe.SafePipeHandle))
        {
            var owner = OwnerOf(pipe.SafePipeHandle)?.Value ?? "unknown";
            Log.Warn($"Input helper: the pipe isn't owned by the Ready KVM service (owner {owner}); not sending input to it");
            return GiveUp(pipe, 10_000);
        }

        // The helper only takes input from the installed copy of Ready KVM; any other copy is turned away.
        var reply = new byte[1];
        int read;
        using (var wait = new CancellationTokenSource(AcceptTimeoutMs))
        {
            try
            {
                read = pipe.ReadAsync(reply, wait.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                read = 0;
            }
        }

        if (read != 1 || reply[0] != LockScreenProtocol.Accepted)
        {
            Log.Warn("Input helper: it didn't accept this copy of Ready KVM (it only takes input from the installed copy); sending input the ordinary way");
            return GiveUp(pipe, 30_000);
        }

        return pipe;
    }

    private NamedPipeClientStream? GiveUp(NamedPipeClientStream pipe, long retryMs)
    {
        pipe.Dispose();
        lock (_gate)
        {
            _nextAttemptTicks = Environment.TickCount64 + retryMs;
        }

        return null;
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
