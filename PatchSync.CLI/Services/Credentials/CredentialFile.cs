using System.Security.Cryptography;
using System.Text.Json;

namespace PatchSync.CLI.Services.Credentials;

/// <summary>File plumbing shared by the DPAPI and POSIX stores: bounded reads, atomic owner-only writes, parsing.</summary>
internal static class CredentialFile
{
    /// <summary>Credentials are a few hundred bytes; anything larger is not ours and is refused before allocation.</summary>
    public const int MaxBytes = 64 * 1024;

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string MissingError(string path) =>
        $"no credentials found: set {EnvCredentialStore.AccessKey} and {EnvCredentialStore.SecretKey}, or save credentials to {path}";

    /// <summary>Reads the file, or returns an error when it is missing, too large or unreadable.</summary>
    public static byte[]? TryRead(string path, out string? error)
    {
        error = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > MaxBytes)
            {
                error = $"credentials file {path} is over {MaxBytes} bytes; delete it and re-enter credentials";
                return null;
            }
            var bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            error = MissingError(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"credentials file {path} could not be read: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Parses stored JSON; a file without both keys is reported as an error, never half-loaded. The exception is a file
    /// holding only a Cloudflare purge token (older versions saved it on its own): it loads with null keys, so the purge
    /// still finds the token and an S3 publish reports <c>credentials.missing</c>.
    /// </summary>
    public static CredentialLoad Parse(ReadOnlySpan<byte> json, string path, IReadOnlyList<string> warnings)
    {
        S3Credentials? credentials;
        try
        {
            credentials = JsonSerializer.Deserialize(json, CredentialJsonContext.Default.S3Credentials);
        }
        catch (JsonException)
        {
            return CredentialLoad.Failed($"credentials file {path} is not valid; re-enter credentials", warnings);
        }
        if (credentials is not null && string.IsNullOrEmpty(credentials.AccessKey) && string.IsNullOrEmpty(credentials.SecretKey)
            && !string.IsNullOrEmpty(credentials.CloudflareToken))
            return CredentialLoad.Found(new S3Credentials { CloudflareToken = credentials.CloudflareToken }, warnings);
        if (credentials is null || string.IsNullOrEmpty(credentials.AccessKey) || string.IsNullOrEmpty(credentials.SecretKey))
            return CredentialLoad.Failed($"credentials file {path} has no access key or secret key; re-enter credentials", warnings);
        return CredentialLoad.Found(credentials, warnings);
    }

    public static byte[] Serialize(S3Credentials credentials) =>
        JsonSerializer.SerializeToUtf8Bytes(credentials, CredentialJsonContext.Default.S3Credentials);

    /// <summary>
    /// Writes beside the target and moves into place, so a failure never loses the old file or leaves a partial one. On
    /// Unix the temp file is created 0600 (no 0644 window) and the directory is 0700, an existing one tightened.
    /// </summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
        }
        else
        {
            const UnixFileMode ownerOnly = OwnerReadWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(dir, ownerOnly);
            if (File.GetUnixFileMode(dir) != ownerOnly) File.SetUnixFileMode(dir, ownerOnly);
        }

        string? temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = OwnerReadWrite;
            using (var fs = new FileStream(temp, options))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
            temp = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (temp is not null) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool Delete(string path)
    {
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}
