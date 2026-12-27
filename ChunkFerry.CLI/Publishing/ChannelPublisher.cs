using System.Security.Cryptography;
using System.Text.Json;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;

namespace ChunkFerry.CLI.Publishing;

/// <summary>
/// The remote layout of a channel and its <c>channel.json</c> pointer: where a channel's objects live, the exact
/// channel.json bytes for a version, and their signed upload.
/// </summary>
public static class ChannelPublisher
{
    public const string ChannelJsonFileName = "channel.json";

    /// <summary>Warning code: the release is not signed.</summary>
    public const string UnsignedCode = "signing.unsigned";

    /// <summary>Warning code: a <c>manifest.json.zst.sig</c> in the version folder was not produced by this publish and is ignored.</summary>
    public const string StaleSignatureCode = "signing.staleSignatureIgnored";

    /// <summary>
    /// The channel's folder on the remote, without leading or trailing '/': the channel's <c>publish.prefix</c> (init writes
    /// <c>beta/</c>), else the channel id. An explicit empty or "/" prefix is the bucket root.
    /// </summary>
    public static string RemotePrefix(string channelId, ChannelConfig channel) =>
        channel.Publish?.Prefix is { } prefix ? prefix.Replace('\\', '/').Trim('/') : channelId;

    /// <summary>Joins remote path segments with single '/' separators, skipping an empty prefix.</summary>
    public static string Join(string prefix, string path) => prefix.Length == 0 ? path : $"{prefix}/{path}";

    /// <summary>The remote folder of one version: <c>{prefix}/versions/{version}</c>.</summary>
    public static string VersionPath(string channelPrefix, string version) => Join(channelPrefix, $"versions/{version}");

    /// <summary>One line of the signing report: <see cref="Lead"/> is highlighted, <see cref="Rest"/> follows it.</summary>
    /// <param name="Code">The warning code when <see cref="Warning"/>.</param>
    public readonly record struct SigningNotice(bool Warning, string Lead, string Rest, string? Code = null)
    {
        public override string ToString() => Lead + Rest;
    }

    /// <summary>
    /// What publish reports after signing: the key ids that signed, or an unsigned-release warning (plus a note when a
    /// stale local manifest.json.zst.sig is ignored). Shared by CLI and TUI so both say the same thing.
    /// </summary>
    public static IReadOnlyList<SigningNotice> DescribeSigning(SigningKeySet signing, string versionPath)
    {
        if (signing.IsSigned)
            return [new SigningNotice(false, "Signed by:", " " + string.Join(", ", signing.KeyIds))];

        var notices = new List<SigningNotice>
        {
            new(true, "Unsigned release:", " no signing key is configured, so no .sig files are uploaded.", UnsignedCode),
        };
        if (File.Exists(Path.Combine(versionPath, ReleaseLayout.ManifestFileName + SignatureEnvelope.SignatureSuffix)))
            notices.Add(new SigningNotice(true, "Ignoring the local manifest.json.zst.sig", " (it was not produced by this publish).",
                StaleSignatureCode));
        return notices;
    }

    /// <summary>
    /// The channel.json bytes that make <paramref name="version"/> current: it becomes current and the only available
    /// entry, with <c>publishedAt</c> and <c>updatedAt</c> = <paramref name="now"/>. Serialized once, so the signed bytes
    /// and the uploaded bytes are the same array.
    /// </summary>
    /// <param name="manifestSha256">Lowercase hex SHA-256 of the version's exact manifest.json.zst bytes.</param>
    /// <param name="sequence">This write's sequence: higher than every earlier channel.json of the channel.</param>
    /// <param name="size">The release's total file size (informational).</param>
    /// <param name="fileCount">The release's file count (informational).</param>
    /// <param name="updates">The release's update packs.</param>
    /// <param name="requires">The release manifest's <see cref="ReleaseManifest.Requires"/>.</param>
    public static byte[] BuildChannelJsonBytes(string channelId, string version, string manifestSha256, long sequence,
        long size, int fileCount, DateTime now, ReleaseUpdates? updates = null, IReadOnlyList<string>? requires = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        ChannelVersionInfo Info() => new()
        {
            Version = version,
            ManifestUrl = ReleaseLayout.VersionPrefix(version) + ReleaseLayout.ManifestFileName,
            ManifestSha256 = manifestSha256,
            PublishedAt = now,
            Size = size,
            FileCount = fileCount
        };

        var current = Info();
        current.ReleaseSha256 = updates?.ReleaseSha256;
        if (updates is { Packs.Count: > 0 })
            current.Updates = [.. updates.Packs.Select(p => new ChannelUpdatePack { From = p.From, Size = p.IndexSize, Sha256 = p.IndexSha256 })];

        if (requires is { Count: > 0 }) current.Requires = [.. requires];

        var channelJson = new ChannelJson
        {
            ChannelId = channelId,
            Sequence = sequence,
            Current = current,
            UpdatedAt = now,
            Available = [Info()]
        };
        return JsonSerializer.SerializeToUtf8Bytes(channelJson, WorkspaceJsonContext.Default.ChannelJson);
    }

    /// <summary>
    /// How far the target's sequence may be above the workspace's record. Anyone who can write to the bucket can change it, and
    /// clients refuse a lower one for good, so one change can use up only a small part of the numbers.
    /// </summary>
    internal const long MaxSequenceJump = 1_000_000;

    /// <summary>Lowercase hex SHA-256 of manifest bytes, as channel.json records it.</summary>
    public static string ManifestSha256(ReadOnlySpan<byte> manifestBytes) => Convert.ToHexStringLower(SHA256.HashData(manifestBytes));

    /// <summary>
    /// The sequence of a channel.json, or 0 when there is none or it names none. A damaged file is treated as absent: the
    /// local record still keeps the sequence increasing.
    /// </summary>
    private static long ReadSequence(byte[]? bytes)
    {
        if (bytes is null) return 0;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("sequence", out var value) && value.ValueKind == JsonValueKind.Number
                   && value.TryGetInt64(out var sequence) && sequence > 0
                ? sequence
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// <paramref name="envelope"/> plus the signatures now on the target that verify over <paramref name="current"/>, the
    /// channel.json it is about to replace. The .sig is uploaded first: if the publish stops there, clients still accept the
    /// old file. The old entries stay until the next write, which keeps only those of the file it replaces.
    /// </summary>
    private static async Task<byte[]> WithCurrentSignaturesAsync(IUploadTarget target, string channelJsonPath, byte[] current,
        byte[] envelope, SigningKeySet signing, CancellationToken ct)
    {
        var path = channelJsonPath + SignatureEnvelope.SignatureSuffix;
        // Reading a larger file fails, and a damaged .sig must not block the publish that repairs it.
        if (await target.StatAsync(path, ct) is not { Size: <= SignatureEnvelope.MaxBytes }) return envelope;
        if (await target.ReadAsync(path, SignatureEnvelope.MaxBytes, ct) is not { } existing) return envelope;
        IReadOnlyList<SignatureEntry> old;
        try
        {
            old = SignatureEnvelope.Parse(existing);
        }
        catch (ManifestSignatureException)
        {
            return envelope;
        }

        var entries = SignatureEnvelope.Parse(envelope).ToList();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        TrustedKey[] trusted = [.. signing.TrustedKeys, .. signing.Select(k => k.PublicKey)];
        foreach (var entry in old)
        {
            if (entries.Count == SignatureEnvelope.MaxEntries) break;
            if (!kept.Contains(entry.KeyId) && Verifies(entry))
            {
                kept.Add(entry.KeyId);
                entries.Add(entry);
            }
        }
        return SignatureEnvelope.Serialize(entries);

        bool Verifies(SignatureEntry entry)
        {
            // Base64 may hold any amount of white space; ours has none.
            if (entry.Sig.Length > 100) return false;
            try
            {
                SignatureEnvelopeVerifier.Verify(current, SignatureEnvelope.Serialize([entry]), trusted);
                return true;
            }
            catch (ManifestSignatureException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Writes the channel.json that makes <paramref name="version"/> current, with a sequence above both the target's
    /// current file and <paramref name="lastSequence"/> (the workspace's record, which covers a target whose
    /// channel.json was deleted). Signs those exact bytes when keys are configured and uploads .sig then channel.json.
    /// </summary>
    /// <returns>The sequence written.</returns>
    /// <exception cref="IOException">The target's sequence is too far above <paramref name="lastSequence"/>.</exception>
    public static async Task<long> UpdateChannelJsonAsync(
        IUploadTarget target,
        string channelId,
        string channelPrefix,
        string version,
        string manifestSha256,
        long lastSequence,
        long size,
        int fileCount,
        IReadOnlyList<string>? requires,
        SigningKeySet signing,
        DateTime now,
        ReleaseUpdates? updates = null,
        CancellationToken ct = default)
    {
        var path = Join(channelPrefix, ChannelJsonFileName);
        var current = await target.ReadAsync(path, ChunkFerryClient.MaxChannelFileBytes, ct);
        var remote = ReadSequence(current);
        if (remote > lastSequence && remote - lastSequence > MaxSequenceJump)
            throw new IOException($"{path} on the remote has sequence {remote}, far above this workspace's {lastSequence}, which cannot be right. Check who can write to the "
                + "bucket, then delete that file and publish again.");
        var sequence = Math.Max(remote, lastSequence) + 1;
        var json = BuildChannelJsonBytes(channelId, version, manifestSha256, sequence, size, fileCount, now, updates, requires);
        var signature = signing.IsSigned ? ArtifactSigner.SignBytes(json, signing) : null;
        if (signature is not null && current is not null)
            signature = await WithCurrentSignaturesAsync(target, path, current, signature, signing, ct);
        await ReleaseUploadPlan.PublishChannelJsonAsync(target, path, json, signature, ct);
        return sequence;
    }
}
