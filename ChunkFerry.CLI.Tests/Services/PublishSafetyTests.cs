using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>What publish and promote guarantee when something is damaged, interrupted or left over.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class PublishSafetyTests : IDisposable
{
    private const string Pointer = "prod/channel.json", PointerSignature = "prod/channel.json.sig";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_safety_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly RecordingTarget _remote = new();
    private readonly ReleaseService _service;

    public PublishSafetyTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
        _service = new ReleaseService(new NoCredentials(), null, _ => _remote);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Workspace => Path.Combine(_root, "ws");
    private string Cdn => Path.Combine(_root, "cdn");
    private string Install => Path.Combine(_root, "install");

    private Task<WorkspaceManager> InitAsync() => ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod", "beta");

    private static byte[] Data(int seed, int size = 100_000) => ReleaseTestHelper.Random(size, seed);

    private async Task BuildAsync(string version, string channel, params (string Path, byte[] Data)[] files) =>
        await BuildFromAsync(version, channel, ReleaseTestHelper.WriteTree(Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N")), files));

    private async Task BuildFromAsync(string version, string channel, string source)
    {
        var build = await _service.BuildAsync(new BuildRequest(Workspace, source, version, channel, CompressionLevel: 3), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
    }

    private Task<ServiceResult<PublishResult>> TryPublishAsync(string version, PublishTarget? target = null, bool force = false,
        IProgress<OwnerEvent>? progress = null, CancellationToken? ct = null) =>
        _service.PublishAsync(new PublishRequest(Workspace, "prod", version, target ?? PublishTarget.ChannelProfile, Force: force), progress, ct ?? Ct);

    private async Task PublishAsync(string version, PublishTarget? target = null)
    {
        var publish = await TryPublishAsync(version, target);
        Assert.True(publish.Ok, publish.Error?.Message);
    }

    #region damaged bundles

    /// <summary>Changes one byte in the middle of a file and keeps its length.</summary>
    private static void Damage(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 2] ^= 0x40;
        File.WriteAllBytes(path, bytes);
    }

    private static string Bundle(WorkspaceManager manager, string version) =>
        Path.Combine(manager.GetVersionPath("prod", version), "bundles", "0000.cfb");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_DamagedBundleOfTheSameSize_IsRefused_BeforeAnyUpload(bool force)
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        Damage(Bundle(manager, "1.0.0"));

        var publish = await TryPublishAsync("1.0.0", force: force);

        Assert.Equal((ExitCodes.VerificationFailed, "release.invalid"), (publish.ExitCode, publish.Error?.Code));
        Assert.Contains("bundles/0000.cfb", publish.Error!.Message);
        Assert.Contains("--force", publish.Error.Hint);
        Assert.Empty(_remote.Log);
    }

    [Fact]
    public async Task Publish_DamagedBundleOfAPublishedVersion_SaysToUseANewVersion()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        Damage(Bundle(manager, "1.0.0"));

        var publish = await TryPublishAsync("1.0.0", force: true);

        Assert.Equal("release.invalid", publish.Error?.Code);
        Assert.Contains("new version", publish.Error!.Hint);
    }

    [Fact]
    public async Task Publish_DoesNotReadBundlesTheRemoteAlreadyHas()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        // Nobody else can open it: reading it would fail.
        using var held = new FileStream(Bundle(manager, "1.0.0"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await PublishAsync("1.0.0");
    }

    [Fact]
    public async Task Publish_Force_RepairsADamagedBundleOnTheRemote()
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        var good = File.ReadAllBytes(Bundle(manager, "1.0.0"));
        const string path = "prod/versions/1.0.0/bundles/0000.cfb";
        _remote.Remote[path] = new byte[good.Length];

        await PublishAsync("1.0.0");
        Assert.NotEqual(good, _remote.Remote[path]);

        Assert.True((await TryPublishAsync("1.0.0", force: true)).Ok);
        Assert.Equal(good, _remote.Remote[path]);
    }

    [Fact]
    public async Task Publish_ReportsTheCheck_AndCanBeCancelledDuringIt()
    {
        await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progress = new SyncProgress<OwnerEvent>(e => { if (e is OwnerProgress { Phase: "check" }) cancel.Cancel(); });

        var publish = await TryPublishAsync("1.0.0", progress: progress, ct: cancel.Token);

        Assert.Equal(ExitCodes.Cancelled, publish.ExitCode);
        Assert.Empty(_remote.Log);
    }

    #endregion

    #region interrupted channel.json

    private string NewKey(string name)
    {
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(Workspace, "keys", name), Plaintext: true));
        Assert.True(keygen.Ok, keygen.Error?.Message);
        return "keys/" + name;
    }

    private async Task<WorkspaceManager> InitSignedAsync(params string[] keys)
    {
        var manager = await InitAsync();
        await SignWithAsync(manager, [.. keys.Select(NewKey)]);
        return manager;
    }

    private static async Task SignWithAsync(WorkspaceManager manager, params string[] keyPaths)
    {
        var config = await manager.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = keyPaths[0], AdditionalKeyPaths = [.. keyPaths.Skip(1)] };
        await manager.SaveConfigAsync(config, Ct);
    }

    private TrustedKey PublicKey(string keyPath) => TrustedKey.FromPem(File.ReadAllText(Path.Combine(Workspace, keyPath + ".pub.pem")));

    /// <summary>What a client that trusts <paramref name="keyPath"/> does with the remote as it stands.</summary>
    private void AssertClientAccepts(string keyPath) =>
        SignatureEnvelopeVerifier.Verify(_remote.Remote[Pointer], _remote.Remote[PointerSignature], [PublicKey(keyPath)]);

    private int SignatureCount => SignatureEnvelope.Parse(_remote.Remote[PointerSignature]).Count;

    /// <summary>1.0.0 is live; the publish of 1.0.1 stops between channel.json.sig and channel.json.</summary>
    private async Task InterruptAsync()
    {
        _remote.FailOn = path => path == Pointer ? new IOException("cut off") : null;
        var publish = await TryPublishAsync("1.0.1");
        Assert.Equal("publish.channelJsonFailed", publish.Error?.Code);
        Assert.Equal(PointerSignature, _remote.Log[^1].Path);
        _remote.FailOn = null;
    }

    [Fact]
    public async Task Publish_InterruptedBeforeChannelJson_ClientsStillAcceptTheOldOne()
    {
        await InitSignedAsync("a.key");
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));

        await InterruptAsync();
        AssertClientAccepts("keys/a.key");
        await InterruptAsync(); // and again: the entries of the failed attempt are not kept
        AssertClientAccepts("keys/a.key");
        Assert.Equal(2, SignatureCount);

        await PublishAsync("1.0.1");
        AssertClientAccepts("keys/a.key");
        await PublishAsync("1.0.1");
        AssertClientAccepts("keys/a.key");
        Assert.Equal(2, SignatureCount);
    }

    [Fact]
    public async Task Publish_Interrupted_DuringKeyRotation_EveryClientStillAcceptsTheOldOne()
    {
        var manager = await InitSignedAsync("a.key", "b.key");
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await InterruptAsync();
        AssertClientAccepts("keys/a.key");
        AssertClientAccepts("keys/b.key");

        // The old key is retired: what b signed is kept, and a's signature cannot be checked any more.
        await SignWithAsync(manager, "keys/b.key");
        await InterruptAsync();
        AssertClientAccepts("keys/b.key");
        await PublishAsync("1.0.1");
        AssertClientAccepts("keys/b.key");
    }

    [Fact]
    public async Task Publish_KeepsOnlySignaturesThatVerify_AndAtMostEight()
    {
        var names = Enumerable.Range(0, 5).Select(i => $"k{i}.key").ToArray();
        await InitSignedAsync(names);
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await InterruptAsync();
        Assert.Equal(SignatureEnvelope.MaxEntries, SignatureCount);

        await PublishAsync("1.0.1");
        Assert.All(names, name => AssertClientAccepts("keys/" + name));

        // Someone changed channel.json: none of the signatures covers it, so none is kept.
        _remote.Remote[Pointer] = [.. _remote.Remote[Pointer], (byte)' '];
        await PublishAsync("1.0.1");
        Assert.Equal(5, SignatureCount);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)] // over the size limit
    public async Task Publish_OverADamagedSignatureFile_ReplacesIt(string? content)
    {
        await InitSignedAsync("a.key");
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0", new PublishTarget(Directory: Cdn));
        File.WriteAllText(Path.Combine(Cdn, PointerSignature), content ?? new string(' ', SignatureEnvelope.MaxBytes + 1));

        await PublishAsync("1.0.0", new PublishTarget(Directory: Cdn));

        Assert.Single(SignatureEnvelope.Parse(File.ReadAllBytes(Path.Combine(Cdn, PointerSignature))));
    }

    #endregion

    #region files left behind

    private async Task<PatchOutcome> PatchAsync(string install, string? version = null)
    {
        var patch = await new PlayerToolsService().PatchAsync(
            new PlayerRequest(Path.Combine(Cdn, "prod"), install, version, [], AllowUnsigned: true), null, Ct);
        Assert.True(patch.Ok, patch.Error?.Message);
        return patch.Data!;
    }

    private bool Installed(string path) => File.Exists(Path.Combine(Install, path));

    private static (string, byte[])[] WithPlugins(int count) =>
        [("a.bin", Data(1)), .. Enumerable.Range(0, count).Select(i => ($"plugins/{i}.dll", Data(50 + i, 5_000)))];

    [Fact]
    public async Task Promote_DeletesTheFilesOnlyTheTargetChannelHas()
    {
        var manager = await InitAsync();
        var target = new PublishTarget(Directory: Cdn);
        await BuildAsync("1.0.0", "prod", WithPlugins(1));
        await PublishAsync("1.0.0", target);
        await PatchAsync(Install);
        await BuildAsync("1.1.0-beta.1", "beta", ("a.bin", Data(2)));

        // The same version name: the manifest changes anyway, so beta's signature must not stay.
        File.WriteAllText(manager.GetManifestPath("beta", "1.1.0-beta.1") + ".sig", "[]");
        var promote = await _service.PromoteAsync(new PromoteRequest(Workspace, "1.1.0-beta.1", "beta", "prod"), Ct);
        Assert.True(promote.Ok, promote.Error?.Message);
        Assert.Empty(promote.Warnings);
        Assert.False(File.Exists(manager.GetManifestPath("prod", "1.1.0-beta.1") + ".sig"));
        await PublishAsync("1.1.0-beta.1", target);
        await PatchAsync(Install);

        Assert.False(Installed("plugins/0.dll"));
        Assert.Equal(Data(2), File.ReadAllBytes(Path.Combine(Install, "a.bin")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Promote_PreviouslyLiveName_PreservesPublicationAndAllowsRepublishUnderANewName(bool cleanup, bool force)
    {
        var manager = await InitSignedAsync("a.key");
        await BuildAsync("1.0.0-beta.1", "beta", ("a.bin", Data(1)));
        var promote = new PromoteRequest(Workspace, "1.0.0-beta.1", "beta", "prod", As: "1.0.0");
        Assert.True((await _service.PromoteAsync(promote, Ct)).Ok);
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("1.0.1");
        var before = (await manager.LoadChannelStateAsync("prod", Ct))!;
        var publication = before.Published("1.0.0")!;
        Assert.NotNull(publication.ManifestSha256);
        var pointer = _remote.Remote[Pointer];
        var metadataPath = manager.GetVersionMetadataPath("prod", "1.0.0");
        var original = File.ReadAllBytes(metadataPath);
        if (cleanup)
        {
            var result = await new WorkspaceService().CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, "prod", Keep: 1), Ct);
            Assert.Equal("1.0.0", Assert.Single(result.Data!.Deleted).Version);
        }

        var refused = await _service.PromoteAsync(promote with { Force = force }, Ct);

        Assert.Equal((ExitCodes.Failure, "promote.wasLive"), (refused.ExitCode, refused.Error?.Code));
        Assert.Contains("--as", refused.Error!.Hint);
        Assert.Equal(!cleanup, manager.VersionExists("prod", "1.0.0"));
        if (!cleanup) Assert.Equal(original, File.ReadAllBytes(metadataPath));
        Assert.Equal("publish.wasLive", (await TryPublishAsync("1.0.0", force: true)).Error?.Code);
        var after = (await manager.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal(before.ChannelJsonSequence, after.ChannelJsonSequence);
        Assert.Equal(publication.PublishedAt, after.Published("1.0.0")?.PublishedAt);
        Assert.Equal(publication.ManifestSha256, after.Published("1.0.0")?.ManifestSha256);
        Assert.Equal(pointer, _remote.Remote[Pointer]);

        var fresh = await _service.RepublishAsync(new RepublishRequest(Workspace, "prod", "1.0.0", "1.0.2", PublishTarget.ChannelProfile), null, Ct);
        Assert.True(fresh.Ok, fresh.Error?.Message);
        Assert.Equal("1.0.2", (await manager.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
        AssertClientAccepts("keys/a.key");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // rebuilt since: still a version players already had
    public async Task Publish_AVersionThatWasLiveBefore_Refused_TheLiveOneIsNot(bool rebuilt)
    {
        var manager = await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("1.0.1");
        if (rebuilt)
        {
            var source = ReleaseTestHelper.WriteTree(Path.Combine(_root, "again"), ("a.bin", Data(3)));
            Assert.True((await _service.BuildAsync(new BuildRequest(Workspace, source, "1.0.0", "prod", CompressionLevel: 3, Force: true), null, Ct)).Ok);
        }
        var uploads = _remote.Log.Count;

        var old = await TryPublishAsync("1.0.0", force: true);

        Assert.Equal((ExitCodes.Failure, "publish.wasLive"), (old.ExitCode, old.Error?.Code));
        Assert.Contains("chunkferry republish 1.0.0 -c prod --as", old.Error!.Hint);
        Assert.Equal(uploads, _remote.Log.Count);
        await PublishAsync("1.0.1");
        Assert.Equal("1.0.1", (await manager.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
    }

    [Fact]
    public async Task Build_AfterAPromote_DeletesTheFilesOfTheChannelsVersionBeforeIt()
    {
        await InitAsync();
        var target = new PublishTarget(Directory: Cdn);
        await BuildAsync("1.0.0", "prod", WithPlugins(1));
        await PublishAsync("1.0.0", target);
        await PatchAsync(Install);
        await BuildAsync("2.0.0-beta.1", "beta", ("a.bin", Data(2)));
        Assert.True((await _service.PromoteAsync(new PromoteRequest(Workspace, "2.0.0-beta.1", "beta", "prod", As: "2.0.0"), Ct)).Ok);

        // The same content built in prod, and published instead of the promoted version.
        await BuildAsync("2.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("2.0.1", target);
        await PatchAsync(Install);
        Assert.False(Installed("plugins/0.dll"));
    }

    [Fact]
    public async Task Build_AfterPromotingAnOlderBuild_DeletesThePromotedVersionsFiles()
    {
        await InitAsync();
        var target = new PublishTarget(Directory: Cdn);
        await BuildAsync("2.0.0-beta.1", "beta", ("a.bin", Data(2)), ("beta.dll", Data(3)));
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1))); // built after the version promoted next
        await PublishAsync("1.0.0", target);
        Assert.True((await _service.PromoteAsync(new PromoteRequest(Workspace, "2.0.0-beta.1", "beta", "prod", As: "2.0.0"), Ct)).Ok);
        await PublishAsync("2.0.0", target);
        await PatchAsync(Install);
        Assert.True(Installed("beta.dll"));

        await BuildAsync("2.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("2.0.1", target);
        await PatchAsync(Install);

        Assert.False(Installed("beta.dll"));
    }

    #endregion

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
