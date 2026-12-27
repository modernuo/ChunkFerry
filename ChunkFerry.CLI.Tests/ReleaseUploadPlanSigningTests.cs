using System.Text.Json;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using Spectre.Console;

namespace ChunkFerry.CLI.Tests;

/// <summary>Signed publish: plan order and skip rules for <c>.sig</c> objects, and the end-to-end publish order.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class ReleaseUploadPlanSigningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_plansign_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly IAnsiConsole _savedConsole = AnsiConsole.Console;
    private readonly StringWriter _output = new();

    public ReleaseUploadPlanSigningTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
        // The collection runs alone, so the publish command's console output can be captured instead of printed.
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(_output),
        });
    }

    public void Dispose()
    {
        AnsiConsole.Console = _savedConsole;
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string MakeVersionDir()
    {
        var dir = Path.Combine(_root, "v");
        Directory.CreateDirectory(Path.Combine(dir, "bundles"));
        for (var i = 1; i >= 0; i--)
            File.WriteAllBytes(Path.Combine(dir, "bundles", $"{i:D4}.cfb"), [1, 2, 3, (byte)i]);
        File.WriteAllBytes(Path.Combine(dir, "chunks.bin.zst"), [9, 9]);
        File.WriteAllText(Path.Combine(dir, "manifest.json.zst"), "{}");
        File.WriteAllText(Path.Combine(dir, "manifest.json.zst.sig"), "[]");
        File.WriteAllText(Path.Combine(dir, "version.json"), "{}");
        return dir;
    }

    private async Task<(WorkspaceManager Workspace, string KeyId)> SignedWorkspaceAsync(string? keyPath = "signing.key")
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var keyId = "";
        if (keyPath is not null)
        {
            using var key = SigningKey.Generate();
            keyId = key.KeyId;
            SigningKeyStore.Save(Path.Combine(workspace.WorkspacePath, keyPath), key, plaintext: true);
        }
        var config = await workspace.LoadConfigAsync();
        config.Signing = new SigningConfig { KeyPath = keyPath ?? "missing.key" };
        await workspace.SaveConfigAsync(config);
        return (workspace, keyId);
    }

    private async Task BuildAsync(WorkspaceManager workspace, string version = "1.0.0")
    {
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"),
            ("a.bin", ReleaseTestHelper.Random(120_000, 1)), ("b.txt", "hello"u8.ToArray()));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", version, input);
    }

    [Fact]
    public void Create_OrdersBundlesChunkTableManifestSig()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "prod/versions/1.0", includeSignature: true);

        Assert.Equal(
            ["prod/versions/1.0/bundles/0000.cfb", "prod/versions/1.0/bundles/0001.cfb", "prod/versions/1.0/chunks.bin.zst",
             "prod/versions/1.0/manifest.json.zst", "prod/versions/1.0/manifest.json.zst.sig"],
            plan.Select(i => i.RemotePath));
        var sig = plan[^1];
        Assert.Equal("application/json", sig.ContentType);
        Assert.Equal("no-cache", sig.CacheControl);
        Assert.False(sig.SkipIfSameSize);
        Assert.DoesNotContain(plan, i => i.RemotePath.Contains("version.json"));
    }

    [Fact]
    public void Create_WithoutSignature_NeverListsALeftoverSig()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        Assert.DoesNotContain(plan, i => i.RemotePath.EndsWith(".sig", StringComparison.Ordinal));

        var dir = MakeVersionDir();
        File.Delete(Path.Combine(dir, "manifest.json.zst.sig"));
        Assert.Throws<InvalidReleaseException>(() => ReleaseUploadPlan.Create(dir, "p", includeSignature: true));
    }

    [Fact]
    public async Task Create_NeverSkipsSigOrManifest_EvenWhenRemoteSizeEqual()
    {
        var dir = MakeVersionDir();
        var plan = ReleaseUploadPlan.Create(dir, "p", includeSignature: true);
        var target = new RecordingTarget();
        // Every remote object already exists with the local size (a same-size envelope for another manifest included).
        foreach (var item in plan)
            target.Remote[item.RemotePath] = new byte[new FileInfo(item.LocalPath).Length];

        var results = await ReleaseUploadPlan.ExecuteAsync(plan, target, force: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(["p/manifest.json.zst", "p/manifest.json.zst.sig"], target.Log.Select(e => e.Path));
        Assert.All(results.Where(r => r.Item.RemotePath.Contains("/bundles/") || r.Item.RemotePath.EndsWith("chunks.bin.zst")),
            r => Assert.True(r.Skipped));
    }

    [Fact]
    public async Task PrepareResume_DifferentRemoteSig_IsNotAConflict()
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var dir = workspace.GetVersionPath("prod", "1.0.0");
        using var keys = WorkspaceSigning.ResolveKeys(workspace.Config!, workspace.WorkspacePath);
        var plan = await ReleaseUploadPlan.SignAndValidateAsync(dir, "prod/versions/1.0.0", keys, TestContext.Current.CancellationToken);

        var target = new RecordingTarget();
        target.Remote["prod/versions/1.0.0/manifest.json.zst"] = File.ReadAllBytes(Path.Combine(dir, "manifest.json.zst"));
        target.Remote["prod/versions/1.0.0/manifest.json.zst.sig"] = "[{\"other\":1}]"u8.ToArray();

        var resumed = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, force: false, TestContext.Current.CancellationToken);
        await ReleaseUploadPlan.ExecuteAsync(resumed, target, force: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(File.ReadAllBytes(Path.Combine(dir, "manifest.json.zst.sig")), target.Remote["prod/versions/1.0.0/manifest.json.zst.sig"]);
    }

    [Fact]
    public async Task CreateValidated_RejectsSigFromUntrustedKey_AndMissingSig()
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var dir = workspace.GetVersionPath("prod", "1.0.0");
        using var stranger = SigningKey.Generate();

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ReleaseUploadPlan.CreateValidatedAsync(dir, "prod/versions/1.0.0", [stranger.PublicKey], TestContext.Current.CancellationToken));
        Assert.Contains("does not verify", ex.Message);

        File.Delete(Path.Combine(dir, "manifest.json.zst.sig"));
        await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ReleaseUploadPlan.CreateValidatedAsync(dir, "prod/versions/1.0.0", [stranger.PublicKey], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Publish_UploadsSigBeforeManifestAndChannelJson_AndSignedBytesEqualUploadedBytes()
    {
        var (workspace, keyId) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var dir = workspace.GetVersionPath("prod", "1.0.0");
        // A stale envelope left in the directory is replaced by publish's own signature, never uploaded as-is.
        File.WriteAllText(Path.Combine(dir, "manifest.json.zst.sig"), "[]");
        var target = new RecordingTarget();

        var result = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target);

        Assert.True(result.Ok, result.Error?.Message);
        var paths = target.Log.Select(e => e.Path).ToList();
        var manifest = paths.IndexOf("prod/versions/1.0.0/manifest.json.zst");
        var manifestSig = paths.IndexOf("prod/versions/1.0.0/manifest.json.zst.sig");
        var channelSig = paths.IndexOf("prod/channel.json.sig");
        var channel = paths.IndexOf("prod/channel.json");
        Assert.True(manifest >= 0 && manifestSig >= 0 && channelSig >= 0 && channel >= 0, string.Join(", ", paths));
        Assert.True(paths.FindIndex(p => p.Contains("/bundles/")) < paths.IndexOf("prod/versions/1.0.0/chunks.bin.zst"));
        Assert.True(paths.IndexOf("prod/versions/1.0.0/chunks.bin.zst") < manifest);
        Assert.True(manifest < manifestSig);
        Assert.True(manifestSig < channelSig);
        Assert.True(channelSig < channel);
        Assert.Equal(paths.Count - 1, channel);
        Assert.Equal([keyId], result.Data!.KeyIds);

        // Both signatures verify over exactly the uploaded bytes, against the workspace key.
        var trusted = WorkspaceSigning.ResolveKeys(workspace.Config!, workspace.WorkspacePath);
        using (trusted)
        {
            Assert.Equal([keyId], trusted.KeyIds);
            SignatureEnvelopeVerifier.Verify(target.Last("prod/channel.json"), target.Last("prod/channel.json.sig"), trusted.TrustedKeys);
            SignatureEnvelopeVerifier.Verify(target.Last("prod/versions/1.0.0/manifest.json.zst"),
                target.Last("prod/versions/1.0.0/manifest.json.zst.sig"), trusted.TrustedKeys);
        }

        // .sig objects revalidate; versioned release files stay immutable.
        Assert.All(target.Log.Where(e => e.Path.EndsWith(".sig")), e => Assert.Equal("no-cache", e.CacheControl));
        Assert.Equal("no-cache", target.Log.Single(e => e.Path == "prod/channel.json").CacheControl);
        Assert.StartsWith("public, max-age=31536000", target.Log.Single(e => e.Path == "prod/versions/1.0.0/manifest.json.zst").CacheControl);

        var channelJson = JsonSerializer.Deserialize(target.Last("prod/channel.json"), WorkspaceJsonContext.Default.ChannelJson)!;
        Assert.Equal("1.0.0", channelJson.Current.Version);
        Assert.Equal(1, channelJson.Sequence);
        Assert.Equal(ChannelPublisher.ManifestSha256(target.Last("prod/versions/1.0.0/manifest.json.zst")), channelJson.Current.ManifestSha256);
    }

    [Fact]
    public async Task Publish_ChannelSequence_IsAboveTheRemoteFile_AndTheWorkspaceRecord()
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var target = new RecordingTarget();
        target.Remote["prod/channel.json"] = """{"channelId":"prod","sequence":41}"""u8.ToArray();

        Assert.True((await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target)).Ok);
        Assert.Equal(42, Sequence(target.Last("prod/channel.json")));

        // The remote file is gone (a new bucket): the workspace's record still keeps the sequence increasing.
        target.Remote.Remove("prod/channel.json");
        Assert.True((await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target)).Ok);
        Assert.Equal(43, Sequence(target.Last("prod/channel.json")));

        static long Sequence(byte[] json) => JsonSerializer.Deserialize(json, WorkspaceJsonContext.Default.ChannelJson)!.Sequence;
    }

    [Fact]
    public async Task Publish_AfterSomeoneRaisedTheRemoteSequence_FailsOnce_AndWorksAgainWithoutThatFile()
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var target = new RecordingTarget();
        Assert.True((await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target)).Ok);
        target.Remote["prod/channel.json"] = System.Text.Encoding.UTF8.GetBytes($$"""{"channelId":"prod","sequence":{{1L << 48}}}""");

        var refused = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target);
        Assert.Equal("publish.channelJsonFailed", refused.Error?.Code);

        target.Remote.Remove("prod/channel.json");
        for (var sequence = 2; sequence <= 4; sequence++)
        {
            Assert.True((await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target)).Ok);
            Assert.Equal(sequence, JsonSerializer.Deserialize(target.Last("prod/channel.json"), WorkspaceJsonContext.Default.ChannelJson)!.Sequence);
        }
    }

    [Theory]
    [InlineData("""{"sequence":"5"}""")]
    [InlineData("""{"sequence":null}""")]
    [InlineData("""{"sequence":1.5}""")]
    [InlineData("""[5]""")]
    [InlineData("""{""")]
    public async Task Publish_OverAChannelJsonWithoutAUsableSequence_Works(string remote)
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var target = new RecordingTarget();
        target.Remote["prod/channel.json"] = System.Text.Encoding.UTF8.GetBytes(remote);

        var result = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target);

        Assert.True(result.Ok, result.Error?.Message);
    }

    [Fact]
    public async Task Publish_SkipChannelJson_AlsoSkipsChannelSig()
    {
        var (workspace, _) = await SignedWorkspaceAsync();
        await BuildAsync(workspace);
        var target = new RecordingTarget();

        var result = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target, skipChannelJson: true);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(target.Log, e => e.Path == "prod/versions/1.0.0/manifest.json.zst.sig");
        Assert.DoesNotContain(target.Log, e => e.Path.Contains("channel.json"));
    }

    [Fact]
    public async Task Publish_ConfiguredKeyMissing_FailsWithoutUploading()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        await BuildAsync(workspace);   // unsigned build
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Signing = new SigningConfig { KeyPath = "missing.key" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var target = new RecordingTarget();

        var result = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Contains("missing.key", result.Error!.Message);
        Assert.Empty(target.Log);
        Assert.False(File.Exists(workspace.GetManifestPath("prod", "1.0.0") + ".sig"));
    }

    [Fact]
    public async Task Publish_Unsigned_UploadsNoSigFiles_EvenWithALocalLeftover()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        await BuildAsync(workspace);
        File.WriteAllText(workspace.GetManifestPath("prod", "1.0.0") + ".sig", "[]");
        var target = new RecordingTarget();

        var result = await ReleaseTestHelper.PublishAsync(workspace, "prod", "1.0.0", target);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings, w => w.Message.StartsWith("Unsigned release", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Message.StartsWith("Ignoring the local manifest.json.zst.sig", StringComparison.Ordinal));
        Assert.DoesNotContain(target.Log, e => e.Path.EndsWith(".sig"));
        Assert.Equal("prod/channel.json", target.Log[^1].Path);
    }

    [Fact]
    public void BuildChannelJsonBytes_IsDeterministicForFixedInputs()
    {
        var metadata = new VersionMetadata
        {
            Version = "1.0.0",
            Channel = "prod",
            Build = new BuildInfo(),
            Input = new InputInfo { Path = "x", FileCount = 2, TotalSize = 10 },
            Output = new OutputInfo(),
            Chunking = new ChunkingInfo { Algorithm = "fastcdc-v1" },
        };
        var now = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);

        var sha = new string('a', 64);
        var a = ChannelPublisher.BuildChannelJsonBytes("prod", "1.0.0", sha, 3, metadata.Input.TotalSize, metadata.Input.FileCount, now);
        var b = ChannelPublisher.BuildChannelJsonBytes("prod", "1.0.0", sha, 3, metadata.Input.TotalSize, metadata.Input.FileCount, now);

        Assert.Equal(a, b);
        var parsed = JsonSerializer.Deserialize(a, WorkspaceJsonContext.Default.ChannelJson)!;
        Assert.Equal("versions/1.0.0/manifest.json.zst", parsed.Current.ManifestUrl);
        Assert.Equal(3, parsed.Sequence);
        Assert.Equal(sha, parsed.Current.ManifestSha256);
        Assert.Single(parsed.Available);
    }
}
