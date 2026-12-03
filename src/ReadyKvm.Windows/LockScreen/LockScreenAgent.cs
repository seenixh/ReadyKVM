using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows.Input;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>
/// The lock-screen helper ("ReadyKVM.exe --secure-agent"). The Ready KVM service starts it as SYSTEM in the
/// locked user's session, on the secure desktop where the lock screen lives, because only a program there may
/// send input to it.
/// <para>Safety rules:</para>
/// <list type="bullet">
/// <item>It only replays input while the session is locked, so it can never act on UAC prompts or an
/// unlocked desktop. It exits once the session is unlocked.</item>
/// <item>It only accepts input from Ready KVM itself: the same program file, running in the same session.</item>
/// <item>Its pipe is owned by SYSTEM and only the signed-in user may connect.</item>
/// </list>
/// </summary>
public static class LockScreenAgent
{
    public static int Run()
    {
        var logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ready KVM", "logs");
        Log.Initialize(logFolder, "lockscreen-helper.log");

        var session = SessionInfo.CurrentSessionId;
        var exe = Environment.ProcessPath ?? string.Empty;
        Log.Info($"Lock screen helper started in session {session}");

        // Leave as soon as the session is unlocked (the service also stops it then).
        var watchdog = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(2000);
                if (SessionInfo.IsLocked(session) == false)
                {
                    Log.Info("Lock screen helper: session unlocked, exiting");
                    Log.Flush(TimeSpan.FromSeconds(1));
                    Environment.Exit(0);
                }
            }
        }) { IsBackground = true, Name = "Unlock watchdog" };
        watchdog.Start();

        var server = new LockScreenPipeServer(
            LockScreenProtocol.PipeName(session),
            () => BuildSecurity(session),
            client => IsReadyKvmClient(client, exe, session),
            new SecureDesktopInput(new InputInjector()),
            () => SessionInfo.IsLocked(session) == true);

        // A fresh thread with no windows, so it can attach to whichever desktop currently receives input.
        var exitCode = 0;
        var worker = new Thread(() =>
        {
            try
            {
                server.Run(CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Error("Lock screen helper stopped", ex);
                exitCode = 1;
            }
        }) { Name = "Lock screen input" };
        worker.Start();
        worker.Join();
        Log.Flush(TimeSpan.FromSeconds(1));
        return exitCode;
    }

    private static PipeSecurity BuildSecurity(int session)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();

        // Objects created by SYSTEM are owned by the Administrators group unless an owner is given,
        // so set SYSTEM explicitly: Ready KVM checks the owner before sending anything.
        security.SetOwner(system);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        var user = SessionInfo.UserSid(session) ?? new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>The connecting program must be this same ReadyKVM.exe, running in the locked session.</summary>
    private static bool IsReadyKvmClient(NamedPipeServerStream server, string expectedExe, int session)
    {
        if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var pid)
            || !ProcessIdToSessionId(pid, out var clientSession)
            || clientSession != session)
        {
            return false;
        }

        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            var length = buffer.Capacity;
            return QueryFullProcessImageNameW(process, 0, buffer, ref length)
                && string.Equals(Path.GetFullPath(buffer.ToString()), Path.GetFullPath(expectedExe), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>Sends input on whichever desktop is receiving input (the lock screen while locked).</summary>
    private sealed class SecureDesktopInput(InputInjector injector) : ILockScreenInputTarget
    {
        private IntPtr _desktop;
        private long _attachedAt;

        public void MoveTo(int x, int y)
        {
            Attach();
            injector.MoveTo(x, y);
        }

        public void Button(MouseButton button, bool down)
        {
            Attach();
            injector.SendButtonRaw(button, down);
        }

        public void Wheel(int delta, bool horizontal)
        {
            Attach();
            injector.Wheel(delta, horizontal);
        }

        public void Key(ushort vk, ushort scan, bool extended, bool up)
        {
            Attach();
            injector.Key(vk, scan, extended, up);
        }

        private void Attach()
        {
            var now = Environment.TickCount64;
            if (_desktop != IntPtr.Zero && now - _attachedAt < 1000)
            {
                return;
            }

            _attachedAt = now;
            var desktop = OpenInputDesktop(0, false, MaximumAllowed);
            if (desktop == IntPtr.Zero)
            {
                return;
            }

            if (SetThreadDesktop(desktop))
            {
                if (_desktop != IntPtr.Zero && _desktop != desktop)
                {
                    CloseDesktop(_desktop);
                }

                _desktop = desktop;
            }
            else
            {
                CloseDesktop(desktop);
            }
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MaximumAllowed = 0x02000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out int sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);
}
