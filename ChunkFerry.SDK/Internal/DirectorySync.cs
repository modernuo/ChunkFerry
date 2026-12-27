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

    /// <summary>
    /// The folders whose entries change when <paramref name="files"/> (relative, with <c>/</c>) are added or removed: every
    /// parent up to and including <paramref name="root"/>, deepest first. A new folder is itself an entry in its parent.
    /// </summary>
    public static IEnumerable<string> ParentsOf(string root, IEnumerable<string> files)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
            for (var i = file.LastIndexOf('/'); i > 0; i = file.LastIndexOf('/', i - 1))
                if (!parents.Add(file[..i])) break;
        return parents.OrderByDescending(p => p.Count(c => c == '/')).Select(p => Path.Combine(root, p)).Append(root);
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
