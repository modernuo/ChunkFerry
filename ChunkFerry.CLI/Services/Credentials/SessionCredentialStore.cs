namespace ChunkFerry.CLI.Services.Credentials;

/// <summary>
/// <paramref name="inner"/>, unless credentials were given for this process only (<see cref="UseForSession"/>): those are
/// loaded first and never written anywhere. Save and Delete always go to <paramref name="inner"/>.
/// </summary>
public sealed class SessionCredentialStore(ICredentialStore inner) : ICredentialStore
{
    private S3Credentials? _session;

    public ICredentialStore Inner => inner;

    public void UseForSession(S3Credentials credentials) => _session = credentials;

    public CredentialLoad Load() => _session is { } session ? CredentialLoad.Found(session) : inner.Load();

    public IReadOnlyList<string> Save(S3Credentials credentials) => inner.Save(credentials);

    public bool Delete() => inner.Delete();

    public string Description => inner.Description;
}
