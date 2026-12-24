using System.Buffers.Binary;
using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.Tests.Formats;

/// <summary>
/// Fake format plugin (id <c>"test-units"</c>): a file starting with <c>"TU01"</c>, <c>u32 count</c>,
/// <c>u32 length[count]</c> (little-endian) has atomic units laid out back to back after that header; bytes after the
/// last unit are a trailing gap. Anything else, including a header whose units do not fit the file, is opaque.
/// </summary>
public sealed class TestUnitsFormat : IFormatPlugin
{
    public const string Id = "test-units";
    private static readonly byte[] Magic = "TU01"u8.ToArray();
    private static readonly FastCDCChunker Chunker = new();

    public string FormatId => Id;

    public bool Detect(string relativePath, ReadOnlySpan<byte> head) => head.StartsWith(Magic);

    public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
    {
        var units = TryReadUnits(file);
        if (units is null) return UnitTiler.Opaque(file, options, Chunker);
        try
        {
            return UnitTiler.Tile(file, units, options, Chunker);
        }
        catch (InvalidDataException)
        {
            return UnitTiler.Opaque(file, options, Chunker);
        }
    }

    /// <summary>Builds a file in this format from <paramref name="units"/>, followed by <paramref name="trailer"/>.</summary>
    public static byte[] Create(IReadOnlyList<byte[]> units, byte[]? trailer = null)
    {
        using var ms = new MemoryStream();
        ms.Write(Magic);
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)units.Count);
        ms.Write(u32);
        foreach (var u in units)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)u.Length);
            ms.Write(u32);
        }
        foreach (var u in units) ms.Write(u);
        if (trailer is not null) ms.Write(trailer);
        return ms.ToArray();
    }

    private static List<FormatUnit>? TryReadUnits(Stream file)
    {
        var length = file.Length;
        if (length < 8) return null;
        file.Position = 0;
        Span<byte> header = stackalloc byte[8];
        file.ReadExactly(header);
        if (!header[..4].SequenceEqual(Magic)) return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        // Bound the table by the file before allocating.
        if (count > (length - 8) / 4) return null;
        var table = new byte[count * 4];
        file.ReadExactly(table);
        var units = new List<FormatUnit>((int)count);
        long offset = 8 + table.Length;
        for (var i = 0; i < count; i++)
        {
            long unitLength = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 4));
            if (unitLength == 0) continue;
            if (unitLength > length - offset) return null;
            units.Add(new FormatUnit(offset, unitLength, Splittable: false));
            offset += unitLength;
        }
        return units;
    }
}
