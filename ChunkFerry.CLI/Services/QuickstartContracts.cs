namespace ChunkFerry.CLI.Services;

/// <summary>
/// The first-run quickstart: an empty folder to a signed, published channel in one call (init, keygen, build, publish).
/// </summary>
public interface IQuickstartService
{
    Task<ServiceResult<QuickstartResult>> RunAsync(QuickstartRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);
}

/// <summary>
/// Makes <paramref name="WorkspaceFolder"/> a workspace (or reuses the one there), creates a signing key unless one
/// exists, builds <paramref name="SourceFolder"/> as <paramref name="Version"/> of <paramref name="Channel"/> and
/// publishes it to <paramref name="Target"/>. Every step is idempotent, so re-running after a failure resumes at the
/// failed step; nothing existing is overwritten.
/// </summary>
/// <param name="SourceFolder">The game files. May be the workspace folder itself: the workspace's own files and keys are never released.</param>
/// <param name="Target">Where to publish: a workspace publish profile or <c>dir:&lt;path&gt;</c>.</param>
/// <param name="Version">Null or empty: <see cref="QuickstartService.DefaultVersion"/>.</param>
/// <param name="Channel">Null or empty: <see cref="QuickstartService.DefaultChannel"/>.</param>
/// <param name="KeyPath">
/// The private signing key file; relative paths are relative to the workspace folder. Null: <c>chunkferry-signing.key</c>
/// in the workspace folder, created if missing. A key file named here must exist. An existing key is reused, never
/// overwritten.
/// </param>
public sealed record QuickstartRequest(
    string WorkspaceFolder,
    string SourceFolder,
    PublishTarget Target,
    string? Version = null,
    string? Channel = null,
    string? KeyPath = null);

/// <summary>What the owner hands to the launcher: the public key and the channel URL.</summary>
/// <param name="KeyPath">The private key: back it up, never upload it.</param>
/// <param name="PublicKeyBase64">The public key as base64 SubjectPublicKeyInfo DER (what launchers trust).</param>
/// <param name="ChannelUrl">The channel root players read (<c>channel.json</c> and <c>versions/</c>); a <c>file://</c> URI for a folder target.</param>
/// <param name="LauncherSnippet">Copy-paste C# that configures <c>ChunkFerryClient</c> with this key and channel.</param>
/// <param name="KeyReused">The key already existed (an earlier run); it was not regenerated.</param>
/// <param name="BuildReused">The version was already built (an earlier run); it was not rebuilt.</param>
public sealed record QuickstartResult(
    string WorkspacePath,
    string KeyId,
    string KeyPath,
    string PublicKeyBase64,
    string ChannelUrl,
    string LauncherSnippet,
    string Channel,
    string Version,
    bool KeyReused,
    bool BuildReused);
