using System.Text.Json;
using ReadyKvm.Core.Updates;

namespace ReadyKvm.Core.Tests;

public class UpdateTests
{
    private static readonly Version Current = new(0, 3, 0);

    private static JsonElement Release(string tag, bool draft = false, bool prerelease = false, string? assetUrl = null, string? digest = null)
    {
        var url = assetUrl ?? $"{AppLinks.DownloadPrefix}{tag}/ReadyKVM-Setup-{tag.TrimStart('v')}.exe";
        var json = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"{AppLinks.ReleasesUrl}/tag/{tag}",
            draft,
            prerelease,
            assets = new object[]
            {
                new { name = "notes.txt", browser_download_url = $"{AppLinks.DownloadPrefix}{tag}/notes.txt" },
                new { name = $"ReadyKVM-Setup-{tag.TrimStart('v')}.exe", browser_download_url = url, digest },
            },
        });
        return JsonDocument.Parse(json).RootElement;
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("0.4", "0.4.0")]
    [InlineData("V2.0.1-beta.1", "2.0.1")]
    public void Tags_are_parsed(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), UpdateChecker.ParseTag(tag));

    [Fact]
    public void The_Windows_installer_runs_quietly_and_starts_Ready_KVM_again()
    {
        Assert.Equal(
            @"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /relaunch=yes /LOG=""C:\Temp\ReadyKVM-Update\setup.log""",
            QuietInstall.Arguments(@"C:\Temp\ReadyKVM-Update\setup.log"));

        // The installer script starts Ready KVM again only when asked that way (and only when quiet).
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "installer", "ReadyKVM.iss"));
        Assert.Contains("{param:relaunch|no}", script);
        Assert.Contains("Check: RelaunchAfterUpdate", script);
        Assert.Contains("postinstall skipifsilent", script); // the finish page's own "Launch" box doesn't start a second one
    }

    [Fact]
    public void The_installer_adds_the_lock_screen_helper_without_asking_unless_it_was_turned_off()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "installer", "ReadyKVM.iss"));
        Assert.DoesNotContain("Name: \"lockscreen\"", script); // no question in the installer
        Assert.Contains("Parameters: \"--install-service\"; Flags: runhidden waituntilterminated; StatusMsg: \"Setting up lock screen control...\"; Check: InstallLockScreenHelper", script);

        // Only the uninstaller removes it: an update leaves a helper turned off in Settings off.
        var run = script[script.IndexOf("[Run]", StringComparison.Ordinal)..script.IndexOf("[UninstallRun]", StringComparison.Ordinal)];
        Assert.DoesNotContain("--uninstall-service", run);

        // "Already installed" is read from the uninstall key named after AppId.
        var appId = System.Text.RegularExpressions.Regex.Match(script, @"AppId=\{\{([0-9A-F-]{36})\}").Groups[1].Value;
        Assert.NotEmpty(appId);
        Assert.Contains($@"Uninstall\{{{appId}}}_is1", script);
        Assert.Contains(@"SYSTEM\CurrentControlSet\Services\ReadyKVM", script);
    }

    [Fact]
    public void What_the_installer_answered_is_explained()
    {
        Assert.Null(QuietInstall.Problem(0));
        Assert.Equal("The update was cancelled.", QuietInstall.Problem(2));
        Assert.Equal("The update was cancelled.", QuietInstall.Problem(5));
        Assert.StartsWith("Windows needs to restart", QuietInstall.Problem(8));
        Assert.StartsWith("The update wasn't installed (the installer stopped with code 1). Try again", QuietInstall.Problem(1));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ReadyKvm.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("The repository wasn't found above the tests' folder.");
    }

    [Fact]
    public void Garbage_tags_are_ignored() => Assert.Null(UpdateChecker.ParseTag("latest"));

    [Fact]
    public void Newer_release_is_offered_with_its_installer_and_checksum()
    {
        var update = UpdateChecker.Evaluate(Release("v0.4.0", digest: "sha256:ABCDEF"), Current);
        Assert.NotNull(update);
        Assert.Equal(new Version(0, 4, 0), update.Version);
        Assert.Equal("ReadyKVM-Setup-0.4.0.exe", update.InstallerName);
        Assert.StartsWith(AppLinks.DownloadPrefix, update.InstallerUrl);
        Assert.Equal("ABCDEF", update.InstallerSha256);
        Assert.StartsWith(AppLinks.RepositoryUrl, update.ReleaseUrl);
    }

    [Theory]
    [InlineData("v0.3.0")]
    [InlineData("v0.2.9")]
    public void Same_or_older_release_is_not_an_update(string tag) =>
        Assert.Null(UpdateChecker.Evaluate(Release(tag), Current));

    [Fact]
    public void Drafts_and_prereleases_are_skipped()
    {
        Assert.Null(UpdateChecker.Evaluate(Release("v9.0.0", draft: true), Current));
        Assert.Null(UpdateChecker.Evaluate(Release("v9.0.0", prerelease: true), Current));
    }

    [Fact]
    public void Installer_hosted_anywhere_else_is_never_downloaded()
    {
        var update = UpdateChecker.Evaluate(Release("v0.4.0", assetUrl: "https://example.com/ReadyKVM-Setup-0.4.0.exe"), Current);
        Assert.NotNull(update);
        Assert.Null(update.InstallerUrl); // the app opens the release page instead
    }

    [Fact]
    public async Task Download_refuses_a_release_without_an_installer()
    {
        var checker = new UpdateChecker(new HttpClient(), Current);
        var update = new UpdateInfo(new Version(0, 4, 0), "v0.4.0", AppLinks.ReleasesUrl, null, null, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => checker.DownloadInstallerAsync(update, Path.GetTempPath(), null, CancellationToken.None));
    }
}
