using System.Security.Cryptography;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// <c>keygen</c>, <c>key export</c>, <c>key import</c> and <c>sign</c>. Never prints key material: results carry key ids, paths and the public key only.
/// A key that cannot be loaded is <c>signing.keyUnavailable</c> (<see cref="ExitCodes.NotConfigured"/>).
/// </summary>
public sealed class KeyService : IKeyService
{
    public const string DefaultKeyFile = "chunkferry-signing.key";
    public const string PublicKeySuffix = ".pub.pem";

    /// <summary>
    /// Where a new key goes by default: <see cref="DefaultKeyFile"/> in the workspace folder, or (no workspace) a path
    /// relative to the current folder.
    /// </summary>
    public static string DefaultKeyPath(string? workspacePath) =>
        string.IsNullOrEmpty(workspacePath) ? DefaultKeyFile : Path.Combine(workspacePath, DefaultKeyFile);

    public ServiceResult<KeygenResult> Keygen(KeygenRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        string privatePath;
        try
        {
            privatePath = Path.GetFullPath(string.IsNullOrWhiteSpace(r.OutPath) ? DefaultKeyFile : r.OutPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ServiceResult<KeygenResult>.Fail(ExitCodes.Usage, "keygen.pathInvalid", $"Invalid key path '{r.OutPath}': {ex.Message}");
        }
        var publicPath = privatePath + PublicKeySuffix;

        if (!r.Force && new[] { privatePath, publicPath }.FirstOrDefault(File.Exists) is { } existing)
            return ServiceResult<KeygenResult>.Fail(ExitCodes.Failure, "keygen.exists", $"{existing} already exists.",
                "pass --force to overwrite it (the old private key is lost)");

        try
        {
            using var key = SigningKey.Generate();
            SigningKeyStore.Save(privatePath, key, r.Plaintext, overwrite: r.Force);
            File.WriteAllText(publicPath, key.ExportPublicKeyPem());

            var dpapi = !r.Plaintext && OperatingSystem.IsWindows();
            return ServiceResult<KeygenResult>.Success(
                new KeygenResult(key.KeyId, privatePath, publicPath, Convert.ToBase64String(key.PublicKey.Spki.Span), dpapi));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or PlatformNotSupportedException)
        {
            return ServiceResult<KeygenResult>.Fail(ExitCodes.Failure, "keygen.io", $"Could not write the key pair: {ex.Message}");
        }
    }

    public async Task<ServiceResult<KeyBackupResult>> ExportAsync(KeyExportRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.Password.Length < KeyBackup.MinPasswordLength)
            return ServiceResult<KeyBackupResult>.Fail(ExitCodes.Usage, "key.passwordTooShort",
                $"The backup password needs at least {KeyBackup.MinPasswordLength} characters.",
                "whoever finds the backup can try passwords without limit; several random words work well");

        var keyPath = Path.GetFullPath(r.KeyPath ?? await ConfiguredKeyPathAsync(r.WorkspacePath, ct));
        var backupPath = Path.GetFullPath(r.BackupPath);
        if (SamePath(backupPath, keyPath) || SamePath(backupPath, keyPath + PublicKeySuffix))
            return ServiceResult<KeyBackupResult>.Fail(ExitCodes.Usage, "key.pathInvalid",
                $"The backup cannot replace the key pair it is made from: {backupPath}");
        if (!r.Force && File.Exists(backupPath))
            return ServiceResult<KeyBackupResult>.Fail(ExitCodes.Failure, "key.exists", $"{backupPath} already exists.",
                "pass --force to replace it, or choose another --out");

        var keyWarnings = new StringWriter();
        SigningKey key;
        try
        {
            key = SigningKeyStore.Load(keyPath, keyWarnings);
        }
        catch (Exception ex) when (IsKeyLoadFailure(ex))
        {
            return ServiceResult<KeyBackupResult>.Fail(ExitCodes.NotConfigured, "signing.keyUnavailable", ex.Message,
                "pass --key <file>, or run this in the workspace that uses the key");
        }

        using (key)
        {
            try
            {
                SigningKeyStore.WriteOwnerOnly(backupPath, KeyBackup.Encrypt(key, r.Password), r.Force);
                // A backup is only worth keeping if it opens: read the file back before saying so.
                using var check = KeyBackup.Decrypt(backupPath, r.Password);
                if (check.KeyId != key.KeyId) throw new IOException("the file read back holds another key");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
            {
                return ServiceResult<KeyBackupResult>.Fail(ExitCodes.Failure, "key.io", $"Could not write the key backup: {ex.Message}");
            }

            var warnings = KeyWarnings(keyWarnings).ToList();
            if (SamePath(Path.GetDirectoryName(backupPath)!, Path.GetDirectoryName(keyPath)!))
                warnings.Add(new ServiceWarning("key.backupBesideKey",
                    "The backup is in the same folder as the key, so losing one loses both. Move it to another device or a password manager.",
                    backupPath));
            return ServiceResult<KeyBackupResult>.Success(new KeyBackupResult(key.KeyId, keyPath, backupPath), [.. warnings]);
        }
    }

    public async Task<ServiceResult<KeygenResult>> ImportAsync(KeyImportRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        var privatePath = Path.GetFullPath(r.OutPath ?? await ConfiguredKeyPathAsync(r.WorkspacePath, ct));
        var publicPath = privatePath + PublicKeySuffix;

        SigningKey key;
        try
        {
            key = KeyBackup.Decrypt(Path.GetFullPath(r.BackupPath), r.Password);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return ServiceResult<KeygenResult>.Fail(ExitCodes.VerificationFailed, "key.backupUnreadable", ex.Message);
        }

        using (key)
        {
            try
            {
                var existing = ReadPublicKeyId(publicPath);
                if (existing is not null && existing != key.KeyId)
                    return ServiceResult<KeygenResult>.Fail(ExitCodes.Failure, "key.mismatch",
                        $"{publicPath} is key {existing}, but the backup holds key {key.KeyId}. Nothing was changed.",
                        "choose another --out, or check that this is the right backup");
                if (!r.Force && (File.Exists(privatePath) || (existing is null && File.Exists(publicPath))))
                    return ServiceResult<KeygenResult>.Fail(ExitCodes.Failure, "key.exists",
                        $"{(File.Exists(privatePath) ? privatePath : publicPath)} already exists.",
                        "pass --force to replace it with the backup");

                SigningKeyStore.Save(privatePath, key, r.Plaintext, overwrite: r.Force);
                File.WriteAllText(publicPath, key.ExportPublicKeyPem());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return ServiceResult<KeygenResult>.Fail(ExitCodes.Failure, "key.io", $"Could not write the key pair: {ex.Message}");
            }
            return ServiceResult<KeygenResult>.Success(new KeygenResult(key.KeyId, privatePath, publicPath,
                Convert.ToBase64String(key.PublicKey.Spki.Span), !r.Plaintext && OperatingSystem.IsWindows()));
        }
    }

    /// <summary>The workspace's <c>signing.keyPath</c>, else the default key file in the workspace or the given folder.</summary>
    private static async Task<string> ConfiguredKeyPathAsync(string startPath, CancellationToken ct)
    {
        if (WorkspaceManager.FindWorkspace(startPath) is not { } workspace) return DefaultKeyPath(startPath);
        var configured = (await workspace.LoadConfigAsync(ct)).Signing?.KeyPath;
        return string.IsNullOrWhiteSpace(configured)
            ? DefaultKeyPath(workspace.WorkspacePath)
            : Path.Combine(workspace.WorkspacePath, configured);
    }

    /// <summary>The key id of a public key file; null when it is missing or not a public key.</summary>
    private static string? ReadPublicKeyId(string path)
    {
        try
        {
            return TrustedKey.FromPem(System.Text.Encoding.UTF8.GetString(SigningKeyStore.ReadBounded(path))).KeyId;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IsKeyLoadFailure(Exception ex) =>
        ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException;

    public Task<ServiceResult<SignResult>> SignAsync(SignRequest r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(r.Path))
            return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.Usage, "sign.pathMissing", "No file or folder to sign given."));
        if (!Directory.Exists(r.Path) && !File.Exists(r.Path))
            return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.Failure, "sign.pathNotFound", $"'{r.Path}' does not exist."));

        var keys = new List<SigningKey>();
        var keyWarnings = new StringWriter();
        try
        {
            try
            {
                if (r.KeyPaths.Count == 0) keys.Add(SigningKeyStore.Resolve(null, keyWarnings));
                else foreach (var path in r.KeyPaths) keys.Add(SigningKeyStore.Resolve(path, keyWarnings));
            }
            catch (Exception ex) when (IsKeyLoadFailure(ex))
            {
                return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.NotConfigured, "signing.keyUnavailable", ex.Message,
                    $"pass --key <file>, or set {SigningKeyStore.EnvVar} to the PEM text of the private key"));
            }

            var distinct = keys.DistinctBy(k => k.KeyId).ToList();
            var signed = Directory.Exists(r.Path)
                ? ArtifactSigner.SignTree(r.Path, distinct, r.Add)
                : [ArtifactSigner.SignFile(r.Path, distinct, r.Add)];
            if (signed.Count == 0)
                return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.Failure, "sign.noTargets",
                    $"No manifest.json.zst or channel.json found under '{r.Path}'."));

            return Task.FromResult(ServiceResult<SignResult>.Success(
                new SignResult(signed, [.. distinct.Select(k => k.KeyId)]), [.. KeyWarnings(keyWarnings)]));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
        {
            // A malformed existing envelope (--add), too many signatures, or a file that is not signable.
            return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.VerificationFailed, "sign.failed", ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ServiceResult<SignResult>.Fail(ExitCodes.Failure, "sign.io", ex.Message));
        }
        finally
        {
            foreach (var key in keys) key.Dispose();
        }
    }

    private static IEnumerable<ServiceWarning> KeyWarnings(StringWriter writer) =>
        writer.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => new ServiceWarning("signing.keyPermissions",
                line.StartsWith("warning: ", StringComparison.Ordinal) ? line["warning: ".Length..] : line));
}
