using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows.LockScreen;

namespace ReadyKvm.App.Services;

/// <summary>
/// The "Ready KVM input helper" Windows service. While someone is signed in, it runs the helper in their session
/// (see <see cref="LockScreenAgent"/>), so input from other PCs reaches the lock screen, UAC prompts and windows
/// running as administrator. On sign-out it stops it.
/// </summary>
internal sealed class LockScreenService : ServiceBase
{
    private readonly Dictionary<int, int> _helpers = new(); // session id -> helper process id
    private readonly object _gate = new();

    public LockScreenService()
    {
        ServiceName = ServiceSetup.ServiceName;
        CanHandleSessionChangeEvent = true;
        CanStop = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        var logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ready KVM", "logs");
        Log.Initialize(logFolder, "service.log");
        Log.Info("Service started");

        // Someone may already be signed in (for example the service was just installed, updated or restarted).
        var console = WTSGetActiveConsoleSessionId();
        if (console != 0xFFFFFFFF && SessionInfo.IsSignedIn((int)console))
        {
            StartHelper((int)console);
        }
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        switch (change.Reason)
        {
            // Signing in, and (in case the helper stopped) any later sign of the session being used.
            case SessionChangeReason.SessionLogon:
            case SessionChangeReason.SessionLock:
            case SessionChangeReason.SessionUnlock:
            case SessionChangeReason.ConsoleConnect:
                StartHelper(change.SessionId);
                break;
            case SessionChangeReason.SessionLogoff:
                StopHelper(change.SessionId);
                break;
        }
    }

    protected override void OnStop()
    {
        lock (_gate)
        {
            foreach (var session in _helpers.Keys.ToList())
            {
                StopHelper(session);
            }
        }

        Log.Info("Service stopped");
        Log.Flush(TimeSpan.FromSeconds(1));
    }

    private void StartHelper(int session)
    {
        lock (_gate)
        {
            if (_helpers.TryGetValue(session, out var existing) && IsRunning(existing))
            {
                return;
            }

            try
            {
                var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");
                var pid = SessionLauncher.StartOnSecureDesktop(session, exe, "--secure-agent");
                _helpers[session] = pid;
                Log.Info($"Session {session}: started the input helper (process {pid})");
            }
            catch (Exception ex)
            {
                Log.Error($"Could not start the input helper in session {session}", ex);
            }
        }
    }

    private void StopHelper(int session)
    {
        lock (_gate)
        {
            if (!_helpers.Remove(session, out var pid))
            {
                return;
            }

            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
                Log.Info($"Session {session}: stopped the input helper");
            }
            catch (ArgumentException)
            {
                // Already exited on its own after signing out.
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not stop the input helper {pid}: {ex.Message}");
            }
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
}
