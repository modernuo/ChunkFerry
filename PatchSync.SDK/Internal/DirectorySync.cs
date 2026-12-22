using System.Runtime.InteropServices;

namespace PatchSync.SDK.Internal;

/// <summary>
/// Makes renames, creates and deletes in a directory durable. On POSIX a rename is only persisted once its directory
/// is fsynced, so a power loss could otherwise undo a journal write or a commit move whose data was already flushed.
/// Windows (NTFS journals metadata) has no equivalent and needs none: there this is a no-op.
/// </summary>
/// <remarks>
/// Best-effort by design: the operation being made durable has already succeeded, and some filesystems (network,
/// FUSE) reject fsync on a directory. Failing the patch there would make patching impossible for no gain; the cost
/// is only that a power loss on such a filesystem may roll back the last renames, which replay or a re-scan repairs.
/// </remarks>
internal static partial class DirectorySync
{
    // O_RDONLY is 0 on every POSIX platform; O_DIRECTORY and O_CLOEXEC differ by OS and architecture, so are not used.
    private const int ORdOnly = 0;

    /// <summary>Fsyncs <paramref name="directory"/>. Returns false if it could not (always true on Windows).</summary>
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

    /// <summary>Fsyncs each distinct directory once.</summary>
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
