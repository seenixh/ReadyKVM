using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Linux;

/// <summary>
/// What happens to an error nothing else caught. While Ready KVM runs, the error is written to its log with all its
/// details (the process then ends, and systemd starts it again). While it's stopping, something still finishing its
/// work can trip over a part that was already shut down: that is logged too, and the process then ends normally
/// instead of crashing. A crash made the desktop show a crash report (KDE did at every update).
/// </summary>
internal static class CrashGuard
{
    private static int _installed;
    private static volatile bool _stopping;

    /// <summary>Set once Ready KVM has been asked to stop.</summary>
    public static bool Stopping
    {
        get => _stopping;
        set => _stopping = value;
    }

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Handle(e.ExceptionObject as Exception, Stopping, Environment.Exit);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error("Something in the background failed", e.Exception);
                e.SetObserved();
            };
        }
    }

    /// <summary>
    /// Logs the error and, while stopping, ends the process normally (exit code 0) before .NET aborts it. Returns
    /// what was logged.
    /// </summary>
    internal static string Handle(Exception? error, bool stopping, Action<int> exit)
    {
        var details = error?.ToString() ?? "(no details)";
        if (stopping)
        {
            var line = $"While stopping, something still running failed (Ready KVM stops anyway): {details}";
            Log.Warn(line);
            Log.Flush(TimeSpan.FromSeconds(1));
            exit(0);
            return line;
        }

        var problem = $"Ready KVM stopped on an unexpected error: {details}";
        Log.Error(problem);
        Log.Flush(TimeSpan.FromSeconds(2));
        return problem;
    }
}
