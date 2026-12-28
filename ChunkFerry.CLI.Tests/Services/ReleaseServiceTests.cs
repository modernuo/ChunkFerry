using System.Security.Cryptography;
using System.Text.Json;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>build, publish and promote through <see cref="ReleaseService"/>.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class ReleaseServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_rsvc_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly RecordingTarget _remote = new();
    private readonly ReleaseService _service;

    public ReleaseServiceTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
        _service = new ReleaseService(new FakeCredentials(null), null, _ => _remote);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Workspace => Path.Combine(_root, "ws");

    private string Source(string name = "src", int seed = 1) => ReleaseTestHelper.WriteTree(Path.Combine(_root, name),
        ("client.exe", ReleaseTestHelper.Random(300_000, seed)),
        ("data/map0.mul", ReleaseTestHelper.Random(200_000, seed + 1)),
        ("readme.txt", ReleaseTestHelper.Random(1_000, seed + 2)));

    private Task<WorkspaceManager> InitAsync() => ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod", "beta");

    /// <summary>A key pair under the workspace, configured as <c>signing.keyPath</c> (trusting its public key).</summary>
    private async Task<string> ConfigureSigningAsync(WorkspaceManager workspace)
    {
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(workspace.WorkspacePath, "keys", "release.key"), Plaintext: true));
        Assert.True(keygen.Ok, keygen.Error?.Message);
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "keys/release.key", TrustedKeyPaths = ["keys/release.key.pub.pem"] };
        await workspace.SaveConfigAsync(config, Ct);
        return keygen.Data!.KeyId;
    }

    private BuildRequest Build(string version, string channel = "prod", string? source = null) =>
        new(Workspace, source ?? Source(), version, channel, CompressionLevel: 3);

    private async Task BuildOkAsync(string version, string channel = "prod", string? source = null)
    {
        var result = await _service.BuildAsync(Build(version, channel, source), null, Ct);
        Assert.True(result.Ok, result.Error?.Message);
    }

    private static PublishRequest Publish(string? version, string channel = "prod", PublishTarget? target = null, bool skipChannelJson = false) =>
        new(Path.Combine(Path.GetTempPath(), "unused"), channel, version, target ?? PublishTarget.ChannelProfile, SkipChannelJson: skipChannelJson);

    private Task<ServiceResult<PublishResult>> PublishAsync(PublishRequest request, IProgress<OwnerEvent>? progress = null,
        CancellationToken? ct = null) =>
        _service.PublishAsync(request with { WorkspacePath = Workspace }, progress, ct ?? Ct);

    [Fact]
    public async Task Build_SourceFolder_ProducesSignedV2Version()
    {
        var workspace = await InitAsync();
        var keyId = await ConfigureSigningAsync(workspace);

        var result = await _service.BuildAsync(Build("1.0.0"), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Warnings);
        var data = result.Data!;
        Assert.True(data.Signed);
        Assert.Equal(keyId, data.KeyId);
        Assert.Equal([keyId], data.KeyIds);
        Assert.Equal(3, data.Files);
        Assert.Equal(301_000 + 200_000, data.RawBytes);
        Assert.True(data.Bundles >= 1);
        var dir = workspace.GetVersionPath("prod", "1.0.0");
        Assert.Equal(dir, data.VersionPath);
        Assert.True(File.Exists(Path.Combine(dir, "manifest.json.zst")));
        Assert.True(File.Exists(Path.Combine(dir, "manifest.json.zst.sig")));
        Assert.True(File.Exists(Path.Combine(dir, "chunks.bin.zst")));
        Assert.Equal(data.Bundles, Directory.GetFiles(Path.Combine(dir, "bundles"), "*.cfb").Length);
        var loaded = await ReleaseTestHelper.LoadAsync(dir);
        Assert.Equal("1.0.0", loaded.Manifest.Version);
        Assert.Equal(VersionStatus.Staged, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
    }

    [Fact]
    public async Task Build_NoKey_SucceedsUnsignedWithWarning()
    {
        var workspace = await InitAsync();

        var result = await _service.BuildAsync(Build("1.0.0"), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.False(result.Data!.Signed);
        Assert.Null(result.Data.KeyId);
        Assert.Equal("signing.unsigned", Assert.Single(result.Warnings).Code);
        Assert.False(File.Exists(workspace.GetManifestPath("prod", "1.0.0") + ".sig"));
    }

    [Fact]
    public async Task Build_ConfiguredKeyCannotLoad_Exit3KeyUnavailable_NothingBuilt()
    {
        var workspace = await InitAsync();
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "missing.key" };
        await workspace.SaveConfigAsync(config, Ct);

        var result = await _service.BuildAsync(Build("1.0.0"), null, Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("signing.keyUnavailable", result.Error!.Code);
        Assert.Contains("missing.key", result.Error.Message);
        Assert.False(workspace.VersionExists("prod", "1.0.0"));
    }

    [Fact]
    public async Task Build_SigningKeyPathOverride_SignsWithThatKey()
    {
        var workspace = await InitAsync();
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(_root, "other.key"), Plaintext: true));

        var result = await _service.BuildAsync(Build("1.0.0") with { SigningKeyPath = keygen.Data!.PrivatePath }, null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(keygen.Data.KeyId, result.Data!.KeyId);
        Assert.True(File.Exists(workspace.GetManifestPath("prod", "1.0.0") + ".sig"));
    }

    [Fact]
    public async Task Build_ExistingVersion_RefusedWithoutForce_RebuiltWithForce()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");

        var again = await _service.BuildAsync(Build("1.0.0"), null, Ct);
        var forced = await _service.BuildAsync(Build("1.0.0") with { Force = true }, null, Ct);

        Assert.Equal(ExitCodes.Failure, again.ExitCode);
        Assert.Equal("build.versionExists", again.Error!.Code);
        Assert.True(forced.Ok, forced.Error?.Message);
    }

    [Fact]
    public async Task Build_OutsideWorkspace_Exit3WithInitHint()
    {
        var result = await _service.BuildAsync(new BuildRequest(_root, Source(), "1.0.0", "prod"), null, Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.notFound", result.Error!.Code);
        Assert.Contains("chunkferry init", result.Error.Hint);
    }

    [Fact]
    public async Task Build_ReportsProgressAndBaseComparison()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");
        var events = new List<OwnerEvent>();

        var result = await _service.BuildAsync(Build("1.0.1", source: Source("src2", seed: 7)) with { Base = "1.0.0" },
            new ListProgress(events), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new BuildComparison("prod", "1.0.0", 0, 3, 0, 0), result.Data!.Comparison);
        Assert.Contains(events, e => e is OwnerProgress { Operation: "build", Phase: "chunking" });
    }

    [Fact]
    public async Task Publish_Signed_UploadsInAsBuiltOrder_ChannelJsonLast()
    {
        var workspace = await InitAsync();
        var keyId = await ConfigureSigningAsync(workspace);
        await BuildOkAsync("1.0.0");

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Warnings);
        Assert.Equal([keyId], result.Data!.KeyIds);
        // Upload order: bundles → chunks.bin.zst → manifest.json.zst → manifest.json.zst.sig → channel.json.sig → channel.json.
        var paths = _remote.Log.Select(e => e.Path).ToList();
        var bundles = paths.TakeWhile(p => p.StartsWith("prod/versions/1.0.0/bundles/", StringComparison.Ordinal)).Count();
        Assert.True(bundles >= 1);
        Assert.Equal(
            ["prod/versions/1.0.0/chunks.bin.zst", "prod/versions/1.0.0/manifest.json.zst", "prod/versions/1.0.0/manifest.json.zst.sig",
                "prod/channel.json.sig", "prod/channel.json"],
            paths.Skip(bundles));
        using var keys = WorkspaceSigning.ResolveKeys(workspace.Config!, workspace.WorkspacePath);
        SignatureEnvelopeVerifier.Verify(_remote.Last("prod/channel.json"), _remote.Last("prod/channel.json.sig"), keys.TrustedKeys);
        Assert.Equal("prod/versions/1.0.0", result.Data.RemotePath);
        Assert.Equal("https://prod.cdn.example.com/prod/channel.json", result.Data.ChannelJsonUrl);
    }

    [Fact]
    public async Task Publish_Unsigned_SucceedsWithWarnings_UploadsNoSig_EvenWithALocalLeftover()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        File.WriteAllText(workspace.GetManifestPath("prod", "1.0.0") + ".sig", "[]");

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(result.Data!.Signed);
        Assert.Equal(["signing.unsigned", "signing.staleSignatureIgnored"], result.Warnings.Select(w => w.Code));
        Assert.DoesNotContain(_remote.Log, e => e.Path.EndsWith(".sig", StringComparison.Ordinal));
        Assert.Equal("prod/channel.json", _remote.Log[^1].Path);
    }

    [Fact]
    public async Task Publish_ToLocalDir_WritesAClientLoadableRelease()
    {
        var workspace = await InitAsync();
        await ConfigureSigningAsync(workspace);
        await BuildOkAsync("1.0.0");
        var cdn = Path.Combine(_root, "cdn root é");

        var result = await PublishAsync(Publish("1.0.0", target: PublishTarget.Parse("dir:" + cdn)));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(_remote.Log);
        Assert.Equal(Path.Combine(cdn, "prod", "channel.json"), result.Data!.ChannelJsonUrl);
        Assert.True(File.Exists(Path.Combine(cdn, "prod", "channel.json.sig")));
        var loaded = await ManifestLoader.LoadAsync(new LocalStorageProvider(Path.Combine(cdn, "prod")), "versions/1.0.0", "1.0.0",
            UnsignedManifestVerifier.Instance, Ct);
        Assert.Equal(3, loaded.Manifest.Files.Count);
        Assert.Empty(Directory.GetFiles(cdn, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Publish_Cancelled_Exit130_ChannelJsonNotWritten()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // Cancel as soon as the first object (a bundle) is uploaded.
        var progress = new ListProgress([], e =>
        {
            if (e is OwnerProgress { Phase: "upload", Done: 1 }) cts.Cancel();
        });

        var result = await PublishAsync(Publish("1.0.0"), progress, cts.Token);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal("cancelled", result.Error!.Code);
        Assert.Contains("/bundles/", Assert.Single(_remote.Log).Path);
        Assert.DoesNotContain(_remote.Log, e => e.Path.EndsWith("channel.json", StringComparison.Ordinal));
        Assert.Equal(VersionStatus.Failed, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.Null((await workspace.LoadChannelStateAsync("prod", Ct))?.Current);
    }

    [Fact]
    public async Task Publish_MissingCredentials_Exit3()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");
        var service = new ReleaseService(new FakeCredentials("No S3 credentials: CHUNKFERRY_S3_ACCESS_KEY is not set."));

        var result = await service.PublishAsync(Publish("1.0.0") with { WorkspacePath = Workspace }, null, Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("credentials.missing", result.Error!.Code);
        Assert.Contains("CHUNKFERRY_S3_ACCESS_KEY", result.Error.Message);
        Assert.NotNull(result.Error.Hint);
    }

    /// <summary>The profile that `init` without storage wrote before 1.0.</summary>
    private static PublishProfile Placeholder(string channel) => new()
    {
        Endpoint = "https://s3.amazonaws.com",
        Bucket = "test-cdn",
        Region = "us-east-1",
        PublicUrl = $"https://{channel}.cdn.example.com",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_And_Republish_ChannelWithoutStorage_Exit3_ContactNothing(bool writtenByAnOlderInit)
    {
        var workspace = await InitAsync();
        var config = await workspace.LoadConfigAsync(Ct);
        config.PublishProfiles.Clear();
        if (writtenByAnOlderInit) config.PublishProfiles["prod-cdn"] = Placeholder("prod");
        await workspace.SaveConfigAsync(config, Ct);
        var folder = PublishTarget.Parse("dir:" + Path.Combine(_root, "cdn"));
        await BuildOkAsync("1.0.0");
        Assert.True((await PublishAsync(Publish("1.0.0", target: folder))).Ok);
        await BuildOkAsync("1.0.1", source: Source("src2", seed: 9));
        Assert.True((await PublishAsync(Publish("1.0.1", target: folder))).Ok);
        await BuildOkAsync("1.0.2", source: Source("src3", seed: 19));

        foreach (var target in new[] { PublishTarget.ChannelProfile, PublishTarget.Parse("prod-cdn") })
        {
            var publish = await PublishAsync(Publish("1.0.2", target: target));
            AssertNoStorage("publish.profileMissing", publish.ExitCode, publish.Error);
            foreach (var dryRun in new[] { false, true })
            {
                var republish = await _service.RepublishAsync(
                    new RepublishRequest(Workspace, "prod", "1.0.0", "1.0.3", target, DryRun: dryRun), null, Ct);
                AssertNoStorage("republish.profileMissing", republish.ExitCode, republish.Error);
            }
        }

        Assert.Empty(_remote.Log);
        Assert.False(Directory.Exists(workspace.GetVersionPath("prod", "1.0.3")));

        static void AssertNoStorage(string code, int exit, ServiceError? error)
        {
            Assert.Equal((ExitCodes.NotConfigured, code), (exit, error?.Code));
            Assert.Contains("prod channel has no storage yet", error!.Message);
            Assert.Contains("--target dir:<folder>", error.Hint);
            Assert.Contains("chunkferry init --endpoint", error.Hint);
        }
    }

    [Fact]
    public async Task Publish_UnknownProfileName_Exit3_NamesIt()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");

        var result = await PublishAsync(Publish("1.0.0", target: PublishTarget.Parse("typo")));

        Assert.Equal((ExitCodes.NotConfigured, "publish.profileMissing"), (result.ExitCode, result.Error?.Code));
        Assert.Contains("'typo'", result.Error!.Message);
    }

    [Fact]
    public async Task Publish_OldInitProfileWithTheOwnersBucket_IsUsed()
    {
        var workspace = await InitAsync();
        var config = await workspace.LoadConfigAsync(Ct);
        config.PublishProfiles["prod-cdn"] = Placeholder("prod");
        config.PublishProfiles["prod-cdn"].Bucket = "my-real-bucket";
        await workspace.SaveConfigAsync(config, Ct);
        await BuildOkAsync("1.0.0");

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.NotEmpty(_remote.Log);
    }

    [Fact]
    public async Task Publish_SecondRun_SkipsExistingObjects()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");
        var cdn = PublishTarget.Parse("dir:" + Path.Combine(_root, "cdn"));

        var first = await PublishAsync(Publish("1.0.0", target: cdn));
        var second = await PublishAsync(Publish("1.0.0", target: cdn));

        Assert.True(first.Ok, first.Error?.Message);
        Assert.True(second.Ok, second.Error?.Message);
        Assert.Equal(0, first.Data!.SkippedObjects);
        // Same build: bundles and chunks.bin.zst are skipped; manifest.json.zst is always rewritten.
        Assert.Equal(first.Data.UploadedObjects - 1, second.Data!.SkippedObjects);
        Assert.Equal(1, second.Data.UploadedObjects);
    }

    [Fact]
    public async Task Publish_RecordsHistoryLiveAndSupersedesThePreviousVersion()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        Assert.True((await PublishAsync(Publish("1.0.0"))).Ok);
        await BuildOkAsync("1.0.1", source: Source("src2", seed: 9));

        var result = await PublishAsync(Publish("1.0.1"));

        Assert.True(result.Ok, result.Error?.Message);
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.1", state.Current!.Version);
        var latest = state.History.Single(h => h.Version == "1.0.1");
        Assert.Equal(VersionStatus.Live, latest.Status);
        Assert.NotNull(latest.PublishedAt);
        Assert.Equal(VersionStatus.Superseded, state.History.Single(h => h.Version == "1.0.0").Status);
        Assert.Equal(VersionStatus.Superseded, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.DoesNotContain((await workspace.LoadStateAsync(Ct)).PendingPublish, x => x.Channel == "prod");
    }

    [Fact]
    public async Task Publish_ChannelPrefixWithTrailingSlash_HasNoDoubleSlash()
    {
        await InitAsync();   // init gives beta the prefix "beta/"
        await BuildOkAsync("1.0.0-beta.1", channel: "beta");

        var result = await PublishAsync(Publish("1.0.0-beta.1", channel: "beta"));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.All(_remote.Log, e => Assert.DoesNotContain("//", e.Path));
        Assert.Contains(_remote.Log, e => e.Path == "beta/versions/1.0.0-beta.1/manifest.json.zst");
        Assert.Equal("beta/channel.json", _remote.Log[^1].Path);
        Assert.Equal("https://beta.cdn.example.com/beta/versions/1.0.0-beta.1/manifest.json.zst", result.Data!.ManifestUrl);
    }

    [Fact]
    public async Task Publish_SkipChannelJson_UploadsVersionButLeavesItStaged()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");

        var result = await PublishAsync(Publish("1.0.0", skipChannelJson: true));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(result.Data!.ChannelJsonUpdated);
        Assert.Contains(_remote.Log, e => e.Path == "prod/versions/1.0.0/manifest.json.zst");
        Assert.DoesNotContain(_remote.Log, e => e.Path.Contains("channel.json", StringComparison.Ordinal));
        Assert.Null((await workspace.LoadChannelStateAsync("prod", Ct))?.Current);
        Assert.Equal(VersionStatus.Staged, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
    }

    [Fact]
    public async Task Publish_ConfiguredKeyMissing_Exit3_NothingUploaded()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");   // unsigned
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "missing.key" };
        await workspace.SaveConfigAsync(config, Ct);

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("signing.keyUnavailable", result.Error!.Code);
        Assert.Empty(_remote.Log);
        Assert.False(File.Exists(workspace.GetManifestPath("prod", "1.0.0") + ".sig"));
    }

    [Fact]
    public async Task Publish_TamperedBundle_Exit4_NothingUploaded()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        var bundle = Directory.GetFiles(workspace.GetBundlesPath("prod", "1.0.0"), "*.cfb")[0];
        File.AppendAllText(bundle, "x");

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.Equal(ExitCodes.VerificationFailed, result.ExitCode);
        Assert.Equal("release.invalid", result.Error!.Code);
        Assert.Empty(_remote.Log);
    }

    [Fact]
    public async Task Publish_WhileBuildLocked_Fails()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        using var held = BuildLock.TryAcquire(workspace.GetVersionPath("prod", "1.0.0"));
        Assert.NotNull(held);

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("release.locked", result.Error!.Code);
        Assert.Empty(_remote.Log);
    }

    [Fact]
    public async Task Publish_HoldsTheVersionLock_ConcurrentBuildIsRefused()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");
        ServiceResult<BuildResult>? concurrent = null;
        var progress = new ListProgress([], e =>
        {
            // Mid-upload, another build --force of the same version (on another thread, as a second process would).
            if (e is OwnerProgress { Phase: "upload", Done: 1 } && concurrent is null)
                concurrent = Task.Run(() => _service.BuildAsync(Build("1.0.0", source: Source("src3", 5)) with { Force = true }, null, Ct))
                    .GetAwaiter().GetResult();
        });

        var result = await PublishAsync(Publish("1.0.0"), progress);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.NotNull(concurrent);
        Assert.Equal("release.locked", concurrent.Error!.Code);
        // The published build is the one that was validated.
        Assert.Equal(_remote.Last("prod/versions/1.0.0/manifest.json.zst"), File.ReadAllBytes(Path.Combine(Workspace, "channels", "prod", "versions", "1.0.0", "manifest.json.zst")));
    }

    [Fact]
    public async Task Publish_FailedStagingUpload_KeepsTheOriginalOptionsInTheRetryAdvice()
    {
        await InitAsync();
        await BuildOkAsync("1.0.0");
        _remote.FailOn = path => path.EndsWith("/manifest.json.zst", StringComparison.Ordinal)
            ? new HttpRequestException("interrupted") : null;

        var failed = await PublishAsync(Publish("1.0.0", target: PublishTarget.Parse("prod-cdn"), skipChannelJson: true));

        Assert.Equal("publish.uploadFailed", failed.Error?.Code);
        Assert.Contains("--skip-channel-json", failed.Error!.Hint);
        Assert.Contains("--target", failed.Error.Hint);
        Assert.DoesNotContain("objects already uploaded are skipped", failed.Error.Hint);
    }

    [Fact]
    public async Task Publish_AfterAFailedPublish_BarePublishResumesIt_NotAnOlderStagedVersion()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.1.0");
        await BuildOkAsync("1.2.0", source: Source("src2", seed: 5));
        _remote.FailOn = path => path.EndsWith("/manifest.json.zst", StringComparison.Ordinal) ? new HttpRequestException("503 Slow Down") : null;

        var failed = await PublishAsync(Publish("1.2.0"));

        Assert.Equal(ExitCodes.Network, failed.ExitCode);
        Assert.Equal("publish.uploadFailed", failed.Error!.Code);
        Assert.Contains("chunkferry publish -c prod -v 1.2.0", failed.Error.Hint);
        Assert.Equal(VersionStatus.Failed, (await workspace.LoadVersionMetadataAsync("prod", "1.2.0", Ct))!.Status);

        _remote.FailOn = null;
        var resumed = await PublishAsync(Publish(null));

        Assert.True(resumed.Ok, resumed.Error?.Message);
        Assert.Equal("1.2.0", resumed.Data!.Version);
        Assert.Equal("1.2.0", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
        Assert.Equal(VersionStatus.Staged, (await workspace.LoadVersionMetadataAsync("prod", "1.1.0", Ct))!.Status);
    }

    [Fact]
    public async Task Publish_Bare_NeverMovesTheChannelBackwards_ExplicitVersionStillWorks()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.1.0");
        await BuildOkAsync("1.2.0", source: Source("src2", seed: 5));
        _remote.FailOn = path => path.StartsWith("prod/versions/1.1.0/", StringComparison.Ordinal) ? new HttpRequestException("503") : null;
        Assert.Equal("publish.uploadFailed", (await PublishAsync(Publish("1.1.0"))).Error!.Code);
        _remote.FailOn = null;
        Assert.True((await PublishAsync(Publish("1.2.0"))).Ok);
        var uploads = _remote.Log.Count;

        var bare = await PublishAsync(Publish(null));

        Assert.Equal(ExitCodes.Failure, bare.ExitCode);
        Assert.Equal("publish.nothingStaged", bare.Error!.Code);
        Assert.Contains("1.1.0", bare.Error.Message);
        Assert.Contains("-v <version>", bare.Error.Hint);
        Assert.Contains("republish", bare.Error.Hint);
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.Equal("1.2.0", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);

        var explicitOlder = await PublishAsync(Publish("1.1.0"));

        Assert.True(explicitOlder.Ok, explicitOlder.Error?.Message);
        Assert.Equal("1.1.0", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
    }

    [Fact]
    public async Task Publish_Bare_UnknownBuildTimes_FallsBackToTheAsBuiltOrder()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.1.0");
        await BuildOkAsync("1.2.0", source: Source("src2", seed: 5));
        await BuildOkAsync("1.3.0", source: Source("src3", seed: 9));
        Assert.True((await PublishAsync(Publish("1.2.0"))).Ok);
        foreach (var v in new[] { "1.1.0", "1.3.0" })
        {
            var m = (await workspace.LoadVersionMetadataAsync("prod", v, Ct))!;
            m.Build.BuiltAt = default;
            await workspace.SaveVersionMetadataAsync("prod", v, m, Ct);
        }

        var bare = await PublishAsync(Publish(null));

        Assert.True(bare.Ok, bare.Error?.Message);
        Assert.Equal("1.3.0", bare.Data!.Version);
    }

    [Fact]
    public async Task Publish_Bare_ResumesAVersionStuckInPublishing()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.1.0");
        await BuildOkAsync("1.2.0", source: Source("src2", seed: 5));
        var stuck = (await workspace.LoadVersionMetadataAsync("prod", "1.2.0", Ct))!;
        stuck.Status = VersionStatus.Publishing;   // a crashed publish
        await workspace.SaveVersionMetadataAsync("prod", "1.2.0", stuck, Ct);

        var result = await PublishAsync(Publish(null));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("1.2.0", result.Data!.Version);
    }

    public static TheoryData<string> UnexpectedFailures => ["crypto", "data"];

    [Theory]
    [MemberData(nameof(UnexpectedFailures))]
    public async Task Publish_UnexpectedExceptionWritingChannelJson_MarksFailed_ReturnsMappedError(string kind)
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        _remote.FailOn = path => path == "prod/channel.json"
            ? kind == "crypto" ? new CryptographicException("key handle closed") : new InvalidDataException("bad envelope")
            : null;

        var result = await PublishAsync(Publish("1.0.0"));

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("publish.channelJsonFailed", result.Error!.Code);
        Assert.Contains("chunkferry publish -c prod -v 1.0.0", result.Error.Hint);
        Assert.Equal(VersionStatus.Failed, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.Null((await workspace.LoadChannelStateAsync("prod", Ct))?.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Promote_OverTheTargetChannelsLiveVersion_Refused_EvenWithForce(bool force)
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0");
        Assert.True((await PublishAsync(Publish("1.0.0"))).Ok);
        await BuildOkAsync("1.0.0-beta.2", channel: "beta", source: Source("src2", seed: 3));
        var liveManifest = await File.ReadAllBytesAsync(workspace.GetManifestPath("prod", "1.0.0"), Ct);

        var result = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.0.0-beta.2", "beta", "prod", As: "1.0.0", Force: force), Ct);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("promote.targetLive", result.Error!.Code);
        Assert.Contains("--as <new version>", result.Error.Hint);
        Assert.Equal(liveManifest, await File.ReadAllBytesAsync(workspace.GetManifestPath("prod", "1.0.0"), Ct));
        Assert.Equal(VersionStatus.Live, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
    }

    [Fact]
    public async Task Promote_RewritesVersion_DropsStaleSig_PublishReSigns()
    {
        var workspace = await InitAsync();
        await ConfigureSigningAsync(workspace);
        await BuildOkAsync("1.0.0-beta.1", channel: "beta");
        Assert.True(File.Exists(workspace.GetManifestPath("beta", "1.0.0-beta.1") + ".sig"));

        var promote = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.0.0-beta.1", "beta", "prod", As: "1.0.0"), Ct);

        Assert.True(promote.Ok, promote.Error?.Message);
        Assert.Equal("1.0.0", promote.Data!.NewVersion);
        Assert.False(promote.Data.Replaced);
        var manifest = workspace.GetManifestPath("prod", "1.0.0");
        Assert.False(File.Exists(manifest + ".sig"));
        Assert.Equal("1.0.0", (await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"))).Manifest.Version);
        var metadata = (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!;
        Assert.Equal(VersionStatus.Staged, metadata.Status);
        Assert.Equal("beta", metadata.PromotedFrom!.SourceChannel);
        Assert.Equal("1.0.0", (await workspace.LoadChannelStateAsync("prod", Ct))!.History[0].Version);

        var publish = await PublishAsync(Publish("1.0.0"));

        Assert.True(publish.Ok, publish.Error?.Message);
        using var keys = WorkspaceSigning.ResolveKeys(workspace.Config!, workspace.WorkspacePath);
        SignatureEnvelopeVerifier.Verify(_remote.Last("prod/versions/1.0.0/manifest.json.zst"),
            _remote.Last("prod/versions/1.0.0/manifest.json.zst.sig"), keys.TrustedKeys);
    }

    [Fact]
    public async Task Promote_TargetExists_RefusedWithoutForce_ReplacedWithForce()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0", channel: "prod");
        await BuildOkAsync("1.0.0-beta.2", channel: "beta", source: Source("src2", seed: 3));
        var request = new PromoteRequest(Workspace, "1.0.0-beta.2", "beta", "prod", As: "1.0.0");

        var refused = await _service.PromoteAsync(request, Ct);
        var forced = await _service.PromoteAsync(request with { Force = true }, Ct);

        Assert.Equal("promote.targetExists", refused.Error!.Code);
        Assert.True(forced.Ok, forced.Error?.Message);
        Assert.True(forced.Data!.Replaced);
        // No stale bundles of the replaced build: the folder publishes cleanly.
        Assert.True((await PublishAsync(Publish("1.0.0"))).Ok);
        Assert.Single((await workspace.LoadChannelStateAsync("prod", Ct))!.History, h => h.Version == "1.0.0");
    }

    /// <summary>
    /// A forced promote that fails while copying (here: the source manifest does not parse) leaves the version it was
    /// going to replace untouched, and no staging folder behind.
    /// </summary>
    [Fact]
    public async Task Promote_ForcedCopyFails_TargetUntouched_NoLeftovers()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0", channel: "prod");
        await BuildOkAsync("1.0.0-beta.2", channel: "beta", source: Source("src2", seed: 3));
        var target = workspace.GetVersionPath("prod", "1.0.0");
        var before = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(target, f), File.ReadAllBytes);
        await File.WriteAllTextAsync(workspace.GetManifestPath("beta", "1.0.0-beta.2"), "{ not json", Ct);

        var result = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.0.0-beta.2", "beta", "prod", As: "1.0.0", Force: true), Ct);

        Assert.False(result.Ok);
        Assert.Equal("release.invalid", result.Error!.Code);
        var after = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(target, f), File.ReadAllBytes);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));
        var channelDir = Path.GetDirectoryName(Path.GetDirectoryName(target))!;
        Assert.Empty(Directory.GetDirectories(channelDir, ".promote-*"));
        Assert.Equal(["1.0.0"], workspace.GetVersions("prod"));
    }

    /// <summary>
    /// The forced promote's swap: a move into the target that fails part way restores the target's old contents (and
    /// keeps its build lock), and leaves no backup folder.
    /// </summary>
    [Fact]
    public void ReplaceVersionContents_MoveFailsPartWay_RestoresTheTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "chunkferry-swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = Path.Combine(root, "1.0.0");
            var staging = Path.Combine(root, ".promote-staging");
            Directory.CreateDirectory(Path.Combine(target, "bundles"));
            File.WriteAllText(Path.Combine(target, ".build.lock"), "");
            File.WriteAllText(Path.Combine(target, "manifest.json.zst"), "old manifest");
            File.WriteAllText(Path.Combine(target, "stale.bundle"), "old bundle");
            File.WriteAllText(Path.Combine(target, "bundles", "a.bin"), "old a");
            Directory.CreateDirectory(Path.Combine(target, "empty"));
            Directory.CreateDirectory(Path.Combine(staging, "bundles"));
            File.WriteAllText(Path.Combine(staging, "manifest.json.zst"), "new manifest");
            File.WriteAllText(Path.Combine(staging, "chunks.bin.zst"), "new chunks");
            File.WriteAllText(Path.Combine(staging, "bundles", "b.bin"), "new b");
            var before = SwapSnapshot(target);

            var moves = 0;
            var ex = Assert.Throws<IOException>(() => ReleaseService.ReplaceVersionContents(staging, target, (from, to) =>
            {
                if (++moves == 2) throw new IOException("disk gone");
                if (File.Exists(from)) File.Move(from, to);
                else Directory.Move(from, to);
            }));

            Assert.Equal("disk gone", ex.Message);
            Assert.Equal(before, SwapSnapshot(target));
            Assert.Empty(Directory.GetDirectories(root, ".promote-backup-*"));

            // The failed swap removed what had moved in (promote discards its staging either way); stage again.
            Directory.CreateDirectory(Path.Combine(staging, "bundles"));
            File.WriteAllText(Path.Combine(staging, "manifest.json.zst"), "new manifest");
            File.WriteAllText(Path.Combine(staging, "bundles", "b.bin"), "new b");
            ReleaseService.ReplaceVersionContents(staging, target);
            var swapped = SwapSnapshot(target);
            Assert.Equal("", swapped[".build.lock"]);
            Assert.Equal("new manifest", swapped["manifest.json.zst"]);
            Assert.Equal("new b", swapped[Path.Combine("bundles", "b.bin")]);
            Assert.False(swapped.ContainsKey("stale.bundle"));
            Assert.False(swapped.ContainsKey(Path.Combine("bundles", "a.bin")));
            Assert.Empty(Directory.GetDirectories(root, ".promote-backup-*"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

    }

    /// <summary>A move aside that fails part way (a locked file, say) puts back what had already moved aside.</summary>
    [Fact]
    public void ReplaceVersionContents_MoveAsideFailsPartWay_RestoresTheTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "chunkferry-swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = Path.Combine(root, "1.0.0");
            var staging = Path.Combine(root, ".promote-staging");
            Directory.CreateDirectory(Path.Combine(target, "bundles"));
            Directory.CreateDirectory(Path.Combine(target, "empty"));
            File.WriteAllText(Path.Combine(target, ".build.lock"), "");
            File.WriteAllText(Path.Combine(target, "manifest.json.zst"), "old manifest");
            File.WriteAllText(Path.Combine(target, "stale.bundle"), "old bundle");
            File.WriteAllText(Path.Combine(target, "bundles", "a.bin"), "old a");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "manifest.json.zst"), "new manifest");
            var before = SwapSnapshot(target);

            var moves = 0;
            var ex = Assert.Throws<IOException>(() => ReleaseService.ReplaceVersionContents(staging, target, moveAside: (from, to) =>
            {
                if (++moves == 2) throw new IOException("file locked");
                if (File.Exists(from)) File.Move(from, to);
                else Directory.Move(from, to);
            }));

            Assert.Equal("file locked", ex.Message);
            Assert.Equal(before, SwapSnapshot(target));
            Assert.Empty(Directory.GetDirectories(root, ".promote-backup-*"));
            Assert.True(File.Exists(Path.Combine(staging, "manifest.json.zst"))); // nothing moved in
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Every file (with its text) and every directory (as "dir/") under <paramref name="dir"/>.</summary>
    private static SortedDictionary<string, string> SwapSnapshot(string dir)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            entries[Path.GetRelativePath(dir, file)] = File.ReadAllText(file);
        foreach (var sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            entries[Path.GetRelativePath(dir, sub) + "/"] = "";
        return entries;
    }

    /// <summary>A promoted version keeps the source build's BuiltAt (in version.json and in the channel history).</summary>
    [Fact]
    public async Task Promote_PreservesBuiltAt()
    {
        var workspace = await InitAsync();
        await BuildOkAsync("1.0.0-beta.2", channel: "beta");
        var built = (await workspace.LoadVersionMetadataAsync("beta", "1.0.0-beta.2", Ct))!.Build.BuiltAt;

        var result = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.0.0-beta.2", "beta", "prod", As: "1.0.0"), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(built, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Build.BuiltAt);
        Assert.Equal(built, (await workspace.LoadChannelStateAsync("prod", Ct))!.History.Single(h => h.Version == "1.0.0").BuiltAt);
    }

    [Fact]
    public async Task Promote_UnknownSource_Exit2()
    {
        await InitAsync();

        var result = await _service.PromoteAsync(new PromoteRequest(Workspace, "9.9.9", "beta", "prod"), Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("promote.versionNotFound", result.Error!.Code);
    }

    // NativeAOT: every result type must be registered.

    [Fact]
    public async Task Json_ReleaseAndKeyResults_Serialize()
    {
        await InitAsync();
        var build = await _service.BuildAsync(Build("1.0.0"), null, Ct);
        var publish = await PublishAsync(Publish("1.0.0"));
        var promote = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.0.0", "prod", "beta", As: "1.0.0-beta.1"), Ct);
        var keys = new KeyService();
        var keygen = keys.Keygen(new KeygenRequest(Path.Combine(_root, "k.key"), Plaintext: true));
        var sign = await keys.SignAsync(new SignRequest(Workspace, [keygen.Data!.PrivatePath]), Ct);

        var stdout = new StringWriter();
        var writer = new ResultWriter(stdout, new StringWriter(), json: true);
        writer.Write("build", build, (_, _) => { });
        writer.Write("publish", publish, (_, _) => { });
        writer.Write("promote", promote, (_, _) => { });
        writer.Write("keygen", keygen, (_, _) => { });
        writer.Write("sign", sign, (_, _) => { });

        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);
        using var buildDoc = JsonDocument.Parse(lines[0]);
        Assert.Equal("exact", buildDoc.RootElement.GetProperty("data").GetProperty("managedMode").GetString());
        Assert.Equal("signing.unsigned", buildDoc.RootElement.GetProperty("warnings")[0].GetProperty("code").GetString());
        using var publishDoc = JsonDocument.Parse(lines[1]);
        Assert.Equal("prod/versions/1.0.0", publishDoc.RootElement.GetProperty("data").GetProperty("remotePath").GetString());
        using var promoteDoc = JsonDocument.Parse(lines[2]);
        Assert.Equal("1.0.0-beta.1", promoteDoc.RootElement.GetProperty("data").GetProperty("newVersion").GetString());
        using var keygenDoc = JsonDocument.Parse(lines[3]);
        Assert.Equal(keygen.Data.KeyId, keygenDoc.RootElement.GetProperty("data").GetProperty("keyId").GetString());
        using var signDoc = JsonDocument.Parse(lines[4]);
        Assert.True(signDoc.RootElement.GetProperty("data").GetProperty("signed").GetArrayLength() >= 2);
    }

    /// <summary>Records events synchronously (and optionally reacts to them) on the reporting thread.</summary>
    private sealed class ListProgress(List<OwnerEvent> events, Action<OwnerEvent>? onEvent = null) : IProgress<OwnerEvent>
    {
        public void Report(OwnerEvent value)
        {
            lock (events) events.Add(value);
            onEvent?.Invoke(value);
        }
    }

    /// <summary>A credential store that has fixed keys, or (with an error) none.</summary>
    private sealed class FakeCredentials(string? error) : ICredentialStore
    {
        public CredentialLoad Load() => error is null
            ? CredentialLoad.Found(new S3Credentials { AccessKey = "AKIA", SecretKey = "secret" })
            : CredentialLoad.Failed(error);

        public IReadOnlyList<string> Save(S3Credentials credentials) => [];

        public bool Delete() => false;

        public string Description => "fake";
    }
}
