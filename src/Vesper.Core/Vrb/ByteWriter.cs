using System.Buffers.Binary;

namespace Vesper.Core.Vrb;

/// <summary>A growable little-endian byte buffer (Python: the encoders' <c>bytearray</c>).</summary>
internal sealed class ByteWriter(int capacity = 256)
{
    private byte[] _buf = new byte[Math.Max(capacity, 16)];

    public int Length { get; private set; }

    public Span<byte> Written => _buf.AsSpan(0, Length);

    private Span<byte> Grow(int n)
    {
        int need = Length + n;
        if (need > _buf.Length)
        {
            int size = Math.Max(need, (int)Math.Min((long)_buf.Length * 2, Array.MaxLength));
            Array.Resize(ref _buf, size);
        }
        var s = _buf.AsSpan(Length, n);
        Length = need;
        return s;
    }

    public void U8(byte b) => Grow(1)[0] = b;
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Grow(2), v);
    public void I32(int v) => BinaryPrimitives.WriteInt32LittleEndian(Grow(4), v);
    public void Bytes(ReadOnlySpan<byte> b) => b.CopyTo(Grow(b.Length));
    public void Zeros(int n) => Grow(n).Clear();

    /// <summary>Drops everything after <paramref name="length"/>.</summary>
    public void Truncate(int length) => Length = length;

    public byte[] ToArray() => _buf.AsSpan(0, Length).ToArray();
}
