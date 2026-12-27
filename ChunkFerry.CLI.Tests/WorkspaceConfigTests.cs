using ChunkFerry.Common.Chunking;
using System.Text.Json;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// Workspace configuration round-trips through the source-generated (AOT) JSON context.
/// </summary>
public class WorkspaceConfigTests
{
    /// <summary>Workspace files write camelCase enums, like the <c>--json</c> envelope.</summary>
    [Fact]
    public void WorkspaceEnums_RoundTripCamelCase()
    {
        var entry = new VersionHistoryEntry { Version = "1.0.0", Status = VersionStatus.Live };
        var json = JsonSerializer.Serialize(entry, WorkspaceJsonContext.Default.VersionHistoryEntry);
        Assert.Contains("\"status\": \"live\"", json);

        var rule = new ManagedRuleConfig { Kind = "include", Pattern = "**", Strategy = UpdateStrategy.AlwaysCompressed };
        Assert.Contains("\"strategy\": \"alwaysCompressed\"",
            JsonSerializer.Serialize(rule, WorkspaceJsonContext.Default.ManagedRuleConfig));

        Assert.Equal(VersionStatus.Live, JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.VersionHistoryEntry)!.Status);
    }

    [Fact]
    public void WorkspaceConfig_RoundTrip_PreservesSigningPaths()
    {
        var config = CreateSampleConfig();
        config.Signing = new SigningConfig
        {
            KeyPath = "keys/signing.key",
            AdditionalKeyPaths = ["keys/next.key"],
            TrustedKeyPaths = ["keys/signing.pub.pem"],
        };

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);
        var back = JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.WorkspaceConfig)!;

        Assert.Contains("\"keyPath\"", json);
        Assert.DoesNotContain("BEGIN", json);
        Assert.Equal("keys/signing.key", back.Signing!.KeyPath);
        Assert.Equal(["keys/next.key"], back.Signing.AdditionalKeyPaths);
        Assert.Equal(["keys/signing.pub.pem"], back.Signing.TrustedKeyPaths);
    }

    [Fact]
    public void WorkspaceConfig_Signing_HasNoKeyMaterialProperty()
    {
        // Paths only: TrustedKeyPaths names public key files.
        var names = typeof(SigningConfig).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal);
        Assert.Equal(["AdditionalKeyPaths", "KeyPath", "TrustedKeyPaths"], names);
    }

    [Fact]
    public void WorkspaceConfig_SerializesAndDeserializes_RoundTrip()
    {
        var config = CreateSampleConfig();

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);
        var deserialized = JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.WorkspaceConfig);

        Assert.NotNull(deserialized);
        Assert.Equal(config.SchemaVersion, deserialized.SchemaVersion);
        Assert.Equal(config.Project.Name, deserialized.Project.Name);
        Assert.Equal(config.Project.Id, deserialized.Project.Id);
        Assert.Equal(config.Channels.Count, deserialized.Channels.Count);
        Assert.Equal(config.PublishProfiles.Count, deserialized.PublishProfiles.Count);
    }

    [Fact]
    public void WorkspaceConfig_SerializesWithCamelCase()
    {
        var config = CreateSampleConfig();

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);

        Assert.Contains("\"schemaVersion\"", json);
        Assert.Contains("\"project\"", json);
        Assert.Contains("\"channels\"", json);
        Assert.DoesNotContain("\"SchemaVersion\"", json);
        Assert.DoesNotContain("\"Project\"", json);
    }

    [Fact]
    public void WorkspaceConfig_OmitsNullValues()
    {
        var config = new WorkspaceConfig
        {
            Project = new ProjectInfo
            {
                Name = "TestProject",
                Id = "test-project",
                Description = null // omitted
            }
        };

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);

        Assert.DoesNotContain("\"description\"", json);
    }

    [Fact]
    public void ChannelConfig_SerializesWithAllProperties()
    {
        var config = CreateSampleConfig();

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);

        Assert.Contains("\"displayName\"", json);
        Assert.Contains("\"versionPattern\"", json);
        Assert.Contains("\"retainVersions\"", json);
        Assert.Contains("\"isDefault\"", json);
    }

    [Fact]
    public void PublishProfile_RoundTrips()
    {
        var profile = new PublishProfile
        {
            Type = "s3",
            Endpoint = "https://s3.amazonaws.com",
            Bucket = "test-bucket",
            Region = "us-east-1",
            PublicUrl = "https://cdn.example.com"
        };

        var json = JsonSerializer.Serialize(profile, WorkspaceJsonContext.Default.PublishProfile);
        var deserialized = JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.PublishProfile);

        Assert.NotNull(deserialized);
        Assert.Equal("s3", deserialized.Type);
        Assert.Equal("https://s3.amazonaws.com", deserialized.Endpoint);
        Assert.Equal("test-bucket", deserialized.Bucket);
        Assert.Equal("us-east-1", deserialized.Region);
    }

    [Fact]
    public void ChunkingDefaults_HasCorrectDefaultValues()
    {
        var defaults = new ChunkingDefaults();

        Assert.Equal("fastcdc-v1", defaults.Algorithm);
        Assert.Equal(ChunkingOptions.LargeFiles.MinSize, defaults.MinChunkSize);
        Assert.Equal(ChunkingOptions.LargeFiles.AverageSize, defaults.AvgChunkSize);
        Assert.Equal(ChunkingOptions.LargeFiles.MaxSize, defaults.MaxChunkSize);
    }

    [Fact]
    public void ManagedPreset_RoundTrips_AndMapsToManagedSet()
    {
        var config = CreateSampleConfig();
        config.Defaults!.Managed = new ManagedConfig
        {
            Preset = "vanilla-uo",
            Rules = [new ManagedRuleConfig { Kind = "include", Pattern = "Data/*.uop", Strategy = UpdateStrategy.Delta }],
            Exclude = ["Mods/**"],
        };

        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig);
        var back = JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.WorkspaceConfig)!;

        Assert.Contains("\"managed\"", json);
        Assert.Contains("\"preset\": \"vanilla-uo\"", json);
        Assert.Contains("\"strategy\": \"delta\"", json);
        var set = back.Defaults!.Managed!.ToManagedSet();
        Assert.Equal(ManagedMode.Rules, set.Mode);
        // Preset rules first, then the config's rules, then its excludes (which therefore win).
        Assert.Equal([.. UopPresets.VanillaUo.Rules,
            new ManagedRule(ManagedRuleKind.Include, "Data/*.uop", UpdateStrategy.Delta),
            new ManagedRule(ManagedRuleKind.Exclude, "Mods/**")], set.Rules);
    }

    /// <summary>Workspaces made by a release candidate have this removed setting.</summary>
    [Fact]
    public void RemovedMinDeltaSize_InAnOldConfig_IsIgnored()
    {
        var json = JsonSerializer.Serialize(CreateSampleConfig(), WorkspaceJsonContext.Default.WorkspaceConfig);
        json = json.Replace("\"avgChunkSize\":", "\"minDeltaSize\": 65536,\n \"avgChunkSize\":", StringComparison.Ordinal);
        Assert.Contains("minDeltaSize", json);

        var back = JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.WorkspaceConfig)!;

        Assert.Equal(CreateSampleConfig().Defaults!.Chunking!.AvgChunkSize, back.Defaults!.Chunking!.AvgChunkSize);
        Assert.DoesNotContain("minDeltaSize", JsonSerializer.Serialize(back, WorkspaceJsonContext.Default.WorkspaceConfig));
    }

    [Fact]
    public void ManagedRule_UnknownStrategy_FailsToLoad_NamingTheField()
    {
        var config = CreateSampleConfig();
        config.Defaults!.Managed = new ManagedConfig
        {
            Rules = [new ManagedRuleConfig { Kind = "include", Pattern = "*.uop", Strategy = UpdateStrategy.Delta }],
        };
        var json = JsonSerializer.Serialize(config, WorkspaceJsonContext.Default.WorkspaceConfig)
            .Replace("\"strategy\": \"delta\"", "\"strategy\": \"Frobnicate\"", StringComparison.Ordinal);
        Assert.Contains("Frobnicate", json);

        var ex = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.WorkspaceConfig));
        Assert.Contains("$.defaults.managed.rules[0].strategy", ex.Message);
    }

    [Fact]
    public void ManagedConfig_NoPresetNoRules_IsExact_UoPackPresetIsExact()
    {
        Assert.Equal(ManagedSet.Exact, new ManagedConfig().ToManagedSet());
        Assert.Equal(ManagedSet.Exact, new ManagedConfig { Preset = "UO-PACK" }.ToManagedSet());
    }

    [Fact]
    public void ManagedConfig_UnknownPreset_ThrowsWithValidNames()
    {
        var ex = Assert.Throws<WorkspaceException>(() => new ManagedConfig { Preset = "vanila-uo" }.ToManagedSet());
        Assert.Contains("vanila-uo", ex.Message);
        Assert.Contains("uo-pack", ex.Message);
        Assert.Contains("vanilla-uo", ex.Message);
    }

    [Theory]
    [InlineData("include", "Data\\*.mul", "unsupported character")]
    [InlineData("include", "a//b", "empty segment")]
    [InlineData("exclude", "", "empty")]
    [InlineData("ignore", "*.cfg", "kind")]
    [InlineData(null, "*.cfg", "kind")]
    public void ManagedConfig_InvalidRule_ThrowsClearError(string? kind, string pattern, string expected)
    {
        var config = new ManagedConfig { Rules = [new ManagedRuleConfig { Kind = kind!, Pattern = pattern }] };
        var ex = Assert.Throws<WorkspaceException>(config.ToManagedSet);
        Assert.Contains("managed", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void ManagedConfig_NullPatternOrExclude_ThrowsConfigError()
    {
        var ex = Assert.Throws<WorkspaceException>(() =>
            new ManagedConfig { Rules = [new ManagedRuleConfig { Kind = "include", Pattern = null! }] }.ToManagedSet());
        Assert.Contains("rule 0 has no pattern", ex.Message);

        // As JSON would bind it: "rules": [{ "kind": "include" }], "exclude": [null]
        var config = JsonSerializer.Deserialize(
            """{"rules":[{"kind":"include","pattern":"**"}],"exclude":[null]}""",
            WorkspaceJsonContext.Default.ManagedConfig)!;
        ex = Assert.Throws<WorkspaceException>(config.ToManagedSet);
        Assert.Contains("exclude 0 is null", ex.Message);
        config = JsonSerializer.Deserialize("""{"rules":[{"kind":"include"}]}""", WorkspaceJsonContext.Default.ManagedConfig)!;
        Assert.Contains("no pattern", Assert.Throws<WorkspaceException>(config.ToManagedSet).Message);
    }

    [Fact]
    public void ManagedConfig_ExactModeWithRules_Or_ExcludeStrategy_Throws()
    {
        Assert.Throws<WorkspaceException>(() =>
            new ManagedConfig { Mode = "exact", Preset = "vanilla-uo" }.ToManagedSet());
        Assert.Throws<WorkspaceException>(() =>
            new ManagedConfig { Mode = "sometimes" }.ToManagedSet());
        Assert.Throws<WorkspaceException>(() => new ManagedConfig
        {
            Rules = [new ManagedRuleConfig { Kind = "include", Pattern = "**" },
                new ManagedRuleConfig { Kind = "exclude", Pattern = "*.cfg", Strategy = UpdateStrategy.Delta }],
        }.ToManagedSet());
    }

    [Fact]
    public async Task LoadConfig_InvalidManagedPattern_FailsAtLoad()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chunkferry_wscfg_" + Guid.NewGuid().ToString("N"));
        try
        {
            var manager = await ReleaseTestHelper.InitWorkspaceAsync(dir, "prod");
            var config = await manager.LoadConfigAsync(TestContext.Current.CancellationToken);
            config.Defaults!.Managed = new ManagedConfig { Exclude = ["[abc]"] };
            await manager.SaveConfigAsync(config, TestContext.Current.CancellationToken);

            var ex = await Assert.ThrowsAsync<WorkspaceException>(() =>
                WorkspaceManager.ForPath(dir).LoadConfigAsync(TestContext.Current.CancellationToken));
            Assert.Contains("[abc]", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static WorkspaceConfig CreateSampleConfig()
    {
        return new WorkspaceConfig
        {
            SchemaVersion = 1,
            Project = new ProjectInfo
            {
                Name = "Test Game",
                Id = "test-game",
                Description = "A test game for unit testing"
            },
            Defaults = new BuildDefaults
            {
                InputPath = "/path/to/game",
                Chunking = new ChunkingDefaults
                {
                    Algorithm = "fastcdc-v1",
                    MinChunkSize = 4096,
                    AvgChunkSize = 16384,
                    MaxChunkSize = 65536
                },
            },
            Channels = new Dictionary<string, ChannelConfig>
            {
                ["prod"] = new ChannelConfig
                {
                    DisplayName = "Production",
                    Description = "Stable releases",
                    IsDefault = true,
                    VersionPattern = @"^\d+\.\d+\.\d+$",
                    RetainVersions = 10,
                    Publish = new ChannelPublishConfig
                    {
                        Profile = "prod-cdn"
                    }
                },
                ["beta"] = new ChannelConfig
                {
                    DisplayName = "Beta",
                    Description = "Pre-release testing",
                    IsDefault = false,
                    VersionPattern = @"^\d+\.\d+\.\d+-beta\.\d+$",
                    RetainVersions = 5,
                    Publish = new ChannelPublishConfig
                    {
                        Profile = "beta-cdn",
                        Prefix = "beta/"
                    }
                }
            },
            PublishProfiles = new Dictionary<string, PublishProfile>
            {
                ["prod-cdn"] = new PublishProfile
                {
                    Type = "s3",
                    Endpoint = "https://s3.amazonaws.com",
                    Bucket = "test-game-cdn",
                    Region = "us-east-1",
                    PublicUrl = "https://cdn.testgame.com"
                },
                ["beta-cdn"] = new PublishProfile
                {
                    Type = "s3",
                    Endpoint = "https://s3.amazonaws.com",
                    Bucket = "test-game-cdn",
                    Region = "us-east-1",
                    PublicUrl = "https://beta.cdn.testgame.com"
                }
            }
        };
    }
}
