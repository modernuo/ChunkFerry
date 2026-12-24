using System.Diagnostics;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>
/// Creates links for containment tests. Symlinks may need a privilege on Windows (Developer Mode or admin), so a
/// directory link falls back to a junction (no privilege needed); callers skip when nothing can be created.
/// </summary>
internal static class TestLinks
{
    /// <summary>A directory symlink, else (Windows) a junction. False when neither can be created.</summary>
    public static bool TryDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TryJunction(link, target);
        }
    }

    public static bool TryFileSymlink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode == 0 && Directory.Exists(link);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Removes a link entry (never its target's contents).</summary>
    public static void RemoveLink(string link)
    {
        try
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            else if (File.Exists(link) || new FileInfo(link).LinkTarget is not null) File.Delete(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
