using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// What every owner service operation runs against. <paramref name="Interactive"/> is false for <c>--json</c> and
/// non-TTY runs: services never prompt then, and a missing required input fails with <see cref="ExitCodes.Usage"/>.
/// </summary>
public sealed record OwnerContext(string WorkspacePath, ICredentialStore Credentials, TimeProvider Clock, bool Interactive);
