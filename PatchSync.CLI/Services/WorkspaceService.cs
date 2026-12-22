using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using PatchSync.CLI.Build;
using PatchSync.CLI.Publishing;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.Common.Storage;
using PatchSync.SDK.Release;
using PatchSync.SDK.Storage;

namespace PatchSync.CLI.Services;

/// <summary>
/// <c>init</c> and <c>status</c>. Never prints and never throws for a missing, corrupt or invalid workspace: those are
/// <see cref="ExitCodes.NotConfigured"/> results (<c>workspace.notFound</c>, <c>workspace.corrupt</c>,
/// <c>workspace.invalid</c>).
/// </summary>
public sealed partial class WorkspaceService : IWorkspaceService
{
    /// <summary>Channels a new workspace gets when none are named.</summary>
    public static readonly IReadOnlyList<string> DefaultChannels = ["prod", "beta", "dev"];

    internal const string InitHint = "run: patchsync init";

    private readonly Func<Uri, IStorageProvider> _httpStorage;

    public WorkspaceService() : this(null) { }

    /// <param name="httpStorage">Opens an http(s) storage at a base URL (tests substitute a fake). Null: <see cref="HttpStorageProvider"/>.</param>
    internal WorkspaceService(Func<Uri, IStorageProvider>? httpStorage) =>
        _httpStorage = httpStorage ?? (uri => new HttpStorageProvider(uri));

    // Init writes example profiles pointing here; they count as "not configured" for a later storage setup.
    private const string PlaceholderHost = "cdn.example.com";

    // Channel ids become folder names and CDN prefixes.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex ChannelIdPattern();

    #region init

    public async Task<ServiceResult<InitResult>> InitAsync(InitRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (string.IsNullOrWhiteSpace(r.Folder))
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.folderMissing", "No workspace folder given.");

        var channels = (r.Channels is { Count: > 0 } ? r.Channels : DefaultChannels)
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var defaultChannel = string.IsNullOrWhiteSpace(r.Channel) ? channels.FirstOrDefault() : r.Channel.Trim();
        if (defaultChannel is null)
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.invalidChannel", "No channel names given.");
        if (!channels.Contains(defaultChannel)) channels.Insert(0, defaultChannel);
        if (channels.FirstOrDefault(c => !ChannelIdPattern().IsMatch(c)) is { } badChannel)
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.invalidChannel",
                $"Invalid channel name '{badChannel}': use letters, digits, '-' and '_' (it becomes a folder name and a CDN prefix).");
        if (r.Storage is not null && ValidateStorage(r.Storage) is { } storageError)
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.invalidStorage", storageError);

        string path;
        try
        {
            path = Path.GetFullPath(r.Folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.folderInvalid", $"Invalid folder '{r.Folder}': {ex.Message}");
        }

        var manager = WorkspaceManager.ForPath(path);
        try
        {
            return manager.Exists
                ? await UpdateExistingAsync(manager, r, ct)
                : await CreateAsync(manager, r, channels, defaultChannel, p, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<InitResult>.Fail(ExitCodes.Failure, "init.io", $"Could not write the workspace in '{path}': {ex.Message}");
        }
    }

    private static async Task<ServiceResult<InitResult>> CreateAsync(WorkspaceManager manager, InitRequest r, List<string> channels,
        string defaultChannel, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(r.Name) ? Path.GetFileName(manager.WorkspacePath) : r.Name.Trim();
        var projectId = string.IsNullOrWhiteSpace(r.ProjectId) ? ToProjectId(name) : r.ProjectId.Trim();
        // The default channel goes first: the config marks it, and listings show it first.
        channels.Remove(defaultChannel);
        channels.Insert(0, defaultChannel);

        var config = CreateDefaultConfig(name, projectId, [.. channels], r.InputPath);
        if (r.Storage is not null) ApplyStorage(config, r.Storage, reconfigure: true);
        var warnings = new List<ServiceWarning>();
        if (r.SigningKeyPath is not null) ApplySigning(config, manager.WorkspacePath, r.SigningKeyPath, reconfigure: true, warnings);

        manager.CreateDirectoryStructure();
        for (var i = 0; i < channels.Count; i++)
        {
            var channel = channels[i];
            p?.Report(new OwnerProgress("init", "channels", i, channels.Count, channel));
            manager.CreateChannelStructure(channel);
            // Never overwrite: a workspace whose config was lost keeps its history, live version and pending work.
            if (!File.Exists(manager.GetChannelStatePath(channel)))
                await manager.SaveChannelStateAsync(channel, new ChannelState { ChannelId = channel, DisplayName = DisplayName(channel) }, ct);
        }
        p?.Report(new OwnerProgress("init", "channels", channels.Count, channels.Count, null));

        if (!File.Exists(manager.StatePath)) await manager.SaveStateAsync(new WorkspaceState(), ct);
        await manager.CreateGitIgnoreAsync(ct);
        // The config last: until it exists the folder is not a workspace, so an interrupted init can simply be re-run.
        await manager.SaveConfigAsync(config, ct);

        return ServiceResult<InitResult>.Success(
            new InitResult(manager.WorkspacePath, defaultChannel, AlreadyExisted: false, channels, Updated: true,
                StorageConfigured(config, defaultChannel)), [.. warnings]);
    }

    private static async Task<ServiceResult<InitResult>> UpdateExistingAsync(WorkspaceManager manager, InitRequest r, CancellationToken ct)
    {
        var (loaded, error) = await LoadConfigAsync<InitResult>(manager, ct);
        if (error is not null) return error;
        var config = loaded!;
        var before = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);

        if (r.Storage is not null)
        {
            var conflicts = ApplyStorage(config, r.Storage, r.Reconfigure);
            if (conflicts.Count > 0)
                return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.storageConfigured",
                    $"Publish profile '{conflicts[0]}' is already configured with different storage; nothing was changed.",
                    "pass --reconfigure to replace it");
        }

        var warnings = new List<ServiceWarning>();
        if (r.SigningKeyPath is not null
            && ApplySigning(config, manager.WorkspacePath, r.SigningKeyPath, r.Reconfigure, warnings) is null)
        {
            return ServiceResult<InitResult>.Fail(ExitCodes.Usage, "init.signingConfigured",
                $"The workspace already signs with '{config.Signing!.KeyPath}'; nothing was changed.",
                "pass --reconfigure to replace it");
        }

        // Only write when something differs, so a re-run leaves the file byte-for-byte alone.
        var updated = before != JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);
        if (updated) await manager.SaveConfigAsync(config, ct);

        var defaultChannel = manager.GetDefaultChannelId() ?? "";
        return ServiceResult<InitResult>.Success(
            new InitResult(manager.WorkspacePath, defaultChannel, AlreadyExisted: true, [.. config.Channels.Keys], updated,
                StorageConfigured(config, defaultChannel)),
            [.. warnings]);
    }

    /// <summary>The default channel publishes to a profile that names real storage (not the new-workspace placeholder).</summary>
    private static bool StorageConfigured(WorkspaceConfig config, string defaultChannel) =>
        config.Channels.TryGetValue(defaultChannel, out var channel)
        && config.PublishProfiles.TryGetValue(channel.Publish?.Profile ?? $"{defaultChannel}-cdn", out var profile)
        && !IsPlaceholder(profile);

    private static bool IsPlaceholder(PublishProfile profile) =>
        Uri.TryCreate(profile.PublicUrl, UriKind.Absolute, out var url)
        && (url.Host == PlaceholderHost || url.Host.EndsWith("." + PlaceholderHost, StringComparison.OrdinalIgnoreCase));

    private static string? ValidateStorage(StorageSettings s)
    {
        if (!IsHttpUrl(s.Endpoint)) return $"Storage endpoint '{s.Endpoint}' is not an http(s) URL.";
        if (!IsHttpUrl(s.PublicUrl)) return $"Public URL '{s.PublicUrl}' is not an http(s) URL.";
        if (string.IsNullOrWhiteSpace(s.Bucket)) return "No storage bucket given.";
        if (string.IsNullOrWhiteSpace(s.Region)) return "No storage region given (use 'auto' for R2).";
        if (s.Prefix is { Length: > 0 } prefix && !ManifestPath.IsValid(prefix.Trim('/'), out var reason))
            return $"Storage prefix '{prefix}' is not a valid path: {reason}.";
        return null;

        static bool IsHttpUrl(string? value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>
    /// Points every channel's publish profile at <paramref name="storage"/>. Returns the names of profiles that are
    /// configured differently and were left alone because <paramref name="reconfigure"/> is false (then nothing changes).
    /// </summary>
    private static List<string> ApplyStorage(WorkspaceConfig config, StorageSettings storage, bool reconfigure)
    {
        var targets = config.Channels.Select(c => c.Value.Publish?.Profile ?? $"{c.Key}-cdn").Distinct().ToList();
        var conflicts = targets
            .Where(name => config.PublishProfiles.TryGetValue(name, out var existing)
                && !IsPlaceholder(existing) && !Matches(existing, storage))
            .ToList();
        if (conflicts.Count > 0 && !reconfigure) return conflicts;

        foreach (var (id, channel) in config.Channels)
        {
            channel.Publish ??= new ChannelPublishConfig { Profile = $"{id}-cdn", Prefix = id == "prod" ? null : $"{id}/" };
        }
        foreach (var name in targets)
        {
            config.PublishProfiles.TryGetValue(name, out var existing);
            config.PublishProfiles[name] = new PublishProfile
            {
                Type = "s3",
                Endpoint = storage.Endpoint,
                Bucket = storage.Bucket,
                Region = storage.Region,
                Prefix = string.IsNullOrWhiteSpace(storage.Prefix) ? null : storage.Prefix,
                PublicUrl = storage.PublicUrl,
                CredentialSource = existing?.CredentialSource,
                PathStyle = existing?.PathStyle ?? true,
                Cdn = existing?.Cdn,
            };
        }
        return [];

        static bool Matches(PublishProfile p, StorageSettings s) =>
            p.Endpoint == s.Endpoint && p.Bucket == s.Bucket && p.Region == s.Region && p.PublicUrl == s.PublicUrl
            && (p.Prefix ?? "") == (s.Prefix ?? "");
    }

    /// <summary>
    /// Sets <c>signing.keyPath</c> and trusts the key's <c>.pub.pem</c>. Returns null when a different key is configured and
    /// <paramref name="reconfigure"/> is false (nothing changes), else whether anything changed.
    /// </summary>
    private static bool? ApplySigning(WorkspaceConfig config, string workspaceRoot, string keyPath, bool reconfigure,
        List<ServiceWarning> warnings)
    {
        var stored = ToWorkspaceRelative(workspaceRoot, keyPath.Trim());
        var publicKey = stored + ".pub.pem";
        var absolutePublic = Path.GetFullPath(Path.Combine(workspaceRoot, publicKey));
        if (!File.Exists(absolutePublic))
            warnings.Add(new ServiceWarning("signing.publicKeyMissing",
                $"Public key '{publicKey}' does not exist yet; builds fail until it does (run: patchsync keygen).", absolutePublic));

        var signing = config.Signing;
        if (signing?.KeyPath is { Length: > 0 } current && !SamePath(workspaceRoot, current, stored) && !reconfigure) return null;

        signing ??= config.Signing = new SigningConfig();
        var changed = !SamePath(workspaceRoot, signing.KeyPath, stored);
        signing.KeyPath = stored;
        if (!signing.TrustedKeyPaths.Any(t => SamePath(workspaceRoot, t, publicKey)))
        {
            signing.TrustedKeyPaths.Add(publicKey);
            changed = true;
        }
        return changed;

        static bool SamePath(string root, string? a, string b) =>
            a is not null && string.Equals(Path.GetFullPath(Path.Combine(root, a)), Path.GetFullPath(Path.Combine(root, b)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // Keys inside the workspace are stored relative (with '/'), so the workspace folder can move; others stay absolute.
    private static string ToWorkspaceRelative(string workspaceRoot, string path)
    {
        if (!Path.IsPathFullyQualified(path)) return path.Replace('\\', '/');
        var relative = Path.GetRelativePath(workspaceRoot, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative)
            ? path
            : relative.Replace('\\', '/');
    }

    /// <summary>The config a new workspace gets: one channel per entry (the first is the default) with a placeholder profile.</summary>
    public static WorkspaceConfig CreateDefaultConfig(string name, string projectId, string[] channels, string? defaultInputPath)
    {
        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo
            {
                Name = name,
                Id = projectId,
                Description = $"PatchSync workspace for {name}"
            },
            Defaults = new BuildDefaults
            {
                InputPath = defaultInputPath,
                Chunking = new ChunkingDefaults
                {
                    Algorithm = "fastcdc-v1",
                    MinChunkSize = 16384,
                    AvgChunkSize = 65536,
                    MaxChunkSize = 262144,
                    MinDeltaSize = 65536
                },
                // No Compression: the release format fixes zstd per chunk (D4); the setting is only read for old files.
            }
        };

        for (var i = 0; i < channels.Length; i++)
        {
            var channel = channels[i];
            var displayName = DisplayName(channel);
            config.Channels[channel] = new ChannelConfig
            {
                DisplayName = displayName,
                Description = $"{displayName} release channel",
                IsDefault = i == 0,
                VersionPattern = GetDefaultVersionPattern(channel),
                RetainVersions = GetDefaultRetainVersions(channel),
                Publish = new ChannelPublishConfig
                {
                    Profile = $"{channel}-cdn",
                    Prefix = channel == "prod" ? null : $"{channel}/"
                }
            };

            config.PublishProfiles[$"{channel}-cdn"] = new PublishProfile
            {
                Type = "s3",
                Endpoint = "https://s3.amazonaws.com",
                Bucket = $"{projectId}-cdn",
                Region = "us-east-1",
                PublicUrl = $"https://{channel}.{PlaceholderHost}",
            };
        }

        return config;
    }

    private static string DisplayName(string channel) => char.ToUpperInvariant(channel[0]) + channel[1..];

    private static string GetDefaultVersionPattern(string channel) => channel.ToLowerInvariant() switch
    {
        "prod" or "production" or "release" or "stable" => @"^\d+\.\d+\.\d+$",
        "beta" => @"^\d+\.\d+\.\d+-beta\.\d+$",
        "alpha" => @"^\d+\.\d+\.\d+-alpha\.\d+$",
        "dev" or "development" => ".*",
        "nightly" => @"^nightly-\d{8}$",
        "staging" => ".*",
        _ => ".*"
    };

    private static int GetDefaultRetainVersions(string channel) => channel.ToLowerInvariant() switch
    {
        "prod" or "production" or "release" or "stable" => 10,
        "beta" => 5,
        "alpha" => 3,
        "dev" or "development" => 3,
        "nightly" => 7,
        "staging" => 2,
        _ => 5
    };

    /// <summary>Lowercase, hyphens for spaces and underscores, letters, digits and single hyphens only.</summary>
    public static string ToProjectId(string name)
    {
        var id = name.ToLowerInvariant().Replace(' ', '-').Replace('_', '-');
        id = new string(id.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        while (id.Contains("--")) id = id.Replace("--", "-");
        return id.Trim('-');
    }

    #endregion

    #region status

    public async Task<ServiceResult<StatusResult>> StatusAsync(StatusRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        var start = Path.GetFullPath(string.IsNullOrWhiteSpace(r.WorkspacePath) ? "." : r.WorkspacePath);
        var manager = WorkspaceManager.FindWorkspace(start);
        var warnings = new List<ServiceWarning>();

        ManifestInfo? manifestInfo = null;
        if (r.ManifestPath is not null)
        {
            var (info, error) = await ReadManifestInfoAsync(r.ManifestPath, warnings, ct);
            if (error is not null) return error;
            manifestInfo = info;
            // A manifest can be inspected anywhere; the workspace part is then simply absent.
            if (manager is null) return ServiceResult<StatusResult>.Success(new StatusResult(null, [], null, null, manifestInfo), [.. warnings]);
        }

        if (manager is null)
            return ServiceResult<StatusResult>.Fail(ExitCodes.NotConfigured, "workspace.notFound",
                $"No PatchSync workspace ({WorkspaceManager.WorkspaceConfigFileName}) found in '{start}' or any parent folder.", InitHint);

        var (config, configError) = await LoadConfigAsync<StatusResult>(manager, ct);
        if (configError is not null) return configError;

        try
        {
            return await StatusCoreAsync(manager, config!, r, manifestInfo, warnings, ct);
        }
        catch (JsonException ex)
        {
            return ServiceResult<StatusResult>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"A workspace state file in '{manager.WorkspacePath}' is not valid JSON: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<StatusResult>.Fail(ExitCodes.Failure, "workspace.unreadable",
                $"Could not read the workspace in '{manager.WorkspacePath}': {ex.Message}");
        }
    }

    private static async Task<ServiceResult<StatusResult>> StatusCoreAsync(WorkspaceManager manager, WorkspaceConfig config,
        StatusRequest r, ManifestInfo? manifestInfo, List<ServiceWarning> warnings, CancellationToken ct)
    {
        if (r.Channel is not null && !config.Channels.ContainsKey(r.Channel))
            return ServiceResult<StatusResult>.Fail(ExitCodes.Usage, "workspace.channelNotFound",
                $"Channel '{r.Channel}' does not exist in this workspace.", $"channels: {string.Join(", ", config.Channels.Keys)}");

        var defaultChannel = manager.GetDefaultChannelId();
        var selected = r.Channel is null ? config.Channels.Keys.ToList() : [r.Channel];
        var state = await manager.LoadStateAsync(ct);

        var channels = new List<ChannelStatus>();
        var versions = r.IncludeVersions ? new List<VersionSummary>() : null;
        foreach (var id in selected)
        {
            var channelState = await manager.LoadChannelStateAsync(id, ct);
            var pending = state.ActiveBuilds.Where(b => b.Channel == id).Select(b => new PendingOperation("build", b.Version, b.StartedAt))
                .Concat(state.PendingPublish.Where(b => b.Channel == id).Select(b => new PendingOperation("publish", b.Version, b.StagedAt)))
                .ToList();
            channels.Add(new ChannelStatus(id, config.Channels[id].DisplayName, id == defaultChannel,
                channelState?.Current?.Version, channelState?.Current?.PublishedAt, channelState?.Current?.ManifestUrl, pending));
            if (versions is not null) versions.AddRange(await ListVersionsAsync(manager, id, channelState, warnings, ct));
        }

        FilesListing? files = null;
        if (r.FilesOfVersion is not null)
        {
            var channel = r.Channel ?? defaultChannel;
            if (channel is null)
                return ServiceResult<StatusResult>.Fail(ExitCodes.Usage, "workspace.channelNotFound", "The workspace has no channels.");
            var version = r.FilesOfVersion;
            if (!ReleaseValidator.IsValidVersion(version))
                return ServiceResult<StatusResult>.Fail(ExitCodes.Usage, "workspace.versionInvalid", $"'{version}' is not a valid version name.");
            if (!manager.VersionExists(channel, version))
                return ServiceResult<StatusResult>.Fail(ExitCodes.Usage, "workspace.versionNotFound",
                    $"Version '{version}' is not built in channel '{channel}'.", "list them with: patchsync status --versions");
            try
            {
                var listed = await new FileOperationsService(manager).ListFilesAsync(channel, version, ct);
                files = new FilesListing(channel, version,
                    listed.Select(f => new FileEntry(f.Path, f.Strategy, f.Size, f.IsOverride)).ToList());
            }
            catch (WorkspaceException ex) when (ex.InnerException is JsonException)
            {
                return CorruptVersionFile<StatusResult>(ex);
            }
            catch (WorkspaceException ex)
            {
                return ServiceResult<StatusResult>.Fail(ExitCodes.Failure, "workspace.manifestMissing", ex.Message);
            }
        }

        var summary = new WorkspaceSummary(manager.WorkspacePath, config.Project.Name, config.Project.Id, defaultChannel);
        return ServiceResult<StatusResult>.Success(new StatusResult(summary, channels, versions, files, manifestInfo), [.. warnings]);
    }

    /// <summary>
    /// The channel's versions, newest first: its history (<see cref="ChannelState.History"/>) in order, then version folders
    /// the history does not list. The version metadata, when the folder still exists, is authoritative for status
    /// (publish updates it) and supplies chunk and storage figures.
    /// </summary>
    private static async Task<List<VersionSummary>> ListVersionsAsync(WorkspaceManager manager, string channel,
        ChannelState? channelState, List<ServiceWarning> warnings, CancellationToken ct)
    {
        var history = channelState?.History ?? [];
        var names = history.Select(h => h.Version)
            .Concat(manager.GetVersions(channel))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var result = new List<VersionSummary>();
        foreach (var name in names)
        {
            // History comes from a file; a hostile name must never become a path.
            if (!ReleaseValidator.IsValidVersion(name))
            {
                warnings.Add(new ServiceWarning("workspace.invalidVersion",
                    $"Channel '{channel}' lists an invalid version name '{name}'; it was skipped.", manager.GetChannelStatePath(channel)));
                continue;
            }

            var entry = history.FirstOrDefault(h => h.Version == name);
            var metadata = await manager.LoadVersionMetadataAsync(channel, name, ct);
            if (metadata is null && entry is null) continue; // a stray folder: not a built version

            result.Add(new VersionSummary(
                channel,
                name,
                metadata?.Status ?? entry!.Status,
                metadata?.Build.BuiltAt ?? entry!.BuiltAt,
                metadata?.Publish?.PublishedAt ?? entry?.PublishedAt,
                metadata?.Input.FileCount ?? entry!.FileCount,
                metadata?.Input.TotalSize ?? entry!.TotalSize,
                metadata?.Chunking.TotalChunks,
                metadata?.Output.BundleTotalSize));
        }
        return result;
    }

    #endregion

    #region manifest info

    private async Task<(ManifestInfo? Info, ServiceResult<StatusResult>? Error)> ReadManifestInfoAsync(
        string source, List<ServiceWarning> warnings, CancellationToken ct)
    {
        IStorageProvider storage;
        string manifestName;
        try
        {
            (storage, manifestName) = OpenManifestLocation(source);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return (null, ServiceResult<StatusResult>.Fail(ExitCodes.Usage, "manifest.invalidPath", $"Invalid manifest path '{source}': {ex.Message}"));
        }

        try
        {
            byte[] bytes;
            try
            {
                bytes = await ReadCappedAsync(storage, manifestName, ReleaseUploadPlan.MaxManifestSize, ct);
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
                return (null, ServiceResult<StatusResult>.Fail(ExitCodes.Failure, "manifest.notFound", $"File not found: {source}"));
            }
            catch (HttpRequestException ex) when (IsForbidden(ex))
            {
                return (null, ServiceResult<StatusResult>.Fail(ExitCodes.Network, "manifest.forbidden",
                    $"The server refused access to '{source}' (HTTP 403).",
                    "check the URL and the bucket's public-read or CDN access settings"));
            }
            if (bytes.Length > ReleaseUploadPlan.MaxManifestSize)
                return (null, Invalid($"it exceeds the {ReleaseUploadPlan.MaxManifestSize}-byte limit"));

            ReleaseManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(bytes, ReleaseManifestJson.TypeInfo)
                    ?? throw new InvalidReleaseException("manifest.json is empty.");
                ReleaseValidator.Validate(manifest);
            }
            catch (Exception ex) when (ex is JsonException or InvalidReleaseException)
            {
                return (null, Invalid(ex.Message));
            }

            var keyIds = await ReadSignerKeyIdsAsync(storage, manifestName, source, warnings, ct);
            var info = new ManifestInfo(
                source,
                manifest.Version,
                manifest.BuildDate,
                manifest.Chunking.Algorithm,
                manifest.Files.Count,
                manifest.Files.Sum(f => f.Size),
                manifest.ChunkTable.ChunkCount,
                manifest.Bundles.Count,
                manifest.Bundles.Sum(b => b.Size),
                keyIds is not null,
                keyIds ?? []);
            return (info, null);
        }
        catch (HttpRequestException ex)
        {
            return (null, ServiceResult<StatusResult>.Fail(ExitCodes.Network, "network.failed", $"Could not download '{source}': {ex.Message}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UnsafeManifestPathException)
        {
            return (null, ServiceResult<StatusResult>.Fail(ExitCodes.Failure, "manifest.unreadable", $"Could not read '{source}': {ex.Message}"));
        }
        finally
        {
            (storage as IDisposable)?.Dispose();
        }

        ServiceResult<StatusResult> Invalid(string why) =>
            ServiceResult<StatusResult>.Fail(ExitCodes.VerificationFailed, "manifest.invalid", $"'{source}' is not a valid release manifest: {why}");
    }

    /// <summary>
    /// A storage rooted at the manifest's folder, and the manifest's name in it. <paramref name="source"/> is a manifest
    /// file or a version folder, as a local path or an http(s)/file URL.
    /// </summary>
    private (IStorageProvider Storage, string ManifestName) OpenManifestLocation(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var path = uri.AbsolutePath;
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var slash = path.LastIndexOf('/');
                var name = Uri.UnescapeDataString(path[(slash + 1)..]);
                return (_httpStorage(new UriBuilder(uri) { Path = path[..(slash + 1)], Query = "", Fragment = "" }.Uri), name);
            }
            return (_httpStorage(uri), ReleaseLayout.ManifestFileName);
        }

        var local = Path.GetFullPath(uri is { IsFile: true } ? uri.LocalPath : source);
        if (Directory.Exists(local)) return (new LocalStorageProvider(local), ReleaseLayout.ManifestFileName);
        return (new LocalStorageProvider(Path.GetDirectoryName(local)!), Path.GetFileName(local));
    }

    /// <summary>
    /// The key ids in the manifest's <c>.sig</c> envelope; null when there is none, or it is malformed (with a warning).
    /// Nothing is verified: inspecting a manifest involves no trusted key.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> ReadSignerKeyIdsAsync(IStorageProvider storage, string manifestName,
        string source, List<ServiceWarning> warnings, CancellationToken ct)
    {
        byte[] envelope;
        try
        {
            envelope = await ReadCappedAsync(storage, manifestName + SignatureEnvelope.SignatureSuffix, SignatureEnvelope.MaxBytes, ct);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
        catch (HttpRequestException ex) when (IsForbidden(ex))
        {
            // Some hosts answer 403 for a missing object; it may also be an access problem. Say so rather than guess.
            warnings.Add(new ServiceWarning("signature.forbidden",
                "The server refused access to the signature file (HTTP 403); the manifest is reported as unsigned.",
                source + SignatureEnvelope.SignatureSuffix));
            return null;
        }

        try
        {
            return SignatureEnvelope.Parse(envelope).Select(e => e.KeyId).Distinct().ToList();
        }
        catch (ManifestSignatureException ex)
        {
            warnings.Add(new ServiceWarning("signature.malformed", $"The signature file is malformed: {ex.Message}",
                source + SignatureEnvelope.SignatureSuffix));
            return null;
        }
    }

    // Reads at most cap + 1 bytes, so a longer object is detectable without buffering it (a server may lie about length).
    private static async Task<byte[]> ReadCappedAsync(IStorageProvider storage, string path, long cap, CancellationToken ct)
    {
        await using var stream = await storage.GetAsync(path, ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[(int)Math.Min(81920, cap + 1)];
        while (buffer.Length <= cap)
        {
            var n = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, cap + 1 - buffer.Length)), ct);
            if (n == 0) break;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    private static bool IsNotFound(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException
        || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound };

    private static bool IsForbidden(HttpRequestException ex) => ex.StatusCode == HttpStatusCode.Forbidden;

    #endregion

    /// <summary>
    /// Finds the workspace in <paramref name="path"/> or a parent folder and loads its config: the entry point of every
    /// service operation that needs a workspace. Missing: <c>workspace.notFound</c>; otherwise as <see cref="LoadConfigAsync{T}"/>.
    /// </summary>
    internal static async Task<(WorkspaceManager? Manager, WorkspaceConfig? Config, ServiceResult<T>? Error)> OpenAsync<T>(
        string? path, CancellationToken ct)
    {
        var start = Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? "." : path);
        var manager = WorkspaceManager.FindWorkspace(start);
        if (manager is null)
            return (null, null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, "workspace.notFound",
                $"No PatchSync workspace ({WorkspaceManager.WorkspaceConfigFileName}) found in '{start}' or any parent folder.", InitHint));
        var (config, error) = await LoadConfigAsync<T>(manager, ct);
        return (error is null ? manager : null, config, error);
    }

    /// <summary>
    /// A built version's <c>version.json</c> or <c>manifest.json</c> that does not parse (or names a value this build
    /// does not know): <c>workspace.corrupt</c>, exit <see cref="ExitCodes.NotConfigured"/>. The message names the file.
    /// </summary>
    internal static ServiceResult<T> CorruptVersionFile<T>(WorkspaceException ex) =>
        ServiceResult<T>.Fail(ExitCodes.NotConfigured, "workspace.corrupt", ex.Message,
            "restore that file from a backup; if it is lost, delete the version's folder and build the version again");

    /// <summary>
    /// Loads the workspace config. A config that is not valid JSON is <c>workspace.corrupt</c>; one that parses but fails
    /// validation (for example an unknown managed preset) is <c>workspace.invalid</c>. Both exit
    /// <see cref="ExitCodes.NotConfigured"/>.
    /// </summary>
    internal static async Task<(WorkspaceConfig? Config, ServiceResult<T>? Error)> LoadConfigAsync<T>(WorkspaceManager manager,
        CancellationToken ct)
    {
        try
        {
            return (await manager.LoadConfigAsync(ct), null);
        }
        catch (JsonException ex)
        {
            return (null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, "workspace.corrupt",
                $"'{manager.ConfigPath}' is not valid JSON: {ex.Message}", "restore it from git or a backup; if it is lost, delete it and run patchsync init (this recreates the config and keeps existing channel and workspace state)"));
        }
        catch (WorkspaceException ex)
        {
            return (null, ServiceResult<T>.Fail(ExitCodes.NotConfigured, "workspace.invalid", $"'{manager.ConfigPath}': {ex.Message}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ServiceResult<T>.Fail(ExitCodes.Failure, "workspace.unreadable", $"Could not read '{manager.ConfigPath}': {ex.Message}"));
        }
    }
}
