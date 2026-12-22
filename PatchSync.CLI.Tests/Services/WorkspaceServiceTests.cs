using System.Net;
using System.Text.Json;
using PatchSync.CLI.Services;
using PatchSync.CLI.Services.Output;
using PatchSync.CLI.Signing;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.SDK.Storage;

namespace PatchSync.CLI.Tests.Services;

public sealed class WorkspaceServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "patchsync_wsvc_" + Guid.NewGuid().ToString("N"));
    private readonly WorkspaceService _service = new();

    public WorkspaceServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder(string name) => Path.Combine(_root, name);

    private static StorageSettings Storage(string bucket = "shard-cdn") =>
        new("https://r2.example.net", bucket, "auto", "files", "https://cdn.shard.example.org");

    private static string ConfigText(string folder) =>
        File.ReadAllText(Path.Combine(folder, WorkspaceManager.WorkspaceConfigFileName));

    private async Task<WorkspaceManager> InitAsync(string folder, params string[] channels)
    {
        var result = await _service.InitAsync(new InitRequest(folder, Channels: channels.Length == 0 ? null : channels), null, Ct);
        Assert.True(result.Ok, result.Error?.Message);
        return WorkspaceManager.ForPath(folder);
    }

    // ---- init ----

    [Fact]
    public async Task Init_EmptyFolder_CreatesWorkspaceAndGitignoreWithKeyPattern()
    {
        var folder = Folder("my shard é");

        var result = await _service.InitAsync(new InitRequest(folder, Name: "My Shard"), null, Ct);

        Assert.True(result.Ok);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var data = result.Data!;
        Assert.False(data.AlreadyExisted);
        Assert.True(data.Updated);
        Assert.Equal(Path.GetFullPath(folder), data.WorkspacePath);
        Assert.Equal("prod", data.Channel);
        Assert.Equal(["prod", "beta", "dev"], data.Channels);

        var manager = WorkspaceManager.ForPath(folder);
        Assert.True(manager.Exists);
        var config = await manager.LoadConfigAsync(Ct);
        Assert.Equal("My Shard", config.Project.Name);
        Assert.Equal("my-shard", config.Project.Id);
        Assert.True(config.Channels["prod"].IsDefault);
        foreach (var channel in data.Channels)
        {
            Assert.True(Directory.Exists(manager.GetChannelPath(channel)));
            Assert.NotNull(await manager.LoadChannelStateAsync(channel, Ct));
        }
        Assert.True(File.Exists(manager.StatePath));

        var gitignore = File.ReadAllLines(Path.Combine(folder, ".gitignore")).Select(l => l.Trim());
        Assert.Contains("*.key", gitignore);
        Assert.Contains(".patchsync/", gitignore);
    }

    [Fact]
    public async Task Init_NewConfig_HasNoCompressionSetting()
    {
        var folder = Folder("ws");
        await InitAsync(folder);

        using var doc = JsonDocument.Parse(ConfigText(folder));
        Assert.False(doc.RootElement.GetProperty("defaults").TryGetProperty("compression", out _));
    }

    [Fact]
    public async Task Init_OldConfigWithCompression_StillLoads()
    {
        var folder = Folder("ws");
        await InitAsync(folder);
        var path = Path.Combine(folder, WorkspaceManager.WorkspaceConfigFileName);
        var text = File.ReadAllText(path).Replace(
            "\"defaults\": {", "\"defaults\": {\n    \"compression\": { \"enabled\": true, \"algorithm\": \"zstd\", \"level\": 9 },");
        File.WriteAllText(path, text);

        var status = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.True(status.Ok, status.Error?.Message);
    }

    [Fact]
    public async Task Init_Twice_IsIdempotent_AlreadyExistedTrue_NoOverwrite()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder);
        var config = await manager.LoadConfigAsync(Ct);
        config.Project.Description = "edited by the owner";
        await manager.SaveConfigAsync(config, Ct);
        var channelState = (await manager.LoadChannelStateAsync("prod", Ct))!;
        channelState.History.Add(new VersionHistoryEntry { Version = "1.0.0", BuiltAt = DateTime.UtcNow });
        await manager.SaveChannelStateAsync("prod", channelState, Ct);
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "custom\n");
        var before = ConfigText(folder);

        var result = await _service.InitAsync(new InitRequest(folder, Name: "Other", Channels: ["live"]), null, Ct);

        Assert.True(result.Ok);
        Assert.True(result.Data!.AlreadyExisted);
        Assert.False(result.Data.Updated);
        Assert.Equal("prod", result.Data.Channel);
        Assert.Equal(before, ConfigText(folder));
        Assert.Single((await manager.LoadChannelStateAsync("prod", Ct))!.History);
        Assert.Equal("custom\n", File.ReadAllText(Path.Combine(folder, ".gitignore")));
        Assert.False(Directory.Exists(manager.GetChannelPath("live")));
    }

    [Fact]
    public async Task Init_ChannelsAndDefaultChannel()
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(new InitRequest(folder, Channel: "live", Channels: ["test", "beta"]), null, Ct);

        Assert.True(result.Ok);
        Assert.Equal("live", result.Data!.Channel);
        Assert.Equal(["live", "test", "beta"], result.Data.Channels);
        var config = await WorkspaceManager.ForPath(folder).LoadConfigAsync(Ct);
        Assert.True(config.Channels["live"].IsDefault);
        Assert.False(config.Channels["test"].IsDefault);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData(".hidden")]
    public async Task Init_InvalidChannelName_ExitUsage_CreatesNothing(string channel)
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(new InitRequest(folder, Channels: ["prod", channel]), null, Ct);

        Assert.False(result.Ok);
        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("init.invalidChannel", result.Error!.Code);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Init_WithStorage_WritesProfileWithoutSecrets()
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(new InitRequest(folder, Storage: Storage(), Channels: ["prod", "beta"]), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var config = await WorkspaceManager.ForPath(folder).LoadConfigAsync(Ct);
        foreach (var channel in new[] { "prod", "beta" })
        {
            var profile = config.PublishProfiles[config.Channels[channel].Publish!.Profile];
            Assert.Equal("https://r2.example.net", profile.Endpoint);
            Assert.Equal("shard-cdn", profile.Bucket);
            Assert.Equal("auto", profile.Region);
            Assert.Equal("files", profile.Prefix);
            Assert.Equal("https://cdn.shard.example.org", profile.PublicUrl);
        }

        var text = ConfigText(folder);
        Assert.DoesNotContain("accessKey", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretKey", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Init_StorageConfigured_OnlyWhenTheDefaultChannelHasRealStorage()
    {
        var plain = await _service.InitAsync(new InitRequest(Folder("plain")), null, Ct);
        var withStorage = await _service.InitAsync(new InitRequest(Folder("stored"), Storage: Storage()), null, Ct);
        var addedLater = await _service.InitAsync(new InitRequest(Folder("plain"), Storage: Storage()), null, Ct);

        Assert.False(plain.Data!.StorageConfigured);
        Assert.True(withStorage.Data!.StorageConfigured);
        Assert.True(addedLater.Data!.StorageConfigured);
    }

    [Fact]
    public async Task Init_StorageOnPlainWorkspace_ReplacesPlaceholderProfiles()
    {
        var folder = Folder("ws");
        await InitAsync(folder, "prod");

        var result = await _service.InitAsync(new InitRequest(folder, Storage: Storage()), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(result.Data!.AlreadyExisted);
        Assert.True(result.Data.Updated);
        var manager = WorkspaceManager.ForPath(folder);
        await manager.LoadConfigAsync(Ct);
        Assert.Equal("shard-cdn", manager.GetPublishProfile("prod")!.Bucket);
    }

    [Fact]
    public async Task Init_SameStorageAgain_IsNoOp()
    {
        var folder = Folder("ws");
        await _service.InitAsync(new InitRequest(folder, Storage: Storage()), null, Ct);
        var before = ConfigText(folder);

        var result = await _service.InitAsync(new InitRequest(folder, Storage: Storage()), null, Ct);

        Assert.True(result.Ok);
        Assert.False(result.Data!.Updated);
        Assert.Equal(before, ConfigText(folder));
    }

    [Fact]
    public async Task Init_DifferentStorage_NeedsReconfigure()
    {
        var folder = Folder("ws");
        await _service.InitAsync(new InitRequest(folder, Storage: Storage("old-bucket")), null, Ct);
        var before = ConfigText(folder);

        var refused = await _service.InitAsync(new InitRequest(folder, Storage: Storage("new-bucket")), null, Ct);

        Assert.False(refused.Ok);
        Assert.Equal(ExitCodes.Usage, refused.ExitCode);
        Assert.Equal("init.storageConfigured", refused.Error!.Code);
        Assert.Equal(before, ConfigText(folder));

        var replaced = await _service.InitAsync(new InitRequest(folder, Storage: Storage("new-bucket"), Reconfigure: true), null, Ct);

        Assert.True(replaced.Ok);
        var manager = WorkspaceManager.ForPath(folder);
        await manager.LoadConfigAsync(Ct);
        Assert.Equal("new-bucket", manager.GetPublishProfile("prod")!.Bucket);
    }

    [Fact]
    public async Task Init_InvalidStorage_ExitUsage()
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(
            new InitRequest(folder, Storage: new StorageSettings("not a url", "b", "auto", null, "https://cdn.example.org")), null, Ct);

        Assert.False(result.Ok);
        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("init.invalidStorage", result.Error!.Code);
    }

    [Fact]
    public async Task Init_WithSigningKeyPath_WritesKeyPathAndTrustsPublicKey()
    {
        var folder = Folder("ws");
        Directory.CreateDirectory(folder);
        var keyPath = Path.Combine(folder, "keys", "release.key");
        Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
        using (var key = SigningKey.Generate())
        {
            SigningKeyStore.Save(keyPath, key, plaintext: true);
            File.WriteAllText(keyPath + ".pub.pem", key.ExportPublicKeyPem());
        }

        var result = await _service.InitAsync(new InitRequest(folder, SigningKeyPath: keyPath), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Warnings);
        var config = await WorkspaceManager.ForPath(folder).LoadConfigAsync(Ct);
        Assert.Equal("keys/release.key", config.Signing!.KeyPath);
        Assert.Equal(["keys/release.key.pub.pem"], config.Signing.TrustedKeyPaths);
        using var keys = WorkspaceSigning.ResolveKeys(config, folder);
        Assert.True(keys.IsSigned);

        var again = await _service.InitAsync(new InitRequest(folder, SigningKeyPath: keyPath), null, Ct);
        Assert.True(again.Ok);
        Assert.False(again.Data!.Updated);

        var other = await _service.InitAsync(new InitRequest(folder, SigningKeyPath: "other.key"), null, Ct);
        Assert.Equal(ExitCodes.Usage, other.ExitCode);
        Assert.Equal("init.signingConfigured", other.Error!.Code);
    }

    [Fact]
    public async Task Init_SigningKeyWithoutPublicKey_Warns()
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(new InitRequest(folder, SigningKeyPath: "missing.key"), null, Ct);

        Assert.True(result.Ok);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("signing.publicKeyMissing", warning.Code);
    }

    [Fact]
    public async Task Init_CorruptExistingConfig_Exit3()
    {
        var folder = Folder("ws");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, WorkspaceManager.WorkspaceConfigFileName), "{ not json");

        var result = await _service.InitAsync(new InitRequest(folder, Storage: Storage()), null, Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.corrupt", result.Error!.Code);
    }

    // ---- status ----

    [Fact]
    public async Task Status_NoWorkspace_Exit3WithHint()
    {
        var folder = Folder("empty");
        Directory.CreateDirectory(folder);

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.False(result.Ok);
        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.notFound", result.Error!.Code);
        Assert.Contains(Path.GetFullPath(folder), result.Error.Message);
        Assert.Contains("patchsync init", result.Error.Hint);
    }

    [Fact]
    public async Task Status_FromSubfolder_FindsWorkspaceUpTheTree()
    {
        var folder = Folder("ws");
        await InitAsync(folder);
        var sub = Path.Combine(folder, "source", "deep");
        Directory.CreateDirectory(sub);

        var result = await _service.StatusAsync(new StatusRequest(sub), Ct);

        Assert.True(result.Ok);
        Assert.Equal(Path.GetFullPath(folder), result.Data!.Workspace!.Path);
    }

    [Fact]
    public async Task Status_CorruptWorkspace_Exit3()
    {
        var folder = Folder("ws");
        await InitAsync(folder);
        File.WriteAllText(Path.Combine(folder, WorkspaceManager.WorkspaceConfigFileName), "{ \"project\": [");

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.False(result.Ok);
        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.corrupt", result.Error!.Code);
        Assert.Contains(WorkspaceManager.WorkspaceConfigFileName, result.Error.Message);
    }

    [Fact]
    public async Task Status_CorruptChannelState_Exit3()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder);
        File.WriteAllText(manager.GetChannelStatePath("beta"), "garbage");

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.corrupt", result.Error!.Code);
    }

    [Fact]
    public async Task Status_InvalidWorkspace_Exit3()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder);
        var config = await manager.LoadConfigAsync(Ct);
        config.Defaults!.Managed = new ManagedConfig { Preset = "no-such-preset" };
        await manager.SaveConfigAsync(config, Ct);

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.invalid", result.Error!.Code);
        Assert.Contains("no-such-preset", result.Error.Message);
    }

    [Fact]
    public async Task Status_UnknownChannel_ExitUsage()
    {
        var folder = Folder("ws");
        await InitAsync(folder);

        var result = await _service.StatusAsync(new StatusRequest(folder, Channel: "nope"), Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("workspace.channelNotFound", result.Error!.Code);
    }

    [Fact]
    public async Task Status_ReportsChannelsCurrentVersionAndPending()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod", "beta");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 4096, UpdateStrategy.Delta));
        var prod = (await manager.LoadChannelStateAsync("prod", Ct))!;
        prod.Current = new CurrentVersionInfo { Version = "0.9.0", PublishedAt = DateTime.UtcNow, ManifestUrl = "https://cdn/x" };
        await manager.SaveChannelStateAsync("prod", prod, Ct);

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var data = result.Data!;
        Assert.Equal("ws", data.Workspace!.ProjectName);
        Assert.Equal("prod", data.Workspace.DefaultChannel);
        Assert.Equal(["prod", "beta"], data.Channels.Select(c => c.Id));
        var prodStatus = data.Channels[0];
        Assert.True(prodStatus.IsDefault);
        Assert.Equal("0.9.0", prodStatus.CurrentVersion);
        var pending = Assert.Single(prodStatus.Pending);
        Assert.Equal("publish", pending.Kind);
        Assert.Equal("1.0.0", pending.Version);
        Assert.Empty(data.Channels[1].Pending);
        Assert.Null(data.Channels[1].CurrentVersion);
        Assert.Null(data.Versions);
        Assert.Null(data.Files);
        Assert.Null(data.ManifestInfo);
    }

    [Fact]
    public async Task Status_IncludeVersions_ListsBuiltVersions()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod", "beta");
        var first = await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0",
            ("a.bin", 200_000, UpdateStrategy.Delta), ("b.txt", 100, UpdateStrategy.AlwaysCompressed));
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.1.0",
            ("a.bin", 250_000, UpdateStrategy.Delta), ("b.txt", 100, UpdateStrategy.AlwaysCompressed));
        await ReleaseTestHelper.BuildVersionAsync(manager, "beta", "2.0.0-beta.1", ("c.bin", 1000, UpdateStrategy.Delta));
        var meta = (await manager.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!;
        meta.Status = VersionStatus.Live;
        await manager.SaveVersionMetadataAsync("prod", "1.0.0", meta, Ct);

        var result = await _service.StatusAsync(new StatusRequest(folder, Channel: "prod", IncludeVersions: true), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var versions = result.Data!.Versions!;
        Assert.Equal(["1.1.0", "1.0.0"], versions.Select(v => v.Version));
        Assert.All(versions, v => Assert.Equal("prod", v.Channel));
        var v1 = versions[1];
        Assert.Equal(VersionStatus.Live, v1.Status);
        Assert.Equal(VersionStatus.Staged, versions[0].Status);
        Assert.Equal(2, v1.FileCount);
        Assert.Equal(200_100, v1.TotalSize);
        Assert.Equal(first.Metadata.Chunking.TotalChunks, v1.UniqueChunks);
        Assert.Equal(first.Metadata.Output.BundleTotalSize, v1.StoredBytes);
        Assert.True(v1.UniqueChunks > 0);
        Assert.Single(result.Data.Channels);
    }

    [Fact]
    public async Task Status_IncludeVersions_CleanedUpVersionComesFromHistory()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.Delta));
        Directory.Delete(manager.GetVersionPath("prod", "1.0.0"), true);

        var result = await _service.StatusAsync(new StatusRequest(folder, IncludeVersions: true), Ct);

        var version = Assert.Single(result.Data!.Versions!);
        Assert.Equal("1.0.0", version.Version);
        Assert.Equal(1, version.FileCount);
        Assert.Null(version.UniqueChunks);
        Assert.Null(version.StoredBytes);
    }

    [Fact]
    public async Task Status_IncludeVersions_HostileHistoryVersion_SkippedWithWarning()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        var state = (await manager.LoadChannelStateAsync("prod", Ct))!;
        state.History.Add(new VersionHistoryEntry { Version = "../../evil", BuiltAt = DateTime.UtcNow });
        await manager.SaveChannelStateAsync("prod", state, Ct);

        var result = await _service.StatusAsync(new StatusRequest(folder, IncludeVersions: true), Ct);

        Assert.True(result.Ok);
        Assert.Empty(result.Data!.Versions!);
        Assert.Equal("workspace.invalidVersion", Assert.Single(result.Warnings).Code);
    }

    [Fact]
    public async Task Status_FilesOfVersion_ListsManifestFiles()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0",
            ("art.uop", 5000, UpdateStrategy.Delta), ("Data/readme.txt", 40, UpdateStrategy.AlwaysCompressed));

        var result = await _service.StatusAsync(new StatusRequest(folder, FilesOfVersion: "1.0.0"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var files = result.Data!.Files!;
        Assert.Equal("prod", files.Channel);
        Assert.Equal("1.0.0", files.Version);
        Assert.Equal(["Data/readme.txt", "art.uop"], files.Entries.Select(f => f.Path).Order(StringComparer.Ordinal));
        var readme = files.Entries.Single(f => f.Path == "Data/readme.txt");
        Assert.Equal(UpdateStrategy.AlwaysCompressed, readme.Strategy);
        Assert.Equal(40, readme.Size);
    }

    [Theory]
    [InlineData("9.9.9", "workspace.versionNotFound")]
    [InlineData("../prod", "workspace.versionInvalid")]
    public async Task Status_FilesOfVersion_BadVersion_ExitUsage(string version, string code)
    {
        var folder = Folder("ws");
        await InitAsync(folder, "prod");

        var result = await _service.StatusAsync(new StatusRequest(folder, FilesOfVersion: version), Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal(code, result.Error!.Code);
    }

    [Fact]
    public async Task Status_ManifestPath_ReturnsV2Summary()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0",
            ("a.bin", 300_000, UpdateStrategy.Delta), ("b.bin", 10, UpdateStrategy.AlwaysCompressed));
        var manifestPath = manager.GetManifestPath("prod", "1.0.0");
        var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(manifestPath), ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        using var key = SigningKey.Generate();
        ArtifactSigner.SignFile(manifestPath, [key], add: false);

        var result = await _service.StatusAsync(new StatusRequest(folder, ManifestPath: manifestPath), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var info = result.Data!.ManifestInfo!;
        Assert.Equal("1.0.0", info.Version);
        Assert.Equal(2, info.Files);
        Assert.Equal(300_010, info.TotalSize);
        Assert.Equal(manifest.ChunkTable.ChunkCount, info.UniqueChunks);
        Assert.Equal(manifest.Bundles.Count, info.Bundles);
        Assert.Equal(manifest.Bundles.Sum(b => b.Size), info.StoredBytes);
        Assert.Equal("fastcdc-v1", info.ChunkingAlgorithm);
        Assert.True(info.Signed);
        Assert.Equal([key.KeyId], info.KeyIds);
        Assert.NotNull(result.Data.Workspace);
    }

    [Fact]
    public async Task Status_ManifestPath_VersionFolderOutsideWorkspace_UnsignedWorks()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.Delta));
        var elsewhere = Folder("elsewhere");
        Directory.CreateDirectory(elsewhere);

        var result = await _service.StatusAsync(
            new StatusRequest(elsewhere, ManifestPath: new Uri(manager.GetVersionPath("prod", "1.0.0")).AbsoluteUri), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Null(result.Data!.Workspace);
        Assert.Empty(result.Data.Channels);
        Assert.False(result.Data.ManifestInfo!.Signed);
        Assert.Empty(result.Data.ManifestInfo.KeyIds);
    }

    [Fact]
    public async Task Status_ManifestPath_Missing_Fails()
    {
        var result = await _service.StatusAsync(new StatusRequest(_root, ManifestPath: Path.Combine(_root, "[x]", "manifest.json")), Ct);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("manifest.notFound", result.Error!.Code);
    }

    [Fact]
    public async Task Status_ManifestPath_NotAManifest_ExitVerification()
    {
        var path = Path.Combine(_root, "manifest.json");
        File.WriteAllText(path, "{\"hello\":1}");

        var result = await _service.StatusAsync(new StatusRequest(_root, ManifestPath: path), Ct);

        Assert.Equal(ExitCodes.VerificationFailed, result.ExitCode);
        Assert.Equal("manifest.invalid", result.Error!.Code);
    }

    [Fact]
    public async Task Status_ManifestPath_MalformedSignature_WarnsUnsigned()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.Delta));
        var manifestPath = manager.GetManifestPath("prod", "1.0.0");
        File.WriteAllText(manifestPath + SignatureEnvelope.SignatureSuffix, "not json");

        var result = await _service.StatusAsync(new StatusRequest(folder, ManifestPath: manifestPath), Ct);

        Assert.True(result.Ok);
        Assert.False(result.Data!.ManifestInfo!.Signed);
        Assert.Equal("signature.malformed", Assert.Single(result.Warnings).Code);
    }

    // ---- JSON envelopes (NativeAOT: every result type must be registered) ----

    [Fact]
    public async Task Json_InitAndStatusResults_Serialize()
    {
        var folder = Folder("ws");
        var init = await _service.InitAsync(new InitRequest(folder, Channels: ["prod"]), null, Ct);
        var manager = WorkspaceManager.ForPath(folder);
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.AlwaysCompressed));
        var status = await _service.StatusAsync(
            new StatusRequest(folder, IncludeVersions: true, FilesOfVersion: "1.0.0",
                ManifestPath: manager.GetManifestPath("prod", "1.0.0")), Ct);
        Assert.True(status.Ok, status.Error?.Message);

        var stdout = new StringWriter();
        var writer = new ResultWriter(stdout, new StringWriter(), json: true);
        writer.Write("init", init, (_, _) => { });
        writer.Write("status", status, (_, _) => { });

        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var initDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("prod", initDoc.RootElement.GetProperty("data").GetProperty("channel").GetString());
        using var statusDoc = JsonDocument.Parse(lines[1]);
        var data = statusDoc.RootElement.GetProperty("data");
        Assert.Equal("staged", data.GetProperty("versions")[0].GetProperty("status").GetString());
        Assert.Equal("alwaysCompressed", data.GetProperty("files").GetProperty("entries")[0].GetProperty("strategy").GetString());
        Assert.Equal("1.0.0", data.GetProperty("manifestInfo").GetProperty("version").GetString());
    }

    [Fact]
    public async Task Init_NewConfig_DoesNotWriteCredentialSource()
    {
        var folder = Folder("ws");

        var result = await _service.InitAsync(new InitRequest(folder, Storage: Storage()), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        // R-4: credentials resolve environment first, then the store; the advisory field is no longer written.
        Assert.DoesNotContain("credentialSource", ConfigText(folder), StringComparison.OrdinalIgnoreCase);
    }

    // ---- fix round 1 ----

    [Fact]
    public async Task Init_AfterConfigLost_KeepsChannelHistoryAndPendingState()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod", "beta");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.Delta));
        var prod = (await manager.LoadChannelStateAsync("prod", Ct))!;
        prod.Current = new CurrentVersionInfo { Version = "1.0.0", PublishedAt = DateTime.UtcNow };
        await manager.SaveChannelStateAsync("prod", prod, Ct);
        File.Delete(manager.ConfigPath);

        var result = await _service.InitAsync(new InitRequest(folder, Channels: ["prod", "beta"]), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(result.Data!.AlreadyExisted);
        var after = (await manager.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.0", after.Current!.Version);
        Assert.Equal("1.0.0", Assert.Single(after.History).Version);
        var pending = Assert.Single((await manager.LoadStateAsync(Ct)).PendingPublish);
        Assert.Equal("1.0.0", pending.Version);
        var status = await _service.StatusAsync(new StatusRequest(folder, IncludeVersions: true), Ct);
        Assert.Equal("1.0.0", status.Data!.Channels.Single(c => c.Id == "prod").CurrentVersion);
    }

    [Fact]
    public async Task Status_CorruptConfig_HintSaysRestoreNotDelete()
    {
        var folder = Folder("ws");
        await InitAsync(folder);
        File.WriteAllText(Path.Combine(folder, WorkspaceManager.WorkspaceConfigFileName), "{");

        var result = await _service.StatusAsync(new StatusRequest(folder), Ct);

        Assert.Contains("restore", result.Error!.Hint);
        Assert.Contains("keeps existing channel", result.Error.Hint);
    }

    private sealed class StatusHandler(Func<string, HttpStatusCode> status, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var code = status(request.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(code) { RequestMessage = request };
            if (code == HttpStatusCode.OK) response.Content = new ByteArrayContent(body);
            return Task.FromResult(response);
        }
    }

    private static WorkspaceService HttpService(Func<string, HttpStatusCode> status, byte[] body) =>
        new(uri => new HttpStorageProvider(new HttpClient(new StatusHandler(status, body)) { BaseAddress = uri }));

    [Fact]
    public async Task Status_ManifestUrl_Forbidden_IsDistinctFromNotFound()
    {
        var forbidden = await HttpService(_ => HttpStatusCode.Forbidden, [])
            .StatusAsync(new StatusRequest(_root, ManifestPath: "https://cdn.example.org/prod/versions/1.0.0/manifest.json"), Ct);
        var missing = await HttpService(_ => HttpStatusCode.NotFound, [])
            .StatusAsync(new StatusRequest(_root, ManifestPath: "https://cdn.example.org/prod/versions/1.0.0/manifest.json"), Ct);

        Assert.Equal("manifest.forbidden", forbidden.Error!.Code);
        Assert.Equal(ExitCodes.Network, forbidden.ExitCode);
        Assert.Equal("manifest.notFound", missing.Error!.Code);
        Assert.Equal(ExitCodes.Failure, missing.ExitCode);
    }

    [Fact]
    public async Task Status_ManifestUrl_SignatureForbidden_WarnsUnsigned()
    {
        var folder = Folder("ws");
        var manager = await InitAsync(folder, "prod");
        await ReleaseTestHelper.BuildVersionAsync(manager, "prod", "1.0.0", ("a.bin", 1000, UpdateStrategy.Delta));
        var bytes = File.ReadAllBytes(manager.GetManifestPath("prod", "1.0.0"));
        var service = HttpService(p => p.EndsWith(".sig", StringComparison.Ordinal) ? HttpStatusCode.Forbidden : HttpStatusCode.OK, bytes);

        var result = await service.StatusAsync(new StatusRequest(_root, ManifestPath: "https://cdn.example.org/prod/versions/1.0.0/"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("1.0.0", result.Data!.ManifestInfo!.Version);
        Assert.False(result.Data.ManifestInfo.Signed);
        Assert.Equal("signature.forbidden", Assert.Single(result.Warnings).Code);
    }
}
