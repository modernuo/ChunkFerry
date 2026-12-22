using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PatchSync.CLI.Services.Credentials;

/// <summary>
/// Windows credential file: camelCase JSON protected with DPAPI (<see cref="DataProtectionScope.CurrentUser"/>, no
/// entropy, no header), the same blob the pre-P7 <c>CredentialManager</c> wrote, so existing files keep loading.
/// DPAPI protects against other users and copied files, not against programs running as the same user.
/// </summary>
public sealed class DpapiCredentialStore(string path) : ICredentialStore
{
    public const string FileName = "credentials.protected";

    public const string DecryptError = "credentials file could not be decrypted; re-enter credentials";

    public string Path { get; } = path;

    public string Description => $"DPAPI-encrypted file {Path}";

    public CredentialLoad Load()
    {
        if (!OperatingSystem.IsWindows())
            return CredentialLoad.Failed($"DPAPI credential storage is only available on Windows; set the PATCHSYNC_S3_* environment variables");

        var blob = CredentialFile.TryRead(Path, out var error);
        if (blob is null) return CredentialLoad.Failed(error!);

        byte[] json;
        try
        {
            json = Unprotect(blob);
        }
        catch (CryptographicException)
        {
            // Corrupt, or protected by another Windows user or machine.
            return CredentialLoad.Failed(DecryptError);
        }
        try
        {
            return CredentialFile.Parse(json, Path, []);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    public IReadOnlyList<string> Save(S3Credentials credentials)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI credential storage is only available on Windows.");

        var json = CredentialFile.Serialize(credentials);
        try
        {
            CredentialFile.WriteAtomic(Path, Protect(json));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
        return [];
    }

    public bool Delete() => CredentialFile.Delete(Path);

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] Unprotect(byte[] blob) => ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
}
