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
                        BaseStrategy = baseFile.Strategy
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
                        BaseStrategy = baseFile.Strategy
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
                    BaseStrategy = null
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
                    BaseStrategy = baseFile.Strategy
                });
            }
        }

        _progress?.Report($"Comparison complete: {result.NewFiles.Count} new, {result.ModifiedFiles.Count} modified, {result.DeletedFiles.Count} deleted, {result.UnchangedFiles.Count} unchanged");

        return result;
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
