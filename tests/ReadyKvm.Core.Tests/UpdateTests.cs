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
