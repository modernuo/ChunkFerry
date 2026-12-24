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
    public async Task Build_UsesBoundarySidecars_AndLeavesThemOut()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", ("art.bin", ReleaseTestHelper.Random(90_000, 3)), ("art.bin.boundaries", "0\n30000\n60000\n"u8.ToArray()));

        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(manager.GetManifestPath("prod", "1.0.0")));

        Assert.Equal(["art.bin"], manifest.Files.Select(f => f.Path));
        Assert.Equal("pieces-v1", manifest.Files[0].Format);
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
