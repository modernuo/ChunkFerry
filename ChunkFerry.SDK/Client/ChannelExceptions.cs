using ChunkFerry.Common.Release;

namespace ChunkFerry.SDK.Client;

/// <summary><c>channel.json</c> names a channel other than <see cref="PatchClientOptions.ExpectedChannelId"/>.</summary>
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
/// The release's <c>channel.json</c> has a lower <see cref="ChannelInfo.Sequence"/> than the install last used: an old
/// signed file is being replayed. Thrown before any file is touched.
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
