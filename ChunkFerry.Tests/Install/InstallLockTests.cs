using ChunkFerry.SDK.Install;

namespace ChunkFerry.Tests.Install;

public class InstallLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-lock-" + Guid.NewGuid().ToString("N"));

    public InstallLockTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Acquire_MissingRoot_ThrowsDirectoryNotFound_CreatesNothing()
    {
        var missing = Path.Combine(_root, "missing");

        var ex = Assert.Throws<DirectoryNotFoundException>(() => InstallLock.Acquire(missing));

        Assert.Contains(missing, ex.Message);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void Acquire_CreatesStateDirectory()
    {
        using var l = InstallLock.Acquire(_root);
        Assert.True(Directory.Exists(InstallLayout.StateDir(_root)));
    }

    [Fact]
    public void Acquire_Twice_SecondThrowsInstallLocked()
    {
        using var first = InstallLock.Acquire(_root);
        Assert.Throws<InstallLockedException>(() => InstallLock.Acquire(_root));
    }

    [Fact]
    public void Acquire_AfterDispose_Succeeds()
    {
        InstallLock.Acquire(_root).Dispose();
        using var again = InstallLock.Acquire(_root);
    }

    [Fact]
    public void Acquire_NonContentionIOException_IsNotInstallLocked()
    {
        // .chunkferry exists as a file, so the state directory cannot be created.
        File.WriteAllText(InstallLayout.StateDir(_root), "i am a file");
        var ex = Assert.ThrowsAny<IOException>(() => InstallLock.Acquire(_root));
        Assert.IsNotType<InstallLockedException>(ex);
    }
}
