using System.Text.Json.Nodes;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

/// <summary>A release made for a newer client is refused with <see cref="ClientTooOldException"/>, before any game file is requested.</summary>
public sealed class ClientTooOldTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();
    private readonly string _install = Path.Combine(Path.GetTempPath(), "chunkferry_old_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _key.Dispose();
        _fx.Dispose();
        if (Directory.Exists(_install)) Directory.Delete(_install, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string ChannelFile => Path.Combine(_fx.CdnRoot, "channel.json");
    private string Manifest(string version) => Path.Combine(_fx.VersionDirectory(version), "manifest.json.zst");

    private void Sign(string path) =>
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), _key)]));

    private ChunkFerryClient Client() => new(_fx.Storage,
        new PatchClientOptions { TrustedKeys = [_key.PublicKey], Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });

    /// <summary>Builds and signs a version; <paramref name="edit"/> changes its manifest, <paramref name="requires"/> goes in channel.json.</summary>
    private async Task PublishAsync(string version, int sequence, string? requires = null, Action<JsonNode>? edit = null)
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(3000, sequence));
        await _fx.BuildAsync(version);
        if (edit is not null)
        {
            var node = JsonNode.Parse(ManifestFile.ReadJson(Manifest(version)))!;
            edit(node);
            ManifestFile.WriteJson(Manifest(version), node.ToJsonString());
        }
        Sign(Manifest(version));
        var json = ChannelTests.Channel(version, ChannelTests.ManifestSha(_fx.VersionDirectory(version)), sequence);
        if (requires is not null) json = json.Replace("},\"available\"", $",\"requires\":{requires}}},\"available\"");
        File.WriteAllText(ChannelFile, json);
        Sign(ChannelFile);
    }

    [Fact]
    public async Task Channel_RequiresUnknownFeature_RefusedBeforeAnythingElseIsRequested_AndTheInstallStaysPlayable()
    {
        await PublishAsync("1.0.0", 1);
        using var client = Client();
        await client.PatchAsync(_install, await client.GetUpdateAsync(_install, Ct), null, Ct);
        var installed = File.ReadAllBytes(Path.Combine(_install, "a.bin"));
        await PublishAsync("2.0.0", 2, """["bc-split-v1"]""");

        var channel = await client.GetChannelAsync(Ct);
        Assert.False(channel.IsSupported);
        Assert.Equal(["bc-split-v1"], channel.RequiredFeatures);

        var before = _fx.Cdn.Requests.Count;
        foreach (var load in new Func<Task>[]
                 {
                     () => client.GetCurrentReleaseAsync(Ct), () => client.GetChannelReleaseAsync(channel, Ct),
                     () => client.GetUpdateAsync(_install, Ct), () => client.GetChannelUpdateAsync(channel, _install, Ct),
                 })
        {
            var ex = await Assert.ThrowsAsync<ClientTooOldException>(load);
            Assert.Equal("2.0.0", ex.Version);
            Assert.Equal(["bc-split-v1"], ex.MissingFeatures);
        }
        Assert.All(_fx.Cdn.Requests.Skip(before), r => Assert.Contains("channel.json", r.Path));

        Assert.Equal(installed, File.ReadAllBytes(Path.Combine(_install, "a.bin")));
        Assert.True(await client.GetInstalledAsync(_install, Ct) is { Version: "1.0.0", HasPendingCommit: false });
    }

    [Fact]
    public async Task Manifest_RequiresUnknownFeature_RefusedBeforeTheChunkTable_ByVersionAndByChannel()
    {
        await PublishAsync("2.0.0", 1, edit: n => n["requires"] = new JsonArray("bc-split-v1", "x.2"));
        using var client = Client();

        Assert.Equal(["bc-split-v1", "x.2"],
            (await Assert.ThrowsAsync<ClientTooOldException>(() => client.GetReleaseAsync("2.0.0", ct: Ct))).MissingFeatures);
        await Assert.ThrowsAsync<ClientTooOldException>(() => client.GetUpdateAsync(_install, Ct));
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manifest_NewerSchemaThisClientCannotParse_IsTooOld_NotInvalid()
    {
        await PublishAsync("2.0.0", 1, edit: n =>
        {
            n["schemaVersion"] = 2;
            n["files"] = "stored elsewhere";
            n.AsObject().Remove("chunkTable");
        });
        using var client = Client();

        var ex = await Assert.ThrowsAsync<ClientTooOldException>(() => client.GetCurrentReleaseAsync(Ct));
        Assert.Equal("2.0.0", ex.Version);
        Assert.Empty(ex.MissingFeatures);
    }

    [Fact]
    public async Task TamperedFiles_GiveTheSignatureError_NeverTooOld()
    {
        await PublishAsync("1.0.0", 1);
        using var client = Client();

        var node = JsonNode.Parse(ManifestFile.ReadJson(Manifest("1.0.0")))!;
        node["requires"] = new JsonArray("bc-split-v1");
        ManifestFile.WriteJson(Manifest("1.0.0"), node.ToJsonString());
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetReleaseAsync("1.0.0", ct: Ct));

        File.WriteAllText(ChannelFile, File.ReadAllText(ChannelFile).Replace("},\"available\"", ",\"requires\":[\"bc-split-v1\"]},\"available\""));
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetCurrentReleaseAsync(Ct));
    }

    [Theory]
    [InlineData("[\"UPPER\"]")]
    [InlineData("[\"\"]")]
    [InlineData("[null]")]
    [InlineData("[\"a\",\"a\"]")]
    [InlineData("[1]")]
    [InlineData("\"a\"")]
    public async Task MalformedList_IsAnInvalidRelease(string requires)
    {
        await PublishAsync("1.0.0", 1, requires, n => n["requires"] = JsonNode.Parse(requires));
        using var client = Client();

        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetChannelAsync(Ct));
        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetReleaseAsync("1.0.0", ct: Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task NothingRequired_Loads(string? requires)
    {
        await PublishAsync("1.0.0", 1, requires, n => n["requires"] = requires is null ? null : JsonNode.Parse(requires));
        using var client = Client();

        Assert.True((await client.GetChannelAsync(Ct)).IsSupported);
        Assert.Equal("1.0.0", (await client.GetCurrentReleaseAsync(Ct)).Manifest.Version);
    }

    [Fact]
    public void FeatureList_Limits()
    {
        var name = new string('a', ReleaseFeatures.MaxNameLength);
        Assert.True(ReleaseFeatures.IsValid([name, "0.-"]));
        Assert.False(ReleaseFeatures.IsValid([name + "a"]));
        var most = Enumerable.Range(0, ReleaseFeatures.MaxCount).Select(i => $"f{i}").ToArray();
        Assert.True(ReleaseFeatures.IsValid(most));
        Assert.False(ReleaseFeatures.IsValid([.. most, "one-more"]));
    }

    [Fact]
    public async Task Build_RequiresNothing()
    {
        await PublishAsync("1.0.0", 1);
        Assert.DoesNotContain("requires", ManifestFile.ReadJson(Manifest("1.0.0")));
    }
}
