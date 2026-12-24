namespace ChunkFerry.CLI.Services;

/// <summary><c>keygen</c> and <c>sign</c>.</summary>
public interface IKeyService
{
    ServiceResult<KeygenResult> Keygen(KeygenRequest r);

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

/// <summary>
/// Signs <paramref name="Path"/> (manifest.json.zst or channel.json) or every such file under a folder, writing <c>.sig</c> beside each.
/// </summary>
/// <param name="KeyPaths">Private key files. Empty: <c>CHUNKFERRY_SIGNING_KEY</c>.</param>
/// <param name="Add">Keep existing signatures and add these (key rotation).</param>
public sealed record SignRequest(string Path, IReadOnlyList<string> KeyPaths, bool Add = false);

/// <param name="Signed">The <c>.sig</c> files written.</param>
/// <param name="KeyIds">The keys that signed.</param>
public sealed record SignResult(IReadOnlyList<string> Signed, IReadOnlyList<string> KeyIds);
