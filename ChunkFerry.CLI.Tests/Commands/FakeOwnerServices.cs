using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Tests;

/// <summary>An <see cref="IOwnerServices"/> made of the services a test sets; any other one fails the test when used.</summary>
internal sealed class FakeOwnerServices : IOwnerServices
{
    private readonly IWorkspaceService? _workspace;
    private readonly IReleaseService? _release;
    private readonly IKeyService? _keys;
    private readonly IPlayerToolsService? _player;
    private readonly IQuickstartService? _quickstart;
    private readonly IAnalyzeService? _analyze;
    private readonly ICredentialStore? _credentials;

    public IWorkspaceService Workspace { get => _workspace ?? throw Unset(); init => _workspace = value; }
    public IReleaseService Release { get => _release ?? throw Unset(); init => _release = value; }
    public IKeyService Keys { get => _keys ?? throw Unset(); init => _keys = value; }
    public IPlayerToolsService Player { get => _player ?? throw Unset(); init => _player = value; }
    public IQuickstartService Quickstart { get => _quickstart ?? throw Unset(); init => _quickstart = value; }
    public IAnalyzeService Analyze { get => _analyze ?? throw Unset(); init => _analyze = value; }
    public ICredentialStore Credentials { get => _credentials ?? throw Unset(); init => _credentials = value; }

    public void UseSessionCredentials(S3Credentials credentials) => throw Unset();

    private static InvalidOperationException Unset() => new("The test did not set this service.");
}
