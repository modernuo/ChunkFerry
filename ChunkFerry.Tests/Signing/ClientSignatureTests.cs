using System.Text;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Signing;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Signing;

public sealed class ClientSignatureTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Version = "1.0.0";
    private static readonly byte[] SentinelBytes = "do not touch\n"u8.ToArray();

    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();
    private readonly SigningKey _otherKey = SigningKey.Generate();

    public void Dispose()
    {
        _key.Dispose();
        _otherKey.Dispose();
        _fx.Dispose();
    }

    private string ManifestFile => Path.Combine(_fx.VersionDirectory(Version), "manifest.json.zst");
    private string SigFile => ManifestFile + ".sig";

    private async Task BuildAsync(string version = Version, int seed = 1)
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(5000, seed));
        _fx.Tree.Add("b/c.bin", TestTrees.Random(3000, seed + 100));
        await _fx.BuildAsync(version);
    }

    private static void SignFile(string path, params SigningKey[] keys) =>
        File.WriteAllBytes(path + ".sig",
            SignatureEnvelope.Serialize(keys.Select(k => EnvelopeSigner.Sign(File.ReadAllBytes(path), k)).ToArray()));

    private ChunkFerryClient Client(PatchClientOptions? options = null) =>
        new(_fx.Storage, options ?? Options([_key.PublicKey]));

    private static PatchClientOptions Options(IReadOnlyList<TrustedKey> keys, bool require = true, IManifestVerifier? verifier = null) =>
        new() { TrustedKeys = keys, RequireSignature = require, ManifestVerifier = verifier, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 };

    private async Task<ManifestSignatureException> LoadFails(ChunkFerryClient client) =>
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetReleaseAsync(Version));

    private string NewInstallRootWithSentinel()
    {
        var root = Path.Combine(_fx.Tree.Root, "install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "sentinel.txt"), SentinelBytes);
        return root;
    }

    private static void AssertOnlySentinel(string root)
    {
        Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName));
        Assert.Equal(SentinelBytes, File.ReadAllBytes(Path.Combine(root, "sentinel.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, ".chunkferry")));
    }

    [Fact]
    public async Task Load_Accepts_ValidSignature()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        using var client = Client();
        var release = await client.GetReleaseAsync(Version, ct: Ct);
        Assert.True(release.Authenticated);
        Assert.Equal(Version, release.Manifest.Version);
    }

    [Fact]
    public async Task Load_Rejects_TamperedManifestByte()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        var bytes = File.ReadAllBytes(ManifestFile);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(ManifestFile, bytes);
        using var client = Client();
        Assert.Equal(SignatureFailure.Invalid, (await LoadFails(client)).Reason);
    }

    [Fact]
    public async Task Load_Rejects_WrongKey()
    {
        await BuildAsync();
        SignFile(ManifestFile, _otherKey);
        using var client = Client();
        Assert.Equal(SignatureFailure.NoTrustedSignature, (await LoadFails(client)).Reason);
    }

    [Fact]
    public async Task Load_Rejects_Unsigned_WhenRequired()
    {
        await BuildAsync();
        using var client = Client();
        var ex = await LoadFails(client);
        Assert.Equal(SignatureFailure.Missing, ex.Reason);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_Rejects_Forbidden_Sig_AsMissing()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        _fx.Cdn.Faults = (r, _) => r.Path.EndsWith(".sig", StringComparison.Ordinal)
            ? new CdnFault.Status(System.Net.HttpStatusCode.Forbidden) : null;
        using var client = Client();
        Assert.Equal(SignatureFailure.Missing, (await LoadFails(client)).Reason);
        Assert.Single(_fx.Cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_RetriesTransientSigFailure()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        var failed = false;
        _fx.Cdn.Faults = (r, _) =>
        {
            if (failed || !r.Path.EndsWith(".sig", StringComparison.Ordinal)) return null;
            failed = true;
            return new CdnFault.Status(System.Net.HttpStatusCode.ServiceUnavailable);
        };
        using var client = Client();
        Assert.True((await client.GetReleaseAsync(Version, ct: Ct)).Authenticated);
        Assert.Equal(2, _fx.Cdn.Requests.Count(r => r.Path.EndsWith(".sig", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Load_Rejects_MalformedEnvelope()
    {
        await BuildAsync();
        File.WriteAllText(SigFile, "{}");
        using var client = Client();
        Assert.Equal(SignatureFailure.Malformed, (await LoadFails(client)).Reason);
        Assert.Single(_fx.Cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_Rejects_OversizedEnvelope_WithoutReadingItAll()
    {
        await BuildAsync();
        File.WriteAllBytes(SigFile, new byte[1024 * 1024]);
        using var client = Client();
        Assert.Equal(SignatureFailure.Malformed, (await LoadFails(client)).Reason);
    }

    [Fact]
    public async Task Load_Accepts_RotationEnvelope_OneKeyTrusted()
    {
        await BuildAsync();
        SignFile(ManifestFile, _otherKey, _key);
        using var client = Client();
        Assert.True((await client.GetReleaseAsync(Version, ct: Ct)).Authenticated);
    }

    [Fact]
    public async Task Load_IgnoresUnknownAlgEntry()
    {
        await BuildAsync();
        var good = EnvelopeSigner.Sign(File.ReadAllBytes(ManifestFile), _key);
        var unknown = new SignatureEntry("ed25519", good.KeyId, Convert.ToBase64String(new byte[64]));
        File.WriteAllBytes(SigFile, SignatureEnvelope.Serialize([unknown, good]));
        using var client = Client();
        Assert.True((await client.GetReleaseAsync(Version, ct: Ct)).Authenticated);
    }

    [Fact]
    public async Task Load_Accepts_Unsigned_WhenRequireSignatureFalse_AndKeysConfigured()
    {
        await BuildAsync();
        var options = Options([_key.PublicKey], require: false);
        Assert.False(options.RequireSignature);
        using var client = Client(options);
        var release = await client.GetReleaseAsync(Version, ct: Ct);
        Assert.False(release.Authenticated);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Load_Accepts_Unsigned_WhenRequireSignatureFalse_AndNoKeys()
    {
        await BuildAsync();
        var options = new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry };
        Assert.Same(UnsignedManifestVerifier.Instance, options.ResolveVerifier());
        using var client = Client(options);
        Assert.False((await client.GetReleaseAsync(Version, ct: Ct)).Authenticated);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public void Ctor_Throws_WhenRequireTrueAndNoKeys()
    {
        Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage, Options([], require: true)));
        Assert.Throws<ArgumentException>(() => new SignatureManifestVerifier([]));
    }

    [Fact]
    public void Ctor_Throws_OnNullTrustedKey() =>
        Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage, Options([null!])));

    [Fact]
    public void RequireSignature_DefaultsToTrue_FailsClosedWithoutKeys()
    {
        Assert.True(new PatchClientOptions().RequireSignature);
        Assert.IsType<SignatureManifestVerifier>(new PatchClientOptions { TrustedKeys = [_key.PublicKey] }.ResolveVerifier());
        // Default options, null options and keyless options all refuse to build a client: a launcher fails closed.
        Assert.Equal("TrustedKeys", Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage, new PatchClientOptions())).ParamName);
        Assert.Equal("TrustedKeys", Assert.Throws<ArgumentException>(() => new ChunkFerryClient(_fx.Storage)).ParamName);
    }

    [Fact]
    public void ParseTrustedKeys_AcceptsPemAndBase64Spki_RejectsGarbage()
    {
        var keys = PatchClientOptions.ParseTrustedKeys(
            [_key.ExportPublicKeyPem(), Convert.ToBase64String(_otherKey.PublicKey.Spki.Span)]);
        Assert.Equal([_key.KeyId, _otherKey.KeyId], keys.Select(k => k.KeyId));
        Assert.Throws<ArgumentException>(() => PatchClientOptions.ParseTrustedKeys(["not base64 !!"]));
        Assert.Throws<ArgumentException>(() => PatchClientOptions.ParseTrustedKeys([Convert.ToBase64String(new byte[91])]));
    }

    [Fact]
    public async Task ExplicitManifestVerifier_WinsOverResolvedOne()
    {
        await BuildAsync();
        var recording = new RecordingVerifier();
        using var client = Client(Options([_key.PublicKey], verifier: recording));
        var release = await client.GetReleaseAsync(Version, ct: Ct);
        Assert.Equal(1, recording.Calls);
        Assert.False(release.Authenticated);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerificationRunsBeforeDeserialize()
    {
        await BuildAsync();
        File.WriteAllText(ManifestFile, "{ not json");
        SignFile(ManifestFile, _key);
        using (var client = Client())
            await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetReleaseAsync(Version, ct: Ct));

        SignFile(ManifestFile, _otherKey);
        using (var client = Client())
            await LoadFails(client);
    }

    [Fact]
    public async Task Load_BadSignature_NeverRequestsChunksBin()
    {
        await BuildAsync();
        SignFile(ManifestFile, _otherKey);
        using var client = Client();
        await LoadFails(client);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst", StringComparison.Ordinal));
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.Contains("bundles/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChunkTableSwap_AfterSigning_IsRejected()
    {
        await BuildAsync(Version, seed: 1);
        SignFile(ManifestFile, _key);
        using (var other = new ReleaseFixture())
        {
            other.Tree.Add("a.bin", TestTrees.Random(5000, 77));
            other.Tree.Add("b/c.bin", TestTrees.Random(3000, 177));
            await other.BuildAsync(Version);
            File.Copy(Path.Combine(other.VersionDirectory(Version), "chunks.bin.zst"),
                Path.Combine(_fx.VersionDirectory(Version), "chunks.bin.zst"), overwrite: true);
        }

        using var client = Client();
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetReleaseAsync(Version, ct: Ct));
        Assert.Contains("chunks.bin.zst", ex.Message);
    }

    [Fact]
    public async Task Rejection_TouchesNoDisk_Sentinel()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        var bytes = File.ReadAllBytes(ManifestFile);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(ManifestFile, bytes);
        var root = NewInstallRootWithSentinel();

        using var client = Client();
        await LoadFails(client);

        AssertOnlySentinel(root);
        Assert.Equal(
            [$"versions/{Version}/manifest.json.zst", $"versions/{Version}/manifest.json.zst.sig"],
            _fx.Cdn.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task Engine_Refuses_HandBuiltRelease_WhenRequired()
    {
        await BuildAsync();
        var unauthenticated = await ManifestLoader.LoadAsync(
            _fx.Storage, ReleaseFixture.Prefix(Version), Version, UnsignedManifestVerifier.Instance, CancellationToken.None);
        var handBuilt = new LoadedRelease(unauthenticated.Manifest, unauthenticated.Chunks, unauthenticated.VersionPrefix,
            unauthenticated.ManifestSha256);
        var requestsBefore = _fx.Cdn.Requests.Count;
        var root = NewInstallRootWithSentinel();

        using var client = Client();
        var engine = new PatchEngine(_fx.Storage, new PatchEngineOptions { RequireAuthenticatedRelease = true });
        foreach (var release in new[] { unauthenticated, handBuilt })
        {
            await AssertMissing(() => client.PatchAsync(root, release));
            await AssertMissing(() => client.ScanAsync(root, release));
            await AssertMissing(() => client.VerifyAsync(root, release));
            await AssertMissing(() => client.RepairAsync(root, release));
            await AssertMissing(() => engine.PatchAsync(root, release, null, CancellationToken.None));
            await AssertMissing(() => engine.RepairAsync(root, release, null, null, CancellationToken.None));
            await AssertMissing(() => engine.PlanOnlyAsync(root, release, null, CancellationToken.None));
            await AssertMissing(() => engine.ScanAsync(root, release, null, CancellationToken.None));
        }

        AssertOnlySentinel(root);
        Assert.Equal(requestsBefore, _fx.Cdn.Requests.Count);
        return;

        static async Task AssertMissing(Func<Task> action) =>
            Assert.Equal(SignatureFailure.Missing, (await Assert.ThrowsAsync<ManifestSignatureException>(action)).Reason);
    }

    [Fact]
    public async Task Client_SetsEngineRequirement_EvenWithTestEngineOptions()
    {
        await BuildAsync();
        var release = await ManifestLoader.LoadAsync(
            _fx.Storage, ReleaseFixture.Prefix(Version), Version, UnsignedManifestVerifier.Instance, CancellationToken.None);
        var engineOptions = new PatchEngineOptions();
        using var client = new ChunkFerryClient(_fx.Storage, Options([_key.PublicKey]), engineOptions);
        Assert.True(engineOptions.RequireAuthenticatedRelease);
        var root = NewInstallRootWithSentinel();
        await Assert.ThrowsAsync<ManifestSignatureException>(() => client.PatchAsync(root, release, ct: Ct));
        AssertOnlySentinel(root);
    }

    [Fact]
    public async Task AuthenticatedRelease_Patches_AndWithCopyStaysAuthenticated()
    {
        await BuildAsync();
        SignFile(ManifestFile, _key);
        using var client = Client();
        var release = await client.GetReleaseAsync(Version, ct: Ct);
        var copy = release with { VersionPrefix = release.VersionPrefix };
        Assert.True(copy.Authenticated);
        var root = NewInstallRootWithSentinel();
        var result = await client.PatchAsync(root, copy, ct: Ct);
        Assert.True(result.Success);
        Assert.True((await client.VerifyAsync(root, copy, ct: Ct)).Success);
    }

    [Fact]
    public async Task Engine_Accepts_HandBuiltRelease_WhenNotRequired()
    {
        await BuildAsync();
        var loaded = await ManifestLoader.LoadAsync(
            _fx.Storage, ReleaseFixture.Prefix(Version), Version, UnsignedManifestVerifier.Instance, CancellationToken.None);
        var handBuilt = new LoadedRelease(loaded.Manifest, loaded.Chunks, loaded.VersionPrefix, loaded.ManifestSha256);
        var root = NewInstallRootWithSentinel();

        using var client = Client(new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });
        Assert.True((await client.PatchAsync(root, handBuilt, ct: Ct)).Success);
        Assert.True((await client.VerifyAsync(root, handBuilt, ct: Ct)).Success);
        var engine = new PatchEngine(_fx.Storage);
        Assert.Equal(0, (await engine.PlanOnlyAsync(root, handBuilt, null, CancellationToken.None)).FilesToUpdate);
    }

    [Fact]
    public async Task GetVerifiedChannelBytes_RejectsTamper_AndAcceptsValid()
    {
        var channel = Path.Combine(_fx.CdnRoot, "channel.json");
        var content = Encoding.UTF8.GetBytes("{\"current\":{\"version\":\"1.0.0\"}}");
        File.WriteAllBytes(channel, content);

        using var client = Client();
        Assert.Equal(SignatureFailure.Missing,
            (await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetVerifiedChannelBytesAsync(ct: Ct))).Reason);

        SignFile(channel, _key);
        Assert.Equal(content, (await client.GetVerifiedChannelBytesAsync(ct: Ct)).ToArray());

        var tampered = (byte[])content.Clone();
        tampered[^3] ^= 0x01;
        File.WriteAllBytes(channel, tampered);
        Assert.Equal(SignatureFailure.Invalid,
            (await Assert.ThrowsAsync<ManifestSignatureException>(() => client.GetVerifiedChannelBytesAsync(ct: Ct))).Reason);

        using var unverified = Client(new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry });
        Assert.Equal(tampered, (await unverified.GetVerifiedChannelBytesAsync(ct: Ct)).ToArray());
    }

    [Fact]
    public async Task GetVerifiedChannelBytes_RejectsOversizedChannel()
    {
        File.WriteAllBytes(Path.Combine(_fx.CdnRoot, "channel.json"), new byte[VerifiedBlobReader.MaxBlobBytes + 1]);
        using var client = Client(new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry });
        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetVerifiedChannelBytesAsync(ct: Ct));
    }

    private sealed class RecordingVerifier : IManifestVerifier
    {
        public int Calls;

        public ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }
}
