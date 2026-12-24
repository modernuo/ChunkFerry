using System.Text.Json;

namespace ChunkFerry.CLI.Workspace;

/// <summary>Per-version lock against concurrent builds and publishes, taken by atomic exclusive file creation.</summary>
public sealed class BuildLock : IDisposable
{
    private const string LockFileName = ".build.lock";
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromHours(4);

    private readonly string _lockPath;
    private readonly FileStream _lockStream;
    private bool _disposed;

    public LockInfo Info { get; }

    private BuildLock(string lockPath, FileStream lockStream, LockInfo info)
    {
        _lockPath = lockPath;
        _lockStream = lockStream;
        Info = info;
    }

    /// <summary>Returns null if another process holds the lock; a lock older than <paramref name="timeout"/> is stale.</summary>
    public static BuildLock? TryAcquire(string versionPath, TimeSpan? timeout = null)
    {
        timeout ??= DefaultLockTimeout;
        var lockPath = Path.Combine(versionPath, LockFileName);

        Directory.CreateDirectory(versionPath);

        if (File.Exists(lockPath))
        {
            var existingLock = TryReadLockInfo(lockPath);
            if (existingLock != null)
            {
                if (DateTime.UtcNow - existingLock.LockedAt > timeout.Value)
                {
                    try
                    {
                        File.Delete(lockPath);
                    }
                    catch
                    {
                        // Another process may have taken it.
                        return null;
                    }
                }
                else
                {
                    return null;
                }
            }
        }

        try
        {
            var stream = new FileStream(lockPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                4096,
                FileOptions.DeleteOnClose);

            var info = new LockInfo
            {
                MachineName = Environment.MachineName,
                LockedAt = DateTime.UtcNow,
                ProcessId = Environment.ProcessId,
                UserName = Environment.UserName
            };

            var json = JsonSerializer.Serialize(info, BuildLockJsonContext.Default.LockInfo);
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            stream.Write(bytes);
            stream.Flush();

            return new BuildLock(lockPath, stream, info);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static LockInfo? GetLockHolder(string versionPath)
    {
        var lockPath = Path.Combine(versionPath, LockFileName);
        return TryReadLockInfo(lockPath);
    }

    /// <summary>
    /// A lock file whose info cannot be read counts as held: the holder keeps it open exclusively (Windows), or is still
    /// writing it, and <see cref="TryAcquire"/> refuses it too.
    /// </summary>
    public static bool IsLocked(string versionPath, TimeSpan? timeout = null)
    {
        timeout ??= DefaultLockTimeout;
        var lockPath = Path.Combine(versionPath, LockFileName);

        if (!File.Exists(lockPath))
            return false;

        var info = TryReadLockInfo(lockPath);
        if (info == null)
            return File.Exists(lockPath);

        return DateTime.UtcNow - info.LockedAt <= timeout.Value;
    }

    /// <summary>Recovery only.</summary>
    public static bool ForceRemove(string versionPath)
    {
        var lockPath = Path.Combine(versionPath, LockFileName);
        try
        {
            if (File.Exists(lockPath))
            {
                File.Delete(lockPath);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static LockInfo? TryReadLockInfo(string lockPath)
    {
        try
        {
            if (!File.Exists(lockPath))
                return null;

            var json = File.ReadAllText(lockPath);
            return JsonSerializer.Deserialize(json, BuildLockJsonContext.Default.LockInfo);
        }
        catch
        {
            // Lock file may be being written or is corrupted
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            _lockStream.Dispose();
        }
        catch
        {
            // Ignore disposal errors
        }

        // Fallback in case DeleteOnClose did not remove the file.
        try
        {
            if (File.Exists(_lockPath))
                File.Delete(_lockPath);
        }
        catch
        {
            // Best effort
        }
    }
}

/// <summary>The version folder is locked by another build or publish.</summary>
public sealed class VersionLockedException(string message) : WorkspaceException(message);

public sealed class LockInfo
{
    public required string MachineName { get; set; }

    public DateTime LockedAt { get; set; }

    public int ProcessId { get; set; }

    public string? UserName { get; set; }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(LockInfo))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(
    PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
internal partial class BuildLockJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
