using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Install;

namespace ChunkFerry.SDK.Commit;

/// <summary>
/// Files the commit must replace or delete are open in another process; thrown before the journal is written, so
/// nothing was changed and staging is kept.
/// </summary>
public sealed class InstallFilesInUseException : IOException
{
    public InstallFilesInUseException(IReadOnlyList<string> paths)
        : base($"{paths.Count} install file(s) are in use by another program: {string.Join(", ", paths)}.")
    {
        Paths = paths;
    }

    /// <summary>Manifest paths that could not be opened exclusively.</summary>
    public IReadOnlyList<string> Paths { get; }
}

internal static class FilesInUseProbe
{
    /// <summary>
    /// Opens each existing file exclusively so a held file fails here, before the journal, rather than half-way through
    /// the commit. Read-only files are opened for reading; links are skipped; other errors are left to the commit.
    /// </summary>
    /// <exception cref="InstallFilesInUseException">At least one file is open elsewhere.</exception>
    public static void EnsureNotInUse(string installRoot, IEnumerable<string> paths)
    {
        var inUse = new List<string>();
        foreach (var path in paths)
        {
            // Never open through a link: its target may be outside the install.
            if (InstallPathGuard.IsLinkOrUnderLink(installRoot, path)) continue;
            var full = ManifestPath.Resolve(installRoot, path);
            try
            {
                if (!File.Exists(full)) continue;
                var access = (File.GetAttributes(full) & FileAttributes.ReadOnly) != 0 ? FileAccess.Read : FileAccess.ReadWrite;
                using var handle = File.OpenHandle(full, FileMode.Open, access, FileShare.None);
            }
            catch (IOException ex) when (InstallLock.IsContention(ex))
            {
                inUse.Add(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                // Left for the commit to handle or report.
            }
        }
        if (inUse.Count > 0) throw new InstallFilesInUseException(inUse);
    }
}
