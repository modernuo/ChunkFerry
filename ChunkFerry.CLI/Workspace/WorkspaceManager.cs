using ChunkFerry.Common.Release;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChunkFerry.CLI.Workspace;

/// <summary>Loads, saves and validates workspace configuration and state.</summary>
public sealed class WorkspaceManager
{
    /// <summary>The schema version of every workspace file; loading refuses any other.</summary>
    public const int SchemaVersion = 1;

    public const string WorkspaceConfigFileName = "chunkferry.workspace.json";
    public const string InternalDirName = ".chunkferry";
    public const string ChannelsDirName = "channels";
    public const string VersionsDirName = "versions";
    public const string BundlesDirName = "bundles";
    public const string ChannelStateFileName = "channel.json";
    public const string VersionMetadataFileName = "version.json";
    public const string StateFileName = "state.json";

    private readonly string _workspacePath;
    private WorkspaceConfig? _config;
    private WorkspaceState? _state;

    public string WorkspacePath => _workspacePath;

    public string ConfigPath => Path.Combine(_workspacePath, WorkspaceConfigFileName);

    public string InternalPath => Path.Combine(_workspacePath, InternalDirName);

    public string ChannelsPath => Path.Combine(_workspacePath, ChannelsDirName);

    public string StatePath => Path.Combine(InternalPath, StateFileName);

    /// <summary>Null until loaded.</summary>
    public WorkspaceConfig? Config => _config;

    public bool Exists => File.Exists(ConfigPath);

    private WorkspaceManager(string workspacePath)
    {
        _workspacePath = Path.GetFullPath(workspacePath);
    }

    /// <summary>Does not load or validate the workspace.</summary>
    public static WorkspaceManager ForPath(string path)
    {
        return new WorkspaceManager(path);
    }

    /// <summary>Searches upward from <paramref name="startPath"/>.</summary>
    public static WorkspaceManager? FindWorkspace(string startPath)
    {
        var current = Path.GetFullPath(startPath);

        while (!string.IsNullOrEmpty(current))
        {
            var configPath = Path.Combine(current, WorkspaceConfigFileName);
            if (File.Exists(configPath))
            {
                return new WorkspaceManager(current);
            }

            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        return null;
    }

    public async Task<WorkspaceConfig> LoadConfigAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ConfigPath))
            throw new WorkspaceException($"Workspace configuration not found at: {ConfigPath}");

        await using var stream = File.OpenRead(ConfigPath);
        _config = await JsonSerializer.DeserializeAsync(stream, WorkspaceJsonContext.Default.WorkspaceConfig, ct)
            ?? throw new WorkspaceException("Failed to deserialize workspace configuration");
        if (_config.SchemaVersion != SchemaVersion)
            throw new WorkspaceException($"Unsupported schemaVersion {_config.SchemaVersion} (expected {SchemaVersion}).");
        // Fail at load, not mid-build: an invalid managed set (preset, rule, glob) names what is wrong.
        _config.Defaults?.Managed?.ToManagedSet();

        return _config;
    }

    /// <summary>Writes atomically.</summary>
    public async Task SaveConfigAsync(WorkspaceConfig config, CancellationToken ct = default)
    {
        var tempPath = ConfigPath + ".tmp";

        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, config, WorkspaceJsonContext.Default.WorkspaceConfig, ct);
        }

        File.Move(tempPath, ConfigPath, overwrite: true);
        _config = config;
    }

    public async Task<WorkspaceState> LoadStateAsync(CancellationToken ct = default)
    {
        if (!File.Exists(StatePath))
        {
            _state = new WorkspaceState { LastUpdated = DateTime.UtcNow };
            return _state;
        }

        await using var stream = File.OpenRead(StatePath);
        _state = CheckSchema(await JsonSerializer.DeserializeAsync(stream, WorkspaceJsonContext.Default.WorkspaceState, ct),
                     s => s.SchemaVersion, StatePath)
                 ?? new WorkspaceState { LastUpdated = DateTime.UtcNow };

        return _state;
    }

    /// <summary>Writes atomically.</summary>
    public async Task SaveStateAsync(WorkspaceState state, CancellationToken ct = default)
    {
        Directory.CreateDirectory(InternalPath);
        var tempPath = StatePath + ".tmp";

        state.LastUpdated = DateTime.UtcNow;

        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, state, WorkspaceJsonContext.Default.WorkspaceState, ct);
        }

        File.Move(tempPath, StatePath, overwrite: true);
        _state = state;
    }

    public string GetChannelPath(string channelId)
    {
        return Path.Combine(ChannelsPath, channelId);
    }

    public string GetChannelStatePath(string channelId)
    {
        return Path.Combine(GetChannelPath(channelId), ChannelStateFileName);
    }

    public string GetVersionPath(string channelId, string version)
    {
        return Path.Combine(GetChannelPath(channelId), VersionsDirName, version);
    }

    public string GetVersionMetadataPath(string channelId, string version)
    {
        return Path.Combine(GetVersionPath(channelId, version), VersionMetadataFileName);
    }

    public string GetBundlesPath(string channelId, string version)
    {
        return Path.Combine(GetVersionPath(channelId, version), BundlesDirName);
    }

    public string GetManifestPath(string channelId, string version)
    {
        return Path.Combine(GetVersionPath(channelId, version), ReleaseLayout.ManifestFileName);
    }

    public async Task<ChannelState?> LoadChannelStateAsync(string channelId, CancellationToken ct = default)
    {
        var path = GetChannelStatePath(channelId);
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        return CheckSchema(await JsonSerializer.DeserializeAsync(stream, WorkspaceJsonContext.Default.ChannelState, ct),
            s => s.SchemaVersion, path);
    }

    /// <summary>Writes atomically.</summary>
    public async Task SaveChannelStateAsync(string channelId, ChannelState state, CancellationToken ct = default)
    {
        var path = GetChannelStatePath(channelId);
        var tempPath = path + ".tmp";

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, state, WorkspaceJsonContext.Default.ChannelState, ct);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    public async Task<VersionMetadata?> LoadVersionMetadataAsync(string channelId, string version, CancellationToken ct = default)
    {
        var path = GetVersionMetadataPath(channelId, version);
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        return CheckSchema(await JsonSerializer.DeserializeAsync(stream, WorkspaceJsonContext.Default.VersionMetadata, ct),
            m => m.SchemaVersion, path);
    }

    /// <summary>A state file with another schema version is refused like one that does not parse.</summary>
    private static T? CheckSchema<T>(T? value, Func<T, int> schemaVersion, string path) where T : class =>
        value is null || schemaVersion(value) == SchemaVersion
            ? value
            : throw new JsonException($"'{path}': unsupported schemaVersion {schemaVersion(value)} (expected {SchemaVersion}).");

    /// <summary>Writes atomically.</summary>
    public async Task SaveVersionMetadataAsync(string channelId, string version, VersionMetadata metadata, CancellationToken ct = default)
    {
        var path = GetVersionMetadataPath(channelId, version);
        var tempPath = path + ".tmp";

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, metadata, WorkspaceJsonContext.Default.VersionMetadata, ct);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Newest first by creation time.</summary>
    public IEnumerable<string> GetVersions(string channelId)
    {
        var versionsPath = Path.Combine(GetChannelPath(channelId), VersionsDirName);
        if (!Directory.Exists(versionsPath))
            return [];

        return Directory.GetDirectories(versionsPath)
            .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
            .Select(Path.GetFileName)
            .Where(n => n != null)!;
    }

    public bool VersionExists(string channelId, string version)
    {
        return Directory.Exists(GetVersionPath(channelId, version));
    }

    public bool ValidateVersionPattern(string channelId, string version)
    {
        if (_config == null)
            throw new InvalidOperationException("Workspace configuration not loaded");

        if (!_config.Channels.TryGetValue(channelId, out var channelConfig))
            throw new WorkspaceException($"Channel not found: {channelId}");

        if (string.IsNullOrEmpty(channelConfig.VersionPattern))
            return true;

        try
        {
            var regex = new Regex(channelConfig.VersionPattern);
            return regex.IsMatch(version);
        }
        catch (RegexParseException)
        {
            // An invalid pattern in the config allows every version.
            return true;
        }
    }

    public string? GetDefaultChannelId()
    {
        if (_config == null)
            return null;

        foreach (var (id, config) in _config.Channels)
        {
            if (config.IsDefault)
                return id;
        }

        return _config.Channels.Keys.FirstOrDefault();
    }

    public PublishProfile? GetPublishProfile(string channelId)
    {
        if (_config == null)
            return null;

        if (!_config.Channels.TryGetValue(channelId, out var channelConfig))
            return null;

        var profileName = channelConfig.Publish?.Profile;
        if (string.IsNullOrEmpty(profileName))
            return null;

        _config.PublishProfiles.TryGetValue(profileName, out var profile);
        return profile;
    }

    public void CreateDirectoryStructure()
    {
        Directory.CreateDirectory(_workspacePath);
        Directory.CreateDirectory(InternalPath);
        Directory.CreateDirectory(ChannelsPath);
    }

    public void CreateChannelStructure(string channelId)
    {
        var channelPath = GetChannelPath(channelId);
        Directory.CreateDirectory(channelPath);
        Directory.CreateDirectory(Path.Combine(channelPath, VersionsDirName));
    }

    public void CreateVersionStructure(string channelId, string version)
    {
        var versionPath = GetVersionPath(channelId, version);
        Directory.CreateDirectory(versionPath);
        Directory.CreateDirectory(GetBundlesPath(channelId, version));
    }

    public async Task CreateGitIgnoreAsync(CancellationToken ct = default)
    {
        var gitignorePath = Path.Combine(_workspacePath, ".gitignore");
        if (File.Exists(gitignorePath))
            return;

        const string content = """
            # ChunkFerry workspace ignore patterns

            # Internal state and credentials
            .chunkferry/

            # Private signing keys (public *.pub.pem files are safe to commit)
            *.key
            *.keybackup

            # Large build artifacts (optional - remove if you want to version them)
            channels/*/versions/*/bundles/
            channels/*/versions/*/chunks.bin.zst

            # Temporary files
            *.tmp
            *.lock
            """;

        await File.WriteAllTextAsync(gitignorePath, content, ct);
    }
}

public class WorkspaceException : Exception
{
    public WorkspaceException(string message) : base(message) { }
    public WorkspaceException(string message, Exception innerException) : base(message, innerException) { }
}
