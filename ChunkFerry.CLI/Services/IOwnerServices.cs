using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Services;

/// <summary>The owner tool's service layer: commands and the TUI call these and nothing else.</summary>
public interface IOwnerServices
{
    IWorkspaceService Workspace { get; }
    IReleaseService Release { get; }
    IKeyService Keys { get; }
    IPlayerToolsService Player { get; }
    IQuickstartService Quickstart { get; }
    IAnalyzeService Analyze { get; }

    /// <summary>The publish credentials <see cref="Release"/> reads; a terminal session may save prompted ones here.</summary>
    ICredentialStore Credentials { get; }

    /// <summary>Makes <see cref="Release"/> use <paramref name="credentials"/> for the rest of this process, without storing them.</summary>
    void UseSessionCredentials(S3Credentials credentials);
}
