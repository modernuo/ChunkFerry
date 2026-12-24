using System.Security.Cryptography;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Build;

public enum FileChangeType
{
    New,

    Modified,

    Deleted,

    Unchanged
}

public sealed class FileComparisonEntry
{
    public required string Path { get; init; }

    /// <summary>Null if deleted.</summary>
    public long? CurrentSize { get; init; }

    /// <summary>Null if new.</summary>
    public long? BaseSize { get; init; }

    /// <summary>Null if deleted.</summary>
    public string? CurrentHash { get; init; }

    /// <summary>Null if new.</summary>
    public string? BaseHash { get; init; }

    public FileChangeType ChangeType { get; init; }

    /// <summary>Null if new.</summary>
    public UpdateStrategy? BaseStrategy { get; init; }

    public UpdateStrategy SuggestedStrategy { get; init; }
}

public sealed class BuildComparisonResult
{
    public List<FileComparisonEntry> NewFiles { get; init; } = [];

    public List<FileComparisonEntry> ModifiedFiles { get; init; } = [];

    public List<FileComparisonEntry> DeletedFiles { get; init; } = [];

    public List<FileComparisonEntry> UnchangedFiles { get; init; } = [];

    public int TotalFiles => NewFiles.Count + ModifiedFiles.Count + DeletedFiles.Count + UnchangedFiles.Count;

    public string? BaseChannel { get; init; }

    public string? BaseVersion { get; init; }

    public DateTime? BaseBuiltAt { get; init; }
}

/// <summary>Compares input files against a base version's manifest.</summary>
public sealed class BuildComparer
{
    private readonly IProgress<string>? _progress;

    public BuildComparer(IProgress<string>? progress = null)
    {
        _progress = progress;
    }

    public async Task<BuildComparisonResult> CompareAsync(
        string inputDirectory,
        ReleaseManifest baseManifest,
        CancellationToken cancellationToken = default)
    {
        _progress?.Report("Scanning input directory...");

        var result = new BuildComparisonResult
        {
            BaseVersion = baseManifest.Version,
            BaseBuiltAt = baseManifest.BuildDate
        };

        var baseFiles = baseManifest.Files.ToDictionary(
            f => NormalizePath(f.Path),
            f => f,
            StringComparer.OrdinalIgnoreCase);

        var inputFiles = Directory.GetFiles(inputDirectory, "*", SearchOption.AllDirectories);
        var processedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var inputFile in inputFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relativePath = GetRelativePath(inputDirectory, inputFile);
            var normalizedPath = NormalizePath(relativePath);
            processedPaths.Add(normalizedPath);

            var fileInfo = new System.IO.FileInfo(inputFile);
            var currentHash = await ComputeHashAsync(inputFile, cancellationToken);

            if (baseFiles.TryGetValue(normalizedPath, out var baseFile))
            {
                if (currentHash == baseFile.Sha256)
                {
                    result.UnchangedFiles.Add(new FileComparisonEntry
                    {
                        Path = relativePath,
                        CurrentSize = fileInfo.Length,
                        BaseSize = baseFile.Size,
                        CurrentHash = currentHash,
                        BaseHash = baseFile.Sha256,
                        ChangeType = FileChangeType.Unchanged,
                        BaseStrategy = baseFile.Strategy,
                        SuggestedStrategy = baseFile.Strategy
                    });
                }
                else
                {
                    result.ModifiedFiles.Add(new FileComparisonEntry
                    {
                        Path = relativePath,
                        CurrentSize = fileInfo.Length,
                        BaseSize = baseFile.Size,
                        CurrentHash = currentHash,
                        BaseHash = baseFile.Sha256,
                        ChangeType = FileChangeType.Modified,
                        BaseStrategy = baseFile.Strategy,
                        SuggestedStrategy = SuggestStrategy(relativePath, fileInfo.Length, baseFile.Strategy)
                    });
                }
            }
            else
            {
                result.NewFiles.Add(new FileComparisonEntry
                {
                    Path = relativePath,
                    CurrentSize = fileInfo.Length,
                    BaseSize = null,
                    CurrentHash = currentHash,
                    BaseHash = null,
                    ChangeType = FileChangeType.New,
                    BaseStrategy = null,
                    SuggestedStrategy = SuggestStrategyForNew(relativePath, fileInfo.Length)
                });
            }
        }

        foreach (var baseFile in baseManifest.Files)
        {
            var normalizedPath = NormalizePath(baseFile.Path);
            if (!processedPaths.Contains(normalizedPath))
            {
                result.DeletedFiles.Add(new FileComparisonEntry
                {
                    Path = baseFile.Path,
                    CurrentSize = null,
                    BaseSize = baseFile.Size,
                    CurrentHash = null,
                    BaseHash = baseFile.Sha256,
                    ChangeType = FileChangeType.Deleted,
                    BaseStrategy = baseFile.Strategy,
                    SuggestedStrategy = UpdateStrategy.Delete
                });
            }
        }

        _progress?.Report($"Comparison complete: {result.NewFiles.Count} new, {result.ModifiedFiles.Count} modified, {result.DeletedFiles.Count} deleted, {result.UnchangedFiles.Count} unchanged");

        return result;
    }

    private static UpdateStrategy SuggestStrategy(string path, long size, UpdateStrategy? baseStrategy)
    {
        if (baseStrategy == UpdateStrategy.CreateOnly ||
            baseStrategy == UpdateStrategy.UpdateIfNotModified)
        {
            return baseStrategy.Value;
        }

        return SuggestStrategyForNew(path, size);
    }

    private static UpdateStrategy SuggestStrategyForNew(string path, long size)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();

        // Already-compressed media gains nothing from delta.
        if (IsCompressedMedia(ext))
            return UpdateStrategy.AlwaysCompressed;

        if (size < 64 * 1024)
            return UpdateStrategy.HashCheck;

        return UpdateStrategy.Delta;
    }

    private static bool IsCompressedMedia(string ext)
    {
        return ext is ".mp3" or ".ogg" or ".flac" or ".mp4" or ".webm" or ".avi" or ".mkv"
            or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp"
            or ".zip" or ".7z" or ".rar" or ".gz" or ".zst" or ".xz";
    }

    private static async Task<string> ComputeHashAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string GetRelativePath(string basePath, string fullPath)
    {
        var relative = Path.GetRelativePath(basePath, fullPath);
        return relative.Replace('\\', '/');
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').ToLowerInvariant();
    }
}
