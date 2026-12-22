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
    internal ChannelInfo(string channelId, string currentVersion)
    {
        ChannelId = channelId;
        CurrentVersion = currentVersion;
    }

    /// <summary>The channel's id (for example <c>prod</c>); empty when <c>channel.json</c> does not name one.</summary>
    public string ChannelId { get; }

    /// <summary>
    /// The version players should be on. Always one valid path segment, so it can only address
    /// <c>versions/{version}/</c> under the channel root.
    /// </summary>
    public string CurrentVersion { get; }
}

/// <summary>
/// Parses <c>channel.json</c>. Only <c>current.version</c> is required; <c>channelId</c> is read when present, and every
/// other field <c>patchsync publish</c> writes (manifest URL, history, sizes, dates) is ignored.
/// </summary>
internal static class ChannelParser
{
    /// <exception cref="InvalidReleaseException">The file is not valid JSON, misses a required field, or names no valid version.</exception>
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

        var current = channel?.Current?.Version;
        if (string.IsNullOrEmpty(current))
            throw new InvalidReleaseException($"{path} names no current version.");
        if (!ReleaseValidator.IsValidVersion(current))
            throw new InvalidReleaseException($"{path} names an invalid current version '{current}'.");
        return new ChannelInfo(channel!.ChannelId ?? "", current);
    }
}

internal sealed class ChannelDocument
{
    [JsonPropertyName("channelId")]
    public string? ChannelId { get; set; }

    [JsonPropertyName("current")]
    public ChannelCurrent? Current { get; set; }
}

internal sealed class ChannelCurrent
{
    [JsonPropertyName("version"), JsonRequired]
    public string? Version { get; set; }
}

[JsonSerializable(typeof(ChannelDocument))]
internal sealed partial class ChannelJsonContext : JsonSerializerContext;
