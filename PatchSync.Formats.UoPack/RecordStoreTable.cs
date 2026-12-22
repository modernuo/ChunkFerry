using System.Buffers;
using System.Buffers.Binary;

namespace PatchSync.Formats.UoPack;

/// <summary>A record-store record (pack-format.md, "Record stores"); the type-specific meta fields are not kept.</summary>
/// <param name="Offset">Payload offset from the start of the file.</param>
/// <param name="StoredBytes">Payload length in the file.</param>
/// <param name="RawBytes">Decoded length.</param>
/// <param name="Codec">0 raw, 1 Brotli (retired), 2 zstd.</param>
internal readonly record struct StoreRecord(ulong Offset, uint StoredBytes, uint RawBytes, ushort Codec);

/// <summary>
/// The tables of a record store (pack-format.md, "Record stores"): the <c>FileHeader</c>, a 16-byte
/// <c>StoreHeader</c> at 16 (<c>slotCount, recordCount, flags, reserved</c>), <c>slotCount</c> 8-byte slots from 32,
/// <c>recordCount</c> 24-byte records after them, then the payloads from <see cref="PayloadStart"/>.
/// </summary>
/// <param name="SlotCount">Number of slots (ids).</param>
/// <param name="RecordCount">Number of records.</param>
/// <param name="PayloadStart"><c>32 + 8 × SlotCount + 24 × RecordCount</c>: the end of the tables.</param>
/// <param name="Records">The records in table order.</param>
internal sealed record RecordStoreTable(uint SlotCount, uint RecordCount, long PayloadStart, StoreRecord[] Records)
{
    /// <summary>Offset of the <c>StoreHeader</c>.</summary>
    public const int StoreHeaderOffset = PackFileHeader.Size;

    /// <summary>Offset of slot 0.</summary>
    public const int SlotsOffset = 32;

    /// <summary>Size of one slot.</summary>
    public const int SlotSize = 8;

    /// <summary>Size of one record.</summary>
    public const int RecordSize = 24;

    /// <summary>Largest <see cref="SlotCount"/> (2^24).</summary>
    public const uint MaxSlots = 1u << 24;

    /// <summary>The reason given for a codec-1 record.</summary>
    public const string BrotliRecordReason = "Brotli record (pre-1.6 pack)";

    private const int RecordsPerRead = 2048;

    /// <summary>
    /// Reads the store tables of <paramref name="file"/> (readable and seekable; repositioned). The file header and the
    /// slots are not checked: only the records locate payloads. Returns false with a reason when a count, extent or
    /// codec breaks pack-format.md's rules (<see cref="BrotliRecordReason"/> for a codec-1 record); never throws for data
    /// reasons.
    /// </summary>
    /// <remarks>
    /// The counts are bounded and the tables must fit in the file before anything is allocated, so memory is at most
    /// the record table's own length and the work one pass over it.
    /// </remarks>
    public static bool TryRead(Stream file, out RecordStoreTable? table, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanRead || !file.CanSeek)
            throw new ArgumentException("The file stream must be readable and seekable.", nameof(file));
        table = null;
        try
        {
            reason = Read(file, out table);
        }
        catch (EndOfStreamException)
        {
            // The file shrank while being read.
            reason = "The file ended inside the store tables.";
        }
        if (reason is not null) table = null;
        return reason is null;
    }

    private static string? Read(Stream file, out RecordStoreTable? table)
    {
        table = null;
        var length = file.Length;
        if (length < SlotsOffset)
            return $"The file ({length} bytes) is shorter than the {SlotsOffset}-byte store header.";

        Span<byte> header = stackalloc byte[8];
        file.Position = StoreHeaderOffset;
        file.ReadExactly(header);
        var slotCount = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var recordCount = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);

        if (slotCount > MaxSlots) return $"slotCount {slotCount} is above 2^24.";
        if (recordCount > slotCount) return $"recordCount {recordCount} is above slotCount {slotCount}.";
        // Both counts are at most 2^24: no overflow.
        var recordsStart = SlotsOffset + (long)SlotSize * slotCount;
        var payloadStart = recordsStart + (long)RecordSize * recordCount;
        if (payloadStart > length)
            return $"The store tables end at {payloadStart}, past the file ({length} bytes).";

        var count = (int)recordCount;
        var records = new StoreRecord[count];
        var buffer = ArrayPool<byte>.Shared.Rent(RecordsPerRead * RecordSize);
        try
        {
            file.Position = recordsStart;
            for (var done = 0; done < count;)
            {
                var n = Math.Min(RecordsPerRead, count - done);
                var span = buffer.AsSpan(0, n * RecordSize);
                file.ReadExactly(span);
                for (var i = 0; i < n; i++)
                {
                    var r = span.Slice(i * RecordSize, RecordSize);
                    var record = new StoreRecord(
                        BinaryPrimitives.ReadUInt64LittleEndian(r),
                        BinaryPrimitives.ReadUInt32LittleEndian(r[8..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(r[12..]),
                        BinaryPrimitives.ReadUInt16LittleEndian(r[16..]));
                    var error = Check(record, payloadStart, length);
                    if (error is not null) return error == BrotliRecordReason ? error : $"Record {done + i}: {error}";
                    records[done + i] = record;
                }
                done += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        table = new RecordStoreTable(slotCount, recordCount, payloadStart, records);
        return null;
    }

    private static string? Check(StoreRecord r, long payloadStart, long length)
    {
        // payloadStart and length are non-negative longs, so the comparisons in ulong are exact.
        if (r.Offset < (ulong)payloadStart) return $"offset {r.Offset} is inside the tables (payloads start at {payloadStart}).";
        if (r.Offset > (ulong)length) return $"offset {r.Offset} is past the file ({length} bytes).";
        if (r.StoredBytes > (ulong)length - r.Offset)
            return $"its {r.StoredBytes} bytes at {r.Offset} end past the file ({length} bytes).";
        switch (r.Codec)
        {
            case 0:
                if (r.StoredBytes != r.RawBytes) return $"codec 0 with storedBytes {r.StoredBytes} != rawBytes {r.RawBytes}.";
                return null;
            case 1:
                return BrotliRecordReason;
            case 2:
                return null;
            default:
                return $"unknown codec {r.Codec}.";
        }
    }
}
