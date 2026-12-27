using System.Text.Json;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary><c>rollback</c> through <see cref="ReleaseService.RollbackAsync"/>.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class RollbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_rollback_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly RecordingTarget _remote = new();
    private readonly ReleaseService _service;
    private int _seed;

    public RollbackTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
        _service = new ReleaseService(new NoCredentials(), null, _ => _remote);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Workspace => Path.Combine(_root, "ws");

    private string Source(int seed) => ReleaseTestHelper.WriteTree(Path.Combine(_root, "src" + seed),
        ("client.exe", ReleaseTestHelper.Random(200_000, seed)),
        ("data/map0.mul", ReleaseTestHelper.Random(100_000, seed + 1)));

    private Task<WorkspaceManager> InitAsync() => ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod", "beta");

    private async Task<WorkspaceManager> InitSignedAsync()
    {
        var workspace = await InitAsync();
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(workspace.WorkspacePath, "keys", "release.key"), Plaintext: true));
        Assert.True(keygen.Ok, keygen.Error?.Message);
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "keys/release.key", TrustedKeyPaths = ["keys/release.key.pub.pem"] };
        await workspace.SaveConfigAsync(config, Ct);
        return workspace;
    }

    /// <summary>Builds and publishes each version in order (each one live in turn).</summary>
    private async Task PublishAsync(params string[] versions)
    {
        foreach (var version in versions)
        {
            await BuildAsync(version);
            var publish = await _service.PublishAsync(new PublishRequest(Workspace, "prod", version, PublishTarget.ChannelProfile), null, Ct);
            Assert.True(publish.Ok, publish.Error?.Message);
        }
    }

    private async Task BuildAsync(string version)
    {
        var build = await _service.BuildAsync(
            new BuildRequest(Workspace, Source(++_seed * 10), version, "prod", CompressionLevel: 3), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
    }

    private Task<ServiceResult<RollbackResult>> RollbackAsync(string? to = null) =>
        _service.RollbackAsync(new RollbackRequest(Workspace, "prod", to, PublishTarget.ChannelProfile), Ct);

    private string RemoteCurrentVersion()
    {
        using var doc = JsonDocument.Parse(_remote.Remote["prod/channel.json"]);
        return doc.RootElement.GetProperty("current").GetProperty("version").GetString()!;
    }

    [Fact]
    public async Task Rollback_DefaultsToPreviousPublished_ReSignsChannelJson()
    {
        var workspace = await InitSignedAsync();
        await PublishAsync("1.0.0", "1.0.1");

        var result = await RollbackAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Warnings);
        Assert.Equal(new RollbackResult("prod", "1.0.1", "1.0.0"), result.Data);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
        using var keys = WorkspaceSigning.ResolveKeys(workspace.Config!, workspace.WorkspacePath);
        SignatureEnvelopeVerifier.Verify(_remote.Remote["prod/channel.json"], _remote.Remote["prod/channel.json.sig"], keys.TrustedKeys);
    }

    [Fact]
    public async Task Rollback_RemoteSequenceNearTheEnd_Refused_NothingUploaded()
    {
        await InitSignedAsync();
        await PublishAsync("1.0.0", "1.0.1");
        _remote.Remote["prod/channel.json"] = "{\"sequence\":9223372036854775807}"u8.ToArray();
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.False(result.Ok);
        Assert.Contains("sequence", result.Error!.Message);
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Rollback_ExplicitVersion()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1", "1.0.2");

        var result = await RollbackAsync("1.0.0");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(new RollbackResult("prod", "1.0.2", "1.0.0"), result.Data);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
    }

    [Theory]
    [InlineData("1.0.2")]   // built, never published
    [InlineData("9.9.9")]   // unknown
    [InlineData("../x")]    // not a version
    public async Task Rollback_UnpublishedVersion_Fails(string version)
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        await BuildAsync("1.0.2");
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync(version);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.unknownVersion", result.Error!.Code);
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Rollback_ToTheLiveVersion_Fails()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync("1.0.1");

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.alreadyLive", result.Error!.Code);
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Rollback_OnlyOneVersion_Fails()
    {
        await InitAsync();
        await PublishAsync("1.0.0");

        var result = await RollbackAsync();

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.noPrevious", result.Error!.Code);
    }

    [Fact]
    public async Task Rollback_NothingPublished_Fails()
    {
        await InitAsync();

        var result = await RollbackAsync();

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.noPrevious", result.Error!.Code);
        Assert.Empty(_remote.Log);
    }

    [Fact]
    public async Task Rollback_UploadsOnlyChannelJsonAndSig()
    {
        await InitSignedAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var before = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["prod/channel.json.sig", "prod/channel.json"], _remote.Log.Skip(before).Select(e => e.Path));
    }

    [Fact]
    public async Task Rollback_Unsigned_SucceedsWithWarning_UploadsOnlyChannelJson()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var before = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal("signing.unsigned", Assert.Single(result.Warnings).Code);
        Assert.Equal(["prod/channel.json"], _remote.Log.Skip(before).Select(e => e.Path));
        Assert.Equal("1.0.0", RemoteCurrentVersion());
    }

    [Fact]
    public async Task Rollback_TargetMissingRemotely_Exit1()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        _remote.Remote.Remove("prod/versions/1.0.0/manifest.json.zst");   // e.g. versions cleanup --remote
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.notOnRemote", result.Error!.Code);
        Assert.Contains("prod/versions/1.0.0/manifest.json.zst", result.Error.Message);
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.Equal("1.0.1", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
    }

    [Fact]
    public async Task Rollback_TargetPublishedUnsigned_SignedWorkspace_Exit4_NothingUploaded()
    {
        // 1.0.0 went out unsigned; signing was set up afterwards. Clients that now require signatures would refuse 1.0.0's
        // manifest, so pointing the channel at it would break every update.
        var workspace = await InitAsync();
        await PublishAsync("1.0.0");
        var keygen = new KeyService().Keygen(new KeygenRequest(Path.Combine(workspace.WorkspacePath, "keys", "release.key"), Plaintext: true));
        var config = await workspace.LoadConfigAsync(Ct);
        config.Signing = new SigningConfig { KeyPath = "keys/release.key" };
        await workspace.SaveConfigAsync(config, Ct);
        Assert.True(keygen.Ok);
        await PublishAsync("1.0.1");
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.Equal(ExitCodes.VerificationFailed, result.ExitCode);
        Assert.Equal("rollback.targetNotTrusted", result.Error!.Code);
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Rollback_ClientsAcceptTheOlderRelease()
    {
        // Rollback writes a higher sequence than the channel.json it replaces, so installs that saw 1.0.1 accept it.
        var workspace = await InitSignedAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var replaced = _remote.Remote["prod/channel.json"];

        var result = await RollbackAsync();

        Assert.True(result.Ok, result.Error?.Message);
        var written = _remote.Remote["prod/channel.json"];
        Assert.True(UpdatedAt(written) >= UpdatedAt(replaced));
        Assert.Equal(Sequence(replaced) + 1, Sequence(written));
        var cdn = Path.Combine(_root, "cdn");
        _remote.WriteTo(cdn);
        var options = CliTrust.Build([Path.Combine(workspace.WorkspacePath, "keys", "release.key.pub.pem")], allowUnsigned: false,
            new ChunkFerry.SDK.Net.RetryPolicy { MaxAttempts = 1 });
        Assert.True(options.RequireSignature);
        using var client = new ChunkFerryClient(new LocalStorageProvider(Path.Combine(cdn, "prod")), options);
        var channel = await ReleaseVersionResolver.ReadChannelAsync(client, Ct);
        Assert.Equal("1.0.0", channel.CurrentVersion);
        var release = await client.GetChannelReleaseAsync(channel, Ct);
        Assert.Equal("1.0.0", release.Manifest.Version);

        static DateTime UpdatedAt(byte[] channelJson)
        {
            using var doc = JsonDocument.Parse(channelJson);
            return doc.RootElement.GetProperty("updatedAt").GetDateTime();
        }

        static long Sequence(byte[] channelJson)
        {
            using var doc = JsonDocument.Parse(channelJson);
            return doc.RootElement.GetProperty("sequence").GetInt64();
        }
    }

    [Fact]
    public async Task Rollback_RecordsHistorySoPublishAfterRollbackStillWorks()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");

        var rollback = await RollbackAsync();

        Assert.True(rollback.Ok, rollback.Error?.Message);
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.0", state.Current!.Version);
        var target = state.History.Single(h => h.Version == "1.0.0");
        Assert.Equal(VersionStatus.Live, target.Status);
        Assert.Equal(state.Current.PublishedAt, target.PublishedAt);
        Assert.Equal(VersionStatus.RolledBack, state.History.Single(h => h.Version == "1.0.1").Status);
        Assert.Equal(VersionStatus.Live, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.Equal(VersionStatus.RolledBack, (await workspace.LoadVersionMetadataAsync("prod", "1.0.1", Ct))!.Status);
        var operation = (await workspace.LoadStateAsync(Ct)).RecentOperations[0];
        Assert.Equal(("rollback", "prod", "1.0.0"), (operation.Type, operation.Channel, operation.Version));

        // A publish after the rollback supersedes the rolled-back-to version as usual.
        await PublishAsync("1.0.2");
        state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.2", state.Current!.Version);
        Assert.Equal("1.0.2", RemoteCurrentVersion());
        Assert.Equal(VersionStatus.Superseded, state.History.Single(h => h.Version == "1.0.0").Status);
        Assert.Equal(VersionStatus.RolledBack, state.History.Single(h => h.Version == "1.0.1").Status);

        // The next default rollback skips the version that was rolled back from.
        var again = await RollbackAsync();
        Assert.True(again.Ok, again.Error?.Message);
        Assert.Equal(new RollbackResult("prod", "1.0.2", "1.0.0"), again.Data);
    }

    [Fact]
    public async Task Rollback_Twice_WalksBackThroughHistory()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1", "1.0.2");

        var first = await RollbackAsync();
        var second = await RollbackAsync();
        var third = await RollbackAsync();

        Assert.Equal("1.0.1", first.Data!.To);
        Assert.Equal(new RollbackResult("prod", "1.0.1", "1.0.0"), second.Data);
        Assert.Equal("rollback.noPrevious", third.Error!.Code);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
    }

    [Fact]
    public async Task Rollback_LocalVersionFolderGone_UsesHistory()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        Directory.Delete(workspace.GetVersionPath("prod", "1.0.0"), recursive: true);   // versions cleanup (local)

        var result = await RollbackAsync();

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
        Assert.False(workspace.VersionExists("prod", "1.0.0"));
    }

    [Fact]
    public async Task Rollback_WhileTargetLocked_Fails()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        using var held = BuildLock.TryAcquire(workspace.GetVersionPath("prod", "1.0.0"));
        Assert.NotNull(held);
        var uploads = _remote.Log.Count;

        var result = await RollbackAsync();

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("release.locked", result.Error!.Code);
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Json_RollbackResult_Serializes()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var rollback = await RollbackAsync();

        var stdout = new StringWriter();
        new ResultWriter(stdout, new StringWriter(), json: true).Write("rollback", rollback, (_, _) => { });

        using var doc = JsonDocument.Parse(stdout.ToString());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("rollback", doc.RootElement.GetProperty("command").GetString());
        Assert.Equal(("prod", "1.0.1", "1.0.0"),
            (data.GetProperty("channel").GetString(), data.GetProperty("from").GetString(), data.GetProperty("to").GetString()));
        Assert.Equal("signing.unsigned", doc.RootElement.GetProperty("warnings")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Rollback_DryRun_RunsTheChecksAndWritesNothing()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var uploads = _remote.Log.Count;

        var preview = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", null, PublishTarget.ChannelProfile, DryRun: true), Ct);
        _remote.Remote.Remove("prod/versions/1.0.0/manifest.json.zst");
        var missing = await _service.RollbackAsync(new RollbackRequest(Workspace, "prod", null, PublishTarget.ChannelProfile, DryRun: true), Ct);

        Assert.True(preview.Ok, preview.Error?.Message);
        Assert.Equal(new RollbackResult("prod", "1.0.1", "1.0.0"), preview.Data);
        Assert.Equal("rollback.notOnRemote", missing.Error!.Code);
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.Equal("1.0.1", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
        Assert.Equal(VersionStatus.Live, (await workspace.LoadVersionMetadataAsync("prod", "1.0.1", Ct))!.Status);
    }

    [Fact]
    public async Task Rollback_CancelledDuringChannelJsonUpload_Exit130_HintsRerun()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var service = new ReleaseService(new NoCredentials(), null, _ => new CancellingTarget(_remote, cts));

        var result = await service.RollbackAsync(new RollbackRequest(Workspace, "prod", null, PublishTarget.ChannelProfile), cts.Token);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal("cancelled", result.Error!.Code);
        Assert.Contains("rollback --to 1.0.0", result.Error.Hint);
    }

    [Fact]
    public async Task Rollback_LocalStateWriteFails_AfterRemoteSwitch_SaysStateIsStale()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "relies on Windows share-mode locking to make the state write fail");
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");

        ServiceResult<RollbackResult> result;
        using (new FileStream(workspace.GetChannelStatePath("prod"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await RollbackAsync();

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("rollback.stateNotRecorded", result.Error!.Code);
        Assert.Contains("stale", result.Error.Hint);
        Assert.Contains("rollback --to 1.0.0", result.Error.Hint);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
    }

    [Fact]
    public async Task Rollback_VersionJsonWriteFails_AfterRemoteSwitch_ReRunReconciles()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "relies on Windows share-mode locking to make the version.json write fail");
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");

        ServiceResult<RollbackResult> first;
        using (new FileStream(workspace.GetVersionMetadataPath("prod", "1.0.0"), FileMode.Open, FileAccess.Read, FileShare.Read))
            first = await RollbackAsync("1.0.0");

        Assert.Equal("rollback.stateNotRecorded", first.Error!.Code);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
        // The channel state was not advanced, so the re-run the hint names takes the full path again...
        Assert.Equal("1.0.1", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);

        var rerun = await RollbackAsync("1.0.0");

        // ...and reconciles every local record.
        Assert.True(rerun.Ok, rerun.Error?.Message);
        var state = (await workspace.LoadChannelStateAsync("prod", Ct))!;
        Assert.Equal("1.0.0", state.Current!.Version);
        Assert.Equal(VersionStatus.Live, state.History.Single(h => h.Version == "1.0.0").Status);
        Assert.Equal(VersionStatus.RolledBack, state.History.Single(h => h.Version == "1.0.1").Status);
        Assert.Equal(VersionStatus.Live, (await workspace.LoadVersionMetadataAsync("prod", "1.0.0", Ct))!.Status);
        Assert.Equal(VersionStatus.RolledBack, (await workspace.LoadVersionMetadataAsync("prod", "1.0.1", Ct))!.Status);
    }

    // `chunkferry rollback` through the command layer.

    /// <summary>Runs <c>rollback</c> over this test's service; a terminal host answers confirmations with <paramref name="confirm"/>.</summary>
    private Task<int> CliRollbackAsync(TextWriter output, Func<string, bool>? confirm, params string[] args)
    {
        var host = CliHost.Detached(_root) with { IsTerminal = confirm is not null, Confirm = (q, _, _) => confirm?.Invoke(q) ?? false };
        return CliBuilder.RunAsync(new FakeOwnerServices { Release = _service }, ["rollback", "-w", Workspace, .. args],
            output, output, _ => null, host, Ct);
    }

    [Fact]
    public async Task Cli_Interactive_Declined_WritesNothing()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var uploads = _remote.Log.Count;
        var questions = new List<string>();

        var output = new StringWriter();
        var exit = await CliRollbackAsync(output, q => { questions.Add(q); return false; });

        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.Contains("Rollback declined", output.ToString());
        Assert.Contains("prod back from 1.0.1 to 1.0.0", Assert.Single(questions));
        Assert.Equal(uploads, _remote.Log.Count);
        Assert.Equal("1.0.1", (await workspace.LoadChannelStateAsync("prod", Ct))!.Current!.Version);
        Assert.Equal(VersionStatus.Live, (await workspace.LoadVersionMetadataAsync("prod", "1.0.1", Ct))!.Status);
    }

    [Fact]
    public async Task Cli_Interactive_Confirmed_RollsBack()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var output = new StringWriter();

        var exit = await CliRollbackAsync(output, _ => true);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
        Assert.Contains("Rolled back prod: 1.0.1 -> 1.0.0", output.ToString());
    }

    [Fact]
    public async Task Cli_Interactive_Confirmed_RollsBackToThePreviewedVersion_EvenIfTheDefaultChangesMeanwhile()
    {
        var workspace = await InitAsync();
        await PublishAsync("1.0.0", "1.0.1", "1.0.2");

        var exit = await CliRollbackAsync(new StringWriter(), q =>
        {
            Assert.Contains("from 1.0.2 to 1.0.1", q);
            // While the owner reads the question, the history changes so the default target would now be 1.0.0.
            var state = workspace.LoadChannelStateAsync("prod", Ct).GetAwaiter().GetResult()!;
            state.History.Single(h => h.Version == "1.0.1").Status = VersionStatus.RolledBack;
            workspace.SaveChannelStateAsync("prod", state, Ct).GetAwaiter().GetResult();
            return true;
        });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("1.0.1", RemoteCurrentVersion());
    }

    [Fact]
    public async Task Cli_NonInteractiveWithoutTo_RefusesWithUsage()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");
        var uploads = _remote.Log.Count;
        var output = new StringWriter();

        var exit = await CliRollbackAsync(output, confirm: null);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("--to", output.ToString());
        Assert.Equal(uploads, _remote.Log.Count);
    }

    [Fact]
    public async Task Cli_NonInteractiveWithTo_RollsBackWithoutAsking()
    {
        await InitAsync();
        await PublishAsync("1.0.0", "1.0.1");

        var exit = await CliRollbackAsync(new StringWriter(), confirm: null, "--to", "1.0.0", "--channel", "prod");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("1.0.0", RemoteCurrentVersion());
    }

    /// <summary>Cancels the token when channel.json (or its .sig) is uploaded, as Ctrl+C mid-upload would.</summary>
    private sealed class CancellingTarget(RecordingTarget inner, CancellationTokenSource cts) : IUploadTarget
    {
        public Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct) => inner.StatAsync(remotePath, ct);

        public Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct) => inner.UploadAsync(item, progress, ct);

        public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) => inner.ReadAsync(remotePath, maxBytes, ct);

        public Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return inner.UploadBytesAsync(remotePath, data, contentType, cacheControl, ct);
        }
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");

        public IReadOnlyList<string> Save(S3Credentials credentials) => [];

        public bool Delete() => false;

        public string Description => "none";
    }
}
