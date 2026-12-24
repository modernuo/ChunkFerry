using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;

namespace ChunkFerry.SDK.Release;

/// <summary>What a verifier sees: the exact bytes of <c>manifest.json.zst</c> as served, before any parsing.</summary>
public sealed record ManifestVerificationContext(string ManifestPath, ReadOnlyMemory<byte> ManifestBytes, IStorageProvider Storage);

/// <summary>
/// Checks the raw <c>manifest.json.zst</c> bytes before they are deserialized. Throw
/// <see cref="ManifestVerificationException"/> to reject the release.
/// </summary>
public interface IManifestVerifier
{
    ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct);
}

/// <summary>
/// Marks a verifier whose successful return proves the bytes were signed by a trusted key. Only releases loaded through
/// such a verifier are <see cref="LoadedRelease.Authenticated"/>; when signatures are required, the client (and the engine
/// it drives) refuse any other release. <see cref="UnsignedManifestVerifier"/> does not implement it.
/// </summary>
/// <remarks>
/// Implementations must throw from <see cref="IManifestVerifier.VerifyAsync"/> unless
/// <see cref="ManifestVerificationContext.ManifestBytes"/> were cryptographically verified against a trusted key.
/// Returning normally marks the release authenticated; an implementation that returns without such a check turns
/// signature enforcement off.
/// </remarks>
public interface IAuthenticatingManifestVerifier : IManifestVerifier;

/// <summary>Accepts every manifest. Provides no authenticity; signature verification is a separate verifier.</summary>
public sealed class UnsignedManifestVerifier : IManifestVerifier
{
    public static UnsignedManifestVerifier Instance { get; } = new();

    private UnsignedManifestVerifier() { }

    public ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct) => ValueTask.CompletedTask;
}
