using PatchSync.Common.Release;

namespace PatchSync.SDK.Client;

/// <summary>
/// <c>channel.json</c> names a channel other than <see cref="PatchClientOptions.ExpectedChannelId"/>: a validly signed
/// file from another channel (same signing key) was served at this channel's URL.
/// </summary>
public sealed class ChannelMismatchException : ManifestVerificationException
{
    public ChannelMismatchException(string expectedChannelId, string channelId)
        : base($"channel.json is for channel '{channelId}', but this client expects '{expectedChannelId}'.")
    {
        ExpectedChannelId = expectedChannelId;
        ChannelId = channelId;
    }

    /// <summary>The channel the client was configured for.</summary>
    public string ExpectedChannelId { get; }

    /// <summary>The channel <c>channel.json</c> names.</summary>
    public string ChannelId { get; }
}

/// <summary>
/// The release came from an older <c>channel.json</c> (lower <see cref="ChannelInfo.Sequence"/>) of the channel this
/// install was last updated from: an old signed file is being replayed. Thrown before any file is touched.
/// </summary>
public sealed class StaleChannelException : ManifestVerificationException
{
    public StaleChannelException(string channelId, long sequence, long installedSequence)
        : base($"channel.json of '{channelId}' has sequence {sequence}, older than the {installedSequence} this install " +
               "was last updated from; refusing a replayed channel.json.")
    {
        ChannelId = channelId;
        Sequence = sequence;
        InstalledSequence = installedSequence;
    }

    /// <summary>The channel both the release and the install came from.</summary>
    public string ChannelId { get; }

    /// <summary>The sequence of the refused release's <c>channel.json</c>.</summary>
    public long Sequence { get; }

    /// <summary>The highest sequence this install recorded for <see cref="ChannelId"/>.</summary>
    public long InstalledSequence { get; }
}
