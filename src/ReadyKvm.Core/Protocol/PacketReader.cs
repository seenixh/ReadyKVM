using System.Buffers.Binary;
using System.Text;

namespace ReadyKvm.Core.Protocol;

/// <summary>Bounds-checked little-endian reader. Throws <see cref="InvalidDataException"/> on malformed input.</summary>
public sealed class PacketReader
{
    private readonly ReadOnlyMemory<byte> _data;
    private int _position;

    public PacketReader(ReadOnlyMemory<byte> data)
    {
        _data = data;
    }

    public int Remaining => _data.Length - _position;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining)
        {
            throw new InvalidDataException("Message is truncated or malformed.");
        }

        var span = _data.Span.Slice(_position, count);
        _position += count;
        return span;
    }

    public byte U8() => Take(1)[0];

    public bool Bool() => U8() != 0;

    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public Guid Guid() => new(Take(16));

    public string? String()
    {
        var length = I32();
        if (length == -1)
        {
            return null;
        }

        return Encoding.UTF8.GetString(Take(length));
    }

    public string RequiredString() => String() ?? throw new InvalidDataException("Expected a string.");

    public byte[]? Bytes()
    {
        var length = I32();
        if (length == -1)
        {
            return null;
        }

        return Take(length).ToArray();
    }

    public byte[] RequiredBytes() => Bytes() ?? throw new InvalidDataException("Expected bytes.");

    public byte[] Raw(int count) => Take(count).ToArray();
}
