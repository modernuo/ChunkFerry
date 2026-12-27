using System.Text.Json;
using System.Text.Json.Serialization;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Signing;

namespace ChunkFerry.SDK.Client;

/// <summary>The parsed <c>channel.json</c>, as returned by <see cref="ChunkFerryClient.GetChannelAsync"/>.</summary>
public sealed class ChannelInfo
{
    internal ChannelInfo(string channelId, long sequence, string currentVersion, string currentManifestSha256,
        string? currentReleaseSha256 = null, IReadOnlyList<UpdatePackRef>? updates = null,
        IReadOnlyList<string>? requiredFeatures = null)
    {
        RequiredFeatures = requiredFeatures ?? [];
        CurrentReleaseSha256 = currentReleaseSha256;
        Updates = updates ?? [];
        ChannelId = channelId;
        Sequence = sequence;
        CurrentVersion = currentVersion;
        CurrentManifestSha256 = currentManifestSha256;
    }

    /// <summary>The channel's id (for example <c>prod</c>).</summary>
    public string ChannelId { get; }

    /// <summary>
    /// Write counter (1 or more); every publish and rollback increases it, so an install that saw a higher value refuses
    /// this file as a replay.
    /// </summary>
    public long Sequence { get; }

    /// <summary>The version players should be on; always a single path segment.</summary>
    public string CurrentVersion { get; }

    /// <summary>Lowercase hex SHA-256 of the exact <c>manifest.json.zst</c> bytes of <see cref="CurrentVersion"/>.</summary>
    public string CurrentManifestSha256 { get; }

    /// <summary>The features a client must know to install <see cref="CurrentVersion"/>; normally empty.</summary>
    public IReadOnlyList<string> RequiredFeatures { get; }

    /// <summary>
    /// Whether this client knows every one of <see cref="RequiredFeatures"/>. When false, loading the release throws
    /// <see cref="ClientTooOldException"/>: update the launcher first.
    /// </summary>
    public bool IsSupported => ReleaseFeatures.Missing(RequiredFeatures).Count == 0;

    /// <exception cref="ClientTooOldException"><see cref="IsSupported"/> is false.</exception>
    internal void ThrowIfUnsupported()
    {
        if (ReleaseFeatures.Missing(RequiredFeatures) is { Count: > 0 } missing) throw new ClientTooOldException(CurrentVersion, missing);
    }

    /// <summary>SHA-256 of the current release's <see cref="ReleaseSnapshot"/>; null when the publisher wrote none.</summary>
    internal string? CurrentReleaseSha256 { get; }

    /// <summary>The update packs of the current release.</summary>
    internal IReadOnlyList<UpdatePackRef> Updates { get; }

    /// <summary>
    /// The verifier that accepted channel.json's signature; null when it was read without one. A client that requires
    /// signatures uses only channels whose verifier trusts no key it does not trust itself.
    /// </summary>
    internal SignatureManifestVerifier? VerifiedBy { get; private init; }

    internal ChannelInfo VerifiedWith(SignatureManifestVerifier verifier) =>
        new(ChannelId, Sequence, CurrentVersion, CurrentManifestSha256, CurrentReleaseSha256, Updates, RequiredFeatures) { VerifiedBy = verifier };
}

/// <summary>An update pack channel.json lists: its index file, pinned by size and hash.</summary>
/// <param name="From">SHA-256 of the manifest.json.zst of the release it starts from.</param>
internal sealed record UpdatePackRef(string From, long Size, string Sha256);

// channelId, sequence, current.version and current.manifestSha256 are required; other fields are ignored.
internal static class ChannelParser
{
    internal const int MaxChannelIdLength = 128;

    /// <exception cref="InvalidReleaseException">The file is not valid JSON, misses a required field, or a field is invalid.</exception>
    public static ChannelInfo Parse(ReadOnlySpan<byte> json, string path)
    {
        ChannelDocument? channel;
        try
        {
            channel = JsonSerializer.Deserialize(json, ChannelJsonContext.Default.ChannelDocument);
        }
        catch (JsonException ex)
        {
            throw new InvalidReleaseException($"{path} is not valid: {ex.Message}");
        }

        if (channel is null)
            throw new InvalidReleaseException($"{path} is empty.");

        var channelId = channel.ChannelId;
        if (string.IsNullOrEmpty(channelId))
            throw new InvalidReleaseException($"{path} names no channel id.");
        if (!IsValidChannelId(channelId))
            throw new InvalidReleaseException($"{path} names an invalid channel id.");

        if (channel.Sequence is not { } sequence)
            throw new InvalidReleaseException($"{path} has no sequence.");
        if (sequence < 1)
            throw new InvalidReleaseException($"{path} has an invalid sequence {sequence}.");

        var current = channel.Current?.Version;
        if (string.IsNullOrEmpty(current))
            throw new InvalidReleaseException($"{path} names no current version.");
        if (!ReleaseValidator.IsValidVersion(current))
            throw new InvalidReleaseException($"{path} names an invalid current version '{current}'.");

        var manifestSha256 = channel.Current!.ManifestSha256;
        if (string.IsNullOrEmpty(manifestSha256))
            throw new InvalidReleaseException($"{path} has no current.manifestSha256.");
        if (!IsLowerHex64(manifestSha256))
            throw new InvalidReleaseException($"{path} has an invalid current.manifestSha256 (64 lowercase hex digits expected).");

        var releaseSha256 = channel.Current.ReleaseSha256;
        if (releaseSha256 is not null && !IsLowerHex64(releaseSha256))
            throw new InvalidReleaseException($"{path} has an invalid current.releaseSha256 (64 lowercase hex digits expected).");
        var updates = new List<UpdatePackRef>();
        foreach (var u in channel.Current.Updates ?? [])
        {
            if (u is null || !IsLowerHex64(u.From ?? "") || !IsLowerHex64(u.Sha256 ?? "") || u.Size is < 1 or > UpdatePackFormat.MaxFileSize)
                throw new InvalidReleaseException($"{path} has an invalid entry in current.updates.");
            updates.Add(new UpdatePackRef(u.From!, u.Size, u.Sha256!));
        }

        var requires = channel.Current.Requires;
        if (!ReleaseFeatures.IsValid(requires))
            throw new InvalidReleaseException($"{path} has an invalid current.requires.");

        return new ChannelInfo(channelId, sequence, current, manifestSha256, releaseSha256, updates, requires?.ConvertAll(f => f!));
    }

    /// <summary>Printable ASCII without spaces or path separators, at most 128 characters.</summary>
    internal static bool IsValidChannelId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxChannelIdLength) return false;
        foreach (var ch in id)
            if (ch is <= ' ' or > '~' or '/' or '\\') return false;
        return true;
    }

    private static bool IsLowerHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (var ch in s)
            if (!(ch is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}

internal sealed class ChannelDocument
{
    [JsonPropertyName("channelId")]
    public string? ChannelId { get; set; }

    [JsonPropertyName("sequence")]
    public long? Sequence { get; set; }

    [JsonPropertyName("current")]
    public ChannelCurrent? Current { get; set; }
}

internal sealed class ChannelCurrent
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("manifestSha256")]
    public string? ManifestSha256 { get; set; }

    [JsonPropertyName("releaseSha256")]
    public string? ReleaseSha256 { get; set; }

    [JsonPropertyName("updates")]
    public List<ChannelUpdate?>? Updates { get; set; }

    [JsonPropertyName("requires")]
    public List<string?>? Requires { get; set; }
}

internal sealed class ChannelUpdate
{
    [JsonPropertyName("from")]
    public string? From { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}

[JsonSerializable(typeof(ChannelDocument))]
internal sealed partial class ChannelJsonContext : JsonSerializerContext;
