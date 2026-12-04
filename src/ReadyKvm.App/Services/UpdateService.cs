using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;

namespace ReadyKvm.App.Services;

/// <summary>
/// Checks GitHub for a newer Ready KVM (shortly after start, then every 12 hours) and installs it on request
/// by downloading the release installer and running it. The installer closes this app and upgrades it in place.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly ReadyKvmHost _host;
    private readonly UpdateChecker _checker;
    private Timer? _timer;
    private Version? _notified;
    private int _busy;

    public UpdateService(ReadyKvmHost host)
    {
        _host = host;
        var version = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
        _checker = new UpdateChecker(Http, version);
        Status = "Not checked yet.";
    }

    public string CurrentVersion => _checker.CurrentVersion.ToString(3);

    /// <summary>The newer release, if one was found.</summary>
    public UpdateInfo? Available { get; private set; }

    public string Status { get; private set; }

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    public event Action? Changed;

    /// <summary>A newer version was found by an automatic check (raised once per version).</summary>
    public event Action<UpdateInfo>? UpdateFound;

    public void Start() =>
        _timer = new Timer(_ => _ = CheckAsync(manual: false), null, TimeSpan.FromSeconds(20), TimeSpan.FromHours(12));

    public async Task CheckAsync(bool manual)
    {
        if ((!manual && !_host.Settings.Current.CheckForUpdates) || Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return;
        }

        var previousStatus = Status;
        SetStatus("Checking for updates…");
        UpdateInfo? found = null;
        try
        {
            found = await _checker.CheckAsync(CancellationToken.None);
            Available = found;
            SetStatus(found is null
                ? $"You have the latest version ({CurrentVersion})."
                : $"Version {found.Version.ToString(3)} is available. You have {CurrentVersion}.");
            Log.Info(found is null ? "Update check: up to date" : $"Update check: {found.Tag} is available");
        }
        catch (Exception ex)
        {
            Log.Warn($"Update check failed: {ex.Message}");
            SetStatus(manual ? "Couldn't reach GitHub to check for updates. Try again later." : previousStatus);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
            Changed?.Invoke();
        }

        if (found is not null && !manual && found.Version != _notified)
        {
            _notified = found.Version;
            UpdateFound?.Invoke(found);
        }
    }

    /// <summary>Downloads the new installer and runs it quietly (Windows asks for permission to install).</summary>
    public async Task InstallAsync()
    {
        var update = Available;
        if (update is null || Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return;
        }

        try
        {
            if (update.InstallerUrl is null)
            {
                OpenUrl(update.ReleaseUrl); // no installer attached: let the user pick from the release page
                return;
            }

            SetStatus("Downloading the update…");
            var folder = Path.Combine(Path.GetTempPath(), "ReadyKVM-Update");
            var progress = new Progress<double>(p => SetStatus($"Downloading the update… {p:P0}"));
            var installer = await _checker.DownloadInstallerAsync(update, folder, progress, CancellationToken.None);

            // Quietly: Windows asks for permission, then only the installer's progress shows. It closes Ready KVM,
            // replaces it and starts it again, so normally this app doesn't see the installer finish.
            SetStatus("Starting the installer…");
            var log = Path.Combine(folder, "setup.log");
            Log.Info($"Running {installer} to update to {update.Tag} (log: {log})");
            using var setup = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = QuietInstall.Arguments(log) })
                ?? throw new InvalidOperationException("The installer didn't start.");
            SetStatus("Installing the update. Ready KVM closes and starts again when it's done.");
            await setup.WaitForExitAsync();

            // Still running, so the installer stopped before replacing Ready KVM (or couldn't close it).
            if (QuietInstall.Problem(setup.ExitCode) is { } problem)
            {
                Log.Warn($"Update to {update.Tag}: the installer stopped with code {setup.ExitCode} (see {log})");
                SetStatus(problem);
            }
            else
            {
                Log.Warn($"Update to {update.Tag}: installed, but this copy of Ready KVM is still running");
                SetStatus("The update is installed. Quit Ready KVM and start it again to use it.");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            SetStatus("The update was cancelled.");
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            SetStatus($"The update didn't work: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
            Changed?.Invoke();
        }
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open {url}: {ex.Message}");
        }
    }

    public void Dispose() => _timer?.Dispose();

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
