using PatchSync.CLI.Config;
using PatchSync.CLI.Workspace;

namespace PatchSync.CLI.Services.Credentials;

/// <summary>Combines a workspace publish profile (where to upload) with keys from a credential store (who uploads).</summary>
public static class ProfileCredentials
{
    /// <summary>
    /// The S3 settings for <paramref name="profile"/> with keys from <paramref name="store"/>, or null when the store
    /// has none (<paramref name="load"/> then carries the error). Profile fields win; the region falls back to the
    /// stored one. <see cref="PublishProfile.CredentialSource"/> is advisory and not consulted (R-4).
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
        SecretKey = credentials.SecretKey
    };
}
