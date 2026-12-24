using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ChunkFerry.Common.Release;

/// <summary>Per-chunk zstd codec: independent frames, bounded and hash-verified decode.</summary>
public static class ChunkCodec
{
    /// <summary>Largest zstd window accepted when decoding: 2^22 = 4 MiB, matching <see cref="ReleaseValidator.MaxChunkSize"/>.</summary>
    public const int MaxWindowLog2 = 22;

    /// <summary>Upper bound for a zstd frame holding <paramref name="length"/> bytes.</summary>
    public static int MaxCompressedLength(int length) => checked((int)ZstandardEncoder.GetMaxCompressedLength(length));

    public static byte[] Compress(ReadOnlySpan<byte> raw, int level)
    {
        var buffer = new byte[MaxCompressedLength(raw.Length)];
        if (!ZstandardEncoder.TryCompress(raw, buffer, out var written, level, 0))
            throw new InvalidOperationException("zstd compression failed.");
        return buffer.AsSpan(0, written).ToArray();
    }

    /// <summary>The <see cref="ChunkRecord.Transform"/> of a chunk fetched as a patch. Never stored in a chunk table.</summary>
    public const byte PatchTransform = 1;

    /// <summary>
    /// A chunk as a patch: a zstd frame that decodes with <paramref name="prefix"/> (old data the client has) in front.
    /// </summary>
    public static byte[] CompressPatch(ReadOnlySpan<byte> raw, byte[] prefix, int level)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return ZstdPrefix.Compress(raw, prefix, level, ZstdPrefix.WindowLog2((long)prefix.Length + raw.Length));
    }

    /// <summary>As <see cref="DecodeAndVerify"/>, for a frame made by <see cref="CompressPatch"/> with the same prefix.</summary>
    /// <exception cref="InvalidReleaseException">The frame is invalid or decodes to another length.</exception>
    /// <exception cref="ChunkIntegrityException">The result is not the chunk (for example, the prefix differs).</exception>
    public static void DecodePatchAndVerify(in ChunkRecord record, int chunkIndex, ReadOnlySpan<byte> frame, ReadOnlyMemory<byte> prefix, Span<byte> destination)
    {
        if (destination.Length != record.Length)
            throw new ArgumentException("Destination length must equal the chunk length.", nameof(destination));
        ZstdPrefix.Decompress(frame, destination, prefix, ZstdPrefix.WindowLog2((long)prefix.Length + record.Length));
        VerifyHash(record, chunkIndex, destination);
    }

    /// <summary>
    /// Decodes <paramref name="frame"/> into <paramref name="destination"/> (length must equal
    /// <paramref name="record"/>.Length) and verifies its SHA-256. Frames that decode to more or fewer
    /// bytes, carry trailing data, or fail the hash are rejected. On any exception
    /// <paramref name="destination"/> may hold partial, unverified bytes and must be discarded.
    /// </summary>
    public static void DecodeAndVerify(in ChunkRecord record, int chunkIndex, ReadOnlySpan<byte> frame, Span<byte> destination)
    {
        if (destination.Length != record.Length)
            throw new ArgumentException("Destination length must equal the chunk length.", nameof(destination));
        if (record.Transform != 0)
            throw new NotSupportedException($"Chunk {chunkIndex} uses unsupported transform {record.Transform}.");

        using var decoder = new ZstandardDecoder(MaxWindowLog2);
        OperationStatus status;
        int consumed, written;
        try
        {
            status = decoder.Decompress(frame, destination, out consumed, out written);
        }
        catch (IOException ex)
        {
            // Raised by the native decoder, e.g. when the frame's window exceeds MaxWindowLog2.
            throw new InvalidDataException($"Chunk {chunkIndex} frame is invalid: {ex.Message}", ex);
        }
        switch (status)
        {
            case OperationStatus.Done:
                break;
            case OperationStatus.DestinationTooSmall:
                throw new InvalidDataException($"Chunk {chunkIndex} frame decodes to more than {record.Length} bytes.");
            case OperationStatus.NeedMoreData:
                throw new InvalidDataException($"Chunk {chunkIndex} frame is truncated.");
            default:
                throw new InvalidDataException($"Chunk {chunkIndex} frame is invalid.");
        }
        if (consumed != frame.Length)
            throw new InvalidDataException($"Chunk {chunkIndex} frame has {frame.Length - consumed} trailing bytes.");
        if (written != destination.Length)
            throw new InvalidDataException($"Chunk {chunkIndex} frame decodes to {written} bytes, expected {record.Length}.");

        VerifyHash(record, chunkIndex, destination);
    }

    private static void VerifyHash(in ChunkRecord record, int chunkIndex, ReadOnlySpan<byte> destination)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(destination, hash);
        if (!hash.SequenceEqual(record.Hash.ToByteArray()))
            throw new ChunkIntegrityException(chunkIndex, $"Chunk {chunkIndex} hash mismatch.");
    }
}
