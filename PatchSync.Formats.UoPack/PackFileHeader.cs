using System.Buffers.Binary;

namespace PatchSync.Formats.UoPack;

/// <summary>
/// The 16-byte <c>FileHeader</c> every binary pack file starts with (pack-format.md, "FileHeader and versioning"):
/// <c>magic u32, version u16, kind u16, reserved u64</c>, little-endian.
/// </summary>
/// <param name="Magic">The file type: its ASCII tag read as a little-endian u32 (see <see cref="PackMagic"/>).</param>
/// <param name="Version">1 (0 for pre-1.0 packs, same layout); readers reject anything higher.</param>
/// <param name="Kind">Compression of the rest of the file: 0 raw, 1 Brotli, 2 chunked Brotli, 3 chunked zstd.</param>
/// <param name="Reserved">0.</param>
internal readonly record struct PackFileHeader(uint Magic, ushort Version, ushort Kind, ulong Reserved)
{
    public const int Size = 16;

    /// <summary>Highest <see cref="Version"/> a 1.x reader accepts.</summary>
    public const ushort MaxVersion = 1;

    /// <summary>Kind 0: the payload follows the header as is.</summary>
    public const ushort KindRaw = 0;

    /// <summary>Kind 1: one Brotli stream (retired in pack revision 1.6).</summary>
    public const ushort KindBrotli = 1;

    /// <summary>Kind 2: Kind 3's layout with Brotli chunks (retired in pack revision 1.6).</summary>
    public const ushort KindChunkedBrotli = 2;

    /// <summary>Kind 3: fixed-size chunks, each an independent zstd frame (see <see cref="ChunkedFileTable"/>).</summary>
    public const ushort KindChunkedZstd = 3;

    /// <summary>Reads the documented fields; false only when <paramref name="bytes"/> is shorter than <see cref="Size"/>.</summary>
    /// <remarks>No field is validated: the caller decides what it accepts.</remarks>
    public static bool TryRead(ReadOnlySpan<byte> bytes, out PackFileHeader header)
    {
        if (bytes.Length < Size)
        {
            header = default;
            return false;
        }
        header = new PackFileHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));
        return true;
    }
}
