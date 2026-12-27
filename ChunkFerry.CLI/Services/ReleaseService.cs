using System.Security.Cryptography;
using System.Text.Json;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// <c>build</c>, <c>publish</c>, <c>promote</c> and <c>rollback</c>. Never prints or prompts. Exit codes: missing
/// workspace, credentials or signing key <see cref="ExitCodes.NotConfigured"/>; failed validation
/// <see cref="ExitCodes.VerificationFailed"/>; storage <see cref="ExitCodes.Network"/>; cancellation
/// <see cref="ExitCodes.Cancelled"/>. An unsigned release succeeds with the warning <c>signing.unsigned</c>.
/// </summary>
public sealed class ReleaseService : IReleaseService
{
    private const string KeyHint = "check signing.keyPath in the workspace config, or create a key with: chunkferry keygen";

    private const string CredentialsHint =
        "set CHUNKFERRY_S3_ACCESS_KEY and CHUNKFERRY_S3_SECRET_KEY, or store credentials for this machine";

    private readonly ICredentialStore _credentials;
    private readonly TimeProvider _clock;
    private readonly Func<PublishProfile, IUploadTarget>? _profileTarget;
    private readonly FormatRegistry? _formats;

    public ReleaseService() : this(CredentialStoreFactory.CreateDefault()) { }

    public ReleaseService(ICredentialStore credentials, TimeProvider? clock = null) : this(credentials, clock, null) { }

    /// <param name="profileTarget">Replaces the S3 bucket of a publish profile (tests); credentials are then not consulted.</param>
    /// <param name="formats">Replaces the CLI's format plugins for builds (tests).</param>
    internal ReleaseService(ICredentialStore credentials, TimeProvider? clock, Func<PublishProfile, IUploadTarget>? profileTarget,
        FormatRegistry? formats = null)
    {
        _credentials = credentials;
        _clock = clock ?? TimeProvider.System;
        _profileTarget = profileTarget;
        _formats = formats;
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    #region build

    public async Task<ServiceResult<BuildResult>> BuildAsync(BuildRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        var (manager, config, openError) = await WorkspaceService.OpenAsync<BuildResult>(r.WorkspacePath, ct);
        if (openError is not null) return openError;

        var channel = string.IsNullOrWhiteSpace(r.Channel) ? manager!.GetDefaultChannelId() : r.Channel;
        if (channel is null || !config!.Channels.TryGetValue(channel, out var channelConfig))
            return ChannelNotFound<BuildResult>(channel, config!);
        if (string.IsNullOrWhiteSpace(r.Version))
            return ServiceResult<BuildResult>.Fail(ExitCodes.Usage, "build.versionMissing", "No version given.");
        if (!ReleaseValidator.IsValidVersion(r.Version))
            return ServiceResult<BuildResult>.Fail(ExitCodes.Usage, "build.versionInvalid",
                $"Invalid version '{r.Version}' (it must be a single path segment).");
        if (!manager!.ValidateVersionPattern(channel, r.Version))
            return ServiceResult<BuildResult>.Fail(ExitCodes.Usage, "build.versionPattern",
                $"Version '{r.Version}' does not match the {channel} channel's pattern {channelConfig.VersionPattern}.");
        if (manager.VersionExists(channel, r.Version) && !r.Force)
            return ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.versionExists",
                $"Version {r.Version} of {channel} already exists.", "pass --force to rebuild it");

        var input = string.IsNullOrWhiteSpace(r.SourceFolder) ? config.Defaults?.InputPath : r.SourceFolder;
        if (string.IsNullOrWhiteSpace(input))
            return ServiceResult<BuildResult>.Fail(ExitCodes.Usage, "build.sourceMissing",
                "No source folder given and the workspace has no defaults.inputPath.");
        input = Path.GetFullPath(input);
        if (!Directory.Exists(input))
            return ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.sourceNotFound", $"Source folder not found: {input}");

        var algorithm = r.Algorithm ?? config.Defaults?.Chunking?.Algorithm ?? new ChunkingDefaults().Algorithm;
        var versionPath = manager.GetVersionPath(channel, r.Version);
        try
        {
            var (basedOn, comparison, baseError) = await CompareWithBaseAsync(manager, channel, input, r.Base, p, ct);
            if (baseError is not null) return baseError;

            if (r.DryRun)
                return ServiceResult<BuildResult>.Success(new BuildResult(r.Version, 0, 0, 0, 0, 0, false, null, channel, versionPath,
                    input, algorithm, 0, 0, ManagedMode.Exact, 0, null, ToComparison(basedOn, comparison), 0, [], DryRun: true));

            var warnings = new List<ServiceWarning>();
            var (keys, keyError) = ResolveSigning<BuildResult>(config, manager.WorkspacePath, r.SigningKeyPath, warnings);
            if (keyError is not null) return keyError;
            using var signing = keys!;
            if (!signing.IsSigned)
                warnings.Add(new ServiceWarning(ChannelPublisher.UnsignedCode,
                    "The release is unsigned: no signing key is configured (run chunkferry keygen, then set signing.keyPath)."));

            var outcome = await new WorkspaceBuildService(manager, _formats).BuildAsync(
                ToWorkspaceBuildRequest(r, channel, input, basedOn, comparison, signing),
                p is null ? null : new BuildProgressAdapter(p),
                ct);

            var result = outcome.Result;
            var keyIds = outcome.SignedBy;
            if (outcome.ExcludedPaths is { Count: > 0 } excluded)
                warnings.Add(new ServiceWarning("build.excludedWorkspacePaths",
                    $"Left out of the release as the workspace's own files: {string.Join(", ", excluded)}.", input));
            warnings.AddRange(result.Warnings.Select(w => new ServiceWarning(w.Code, w.Message, w.Path)));
            if (config.Defaults?.PackagingWarnings ?? true)
            {
                var previous = outcome.PreviousRelease?.Split('/', 2);
                warnings.AddRange(PackagingAdvice.ForBuild(input, versionPath, result.Manifest,
                    previous is [var from, var old] ? manager.GetVersionPath(from, old) : null));
            }
            return ServiceResult<BuildResult>.Success(new BuildResult(
                r.Version,
                result.Manifest.Files.Count,
                result.RawBytes,
                result.UniqueRawBytes,
                result.StoredBytes,
                outcome.BundleCount,
                keyIds.Count > 0,
                keyIds.FirstOrDefault(),
                channel,
                versionPath,
                input,
                outcome.Metadata.Chunking.Algorithm,
                result.UniqueChunks,
                result.DeleteEntries,
                result.Manifest.Managed.Mode,
                result.Manifest.Managed.Rules.Count,
                outcome.PreviousRelease,
                ToComparison(basedOn, comparison),
                outcome.Duration.TotalSeconds,
                keyIds), [.. warnings]);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled<BuildResult>("build");
        }
        catch (VersionLockedException)
        {
            return Locked<BuildResult>(channel, r.Version, versionPath);
        }
        catch (WorkspaceException ex)
        {
            return ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.failed", ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or FormatException or JsonException or CryptographicException)
        {
            // The build service has already removed a partial version folder it created.
            return ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.failed", ex.Message);
        }
    }

    /// <summary>Maps the owner request to the workspace build; format detection is content-gated and always on.</summary>
    private static WorkspaceBuildRequest ToWorkspaceBuildRequest(BuildRequest r, string channel, string input, BasedOnInfo? basedOn,
        BuildComparisonResult? comparison, SigningKeySet signing) => new()
    {
        Channel = channel,
        Version = r.Version,
        InputPath = input,
        Notes = r.Notes,
        Tags = r.Tags,
        BasedOn = basedOn,
        Comparison = comparison,
        Algorithm = r.Algorithm,
        MinChunk = r.MinChunk,
        AvgChunk = r.AvgChunk,
        MaxChunk = r.MaxChunk,
        Managed = r.Managed,
        Signing = signing,
        CompressionLevel = r.CompressionLevel,
        ExcludePaths = string.IsNullOrWhiteSpace(r.SigningKeyPath)
            ? []
            : [Path.GetFullPath(r.SigningKeyPath), Path.GetFullPath(r.SigningKeyPath) + KeyService.PublicKeySuffix],
    };

    /// <summary>Loads the base version (<c>version</c> or <c>channel:version</c>) and compares the input with it.</summary>
    private static async Task<(BasedOnInfo?, BuildComparisonResult?, ServiceResult<BuildResult>?)> CompareWithBaseAsync(
        WorkspaceManager manager, string channel, string input, string? spec, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spec)) return (null, null, null);

        var colon = spec.IndexOf(':');
        var (baseChannel, baseVersion) = colon > 0 ? (spec[..colon], spec[(colon + 1)..]) : (channel, spec);
        if (!ReleaseValidator.IsValidVersion(baseVersion) || !manager.VersionExists(baseChannel, baseVersion))
            return (null, null, ServiceResult<BuildResult>.Fail(ExitCodes.Usage, "build.baseNotFound",
                $"Base version not found: {baseChannel}/{baseVersion}"));

        var manifestPath = manager.GetManifestPath(baseChannel, baseVersion);
        if (!File.Exists(manifestPath))
            return (null, null, ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.baseNotBuilt",
                $"Base version {baseChannel}/{baseVersion} has no manifest.json.zst: {manifestPath}"));

        ReleaseManifest manifest;
        try
        {
            manifest = ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(manifestPath, ct));
        }
        catch (InvalidReleaseException ex)
        {
            return (null, null, ServiceResult<BuildResult>.Fail(ExitCodes.VerificationFailed, "build.baseInvalid",
                $"Base manifest cannot be read: {manifestPath}: {ex.Message}"));
        }

        var basedOn = new BasedOnInfo
        {
            Channel = baseChannel,
            Version = baseVersion,
            BaseBuiltAt = manifest.BuildDate,
            IsCrossChannel = baseChannel != channel
        };
        var messages = p is null ? null : new SyncProgress<string>(m => p.Report(new OwnerNotice("build", m, Warning: false)));
        var comparison = await new BuildComparer(messages).CompareAsync(input, manifest, ct);
        return (basedOn, comparison, null);
    }

    private static BuildComparison? ToComparison(BasedOnInfo? basedOn, BuildComparisonResult? c) =>
        basedOn is null || c is null
            ? null
            : new BuildComparison(basedOn.Channel, basedOn.Version, c.NewFiles.Count, c.ModifiedFiles.Count, c.DeletedFiles.Count,
                c.UnchangedFiles.Count);

    /// <summary>Build progress as <see cref="OwnerProgress"/>; reported from worker threads, so the receiver must be thread-safe.</summary>
    private sealed class BuildProgressAdapter(IProgress<OwnerEvent> target) : IProgress<ReleaseBuildProgress>
    {
        public void Report(ReleaseBuildProgress v)
        {
            var files = v.Phase is ReleaseBuildPhase.Scanning or ReleaseBuildPhase.Chunking;
            target.Report(new OwnerProgress("build", v.Phase.ToString().ToLowerInvariant(),
                files ? v.FilesDone : v.BytesDone, files ? v.FilesTotal : v.BytesTotal, v.CurrentFile));
        }
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    #endregion

    #region publish

    public async Task<ServiceResult<PublishResult>> PublishAsync(PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(r.Target);
        var (manager, config, openError) = await WorkspaceService.OpenAsync<PublishResult>(r.WorkspacePath, ct);
        if (openError is not null) return openError;

        var channel = string.IsNullOrWhiteSpace(r.Channel) ? manager!.GetDefaultChannelId() : r.Channel;
        if (channel is null || !config!.Channels.TryGetValue(channel, out var channelConfig))
            return ChannelNotFound<PublishResult>(channel, config!);

        try
        {
            var version = r.Version;
            if (string.IsNullOrWhiteSpace(version))
            {
                var (candidate, live, olderThanLive) = await DefaultPublishCandidateAsync(manager!, channel, ct);
                if (candidate is null && olderThanLive.Count > 0)
                    return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.nothingStaged",
                        $"The {channel} channel has nothing newer than its live version {live} to publish; " +
                        $"{string.Join(", ", olderThanLive)} {(olderThanLive.Count == 1 ? "is" : "are")} not newer than it.",
                        "a bare publish never moves a channel backwards: to publish one of them anyway, name it with " +
                        $"chunkferry publish -c {channel} -v <version>; to go back to an earlier release, use chunkferry rollback");
                version = candidate;
            }
            if (version is null)
                return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.nothingStaged",
                    $"The {channel} channel has no staged version to publish.", "run: chunkferry build");
            if (!ReleaseValidator.IsValidVersion(version) || !manager!.VersionExists(channel, version))
                return ServiceResult<PublishResult>.Fail(ExitCodes.Usage, "publish.versionNotFound", $"Version not found: {channel}/{version}");

            return await PublishCoreAsync(manager, config, channel, channelConfig, version, r, p, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled<PublishResult>("publish");
        }
        catch (JsonException ex)
        {
            return ServiceResult<PublishResult>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"A workspace state file in '{manager!.WorkspacePath}' is not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "workspace.io", ex.Message);
        }
    }

    private async Task<ServiceResult<PublishResult>> PublishCoreAsync(WorkspaceManager manager, WorkspaceConfig config, string channel,
        ChannelConfig channelConfig, string version, PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        var (profile, sink, destinationError) = ResolveDestination<PublishResult>("publish", r.Target, channel, channelConfig, config);
        if (destinationError is not null) return destinationError;

        var warnings = new List<ServiceWarning>();
        var (keys, keyError) = ResolveSigning<PublishResult>(config, manager.WorkspacePath, r.SigningKeyPath, warnings);
        if (keyError is not null) return keyError;
        using var signing = keys!;

        // From validation through upload the version folder is ours: a concurrent build --force cannot swap it underneath.
        var versionPath = manager.GetVersionPath(channel, version);
        using var versionLock = BuildLock.TryAcquire(versionPath);
        if (versionLock is null)
            return Locked<PublishResult>(channel, version, versionPath);

        // Read under the lock: a build --force that finished just before it was taken has rewritten version.json.
        var metadata = await manager.LoadVersionMetadataAsync(channel, version, ct);
        if (metadata is null)
            return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.notBuilt",
                $"Version {channel}/{version} has no version.json; build it first.", "run: chunkferry build") with { Warnings = warnings };

        S3Client? client = null;
        try
        {
            var (connected, connectError) = ConnectTarget<PublishResult>(profile, sink, warnings, out client);
            if (connectError is not null) return connectError;
            var target = connected!;

            var channelPrefix = ChannelPublisher.RemotePrefix(channel, channelConfig);
            var remotePath = ChannelPublisher.VersionPath(channelPrefix, version);
            var channelJsonPath = ChannelPublisher.Join(channelPrefix, ChannelPublisher.ChannelJsonFileName);

            // Sign (when configured), validate the release and build the ordered plan before touching the target.
            IReadOnlyList<UploadItem> plan;
            try
            {
                plan = await ReleaseUploadPlan.SignAndValidateAsync(versionPath, remotePath, signing, ct);
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or InvalidOperationException or CryptographicException
                                           or JsonException)
            {
                return CannotPublish(ex);
            }
            warnings.AddRange(ChannelPublisher.DescribeSigning(signing, versionPath)
                .Where(n => n.Warning)
                .Select(n => new ServiceWarning(n.Code ?? ChannelPublisher.UnsignedCode, n.ToString())));

            // Update packs from the versions players may have. This reads both versions, so it can take a while.
            ReleaseUpdates updates;
            try
            {
                updates = await UpdatePackPublisher.BuildAsync(manager, channel, version,
                    config.Defaults?.UpdatePacks ?? BuildDefaults.DefaultUpdatePacks, warnings,
                    p is null ? null : (from, done) => p.Report(new OwnerProgress("publish", "updates", (long)(done * 100), 100, $"from {from}")), ct);
                plan = ReleaseUploadPlan.WithUpdatePacks(plan, versionPath, remotePath, updates.Packs);
            }
            catch (FormatException ex)
            {
                return CannotPublish(ex);
            }

            // Resume only the same build; a different build under this version is refused unless forced.
            try
            {
                plan = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, r.Force, ct);
            }
            catch (VersionConflictException ex)
            {
                return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.versionConflict", ex.Message,
                    "publish under a new version, or pass --force") with { Warnings = warnings };
            }
            catch (Exception ex) when (IsStorageFailure(ex, ct))
            {
                return StorageFailed(warnings, "publish.targetUnreachable", $"Could not read the target: {ex.Message}", channel, version);
            }

            try
            {
                await ReleaseUploadPlan.VerifyBundlesAsync(plan, versionPath,
                    p is null ? null : (done, total) => p.Report(new OwnerProgress("publish", "check", done, total, null)), ct);
            }
            catch (FormatException ex)
            {
                return CannotPublish(ex);
            }

            var totalBytes = plan.Sum(i => new FileInfo(i.LocalPath).Length);
            metadata.Status = VersionStatus.Publishing;
            metadata.Publish ??= new PublishInfo();
            metadata.Publish.Profile = profile is null ? null : r.Target.Profile ?? channelConfig.Publish?.Profile;
            metadata.Publish.RemotePath = remotePath;
            metadata.Publish.TotalBytes = totalBytes;
            metadata.Publish.LastUploadAt = UtcNow;
            await manager.SaveVersionMetadataAsync(channel, version, metadata, ct);

            var uploaded = new List<UploadedObject>();
            long channelSequence = 0;
            try
            {
                p?.Report(new OwnerProgress("publish", "bytes", 0, totalBytes, null));
                var bytesDone = 0L;
                await ReleaseUploadPlan.ExecuteAsync(plan, target, r.Force,
                    onStarted: item => p?.Report(new OwnerProgress("publish", "upload", uploaded.Count, plan.Count, item.RemotePath)),
                    onCompleted: done =>
                    {
                        uploaded.Add(done);
                        bytesDone += done.Size;
                        p?.Report(new OwnerProgress("publish", "upload", uploaded.Count, plan.Count, done.Item.RemotePath));
                        p?.Report(new OwnerProgress("publish", "bytes", bytesDone, totalBytes, null));
                    },
                    ct: ct);

                if (!r.SkipChannelJson)
                {
                    var manifestBytes = await File.ReadAllBytesAsync(Path.Combine(versionPath, ReleaseLayout.ManifestFileName), ct);
                    var lastSequence = (await manager.LoadChannelStateAsync(channel, ct))?.ChannelJsonSequence ?? 0;
                    channelSequence = await ChannelPublisher.UpdateChannelJsonAsync(target, channel, channelPrefix, version,
                        ChannelPublisher.ManifestSha256(manifestBytes), lastSequence, metadata.Input.TotalSize,
                        metadata.Input.FileCount, ReleaseMetadata.DecodeManifest(manifestBytes).Requires, signing, UtcNow, updates, ct);
                    // The replaced channel.json has a higher sequence than this workspace ever wrote: it came from elsewhere.
                    if (channelSequence > lastSequence + 1)
                        warnings.Add(new ServiceWarning("publish.unknownLiveVersion",
                            $"The release {channel}/{version} replaces was not published from this workspace, so files it dropped may stay on " +
                            "players' PCs. Keep the workspace's channels folder between builds; to fix this release, restore that folder, " +
                            "then build and publish a new version."));
                }
            }
            catch (Exception ex)
            {
                // channel.json was not written (or failed): the previous version stays live. Whatever went wrong, the
                // version is Failed, so a bare `publish` resumes it.
                metadata.Status = VersionStatus.Failed;
                await manager.SaveVersionMetadataAsync(channel, version, metadata, CancellationToken.None);
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                    return Cancelled<PublishResult>("publish") with { Warnings = warnings };
                var code = ex is UploadFailedException ? "publish.uploadFailed" : "publish.channelJsonFailed";
                return IsStorageFailure(ex, ct)
                    ? StorageFailed(warnings, code, ex.Message, channel, version)
                    : ServiceResult<PublishResult>.Fail(ExitCodes.Failure, code, ex.Message, RerunHint(channel, version)) with { Warnings = warnings };
            }

            var publicUrl = profile?.PublicUrl?.TrimEnd('/');
            var manifestUrl = ManifestUrl(profile, sink, remotePath);
            var channelJsonUrl = sink is not null
                ? sink.PathOf(channelJsonPath)
                : string.IsNullOrEmpty(publicUrl) ? channelJsonPath : $"{publicUrl}/{channelJsonPath}";

            if (!r.SkipChannelJson && profile is not null)
                warnings.AddRange(await PurgeChannelJsonAsync(profile, channelJsonPath));

            await RecordPublishAsync(manager, channel, channelConfig, version, metadata, versionPath, uploaded, manifestUrl,
                live: !r.SkipChannelJson, channelSequence);

            return ServiceResult<PublishResult>.Success(new PublishResult(
                uploaded.Count(u => !u.Skipped),
                uploaded.Count(u => u.Skipped),
                uploaded.Where(u => !u.Skipped).Sum(u => u.Size),
                channelJsonUrl,
                channel,
                version,
                remotePath,
                manifestUrl,
                ChannelJsonUpdated: !r.SkipChannelJson,
                signing.IsSigned,
                [.. signing.KeyIds],
                [.. updates.Packs.Select(u => u.IndexSize + u.DataSize)]), [.. warnings]);
        }
        finally
        {
            client?.Dispose();
        }

        // Rebuilding a version that is already on the CDN makes a different build of it.
        ServiceResult<PublishResult> CannotPublish(Exception ex) =>
            ServiceResult<PublishResult>.Fail(ExitCodes.VerificationFailed, "release.invalid",
                $"{channel}/{version} cannot be published: {ex.Message}",
                metadata?.Publish?.PublishedAt is null
                    ? $"nothing was uploaded; build it again: chunkferry build -c {channel} -v {version} --force"
                    : "nothing was uploaded; build the files again as a new version and publish that") with { Warnings = warnings };
    }

    /// <summary>
    /// Records the outcome locally. Live (channel.json written): the version becomes the channel's current one in
    /// <see cref="ChannelState"/> (and its history entry Live with PublishedAt), the previous one Superseded, and its pending
    /// publish is cleared. Not live (<see cref="PublishRequest.SkipChannelJson"/>): the upload is recorded, the version stays
    /// Staged and pending until a publish writes channel.json.
    /// </summary>
    private async Task RecordPublishAsync(WorkspaceManager manager, string channel, ChannelConfig channelConfig, string version,
        VersionMetadata metadata, string versionPath, List<UploadedObject> uploaded, string? manifestUrl, bool live,
        long channelSequence)
    {
        // Past the point of no return: the target is updated, so the local record is written even if cancelled now.
        var ct = CancellationToken.None;
        var now = UtcNow;
        metadata.Status = live ? VersionStatus.Live : VersionStatus.Staged;
        metadata.Publish!.Files = uploaded.Select(u => new UploadedFile
        {
            LocalPath = Path.GetRelativePath(versionPath, u.Item.LocalPath).Replace(Path.DirectorySeparatorChar, '/'),
            RemoteKey = u.Item.RemotePath,
            ETag = u.ETag,
            Size = u.Size
        }).ToList();
        metadata.Publish.UploadedBytes = uploaded.Sum(u => u.Size);
        metadata.Publish.ManifestUrl = manifestUrl;
        if (live) metadata.Publish.PublishedAt = now;
        await manager.SaveVersionMetadataAsync(channel, version, metadata, ct);
        if (!live) return;

        var state = await manager.LoadChannelStateAsync(channel, ct)
                    ?? new ChannelState { ChannelId = channel, DisplayName = channelConfig.DisplayName };
        if (state.Current is { } previous && previous.Version != version)
        {
            var previousMetadata = await manager.LoadVersionMetadataAsync(channel, previous.Version, ct);
            if (previousMetadata is not null)
            {
                previousMetadata.Status = VersionStatus.Superseded;
                await manager.SaveVersionMetadataAsync(channel, previous.Version, previousMetadata, ct);
            }
            foreach (var entry in state.History.Where(h => h.Version == previous.Version && h.Status == VersionStatus.Live))
                entry.Status = VersionStatus.Superseded;
        }

        var history = state.History.FirstOrDefault(h => h.Version == version);
        if (history is null)
        {
            history = new VersionHistoryEntry
            {
                Version = version,
                BuiltAt = metadata.Build.BuiltAt,
                FileCount = metadata.Input.FileCount,
                TotalSize = metadata.Input.TotalSize
            };
            state.History.Insert(0, history);
        }
        history.Status = VersionStatus.Live;
        history.PublishedAt = now;
        state.Current = new CurrentVersionInfo { Version = version, PublishedAt = now, ManifestUrl = manifestUrl };
        state.ChannelJsonSequence = channelSequence;
        await manager.SaveChannelStateAsync(channel, state, ct);

        var workspaceState = await manager.LoadStateAsync(ct);
        workspaceState.PendingPublish.RemoveAll(x => x.Channel == channel && x.Version == version);
        RecordOperation(workspaceState, "publish", channel, version, now);
        await manager.SaveStateAsync(workspaceState, ct);
    }

    /// <summary>Purges channel.json from the CDN when the profile asks for it; problems are warnings (the publish succeeded).</summary>
    private async Task<IReadOnlyList<ServiceWarning>> PurgeChannelJsonAsync(PublishProfile profile, string channelJsonPath)
    {
        if (profile.Cdn is not { AutoPurge: true } cdn) return [];
        if (string.IsNullOrEmpty(cdn.ZoneId))
            return [new ServiceWarning("cdn.purgeSkipped", "CDN auto-purge is enabled but no zone id is configured; channel.json may be served stale until it expires.")];

        var token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN");
        if (string.IsNullOrEmpty(token)) token = _credentials.Load().Credentials?.CloudflareToken;
        if (string.IsNullOrEmpty(token))
            return [new ServiceWarning("cdn.purgeSkipped", "CDN purge skipped: no Cloudflare API token (set CLOUDFLARE_API_TOKEN).")];

        try
        {
            using var purge = new CloudflarePurgeClient(cdn.ZoneId, token);
            var result = await purge.PurgeUrlsAsync([$"{profile.PublicUrl?.TrimEnd('/')}/{channelJsonPath}"]);
            return result.Success ? [] : [new ServiceWarning("cdn.purgeFailed", $"CDN purge failed: {string.Join(", ", result.Errors)}")];
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
        {
            return [new ServiceWarning("cdn.purgeFailed", $"CDN purge failed: {ex.Message}")];
        }
    }

    /// <summary>
    /// The default publish target: the newest Staged, Failed or Publishing version newer than the live one, so an
    /// interrupted publish is resumed rather than skipped; ties go to the newest folder. Never moves the channel
    /// backwards: older candidates are returned in <c>OlderThanLive</c>. "Newer" is by BuiltAt, else by folder order;
    /// with neither (the live version has no local folder) the candidate is not taken.
    /// </summary>
    private static async Task<(string? Version, string? Live, List<string> OlderThanLive)> DefaultPublishCandidateAsync(
        WorkspaceManager manager, string channel, CancellationToken ct)
    {
        var ordered = manager.GetVersions(channel).ToList();
        var state = await manager.LoadChannelStateAsync(channel, ct);
        var live = state?.Current?.Version;
        DateTime? liveBuiltAt = null;
        if (live is not null)
        {
            var liveMetadata = ordered.Contains(live) ? await manager.LoadVersionMetadataAsync(channel, live, ct) : null;
            var historyBuiltAt = state!.History.FirstOrDefault(h => h.Version == live)?.BuiltAt;
            liveBuiltAt = liveMetadata is { Build.BuiltAt: var b } && b != default ? b
                : historyBuiltAt is { } h && h != default ? h : null;
        }
        var liveIndex = live is null ? -1 : ordered.IndexOf(live);

        string? newest = null;
        var newestAt = DateTime.MinValue;
        var olderThanLive = new List<string>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var version = ordered[i];
            var metadata = await manager.LoadVersionMetadataAsync(channel, version, ct);
            if (metadata is not { Status: VersionStatus.Staged or VersionStatus.Failed or VersionStatus.Publishing }) continue;
            if (live is not null)
            {
                var builtAt = metadata.Build.BuiltAt;
                var newer = version != live && (liveBuiltAt is { } liveAt && builtAt != default
                    ? builtAt > liveAt
                    : liveIndex >= 0 && i < liveIndex);
                if (!newer)
                {
                    olderThanLive.Add(version);
                    continue;
                }
            }
            if (newest is null || metadata.Build.BuiltAt > newestAt) (newest, newestAt) = (version, metadata.Build.BuiltAt);
        }
        return (newest, live, olderThanLive);
    }

    /// <summary>A storage failure, not the caller's cancellation: HTTP, I/O, or a timeout surfacing as a cancellation.</summary>
    private static bool IsStorageFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or IOException or UnauthorizedAccessException or UnsafeManifestPathException
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static ServiceResult<PublishResult> StorageFailed(List<ServiceWarning> warnings, string code, string message,
        string channel, string version) =>
        ServiceResult<PublishResult>.Fail(ExitCodes.Network, code, message, RerunHint(channel, version)) with { Warnings = warnings };

    private static string RerunHint(string channel, string version) =>
        $"re-run: chunkferry publish -c {channel} -v {version} (objects already uploaded are skipped; channel.json still points at the previous version)";

    #endregion

    #region promote

    public async Task<ServiceResult<PromoteResult>> PromoteAsync(PromoteRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        var (manager, config, openError) = await WorkspaceService.OpenAsync<PromoteResult>(r.WorkspacePath, ct);
        if (openError is not null) return openError;

        if (!config!.Channels.ContainsKey(r.FromChannel)) return ChannelNotFound<PromoteResult>(r.FromChannel, config);
        if (!config.Channels.TryGetValue(r.ToChannel, out var toConfig)) return ChannelNotFound<PromoteResult>(r.ToChannel, config);
        if (!ReleaseValidator.IsValidVersion(r.Version) || !manager!.VersionExists(r.FromChannel, r.Version))
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Usage, "promote.versionNotFound", $"Version not found: {r.FromChannel}/{r.Version}");
        var newVersion = string.IsNullOrWhiteSpace(r.As) ? r.Version : r.As.Trim();
        if (!ReleaseValidator.IsValidVersion(newVersion))
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Usage, "promote.versionInvalid",
                $"Invalid version '{newVersion}' (it must be a single path segment).");
        if (r.FromChannel == r.ToChannel && newVersion == r.Version)
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Usage, "promote.sameVersion", "Source and target are the same version.");

        var sourcePath = manager.GetVersionPath(r.FromChannel, r.Version);
        var targetPath = manager.GetVersionPath(r.ToChannel, newVersion);
        if (!File.Exists(manager.GetManifestPath(r.FromChannel, r.Version)))
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.notBuilt",
                $"{r.FromChannel}/{r.Version} has no manifest.json.zst (an incomplete build).");
        var replaced = manager.VersionExists(r.ToChannel, newVersion);
        try
        {
            // The live version is what players run: replacing its folder (even with --force) and publishing it would
            // change a release under clients that already installed it.
            if ((await manager.LoadChannelStateAsync(r.ToChannel, ct))?.Current?.Version == newVersion)
                return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.targetLive",
                    $"{r.ToChannel}/{newVersion} is the live version of {r.ToChannel}; it cannot be replaced.",
                    "publish a new version instead (promote --as <new version>), or roll the channel back first (chunkferry rollback)");
            if (replaced && !r.Force)
                return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.targetExists",
                    $"Version {newVersion} already exists in {r.ToChannel}.", "pass --force to replace it");

            var sourceMetadata = await manager.LoadVersionMetadataAsync(r.FromChannel, r.Version, ct);
            if (sourceMetadata is null)
                return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.notBuilt",
                    $"{r.FromChannel}/{r.Version} has no version.json.");

            // Neither version may change while it is copied: a build or publish of either holds its folder's lock.
            using var sourceLock = BuildLock.TryAcquire(sourcePath);
            if (sourceLock is null) return Locked<PromoteResult>(r.FromChannel, r.Version, sourcePath);
            using var targetLock = BuildLock.TryAcquire(targetPath);
            if (targetLock is null) return Locked<PromoteResult>(r.ToChannel, newVersion, targetPath);
            // The copy is made and renamed in a staging folder beside the channel's versions, then moved in: a copy that
            // fails leaves a replaced (--force) target as it was.
            var staging = Path.Combine(manager.GetChannelPath(r.ToChannel), $".promote-{Guid.NewGuid():N}");
            try
            {
                await CopyTreeAsync(sourcePath, staging, ct);
                await UpdateManifestVersionAsync(Path.Combine(staging, Path.GetFileName(manager.GetManifestPath(r.ToChannel, newVersion))),
                    newVersion, ct);
                ReplaceVersionContents(staging, targetPath);
            }
            catch when (!replaced)
            {
                targetLock.Dispose();
                TryDeleteDirectory(targetPath);
                throw;
            }
            finally
            {
                TryDeleteDirectory(staging);
            }

            var now = UtcNow;
            var metadata = new VersionMetadata
            {
                Version = newVersion,
                Channel = r.ToChannel,
                Build = sourceMetadata.Build,
                Input = sourceMetadata.Input,
                Output = sourceMetadata.Output,
                Chunking = sourceMetadata.Chunking,
                Status = VersionStatus.Staged,
                Comparison = sourceMetadata.Comparison,
                Notes = sourceMetadata.Notes,
                Tags = sourceMetadata.Tags,
                BasedOn = sourceMetadata.BasedOn,
                PromotedFrom = new PromotedFromInfo
                {
                    SourceChannel = r.FromChannel,
                    SourceVersion = r.Version,
                    PromotedAt = now,
                    PromotedBy = Environment.MachineName
                },
                FileOverrides = sourceMetadata.FileOverrides
            };
            await manager.SaveVersionMetadataAsync(r.ToChannel, newVersion, metadata, CancellationToken.None);

            var state = await manager.LoadChannelStateAsync(r.ToChannel, CancellationToken.None)
                        ?? new ChannelState { ChannelId = r.ToChannel, DisplayName = toConfig.DisplayName };
            state.History.RemoveAll(h => h.Version == newVersion);
            state.History.Insert(0, new VersionHistoryEntry
            {
                Version = newVersion,
                Status = VersionStatus.Staged,
                BuiltAt = sourceMetadata.Build.BuiltAt,
                FileCount = sourceMetadata.Input.FileCount,
                TotalSize = sourceMetadata.Input.TotalSize
            });
            await manager.SaveChannelStateAsync(r.ToChannel, state, CancellationToken.None);

            var workspaceState = await manager.LoadStateAsync(CancellationToken.None);
            workspaceState.PendingPublish.RemoveAll(x => x.Channel == r.ToChannel);
            workspaceState.PendingPublish.Add(new PendingPublishInfo { Channel = r.ToChannel, Version = newVersion, StagedAt = now });
            RecordOperation(workspaceState, "promote", r.ToChannel, newVersion, now);
            await manager.SaveStateAsync(workspaceState, CancellationToken.None);

            var live = state.Current?.Version;
            var left = live is null ? null : await FilesLeftAsync(manager, r.ToChannel, live,
                await TryReadManifestAsync(manager.GetManifestPath(r.ToChannel, newVersion)));
            return ServiceResult<PromoteResult>.Success(new PromoteResult(newVersion, r.ToChannel, r.FromChannel, r.Version, replaced),
                left is null ? [] : [new ServiceWarning("promote.filesLeft",
                    $"{left} in the live {r.ToChannel}/{live} but not in {r.ToChannel}/{newVersion}; publishing it leaves them on " +
                    $"players' PCs. To delete them, build the same files in {r.ToChannel} as a new version and publish that instead.")]);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled<PromoteResult>("promote");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return ServiceResult<PromoteResult>.Fail(ExitCodes.VerificationFailed, "release.invalid",
                $"{r.FromChannel}/{r.Version} cannot be promoted: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.io", ex.Message);
        }
    }

    /// <summary>
    /// Replaces the target folder's contents with the staged copy (bundles, chunks.bin.zst, manifest.json.zst and its .sig), keeping
    /// the target's build lock, as a rename swap: the target's entries move aside to a backup folder beside it, the staged
    /// entries move in, then the backup is deleted. If a move in fails, what moved in is removed and the backup moved back,
    /// so a forced promote never leaves a half-replaced version. Leftovers of an earlier target build go with the backup:
    /// a stale bundle would make publish reject the folder. Staging and backup are on the same volume, so moves are renames.
    /// </summary>
    /// <param name="moveIn">Moves one staged entry into the target (a test seam for a failing move).</param>
    internal static void ReplaceVersionContents(string staging, string targetDir, Action<string, string>? moveIn = null,
        Action<string, string>? moveAside = null)
    {
        moveIn ??= MoveEntry;
        moveAside ??= MoveEntry;
        var backup = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(targetDir))!,
            $".promote-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(backup);
        var movedIn = new List<string>();
        try
        {
            MoveEntries(targetDir, backup, moveAside);
            MoveEntries(staging, targetDir, (from, to) =>
            {
                moveIn(from, to);
                movedIn.Add(to);
            });
        }
        catch
        {
            // Only what came from staging is removed: a move aside that failed part way leaves target entries in place.
            foreach (var entry in movedIn)
                if (File.Exists(entry)) File.Delete(entry);
                else if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            MoveEntries(backup, targetDir, MoveEntry);
            TryDeleteDirectory(backup);
            throw;
        }

        TryDeleteDirectory(backup);
    }

    /// <summary>A folder's files and directories, without the build lock.</summary>
    private static IEnumerable<string> Entries(string dir) =>
        Directory.GetFileSystemEntries(dir).Where(e => Path.GetFileName(e) != BuildLockFileName).ToList();

    private static void MoveEntries(string from, string to, Action<string, string> move)
    {
        foreach (var entry in Entries(from))
            move(entry, Path.Combine(to, Path.GetFileName(entry)));
    }

    private static void MoveEntry(string from, string to)
    {
        if (File.Exists(from)) File.Move(from, to);
        else Directory.Move(from, to);
    }

    /// <summary>Copies a version folder, without its build lock.</summary>
    private static async Task CopyTreeAsync(string from, string to, CancellationToken ct)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(file) == BuildLockFileName) continue;
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(from))
            await CopyTreeAsync(dir, Path.Combine(to, Path.GetFileName(dir)), ct);
    }

    private const string BuildLockFileName = ".build.lock";

    /// <summary>
    /// Rewrites only <c>Version</c> in a copied release's manifest. <c>chunks.bin.zst</c> and the bundles are pinned by
    /// size/SHA-256 and do not mention the version, so they stay valid. A rewrite deletes the now-stale
    /// <c>manifest.json.zst.sig</c>; publish signs the rewritten manifest again.
    /// </summary>
    internal static async Task UpdateManifestVersionAsync(string manifestPath, string newVersion, CancellationToken ct = default)
    {
        if (!File.Exists(manifestPath))
            return;

        var manifest = ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(manifestPath, ct));
        if (manifest.Version == newVersion)
            return;

        var renamed = manifest with { Version = newVersion };
        ReleaseValidator.Validate(renamed);

        var tempPath = manifestPath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, ReleaseMetadata.EncodeManifest(renamed), ct);

        File.Move(tempPath, manifestPath, overwrite: true);
        File.Delete(manifestPath + SignatureEnvelope.SignatureSuffix);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    #endregion

    #region rollback

    /// <summary>
    /// Re-points the channel at an earlier published version by uploading a newly built and signed <c>channel.json</c>
    /// (<c>.sig</c> first). Nothing else is uploaded and nothing remote is deleted.
    /// </summary>
    /// <remarks>
    /// Before anything is written, the target's <c>manifest.json.zst</c> must still be on the remote (<c>rollback.notOnRemote</c>)
    /// and, when the workspace signs, carry a trusted signature (<c>rollback.targetNotTrusted</c>), or clients that require
    /// signatures would refuse it. Clients accept a channel naming an older version than the installed one
    /// (docs/signing-and-keys.md, "Rollback by replay"); the new channel.json's <c>updatedAt</c> is the rollback time.
    /// </remarks>
    public async Task<ServiceResult<RollbackResult>> RollbackAsync(RollbackRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(r.Target);
        var (manager, config, openError) = await WorkspaceService.OpenAsync<RollbackResult>(r.WorkspacePath, ct);
        if (openError is not null) return openError;

        var channel = string.IsNullOrWhiteSpace(r.Channel) ? manager!.GetDefaultChannelId() : r.Channel;
        if (channel is null || !config!.Channels.TryGetValue(channel, out var channelConfig))
            return ChannelNotFound<RollbackResult>(channel, config!);

        S3Client? client = null;
        try
        {
            var state = await manager!.LoadChannelStateAsync(channel, ct);
            var from = state?.Current?.Version;
            if (state is null || from is null)
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.noPrevious",
                    $"Nothing is live on the {channel} channel, so there is nothing to roll back.", "publish a version first: chunkferry publish");

            var to = string.IsNullOrWhiteSpace(r.ToVersion) ? PreviousPublished(state.History, from) : r.ToVersion.Trim();
            if (to is null)
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.noPrevious",
                    $"The {channel} channel has no earlier published version to roll back to ({from} is live).");
            var entry = state.History.FirstOrDefault(h => h.Version == to);
            if (entry is null || !WasPublished(entry) || !ReleaseValidator.IsValidVersion(to))
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.unknownVersion",
                    $"Version {to} was never published to the {channel} channel.", "list the channel's versions with: chunkferry status");
            if (to == from)
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.alreadyLive", $"{channel}/{to} is already live.");

            var (profile, sink, destinationError) = ResolveDestination<RollbackResult>("rollback", r.Target, channel, channelConfig, config);
            if (destinationError is not null) return destinationError;

            var warnings = new List<ServiceWarning>();
            var (keys, keyError) = ResolveSigning<RollbackResult>(config, manager.WorkspacePath, r.SigningKeyPath, warnings);
            if (keyError is not null) return keyError;
            using var signing = keys!;
            if (!signing.IsSigned)
                warnings.Add(new ServiceWarning(ChannelPublisher.UnsignedCode,
                    "channel.json is unsigned: no signing key is configured, so clients that require signatures will refuse it."));

            // The target version folder (when it is still here) is ours until the rollback is recorded.
            var versionPath = manager.GetVersionPath(channel, to);
            var hasLocalFolder = manager.VersionExists(channel, to);
            using var versionLock = hasLocalFolder ? BuildLock.TryAcquire(versionPath) : null;
            if (hasLocalFolder && versionLock is null)
                return Locked<RollbackResult>(channel, to, versionPath);
            var metadata = await manager.LoadVersionMetadataAsync(channel, to, ct);

            var (connected, connectError) = ConnectTarget<RollbackResult>(profile, sink, warnings, out client);
            if (connectError is not null) return connectError;
            var target = connected!;

            var channelPrefix = ChannelPublisher.RemotePrefix(channel, channelConfig);
            var remotePath = ChannelPublisher.VersionPath(channelPrefix, to);
            var manifestPath = ChannelPublisher.Join(remotePath, ReleaseLayout.ManifestFileName);
            string manifestSha256;
            ReleaseManifest manifest;
            var updates = ReleaseUpdates.None;
            try
            {
                // channel.json binds the manifest bytes clients will fetch: hash the same bytes the signature was checked on.
                var (checkError, remoteManifest) = await CheckRollbackTargetAsync(target, channel, to, manifestPath, signing, ct);
                if (checkError is not null) return checkError with { Warnings = warnings };
                manifestSha256 = ChannelPublisher.ManifestSha256(remoteManifest);
                manifest = ReleaseMetadata.DecodeManifest(remoteManifest);
                if (hasLocalFolder)
                    updates = await UpdatePackPublisher.FindPublishedAsync(manager, channel, to, manifestSha256, target, remotePath, ct);
            }
            catch (Exception ex) when (IsStorageFailure(ex, ct))
            {
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Network, "rollback.targetUnreachable",
                    $"Could not read the target: {ex.Message}") with { Warnings = warnings };
            }
            catch (InvalidReleaseException ex)
            {
                return ServiceResult<RollbackResult>.Fail(ExitCodes.VerificationFailed, "release.invalid",
                    $"The release {channel}/{to} on the remote cannot be read: {ex.Message}", "channel.json was not changed") with { Warnings = warnings };
            }

            if (await FilesLeftAsync(manager, channel, from, manifest) is { } left)
                warnings.Add(new ServiceWarning(RollbackFilesLeftCode,
                    $"{left} in {channel}/{from} but not in {channel}/{to}; a rollback leaves them on players' PCs. " +
                    $"To delete them, publish the files of {to} as a new version instead."));

            if (r.DryRun)
                return ServiceResult<RollbackResult>.Success(new RollbackResult(channel, from, to), [.. warnings]);

            var now = UtcNow;
            var rerunHint = $"re-run: chunkferry rollback --to {to}; until channel.json is replaced clients keep {from}";
            long channelSequence;
            try
            {
                channelSequence = await ChannelPublisher.UpdateChannelJsonAsync(target, channel, channelPrefix, to, manifestSha256,
                    state.ChannelJsonSequence, metadata?.Input.TotalSize ?? entry.TotalSize,
                    metadata?.Input.FileCount ?? entry.FileCount, manifest.Requires, signing, now, updates, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Cancelled, "cancelled",
                    "The rollback was cancelled while channel.json was being uploaded.", rerunHint) with { Warnings = warnings };
            }
            catch (Exception ex) when (IsStorageFailure(ex, ct))
            {
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Network, "rollback.channelJsonFailed", ex.Message, rerunHint)
                    with { Warnings = warnings };
            }

            // channel.json now points at the target: from here a failure is local bookkeeping only.
            if (profile is not null)
                warnings.AddRange(await PurgeChannelJsonAsync(profile, ChannelPublisher.Join(channelPrefix, ChannelPublisher.ChannelJsonFileName)));

            try
            {
                await RecordRollbackAsync(manager, channel, from, to, metadata, ManifestUrl(profile, sink, remotePath), now,
                    channelSequence);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.stateNotRecorded",
                    $"channel.json now points at {channel}/{to}, but the local workspace state could not be updated: {ex.Message}",
                    $"the local state is stale (it may still show {from} as live); re-run: chunkferry rollback --to {to} to reconcile it")
                    with { Warnings = warnings };
            }
            return ServiceResult<RollbackResult>.Success(new RollbackResult(channel, from, to), [.. warnings]);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled<RollbackResult>("rollback");
        }
        catch (JsonException ex)
        {
            return ServiceResult<RollbackResult>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"A workspace state file in '{manager!.WorkspacePath}' is not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "workspace.io", ex.Message);
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>A history entry that went live on the channel at some point.</summary>
    private static bool WasPublished(VersionHistoryEntry entry) => entry.PublishedAt is not null;

    /// <summary>
    /// The default rollback target: the first published entry below the live one in the history (newest first) that was not
    /// itself rolled back from. Null when there is none.
    /// </summary>
    private static string? PreviousPublished(List<VersionHistoryEntry> history, string live)
    {
        var index = history.FindIndex(h => h.Version == live);
        return history.Skip(index + 1)
            .FirstOrDefault(h => h.Version != live && h.Status != VersionStatus.RolledBack && WasPublished(h))?.Version;
    }

    /// <summary>
    /// The target's manifest.json.zst must be on the remote; when the workspace signs, its manifest.json.zst.sig must verify
    /// with the trusted keys, or clients that require signatures would refuse the release channel.json points at.
    /// </summary>
    private static async Task<(ServiceResult<RollbackResult>? Error, byte[] Manifest)> CheckRollbackTargetAsync(IUploadTarget target, string channel,
        string version, string manifestPath, SigningKeySet signing, CancellationToken ct)
    {
        var notOnRemote = ServiceResult<RollbackResult>.Fail(ExitCodes.Failure, "rollback.notOnRemote",
            $"{channel}/{version} is not on the remote any more ({manifestPath} is missing).",
            "publish it again (chunkferry publish -v <version>), or roll back to another version");
        var manifest = await target.ReadAsync(manifestPath, ReleaseUploadPlan.MaxManifestSize, ct);
        if (manifest is null) return (notOnRemote, []);
        if (!signing.IsSigned) return (null, manifest);

        var signature = await target.ReadAsync(manifestPath + SignatureEnvelope.SignatureSuffix, SignatureEnvelope.MaxBytes, ct);
        var reason = signature is null ? "has no manifest.json.zst.sig" : null;
        if (signature is not null)
        {
            try
            {
                SignatureEnvelopeVerifier.Verify(manifest, signature, signing.TrustedKeys);
            }
            catch (ManifestSignatureException ex)
            {
                reason = $"has a manifest.json.zst.sig that does not verify with the trusted keys ({ex.Message})";
            }
        }
        return reason is null
            ? (null, manifest)
            : (ServiceResult<RollbackResult>.Fail(ExitCodes.VerificationFailed, "rollback.targetNotTrusted",
                $"{channel}/{version} on the remote {reason}: clients that require signatures would refuse it, so channel.json was not changed.",
                "publish it again to sign it with the current keys (chunkferry publish -v <version>); that also makes it live"), manifest);
    }

    /// <summary>
    /// Records the rollback locally: the target's history entry and version.json become Live (PublishedAt = now: when it
    /// went live again), the version rolled back from becomes RolledBack, Current points at the target, and the operation is
    /// logged. Written even if cancelled now: channel.json is already replaced.
    /// </summary>
    /// <remarks>
    /// The version.json statuses are written before the channel state: until the state says the target is current, a
    /// re-run of <c>rollback --to</c> takes the full path again and rewrites all of them (<c>rollback.stateNotRecorded</c>).
    /// </remarks>
    private static async Task RecordRollbackAsync(WorkspaceManager manager, string channel, string from, string to,
        VersionMetadata? metadata, string? manifestUrl, DateTime now, long channelSequence)
    {
        var ct = CancellationToken.None;
        if (metadata is not null)
        {
            metadata.Status = VersionStatus.Live;
            if (metadata.Publish is not null) metadata.Publish.PublishedAt = now;
            await manager.SaveVersionMetadataAsync(channel, to, metadata, ct);
        }
        if (await manager.LoadVersionMetadataAsync(channel, from, ct) is { } fromMetadata)
        {
            fromMetadata.Status = VersionStatus.RolledBack;
            await manager.SaveVersionMetadataAsync(channel, from, fromMetadata, ct);
        }

        var state = (await manager.LoadChannelStateAsync(channel, ct))!;
        foreach (var h in state.History)
        {
            if (h.Version == to)
            {
                h.Status = VersionStatus.Live;
                h.PublishedAt = now;
            }
            else if (h.Version == from) h.Status = VersionStatus.RolledBack;
            else if (h.Status == VersionStatus.Live) h.Status = VersionStatus.Superseded;
        }
        state.Current = new CurrentVersionInfo { Version = to, PublishedAt = now, ManifestUrl = metadata?.Publish?.ManifestUrl ?? manifestUrl };
        state.ChannelJsonSequence = channelSequence;
        await manager.SaveChannelStateAsync(channel, state, ct);

        var workspaceState = await manager.LoadStateAsync(ct);
        RecordOperation(workspaceState, "rollback", channel, to, now);
        await manager.SaveStateAsync(workspaceState, ct);
    }

    #endregion

    #region shared

    /// <summary>Warning code: a rollback leaves files of the version it replaces on players' PCs.</summary>
    internal const string RollbackFilesLeftCode = "rollback.filesLeft";

    /// <summary>
    /// The start of a warning ("3 files are", with examples) about files of the live version that <paramref name="next"/>
    /// neither has nor deletes, so clients leave them. Null when there are none or a manifest is not available.
    /// </summary>
    private static async Task<string?> FilesLeftAsync(WorkspaceManager manager, string channel, string live, ReleaseManifest? next)
    {
        if (next is null || !ReleaseValidator.IsValidVersion(live)
            || await TryReadManifestAsync(manager.GetManifestPath(channel, live)) is not { } current) return null;
        var listed = next.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = current.Files.Where(f => f.Strategy != UpdateStrategy.Delete && !listed.Contains(f.Path)).Select(f => f.Path).ToList();
        if (left.Count == 0) return null;
        const int examples = 3;
        var more = left.Count > examples ? $" and {left.Count - examples} more" : "";
        return $"{left.Count} {(left.Count == 1 ? "file" : "files")} ({string.Join(", ", left.Take(examples))}{more}) " +
               $"{(left.Count == 1 ? "is" : "are")}";
    }

    /// <summary>A local manifest, or null: it is only read to warn.</summary>
    private static async Task<ReleaseManifest?> TryReadManifestAsync(string path)
    {
        try
        {
            return ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where an upload goes: a folder (<see cref="PublishTarget.Directory"/>) or a publish profile (S3; the request's, else
    /// the channel's). Nothing is opened yet; <see cref="ConnectTarget{T}"/> resolves credentials.
    /// </summary>
    private static (PublishProfile? Profile, LocalDirectorySink? Sink, ServiceResult<T>? Error) ResolveDestination<T>(string operation,
        PublishTarget target, string channel, ChannelConfig channelConfig, WorkspaceConfig config)
    {
        if (target.Directory is not null)
        {
            if (string.IsNullOrWhiteSpace(target.Directory))
                return (null, null, ServiceResult<T>.Fail(ExitCodes.Usage, $"{operation}.targetInvalid", "dir: needs a folder path."));
            try
            {
                return (null, new LocalDirectorySink(target.Directory), null);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return (null, null, ServiceResult<T>.Fail(ExitCodes.Usage, $"{operation}.targetInvalid",
                    $"Invalid target folder '{target.Directory}': {ex.Message}"));
            }
        }

        var profileName = target.Profile ?? channelConfig.Publish?.Profile;
        if (string.IsNullOrEmpty(profileName) || !config.PublishProfiles.TryGetValue(profileName, out var profile))
            return (null, null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, $"{operation}.profileMissing",
                profileName is null
                    ? $"The {channel} channel has no publish profile."
                    : $"Publish profile '{profileName}' is not in the workspace config.",
                "configure storage with: chunkferry init"));
        return (profile, null, null);
    }

    /// <summary>
    /// Opens the destination: the folder sink as is, or an S3 client for the profile with credentials from the store
    /// (<c>credentials.missing</c>, <see cref="ExitCodes.NotConfigured"/>, when there are none). The caller disposes
    /// <paramref name="client"/>.
    /// </summary>
    private (IUploadTarget? Target, ServiceResult<T>? Error) ConnectTarget<T>(PublishProfile? profile, LocalDirectorySink? sink,
        List<ServiceWarning> warnings, out S3Client? client)
    {
        client = null;
        if (sink is not null) return (sink, null);
        if (_profileTarget is not null) return (_profileTarget(profile!), null);

        var s3 = ProfileCredentials.Resolve(profile!, _credentials, out var load);
        warnings.AddRange(load.Warnings.Select(w => new ServiceWarning("credentials.warning", w)));
        if (s3?.IsComplete != true)
            return (null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, "credentials.missing",
                load.Error ?? $"No S3 credentials found ({_credentials.Description}).", CredentialsHint) with { Warnings = warnings });
        client = new S3Client(s3);
        return (new ReleaseUploadPlan.S3Target(client), null);
    }

    /// <summary>The public URL (or, for a folder target, path) of a version's manifest.json.zst; null without a public URL.</summary>
    private static string? ManifestUrl(PublishProfile? profile, LocalDirectorySink? sink, string remoteVersionPath)
    {
        if (sink is not null) return sink.PathOf(ChannelPublisher.Join(remoteVersionPath, ReleaseLayout.ManifestFileName));
        var publicUrl = profile?.PublicUrl?.TrimEnd('/');
        return string.IsNullOrEmpty(publicUrl) ? null : $"{publicUrl}/{remoteVersionPath}/{ReleaseLayout.ManifestFileName}";
    }

    /// <summary>
    /// The signing keys for a build or publish. A configured key that cannot be loaded is <c>signing.keyUnavailable</c>
    /// (<see cref="ExitCodes.NotConfigured"/>); key file warnings (Unix mode wider than 0600) become warnings.
    /// </summary>
    private static (SigningKeySet? Keys, ServiceResult<T>? Error) ResolveSigning<T>(WorkspaceConfig config, string workspaceRoot,
        string? keyPathOverride, List<ServiceWarning> warnings)
    {
        var keyWarnings = new StringWriter();
        try
        {
            var overridePath = string.IsNullOrWhiteSpace(keyPathOverride) ? null : Path.GetFullPath(keyPathOverride);
            var keys = WorkspaceSigning.ResolveKeys(config, workspaceRoot, keyWarnings, overridePath);
            return (keys, null);
        }
        catch (WorkspaceException ex)
        {
            return (null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, "signing.keyUnavailable", ex.Message, KeyHint));
        }
        finally
        {
            foreach (var line in keyWarnings.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                warnings.Add(new ServiceWarning("signing.keyPermissions", line.StartsWith("warning: ", StringComparison.Ordinal) ? line[9..] : line));
        }
    }

    private static void RecordOperation(WorkspaceState state, string type, string channel, string version, DateTime now)
    {
        state.RecentOperations.Insert(0, new RecentOperationInfo
        {
            Type = type,
            Channel = channel,
            Version = version,
            Timestamp = now,
            Status = "success"
        });
        if (state.RecentOperations.Count > 20)
            state.RecentOperations = state.RecentOperations.Take(20).ToList();
    }

    private static ServiceResult<T> ChannelNotFound<T>(string? channel, WorkspaceConfig config) =>
        ServiceResult<T>.Fail(ExitCodes.Usage, "workspace.channelNotFound",
            channel is null
                ? "The workspace has no channels."
                : $"Channel not found: {channel} (channels: {string.Join(", ", config.Channels.Keys)}).");

    private static ServiceResult<T> Locked<T>(string channel, string version, string versionPath)
    {
        var holder = BuildLock.GetLockHolder(versionPath);
        return ServiceResult<T>.Fail(ExitCodes.Failure, "release.locked",
            holder is null
                ? $"{channel}/{version} is being built or published by another process."
                : $"{channel}/{version} is being built or published by another process ({holder.MachineName}, PID {holder.ProcessId}).",
            "wait for it to finish; a lock left by a crashed process expires after 4 hours");
    }

    private static ServiceResult<T> Cancelled<T>(string operation) =>
        ServiceResult<T>.Fail(ExitCodes.Cancelled, "cancelled", $"The {operation} was cancelled.");

    #endregion
}
