using System.Security.Cryptography;

namespace PatchSync.CLI.Services.Credentials;

/// <summary>
/// Linux and macOS credential file: plaintext JSON created with mode 0600 (D12; the OS keychain is post-v1). Every save
/// returns a warning that the file is unencrypted; a load that finds group or other bits warns and tightens the mode.
/// </summary>
public sealed class PosixFileCredentialStore(string path) : ICredentialStore
{
    public const string FileName = "credentials.json";

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Path { get; } = path;

    public string Description => $"unencrypted file {Path}";

    public CredentialLoad Load()
    {
        var warnings = new List<string>();
        if (!OperatingSystem.IsWindows() && File.Exists(Path))
        {
            var mode = File.GetUnixFileMode(Path);
            if ((mode & ~OwnerReadWrite) != 0)
            {
                var octal = Convert.ToString((int)mode, 8);
                try
                {
                    File.SetUnixFileMode(Path, OwnerReadWrite);
                    warnings.Add($"credentials file {Path} had mode {octal}; tightened to 600");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return CredentialLoad.Failed(
                        $"credentials file {Path} has mode {octal} and could not be tightened; run chmod 600 \"{Path}\"");
                }
            }
        }

        var bytes = CredentialFile.TryRead(Path, out var error);
        if (bytes is null) return CredentialLoad.Failed(error!, warnings);
        try
        {
            return CredentialFile.Parse(bytes, Path, warnings);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public IReadOnlyList<string> Save(S3Credentials credentials)
    {
        CredentialFile.WriteAtomic(Path, CredentialFile.Serialize(credentials));
        return [PlaintextWarning(Path)];
    }

    public bool Delete() => CredentialFile.Delete(Path);

    public static string PlaintextWarning(string path) =>
        $"credentials are stored unencrypted in {path} (mode 0600); prefer PATCHSYNC_S3_* environment variables";
}
