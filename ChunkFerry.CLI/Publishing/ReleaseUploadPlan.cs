using System.Security.Cryptography;
using System.Text.Json;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Publishing;

/// <summary>One object to upload. <paramref name="SkipIfSameSize"/> is false for objects that must always be rewritten.</summary>
/// <param name="Existing">The object already on the remote that makes this upload unnecessary, when that is known.</param>
/// <param name="CopyFrom">An object on the remote that should have the same content: it is copied when the target can do that.</param>
public sealed record UploadItem(
    string LocalPath,
    string RemotePath,
    string ContentType,
    string CacheControl,
    bool SkipIfSameSize = true,
    (long Size, string ETag)? Existing = null,
    string? CopyFrom = null);

/// <summary>An uploaded, copied or skipped object, with the remote ETag when known.</summary>
public sealed record UploadedObject(UploadItem Item, long Size, string ETag, bool Skipped, bool Copied = false);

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

    /// <summary>Whether <see cref="CopyAsync"/> works; without it every object is uploaded.</summary>
    bool CanCopy => false;

    /// <summary>Copies <paramref name="fromPath"/> on the remote to the item's path, with the item's headers.</summary>
    Task CopyAsync(string fromPath, UploadItem item, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A different build already occupies this version on the remote.</summary>
public sealed class VersionConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// The ordered, resumable upload of one version directory, shared by CLI and TUI. Order: bundles, chunks.bin.zst,
/// update packs, manifest.json.zst, manifest.json.zst.sig (signed releases); the caller then writes channel.json.sig and channel.json last.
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

    /// <summary>Largest manifest.json.zst read or uploaded: the SDK client's limit (a test pins that they agree).</summary>
    public const long MaxManifestSize = ReleaseMetadata.MaxManifestSize;

    /// <summary>
    /// Lists the objects of <paramref name="versionDirectory"/> in upload order. Only release files are listed
    /// (version.json and other workspace metadata never are). <c>manifest.json.zst.sig</c> is listed only with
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
            foreach (var file in Directory.GetFiles(bundlesDir, "*.cfb").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                items.Add(new UploadItem(file, $"{prefix}/{ReleaseLayout.BundlesDirectory}/{Path.GetFileName(file)}", Binary, ImmutableCacheControl));
        }

        var chunkTable = Path.Combine(versionDirectory, ReleaseLayout.ChunkTableFileName);
        if (File.Exists(chunkTable))
            items.Add(new UploadItem(chunkTable, $"{prefix}/{ReleaseLayout.ChunkTableFileName}", Binary, ImmutableCacheControl));

        var manifest = Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName);
        if (File.Exists(manifest))
            items.Add(new UploadItem(manifest, $"{prefix}/{ReleaseLayout.ManifestFileName}", Binary, ImmutableCacheControl, SkipIfSameSize: false));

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
    /// (<see cref="ChunkFerryClient.GetReleaseAsync"/> without signature checks: manifest validation, chunks.bin.zst size and
    /// SHA-256, chunk table validation).
    /// </summary>
    public static Task<IReadOnlyList<UploadItem>> CreateValidatedAsync(
        string versionDirectory, string remoteVersionPrefix, CancellationToken ct = default) =>
        CreateValidatedAsync(versionDirectory, remoteVersionPrefix, trustedKeys: null, ct);

    /// <summary>
    /// As <see cref="CreateValidatedAsync(string, string, CancellationToken)"/>; with <paramref name="trustedKeys"/>,
    /// also requires <c>manifest.json.zst.sig</c> to verify over the exact manifest bytes against those keys, and lists it.
    /// </summary>
    public static async Task<IReadOnlyList<UploadItem>> CreateValidatedAsync(
        string versionDirectory, string remoteVersionPrefix, IReadOnlyCollection<TrustedKey>? trustedKeys, CancellationToken ct = default)
    {
        if (trustedKeys is { Count: 0 })
            throw new ArgumentException("At least one trusted key is required to validate a signed release.", nameof(trustedKeys));

        var manifestPath = Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new InvalidReleaseException($"manifest.json.zst not found: {manifestPath}");
        if (new FileInfo(manifestPath).Length > MaxManifestSize)
            throw new InvalidReleaseException("manifest.json.zst is too large.");

        var manifestBytes = File.ReadAllBytes(manifestPath);
        if (trustedKeys is not null)
            VerifySignature(manifestPath, manifestBytes, trustedKeys);

        var manifest = ReleaseMetadata.DecodeManifest(manifestBytes);
        ReleaseValidator.Validate(manifest);

        var chunkTable = Path.Combine(versionDirectory, ReleaseLayout.ChunkTableFileName);
        if (!File.Exists(chunkTable))
            throw new InvalidReleaseException($"chunks.bin.zst is missing: {chunkTable}");
        if (new FileInfo(chunkTable).Length != manifest.ChunkTable.Size)
            throw new InvalidReleaseException("chunks.bin.zst size does not match the manifest.");

        foreach (var bundle in manifest.Bundles)
        {
            if (bundle.Version is not null)
                throw new InvalidReleaseException(
                    $"Bundle {bundle.Path} belongs to version '{bundle.Version}': this version of the tool cannot publish a release that shares bundles.");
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
                $"Remote path '{prefix}' is for version '{remoteVersion}', but manifest.json.zst is for version '{manifest.Version}'.");

        // Exactly what a client will do with these bytes, so a release that clients would reject is never published.
        // Signatures are checked separately (the plan signs or verifies them); this is the structural load.
        using (var client = new ChunkFerryClient(new LocalStorageProvider(versionDirectory),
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
    /// manifest.json.zst bytes now, replacing any earlier <c>.sig</c>, then validates with the signature checked against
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
            throw new InvalidReleaseException($"manifest.json.zst not found: {manifestPath}");
        ArtifactSigner.SignFile(manifestPath, signing, add: false);
        return CreateValidatedAsync(versionDirectory, remoteVersionPrefix, signing.TrustedKeys, ct);
    }

    /// <summary>
    /// <paramref name="plan"/> with the files of <paramref name="packs"/> before the manifest. An index is never skipped by
    /// size, since channel.json pins its content.
    /// </summary>
    internal static IReadOnlyList<UploadItem> WithUpdatePacks(IReadOnlyList<UploadItem> plan, string versionDirectory,
        string remoteVersionPrefix, IReadOnlyList<SDK.Release.UpdatePack> packs)
    {
        if (packs.Count == 0) return plan;
        var prefix = remoteVersionPrefix.Replace('\\', '/').TrimEnd('/');
        var result = plan.ToList();
        var at = result.FindIndex(i => i.RemotePath == $"{prefix}/{ReleaseLayout.ManifestFileName}");
        UploadItem Item(string path, bool skip) => new(Path.Combine(versionDirectory, path.Replace('/', Path.DirectorySeparatorChar)),
            $"{prefix}/{path}", Binary, ImmutableCacheControl, skip);
        foreach (var pack in packs)
        {
            if (pack.DataPath is not null) result.Insert(at++, Item(pack.DataPath, skip: true));
            result.Insert(at++, Item(pack.IndexPath, skip: false));
        }
        return result;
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
    /// <item>Remote manifest.json.zst equals the local one: same build, equal-size objects can be skipped. The bundles the
    /// remote has get their <see cref="UploadItem.Existing"/>, so <see cref="VerifyBundlesAsync"/> need not read them.</item>
    /// <item>Remote manifest.json.zst differs: another build occupies this version. Versioned objects are immutable at the CDN
    /// edge (cached up to a year), so re-publishing different content under one version can serve stale data.
    /// Refused with <see cref="VersionConflictException"/> unless <paramref name="force"/> (which re-uploads everything).</item>
    /// <item>Remote manifest.json.zst absent (an aborted upload): objects present may come from a different aborted build,
    /// and an equal size proves nothing (a stale same-size bundle would make every client fail closed, permanently,
    /// since bundles are immutable at the edge). Every object is re-uploaded: no size-skip.</item>
    /// </list>
    /// <c>manifest.json.zst.sig</c> is never compared: signatures may rotate, so a different remote envelope is not a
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

        var result = new List<UploadItem>(plan.Count);
        foreach (var item in plan)
            result.Add(IsBundle(item) && await target.StatAsync(item.RemotePath, ct) is { } existing
                       && existing.Size == new FileInfo(item.LocalPath).Length
                ? item with { Existing = existing }
                : item);
        return result;
    }

    /// <summary><paramref name="plan"/> with its bundles copied from the version at <paramref name="sourceVersionPrefix"/>.</summary>
    internal static IReadOnlyList<UploadItem> WithCopySource(IReadOnlyList<UploadItem> plan, string sourceVersionPrefix) =>
        [.. plan.Select(i => IsBundle(i)
            ? i with { CopyFrom = $"{sourceVersionPrefix}/{ReleaseLayout.BundlesDirectory}/{Path.GetFileName(i.LocalPath)}" }
            : i)];

    private static bool IsBundle(UploadItem item) =>
        item.RemotePath.EndsWith($"/{ReleaseLayout.BundlesDirectory}/{Path.GetFileName(item.LocalPath)}", StringComparison.Ordinal);

    /// <summary>
    /// Reads the bundles of <paramref name="plan"/> that will be uploaded and checks every chunk in them, so a file damaged
    /// on this disk never reaches the CDN, where it would be cached as immutable. Holds one chunk per thread.
    /// </summary>
    /// <param name="progress">Bytes checked and bytes to check, after each bundle.</param>
    /// <exception cref="InvalidReleaseException">A bundle is damaged.</exception>
    public static async Task VerifyBundlesAsync(IReadOnlyList<UploadItem> plan, string versionDirectory,
        Action<long, long>? progress = null, CancellationToken ct = default)
    {
        var upload = plan.Where(i => i.Existing is null && IsBundle(i)).ToDictionary(i => Path.GetFileName(i.LocalPath), StringComparer.Ordinal);
        if (upload.Count == 0) return;

        var manifest = ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(Path.Combine(versionDirectory, ReleaseLayout.ManifestFileName), ct));
        var chunks = ReleaseMetadata.DecodeChunkTable(await File.ReadAllBytesAsync(Path.Combine(versionDirectory, ReleaseLayout.ChunkTableFileName), ct),
            manifest.ChunkTable, manifest.Files.Count).Chunks;
        var bundles = manifest.Bundles
            .Select((bundle, index) => (Bundle: bundle, Index: index, Item: upload.GetValueOrDefault(Path.GetFileName(bundle.Path)), Chunks: new List<int>()))
            .ToArray();
        for (var i = 0; i < chunks.Count; i++)
            if (bundles[chunks[i].Bundle].Item is not null)
                bundles[chunks[i].Bundle].Chunks.Add(i);

        var toCheck = bundles.Where(b => b.Item is not null).ToList();
        var total = toCheck.Sum(b => b.Bundle.Size);
        long done = 0;
        var gate = new Lock();
        progress?.Invoke(0, total);
        await Parallel.ForEachAsync(toCheck, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
            async (b, token) =>
            {
                await VerifyBundleAsync(b.Item!.LocalPath, b.Bundle.Path, chunks, b.Chunks, token);
                lock (gate) progress?.Invoke(done += b.Bundle.Size, total);
            });
    }

    private static async Task VerifyBundleAsync(string file, string name, IReadOnlyList<ChunkRecord> chunks, List<int> indexes, CancellationToken ct)
    {
        if (indexes.Count == 0) return;
        var frame = new byte[indexes.Max(i => chunks[i].CompressedLength)];
        var data = new byte[indexes.Max(i => chunks[i].Length)];
        using var handle = File.OpenHandle(file, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        foreach (var index in indexes)
        {
            var chunk = chunks[index];
            for (var read = 0; read < chunk.CompressedLength;)
            {
                var n = await RandomAccess.ReadAsync(handle, frame.AsMemory(read, chunk.CompressedLength - read), chunk.Offset + read, ct);
                if (n == 0) throw new InvalidReleaseException($"Bundle {name} is damaged: it is too short ({file}).");
                read += n;
            }
            try
            {
                ChunkCodec.DecodeAndVerify(chunk, index, frame.AsSpan(0, chunk.CompressedLength), data.AsSpan(0, chunk.Length));
            }
            catch (Exception ex) when (ex is InvalidDataException or ChunkIntegrityException)
            {
                throw new InvalidReleaseException($"Bundle {name} is damaged: {ex.Message} ({file})");
            }
        }
    }

    /// <summary>Uploads channel.json (always last) with <see cref="ChannelJsonCacheControl"/>. Shared by CLI and TUI.</summary>
    public static Task PublishChannelJsonAsync(IUploadTarget target, string remotePath, string json, CancellationToken ct = default) =>
        PublishChannelJsonAsync(target, remotePath, System.Text.Encoding.UTF8.GetBytes(json), signature: null, ct);

    /// <summary>
    /// Uploads <paramref name="json"/> as channel.json, the exact bytes that were signed. With a
    /// <paramref name="signature"/> envelope, channel.json.sig goes first, so channel.json stays the last object
    /// written. Between the two uploads, or when the second one fails, clients see the old channel.json with the new
    /// envelope: <see cref="ChannelPublisher"/> keeps the old file's signatures in it, so they still accept it.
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
    /// <param name="onCopyFailed">An object could not be copied on the remote (and why); it is uploaded instead.</param>
    public static async Task<IReadOnlyList<UploadedObject>> ExecuteAsync(
        IReadOnlyList<UploadItem> plan,
        IUploadTarget target,
        bool force,
        Action<UploadItem>? onStarted = null,
        Action<UploadedObject>? onCompleted = null,
        Func<UploadItem, IProgress<UploadProgress>?>? progressFor = null,
        Action<UploadItem, string>? onCopyFailed = null,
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
                var existing = !force && item.SkipIfSameSize ? item.Existing ?? await target.StatAsync(item.RemotePath, ct) : null;
                if (existing is { } e && e.Size == localSize)
                {
                    result = new UploadedObject(item, localSize, e.ETag, Skipped: true);
                }
                else if (!force && item.CopyFrom is not null && target.CanCopy
                         && await TryCopyAsync(item, localSize, target, onCopyFailed, ct) is { } etag)
                {
                    result = new UploadedObject(item, localSize, etag, Skipped: false, Copied: true);
                }
                else
                {
                    await target.UploadAsync(item, progressFor?.Invoke(item), ct);
                    var after = await target.StatAsync(item.RemotePath, ct);
                    if (after is not { } a)
                        throw new IOException("the file is not on the remote after its upload");
                    if (a.Size != localSize)
                        throw new IOException($"remote size {a.Size} differs from local size {localSize}");
                    result = new UploadedObject(item, localSize, a.ETag, Skipped: false);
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

    /// <summary>The ETag of the copy, or null when the object must be uploaded.</summary>
    private static async Task<string?> TryCopyAsync(UploadItem item, long localSize, IUploadTarget target,
        Action<UploadItem, string>? onFailed, CancellationToken ct)
    {
        try
        {
            string problem;
            if (await target.StatAsync(item.CopyFrom!, ct) is not { } source) problem = "it is not on the remote any more";
            else if (source.Size != localSize || !await MatchesAsync(source.ETag, item.LocalPath, ct)) problem = "the copy on the remote is damaged";
            else
            {
                await target.CopyAsync(item.CopyFrom!, item, ct);
                if (await target.StatAsync(item.RemotePath, ct) is { } copy && copy.Size == localSize) return copy.ETag;
                problem = "the remote did not copy all of it";
            }
            onFailed?.Invoke(item, problem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            onFailed?.Invoke(item, ex.Message);
        }
        return null;
    }

    /// <summary>False when the ETag is an MD5 (not so for a multipart upload) and not that of the local file.</summary>
    private static async Task<bool> MatchesAsync(string etag, string localPath, CancellationToken ct)
    {
        if (etag.Length != 32 || !etag.All(char.IsAsciiHexDigit)) return true;
        await using var file = File.OpenRead(localPath);
        return string.Equals(etag, Convert.ToHexString(await MD5.HashDataAsync(file, ct)), StringComparison.OrdinalIgnoreCase);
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

        public bool CanCopy => true;

        public Task CopyAsync(string fromPath, UploadItem item, CancellationToken ct) =>
            client.CopyObjectAsync(fromPath, item.RemotePath, item.ContentType, item.CacheControl, ct);

        public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) =>
            client.GetObjectBytesAsync(remotePath, maxBytes, ct);

        public async Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
        {
            using var stream = new MemoryStream(data);
            await client.UploadStreamAsync(stream, remotePath, contentType, ct, cacheControl);
        }
    }
}
