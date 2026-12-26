using System.Text.Json.Serialization;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Formats;

namespace ChunkFerry.CLI.Services;

/// <summary><c>analyze</c>: which files of a game make its updates large. Needs no workspace.</summary>
public interface IAnalyzeService
{
    Task<ServiceResult<AnalyzeResult>> AnalyzeAsync(AnalyzeRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);
}

/// <param name="NewFolder">The game files of the new version.</param>
/// <param name="OldFolder">The game files players have now; null reports only files that are certainly packed badly.</param>
/// <param name="Top">The most files to list.</param>
public sealed record AnalyzeRequest(string NewFolder, string? OldFolder, int Top = AnalyzeRequest.DefaultTop)
{
    public const int DefaultTop = 20;
}

/// <param name="Files">Files in the new version, and <paramref name="Size"/> their total size.</param>
/// <param name="EstimatedDownload">What a player of the old version downloads without update packs; null without an old folder.</param>
/// <param name="TopFiles">The files that cost most, first.</param>
public sealed record AnalyzeResult(string NewFolder, string? OldFolder, int Files, long Size, long? EstimatedDownload, int ChangedFiles,
    int AddedFiles, IReadOnlyList<AnalyzedFile> TopFiles)
{
    /// <summary>Moved into the envelope's <c>warnings</c>.</summary>
    [JsonIgnore]
    public IReadOnlyList<ServiceWarning> Warnings { get; init; } = [];
}

/// <param name="Download">The part of the download this file causes; null without an old folder.</param>
/// <param name="NewShare">0 to 1: how much of the file is not in the old version.</param>
/// <param name="Added">The old version has no file at this path.</param>
/// <param name="Cause">What makes it expensive, when that is known.</param>
public sealed record AnalyzedFile(string Path, long Size, long? Download, double? NewShare, bool Added, string? Cause);

/// <inheritdoc cref="IAnalyzeService"/>
public sealed class AnalyzeService : IAnalyzeService
{
    public async Task<ServiceResult<AnalyzeResult>> AnalyzeAsync(AnalyzeRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.Top < 1) return ServiceResult<AnalyzeResult>.Fail(ExitCodes.Usage, "analyze.topInvalid", "--top must be at least 1.");
        foreach (var folder in new[] { r.NewFolder, r.OldFolder })
            if (folder is not null && !Directory.Exists(folder))
                return ServiceResult<AnalyzeResult>.Fail(ExitCodes.Failure, "analyze.folderNotFound", $"Folder not found: {folder}");
        try
        {
            var result = await Task.Run(() => new UpdateAnalyzer(DefaultFormats.Create()).Analyze(r, p, ct), ct).ConfigureAwait(false);
            return ServiceResult<AnalyzeResult>.Success(result, [.. result.Warnings]);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ServiceResult<AnalyzeResult>.Fail(ExitCodes.Cancelled, "cancelled", "Cancelled.");
        }
        catch (AggregateException ex) when (ex.InnerException is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ServiceResult<AnalyzeResult>.Fail(ExitCodes.Failure, "analyze.failed", ex.InnerException.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ServiceResult<AnalyzeResult>.Fail(ExitCodes.Failure, "analyze.failed", ex.Message);
        }
    }
}
