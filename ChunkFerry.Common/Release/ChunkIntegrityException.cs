namespace ChunkFerry.Common.Release;

/// <summary>
/// A chunk's frame failed verification (hash, length or transform). Derives from <see cref="IOException"/>
/// because <see cref="InvalidDataException"/> is sealed in this runtime.
/// </summary>
public sealed class ChunkIntegrityException(int chunkIndex, string message) : IOException(message)
{
    public int ChunkIndex { get; } = chunkIndex;
}
