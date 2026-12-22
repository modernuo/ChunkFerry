namespace PatchSync.CLI.Services.Credentials;

/// <summary>
/// Builds the credential chain (D12, P7 rulings R-4/R-13): environment variables first, then the stored file (DPAPI on
/// Windows, a 0600 file elsewhere). A publish profile's <c>CredentialSource</c> is advisory and does not change the order.
/// </summary>
public static class CredentialStoreFactory
{
    /// <summary>The chain for this process: real environment, default config directory, current OS.</summary>
    public static CredentialChain CreateDefault()
    {
        Func<string, string?> getenv = Environment.GetEnvironmentVariable;
        return Create(getenv, DefaultConfigDirectory(getenv, OperatingSystem.IsWindows()));
    }

    /// <summary>
    /// The chain over <paramref name="getenv"/> and a file in <paramref name="configDir"/>. <paramref name="isWindows"/>
    /// picks the file store and defaults to the current OS (a seam for tests).
    /// </summary>
    public static CredentialChain Create(Func<string, string?> getenv, string configDir, bool? isWindows = null)
    {
        ICredentialStore file = isWindows ?? OperatingSystem.IsWindows()
            ? new DpapiCredentialStore(Path.Combine(configDir, DpapiCredentialStore.FileName))
            : new PosixFileCredentialStore(Path.Combine(configDir, PosixFileCredentialStore.FileName));
        return new CredentialChain(new EnvCredentialStore(getenv), file);
    }

    /// <summary>
    /// Windows: <c>%USERPROFILE%\.patchsync</c>, where credentials have always lived (existing files keep loading).
    /// Elsewhere: <c>$XDG_CONFIG_HOME/patchsync</c>, falling back to <c>~/.config/patchsync</c>.
    /// </summary>
    public static string DefaultConfigDirectory(Func<string, string?> getenv, bool isWindows)
    {
        if (isWindows)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".patchsync");

        var xdg = getenv("XDG_CONFIG_HOME");
        if (!string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg))
            return Path.Combine(xdg, "patchsync");

        var home = getenv("HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "patchsync");
    }
}

/// <summary>
/// Environment first: when any <c>PATCHSYNC_S3_*</c> variable is set the environment wins entirely (no merging with the
/// file, so a partial environment is an error rather than a silent mix). Otherwise the file. Saves and deletes always go
/// to the file.
/// </summary>
public sealed class CredentialChain(EnvCredentialStore environment, ICredentialStore fileStore) : ICredentialStore
{
    public EnvCredentialStore Environment { get; } = environment;

    public ICredentialStore FileStore { get; } = fileStore;

    public string Description => Environment.IsConfigured ? Environment.Description : FileStore.Description;

    public CredentialLoad Load() => Environment.IsConfigured ? Environment.Load() : FileStore.Load();

    public IReadOnlyList<string> Save(S3Credentials credentials) => FileStore.Save(credentials);

    public bool Delete() => FileStore.Delete();
}
