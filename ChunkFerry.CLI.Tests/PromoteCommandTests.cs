using ChunkFerry.CLI.Services;
using System.Text.Json;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.CLI.Commands;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// Version promotion through workspace operations.
/// </summary>
public class PromoteCommandTests : IDisposable
{
    private readonly string _tempDir;
    private readonly WorkspaceManager _workspace;

    public PromoteCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_promote_test_{Guid.NewGuid():N}");
        _workspace = ReleaseTestHelper.InitWorkspaceAsync(_tempDir, "beta", "prod").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task VersionPromotion_CopiesAllFiles()
    {
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1");
        var sourcePath = _workspace.GetVersionPath("beta", "1.0.0-beta.1");
        var targetPath = _workspace.GetVersionPath("prod", "1.0.0");

        // Promotion copies the whole version directory.
        CopyDirectory(sourcePath, targetPath);

        Assert.True(File.Exists(Path.Combine(targetPath, "chunks.bin.zst")));
        Assert.True(File.Exists(Path.Combine(targetPath, "manifest.json.zst")));
        var sourceBundles = Directory.GetFiles(_workspace.GetBundlesPath("beta", "1.0.0-beta.1"), "*.cfb");
        Assert.NotEmpty(sourceBundles);
        foreach (var bundle in sourceBundles)
            Assert.True(File.Exists(Path.Combine(_workspace.GetBundlesPath("prod", "1.0.0"), Path.GetFileName(bundle))));
    }

    [Fact]
    public async Task Promote_RewritesVersion_KeepsChunkTableHashValid()
    {
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1");
        var targetPath = _workspace.GetVersionPath("prod", "1.0.0");
        CopyDirectory(_workspace.GetVersionPath("beta", "1.0.0-beta.1"), targetPath);
        var chunksBefore = await File.ReadAllBytesAsync(Path.Combine(targetPath, "chunks.bin.zst"), TestContext.Current.CancellationToken);

        await ReleaseService.UpdateManifestVersionAsync(_workspace.GetManifestPath("prod", "1.0.0"), "1.0.0", TestContext.Current.CancellationToken);

        // Version changed, chunks.bin.zst byte-identical, and the loader's size/SHA-256 pin still holds
        var loaded = await ReleaseTestHelper.LoadAsync(targetPath);
        Assert.Equal("1.0.0", loaded.Manifest.Version);
        Assert.Equal(chunksBefore, await File.ReadAllBytesAsync(Path.Combine(targetPath, "chunks.bin.zst"), TestContext.Current.CancellationToken));
        Assert.Equal(3, loaded.Manifest.Files.Count);
    }

    [Fact]
    public async Task VersionPromotion_CreatesMetadataWithPromotedFrom()
    {
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1");

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0");

        var sourceMetadata = await _workspace.LoadVersionMetadataAsync("beta", "1.0.0-beta.1", TestContext.Current.CancellationToken);

        var targetMetadata = new VersionMetadata
        {
            Version = "1.0.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = sourceMetadata!.Build,
            Input = sourceMetadata.Input,
            Output = sourceMetadata.Output,
            Chunking = sourceMetadata.Chunking,
            PromotedFrom = new PromotedFromInfo
            {
                SourceChannel = "beta",
                SourceVersion = "1.0.0-beta.1",
                PromotedAt = DateTime.UtcNow,
                PromotedBy = Environment.MachineName
            }
        };

        await _workspace.SaveVersionMetadataAsync("prod", "1.0.0", targetMetadata, TestContext.Current.CancellationToken);

        var savedMetadata = await _workspace.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);
        Assert.NotNull(savedMetadata?.PromotedFrom);
        Assert.Equal("beta", savedMetadata.PromotedFrom.SourceChannel);
        Assert.Equal("1.0.0-beta.1", savedMetadata.PromotedFrom.SourceVersion);
    }

    [Fact]
    public async Task VersionPromotion_PreservesOriginalBuildInfo()
    {
        var originalBuildTime = DateTime.UtcNow.AddHours(-2);
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1", builtAt: originalBuildTime);

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0");

        var sourceMetadata = await _workspace.LoadVersionMetadataAsync("beta", "1.0.0-beta.1", TestContext.Current.CancellationToken);

        var targetMetadata = new VersionMetadata
        {
            Version = "1.0.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo
            {
                BuiltAt = sourceMetadata!.Build.BuiltAt,
                BuiltBy = sourceMetadata.Build.BuiltBy,
                Duration = sourceMetadata.Build.Duration,
                ChunkFerryVersion = sourceMetadata.Build.ChunkFerryVersion
            },
            Input = sourceMetadata.Input,
            Output = sourceMetadata.Output,
            Chunking = sourceMetadata.Chunking
        };

        await _workspace.SaveVersionMetadataAsync("prod", "1.0.0", targetMetadata, TestContext.Current.CancellationToken);

        var savedMetadata = await _workspace.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);
        Assert.Equal(originalBuildTime, savedMetadata!.Build.BuiltAt);
    }

    [Fact]
    public async Task VersionPromotion_UpdatesChannelState()
    {
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1");

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0");

        var sourceMetadata = await _workspace.LoadVersionMetadataAsync("beta", "1.0.0-beta.1", TestContext.Current.CancellationToken);

        var channelState = new ChannelState
        {
            ChannelId = "prod",
            DisplayName = "Production",
            History =
            [
                new VersionHistoryEntry
                {
                    Version = "1.0.0",
                    Status = VersionStatus.Staged,
                    BuiltAt = sourceMetadata!.Build.BuiltAt,
                    FileCount = sourceMetadata.Input.FileCount,
                    TotalSize = sourceMetadata.Input.TotalSize
                }
            ]
        };

        await _workspace.SaveChannelStateAsync("prod", channelState, TestContext.Current.CancellationToken);

        var savedState = await _workspace.LoadChannelStateAsync("prod", TestContext.Current.CancellationToken);
        Assert.NotNull(savedState);
        Assert.Single(savedState.History);
        Assert.Equal("1.0.0", savedState.History[0].Version);
        Assert.Equal(VersionStatus.Staged, savedState.History[0].Status);
    }

    [Fact]
    public async Task VersionPromotion_WithSameVersionName()
    {
        // Promote 1.0.0-beta.1 as 1.0.0-beta.1 to prod (same name)
        await SetupSourceVersionAsync("beta", "1.0.0-beta.1");

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0-beta.1");

        var sourceMetadata = await _workspace.LoadVersionMetadataAsync("beta", "1.0.0-beta.1", TestContext.Current.CancellationToken);

        var targetMetadata = new VersionMetadata
        {
            Version = "1.0.0-beta.1", // Same version string
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = sourceMetadata!.Build,
            Input = sourceMetadata.Input,
            Output = sourceMetadata.Output,
            Chunking = sourceMetadata.Chunking,
            PromotedFrom = new PromotedFromInfo
            {
                SourceChannel = "beta",
                SourceVersion = "1.0.0-beta.1",
                PromotedAt = DateTime.UtcNow,
                PromotedBy = "test"
            }
        };

        await _workspace.SaveVersionMetadataAsync("prod", "1.0.0-beta.1", targetMetadata, TestContext.Current.CancellationToken);

        Assert.True(_workspace.VersionExists("prod", "1.0.0-beta.1"));
        var savedMetadata = await _workspace.LoadVersionMetadataAsync("prod", "1.0.0-beta.1", TestContext.Current.CancellationToken);
        Assert.Equal("prod", savedMetadata!.Channel);
    }

    [Fact]
    public async Task PromotedFromInfo_SerializesCorrectly()
    {
        var promotedFrom = new PromotedFromInfo
        {
            SourceChannel = "beta",
            SourceVersion = "2.0.0-rc1",
            PromotedAt = DateTime.UtcNow,
            PromotedBy = "build-server-01"
        };

        var metadata = new VersionMetadata
        {
            Version = "2.0.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo { BuiltAt = DateTime.UtcNow, BuiltBy = "test" },
            Input = new InputInfo { Path = "/test", FileCount = 10, TotalSize = 1000 },
            Output = new OutputInfo { BundleCount = 5 },
            Chunking = new ChunkingInfo { Algorithm = "fastcdc-v1" },
            PromotedFrom = promotedFrom
        };

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "2.0.0");
        await _workspace.SaveVersionMetadataAsync("prod", "2.0.0", metadata, TestContext.Current.CancellationToken);
        var loaded = await _workspace.LoadVersionMetadataAsync("prod", "2.0.0", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded?.PromotedFrom);
        Assert.Equal("beta", loaded.PromotedFrom.SourceChannel);
        Assert.Equal("2.0.0-rc1", loaded.PromotedFrom.SourceVersion);
        Assert.Equal("build-server-01", loaded.PromotedFrom.PromotedBy);
    }

    [Fact]
    public async Task BasedOnInfo_SerializesCorrectly()
    {
        var basedOn = new BasedOnInfo
        {
            Channel = "prod",
            Version = "1.5.0",
            BaseBuiltAt = DateTime.UtcNow.AddDays(-7)
        };

        var metadata = new VersionMetadata
        {
            Version = "1.6.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo { BuiltAt = DateTime.UtcNow, BuiltBy = "test" },
            Input = new InputInfo { Path = "/test", FileCount = 10, TotalSize = 1000 },
            Output = new OutputInfo { BundleCount = 5 },
            Chunking = new ChunkingInfo { Algorithm = "fastcdc-v1" },
            BasedOn = basedOn
        };

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.6.0");
        await _workspace.SaveVersionMetadataAsync("prod", "1.6.0", metadata, TestContext.Current.CancellationToken);
        var loaded = await _workspace.LoadVersionMetadataAsync("prod", "1.6.0", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded?.BasedOn);
        Assert.Equal("prod", loaded.BasedOn.Channel);
        Assert.Equal("1.5.0", loaded.BasedOn.Version);
    }

    [Fact]
    public async Task FileOverrides_SerializeCorrectly()
    {
        var overrides = new Dictionary<string, FileOverride>
        {
            ["config/settings.ini"] = new FileOverride
            {
                Strategy = UpdateStrategy.CreateOnly,
                SetAt = DateTime.UtcNow,
                Reason = "User configuration file"
            },
            ["data/large.pak"] = new FileOverride
            {
                Strategy = UpdateStrategy.AlwaysCompressed,
                SetAt = DateTime.UtcNow,
                Reason = "Performance optimization"
            }
        };

        var metadata = new VersionMetadata
        {
            Version = "1.0.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo { BuiltAt = DateTime.UtcNow, BuiltBy = "test" },
            Input = new InputInfo { Path = "/test", FileCount = 10, TotalSize = 1000 },
            Output = new OutputInfo { BundleCount = 5 },
            Chunking = new ChunkingInfo { Algorithm = "fastcdc-v1" },
            FileOverrides = overrides
        };

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0");
        await _workspace.SaveVersionMetadataAsync("prod", "1.0.0", metadata, TestContext.Current.CancellationToken);
        var loaded = await _workspace.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded?.FileOverrides);
        Assert.Equal(2, loaded.FileOverrides.Count);
        Assert.Equal(UpdateStrategy.CreateOnly, loaded.FileOverrides["config/settings.ini"].Strategy);
        Assert.Equal("Performance optimization", loaded.FileOverrides["data/large.pak"].Reason);
    }

    [Fact]
    public async Task ComparisonInfo_SerializesCorrectly()
    {
        var metadata = new VersionMetadata
        {
            Version = "1.1.0",
            Channel = "prod",
            Status = VersionStatus.Staged,
            Build = new BuildInfo { BuiltAt = DateTime.UtcNow, BuiltBy = "test" },
            Input = new InputInfo { Path = "/test", FileCount = 100, TotalSize = 10000 },
            Output = new OutputInfo { BundleCount = 50 },
            Chunking = new ChunkingInfo { Algorithm = "fastcdc-v1" },
            Comparison = new ComparisonInfo
            {
                NewFiles = 5,
                ModifiedFiles = 20,
                DeletedFiles = 3,
                UnchangedFiles = 72
            }
        };

        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.1.0");
        await _workspace.SaveVersionMetadataAsync("prod", "1.1.0", metadata, TestContext.Current.CancellationToken);
        var loaded = await _workspace.LoadVersionMetadataAsync("prod", "1.1.0", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded?.Comparison);
        Assert.Equal(5, loaded.Comparison.NewFiles);
        Assert.Equal(20, loaded.Comparison.ModifiedFiles);
        Assert.Equal(3, loaded.Comparison.DeletedFiles);
        Assert.Equal(72, loaded.Comparison.UnchangedFiles);
    }

    #region Helper Methods

    private async Task SetupSourceVersionAsync(string channel, string version, DateTime? builtAt = null)
    {
        await ReleaseTestHelper.BuildVersionAsync(_workspace, channel, version,
            ("game.exe", 10000, UpdateStrategy.Delta),
            ("data.pak", 50000, UpdateStrategy.Delta),
            ("config.ini", 500, UpdateStrategy.HashCheck));

        var metadata = new VersionMetadata
        {
            Version = version,
            Channel = channel,
            Status = VersionStatus.Staged,
            Build = new BuildInfo
            {
                BuiltAt = builtAt ?? DateTime.UtcNow,
                BuiltBy = "test-machine",
                Duration = 45.5,
                ChunkFerryVersion = "1.0.0"
            },
            Input = new InputInfo
            {
                Path = "/test/input",
                FileCount = 3,
                TotalSize = 60500
            },
            Output = new OutputInfo
            {
                BundleCount = 2,
                BundleTotalSize = 1000
            },
            Chunking = new ChunkingInfo
            {
                Algorithm = "fastcdc-v1",
                MinChunkSize = 4096,
                AvgChunkSize = 16384,
                MaxChunkSize = 65536
            }
        };

        await _workspace.SaveVersionMetadataAsync(channel, version, metadata);
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            File.Copy(file, Path.Combine(targetDir, fileName), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var dirName = Path.GetFileName(dir);
            CopyDirectory(dir, Path.Combine(targetDir, dirName));
        }
    }

    #endregion
}
