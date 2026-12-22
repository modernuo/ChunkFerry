using System.Text.Json;
using PatchSync.CLI.Cdn;
using PatchSync.CLI.Signing;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;

namespace PatchSync.CLI.Publishing;

/// <summary>
/// The remote layout of a channel and its <c>channel.json</c> pointer: where a channel's objects live, the exact
/// channel.json bytes for a version, and their signed upload. Shared by publish and rollback.
/// </summary>
public static class ChannelPublisher
{
    public const string ChannelJsonFileName = "channel.json";

    /// <summary>Warning code: the release is not signed.</summary>
    public const string UnsignedCode = "signing.unsigned";

    /// <summary>Warning code: a <c>manifest.json.sig</c> in the version folder was not produced by this publish and is ignored.</summary>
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
    /// stale local manifest.json.sig is ignored). Shared by CLI and TUI so both say the same thing.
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
            notices.Add(new SigningNotice(true, "Ignoring the local manifest.json.sig", " (it was not produced by this publish).",
                StaleSignatureCode));
        return notices;
    }

    /// <summary>
    /// The channel.json bytes that make <paramref name="version"/> current: it becomes current and the only available
    /// entry, with <c>publishedAt</c> and <c>updatedAt</c> = <paramref name="now"/>. Serialized once, so the signed bytes
    /// and the uploaded bytes are the same array.
    /// </summary>
    public static byte[] BuildChannelJsonBytes(string channelId, string version, VersionMetadata versionMetadata, DateTime now) =>
        BuildChannelJsonBytes(channelId, version, versionMetadata.Input.TotalSize, versionMetadata.Input.FileCount, now);

    /// <inheritdoc cref="BuildChannelJsonBytes(string, string, VersionMetadata, DateTime)"/>
    /// <param name="size">The release's total file size (informational).</param>
    /// <param name="fileCount">The release's file count (informational).</param>
    public static byte[] BuildChannelJsonBytes(string channelId, string version, long size, int fileCount, DateTime now)
    {
        var versionInfo = new ChannelVersionInfo
        {
            Version = version,
            ManifestUrl = $"versions/{version}/manifest.json",
            PublishedAt = now,
            Size = size,
            FileCount = fileCount
        };

        var channelJson = new ChannelJson
        {
            ChannelId = channelId,
            Current = versionInfo,
            UpdatedAt = now,
            Available = [versionInfo]
        };
        return JsonSerializer.SerializeToUtf8Bytes(channelJson, WorkspaceJsonContext.Default.ChannelJson);
    }

    /// <summary>Builds channel.json, signs those exact bytes when keys are configured, and uploads .sig then channel.json.</summary>
    public static Task UpdateChannelJsonAsync(
        IUploadTarget target,
        string channelId,
        string channelPrefix,
        string version,
        VersionMetadata versionMetadata,
        SigningKeySet signing,
        DateTime now,
        CancellationToken ct = default) =>
        UpdateChannelJsonAsync(target, channelId, channelPrefix, version, versionMetadata.Input.TotalSize,
            versionMetadata.Input.FileCount, signing, now, ct);

    /// <inheritdoc cref="UpdateChannelJsonAsync(IUploadTarget, string, string, string, VersionMetadata, SigningKeySet, DateTime, CancellationToken)"/>
    public static async Task UpdateChannelJsonAsync(
        IUploadTarget target,
        string channelId,
        string channelPrefix,
        string version,
        long size,
        int fileCount,
        SigningKeySet signing,
        DateTime now,
        CancellationToken ct = default)
    {
        var json = BuildChannelJsonBytes(channelId, version, size, fileCount, now);
        var signature = signing.IsSigned ? ArtifactSigner.SignBytes(json, signing) : null;
        await ReleaseUploadPlan.PublishChannelJsonAsync(target, Join(channelPrefix, ChannelJsonFileName), json, signature, ct);
    }
}
