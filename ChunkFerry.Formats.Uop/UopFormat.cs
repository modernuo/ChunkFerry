using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.Formats.Uop;

/// <summary>
/// Format plugin <c>uop-v1</c> for Ultima Online <c>.uop</c> (MYP) containers. Each entry's stored data is one
/// splittable unit, so unchanged data is reused even when its neighbours moved; the header, block tables and gaps are
/// chunked content-defined.
/// </summary>
/// <remarks>
/// <para>
/// The per-entry header is never part of the data unit: it carries metadata such as a timestamp that a repack rewrites
/// even when the data is unchanged. In a file with at most two headers per <see cref="ChunkingOptions.MinSize"/> bytes,
/// headers are gap bytes, so each entry's data is its own piece; in a denser file each header is a unit of its own,
/// grouped with its small neighbours, which keeps the chunk count bounded.
/// </para>
/// <para>
/// The tiling is a wire format: changing it needs a new format id. A malformed container, or one whose entries overlap
/// the header, a block table or each other (identical entries count once), is chunked like a plain file.
/// </para>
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
        var units = Units(layout!, options);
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

    /// <summary>The sorted units of <paramref name="layout"/>, or null when an entry overlaps the header, a table or another entry.</summary>
    internal static List<FormatUnit>? Units(UopLayout layout, ChunkingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var entries = layout.Entries
            .DistinctBy(static e => (e.Offset, e.HeaderLength, e.CompressedSize))
            .OrderBy(static e => e.Offset).ThenBy(static e => e.HeaderLength).ThenBy(static e => e.CompressedSize)
            .ToList();

        // Every structure (header, tables, entries) sorted by start must end at or before the next one starts.
        var spans = new List<(long Start, long End)>(entries.Count + layout.Blocks.Count + 1) { (0, UopLayoutReader.HeaderSize) };
        foreach (var b in layout.Blocks) spans.Add((b.Offset, UopLayoutReader.End(b)));
        foreach (var e in entries) spans.Add((e.Offset, e.Offset + e.HeaderLength + e.CompressedSize));
        spans.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        for (var i = 1; i < spans.Count; i++)
            if (spans[i].Start < spans[i - 1].End)
                return null;

        var headers = entries.Count(static e => e.HeaderLength > 0);
        var headerUnits = headers > 2 * (layout.FileLength / options.MinSize);
        var units = new List<FormatUnit>(headerUnits ? 2 * entries.Count : entries.Count);
        foreach (var e in entries)
        {
            if (headerUnits && e.HeaderLength > 0) units.Add(new FormatUnit(e.Offset, e.HeaderLength, Splittable: true));
            if (e.CompressedSize > 0) units.Add(new FormatUnit(e.Offset + e.HeaderLength, e.CompressedSize, Splittable: true));
        }
        return units;
    }
}
