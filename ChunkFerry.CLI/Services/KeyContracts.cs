namespace ChunkFerry.CLI.Services;

/// <summary><c>keygen</c>, <c>key export</c>, <c>key import</c> and <c>sign</c>.</summary>
public interface IKeyService
{
    ServiceResult<KeygenResult> Keygen(KeygenRequest r);

    /// <summary>Writes a password-protected copy of the private key that any PC can restore.</summary>
    Task<ServiceResult<KeyBackupResult>> ExportAsync(KeyExportRequest r, CancellationToken ct);

    /// <summary>Restores a key from <see cref="ExportAsync"/>'s file, with its public key beside it.</summary>
    Task<ServiceResult<KeygenResult>> ImportAsync(KeyImportRequest r, CancellationToken ct);

    Task<ServiceResult<SignResult>> SignAsync(SignRequest r, CancellationToken ct);
}

/// <summary>
/// Generates an ECDSA P-256 signing key pair: the private key at <paramref name="OutPath"/>, the public key at
/// <c>&lt;OutPath&gt;.pub.pem</c>. Never overwrites either without <paramref name="Force"/>.
/// </summary>
/// <param name="Plaintext">Write a portable PEM; otherwise the private key is DPAPI-protected on Windows (PEM, mode 0600, elsewhere).</param>
public sealed record KeygenRequest(string OutPath, bool Force = false, bool Plaintext = false);

/// <param name="PublicKeyBase64">The public key as base64 SubjectPublicKeyInfo DER.</param>
/// <param name="DpapiProtected">The private key file can only be read by this Windows user.</param>
public sealed record KeygenResult(string KeyId, string PrivatePath, string PublicPemPath, string PublicKeyBase64, bool DpapiProtected);

/// <param name="WorkspacePath">Where to look for the workspace whose configured key is used when <paramref name="KeyPath"/> is null.</param>
/// <param name="KeyPath">Private key file. Null: the workspace's <c>signing.keyPath</c>, else the default key file.</param>
/// <param name="Force">Replace an existing file at <paramref name="BackupPath"/>.</param>
public sealed record KeyExportRequest(string WorkspacePath, string BackupPath, string Password, string? KeyPath = null, bool Force = false)
{
    /// <summary>Leaves the password out.</summary>
    public override string ToString() => $"{nameof(KeyExportRequest)} {{ KeyPath = {KeyPath}, BackupPath = {BackupPath} }}";
}

public sealed record KeyBackupResult(string KeyId, string KeyPath, string BackupPath);

/// <param name="WorkspacePath">As <see cref="KeyExportRequest.WorkspacePath"/>.</param>
/// <param name="OutPath">Where the private key goes. Null: the workspace's <c>signing.keyPath</c>, else the default key file.</param>
/// <param name="Force">Replace an existing private key file; never one whose public key is a different key.</param>
/// <param name="Plaintext">As <see cref="KeygenRequest"/>.</param>
public sealed record KeyImportRequest(string WorkspacePath, string BackupPath, string Password, string? OutPath = null,
    bool Force = false, bool Plaintext = false)
{
    /// <summary>Leaves the password out.</summary>
    public override string ToString() => $"{nameof(KeyImportRequest)} {{ BackupPath = {BackupPath}, OutPath = {OutPath} }}";
}

/// <summary>
/// Signs <paramref name="Path"/> (manifest.json.zst or channel.json) or every such file under a folder, writing <c>.sig</c> beside each.
/// </summary>
/// <param name="KeyPaths">Private key files. Empty: <c>CHUNKFERRY_SIGNING_KEY</c>.</param>
/// <param name="Add">Keep existing signatures and add these (key rotation).</param>
public sealed record SignRequest(string Path, IReadOnlyList<string> KeyPaths, bool Add = false);

/// <param name="Signed">The <c>.sig</c> files written.</param>
/// <param name="KeyIds">The keys that signed.</param>
public sealed record SignResult(IReadOnlyList<string> Signed, IReadOnlyList<string> KeyIds);
