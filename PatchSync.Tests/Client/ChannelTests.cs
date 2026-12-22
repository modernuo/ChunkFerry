using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.SDK.Client;
using PatchSync.Tests.Engine;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Client;

/// <summary><see cref="PatchSyncClient.GetChannelAsync"/> and <see cref="PatchSyncClient.GetCurrentReleaseAsync"/>.</summary>
public sealed class ChannelTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();

    public void Dispose()
    {
        _key.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ChannelFile => Path.Combine(_fx.CdnRoot, "channel.json");

    private static string Channel(string version) =>
        $$"""{"schemaVersion":1,"channelId":"prod","current":{"version":"{{version}}","manifestUrl":"versions/{{version}}/manifest.json"},"available":[]}""";

    private void WriteSigned(string path, string? content = null)
    {
        if (content is not null) File.WriteAllText(path, content);
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), _key)]));
    }

    private PatchSyncClient Client() => new(_fx.Storage,
        new PatchClientOptions { TrustedKeys = [_key.PublicKey], Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });

    [Fact]
    public async Task GetChannel_Valid_ReturnsIdAndCurrentVersion()
    {
        WriteSigned(ChannelFile, Channel("2.1.0"));
        using var client = Client();

        var channel = await client.GetChannelAsync(ct: Ct);
        Assert.Equal(("prod", "2.1.0"), (channel.ChannelId, channel.CurrentVersion));
    }

    [Fact]
    public async Task GetCurrentRelease_MinimalChannel_OnlyCurrentVersion_Loads()
    {
        // current.version is the only required field: no channelId, manifestUrl or history.
        _fx.Tree.Add("a.bin", TestTrees.Random(3000, 1));
        await _fx.BuildAsync("1.0.0");
        WriteSigned(Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json"));
        WriteSigned(ChannelFile, """{"current":{"version":"1.0.0"}}""");
        using var client = Client();

        var channel = await client.GetChannelAsync(ct: Ct);
        Assert.Equal(("", "1.0.0"), (channel.ChannelId, channel.CurrentVersion));
        var release = await client.GetCurrentReleaseAsync(ct: Ct);
        Assert.Equal("1.0.0", release.Manifest.Version);
        Assert.True(release.Authenticated);
    }

    [Fact]
    public async Task GetCurrentRelease_LoadsTheChannelsCurrentVersion()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(3000, 1));
        await _fx.BuildAsync("1.0.0");
        await _fx.BuildAsync("1.1.0");
        WriteSigned(Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json"));
        WriteSigned(Path.Combine(_fx.VersionDirectory("1.1.0"), "manifest.json"));
        WriteSigned(ChannelFile, Channel("1.1.0"));
        using var client = Client();

        var release = await client.GetCurrentReleaseAsync(ct: Ct);

        Assert.Equal("1.1.0", release.Manifest.Version);
        Assert.True(release.Authenticated);
    }

    [Theory]
    [InlineData("""{"channelId":"prod","current":{"version":"../../secret","manifestUrl":"x"}}""", "invalid current version")]
    [InlineData("""{"channelId":"prod","current":{"version":"1.0/../../x","manifestUrl":"x"}}""", "invalid current version")]
    [InlineData("""{"channelId":"prod","current":{"version":"","manifestUrl":"x"}}""", "names no current version")]
    [InlineData("""{"channelId":"prod","current":{"manifestUrl":"x"}}""", "not valid")]
    [InlineData("""{"channelId":"prod"}""", "names no current version")]
    [InlineData("not json", "not valid")]
    public async Task GetChannel_InvalidContent_ThrowsInvalidRelease(string content, string expected)
    {
        WriteSigned(ChannelFile, content);
        using var client = Client();

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Contains(expected, ex.Message);
        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetCurrentReleaseAsync(ct: Ct));
    }

    [Fact]
    public async Task GetChannel_BadSignature_Throws_BeforeParsing()
    {
        WriteSigned(ChannelFile, Channel("1.0.0"));
        File.WriteAllText(ChannelFile, Channel("9.9.9")); // changed after signing
        using var client = Client();

        var ex = await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Equal(SignatureFailure.Invalid, ex.Reason);
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetCurrentReleaseAsync(ct: Ct));
    }

    [Fact]
    public async Task GetChannel_InvalidJsonWithBadSignature_ReportsTheSignature_NotAParseError()
    {
        WriteSigned(ChannelFile, Channel("1.0.0"));
        File.WriteAllText(ChannelFile, "not json"); // unparsable and no longer matching its signature
        using var client = Client();

        var ex = await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Equal(SignatureFailure.Invalid, ex.Reason);
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetCurrentReleaseAsync(ct: Ct));
    }

    [Fact]
    public async Task GetChannel_InvalidJsonWithoutSignature_ReportsTheMissingSignature()
    {
        File.WriteAllText(ChannelFile, "not json");
        using var client = Client();

        var ex = await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Equal(SignatureFailure.Missing, ex.Reason);
    }
}
