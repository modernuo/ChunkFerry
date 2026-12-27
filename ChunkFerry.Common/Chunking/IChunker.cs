namespace ChunkFerry.Common.Chunking;

/// <summary>
/// A content-defined chunking algorithm; builder and client must use the same algorithm and parameters.
/// </summary>
public interface IChunker
{
    /// <summary>
    /// Algorithm id (e.g. "fastcdc-v1"), recorded in the release manifest.
    /// </summary>
    string AlgorithmId { get; }

    /// <summary>
    /// Splits a stream into content-defined chunks.
    /// </summary>
    IEnumerable<ChunkBoundary> Chunk(Stream input, ChunkingOptions options);
}

/// <summary>
/// One chunk produced by a chunking algorithm.
/// </summary>
/// <param name="Offset">Byte offset from the start of the stream.</param>
/// <param name="Length">Length in bytes.</param>
/// <param name="Hash">SHA-256 of the chunk data (32 bytes).</param>
public readonly record struct ChunkBoundary(long Offset, int Length, byte[] Hash)
{
    /// <summary>
    /// Exclusive end offset.
    /// </summary>
    public long End => Offset + Length;
}

/// <summary>
/// Chunk size parameters for content-defined chunking.
/// </summary>
public sealed class ChunkingOptions
{
    /// <summary>
    /// 4 KiB min, 16 KiB average, 64 KiB max.
    /// </summary>
    public static ChunkingOptions Default { get; } = new();

    /// <summary>
    /// 16 KiB min, 64 KiB average, 256 KiB max, for large asset files.
    /// </summary>
    public static ChunkingOptions LargeFiles { get; } = new()
    {
        MinSize = 16 * 1024,
        AverageSize = 64 * 1024,
        MaxSize = 256 * 1024
    };

    /// <summary>
    /// Minimum chunk size in bytes (default 4096).
    /// </summary>
    public int MinSize { get; init; } = 4096;

    /// <summary>
    /// Target average chunk size in bytes (default 16384).
    /// </summary>
    public int AverageSize { get; init; } = 16384;

    /// <summary>
    /// Maximum chunk size in bytes; chunks are forced to split here (default 65536).
    /// </summary>
    public int MaxSize { get; init; } = 65536;

    /// <summary>
    /// Normalization level 0-3; higher gives more uniform sizes, 0 disables it (default 2).
    /// </summary>
    public int Normalization { get; init; } = 2;

    /// <summary>
    /// Throws if the options are out of range.
    /// </summary>
    public void Validate()
    {
        if (MinSize < 64)
            throw new ArgumentOutOfRangeException(nameof(MinSize), "MinSize must be at least 64 bytes");
        // Chunkers work in one buffer of 2 x MaxSize.
        if (MaxSize > Array.MaxLength / 2)
            throw new ArgumentOutOfRangeException(nameof(MaxSize), $"MaxSize must be at most {Array.MaxLength / 2} bytes");
        if (MinSize >= MaxSize)
            throw new ArgumentException("MinSize must be less than MaxSize");
        if (AverageSize < MinSize || AverageSize > MaxSize)
            throw new ArgumentException("AverageSize must be between MinSize and MaxSize");
        if (Normalization < 0 || Normalization > 3)
            throw new ArgumentOutOfRangeException(nameof(Normalization), "Normalization must be 0, 1, 2, or 3");
    }
}
