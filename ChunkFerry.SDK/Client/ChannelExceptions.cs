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

/// <summary>
/// The install follows a channel, but the release was loaded by version (<see cref="ChunkFerryClient.GetReleaseAsync"/>),
/// so nothing shows that it is not older. Thrown before any file is touched.
/// </summary>
/// <remarks>Update from the channel, or install the version into an empty folder.</remarks>
public sealed class InstallFollowsChannelException : ManifestVerificationException
{
    public InstallFollowsChannelException(string channelId, string version)
        : base($"This install follows channel '{channelId}', so version {version} cannot be installed over it by version number.")
    {
        ChannelId = channelId;
        Version = version;
    }

    /// <summary>The channel the install was last updated from.</summary>
    public string ChannelId { get; }

    /// <summary>The refused release's version.</summary>
    public string Version { get; }
}

/// <summary>
/// <c>channel.json</c> has a lower <see cref="ChannelInfo.Sequence"/> than
/// <see cref="PatchClientOptions.MinimumChannelSequence"/>. Thrown before anything it names is used.
/// </summary>
public sealed class ChannelBelowMinimumException : ManifestVerificationException
{
    public ChannelBelowMinimumException(string channelId, long sequence, long minimumSequence)
        : base($"channel.json of '{channelId}' has sequence {sequence}, but this client requires at least {minimumSequence}; " +
               "refusing an old channel.json.")
    {
        ChannelId = channelId;
        Sequence = sequence;
        MinimumSequence = minimumSequence;
    }

    /// <summary>The channel <c>channel.json</c> names.</summary>
    public string ChannelId { get; }

    /// <summary>The sequence of the refused <c>channel.json</c>.</summary>
    public long Sequence { get; }

    /// <summary>The client's <see cref="PatchClientOptions.MinimumChannelSequence"/>.</summary>
    public long MinimumSequence { get; }
}
