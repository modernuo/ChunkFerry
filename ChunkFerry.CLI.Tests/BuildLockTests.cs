using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// BuildLock: concurrent build prevention.
/// </summary>
public class BuildLockTests : IDisposable
{
    private readonly string _tempDir;

    public BuildLockTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_lock_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public void TryAcquire_SucceedsOnFirstAttempt()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");

        using var buildLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(buildLock);
        Assert.Equal(Environment.MachineName, buildLock.Info.MachineName);
        Assert.Equal(Environment.ProcessId, buildLock.Info.ProcessId);
    }

    [Fact]
    public void TryAcquire_CreatesVersionDirectory()
    {
        var versionPath = Path.Combine(_tempDir, "subdir", "1.0.0");

        using var buildLock = BuildLock.TryAcquire(versionPath);

        Assert.True(Directory.Exists(versionPath));
    }

    [Fact]
    public void TryAcquire_FailsWhenLockHeld()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");

        using var firstLock = BuildLock.TryAcquire(versionPath);
        var secondLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(firstLock);
        Assert.Null(secondLock);
    }

    [Fact]
    public void TryAcquire_SucceedsAfterLockReleased()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");

        var firstLock = BuildLock.TryAcquire(versionPath);
        Assert.NotNull(firstLock);
        firstLock.Dispose();

        using var secondLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(secondLock);
    }

    [Fact]
    public void IsLocked_ReturnsFalseWhenNoLock()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);

        var isLocked = BuildLock.IsLocked(versionPath);

        Assert.False(isLocked);
    }

    [Fact]
    public void IsLocked_TrueWhileAnotherHolderHasIt()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        using var held = BuildLock.TryAcquire(versionPath);
        Assert.NotNull(held);

        Assert.True(BuildLock.IsLocked(versionPath));
    }

    [Fact]
    public void GetLockHolder_ReturnsNullWhenNoLock()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);

        var holder = BuildLock.GetLockHolder(versionPath);

        Assert.Null(holder);
    }

    [Fact]
    public void ForceRemove_ReturnsFalseWhenNoLock()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);

        var removed = BuildLock.ForceRemove(versionPath);

        Assert.False(removed);
    }

    [Fact]
    public void TryAcquire_RecordsCorrectTimestamp()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        var beforeAcquire = DateTime.UtcNow.AddSeconds(-1);

        using var buildLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(buildLock);
        Assert.True(buildLock.Info.LockedAt >= beforeAcquire);
        Assert.True(buildLock.Info.LockedAt <= DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        var buildLock = BuildLock.TryAcquire(versionPath);
        Assert.NotNull(buildLock);

        buildLock.Dispose();
        buildLock.Dispose();
        buildLock.Dispose();
    }

    [Fact]
    public void TryAcquire_RemovesStaleLock()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);
        var lockPath = Path.Combine(versionPath, ".build.lock");

        var staleLockInfo = new
        {
            machineName = "old-machine",
            lockedAt = DateTime.UtcNow.AddHours(-5), // default timeout is 4 hours
            processId = 12345,
            userName = "old-user"
        };
        File.WriteAllText(lockPath, System.Text.Json.JsonSerializer.Serialize(staleLockInfo));

        using var buildLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(buildLock);
        Assert.Equal(Environment.MachineName, buildLock.Info.MachineName);
    }

    [Fact]
    public void TryAcquire_RespectsCustomTimeout()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);
        var lockPath = Path.Combine(versionPath, ".build.lock");

        var staleLockInfo = new
        {
            machineName = "other-machine",
            lockedAt = DateTime.UtcNow.AddHours(-2),
            processId = 12345,
            userName = "other-user"
        };
        File.WriteAllText(lockPath, System.Text.Json.JsonSerializer.Serialize(staleLockInfo));

        using var buildLock = BuildLock.TryAcquire(versionPath, timeout: TimeSpan.FromHours(1));

        Assert.NotNull(buildLock);
    }

    [Fact]
    public void IsLocked_RespectsTimeout()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");
        Directory.CreateDirectory(versionPath);
        var lockPath = Path.Combine(versionPath, ".build.lock");

        var lockInfo = new
        {
            machineName = "some-machine",
            lockedAt = DateTime.UtcNow.AddMinutes(-30),
            processId = 12345,
            userName = "some-user"
        };
        File.WriteAllText(lockPath, System.Text.Json.JsonSerializer.Serialize(lockInfo));

        var isLockedWith1HourTimeout = BuildLock.IsLocked(versionPath, timeout: TimeSpan.FromHours(1));
        var isLockedWith10MinTimeout = BuildLock.IsLocked(versionPath, timeout: TimeSpan.FromMinutes(10));

        Assert.True(isLockedWith1HourTimeout);  // 30 min < 1 hour = still valid
        Assert.False(isLockedWith10MinTimeout); // 30 min > 10 min = stale
    }

    [Fact]
    public void LockInfo_ContainsUserName()
    {
        var versionPath = Path.Combine(_tempDir, "1.0.0");

        using var buildLock = BuildLock.TryAcquire(versionPath);

        Assert.NotNull(buildLock);
        Assert.Equal(Environment.UserName, buildLock.Info.UserName);
    }
}
