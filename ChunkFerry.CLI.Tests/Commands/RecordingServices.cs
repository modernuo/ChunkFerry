using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Tests.Commands;

/// <summary>
/// Fake services that record each request they receive and return a configurable result (a sample success by default),
/// so the command layer's option-to-request mapping and output can be tested without a workspace.
/// </summary>
internal sealed class RecordingServices : IOwnerServices, IWorkspaceService, IReleaseService, IKeyService, IPlayerToolsService,
    IQuickstartService, IAnalyzeService, ICredentialStore
{
    public List<object> Requests { get; } = [];

    /// <summary>Events every operation reports before returning (to check they never reach stdout in JSON mode).</summary>
    public bool ReportProgress { get; init; }

    /// <summary>Overrides the result: given the request, return a result (or throw); null means the sample success.</summary>
    public Func<object, CancellationToken, object?>? Respond { get; set; }

    public List<S3Credentials> SavedCredentials { get; } = [];

    /// <summary>Credentials handed to <see cref="IOwnerServices.UseSessionCredentials"/>.</summary>
    public List<S3Credentials> SessionCredentials { get; } = [];

    /// <summary>Calls of <see cref="Delete"/>; it returns <see cref="DeleteReturns"/>.</summary>
    public int Deletes { get; private set; }

    public bool DeleteReturns { get; set; } = true;

    /// <summary>Thrown by <see cref="Save"/> when set.</summary>
    public Exception? SaveThrows { get; set; }

    public T Single<T>() => Assert.IsType<T>(Assert.Single(Requests));

    IWorkspaceService IOwnerServices.Workspace => this;
    IReleaseService IOwnerServices.Release => this;
    IKeyService IOwnerServices.Keys => this;
    IPlayerToolsService IOwnerServices.Player => this;
    IQuickstartService IOwnerServices.Quickstart => this;
    IAnalyzeService IOwnerServices.Analyze => this;
    ICredentialStore IOwnerServices.Credentials => this;

    void IOwnerServices.UseSessionCredentials(S3Credentials credentials) => SessionCredentials.Add(credentials);

    private Task<ServiceResult<T>> Handle<T>(object request, T sample, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        Requests.Add(request);
        if (ReportProgress && p is not null)
        {
            p.Report(new OwnerProgress("fake", "working", 1, 2, "item.bin"));
            p.Report(new OwnerNotice("fake", "a notice", Warning: false));
        }

        var custom = Respond?.Invoke(request, ct);
        return Task.FromResult(custom is null ? ServiceResult<T>.Success(sample) : (ServiceResult<T>)custom);
    }

    // One sample of every command's result type.

    public static readonly InitResult InitSample = new("/ws", "prod", false, ["prod", "beta"], true, false);

    public static readonly StatusResult StatusSample = new(
        new WorkspaceSummary("/ws", "Shard", "shard", "prod"),
        [new ChannelStatus("prod", "Production", true, "1.0.0", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), null, [])],
        [new VersionSummary("prod", "1.0.0", VersionStatus.Live, DateTime.UnixEpoch, null, 2, 10, 1, 9)],
        new FilesListing("prod", "1.0.0", [new FileEntry("a.bin", UpdateStrategy.Delta, 10, false)]),
        null);

    public static readonly BuildResult BuildSample = new("1.0.0", 2, 10, 9, 8, 1, false, null, "prod", "/ws/v", "/src",
        "fastcdc-v1", 3, 0, ManagedMode.Exact, 0, null, null, 0.5, []);

    public static readonly AnalyzeResult AnalyzeSample = new("/new", "/old", 2, 10, 5, 1, 0, [new AnalyzedFile("a.bin", 9, 5, 0.5, false, null)]);

    public Task<ServiceResult<AnalyzeResult>> AnalyzeAsync(AnalyzeRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, AnalyzeSample, p, ct);

    public static readonly PublishResult PublishSample = new(3, 0, 100, "https://cdn/prod/channel.json", "prod", "1.0.0",
        "prod/versions/1.0.0", null, true, false, [], []);

    public static readonly PromoteResult PromoteSample = new("1.0.0", "prod", "beta", "1.0.0", false);
    public static readonly RepublishResult RepublishSample = new("prod", "1.0.0", "1.0.2", "1.0.1", false, PublishSample);
    public static readonly KeygenResult KeygenSample = new("k1", "/k.key", "/k.key.pub.pem", "AAAA", false);
    public static readonly KeyBackupResult KeyBackupSample = new("k1", "/k.key", "/usb/k.keybackup");
    public static readonly SignResult SignSample = new(["/m.json.sig"], ["k1"]);
    public static readonly PatchOutcome PatchSample = new("1.0.0", [], "Updated.", 1, 0, 10, 0, 0, 1, 0.1);
    public static readonly RepairOutcome RepairSample = new(PatchSample, 2, ["a.bin"], [], [], false);

    public static readonly ScanOutcome ScanSample = new("1.0.0", [], true, 2, 0, 0, 0, 0, 0, 0, 0, 0, long.MaxValue, 0, false, []);
    public static readonly VerifyOutcome VerifySample = new("1.0.0", [], 2, 2, [], [], []);

    public static readonly QuickstartResult QuickstartSample = new("/ws", "k1", "/ws/k.key", "AAAA", "file:///out/prod/",
        "// snippet", "prod", "1.0.0", false, false);

    public static readonly FileStrategyResult FileStrategySample =
        new("prod", "1.0.0", "*.uop", [new FileStrategyChange("a.uop", UpdateStrategy.Delta, UpdateStrategy.AlwaysCompressed)]);
    public static readonly ManagedRulesResult ManagedRulesSample =
        new("Data/**", true, true, ManagedMode.Rules, null, [new ManagedRuleEntry("include", "Data/**", null)], []);
    public static readonly VersionsCleanupResult CleanupSample =
        new("prod", 10, false, [new CleanedVersion("0.9.0", VersionStatus.Superseded, 100)], [], 100);

    public Task<ServiceResult<InitResult>> InitAsync(InitRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, InitSample, p, ct);

    public Task<ServiceResult<StatusResult>> StatusAsync(StatusRequest r, CancellationToken ct) => Handle(r, StatusSample, null, ct);

    public Task<ServiceResult<FileStrategyResult>> SetFileStrategyAsync(FileStrategyRequest r, CancellationToken ct) =>
        Handle(r, FileStrategySample, null, ct);

    public Task<ServiceResult<ManagedRulesResult>> EditManagedRulesAsync(ManagedRuleEditRequest r, CancellationToken ct) =>
        Handle(r, ManagedRulesSample, null, ct);

    public Task<ServiceResult<VersionsCleanupResult>> CleanupVersionsAsync(VersionsCleanupRequest r, CancellationToken ct) =>
        Handle(r, CleanupSample, null, ct);

    public Task<ServiceResult<BuildResult>> BuildAsync(BuildRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, BuildSample, p, ct);

    public Task<ServiceResult<PublishResult>> PublishAsync(PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, PublishSample, p, ct);

    public Task<ServiceResult<PromoteResult>> PromoteAsync(PromoteRequest r, CancellationToken ct) => Handle(r, PromoteSample, null, ct);

    public Task<ServiceResult<RepublishResult>> RepublishAsync(RepublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, RepublishSample, p, ct);

    public ServiceResult<KeygenResult> Keygen(KeygenRequest r) => Handle(r, KeygenSample, null, CancellationToken.None).Result;

    public Task<ServiceResult<KeyBackupResult>> ExportAsync(KeyExportRequest r, CancellationToken ct) =>
        Handle(r, KeyBackupSample, null, ct);

    public Task<ServiceResult<KeygenResult>> ImportAsync(KeyImportRequest r, CancellationToken ct) => Handle(r, KeygenSample, null, ct);

    public Task<ServiceResult<SignResult>> SignAsync(SignRequest r, CancellationToken ct) => Handle(r, SignSample, null, ct);

    public Task<ServiceResult<PatchOutcome>> PatchAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, PatchSample, p, ct);

    public Task<ServiceResult<RepairOutcome>> RepairAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, RepairSample, p, ct);

    /// <summary>Records <c>(request, failIfOutdated)</c>.</summary>
    public Task<ServiceResult<ScanOutcome>> ScanAsync(PlayerRequest r, bool failIfOutdated, CancellationToken ct) =>
        Handle((r, failIfOutdated), ScanSample, null, ct);

    public Task<ServiceResult<VerifyOutcome>> VerifyAsync(PlayerRequest r, CancellationToken ct) => Handle(r, VerifySample, null, ct);

    public Task<ServiceResult<QuickstartResult>> RunAsync(QuickstartRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        Handle(r, QuickstartSample, p, ct);

    /// <summary>What <see cref="Load"/> returns: nothing stored by default.</summary>
    public CredentialLoad Stored { get; set; } = CredentialLoad.Failed("none");

    public CredentialLoad Load() => Stored;

    public IReadOnlyList<string> Save(S3Credentials credentials)
    {
        if (SaveThrows is not null) throw SaveThrows;
        SavedCredentials.Add(credentials);
        return [];
    }

    public bool Delete()
    {
        Deletes++;
        return DeleteReturns;
    }

    public string Description => "test store";
}
