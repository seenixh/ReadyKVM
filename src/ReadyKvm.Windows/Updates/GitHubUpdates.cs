using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace ReadyKvm.Windows.Updates;

// Ready KVM for Windows: the Updates card's checks, download and Setup (ported from Ready Data Backup). The Linux
// updater keeps using ReadyKvm.Core.Updates.UpdateChecker.

/// <summary>Where the project lives.</summary>
public static class ProjectLinks
{
    public const string RepositoryUrl = "https://github.com/seenixh/ReadyKVM";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    public const string IssuesUrl = RepositoryUrl + "/issues";
    public const string LatestReleaseApi = "https://api.github.com/repos/seenixh/ReadyKVM/releases/latest";

    /// <summary>The Windows installer in a release (ReadyKVM-Setup-1.2.3.exe), with a .sha256 next to it from 0.9.0 on.</summary>
    public const string InstallerPrefix = "ReadyKVM-Setup-";

    /// <summary>The product name in the installer's file details, checked before it's run.</summary>
    public const string ProductName = "Ready KVM";

    /// <summary>
    /// A test copy: one started with --profile (which sets READYKVM_PROFILE for itself, so Setup and the copy Setup
    /// opens again stay test copies).
    /// </summary>
    public static bool IsTestCopy => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("READYKVM_PROFILE"));

    /// <summary>
    /// Test hooks: releases from READYKVM_UPDATE_URL (<see cref="TestFeed"/>, which may be on this PC) and test steps
    /// (<see cref="TestSetting"/>). Only in a test copy that isn't running as administrator, so the environment can
    /// never steer an elevated Ready KVM.
    /// </summary>
    private static bool TestHooks => IsTestCopy && !IsElevated;

    /// <summary>This process runs as administrator.</summary>
    public static bool IsElevated => Elevated.Value;

    private static readonly Lazy<bool> Elevated = new(() =>
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return true; } // unknown: no test hooks
    });

    public static string? TestFeed =>
        TestHooks && Environment.GetEnvironmentVariable("READYKVM_UPDATE_URL") is { Length: > 0 } url ? url : null;

    /// <summary>A test copy's test steps (READYKVM_TEST_*): see <see cref="TestHooks"/>.</summary>
    public static string? TestSetting(string name) =>
        TestHooks && Environment.GetEnvironmentVariable("READYKVM_TEST_" + name) is { Length: > 0 } v ? v : null;
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256);

public sealed record ReleaseInfo(Version Version, string Tag, string Name, string PageUrl, DateTimeOffset? PublishedUtc,
    IReadOnlyList<ReleaseAsset> Assets, string Notes = "")
{
    public string VersionText => GitHubUpdates.Format(Version);

    /// <summary>The installer whose name starts with <paramref name="prefix"/> (e.g. ReadyKVM-Setup-).</summary>
    public ReleaseAsset? Installer(string prefix) => Assets.FirstOrDefault(a =>
        a.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    public ReleaseAsset? ChecksumFor(ReleaseAsset installer) =>
        Assets.FirstOrDefault(a => a.Name.Equals(installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
}

public enum UpdateCheckOutcome { UpToDate, UpdateAvailable, NoReleases, Failed }

public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, ReleaseInfo? Release = null, string? Error = null);

/// <summary>
/// Checks GitHub Releases for a newer version, downloads its installer and verifies it against the SHA-256 checksum
/// published next to it (and GitHub's own digest of the file, when it reports one). The check is an anonymous
/// request to the public GitHub API: nothing about you or your PCs is sent.
/// </summary>
public sealed class GitHubUpdates
{
    private readonly HttpClient _http;

    /// <param name="installerPrefixes">The installers that can update this product, in order of preference.</param>
    public GitHubUpdates(string product, string currentVersion, params string[] installerPrefixes)
    {
        if (installerPrefixes.Length == 0) throw new ArgumentException("Name at least one installer.", nameof(installerPrefixes));
        CurrentVersion = currentVersion;
        InstallerPrefixes = installerPrefixes;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{product}-Updater/{Format(ParseVersion(currentVersion) ?? new Version(0, 0))}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public string CurrentVersion { get; }
    public IReadOnlyList<string> InstallerPrefixes { get; }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.GetAsync(ProjectLinks.TestFeed ?? ProjectLinks.LatestReleaseApi, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(UpdateCheckOutcome.NoReleases);
            if (!response.IsSuccessStatusCode)
                return new(UpdateCheckOutcome.Failed, Error: $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            var release = Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (release == null) return new(UpdateCheckOutcome.Failed, Error: "GitHub's answer didn't name a version.");
            return IsNewer(release.Version, CurrentVersion)
                ? new(UpdateCheckOutcome.UpdateAvailable, release)
                : new(UpdateCheckOutcome.UpToDate, release);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return new(UpdateCheckOutcome.Failed, Error: "Couldn't reach GitHub. Check the internet connection and try again.");
        }
    }

    /// <summary>The first of this product's installers that <paramref name="release"/> has.</summary>
    public ReleaseAsset? InstallerIn(ReleaseInfo release) =>
        InstallerPrefixes.Select(release.Installer).FirstOrDefault(a => a != null);

    /// <summary>Where installers are downloaded: %TEMP%\ReadyKVM-Update (a test copy passes a folder of its own).</summary>
    public static string DefaultDownloadFolder => Path.Combine(Path.GetTempPath(), "ReadyKVM-Update");

    /// <summary>
    /// Downloads this product's installer from <paramref name="release"/> into <paramref name="folder"/> (by default
    /// <see cref="DefaultDownloadFolder"/>) and verifies it: its size, the SHA-256 checksum published next to it and the
    /// one GitHub reports for it, that it's this product's installer and that it's newer than this version. One downloaded
    /// and verified before is used again. Returns the path of the verified file; throws with a readable message otherwise.
    /// </summary>
    public async Task<string> DownloadInstallerAsync(ReleaseInfo release, IProgress<double>? progress, CancellationToken ct = default,
        string? folder = null)
    {
        var asset = InstallerIn(release)
                    ?? throw new InvalidOperationException($"Version {release.VersionText} has no installer to download. Get it from {release.PageUrl}");
        var checksum = release.ChecksumFor(asset);
        if (checksum == null && asset.Sha256 == null)
            throw new InvalidOperationException($"Version {release.VersionText} has no checksum for its installer, so it can't be verified. Get it from {release.PageUrl}");
        string? published = null;
        if (checksum != null)
            published = ParseSha256(await _http.GetStringAsync(checksum.DownloadUrl, ct))
                        ?? throw new InvalidOperationException("The installer's checksum file couldn't be read. Try again later.");

        folder ??= DefaultDownloadFolder;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(asset.Name));
        var product = ProjectLinks.ProductName;

        // Downloaded and verified before (Download and install clicked again).
        if (File.Exists(path))
        {
            try
            {
                await VerifyAsync(path, asset, published, ct);
                CheckInstallerFile(path, product, CurrentVersion);
                progress?.Report(1);
                return path;
            }
            catch (InvalidOperationException) { TryDelete(path); }
        }
        foreach (var old in Directory.EnumerateFiles(folder))
            if (!old.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                (old.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || old.EndsWith(".part", StringComparison.OrdinalIgnoreCase)))
                TryDelete(old); // (in use: an installer still running)

        // Into a file of this process's own, moved into place once it's complete and verified.
        var part = $"{path}.{Environment.ProcessId}.part";
        try
        {
            using (var response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? asset.Size;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                }
            }
            await VerifyAsync(part, asset, published, ct);
            File.Move(part, path, overwrite: true);
            CheckInstallerFile(path, product, CurrentVersion);
        }
        catch
        {
            TryDelete(part);
            TryDelete(path);
            throw;
        }
        return path;
    }

    private static async Task VerifyAsync(string file, ReleaseAsset asset, string? published, CancellationToken ct)
    {
        if (asset.Size > 0 && new FileInfo(file).Length != asset.Size)
            throw new InvalidOperationException("The download was incomplete. Try again.");
        string actual;
        await using (var stream = File.OpenRead(file)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (published != null && !string.Equals(published, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The downloaded installer didn't match its published checksum, so it wasn't run.");
        if (asset.Sha256 != null && !string.Equals(asset.Sha256, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The downloaded installer didn't match the checksum GitHub reports for it, so it wasn't run.");
    }

    /// <summary>
    /// Throws unless the file's details name <paramref name="product"/> (Inno Setup pads them with spaces) and a version
    /// newer than <paramref name="currentVersion"/>.
    /// </summary>
    public static void CheckInstallerFile(string path, string product, string currentVersion)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (!string.Equals(info.ProductName?.Trim(), product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The download isn't the {product} installer, so it wasn't run.");
        var version = ParseVersion(info.FileVersion) ?? ParseVersion(info.ProductVersion);
        if (version == null || !IsNewer(version, currentVersion))
            throw new InvalidOperationException("The downloaded installer isn't newer than this version, so it wasn't run.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* in use, or gone already */ }
    }

    /// <summary>
    /// Starts a downloaded installer after Download and install: no wizard, just its progress (after Windows'
    /// administrator prompt), and its log next to it (<see cref="SetupLogPath"/>). /UPDATE=click and /UPDATEPID tell
    /// Setup to wait for this app to close and to open it again afterwards, on its Updates card, whether or not the
    /// update went in. Returns null if the administrator prompt was declined.
    /// </summary>
    public static Process? StartInstaller(string path, string extraArguments = "")
    {
        var log = SetupLogPath(path);
        try
        {
            return Process.Start(new ProcessStartInfo(path,
                $"/SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /LOG=\"{log}\" /UPDATE=click /UPDATEPID={Environment.ProcessId} {extraArguments}".Trim())
            {
                UseShellExecute = true,
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null; // ERROR_CANCELLED: "No" at the UAC prompt
        }
    }

    public static string SetupLogPath(string installerPath) => Path.ChangeExtension(installerPath, ".log");

    /// <summary>What an Inno Setup exit code means, for a message when an update didn't install.</summary>
    public static string DescribeSetupExit(int code) => code switch
    {
        0 => "Setup finished.",
        2 or 5 => "Setup was canceled.",
        7 => "Setup stopped before installing. Nothing was changed.",
        _ => $"Setup stopped with code {code}.",
    };

    /// <summary>
    /// <see cref="DescribeSetupExit"/>, plus the reason Setup gave when it stopped before installing (code 7), read from
    /// its log.
    /// </summary>
    public static string DescribeSetupExit(int code, string installerPath)
    {
        var text = DescribeSetupExit(code);
        if (code is not (7 or 8)) return text;
        try
        {
            var reason = SetupStopReason(File.ReadAllLines(SetupLogPath(installerPath)));
            return reason == null ? text : $"Setup stopped before installing, so nothing was changed. {reason}";
        }
        catch (IOException) { return text; }
        catch (UnauthorizedAccessException) { return text; }
    }

    /// <summary>
    /// The message after "PrepareToInstall failed:" in an Inno Setup log (it may go on over several lines, which
    /// have no time stamp), joined into one line; null if there is none.
    /// </summary>
    public static string? SetupStopReason(IEnumerable<string> logLines)
    {
        const string marker = "PrepareToInstall failed:";
        List<string>? parts = null;
        foreach (var line in logLines)
        {
            if (LogTimeStamp.IsMatch(line))
            {
                if (parts != null) break;
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0) parts = [line[(at + marker.Length)..].Trim()];
            }
            else if (parts != null && line.Trim().Length > 0)
            {
                parts.Add(line.Trim());
            }
        }
        var text = parts == null ? null : string.Join(" ", parts.Where(p => p.Length > 0));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // ---- Parsing (public for tests) --------------------------------------------------------------------

    /// <summary>The start of an Inno Setup log line: "2026-12-05 10:11:12.345".</summary>
    private static readonly System.Text.RegularExpressions.Regex LogTimeStamp =
        new(@"^﻿?\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = Str(root, "tag_name");
        var version = ParseVersion(tag);
        if (version == null) return null;
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var name = Str(a, "name");
                var url = Str(a, "browser_download_url");
                if (string.IsNullOrEmpty(name) || !IsAllowedUrl(url)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Str(a, "digest");
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? ParseSha256(digest[7..]) : null;
                assets.Add(new ReleaseAsset(name, url!, size, sha));
            }
        }
        var page = Str(root, "html_url");
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var d) ? d : null;
        return new ReleaseInfo(version, tag!, Str(root, "name") ?? tag!, IsGitHubUrl(page) ? page! : ProjectLinks.ReleasesUrl, published, assets,
            Str(root, "body") ?? "");
    }

    /// <summary>"v1.2.3", "1.2", "1.2.3-beta" → 1.2.3.0 style versions; null if there's no number.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var end = t.IndexOfAny(['-', '+', ' ']);
        if (end >= 0) t = t[..end];
        if (!Version.TryParse(t.Contains('.') ? t : t + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    public static bool IsNewer(Version candidate, string current) =>
        ParseVersion(current) is not { } now || ParseVersion(candidate.ToString())! > now;

    /// <summary>1.2.0.0 → "1.2.0"; 1.2.3.4 → "1.2.3.4".</summary>
    public static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    /// <summary>The first 64-character hex string in a .sha256 file ("hash  file.exe" or just the hash).</summary>
    public static string? ParseSha256(string? text)
    {
        if (text == null) return null;
        foreach (var part in text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries))
            if (part.Length == 64 && part.All(Uri.IsHexDigit)) return part.ToLowerInvariant();
        return null;
    }

    /// <summary>Downloads come from GitHub (a test copy reading a test feed: also from this PC).</summary>
    private static bool IsAllowedUrl(string? url) =>
        IsGitHubUrl(url) || ProjectLinks.TestFeed != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback;

    private static bool IsGitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- Release notes -----------------------------------------------------------------------------

    /// <summary>
    /// A release's notes (GitHub Markdown) as plain text for the Updates card: headings, bold, code marks and quote
    /// marks dropped, links as their text, bullets as "•", table rows as "• a — b".
    /// </summary>
    public static string NotesToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var sb = new System.Text.StringBuilder();
        var lines = markdown.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (TableSeparator.IsMatch(line)) continue;
            bool isTableRow = line.TrimStart().StartsWith('|');
            // A table's header row: the line right before its |---| separator.
            if (isTableRow && i + 1 < lines.Length && TableSeparator.IsMatch(lines[i + 1])) continue;
            if (isTableRow)
                line = "• " + string.Join(" — ", line.Trim().Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0));
            line = Heading.Replace(line, "");
            line = Bullet.Replace(line, "$1• ");
            line = MarkdownLink.Replace(line, "$1");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            if (line.TrimStart().StartsWith("> ")) line = line.TrimStart()[2..];
            sb.Append(line).Append('\n');
        }
        return BlankRuns.Replace(sb.ToString(), "\n\n").Trim();
    }

    private static readonly System.Text.RegularExpressions.Regex TableSeparator = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$");
    private static readonly System.Text.RegularExpressions.Regex Heading = new(@"^#{1,6}\s*");
    private static readonly System.Text.RegularExpressions.Regex Bullet = new(@"^(\s*)[-*]\s+");
    private static readonly System.Text.RegularExpressions.Regex MarkdownLink = new(@"\[([^\]]+)\]\([^)]+\)");
    private static readonly System.Text.RegularExpressions.Regex BlankRuns = new(@"(\r?\n\s*){3,}");
}

/// <summary>How the last Download and install went, told the next time the app starts.</summary>
public enum UpdateOutcome { None, Installed, NotInstalled }

/// <summary>
/// What the update checks remember between runs (updates.json in the app's data folder): when GitHub was last asked,
/// the version that's skipped, the one the tray mentioned, and the one Setup was started for.
/// </summary>
public sealed class UpdateState
{
    public const string FileName = "updates.json";

    public DateTime? LastCheckUtc { get; set; }
    public string? SkipVersion { get; set; }
    public string? Announced { get; set; }
    /// <summary>The version Download and install started Setup for (cleared once the app has said how it went).</summary>
    public string? Installing { get; set; }
    public int InstallerPid { get; set; }
    public string? InstallerLog { get; set; }

    public static UpdateState Load(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(file)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, file, overwrite: true);
    }

    public bool IsSkipped(ReleaseInfo release) => SkipVersion == release.VersionText;

    /// <summary>
    /// Called as the app starts: how the update Setup was started for went. Installed when this is that version (or
    /// newer); not installed when it isn't and Setup has finished (<paramref name="restartedBySetup"/>: Setup itself
    /// started this copy at its end), with <paramref name="reason"/> from Setup's log. None (and the record is kept)
    /// while that Setup is still running. The record is cleared once there's an answer, so it's told only once.
    /// </summary>
    public UpdateOutcome AfterStart(string currentVersion, bool restartedBySetup, Func<int, bool> setupRunning,
        out string? version, out string? reason)
    {
        version = Installing;
        reason = null;
        if (GitHubUpdates.ParseVersion(Installing) is not { } wanted) return UpdateOutcome.None;
        var outcome = UpdateOutcome.Installed;
        if (GitHubUpdates.ParseVersion(currentVersion) is { } current && current < wanted)
        {
            if (!restartedBySetup && InstallerPid > 0 && setupRunning(InstallerPid)) return UpdateOutcome.None;
            outcome = UpdateOutcome.NotInstalled;
            try
            {
                if (InstallerLog != null && File.Exists(InstallerLog))
                    reason = GitHubUpdates.SetupStopReason(File.ReadAllLines(InstallerLog));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Installing = null;
        InstallerPid = 0;
        return outcome;
    }

    /// <summary>Whether a process is a Setup started for an update (and not something else that got its ID).</summary>
    public static bool IsSetupRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith("ReadyKVM", StringComparison.OrdinalIgnoreCase) &&
                   p.ProcessName.Contains("-Setup", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
