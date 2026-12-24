using System.Security.Cryptography;
using ChunkFerry.CLI.Signing;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// <c>keygen</c> and <c>sign</c>. Never prints key material: results carry key ids, paths and the public key only.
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
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                           or UnauthorizedAccessException or PlatformNotSupportedException)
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
