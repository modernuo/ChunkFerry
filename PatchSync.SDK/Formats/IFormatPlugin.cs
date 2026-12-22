using PatchSync.SDK.Release;

namespace PatchSync.SDK.Formats;

/// <summary>
/// A format plugin (P6): recognises files of one container format and cuts them into chunks on unit boundaries, usually
/// through <see cref="UnitTiler"/>. Each unit becomes a chunk of the release's chunk table, identified by the SHA-256 of
/// its stored bytes, so fetch, staging and commit are the plain engine's.
/// </summary>
/// <remarks>
/// <see cref="IChunkListProvider.GetChunks"/> receives a seekable stream at position 0 and must be deterministic: the
/// builder and every client must cut a file identically, so a format id's tiling is frozen and any change needs a new
/// id. It never throws for data reasons: a file the plugin cannot parse is chunked by <see cref="UnitTiler.Opaque"/>,
/// exactly as the default chunker would. Untrusted tables must be bounded by the file length before any allocation.
/// <para>
/// Implementations must be thread-safe and stateless: the release builder and the client's local index call
/// <see cref="Detect"/> and <see cref="IChunkListProvider.GetChunks"/> on one instance for many files in parallel.
/// </para>
/// <para>
/// Unit lists go through <see cref="UnitTiler.Tile"/>, whose short-piece cap makes a fragmented layout tile like a
/// plain file. Gaps and split units are cut by FastCDC, which fill-reads its buffer, so cut points depend only on the
/// bytes and not on how a stream returns partial reads.
/// </para>
/// <para>
/// On the client a plugin bug degrades, it never fails a patch: any exception from either method other than the
/// caller's cancellation (an <see cref="OperationCanceledException"/> while the index's token is cancelled), or a chunk
/// list that does not tile the file, makes the local file indexed as a plain file, uncached (warning
/// <c>format-plugin-failed</c>). This deliberately includes <see cref="OutOfMemoryException"/> and a plugin's own
/// <see cref="OperationCanceledException"/>. Only delta efficiency is lost. The release builder is stricter: only
/// data exceptions (<see cref="System.IO.InvalidDataException"/>, <see cref="System.IO.EndOfStreamException"/>,
/// <see cref="FormatException"/>, <see cref="OverflowException"/>) from <see cref="IChunkListProvider.GetChunks"/>
/// fall back to plain (<see cref="Release.ReleaseBuildWarningCodes.FormatFallback"/>); any other exception from it, and
/// any exception from <see cref="Detect"/>, fails the build.
/// </para>
/// </remarks>
public interface IFormatPlugin : IChunkListProvider
{
    /// <summary>
    /// True if this plugin handles the file. <paramref name="head"/> is the file's first
    /// <c>min(<see cref="FormatRegistry.HeadLength"/>, size)</c> bytes.
    /// </summary>
    bool Detect(string relativePath, ReadOnlySpan<byte> head);
}
