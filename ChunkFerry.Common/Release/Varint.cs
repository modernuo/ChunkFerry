namespace ChunkFerry.Common.Release;

/// <summary>Unsigned LEB128, bounded on read.</summary>
internal static class Varint
{
    public static void Write(Stream output, ulong value)
    {
        while (value > 0x7F)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    /// <exception cref="InvalidReleaseException">Truncated, longer than 10 bytes, or above <paramref name="max"/>.</exception>
    public static ulong Read(ref ReadOnlySpan<byte> data, ulong max)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (data.IsEmpty) break;
            var b = data[0];
            data = data[1..];
            var part = (ulong)(b & 0x7F);
            if (shift == 63 && part > 1) break;
            value |= part << shift;
            if ((b & 0x80) != 0) continue;
            if (value > max) break;
            return value;
        }
        throw new InvalidReleaseException("A number in the release data is malformed or out of range.");
    }

    public static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));
    public static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);
}
