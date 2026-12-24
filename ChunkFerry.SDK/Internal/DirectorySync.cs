using System.Runtime.InteropServices;

namespace ChunkFerry.SDK.Internal;

/// <summary>
/// Fsyncs directories so renames, creates and deletes survive power loss on POSIX; a no-op on Windows, where NTFS
/// journals metadata.
/// </summary>
/// <remarks>
/// Best-effort: some filesystems (network, FUSE) reject directory fsync, and a lost rename there is repaired by replay
/// or a re-scan.
/// </remarks>
internal static partial class DirectorySync
{
    // O_RDONLY is 0 on every POSIX platform; O_DIRECTORY and O_CLOEXEC differ by OS and architecture, so are not used.
    private const int ORdOnly = 0;

    /// <summary>Returns false if the fsync failed (always true on Windows).</summary>
    public static bool Flush(string directory)
    {
        if (OperatingSystem.IsWindows()) return true;
        ArgumentException.ThrowIfNullOrEmpty(directory);
        try
        {
            var fd = Open(directory, ORdOnly);
            if (fd < 0) return false;
            var ok = FSync(fd) == 0;
            _ = Close(fd);
            return ok;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static void FlushAll(IEnumerable<string> directories)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var directory in directories.Distinct(StringComparer.Ordinal))
            Flush(directory);
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
