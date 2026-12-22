using System.Text.Json;
using PatchSync.CLI.Signing;
using PatchSync.CLI.Storage;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.SDK.Client;
using PatchSync.SDK.Net;
using PatchSync.SDK.Storage;

namespace PatchSync.CLI.Publishing;

/// <summary>One object to upload. <paramref name="SkipIfSameSize"/> is false for objects that must always be rewritten.</summary>
public sealed record UploadItem(
    string LocalPath,
    string RemotePath,
    string ContentType,
    string CacheControl,
    bool SkipIfSameSize = true);

/// <summary>An uploaded or skipped object, with the remote ETag when known.</summary>
public sealed record UploadedObject(UploadItem Item, long Size, string ETag, bool Skipped);

/// <summary>Raised when one object fails; names the remote object. channel.json must not be touched after this.</summary>
public sealed class UploadFailedException(UploadItem item, Exception inner)
    : IOException($"Upload failed for '{item.RemotePath}': {inner.Message}", inner)
{
    public UploadItem Item { get; } = item;
}

/// <summary>The storage operations the plan needs (implemented over <see cref="S3Client"/>; faked in tests).</summary>
public interface IUploadTarget
{
    /// <summary>Remote size and ETag, or null when the object does not exist.</summary>
    Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct);

    Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct);

    /// <summary>Downloads a small remote object (at most <paramref name="maxBytes"/>), or null when absent.</summary>
    Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct);

    Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct);
}

/// <summary>A different build already occupies this version on the remote.</summary>
public sealed class VersionConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// The ordered, resumable upload of one v2 version directory. Shared by the CLI command and the TUI service.
/// Order: bundles, chunks.bin, manifest.json, manifest.json.sig (signed releases); the caller then writes
/// channel.json.sig and channel.json, strictly last.
/// </summary>
public static class ReleaseUploadPlan
{
    public const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    /// <summary>channel.json is the mutable pointer: the CDN must revalidate it on every fetch.</summary>
    public const string ChannelJsonCacheControl = "no-cache";
    /// <summary>
    /// <c>.sig</c> objects revalidate too: a version can be re-signed (key rotation, re-publish) and the new envelope
    /// must reach clients. Any valid signature over the immutable manifest is acceptable, so revalidation is safe.
    /// </summary>
    public const string SignatureCacheControl = "no-cache";
    private const string ManifestSignatureFile = ReleaseLayout.ManifestFileName + SignatureEnvelope.SignatureSuffix;
    private const string Binary = "application/octet-stream";
    private const string Json = "application/json";

    /// <summary>Largest manifest.json read or uploaded: the SDK client's limit (a test pins that they agree).</summary>
    public const long MaxManifestSize = 64L * 1024 * 1024;

    /// <summary>
    /// Lists the objects of <paramref name="versionDirectory"/> in upload order. Only release files are listed
    /// (version.json and other workspace metadata never are). <c>manifest.json.sig</c> is listed only with
    /// <paramref name="includeSignature"/> (the caller produced or verified it in this run), so a leftover signature is
    /// never uploaded; it must then exist.
    /// </summary>
    public static IReadOnlyList<UploadItem> Create(string versionDirectory, string remoteVersionPrefix, bool includeSignature = false)
    {
        var prefix = remoteVersionPrefix.Replace('\\', '/').TrimEnd('/');
        var items = new List<UploadItem>();

        var bundlesDir = Path.Combine(versionDirectory, ReleaseLayout.BundlesDirectory);
        if (Directory.Exists(bundlesDir))
        {
            foreach (var file in Directory.GetFiles(bundlesDir, "*.psb").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                items.Add(new UploadItem(file, $"{prefix}/{ReleaseLayout.BundlesDirectory}/{Path.GetFileName(file)}", Binary, ImmutableCacheControl));
        }

        var chunkTable = Path.Combine(versionDirectory, ReleaseLayout.ChunkTableFileName);
        if (File.Exists(chunkTable))
            items.Add(new UploadItem(chunkTable, $"{prefix}/{ReleaseLayout.ChunkTableFileName}", Binary, ImmutableCacheControl));

        var manifest = Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName);
        if (File.Exists(manifest))
            items.Add(new UploadItem(manifest, $"{prefix}/{ReleaseLayout.ManifestFileName}", Json, ImmutableCacheControl, SkipIfSameSize: false));

        if (includeSignature)
        {
            // Never size-skipped: a P1363 envelope for a different manifest has exactly the same size.
            var signature = manifest + SignatureEnvelope.SignatureSuffix;
            if (!File.Exists(signature))
                throw new InvalidReleaseException($"{ManifestSignatureFile} is missing: {signature}");
            items.Add(new UploadItem(signature, $"{prefix}/{ManifestSignatureFile}", Json, SignatureCacheControl,
                SkipIfSameSize: false));
        }

        return items;
    }

    /// <summary>
    /// Validates the release in <paramref name="versionDirectory"/>, then returns the plan. Throws before anything is
    /// uploaded. Checks: every referenced bundle present with the recorded size; the last segment of
    /// <paramref name="remoteVersionPrefix"/> equals the manifest's version; and the full client-side load
    /// (<see cref="PatchSyncClient.GetReleaseAsync"/> without signature checks: manifest validation, chunks.bin size and
    /// SHA-256, chunk table validation).
    /// </summary>
    public static Task<IReadOnlyList<UploadItem>> CreateValidatedAsync(
        string versionDirectory, string remoteVersionPrefix, CancellationToken ct = default) =>
        CreateValidatedAsync(versionDirectory, remoteVersionPrefix, trustedKeys: null, ct);

    /// <summary>
    /// As <see cref="CreateValidatedAsync(string, string, CancellationToken)"/>; with <paramref name="trustedKeys"/>,
    /// also requires <c>manifest.json.sig</c> to verify over the exact manifest bytes against those keys, and lists it.
    /// </summary>
    public static async Task<IReadOnlyList<UploadItem>> CreateValidatedAsync(
        string versionDirectory, string remoteVersionPrefix, IReadOnlyCollection<TrustedKey>? trustedKeys, CancellationToken ct = default)
    {
        if (trustedKeys is { Count: 0 })
            throw new ArgumentException("At least one trusted key is required to validate a signed release.", nameof(trustedKeys));

        var manifestPath = Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new InvalidReleaseException($"manifest.json not found: {manifestPath}");
        if (new FileInfo(manifestPath).Length > MaxManifestSize)
            throw new InvalidReleaseException("manifest.json is too large.");

        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (trustedKeys is not null)
            VerifySignature(manifestPath, manifestBytes, trustedKeys);

        ReleaseManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestBytes, ReleaseManifestJson.TypeInfo);
        }
        catch (JsonException e)
        {
            throw new InvalidReleaseException($"manifest.json is not valid: {e.Message}");
        }
        if (manifest is null) throw new InvalidReleaseException("manifest.json is empty.");
        ReleaseValidator.Validate(manifest);

        var chunkTable = Path.Combine(versionDirectory, ReleaseLayout.ChunkTableFileName);
        if (!File.Exists(chunkTable))
            throw new InvalidReleaseException($"chunks.bin is missing: {chunkTable}");
        if (new FileInfo(chunkTable).Length != manifest.ChunkTable.Size)
            throw new InvalidReleaseException("chunks.bin size does not match the manifest.");

        foreach (var bundle in manifest.Bundles)
        {
            var path = Path.Combine(versionDirectory, bundle.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                throw new InvalidReleaseException($"Bundle {bundle.Path} referenced by the manifest is missing: {path}");
            if (new FileInfo(path).Length != bundle.Size)
                throw new InvalidReleaseException($"Bundle {bundle.Path} size does not match the manifest.");
        }

        // The remote directory names the version clients will request; the manifest inside must agree.
        var prefix = remoteVersionPrefix.Replace('\\', '/').TrimEnd('/');
        var remoteVersion = prefix[(prefix.LastIndexOf('/') + 1)..];
        if (!string.Equals(remoteVersion, manifest.Version, StringComparison.Ordinal))
            throw new InvalidReleaseException(
                $"Remote path '{prefix}' is for version '{remoteVersion}', but manifest.json is for version '{manifest.Version}'.");

        // Exactly what a client will do with these bytes, so a release that clients would reject is never published.
        // Signatures are checked separately (the plan signs or verifies them); this is the structural load.
        using (var client = new PatchSyncClient(new LocalStorageProvider(versionDirectory),
                   new PatchClientOptions { RequireSignature = false, Retry = new RetryPolicy { MaxAttempts = 1 } }))
            await client.GetReleaseAsync(manifest.Version, versionPrefix: "", ct);

        var plan = Create(versionDirectory, remoteVersionPrefix, includeSignature: trustedKeys is not null);
        var bundleCount = plan.Count(i => i.RemotePath.Contains($"/{ReleaseLayout.BundlesDirectory}/", StringComparison.Ordinal));
        if (bundleCount != manifest.Bundles.Count)
            throw new InvalidReleaseException($"Version directory has {bundleCount} bundle files but the manifest lists {manifest.Bundles.Count}.");
        return plan;
    }

    /// <summary>
    /// The publish entry point shared by CLI and TUI. Signed (<paramref name="signing"/> has keys): signs the local
    /// manifest.json bytes now, replacing any earlier <c>.sig</c>, then validates with the signature checked against
    /// <see cref="SigningKeySet.TrustedKeys"/>. Unsigned: validates without a signature and never lists a local
    /// <c>.sig</c>.
    /// </summary>
    public static Task<IReadOnlyList<UploadItem>> SignAndValidateAsync(
        string versionDirectory, string remoteVersionPrefix, SigningKeySet signing, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(signing);
        if (!signing.IsSigned)
            return CreateValidatedAsync(versionDirectory, remoteVersionPrefix, trustedKeys: null, ct);

        var manifestPath = Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new InvalidReleaseException($"manifest.json not found: {manifestPath}");
        ArtifactSigner.SignFile(manifestPath, signing, add: false);
        return CreateValidatedAsync(versionDirectory, remoteVersionPrefix, signing.TrustedKeys, ct);
    }

    private static void VerifySignature(string manifestPath, byte[] manifestBytes, IReadOnlyCollection<TrustedKey> trustedKeys)
    {
        var signaturePath = manifestPath + SignatureEnvelope.SignatureSuffix;
        if (!File.Exists(signaturePath))
            throw new InvalidReleaseException($"{ManifestSignatureFile} is missing: {signaturePath}");
        if (new FileInfo(signaturePath).Length > SignatureEnvelope.MaxBytes)
            throw new InvalidReleaseException($"{ManifestSignatureFile} is over {SignatureEnvelope.MaxBytes} bytes.");
        try
        {
            SignatureEnvelopeVerifier.Verify(manifestBytes, File.ReadAllBytes(signaturePath), trustedKeys);
        }
        catch (ManifestSignatureException ex)
        {
            throw new InvalidReleaseException(
                $"{ManifestSignatureFile} does not verify against the trusted keys ({ex.Reason}): {ex.Message}");
        }
    }

    /// <summary>
    /// Decides whether this publish may resume what is on the remote. Resume is only allowed for the SAME build:
    /// <list type="bullet">
    /// <item>Remote manifest.json equals the local one: same build, equal-size objects can be skipped.</item>
    /// <item>Remote manifest.json differs: another build occupies this version. Versioned objects are immutable at the CDN
    /// edge (cached up to a year), so re-publishing different content under one version can serve stale data.
    /// Refused with <see cref="VersionConflictException"/> unless <paramref name="force"/> (which re-uploads everything).</item>
    /// <item>Remote manifest.json absent (an aborted upload): objects present may come from a different aborted build,
    /// and an equal size proves nothing (a stale same-size bundle would make every client fail closed, permanently,
    /// since bundles are immutable at the edge). Every object is re-uploaded: no size-skip.</item>
    /// </list>
    /// <c>manifest.json.sig</c> is never compared: signatures may rotate, so a different remote envelope is not a
    /// conflict, and the item is always re-uploaded (it never size-skips).
    /// Returns the plan to execute. With <paramref name="force"/> the remote is not consulted.
    /// </summary>
    public static async Task<IReadOnlyList<UploadItem>> PrepareResumeAsync(
        IReadOnlyList<UploadItem> plan, IUploadTarget target, bool force, CancellationToken ct = default)
    {
        if (force) return plan;
        var manifestItem = plan.FirstOrDefault(i => i.RemotePath.EndsWith("/" + ReleaseLayout.ManifestFileName, StringComparison.Ordinal));
        if (manifestItem is null) return plan;

        var remote = await target.ReadAsync(manifestItem.RemotePath, MaxManifestSize, ct);
        if (remote is null)
            return plan.Select(i => i with { SkipIfSameSize = false }).ToList();

        var local = await File.ReadAllBytesAsync(manifestItem.LocalPath, ct);
        if (!remote.AsSpan().SequenceEqual(local))
            throw new VersionConflictException(
                $"A different build is already published at '{manifestItem.RemotePath}'. Versioned objects are immutable at the CDN edge " +
                "(cached for up to a year), so republishing different content under the same version can serve stale data. " +
                "Publish under a new version number, or pass --force to re-upload everything anyway.");
        return plan;
    }

    /// <summary>Uploads channel.json (always last) with <see cref="ChannelJsonCacheControl"/>. Shared by CLI and TUI.</summary>
    public static Task PublishChannelJsonAsync(IUploadTarget target, string remotePath, string json, CancellationToken ct = default) =>
        PublishChannelJsonAsync(target, remotePath, System.Text.Encoding.UTF8.GetBytes(json), signature: null, ct);

    /// <summary>
    /// Uploads <paramref name="json"/> as channel.json, the exact bytes that were signed. With a
    /// <paramref name="signature"/> envelope, channel.json.sig goes first, so channel.json stays the last object
    /// written. Between the two uploads a client can see the old channel.json with the new signature (the client
    /// re-fetches both once on a mismatch). A failed signature upload changes nothing; a failed channel.json upload after
    /// it leaves a mismatched pair until publish is re-run.
    /// </summary>
    public static async Task PublishChannelJsonAsync(
        IUploadTarget target, string remotePath, byte[] json, byte[]? signature, CancellationToken ct = default)
    {
        if (signature is not null)
            await target.UploadBytesAsync(remotePath + SignatureEnvelope.SignatureSuffix, signature, Json, SignatureCacheControl, ct);
        await target.UploadBytesAsync(remotePath, json, Json, ChannelJsonCacheControl, ct);
    }

    /// <summary>
    /// Uploads <paramref name="plan"/> strictly in order, stopping at the first failure (as <see cref="UploadFailedException"/>).
    /// Objects already present with an equal size are skipped unless <paramref name="force"/> or the item opts out.
    /// </summary>
    public static async Task<IReadOnlyList<UploadedObject>> ExecuteAsync(
        IReadOnlyList<UploadItem> plan,
        IUploadTarget target,
        bool force,
        Action<UploadItem>? onStarted = null,
        Action<UploadedObject>? onCompleted = null,
        Func<UploadItem, IProgress<UploadProgress>?>? progressFor = null,
        CancellationToken ct = default)
    {
        var results = new List<UploadedObject>(plan.Count);
        foreach (var item in plan)
        {
            ct.ThrowIfCancellationRequested();
            onStarted?.Invoke(item);
            try
            {
                var localSize = new FileInfo(item.LocalPath).Length;
                UploadedObject result;
                var existing = !force && item.SkipIfSameSize ? await target.StatAsync(item.RemotePath, ct) : null;
                if (existing is { } e && e.Size == localSize)
                {
                    result = new UploadedObject(item, localSize, e.ETag, Skipped: true);
                }
                else
                {
                    await target.UploadAsync(item, progressFor?.Invoke(item), ct);
                    var after = await target.StatAsync(item.RemotePath, ct);
                    if (after is { } a && a.Size != localSize)
                        throw new IOException($"remote size {a.Size} differs from local size {localSize}");
                    result = new UploadedObject(item, localSize, after?.ETag ?? "", Skipped: false);
                }
                results.Add(result);
                onCompleted?.Invoke(result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new UploadFailedException(item, ex);
            }
        }
        return results;
    }

    /// <summary><see cref="IUploadTarget"/> over an S3-compatible bucket.</summary>
    public sealed class S3Target(S3Client client) : IUploadTarget
    {
        public async Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct)
        {
            var info = await client.GetObjectInfoAsync(remotePath, ct);
            return info is null ? null : (info.Size, info.ETag);
        }

        public Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct) =>
            client.UploadFileAsync(item.LocalPath, item.RemotePath, item.ContentType, progress, ct, item.CacheControl);

        public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) =>
            client.GetObjectBytesAsync(remotePath, maxBytes, ct);

        public async Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
        {
            using var stream = new MemoryStream(data);
            await client.UploadStreamAsync(stream, remotePath, contentType, ct, cacheControl);
        }
    }
}
