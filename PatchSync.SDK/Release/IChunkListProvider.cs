using PatchSync.Common.Chunking;

namespace PatchSync.SDK.Release;

/// <summary>
/// Supplies the chunk list for files of one container format (P6 extension point). Chunks must tile the
/// file exactly (contiguous from offset 0, summing to the whole file length); the builder checks this.
/// The stream passed to <see cref="GetChunks"/> is a seekable, readable file stream positioned at 0, so
/// providers may seek (for example to a trailing index). The builder hashes the file in a separate pass.
/// </summary>
public interface IChunkListProvider
{
    string FormatId { get; }

    IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options);
}
