using PatchSync.Common.Chunking;
using PatchSync.SDK.Formats;

namespace PatchSync.Formats.Uop;

/// <summary>
/// Format plugin <c>uop-v1</c> for vanilla Ultima Online <c>.uop</c> (MYP) containers. Each entry's bytes (per-entry
/// header plus stored data) are one unit, so an unchanged entry is copied from the local file even when the tables and
/// the entries around it moved; the header, block tables and gaps are chunked content-defined.
/// </summary>
/// <remarks>
/// The tiling is a wire format: it must never change under this id. A file that is not a well-formed UOP container, or
/// whose entries overlap the header, a block table or each other (identical ranges count once), is chunked exactly
/// like a plain file.
/// </remarks>
public sealed class UopFormat : IFormatPlugin
{
    public const string Id = "uop-v1";

    private static readonly FastCDCChunker Chunker = new();

    public string FormatId => Id;

    public bool Detect(string relativePath, ReadOnlySpan<byte> head) =>
        relativePath is not null
        && relativePath.EndsWith(".uop", StringComparison.OrdinalIgnoreCase)
        && head.StartsWith("MYP\0"u8);

    public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!UopLayoutReader.TryRead(file, out var layout, out _)) return UnitTiler.Opaque(file, options, Chunker);
        var units = Units(layout!);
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

    /// <summary>The sorted, distinct entry ranges, or null when one overlaps the header, a table or another entry.</summary>
    private static List<FormatUnit>? Units(UopLayout layout)
    {
        var units = new List<FormatUnit>(layout.Entries.Count);
        foreach (var e in layout.Entries)
            units.Add(new FormatUnit(e.Offset, (long)e.HeaderLength + e.CompressedSize, Splittable: e.Compression == 0));
        // Atomic before splittable for the same range, so a duplicate with a different flag resolves deterministically.
        units.Sort(static (a, b) => a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset)
            : a.Length != b.Length ? a.Length.CompareTo(b.Length)
            : a.Splittable.CompareTo(b.Splittable));

        var distinct = new List<FormatUnit>(units.Count);
        foreach (var u in units)
        {
            if (distinct.Count > 0 && distinct[^1].Offset == u.Offset && distinct[^1].Length == u.Length) continue;
            distinct.Add(u);
        }

        // Every structure (header, tables, units) sorted by start must end at or before the next one starts.
        var spans = new List<(long Start, long End)>(distinct.Count + layout.Blocks.Count + 1) { (0, UopLayoutReader.HeaderSize) };
        foreach (var b in layout.Blocks) spans.Add((b.Offset, UopLayoutReader.End(b)));
        foreach (var u in distinct) spans.Add((u.Offset, u.Offset + u.Length));
        spans.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        for (var i = 1; i < spans.Count; i++)
            if (spans[i].Start < spans[i - 1].End)
                return null;
        return distinct;
    }
}
