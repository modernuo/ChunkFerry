using System.Net;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;

namespace ChunkFerry.CLI.Cdn;

/// <summary>Why <see cref="ReleaseVersionResolver"/> could not determine the release version.</summary>
public enum ReleaseVersionFailure
{
    /// <summary>The explicit <c>--version</c> is not a single valid path segment.</summary>
    InvalidVersion,

    /// <summary>The channel root has no <c>channel.json</c> (404 or 403, or no such file).</summary>
    ChannelNotFound,

    /// <summary><c>channel.json</c> is oversized, unparsable, or misses or has an invalid required field.</summary>
    ChannelInvalid,
}

/// <summary>The release version could not be determined (bad <c>--version</c>, missing or invalid channel.json).</summary>
public sealed class ReleaseVersionException(ReleaseVersionFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ReleaseVersionFailure Failure { get; } = failure;
}

/// <summary>
/// Validates the explicit <c>--version</c> of the client commands, and reads <c>channel.json</c> through
/// <see cref="ChunkFerryClient.GetChannelAsync"/>, mapping the SDK's failures to <see cref="ReleaseVersionException"/>.
/// </summary>
public static class ReleaseVersionResolver
{
    public const string ChannelFileName = ChunkFerryClient.ChannelFileName;

    /// <summary>Returns <paramref name="version"/> when it is one valid path segment.</summary>
    /// <exception cref="ReleaseVersionException">The version is invalid.</exception>
    public static string Validate(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!ReleaseValidator.IsValidVersion(version))
            throw new ReleaseVersionException(ReleaseVersionFailure.InvalidVersion, $"Invalid version '{version}': it must be a single path segment such as 1.2.0.");
        return version;
    }

    /// <summary>
    /// Reads <c>channel.json</c> through <paramref name="client"/>: checked against <c>channel.json.sig</c> before it is
    /// parsed when the client requires signatures, otherwise read unverified. Transient failures are retried with the
    /// client's retry policy.
    /// </summary>
    /// <exception cref="ReleaseVersionException">channel.json is missing, oversized or invalid.</exception>
    /// <exception cref="ManifestSignatureException">channel.json's signature is missing, malformed, untrusted or invalid.</exception>
    /// <exception cref="ChannelMismatchException">channel.json names a channel other than the client's expected one.</exception>
    public static async Task<ChannelInfo> ReadChannelAsync(ChunkFerryClient client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        try
        {
            return await client.GetChannelAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            throw new ReleaseVersionException(ReleaseVersionFailure.ChannelNotFound,
                $"No {ChannelFileName} at the URL ({(int)ex.StatusCode.GetValueOrDefault()}). Point --url at the channel root, or pass --version.", ex);
        }
        catch (FileNotFoundException ex)
        {
            throw new ReleaseVersionException(ReleaseVersionFailure.ChannelNotFound,
                $"No {ChannelFileName} at the URL. Point --url at the channel root, or pass --version.", ex);
        }
        catch (InvalidReleaseException ex)
        {
            throw new ReleaseVersionException(ReleaseVersionFailure.ChannelInvalid, ex.Message, ex);
        }
    }
}
