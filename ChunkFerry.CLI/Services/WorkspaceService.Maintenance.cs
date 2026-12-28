using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Services;

/// <summary>Workspace maintenance: per-version strategy overrides, managed-rule edits and local version cleanup.</summary>
public sealed partial class WorkspaceService
{
    /// <summary>The include rule an exact-mode workspace is seeded with when it switches to rules mode.</summary>
    public const string AllFilesPattern = "**";

    /// <summary>Statuses a cleanup never deletes: in progress, waiting to be published, or live.</summary>
    private static readonly HashSet<VersionStatus> CleanupProtected =
        [VersionStatus.Building, VersionStatus.Staged, VersionStatus.Publishing, VersionStatus.Live];

    public async Task<ServiceResult<FileStrategyResult>> SetFileStrategyAsync(FileStrategyRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!GlobPattern.TryParse(r.Pattern, out _, out var patternError))
            return ServiceResult<FileStrategyResult>.Fail(ExitCodes.Usage, "files.invalidPattern", $"Invalid pattern '{r.Pattern}': {patternError}");
        if (r.Strategy == UpdateStrategy.Delete)
            return ServiceResult<FileStrategyResult>.Fail(ExitCodes.Usage, "files.invalidStrategy",
                "Delete entries are produced by 'chunkferry build' (files no longer in the source), not set per file.");

        var (manager, config, error) = await OpenAsync<FileStrategyResult>(r.WorkspacePath, ct);
        if (error is not null) return error;
        var (channel, channelError) = ResolveChannel<FileStrategyResult>(manager!, config!, r.Channel);
        if (channelError is not null) return channelError;

        string? version;
        BatchOperationResult batch;
        try
        {
            version = string.IsNullOrWhiteSpace(r.Version) ? await NewestBuiltAsync(manager!, channel!, ct) : r.Version;
            if (version is null || !ReleaseValidator.IsValidVersion(version) || !manager!.VersionExists(channel!, version))
                return ServiceResult<FileStrategyResult>.Fail(ExitCodes.Usage, "files.versionNotFound",
                    version is null ? $"Channel '{channel}' has no built version." : $"Version not found: {channel}/{version}",
                    "see 'chunkferry status --versions'");

            batch = await new FileOperationsService(manager).SetStrategyBatchAsync(channel!, version, r.Pattern, r.Strategy, r.Reason, ct);
        }
        catch (WorkspaceException ex) when (ex.InnerException is System.Text.Json.JsonException)
        {
            return CorruptVersionFile<FileStrategyResult>(ex);
        }

        var changed = batch.Results.Where(x => x.Success)
            .Select(x => new FileStrategyChange(x.Path!, x.PreviousStrategy!.Value, x.NewStrategy!.Value))
            .ToList();
        if (batch.FailedCount > 0)
            return ServiceResult<FileStrategyResult>.Fail(ExitCodes.Failure, "files.editFailed",
                string.Join("; ", batch.Results.Where(x => !x.Success).Select(x => x.Message)));
        if (changed.Count == 0)
            return ServiceResult<FileStrategyResult>.Fail(ExitCodes.Failure, "files.noMatch",
                $"No file of {channel}/{version} matches '{r.Pattern}'.", $"see 'chunkferry status --files {version}'");

        return ServiceResult<FileStrategyResult>.Success(new FileStrategyResult(channel!, version, r.Pattern, changed),
            new ServiceWarning("files.republish",
                $"The manifest of {channel}/{version} changed and its signature was dropped: publish it to sign and upload it; a rebuild resets these overrides."));
    }

    public async Task<ServiceResult<ManagedRulesResult>> EditManagedRulesAsync(ManagedRuleEditRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!GlobPattern.TryParse(r.Pattern, out _, out var patternError))
            return ServiceResult<ManagedRulesResult>.Fail(ExitCodes.Usage, "files.invalidPattern", $"Invalid pattern '{r.Pattern}': {patternError}");
        if (!r.Include && r.Strategy is not null)
            return ServiceResult<ManagedRulesResult>.Fail(ExitCodes.Usage, "files.invalidStrategy", "An excluded pattern takes no strategy.");

        var (manager, config, error) = await OpenAsync<ManagedRulesResult>(r.WorkspacePath, ct);
        if (error is not null) return error;

        config!.Defaults ??= new BuildDefaults();
        var managed = config.Defaults.Managed ??= new ManagedConfig();
        managed.Rules ??= [];
        managed.Exclude ??= [];
        var before = Snapshot(managed);
        ManagedMode previousMode;
        try
        {
            previousMode = managed.ToManagedSet().Mode;
        }
        catch (WorkspaceException ex)
        {
            return ServiceResult<ManagedRulesResult>.Fail(ExitCodes.NotConfigured, "workspace.invalid", $"'{manager!.ConfigPath}': {ex.Message}");
        }

        // Exact mode has no rules. Converting to rules mode starts from an include rule for every path, so everything
        // that shipped before still ships; the owner's rule goes after it (the last matching rule wins).
        var converted = previousMode == ManagedMode.Exact;
        if (converted)
        {
            if (managed.Mode is not null) managed.Mode = "rules";
            managed.Rules.Insert(0, new ManagedRuleConfig { Kind = "include", Pattern = AllFilesPattern });
        }

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (r.Include)
        {
            managed.Exclude.RemoveAll(p => Same(p, r.Pattern));
            var existing = managed.Rules.FirstOrDefault(x => Same(x.Kind, "include") && Same(x.Pattern, r.Pattern));
            if (existing is null)
                managed.Rules.Add(new ManagedRuleConfig { Kind = "include", Pattern = r.Pattern, Strategy = r.Strategy });
            else
                existing.Strategy = r.Strategy;
        }
        else
        {
            managed.Rules.RemoveAll(x => Same(x.Kind, "include") && Same(x.Pattern, r.Pattern));
            if (!managed.Exclude.Any(p => Same(p, r.Pattern))) managed.Exclude.Add(r.Pattern);
        }

        ManagedSet set;
        try
        {
            set = managed.ToManagedSet(); // the same validation the config gets when it loads
        }
        catch (WorkspaceException ex)
        {
            return ServiceResult<ManagedRulesResult>.Fail(ExitCodes.Usage, "files.invalidRule", ex.Message);
        }

        var changed = Snapshot(managed) != before;
        if (changed)
        {
            if (managed.Rules.Count == 0) managed.Rules = null;
            if (managed.Exclude.Count == 0) managed.Exclude = null;
            await manager!.SaveConfigAsync(config, ct);
        }

        var warnings = new List<ServiceWarning>();
        if (converted)
            warnings.Add(new ServiceWarning("files.rulesMode",
                $"The workspace switched to rules mode; all files remain included via '{AllFilesPattern}'. " +
                "Files you drop from the source from now on are deleted from players' machines."));
        if (!r.Include)
            warnings.Add(new ServiceWarning("files.unmanaged",
                $"Files matching '{r.Pattern}' are no longer managed from the next build on; copies already installed stay on players' machines."));
        return ServiceResult<ManagedRulesResult>.Success(new ManagedRulesResult(
            r.Pattern, r.Include, changed, set.Mode, managed.Preset,
            (managed.Rules ?? []).Select(x => new ManagedRuleEntry(x.Kind, x.Pattern, x.Strategy)).ToList(),
            managed.Exclude ?? []), [.. warnings]);

        static string Snapshot(ManagedConfig m) =>
            string.Join("|", (m.Rules ?? []).Select(x => $"{x.Kind}:{x.Pattern}:{x.Strategy}")) + "#" + string.Join("|", m.Exclude ?? []);
    }

    public async Task<ServiceResult<VersionsCleanupResult>> CleanupVersionsAsync(VersionsCleanupRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.Keep < 1)
            return ServiceResult<VersionsCleanupResult>.Fail(ExitCodes.Usage, "versions.invalidKeep",
                "--keep must be at least 1 (the newest build is the base of the next release's delete entries).");

        var (manager, config, error) = await OpenAsync<VersionsCleanupResult>(r.WorkspacePath, ct);
        if (error is not null) return error;
        var (channel, channelError) = ResolveChannel<VersionsCleanupResult>(manager!, config!, r.Channel);
        if (channelError is not null) return channelError;

        // What players run, or may be switched back to by the live channel.json, is never deleted: the channel's current
        // version and every version its history records as Live, whatever their version.json says (or lacks).
        ChannelState? state;
        try
        {
            state = await manager!.LoadChannelStateAsync(channel!, ct);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return ServiceResult<VersionsCleanupResult>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"The state of channel '{channel}' is not valid JSON ({ex.Message}); nothing was deleted.");
        }
        var live = new HashSet<string>(StringComparer.Ordinal);
        if (state?.Current?.Version is { } current) live.Add(current);
        foreach (var h in state?.History ?? []) if (h.Status == VersionStatus.Live) live.Add(h.Version);

        var versions = new List<(string Version, VersionMetadata? Metadata, DateTime At)>();
        foreach (var version in manager.GetVersions(channel!))
        {
            VersionMetadata? metadata = null;
            try
            {
                metadata = await manager.LoadVersionMetadataAsync(channel!, version, ct);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                // An unreadable version.json: an unknown status (sorted oldest, and protected below).
            }
            versions.Add((version, metadata, metadata?.Publish?.PublishedAt ?? metadata?.Build.BuiltAt ?? DateTime.MinValue));
        }

        var deleted = new List<CleanedVersion>();
        var kept = new List<CleanedVersion>();
        var warnings = new List<ServiceWarning>();
        long freed = 0;
        foreach (var (version, metadata, _) in versions.OrderByDescending(v => v.At).ThenByDescending(v => v.Version, StringComparer.Ordinal)
                     .Skip(r.Keep).Reverse())
        {
            ct.ThrowIfCancellationRequested();
            var path = manager.GetVersionPath(channel!, version);
            var entry = new CleanedVersion(version, metadata?.Status, DirectorySize(path));
            // A missing or unreadable version.json is an unknown status: protected.
            if (metadata is null || CleanupProtected.Contains(metadata.Status) || live.Contains(version) || BuildLock.IsLocked(path))
            {
                kept.Add(entry);
                continue;
            }

            // Older workspaces can republish these files locally but cannot verify a remote replacement.
            var publication = state?.Published(version);
            if ((publication is not null || metadata.Publish?.PublishedAt is not null)
                && string.IsNullOrEmpty(publication?.ManifestSha256))
            {
                kept.Add(entry);
                warnings.Add(new ServiceWarning("versions.noManifestDigest",
                    $"Kept {channel}/{version}. Its published manifest digest is missing. Back up this folder for republish.", path));
                continue;
            }

            if (!r.DryRun)
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return ServiceResult<VersionsCleanupResult>.Fail(ExitCodes.Failure, "versions.deleteFailed",
                        $"Could not delete {path}: {ex.Message}") with
                    {
                        Data = new VersionsCleanupResult(channel!, r.Keep, false, deleted, kept, freed),
                        Warnings = warnings,
                    };
                }
            }

            deleted.Add(entry);
            freed += entry.Bytes;
        }

        return ServiceResult<VersionsCleanupResult>.Success(new VersionsCleanupResult(channel!, r.Keep, r.DryRun, deleted, kept, freed), [.. warnings]);
    }

    private static (string? Channel, ServiceResult<T>? Error) ResolveChannel<T>(WorkspaceManager manager, WorkspaceConfig config, string? channel)
    {
        var id = string.IsNullOrWhiteSpace(channel) ? manager.GetDefaultChannelId() : channel;
        if (string.IsNullOrEmpty(id) || !config.Channels.ContainsKey(id))
            return (null, ServiceResult<T>.Fail(ExitCodes.Usage, "workspace.channelNotFound",
                $"Channel not found: '{id}' (the workspace has: {string.Join(", ", config.Channels.Keys)})."));
        return (id, null);
    }

    private static async Task<string?> NewestBuiltAsync(WorkspaceManager manager, string channel, CancellationToken ct)
    {
        string? newest = null;
        var newestAt = DateTime.MinValue;
        foreach (var version in manager.GetVersions(channel))
        {
            VersionMetadata? metadata;
            try
            {
                metadata = await manager.LoadVersionMetadataAsync(channel, version, ct);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new WorkspaceException($"'{manager.GetVersionMetadataPath(channel, version)}' is not valid: {ex.Message}", ex);
            }

            if (metadata is null || metadata.Status == VersionStatus.Building) continue;
            if (newest is null || metadata.Build.BuiltAt > newestAt) (newest, newestAt) = (version, metadata.Build.BuiltAt);
        }
        return newest;
    }

    private static long DirectorySize(string path) =>
        Directory.Exists(path)
            ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
            : 0;
}
