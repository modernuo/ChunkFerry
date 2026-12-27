using ChunkFerry.CLI.Storage;
using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Services.Credentials;

/// <summary>Combines a workspace publish profile (where to upload) with keys from a credential store (who uploads).</summary>
public static class ProfileCredentials
{
    /// <summary>
    /// The S3 settings for <paramref name="profile"/> with keys from <paramref name="store"/>, or null when the store
    /// has none (<paramref name="load"/> then carries the error). Profile fields win; the region falls back to the
    /// stored one.
    /// </summary>
    public static S3Config? Resolve(PublishProfile profile, ICredentialStore store, out CredentialLoad load)
    {
        load = store.Load();
        var credentials = load.Credentials;
        if (credentials is null) return null;
        return Create(profile, credentials);
    }

    public static S3Config Create(PublishProfile profile, S3Credentials credentials) => new()
    {
        Endpoint = profile.Endpoint,
        Bucket = profile.Bucket,
        Region = profile.Region ?? credentials.Region ?? EnvCredentialStore.DefaultRegion,
        Prefix = profile.Prefix,
        PublicUrl = profile.PublicUrl,
        PathStyle = profile.PathStyle,
        AccessKey = credentials.AccessKey,
        SecretKey = credentials.SecretKey,
        SessionToken = credentials.SessionToken
    };
}
