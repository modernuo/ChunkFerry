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
/// <c>build</c>, <c>publish</c>, <c>promote</c> and <c>republish</c>. Never prints or prompts. Exit codes: missing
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
        catch (PrivateKeyInSourceException ex)
        {
            return ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "build.privateKeyInSource", ex.Message,
                "move them out of the source folder; if the game itself needs them, build with --allow-private-keys");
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
        AllowPrivateKeys = r.AllowPrivateKeys,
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
                        $"chunkferry publish -c {channel} -v <version>; to give players an earlier release again, use chunkferry republish");
                version = candidate;
            }
            if (version is null)
                return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.nothingStaged",
                    $"The {channel} channel has no staged version to publish.", "run: chunkferry build");
            // Also when it was rebuilt since: versions only go forward.
            var state = await manager!.LoadChannelStateAsync(channel, ct);
            if (state?.Current?.Version is { } current && current != version && state.WasPublished(version))
                return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.wasLive",
                    $"{channel}/{version} was live before, and {current} is live now. Versions only go forward, so it cannot be published again.",
                    $"to give players its files again, publish them as a new version: chunkferry republish {version} -c {channel} --as <new version>");
            if (!ReleaseValidator.IsValidVersion(version) || !manager.VersionExists(channel, version))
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
        ChannelConfig channelConfig, string version, PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct,
        bool bundlesChecked = false)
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
                if (metadata.RepublishedFrom is { } original)
                    plan = ReleaseUploadPlan.WithCopySource(plan, ChannelPublisher.VersionPath(channelPrefix, original));
                plan = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, r.Force, ct);
            }
            catch (VersionConflictException ex)
            {
                return ServiceResult<PublishResult>.Fail(ExitCodes.Failure, "publish.versionConflict", ex.Message,
                    "publish under a new version, or pass --force") with { Warnings = warnings };
            }
            catch (Exception ex) when (IsStorageFailure(ex, ct))
            {
                return ServiceResult<PublishResult>.Fail(ExitCodes.Network, "publish.targetUnreachable",
                    $"Could not read the target: {ex.Message}", RerunHint(channel, version, r)) with { Warnings = warnings };
            }

            try
            {
                if (!bundlesChecked) await ReleaseUploadPlan.VerifyBundlesAsync(plan, versionPath, CheckProgress(p), ct);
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
            var notCopied = new List<string>();
            long channelSequence = 0;
            string? manifestSha256 = null;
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
                    onCopyFailed: (item, problem) => notCopied.Add($"{item.CopyFrom}: {problem}"),
                    ct: ct);
                if (notCopied.Count > 0)
                    warnings.Add(new ServiceWarning("publish.copyFailed",
                        $"{notCopied.Count} bundle(s) could not be copied on the remote and were uploaded from this PC instead. First problem: {notCopied[0]}"));

                if (!r.SkipChannelJson)
                {
                    var manifestBytes = await File.ReadAllBytesAsync(Path.Combine(versionPath, ReleaseLayout.ManifestFileName), ct);
                    manifestSha256 = ChannelPublisher.ManifestSha256(manifestBytes);
                    var lastSequence = (await manager.LoadChannelStateAsync(channel, ct))?.ChannelJsonSequence ?? 0;
                    channelSequence = await ChannelPublisher.UpdateChannelJsonAsync(target, channel, channelPrefix, version,
                        manifestSha256, lastSequence, metadata.Input.TotalSize,
                        metadata.Input.FileCount, ReleaseMetadata.DecodeManifest(manifestBytes).Requires, signing, UtcNow, updates, ct);
                    // The replaced channel.json has a higher sequence than this workspace ever wrote: it came from elsewhere.
                    if (channelSequence > lastSequence + 1)
                        warnings.Add(new ServiceWarning("publish.unknownLiveVersion",
                            $"The release {channel}/{version} replaces was not published from this workspace, so it has no delete entries for " +
                            "files that were dropped since. Players who update from the channel still lose them; installs by version number keep them. Keep the workspace's channels folder between builds; to fix this release, restore that folder, " +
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
                var exit = IsStorageFailure(ex, ct) ? ExitCodes.Network : ExitCodes.Failure;
                return ServiceResult<PublishResult>.Fail(exit, code, ex.Message, RerunHint(channel, version, r)) with { Warnings = warnings };
            }

            var publicUrl = profile?.PublicUrl?.TrimEnd('/');
            var manifestUrl = ManifestUrl(profile, sink, remotePath);
            var channelJsonUrl = sink is not null
                ? sink.PathOf(channelJsonPath)
                : string.IsNullOrEmpty(publicUrl) ? channelJsonPath : $"{publicUrl}/{channelJsonPath}";

            if (!r.SkipChannelJson && profile is not null)
                warnings.AddRange(await PurgeChannelJsonAsync(profile, channelJsonPath));

            await RecordPublishAsync(manager, channel, channelConfig, version, metadata, versionPath, uploaded, manifestUrl,
                live: !r.SkipChannelJson, channelSequence, manifestSha256);

            return ServiceResult<PublishResult>.Success(new PublishResult(
                uploaded.Count(u => !u.Skipped && !u.Copied),
                uploaded.Count(u => u.Skipped),
                uploaded.Where(u => !u.Skipped && !u.Copied).Sum(u => u.Size),
                channelJsonUrl,
                channel,
                version,
                remotePath,
                manifestUrl,
                ChannelJsonUpdated: !r.SkipChannelJson,
                signing.IsSigned,
                [.. signing.KeyIds],
                [.. updates.Packs.Select(u => u.IndexSize + u.DataSize)],
                uploaded.Count(u => u.Copied)), [.. warnings]);
        }
        finally
        {
            client?.Dispose();
        }

        // Rebuilding a version that is already on the CDN makes a different build of it.
        ServiceResult<PublishResult> CannotPublish(Exception ex) =>
            ServiceResult<PublishResult>.Fail(ExitCodes.VerificationFailed, "release.invalid",
                $"{channel}/{version} cannot be published: {ex.Message}",
                metadata?.RepublishedFrom is { } original
                    ? $"nothing was uploaded; make another new version of it: chunkferry republish {original} -c {channel} --as <new version>"
                    : metadata?.Publish?.PublishedAt is null
                        ? $"nothing was uploaded; build it again: chunkferry build -c {channel} -v {version} --force"
                        : "nothing was uploaded; build the files again as a new version and publish that") with { Warnings = warnings };
    }

    private static Action<long, long>? CheckProgress(IProgress<OwnerEvent>? p) =>
        p is null ? null : (done, total) => p.Report(new OwnerProgress("publish", "check", done, total, null));

    /// <summary>
    /// Records the outcome locally. Live (channel.json written): the version becomes the channel's current one in
    /// <see cref="ChannelState"/> (and its history entry Live with PublishedAt), the previous one Superseded, and its pending
    /// publish is cleared. Not live (<see cref="PublishRequest.SkipChannelJson"/>): the upload is recorded, the version stays
    /// Staged and pending until a publish writes channel.json.
    /// </summary>
    private async Task RecordPublishAsync(WorkspaceManager manager, string channel, ChannelConfig channelConfig, string version,
        VersionMetadata metadata, string versionPath, List<UploadedObject> uploaded, string? manifestUrl, bool live,
        long channelSequence, string? manifestSha256)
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
        history.ManifestSha256 = manifestSha256;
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
        catch (FormatException)
        {
            return [new ServiceWarning("cdn.purgeFailed", "CDN purge failed: the Cloudflare API token contains characters that cannot be sent.")];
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

    private static string RerunHint(string channel, string version, PublishRequest request)
    {
        // Do not print a runnable command that could publish to a different target or make a staged upload live.
        if (request.Target != PublishTarget.ChannelProfile || request.SigningKeyPath is not null || request.SkipChannelJson || request.Force)
            return $"In the same workspace, resume {channel}/{version} with publish and the original options, including any --target and --key."
                + (request.SkipChannelJson ? " Keep --skip-channel-json to leave the live channel unchanged." : "");
        return $"In the same workspace, run chunkferry publish -c {channel} -v {version}.";
    }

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
            var targetState = await manager.LoadChannelStateAsync(r.ToChannel, ct);
            if (targetState?.Current?.Version == newVersion)
                return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.targetLive",
                    $"{r.ToChannel}/{newVersion} is the live version of {r.ToChannel}; it cannot be replaced.",
                    "publish a new version instead (promote --as <new version>)");
            if (targetState?.WasPublished(newVersion) == true)
                return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.wasLive",
                    $"{r.ToChannel}/{newVersion} was live before and cannot be replaced.",
                    "promote under a fresh version with --as");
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
            ReleaseManifest manifest;
            try
            {
                await CopyTreeAsync(sourcePath, staging, ct);
                var previous = await new WorkspaceBuildService(manager).LoadPreviousManifestAsync(r.ToChannel, newVersion, null, ct);
                manifest = await ReleaseBuilder.RewriteAsync(staging, newVersion, null, previous?.Manifest, ct);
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
                Input = new InputInfo
                {
                    Path = sourceMetadata.Input.Path,
                    Hash = sourceMetadata.Input.Hash,
                    FileCount = manifest.Files.Count,
                    TotalSize = sourceMetadata.Input.TotalSize
                },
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
            await RecordStagedAsync(manager, toConfig, metadata, "promote", now);
            return ServiceResult<PromoteResult>.Success(new PromoteResult(newVersion, r.ToChannel, r.FromChannel, r.Version, replaced));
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
        catch (Exception ex) when (ex is WorkspaceException or InvalidOperationException)
        {
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.failed", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<PromoteResult>.Fail(ExitCodes.Failure, "promote.io", ex.Message);
        }
    }

    /// <summary>Records a new staged version made from another one: its version.json, the channel history and the pending publish.</summary>
    private static async Task RecordStagedAsync(WorkspaceManager manager, ChannelConfig channelConfig, VersionMetadata metadata,
        string operation, DateTime now)
    {
        var (channel, version, ct) = (metadata.Channel, metadata.Version, CancellationToken.None);
        await manager.SaveVersionMetadataAsync(channel, version, metadata, ct);

        var state = await manager.LoadChannelStateAsync(channel, ct)
                    ?? new ChannelState { ChannelId = channel, DisplayName = channelConfig.DisplayName };
        state.History.RemoveAll(h => h.Version == version && h.PublishedAt is null);
        state.History.Insert(0, new VersionHistoryEntry
        {
            Version = version,
            Status = VersionStatus.Staged,
            BuiltAt = metadata.Build.BuiltAt,
            FileCount = metadata.Input.FileCount,
            TotalSize = metadata.Input.TotalSize
        });
        await manager.SaveChannelStateAsync(channel, state, ct);

        var workspaceState = await manager.LoadStateAsync(ct);
        workspaceState.PendingPublish.RemoveAll(x => x.Channel == channel);
        workspaceState.PendingPublish.Add(new PendingPublishInfo { Channel = channel, Version = version, StagedAt = now });
        RecordOperation(workspaceState, operation, channel, version, now);
        await manager.SaveStateAsync(workspaceState, ct);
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    #endregion

    #region republish

    /// <summary>
    /// Publishes the content of an earlier version again as a new version, so a channel can go back without ever naming an
    /// older one. The new version is an ordinary one: an interrupted run is finished with <c>publish</c>.
    /// </summary>
    public async Task<ServiceResult<RepublishResult>> RepublishAsync(RepublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(r.Target);
        var (manager, config, openError) = await WorkspaceService.OpenAsync<RepublishResult>(r.WorkspacePath, ct);
        if (openError is not null) return openError;

        var channel = string.IsNullOrWhiteSpace(r.Channel) ? manager!.GetDefaultChannelId() : r.Channel;
        if (channel is null || !config!.Channels.TryGetValue(channel, out var channelConfig))
            return ChannelNotFound<RepublishResult>(channel, config!);
        var source = r.Version?.Trim() ?? "";
        var version = r.As?.Trim() ?? "";
        if (!ReleaseValidator.IsValidVersion(version))
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Usage, "republish.versionInvalid", $"Invalid new version '{version}' (it must be a single path segment).");
        if (!manager!.ValidateVersionPattern(channel, version))
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Usage, "republish.versionPattern",
                $"Version '{version}' does not match the {channel} channel's pattern {channelConfig.VersionPattern}.");

        var request = new PublishRequest(r.WorkspacePath, channel, version, r.Target, SigningKeyPath: r.SigningKeyPath);
        S3Client? client = null;
        try
        {
            var state = await manager.LoadChannelStateAsync(channel, ct);
            if (state?.Current?.Version is not { } live || !ReleaseValidator.IsValidVersion(source) || !state.WasPublished(source))
                return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.unknownVersion", $"Version {source} was never published to the {channel} channel.",
                    "list the channel's versions with: chunkferry status --versions");
            if (source == live)
                return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.alreadyLive", $"{channel}/{source} is already live.");
            // A folder without version.json is what a killed run left behind.
            if (state.WasPublished(version) || File.Exists(manager.GetVersionMetadataPath(channel, version)))
                return VersionExists($"{channel}/{version} already exists.");

            var (profile, sink, destinationError) = ResolveDestination<RepublishResult>("republish", r.Target, channel, channelConfig, config);
            if (destinationError is not null) return destinationError;
            var warnings = new List<ServiceWarning>();
            var (keys, keyError) = ResolveSigning<RepublishResult>(config, manager.WorkspacePath, r.SigningKeyPath, warnings);
            if (keyError is not null) return keyError;
            using var signing = keys!;
            if (!signing.IsSigned)
                warnings.Add(new ServiceWarning(ChannelPublisher.UnsignedCode,
                    "The release is unsigned: no signing key is configured, so clients that require signatures will refuse it."));
            var (connected, connectError) = ConnectTarget<RepublishResult>(profile, sink, warnings, out client);
            if (connectError is not null) return connectError;
            var target = connected!;

            // A rebuild drops the publish record: the folder then no longer holds what players had.
            var metadata = await manager.LoadVersionMetadataAsync(channel, source, ct);
            var local = metadata?.Publish?.PublishedAt is not null && File.Exists(manager.GetManifestPath(channel, source));
            var prefix = ChannelPublisher.RemotePrefix(channel, channelConfig);
            byte[]? remoteSource = null;
            ReleaseManifest? remoteLive = null;
            try
            {
                if (await target.StatAsync(ChannelPublisher.Join(ChannelPublisher.VersionPath(prefix, version), ReleaseLayout.ManifestFileName), ct) is not null)
                    return VersionExists($"{channel}/{version} is already on the remote.");
                if (!local) remoteSource = (await ReadPublishedAsync(target, prefix, source, state, signing, ct)).Bytes;
                // Its files must be known, or the new version could not delete the ones it does not have.
                if (!File.Exists(manager.GetManifestPath(channel, live)))
                    remoteLive = (await ReadPublishedAsync(target, prefix, live, state, signing, ct)).Manifest;
            }
            catch (FileNotFoundException ex)
            {
                return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.notAvailable", ex.Message,
                    "restore its folder in the workspace, or build its files as a new version: chunkferry build");
            }

            if (r.DryRun)
                return ServiceResult<RepublishResult>.Success(new RepublishResult(channel, source, version, live, DryRun: true, null), [.. warnings]);

            // Beside the channel's versions, then moved in: a run that fails here leaves nothing behind.
            var staging = Path.Combine(manager.GetChannelPath(channel), $".republish-{Guid.NewGuid():N}");
            var versionPath = manager.GetVersionPath(channel, version);
            try
            {
                if (local)
                {
                    var sourcePath = manager.GetVersionPath(channel, source);
                    using var sourceLock = BuildLock.TryAcquire(sourcePath);
                    if (sourceLock is null) return Locked<RepublishResult>(channel, source, sourcePath);
                    await CopyReleaseAsync(sourcePath, staging, ct);
                }
                else
                {
                    await DownloadReleaseAsync(target, ChannelPublisher.VersionPath(prefix, source), remoteSource!, staging, p, ct);
                }

                var previous = (await new WorkspaceBuildService(manager).LoadPreviousManifestAsync(channel, version, null, ct))?.Manifest;
                if (remoteLive is not null)
                    previous = previous is null ? remoteLive : previous with { Files = [.. previous.Files, .. remoteLive.Files] };
                var now = UtcNow;
                var manifest = await ReleaseBuilder.RewriteAsync(staging, version, now, previous, ct);
                var plan = await ReleaseUploadPlan.CreateValidatedAsync(staging, ChannelPublisher.VersionPath(prefix, version), ct);
                await ReleaseUploadPlan.VerifyBundlesAsync(plan, staging, CheckProgress(p), ct);

                using var versionLock = BuildLock.TryAcquire(versionPath);
                if (versionLock is null) return Locked<RepublishResult>(channel, version, versionPath);
                ReplaceVersionContents(staging, versionPath);
                // A bare publish resumes only a version newer than the live one, also when this PC's clock is behind.
                var liveBuiltAt = state.History.FirstOrDefault(h => h.Version == live)?.BuiltAt ?? default;
                await RecordStagedAsync(manager, channelConfig,
                    RepublishedMetadata(channel, source, manifest, metadata, now > liveBuiltAt ? now : liveBuiltAt.AddSeconds(1)), "republish", now);
            }
            catch (FormatException ex)
            {
                var hint = !local
                    ? "Build the original files as a new version with chunkferry build."
                    : state.Published(source)?.ManifestSha256 is null
                        ? "Restore the original version folder from backup or rebuild its files as a new version."
                        : $"Move {manager.GetVersionPath(channel, source)} aside and retry to use the published files.";
                return ServiceResult<RepublishResult>.Fail(ExitCodes.VerificationFailed, "release.invalid",
                    $"{channel}/{source} cannot be published again: {ex.Message}", hint);
            }
            finally
            {
                TryDeleteDirectory(staging);
            }

            var publish = await PublishCoreAsync(manager, config, channel, channelConfig, version, request, p, ct, bundlesChecked: true);
            return new ServiceResult<RepublishResult>(publish.Ok, publish.ExitCode,
                publish.Ok ? new RepublishResult(channel, source, version, live, DryRun: false, publish.Data) : null,
                // From here the version exists, so a second republish would be refused.
                publish.Error is { Hint: null } error ? error with { Hint = RerunHint(channel, version, request) } : publish.Error, publish.Warnings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return File.Exists(manager.GetVersionMetadataPath(channel, version))
                ? ServiceResult<RepublishResult>.Fail(ExitCodes.Cancelled, "cancelled", "The republish was cancelled.",
                    RerunHint(channel, version, request))
                : Cancelled<RepublishResult>("republish");
        }
        catch (JsonException ex)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"A workspace state file in '{manager.WorkspacePath}' is not valid JSON: {ex.Message}");
        }
        catch (ManifestSignatureException ex)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.VerificationFailed, "republish.notTrusted",
                $"A release of {channel} on the remote was not used, because it could not be verified: {ex.Message}",
                "nothing was changed; build the files as a new version: chunkferry build");
        }
        catch (FormatException ex)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.VerificationFailed, "release.invalid", $"A release of {channel} on the remote cannot be read: {ex.Message}",
                "nothing was changed");
        }
        catch (Exception ex) when (ex is WorkspaceException or InvalidOperationException)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.failed", ex.Message);
        }
        catch (ClientTooOldException)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.failed", $"{channel}/{source} was made by a newer version of chunkferry.", "update chunkferry");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Network, "republish.targetUnreachable", $"Could not read the target: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.io", ex.Message);
        }
        finally
        {
            client?.Dispose();
        }

        ServiceResult<RepublishResult> VersionExists(string message) =>
            ServiceResult<RepublishResult>.Fail(ExitCodes.Failure, "republish.versionExists", message,
                $"choose a new version name; to finish an interrupted republish, run: chunkferry publish -c {channel} -v {version}");
    }

    /// <summary>A published manifest, checked like a client would when the workspace signs.</summary>
    /// <exception cref="FileNotFoundException">The version is not on the remote.</exception>
    private static async Task<(byte[] Bytes, ReleaseManifest Manifest)> ReadPublishedAsync(IUploadTarget target, string channelPrefix,
        string version, ChannelState state, SigningKeySet signing, CancellationToken ct)
    {
        var path = ChannelPublisher.Join(ChannelPublisher.VersionPath(channelPrefix, version), ReleaseLayout.ManifestFileName);
        if (state.Published(version)?.ManifestSha256 is not { } published)
            throw new FileNotFoundException($"The files of version {version} are not in this workspace, which does not record what was published "
                + "as that version, so the remote's files cannot be checked.");
        var bytes = await target.ReadAsync(path, ReleaseUploadPlan.MaxManifestSize, ct)
                    ?? throw new FileNotFoundException($"The files of version {version} are not in this workspace, and {path} is not on the remote.");
        if (signing.IsSigned)
        {
            var signature = await target.ReadAsync(path + SignatureEnvelope.SignatureSuffix, SignatureEnvelope.MaxBytes, ct)
                            ?? throw new InvalidReleaseException($"{path} has no signature.");
            SignatureEnvelopeVerifier.Verify(bytes, signature, signing.TrustedKeys);
        }
        // The signature does not say which channel or build this is: the key also signed the other ones.
        if (!string.Equals(ChannelPublisher.ManifestSha256(bytes), published, StringComparison.OrdinalIgnoreCase))
            throw new ManifestSignatureException(SignatureFailure.Invalid,
                $"{path} is not the release this workspace published as {version}. Check who can write to the bucket.");
        var manifest = ReleaseMetadata.DecodeManifest(bytes);
        ReleaseValidator.Validate(manifest);
        if (manifest.Version != version)
            throw new InvalidReleaseException($"{path} is for version '{manifest.Version}'.");
        return (bytes, manifest);
    }

    /// <summary>Downloads a published release; the caller checks the files against the manifest.</summary>
    private static async Task DownloadReleaseAsync(IUploadTarget target, string remotePath, byte[] manifestBytes, string directory,
        IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        var manifest = ReleaseMetadata.DecodeManifest(manifestBytes);
        List<(string Path, long Size)> files = [(ReleaseLayout.ChunkTableFileName, manifest.ChunkTable.Size), .. manifest.Bundles.Select(b => (b.Path, b.Size))];
        var total = files.Sum(f => f.Size);
        long done = 0;
        Directory.CreateDirectory(Path.Combine(directory, ReleaseLayout.BundlesDirectory));
        await File.WriteAllBytesAsync(Path.Combine(directory, ReleaseLayout.ManifestFileName), manifestBytes, ct);
        foreach (var (path, size) in files)
        {
            p?.Report(new OwnerProgress("publish", "download", done, total, path));
            var data = await target.ReadAsync($"{remotePath}/{path}", size, ct)
                       ?? throw new InvalidReleaseException($"{remotePath}/{path} is not on the remote any more.");
            await File.WriteAllBytesAsync(ManifestPath.Resolve(directory, path), data, ct);
            done += size;
        }
    }

    /// <summary>Copies only the release files of a version folder: its update packs and signature belong to that version.</summary>
    private static async Task CopyReleaseAsync(string from, string to, CancellationToken ct)
    {
        await CopyTreeAsync(Path.Combine(from, ReleaseLayout.BundlesDirectory), Path.Combine(to, ReleaseLayout.BundlesDirectory), ct);
        foreach (var name in new[] { ReleaseLayout.ChunkTableFileName, ReleaseLayout.ManifestFileName })
            File.Copy(Path.Combine(from, name), Path.Combine(to, name));
    }

    /// <summary>version.json of a republished version. <paramref name="original"/> is null when only the remote still had the release.</summary>
    private static VersionMetadata RepublishedMetadata(string channel, string source, ReleaseManifest manifest, VersionMetadata? original, DateTime builtAt)
    {
        var totalSize = manifest.Files.Sum(f => f.Size);
        return new VersionMetadata
        {
            Version = manifest.Version,
            Channel = channel,
            Status = VersionStatus.Staged,
            RepublishedFrom = source,
            Build = new BuildInfo
            {
                BuiltAt = builtAt,
                BuiltBy = Environment.MachineName,
                ChunkFerryVersion = original?.Build.ChunkFerryVersion
            },
            Input = new InputInfo { Path = original?.Input.Path ?? "", FileCount = manifest.Files.Count, TotalSize = totalSize },
            Output = new OutputInfo
            {
                BundleCount = manifest.Bundles.Count,
                BundleTotalSize = manifest.Bundles.Sum(b => b.Size),
                RawBytes = totalSize,
                UniqueRawBytes = original?.Output.UniqueRawBytes ?? 0
            },
            Chunking = new ChunkingInfo
            {
                Algorithm = manifest.Chunking.Algorithm,
                MinChunkSize = manifest.Chunking.MinSize,
                AvgChunkSize = manifest.Chunking.AverageSize,
                MaxChunkSize = manifest.Chunking.MaxSize,
                TotalChunks = manifest.ChunkTable.ChunkCount
            },
            Notes = original?.Notes,
            Tags = original?.Tags,
            FileOverrides = original?.FileOverrides
        };
    }

    #endregion

    #region shared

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
        PublishProfile? profile = null;
        if (!string.IsNullOrEmpty(profileName)) config.PublishProfiles.TryGetValue(profileName, out profile);
        if (profile is not null && !WorkspaceService.IsPlaceholder(config, profile)) return (profile, null, null);

        return (null, null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, $"{operation}.profileMissing",
            profile is null && target.Profile is not null && target.Profile != channelConfig.Publish?.Profile
                ? $"Publish profile '{target.Profile}' is not in the workspace config."
                : $"The {channel} channel has no storage yet.",
            "use --target dir:<folder>, or set up storage with: chunkferry init --endpoint <url> --bucket <name> --public-url <url>"));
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
