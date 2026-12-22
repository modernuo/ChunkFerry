using System.Text.Json;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;

namespace PatchSync.CLI.Build;

/// <summary>
/// Result of a file operation.
/// </summary>
public sealed class FileOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Path { get; init; }
    public UpdateStrategy? PreviousStrategy { get; init; }
    public UpdateStrategy? NewStrategy { get; init; }
}

/// <summary>
/// Batch operation result for multiple files.
/// </summary>
public sealed class BatchOperationResult
{
    public int SuccessCount { get; init; }
    public int FailedCount { get; init; }
    public List<FileOperationResult> Results { get; init; } = [];
}

/// <summary>
/// File information with strategy and override status.
/// </summary>
public sealed class VersionFileInfo
{
    public required string Path { get; init; }
    public required long Size { get; init; }
    public required string Hash { get; init; }
    public required UpdateStrategy Strategy { get; init; }
    public bool IsOverride { get; init; }
    public string? OverrideReason { get; init; }
    public DateTime? OverrideSetAt { get; init; }
    public string? BaseHash { get; init; }
}

/// <summary>
/// Service for inspecting and editing a built (hosting format v2) version.
/// Strategy edits rewrite only <see cref="ReleaseFile.Strategy"/> / <see cref="ReleaseFile.IsStrategyOverride"/>
/// in manifest.json: chunks do not depend on the strategy, so chunks.bin and the bundles stay valid.
/// Adding or removing files changes the chunk table and therefore requires a rebuild.
/// </summary>
public sealed class FileOperationsService
{
    private const string RebuildMessage = "Changing the file set requires `patchsync build`";

    private readonly WorkspaceManager _workspace;
    private readonly IProgress<string>? _progress;

    public FileOperationsService(WorkspaceManager workspace, IProgress<string>? progress = null)
    {
        _workspace = workspace;
        _progress = progress;
    }

    /// <summary>
    /// Lists all files in a version with their current strategies.
    /// </summary>
    public async Task<List<VersionFileInfo>> ListFilesAsync(
        string channel,
        string version,
        CancellationToken cancellationToken = default)
    {
        var manifestPath = _workspace.GetManifestPath(channel, version);
        if (!File.Exists(manifestPath))
            throw new WorkspaceException($"Manifest not found for {channel}/{version}");

        var manifest = await LoadManifestAsync(manifestPath, cancellationToken)
            ?? throw new WorkspaceException("Failed to load manifest");

        var metadata = await LoadMetadataAsync(channel, version, cancellationToken);
        var overrides = metadata?.FileOverrides ?? new Dictionary<string, FileOverride>();

        var files = new List<VersionFileInfo>();
        foreach (var file in manifest.Files)
        {
            var normalizedPath = NormalizePath(file.Path);
            overrides.TryGetValue(normalizedPath, out var fileOverride);

            files.Add(new VersionFileInfo
            {
                Path = file.Path,
                Size = file.Size,
                Hash = file.Sha256,
                Strategy = fileOverride?.Strategy ?? file.Strategy,
                IsOverride = file.IsStrategyOverride || fileOverride != null,
                OverrideReason = fileOverride?.Reason,
                OverrideSetAt = fileOverride?.SetAt,
                BaseHash = file.BaseHash
            });
        }

        return files;
    }

    /// <summary>
    /// Sets the update strategy for a specific file.
    /// </summary>
    public async Task<FileOperationResult> SetStrategyAsync(
        string channel,
        string version,
        string filePath,
        UpdateStrategy newStrategy,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var results = await SetStrategiesAsync(channel, version, [filePath], newStrategy, reason, cancellationToken);
        return results[0];
    }

    /// <summary>
    /// Sets the update strategy for every file matching a <see cref="GlobPattern"/> (case-insensitive; '*' stays inside
    /// one segment, a '**' segment spans segments, a pattern without '/' matches at any depth). An invalid pattern
    /// changes nothing and returns one failed result naming the reason.
    /// </summary>
    public async Task<BatchOperationResult> SetStrategyBatchAsync(
        string channel,
        string version,
        string pattern,
        UpdateStrategy newStrategy,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (!GlobPattern.TryParse(pattern, out var glob, out var error))
        {
            return new BatchOperationResult
            {
                FailedCount = 1,
                Results = [new FileOperationResult { Success = false, Path = pattern, Message = $"Invalid pattern: {error}" }]
            };
        }

        var files = await ListFilesAsync(channel, version, cancellationToken);
        var matching = files.Where(f => glob!.IsMatch(f.Path)).Select(f => f.Path).ToList();

        var results = matching.Count == 0
            ? []
            : await SetStrategiesAsync(channel, version, matching, newStrategy, reason, cancellationToken);

        return new BatchOperationResult
        {
            SuccessCount = results.Count(r => r.Success),
            FailedCount = results.Count(r => !r.Success),
            Results = results
        };
    }

    // One manifest read and one atomic write for the whole set.
    private async Task<List<FileOperationResult>> SetStrategiesAsync(
        string channel,
        string version,
        IReadOnlyList<string> filePaths,
        UpdateStrategy newStrategy,
        string? reason,
        CancellationToken cancellationToken)
    {
        FileOperationResult Fail(string path, string message) =>
            new() { Success = false, Message = message, Path = path };

        // Delete entries must have no chunks (ReleaseValidator), so a built file cannot become one here.
        if (newStrategy == UpdateStrategy.Delete)
            return filePaths.Select(p => Fail(p, "Delete tombstones are produced by `patchsync build`, not set per file")).ToList();

        var manifestPath = _workspace.GetManifestPath(channel, version);
        if (!File.Exists(manifestPath))
            return filePaths.Select(p => Fail(p, $"Manifest not found for {channel}/{version}")).ToList();

        var manifest = await LoadManifestAsync(manifestPath, cancellationToken);
        if (manifest == null)
            return filePaths.Select(p => Fail(p, "Failed to load manifest")).ToList();

        var metadata = await LoadMetadataAsync(channel, version, cancellationToken)
            ?? throw new WorkspaceException($"Version metadata not found for {channel}/{version}");
        metadata.FileOverrides ??= new Dictionary<string, FileOverride>();

        var files = manifest.Files.ToList();
        var results = new List<FileOperationResult>();
        var changed = false;
        foreach (var filePath in filePaths)
        {
            var normalizedPath = NormalizePath(filePath);
            var index = files.FindIndex(f => NormalizePath(f.Path).Equals(normalizedPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                results.Add(Fail(filePath, $"File not found in manifest: {filePath}"));
                continue;
            }

            var previousStrategy = files[index].Strategy;
            files[index] = files[index] with { Strategy = newStrategy, IsStrategyOverride = true };
            metadata.FileOverrides[normalizedPath] = new FileOverride
            {
                Strategy = newStrategy,
                SetAt = DateTime.UtcNow,
                Reason = reason
            };
            changed = true;

            _progress?.Report($"Set strategy for {filePath}: {previousStrategy} -> {newStrategy}");
            results.Add(new FileOperationResult
            {
                Success = true,
                Message = $"Strategy changed for {filePath}",
                Path = filePath,
                PreviousStrategy = previousStrategy,
                NewStrategy = newStrategy
            });
        }

        if (changed)
        {
            await SaveManifestAsync(manifestPath, manifest with { Files = files }, cancellationToken);
            await _workspace.SaveVersionMetadataAsync(channel, version, metadata, cancellationToken);
        }

        return results;
    }

    /// <summary>
    /// Removes a recorded strategy override from the version metadata. The manifest keeps the strategy it
    /// has now; the auto-determined strategy returns on the next build.
    /// </summary>
    public async Task<FileOperationResult> RemoveOverrideAsync(
        string channel,
        string version,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var normalizedPath = NormalizePath(filePath);

        var metadata = await LoadMetadataAsync(channel, version, cancellationToken);
        if (metadata?.FileOverrides == null || !metadata.FileOverrides.ContainsKey(normalizedPath))
        {
            return new FileOperationResult
            {
                Success = false,
                Message = $"No override exists for {filePath}",
                Path = filePath
            };
        }

        var previousOverride = metadata.FileOverrides[normalizedPath];
        metadata.FileOverrides.Remove(normalizedPath);

        await _workspace.SaveVersionMetadataAsync(channel, version, metadata, cancellationToken);

        _progress?.Report($"Removed strategy override for {filePath}");

        return new FileOperationResult
        {
            Success = true,
            Message = "Override removed. Strategy will be auto-determined on next build.",
            Path = filePath,
            PreviousStrategy = previousOverride.Strategy
        };
    }

    /// <summary>Not supported on a built v2 version: new files need chunking, so rebuild instead.</summary>
    public Task<FileOperationResult> AddFileAsync(
        string channel,
        string version,
        string sourcePath,
        string? targetPath = null,
        UpdateStrategy? strategy = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new FileOperationResult
        {
            Success = false,
            Message = RebuildMessage,
            Path = targetPath ?? sourcePath
        });
    }

    /// <summary>Not supported on a built v2 version: the chunk table is positional per file, so rebuild instead.</summary>
    public Task<FileOperationResult> RemoveFileAsync(
        string channel,
        string version,
        string filePath,
        bool deletePhysicalFile = true,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new FileOperationResult
        {
            Success = false,
            Message = RebuildMessage,
            Path = filePath
        });
    }

    private static async Task<ReleaseManifest?> LoadManifestAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        try
        {
            return await JsonSerializer.DeserializeAsync(stream, ReleaseManifestJson.TypeInfo, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new WorkspaceException($"'{path}' is not a valid manifest: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The version's <c>version.json</c>, or null when absent. Invalid JSON, or a value this build no longer knows (such as
    /// the removed <c>VirtualDelta</c> strategy), is a <see cref="WorkspaceException"/> naming the file and the field.
    /// </summary>
    private async Task<VersionMetadata?> LoadMetadataAsync(string channel, string version, CancellationToken cancellationToken)
    {
        try
        {
            return await _workspace.LoadVersionMetadataAsync(channel, version, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new WorkspaceException(
                $"'{_workspace.GetVersionMetadataPath(channel, version)}' is not valid: {ex.Message}", ex);
        }
    }

    private static async Task SaveManifestAsync(string path, ReleaseManifest manifest, CancellationToken cancellationToken)
    {
        // Same validation the loader applies, so a bad edit never reaches disk.
        ReleaseValidator.Validate(manifest);
        var tempPath = path + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, manifest, ReleaseManifestJson.TypeInfo, cancellationToken);
        }
        File.Move(tempPath, path, overwrite: true);
        // The signature covers the old bytes; publish signs the edited manifest again.
        File.Delete(path + SignatureEnvelope.SignatureSuffix);
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').ToLowerInvariant();
    }
}
