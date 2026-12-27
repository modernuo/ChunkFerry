using ChunkFerry.SDK.Internal;

namespace ChunkFerry.Tests.Install;

public sealed class DirectorySyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cf-dirsync-" + Guid.NewGuid().ToString("N"));

    public DirectorySyncTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Flush_ExistingDirectory_Succeeds()
    {
        File.WriteAllText(Path.Combine(_dir, "a.tmp"), "x");
        File.Move(Path.Combine(_dir, "a.tmp"), Path.Combine(_dir, "a"));

        Assert.True(DirectorySync.Flush(_dir));
        DirectorySync.FlushAll([_dir, _dir]);
    }

    [Fact]
    public void ParentsOf_ListsEveryFolderUpToTheRoot_DeepestFirst()
    {
        var parents = DirectorySync.ParentsOf(_dir, ["a/b/c/one.bin", "a/b/two.bin", "d/three.bin", "four.bin"]).ToList();

        Assert.Equal(["a/b/c", "a/b", "a", "d", ""], parents.Select(p => Path.GetRelativePath(_dir, p).Replace('\\', '/').TrimStart('.')));
    }

    [Fact]
    public void Flush_MissingDirectory_IsNoOpOnWindows_AndReportsFailureElsewhere()
    {
        var missing = Path.Combine(_dir, "missing");

        Assert.Equal(OperatingSystem.IsWindows(), DirectorySync.Flush(missing));
    }
}
