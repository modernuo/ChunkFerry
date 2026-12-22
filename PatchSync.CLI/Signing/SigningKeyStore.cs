using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using PatchSync.Common.Signing;

namespace PatchSync.CLI.Signing;

/// <summary>
/// Stores and loads the private signing key. On Windows the default file is DPAPI-protected (current user), recognisable
/// by <see cref="DpapiHeader"/>; <c>plaintext</c> writes portable PEM. Elsewhere the file is always PEM, created 0600.
/// Private keys are never kept in workspace JSON: the only sources are a file path and <see cref="EnvVar"/>.
/// </summary>
public static class SigningKeyStore
{
    public const string EnvVar = "PATCHSYNC_SIGNING_KEY";

    /// <summary>Marks a DPAPI-protected key file (followed by the protected PEM bytes).</summary>
    public static ReadOnlySpan<byte> DpapiHeader => "PSDPAPI1\n"u8;

    private const int MaxKeyFileBytes = 64 * 1024;

    /// <summary>
    /// Writes the private key to <paramref name="path"/>. Refuses to replace an existing file unless
    /// <paramref name="overwrite"/>. DPAPI-protected on Windows unless <paramref name="plaintext"/>.
    /// </summary>
    public static void Save(string path, SigningKey key, bool plaintext, bool overwrite = false)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        if (!overwrite && File.Exists(full)) throw new IOException($"The file '{path}' already exists.");

        var pem = Encoding.UTF8.GetBytes(key.ExportPrivateKeyPem());
        string? temp = null;
        try
        {
            var bytes = pem;
            if (!plaintext && OperatingSystem.IsWindows())
                bytes = Protect(pem);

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
            CryptographicOperations.ZeroMemory(pem);
            if (temp is not null) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Loads a key file (DPAPI or PEM). On Unix, warns on <paramref name="warn"/> when the mode is wider than 0600.</summary>
    public static SigningKey Load(string path, TextWriter? warn = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Signing key file not found: {path}", path);
        if (new FileInfo(path).Length > MaxKeyFileBytes)
            throw new InvalidDataException($"Signing key file is over {MaxKeyFileBytes} bytes: {path}");

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                (warn ?? Console.Error).WriteLine(
                    $"warning: signing key {path} has mode {Convert.ToString((int)mode, 8)}; it should be 600 (chmod 600 \"{path}\").");
        }

        var bytes = File.ReadAllBytes(path);
        byte[]? pem = null;
        try
        {
            if (bytes.AsSpan().StartsWith(DpapiHeader))
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("This key file is DPAPI-protected and can only be read on Windows by the user who created it. Regenerate it with --plaintext for portable use.");
                try
                {
                    pem = Unprotect(bytes.AsSpan(DpapiHeader.Length).ToArray());
                }
                catch (CryptographicException ex)
                {
                    throw new InvalidDataException(
                        $"The signing key file '{path}' could not be decrypted by this Windows user. Regenerate it with keygen, or use a --plaintext PEM key.", ex);
                }
            }
            else pem = bytes;
            try
            {
                return SigningKey.FromPem(Encoding.UTF8.GetString(pem));
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException($"The signing key file '{path}' is not a valid key. Regenerate it with keygen.", ex);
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

    /// <summary>True when the file starts with the DPAPI header.</summary>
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
