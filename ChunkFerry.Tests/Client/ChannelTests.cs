using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Install;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

/// <summary><see cref="ChunkFerryClient.GetChannelAsync"/> and <see cref="ChunkFerryClient.GetCurrentReleaseAsync"/>.</summary>
public sealed class ChannelTests : IDisposable
{
    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000000";

    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();

    public void Dispose()
    {
        _key.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ChannelFile => Path.Combine(_fx.CdnRoot, "channel.json");

    internal static string Channel(string version, string manifestSha256 = Sha, long sequence = 1, string channelId = "prod") =>
        $$"""{"schemaVersion":1,"channelId":"{{channelId}}","sequence":{{sequence}},"current":{"version":"{{version}}","manifestUrl":"versions/{{version}}/manifest.json.zst","manifestSha256":"{{manifestSha256}}"},"available":[]}""";

    internal static string ManifestSha(string versionDirectory) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(versionDirectory, "manifest.json.zst"))));

    private void WriteSigned(string path, string? content = null)
    {
        if (content is not null) File.WriteAllText(path, content);
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), _key)]));
    }

    private ChunkFerryClient Client(string? expectedChannelId = null, bool signed = true, params TrustedKey[] keys) => new(_fx.Storage,
        new PatchClientOptions
        {
            RequireSignature = signed, TrustedKeys = keys.Length > 0 ? keys : [_key.PublicKey], Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2,
            ExpectedChannelId = expectedChannelId,
        });

    private async Task BuildSignedAsync(params string[] versions)
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(3000, 1));
        foreach (var version in versions)
        {
            await _fx.BuildAsync(version);
            WriteSigned(Path.Combine(_fx.VersionDirectory(version), "manifest.json.zst"));
        }
    }

    [Fact]
    public async Task GetChannel_Valid_ReturnsEveryField()
    {
        WriteSigned(ChannelFile, Channel("2.1.0", sequence: 42));
        using var client = Client();

        var channel = await client.GetChannelAsync(ct: Ct);
        Assert.Equal(("prod", 42L, "2.1.0", Sha), (channel.ChannelId, channel.Sequence, channel.CurrentVersion, channel.CurrentManifestSha256));
    }

    [Fact]
    public async Task GetCurrentRelease_LoadsTheChannelsCurrentVersion_AndCarriesChannelAndSequence()
    {
        await BuildSignedAsync("1.0.0", "1.1.0");
        WriteSigned(ChannelFile, Channel("1.1.0", ManifestSha(_fx.VersionDirectory("1.1.0")), sequence: 7));
        using var client = Client();

        var release = await client.GetCurrentReleaseAsync(ct: Ct);

        Assert.Equal("1.1.0", release.Manifest.Version);
        Assert.True(release.Authenticated);
        Assert.Equal(("prod", (long?)7), (release.ChannelId, release.ChannelSequence));
    }

    [Fact]
    public async Task GetRelease_ByVersion_HasNoChannel()
    {
        await BuildSignedAsync("1.0.0");
        using var client = Client();

        var release = await client.GetReleaseAsync("1.0.0", ct: Ct);

        Assert.Null(release.ChannelId);
        Assert.Null(release.ChannelSequence);
    }

    [Fact]
    public async Task GetCurrentRelease_ManifestHashMismatch_Rejected()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", new string('a', 64)));
        using var client = Client();

        var ex = await Assert.ThrowsAsync<ManifestVerificationException>(() => client.GetCurrentReleaseAsync(ct: Ct));
        Assert.Contains("channel.json names", ex.Message);
    }

    [Fact]
    public async Task ExpectedChannelId_Mismatch_RejectedBeforeTheManifestIsFetched()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), channelId: "beta"));
        using var client = Client(expectedChannelId: "prod");
        var before = _fx.Cdn.Requests.Count;

        var ex = await Assert.ThrowsAsync<ChannelMismatchException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Equal(("prod", "beta"), (ex.ExpectedChannelId, ex.ChannelId));
        await Assert.ThrowsAsync<ChannelMismatchException>(() => client.GetCurrentReleaseAsync(ct: Ct));
        Assert.DoesNotContain(_fx.Cdn.Requests.Skip(before), r => r.Path.EndsWith("manifest.json.zst", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpectedChannelId_Match_Loads()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0"))));
        using var client = Client(expectedChannelId: "prod");

        Assert.Equal("prod", (await client.GetCurrentReleaseAsync(ct: Ct)).ChannelId);
    }

    private async Task RefusedWithoutARequest<T>(ChunkFerryClient client, ChannelInfo channel, Action<T> check) where T : Exception
    {
        var before = _fx.Cdn.Requests.Count;
        check(await Assert.ThrowsAsync<T>(() => client.GetChannelReleaseAsync(channel, Ct)));
        check(await Assert.ThrowsAsync<T>(() => client.GetChannelUpdateAsync(channel, Path.Combine(_fx.Tree.Root, "install"), Ct)));
        Assert.Equal(before, _fx.Cdn.Requests.Count);
    }

    [Fact]
    public async Task SuppliedChannel_ReadWithoutSignatures_Refused()
    {
        await BuildSignedAsync("1.0.0");
        // Genuine signed manifest, invented sequence, no signature on channel.json.
        File.WriteAllText(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), sequence: 999_999));
        using var unsigned = Client(signed: false);
        var channel = await unsigned.GetChannelAsync(Ct);
        using var client = Client(expectedChannelId: "prod");

        await RefusedWithoutARequest<ManifestSignatureException>(client, channel, ex =>
        {
            Assert.Equal(SignatureFailure.Missing, ex.Reason);
            Assert.Contains("GetChannelAsync", ex.Message);
        });
        Assert.Equal(999_999, (await unsigned.GetChannelReleaseAsync(channel, Ct)).ChannelSequence);
    }

    [Fact]
    public async Task SuppliedChannel_VerifiedWithAKeyThisClientDoesNotTrust_Refused()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0"))));
        using var other = SigningKey.Generate();
        using var both = Client(keys: [_key.PublicKey, other.PublicKey]);
        using var one = Client();

        await RefusedWithoutARequest<ManifestSignatureException>(one, await both.GetChannelAsync(Ct),
            ex => Assert.Equal(SignatureFailure.NoTrustedSignature, ex.Reason));
        // The other way round, everything the first client trusts is trusted here too.
        Assert.Equal("prod", (await both.GetChannelReleaseAsync(await one.GetChannelAsync(Ct), Ct)).ChannelId);
    }

    [Fact]
    public async Task SuppliedChannel_SameKeysParsedAgain_Loads()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), sequence: 5));
        using var first = Client();
        using var second = Client(keys: TrustedKey.FromSpki(_key.PublicKey.Spki.Span));

        Assert.Equal(5, (await second.GetChannelReleaseAsync(await first.GetChannelAsync(Ct), Ct)).ChannelSequence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppliedChannel_NotTheExpectedOne_Refused(bool signed)
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), channelId: "beta"));
        using var any = Client(signed: signed);
        using var client = Client(expectedChannelId: "prod", signed: signed);

        await RefusedWithoutARequest<ChannelMismatchException>(client, await any.GetChannelAsync(Ct),
            ex => Assert.Equal(("prod", "beta"), (ex.ExpectedChannelId, ex.ChannelId)));
    }

    [Theory]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"../../secret","manifestSha256":"SHA"}}""", "invalid current version")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"1.0/../../x","manifestSha256":"SHA"}}""", "invalid current version")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"","manifestSha256":"SHA"}}""", "names no current version")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"manifestSha256":"SHA"}}""", "names no current version")]
    [InlineData("""{"channelId":"prod","sequence":1}""", "names no current version")]
    [InlineData("""{"sequence":1,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "names no channel id")]
    [InlineData("""{"channelId":"","sequence":1,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "names no channel id")]
    [InlineData("""{"channelId":"a/b","sequence":1,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "invalid channel id")]
    [InlineData("""{"channelId":"prod","current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "has no sequence")]
    [InlineData("""{"channelId":"prod","sequence":0,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "invalid sequence")]
    [InlineData("""{"channelId":"prod","sequence":-3,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "invalid sequence")]
    [InlineData("""{"channelId":"prod","sequence":"1","current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "not valid")]
    [InlineData("""{"channelId":"prod","sequence":1.5,"current":{"version":"1.0.0","manifestSha256":"SHA"}}""", "not valid")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"1.0.0"}}""", "no current.manifestSha256")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"1.0.0","manifestSha256":"abc"}}""", "invalid current.manifestSha256")]
    [InlineData("""{"channelId":"prod","sequence":1,"current":{"version":"1.0.0","manifestSha256":"UPPER"}}""", "invalid current.manifestSha256")]
    [InlineData("null", "is empty")]
    [InlineData("not json", "not valid")]
    public async Task GetChannel_InvalidContent_ThrowsInvalidRelease(string content, string expected)
    {
        WriteSigned(ChannelFile, content.Replace("UPPER", Sha.ToUpperInvariant().Replace('0', 'A')).Replace("SHA", Sha));
        using var client = Client();

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetChannelAsync(ct: Ct));
        Assert.Contains(expected, ex.Message);
        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetCurrentReleaseAsync(ct: Ct));
    }

    [Fact]
    public void Parse_SeededMutations_ThrowOnlyInvalidRelease()
    {
        var seeds = new[]
        {
            Encoding.UTF8.GetBytes(Channel("1.0.0", sequence: 12)),
            """{"channelId":"prod","sequence":9223372036854775807,"current":{"version":"a","manifestSha256":"x"}}"""u8.ToArray(),
            """[{"channelId":[1,{"a":null}]}]"""u8.ToArray(),
        };
        var random = new Random(20261221);
        for (var i = 0; i < 20_000; i++)
        {
            var bytes = (byte[])seeds[i % seeds.Length].Clone();
            switch (random.Next(4))
            {
                case 0:
                    for (var n = random.Next(1, 4); n > 0; n--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                    break;
                case 1:
                    bytes = bytes[..random.Next(bytes.Length)];
                    break;
                case 2:
                    var at = random.Next(bytes.Length);
                    bytes = [.. bytes[..at], .. "{\"\":[".Select(c => (byte)c), .. bytes[at..]];
                    break;
                default:
                    const string Tokens = "{}[]\",:0-9e.";
                    bytes[random.Next(bytes.Length)] = (byte)Tokens[random.Next(Tokens.Length)];
                    break;
            }

            try
            {
                var info = ChannelParser.Parse(bytes, "channel.json");
                Assert.True(info.Sequence >= 1);
                Assert.True(ReleaseValidator.IsValidVersion(info.CurrentVersion));
                Assert.Equal(64, info.CurrentManifestSha256.Length);
            }
            catch (InvalidReleaseException)
            {
            }
        }
    }

    [Fact]
    public void Parse_DeepNesting_ThrowsInvalidRelease()
    {
        var deep = new string('[', 10_000) + new string(']', 10_000);
        Assert.Throws<InvalidReleaseException>(() => ChannelParser.Parse(Encoding.UTF8.GetBytes(deep), "channel.json"));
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

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MaxConcurrentRequests_BelowOne_Throws(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChunkFerryClient(_fx.Storage,
            new PatchClientOptions { RequireSignature = false, MaxConcurrentRequests = value }));
    }

    [Fact]
    public void MaxConcurrentRequests_DefaultsToSix_AndOneIsAllowed()
    {
        Assert.Equal(6, new PatchClientOptions().MaxConcurrentRequests);
        using var client = new ChunkFerryClient(_fx.Storage, new PatchClientOptions { RequireSignature = false, MaxConcurrentRequests = 1 });
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("../prod")]
    public void ExpectedChannelId_Invalid_Throws(string id)
    {
        Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage,
            new PatchClientOptions { RequireSignature = false, ExpectedChannelId = id }));
    }

    private ChunkFerryClient MinimumClient(long minimum) => new(_fx.Storage, new PatchClientOptions
    {
        TrustedKeys = [_key.PublicKey], Retry = EngineScenario.NoDelayRetry, ExpectedChannelId = "prod", MinimumChannelSequence = minimum,
    });

    [Fact]
    public async Task MinimumChannelSequence_LowerSequence_Refused_FetchedAndSupplied()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), sequence: 6));
        using var any = Client();
        using var client = MinimumClient(7);

        var ex = await Assert.ThrowsAsync<ChannelBelowMinimumException>(() => client.GetChannelAsync(Ct));
        Assert.Equal(("prod", 6L, 7L), (ex.ChannelId, ex.Sequence, ex.MinimumSequence));
        await Assert.ThrowsAsync<ChannelBelowMinimumException>(() => client.GetUpdateAsync(_fx.Tree.Root, Ct));
        await RefusedWithoutARequest<ChannelBelowMinimumException>(client, await any.GetChannelAsync(Ct), e => Assert.Equal(6, e.Sequence));
    }

    [Fact]
    public async Task MinimumChannelSequence_SameSequence_Loads()
    {
        await BuildSignedAsync("1.0.0");
        WriteSigned(ChannelFile, Channel("1.0.0", ManifestSha(_fx.VersionDirectory("1.0.0")), sequence: 7));
        using var client = MinimumClient(7);

        Assert.Equal(7, (await client.GetCurrentReleaseAsync(Ct)).ChannelSequence);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MinimumChannelSequence_BelowOne_Throws(long minimum) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => MinimumClient(minimum));

    [Fact]
    public void MinimumChannelSequence_WithoutExpectedChannelId_Throws() =>
        Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage,
            new PatchClientOptions { RequireSignature = false, MinimumChannelSequence = 7 }));
}
