using System.Text.Json;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>Update packs and supplied boundaries through <c>build</c>, <c>publish</c>, <c>rollback</c> and <c>patch</c>.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class UpdatePackPublishTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_packs_" + Guid.NewGuid().ToString("N"));
    private readonly ReleaseService _service = new(new NoCredentials());

    public UpdatePackPublishTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Workspace => Path.Combine(_root, "ws");
    private string Source => Path.Combine(_root, "src");
    private string Cdn => Path.Combine(_root, "cdn");
    private string Install => Path.Combine(_root, "install");
    private PublishTarget Target => new(Directory: Cdn);

    private Task<WorkspaceManager> InitAsync() => ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");

    /// <summary>300 KB of which every version changes a byte in every kilobyte.</summary>
    private static byte[] Game(int version)
    {
        var data = ReleaseTestHelper.Random(300_000, 1);
        for (var i = 0; i < data.Length; i += 1000) data[i] = (byte)(data[i] + version);
        return data;
    }

    private async Task BuildAsync(string version, params (string, byte[])[] files)
    {
        ReleaseTestHelper.WriteTree(Source, files);
        var build = await _service.BuildAsync(new BuildRequest(Workspace, Source, version, "prod", CompressionLevel: 3), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
        Assert.DoesNotContain(build.Warnings, w => w.Code != "signing.unsigned");
    }

    private async Task<ServiceResult<PublishResult>> PublishAsync(string version)
    {
        var publish = await _service.PublishAsync(new PublishRequest(Workspace, "prod", version, Target), null, Ct);
        Assert.True(publish.Ok, publish.Error?.Message);
        return publish;
    }

    private JsonElement Current() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Cdn, "prod", "channel.json"))).RootElement.GetProperty("current");

    private int Updates() => Current().TryGetProperty("updates", out var u) ? u.GetArrayLength() : 0;

    private async Task<PatchOutcome> PatchAsync()
    {
        var result = await new PlayerToolsService().PatchAsync(new PlayerRequest(Path.Combine(Cdn, "prod"), Install, null, [], AllowUnsigned: true), null, Ct);
        Assert.True(result.Ok, result.Error?.Message);
        return result.Data!;
    }

    [Fact]
    public async Task Publish_AddsPacksFromEarlierVersions_AndPatchUsesThem()
    {
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        Assert.Equal(0, Updates());
        await PatchAsync();

        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        await PublishAsync("1.0.1");
        Assert.Equal(1, Updates());
        // Without the release itself, only the pack can do it.
        Directory.Delete(Path.Combine(Cdn, "prod", "versions", "1.0.1", "bundles"), true);

        var patch = await PatchAsync();

        Assert.Equal(Game(2), File.ReadAllBytes(Path.Combine(Install, "game.bin")));
        Assert.InRange(patch.BytesDownloaded, 1, 10_000);
    }

    [Fact]
    public async Task Publish_ReportsPackProgress_OncePerPercent()
    {
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        var seen = new List<long>();
        var progress = new SyncProgress<OwnerEvent>(e => { if (e is OwnerProgress { Phase: "updates" } p) seen.Add(p.Done); });

        Assert.True((await _service.PublishAsync(new PublishRequest(Workspace, "prod", "1.0.1", Target), progress, Ct)).Ok);

        Assert.Equal(100, seen[^1]);
        Assert.Equal(seen.Distinct().Order(), seen);
    }

    [Fact]
    public async Task Publish_KeepsToTheLastThreePublishedVersions_AndSkipsUnpublished()
    {
        await InitAsync();
        for (var i = 0; i < 5; i++)
        {
            await BuildAsync($"1.0.{i}", ("game.bin", Game(i)));
            if (i != 3) await PublishAsync($"1.0.{i}");
        }
        Assert.Equal(3, Updates()); // 0, 1, 2; 3 never went live
        await BuildAsync("1.0.5", ("game.bin", Game(5)));
        await PublishAsync("1.0.5");
        Assert.Equal(3, Updates()); // 1, 2, 4
    }

    [Fact]
    public async Task Publish_WithADamagedEarlierVersion_WarnsAndPublishes()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        var bundle = Path.Combine(manager.GetVersionPath("prod", "1.0.0"), "bundles", "0000.cfb");
        File.WriteAllBytes(bundle, new byte[new FileInfo(bundle).Length]);

        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        var publish = await PublishAsync("1.0.1");

        Assert.Contains(publish.Warnings, w => w.Code == "publish.updatePackSkipped" && w.Message.Contains("1.0.0"));
        Assert.Equal(0, Updates());
    }

    [Fact]
    public async Task Publish_WithTheNewVersionDamaged_IsRefused()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        var bundle = Path.Combine(manager.GetVersionPath("prod", "1.0.1"), "bundles", "0000.cfb");
        File.WriteAllBytes(bundle, new byte[new FileInfo(bundle).Length]);

        var publish = await _service.PublishAsync(new PublishRequest(Workspace, "prod", "1.0.1", Target), null, Ct);

        Assert.Equal("release.invalid", publish.Error?.Code);
        Assert.Equal("1.0.0", Current().GetProperty("version").GetString());
    }

    [Fact]
    public async Task Publish_WithAnEarlierVersionRebuiltSince_Warns()
    {
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        ReleaseTestHelper.WriteTree(Source, ("game.bin", Game(7)));
        Assert.True((await _service.BuildAsync(new BuildRequest(Workspace, Source, "1.0.0", "prod", CompressionLevel: 3, Force: true), null, Ct)).Ok);
        await BuildAsync("1.0.1", ("game.bin", Game(2)));

        var publish = await PublishAsync("1.0.1");

        Assert.Contains(publish.Warnings, w => w.Code == "publish.updatePackSkipped" && w.Message.Contains("rebuilt"));
        Assert.Equal(0, Updates());
    }

    [Fact]
    public async Task Rollback_IgnoresOtherVersionsItCannotRead()
    {
        var manager = await InitAsync();
        for (var i = 0; i < 3; i++)
        {
            await BuildAsync($"1.0.{i}", ("game.bin", Game(i)));
            await PublishAsync($"1.0.{i}");
        }
        File.Delete(Path.Combine(manager.GetVersionPath("prod", "1.0.2"), "chunks.bin.zst"));
        // Open for writing by someone else: reading it is an IOException, not a missing file.
        using var held = new FileStream(manager.GetManifestPath("prod", "1.0.0"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.1", Target), Ct);

        Assert.True(rollback.Ok, rollback.Error?.Message);
        Assert.True(Current().TryGetProperty("releaseSha256", out _));
    }

    [Fact]
    public async Task Build_WithABadBoundaryRule_LeavesNoVersionBehind()
    {
        var manager = await InitAsync();
        var config = await manager.LoadConfigAsync(Ct);
        config.Defaults ??= new BuildDefaults();
        config.Defaults.Boundaries = [new BoundaryRuleConfig { Pattern = "*.bin", RecordSize = 0 }];
        await manager.SaveConfigAsync(config, Ct);
        ReleaseTestHelper.WriteTree(Source, ("art.bin", ReleaseTestHelper.Random(9_000, 3)));

        var build = await _service.BuildAsync(new BuildRequest(Workspace, Source, "1.0.0", "prod"), null, Ct);

        Assert.Contains("recordSize", build.Error?.Message);
        Assert.False(manager.VersionExists("prod", "1.0.0"));
    }

    [Fact]
    public async Task Rollback_ListsThePacksOfTheTargetAgain_WhileTheyAreOnTheRemote()
    {
        await InitAsync();
        for (var i = 0; i < 3; i++)
        {
            await BuildAsync($"1.0.{i}", ("game.bin", Game(i)));
            await PublishAsync($"1.0.{i}");
        }
        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.1", Target), Ct);
        Assert.True(rollback.Ok, rollback.Error?.Message);
        Assert.Equal(1, Updates());

        foreach (var file in Directory.GetFiles(Path.Combine(Cdn, "prod", "versions", "1.0.1", "updates"))) File.Delete(file);
        await PublishAsync("1.0.2");
        Assert.True((await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.1", Target), Ct)).Ok);
        Assert.Equal(0, Updates());
    }

    [Fact]
    public async Task ChannelJson_CarriesTheManifestsRequiredFeatures()
    {
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        Assert.False(Current().TryGetProperty("requires", out _));
        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        await PublishAsync("1.0.1");

        // As if a newer tool had published 1.0.0 with a feature this one does not know.
        var path = Path.Combine(Cdn, "prod", "versions", "1.0.0", "manifest.json.zst");
        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(path)) with { Requires = ["bc-split-v1"] };
        File.WriteAllBytes(path, ReleaseMetadata.EncodeManifest(manifest));
        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.0", Target), Ct);

        Assert.True(rollback.Ok, rollback.Error?.Message);
        Assert.Equal(["bc-split-v1"], Current().GetProperty("requires").EnumerateArray().Select(e => e.GetString()));
        var patch = await new PlayerToolsService().PatchAsync(new PlayerRequest(Path.Combine(Cdn, "prod"), Install, null, [], AllowUnsigned: true), null, Ct);
        Assert.Equal((ExitCodes.Failure, "client.tooOld"), (patch.ExitCode, patch.Error?.Code));
    }

    [Fact]
    public async Task Rollback_ToAnUnreadableManifest_LeavesTheChannelAlone()
    {
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", ("game.bin", Game(2)));
        await PublishAsync("1.0.1");
        File.WriteAllText(Path.Combine(Cdn, "prod", "versions", "1.0.0", "manifest.json.zst"), "damaged");

        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.0", Target), Ct);

        Assert.Equal((ExitCodes.VerificationFailed, "release.invalid"), (rollback.ExitCode, rollback.Error?.Code));
        Assert.Equal("1.0.1", Current().GetProperty("version").GetString());
    }

    [Fact]
    public async Task Build_UsesBoundarySidecars_AndLeavesThemOut()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", ("art.bin", ReleaseTestHelper.Random(90_000, 3)), ("art.bin.boundaries", "0\n30000\n60000\n"u8.ToArray()));

        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(manager.GetManifestPath("prod", "1.0.0")));

        Assert.Equal(["art.bin"], manifest.Files.Select(f => f.Path));
        Assert.Equal("pieces-v1", manifest.Files[0].Format);
    }

    [Fact]
    public async Task Publish_FromAWorkspaceThatDoesNotKnowTheLiveVersion_Warns()
    {
        static bool Unknown(ServiceWarning w) => w.Code == "publish.unknownLiveVersion";
        await InitAsync();
        await BuildAsync("1.0.0", ("game.bin", Game(1)), ("old.map", Game(3)));
        Assert.DoesNotContain((await PublishAsync("1.0.0")).Warnings, Unknown);
        await BuildAsync("1.0.1", ("game.bin", Game(2)), ("old.map", Game(3)));
        Assert.DoesNotContain((await PublishAsync("1.0.1")).Warnings, Unknown);
        await PatchAsync();

        // A build server that starts from a fresh copy each time: no channels/ folder.
        Directory.Delete(Workspace, true);
        await InitAsync();
        File.Delete(Path.Combine(Source, "old.map"));
        await BuildAsync("1.0.2", ("game.bin", Game(4)));
        var publish = await PublishAsync("1.0.2");

        var warning = Assert.Single(publish.Warnings, Unknown);
        Assert.Contains("channels", warning.Message);
        await PatchAsync();
        Assert.True(File.Exists(Path.Combine(Install, "old.map"))); // what the warning is about

        await BuildAsync("1.0.3", ("game.bin", Game(5)));
        Assert.DoesNotContain((await PublishAsync("1.0.3")).Warnings, Unknown);
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
