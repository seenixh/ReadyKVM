using System.IO.Pipes;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>
/// The lock-screen helper's end of the channel: accepts one verified client at a time and replays its input
/// frames onto <see cref="ILockScreenInputTarget"/>, but only while <c>allowInput</c> says so (the PC is locked).
/// </summary>
public sealed class LockScreenPipeServer
{
    private readonly string _pipeName;
    private readonly Func<PipeSecurity?> _security;
    private readonly Func<NamedPipeServerStream, bool> _verifyClient;
    private readonly ILockScreenInputTarget _target;
    private readonly Func<bool> _allowInput;

    public LockScreenPipeServer(
        string pipeName,
        Func<PipeSecurity?> security,
        Func<NamedPipeServerStream, bool> verifyClient,
        ILockScreenInputTarget target,
        Func<bool> allowInput)
    {
        _pipeName = pipeName;
        _security = security;
        _verifyClient = verifyClient;
        _target = target;
        _allowInput = allowInput;
    }

    /// <summary>Serves clients until cancelled. Throws if the pipe name is already taken by someone else.</summary>
    public void Run(CancellationToken ct)
    {
        var frame = new byte[LockScreenProtocol.FrameSize];
        while (!ct.IsCancellationRequested)
        {
            // FirstPipeInstance: if another program already created this pipe name, refuse to run rather than share it.
            var security = _security();
            using var server = security is null
                ? new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance)
                : NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance, 0, 0, security);

            try
            {
                server.WaitForConnectionAsync(ct).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!_verifyClient(server))
            {
                Log.Warn("Lock screen helper: refused a connection from a program that isn't Ready KVM");
                continue;
            }

            Log.Info("Lock screen helper: Ready KVM connected");
            try
            {
                while (!ct.IsCancellationRequested && server.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
                {
                    if (_allowInput())
                    {
                        LockScreenProtocol.Apply(frame, _target);
                    }
                }
            }
            catch (IOException)
            {
                // Client went away; wait for the next one.
            }
        }
    }
}
