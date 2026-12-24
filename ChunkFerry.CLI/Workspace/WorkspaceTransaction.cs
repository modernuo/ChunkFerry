namespace ChunkFerry.CLI.Workspace;

/// <summary>Multi-file update: each file is written to a temp file first, then moved into place on commit.</summary>
public sealed class WorkspaceTransaction : IDisposable
{
    private readonly List<StagedFile> _stagedFiles = new();
    private readonly List<string> _createdDirectories = new();
    private bool _committed;
    private bool _disposed;

    public int StagedCount => _stagedFiles.Count;

    /// <summary>The content is written to a temp file immediately.</summary>
    public void Stage(string targetPath, string content)
    {
        if (_committed)
            throw new InvalidOperationException("Transaction already committed");
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorkspaceTransaction));

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            _createdDirectories.Add(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(tempPath, content);

        _stagedFiles.Add(new StagedFile(targetPath, tempPath));
    }

    public async Task StageAsync(string targetPath, string content, CancellationToken ct = default)
    {
        if (_committed)
            throw new InvalidOperationException("Transaction already committed");
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorkspaceTransaction));

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            _createdDirectories.Add(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        await File.WriteAllTextAsync(tempPath, content, ct);

        _stagedFiles.Add(new StagedFile(targetPath, tempPath));
    }

    public void Stage(string targetPath, byte[] content)
    {
        if (_committed)
            throw new InvalidOperationException("Transaction already committed");
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorkspaceTransaction));

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            _createdDirectories.Add(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(tempPath, content);

        _stagedFiles.Add(new StagedFile(targetPath, tempPath));
    }

    /// <summary>No further staging is allowed after commit.</summary>
    public void Commit()
    {
        if (_committed)
            throw new InvalidOperationException("Transaction already committed");
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorkspaceTransaction));

        foreach (var staged in _stagedFiles)
        {
            if (!File.Exists(staged.TempPath))
                throw new WorkspaceException($"Staged file missing: {staged.TempPath}");
        }

        foreach (var staged in _stagedFiles)
        {
            File.Move(staged.TempPath, staged.TargetPath, overwrite: true);
        }

        _committed = true;
        _stagedFiles.Clear();
    }

    public void Rollback()
    {
        if (_committed)
            return; // Nothing to rollback

        foreach (var staged in _stagedFiles)
        {
            try
            {
                if (File.Exists(staged.TempPath))
                    File.Delete(staged.TempPath);
            }
            catch
            {
                // Best effort.
            }
        }

        // Remove the directories this transaction created, deepest first.
        for (int i = _createdDirectories.Count - 1; i >= 0; i--)
        {
            try
            {
                var dir = _createdDirectories[i];
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch
            {
                // Best effort.
            }
        }

        _stagedFiles.Clear();
        _createdDirectories.Clear();
    }

    /// <summary>Rolls back uncommitted changes.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (!_committed)
        {
            Rollback();
        }
    }

    private readonly record struct StagedFile(string TargetPath, string TempPath);
}
