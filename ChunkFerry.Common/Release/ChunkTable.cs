using ChunkFerry.Common.Hashing;

namespace ChunkFerry.Common.Release;

/// <summary>One chunk: where its compressed frame lives and how to verify it.</summary>
public readonly record struct ChunkRecord(Hash256 Hash, int Bundle, long Offset, int CompressedLength, int Length, byte Transform);

/// <summary>In-memory form of <c>chunks.bin.zst</c>: chunk records plus a chunk-index list per file.</summary>
public sealed class ChunkTable
{
    private readonly int[] _refs;
    private readonly int[] _fileStarts; // length FileCount + 1

    internal ChunkTable(ChunkRecord[] chunks, int[] refs, int[] fileStarts)
    {
        Chunks = chunks;
        _refs = refs;
        _fileStarts = fileStarts;
    }

    public IReadOnlyList<ChunkRecord> Chunks { get; }

    /// <summary>The same file lists over other records (one per chunk), for example some fetched as patches.</summary>
    /// <exception cref="ArgumentException">The number of records differs.</exception>
    public ChunkTable WithRecords(ChunkRecord[] chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Length != Chunks.Count) throw new ArgumentException("One record per chunk is required.", nameof(chunks));
        return new ChunkTable(chunks, _refs, _fileStarts);
    }

    public int FileCount => _fileStarts.Length - 1;

    public ReadOnlySpan<int> GetFileChunks(int fileIndex)
    {
        if ((uint)fileIndex >= (uint)FileCount) throw new ArgumentOutOfRangeException(nameof(fileIndex));
        return _refs.AsSpan(_fileStarts[fileIndex], _fileStarts[fileIndex + 1] - _fileStarts[fileIndex]);
    }
}
