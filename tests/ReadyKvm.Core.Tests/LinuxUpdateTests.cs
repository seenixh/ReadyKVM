using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Updates;

namespace ReadyKvm.Core.Tests;

/// <summary>The Linux updater's download choice and unpacking, and the window's connection to the service.</summary>
public sealed class LinuxUpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "readykvm-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public LinuxUpdateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- choosing the download -------------------------------------------------------------------------------

    private static JsonElement Release(string tag, string body = "Fixes things.")
    {
        var version = tag.TrimStart('v');
        var json = JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"{AppLinks.ReleasesUrl}/tag/{tag}",
            body,
            assets = new object[]
            {
                new { name = $"ReadyKVM-Setup-{version}.exe", browser_download_url = $"{AppLinks.DownloadPrefix}{tag}/ReadyKVM-Setup-{version}.exe", digest = "sha256:AAAA" },
                new { name = $"ReadyKVM-{version}-linux-x64.tar.gz", browser_download_url = $"{AppLinks.DownloadPrefix}{tag}/ReadyKVM-{version}-linux-x64.tar.gz", digest = "sha256:BBBB" },
            },
        });
        return JsonDocument.Parse(json).RootElement;
    }

    [Theory]
    [InlineData("ReadyKVM-0.6.0-linux-x64.tar.gz", true)]
    [InlineData("ReadyKVM-Setup-0.6.0.exe", false)]
    [InlineData("ReadyKVM-0.6.0-linux-arm64.tar.gz", false)]
    [InlineData("Other-0.6.0-linux-x64.tar.gz", false)]
    public void Linux_package_is_recognized_by_name(string name, bool expected) =>
        Assert.Equal(expected, UpdatePackages.LinuxX64(name));

    [Fact]
    public void Linux_updates_pick_the_linux_package_and_windows_the_installer()
    {
        var linux = UpdateChecker.Evaluate(Release("v0.6.0"), new Version(0, 5, 4), UpdatePackages.LinuxX64);
        Assert.NotNull(linux);
        Assert.Equal("ReadyKVM-0.6.0-linux-x64.tar.gz", linux.InstallerName);
        Assert.Equal("BBBB", linux.InstallerSha256);
        Assert.Equal("Fixes things.", linux.Notes);

        var windows = UpdateChecker.Evaluate(Release("v0.6.0"), new Version(0, 5, 4));
        Assert.Equal("ReadyKVM-Setup-0.6.0.exe", windows?.InstallerName);
    }

    /// <summary>GitHub, answering with these bytes for a download.</summary>
    private sealed class FakeGitHub(byte[] download) : HttpMessageHandler
    {
        public int Downloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(download) });
        }
    }

    private static UpdateInfo Update(string? sha256, long size) => new(new Version(0, 10, 1), "v0.10.1", AppLinks.ReleasesUrl,
        $"{AppLinks.DownloadPrefix}v0.10.1/ReadyKVM-0.10.1-linux-x64.tar.gz", "ReadyKVM-0.10.1-linux-x64.tar.gz", sha256) { InstallerSize = size };

    [Fact]
    public async Task A_download_is_checked_and_used_again()
    {
        var bytes = Encoding.UTF8.GetBytes("the package");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var github = new FakeGitHub(bytes);
        var checker = new UpdateChecker(new HttpClient(github), new Version(0, 9, 0), UpdatePackages.LinuxX64);

        var path = await checker.DownloadInstallerAsync(Update(sha, bytes.Length), _dir, null, CancellationToken.None);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, await checker.DownloadInstallerAsync(Update(sha, bytes.Length), _dir, null, CancellationToken.None));
        Assert.Equal(1, github.Downloads);

        // Something else with that name isn't used.
        await File.WriteAllTextAsync(path, "not the package");
        await checker.DownloadInstallerAsync(Update(sha, bytes.Length), _dir, null, CancellationToken.None);
        Assert.Equal(2, github.Downloads);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(true, false, 11)] // another checksum
    [InlineData(false, true, 11)] // no checksum
    [InlineData(false, false, 10)] // longer than GitHub says
    [InlineData(false, false, 12)] // cut short
    public async Task A_download_that_cant_be_checked_or_is_wrong_is_refused(bool wrongSum, bool noSum, long size)
    {
        var bytes = Encoding.UTF8.GetBytes("the package");
        var sha = noSum ? null : wrongSum ? new string('A', 64) : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var checker = new UpdateChecker(new HttpClient(new FakeGitHub(bytes)), new Version(0, 9, 0), UpdatePackages.LinuxX64);
        await Assert.ThrowsAsync<InvalidDataException>(() => checker.DownloadInstallerAsync(Update(sha, size), _dir, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Version_0_10_is_newer_than_0_9()
    {
        Assert.NotNull(UpdateChecker.Evaluate(Release("v0.10.0"), new Version(0, 9, 0), UpdatePackages.LinuxX64));
        Assert.Null(UpdateChecker.Evaluate(Release("v0.9.9"), new Version(0, 10, 0), UpdatePackages.LinuxX64));
    }

    [Fact]
    public void What_is_known_about_updates_is_kept_and_an_outcome_is_said_once()
    {
        Assert.Null(UpdateMemory.TakeOutcome(_dir, "0.10.0"));
        UpdateMemory.Change(_dir, m => m with { SkipVersion = "0.10.1", Installing = "0.10.2" });
        Assert.Equal("0.10.1", UpdateMemory.Load(_dir).SkipVersion);

        Assert.Equal((true, "Updated to version 0.10.2."), UpdateMemory.TakeOutcome(_dir, "0.10.2"));
        Assert.Null(UpdateMemory.TakeOutcome(_dir, "0.10.2"));
        Assert.Equal("0.10.1", UpdateMemory.Load(_dir).SkipVersion);

        UpdateMemory.Change(_dir, m => m with { Installing = "0.10.3" });
        Assert.False(UpdateMemory.TakeOutcome(_dir, "0.10.2")!.Value.Installed);

        File.WriteAllText(Path.Combine(_dir, UpdateMemory.FileName), "{ damaged");
        Assert.Null(UpdateMemory.Load(_dir).SkipVersion);
    }

    // ---- unpacking ---------------------------------------------------------------------------------------------

    private string Package(params (string Name, TarEntryType Type, string? Text)[] entries)
    {
        var path = Path.Combine(_dir, $"package-{Guid.NewGuid():N}.tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, type, text) in entries)
        {
            var entry = new PaxTarEntry(type, name);
            if (type == TarEntryType.SymbolicLink)
            {
                entry.LinkName = "/etc/passwd";
            }
            else if (text is not null)
            {
                entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            }

            tar.WriteEntry(entry);
        }

        return path;
    }

    private static (string, TarEntryType, string?) Dir(string name) => (name, TarEntryType.Directory, null);

    private static (string, TarEntryType, string?) File_(string name, string text = "x") => (name, TarEntryType.RegularFile, text);

    [Fact]
    public void A_good_package_unpacks_into_its_folder()
    {
        var tarball = Package(
            Dir("ReadyKVM-0.6.0-linux-x64/"),
            File_("ReadyKVM-0.6.0-linux-x64/readykvm", "program"),
            File_("ReadyKVM-0.6.0-linux-x64/install.sh", "#!/bin/sh"),
            File_("ReadyKVM-0.6.0-linux-x64/libSkiaSharp.so", "lib"));
        var folder = LinuxUpdater.Unpack(tarball, Path.Combine(_dir, "out"));

        Assert.Equal(Path.Combine(_dir, "out", "ReadyKVM-0.6.0-linux-x64"), folder);
        Assert.Equal("program", File.ReadAllText(Path.Combine(folder, "readykvm")));
        Assert.True(File.Exists(Path.Combine(folder, "libSkiaSharp.so")));
    }

    [Theory]
    [InlineData("ReadyKVM-0.6.0-linux-x64/../../evil.sh")]
    [InlineData("/etc/evil")]
    [InlineData("ReadyKVM-0.6.0-linux-x64/./readykvm")]
    [InlineData("Other/readykvm")]
    public void Unsafe_names_are_refused(string name)
    {
        var tarball = Package(
            File_("ReadyKVM-0.6.0-linux-x64/readykvm"),
            File_("ReadyKVM-0.6.0-linux-x64/install.sh"),
            File_(name));
        Assert.Throws<InvalidDataException>(() => LinuxUpdater.Unpack(tarball, Path.Combine(_dir, "out")));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.sh")));
    }

    [Fact]
    public void Links_are_refused()
    {
        var tarball = Package(
            File_("ReadyKVM-0.6.0-linux-x64/readykvm"),
            File_("ReadyKVM-0.6.0-linux-x64/install.sh"),
            ("ReadyKVM-0.6.0-linux-x64/passwd", TarEntryType.SymbolicLink, null));
        Assert.Throws<InvalidDataException>(() => LinuxUpdater.Unpack(tarball, Path.Combine(_dir, "out")));
    }

    [Fact]
    public void A_package_without_the_installer_is_refused()
    {
        var tarball = Package(File_("ReadyKVM-0.6.0-linux-x64/readykvm"));
        Assert.Throws<InvalidDataException>(() => LinuxUpdater.Unpack(tarball, Path.Combine(_dir, "out")));
    }

    [Fact]
    public void Something_that_isnt_a_package_is_refused()
    {
        var path = Path.Combine(_dir, "junk.tar.gz");
        File.WriteAllText(path, "<html>not a package</html>");
        Assert.ThrowsAny<Exception>(() => LinuxUpdater.Unpack(path, Path.Combine(_dir, "out")));
    }

    // ---- the window's connection to the service ---------------------------------------------------------------

    private static ServiceStatus Status(string name) => new()
    {
        Version = "0.6.0",
        MachineName = name,
        SecurityKey = "ABCD-EFGH-JKLM-NPQR",
        Screen = "1280x800 (from the X server)",
        Options = new ServiceOptions(true, true, true, true, 500, true, 4096, "/home/deck/Downloads/Ready KVM", true, true),
    };

    [Fact]
    public async Task The_window_and_the_service_talk_over_the_control_socket()
    {
        var path = Path.Combine(_dir, ControlProtocol.SocketName);
        var name = "steamdeck";
        ControlRequest? seen = null;
        using var server = ControlServer.Start(path, request =>
        {
            seen = request;
            return request.Command switch
            {
                ControlCommand.Rename => new ControlResponse(Status(name = request.Text!)),
                ControlCommand.SetKey => throw new ArgumentException("A security key needs at least 16 letters or digits."),
                _ => new ControlResponse(Status(name)),
            };
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var status = await ControlClient.SendAsync(path, new ControlRequest(ControlCommand.Status), timeout.Token);
        Assert.Equal("steamdeck", status.Status?.MachineName);
        Assert.Equal(4096, status.Status?.Options.MaxDragDropMb);

        var renamed = await ControlClient.SendAsync(path, new ControlRequest(ControlCommand.Rename) { Text = "Deck" }, timeout.Token);
        Assert.Equal("Deck", renamed.Status?.MachineName);
        Assert.Equal(ControlCommand.Rename, seen?.Command);

        var refused = await ControlClient.SendAsync(path, new ControlRequest(ControlCommand.SetKey) { Text = "short" }, timeout.Token);
        Assert.Null(refused.Status);
        Assert.Contains("16 letters", refused.Error);
    }

    [Fact]
    public async Task Garbage_on_the_control_socket_gets_an_answer_not_a_crash()
    {
        var path = Path.Combine(_dir, ControlProtocol.SocketName);
        using var server = ControlServer.Start(path, _ => new ControlResponse(Status("pc")));

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync("{not json\n"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var answer = JsonSerializer.Deserialize<ControlResponse>(await ControlChannel.ReadLineAsync(stream, timeout.Token), ControlProtocol.Json);
        Assert.NotNull(answer?.Error);

        // It still answers properly afterwards.
        var status = await ControlClient.SendAsync(path, new ControlRequest(ControlCommand.Status), timeout.Token);
        Assert.Equal("pc", status.Status?.MachineName);
    }

    [Fact]
    public async Task The_window_hears_nothing_when_the_service_is_stopped()
    {
        var link = new ReadyKvm.Linux.Gui.ViewModels.SocketServiceLink(Path.Combine(_dir, "nothing.sock"));
        Assert.Null(await link.SendAsync(new ControlRequest(ControlCommand.Status)));
    }

    [Fact]
    public void Requests_and_answers_survive_the_trip_as_json()
    {
        var request = new ControlRequest(ControlCommand.SetOptions) { Options = Status("pc").Options with { ShareFiles = false } };
        var json = JsonSerializer.Serialize(request, ControlProtocol.Json);
        Assert.Contains("\"command\":\"SetOptions\"", json);
        Assert.DoesNotContain("\n", json);
        Assert.Equal(request, JsonSerializer.Deserialize<ControlRequest>(json, ControlProtocol.Json));
    }

    // ---- stopping without a crash ----------------------------------------------------------------------------

    [Fact]
    public void An_error_while_stopping_ends_Ready_KVM_quietly_instead_of_crashing()
    {
        Exception error;
        try
        {
            throw new ObjectDisposedException("engine");
        }
        catch (ObjectDisposedException ex)
        {
            error = ex;
        }

        // While stopping: logged with its details, then a normal exit (no crash, so no crash report on the desktop).
        int? exitCode = null;
        var logged = ReadyKvm.Linux.CrashGuard.Handle(error, stopping: true, code => exitCode = code);
        Assert.Equal(0, exitCode);
        Assert.Contains("While stopping", logged);
        Assert.Contains("ObjectDisposedException", logged);
        Assert.Contains(nameof(An_error_while_stopping_ends_Ready_KVM_quietly_instead_of_crashing), logged); // where it happened

        // While running: logged in full for "Recent activity", and the crash goes ahead (systemd starts it again).
        exitCode = null;
        logged = ReadyKvm.Linux.CrashGuard.Handle(error, stopping: false, code => exitCode = code);
        Assert.Null(exitCode);
        Assert.StartsWith("Ready KVM stopped on an unexpected error: System.ObjectDisposedException", logged);
    }

    [Fact]
    public void The_installer_ends_an_old_service_outright_because_it_could_crash_while_stopping()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "linux", "install.sh"));

        // Installing and uninstalling both stop the service through stop_service, before anything is replaced.
        var install = script.IndexOf("say \"Installing Ready KVM...\"", StringComparison.Ordinal);
        Assert.True(install > 0);
        Assert.Equal(install, script.IndexOf("say \"Installing Ready KVM...\"\nstop_service\n", StringComparison.Ordinal));
        Assert.Contains("--uninstall\" ]; then\n    stop_service\n", script);
        Assert.DoesNotContain("disable --now", script);

        // Up to 0.8.2 it's ended outright (no crash, so no report); later versions stop normally.
        Assert.Contains("systemctl --user kill --signal=SIGKILL \"$unit\"", script);
        Assert.Contains("[ \"$1\" -eq 0 ] && { [ \"$2\" -lt 8 ] || { [ \"$2\" -eq 8 ] && [ \"$3\" -le 2 ]; }; }", script);
        Assert.Contains("version 2>/dev/null", script);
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
}
