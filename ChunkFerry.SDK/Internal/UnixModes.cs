using System.Runtime.Versioning;

namespace ChunkFerry.SDK.Internal;

/// <summary>Unix file permissions of installed files.</summary>
[UnsupportedOSPlatform("windows")]
internal static class UnixModes
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;
    private const UnixFileMode Read = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>
    /// The permissions a replacement gets: those of <paramref name="replaced"/> without setuid, setgid and sticky (the
    /// content changes), and always owner read and write.
    /// </summary>
    public static UnixFileMode ForReplacement(UnixFileMode replaced) =>
        (replaced & Permissions) | UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Adds execute for everyone who may read, as <c>chmod +x</c> on a new file under the user's umask gives.</summary>
    public static UnixFileMode WithExecute(UnixFileMode mode) => mode | (UnixFileMode)((int)(mode & Read) >> 2);

    /// <summary>Sets the mode when it differs.</summary>
    public static void Set(string path, UnixFileMode mode)
    {
        if (File.GetUnixFileMode(path) != mode) File.SetUnixFileMode(path, mode);
    }
}
