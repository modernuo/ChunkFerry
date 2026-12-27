using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Signing;

/// <summary>
/// Stores and loads the private signing key. On Windows the default file is DPAPI-protected (current user), recognisable
/// by <see cref="DpapiHeader"/>; <c>plaintext</c> writes portable PEM. Elsewhere the file is always PEM, created 0600.
/// Private keys are never kept in workspace JSON: the only sources are a file path and <see cref="EnvVar"/>.
/// </summary>
public static class SigningKeyStore
{
    public const string EnvVar = "CHUNKFERRY_SIGNING_KEY";

    /// <summary>Holds the password of <c>key export</c> and <c>key import</c> when nobody can be asked.</summary>
    public const string PasswordEnvVar = "CHUNKFERRY_KEY_PASSWORD";

    /// <summary>Marks a DPAPI-protected key file (followed by the protected PEM bytes).</summary>
    public static ReadOnlySpan<byte> DpapiHeader => "PSDPAPI1\n"u8;

    private const int MaxKeyFileBytes = 64 * 1024;

    /// <summary>Key files are a few hundred bytes; larger files are not looked at by <see cref="IsPrivateKey"/>.</summary>
    internal const int MaxDetectedKeyBytes = 8 * 1024;

    /// <summary>Whether a file holds a private key that can sign releases, protected or not, or a key backup.</summary>
    internal static bool IsPrivateKey(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(DpapiHeader)) return true;
        if (content.IndexOf(" PRIVATE KEY-----"u8) < 0) return false;
        var text = Encoding.UTF8.GetString(content);
        if (KeyBackup.IsBackup(text)) return true;
        try
        {
            using var key = SigningKey.FromPem(text);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException)
        {
            return false; // another kind of key
        }
    }

    // Never suggests a new key first: launchers already shipped would not trust it.
    private const string RestoreHint = "Restore your backup with 'chunkferry key import'.";

    /// <summary>
    /// Writes the private key to <paramref name="path"/>. Refuses to replace an existing file unless
    /// <paramref name="overwrite"/>. DPAPI-protected on Windows unless <paramref name="plaintext"/>.
    /// </summary>
    public static void Save(string path, SigningKey key, bool plaintext, bool overwrite = false)
    {
        var pem = Encoding.UTF8.GetBytes(key.ExportPrivateKeyPem());
        try
        {
            WriteOwnerOnly(path, !plaintext && OperatingSystem.IsWindows() ? Protect(pem) : pem, overwrite);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pem);
        }
    }

    /// <summary>Writes a file in one step (0600 on Unix), creating its folder. Throws when it exists, unless <paramref name="overwrite"/>.</summary>
    internal static void WriteOwnerOnly(string path, byte[] bytes, bool overwrite)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        if (!overwrite && File.Exists(full)) throw new IOException($"The file '{path}' already exists.");

        string? temp = null;
        try
        {
            // Write beside the target and move into place, so a failure never loses the old key or leaves a partial file.
            temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(temp, options))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite);
            temp = null;
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The bytes of a key or key backup file, refusing one too large to be either.</summary>
    internal static byte[] ReadBounded(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Signing key file not found: {path}", path);
        if (new FileInfo(path).Length > MaxKeyFileBytes)
            throw new InvalidDataException($"Signing key file is over {MaxKeyFileBytes} bytes: {path}");
        return File.ReadAllBytes(path);
    }

    /// <summary>Loads a key file (DPAPI or PEM). On Unix, warns on <paramref name="warn"/> when the mode is wider than 0600.</summary>
    public static SigningKey Load(string path, TextWriter? warn = null)
    {
        var bytes = ReadBounded(path);

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                (warn ?? Console.Error).WriteLine(
                    $"warning: signing key {path} has mode {Convert.ToString((int)mode, 8)}; it should be 600 (chmod 600 \"{path}\").");
        }

        byte[]? pem = null;
        try
        {
            if (bytes.AsSpan().StartsWith(DpapiHeader))
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException($"This key file is DPAPI-protected and can only be read on Windows by the user who created it. {RestoreHint}");
                try
                {
                    pem = Unprotect(bytes.AsSpan(DpapiHeader.Length).ToArray());
                }
                catch (CryptographicException ex)
                {
                    throw new InvalidDataException(
                        $"The signing key file '{path}' could not be decrypted by this Windows user. {RestoreHint}", ex);
                }
            }
            else pem = bytes;
            var text = Encoding.UTF8.GetString(pem);
            if (KeyBackup.IsBackup(text))
                throw new InvalidDataException($"'{path}' is a password-protected key backup. Restore it first with 'chunkferry key import'.");
            try
            {
                return SigningKey.FromPem(text);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException($"The signing key file '{path}' is not a valid key. {RestoreHint}", ex);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (pem is not null) CryptographicOperations.ZeroMemory(pem);
        }
    }

    /// <summary>Loads the key from <see cref="EnvVar"/> (PEM text); null when the variable is unset or empty.</summary>
    public static SigningKey? LoadFromEnvironment()
    {
        var pem = Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(pem)) return null;
        try
        {
            return SigningKey.FromPem(pem);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"{EnvVar} must contain the PEM text of the private key, not a file path.", ex);
        }
    }

    /// <summary>An explicit path wins; otherwise the environment variable. Throws when neither is configured.</summary>
    public static SigningKey Resolve(string? path, TextWriter? warn = null)
    {
        if (!string.IsNullOrEmpty(path)) return Load(path, warn);
        return LoadFromEnvironment() ?? throw new InvalidOperationException(
            $"No signing key configured. Pass a key file path or set {EnvVar} to the PEM text of the private key.");
    }

    public static bool IsDpapiProtected(string path)
    {
        Span<byte> buf = stackalloc byte[9];
        using var fs = File.OpenRead(path);
        return fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false) == buf.Length && buf.SequenceEqual(DpapiHeader);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(byte[] pem)
    {
        var protectedBytes = ProtectedData.Protect(pem, null, DataProtectionScope.CurrentUser);
        var result = new byte[DpapiHeader.Length + protectedBytes.Length];
        DpapiHeader.CopyTo(result);
        protectedBytes.CopyTo(result, DpapiHeader.Length);
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Unprotect(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
}
