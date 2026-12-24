using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// WorkspaceTransaction: atomic multi-file updates.
/// </summary>
public class WorkspaceTransactionTests : IDisposable
{
    private readonly string _tempDir;

    public WorkspaceTransactionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_tx_test_{Guid.NewGuid():N}");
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
    public void Stage_IncrementsStagedCount()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "test.txt");

        tx.Stage(path, "content");

        Assert.Equal(1, tx.StagedCount);
    }

    [Fact]
    public void Stage_CreatesTemporaryFile()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "test.txt");

        tx.Stage(path, "content");

        Assert.False(File.Exists(path));
        var tempFiles = Directory.GetFiles(_tempDir, "*.tmp.*");
        Assert.Single(tempFiles);
    }

    [Fact]
    public void Commit_MovesFilesToFinalLocations()
    {
        using var tx = new WorkspaceTransaction();
        var path1 = Path.Combine(_tempDir, "file1.txt");
        var path2 = Path.Combine(_tempDir, "file2.txt");

        tx.Stage(path1, "content1");
        tx.Stage(path2, "content2");

        tx.Commit();

        Assert.True(File.Exists(path1));
        Assert.True(File.Exists(path2));
        Assert.Equal("content1", File.ReadAllText(path1));
        Assert.Equal("content2", File.ReadAllText(path2));

        var tempFiles = Directory.GetFiles(_tempDir, "*.tmp.*");
        Assert.Empty(tempFiles);
    }

    [Fact]
    public void Commit_OverwritesExistingFiles()
    {
        var path = Path.Combine(_tempDir, "existing.txt");
        File.WriteAllText(path, "old content");

        using var tx = new WorkspaceTransaction();
        tx.Stage(path, "new content");

        tx.Commit();

        Assert.Equal("new content", File.ReadAllText(path));
    }

    [Fact]
    public void Rollback_DeletesTemporaryFiles()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "test.txt");
        tx.Stage(path, "content");

        tx.Rollback();

        Assert.False(File.Exists(path));
        var tempFiles = Directory.GetFiles(_tempDir, "*.tmp.*");
        Assert.Empty(tempFiles);
        Assert.Equal(0, tx.StagedCount);
    }

    [Fact]
    public void Dispose_RollsBackUncommittedChanges()
    {
        var path = Path.Combine(_tempDir, "test.txt");

        using (var tx = new WorkspaceTransaction())
        {
            tx.Stage(path, "content");
        } // Dispose without commit

        Assert.False(File.Exists(path));
        var tempFiles = Directory.GetFiles(_tempDir, "*.tmp.*");
        Assert.Empty(tempFiles);
    }

    [Fact]
    public void Stage_CreatesNestedDirectories()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "sub1", "sub2", "test.txt");

        tx.Stage(path, "content");
        tx.Commit();

        Assert.True(File.Exists(path));
        Assert.True(Directory.Exists(Path.Combine(_tempDir, "sub1", "sub2")));
    }

    [Fact]
    public void Rollback_RemovesEmptyCreatedDirectories()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "newdir", "test.txt");

        tx.Stage(path, "content");

        tx.Rollback();

        Assert.False(Directory.Exists(Path.Combine(_tempDir, "newdir")));
    }

    [Fact]
    public void Stage_WithBytes_WritesToTempFile()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "binary.bin");
        var bytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };

        tx.Stage(path, bytes);
        tx.Commit();

        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task StageAsync_WritesTempFile()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "async.txt");

        await tx.StageAsync(path, "async content", TestContext.Current.CancellationToken);
        tx.Commit();

        Assert.Equal("async content", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Commit_ThrowsAfterAlreadyCommitted()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "test.txt");
        tx.Stage(path, "content");
        tx.Commit();

        Assert.Throws<InvalidOperationException>(() => tx.Commit());
    }

    [Fact]
    public void Stage_ThrowsAfterCommitted()
    {
        using var tx = new WorkspaceTransaction();
        var path1 = Path.Combine(_tempDir, "test1.txt");
        var path2 = Path.Combine(_tempDir, "test2.txt");
        tx.Stage(path1, "content");
        tx.Commit();

        Assert.Throws<InvalidOperationException>(() => tx.Stage(path2, "content"));
    }

    [Fact]
    public void Stage_ThrowsAfterDisposed()
    {
        var tx = new WorkspaceTransaction();
        tx.Dispose();
        var path = Path.Combine(_tempDir, "test.txt");

        Assert.Throws<ObjectDisposedException>(() => tx.Stage(path, "content"));
    }

    [Fact]
    public void Commit_ThrowsAfterDisposed()
    {
        var tx = new WorkspaceTransaction();
        tx.Dispose();

        Assert.Throws<ObjectDisposedException>(() => tx.Commit());
    }

    [Fact]
    public void Commit_ClearsStagedCount()
    {
        using var tx = new WorkspaceTransaction();
        tx.Stage(Path.Combine(_tempDir, "test.txt"), "content");
        Assert.Equal(1, tx.StagedCount);

        tx.Commit();

        Assert.Equal(0, tx.StagedCount);
    }

    [Fact]
    public void Rollback_AfterCommit_DoesNothing()
    {
        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(_tempDir, "test.txt");
        tx.Stage(path, "content");
        tx.Commit();

        // Must not throw or delete the committed file.
        tx.Rollback();

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var tx = new WorkspaceTransaction();
        tx.Stage(Path.Combine(_tempDir, "test.txt"), "content");

        tx.Dispose();
        tx.Dispose();
        tx.Dispose();
    }

    [Fact]
    public void MultipleFiles_CommittedAtomically()
    {
        using var tx = new WorkspaceTransaction();
        var files = new Dictionary<string, string>
        {
            [Path.Combine(_tempDir, "config.json")] = "{\"key\": \"value\"}",
            [Path.Combine(_tempDir, "data", "file1.txt")] = "File 1 content",
            [Path.Combine(_tempDir, "data", "file2.txt")] = "File 2 content",
            [Path.Combine(_tempDir, "deep", "nested", "path", "file.txt")] = "Deep content"
        };

        foreach (var (path, content) in files)
        {
            tx.Stage(path, content);
        }

        Assert.Equal(4, tx.StagedCount);

        tx.Commit();

        foreach (var (path, expectedContent) in files)
        {
            Assert.True(File.Exists(path), $"File should exist: {path}");
            Assert.Equal(expectedContent, File.ReadAllText(path));
        }
    }

    [Fact]
    public void Rollback_DoesNotDeleteNonCreatedDirectories()
    {
        var existingDir = Path.Combine(_tempDir, "existing");
        Directory.CreateDirectory(existingDir);

        using var tx = new WorkspaceTransaction();
        var path = Path.Combine(existingDir, "test.txt");
        tx.Stage(path, "content");

        tx.Rollback();

        Assert.True(Directory.Exists(existingDir));
    }
}
