namespace ChunkFerry.SDK.Install;

/// <summary>Thrown when another process or instance already holds the install lock.</summary>
public sealed class InstallLockedException : IOException
{
    public InstallLockedException(string installRoot, Exception? inner = null)
        : base($"Another ChunkFerry operation is already running on '{installRoot}'.", inner)
    {
    }
}

/// <summary>
/// Exclusive lock on an install (<c>.chunkferry/lock</c>, opened with <see cref="FileShare.None"/>).
/// A second acquirer fails immediately and touches nothing. The OS releases the lock if the holder dies.
/// Locking is advisory on Unix, is disabled by DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1, and is unreliable on
/// network filesystems. Only lock contention maps to <see cref="InstallLockedException"/>; other I/O errors propagate.
/// </summary>
internal sealed class InstallLock : IDisposable
{
    private readonly FileStream _stream;

    private InstallLock(FileStream stream) => _stream = stream;

    /// <summary>
    /// Takes the lock, creating <c>.chunkferry/</c> under <paramref name="installRoot"/> if needed. The install root
    /// itself must exist: it is never created here (only a patch creates a fresh install's root, explicitly).
    /// </summary>
    /// <exception cref="InstallLockedException">The lock is held elsewhere.</exception>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist.</exception>
    /// <exception cref="UnsafeInstallPathException"><c>.chunkferry</c>, or something in it, is a symlink or junction.</exception>
    public static InstallLock Acquire(string installRoot)
    {
        if (!Directory.Exists(installRoot))
            throw new DirectoryNotFoundException($"The install directory '{installRoot}' does not exist.");
        // The state directory is written to (staging, journal, state): it must not lead out of the root.
        if (InstallPathGuard.IsLink(InstallLayout.StateDir(installRoot)))
            throw new UnsafeInstallPathException(InstallLayout.StateDirectory, InstallLayout.StateDirectory);
        Directory.CreateDirectory(InstallLayout.StateDir(installRoot));
        if (InstallPathGuard.IsLink(InstallLayout.LockPath(installRoot)))
            throw new UnsafeInstallPathException(InstallLayout.StateDirectory + "/lock", InstallLayout.StateDirectory + "/lock");
        FileStream stream;
        try
        {
            stream = new FileStream(InstallLayout.LockPath(installRoot), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException ex) when (IsContention(ex))
        {
            throw new InstallLockedException(installRoot, ex);
        }

        try
        {
            InstallPathGuard.EnsureNoLinkInState(installRoot);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return new InstallLock(stream);
    }

    // Windows: ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33) in the low 16 bits of the HResult.
    // Unix: .NET takes an advisory flock(LOCK_NB) and reports EWOULDBLOCK as an IOException whose HResult is
    // the raw errno (EAGAIN/EWOULDBLOCK = 11 on Linux, 35 on macOS/BSD).
    internal static bool IsContention(IOException ex)
    {
        if (OperatingSystem.IsWindows())
            return (ex.HResult & 0xFFFF) is 32 or 33;
        return ex.HResult is 11 or 35;
    }

    public void Dispose() => _stream.Dispose();
}
