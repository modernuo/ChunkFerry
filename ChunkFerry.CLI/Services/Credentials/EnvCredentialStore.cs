namespace ChunkFerry.CLI.Services.Credentials;

/// <summary>
/// Reads credentials from the <c>CHUNKFERRY_S3_*</c> environment variables (the CI path, and the recommended one on Linux
/// and macOS). Read-only: <see cref="Save"/> and <see cref="Delete"/> throw <see cref="NotSupportedException"/>.
/// </summary>
public sealed class EnvCredentialStore(Func<string, string?> getenv) : ICredentialStore
{
    public const string Endpoint = "CHUNKFERRY_S3_ENDPOINT";
    public const string Bucket = "CHUNKFERRY_S3_BUCKET";
    public const string Region = "CHUNKFERRY_S3_REGION";
    public const string AccessKey = "CHUNKFERRY_S3_ACCESS_KEY";
    public const string SecretKey = "CHUNKFERRY_S3_SECRET_KEY";
    public const string SessionToken = "CHUNKFERRY_S3_SESSION_TOKEN";
    public const string Prefix = "CHUNKFERRY_S3_PREFIX";
    public const string PublicUrl = "CHUNKFERRY_S3_PUBLIC_URL";

    public const string DefaultRegion = "us-east-1";

    public static IReadOnlyList<string> AllVariables { get; } =
        [Endpoint, Bucket, Region, AccessKey, SecretKey, SessionToken, Prefix, PublicUrl];

    public string Description => "environment variables (CHUNKFERRY_S3_*)";

    /// <summary>True when any <c>CHUNKFERRY_S3_*</c> variable is set; the environment then wins over any stored file.</summary>
    public bool IsConfigured => AllVariables.Any(v => !string.IsNullOrEmpty(getenv(v)));

    public CredentialLoad Load()
    {
        var accessKey = Get(AccessKey);
        var secretKey = Get(SecretKey);

        if (accessKey is null && secretKey is null)
        {
            return CredentialLoad.Failed(IsConfigured
                ? $"CHUNKFERRY_S3_* environment variables are set but {AccessKey} and {SecretKey} are not; set both (stored credentials are not used when the environment is set)"
                : $"{AccessKey} and {SecretKey} are not set");
        }
        if (secretKey is null)
            return CredentialLoad.Failed($"{AccessKey} is set but {SecretKey} is not; set both");
        if (accessKey is null)
            return CredentialLoad.Failed($"{SecretKey} is set but {AccessKey} is not; set both");

        return CredentialLoad.Found(new S3Credentials
        {
            Endpoint = Get(Endpoint),
            Bucket = Get(Bucket),
            Region = Get(Region) ?? DefaultRegion,
            AccessKey = accessKey,
            SecretKey = secretKey,
            SessionToken = Get(SessionToken),
            Prefix = Get(Prefix),
            PublicUrl = Get(PublicUrl)
        });
    }

    public IReadOnlyList<string> Save(S3Credentials credentials) =>
        throw new NotSupportedException("Environment-variable credentials cannot be saved; set the CHUNKFERRY_S3_* variables instead.");

    public bool Delete() =>
        throw new NotSupportedException("Environment-variable credentials cannot be deleted; unset the CHUNKFERRY_S3_* variables instead.");

    private string? Get(string name)
    {
        var value = getenv(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
