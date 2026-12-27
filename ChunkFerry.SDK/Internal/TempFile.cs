namespace ChunkFerry.SDK.Internal;

/// <summary>Creates the temporary files that are moved over the client's own files.</summary>
internal static class TempFile
{
    /// <summary>
    /// A new, empty file at <paramref name="path"/>. A leftover is deleted instead of overwritten: it may be a link to a file
    /// elsewhere, which overwriting would change.
    /// </summary>
    public static FileStream Create(string path, int bufferSize = 4096, bool async = false)
    {
        File.Delete(path);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, async);
    }
}
