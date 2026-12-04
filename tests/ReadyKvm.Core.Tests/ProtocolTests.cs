using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Tests;

public class ProtocolTests
{
    private static readonly FileManifest Manifest = new([
        new FileEntry("Photos/a.jpg", 1234, false),
        new FileEntry("Photos/Empty", 0, true),
        new FileEntry("notes.txt", 5, false),
    ]);

    public static TheoryData<IMessage> Messages => new()
    {
        new PeerInfoMessage("DESKTOP", "0.1.0", [new ScreenRect(0, 0, 1920, 1080), new ScreenRect(-1280, 0, 0, 1024)], true, "Game is running"),
        HeartbeatMessage.Instance,
        new AuthorizationMessage(AuthorizationStatus.Rejected, "LAPTOP didn't approve this PC."),
        new AuthorizationMessage(AuthorizationStatus.Accepted, null),
        new AuthorizationMessage(AuthorizationStatus.Rejected, "DESK disconnected from this PC.", ConnectionIntent.Disconnect),
        new AuthorizationMessage(AuthorizationStatus.Accepted, null, ConnectionIntent.Reconnect),
        new MouseMoveMessage(-1200, 400),
        new MouseButtonMessage(MouseButton.X2, true),
        new MouseWheelMessage(-120, true),
        new KeyMessage(0x41, 0x1E, false, true),
        new ActivateMessage(5, 6),
        new DeactivateMessage(true, Guid.NewGuid()),
        ControlReclaimedMessage.Instance,
        new DragProbeResultMessage(Guid.NewGuid(), Manifest),
        new DragEnterMessage(Guid.NewGuid(), Guid.NewGuid(), Manifest),
        new ClipboardDataMessage(123, "héllo 👋", null, "<b>x</b>", [1, 2, 3]),
        new ClipboardFilesMessage(Guid.NewGuid(), 99, Manifest),
        new FileRequestMessage(Guid.NewGuid(), Guid.NewGuid()),
        new FileHeaderMessage(Guid.NewGuid(), 3, "a/b.txt", 77, false),
        new FileChunkMessage(Guid.NewGuid(), 3, [9, 8, 7]),
        new FileDoneMessage(Guid.NewGuid()),
        new FileErrorMessage(Guid.NewGuid(), "nope"),
        new FileCancelMessage(Guid.NewGuid()),
        new LayoutUpdateMessage(new LayoutState { Rows = 2, Columns = 2, Cells = [Guid.NewGuid(), Guid.Empty, Guid.Empty, Guid.NewGuid()], Version = 5, WrapAround = true }),
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public void Every_message_round_trips(IMessage message)
    {
        var bytes = MessageCodec.Encode(message);
        var decoded = MessageCodec.Decode(bytes);

        Assert.Equal(message.Type, decoded.Type);
        Assert.Equal(bytes, MessageCodec.Encode(decoded));
    }

    [Fact]
    public void A_disconnect_still_reads_as_a_refusal_to_older_versions()
    {
        // 0.8.5 and older write and read just the status and the reason.
        var old = new PacketWriter().U8((byte)MessageType.Authorization).U8((byte)AuthorizationStatus.Rejected).String("DESK disconnected from this PC.").ToArray();
        var now = MessageCodec.Encode(new AuthorizationMessage(AuthorizationStatus.Rejected, "DESK disconnected from this PC.", ConnectionIntent.Disconnect));
        Assert.Equal(old, now[..^1]); // the intent is one byte at the end, which older versions don't read

        // And a message from an older version has no intent.
        Assert.Equal(new AuthorizationMessage(AuthorizationStatus.Rejected, "DESK disconnected from this PC."), MessageCodec.Decode(old));
    }

    [Fact]
    public void Truncated_message_is_rejected()
    {
        var bytes = MessageCodec.Encode(new KeyMessage(1, 2, true, false));
        Assert.Throws<InvalidDataException>(() => MessageCodec.Decode(bytes.AsMemory(0, bytes.Length - 1)));
    }

    [Fact]
    public void Unknown_message_type_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => MessageCodec.Decode(new byte[] { 0xEE }));
    }

    [Fact]
    public void Absurd_counts_are_rejected()
    {
        var w = new PacketWriter().U8((byte)MessageType.ClipboardFiles).Guid(Guid.NewGuid()).I64(0).I32(int.MaxValue);
        Assert.Throws<InvalidDataException>(() => MessageCodec.Decode(w.ToArray()));
    }

    [Fact]
    public void Manifest_reports_top_level_items()
    {
        Assert.Equal(["Photos", "notes.txt"], Manifest.TopLevelNames);
        Assert.Equal(1239, Manifest.TotalBytes);
        Assert.Equal(2, Manifest.FileCount);
    }

    [Fact]
    public void Discovery_announcement_round_trips_and_ignores_strangers()
    {
        var a = new DiscoveryAnnouncement("glide", 1, Guid.NewGuid(), "LAPTOP", 51900, true, false);
        Assert.Equal(a, DiscoveryService.TryParse(DiscoveryService.Serialize(a)));
        Assert.Null(DiscoveryService.TryParse(DiscoveryService.Serialize(a with { App = "other" })));
        Assert.Null(DiscoveryService.TryParse("not json"u8));
    }
}
