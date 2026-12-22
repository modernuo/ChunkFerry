using System.Text.Json;
using System.Text.Json.Serialization;
using PatchSync.Common.Release;

namespace PatchSync.SDK.Client;

/// <summary>
/// What a channel's <c>channel.json</c> says, as read by <see cref="PatchSyncClient.GetChannelAsync"/>. Only the client
/// creates it; later versions may add properties.
/// </summary>
public sealed class ChannelInfo
{
    internal ChannelInfo(string channelId, long sequence, string currentVersion, string currentManifestSha256)
    {
        ChannelId = channelId;
        Sequence = sequence;
        CurrentVersion = currentVersion;
        CurrentManifestSha256 = currentManifestSha256;
    }

    /// <summary>The channel's id (for example <c>prod</c>).</summary>
    public string ChannelId { get; }

    /// <summary>
    /// Write counter of this channel's <c>channel.json</c> (1 or more). Every publish and rollback writes a higher one,
    /// so an install that saw a higher value can refuse this file as a replay.
    /// </summary>
    public long Sequence { get; }

    /// <summary>
    /// The version players should be on. Always one valid path segment, so it can only address
    /// <c>versions/{version}/</c> under the channel root.
    /// </summary>
    public string CurrentVersion { get; }

    /// <summary>Lowercase hex SHA-256 of the exact <c>manifest.json</c> bytes of <see cref="CurrentVersion"/>.</summary>
    public string CurrentManifestSha256 { get; }
}

/// <summary>
/// Parses <c>channel.json</c>. <c>channelId</c>, <c>sequence</c>, <c>current.version</c> and
/// <c>current.manifestSha256</c> are required; every other field is ignored.
/// </summary>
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

        return new ChannelInfo(channelId, sequence, current, manifestSha256);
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
}

[JsonSerializable(typeof(ChannelDocument))]
internal sealed partial class ChannelJsonContext : JsonSerializerContext;
