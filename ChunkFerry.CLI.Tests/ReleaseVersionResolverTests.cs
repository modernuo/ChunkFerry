using System.Net;
using System.Text.Json;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.CLI.Tests;

public sealed class ReleaseVersionResolverTests : IDisposable
{
    private static readonly RetryPolicy NoDelay = new() { Delay = (_, _) => Task.CompletedTask };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_channel_" + Guid.NewGuid().ToString("N"));
    private readonly FakeCdn _cdn;
    private readonly HttpClient _client;
    private readonly ChunkFerryClient _patchClient;

    public ReleaseVersionResolverTests()
    {
        Directory.CreateDirectory(_root);
        _cdn = new FakeCdn(_root, CdnRangeMode.SingleRange);
        _client = new HttpClient(new FakeCdnHandler(_cdn)) { BaseAddress = new Uri("http://cdn.test/prod/") };
        // Unsigned: channel.json is read unverified (the signed path is covered by the SDK's channel tests).
        _patchClient = new ChunkFerryClient(new HttpStorageProvider(_client), new PatchClientOptions { RequireSignature = false, Retry = NoDelay });
        Directory.CreateDirectory(Path.Combine(_root, "prod"));
    }

    public void Dispose()
    {
        _patchClient.Dispose();
        _client.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void WriteChannel(string text) => File.WriteAllText(Path.Combine(_root, "prod", "channel.json"), text);

    private void WriteChannelFor(string version) => WriteChannel(JsonSerializer.Serialize(new ChannelJson
    {
        ChannelId = "prod",
        Sequence = 1,
        Current = new ChannelVersionInfo { Version = version, ManifestUrl = $"versions/{version}/manifest.json.zst", ManifestSha256 = new string('0', 64) },
    }, WorkspaceJsonContext.Default.ChannelJson));

    private async Task<string> Resolve(string? version) => version is not null
        ? ReleaseVersionResolver.Validate(version)
        : (await ReleaseVersionResolver.ReadChannelAsync(_patchClient, TestContext.Current.CancellationToken)).CurrentVersion;

    [Fact]
    public async Task ExplicitVersion_IsUsed_WithoutReadingChannelJson()
    {
        Assert.Equal("1.2.0", await Resolve("1.2.0"));
        Assert.Empty(_cdn.Requests);
    }

    [Theory]
    [InlineData("../1.0")]
    [InlineData("a/b")]
    [InlineData("..")]
    public async Task ExplicitVersion_NotASingleSegment_Rejected(string version)
    {
        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(version));
        Assert.Contains("Invalid version", ex.Message);
        Assert.Equal(ReleaseVersionFailure.InvalidVersion, ex.Failure);
    }

    [Fact]
    public async Task NoVersion_UsesChannelCurrent()
    {
        WriteChannelFor("2.0.0");
        Assert.Equal("2.0.0", await Resolve(null));
    }

    [Fact]
    public async Task NoVersion_MissingChannelJson_ClearError()
    {
        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(null));
        Assert.Contains("No channel.json", ex.Message);
        Assert.Contains("--version", ex.Message);
        Assert.Equal(ReleaseVersionFailure.ChannelNotFound, ex.Failure);
    }

    [Theory]
    [InlineData("../../secret")]
    [InlineData("1.0/../../x")]
    public async Task NoVersion_ChannelNamesUnsafeVersion_Rejected(string version)
    {
        WriteChannelFor(version);
        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(null));
        Assert.Contains("invalid current version", ex.Message);
        Assert.Equal(ReleaseVersionFailure.ChannelInvalid, ex.Failure);
    }

    [Fact]
    public async Task NoVersion_MalformedChannelJson_Rejected()
    {
        WriteChannel("{\"channelId\":\"prod\"}"); // no sequence or current
        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(null));
        Assert.Contains("has no sequence", ex.Message);
        Assert.Equal(ReleaseVersionFailure.ChannelInvalid, ex.Failure);
    }

    [Fact]
    public async Task NoVersion_OversizedChannelJson_RejectedBeforeParsing()
    {
        WriteChannel(new string(' ', ChunkFerryClient.MaxChannelFileBytes + 1));
        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(null));
        Assert.Contains("limit", ex.Message);
        Assert.Equal(ReleaseVersionFailure.ChannelInvalid, ex.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task NoVersion_ChannelJson404Or403_NotRetried(HttpStatusCode status)
    {
        WriteChannelFor("2.0.0");
        _cdn.Faults = (r, _) => r.Path.EndsWith("channel.json", StringComparison.Ordinal) ? new CdnFault.Status(status) : null;

        var ex = await Assert.ThrowsAsync<ReleaseVersionException>(() => Resolve(null));

        Assert.Contains("No channel.json", ex.Message);
        Assert.Equal(ReleaseVersionFailure.ChannelNotFound, ex.Failure);
        Assert.Single(_cdn.Requests); // a permanent answer: one request, no retries
    }
}
