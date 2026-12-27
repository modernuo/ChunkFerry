namespace ChunkFerry.CLI.Services.Credentials;

/// <param name="Saved">The credentials were written to <paramref name="Store"/> (false: this run only, or saving failed).</param>
public sealed record CredentialsEntered(bool Saved, string Store);

/// <summary>
/// Publish credentials an owner typed in a terminal session (CLI prompt or TUI form). They are saved to the credential
/// store only when the owner agreed; either way they are used for the rest of this process.
/// </summary>
public static class CredentialEntry
{
    /// <summary>
    /// Saves <paramref name="credentials"/> to <see cref="IOwnerServices.Credentials"/> when <paramref name="save"/>, then
    /// makes <see cref="IOwnerServices.Release"/> use them for this process. Never throws for a store failure: that is a
    /// <c>credentials.warning</c> and the credentials are still used for this run. Messages never contain the secret.
    /// </summary>
    public static ServiceResult<CredentialsEntered> Apply(IOwnerServices services, S3Credentials credentials, bool save)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(credentials);

        var store = services.Credentials;
        var warnings = new List<ServiceWarning>();
        var saved = false;
        if (save)
        {
            try
            {
                warnings.AddRange(store.Save(KeepStoredToken(store, credentials)).Select(w => new ServiceWarning("credentials.warning", w)));
                saved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                                           or System.Security.Cryptography.CryptographicException)
            {
                warnings.Add(new ServiceWarning("credentials.warning",
                    $"Could not save the credentials to {store.Description} ({ex.Message}); they are used for this run only."));
            }
        }

        services.UseSessionCredentials(credentials);
        return ServiceResult<CredentialsEntered>.Success(new CredentialsEntered(saved, store.Description), [.. warnings]);
    }

    /// <summary>
    /// The prompts ask only for the S3 keys, so a Cloudflare token the owner put in the stored credentials by hand is
    /// carried into the save instead of being dropped. A token in <paramref name="entered"/> wins.
    /// </summary>
    private static S3Credentials KeepStoredToken(ICredentialStore store, S3Credentials entered)
    {
        if (!string.IsNullOrEmpty(entered.CloudflareToken)) return entered;
        var token = store.Load().Credentials?.CloudflareToken;
        if (string.IsNullOrEmpty(token)) return entered;

        return new S3Credentials
        {
            Endpoint = entered.Endpoint,
            Bucket = entered.Bucket,
            Region = entered.Region,
            AccessKey = entered.AccessKey,
            SecretKey = entered.SecretKey,
            SessionToken = entered.SessionToken, // never the stored one: it belongs to the old keys
            Prefix = entered.Prefix,
            PublicUrl = entered.PublicUrl,
            CloudflareToken = token,
        };
    }
}
