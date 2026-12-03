using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows.LockScreen;

namespace ReadyKvm.App.Services;

/// <summary>
/// The "Ready KVM lock screen helper" Windows service. It does nothing while PCs are unlocked. When a
/// signed-in session locks, it starts the helper on that session's lock screen; on unlock or sign-out it stops it.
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

        // A session may already be locked (for example the service was just installed or restarted).
        var console = WTSGetActiveConsoleSessionId();
        if (console != 0xFFFFFFFF && SessionInfo.IsLocked((int)console) == true)
        {
            StartHelper((int)console);
        }
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        switch (change.Reason)
        {
            case SessionChangeReason.SessionLock:
                StartHelper(change.SessionId);
                break;
            case SessionChangeReason.SessionUnlock:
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
                Log.Info($"Session {session} locked: started lock screen helper (process {pid})");
            }
            catch (Exception ex)
            {
                Log.Error($"Could not start the lock screen helper in session {session}", ex);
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
                Log.Info($"Session {session}: stopped lock screen helper");
            }
            catch (ArgumentException)
            {
                // Already exited on its own after the unlock.
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not stop lock screen helper {pid}: {ex.Message}");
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
