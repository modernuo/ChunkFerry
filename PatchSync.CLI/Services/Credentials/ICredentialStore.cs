namespace PatchSync.CLI.Services.Credentials;

/// <summary>
/// Where publish credentials come from (D12). Implementations never throw from <see cref="Load"/>: a missing, partial or
/// unreadable source is reported through <see cref="CredentialLoad.Error"/>. Messages never contain secret values.
/// </summary>
public interface ICredentialStore
{
    CredentialLoad Load();

    /// <summary>Stores <paramref name="credentials"/>; returns warnings the caller must show (for example plaintext storage).</summary>
    IReadOnlyList<string> Save(S3Credentials credentials);

    /// <summary>Removes stored credentials; false when there were none.</summary>
    bool Delete();

    /// <summary>A human-readable description of the source, such as an environment-variable prefix or a file path.</summary>
    string Description { get; }
}

/// <summary>The result of <see cref="ICredentialStore.Load"/>: credentials when found, plus warnings, or an error.</summary>
public sealed record CredentialLoad(S3Credentials? Credentials, IReadOnlyList<string> Warnings, string? Error)
{
    public static CredentialLoad Found(S3Credentials credentials, IReadOnlyList<string>? warnings = null) =>
        new(credentials, warnings ?? [], null);

    public static CredentialLoad Failed(string error, IReadOnlyList<string>? warnings = null) =>
        new(null, warnings ?? [], error);
}
