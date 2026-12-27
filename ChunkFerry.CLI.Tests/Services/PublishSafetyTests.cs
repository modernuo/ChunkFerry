using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>What publish, rollback and promote guarantee when something is damaged, interrupted or left over.</summary>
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
    public async Task Rollback_InterruptedBeforeChannelJson_ClientsStillAcceptTheOldOne()
    {
        await InitSignedAsync("a.key");
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("1.0.1");
        _remote.FailOn = path => path == Pointer ? new IOException("cut off") : null;

        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.0", PublishTarget.ChannelProfile), Ct);

        Assert.Equal("rollback.channelJsonFailed", rollback.Error?.Code);
        AssertClientAccepts("keys/a.key");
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
    public async Task Rollback_WarnsAboutFilesOnlyTheNewerVersionHas_AndTheyStay()
    {
        await InitAsync();
        var target = new PublishTarget(Directory: Cdn);
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0", target);
        await BuildAsync("1.0.1", "prod", WithPlugins(5));
        await PublishAsync("1.0.1", target);
        await PatchAsync(Install);

        var request = new RollbackRequest(Workspace, "prod", "1.0.0", target);
        var preview = await _service.RollbackAsync(request with { DryRun = true }, Ct);
        var rollback = await _service.RollbackAsync(request, Ct);

        foreach (var result in new[] { preview, rollback })
        {
            var warning = Assert.Single(result.Warnings, w => w.Code == "rollback.filesLeft");
            Assert.Contains("5 files", warning.Message);
            Assert.Contains("plugins/0.dll, plugins/1.dll, plugins/2.dll and 2 more", warning.Message);
        }
        await PatchAsync(Install);
        Assert.True(Installed("plugins/0.dll"));

        // Now the install no longer knows the file: a later version that lists it as deleted keeps it too.
        await BuildAsync("1.0.2", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.2", target);
        await PatchAsync(Install);
        Assert.True(Installed("plugins/0.dll"));
    }

    [Fact]
    public async Task OldContentAsANewVersion_RemovesTheFilesTheNewerVersionAdded()
    {
        await InitAsync();
        var target = new PublishTarget(Directory: Cdn);
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)));
        await PublishAsync("1.0.0", target);
        await BuildAsync("1.0.1", "prod", WithPlugins(2));
        await PublishAsync("1.0.1", target);
        await PatchAsync(Install);

        // As documented: get the old files from the CDN, and build them as a new version.
        var old = Path.Combine(_root, "old");
        await PatchAsync(old, "1.0.0");
        await BuildFromAsync("1.0.2", "prod", old);
        await PublishAsync("1.0.2", target);
        await PatchAsync(Install);

        Assert.False(Directory.Exists(Path.Combine(Install, "plugins")));
        Assert.Equal(Data(1), File.ReadAllBytes(Path.Combine(Install, "a.bin")));
        Assert.DoesNotContain(ReleaseMetadata.DecodeManifest(File.ReadAllBytes(Path.Combine(Cdn, "prod/versions/1.0.2/manifest.json.zst"))).Files,
            f => f.Path.StartsWith(".chunkferry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Promote_WarnsAboutFilesOnlyTheLiveVersionHas()
    {
        await InitAsync();
        await BuildAsync("1.0.0", "prod", WithPlugins(1));
        await PublishAsync("1.0.0");
        await BuildAsync("2.0.0-beta.1", "beta", ("a.bin", Data(2)));

        var promote = await _service.PromoteAsync(new PromoteRequest(Workspace, "2.0.0-beta.1", "beta", "prod", As: "2.0.0"), Ct);

        Assert.True(promote.Ok, promote.Error?.Message);
        var warning = Assert.Single(promote.Warnings, w => w.Code == "promote.filesLeft");
        Assert.Contains("1 file", warning.Message);
        Assert.Contains("plugins/0.dll", warning.Message);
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

    [Fact]
    public async Task RollbackAndPromote_WithNothingLeftBehind_DoNotWarn()
    {
        await InitAsync();
        await BuildAsync("1.0.0", "prod", ("a.bin", Data(1)), ("b.bin", Data(3)));
        await PublishAsync("1.0.0");
        await BuildAsync("1.0.1", "prod", ("a.bin", Data(2)));
        await PublishAsync("1.0.1");
        await BuildAsync("2.0.0-beta.1", "beta", ("a.bin", Data(4)));

        var promote = await _service.PromoteAsync(new PromoteRequest(Workspace, "2.0.0-beta.1", "beta", "prod", As: "2.0.0"), Ct);
        var rollback = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", "1.0.0", PublishTarget.ChannelProfile), Ct);

        Assert.True(promote.Ok && rollback.Ok);
        Assert.DoesNotContain(promote.Warnings.Concat(rollback.Warnings), w => w.Code.EndsWith("filesLeft", StringComparison.Ordinal));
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
