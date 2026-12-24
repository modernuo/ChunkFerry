using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Publishing;

/// <summary>What <c>channel.json</c> says about a release besides its manifest: how clients can get it as an update.</summary>
/// <param name="ReleaseSha256">Null when it is not known; clients then load the whole release.</param>
public sealed record ReleaseUpdates(string? ReleaseSha256, IReadOnlyList<UpdatePack> Packs)
{
    public static ReleaseUpdates None { get; } = new(null, []);
}

/// <summary>Makes and finds the update packs of a workspace version. A pack is an extra: a problem with one is a warning.</summary>
internal static class UpdatePackPublisher
{
    public const string SkippedCode = "publish.updatePackSkipped";

    /// <summary>Builds the packs from the last <paramref name="count"/> versions published before <paramref name="version"/>.</summary>
    /// <param name="progress">Version a pack is built from, and the fraction done (0 to 1).</param>
    public static async Task<ReleaseUpdates> BuildAsync(WorkspaceManager manager, string channel, string version, int count,
        List<ServiceWarning> warnings, Action<string, double>? progress, CancellationToken ct)
    {
        var versionPath = manager.GetVersionPath(channel, version);
        var packs = new List<UpdatePack>();
        foreach (var from in await EarlierVersionsAsync(manager, channel, version, count, ct))
        {
            var fromPath = manager.GetVersionPath(channel, from);
            string problem;
            try
            {
                using var fromLock = BuildLock.TryAcquire(fromPath);
                if (fromLock is not null)
                {
                    var report = progress is null ? null : new InlineProgress(f => progress(from, f));
                    if (await UpdatePackBuilder.BuildAsync(fromPath, versionPath, progress: report, ct: ct) is { } pack) packs.Add(pack);
                    continue;
                }
                problem = "the version is in use by another process";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                problem = ex.Message;
            }
            warnings.Add(new ServiceWarning(SkippedCode,
                $"No update pack from {channel}/{from}: {problem} Players on {from} will download more than they need to.", fromPath));
        }
        return new ReleaseUpdates(UpdatePackBuilder.GetReleaseSha256(versionPath), packs);
    }

    /// <summary>
    /// The packs a published version already has, for a rollback to it. Only what is still on the target is listed, and
    /// nothing at all when the local version is not the published one.
    /// </summary>
    public static async Task<ReleaseUpdates> FindPublishedAsync(WorkspaceManager manager, string channel, string version,
        string remoteManifestSha256, IUploadTarget target, string remotePath, CancellationToken ct)
    {
        var versionPath = manager.GetVersionPath(channel, version);
        try
        {
            if (ChannelPublisher.ManifestSha256(await File.ReadAllBytesAsync(Path.Combine(versionPath, ReleaseLayout.ManifestFileName), ct))
                != remoteManifestSha256)
                return ReleaseUpdates.None;
            var folders = new List<string>();
            foreach (var other in manager.GetVersions(channel))
                if (other != version && File.Exists(manager.GetManifestPath(channel, other)))
                    folders.Add(manager.GetVersionPath(channel, other));
            var packs = new List<UpdatePack>();
            foreach (var folder in folders)
            {
                try
                {
                    foreach (var pack in UpdatePackBuilder.Find(versionPath, [folder]))
                        if (await IsOnTargetAsync(target, remotePath, pack, ct)) packs.Add(pack);
                }
                catch (FormatException)
                {
                    // That other version is damaged: no pack from it.
                }
            }
            return new ReleaseUpdates(UpdatePackBuilder.GetReleaseSha256(versionPath), packs);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or FormatException)
        {
            return ReleaseUpdates.None;
        }
    }

    private static async Task<bool> IsOnTargetAsync(IUploadTarget target, string remotePath, UpdatePack pack, CancellationToken ct) =>
        await target.StatAsync($"{remotePath}/{pack.IndexPath}", ct) is { } index && index.Size == pack.IndexSize
        && (pack.DataPath is null || await target.StatAsync($"{remotePath}/{pack.DataPath}", ct) is { } data && data.Size == pack.DataSize);

    /// <summary>Versions players may have, the most recently published first, whose files are still in the workspace.</summary>
    private static async Task<List<string>> EarlierVersionsAsync(WorkspaceManager manager, string channel, string version, int count,
        CancellationToken ct)
    {
        var state = await manager.LoadChannelStateAsync(channel, ct);
        return (state?.History ?? [])
            .Where(h => h.PublishedAt is not null && h.Version != version && ReleaseValidator.IsValidVersion(h.Version)
                        && File.Exists(manager.GetManifestPath(channel, h.Version)))
            .OrderByDescending(h => h.PublishedAt)
            .Select(h => h.Version)
            .Distinct(StringComparer.Ordinal)
            .Take(Math.Max(0, count))
            .ToList();
    }

    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
