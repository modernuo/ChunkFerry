using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace ChunkFerry.Common.Release;

/// <summary>
/// One chunk of the new release as a patch: a zstd frame that decodes with the listed parts of the old release,
/// concatenated in this order, as its prefix.
/// </summary>
/// <param name="Chunk">Index in the new release's chunk table.</param>
/// <param name="Offset">Byte offset of the frame in the pack's data file.</param>
/// <param name="CompressedLength">Length of the frame.</param>
/// <param name="Base">The old data.</param>
public sealed record ChunkPatch(int Chunk, long Offset, int CompressedLength, IReadOnlyList<PatchBase> Base);

/// <summary>A part of an old chunk.</summary>
/// <param name="Chunk">Index in the old release's chunk table.</param>
/// <param name="Start">First byte within the chunk, a multiple of <see cref="UpdatePackFormat.BaseUnit"/>.</param>
/// <param name="Length">Bytes: a multiple of <see cref="UpdatePackFormat.BaseUnit"/>, or up to the end of the chunk.</param>
public readonly record struct PatchBase(int Chunk, int Start, int Length);

/// <summary>
/// An update pack's index file, <c>updates/{from}.cfu</c>: how to turn the snapshot of one old release into the new
/// one's, and which chunks of the new release have patches in <c>updates/{from}.cfb</c>.
/// </summary>
/// <remarks>
/// Little-endian. <c>"CFUP"</c>, version u16, zero u16, then u32 stored and raw sizes of the snapshot difference and of the
/// patch list, then the data file's size (u64). The snapshot difference is a zstd frame whose prefix is the old snapshot
/// (<see cref="ReleaseSnapshot"/>); the patch list is a plain zstd frame of varints: the patch count, then per patch the
/// step from the previous chunk index, the frame length, the number of base parts (1 to <see cref="MaxBaseParts"/>) and
/// for each its chunk (signed step from the previous part's), start and length, both in <see cref="BaseUnit"/>s (length 0 = up
/// to the end of the chunk). Frames lie back to back in the data file.
/// </remarks>
public static class UpdatePackFormat
{
    /// <summary>Largest index file accepted.</summary>
    public const long MaxFileSize = 256L * 1024 * 1024;

    /// <summary>Most parts of old chunks one patch may use.</summary>
    public const int MaxBaseParts = 1024;

    /// <summary>Granularity of a base part, in bytes.</summary>
    public const int BaseUnit = 1024;

    /// <summary>Most old bytes one patch may use, in total: it bounds the client's memory per patch.</summary>
    public const int MaxBaseBytes = 8 * 1024 * 1024;

    private const ushort FormatVersion = 1;
    private const int HeaderSize = 32;
    private const int MaxSnapshotWindowLog2 = 27;
    private static readonly byte[] Magic = "CFUP"u8.ToArray();

    /// <summary>
    /// Whether snapshots of these sizes can be stored as a difference; when false, <see cref="TryEncode"/> returns null.
    /// </summary>
    public static bool CanEncode(long oldSnapshotLength, long newSnapshotLength) =>
        SnapshotWindow(oldSnapshotLength, newSnapshotLength) is not null;

    /// <summary>The index file, or null when the snapshots are too large to be stored as a difference.</summary>
    /// <param name="patches">Ordered by chunk index, with frames back to back from offset 0.</param>
    /// <exception cref="ArgumentException">The patches are not in that order, or a base cannot be written: a part is outside
    /// its old chunk, does not start at a multiple of <see cref="BaseUnit"/>, or neither has a multiple of it as its length nor
    /// ends with the chunk; or the parts of a patch exceed <see cref="MaxBaseBytes"/>.</exception>
    /// <exception cref="InvalidReleaseException"><paramref name="oldSnapshot"/> is malformed.</exception>
    public static byte[]? TryEncode(byte[] oldSnapshot, ReadOnlySpan<byte> newSnapshot, IReadOnlyList<ChunkPatch> patches)
    {
        ArgumentNullException.ThrowIfNull(oldSnapshot);
        ArgumentNullException.ThrowIfNull(patches);
        if (SnapshotWindow(oldSnapshot.Length, newSnapshot.Length) is not { } window) return null;
        var oldChunks = ReleaseSnapshot.DecodeTable(oldSnapshot).Chunks;
        var difference = ZstdPrefix.Compress(newSnapshot, oldSnapshot, 19, window);

        var list = new MemoryStream();
        Varint.Write(list, (ulong)patches.Count);
        var previous = -1;
        long offset = 0;
        foreach (var p in patches)
        {
            if (p.Chunk <= previous || p.Offset != offset || p.CompressedLength < 1 || p.Base.Count is < 1 or > MaxBaseParts)
                throw new ArgumentException("Patches must be ordered, back to back and have a base.", nameof(patches));
            Varint.Write(list, (ulong)(p.Chunk - previous - 1));
            Varint.Write(list, (ulong)p.CompressedLength);
            Varint.Write(list, (ulong)p.Base.Count);
            long from = 0, bytes = 0;
            foreach (var b in p.Base)
            {
                if (b.Chunk < 0 || b.Chunk >= oldChunks.Count)
                    throw new ArgumentException($"A base part names chunk {b.Chunk}, which the old release does not have.", nameof(patches));
                var size = oldChunks[b.Chunk].Length;
                var end = (long)b.Start + b.Length;
                if (b.Start < 0 || b.Start % BaseUnit != 0 || b.Length < 1 || end > size || (b.Length % BaseUnit != 0 && end != size))
                    throw new ArgumentException(
                        $"A base part (chunk {b.Chunk}, start {b.Start}, length {b.Length}) must lie inside its chunk of {size} bytes, start at " +
                        $"a multiple of {BaseUnit}, and have a multiple of {BaseUnit} as its length or end with the chunk.", nameof(patches));
                bytes += b.Length;
                if (bytes > MaxBaseBytes)
                    throw new ArgumentException($"The base of the patch for chunk {p.Chunk} is over {MaxBaseBytes} bytes.", nameof(patches));
                Varint.Write(list, Varint.ZigZag(b.Chunk - from));
                Varint.Write(list, (ulong)(b.Start / BaseUnit));
                Varint.Write(list, b.Length % BaseUnit == 0 ? (ulong)(b.Length / BaseUnit) : 0);
                from = b.Chunk;
            }
            previous = p.Chunk;
            offset += p.CompressedLength;
        }
        var rawList = list.ToArray();
        var storedList = ReleaseMetadata.Compress(rawList);

        var file = new byte[HeaderSize + difference.Length + storedList.Length];
        Magic.CopyTo(file, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8), difference.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12), newSnapshot.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), storedList.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(20), rawList.Length);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(24), offset);
        difference.CopyTo(file, HeaderSize);
        storedList.CopyTo(file, HeaderSize + difference.Length);
        return file.Length > MaxFileSize ? null : file;
    }

    /// <summary>
    /// The new release's snapshot, rebuilt from <paramref name="oldSnapshot"/>. The caller must compare its SHA-256 with a
    /// trusted value before using it: a wrong old snapshot gives wrong bytes, not always an error.
    /// </summary>
    /// <exception cref="InvalidReleaseException">The file is malformed or does not fit the old snapshot.</exception>
    public static byte[] ApplySnapshot(ReadOnlySpan<byte> file, byte[] oldSnapshot)
    {
        ArgumentNullException.ThrowIfNull(oldSnapshot);
        var h = ReadHeader(file);
        if (SnapshotWindow(oldSnapshot.Length, h.SnapshotRaw) is not { } window)
            throw new InvalidReleaseException("The update pack's snapshot is too large.");
        var output = new byte[h.SnapshotRaw];
        ZstdPrefix.Decompress(file.Slice(HeaderSize, h.SnapshotStored), output, oldSnapshot, window);
        return output;
    }

    /// <summary>The patches, checked against both chunk tables, and the size of the data file.</summary>
    /// <exception cref="InvalidReleaseException">The list is malformed or does not fit the tables.</exception>
    public static (IReadOnlyList<ChunkPatch> Patches, long DataSize) ReadPatches(ReadOnlySpan<byte> file, ChunkTable oldTable, ChunkTable newTable)
    {
        ArgumentNullException.ThrowIfNull(oldTable);
        ArgumentNullException.ThrowIfNull(newTable);
        var h = ReadHeader(file);
        ReadOnlySpan<byte> list = ReleaseMetadata.Decompress(file.Slice(HeaderSize + h.SnapshotStored, h.ListStored), h.ListRaw, "The update pack's patch list");
        if (list.Length != h.ListRaw) throw new InvalidReleaseException("The update pack's patch list has the wrong size.");

        // A patch takes at least 6 bytes, and names a chunk of the new table once.
        var count = (int)Varint.Read(ref list, (ulong)Math.Min(newTable.Chunks.Count, list.Length / 6));
        var patches = new ChunkPatch[count];
        long chunk = -1, offset = 0;
        for (var i = 0; i < count; i++)
        {
            chunk += 1 + (long)Varint.Read(ref list, int.MaxValue);
            if (chunk >= newTable.Chunks.Count) throw Malformed("chunk");
            var length = (int)Varint.Read(ref list, (ulong)ChunkCodec.MaxCompressedLength(newTable.Chunks[(int)chunk].Length));
            var baseCount = (int)Varint.Read(ref list, MaxBaseParts);
            if (length == 0 || baseCount == 0) throw Malformed("empty patch");
            var bases = new PatchBase[baseCount];
            long from = 0, bytes = 0;
            for (var k = 0; k < baseCount; k++)
            {
                var b = from + Varint.UnZigZag(Varint.Read(ref list, uint.MaxValue));
                if (b < 0 || b >= oldTable.Chunks.Count) throw Malformed("base");
                var size = oldTable.Chunks[(int)b].Length;
                var start = (long)Varint.Read(ref list, int.MaxValue) * BaseUnit;
                var part = (long)Varint.Read(ref list, int.MaxValue) * BaseUnit;
                if (part == 0) part = size - start;
                if (part < 1 || start + part > size) throw Malformed("base part");
                bytes += part;
                bases[k] = new PatchBase((int)b, (int)start, (int)part);
                from = b;
            }
            if (bytes > MaxBaseBytes) throw Malformed("base size");
            patches[i] = new ChunkPatch((int)chunk, offset, length, bases);
            offset += length;
        }
        if (!list.IsEmpty || offset != h.DataSize) throw Malformed("size");
        return (patches, offset);
    }

    private static (int SnapshotStored, int SnapshotRaw, int ListStored, int ListRaw, long DataSize) ReadHeader(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderSize || file.Length > MaxFileSize || !file[..4].SequenceEqual(Magic)
            || BinaryPrimitives.ReadUInt16LittleEndian(file[4..]) != FormatVersion
            || BinaryPrimitives.ReadUInt16LittleEndian(file[6..]) != 0)
            throw Malformed("header");
        var snapshotStored = BinaryPrimitives.ReadInt32LittleEndian(file[8..]);
        var snapshotRaw = BinaryPrimitives.ReadInt32LittleEndian(file[12..]);
        var listStored = BinaryPrimitives.ReadInt32LittleEndian(file[16..]);
        var listRaw = BinaryPrimitives.ReadInt32LittleEndian(file[20..]);
        var dataSize = BinaryPrimitives.ReadInt64LittleEndian(file[24..]);
        if (snapshotStored < 0 || snapshotRaw < 0 || snapshotRaw > ReleaseSnapshot.MaxSize || listStored < 0
            || listRaw < 0 || listRaw > MaxFileSize || dataSize < 0 || (long)HeaderSize + snapshotStored + listStored != file.Length)
            throw Malformed("sizes");
        return (snapshotStored, snapshotRaw, listStored, listRaw, dataSize);
    }

    private static int? SnapshotWindow(long oldLength, long newLength)
    {
        var log = ZstdPrefix.WindowLog2(oldLength + newLength);
        return log > MaxSnapshotWindowLog2 ? null : log;
    }

    private static InvalidReleaseException Malformed(string where) => new($"The update pack is malformed ({where}).");
}

/// <summary>One-shot zstd frames that refer to a prefix both sides already have.</summary>
internal static class ZstdPrefix
{
    /// <summary>The smallest window that reaches back over <paramref name="total"/> bytes (prefix and content).</summary>
    public static int WindowLog2(long total) => Math.Max(10, 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)Math.Max(total, 1) - 1));

    public static byte[] Compress(ReadOnlySpan<byte> raw, byte[] prefix, int level, int windowLog2)
    {
        using var encoder = new ZstandardEncoder(level, windowLog2);
        encoder.SetPrefix(prefix);
        var buffer = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
        var status = encoder.Compress(raw, buffer, out var consumed, out var written, isFinalBlock: true);
        if (status != OperationStatus.Done || consumed != raw.Length)
            throw new InvalidOperationException("zstd compression failed.");
        return buffer.AsSpan(0, written).ToArray();
    }

    /// <summary>Decodes exactly one frame into all of <paramref name="destination"/>.</summary>
    /// <exception cref="InvalidReleaseException">The frame is invalid or gives another length.</exception>
    public static void Decompress(ReadOnlySpan<byte> frame, Span<byte> destination, ReadOnlyMemory<byte> prefix, int windowLog2)
    {
        try
        {
            using var decoder = new ZstandardDecoder(windowLog2);
            decoder.SetPrefix(prefix);
            var status = decoder.Decompress(frame, destination, out var consumed, out var written);
            if (status == OperationStatus.Done && consumed == frame.Length && written == destination.Length) return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new InvalidReleaseException($"A patch frame is invalid: {ex.Message}");
        }
        throw new InvalidReleaseException("A patch frame is invalid.");
    }
}
