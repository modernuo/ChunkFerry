using System.Text;
using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Tests.Credentials;

public class CredentialStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"chunkferry_creds_{Guid.NewGuid():N}");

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
        Region = "auto",
        AccessKey = "AKIA_FILE",
        SecretKey = "secret-file",
        SessionToken = "token-file",
        CloudflareToken = "cf-token"
    };

    [Fact]
    public void Env_AllSet_Loads()
    {
        var store = new EnvCredentialStore(Env(
            ("CHUNKFERRY_S3_REGION", "eu-west-1"),
            ("CHUNKFERRY_S3_ACCESS_KEY", "AK"),
            ("CHUNKFERRY_S3_SECRET_KEY", "SK")));

        var load = store.Load();

        Assert.Null(load.Error);
        var c = Assert.IsType<S3Credentials>(load.Credentials);
        Assert.Equal(("eu-west-1", "AK", "SK"), (c.Region, c.AccessKey, c.SecretKey));
        Assert.True(store.IsConfigured);
    }

    [Theory]
    [InlineData("CHUNKFERRY_S3_ENDPOINT")]
    [InlineData("CHUNKFERRY_S3_BUCKET")]
    [InlineData("CHUNKFERRY_S3_PREFIX")]
    [InlineData("CHUNKFERRY_S3_PUBLIC_URL")]
    public void Env_WhereToPublish_IsNotReadFromTheEnvironment(string variable)
    {
        Assert.False(new EnvCredentialStore(Env((variable, "x"))).IsConfigured);
        Assert.DoesNotContain(variable, EnvCredentialStore.AllVariables);
    }

    [Fact]
    public void File_WithTheOldStorageFields_StillLoads()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, """
            {"endpoint":"https://e","bucket":"b","region":"auto","accessKey":"AK","secretKey":"SK","prefix":"p","publicUrl":"https://cdn"}
            """);

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Error);
        Assert.Equal(("auto", "AK", "SK"), (load.Credentials!.Region, load.Credentials.AccessKey, load.Credentials.SecretKey));
    }

    [Fact]
    public void Env_KeysOnly_DefaultsRegion()
    {
        var load = new EnvCredentialStore(Env(("CHUNKFERRY_S3_ACCESS_KEY", "AK"), ("CHUNKFERRY_S3_SECRET_KEY", "SK"))).Load();

        Assert.Null(load.Error);
        Assert.Equal("us-east-1", load.Credentials!.Region);
    }

    [Fact]
    public void Env_SessionToken_Loads()
    {
        var load = new EnvCredentialStore(Env(("CHUNKFERRY_S3_ACCESS_KEY", "AK"), ("CHUNKFERRY_S3_SECRET_KEY", "SK"),
            ("CHUNKFERRY_S3_SESSION_TOKEN", "TOKEN"))).Load();

        Assert.Equal("TOKEN", load.Credentials!.SessionToken);
    }

    [Fact]
    public void Env_SessionTokenWithoutKeys_ReturnsErrorWithoutTheToken()
    {
        var store = new EnvCredentialStore(Env(("CHUNKFERRY_S3_SESSION_TOKEN", "TOKENVALUE789")));

        Assert.True(store.IsConfigured);
        Assert.Contains("CHUNKFERRY_S3_ACCESS_KEY and CHUNKFERRY_S3_SECRET_KEY are not", store.Load().Error);
        Assert.DoesNotContain("TOKENVALUE789", store.Load().Error);
    }

    [Fact]
    public void Env_AccessKeyWithoutSecret_ReturnsErrorNamingVariable()
    {
        var load = new EnvCredentialStore(Env(("CHUNKFERRY_S3_ACCESS_KEY", "AKVALUE123"))).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("CHUNKFERRY_S3_SECRET_KEY is not", load.Error);
        Assert.DoesNotContain("AKVALUE123", load.Error);
    }

    [Fact]
    public void Env_SecretWithoutAccessKey_ReturnsErrorNamingVariable()
    {
        var load = new EnvCredentialStore(Env(("CHUNKFERRY_S3_SECRET_KEY", "SKVALUE456"))).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("CHUNKFERRY_S3_ACCESS_KEY is not", load.Error);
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

    [Fact]
    public void Chain_EnvWinsOverFile_NoMerge()
    {
        var file = new PosixFileCredentialStore(P("credentials.json"));
        file.Save(Sample());

        var chain = CredentialStoreFactory.Create(
            Env(("CHUNKFERRY_S3_ACCESS_KEY", "AK_ENV"), ("CHUNKFERRY_S3_SECRET_KEY", "SK_ENV")), _dir, isWindows: false);
        var load = chain.Load();

        Assert.Null(load.Error);
        Assert.Equal("AK_ENV", load.Credentials!.AccessKey);
        // No merging: fields the environment does not set stay unset rather than coming from the file.
        Assert.Null(load.Credentials.CloudflareToken);
        Assert.Null(load.Credentials.SessionToken);
    }

    [Fact]
    public void Chain_PartialEnv_IsErrorEvenWhenFileExists()
    {
        new PosixFileCredentialStore(P("credentials.json")).Save(Sample());

        var load = CredentialStoreFactory.Create(Env(("CHUNKFERRY_S3_ACCESS_KEY", "AK")), _dir, isWindows: false).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("CHUNKFERRY_S3_SECRET_KEY", load.Error);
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
        Assert.Contains("CHUNKFERRY_S3_ACCESS_KEY", load.Error);
        Assert.Contains(P("credentials.json"), load.Error);
    }

    [Fact]
    public void Chain_SaveAndDelete_GoToFile_EvenWhenEnvSet()
    {
        var chain = CredentialStoreFactory.Create(Env(("CHUNKFERRY_S3_ACCESS_KEY", "AK")), _dir, isWindows: false);

        chain.Save(Sample());
        Assert.True(File.Exists(P("credentials.json")));
        Assert.True(chain.Delete());
        Assert.False(File.Exists(P("credentials.json")));
        Assert.False(chain.Delete());
    }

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
    public void Factory_DefaultConfigDirectory_WindowsUsesUserProfile()
    {
        var dir = CredentialStoreFactory.DefaultConfigDirectory(Env(), isWindows: true);

        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".chunkferry"), dir);
    }

    [Fact]
    public void Factory_DefaultConfigDirectory_PosixUsesXdg()
    {
        Assert.Equal(Path.Combine("/xdg", "chunkferry"),
            CredentialStoreFactory.DefaultConfigDirectory(Env(("XDG_CONFIG_HOME", "/xdg")), isWindows: false));
        Assert.Equal(Path.Combine("/home/me", ".config", "chunkferry"),
            CredentialStoreFactory.DefaultConfigDirectory(Env(("HOME", "/home/me")), isWindows: false));
    }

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

    [Fact]
    public void File_OnlyCloudflareToken_IsAnError()
    {
        var path = P("credentials.json");
        File.WriteAllText(path, """{"cloudflareToken":"cf-only"}""");

        var load = new PosixFileCredentialStore(path).Load();

        Assert.Null(load.Credentials);
        Assert.Contains("no access key or secret key", load.Error);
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
            $"credentials are stored unencrypted in {path} (mode 0600); prefer CHUNKFERRY_S3_* environment variables",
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
        Assert.Equal("token-file", load.Credentials.SessionToken);
        Assert.Equal("cf-token", load.Credentials.CloudflareToken);
        // Encrypted at rest: the secrets never appear in the file.
        var stored = Encoding.UTF8.GetString(File.ReadAllBytes(P("credentials.protected")));
        Assert.DoesNotContain("secret-file", stored);
        Assert.DoesNotContain("token-file", stored);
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
