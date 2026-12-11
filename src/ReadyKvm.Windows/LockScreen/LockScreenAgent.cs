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
/// The input helper ("ReadyKVM.exe --secure-agent"). The Ready KVM service starts it as SYSTEM in the session of
/// whoever is signed in. Input from other PCs goes through it, because only a program like it may send input to
/// the lock screen, to UAC prompts (both on Windows' secure desktop) and to windows running as administrator.
/// Programs running as the user are turned away from all three.
/// <para>Safety rules:</para>
/// <list type="bullet">
/// <item>It only accepts input from Ready KVM itself: the same program file, running in the same session.</item>
/// <item>Its pipe is owned by SYSTEM and only the signed-in user may connect.</item>
/// <item>It runs only while the service is installed (the switch in Settings), and exits when the user signs out.</item>
/// </list>
/// </summary>
public static class LockScreenAgent
{
    /// <summary>How often to check which desktop receives input (the UAC prompt's secure desktop comes and goes).</summary>
    private const long DesktopCheckMs = 200;

    public static int Run()
    {
        var logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ready KVM", "logs");
        Log.Initialize(logFolder, "lockscreen-helper.log");

        var session = SessionInfo.CurrentSessionId;
        var exe = Environment.ProcessPath ?? string.Empty;
        Log.Info($"Input helper started in session {session}");

        // Leave once nobody is signed in to the session any more (the service also stops it then).
        var watchdog = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(2000);
                if (!SessionInfo.IsSignedIn(session))
                {
                    Log.Info("Input helper: signed out, exiting");
                    Log.Flush(TimeSpan.FromSeconds(1));
                    Environment.Exit(0);
                }
            }
        }) { IsBackground = true, Name = "Sign-out watchdog" };
        watchdog.Start();

        var server = new LockScreenPipeServer(
            LockScreenProtocol.PipeName(session),
            () => BuildSecurity(session),
            client => IsReadyKvmClient(client, exe, session),
            new SecureDesktopInput(new InputInjector()));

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
                Log.Error("Input helper stopped", ex);
                exitCode = 1;
            }
        }) { Name = "Input helper" };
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

    /// <summary>
    /// Sends input on whichever desktop is receiving input: the user's desktop, or the secure desktop while the
    /// lock screen or a UAC prompt shows.
    /// </summary>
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
            if (_desktop != IntPtr.Zero && now - _attachedAt < DesktopCheckMs)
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
