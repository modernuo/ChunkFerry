using PatchSync.Common.Chunking;
using PatchSync.Formats.Uop;
using PatchSync.SDK.Formats;

namespace PatchSync.Tests.Benchmarks;

/// <summary>
/// A benchmark-only UOP plugin that cuts the other way of the I2 measurement (P6 final review): which entries are units.
/// It is never shipped; its id differs from <see cref="UopFormat.Id"/> so both can be built side by side.
/// </summary>
/// <param name="uncompressedEntriesAreUnits">
/// True: every entry is a unit (uncompressed entries splittable above MaxSize), the tiling before the I2 decision.
/// False: only compressed entries are units and uncompressed entries are FastCDC gaps.
/// </param>
internal sealed class UopUnitVariant(string formatId, bool uncompressedEntriesAreUnits) : IFormatPlugin
{
    private static readonly FastCDCChunker Chunker = new();

    public string FormatId => formatId;

    public bool Detect(string relativePath, ReadOnlySpan<byte> head) => new UopFormat().Detect(relativePath, head);

    public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
    {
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

    private List<FormatUnit>? Units(UopLayout layout)
    {
        var all = layout.Entries
            .Select(e => (Unit: new FormatUnit(e.Offset, (long)e.HeaderLength + e.CompressedSize, Splittable: e.Compression == 0),
                Compressed: e.Compression != 0))
            .OrderBy(x => x.Unit.Offset).ThenBy(x => x.Unit.Length).ThenBy(x => x.Unit.Splittable)
            .ToList();
        var spans = new List<(long Start, long End)> { (0, UopLayoutReader.HeaderSize) };
        spans.AddRange(layout.Blocks.Select(b => (b.Offset, UopLayoutReader.End(b))));
        var distinct = new List<(FormatUnit Unit, bool Compressed)>();
        foreach (var x in all)
        {
            if (distinct.Count > 0 && distinct[^1].Unit.Offset == x.Unit.Offset && distinct[^1].Unit.Length == x.Unit.Length)
            {
                if (x.Compressed) distinct[^1] = (distinct[^1].Unit with { Splittable = false }, true);
                continue;
            }
            distinct.Add(x);
        }
        spans.AddRange(distinct.Select(x => (x.Unit.Offset, x.Unit.Offset + x.Unit.Length)));
        spans.Sort();
        for (var i = 1; i < spans.Count; i++)
            if (spans[i].Start < spans[i - 1].End)
                return null;
        return uncompressedEntriesAreUnits
            ? distinct.Select(x => x.Unit).ToList()
            : distinct.Where(x => x.Compressed).Select(x => x.Unit with { Splittable = false }).ToList();
    }
}
