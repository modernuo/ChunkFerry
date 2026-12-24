using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.Formats.UoPack;

/// <summary>How <see cref="UoPackFormat.Analyze"/> sees a file.</summary>
internal enum UoPackLayoutKind
{
    /// <summary>No units: the file is chunked like a plain file.</summary>
    Opaque,

    /// <summary>Kind 3: each zstd frame is a unit.</summary>
    ChunkedZstd,

    /// <summary>Kind 0 record store: each distinct compressed (codec 2) record payload is a unit; raw payloads are chunked as gaps.</summary>
    RecordStore,
}

/// <summary>The units <see cref="UoPackFormat"/> found in a file.</summary>
/// <param name="Kind">The layout; <see cref="UoPackLayoutKind.Opaque"/> has no units.</param>
/// <param name="Units">Sorted, non-overlapping, non-empty unit ranges.</param>
/// <param name="OpaqueReason">Why the file is opaque; null otherwise.</param>
internal sealed record UoPackAnalysis(UoPackLayoutKind Kind, IReadOnlyList<FormatUnit> Units, string? OpaqueReason);

/// <summary>
/// Format plugin <c>uopack-v1</c> for ModernUO client packs (pack-format.md). Each Kind 3 zstd frame and each distinct
/// compressed record-store payload is one unit, so an unchanged frame or record is reused even when its neighbours
/// moved; headers, tables, raw (codec 0) payloads and trailing bytes are chunked content-defined.
/// </summary>
/// <remarks>
/// <para>The tiling is a wire format: changing it needs a new format id.</para>
/// <para>
/// Anything pack-format.md does not document (unknown kind, codec, version or magic, non-zero <c>reserved</c>, a Kind 0
/// file that is not a record store, an out-of-bounds table) is opaque and chunked like a plain file.
/// <see cref="Detect"/> accepts only Kind 3 files and Kind 0 record stores.
/// </para>
/// </remarks>
public sealed class UoPackFormat : IFormatPlugin
{
    public const string Id = "uopack-v1";

    private static readonly FastCDCChunker Chunker = new();

    public string FormatId => Id;

    public bool Detect(string relativePath, ReadOnlySpan<byte> head) =>
        PackFileHeader.TryRead(head, out var header) && Structured(header);

    public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
    {
        ArgumentNullException.ThrowIfNull(file);
        var analysis = Analyze(file);
        if (analysis.Kind == UoPackLayoutKind.Opaque) return UnitTiler.Opaque(file, options, Chunker);
        try
        {
            return UnitTiler.Tile(file, analysis.Units, options, Chunker);
        }
        catch (InvalidDataException)
        {
            return UnitTiler.Opaque(file, options, Chunker);
        }
    }

    /// <summary>
    /// The units of a readable, seekable <paramref name="file"/> (repositioned), or an opaque result with a reason;
    /// never throws for bad data.
    /// </summary>
    internal static UoPackAnalysis Analyze(Stream file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanRead || !file.CanSeek)
            throw new ArgumentException("The file stream must be readable and seekable.", nameof(file));

        var length = file.Length;
        if (length < PackFileHeader.Size) return Opaque($"The file ({length} bytes) is shorter than the 16-byte FileHeader.");
        Span<byte> head = stackalloc byte[PackFileHeader.Size];
        file.Position = 0;
        if (file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
            return Opaque("The file ended inside the FileHeader.");
        PackFileHeader.TryRead(head, out var header);

        if (!PackMagic.IsKnown(header.Magic)) return Opaque($"Unknown magic 0x{header.Magic:X8}.");
        if (header.Version != PackFileHeader.CurrentVersion) return Opaque($"Unknown version {header.Version}.");
        if (header.Reserved != 0) return Opaque("The FileHeader's reserved field is not 0.");
        if (header.Kind == PackFileHeader.KindChunkedZstd)
        {
            if (!ChunkedFileTable.TryRead(file, out var table, out var reason)) return Opaque(reason);
            var units = new FormatUnit[table!.FrameSizes.Length];
            for (var i = 0; i < units.Length; i++)
                units[i] = new FormatUnit(table.FrameOffsets[i], table.FrameSizes[i], Splittable: false);
            return new UoPackAnalysis(UoPackLayoutKind.ChunkedZstd, units, null);
        }

        if (header.Kind == PackFileHeader.KindRaw && PackMagic.IsRecordStore(header.Magic))
        {
            if (!RecordStoreTable.TryRead(file, out var table, out var reason)) return Opaque(reason);
            var units = StoreUnits(table!.Records, out reason);
            return units is null ? Opaque(reason) : new UoPackAnalysis(UoPackLayoutKind.RecordStore, units, null);
        }

        return header.Kind == PackFileHeader.KindRaw
            ? Opaque("A Kind 0 file that is not a record store has no units.")
            : Opaque($"Unknown kind {header.Kind}.");
    }

    private static bool Structured(PackFileHeader h) =>
        PackMagic.IsKnown(h.Magic) && h.Version == PackFileHeader.CurrentVersion && h.Reserved == 0
        && (h.Kind == PackFileHeader.KindChunkedZstd || (h.Kind == PackFileHeader.KindRaw && PackMagic.IsRecordStore(h.Magic)));

    private static UoPackAnalysis Opaque(string? reason) => new(UoPackLayoutKind.Opaque, [], reason);

    /// <summary>
    /// The distinct non-empty compressed payloads sorted by offset, or null when two distinct payloads (raw included)
    /// overlap. Records sharing a payload are one payload, compressed if any of them is, so table order does not matter.
    /// Raw payloads are left to the FastCDC gap pass: as units they lose cross-file dedup and make deltas larger.
    /// </summary>
    private static List<FormatUnit>? StoreUnits(StoreRecord[] records, out string? reason)
    {
        reason = null;
        var units = new List<FormatUnit>(records.Length);
        foreach (var r in records)
            if (r.StoredBytes > 0)
                units.Add(new FormatUnit((long)r.Offset, r.StoredBytes, Splittable: r.Codec == 0));
        // Atomic before splittable for the same range, so the first of a duplicate run is the one kept.
        units.Sort(static (a, b) => a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset)
            : a.Length != b.Length ? a.Length.CompareTo(b.Length)
            : a.Splittable.CompareTo(b.Splittable));

        var distinct = new List<FormatUnit>(units.Count);
        foreach (var u in units)
        {
            if (distinct.Count > 0)
            {
                var last = distinct[^1];
                if (last.Offset == u.Offset && last.Length == u.Length) continue;
                if (u.Offset < last.Offset + last.Length)
                {
                    reason = $"The payloads at {last.Offset} (+{last.Length}) and {u.Offset} (+{u.Length}) overlap.";
                    return null;
                }
            }
            distinct.Add(u);
        }
        distinct.RemoveAll(static u => u.Splittable);
        return distinct;
    }
}
