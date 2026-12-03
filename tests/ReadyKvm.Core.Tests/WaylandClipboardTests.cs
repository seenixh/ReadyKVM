using System.Text;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Linux.Clipboard;

namespace ReadyKvm.Core.Tests;

/// <summary>The Wayland clipboard client (Linux), against a pretend desktop.</summary>
public class WaylandClipboardTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Requests_are_encoded_as_libwayland_does()
    {
        var bytes = new WaylandRequest(5, 1).Uint(7).String("text/plain").ToBytes();
        byte[] expected =
        [
            5, 0, 0, 0,          // object id
            1, 0, 28, 0,         // opcode 1, size 28
            7, 0, 0, 0,          // a number
            11, 0, 0, 0,         // the string's length, with its NUL
            .. "text/plain"u8, 0, 0, // the string, its NUL, and padding to 4 bytes
        ];
        Assert.Equal(expected, bytes);

        var args = new WaylandArgs(bytes.AsSpan(8));
        Assert.Equal(7u, args.Uint());
        Assert.Equal("text/plain", args.String());
        Assert.Equal(12, new WaylandRequest(1, 0).String("abc").ToBytes().Length - 4); // "abc" + NUL needs no padding
    }

    [Fact]
    public void Broken_events_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => new WaylandArgs([1, 0]).Uint());
        Assert.Throws<InvalidDataException>(() => new WaylandArgs([8, 0, 0, 0, (byte)'a', 0]).String()); // longer than the event
        Assert.Throws<InvalidDataException>(() => new WaylandArgs([2, 0, 0, 0, (byte)'a', (byte)'b', 0, 0]).String()); // no NUL
        Assert.Null(new WaylandArgs([0, 0, 0, 0]).String());
    }

    [Theory]
    [InlineData(DataControlClient.ExtManager, "ext-data-control", int.MaxValue)]
    [InlineData(DataControlClient.WlrManager, "wlr-data-control", int.MaxValue)]
    [InlineData(DataControlClient.ExtManager, "ext-data-control", 3)] // messages arrive in pieces
    public async Task Reads_what_was_copied_in_another_app(string manager, string protocol, int chunkSize)
    {
        var desktop = new FakeWaylandDesktop(manager, chunkSize);
        desktop.Copy(new() { ["text/plain;charset=utf-8"] = "héllo"u8.ToArray(), ["text/html"] = "<b>héllo</b>"u8.ToArray() });

        using var client = DataControlClient.Connect(desktop, desktop, Timeout);
        Assert.Equal(protocol, client.Protocol);
        Assert.Equal(["text/plain;charset=utf-8", "text/html"], client.SelectionTypes());
        Assert.Equal("héllo"u8.ToArray(), await client.ReceiveAsync("text/plain;charset=utf-8", 1000, Timeout));
        Assert.Null(await client.ReceiveAsync("image/png", 1000, Timeout)); // not offered as a picture
        Assert.Null(await client.ReceiveAsync("text/html", 5, Timeout));    // bigger than allowed

        Assert.Empty(desktop.Errors);
        Assert.Equal(1, desktop.LiveOffers); // the mouse selection's offer was let go
        Assert.Equal(0, desktop.OpenFds);
    }

    [Fact]
    public void Desktops_without_the_protocol_are_refused()
    {
        var desktop = new FakeWaylandDesktop(manager: null); // GNOME
        var error = Assert.Throws<NotSupportedException>(() => DataControlClient.Connect(desktop, desktop, Timeout));
        Assert.Contains("doesn't let background apps use its clipboard", error.Message);
        Assert.True(desktop.Disposed);
    }

    [Fact]
    public async Task Each_copy_is_reported_and_old_ones_let_go()
    {
        var desktop = new FakeWaylandDesktop();
        desktop.Copy(new() { ["text/plain"] = "first"u8.ToArray() });
        using var client = DataControlClient.Connect(desktop, desktop, Timeout);
        using var copies = new SemaphoreSlim(0);
        client.SelectionChanged += () => copies.Release();

        desktop.Copy(new() { ["text/plain"] = "second"u8.ToArray() });
        Assert.True(await copies.WaitAsync(Timeout));
        desktop.Copy(new() { ["image/png"] = [1, 2, 3] });
        Assert.True(await copies.WaitAsync(Timeout));

        Assert.Equal(["image/png"], client.SelectionTypes());
        Assert.Equal([1, 2, 3], await client.ReceiveAsync("image/png", 1000, Timeout));
        Assert.False(await copies.WaitAsync(100)); // what was copied before connecting isn't reported
        Assert.Equal(1, desktop.LiveOffers);
        Assert.Empty(desktop.Errors);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(5)]
    public async Task Files_put_on_the_clipboard_can_be_pasted(int chunkSize)
    {
        var desktop = new FakeWaylandDesktop(chunkSize: chunkSize);
        using var client = DataControlClient.Connect(desktop, desktop, Timeout);
        using var copies = new SemaphoreSlim(0);
        client.SelectionChanged += () => copies.Release();

        string[] files = ["/home/deck/Ready KVM/clip/movie.mp4", "/home/deck/Ready KVM/clip/notes.txt"];
        client.SetSelection(LinuxClipboard.Formats(new ClipboardContent(null, null, null, null, files), kde: true));
        Assert.True(await copies.WaitAsync(Timeout)); // reported like any copy (Ready KVM knows it's its own)

        Assert.True(desktop.HoldsReadyKvmsCopy);
        Assert.Equal(files, LinuxClipboard.ParseUriList(desktop.Paste("text/uri-list")));
        Assert.Equal(files, LinuxClipboard.ParseUriList(desktop.Paste("x-special/gnome-copied-files")));
        Assert.Equal(string.Join("\n", files), Encoding.UTF8.GetString(desktop.Paste("text/plain;charset=utf-8")!));
        Assert.Empty(desktop.Paste("image/png")!); // not offered: nothing is written

        // Reading it back goes through the desktop to this client's own copy.
        Assert.Equal(files, LinuxClipboard.ParseUriList(await client.ReceiveAsync("text/uri-list", 1000, Timeout)));

        Assert.Empty(desktop.Errors);
        Assert.Equal(0, desktop.OpenFds);
    }

    [Fact]
    public async Task Copies_take_turns_and_ids_are_reused()
    {
        var desktop = new FakeWaylandDesktop();
        using var client = DataControlClient.Connect(desktop, desktop, Timeout);

        for (var i = 0; i < 30; i++)
        {
            client.SetSelection(LinuxClipboard.Formats(new ClipboardContent($"from Windows {i}", null, null, null, null), kde: true));
            Assert.Equal($"from Windows {i}", Encoding.UTF8.GetString(desktop.Paste("UTF8_STRING")!));

            if (i % 2 == 0)
            {
                // Copied in an app: Ready KVM's copy is cancelled and let go.
                desktop.Copy(new() { ["text/plain"] = Encoding.UTF8.GetBytes($"from Linux {i}") });
                await WaitUntil(() => desktop.LiveSources == 0);
                Assert.Equal($"from Linux {i}", Encoding.UTF8.GetString((await client.ReceiveAsync("text/plain", 1000, Timeout))!));
            }

            await WaitUntil(() => desktop.PendingEvents == 0);
            await Task.Delay(5);
        }

        Assert.Empty(desktop.Errors);
        Assert.InRange(desktop.HighestClientId, 2u, 15u); // ids of let-go copies were used again
        Assert.InRange(desktop.LiveSources, 0, 1);
        Assert.Equal(0, desktop.OpenFds);
    }

    [Fact]
    public async Task Losing_the_desktop_is_reported()
    {
        var desktop = new FakeWaylandDesktop();
        desktop.Copy(new() { ["text/plain"] = "x"u8.ToArray() });
        using var client = DataControlClient.Connect(desktop, desktop, Timeout);
        Assert.Null(client.Problem);

        desktop.Disconnect();
        await WaitUntil(() => !client.IsAlive);
        Assert.Equal("the desktop closed the connection", client.Problem);
        Assert.Empty(client.SelectionTypes());
        Assert.Null(await client.ReceiveAsync("text/plain", 1000, Timeout));
        Assert.Throws<IOException>(() => client.SetSelection([("text/plain", "y"u8.ToArray())]));
        Assert.Equal(0, desktop.OpenFds);
    }

    [Fact]
    public void Text_and_pictures_are_offered_in_every_usual_format()
    {
        var text = LinuxClipboard.Formats(new ClipboardContent("hi", "{\\rtf hi}", "<b>hi</b>", null, null), kde: false);
        Assert.Equal(["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", "STRING", "TEXT"], text.Select(f => f.Type));
        Assert.All(text, f => Assert.Equal("hi"u8.ToArray(), f.Data));

        var (type, data) = Assert.Single(LinuxClipboard.Formats(new ClipboardContent(null, null, null, [9, 8], null), kde: false));
        Assert.Equal("image/png", type);
        Assert.Equal([9, 8], data);

        // Files: the format this desktop's file manager pastes comes first (the command-line tools take only that one).
        Assert.Equal("x-special/gnome-copied-files", LinuxClipboard.Formats(new ClipboardContent(null, null, null, null, ["/a"]), kde: false)[0].Type);
        Assert.Equal("text/uri-list", LinuxClipboard.Formats(new ClipboardContent(null, null, null, null, ["/a"]), kde: true)[0].Type);
        Assert.Empty(LinuxClipboard.Formats(new ClipboardContent(null, null, null, null, null), kde: true));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(5);
        }
    }
}
