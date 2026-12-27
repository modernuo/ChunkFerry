using System.Net;
using System.Text.Json;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Staging;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;
using ScanOutcome = ChunkFerry.CLI.Services.ScanOutcome;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>
/// <see cref="PlayerToolsService"/> against a published channel served over loopback HTTP (and as a local folder):
/// outcomes, trust, and the exit-code / error-code table.
/// </summary>
public sealed class PlayerToolsServiceTests : IDisposable
{
    private static readonly RetryPolicy NoDelay = new() { Delay = (_, _) => Task.CompletedTask };

    private static readonly (string Path, byte[] Data)[] Files =
    [
        ("a.bin", ReleaseTestHelper.Random(300_000, 1)),
        ("data/b.bin", ReleaseTestHelper.Random(120_000, 2)),
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_player_" + Guid.NewGuid().ToString("N"));
    private readonly PlayerToolsService _service = new(NoDelay);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Install => Path.Combine(_root, "install");

    private string InstallFile(string path) => Path.Combine(Install, path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Builds 1.0 and lays it out as published: {cdn}/prod/channel.json and {cdn}/prod/versions/1.0/.</summary>
    private async Task<string> PublishAsync()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), Files));
        var cdnRoot = Path.Combine(_root, "cdn");
        var versionDir = ws.GetVersionPath("prod", "1.0");
        foreach (var file in Directory.GetFiles(versionDir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(cdnRoot, "prod", "versions", "1.0", Path.GetRelativePath(versionDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        ReleaseTestHelper.WriteChannelJson(Path.Combine(cdnRoot, "prod"), "prod", "1.0");
        return cdnRoot;
    }

    private sealed class Cdn(FakeCdn fake, LoopbackCdnHost host) : IAsyncDisposable
    {
        public FakeCdn Fake { get; } = fake;
        public string Url { get; } = new Uri(host.BaseUrl, "prod/").ToString();
        public ValueTask DisposeAsync() => host.DisposeAsync();
    }

    private static Cdn Serve(string cdnRoot)
    {
        var fake = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        return new Cdn(fake, new LoopbackCdnHost(fake));
    }

    /// <summary>Without keys the request opts out of signatures (<c>--allow-unsigned</c>); with keys it requires them.</summary>
    private PlayerRequest Request(string url, string? version = null, IReadOnlyList<string>? keys = null) =>
        new(url, Install, version, keys ?? [], AllowUnsigned: keys is null);

    private void AssertInstalled()
    {
        foreach (var (path, data) in Files)
            Assert.Equal(data, File.ReadAllBytes(InstallFile(path)));
    }

    private static void AssertFailed<T>(ServiceResult<T> result, int exitCode, string code)
    {
        Assert.False(result.Ok);
        Assert.Equal(code, result.Error?.Code);
        Assert.Equal(exitCode, result.ExitCode);
    }

    private string WriteTrustedKey(SigningKey key, string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, key.ExportPublicKeyPem());
        return path;
    }

    private static void SignPublished(string cdnRoot, SigningKey key)
    {
        ArtifactSigner.SignFile(Path.Combine(cdnRoot, "prod", "channel.json"), [key], add: false);
        ArtifactSigner.SignFile(Path.Combine(cdnRoot, "prod", "versions", "1.0", "manifest.json.zst"), [key], add: false);
    }

    [Fact]
    public async Task Patch_FreshInstall_ReturnsOutcomeAndExit0()
    {
        await using var cdn = Serve(await PublishAsync());
        var events = new List<OwnerEvent>();

        var result = await _service.PatchAsync(Request(cdn.Url) with { MultiRange = true },
            new SyncProgress<OwnerEvent>(e => { lock (events) events.Add(e); }), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var outcome = result.Data!;
        Assert.Equal("1.0", outcome.Version);
        Assert.Equal(Files.Length, outcome.FilesCommitted);
        Assert.True(outcome.BytesDownloaded > 0);
        Assert.True(outcome.RequestCount > 0);
        Assert.Empty(outcome.TrustedKeyIds);
        AssertInstalled();
        Assert.Equal("1.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
        Assert.Contains(events, e => e is OwnerProgress { Operation: "patch", Phase: "downloading" });
        Assert.Contains(events, e => e is OwnerNotice n && n.Message.Contains("Creating directory"));
    }

    [Fact]
    public async Task AllFour_NoTrustedKey_NoOptOut_FailClosed_Exit3_BeforeAnyRequest()
    {
        await using var cdn = Serve(await PublishAsync());
        var request = Request(cdn.Url) with { AllowUnsigned = false };
        Directory.CreateDirectory(Install);

        AssertFailed(await _service.PatchAsync(request, null, Ct), ExitCodes.NotConfigured, "trust.keyRequired");
        AssertFailed(await _service.RepairAsync(request, null, Ct), ExitCodes.NotConfigured, "trust.keyRequired");
        AssertFailed(await _service.ScanAsync(request, false, Ct), ExitCodes.NotConfigured, "trust.keyRequired");
        AssertFailed(await _service.VerifyAsync(request, Ct), ExitCodes.NotConfigured, "trust.keyRequired");
        Assert.Empty(cdn.Fake.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(Install));
    }

    [Fact]
    public async Task Patch_NoTrustedKey_AllowUnsigned_ProceedsUnverified_WithWarning()
    {
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.PatchAsync(Request(cdn.Url), null, Ct);

        Assert.True(result.Ok);
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
        Assert.DoesNotContain(cdn.Fake.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Patch_ChannelIdMismatch_Exit4_ChannelMismatch()
    {
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.PatchAsync(Request(cdn.Url) with { ExpectedChannelId = "beta" }, null, Ct);

        AssertFailed(result, ExitCodes.VerificationFailed, "channel.mismatch");
        Assert.False(Directory.Exists(Install));
    }

    [Fact]
    public async Task Patch_ChannelIdInvalid_Exit2()
    {
        await using var cdn = Serve(await PublishAsync());

        AssertFailed(await _service.PatchAsync(Request(cdn.Url) with { ExpectedChannelId = "a b" }, null, Ct),
            ExitCodes.Usage, "channel.idInvalid");
    }

    [Fact]
    public async Task Patch_ReplayedChannelJson_Exit4_ChannelReplayed()
    {
        var cdnRoot = await PublishAsync();
        await using var cdn = Serve(cdnRoot);
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        ReleaseTestHelper.WriteChannelJson(Path.Combine(cdnRoot, "prod"), "prod", "1.0", sequence: 5);
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);

        ReleaseTestHelper.WriteChannelJson(Path.Combine(cdnRoot, "prod"), "prod", "1.0", sequence: 4);
        AssertFailed(await _service.PatchAsync(Request(cdn.Url), null, Ct), ExitCodes.VerificationFailed, "channel.replayed");
    }

    [Fact]
    public async Task ExplicitVersion_OnAChannelInstall_Exit4_VersionRefused_VerifyStillRuns()
    {
        await using var cdn = Serve(await PublishAsync());
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        var byVersion = Request(cdn.Url, "1.0");
        Assert.True((await _service.RepairAsync(byVersion, null, Ct)).Ok); // the installed release

        // As if the install held another release of the channel.
        var (state, _) = await InstallState.LoadAsync(Install, Ct);
        await (state with { Version = "2.0", ManifestSha256 = new string('0', 64) }).SaveAsync(Install, Ct);

        AssertFailed(await _service.PatchAsync(byVersion, null, Ct), ExitCodes.VerificationFailed, "channel.versionRefused");
        AssertFailed(await _service.RepairAsync(byVersion, null, Ct), ExitCodes.VerificationFailed, "channel.versionRefused");
        AssertFailed(await _service.ScanAsync(byVersion, false, Ct), ExitCodes.VerificationFailed, "channel.versionRefused");
        Assert.True((await _service.VerifyAsync(byVersion, Ct)).Ok);
    }

    [Fact]
    public async Task Patch_AllowUnsigned_WithKey_SkipsVerification_WarnsTrustUnverified()
    {
        using var key = SigningKey.Generate();
        await using var cdn = Serve(await PublishAsync());
        Directory.CreateDirectory(_root);

        var result = await _service.PatchAsync(
            Request(cdn.Url, keys: [WriteTrustedKey(key, "k.pub.pem")]) with { AllowUnsigned = true }, null, Ct);

        Assert.True(result.Ok);
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
        Assert.DoesNotContain(cdn.Fake.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    // The SDK requires signatures by default; these pin that the CLI still decides from its own flags, for signed and
    // unsigned channels alike.
    [Fact]
    public async Task Patch_SignedRelease_NoTrustedKey_ProceedsUnverified_WithWarning()
    {
        using var key = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, key);
        await using var cdn = Serve(cdnRoot);

        var result = await _service.PatchAsync(Request(cdn.Url), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Data!.TrustedKeyIds);
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
        Assert.DoesNotContain(cdn.Fake.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
        AssertInstalled();
    }

    [Fact]
    public async Task Patch_AllowUnsigned_NoKey_WarnsTrustUnverified()
    {
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.PatchAsync(Request(cdn.Url) with { AllowUnsigned = true }, null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
        Assert.DoesNotContain(cdn.Fake.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Patch_SignedRelease_AllowUnsigned_WithKey_Proceeds_WarnsTrustUnverified()
    {
        using var key = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, key);
        await using var cdn = Serve(cdnRoot);
        Directory.CreateDirectory(_root);

        var result = await _service.PatchAsync(
            Request(cdn.Url, keys: [WriteTrustedKey(key, "k.pub.pem")]) with { AllowUnsigned = true }, null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(result.Data!.TrustedKeyIds);
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
    }

    [Fact]
    public async Task Patch_SignedRelease_TrustedKey_TrustedKeyIds()
    {
        using var key = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, key);
        await using var cdn = Serve(cdnRoot);

        var result = await _service.PatchAsync(Request(cdn.Url, keys: [WriteTrustedKey(key, "k.pub.pem")]), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal([key.KeyId], result.Data!.TrustedKeyIds);
        Assert.DoesNotContain(result.Warnings, w => w.Code.StartsWith("trust.", StringComparison.Ordinal));
        AssertInstalled();
    }

    [Fact]
    public async Task Patch_BadSignature_Exit4_NoFilesWritten()
    {
        using var signer = SigningKey.Generate();
        using var other = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, signer);
        await using var cdn = Serve(cdnRoot);
        var events = new List<OwnerEvent>();

        var result = await _service.PatchAsync(Request(cdn.Url, keys: [WriteTrustedKey(other, "other.pub.pem")]),
            new SyncProgress<OwnerEvent>(events.Add), Ct);

        AssertFailed(result, ExitCodes.VerificationFailed, "release.untrustedSigner");
        Assert.Contains(signer.KeyId, result.Error!.Message);
        Assert.False(Directory.Exists(Install));
        // Fetched once more (a publish may be in progress) before failing.
        Assert.Equal(2, cdn.Fake.Requests.Count(r => r.Path == "prod/channel.json.sig"));
        Assert.Contains(events, e => e is OwnerNotice { Warning: true } n && n.Message.Contains("fetching again"));
    }

    [Fact]
    public async Task Patch_UnsignedRelease_WithTrustedKey_Exit4_ReleaseUnsigned()
    {
        using var key = SigningKey.Generate();
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.PatchAsync(Request(cdn.Url, "1.0", [WriteTrustedKey(key, "k.pub.pem")]), null, Ct);

        AssertFailed(result, ExitCodes.VerificationFailed, "release.unsigned");
        Assert.Contains("versions/1.0/manifest.json.zst.sig missing", result.Error!.Message);
        Assert.False(Directory.Exists(Install));
    }

    [Fact]
    public async Task Patch_TrustedKeyFileMissing_Exit3()
    {
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.PatchAsync(Request(cdn.Url, keys: [Path.Combine(_root, "nope.pem")]), null, Ct);

        AssertFailed(result, ExitCodes.NotConfigured, "trust.keyInvalid");
        Assert.Contains("nope.pem", result.Error!.Message);
        Assert.Empty(cdn.Fake.Requests);
    }

    [Fact]
    public async Task Scan_FailIfOutdated_Exit7_WhenBehind_Exit0_WhenCurrent()
    {
        await using var cdn = Serve(await PublishAsync());
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        File.Delete(InstallFile("data/b.bin"));

        var behind = await _service.ScanAsync(Request(cdn.Url), failIfOutdated: true, Ct);

        AssertFailed(behind, ExitCodes.UpdatesPending, "scan.updatesPending");
        Assert.False(behind.Data!.UpToDate);
        Assert.Equal(1, behind.Data.FilesToUpdate);
        Assert.Equal([("data/b.bin", FileDecision.Stage)], behind.Data.Changes.Select(c => (c.Path, c.Decision)));
        Assert.True(behind.Data.WireBytes > 0);
        Assert.False(File.Exists(InstallFile("data/b.bin"))); // scan changes nothing

        var plain = await _service.ScanAsync(Request(cdn.Url), failIfOutdated: false, Ct);
        Assert.True(plain.Ok);
        Assert.False(plain.Data!.UpToDate);

        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        var current = await _service.ScanAsync(Request(cdn.Url), failIfOutdated: true, Ct);
        Assert.True(current.Ok);
        Assert.Equal(ExitCodes.Success, current.ExitCode);
        Assert.True(current.Data!.UpToDate);
        Assert.Empty(current.Data.Changes);
    }

    [Fact]
    public async Task Verify_CorruptedFile_Exit6_ListsPath()
    {
        await using var cdn = Serve(await PublishAsync());
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        var ok = await _service.VerifyAsync(Request(cdn.Url), Ct);
        Assert.True(ok.Ok);
        Assert.Equal(2, ok.Data!.Checked);
        Assert.Equal(2, ok.Data.Passed);

        var a = InstallFile("a.bin");
        using (var fs = new FileStream(a, FileMode.Open, FileAccess.Write))
            fs.Write(ReleaseTestHelper.Random(500, 9));

        var result = await _service.VerifyAsync(Request(cdn.Url), Ct);

        AssertFailed(result, ExitCodes.IntegrityMismatch, "verify.mismatch");
        var data = result.Data!;
        Assert.Equal([("a.bin", FileStatusType.NeedsUpdate)], data.Mismatched.Select(f => (f.Path, f.Status)));
        Assert.Equal(1, data.Passed);
        Assert.Empty(data.Allowed);
        Assert.Empty(data.Outdated);
        Assert.Contains("1 damaged", result.Error!.Message);
    }

    [Fact]
    public async Task Verify_OutdatedUpdateIfNotModifiedFile_Exit6_ListedAsOutdated()
    {
        // 1.0 and 2.0 of prod, settings.ini UpdateIfNotModified and changed in 2.0; the install stays on 1.0.
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var cdnRoot = Path.Combine(_root, "cdn");
        foreach (var (version, settings) in new[] { ("1.0", "volume=5"), ("2.0", "volume=5;lang=en") })
        {
            var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in-" + version),
                ("a.bin", Files[0].Data), ("settings.ini", System.Text.Encoding.UTF8.GetBytes(settings)));
            await ReleaseTestHelper.BuildAsync(ws, "prod", version, input);
            var edit = await new ChunkFerry.CLI.Build.FileOperationsService(ws)
                .SetStrategyAsync("prod", version, "settings.ini", UpdateStrategy.UpdateIfNotModified,
                    cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(edit.Success, edit.Message);
            var versionDir = ws.GetVersionPath("prod", version);
            foreach (var file in Directory.GetFiles(versionDir, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(cdnRoot, "prod", "versions", version, Path.GetRelativePath(versionDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
        var channel = Path.Combine(cdnRoot, "prod");
        Assert.True((await _service.PatchAsync(Request(channel, "1.0"), null, Ct)).Ok);

        var result = await _service.VerifyAsync(Request(channel, "2.0"), Ct);

        AssertFailed(result, ExitCodes.IntegrityMismatch, "verify.mismatch");
        Assert.Equal([("settings.ini", FileStatusType.Outdated)], result.Data!.Outdated.Select(f => (f.Path, f.Status)));
        Assert.Empty(result.Data.Allowed);
        Assert.Empty(result.Data.Mismatched);
        Assert.Contains("1 outdated", result.Error!.Message);
    }

    [Fact]
    public async Task Verify_PendingCommit_Exit1_NotReplayed()
    {
        await using var cdn = Serve(await PublishAsync());
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        File.WriteAllText(InstallLayout.JournalPath(Install), "{}");

        var result = await _service.VerifyAsync(Request(cdn.Url), Ct);

        AssertFailed(result, ExitCodes.Failure, "install.pendingCommit");
        Assert.Equal("{}", File.ReadAllText(InstallLayout.JournalPath(Install)));
    }

    [Fact]
    public async Task Repair_RestoresDeletedFile_LeavesUnmanagedFileByteIdentical()
    {
        await using var cdn = Serve(await PublishAsync());
        Assert.True((await _service.PatchAsync(Request(cdn.Url), null, Ct)).Ok);
        var unmanaged = InstallFile("user/notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(unmanaged)!);
        var notes = ReleaseTestHelper.Random(4_000, 42);
        File.WriteAllBytes(unmanaged, notes);
        var mtime = File.GetLastWriteTimeUtc(unmanaged);
        File.Delete(InstallFile("data/b.bin"));

        var result = await _service.RepairAsync(Request(cdn.Url), null, Ct);

        Assert.True(result.Ok, result.Error?.Message);
        var data = result.Data!;
        Assert.Equal(["data/b.bin"], data.Repaired);
        Assert.Empty(data.Kept);
        Assert.Empty(data.Deleted);
        Assert.Equal(2, data.FilesVerified);
        Assert.Equal(1, data.Patch.FilesCommitted);
        AssertInstalled();
        Assert.Equal(notes, File.ReadAllBytes(unmanaged));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(unmanaged));
    }

    [Fact]
    public async Task Repair_MissingInstall_Exit2_CreatesNothing()
    {
        await using var cdn = Serve(await PublishAsync());

        var result = await _service.RepairAsync(Request(cdn.Url), null, Ct);

        AssertFailed(result, ExitCodes.Usage, "install.notFound");
        Assert.Contains("use patch", result.Error!.Hint);
        Assert.False(Directory.Exists(Install));
        Assert.Empty(cdn.Fake.Requests);
    }

    [Fact]
    public async Task Patch_LockedInstall_Exit1()
    {
        await using var cdn = Serve(await PublishAsync());
        Directory.CreateDirectory(Install);

        ServiceResult<PatchOutcome> result;
        using (InstallLock.Acquire(Install))
            result = await _service.PatchAsync(Request(cdn.Url), null, Ct);

        AssertFailed(result, ExitCodes.Failure, "install.locked");
        Assert.False(File.Exists(InstallFile("a.bin")));
        Assert.Contains(result.Warnings, w => w.Code == "trust.unverified");
    }

    [Fact]
    public async Task Patch_ServerDown_Exit5()
    {
        await using var cdn = Serve(await PublishAsync());
        cdn.Fake.Faults = (_, _) => new CdnFault.Status(HttpStatusCode.ServiceUnavailable);

        var result = await _service.PatchAsync(Request(cdn.Url), null, Ct);

        AssertFailed(result, ExitCodes.Network, "network.failed");
        Assert.False(Directory.Exists(Install));
    }

    [Fact]
    public async Task Patch_ChunkDownloadsFail_Exit5_DownloadFailed()
    {
        await using var cdn = Serve(await PublishAsync());
        cdn.Fake.Faults = (r, _) => r.Path.Contains("/bundles/", StringComparison.Ordinal)
            ? new CdnFault.Status(HttpStatusCode.ServiceUnavailable)
            : null;

        var result = await _service.PatchAsync(Request(cdn.Url), null, Ct);

        AssertFailed(result, ExitCodes.Network, "network.downloadFailed");
        Assert.False(File.Exists(InstallFile("a.bin")));
    }

    [Fact]
    public async Task Patch_Cancelled_Exit130_NothingCommitted()
    {
        await using var cdn = Serve(await PublishAsync());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await _service.PatchAsync(Request(cdn.Url), null, cts.Token);

        AssertFailed(result, ExitCodes.Cancelled, "cancelled");
        Assert.False(File.Exists(InstallFile("a.bin")));
    }

    [Fact]
    public async Task Patch_FromFileUriAndFolder_UsesLocalStorage()
    {
        var channel = Path.Combine(await PublishAsync(), "prod");

        var fromUri = await _service.PatchAsync(Request(new Uri(channel + Path.DirectorySeparatorChar).AbsoluteUri), null, Ct);
        Assert.True(fromUri.Ok, fromUri.Error?.Message);
        AssertInstalled();

        Directory.Delete(Install, true);
        var fromFolder = await _service.PatchAsync(Request(channel), null, Ct);
        Assert.True(fromFolder.Ok, fromFolder.Error?.Message);
        AssertInstalled();

        var missing = await _service.PatchAsync(Request(new Uri(Path.Combine(_root, "nowhere")).AbsoluteUri, "1.0"), null, Ct);
        AssertFailed(missing, ExitCodes.Usage, "url.invalid");
    }

    [Fact]
    public async Task VersionAndUrlErrors_MapToDistinctCodes()
    {
        await using var cdn = Serve(await PublishAsync());

        AssertFailed(await _service.ScanAsync(Request(cdn.Url, "9.9") with { InstallPath = _root }, false, Ct),
            ExitCodes.Failure, "release.notFound");
        AssertFailed(await _service.PatchAsync(Request(cdn.Url, "../1.0"), null, Ct), ExitCodes.Usage, "release.versionInvalid");
        var noChannel = await _service.PatchAsync(Request(new Uri(new Uri(cdn.Url), "../").ToString()), null, Ct);
        AssertFailed(noChannel, ExitCodes.Failure, "release.notFound");
        Assert.Contains("No channel.json", noChannel.Error!.Message);
        AssertFailed(await _service.PatchAsync(Request("ftp://example.invalid/prod/"), null, Ct), ExitCodes.Usage, "url.invalid");
        AssertFailed(await _service.PatchAsync(Request(""), null, Ct), ExitCodes.Usage, "url.missing");
        Assert.False(Directory.Exists(Install));

        File.WriteAllText(Path.Combine(_root, "cdn", "prod", "channel.json"), "{\"channelId\":\"prod\"}");
        AssertFailed(await _service.PatchAsync(Request(cdn.Url), null, Ct), ExitCodes.VerificationFailed, "release.channelInvalid");
    }

    public static TheoryData<Exception, int, string> Failures() => new()
    {
        { new InstallLockedException("x"), ExitCodes.Failure, "install.locked" },
        { new InstallFilesInUseException(["client.exe"]), ExitCodes.Failure, "install.filesInUse" },
        { new PatchIncompleteException(["client.exe"]), ExitCodes.Failure, "install.incomplete" },
        { new PendingCommitException(new IOException("sharing")), ExitCodes.Failure, "install.pendingCommit" },
        { new PendingCommitException("pending"), ExitCodes.Failure, "install.pendingCommit" },
        { new InstallPathConflictException("a/b", "a", "Blocked."), ExitCodes.Failure, "install.pathConflict" },
        { new InsufficientDiskSpaceException(100, 10), ExitCodes.Failure, "install.diskFull" },
        { new UnsafeCommitJournalException("../x"), ExitCodes.Failure, "install.unsafeJournal" },
        { new UnsafeInstallPathException("a", "a"), ExitCodes.Failure, "install.unsafePath" },
        // Only the pre-run check reports install.notFound; mid-run it is a plain failure.
        { new DirectoryNotFoundException("gone"), ExitCodes.Failure, "patch.failed" },
        { new PatchVerificationException("a.bin"), ExitCodes.VerificationFailed, "patch.verificationFailed" },
        { new ClientTooOldException("2.0.0", ["bc-split-v1"]), ExitCodes.Failure, "client.tooOld" },
        { new ChunkIntegrityException(3, "bad chunk"), ExitCodes.VerificationFailed, "release.chunkCorrupt" },
        { new PatchDownloadException(2, new IOException("reset")), ExitCodes.Network, "network.downloadFailed" },
        { new InstallFollowsChannelException("prod", "1.0"), ExitCodes.VerificationFailed, "channel.versionRefused" },
        { new ManifestVerificationException("bad"), ExitCodes.VerificationFailed, "release.rejected" },
        { new InvalidReleaseException("bad"), ExitCodes.VerificationFailed, "release.invalid" },
        { new UnsafeManifestPathException("../x", "dot segment"), ExitCodes.VerificationFailed, "release.unsafePath" },
        { new ReleaseVersionException(ReleaseVersionFailure.InvalidVersion, "v"), ExitCodes.Usage, "release.versionInvalid" },
        { new ReleaseVersionException(ReleaseVersionFailure.ChannelNotFound, "v"), ExitCodes.Failure, "release.notFound" },
        { new ReleaseVersionException(ReleaseVersionFailure.ChannelInvalid, "v"), ExitCodes.VerificationFailed, "release.channelInvalid" },
        { new HttpRequestException("404", null, HttpStatusCode.NotFound), ExitCodes.Failure, "release.notFound" },
        { new FileNotFoundException("missing"), ExitCodes.Failure, "release.notFound" },
        { new HttpRequestException("reset"), ExitCodes.Network, "network.failed" },
        { new TransientHttpException(HttpStatusCode.BadGateway, null), ExitCodes.Network, "network.failed" },
        { new RangeNotSatisfiedException("no 206"), ExitCodes.Network, "network.cdnError" },
        { new TaskCanceledException("timeout"), ExitCodes.Network, "network.timeout" },
        { new InvalidOperationException("boom"), ExitCodes.Failure, "patch.failed" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void MapFailure_EveryClientException_HasCodeAndExit(Exception ex, int exitCode, string code)
    {
        var (exit, error) = PlayerToolsService.MapFailure(ex, "patch", CancellationToken.None);

        Assert.Equal(code, error.Code);
        Assert.Equal(exitCode, exit);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void MapFailure_FilesInUseAndPendingCommit_ClearMessages()
    {
        var inUse = PlayerToolsService.MapFailure(new InstallFilesInUseException(["client.exe", "art.uop"]), "patch", TestContext.Current.CancellationToken).Error;
        Assert.Contains("client.exe, art.uop", inUse.Message);
        Assert.Contains("nothing was changed", inUse.Hint);

        var pending = PlayerToolsService.MapFailure(
            new PendingCommitException(new IOException("sharing violation on art.uop")), "patch", TestContext.Current.CancellationToken).Error;
        Assert.Contains("half-applied", pending.Message);
        Assert.Contains("sharing violation on art.uop", pending.Message);
        Assert.Contains("run again", pending.Hint);
    }

    [Fact]
    public void MapFailure_PathConflict_DuringCommit_DoesNotClaimNothingChanged()
    {
        var before = PlayerToolsService.MapFailure(new InstallPathConflictException("a/b", "a", "Blocked."), "patch", TestContext.Current.CancellationToken).Error;
        Assert.Contains("nothing else was changed", before.Hint);

        var during = PlayerToolsService.MapFailure(
            new InstallPathConflictException("a/b", "a", "Blocked.") { DuringCommit = true }, "patch", TestContext.Current.CancellationToken).Error;
        Assert.DoesNotContain("nothing else was changed", during.Hint);
        Assert.Contains("half-applied", during.Message);
    }

    [Fact]
    public void MapFailure_SignatureReasons_DistinctCodes()
    {
        static string Code(SignatureFailure reason) => PlayerToolsService.MapFailure(
            new ManifestSignatureException(reason, "failed") { SignedPath = "versions/1.0/manifest.json.zst" }, "patch", default).Error.Code;

        Assert.Equal("release.unsigned", Code(SignatureFailure.Missing));
        Assert.Equal("release.signatureInvalid", Code(SignatureFailure.Invalid));
        Assert.Equal("release.untrustedSigner", Code(SignatureFailure.NoTrustedSignature));
        Assert.Equal("release.signatureMalformed", Code(SignatureFailure.Malformed));
    }

    [Fact]
    public void MapFailure_CancelledToken_Exit130()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (exit, error) = PlayerToolsService.MapFailure(new OperationCanceledException(cts.Token), "patch", cts.Token);
        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.Equal("cancelled", error.Code);
    }

    [Fact]
    public void Outcomes_SerializeInJsonEnvelope()
    {
        var patch = new PatchOutcome("1.0", ["abc"], "done", 2, 0, 10, 20, 0, 3, 1.5);
        var verifyFile = new VerifyFile("a.bin", FileStatusType.Outdated, UpdateStrategy.UpdateIfNotModified, "aa", "bb");

        var docs = new[]
        {
            Json("patch", ServiceResult<PatchOutcome>.Success(patch)),
            Json("repair", ServiceResult<RepairOutcome>.Success(new RepairOutcome(patch, 2, ["a.bin"],
                [new KeptFile("s.ini", FileDecision.SkipLocallyModified)], [], false))),
            Json("scan", ServiceResult<ScanOutcome>.Success(new ScanOutcome("1.0", [], false, 1, 1, 0, 0, 100, 1, 0, 0, 100,
                long.MaxValue, 200, false, [new ScanChange("a.bin", 100, FileDecision.Stage)]))),
            Json("verify", new ServiceResult<VerifyOutcome>(false, ExitCodes.IntegrityMismatch,
                new VerifyOutcome("1.0", [], 1, 0, [], [verifyFile], []), new ServiceError("verify.mismatch", "m"), [])),
        };

        Assert.Equal("1.0", docs[0].GetProperty("data").GetProperty("version").GetString());
        Assert.Equal("skipLocallyModified",
            docs[1].GetProperty("data").GetProperty("kept")[0].GetProperty("decision").GetString());
        Assert.Equal("stage", docs[2].GetProperty("data").GetProperty("changes")[0].GetProperty("decision").GetString());
        var verify = docs[3];
        Assert.Equal(6, verify.GetProperty("exitCode").GetInt32());
        Assert.Equal("outdated", verify.GetProperty("data").GetProperty("outdated")[0].GetProperty("status").GetString());
        Assert.Equal("verify.mismatch", verify.GetProperty("error").GetProperty("code").GetString());
    }

    private static JsonElement Json<T>(string command, ServiceResult<T> result)
    {
        var stdout = new StringWriter();
        new ResultWriter(stdout, new StringWriter(), json: true).Write(command, result, (_, _) => { });
        using var doc = JsonDocument.Parse(stdout.ToString());
        return doc.RootElement.Clone();
    }
}
