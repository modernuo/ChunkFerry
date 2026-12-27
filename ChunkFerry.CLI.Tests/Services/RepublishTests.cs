using System.Text.Json;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary><c>republish</c>: an earlier version's files as a new version, through <see cref="ReleaseService.RepublishAsync"/>.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class RepublishTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_republish_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly RecordingTarget _remote = new() { CanCopy = true };
    private readonly ReleaseService _service;

    public RepublishTests()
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

    private static byte[] Data(int seed, int size = 100_000) => ReleaseTestHelper.Random(size, seed);

    private static (string, byte[])[] First => [("data/changed.bin", Data(1)), ("same.bin", Data(2, 400_000)), ("removed.dll", Data(3))];
    private static (string, byte[])[] Second => [("data/changed.bin", Data(4)), ("same.bin", Data(2, 400_000)), ("mods/added.dll", Data(5))];

    private async Task<WorkspaceManager> InitAsync(bool signed = true)
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod", "beta");
        if (!signed) return workspace;
        Assert.True(new KeyService().Keygen(new KeygenRequest(Path.Combine(Workspace, "keys", "release.key"), Plaintext: true)).Ok);
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "keys/release.key", TrustedKeyPaths = ["keys/release.key.pub.pem"] };
        await workspace.SaveConfigAsync(config, Ct);
        return workspace;
    }

    private async Task BuildAsync(string version, params (string, byte[])[] files)
    {
        var source = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N")), files);
        var build = await _service.BuildAsync(new BuildRequest(Workspace, source, version, "prod", CompressionLevel: 3, Force: true), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
    }

    private Task<ServiceResult<PublishResult>> TryPublishAsync(string? version) =>
        _service.PublishAsync(new PublishRequest(Workspace, "prod", version, PublishTarget.ChannelProfile), null, Ct);

    private async Task ReleaseAsync(string version, params (string, byte[])[] files)
    {
        await BuildAsync(version, files);
        var publish = await TryPublishAsync(version);
        Assert.True(publish.Ok, publish.Error?.Message);
    }

    private async Task<WorkspaceManager> TwoVersionsAsync(bool signed = true)
    {
        var workspace = await InitAsync(signed);
        await ReleaseAsync("1.0.0", First);
        await ReleaseAsync("1.0.1", Second);
        return workspace;
    }

    private RepublishRequest Request(string version = "1.0.0", string newVersion = "1.0.2") =>
        new(Workspace, "prod", version, newVersion, PublishTarget.ChannelProfile);

    private Task<ServiceResult<RepublishResult>> RepublishAsync(string version = "1.0.0", string newVersion = "1.0.2") =>
        _service.RepublishAsync(Request(version, newVersion), null, Ct);

    private async Task<PatchOutcome> PatchAsync(string install, bool signed = true)
    {
        _remote.WriteTo(Cdn);
        var patch = await new PlayerToolsService().PatchAsync(new PlayerRequest(Path.Combine(Cdn, "prod"), install, null,
            signed ? [Path.Combine(Workspace, "keys", "release.key.pub.pem")] : [], AllowUnsigned: !signed), null, Ct);
        Assert.True(patch.Ok, patch.Error?.Message);
        return patch.Data!;
    }

    private static void AssertFiles(string install, (string Path, byte[] Data)[] files)
    {
        var state = Path.Combine(install, ".chunkferry") + Path.DirectorySeparatorChar;
        Assert.Equal(files.Select(f => f.Path).Order(StringComparer.Ordinal), Directory.GetFiles(install, "*", SearchOption.AllDirectories)
            .Where(f => !f.StartsWith(state, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(install, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        foreach (var (path, data) in files) Assert.Equal(data, File.ReadAllBytes(Path.Combine(install, path)));
    }

    private ReleaseManifest RemoteManifest(string version) =>
        ReleaseMetadata.DecodeManifest(_remote.Remote[$"prod/versions/{version}/manifest.json.zst"]);

    private JsonElement Channel() => JsonDocument.Parse(_remote.Remote["prod/channel.json"]).RootElement;
    private string Live() => Channel().GetProperty("current").GetProperty("version").GetString()!;
    private static bool IsBundle(string path) => path.EndsWith(".cfb", StringComparison.Ordinal);

    [Fact]
    public async Task Republish_PlayersAndNewInstallsGetTheOldFilesBack()
    {
        var workspace = await TwoVersionsAsync();
        var (player, fresh) = (Path.Combine(_root, "player"), Path.Combine(_root, "fresh"));
        await PatchAsync(player);
        AssertFiles(player, Second);
        var (uploads, sequence) = (_remote.Log.Count, Channel().GetProperty("sequence").GetInt64());

        var result = await RepublishAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Warnings);
        Assert.Equal(("1.0.0", "1.0.2", "1.0.1"), (result.Data!.SourceVersion, result.Data.Version, result.Data.ReplacedVersion));
        // Nothing that is on the CDN already is uploaded again, and channel.json comes last.
        Assert.NotEmpty(_remote.Copies);
        Assert.Equal(_remote.Copies.Count, result.Data.Publish!.CopiedObjects);
        Assert.DoesNotContain(_remote.Log.Skip(uploads), e => IsBundle(e.Path));
        Assert.Equal(ReleaseUploadPlan.ImmutableCacheControl, _remote.Copies[0].Item.CacheControl);
        Assert.Equal("prod/channel.json", _remote.Log[^1].Path);
        // The same files as 1.0.0, but a manifest and a sequence of its own: no client takes it for a replay.
        Assert.Equal(sequence + 1, Channel().GetProperty("sequence").GetInt64());
        var manifestHashes = new[] { "1.0.0", "1.0.1", "1.0.2" }.Select(v => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(_remote.Remote[$"prod/versions/{v}/manifest.json.zst"]))).ToList();
        Assert.Equal(3, manifestHashes.Distinct().Count());
        Assert.Equal(manifestHashes[2], Channel().GetProperty("current").GetProperty("manifestSha256").GetString());
        // An update pack from each version players may have.
        Assert.Equal(2, Channel().GetProperty("current").GetProperty("updates").GetArrayLength());

        var update = await PatchAsync(player);
        await PatchAsync(fresh);
        AssertFiles(player, First);
        AssertFiles(fresh, First);
        Assert.InRange(update.BytesDownloaded, 1, 250_000); // changed.bin and removed.dll, not same.bin

        var (old, current) = (RemoteManifest("1.0.0"), RemoteManifest("1.0.2"));
        Assert.Equal(old.Files, current.Files.Where(f => f.Path != "mods/added.dll"));
        Assert.Equal(UpdateStrategy.Delete, current.Files.Single(f => f.Path == "mods/added.dll").Strategy);
        Assert.True(current.BuildDate > old.BuildDate);
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.2", state.Current!.Version);
        Assert.Equal(VersionStatus.Superseded, state.History.Single(h => h.Version == "1.0.1").Status);
        Assert.Empty(Directory.GetDirectories(workspace.GetChannelPath("prod"), ".republish-*"));

        // The new version is an ordinary one: the next build deletes what it had.
        await ReleaseAsync("1.0.3", Second);
        await PatchAsync(player);
        AssertFiles(player, Second);
    }

    [Fact]
    public async Task Republish_KeepsWhatTheManifestSays()
    {
        var workspace = await InitAsync(signed: false);
        await BuildAsync("1.0.0", First);
        var path = workspace.GetManifestPath("prod", "1.0.0");
        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(path));
        manifest = manifest with
        {
            Files = [.. manifest.Files.Select(f => f with { Strategy = UpdateStrategy.CreateOnly, IsStrategyOverride = true, Executable = true })],
            Managed = new ManagedSet { Mode = ManagedMode.Rules, Rules = [new ManagedRule(ManagedRuleKind.Include, "/data/**"), new ManagedRule(ManagedRuleKind.Include, "/*")] },
            Metadata = new Dictionary<string, string> { ["season"] = "3" },
            Requires = [],
        };
        File.WriteAllBytes(path, ReleaseMetadata.EncodeManifest(manifest));
        Assert.True((await TryPublishAsync("1.0.0")).Ok);
        await ReleaseAsync("1.0.1", Second);

        Assert.True((await RepublishAsync()).Ok);

        var (old, current) = (RemoteManifest("1.0.0"), RemoteManifest("1.0.2"));
        Assert.Equal(old.Files, current.Files); // mods/ is outside this version's managed set, so it is not deleted
        Assert.Equal(old.Bundles, current.Bundles);
        Assert.Equal(old.Managed.Rules, current.Managed.Rules);
        Assert.Equal("3", current.Metadata!["season"]);
        Assert.Equal(old.Requires, current.Requires);
    }

    [Theory]
    [InlineData("unsupported", false)]
    [InlineData("fails", true)]
    [InlineData("damaged", true)] // same size, other content: must not reach players
    [InlineData("missing", true)]
    public async Task Republish_WhenABundleCannotBeCopied_UploadsIt(string problem, bool warns)
    {
        await TwoVersionsAsync();
        var bundle = _remote.Remote.Keys.First(k => k.StartsWith("prod/versions/1.0.0/", StringComparison.Ordinal) && IsBundle(k));
        if (problem == "unsupported") _remote.CanCopy = false;
        if (problem == "fails") _remote.CopyFailure = new HttpRequestException("501 NotImplemented");
        if (problem == "damaged") _remote.Remote[bundle] = [.. _remote.Remote[bundle][..^1], (byte)(_remote.Remote[bundle][^1] ^ 1)];
        if (problem == "missing") _remote.Remote.Remove(bundle);

        var result = await RepublishAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(warns, result.Warnings.Any(w => w.Code == "publish.copyFailed"));
        Assert.Contains(_remote.Log, e => e.Path == bundle.Replace("1.0.0", "1.0.2"));
        await PatchAsync(Path.Combine(_root, "fresh"));
        AssertFiles(Path.Combine(_root, "fresh"), First);
    }

    [Theory]
    [InlineData("manifest.json.zst")]
    [InlineData("channel.json")]
    public async Task Republish_Interrupted_ABarePublishFinishesIt(string file)
    {
        var workspace = await TwoVersionsAsync();
        _remote.FailOn = path => path.EndsWith("/" + file, StringComparison.Ordinal) ? new HttpRequestException("cut off") : null;

        var failed = await RepublishAsync();

        Assert.Equal(ExitCodes.Network, failed.ExitCode);
        Assert.Contains("chunkferry publish -c prod -v 1.0.2", failed.Error!.Hint);
        Assert.Equal("1.0.1", Live());
        Assert.Equal("republish.versionExists", (await RepublishAsync()).Error?.Code);

        _remote.FailOn = null;
        var uploads = _remote.Log.Count;
        var resumed = await TryPublishAsync(null);

        Assert.True(resumed.Ok, resumed.Error?.Message);
        Assert.Equal(("1.0.2", "1.0.2"), (resumed.Data!.Version, Live()));
        Assert.DoesNotContain(_remote.Log.Skip(uploads), e => IsBundle(e.Path));
        Assert.Equal("1.0.0", (await workspace.LoadVersionMetadataAsync("prod", "1.0.2", Ct))!.RepublishedFrom);
    }

    [Theory]
    [InlineData(false)] // versions cleanup
    [InlineData(true)]  // rebuilt since: not what players had
    public async Task Republish_WithoutTheLocalFiles_TakesThemFromTheRemote(bool rebuilt)
    {
        var workspace = await TwoVersionsAsync();
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.0"), true);
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.1"), true); // its file list comes from the remote too
        if (rebuilt) await BuildAsync("1.0.0", ("other.bin", Data(9)));
        var player = Path.Combine(_root, "player");
        await PatchAsync(player);

        var result = await RepublishAsync();

        Assert.True(result.Ok, result.Error?.Message);
        await PatchAsync(player);
        AssertFiles(player, First);
    }

    [Fact]
    public async Task Republish_WithoutTheChannelState_Refused_AndANewBuildStillRaisesTheSequence()
    {
        var workspace = await TwoVersionsAsync();
        var sequence = Channel().GetProperty("sequence").GetInt64();
        Directory.Delete(workspace.GetChannelPath("prod"), true);

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.Failure, "republish.unknownVersion");

        await ReleaseAsync("1.0.2", First);
        Assert.Equal(sequence + 1, Channel().GetProperty("sequence").GetInt64());
    }

    [Fact]
    public async Task Republish_FromARemoteNobodySigned_Refused()
    {
        var workspace = await TwoVersionsAsync();
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.0"), true);
        var forged = RemoteManifest("1.0.0") with { Metadata = new Dictionary<string, string> { ["x"] = "y" } };
        _remote.Remote["prod/versions/1.0.0/manifest.json.zst"] = ReleaseMetadata.EncodeManifest(forged);

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.VerificationFailed, "republish.notTrusted");

        _remote.Remote.Remove("prod/versions/1.0.0/manifest.json.zst");
        await AssertRefusedAsync(RepublishAsync(), ExitCodes.Failure, "republish.notAvailable");
        Assert.False(workspace.VersionExists("prod", "1.0.2"));
    }

    [Theory]
    [InlineData("1.0.0")] // the version to publish again
    [InlineData("1.0.1")] // the live one, whose file list decides what is deleted
    public async Task Republish_WhenTheRemoteHoldsAnotherReleaseOfTheSameKey_Refused(string swapped)
    {
        var workspace = await TwoVersionsAsync();
        var published = _remote.Remote.ToDictionary();
        var config = await workspace.LoadConfigAsync(Ct);
        config.Channels["beta"].VersionPattern = null; // the default one would keep the numbers apart
        await workspace.SaveConfigAsync(config, Ct);
        // Beta has another build under that number, signed with the same key. Someone copies it over prod's.
        var source = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src-beta"), ("beta.bin", Data(9)));
        Assert.True((await _service.BuildAsync(new BuildRequest(Workspace, source, swapped, "beta", CompressionLevel: 3), null, Ct)).Ok);
        var beta = await _service.PublishAsync(new PublishRequest(Workspace, "beta", swapped, PublishTarget.ChannelProfile), null, Ct);
        Assert.True(beta.Ok, beta.Error?.Message);
        foreach (var (path, bytes) in _remote.Remote.Where(o => o.Key.StartsWith("beta/versions/", StringComparison.Ordinal)).ToList())
            _remote.Remote["prod" + path["beta".Length..]] = bytes;
        Directory.Delete(workspace.GetVersionPath("prod", swapped), true);

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.VerificationFailed, "republish.notTrusted");
        Assert.False(workspace.VersionExists("prod", "1.0.2"));

        foreach (var (path, bytes) in published) _remote.Remote[path] = bytes;
        var result = await RepublishAsync();
        Assert.True(result.Ok, result.Error?.Message);
    }

    [Fact]
    public async Task Cleanup_ProtectsTheLocalCopyWhenPublishHistoryPredatesManifestDigests()
    {
        var workspace = await TwoVersionsAsync();
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        state.Published("1.0.0")!.ManifestSha256 = null;
        await workspace.SaveChannelStateAsync("prod", state, Ct);

        foreach (var dryRun in new[] { true, false })
        {
            var cleanup = await new WorkspaceService().CleanupVersionsAsync(
                new VersionsCleanupRequest(Workspace, "prod", Keep: 1, DryRun: dryRun), Ct);
            Assert.True(cleanup.Ok, cleanup.Error?.Message);
            Assert.Empty(cleanup.Data!.Deleted);
            Assert.Equal("1.0.0", Assert.Single(cleanup.Data.Protected).Version);
            Assert.Contains(cleanup.Warnings, w => w.Code == "versions.noManifestDigest");
        }

        var result = await RepublishAsync();
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("1.0.2", Live());
    }

    [Fact]
    public async Task Republish_FromTheRemote_WithoutARecordOfWhatWasPublished_Refused()
    {
        var workspace = await TwoVersionsAsync();
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.0"), true);
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        foreach (var entry in state.History) entry.ManifestSha256 = null;
        await workspace.SaveChannelStateAsync("prod", state, Ct);

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.Failure, "republish.notAvailable");
    }

    [Fact]
    public async Task Republish_DamagedLegacyRelease_DirectsAuthorToOriginalBackup()
    {
        var workspace = await TwoVersionsAsync();
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        state.Published("1.0.0")!.ManifestSha256 = null;
        await workspace.SaveChannelStateAsync("prod", state, Ct);
        var bundle = Directory.GetFiles(workspace.GetBundlesPath("prod", "1.0.0"))[0];
        File.WriteAllBytes(bundle, []);

        var result = await RepublishAsync();

        Assert.Equal("release.invalid", result.Error?.Code);
        Assert.Contains("backup", result.Error!.Hint);
        Assert.False(workspace.VersionExists("prod", "1.0.2"));
    }

    [Fact]
    public async Task Republish_DamagedFiles_Refused_NothingLeftBehind()
    {
        var workspace = await TwoVersionsAsync();
        var bundle = Directory.GetFiles(workspace.GetBundlesPath("prod", "1.0.0"))[0];
        var bytes = File.ReadAllBytes(bundle);
        bytes[^1] ^= 1;
        File.WriteAllBytes(bundle, bytes);

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.VerificationFailed, "release.invalid");
        Assert.False(workspace.VersionExists("prod", "1.0.2"));

        // As the hint says: without the damaged folder, the published files are used.
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.0"), true);
        Assert.True((await RepublishAsync()).Ok);
    }

    private async Task AssertRefusedAsync(Task<ServiceResult<RepublishResult>> run, int exitCode, string code)
    {
        var uploads = _remote.Log.Count;
        var result = await run;
        Assert.Equal((exitCode, code), (result.ExitCode, result.Error?.Code));
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.Empty(_remote.Copies);
        Assert.Equal("1.0.1", Live());
    }

    [Theory]
    [InlineData("1.0.1", "1.0.2", ExitCodes.Failure, "republish.alreadyLive")]
    [InlineData("9.9.9", "1.0.2", ExitCodes.Failure, "republish.unknownVersion")]
    [InlineData("1.1.0", "1.0.2", ExitCodes.Failure, "republish.unknownVersion")] // built, never published
    [InlineData("../x", "1.0.2", ExitCodes.Failure, "republish.unknownVersion")]
    [InlineData("1.0.0", "1.0.0", ExitCodes.Failure, "republish.versionExists")]
    [InlineData("1.0.0", "1.0.1", ExitCodes.Failure, "republish.versionExists")]
    [InlineData("1.0.0", "1.1.0", ExitCodes.Failure, "republish.versionExists")]
    [InlineData("1.0.0", "a/b", ExitCodes.Usage, "republish.versionInvalid")]
    [InlineData("1.0.0", "", ExitCodes.Usage, "republish.versionInvalid")]
    public async Task Republish_WrongVersions_Refused(string version, string newVersion, int exitCode, string code)
    {
        await TwoVersionsAsync();
        await BuildAsync("1.1.0", First);

        await AssertRefusedAsync(RepublishAsync(version, newVersion), exitCode, code);
    }

    [Fact]
    public async Task Republish_ANameAlreadyOnTheRemote_Refused()
    {
        var workspace = await TwoVersionsAsync();
        _remote.Remote["prod/versions/1.0.2/manifest.json.zst"] = [1];

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.Failure, "republish.versionExists");
        Assert.False(workspace.VersionExists("prod", "1.0.2"));
    }

    [Fact]
    public async Task Republish_DryRun_WritesNothing()
    {
        var workspace = await TwoVersionsAsync();
        var uploads = _remote.Log.Count;

        var result = await _service.RepublishAsync(Request() with { DryRun = true }, null, Ct);

        Assert.Equal(new RepublishResult("prod", "1.0.0", "1.0.2", "1.0.1", DryRun: true, null), result.Data);
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.False(workspace.VersionExists("prod", "1.0.2"));
    }

    [Fact]
    public async Task Republish_WhileTheVersionIsLocked_Fails()
    {
        var workspace = await TwoVersionsAsync();
        using var held = BuildLock.TryAcquire(workspace.GetVersionPath("prod", "1.0.0"));

        await AssertRefusedAsync(RepublishAsync(), ExitCodes.Failure, "release.locked");
    }

    [Fact]
    public async Task Republish_AFileThatBecameAFolder_ExplainsWhy()
    {
        await InitAsync();
        await ReleaseAsync("1.0.0", ("data/a.bin", Data(1)));
        await ReleaseAsync("1.0.1", ("b.bin", Data(1)));
        await ReleaseAsync("1.0.2", ("data", Data(2)));

        var result = await RepublishAsync(newVersion: "1.0.3");

        Assert.Equal((ExitCodes.Failure, "republish.failed"), (result.ExitCode, result.Error?.Code));
        Assert.Contains("needs two releases", result.Error!.Message);
        Assert.Equal("1.0.2", Live());
        // The version between them has neither, so it goes in two steps.
        Assert.True((await RepublishAsync("1.0.1", "1.0.3")).Ok);
        Assert.True((await RepublishAsync("1.0.0", "1.0.4")).Ok);
    }

    [Fact]
    public async Task OldWorkspace_WithARolledBackVersion_StillLoads()
    {
        var workspace = await TwoVersionsAsync();
        foreach (var path in new[] { workspace.GetChannelStatePath("prod"), workspace.GetVersionMetadataPath("prod", "1.0.0") })
        {
            var text = File.ReadAllText(path);
            Assert.Contains("\"superseded\"", text);
            File.WriteAllText(path, text.Replace("\"superseded\"", "\"rolledBack\"").Replace("\"channelId\"", "\"rollbackAvailable\": [\"1.0.0\"], \"channelId\""));
        }

        Assert.Equal(VersionStatus.Superseded, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.True((await RepublishAsync()).Ok);
        Assert.DoesNotContain("rolledBack", File.ReadAllText(workspace.GetChannelStatePath("prod")));
    }

    private Task<int> CliAsync(TextWriter output, Func<string, bool>? confirm, params string[] args)
    {
        var host = CliHost.Detached(_root) with { IsTerminal = confirm is not null, Confirm = (q, _, _) => confirm?.Invoke(q) ?? false };
        return CliBuilder.RunAsync(new FakeOwnerServices { Release = _service }, ["republish", "1.0.0", "--as", "1.0.2", "-w", Workspace, .. args],
            output, output, _ => null, host, Ct);
    }

    [Fact]
    public async Task Cli_AsksInATerminal_AndNotOutsideOne()
    {
        var workspace = await TwoVersionsAsync();
        var output = new StringWriter();

        Assert.Equal(ExitCodes.Cancelled, await CliAsync(output, q =>
        {
            Assert.Contains("prod/1.0.0 as 1.0.2? It replaces 1.0.1", q);
            return false;
        }));
        Assert.Contains("nothing was changed", output.ToString());
        Assert.False(workspace.VersionExists("prod", "1.0.2"));

        Assert.Equal(ExitCodes.Success, await CliAsync(output, confirm: null));
        Assert.Equal("1.0.2", Live());
        Assert.Contains("1.0.2 has the files of 1.0.0 and replaces 1.0.1", output.ToString());
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
