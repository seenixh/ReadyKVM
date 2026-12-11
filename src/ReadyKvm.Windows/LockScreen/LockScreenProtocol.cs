using System.Buffers.Binary;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>
/// Messages from the Ready KVM app (running as the signed-in user) to the input helper (running as SYSTEM in
/// the same session), carrying input from other PCs. Each message is a fixed 9-byte frame.
/// </summary>
public static class LockScreenProtocol
{
    public const int FrameSize = 9;

    /// <summary>
    /// The one byte the helper sends once it has checked that the program connecting is Ready KVM. A program it
    /// turns away gets the pipe closed instead.
    /// </summary>
    public const byte Accepted = 0xA5;

    public enum Command : byte
    {
        MoveTo = 1,
        Button = 2,
        Wheel = 3,
        Key = 4,
    }

    /// <summary>One pipe per Windows session, so several signed-in users don't interfere.</summary>
    public static string PipeName(int sessionId) => $"ReadyKVM-LockScreen-{sessionId}";

    public static byte[] MoveTo(int x, int y) => Frame(Command.MoveTo, x, y);

    public static byte[] Button(MouseButton button, bool down) => Frame(Command.Button, (int)button, down ? 1 : 0);

    public static byte[] Wheel(int delta, bool horizontal) => Frame(Command.Wheel, delta, horizontal ? 1 : 0);

    public static byte[] Key(ushort vk, ushort scan, bool extended, bool up) =>
        Frame(Command.Key, vk | (scan << 16), (extended ? 1 : 0) | (up ? 2 : 0));

    /// <summary>Decodes a frame into the matching call on <paramref name="target"/>. Returns false for unknown frames.</summary>
    public static bool Apply(ReadOnlySpan<byte> frame, ILockScreenInputTarget target)
    {
        if (frame.Length != FrameSize)
        {
            return false;
        }

        var a = BinaryPrimitives.ReadInt32LittleEndian(frame[1..]);
        var b = BinaryPrimitives.ReadInt32LittleEndian(frame[5..]);
        switch ((Command)frame[0])
        {
            case Command.MoveTo:
                target.MoveTo(a, b);
                return true;
            case Command.Button when a is >= 0 and <= (int)MouseButton.X2:
                target.Button((MouseButton)a, b != 0);
                return true;
            case Command.Wheel:
                target.Wheel(a, b != 0);
                return true;
            case Command.Key:
                target.Key((ushort)(a & 0xFFFF), (ushort)((a >> 16) & 0xFFFF), (b & 1) != 0, (b & 2) != 0);
                return true;
            default:
                return false;
        }
    }

    private static byte[] Frame(Command command, int a, int b)
    {
        var frame = new byte[FrameSize];
        frame[0] = (byte)command;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), a);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5), b);
        return frame;
    }
}

/// <summary>Where decoded lock-screen input goes (SendInput in the helper; a recorder in tests).</summary>
public interface ILockScreenInputTarget
{
    void MoveTo(int x, int y);

    void Button(MouseButton button, bool down);

    void Wheel(int delta, bool horizontal);

    void Key(ushort vk, ushort scan, bool extended, bool up);
}
