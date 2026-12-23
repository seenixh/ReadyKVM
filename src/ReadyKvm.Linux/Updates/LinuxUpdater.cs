using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Gui.ViewModels;

namespace ReadyKvm.Linux.Updates;

/// <summary>
/// Updates Ready KVM on Linux from its GitHub releases: downloads the Linux package, checks it against the
/// checksum GitHub publishes, unpacks it into a private folder, and runs the new version's installer in update
/// mode. The installer replaces the program (safely, while it runs), the menu entry and the service, and
/// restarts the service. Settings, pairings and approvals are kept. It only installs when it's asked to.
/// </summary>
internal sealed class LinuxUpdater : IUpdates
{
    /// <summary>The most an unpacked package may hold (it's about 100 MB).</summary>
    internal const long MaxUnpackedBytes = 1024L * 1024 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly UpdateChecker _checker;
    private readonly string _dataDir;

    public LinuxUpdater(string dataDir)
        : this(dataDir, Http, AppInfo.ParsedVersion)
    {
    }

    internal LinuxUpdater(string dataDir, HttpClient http, Version current)
    {
        _dataDir = dataDir;
        _checker = new UpdateChecker(http, current, UpdatePackages.LinuxX64);
    }

    public string CurrentVersion => _checker.CurrentVersion.ToString(3);

    /// <summary>The newer release, or null when this is the latest version.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        var update = await _checker.CheckAsync(ct).ConfigureAwait(false);
        UpdateMemory.Change(_dataDir, m => m with { LastCheckUtc = DateTime.UtcNow });
        return update;
    }

    public UpdateMemory Memory => UpdateMemory.Load(_dataDir);

    public void Skip(string? version)
    {
        UpdateMemory.Change(_dataDir, m => m with { SkipVersion = version });
        Log.Info(version is null ? "No version is skipped any more" : $"Version {version} is skipped");
    }

    public (bool Installed, string Text)? TakeOutcome() => UpdateMemory.TakeOutcome(_dataDir, CurrentVersion);

    /// <summary>Downloads, checks and installs <paramref name="update"/>. Throws, saying why, if it can't.</summary>
    /// <param name="waits">Asked once it's downloaded: why it can't be installed right now, or null.</param>
    /// <param name="ct">Stops the download. Once the installer runs, it isn't stopped any more.</param>
    public async Task InstallAsync(UpdateInfo update, IProgress<UpdateProgress> status, Func<Task<string?>>? waits, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("This updater is for Linux.");
        }

        if (RuntimeInformation.OSArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException($"Ready KVM's Linux download is for 64-bit Intel and AMD PCs; this one is {RuntimeInformation.OSArchitecture}.");
        }

        if (update.InstallerUrl is null)
        {
            throw new InvalidOperationException($"Version {update.Version.ToString(3)} has no Linux download yet.");
        }

        var version = update.Version.ToString(3);
        var work = WorkDirectory();
        var unpacked = Path.Combine(work, "package");
        Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        TryDelete(unpacked);
        var keepDownload = false;
        try
        {
            status.Report(new UpdateProgress($"Downloading version {version}…", 0, CanCancel: true));
            var shown = -1;
            var progress = new Report(p =>
            {
                var percent = (int)(p * 100);
                if (percent > shown)
                {
                    shown = percent;
                    status.Report(new UpdateProgress($"Downloading version {version}… {percent}%", p, CanCancel: true));
                }
            });
            var tarball = await _checker.DownloadInstallerAsync(update, work, progress, ct).ConfigureAwait(false);
            if (waits is not null && await waits().ConfigureAwait(false) is { } reason)
            {
                keepDownload = true;
                throw new UpdateWaitsException(reason);
            }

            ct.ThrowIfCancellationRequested();
            status.Report(new UpdateProgress("Unpacking the update…"));
            var package = Unpack(tarball, unpacked);

            status.Report(new UpdateProgress($"Installing version {version}…"));
            Log.Info($"Updating to {update.Tag} from {update.InstallerName}");
            UpdateMemory.Change(_dataDir, m => m with { Installing = version });
            try
            {
                await RunInstallerAsync(package, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                UpdateMemory.Change(_dataDir, m => m with { Installing = null }); // it's said right here
                throw;
            }

            Log.Info($"Updated to {update.Tag}");
        }
        finally
        {
            TryDelete(keepDownload ? unpacked : work);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned up next time.
        }
    }

    /// <summary>Reports at once, in order (Progress&lt;T&gt; may report late, over what came after it).</summary>
    private sealed class Report(Action<double> report) : IProgress<double>
    {
        void IProgress<double>.Report(double value) => report(value);
    }

    /// <summary>
    /// Unpacks a Linux package (ReadyKVM-x.y.z-linux-x64/...) and returns its folder. Only plain files and folders
    /// inside that one folder are accepted, so a damaged or tampered package can't write anywhere else.
    /// </summary>
    internal static string Unpack(string tarball, string destination)
    {
        Directory.CreateDirectory(destination);
        string? top = null;
        long total = 0;
        using var file = File.OpenRead(tarball);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name.Replace('\\', '/').TrimEnd('/');
            var parts = name.Split('/');
            if (name.Length == 0 || name.StartsWith('/') || parts.Any(p => p is "" or "." or ".."))
            {
                throw new InvalidDataException($"The update has a file with an unsafe name ({entry.Name}).");
            }

            top ??= parts[0];
            if (parts[0] != top || !top.StartsWith("ReadyKVM-", StringComparison.Ordinal))
            {
                throw new InvalidDataException("The update isn't laid out like a Ready KVM download.");
            }

            var path = Path.Combine([destination, .. parts]);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    break;

                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    total += entry.Length;
                    if (total > MaxUnpackedBytes)
                    {
                        throw new InvalidDataException("The update is far bigger than expected.");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: false);
                    if (!OperatingSystem.IsWindows())
                    {
                        // Keep the program and the installer runnable, but nothing more than the owner's own rights.
                        File.SetUnixFileMode(path, (entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0
                            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                            : UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }

                    break;

                default:
                    throw new InvalidDataException($"The update has an unexpected kind of file ({entry.Name}).");
            }
        }

        var package = top is null ? null : Path.Combine(destination, top);
        if (package is null || !File.Exists(Path.Combine(package, "install.sh")) || !File.Exists(Path.Combine(package, "readykvm")))
        {
            throw new InvalidDataException("The update is missing the Ready KVM program or its installer.");
        }

        return package;
    }

    /// <summary>~/.cache/readykvm/update: private to this user, and not shared like /tmp.</summary>
    private static string WorkDirectory()
    {
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrEmpty(cache))
        {
            cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        }

        return Path.Combine(cache, "readykvm", "update");
    }

    private static async Task RunInstallerAsync(string package, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = package,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // nothing to answer: it must never wait for input
        };
        start.ArgumentList.Add(Path.Combine(package, "install.sh"));
        start.ArgumentList.Add("--update");

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The installer didn't start.");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The installer didn't finish within 3 minutes.");
        }

        var text = (await output.ConfigureAwait(false)).Trim();
        var problems = (await errors.ConfigureAwait(false)).Trim();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Log.Info($"Installer: {line}");
        }

        if (process.ExitCode != 0)
        {
            var last = (problems.Length > 0 ? problems : text).Split('\n').LastOrDefault()?.Trim();
            throw new InvalidOperationException($"The installer stopped with an error{(string.IsNullOrEmpty(last) ? "." : $": {last}")}");
        }
    }
}
