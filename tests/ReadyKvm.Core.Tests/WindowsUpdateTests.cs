using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ReadyKvm.Core.Updates;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.Core.Tests;

/// <summary>The Windows app's Updates card: releases, checksums, Setup's log and what's remembered between runs.</summary>
public sealed class WindowsUpdateTests : IDisposable
{
    private static readonly string Hash = new string('a', 32) + new string('B', 32);
    private readonly string _work = Path.Combine(Path.GetTempPath(), "readykvm-update-tests-" + Guid.NewGuid().ToString("N"));

    public WindowsUpdateTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    private static readonly string ReleaseJson = $$"""
        {
          "tag_name": "v0.9.0", "name": "Ready KVM 0.9.0", "body": "## What's new\n\n- **Updates** card",
          "html_url": "https://github.com/seenixh/ReadyKVM/releases/tag/v0.9.0",
          "published_at": "2026-12-14T09:30:00Z",
          "assets": [
            { "name": "ReadyKVM-Setup-0.9.0.exe", "size": 75000000, "digest": "sha256:{{Hash}}",
              "browser_download_url": "https://github.com/seenixh/ReadyKVM/releases/download/v0.9.0/ReadyKVM-Setup-0.9.0.exe" },
            { "name": "ReadyKVM-Setup-0.9.0.exe.sha256", "size": 100,
              "browser_download_url": "https://github.com/seenixh/ReadyKVM/releases/download/v0.9.0/ReadyKVM-Setup-0.9.0.exe.sha256" },
            { "name": "ReadyKVM-0.9.0-linux-x64.tar.gz", "size": 30000000,
              "browser_download_url": "https://github.com/seenixh/ReadyKVM/releases/download/v0.9.0/ReadyKVM-0.9.0-linux-x64.tar.gz" },
            { "name": "evil.exe", "size": 1, "browser_download_url": "http://example.com/evil.exe" }
          ]
        }
        """;

    [Fact]
    public void Versions_are_compared_as_numbers()
    {
        Assert.Equal(new Version(0, 9, 0, 0), GitHubUpdates.ParseVersion("v0.9.0"));
        Assert.Equal(new Version(1, 0, 0, 0), GitHubUpdates.ParseVersion("1.0.0-beta"));
        Assert.Null(GitHubUpdates.ParseVersion("latest"));
        Assert.True(GitHubUpdates.IsNewer(new Version(0, 10, 0), "0.9.9"));
        Assert.True(GitHubUpdates.IsNewer(new Version(0, 9, 0), "0.8.8"));
        Assert.False(GitHubUpdates.IsNewer(new Version(0, 9, 0), "0.9.0"));
        Assert.False(GitHubUpdates.IsNewer(new Version(0, 9), "0.9.0"));
        Assert.Equal("0.9.0", GitHubUpdates.Format(new Version(0, 9, 0, 0)));
    }

    [Fact]
    public void A_release_names_its_installer_and_checksums()
    {
        var r = GitHubUpdates.Parse(ReleaseJson)!;
        Assert.Equal("0.9.0", r.VersionText);
        Assert.EndsWith("/releases/tag/v0.9.0", r.PageUrl);
        Assert.Equal(3, r.Assets.Count); // not on GitHub over HTTPS: ignored
        var updates = new GitHubUpdates("ReadyKVM", "0.8.8", ProjectLinks.InstallerPrefix);
        var installer = updates.InstallerIn(r);
        Assert.Equal("ReadyKVM-Setup-0.9.0.exe", installer?.Name);
        Assert.Equal("ReadyKVM-Setup-0.9.0.exe.sha256", r.ChecksumFor(installer!)?.Name);
        Assert.Equal(Hash.ToLowerInvariant(), installer!.Sha256);
        Assert.Equal("What's new\n\n• Updates card", GitHubUpdates.NotesToPlainText(r.Notes));
        Assert.Null(GitHubUpdates.Parse("""{ "tag_name": "nightly" }"""));
    }

    [Fact]
    public void Checksum_files_are_read()
    {
        Assert.Equal(Hash.ToLowerInvariant(), GitHubUpdates.ParseSha256($"{Hash}  ReadyKVM-Setup-0.9.0.exe\n"));
        Assert.Equal(Hash.ToLowerInvariant(), GitHubUpdates.ParseSha256($"{Hash}\r\n"));
        Assert.Null(GitHubUpdates.ParseSha256("not a hash"));
    }

    [Fact]
    public void Setup_says_why_it_stopped()
    {
        string[] log =
        [
            "﻿2026-12-14 08:46:36.600   Log opened. (Time zone: UTC-05:00)",
            "2026-12-14 08:46:36.619   PrepareToInstall failed: This test installer stops here",
            "                          (/DTestFail).",
            "2026-12-14 08:46:36.619   Need to restart Windows? No",
        ];
        Assert.Equal("This test installer stops here (/DTestFail).", GitHubUpdates.SetupStopReason(log));
        Assert.Null(GitHubUpdates.SetupStopReason(["2026-12-14 08:46:36.619   Installation process succeeded."]));
        Assert.Contains("Nothing was changed", GitHubUpdates.DescribeSetupExit(7));
        Assert.Equal("Setup was canceled.", GitHubUpdates.DescribeSetupExit(2));

        var exe = Path.Combine(_work, "ReadyKVM-Setup-0.9.0.exe");
        File.WriteAllLines(GitHubUpdates.SetupLogPath(exe), log);
        Assert.EndsWith("This test installer stops here (/DTestFail).", GitHubUpdates.DescribeSetupExit(7, exe));
        Assert.Contains("Nothing was changed", GitHubUpdates.DescribeSetupExit(7, exe + ".missing"));
    }

    [Fact]
    public void Only_the_Ready_KVM_installer_is_run()
    {
        // This test runner's file isn't Ready KVM's installer.
        var ex = Assert.Throws<InvalidOperationException>(() => GitHubUpdates.CheckInstallerFile(Environment.ProcessPath!, ProjectLinks.ProductName, "0.8.8"));
        Assert.Contains("isn't the Ready KVM installer", ex.Message);
        Assert.Equal(@"Local\ReadyKVM.UpdateClose.1234", UpdatesModel.CloseEventName(1234)); // UpdateFromApp.iss
    }

    [Fact]
    public void Only_a_test_copy_reads_a_test_feed()
    {
        const string local = """
            { "tag_name": "v0.9.0", "assets": [ { "name": "ReadyKVM-Setup-0.9.0.exe", "size": 5, "browser_download_url": "http://127.0.0.1:8771/a.exe" } ] }
            """;
        var profile = Environment.GetEnvironmentVariable("READYKVM_PROFILE");
        var feed = Environment.GetEnvironmentVariable("READYKVM_UPDATE_URL");
        try
        {
            Environment.SetEnvironmentVariable("READYKVM_PROFILE", null);
            Environment.SetEnvironmentVariable("READYKVM_UPDATE_URL", "http://127.0.0.1:8771/latest");
            Assert.False(ProjectLinks.IsTestCopy);
            Assert.Null(ProjectLinks.TestFeed);
            Assert.Empty(GitHubUpdates.Parse(local)!.Assets);

            Environment.SetEnvironmentVariable("READYKVM_PROFILE", "UpdateTest");
            Assert.True(ProjectLinks.IsTestCopy);
            if (!ProjectLinks.IsElevated) // an elevated copy never takes test hooks
            {
                Assert.Equal("http://127.0.0.1:8771/latest", ProjectLinks.TestFeed);
                Assert.Single(GitHubUpdates.Parse(local)!.Assets);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("READYKVM_PROFILE", profile);
            Environment.SetEnvironmentVariable("READYKVM_UPDATE_URL", feed);
        }
    }

    [Fact]
    public void The_state_is_kept_between_runs()
    {
        var file = Path.Combine(_work, UpdateState.FileName);
        Assert.Null(UpdateState.Load(file).Installing);
        new UpdateState { SkipVersion = "0.9.0", Installing = "0.9.1", InstallerPid = 42, LastCheckUtc = new DateTime(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc) }.Save(file);
        var loaded = UpdateState.Load(file);
        Assert.Equal(("0.9.0", "0.9.1", 42, 8), (loaded.SkipVersion, loaded.Installing, loaded.InstallerPid, loaded.LastCheckUtc?.Hour));
        Assert.True(loaded.IsSkipped(GitHubUpdates.Parse(ReleaseJson)!));
        File.WriteAllText(file, "{ not json");
        Assert.Null(UpdateState.Load(file).SkipVersion);
    }

    [Fact]
    public void After_an_update_Ready_KVM_says_once_how_it_went()
    {
        var log = Path.Combine(_work, "setup.log");
        File.WriteAllLines(log,
        [
            "2026-12-14 08:46:36.619   PrepareToInstall failed: This test installer stops here (/DTestFail).",
            "2026-12-14 08:46:36.700   Need to restart Windows? No",
        ]);
        UpdateState Installing(int pid = 0) => new() { Installing = "0.9.1", InstallerPid = pid, InstallerLog = log };

        Assert.Equal(UpdateOutcome.None, new UpdateState().AfterStart("0.9.0", true, _ => false, out _, out _));
        var installed = Installing();
        Assert.Equal(UpdateOutcome.Installed, installed.AfterStart("0.9.1", true, _ => false, out var version, out _));
        Assert.Equal("0.9.1", version);
        Assert.Null(installed.Installing);

        var failed = Installing(7);
        Assert.Equal(UpdateOutcome.NotInstalled, failed.AfterStart("0.9.0", true, _ => true, out _, out var why));
        Assert.Equal("This test installer stops here (/DTestFail).", why);
        Assert.Null(failed.Installing);

        var running = Installing(7);
        Assert.Equal(UpdateOutcome.None, running.AfterStart("0.9.0", false, pid => pid == 7, out _, out _));
        Assert.Equal("0.9.1", running.Installing);
        Assert.Equal(UpdateOutcome.NotInstalled, running.AfterStart("0.9.0", false, _ => false, out _, out _));
    }

    [Fact]
    public void The_card_tells_how_the_update_went()
    {
        var log = Path.Combine(_work, "setup.log");
        File.WriteAllLines(log, ["2026-12-14 08:46:36.619   PrepareToInstall failed: This test installer stops here (/DTestFail)."]);
        new UpdateState { Installing = "0.9.1", InstallerLog = log }.Save(Path.Combine(_work, UpdateState.FileName));
        var host = new FakeHost(_work);
        var model = new UpdatesModel(new GitHubUpdates("ReadyKVM", "0.9.0", ProjectLinks.InstallerPrefix), host);
        var shown = 0;
        model.ShowRequested += () => shown++;

        Assert.Equal("Version 0.9.0", model.VersionText);
        Assert.Equal("Not checked yet.", model.LastCheckedText);
        model.Start(restartedBySetup: true);
        Assert.Equal(1, shown);
        Assert.Equal("Version 0.9.1 wasn't installed, so this is still version 0.9.0. This test installer stops here (/DTestFail).", model.Problem);
        Assert.Null(UpdateState.Load(Path.Combine(_work, UpdateState.FileName)).Installing); // said once

        Assert.False(model.HasUpdate);
        Assert.False(model.CanInstall);
        Assert.True(model.CanCheck);
        Assert.Contains("asks first", model.ClickOnlyText);
        model.CheckForUpdates = false;
        Assert.False(host.CheckForUpdates);
    }

    [Fact]
    public void The_warning_says_what_an_update_interrupts()
    {
        Assert.Null(UpdateWarning.Write(null, null, false, "about a minute"));

        var used = UpdateWarning.Write("GAMING-PC", null, false, "about a minute")!;
        Assert.StartsWith("GAMING-PC is using this PC right now.", used.Text);
        Assert.Contains("loses its connection to your other PCs for about a minute", used.Text);
        Assert.Contains("The pointer goes back to GAMING-PC", used.Text);
        Assert.DoesNotContain("copied", used.Text);

        var uses = UpdateWarning.Write(null, "MEDIA-PC", false, "a few seconds")!;
        Assert.StartsWith("Your keyboard and mouse are on MEDIA-PC right now.", uses.Text);
        Assert.Contains("for a few seconds", uses.Text);

        var copying = UpdateWarning.Write(null, null, true, "about a minute")!;
        var both = UpdateWarning.Write("GAMING-PC", null, true, "about a minute")!;
        Assert.All([copying, both], w => Assert.Contains("Files are being copied", w.Text));
        Assert.StartsWith("GAMING-PC is using this PC", both.Text);

        // Who agreed is asked again only if a copy of files would be cut off too.
        Assert.True(used.Covers(uses));
        Assert.False(used.Covers(copying));
        Assert.True(copying.Covers(both));
        Assert.True(copying.Covers(used));
    }

    [Fact]
    public async Task An_update_that_interrupts_PCs_in_use_is_downloaded_only_if_the_user_goes_ahead()
    {
        if (ProjectLinks.IsElevated)
        {
            return; // an elevated copy never takes test hooks, and this must not reach GitHub
        }

        // A made-up release on this PC. Its installer can't be downloaded, so nothing is ever installed.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var asked = new ConcurrentQueue<string>();
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var path = (await reader.ReadLineAsync())!.Split(' ')[1];
                while (await reader.ReadLineAsync() is { Length: > 0 })
                {
                }

                asked.Enqueue(path);
                var body = path == "/latest"
                    ? "{ \"tag_name\": \"v99.0.0\", \"assets\": [ { \"name\": \"ReadyKVM-Setup-99.0.0.exe\", \"size\": 5, \"digest\": \"sha256:" + Hash + "\", \"browser_download_url\": \"" + url + "/setup.exe\" } ] }"
                    : string.Empty;
                await stream.WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {(path == "/latest" ? "200 OK" : "404 Not Found")}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        });
        var profile = Environment.GetEnvironmentVariable("READYKVM_PROFILE");
        var feed = Environment.GetEnvironmentVariable("READYKVM_UPDATE_URL");
        try
        {
            Environment.SetEnvironmentVariable("READYKVM_PROFILE", "UpdateTest");
            Environment.SetEnvironmentVariable("READYKVM_UPDATE_URL", url + "/latest");
            var host = new FakeHost(_work) { Warning = UpdateWarning.Write("GAMING-PC", null, false, "about a minute") };
            var model = new UpdatesModel(new GitHubUpdates("ReadyKVM", "0.9.0", ProjectLinks.InstallerPrefix), host);
            await model.CheckAsync(manual: true);
            Assert.True(model.CanInstall);

            // Not now: nothing is downloaded, and it can be clicked again.
            await model.InstallOrCancelAsync();
            Assert.Equal(1, host.Asked);
            Assert.DoesNotContain("/setup.exe", asked);
            Assert.Null(model.Problem);
            Assert.True(model.CanInstall);

            // Update now: it goes on (as far as this release lets it).
            host.Answer = true;
            await model.InstallOrCancelAsync();
            Assert.Equal(2, host.Asked);
            Assert.Contains("/setup.exe", asked);
            Assert.StartsWith("The download didn't work", model.Problem);

            // Nothing to interrupt: no question.
            host.Warning = null;
            await model.InstallOrCancelAsync();
            Assert.Equal(2, host.Asked);
        }
        finally
        {
            Environment.SetEnvironmentVariable("READYKVM_PROFILE", profile);
            Environment.SetEnvironmentVariable("READYKVM_UPDATE_URL", feed);
            listener.Stop();
            await Assert.ThrowsAnyAsync<Exception>(() => serving.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private sealed class FakeHost(string folder) : IUpdatesHost
    {
        public string AppName => "Ready KVM";
        public string DataFolder => folder;
        public bool CheckForUpdates { get; set; } = true;
        public UpdateWarning? Warning { get; set; }
        public bool Answer { get; set; }
        public int Asked { get; private set; }
        public UpdateWarning? WouldInterrupt() => Warning;
        public bool Confirm(UpdateWarning warning)
        {
            Asked++;
            return Answer;
        }
        public bool AsksForApproval => true;
        public string NoticeWhere => "Open Settings.";
        public string HowText => "How.";
        public void Log(string text, bool warning = false) { }
    }
}
