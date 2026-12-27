using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ChunkFerry.CLI.Formats;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Build;

/// <summary>Everything the workspace build needs besides the workspace itself.</summary>
public sealed class WorkspaceBuildRequest
{
    public required string Channel { get; init; }
    public required string Version { get; init; }
    public required string InputPath { get; init; }
    public string? Notes { get; init; }
    public string? Tags { get; init; }
    public BasedOnInfo? BasedOn { get; init; }
    public BuildComparisonResult? Comparison { get; init; }

    /// <summary>Algorithm and sizes overriding the workspace config (0 / null = use the config).</summary>
    public string? Algorithm { get; init; }
    public int MinChunk { get; init; }
    public int AvgChunk { get; init; }
    public int MaxChunk { get; init; }

    /// <summary>The release's managed set (build --managed). Null: the workspace's <c>defaults.managed</c>, else exact.</summary>
    public ManagedSet? Managed { get; init; }

    /// <summary>
    /// Keys the caller already resolved (owned and disposed by the caller). Null: the workspace signing config
    /// (<see cref="WorkspaceSigning.ResolveKeys"/>).
    /// </summary>
    public SigningKeySet? Signing { get; init; }

    /// <summary>
    /// Further absolute file or folder paths never released (for example a signing key given on the command line). The
    /// workspace's own files are always excluded (<see cref="WorkspaceBuildService.WorkspaceExcludePaths"/>).
    /// </summary>
    public IReadOnlyList<string> ExcludePaths { get; init; } = [];

    /// <summary>Release private key files too, instead of failing with <see cref="PrivateKeyInSourceException"/>.</summary>
    public bool AllowPrivateKeys { get; init; }

    /// <summary>Test hook: zstd level (null = builder default, 19) and a fixed build date.</summary>
    public int? CompressionLevel { get; init; }
    public DateTime? BuildDate { get; init; }
}

/// <param name="SignedBy">Key ids that signed manifest.json.zst; empty when the build is unsigned.</param>
/// <param name="PreviousRelease">"channel/version" the delete entries were computed against; null when there was none
/// (no earlier version with build metadata and no base version).</param>
/// <param name="ExcludedPaths">Files and folders under the input that were left out as the workspace's own (relative, '/').</param>
public sealed record WorkspaceBuildOutcome(
    ReleaseBuildResult Result, VersionMetadata Metadata, TimeSpan Duration, int BundleCount, IReadOnlyList<string> SignedBy,
    string? PreviousRelease = null, IReadOnlyList<string>? ExcludedPaths = null);

/// <summary>The source folder holds private keys that could sign releases; nothing was built.</summary>
public sealed class PrivateKeyInSourceException(IReadOnlyList<string> paths)
    : WorkspaceException($"The release would contain private key files, which every player could download: {string.Join(", ", paths)}.");

/// <summary>
/// Builds a release into a workspace version directory and records the version metadata, channel history and
/// pending-publish state. Shared by CLI and TUI.
/// </summary>
public sealed class WorkspaceBuildService
{
    private readonly WorkspaceManager _workspace;
    private readonly FormatRegistry? _formats;

    public WorkspaceBuildService(WorkspaceManager workspace) : this(workspace, null) { }

    /// <param name="formats">Replaces <see cref="DefaultFormats"/> (tests).</param>
    internal WorkspaceBuildService(WorkspaceManager workspace, FormatRegistry? formats)
    {
        _workspace = workspace;
        _formats = formats;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Creates a builder for a chunking algorithm id, with <paramref name="formats"/> or else the CLI's format plugins
    /// (<see cref="DefaultFormats"/>); throws <see cref="ArgumentException"/> if the algorithm is unknown.
    /// </summary>
    public static ReleaseBuilder CreateBuilder(string algorithm, FormatRegistry? formats = null)
    {
        if (!ChunkerRegistry.Default.TryGetChunker(algorithm, out var chunker))
            throw new ArgumentException(
                $"Unknown algorithm: {algorithm} (available: {string.Join(", ", ChunkerRegistry.Default.SupportedAlgorithms)})");
        return new ReleaseBuilder(chunker!, formats ?? DefaultFormats.Create());
    }

    /// <summary>Chunk sizes from explicit values; normalization stays at the format default.</summary>
    public static ChunkingOptions ToChunkingOptions(int min, int avg, int max) => new()
    {
        MinSize = min,
        AverageSize = avg,
        MaxSize = max,
        Normalization = ChunkingOptions.LargeFiles.Normalization,
    };

    /// <summary>
    /// The release this build replaces, for tombstones: the channel's other version with the latest recorded build time
    /// (version.json <c>build.builtAt</c>; a version without it is never a candidate, since directory times are not
    /// trustworthy), else the request's base version, else none. Tombstones only accumulate (the builder carries the
    /// previous release's forward unless the path is listed again), so chaining from the last build also removes files
    /// of skipped versions. A force-rebuilt old version therefore may carry tombstones for files that only newer
    /// versions listed; that is harmless (deleting an absent file is a no-op, and a listed file is never deleted).
    /// A promoted version counts from its promotion. One promoted by an older tool has another channel's tombstones, so the
    /// files of this channel's version before it are added as tombstones.
    /// </summary>
    /// <exception cref="WorkspaceException">That version's manifest cannot be read or is invalid.</exception>
    internal async Task<(ReleaseManifest Manifest, string Name)?> LoadPreviousManifestAsync(
        string channel, string newVersion, BasedOnInfo? basedOn, CancellationToken ct)
    {
        var versions = new List<(string Version, DateTime At, bool Promoted)>();
        foreach (var version in _workspace.GetVersions(channel))
        {
            if (string.Equals(version, newVersion, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(_workspace.GetManifestPath(channel, version))) continue;
            VersionMetadata? metadata;
            try { metadata = await _workspace.LoadVersionMetadataAsync(channel, version, ct); }
            catch (JsonException) { continue; } // unreadable version.json: no build time, not a candidate
            if (metadata?.Build is not { BuiltAt: var builtAt } || builtAt == default) continue;
            var promotedAt = metadata.PromotedFrom?.PromotedAt;
            versions.Add((version, promotedAt > builtAt ? promotedAt.Value : builtAt, promotedAt is not null));
        }
        if (versions.Count == 0)
            return basedOn is not null && File.Exists(_workspace.GetManifestPath(basedOn.Channel, basedOn.Version))
                ? (await ReadPreviousAsync(basedOn.Channel, basedOn.Version, ct), $"{basedOn.Channel}/{basedOn.Version}")
                : null;

        versions = [.. versions.OrderByDescending(v => v.At)];
        var manifest = await ReadPreviousAsync(channel, versions[0].Version, ct);
        var files = manifest.Files.ToList();
        var listed = files.Select(f => f.Path).ToHashSet(ManifestPath.PortableComparer);
        for (var i = 1; i < versions.Count && versions[i - 1].Promoted; i++)
            foreach (var file in (await ReadPreviousAsync(channel, versions[i].Version, ct)).Files)
                if (listed.Add(file.Path))
                    files.Add(file with { Strategy = UpdateStrategy.Delete });
        return (manifest with { Files = files }, $"{channel}/{versions[0].Version}");
    }

    private async Task<ReleaseManifest> ReadPreviousAsync(string channel, string version, CancellationToken ct)
    {
        var path = _workspace.GetManifestPath(channel, version);
        try
        {
            var manifest = ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(path, ct));
            ReleaseValidator.Validate(manifest);
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or InvalidReleaseException or UnsafeManifestPathException or IOException)
        {
            throw new WorkspaceException(
                $"Cannot read the previous release {channel}/{version} (needed for delete entries): {ex.Message}");
        }
    }

    /// <summary>
    /// The workspace's own files, which a release must never contain: when the workspace folder is
    /// <paramref name="inputPath"/> or inside it, exactly the workspace config, <c>.chunkferry</c> state and the
    /// <c>channels</c> folder (other builds); and, wherever they are, exactly the configured signing keys
    /// (<c>keyPath</c>, <c>additionalKeyPaths</c>) and trusted key files, each with its <c>.pub.pem</c>. No name patterns:
    /// a game's own <c>.pem</c> or <c>.key</c> files are released.
    /// </summary>
    public static List<string> WorkspaceExcludePaths(WorkspaceManager workspace, WorkspaceConfig config, string inputPath)
    {
        var root = workspace.WorkspacePath;
        var paths = new List<string>();
        if (IsSameOrBelow(root, inputPath))
        {
            paths.Add(workspace.ConfigPath);
            paths.Add(workspace.InternalPath);
            paths.Add(workspace.ChannelsPath);
        }
        if (config.Signing is { } signing)
        {
            var keyFiles = signing.AdditionalKeyPaths.Concat(signing.TrustedKeyPaths).Prepend(signing.KeyPath);
            foreach (var key in keyFiles.OfType<string>().Where(k => k.Length > 0))
            {
                var full = Path.GetFullPath(Path.Combine(root, key));
                paths.Add(full);
                paths.Add(full + ".pub.pem");
            }
        }
        return paths;
    }

    /// <summary>The release's files that are signing keys or key backups, such as a spare key the config does not name.</summary>
    private static List<string> PrivateKeys(string inputPath, ReleaseManifest manifest) =>
        [.. manifest.Files.Where(f => f.Size is > 0 and <= SigningKeyStore.MaxDetectedKeyBytes && f.Strategy != UpdateStrategy.Delete)
            .Select(f => f.Path)
            .Where(p => SigningKeyStore.IsPrivateKey(File.ReadAllBytes(ManifestPath.Resolve(inputPath, p))))];

    /// <summary>The excluded paths that exist under <paramref name="inputPath"/>, relative with '/', sorted and distinct.</summary>
    private static List<string> ExistingUnder(string inputPath, IEnumerable<string> paths) =>
        paths.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Where(p => (File.Exists(p) || Directory.Exists(p)) && IsSameOrBelow(p, inputPath) && !IsSameOrBelow(inputPath, p))
            .Select(p => Path.GetRelativePath(Path.GetFullPath(inputPath), p).Replace(Path.DirectorySeparatorChar, '/'))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    private static bool IsSameOrBelow(string path, string folder)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(path));
        return relative == "."
               || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !Path.IsPathFullyQualified(relative));
    }

    public async Task<WorkspaceBuildOutcome> BuildAsync(
        WorkspaceBuildRequest request, IProgress<ReleaseBuildProgress>? progress, CancellationToken ct)
    {
        var config = _workspace.Config ?? await _workspace.LoadConfigAsync(ct);
        if (!config.Channels.TryGetValue(request.Channel, out var channelConfig))
            throw new WorkspaceException($"Channel not found: {request.Channel}");
        if (!Directory.Exists(request.InputPath))
            throw new WorkspaceException($"Input directory not found: {request.InputPath}");
        // Before any path is built from it: the version names a directory here and on the CDN.
        if (!ReleaseValidator.IsValidVersion(request.Version))
            throw new WorkspaceException($"Invalid version '{request.Version}' (it must be a single path segment).");

        // The workspace defaults are LargeFiles (16/64/256 KiB); explicit config or flags override them.
        var d = config.Defaults?.Chunking ?? new ChunkingDefaults();
        var algorithm = request.Algorithm ?? d.Algorithm;
        var chunking = ToChunkingOptions(
            request.MinChunk > 0 ? request.MinChunk : d.MinChunkSize,
            request.AvgChunk > 0 ? request.AvgChunk : d.AvgChunkSize,
            request.MaxChunk > 0 ? request.MaxChunk : d.MaxChunkSize);
        try { chunking.Validate(); }
        catch (ArgumentException ex) { throw new WorkspaceException($"Invalid chunking options: {ex.Message}"); }

        ReleaseBuilder builder;
        try { builder = CreateBuilder(algorithm, _formats); }
        catch (ArgumentException ex) { throw new WorkspaceException(ex.Message); }

        var boundaries = new BoundaryRules(request.InputPath, config.Defaults?.Boundaries);
        var managed = request.Managed ?? config.Defaults?.Managed?.ToManagedSet() ?? ManagedSet.Exact;
        var previous = await LoadPreviousManifestAsync(request.Channel, request.Version, request.BasedOn, ct);

        // Before any work: signing that is configured but cannot load a key fails the build.
        using var ownedKeys = request.Signing is null ? WorkspaceSigning.ResolveKeys(config, _workspace.WorkspacePath) : null;
        var signingKeys = request.Signing ?? ownedKeys!;

        var versionPath = _workspace.GetVersionPath(request.Channel, request.Version);
        var versionExisted = Directory.Exists(versionPath);
        _workspace.CreateVersionStructure(request.Channel, request.Version);
        using var buildLock = BuildLock.TryAcquire(versionPath);
        if (buildLock == null)
        {
            var holder = BuildLock.GetLockHolder(versionPath);
            throw new VersionLockedException(holder == null
                ? "Build in progress by another process"
                : $"Build in progress by another process ({holder.MachineName}, PID {holder.ProcessId})");
        }

        // A signature of the previous build must never sit beside the new manifest (nor be published with it).
        File.Delete(Path.Combine(versionPath, ReleaseLayout.ManifestFileName + SignatureEnvelope.SignatureSuffix));

        List<string> excludePaths = [.. WorkspaceExcludePaths(_workspace, config, request.InputPath), .. request.ExcludePaths];
        var options = new ReleaseBuildOptions
        {
            Chunking = chunking,
            CompressionLevel = request.CompressionLevel ?? new ReleaseBuildOptions().CompressionLevel,
            BuildDate = request.BuildDate,
            Managed = managed,
            PreviousManifest = previous?.Manifest,
            ExcludePaths = [.. excludePaths, .. boundaries.Sidecars],
            Boundaries = boundaries.Lookup,
        };

        var stopwatch = Stopwatch.StartNew();
        ReleaseBuildResult result;
        try
        {
            result = await builder.BuildAsync(request.InputPath, versionPath, request.Version, options, progress, ct);
            if (!request.AllowPrivateKeys && PrivateKeys(request.InputPath, result.Manifest) is { Count: > 0 } found)
            {
                // Without its manifest a rebuilt version cannot be published either.
                File.Delete(Path.Combine(versionPath, ReleaseLayout.ManifestFileName));
                throw new PrivateKeyInSourceException(found);
            }
            if (signingKeys.IsSigned)
                ArtifactSigner.SignFile(Path.Combine(versionPath, ReleaseLayout.ManifestFileName), signingKeys, add: false);
        }
        catch
        {
            // Only a directory this build created is removed. A pre-existing version (build --force, possibly
            // already published) is left alone: the builder may have failed before touching it (scan, names,
            // chunking, cancellation), and if it failed after clearing the old output there is no manifest.json.zst
            // (written last, tmp + move), so publish rejects the directory.
            buildLock.Dispose();
            if (!versionExisted) TryDeleteDirectory(versionPath);
            throw;
        }
        stopwatch.Stop();

        var manifest = result.Manifest;
        var metadata = new VersionMetadata
        {
            Version = request.Version,
            Channel = request.Channel,
            Status = VersionStatus.Staged,
            Build = new BuildInfo
            {
                BuiltAt = DateTime.UtcNow,
                BuiltBy = Environment.MachineName,
                BuildNumber = Environment.GetEnvironmentVariable("CHUNKFERRY_BUILD_NUMBER"),
                Duration = stopwatch.Elapsed.TotalSeconds,
                ChunkFerryVersion = typeof(WorkspaceBuildService).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            },
            Input = new InputInfo
            {
                Path = request.InputPath,
                FileCount = manifest.Files.Count,
                TotalSize = manifest.Files.Sum(f => f.Size)
            },
            Output = new OutputInfo
            {
                BundleCount = manifest.Bundles.Count,
                BundleTotalSize = result.StoredBytes,
                RawBytes = result.RawBytes,
                UniqueRawBytes = result.UniqueRawBytes
            },
            Chunking = new ChunkingInfo
            {
                Algorithm = algorithm,
                MinChunkSize = chunking.MinSize,
                AvgChunkSize = chunking.AverageSize,
                MaxChunkSize = chunking.MaxSize,
                TotalChunks = result.UniqueChunks
            },
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes,
            Tags = string.IsNullOrWhiteSpace(request.Tags)
                ? null
                : request.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            BasedOn = request.BasedOn,
            Comparison = request.Comparison != null && request.BasedOn != null
                ? new ComparisonInfo
                {
                    PreviousVersion = request.BasedOn.Version,
                    NewFiles = request.Comparison.NewFiles.Count,
                    ModifiedFiles = request.Comparison.ModifiedFiles.Count,
                    DeletedFiles = request.Comparison.DeletedFiles.Count,
                    UnchangedFiles = request.Comparison.UnchangedFiles.Count
                }
                : null
        };
        await _workspace.SaveVersionMetadataAsync(request.Channel, request.Version, metadata, ct);

        var channelState = await _workspace.LoadChannelStateAsync(request.Channel, ct) ?? new ChannelState
        {
            ChannelId = request.Channel,
            DisplayName = channelConfig.DisplayName
        };
        channelState.History.Insert(0, new VersionHistoryEntry
        {
            Version = request.Version,
            Status = VersionStatus.Staged,
            BuiltAt = metadata.Build.BuiltAt,
            FileCount = metadata.Input.FileCount,
            TotalSize = metadata.Input.TotalSize
        });
        await _workspace.SaveChannelStateAsync(request.Channel, channelState, ct);

        var state = await _workspace.LoadStateAsync(ct);
        // A new build replaces any pending publish for the channel.
        state.PendingPublish.RemoveAll(p => p.Channel == request.Channel);
        state.PendingPublish.Add(new PendingPublishInfo
        {
            Channel = request.Channel,
            Version = request.Version,
            StagedAt = DateTime.UtcNow
        });
        state.RecentOperations.Insert(0, new RecentOperationInfo
        {
            Type = "build",
            Channel = request.Channel,
            Version = request.Version,
            Timestamp = DateTime.UtcNow,
            Status = "success"
        });
        if (state.RecentOperations.Count > 20)
            state.RecentOperations = state.RecentOperations.Take(20).ToList();
        await _workspace.SaveStateAsync(state, ct);

        return new WorkspaceBuildOutcome(result, metadata, stopwatch.Elapsed, manifest.Bundles.Count, signingKeys.KeyIds.ToList(),
            previous?.Name, ExistingUnder(request.InputPath, excludePaths));
    }
}
