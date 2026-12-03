using System.Diagnostics;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.AutoDisable;

/// <summary>An app with a visible window, offered in the "add from running apps" picker.</summary>
public sealed record RunningApp(string ExeName, string DisplayName, string? ExecutablePath, string WindowTitle);

/// <summary>
/// Watches for apps on the auto-disable list (typically games). While one is running (or focused, per rule),
/// sharing is paused on this PC: the input hooks are removed and other PCs skip it.
/// </summary>
public sealed class AppWatcher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1500);

    private readonly Func<AppSettings> _settings;
    private readonly Func<string?> _foregroundExe;
    private Timer? _timer;
    private string? _activeRule;
    private int _ticking;

    /// <param name="foregroundExe">File name of the app in the foreground (from the platform), or null if unknown.</param>
    public AppWatcher(Func<AppSettings> settings, Func<string?> foregroundExe)
    {
        _settings = settings;
        _foregroundExe = foregroundExe;
    }

    /// <summary>Display name of the rule currently pausing sharing, or null.</summary>
    public string? ActiveRule => Volatile.Read(ref _activeRule);

    /// <summary>Raised with the matching rule's name when sharing should pause, or null when it can resume.</summary>
    public event Action<string?>? Changed;

    public void Start() => _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, Interval);

    public void EvaluateNow() => ThreadPool.QueueUserWorkItem(_ => Tick());

    public void Dispose() => _timer?.Dispose();

    public static string NormalizeExe(string name)
    {
        var file = Path.GetFileName(name.Trim()).ToLowerInvariant();
        return file.EndsWith(".exe", StringComparison.Ordinal) ? file : file + ".exe";
    }

    /// <summary>Returns the display name of the first enabled rule that matches, or null.</summary>
    public static string? Evaluate(IEnumerable<DisableRule> rules, IReadOnlySet<string> runningExes, string? foregroundExe)
    {
        foreach (var rule in rules)
        {
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.ExeName))
            {
                continue;
            }

            var exe = NormalizeExe(rule.ExeName);
            var matches = rule.Trigger == DisableTrigger.WhileRunning
                ? runningExes.Contains(exe)
                : string.Equals(foregroundExe, exe, StringComparison.OrdinalIgnoreCase);
            if (matches)
            {
                return string.IsNullOrWhiteSpace(rule.DisplayName) ? rule.ExeName : rule.DisplayName;
            }
        }

        return null;
    }

    public static IReadOnlyList<RunningApp> ListRunningApps()
    {
        var self = Environment.ProcessId;
        var apps = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == self || process.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(process.MainWindowTitle))
                    {
                        continue;
                    }

                    var exe = NormalizeExe(process.ProcessName);
                    if (apps.ContainsKey(exe))
                    {
                        continue;
                    }

                    string? path = null;
                    string display = process.ProcessName;
                    try
                    {
                        path = process.MainModule?.FileName;
                        var description = process.MainModule?.FileVersionInfo.FileDescription;
                        if (!string.IsNullOrWhiteSpace(description))
                        {
                            display = description!;
                        }
                    }
                    catch
                    {
                        // Elevated or protected processes do not expose their module.
                    }

                    apps[exe] = new RunningApp(exe, display, path, process.MainWindowTitle);
                }
                catch
                {
                    // The process exited while we looked at it.
                }
            }
        }

        return apps.Values.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0)
        {
            return;
        }

        try
        {
            var settings = _settings();
            string? match = null;
            if (settings.AutoDisableEnabled && settings.DisableRules.Any(r => r.Enabled))
            {
                var needsRunning = settings.DisableRules.Any(r => r.Enabled && r.Trigger == DisableTrigger.WhileRunning);
                var running = needsRunning ? RunningExeNames() : (IReadOnlySet<string>)new HashSet<string>();
                match = Evaluate(settings.DisableRules, running, _foregroundExe());
            }

            if (match != _activeRule)
            {
                Volatile.Write(ref _activeRule, match);
                Log.Info(match is null ? "Auto-disable: no listed app running" : $"Auto-disable: {match} detected");
                Changed?.Invoke(match);
            }
        }
        catch (Exception ex)
        {
            Log.Error("App watcher failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private static HashSet<string> RunningExeNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    names.Add(process.ProcessName + ".exe");
                }
                catch (InvalidOperationException)
                {
                    // Exited.
                }
            }
        }

        return names;
    }
}
