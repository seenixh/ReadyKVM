using System.IO.Pipes;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>
/// The input helper's end of the channel: accepts one verified client at a time and replays its input frames
/// onto <see cref="ILockScreenInputTarget"/>.
/// </summary>
public sealed class LockScreenPipeServer
{
    /// <summary>ERROR_NO_DATA: a program connected and left again before the pipe started waiting for one.</summary>
    private const int ClientAlreadyGone = unchecked((int)0x800700E8);

    private readonly string _pipeName;
    private readonly Func<PipeSecurity?> _security;
    private readonly Func<NamedPipeServerStream, bool> _verifyClient;
    private readonly ILockScreenInputTarget _target;

    public LockScreenPipeServer(
        string pipeName,
        Func<PipeSecurity?> security,
        Func<NamedPipeServerStream, bool> verifyClient,
        ILockScreenInputTarget target)
    {
        _pipeName = pipeName;
        _security = security;
        _verifyClient = verifyClient;
        _target = target;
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
            catch (IOException ex) when (ex.HResult == ClientAlreadyGone)
            {
                continue;
            }

            if (!_verifyClient(server))
            {
                Log.Warn("Input helper: refused a connection from a program that isn't Ready KVM");
                continue;
            }

            Log.Info("Input helper: Ready KVM connected");
            try
            {
                server.WriteByte(LockScreenProtocol.Accepted);
                while (!ct.IsCancellationRequested && server.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
                {
                    LockScreenProtocol.Apply(frame, _target);
                }
            }
            catch (IOException)
            {
                // Client went away; wait for the next one.
            }
        }
    }
}
