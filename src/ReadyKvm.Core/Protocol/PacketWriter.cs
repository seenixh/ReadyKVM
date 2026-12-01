using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace ReadyKvm.Core.Protocol;

/// <summary>Little-endian binary writer used for all wire messages.</summary>
public sealed class PacketWriter
{
    private readonly ArrayBufferWriter<byte> _buffer;

    public PacketWriter(int initialCapacity = 128)
    {
        _buffer = new ArrayBufferWriter<byte>(initialCapacity);
    }

    public int Length => _buffer.WrittenCount;

    public PacketWriter U8(byte value)
    {
        _buffer.GetSpan(1)[0] = value;
        _buffer.Advance(1);
        return this;
    }

    public PacketWriter Bool(bool value) => U8(value ? (byte)1 : (byte)0);

    public PacketWriter U16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.GetSpan(2), value);
        _buffer.Advance(2);
        return this;
    }

    public PacketWriter I32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.GetSpan(4), value);
        _buffer.Advance(4);
        return this;
    }

    public PacketWriter U32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.GetSpan(4), value);
        _buffer.Advance(4);
        return this;
    }

    public PacketWriter I64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.GetSpan(8), value);
        _buffer.Advance(8);
        return this;
    }

    public PacketWriter Guid(Guid value)
    {
        value.TryWriteBytes(_buffer.GetSpan(16));
        _buffer.Advance(16);
        return this;
    }

    /// <summary>Writes a length-prefixed UTF-8 string. Null is encoded as length -1.</summary>
    public PacketWriter String(string? value)
    {
        if (value is null)
        {
            return I32(-1);
        }

        var count = Encoding.UTF8.GetByteCount(value);
        I32(count);
        Encoding.UTF8.GetBytes(value, _buffer.GetSpan(count));
        _buffer.Advance(count);
        return this;
    }

    /// <summary>Writes a length-prefixed byte array. Null is encoded as length -1.</summary>
    public PacketWriter Bytes(ReadOnlySpan<byte> value, bool isNull = false)
    {
        if (isNull)
        {
            return I32(-1);
        }

        I32(value.Length);
        value.CopyTo(_buffer.GetSpan(value.Length));
        _buffer.Advance(value.Length);
        return this;
    }

    public PacketWriter NullableBytes(byte[]? value) => value is null ? I32(-1) : Bytes(value);

    /// <summary>Writes raw bytes without a length prefix.</summary>
    public PacketWriter Raw(ReadOnlySpan<byte> value)
    {
        value.CopyTo(_buffer.GetSpan(value.Length));
        _buffer.Advance(value.Length);
        return this;
    }

    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();

    public ReadOnlySpan<byte> WrittenSpan => _buffer.WrittenSpan;
}
