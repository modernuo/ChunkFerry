using System.Net;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.SDK.Client;

namespace PatchSync.CLI.Cdn;

/// <summary>Why <see cref="ReleaseVersionResolver"/> could not determine the release version.</summary>
public enum ReleaseVersionFailure
{
    /// <summary>The explicit <c>--version</c> is not a single valid path segment.</summary>
    InvalidVersion,

    /// <summary>The channel root has no <c>channel.json</c> (404 or 403, or no such file).</summary>
    ChannelNotFound,

    /// <summary><c>channel.json</c> is oversized, unparsable, or names no (or an invalid) current version.</summary>
    ChannelInvalid,
}

/// <summary>The release version could not be determined (bad <c>--version</c>, missing or invalid channel.json).</summary>
public sealed class ReleaseVersionException(ReleaseVersionFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ReleaseVersionFailure Failure { get; } = failure;
}

/// <summary>
/// Picks the release the client commands load from a channel root URL (the directory holding <c>channel.json</c> and
/// <c>versions/</c>): the explicit <c>--version</c>, or else <c>channel.json</c>'s current version, read and parsed by
/// <see cref="PatchSyncClient.GetChannelAsync"/>. This class only maps the SDK's failures to
/// <see cref="ReleaseVersionException"/>.
/// </summary>
public static class ReleaseVersionResolver
{
    public const string ChannelFileName = PatchSyncClient.ChannelFileName;

    /// <summary>
    /// Returns <paramref name="version"/> when given, otherwise the current version named by <c>channel.json</c>, read
    /// through <paramref name="client"/>: when the client requires signatures it is checked against
    /// <c>channel.json.sig</c> before it is parsed, otherwise it is read unverified. Either way the result is one valid
    /// path segment (<see cref="ReleaseValidator.IsValidVersion"/>), so it can only address <c>versions/{version}/</c>
    /// under the channel root. Transient failures are retried with the client's retry policy.
    /// </summary>
    /// <exception cref="ReleaseVersionException">The version is invalid, or channel.json is missing, oversized or invalid.</exception>
    /// <exception cref="ManifestSignatureException">channel.json's signature is missing, malformed, untrusted or invalid.</exception>
    public static async Task<string> ResolveAsync(PatchSyncClient client, string? version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (version is not null)
        {
            if (!ReleaseValidator.IsValidVersion(version))
                throw new ReleaseVersionException(ReleaseVersionFailure.InvalidVersion, $"Invalid version '{version}': it must be a single path segment such as 1.2.0.");
            return version;
        }

        try
        {
            return (await client.GetChannelAsync(ct).ConfigureAwait(false)).CurrentVersion;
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
