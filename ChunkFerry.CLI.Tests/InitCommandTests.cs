using System.Text.Json;
using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// Workspace initialization through WorkspaceManager: structure and configuration files.
/// </summary>
public class InitCommandTests : IDisposable
{
    private readonly string _tempDir;

    public InitCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_init_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public async Task Init_CreatesWorkspaceStructure()
    {
        var workspacePath = Path.Combine(_tempDir, "my-game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        var channels = new[] { "prod", "beta", "dev" };

        manager.CreateDirectoryStructure();
        foreach (var channel in channels)
        {
            manager.CreateChannelStructure(channel);
        }

        Assert.True(Directory.Exists(manager.InternalPath));
        Assert.True(Directory.Exists(manager.ChannelsPath));
        foreach (var channel in channels)
        {
            Assert.True(Directory.Exists(manager.GetChannelPath(channel)));
        }
    }

    [Fact]
    public async Task Init_CreatesConfigWithCorrectDefaults()
    {
        var workspacePath = Path.Combine(_tempDir, "test-project");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo
            {
                Name = "Test Project",
                Id = "test-project",
                Description = "A test project"
            },
            Defaults = new BuildDefaults
            {
                Chunking = new ChunkingDefaults
                {
                    Algorithm = "fastcdc-v1",
                    MinChunkSize = 4096,
                    AvgChunkSize = 16384,
                    MaxChunkSize = 65536
                },
            }
        };

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var loaded = await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, loaded.SchemaVersion);
        Assert.Equal("Test Project", loaded.Project.Name);
        Assert.Equal("test-project", loaded.Project.Id);
        Assert.Equal("fastcdc-v1", loaded.Defaults?.Chunking?.Algorithm);
        Assert.Equal(4096, loaded.Defaults?.Chunking?.MinChunkSize);
    }

    [Fact]
    public async Task Init_CreatesChannelStates()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var channels = new[] { "prod", "beta" };
        foreach (var channel in channels)
        {
            manager.CreateChannelStructure(channel);
            await manager.SaveChannelStateAsync(channel, new ChannelState
            {
                ChannelId = channel,
                DisplayName = char.ToUpper(channel[0]) + channel[1..]
            }, TestContext.Current.CancellationToken);
        }

        var prodState = await manager.LoadChannelStateAsync("prod", TestContext.Current.CancellationToken);
        var betaState = await manager.LoadChannelStateAsync("beta", TestContext.Current.CancellationToken);

        Assert.NotNull(prodState);
        Assert.Equal("prod", prodState.ChannelId);
        Assert.Equal("Prod", prodState.DisplayName);
        Assert.Null(prodState.Current);

        Assert.NotNull(betaState);
        Assert.Equal("beta", betaState.ChannelId);
        Assert.Equal("Beta", betaState.DisplayName);
    }

    [Fact]
    public async Task Init_CreatesEmptyWorkspaceState()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        await manager.SaveStateAsync(new WorkspaceState(), TestContext.Current.CancellationToken);
        var state = await manager.LoadStateAsync(TestContext.Current.CancellationToken);

        Assert.Empty(state.PendingPublish);
        Assert.Empty(state.RecentOperations);
        Assert.Empty(state.ActiveBuilds);
    }

    [Fact]
    public async Task Init_CreatesGitIgnore()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        await manager.CreateGitIgnoreAsync(TestContext.Current.CancellationToken);

        var gitignorePath = Path.Combine(workspacePath, ".gitignore");
        Assert.True(File.Exists(gitignorePath));
        var content = await File.ReadAllTextAsync(gitignorePath, TestContext.Current.CancellationToken);
        Assert.Contains(".chunkferry/", content);
    }

    [Fact]
    public async Task Init_ChannelConfigHasVersionPattern()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo { Name = "Game", Id = "game" },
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
                ["prod-cdn"] = new PublishProfile { Type = "s3", Endpoint = "https://s3.amazonaws.com", Bucket = "game-cdn" },
                ["beta-cdn"] = new PublishProfile { Type = "s3", Endpoint = "https://s3.amazonaws.com", Bucket = "game-cdn" }
            }
        };

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.True(manager.ValidateVersionPattern("prod", "1.0.0"));
        Assert.True(manager.ValidateVersionPattern("prod", "2.5.10"));
        Assert.False(manager.ValidateVersionPattern("prod", "1.0.0-beta.1"));
        Assert.False(manager.ValidateVersionPattern("prod", "v1.0.0"));

        Assert.True(manager.ValidateVersionPattern("beta", "1.0.0-beta.1"));
        Assert.True(manager.ValidateVersionPattern("beta", "2.0.0-beta.5"));
        Assert.False(manager.ValidateVersionPattern("beta", "1.0.0"));
    }

    [Fact]
    public async Task Init_PublishProfilesConfigured()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo { Name = "Game", Id = "game" },
            Channels = new Dictionary<string, ChannelConfig>
            {
                ["prod"] = new ChannelConfig
                {
                    DisplayName = "Production",
                    IsDefault = true,
                    Publish = new ChannelPublishConfig { Profile = "prod-cdn" }
                }
            },
            PublishProfiles = new Dictionary<string, PublishProfile>
            {
                ["prod-cdn"] = new PublishProfile
                {
                    Type = "s3",
                    Endpoint = "https://s3.amazonaws.com",
                    Bucket = "game-cdn",
                    Region = "us-east-1",
                    PublicUrl = "https://cdn.game.com",
                }
            }
        };

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);
        var profile = manager.GetPublishProfile("prod");

        Assert.NotNull(profile);
        Assert.Equal("s3", profile.Type);
        Assert.Equal("game-cdn", profile.Bucket);
        Assert.Equal("us-east-1", profile.Region);
        Assert.Equal("https://cdn.game.com", profile.PublicUrl);
    }

    [Fact]
    public async Task Init_GetDefaultChannelId_ReturnsFirstChannel()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo { Name = "Game", Id = "game" },
            Channels = new Dictionary<string, ChannelConfig>
            {
                ["staging"] = new ChannelConfig { DisplayName = "Staging", IsDefault = false },
                ["prod"] = new ChannelConfig { DisplayName = "Production", IsDefault = true },
                ["dev"] = new ChannelConfig { DisplayName = "Dev", IsDefault = false }
            }
        };

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        await manager.LoadConfigAsync(TestContext.Current.CancellationToken);
        var defaultChannel = manager.GetDefaultChannelId();

        Assert.Equal("prod", defaultChannel);
    }

    [Fact]
    public async Task Init_ConfigJsonIsValidFormat()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo { Name = "My Game", Id = "my-game" },
            Channels = new Dictionary<string, ChannelConfig>
            {
                ["prod"] = new ChannelConfig { DisplayName = "Production", IsDefault = true }
            }
        };

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);

        // camelCase, indented.
        var json = await File.ReadAllTextAsync(manager.ConfigPath, TestContext.Current.CancellationToken);
        Assert.Contains("\"schemaVersion\"", json);
        Assert.Contains("\"project\"", json);
        Assert.Contains("\"name\"", json);
        Assert.DoesNotContain("\"SchemaVersion\"", json);
        Assert.DoesNotContain("\"Project\"", json);

        var doc = JsonDocument.Parse(json);
        Assert.NotNull(doc);
    }

    [Fact]
    public void Init_WorkspaceAlreadyExists_CanBeDetected()
    {
        var workspacePath = Path.Combine(_tempDir, "existing");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        // A config file marks an existing workspace.
        File.WriteAllText(manager.ConfigPath, "{}");

        var newManager = WorkspaceManager.ForPath(workspacePath);

        Assert.True(newManager.Exists);
    }

    [Fact]
    public void Init_FindWorkspace_FindsExistingWorkspace()
    {
        var workspacePath = Path.Combine(_tempDir, "game-project");
        var subDir = Path.Combine(workspacePath, "src", "deep", "nested");
        Directory.CreateDirectory(workspacePath);
        Directory.CreateDirectory(subDir);

        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();
        File.WriteAllText(manager.ConfigPath, "{}");

        var found = WorkspaceManager.FindWorkspace(subDir);

        Assert.NotNull(found);
        Assert.Equal(Path.GetFullPath(workspacePath), found.WorkspacePath);
    }

    [Fact]
    public async Task Init_MultipleChannels_EachHasCorrectConfig()
    {
        var workspacePath = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(workspacePath);
        var manager = WorkspaceManager.ForPath(workspacePath);
        manager.CreateDirectoryStructure();

        var channels = new[] { "prod", "beta", "dev", "nightly" };
        var config = new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo { Name = "Game", Id = "game" }
        };

        foreach (var channel in channels)
        {
            manager.CreateChannelStructure(channel);
            config.Channels[channel] = new ChannelConfig
            {
                DisplayName = char.ToUpper(channel[0]) + channel[1..],
                IsDefault = channel == "prod"
            };

            await manager.SaveChannelStateAsync(channel, new ChannelState
            {
                ChannelId = channel,
                DisplayName = config.Channels[channel].DisplayName
            }, TestContext.Current.CancellationToken);
        }

        await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);

        var loaded = await manager.LoadConfigAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, loaded.Channels.Count);
        Assert.True(loaded.Channels["prod"].IsDefault);
        Assert.False(loaded.Channels["beta"].IsDefault);

        foreach (var channel in channels)
        {
            Assert.True(Directory.Exists(manager.GetChannelPath(channel)));
            var state = await manager.LoadChannelStateAsync(channel, TestContext.Current.CancellationToken);
            Assert.NotNull(state);
            Assert.Equal(channel, state.ChannelId);
        }
    }
}
