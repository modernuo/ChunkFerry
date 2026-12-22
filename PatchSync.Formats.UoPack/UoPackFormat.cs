using PatchSync.Common.Chunking;
using PatchSync.SDK.Formats;

namespace PatchSync.Formats.UoPack;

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
/// Format plugin <c>uopack-v1</c> for ModernUO client packs (pack-format.md, 1.x). Each Kind 3 zstd frame (atlas pages,
/// map regions) and each distinct compressed record-store payload (gumps, fonts, cliloc, multimap, string lists) is one
/// unit, so an unchanged frame or record is copied from the local file even when the tables and the payloads
/// around it moved; headers, tables, raw (codec 0) record payloads and trailing bytes are chunked content-defined.
/// </summary>
/// <remarks>
/// <para>
/// Reads only what pack-format.md documents (FileHeader, the Kind 3 frame table, the record-store tables). The tiling
/// is a wire format: it must never change under this id.
/// </para>
/// <para>
/// Everything else is opaque and chunked exactly like a plain file: Brotli content (Kind 1 and 2, record codec 1),
/// <c>version</c> above 1, a non-zero <c>reserved</c>, an unknown magic, a Kind 0 file that is not a record store, and
/// any table that breaks pack-format.md's bounds. <see cref="Detect"/> accepts only structured files (Kind 3, or Kind 0
/// with a record-store magic), so Brotli-era pages and regions are built as plain files; a Brotli-era record store is
/// Kind 0 with codec-1 records, so it is detected but tiles opaque, which is the same cut.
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
    /// The units of <paramref name="file"/> (readable and seekable; repositioned), or an opaque result with a reason.
    /// Never throws for data reasons.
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
        if (header.Version > PackFileHeader.MaxVersion) return Opaque($"Version {header.Version} is above {PackFileHeader.MaxVersion}.");
        if (header.Reserved != 0) return Opaque("The FileHeader's reserved field is not 0.");
        if (header.Kind is PackFileHeader.KindBrotli or PackFileHeader.KindChunkedBrotli)
            return Opaque($"Brotli file (kind {header.Kind}, pre-1.6 pack).");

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
        PackMagic.IsKnown(h.Magic) && h.Version <= PackFileHeader.MaxVersion && h.Reserved == 0
        && (h.Kind == PackFileHeader.KindChunkedZstd || (h.Kind == PackFileHeader.KindRaw && PackMagic.IsRecordStore(h.Magic)));

    private static UoPackAnalysis Opaque(string? reason) => new(UoPackLayoutKind.Opaque, [], reason);

    /// <summary>
    /// The distinct non-empty <b>compressed</b> payloads sorted by offset, or null when two distinct payloads (raw ones
    /// included) overlap. Records sharing a payload (same offset and length) are one payload, compressed if any of them is,
    /// so the result does not depend on table order. Raw (codec 0) payloads are not units: they are left to the tiler's
    /// FastCDC gap pass, which keeps the cross-file and in-release dedup that per-record edges would lose (T7 fix round 1:
    /// raw units made the plugin delta larger than plain on real packs).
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
