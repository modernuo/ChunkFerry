using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Release;
using Microsoft.Win32.SafeHandles;

namespace ChunkFerry.SDK.Fetch;

/// <summary>
/// Reads the old data a chunk patch needs from the installed files, which stay in place until the commit. Nothing is
/// verified here: wrong bytes make the decoded chunk fail its SHA-256, and it is then fetched whole.
/// </summary>
internal sealed class PatchBaseReader(LocalChunkIndex index, PatchedFetch patched)
{
    /// <exception cref="InvalidDataException">A file is gone, shorter or cannot be read: not worth a retry, unlike a network error.</exception>
    public byte[] Read(int chunkIndex)
    {
        try
        {
            return ReadCore(chunkIndex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"The installed data for a patch cannot be read: {ex.Message}", ex);
        }
    }

    private byte[] ReadCore(int chunkIndex)
    {
        var places = patched.Bases[chunkIndex];
        var data = new byte[places.Sum(p => p.Length)];
        SafeFileHandle? handle = null;
        var open = -1;
        try
        {
            var at = 0;
            foreach (var place in places)
            {
                if (place.FileId != open)
                {
                    handle?.Dispose();
                    handle = File.OpenHandle(index.Files[place.FileId].FullPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                    open = place.FileId;
                }
                for (var done = 0; done < place.Length;)
                {
                    var n = RandomAccess.Read(handle!, data.AsSpan(at + done, place.Length - done), place.Offset + done);
                    if (n == 0) throw new EndOfStreamException("An installed file is shorter than when it was indexed.");
                    done += n;
                }
                at += place.Length;
            }
        }
        finally
        {
            handle?.Dispose();
        }
        return data;
    }
}
