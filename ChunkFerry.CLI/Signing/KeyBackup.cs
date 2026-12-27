using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Signing;

/// <summary>
/// The file <c>key export</c> writes: a standard <c>ENCRYPTED PRIVATE KEY</c> PEM (PKCS#8, AES-256, PBKDF2-SHA256), so
/// other tools can open it too. A copy can be attacked offline, so the password has a minimum length and each guess
/// costs <see cref="Iterations"/> rounds.
/// </summary>
internal static class KeyBackup
{
    public const int MinPasswordLength = 12;

    private const int Iterations = 600_000;
    private const string Label = "ENCRYPTED PRIVATE KEY";

    public static bool IsBackup(ReadOnlySpan<char> text) => text.Contains($"-----BEGIN {Label}-----", StringComparison.Ordinal);

    public static byte[] Encrypt(SigningKey key, string password)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(key.ExportPrivateKeyPem());
        var parameters = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations);
        return Encoding.ASCII.GetBytes(ecdsa.ExportEncryptedPkcs8PrivateKeyPem(UnicodeDecomposition.Decompose(password), parameters) + "\n");
    }

    /// <summary>Throws <see cref="InvalidDataException"/> for a wrong password or a file that is not a key backup.</summary>
    public static SigningKey Decrypt(string path, string password)
    {
        var text = Encoding.UTF8.GetString(SigningKeyStore.ReadBounded(path));
        if (!IsBackup(text)) throw new InvalidDataException($"'{path}' is not a key backup made by 'chunkferry key export'.");
        try
        {
            using var ecdsa = ECDsa.Create();
            // Keyboards enter accented characters in different forms, so backups use one. Older ones have it as typed.
            var decomposed = UnicodeDecomposition.Decompose(password);
            try { ecdsa.ImportFromEncryptedPem(text, decomposed); }
            catch (CryptographicException) when (decomposed != password) { ecdsa.ImportFromEncryptedPem(text, password); }
            return SigningKey.FromPem(ecdsa.ExportPkcs8PrivateKeyPem());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new InvalidDataException($"The key backup '{path}' could not be opened: the password is wrong or the file is damaged.", ex);
        }
    }
}
