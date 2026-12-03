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
}
