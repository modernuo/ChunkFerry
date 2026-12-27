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

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
