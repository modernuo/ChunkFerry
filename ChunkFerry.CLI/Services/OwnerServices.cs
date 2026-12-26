using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Services;

/// <summary>The default <see cref="IOwnerServices"/>: the real services over one credential store.</summary>
public sealed class OwnerServices : IOwnerServices
{
    private readonly SessionCredentialStore _session;

    public OwnerServices(ICredentialStore credentials)
    {
        Credentials = credentials;
        _session = new SessionCredentialStore(credentials);
        Workspace = new WorkspaceService();
        Release = new ReleaseService(_session);
        Keys = new KeyService();
        Player = new PlayerToolsService();
        Quickstart = new QuickstartService(Workspace, Keys, Release);
        Analyze = new AnalyzeService();
    }

    /// <summary>The services over the platform credential chain (environment, then the DPAPI or 0600 file store).</summary>
    public static OwnerServices CreateDefault() => new(CredentialStoreFactory.CreateDefault());

    public IWorkspaceService Workspace { get; }
    public IReleaseService Release { get; }
    public IKeyService Keys { get; }
    public IPlayerToolsService Player { get; }
    public IQuickstartService Quickstart { get; }
    public IAnalyzeService Analyze { get; }
    public ICredentialStore Credentials { get; }

    public void UseSessionCredentials(S3Credentials credentials) => _session.UseForSession(credentials);
}
