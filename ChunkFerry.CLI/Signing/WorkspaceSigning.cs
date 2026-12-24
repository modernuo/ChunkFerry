using System.Collections;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Signing;

/// <summary>
/// The signing keys a workspace build or publish uses, and the public keys the signatures must verify against.
/// Empty means the release is unsigned. Dispose to release the private keys.
/// </summary>
public sealed class SigningKeySet : IReadOnlyList<SigningKey>, IDisposable
{
    public static SigningKeySet Unsigned { get; } = new([], []);

    private readonly IReadOnlyList<SigningKey> _keys;

    internal SigningKeySet(IReadOnlyList<SigningKey> keys, IReadOnlyList<TrustedKey> trusted)
    {
        _keys = keys;
        TrustedKeys = trusted;
    }

    /// <summary>Keys a client must trust for the signatures to be accepted; empty when unsigned.</summary>
    public IReadOnlyList<TrustedKey> TrustedKeys { get; }

    public bool IsSigned => _keys.Count > 0;

    /// <summary>Key ids of the signing keys (public; safe to print).</summary>
    public IEnumerable<string> KeyIds => _keys.Select(k => k.KeyId);

    public int Count => _keys.Count;
    public SigningKey this[int index] => _keys[index];
    public IEnumerator<SigningKey> GetEnumerator() => _keys.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        foreach (var key in _keys) key.Dispose();
    }
}

/// <summary>Resolves the workspace's signing configuration (<see cref="WorkspaceConfig.Signing"/>) into keys.</summary>
public static class WorkspaceSigning
{
    /// <summary>
    /// Loads the signing keys. With <see cref="WorkspaceConfig.Signing"/> set: <c>KeyPath</c> (relative to
    /// <paramref name="workspaceRoot"/>, else <see cref="SigningKeyStore.EnvVar"/>) plus <c>AdditionalKeyPaths</c>; a key
    /// that cannot be loaded, or no key at all, throws <see cref="WorkspaceException"/>, because signing was asked for.
    /// Without it: the environment variable when set, else <see cref="SigningKeySet.Unsigned"/>.
    /// Messages name paths and key ids only, never key material.
    /// <paramref name="keyPathOverride"/> replaces the configured private keys with that one file (the configured trusted
    /// keys still apply).
    /// </summary>
    public static SigningKeySet ResolveKeys(WorkspaceConfig config, string workspaceRoot, TextWriter? warn = null,
        string? keyPathOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var signing = string.IsNullOrWhiteSpace(keyPathOverride)
            ? config.Signing
            : new SigningConfig { KeyPath = keyPathOverride, TrustedKeyPaths = config.Signing?.TrustedKeyPaths ?? [] };
        var keys = new List<SigningKey>();
        try
        {
            if (signing is null)
            {
                var env = LoadEnvironmentKey();
                if (env is null) return SigningKeySet.Unsigned;
                keys.Add(env);
            }
            else
            {
                var primary = string.IsNullOrWhiteSpace(signing.KeyPath)
                    ? LoadEnvironmentKey()
                    : LoadKeyFile(Resolve(workspaceRoot, signing.KeyPath), warn);
                keys.Add(primary ?? throw new WorkspaceException(
                    $"Signing is configured but no signing key was found: set signing.keyPath in the workspace config or the {SigningKeyStore.EnvVar} environment variable."));
                foreach (var path in signing.AdditionalKeyPaths)
                    keys.Add(LoadKeyFile(Resolve(workspaceRoot, path), warn));
            }

            var trusted = LoadTrustedKeys(signing, workspaceRoot, keys);
            return new SigningKeySet(keys, trusted);
        }
        catch
        {
            foreach (var key in keys) key.Dispose();
            throw;
        }
    }

    private static IReadOnlyList<TrustedKey> LoadTrustedKeys(SigningConfig? signing, string workspaceRoot, List<SigningKey> keys)
    {
        if (signing is null || signing.TrustedKeyPaths.Count == 0)
            return keys.Select(k => k.PublicKey).ToList();

        var trusted = signing.TrustedKeyPaths.Select(p => LoadTrustedKey(Resolve(workspaceRoot, p))).ToList();
        // At least one signature must be one clients accept; catch a wrong key before anything is built or uploaded.
        if (!keys.Any(k => trusted.Any(t => t.KeyId == k.KeyId)))
            throw new WorkspaceException(
                $"None of the signing keys ({string.Join(", ", keys.Select(k => k.KeyId))}) is among the trusted keys " +
                $"({string.Join(", ", trusted.Select(t => t.KeyId))}). Clients would reject these signatures.");
        return trusted;
    }

    private static string Resolve(string workspaceRoot, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspaceRoot, path));

    private static SigningKey? LoadEnvironmentKey()
    {
        try
        {
            return SigningKeyStore.LoadFromEnvironment();
        }
        catch (InvalidDataException ex)
        {
            throw new WorkspaceException(ex.Message, ex);
        }
    }

    private static SigningKey LoadKeyFile(string path, TextWriter? warn)
    {
        try
        {
            return SigningKeyStore.Load(path, warn);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw new WorkspaceException($"Signing key could not be loaded: {ex.Message}", ex);
        }
    }

    private static TrustedKey LoadTrustedKey(string path)
    {
        try
        {
            if (new FileInfo(path).Length > TrustedKey.MaxPemLength)
                throw new InvalidDataException($"Trusted key file is over {TrustedKey.MaxPemLength} bytes: {path}");
            return TrustedKey.FromPem(File.ReadAllText(path));
        }
        catch (ArgumentException ex)
        {
            throw new WorkspaceException($"Trusted key file '{path}' is not an ECDSA P-256 public key PEM: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new WorkspaceException($"Trusted key could not be loaded: {ex.Message}", ex);
        }
    }
}
