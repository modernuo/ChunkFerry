using System.Text.Json;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Net;
using ChunkFerry.Tests.Formats.Uop;
using ChunkFerry.Tests.Formats.UoPack;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>Quickstart: an empty folder to a signed, published channel, composed from the owner services.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class QuickstartServiceTests : IDisposable
{
    private static readonly (string Path, byte[] Data)[] GameFiles =
    [
        ("client.exe", ReleaseTestHelper.Random(200_000, 1)),
        ("data/map0.mul", ReleaseTestHelper.Random(150_000, 2)),
        ("readme.txt", ReleaseTestHelper.Random(1_000, 3)),
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_qs_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly ReleaseService _release = new(new NoCredentials());
    private readonly QuickstartService _service;

    public QuickstartServiceTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
        _service = new QuickstartService(new WorkspaceService(), new KeyService(), _release);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Workspace => Path.Combine(_root, "ws");

    private string Cdn => Path.Combine(_root, "cdn");

    private string Source(string? root = null) => ReleaseTestHelper.WriteTree(root ?? Path.Combine(_root, "src"), GameFiles);

    private QuickstartRequest Request(string? workspace = null, string? source = null, string? cdn = null, string? version = null) =>
        new(workspace ?? Workspace, source ?? Source(), PublishTarget.Parse("dir:" + (cdn ?? Cdn)), version);

    private async Task<QuickstartResult> RunOkAsync(QuickstartRequest request)
    {
        var result = await _service.RunAsync(request, null, Ct);
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        return result.Data!;
    }

    /// <summary>Patches an empty install from the channel URL the quickstart returned, trusting only its public key.</summary>
    private async Task<PatchOutcome> PatchAsync(QuickstartResult qs, string install)
    {
        var player = new PlayerToolsService(new RetryPolicy { Delay = (_, _) => Task.CompletedTask });
        var result = await player.PatchAsync(new PlayerRequest(qs.ChannelUrl, install, null, [qs.KeyPath + KeyService.PublicKeySuffix]), null, Ct);
        Assert.True(result.Ok, result.Error?.Message);
        return result.Data!;
    }

    private static void AssertTreeEqualsGameFiles(string install)
    {
        var files = Directory.GetFiles(install, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(install, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith(".chunkferry/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(GameFiles.Select(f => f.Path).Order(StringComparer.Ordinal), files);
        foreach (var (path, data) in GameFiles)
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(install, path)));
    }

    private string[] ManifestPaths(string version, string? workspace = null)
    {
        var manifestPath = WorkspaceManager.ForPath(workspace ?? Workspace).GetManifestPath("prod", version);
        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(manifestPath));
        return [.. manifest.Files.Select(f => f.Path).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task Quickstart_KeyGivenButMissing_Refused_CreatesNothing()
    {
        var result = await _service.RunAsync(Request() with { KeyPath = "release.key" }, null, Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("quickstart.keyNotFound", result.Error!.Code);
        // Names the place it looked: relative paths start at the workspace folder.
        Assert.Contains(Path.Combine(Workspace, "release.key"), result.Error.Message);
        Assert.False(Directory.Exists(Workspace));
    }

    [Fact]
    public async Task Quickstart_KeyGivenAndThere_IsUsed()
    {
        var key = new KeyService().Keygen(new KeygenRequest(Path.Combine(_root, "keys", "release.key"))).Data!;

        var qs = await RunOkAsync(Request() with { KeyPath = key.PrivatePath });

        Assert.Equal((key.KeyId, true), (qs.KeyId, qs.KeyReused));
    }

    [Fact]
    public async Task Quickstart_EmptyWorkspace_ProducesSignedChannelAndLoadsWithChunkFerryClient()
    {
        var progress = new List<OwnerEvent>();

        var result = await _service.RunAsync(Request(), new SyncProgress(progress.Add), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var qs = result.Data!;
        Assert.Equal(Path.GetFullPath(Workspace), qs.WorkspacePath);
        Assert.Equal(Path.Combine(Path.GetFullPath(Workspace), KeyService.DefaultKeyFile), qs.KeyPath);
        Assert.Equal(("prod", "1.0.0"), (qs.Channel, qs.Version));
        Assert.False(qs.KeyReused);
        Assert.False(qs.BuildReused);
        Assert.Equal(new Uri(Path.Combine(Cdn, "prod")).AbsoluteUri, qs.ChannelUrl);
        Assert.True(File.Exists(Path.Combine(Cdn, "prod", "channel.json.sig")));
        Assert.True(File.Exists(Path.Combine(Cdn, "prod", "versions", "1.0.0", "manifest.json.zst.sig")));
        Assert.Equal(["init", "keygen", "build", "publish"],
            progress.OfType<OwnerNotice>().Where(n => n.Operation == "quickstart").Select(n => n.Message["quickstart: ".Length..]));

        // The owner is told to back the key up, and (DPAPI on Windows) how to sign in CI; the key itself is never in the result.
        Assert.Contains(result.Warnings, w => w.Code == "signing.keyBackup" && w.Path == qs.KeyPath
                                                 && w.Message.Contains("chunkferry key export --out"));
        Assert.Equal(OperatingSystem.IsWindows(), result.Warnings.Any(w => w.Code == "signing.ciKey"));
        Assert.DoesNotContain(result.Warnings, w => w.Code is "signing.unsigned" or "signing.publicKeyMissing");
        // The source is outside the workspace and holds no configured key: nothing is left out.
        Assert.DoesNotContain(result.Warnings, w => w.Code == "build.excludedWorkspacePaths");

        // The launcher snippet carries the trusted key and the channel.
        Assert.Contains($"ParseTrustedKeys([\"{qs.PublicKeyBase64}\"])", qs.LauncherSnippet);
        Assert.Contains("new ChunkFerryClient(storage, options)", qs.LauncherSnippet);

        var install = Path.Combine(_root, "install");
        var patched = await PatchAsync(qs, install);

        Assert.Equal("1.0.0", patched.Version);
        Assert.Equal([qs.KeyId], patched.TrustedKeyIds);
        AssertTreeEqualsGameFiles(install);
    }

    [Fact]
    public async Task Quickstart_Snippet_SetsTheChannel_AndNoPluginsForPlainFiles()
    {
        var qs = await RunOkAsync(Request() with { Channel = "beta", Version = "1.0.0-beta.1" });

        Assert.Contains("ExpectedChannelId = \"beta\",", qs.LauncherSnippet);
        Assert.DoesNotContain("Formats", qs.LauncherSnippet);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Quickstart_Snippet_HasOnlyThePluginsTheReleaseUses(bool uop, bool pack)
    {
        var source = Source();
        if (uop)
            File.WriteAllBytes(Path.Combine(source, "art.uop"),
                SyntheticUop.Build(SyntheticUop.RandomEntries(count: 40, length: 20_000, seed: 1), blockCapacity: 16, seed: 1));
        if (pack) SyntheticPack.Write(source, SyntheticPack.Default(1));

        var first = await RunOkAsync(Request(source: source));
        var reused = await RunOkAsync(Request(source: source));

        Assert.True(reused.BuildReused);
        foreach (var snippet in new[] { first.LauncherSnippet, reused.LauncherSnippet })
        {
            Assert.Equal(uop, snippet.Contains("using ChunkFerry.Formats.Uop;"));
            Assert.Equal(uop, snippet.Contains(".Add(new UopFormat())"));
            Assert.Equal(pack, snippet.Contains("using ChunkFerry.Formats.UoPack;"));
            Assert.Equal(pack, snippet.Contains(".Add(new UoPackFormat())"));
        }
    }

    [Fact]
    public async Task Quickstart_LaterBuildAndPublish_SignWithTheSameKey()
    {
        var qs = await RunOkAsync(Request());
        var v2 = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src2"), ("client.exe", ReleaseTestHelper.Random(200_000, 9)));

        var build = await _release.BuildAsync(new BuildRequest(Workspace, v2, "1.0.1", "prod", CompressionLevel: 3), null, Ct);
        var publish = await _release.PublishAsync(new PublishRequest(Workspace, null, null, PublishTarget.Parse("dir:" + Cdn)), null, Ct);

        Assert.True(build.Ok, build.Error?.Message);
        Assert.Equal([qs.KeyId], build.Data!.KeyIds);
        Assert.True(publish.Ok, publish.Error?.Message);
        Assert.Equal("1.0.1", publish.Data!.Version);
        Assert.Equal([qs.KeyId], publish.Data.KeyIds);
        Assert.DoesNotContain(publish.Warnings, w => w.Code == "signing.unsigned");
    }

    [Fact]
    public async Task Quickstart_SecondRun_ReusesKey_NoOverwrite_Exit0()
    {
        var first = await RunOkAsync(Request());
        var keyBytes = File.ReadAllBytes(first.KeyPath);
        var publicBytes = File.ReadAllBytes(first.KeyPath + KeyService.PublicKeySuffix);
        var config = File.ReadAllBytes(WorkspaceManager.ForPath(Workspace).ConfigPath);

        // A different --source on resume must not replace the default for future builds.
        var again = await _service.RunAsync(Request(source: Source(Path.Combine(_root, "other"))), null, Ct);

        Assert.True(again.Ok, again.Error?.Message);
        Assert.Equal(ExitCodes.Success, again.ExitCode);
        var second = again.Data!;
        Assert.True(second.KeyReused);
        Assert.True(second.BuildReused);
        Assert.Equal(first.KeyId, second.KeyId);
        Assert.Equal(first.PublicKeyBase64, second.PublicKeyBase64);
        Assert.Equal(first.ChannelUrl, second.ChannelUrl);
        Assert.Equal(keyBytes, File.ReadAllBytes(first.KeyPath));
        Assert.Equal(publicBytes, File.ReadAllBytes(first.KeyPath + KeyService.PublicKeySuffix));
        Assert.Equal(config, File.ReadAllBytes(WorkspaceManager.ForPath(Workspace).ConfigPath));
        Assert.Contains(again.Warnings, w => w.Code == "quickstart.keyReused");
        Assert.DoesNotContain(again.Warnings, w => w.Code == "signing.keyBackup");

        var install = Path.Combine(_root, "install");
        await PatchAsync(second, install);
        AssertTreeEqualsGameFiles(install);
    }

    [Fact]
    public async Task Quickstart_FailureInBuild_ReportsStepAndLeavesNoChannelJson()
    {
        // prod versions must be x.y.z: the build step refuses the version after init and keygen succeeded.
        var failed = await _service.RunAsync(Request(version: "first"), null, Ct);

        Assert.False(failed.Ok);
        Assert.Equal(ExitCodes.Usage, failed.ExitCode);
        Assert.Equal("quickstart.stepFailed", failed.Error!.Code);
        Assert.Equal("build.versionPattern", failed.Error.Inner);
        Assert.Contains("step 'build'", failed.Error.Message);
        Assert.Contains("run quickstart again", failed.Error.Hint);
        Assert.False(File.Exists(Path.Combine(Cdn, "prod", "channel.json")));
        Assert.False(Directory.Exists(Cdn));
        var keyPath = Path.Combine(Workspace, KeyService.DefaultKeyFile);
        Assert.True(File.Exists(keyPath));

        // Re-running resumes: the workspace and key from the failed run are reused.
        var resumed = await RunOkAsync(Request());

        Assert.True(resumed.KeyReused);
        Assert.False(resumed.BuildReused);
        Assert.True(File.Exists(Path.Combine(Cdn, "prod", "channel.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quickstart_SourceInsideWorkspace_ExcludesChunkFerryStateAndKey(bool workspaceBelowSource)
    {
        // The game files and the workspace share a folder (or the workspace is a subfolder of the game files). Key-like
        // files the game ships at the workspace root are game files, not the workspace's keys.
        var source = Source(Path.Combine(_root, "game"));
        var workspace = workspaceBelowSource ? Path.Combine(source, "chunkferry") : source;
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "ca.pem"), "game certificate");
        File.WriteAllText(Path.Combine(workspace, "server.key"), "game file");
        var prefix = workspaceBelowSource ? "chunkferry/" : "";
        string[] gameFiles = [.. GameFiles.Select(f => f.Path).Append(prefix + "ca.pem").Append(prefix + "server.key").Order(StringComparer.Ordinal)];
        string[] excluded = [.. new[] { ".chunkferry", "channels", "chunkferry-signing.key", "chunkferry-signing.key.pub.pem",
            WorkspaceManager.WorkspaceConfigFileName }.Select(p => prefix + p).Order(StringComparer.Ordinal)];

        var result = await _service.RunAsync(Request(workspace, source), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(gameFiles, ManifestPaths("1.0.0", workspace));
        var warning = Assert.Single(result.Warnings, w => w.Code == "build.excludedWorkspacePaths");
        Assert.Equal($"Left out of the release as the workspace's own files: {string.Join(", ", excluded)}.", warning.Message);

        // A later plain build of the same folder sees the first version's folder and state; none of it is released.
        var build = await _release.BuildAsync(new BuildRequest(workspace, null, "1.0.1", "prod", CompressionLevel: 3), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
        Assert.Equal(gameFiles, ManifestPaths("1.0.1", workspace));
        Assert.Contains(build.Warnings, w => w.Code == "build.excludedWorkspacePaths");

        var install = Path.Combine(_root, "install");
        await PatchAsync(result.Data!, install);
        Assert.Equal("game certificate", File.ReadAllText(Path.Combine(install, prefix + "ca.pem")));
    }

    [Fact]
    public async Task Build_SourceOutsideWorkspace_ExcludesOnlyConfiguredKeyFiles()
    {
        // The owner keeps the signing key inside the game folder; the game also ships its own ca.pem and server.key.
        var source = Source();
        File.WriteAllText(Path.Combine(source, "ca.pem"), "game certificate");
        File.WriteAllText(Path.Combine(source, "server.key"), "game file");
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(source, "keys", "release.key"), Plaintext: true));
        Assert.True(keygen.Ok, keygen.Error?.Message);
        Assert.True((await new WorkspaceService().InitAsync(
            new InitRequest(Workspace, SigningKeyPath: keygen.Data!.PrivatePath), null, Ct)).Ok);

        var build = await _release.BuildAsync(new BuildRequest(Workspace, source, "1.0.0", "prod", CompressionLevel: 3), null, Ct);

        Assert.True(build.Ok, build.Error?.Message);
        Assert.Equal([.. GameFiles.Select(f => f.Path).Append("ca.pem").Append("server.key").Order(StringComparer.Ordinal)],
            ManifestPaths("1.0.0"));
        var warning = Assert.Single(build.Warnings, w => w.Code == "build.excludedWorkspacePaths");
        Assert.Equal("Left out of the release as the workspace's own files: keys/release.key, keys/release.key.pub.pem.", warning.Message);
    }

    [Fact]
    public async Task Status_OfAManifest_ShowsOnlyWellFormedKeyIds()
    {
        await RunOkAsync(Request());
        var manifest = WorkspaceManager.ForPath(Workspace).GetManifestPath("prod", "1.0.0");
        File.WriteAllText(manifest + ".sig",
            """[{"alg":"ecdsa-p256-sha256","keyId":"x\r\n  Signed: verified","sig":"AAAA"}]""");

        var status = await new WorkspaceService().StatusAsync(new StatusRequest(Workspace, ManifestPath: manifest), Ct);

        Assert.True(status.Ok, status.Error?.Message);
        Assert.Equal(["?"], status.Data!.ManifestInfo!.KeyIds);
    }

    [Theory]
    [InlineData("spare")]
    [InlineData("protected")]
    [InlineData("backup")]
    public async Task Build_AKeyInTheSourceThatTheConfigDoesNotName_Refused(string kind)
    {
        var source = Source();
        // Keys that cannot sign releases are the game's own business.
        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            File.WriteAllText(Path.Combine(source, "server.pem"), rsa.ExportPkcs8PrivateKeyPem());
        Assert.True((await new WorkspaceService().InitAsync(new InitRequest(Workspace), null, Ct)).Ok);
        Task<ServiceResult<BuildResult>> Build(bool allow = false) => _release.BuildAsync(
            new BuildRequest(Workspace, source, "1.0.0", "prod", CompressionLevel: 3, Force: true, AllowPrivateKeys: allow), null, Ct);
        var clean = await Build();
        Assert.True(clean.Ok, clean.Error?.Message);
        var path = Path.Combine(source, "keys", "release-b.key");
        using (var key = ChunkFerry.Common.Signing.SigningKey.Generate())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, kind switch
            {
                "spare" => System.Text.Encoding.ASCII.GetBytes(key.ExportPrivateKeyPem()),
                "protected" => [.. SigningKeyStore.DpapiHeader, 1, 2, 3],
                _ => KeyBackup.Encrypt(key, "correct horse battery"),
            });
        }

        var refused = await Build();

        Assert.Equal("build.privateKeyInSource", refused.Error?.Code);
        Assert.Contains("keys/release-b.key", refused.Error!.Message);
        Assert.DoesNotContain("server.pem", refused.Error.Message);
        // The earlier build's folder is there, but nothing in it can be published.
        Assert.False(File.Exists(WorkspaceManager.ForPath(Workspace).GetManifestPath("prod", "1.0.0")));

        var allowed = await Build(allow: true);
        Assert.True(allowed.Ok, allowed.Error?.Message);
        Assert.Contains("keys/release-b.key", ManifestPaths("1.0.0"));
    }

    [Fact]
    public async Task Quickstart_PathWithSpacesAndUnicode()
    {
        var root = Path.Combine(_root, "Shard Owner é ü 漢字");
        var workspace = Path.Combine(root, "my workspace");
        var source = Source(Path.Combine(root, "game files ñ"));
        var cdn = Path.Combine(root, "cdn out ø");

        var qs = await RunOkAsync(Request(workspace, source, cdn));

        Assert.StartsWith("file:///", qs.ChannelUrl, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(cdn, "prod"), new Uri(qs.ChannelUrl).LocalPath);
        Assert.Contains(Path.Combine(cdn, "prod").Replace("\\", "\\\\"), qs.LauncherSnippet);
        var install = Path.Combine(root, "install ß");
        await PatchAsync(qs, install);
        AssertTreeEqualsGameFiles(install);
    }

    [Fact]
    public async Task Quickstart_UploadsNeverIncludeKeyOrVersionJson()
    {
        // The hostile layout: game files in the workspace folder itself.
        var workspace = Source(Path.Combine(_root, "game"));

        var qs = await RunOkAsync(Request(workspace, workspace));

        var uploaded = Directory.GetFiles(Cdn, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Cdn, f).Replace('\\', '/'))
            .ToList();
        Assert.NotEmpty(uploaded);
        Assert.DoesNotContain(uploaded, f => f.EndsWith(".key", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(uploaded, f => f.EndsWith(".pem", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(uploaded, f => Path.GetFileName(f) is "version.json" or "state.json" or WorkspaceManager.WorkspaceConfigFileName);
        Assert.DoesNotContain(uploaded, f => f.Contains(".chunkferry", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(uploaded, f => f.Contains("/channels/", StringComparison.Ordinal));
        var released = ManifestPaths("1.0.0", workspace);
        Assert.DoesNotContain(released, p => p.EndsWith(".key", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".pem", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(released, p => p == WorkspaceManager.WorkspaceConfigFileName || p.StartsWith(".chunkferry/", StringComparison.Ordinal));

        // No uploaded object carries the private key file's bytes.
        var keyBytes = File.ReadAllBytes(qs.KeyPath);
        Assert.DoesNotContain(uploaded, f => File.ReadAllBytes(Path.Combine(Cdn, f)).AsSpan().IndexOf(keyBytes) >= 0);
    }

    [Fact]
    public async Task Quickstart_ChannelAlreadyLiveWithOtherVersion_RefusedAtInit()
    {
        await RunOkAsync(Request());
        var v2 = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src2"), ("client.exe", ReleaseTestHelper.Random(1_000, 9)));
        Assert.True((await _release.BuildAsync(new BuildRequest(Workspace, v2, "1.0.1", "prod", CompressionLevel: 3), null, Ct)).Ok);
        Assert.True((await _release.PublishAsync(new PublishRequest(Workspace, null, "1.0.1", PublishTarget.Parse("dir:" + Cdn)), null, Ct)).Ok);
        var channelJson = File.ReadAllBytes(Path.Combine(Cdn, "prod", "channel.json"));

        var again = await _service.RunAsync(Request(), null, Ct);

        Assert.Equal(ExitCodes.Failure, again.ExitCode);
        Assert.Equal("quickstart.channelLive", again.Error!.Code);
        Assert.Null(again.Error.Inner);
        Assert.DoesNotContain("quickstart again", again.Error.Hint);
        Assert.Contains("chunkferry build", again.Error.Hint);
        Assert.Equal(channelJson, File.ReadAllBytes(Path.Combine(Cdn, "prod", "channel.json")));
    }

    [Fact]
    public async Task Quickstart_WorkspaceSignedWithAnotherKey_RefusedAtInit_NoKeyCreated()
    {
        var other = new KeyService().Keygen(new KeygenRequest(Path.Combine(_root, "keys", "other.key"), Plaintext: true));
        Assert.True(other.Ok);
        Assert.True((await new WorkspaceService().InitAsync(new InitRequest(Workspace, SigningKeyPath: other.Data!.PrivatePath), null, Ct)).Ok);

        var result = await _service.RunAsync(Request(), null, Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("quickstart.stepFailed", result.Error!.Code);
        Assert.Equal("init.signingConfigured", result.Error.Inner);
        Assert.Contains("step 'init'", result.Error.Message);
        Assert.False(File.Exists(Path.Combine(Workspace, KeyService.DefaultKeyFile)));
        Assert.False(Directory.Exists(Cdn));
    }

    [Fact]
    public async Task Quickstart_SourceMissing_Exit2_CreatesNothing()
    {
        var result = await _service.RunAsync(Request(source: Path.Combine(_root, "nope")), null, Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("quickstart.sourceNotFound", result.Error!.Code);
        Assert.False(Directory.Exists(Workspace));
    }

    [Fact]
    public void LauncherSnippet_HttpChannel_UsesHttpStorageProvider()
    {
        var url = QuickstartService.ChannelUrl("https://cdn.example.org/shard/prod/channel.json", PublishTarget.Parse("r2"));
        var snippet = QuickstartService.LauncherSnippet("QUJD", url, "prod", []);

        Assert.Equal("https://cdn.example.org/shard/prod/", url);
        Assert.Contains("new HttpStorageProvider(new Uri(\"https://cdn.example.org/shard/prod/\"))", snippet);
        Assert.Contains("ParseTrustedKeys([\"QUJD\"])", snippet);
    }

    [Fact]
    public void Json_QuickstartEnvelope_Serializes()
    {
        var stdout = new StringWriter();
        var data = new QuickstartResult("C:/ws", "kid", "C:/ws/chunkferry-signing.key", "QUJD", "https://cdn/prod/", "// snippet",
            "prod", "1.0.0", KeyReused: false, BuildReused: false);

        var exit = new ResultWriter(stdout, new StringWriter(), json: true).Write("quickstart",
            ServiceResult<QuickstartResult>.Success(data, new ServiceWarning("signing.keyBackup", "back it up", "C:/ws/chunkferry-signing.key")),
            (_, _) => { });

        Assert.Equal(ExitCodes.Success, exit);
        using var doc = JsonDocument.Parse(stdout.ToString());
        var d = doc.RootElement.GetProperty("data");
        Assert.Equal("QUJD", d.GetProperty("publicKeyBase64").GetString());
        Assert.Equal("https://cdn/prod/", d.GetProperty("channelUrl").GetString());
        Assert.Equal("// snippet", d.GetProperty("launcherSnippet").GetString());
        Assert.False(d.GetProperty("keyReused").GetBoolean());
        Assert.Equal("signing.keyBackup", doc.RootElement.GetProperty("warnings")[0].GetProperty("code").GetString());
    }

    private sealed class SyncProgress(Action<OwnerEvent> report) : IProgress<OwnerEvent>
    {
        public void Report(OwnerEvent value)
        {
            lock (this) report(value);
        }
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("no credentials in tests");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
