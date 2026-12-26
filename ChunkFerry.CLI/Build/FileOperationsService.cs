using System.Text.Json;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Build;

public sealed class FileOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Path { get; init; }
    public UpdateStrategy? PreviousStrategy { get; init; }
    public UpdateStrategy? NewStrategy { get; init; }
}

public sealed class BatchOperationResult
{
    public int SuccessCount { get; init; }
    public int FailedCount { get; init; }
    public List<FileOperationResult> Results { get; init; } = [];
}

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
/// Inspects and edits the file strategies of a built version. Strategy edits rewrite only
/// <see cref="ReleaseFile.Strategy"/> / <see cref="ReleaseFile.IsStrategyOverride"/> in manifest.json.zst: chunks do not
/// depend on the strategy, so chunks.bin.zst and the bundles stay valid. Changing the file set needs a rebuild.
/// </summary>
public sealed class FileOperationsService
{
    private readonly WorkspaceManager _workspace;
    private readonly IProgress<string>? _progress;

    public FileOperationsService(WorkspaceManager workspace, IProgress<string>? progress = null)
    {
        _workspace = workspace;
        _progress = progress;
    }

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
        var matching = files.Where(f => f.Strategy != UpdateStrategy.Delete && glob!.IsMatch(f.Path)).Select(f => f.Path).ToList();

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
            return filePaths.Select(p => Fail(p, "Delete tombstones are produced by `chunkferry build`, not set per file")).ToList();

        var manifestPath = _workspace.GetManifestPath(channel, version);
        if (!File.Exists(manifestPath))
            return filePaths.Select(p => Fail(p, $"Manifest not found for {channel}/{version}")).ToList();

        // A build or publish of this version must not read the manifest while it changes.
        using var versionLock = BuildLock.TryAcquire(_workspace.GetVersionPath(channel, version));
        if (versionLock is null)
            return filePaths.Select(p => Fail(p, $"{channel}/{version} is being built or published; try again when that is done")).ToList();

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
            // A tombstone has no content: any other strategy would install an empty file.
            if (previousStrategy == UpdateStrategy.Delete)
            {
                results.Add(Fail(filePath, $"{filePath} was removed from the game: its Delete entry cannot be changed"));
                continue;
            }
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

    private static async Task<ReleaseManifest?> LoadManifestAsync(string path, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        try
        {
            return ReleaseMetadata.DecodeManifest(bytes);
        }
        catch (InvalidReleaseException ex)
        {
            throw new WorkspaceException($"'{path}' is not a valid manifest: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The version's <c>version.json</c>, or null when absent. Invalid JSON, or an unknown value (such as an unknown
    /// strategy), is a <see cref="WorkspaceException"/> naming the file and the field.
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
        await File.WriteAllBytesAsync(tempPath, ReleaseMetadata.EncodeManifest(manifest), cancellationToken);
        File.Move(tempPath, path, overwrite: true);
        // The signature covers the old bytes; publish signs the edited manifest again.
        File.Delete(path + SignatureEnvelope.SignatureSuffix);
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').ToLowerInvariant();
    }
}
