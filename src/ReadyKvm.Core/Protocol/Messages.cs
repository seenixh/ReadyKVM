using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Layout;

namespace ReadyKvm.Core.Protocol;

public enum MessageType : byte
{
    PeerInfo = 1,
    Heartbeat = 2,
    Authorization = 3,

    MouseMove = 10,
    MouseButton = 11,
    MouseWheel = 12,
    Key = 13,

    Activate = 20,
    Deactivate = 21,
    ControlReclaimed = 22,
    DragProbeResult = 23,
    DragEnter = 24,

    ClipboardData = 30,
    ClipboardFiles = 31,

    FileRequest = 40,
    FileHeader = 41,
    FileChunk = 42,
    FileDone = 43,
    FileError = 44,
    FileCancel = 45,

    LayoutUpdate = 50,
}

public enum MouseButton : byte
{
    Left,
    Right,
    Middle,
    X1,
    X2,
}

/// <summary>A message exchanged between two connected machines (after the secure handshake).</summary>
public interface IMessage
{
    MessageType Type { get; }

    void WriteBody(PacketWriter w);
}

/// <summary>Describes a machine: its name, monitors and whether sharing is currently paused on it.</summary>
public sealed record PeerInfoMessage(
    string Name,
    string AppVersion,
    IReadOnlyList<ScreenRect> Monitors,
    bool Suspended,
    string? SuspendReason) : IMessage
{
    public MessageType Type => MessageType.PeerInfo;

    public void WriteBody(PacketWriter w)
    {
        w.String(Name).String(AppVersion).I32(Monitors.Count);
        foreach (var m in Monitors)
        {
            w.I32(m.Left).I32(m.Top).I32(m.Right).I32(m.Bottom);
        }

        w.Bool(Suspended).String(SuspendReason);
    }

    public static PeerInfoMessage Read(PacketReader r)
    {
        var name = r.RequiredString();
        var version = r.RequiredString();
        var count = r.I32();
        if (count < 0 || count > 32)
        {
            throw new InvalidDataException("Invalid monitor count.");
        }

        var monitors = new ScreenRect[count];
        for (var i = 0; i < count; i++)
        {
            monitors[i] = new ScreenRect(r.I32(), r.I32(), r.I32(), r.I32());
        }

        return new PeerInfoMessage(name, version, monitors, r.Bool(), r.String());
    }
}

public enum AuthorizationStatus : byte
{
    /// <summary>This PC allows the connection.</summary>
    Accepted = 1,

    /// <summary>This PC's owner has not decided yet.</summary>
    Pending = 2,

    /// <summary>This PC refuses the connection; see the reason.</summary>
    Rejected = 3,
}

/// <summary>What this PC's user chose, sent along with an <see cref="AuthorizationMessage"/>.</summary>
public enum ConnectionIntent : byte
{
    /// <summary>Nothing in particular: an automatic connection, or a refusal for the reason given.</summary>
    None = 0,

    /// <summary>
    /// With <see cref="AuthorizationStatus.Rejected"/>: this PC's user disconnected the other PC. Neither PC connects
    /// to the other again until one of them reconnects.
    /// </summary>
    Disconnect = 1,

    /// <summary>This PC's user chose to reconnect: lifts a disconnect made on either PC.</summary>
    Reconnect = 2,
}

/// <summary>
/// First message on every connection: whether this PC allows the other one in. A connection carries
/// keyboard, mouse and clipboard traffic only after both PCs have sent <see cref="AuthorizationStatus.Accepted"/>.
/// It is also how a PC tells the other one it was disconnected on purpose (see <see cref="ConnectionIntent"/>).
/// </summary>
/// <remarks>
/// The intent was added in 0.8.6, at the end of the message: older versions read the status and reason and ignore
/// the rest, and a message from an older version has no intent.
/// </remarks>
public sealed record AuthorizationMessage(AuthorizationStatus Status, string? Reason, ConnectionIntent Intent = ConnectionIntent.None) : IMessage
{
    public MessageType Type => MessageType.Authorization;

    public void WriteBody(PacketWriter w) => w.U8((byte)Status).String(Reason).U8((byte)Intent);

    public static AuthorizationMessage Read(PacketReader r)
    {
        var status = r.U8();
        if (status is < 1 or > 3)
        {
            throw new InvalidDataException("Unknown authorization status.");
        }

        var reason = r.String();
        var intent = r.Remaining > 0 ? r.U8() : (byte)0;
        return new AuthorizationMessage(
            (AuthorizationStatus)status,
            reason,
            intent <= (byte)ConnectionIntent.Reconnect ? (ConnectionIntent)intent : ConnectionIntent.None); // newer intents: ignore
    }
}

public sealed record HeartbeatMessage : IMessage
{
    public static readonly HeartbeatMessage Instance = new();

    public MessageType Type => MessageType.Heartbeat;

    public void WriteBody(PacketWriter w)
    {
    }
}

/// <summary>Absolute cursor position in the receiving machine's screen coordinates.</summary>
public sealed record MouseMoveMessage(int X, int Y) : IMessage
{
    public MessageType Type => MessageType.MouseMove;

    public void WriteBody(PacketWriter w) => w.I32(X).I32(Y);

    public static MouseMoveMessage Read(PacketReader r) => new(r.I32(), r.I32());
}

public sealed record MouseButtonMessage(MouseButton Button, bool Down) : IMessage
{
    public MessageType Type => MessageType.MouseButton;

    public void WriteBody(PacketWriter w) => w.U8((byte)Button).Bool(Down);

    public static MouseButtonMessage Read(PacketReader r)
    {
        var button = r.U8();
        if (button > (byte)MouseButton.X2)
        {
            throw new InvalidDataException("Unknown mouse button.");
        }

        return new MouseButtonMessage((MouseButton)button, r.Bool());
    }
}

public sealed record MouseWheelMessage(int Delta, bool Horizontal) : IMessage
{
    public MessageType Type => MessageType.MouseWheel;

    public void WriteBody(PacketWriter w) => w.I32(Delta).Bool(Horizontal);

    public static MouseWheelMessage Read(PacketReader r) => new(r.I32(), r.Bool());
}

public sealed record KeyMessage(ushort VirtualKey, ushort ScanCode, bool Extended, bool Up) : IMessage
{
    public MessageType Type => MessageType.Key;

    public void WriteBody(PacketWriter w) => w.U16(VirtualKey).U16(ScanCode).Bool(Extended).Bool(Up);

    public static KeyMessage Read(PacketReader r) => new(r.U16(), r.U16(), r.Bool(), r.Bool());
}

/// <summary>The pointer has arrived on the receiving machine at the given position.</summary>
public sealed record ActivateMessage(int X, int Y) : IMessage
{
    public MessageType Type => MessageType.Activate;

    public void WriteBody(PacketWriter w) => w.I32(X).I32(Y);

    public static ActivateMessage Read(PacketReader r) => new(r.I32(), r.I32());
}

/// <summary>
/// The pointer has left the receiving machine. When <see cref="ProbeDrag"/> is set, the left button was held
/// while leaving, so the receiver checks whether files are being dragged and reports them back.
/// </summary>
public sealed record DeactivateMessage(bool ProbeDrag, Guid DragId) : IMessage
{
    public MessageType Type => MessageType.Deactivate;

    public void WriteBody(PacketWriter w) => w.Bool(ProbeDrag).Guid(DragId);

    public static DeactivateMessage Read(PacketReader r) => new(r.Bool(), r.Guid());
}

/// <summary>Someone used the receiving machine's own mouse/keyboard, so it took back control.</summary>
public sealed record ControlReclaimedMessage : IMessage
{
    public static readonly ControlReclaimedMessage Instance = new();

    public MessageType Type => MessageType.ControlReclaimed;

    public void WriteBody(PacketWriter w)
    {
    }
}

public sealed record DragProbeResultMessage(Guid DragId, FileManifest Files) : IMessage
{
    public MessageType Type => MessageType.DragProbeResult;

    public void WriteBody(PacketWriter w)
    {
        w.Guid(DragId);
        Files.Write(w);
    }

    public static DragProbeResultMessage Read(PacketReader r) => new(r.Guid(), FileManifest.Read(r));
}

/// <summary>Files are being dragged onto the receiving machine; they can be pulled from <see cref="SourceId"/>.</summary>
public sealed record DragEnterMessage(Guid DragId, Guid SourceId, FileManifest Files) : IMessage
{
    public MessageType Type => MessageType.DragEnter;

    public void WriteBody(PacketWriter w)
    {
        w.Guid(DragId).Guid(SourceId);
        Files.Write(w);
    }

    public static DragEnterMessage Read(PacketReader r) => new(r.Guid(), r.Guid(), FileManifest.Read(r));
}

public sealed record ClipboardDataMessage(long Timestamp, string? Text, string? Rtf, string? Html, byte[]? Png) : IMessage
{
    public MessageType Type => MessageType.ClipboardData;

    public void WriteBody(PacketWriter w) =>
        w.I64(Timestamp).String(Text).String(Rtf).String(Html).NullableBytes(Png);

    public static ClipboardDataMessage Read(PacketReader r) => new(r.I64(), r.String(), r.String(), r.String(), r.Bytes());
}

public sealed record ClipboardFilesMessage(Guid OfferId, long Timestamp, FileManifest Files) : IMessage
{
    public MessageType Type => MessageType.ClipboardFiles;

    public void WriteBody(PacketWriter w)
    {
        w.Guid(OfferId).I64(Timestamp);
        Files.Write(w);
    }

    public static ClipboardFilesMessage Read(PacketReader r) => new(r.Guid(), r.I64(), FileManifest.Read(r));
}

public sealed record FileRequestMessage(Guid TransferId, Guid OfferId) : IMessage
{
    public MessageType Type => MessageType.FileRequest;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId).Guid(OfferId);

    public static FileRequestMessage Read(PacketReader r) => new(r.Guid(), r.Guid());
}

public sealed record FileHeaderMessage(Guid TransferId, int Index, string RelativePath, long Size, bool IsDirectory) : IMessage
{
    public MessageType Type => MessageType.FileHeader;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId).I32(Index).String(RelativePath).I64(Size).Bool(IsDirectory);

    public static FileHeaderMessage Read(PacketReader r) => new(r.Guid(), r.I32(), r.RequiredString(), r.I64(), r.Bool());
}

public sealed record FileChunkMessage(Guid TransferId, int Index, byte[] Data) : IMessage
{
    public MessageType Type => MessageType.FileChunk;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId).I32(Index).Bytes(Data);

    public static FileChunkMessage Read(PacketReader r) => new(r.Guid(), r.I32(), r.RequiredBytes());
}

public sealed record FileDoneMessage(Guid TransferId) : IMessage
{
    public MessageType Type => MessageType.FileDone;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId);

    public static FileDoneMessage Read(PacketReader r) => new(r.Guid());
}

public sealed record FileErrorMessage(Guid TransferId, string Error) : IMessage
{
    public MessageType Type => MessageType.FileError;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId).String(Error);

    public static FileErrorMessage Read(PacketReader r) => new(r.Guid(), r.RequiredString());
}

public sealed record FileCancelMessage(Guid TransferId) : IMessage
{
    public MessageType Type => MessageType.FileCancel;

    public void WriteBody(PacketWriter w) => w.Guid(TransferId);

    public static FileCancelMessage Read(PacketReader r) => new(r.Guid());
}

public sealed record LayoutUpdateMessage(LayoutState Layout) : IMessage
{
    public MessageType Type => MessageType.LayoutUpdate;

    public void WriteBody(PacketWriter w)
    {
        w.I32(Layout.Rows).I32(Layout.Columns).Bool(Layout.WrapAround).I64(Layout.Version).I32(Layout.Cells.Count);
        foreach (var id in Layout.Cells)
        {
            w.Guid(id);
        }
    }

    public static LayoutUpdateMessage Read(PacketReader r)
    {
        var state = new LayoutState
        {
            Rows = r.I32(),
            Columns = r.I32(),
            WrapAround = r.Bool(),
            Version = r.I64(),
        };
        var count = r.I32();
        if (count < 0 || count > MachineLayout.MaxRows * MachineLayout.MaxColumns)
        {
            throw new InvalidDataException("Invalid layout.");
        }

        for (var i = 0; i < count; i++)
        {
            state.Cells.Add(r.Guid());
        }

        return new LayoutUpdateMessage(state);
    }
}

public static class MessageCodec
{
    public static byte[] Encode(IMessage message)
    {
        var w = new PacketWriter();
        w.U8((byte)message.Type);
        message.WriteBody(w);
        return w.ToArray();
    }

    public static IMessage Decode(ReadOnlyMemory<byte> payload)
    {
        var r = new PacketReader(payload);
        var type = (MessageType)r.U8();
        return type switch
        {
            MessageType.PeerInfo => PeerInfoMessage.Read(r),
            MessageType.Heartbeat => HeartbeatMessage.Instance,
            MessageType.Authorization => AuthorizationMessage.Read(r),
            MessageType.MouseMove => MouseMoveMessage.Read(r),
            MessageType.MouseButton => MouseButtonMessage.Read(r),
            MessageType.MouseWheel => MouseWheelMessage.Read(r),
            MessageType.Key => KeyMessage.Read(r),
            MessageType.Activate => ActivateMessage.Read(r),
            MessageType.Deactivate => DeactivateMessage.Read(r),
            MessageType.ControlReclaimed => ControlReclaimedMessage.Instance,
            MessageType.DragProbeResult => DragProbeResultMessage.Read(r),
            MessageType.DragEnter => DragEnterMessage.Read(r),
            MessageType.ClipboardData => ClipboardDataMessage.Read(r),
            MessageType.ClipboardFiles => ClipboardFilesMessage.Read(r),
            MessageType.FileRequest => FileRequestMessage.Read(r),
            MessageType.FileHeader => FileHeaderMessage.Read(r),
            MessageType.FileChunk => FileChunkMessage.Read(r),
            MessageType.FileDone => FileDoneMessage.Read(r),
            MessageType.FileError => FileErrorMessage.Read(r),
            MessageType.FileCancel => FileCancelMessage.Read(r),
            MessageType.LayoutUpdate => LayoutUpdateMessage.Read(r),
            _ => throw new InvalidDataException($"Unknown message type {(byte)type}."),
        };
    }
}
