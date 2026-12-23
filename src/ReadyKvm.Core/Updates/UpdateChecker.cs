using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace ReadyKvm.Core.Updates;

/// <summary>Where Ready KVM lives on GitHub.</summary>
public static class AppLinks
{
    public const string Owner = "seenixh";
    public const string Repository = "ReadyKVM";
    public const string RepositoryUrl = $"https://github.com/{Owner}/{Repository}";
    public const string ReleasesUrl = $"{RepositoryUrl}/releases";
    public const string IssuesUrl = $"{RepositoryUrl}/issues";
    public const string LatestReleaseApi = $"https://api.github.com/repos/{Owner}/{Repository}/releases/latest";

    /// <summary>Only installers published on this repository's releases are downloaded.</summary>
    public const string DownloadPrefix = $"{RepositoryUrl}/releases/download/";
}

/// <summary>A newer release found on GitHub. The installer is this platform's download, if the release has one.</summary>
public sealed record UpdateInfo(
    Version Version,
    string Tag,
    string ReleaseUrl,
    string? InstallerUrl,
    string? InstallerName,
    string? InstallerSha256)
{
    /// <summary>The download's size in bytes, or 0 if GitHub didn't say.</summary>
    public long InstallerSize { get; init; }

    /// <summary>The release notes (Markdown), if any.</summary>
    public string? Notes { get; init; }
}

/// <summary>Which of a release's downloads is the one for this platform.</summary>
public static class UpdatePackages
{
    /// <summary>ReadyKVM-Setup-1.2.3.exe</summary>
    public static bool WindowsInstaller(string name) =>
        name.StartsWith("ReadyKVM-Setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>ReadyKVM-1.2.3-linux-x64.tar.gz</summary>
    public static bool LinuxX64(string name) =>
        name.StartsWith("ReadyKVM-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase);
}

/// <summary>How the Windows installer (Inno Setup) is run for an update from inside Ready KVM, and what it answered.</summary>
public static class QuietInstall
{
    /// <summary>
    /// No questions, only the installer's progress; the choices made at the last install are kept; Ready KVM is closed
    /// and started again afterwards ("relaunch", which installer\ReadyKVM.iss reads); and what it did goes to a log.
    /// Windows still asks for permission, since the installer writes to Program Files.
    /// </summary>
    public static string Arguments(string logFile) =>
        $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /relaunch=yes /LOG=\"{logFile}\"";

    /// <summary>Why the update wasn't installed, from the installer's exit code, or null if it was.</summary>
    public static string? Problem(int exitCode) => exitCode switch
    {
        0 => null,
        2 or 5 => "The update was canceled.",
        8 => "Windows needs to restart before the update can be installed. Restart this PC, then try again.",
        _ => $"The update wasn't installed (the installer stopped with code {exitCode}). Try again, and allow it when Windows asks for permission.",
    };
}

/// <summary>
/// Asks GitHub for the latest Ready KVM release and downloads its installer. The request carries no
/// information about the user or their PCs: just the app name and version in the User-Agent, which GitHub requires.
/// </summary>
public sealed class UpdateChecker
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);
    private readonly HttpClient _http;
    private readonly Version _current;
    private readonly Func<string, bool> _isPackage;

    /// <param name="isPackage">Picks this platform's download by its file name (the Windows installer by default).</param>
    public UpdateChecker(HttpClient http, Version current, Func<string, bool>? isPackage = null)
    {
        _http = http;
        _current = Normalize(current);
        _isPackage = isPackage ?? UpdatePackages.WindowsInstaller;
    }

    public Version CurrentVersion => _current;

    /// <summary>Returns the newer release, or null when this version is the latest (or there are no releases yet).</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, AppLinks.LatestReleaseApi);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("ReadyKVM", _current.ToString(3)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no releases published yet
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        return Evaluate(document.RootElement, _current, _isPackage);
    }

    /// <summary>Reads a GitHub "latest release" response and returns it if it is newer than <paramref name="current"/>.</summary>
    public static UpdateInfo? Evaluate(JsonElement release, Version current, Func<string, bool>? isPackage = null)
    {
        isPackage ??= UpdatePackages.WindowsInstaller;
        if (GetBool(release, "draft") || GetBool(release, "prerelease"))
        {
            return null;
        }

        var tag = GetString(release, "tag_name");
        if (tag is null || ParseTag(tag) is not { } version || version <= Normalize(current))
        {
            return null;
        }

        string? installerUrl = null, installerName = null, sha256 = null;
        long size = 0;
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name");
                var url = GetString(asset, "browser_download_url");
                if (name is null || url is null || !isPackage(name) || !url.StartsWith(AppLinks.DownloadPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                installerName = name;
                installerUrl = url;
                size = asset.TryGetProperty("size", out var bytes) && bytes.TryGetInt64(out var n) ? n : 0;
                var digest = GetString(asset, "digest");
                sha256 = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
                break;
            }
        }

        var releaseUrl = GetString(release, "html_url") is { } html && html.StartsWith(AppLinks.RepositoryUrl, StringComparison.Ordinal)
            ? html
            : AppLinks.ReleasesUrl;
        return new UpdateInfo(version, tag, releaseUrl, installerUrl, installerName, sha256) { Notes = GetString(release, "body"), InstallerSize = size };
    }

    /// <summary>Parses tags like "v1.2.3" or "1.2".</summary>
    public static Version? ParseTag(string tag)
    {
        var text = tag.Trim().TrimStart('v', 'V');
        var dash = text.IndexOfAny(['-', '+']);
        if (dash >= 0)
        {
            text = text[..dash];
        }

        return Version.TryParse(text, out var version) ? Normalize(version) : null;
    }

    /// <summary>
    /// Downloads the release's installer into <paramref name="directory"/> and checks its size and the checksum GitHub
    /// publishes for it (without one, nothing is downloaded). One that was downloaded and checked before is used again.
    /// </summary>
    public async Task<string> DownloadInstallerAsync(UpdateInfo update, string directory, IProgress<double>? progress, CancellationToken ct)
    {
        if (update.InstallerUrl is null || update.InstallerName is null || !update.InstallerUrl.StartsWith(AppLinks.DownloadPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This release has no installer to download.");
        }

        if (update.InstallerSha256 is not { Length: > 0 } expected)
        {
            throw new InvalidDataException("GitHub has no checksum for this download, so it can't be checked and wasn't downloaded. Try again later.");
        }

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Path.GetFileName(update.InstallerName));
        if (File.Exists(path))
        {
            await using var before = File.OpenRead(path);
            if (Matches(await SHA256.HashDataAsync(before, ct).ConfigureAwait(false)))
            {
                return path;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, update.InstallerUrl);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("ReadyKVM", _current.ToString(3)));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = update.InstallerSize > 0 ? update.InstallerSize : response.Content.Headers.ContentLength ?? 0;
        long received = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;
                if (update.InstallerSize > 0 && received > update.InstallerSize)
                {
                    break; // more than it should be: it's refused below
                }

                if (total > 0)
                {
                    progress?.Report(received / (double)total);
                }
            }
        }

        if ((update.InstallerSize > 0 && received != update.InstallerSize) || !Matches(hash.GetHashAndReset()))
        {
            File.Delete(path);
            throw new InvalidDataException("The download doesn't match the size and checksum published on GitHub, so it was deleted. Try again.");
        }

        return path;

        bool Matches(byte[] actual) => string.Equals(Convert.ToHexString(actual), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
