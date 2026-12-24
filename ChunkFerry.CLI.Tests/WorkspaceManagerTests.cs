using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// WorkspaceManager operations.
/// </summary>
public class WorkspaceManagerTests : IDisposable
{
    private readonly string _tempDir;

    public WorkspaceManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ForPath_CreatesManagerWithCorrectPath()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);

        Assert.Equal(Path.GetFullPath(_tempDir), manager.WorkspacePath);
    }

    [Fact]
    public void Exists_ReturnsFalse_WhenNoConfigFile()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);

        Assert.False(manager.Exists);
    }

    [Fact]
    public async Task SaveConfigAsync_CreatesConfigFile()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(manager.ConfigPath));
        Assert.True(manager.Exists);
    }

    [Fact]
    public async Task LoadConfigAsync_ReturnsStoredConfig()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();
        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);

        var loaded = await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.Equal(config.Project.Name, loaded.Project.Name);
        Assert.Equal(config.Project.Id, loaded.Project.Id);
        Assert.Equal(config.Channels.Count, loaded.Channels.Count);
    }

    [Fact]
    public async Task LoadConfigAsync_ThrowsWhenNotExists()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);

        await Assert.ThrowsAsync<WorkspaceException>(() => manager.LoadConfigAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CreateDirectoryStructure_CreatesRequiredDirs()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);

        manager.CreateDirectoryStructure();

        Assert.True(Directory.Exists(manager.InternalPath));
        Assert.True(Directory.Exists(manager.ChannelsPath));
    }

    [Fact]
    public void CreateChannelStructure_CreatesChannelDirs()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();

        manager.CreateChannelStructure("prod");

        Assert.True(Directory.Exists(manager.GetChannelPath("prod")));
        Assert.True(Directory.Exists(Path.Combine(manager.GetChannelPath("prod"), "versions")));
    }

    [Fact]
    public void CreateVersionStructure_CreatesVersionDirs()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");

        manager.CreateVersionStructure("prod", "1.0.0");

        Assert.True(Directory.Exists(manager.GetVersionPath("prod", "1.0.0")));
        Assert.True(Directory.Exists(manager.GetBundlesPath("prod", "1.0.0")));
    }

    [Fact]
    public void VersionExists_ReturnsFalse_WhenNotCreated()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");

        Assert.False(manager.VersionExists("prod", "1.0.0"));
    }

    [Fact]
    public void VersionExists_ReturnsTrue_WhenCreated()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");
        manager.CreateVersionStructure("prod", "1.0.0");

        Assert.True(manager.VersionExists("prod", "1.0.0"));
    }

    [Fact]
    public async Task SaveAndLoadVersionMetadata_RoundTrip()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");
        manager.CreateVersionStructure("prod", "1.0.0");

        var metadata = new VersionMetadata
        {
            Version = "1.0.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo
            {
                BuiltAt = DateTime.UtcNow,
                BuiltBy = "test-machine",
                Duration = 123.45
            },
            Input = new InputInfo
            {
                Path = "/test/input",
                FileCount = 100,
                TotalSize = 1024 * 1024 * 500
            },
            Output = new OutputInfo
            {
                BundleCount = 95,
                BundleTotalSize = 1024 * 100
            },
            Chunking = new ChunkingInfo
            {
                Algorithm = "fastcdc-v1",
                MinChunkSize = 4096,
                AvgChunkSize = 16384,
                MaxChunkSize = 65536,
                TotalChunks = 50000
            }
        };

        await manager.SaveVersionMetadataAsync("prod", "1.0.0", metadata, TestContext.Current.CancellationToken);
        var loaded = await manager.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("1.0.0", loaded.Version);
        Assert.Equal("prod", loaded.Channel);
        Assert.Equal(VersionStatus.Staged, loaded.Status);
        Assert.Equal(100, loaded.Input.FileCount);
        Assert.Equal("fastcdc-v1", loaded.Chunking.Algorithm);
    }

    [Fact]
    public async Task SaveAndLoadChannelState_RoundTrip()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");

        var state = new ChannelState
        {
            ChannelId = "prod",
            DisplayName = "Production",
            Current = new CurrentVersionInfo
            {
                Version = "1.0.0",
                PublishedAt = DateTime.UtcNow,
                ManifestUrl = "https://cdn.example.com/manifest.json.zst"
            },
            History =
            [
                new VersionHistoryEntry
                {
                    Version = "1.0.0",
                    Status = VersionStatus.Live,
                    BuiltAt = DateTime.UtcNow.AddHours(-1),
                    PublishedAt = DateTime.UtcNow,
                    FileCount = 100,
                    TotalSize = 1024 * 1024 * 500
                }
            ],
            RollbackAvailable = ["0.9.0"]
        };

        await manager.SaveChannelStateAsync("prod", state, TestContext.Current.CancellationToken);
        var loaded = await manager.LoadChannelStateAsync("prod", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal("prod", loaded.ChannelId);
        Assert.Equal("1.0.0", loaded.Current?.Version);
        Assert.Single(loaded.History);
        Assert.Single(loaded.RollbackAvailable);
    }

    [Fact]
    public async Task SaveAndLoadWorkspaceState_RoundTrip()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();

        var state = new WorkspaceState
        {
            PendingPublish =
            [
                new PendingPublishInfo
                {
                    Channel = "prod",
                    Version = "1.0.0",
                    StagedAt = DateTime.UtcNow
                }
            ],
            RecentOperations =
            [
                new RecentOperationInfo
                {
                    Type = "build",
                    Channel = "prod",
                    Version = "1.0.0",
                    Timestamp = DateTime.UtcNow,
                    Status = "success"
                }
            ]
        };

        await manager.SaveStateAsync(state, TestContext.Current.CancellationToken);
        var loaded = await manager.LoadStateAsync(TestContext.Current.CancellationToken);

        Assert.Single(loaded.PendingPublish);
        Assert.Single(loaded.RecentOperations);
        Assert.Equal("prod", loaded.PendingPublish[0].Channel);
        Assert.Equal("build", loaded.RecentOperations[0].Type);
    }

    [Fact]
    public async Task ValidateVersionPattern_ReturnsTrueForValidVersion()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();
        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.True(manager.ValidateVersionPattern("prod", "1.0.0"));
        Assert.True(manager.ValidateVersionPattern("prod", "2.5.10"));
        Assert.True(manager.ValidateVersionPattern("beta", "1.0.0-beta.1"));
    }

    [Fact]
    public async Task ValidateVersionPattern_ReturnsFalseForInvalidVersion()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();
        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.False(manager.ValidateVersionPattern("prod", "1.0.0-beta.1")); // beta format on prod
        Assert.False(manager.ValidateVersionPattern("prod", "v1.0.0")); // has v prefix
        Assert.False(manager.ValidateVersionPattern("beta", "1.0.0")); // missing -beta.N
    }

    [Fact]
    public async Task GetDefaultChannelId_ReturnsDefaultChannel()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();
        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        var defaultChannel = manager.GetDefaultChannelId();

        Assert.Equal("prod", defaultChannel);
    }

    [Fact]
    public async Task GetPublishProfile_ReturnsCorrectProfile()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        var config = CreateSampleConfig();
        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        var profile = manager.GetPublishProfile("prod");

        Assert.NotNull(profile);
        Assert.Equal("s3", profile.Type);
        Assert.Equal("test-game-cdn", profile.Bucket);
    }

    [Fact]
    public void GetVersions_ReturnsEmptyWhenNoVersions()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");

        var versions = manager.GetVersions("prod").ToList();

        Assert.Empty(versions);
    }

    [Fact]
    public void GetVersions_ReturnsCreatedVersions()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        manager.CreateChannelStructure("prod");
        manager.CreateVersionStructure("prod", "1.0.0");
        manager.CreateVersionStructure("prod", "1.0.1");
        manager.CreateVersionStructure("prod", "1.1.0");

        var versions = manager.GetVersions("prod").ToList();

        Assert.Equal(3, versions.Count);
        Assert.Contains("1.0.0", versions);
        Assert.Contains("1.0.1", versions);
        Assert.Contains("1.1.0", versions);
    }

    [Fact]
    public void FindWorkspace_FindsWorkspaceInCurrentDir()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        File.WriteAllText(manager.ConfigPath, "{}");

        var found = WorkspaceManager.FindWorkspace(_tempDir);

        Assert.NotNull(found);
        Assert.Equal(manager.WorkspacePath, found.WorkspacePath);
    }

    [Fact]
    public void FindWorkspace_FindsWorkspaceInParentDir()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();
        File.WriteAllText(manager.ConfigPath, "{}");

        var subDir = Path.Combine(_tempDir, "subdir", "deep");
        Directory.CreateDirectory(subDir);

        var found = WorkspaceManager.FindWorkspace(subDir);

        Assert.NotNull(found);
        Assert.Equal(manager.WorkspacePath, found.WorkspacePath);
    }

    [Fact]
    public void FindWorkspace_ReturnsNull_WhenNoWorkspace()
    {
        var found = WorkspaceManager.FindWorkspace(_tempDir);

        Assert.Null(found);
    }

    [Fact]
    public async Task CreateGitIgnoreAsync_CreatesFile()
    {
        var manager = WorkspaceManager.ForPath(_tempDir);
        manager.CreateDirectoryStructure();

        await manager.CreateGitIgnoreAsync(TestContext.Current.CancellationToken);

        var gitignorePath = Path.Combine(_tempDir, ".gitignore");
        Assert.True(File.Exists(gitignorePath));

        var content = await File.ReadAllTextAsync(gitignorePath, TestContext.Current.CancellationToken);
        Assert.Contains(".chunkferry/", content);
    }

    private static WorkspaceConfig CreateSampleConfig()
    {
        return new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo
            {
                Name = "Test Game",
                Id = "test-game"
            },
            Channels = new Dictionary<string, ChannelConfig>
            {
                ["prod"] = new ChannelConfig
                {
                    DisplayName = "Production",
                    IsDefault = true,
                    VersionPattern = @"^\d+\.\d+\.\d+$",
                    RetainVersions = 10,
                    Publish = new ChannelPublishConfig { Profile = "prod-cdn" }
                },
                ["beta"] = new ChannelConfig
                {
                    DisplayName = "Beta",
                    VersionPattern = @"^\d+\.\d+\.\d+-beta\.\d+$",
                    RetainVersions = 5,
                    Publish = new ChannelPublishConfig { Profile = "beta-cdn" }
                }
            },
            PublishProfiles = new Dictionary<string, PublishProfile>
            {
                ["prod-cdn"] = new PublishProfile
                {
                    Type = "s3",
                    Endpoint = "https://s3.amazonaws.com",
                    Bucket = "test-game-cdn",
                    Region = "us-east-1"
                },
                ["beta-cdn"] = new PublishProfile
                {
                    Type = "s3",
                    Endpoint = "https://s3.amazonaws.com",
                    Bucket = "test-game-cdn",
                    Region = "us-east-1"
                }
            }
        };
    }
}
