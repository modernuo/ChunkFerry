using System.Security.Cryptography;
using System.Text;
using PatchSync.CLI.Services.Credentials;

namespace PatchSync.CLI.Tests.Credentials;

public class CredentialStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"patchsync_creds_{Guid.NewGuid():N}");

    public CredentialStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => (string?)v.Value);
        return name => map.GetValueOrDefault(name);
    }

    private static S3Credentials Sample() => new()
    {
        Endpoint = "https://s3.example.com",
        Bucket = "bucket",
        Region = "auto",
        AccessKey = "AKIA_FILE",
        SecretKey = "secret-file",
        Prefix = "game",
        PublicUrl = "https://cdn.example.com",
        CloudflareToken = "cf-token"
    };

    // --- Environment ---

    [Fact]
    public void Env_AllSet_Loads()
    {
        var store = new EnvCredentialStore(Env(
            ("PATCHSYNC_S3_ENDPOINT", "https://e"),
            ("PATCHSYNC_S3_BUCKET", "b"),
            ("PATCHSYNC_S3_REGION", "eu-west-1"),
            ("PATCHSYNC_S3_ACCESS_KEY", "AK"),
            ("PATCHSYNC_S3_SECRET_KEY", "SK"),
            ("PATCHSYNC_S3_PREFIX", "p"),
            ("PATCHSYNC_S3_PUBLIC_URL", "https://cdn")));

        var load = store.Load();

        Assert.Null(load.Error);
        var c = Assert.IsType<S3Credentials>(load.Credentials);
        Assert.Equal(("https://e", "b", "eu-west-1", "AK", "SK", "p", "https://cdn"),
            (c.Endpoint, c.Bucket, c.Region, c.AccessKey, c.SecretKey, c.Prefix, c.PublicUrl));
        Assert.True(store.IsConfigured);
    }

    [Fact]
    public void Env_KeysOnly_DefaultsRegion()
    {
        var load = new EnvCredentialStore(Env(("PATCHSYNC_S3_ACCESS_KEY", "AK"), ("PATCHSYNC_S3_SECRET_KEY", "SK"))).Load();

        Assert.Null(load.Error);
        Assert.Equal("us-east-1", load.Credentials!.Region);
    }

    [Fact]
    public void Env_AccessKeyWithoutSecret_ReturnsErrorNamingVariable()
    {
        var load = new EnvCredentialStore(Env(("PATCHSYNC_S3_ACCESS_KEY", "AKVALUE123"))).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("PATCHSYNC_S3_SECRET_KEY is not", load.Error);
        Assert.DoesNotContain("AKVALUE123", load.Error);
    }

    [Fact]
    public void Env_SecretWithoutAccessKey_ReturnsErrorNamingVariable()
    {
        var load = new EnvCredentialStore(Env(("PATCHSYNC_S3_SECRET_KEY", "SKVALUE456"))).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("PATCHSYNC_S3_ACCESS_KEY is not", load.Error);
        Assert.DoesNotContain("SKVALUE456", load.Error);
    }

    [Fact]
    public void Env_NothingSet_IsNotConfigured()
    {
        var store = new EnvCredentialStore(Env());

        Assert.False(store.IsConfigured);
        Assert.NotNull(store.Load().Error);
        Assert.Throws<NotSupportedException>(() => store.Save(Sample()));
        Assert.Throws<NotSupportedException>(() => store.Delete());
    }

    // --- Chain ---

    [Fact]
    public void Chain_EnvWinsOverFile_NoMerge()
    {
        var file = new PosixFileCredentialStore(P("credentials.json"));
        file.Save(Sample());

        var chain = CredentialStoreFactory.Create(
            Env(("PATCHSYNC_S3_ACCESS_KEY", "AK_ENV"), ("PATCHSYNC_S3_SECRET_KEY", "SK_ENV")), _dir, isWindows: false);
        var load = chain.Load();

        Assert.Null(load.Error);
        Assert.Equal("AK_ENV", load.Credentials!.AccessKey);
        // No merging: fields the environment does not set stay unset rather than coming from the file.
        Assert.Null(load.Credentials.Endpoint);
        Assert.Null(load.Credentials.Bucket);
        Assert.Null(load.Credentials.CloudflareToken);
    }

    [Fact]
    public void Chain_PartialEnv_IsErrorEvenWhenFileExists()
    {
        new PosixFileCredentialStore(P("credentials.json")).Save(Sample());

        var load = CredentialStoreFactory.Create(Env(("PATCHSYNC_S3_ACCESS_KEY", "AK")), _dir, isWindows: false).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("PATCHSYNC_S3_SECRET_KEY", load.Error);
    }

    [Fact]
    public void Chain_NoEnv_FallsBackToFile()
    {
        new PosixFileCredentialStore(P("credentials.json")).Save(Sample());

        var load = CredentialStoreFactory.Create(Env(), _dir, isWindows: false).Load();

        Assert.Null(load.Error);
        Assert.Equal("AKIA_FILE", load.Credentials!.AccessKey);
        Assert.Equal("cf-token", load.Credentials.CloudflareToken);
    }

    [Fact]
    public void Chain_NothingAnywhere_ErrorNamesEnvVarsAndPath()
    {
        var load = CredentialStoreFactory.Create(Env(), _dir, isWindows: false).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("PATCHSYNC_S3_ACCESS_KEY", load.Error);
        Assert.Contains(P("credentials.json"), load.Error);
    }

    [Fact]
    public void Chain_SaveAndDelete_GoToFile_EvenWhenEnvSet()
    {
        var chain = CredentialStoreFactory.Create(Env(("PATCHSYNC_S3_ACCESS_KEY", "AK")), _dir, isWindows: false);

        chain.Save(Sample());
        Assert.True(File.Exists(P("credentials.json")));
        Assert.True(chain.Delete());
        Assert.False(File.Exists(P("credentials.json")));
        Assert.False(chain.Delete());
    }

    // --- Factory ---

    [Fact]
    public void Factory_Windows_PicksDpapi_OtherPicksPosix()
    {
        var win = CredentialStoreFactory.Create(Env(), _dir, isWindows: true);
        var dpapi = Assert.IsType<DpapiCredentialStore>(win.FileStore);
        Assert.Equal(P("credentials.protected"), dpapi.Path);

        var other = CredentialStoreFactory.Create(Env(), _dir, isWindows: false);
        var posix = Assert.IsType<PosixFileCredentialStore>(other.FileStore);
        Assert.Equal(P("credentials.json"), posix.Path);
    }

    [Fact]
    public void Factory_DefaultConfigDirectory_WindowsKeepsPreP7Location()
    {
        var dir = CredentialStoreFactory.DefaultConfigDirectory(Env(), isWindows: true);

        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".patchsync"), dir);
    }

    [Fact]
    public void Factory_DefaultConfigDirectory_PosixUsesXdg()
    {
        Assert.Equal(Path.Combine("/xdg", "patchsync"),
            CredentialStoreFactory.DefaultConfigDirectory(Env(("XDG_CONFIG_HOME", "/xdg")), isWindows: false));
        Assert.Equal(Path.Combine("/home/me", ".config", "patchsync"),
            CredentialStoreFactory.DefaultConfigDirectory(Env(("HOME", "/home/me")), isWindows: false));
    }

    // --- POSIX file ---

    [Fact]
    public void Posix_Save_CreatesMode0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var path = P("sub/credentials.json");

        new PosixFileCredentialStore(path).Save(Sample());

        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Posix_Load_LooseMode_WarnsAndTightens()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var path = P("credentials.json");
        var store = new PosixFileCredentialStore(path);
        store.Save(Sample());
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var load = store.Load();

        Assert.Null(load.Error);
        Assert.NotNull(load.Credentials);
        var warning = Assert.Single(load.Warnings);
        Assert.Contains("644", warning);
        Assert.Contains(path, warning);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Posix_Load_LooseModeWithoutOwnerRead_TightensToExactly0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var path = P("credentials.json");
        var store = new PosixFileCredentialStore(path);
        store.Save(Sample());
        if (OperatingSystem.IsWindows()) return;
        // 0244: masking with 0600 would leave 0200, a file its owner cannot read.
        File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var load = store.Load();

        Assert.Null(load.Error);
        Assert.NotNull(load.Credentials);
        Assert.Contains("244", Assert.Single(load.Warnings));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Posix_Save_TightensAnExistingDirectoryTo0700()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        if (OperatingSystem.IsWindows()) return;
        var dir = P("config");
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        new PosixFileCredentialStore(Path.Combine(dir, "credentials.json")).Save(Sample());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
    }

    /// <summary>A file written by an older PatchSync with only the Cloudflare purge token still yields the token.</summary>
    [Fact]
    public void File_OnlyCloudflareToken_LoadsTheToken_WithoutKeys()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, """{"cloudflareToken":"cf-only"}""");

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Error);
        Assert.Equal("cf-only", load.Credentials!.CloudflareToken);
        Assert.Null(load.Credentials.AccessKey);
        Assert.Null(load.Credentials.SecretKey);
    }

    [Fact]
    public void File_NoKeysAndNoToken_IsAnError()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, """{"bucket":"b"}""");

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("no access key or secret key", load.Error);
    }

    [Fact]
    public void Posix_Save_ReturnsPlaintextWarning()
    {
        var path = P("credentials.json");

        var warnings = new PosixFileCredentialStore(path).Save(Sample());

        Assert.Equal(
            $"credentials are stored unencrypted in {path} (mode 0600); prefer PATCHSYNC_S3_* environment variables",
            Assert.Single(warnings));
    }

    [Fact]
    public void Posix_RoundTrip_AndOverwrite()
    {
        var store = new PosixFileCredentialStore(P("credentials.json"));
        store.Save(Sample());
        var updated = Sample();
        updated.AccessKey = "AK2";
        store.Save(updated);

        var load = store.Load();

        Assert.Null(load.Error);
        Assert.Equal("AK2", load.Credentials!.AccessKey);
        Assert.Equal("secret-file", load.Credentials.SecretKey);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Posix_CorruptFile_ReturnsErrorNotException()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, "{ not json");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("re-enter credentials", load.Error);
    }

    [Fact]
    public void Posix_OversizedFile_ReturnsError()
    {
        var path = P("credentials.json");
        File.WriteAllBytes(path, new byte[1024 * 1024]);

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.NotNull(load.Error);
    }

    [Fact]
    public void Posix_StoredWithoutSecret_ReturnsError()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, """{"accessKey":"AK"}""");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("re-enter credentials", load.Error);
    }

    // --- DPAPI ---

    [Fact]
    public void Dpapi_RoundTrip()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var store = new DpapiCredentialStore(P("credentials.protected"));

        Assert.Empty(store.Save(Sample()));
        var load = store.Load();

        Assert.Null(load.Error);
        Assert.Equal("AKIA_FILE", load.Credentials!.AccessKey);
        Assert.Equal("secret-file", load.Credentials.SecretKey);
        Assert.Equal("cf-token", load.Credentials.CloudflareToken);
        // Encrypted at rest: the secret never appears in the file.
        Assert.DoesNotContain("secret-file", Encoding.UTF8.GetString(File.ReadAllBytes(P("credentials.protected"))));
    }

    [Fact]
    public void Dpapi_PreP7File_StillLoads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        if (!OperatingSystem.IsWindows()) return;
        // Exactly what the pre-P7 CredentialManager wrote: DPAPI(CurrentUser, no entropy) over camelCase JSON, no header.
        const string legacyJson =
            """{"endpoint":"https://s3.example.com","bucket":"b","region":"auto","accessKey":"AK_OLD","secretKey":"SK_OLD","prefix":null,"publicUrl":null,"cloudflareToken":null}""";
        var path = P("credentials.protected");
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(legacyJson), null, DataProtectionScope.CurrentUser));

        var load = new DpapiCredentialStore(path).Load();

        Assert.Null(load.Error);
        Assert.Equal(("https://s3.example.com", "b", "auto", "AK_OLD", "SK_OLD"),
            (load.Credentials!.Endpoint, load.Credentials.Bucket, load.Credentials.Region, load.Credentials.AccessKey, load.Credentials.SecretKey));
    }

    [Fact]
    public void Dpapi_CorruptBlob_ReturnsErrorNotException()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var path = P("credentials.protected");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);

        var load = new DpapiCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.Equal("credentials file could not be decrypted; re-enter credentials", load.Error);
    }

    [Fact]
    public void Dpapi_Missing_ReturnsError()
    {
        var load = new DpapiCredentialStore(P("credentials.protected")).Load();

        Assert.Null(load.Credentials);
        Assert.NotNull(load.Error);
    }

    [Fact]
    public void Dpapi_Delete()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var store = new DpapiCredentialStore(P("credentials.protected"));
        store.Save(Sample());

        Assert.True(store.Delete());
        Assert.False(store.Delete());
    }
}
