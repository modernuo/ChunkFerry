using System.Text.Json;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Tests.Commands;

/// <summary>Each command's options map to exactly the service request the plan's contract names.</summary>
public sealed class CommandParsingTests
{
    private static ServiceResult<T> Fail<T>(int exit, string code) => ServiceResult<T>.Fail(exit, code, "failed: " + code);

    #region Workspace

    [Fact]
    public async Task Workspace_Default_WalksUpFromCwd_Override_WithFlag()
    {
        var cli = new CliHarness { CurrentDirectory = Path.Combine(Path.GetTempPath(), "cwd") };

        await cli.RunAsync("status");
        await cli.RunAsync("status", "--workspace", "other");
        await cli.RunAsync("-w", "/abs/ws", "status");

        Assert.Equal(cli.CurrentDirectory, ((StatusRequest)cli.Services.Requests[0]).WorkspacePath);
        Assert.Equal(Path.Combine(cli.CurrentDirectory, "other"), ((StatusRequest)cli.Services.Requests[1]).WorkspacePath);
        // Rooted paths resolve against the CLI's current directory (its drive on Windows), not the test process's.
        Assert.Equal(Path.GetFullPath("/abs/ws", cli.CurrentDirectory), ((StatusRequest)cli.Services.Requests[2]).WorkspacePath);
    }

    [Fact]
    public async Task Workspace_RealStatus_FromNestedFolder_FindsParentWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "chunkferry_walkup_" + Guid.NewGuid().ToString("N"));
        try
        {
            await ReleaseTestHelper.InitWorkspaceAsync(root, "prod");
            var nested = Directory.CreateDirectory(Path.Combine(root, "game", "data")).FullName;
            var stdout = new StringWriter();

            var exit = await CliBuilder.RunAsync(OwnerServices.CreateDefault(), ["status", "--json"], stdout, new StringWriter(),
                _ => null, CliHost.Detached(nested), TestContext.Current.CancellationToken);

            Assert.Equal(0, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(Path.GetFullPath(root), doc.RootElement.GetProperty("data").GetProperty("workspace").GetProperty("path").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Parse_Status_MapsOptions()
    {
        var cli = new CliHarness();

        await cli.RunAsync("status", "-c", "beta", "--versions", "--files", "1.2.0", "--manifest", "https://cdn/m.json");

        var r = cli.Services.Single<StatusRequest>();
        Assert.Equal(("beta", true, "1.2.0", "https://cdn/m.json"), (r.Channel, r.IncludeVersions, r.FilesOfVersion, r.ManifestPath));
    }

    [Fact]
    public async Task Parse_Init_FolderStorageAndKey()
    {
        var cli = new CliHarness();

        await cli.RunAsync("init", "shard", "--name", "My Shard", "--channels", "prod, beta", "--channel", "beta", "--key", "k.key",
            "--endpoint", "https://s3", "--bucket", "b", "--public-url", "https://cdn", "--prefix", "p/", "--reconfigure");

        var r = cli.Services.Single<InitRequest>();
        Assert.Equal(Path.Combine(cli.CurrentDirectory, "shard"), r.Folder);
        Assert.Equal(("My Shard", "beta", "k.key", true), (r.Name, r.Channel, r.SigningKeyPath, r.Reconfigure));
        Assert.Equal(["prod", "beta"], r.Channels);
        Assert.Equal(new StorageSettings("https://s3", "b", "auto", "p/", "https://cdn"), r.Storage);
    }

    [Fact]
    public async Task Parse_Init_NoFolder_UsesWorkspaceFlagThenCwd()
    {
        var cli = new CliHarness();

        await cli.RunAsync("init");
        await cli.RunAsync("init", "-w", "ws");

        Assert.Equal(cli.CurrentDirectory, ((InitRequest)cli.Services.Requests[0]).Folder);
        Assert.Equal(Path.Combine(cli.CurrentDirectory, "ws"), ((InitRequest)cli.Services.Requests[1]).Folder);
        Assert.Null(((InitRequest)cli.Services.Requests[0]).Storage);
    }

    [Fact]
    public async Task Parse_Init_Quickstart_MapsToQuickstartRequest()
    {
        var cli = new CliHarness();

        await cli.RunAsync("init", "ws", "--quickstart", "--source", "game", "--target", "dir:out", "--version", "2.0.0", "--channel", "dev");

        var r = cli.Services.Single<QuickstartRequest>();
        Assert.Equal((Path.Combine(cli.CurrentDirectory, "ws"), "game", "2.0.0", "dev"), (r.WorkspaceFolder, r.SourceFolder, r.Version, r.Channel));
        Assert.Equal(new PublishTarget(Directory: "out"), r.Target);
    }

    [Fact]
    public async Task Parse_Init_QuickstartWithStorage_InitsFirst_ThenPublishesToChannelProfile()
    {
        var cli = new CliHarness();

        await cli.RunAsync("init", "--quickstart", "--source", "game", "--endpoint", "https://s3", "--bucket", "b", "--public-url", "https://cdn");

        Assert.NotNull(((InitRequest)cli.Services.Requests[0]).Storage);
        Assert.Equal(PublishTarget.ChannelProfile, ((QuickstartRequest)cli.Services.Requests[1]).Target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Init_Quickstart_MissingCredentials_Terminal_PromptsThenResumes(bool save)
    {
        var cli = new CliHarness();
        var questions = new List<string>();
        var backup = new ServiceWarning("signing.keyBackup", "Back up the private key", "/ws/k.key");
        cli.Services.Respond = (r, _) => r is QuickstartRequest && cli.Services.SessionCredentials.Count == 0
            ? new ServiceResult<QuickstartResult>(false, ExitCodes.NotConfigured, default,
                new ServiceError("quickstart.stepFailed", "Quickstart stopped at step 'publish': no credentials", "set CHUNKFERRY_S3_ACCESS_KEY",
                    "credentials.missing"), [backup])
            : null;
        cli.Host = cli.Terminal(q => { questions.Add(q); return save; }) with
        {
            PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = EnteredSecret },
        };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("init", "ws", "--quickstart", "--source", "game", "--target", "prod-cdn"));

        Assert.Equal(2, cli.Services.Requests.OfType<QuickstartRequest>().Count());
        Assert.Equal("Save the credentials to test store?", Assert.Single(questions));
        Assert.Equal(save ? 1 : 0, cli.Services.SavedCredentials.Count);
        Assert.Equal("AK", Assert.Single(cli.Services.SessionCredentials).AccessKey);
        // The failed run's key-backup warning survives the retry, once.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cli.Stderr.ToString(), "Back up the private key"));
        // The entered secret is never echoed.
        Assert.DoesNotContain(EnteredSecret, cli.Stdout.ToString());
        Assert.DoesNotContain(EnteredSecret, cli.Stderr.ToString());
    }

    private const string EnteredSecret = "sk-entered-7f3a9c";

    [Theory]
    [InlineData("--json")]
    [InlineData("--non-interactive")]
    [InlineData("CI")]
    public async Task Init_Quickstart_MissingCredentials_NotInteractive_NoPrompt_Exit3_HintNamesEnvironment(string mode)
    {
        var cli = new CliHarness();
        cli.Services.Respond = (r, _) => r is QuickstartRequest
            ? new ServiceResult<QuickstartResult>(false, ExitCodes.NotConfigured, default,
                new ServiceError("quickstart.stepFailed", "Quickstart stopped at step 'publish': no credentials",
                    "set CHUNKFERRY_S3_ACCESS_KEY and CHUNKFERRY_S3_SECRET_KEY", "credentials.missing"), [])
            : null;
        cli.Host = cli.Terminal();
        string[] args = ["init", "ws", "--quickstart", "--source", "game", "--target", "prod-cdn"];
        if (mode == "CI") cli.Environment["CI"] = "true";
        else args = [.. args, mode];

        Assert.Equal(ExitCodes.NotConfigured, await cli.RunAsync(args));

        Assert.Single(cli.Services.Requests.OfType<QuickstartRequest>());
        Assert.Empty(cli.Services.SessionCredentials);
        Assert.Contains("CHUNKFERRY_S3_ACCESS_KEY", cli.Stdout.ToString() + cli.Stderr.ToString());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Init_HumanNextSteps_AskForStorageOnlyWhenItIsMissing(bool storageConfigured, bool expectStorageStep)
    {
        var output = new StringWriter();

        HumanOutput.Init(output, new InitResult("/ws", "prod", false, ["prod"], true, storageConfigured));

        var text = output.ToString();
        Assert.Equal(expectStorageStep, text.Contains("to configure storage", StringComparison.Ordinal));
        Assert.Contains((expectStorageStep ? "2." : "1.") + " chunkferry build --channel prod", text);
    }

    [Theory]
    [InlineData("init", "--source", "game")]
    [InlineData("init", "--quickstart", "--target", "dir:out")]
    public async Task Parse_Init_QuickstartOptionMisuse_Exit2(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));
        Assert.Empty(cli.Services.Requests);
    }

    #endregion

    #region Release

    [Fact]
    public async Task Parse_Build_MapsOptionsToBuildRequest()
    {
        var cli = new CliHarness();

        await cli.RunAsync("build", "--source", "game", "--version", "1.2.0", "--channel", "beta", "--key", "k.key", "--base", "prod:1.1.0",
            "--managed", "vanilla-uo", "--notes", "n", "--tags", "t", "--force", "--dry-run", "--algorithm", "fastcdc-v1",
            "--min-chunk", "1024", "--avg-chunk", "4096", "--max-chunk", "16384");

        var r = cli.Services.Single<BuildRequest>();
        Assert.Equal(cli.CurrentDirectory, r.WorkspacePath);
        Assert.Equal(("game", "1.2.0", "beta", "k.key", "prod:1.1.0"), (r.SourceFolder, r.Version, r.Channel, r.SigningKeyPath, r.Base));
        Assert.Equal(("n", "t", true, true), (r.Notes, r.Tags, r.Force, r.DryRun));
        Assert.Equal(("fastcdc-v1", 1024, 4096, 16384), (r.Algorithm, r.MinChunk, r.AvgChunk, r.MaxChunk));
        Assert.Equal(UopPresets.VanillaUo, r.Managed);
    }

    [Fact]
    public async Task Parse_Build_Defaults()
    {
        var cli = new CliHarness();

        await cli.RunAsync("build", "-v", "1.0.0", "--source", "game");

        var r = cli.Services.Single<BuildRequest>();
        Assert.Equal(("game", "", null, null, false, 0), (r.SourceFolder, r.Channel, r.Algorithm, r.Managed, r.Force, r.MinChunk));
    }

    [Fact]
    public async Task Parse_Build_ManagedUoPack_MapsToPackPreset()
    {
        var cli = new CliHarness();

        await cli.RunAsync("build", "-v", "1.0.0", "--managed", "uo-pack");

        Assert.Same(UoPackPresets.Pack, cli.Services.Single<BuildRequest>().Managed);
    }

    [Fact]
    public async Task Parse_Build_UnknownManagedPreset_Exit2_ListsPresets()
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("build", "-v", "1.0.0", "--managed", "nope"));

        Assert.Empty(cli.Services.Requests);
        Assert.Contains("vanilla-uo", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Parse_Publish_MapsOptions_TargetDir()
    {
        var cli = new CliHarness();

        await cli.RunAsync("publish", "-v", "1.0.0", "-c", "beta", "--target", "dir:mirror", "--force", "--key", "k.key", "--skip-channel-json");

        var r = cli.Services.Single<PublishRequest>();
        Assert.Equal(("1.0.0", "beta", true, "k.key", true), (r.Version, r.Channel, r.Force, r.SigningKeyPath, r.SkipChannelJson));
        Assert.Equal(new PublishTarget(Directory: "mirror"), r.Target);
    }

    [Fact]
    public async Task Parse_Publish_NoVersion_IsNewestStaged_ChannelProfile()
    {
        var cli = new CliHarness();

        await cli.RunAsync("publish");

        var r = cli.Services.Single<PublishRequest>();
        Assert.Null(r.Version);
        Assert.Equal(PublishTarget.ChannelProfile, r.Target);
    }

    [Fact]
    public async Task Publish_MissingCredentials_Terminal_PromptsSavesAndRetries()
    {
        var cli = new CliHarness();
        var attempts = 0;
        var questions = new List<string>();
        cli.Services.Respond = (r, _) => r is PublishRequest && attempts++ == 0 ? Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing") : null;
        cli.Host = cli.Terminal(q => { questions.Add(q); return true; }) with
        {
            PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = "SK" },
        };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("publish"));

        Assert.Equal(2, attempts);
        Assert.Equal("Save the credentials to test store?", Assert.Single(questions));
        Assert.Equal("AK", Assert.Single(cli.Services.SavedCredentials).AccessKey);
        Assert.Equal("AK", Assert.Single(cli.Services.SessionCredentials).AccessKey);
        Assert.Contains("Credentials saved to test store", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Publish_MissingCredentials_DeclineSave_UsesThemForThisRunOnly()
    {
        var cli = new CliHarness();
        var attempts = 0;
        cli.Services.Respond = (r, _) => r is PublishRequest && attempts++ == 0 ? Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing") : null;
        cli.Host = cli.Terminal(_ => false) with { PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = "SK" } };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("publish"));

        Assert.Equal(2, attempts);
        Assert.Empty(cli.Services.SavedCredentials);
        Assert.Equal("AK", Assert.Single(cli.Services.SessionCredentials).AccessKey);
        Assert.DoesNotContain("saved", cli.Stderr.ToString());
    }

    [Theory]
    [InlineData(true, "--to", "1.0.0")]
    [InlineData(false, "--to", "1.0.0")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rollback_MissingCredentials_Terminal_PromptsLikeTheTui_SavesOnlyWhenAgreed(bool save, params string[] args)
    {
        var cli = new CliHarness();
        var questions = new List<string>();
        cli.Services.Respond = (r, _) => r is RollbackRequest && cli.Services.SessionCredentials.Count == 0
            ? Fail<RollbackResult>(ExitCodes.NotConfigured, "credentials.missing")
            : null;
        cli.Host = cli.Terminal(q =>
        {
            questions.Add(q);
            return q.StartsWith("Save", StringComparison.Ordinal) ? save : true;
        }) with { PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = "SK" } };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync(["rollback", .. args]));

        Assert.Equal("Save the credentials to test store?", questions[0]);
        Assert.Equal(save ? 1 : 0, cli.Services.SavedCredentials.Count);
        Assert.Equal("AK", Assert.Single(cli.Services.SessionCredentials).AccessKey);
        var rollbacks = cli.Services.Requests.OfType<RollbackRequest>().ToList();
        Assert.False(rollbacks[^1].DryRun);
        Assert.Equal("1.0.0", rollbacks[^1].ToVersion);
    }

    [Fact]
    public async Task Publish_MissingCredentials_SaveFails_WarnsAndStillPublishes()
    {
        var cli = new CliHarness { Services = new RecordingServices { SaveThrows = new IOException("disk full") } };
        var attempts = 0;
        cli.Services.Respond = (r, _) => r is PublishRequest && attempts++ == 0 ? Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing") : null;
        cli.Host = cli.Terminal(_ => true) with { PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = "SK" } };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("publish"));

        Assert.Single(cli.Services.SessionCredentials);
        Assert.Contains("warning: Could not save the credentials to test store (disk full)", cli.Stderr.ToString());
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--non-interactive")]
    [InlineData("CI")]
    public async Task Publish_MissingCredentials_NotInteractive_NoPrompt_Exit3(string mode)
    {
        var cli = new CliHarness();
        cli.Services.Respond = (r, _) => Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing");
        cli.Host = cli.Terminal();
        string[] args = mode == "CI" ? ["publish"] : ["publish", mode];
        if (mode == "CI") cli.Environment["CI"] = "true";

        Assert.Equal(ExitCodes.NotConfigured, await cli.RunAsync(args));
        Assert.Single(cli.Services.Requests);
    }

    [Fact]
    public async Task Parse_Promote_Options()
    {
        var cli = new CliHarness();

        await cli.RunAsync("promote", "--version", "1.0.0", "--from", "beta", "--to", "prod", "--as", "1.0.1", "--force");

        Assert.Equal(new PromoteRequest(cli.CurrentDirectory, "1.0.0", "beta", "prod", "1.0.1", true), Assert.Single(cli.Services.Requests));
    }

    [Theory]
    [InlineData("promote", "--from", "beta", "--to", "prod")]
    [InlineData("promote", "--version", "1.0.0", "--to", "prod")]
    [InlineData("promote", "--version", "1.0.0", "--from", "beta")]
    [InlineData("promote", "beta:1.0.0", "prod")]
    public async Task Parse_Promote_MissingPart_Exit2(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));
        Assert.Empty(cli.Services.Requests);
    }

    [Fact]
    public async Task Promote_TargetExists_Terminal_ConfirmsThenForces()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (r, _) => r is PromoteRequest { Force: false } ? Fail<PromoteResult>(ExitCodes.Failure, "promote.targetExists") : null;
        var questions = new List<string>();
        cli.Host = cli.Terminal(q => { questions.Add(q); return true; });

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("promote", "--version", "1.0.0", "--from", "beta", "--to", "prod"));

        Assert.Contains("prod/1.0.0 already exists", Assert.Single(questions));
        Assert.True(((PromoteRequest)cli.Services.Requests[1]).Force);
    }

    [Fact]
    public async Task Parse_Rollback_To()
    {
        var cli = new CliHarness();

        await cli.RunAsync("rollback", "--channel", "beta", "--to", "1.0.0", "--target", "dir:out", "--key", "k.key");

        Assert.Equal(new RollbackRequest(cli.CurrentDirectory, "beta", "1.0.0", new PublishTarget(Directory: "out"), "k.key"),
            cli.Services.Single<RollbackRequest>());
    }

    [Fact]
    public async Task Rollback_NoTo_NonInteractive_Exit2_NoServiceCall()
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("rollback"));

        Assert.Empty(cli.Services.Requests);
        Assert.Contains("--to", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Rollback_NoTo_Terminal_DryRunConfirmThenRollsBackToPlannedVersion()
    {
        var cli = new CliHarness();
        cli.Host = cli.Terminal(_ => true);

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("rollback"));

        Assert.True(((RollbackRequest)cli.Services.Requests[0]).DryRun);
        var real = (RollbackRequest)cli.Services.Requests[1];
        Assert.Equal((false, "1.0.0"), (real.DryRun, real.ToVersion));
    }

    #endregion

    #region Maintenance: files, versions, init --clear-credentials

    [Fact]
    public async Task Parse_Files_SetStrategy_AddRemove()
    {
        var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("files", "set-strategy", "*.uop", "alwayscompressed", "-c", "beta", "-v", "1.0.0", "--reason", "big"));
        Assert.Equal(0, await cli.RunAsync("files", "add", "Data/**", "--strategy", "Delta"));
        Assert.Equal(0, await cli.RunAsync("files", "remove", "Mods/**"));

        Assert.Equal(new FileStrategyRequest(cli.CurrentDirectory, "*.uop", UpdateStrategy.AlwaysCompressed, "beta", "1.0.0", "big"),
            cli.Services.Requests[0]);
        Assert.Equal(new ManagedRuleEditRequest(cli.CurrentDirectory, "Data/**", true, UpdateStrategy.Delta), cli.Services.Requests[1]);
        Assert.Equal(new ManagedRuleEditRequest(cli.CurrentDirectory, "Mods/**", false), cli.Services.Requests[2]);
        Assert.Contains("a.uop  Delta -> AlwaysCompressed", cli.Stdout.ToString());
    }

    [Theory]
    [InlineData("files", "set-strategy", "*.uop", "Bogus")]
    [InlineData("files", "set-strategy", "*.uop", "1")]
    [InlineData("files", "add", "x", "--strategy", "nope")]
    [InlineData("files")]
    [InlineData("versions")]
    [InlineData("versions", "cleanup", "--keep", "many")]
    public async Task Parse_Maintenance_Invalid_Exit2_NoServiceCall(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));

        Assert.Empty(cli.Services.Requests);
    }

    [Fact]
    public async Task Parse_Versions_Cleanup()
    {
        var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("versions", "cleanup"));
        Assert.Equal(0, await cli.RunAsync("versions", "cleanup", "-c", "beta", "--keep", "3", "--dry-run"));

        Assert.Equal(new VersionsCleanupRequest(cli.CurrentDirectory), cli.Services.Requests[0]);
        Assert.Equal(new VersionsCleanupRequest(cli.CurrentDirectory, "beta", 3, true), cli.Services.Requests[1]);
        Assert.Contains("Deleted 1 local version(s)", cli.Stdout.ToString());
    }

    [Fact]
    public async Task Init_ClearCredentials_DeletesStore_NoInit()
    {
        var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("init", "--clear-credentials", "--json"));

        Assert.Equal(1, cli.Services.Deletes);
        Assert.Empty(cli.Services.Requests);
        using var doc = JsonDocument.Parse(cli.Stdout.ToString());
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("deleted").GetBoolean());
        Assert.Equal("test store", data.GetProperty("store").GetString());
        Assert.False(data.GetProperty("environmentConfigured").GetBoolean());
    }

    [Fact]
    public async Task Init_ClearCredentials_EnvironmentSet_Warns_WithQuickstart_Exit2()
    {
        var cli = new CliHarness { Services = new RecordingServices { DeleteReturns = false } };
        cli.Environment[EnvCredentialStore.AccessKey] = "AK";

        Assert.Equal(0, await cli.RunAsync("init", "--clear-credentials"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("init", "--clear-credentials", "--quickstart"));

        Assert.Contains("No stored credentials (test store)", cli.Stdout.ToString());
        Assert.Contains("warning: CHUNKFERRY_S3_* environment variables are set", cli.Stderr.ToString());
        Assert.Equal(1, cli.Services.Deletes);
    }

    [Fact]
    public async Task Init_ClearCredentials_RealChain_DeletesOnlyTheFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chunkferry_cred_" + Guid.NewGuid().ToString("N"));
        try
        {
            var env = new Dictionary<string, string?>();
            var chain = CredentialStoreFactory.Create(name => env.GetValueOrDefault(name), dir, isWindows: false);
            chain.Save(new S3Credentials { AccessKey = "AK", SecretKey = "SK" });
            var file = Path.Combine(dir, PosixFileCredentialStore.FileName);
            Assert.True(File.Exists(file));
            var output = new StringWriter();

            Assert.Equal(0, await CliBuilder.RunAsync(new OwnerServices(chain), ["init", "--clear-credentials"], output, output,
                name => env.GetValueOrDefault(name), CliHost.Detached(dir), TestContext.Current.CancellationToken));

            Assert.False(File.Exists(file));
            Assert.Null(chain.Load().Credentials);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    #endregion

    #region Keys

    [Fact]
    public async Task Parse_Keygen_And_Sign()
    {
        var cli = new CliHarness();

        await cli.RunAsync("keygen");
        await cli.RunAsync("keygen", "--out", "k.key", "--force", "--plaintext");
        await cli.RunAsync("sign", "release", "--key", "a.key", "-k", "b.key", "--add");

        Assert.Equal(new KeygenRequest(KeyService.DefaultKeyFile), cli.Services.Requests[0]);
        Assert.Equal(new KeygenRequest("k.key", true, true), cli.Services.Requests[1]);
        var sign = (SignRequest)cli.Services.Requests[2];
        Assert.Equal(("release", true), (sign.Path, sign.Add));
        Assert.Equal(["a.key", "b.key"], sign.KeyPaths);
    }

    [Fact]
    public async Task Init_Quickstart_MissingKey_RefusedBeforeStorageSettingsAreApplied()
    {
        var cli = new CliHarness();

        var code = await cli.RunAsync("init", "ws", "--quickstart", "--source", "game", "--key", "release.key", "--endpoint", "https://s3",
            "--bucket", "b", "--public-url", "https://cdn");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Empty(cli.Services.Requests);
        Assert.Contains("release.key", cli.Stderr.ToString());
    }

    private const string BackupPassword = "correct horse battery";

    [Fact]
    public async Task Parse_KeyExport_And_Import_PasswordFromEnvironment()
    {
        var cli = new CliHarness();
        cli.Environment[SigningKeyStore.PasswordEnvVar] = BackupPassword;

        Assert.Equal(0, await cli.RunAsync("key", "export", "--out", "b.keybackup", "--key", "a.key", "--force"));
        Assert.Equal(0, await cli.RunAsync("key", "import", "b.keybackup", "--out", "c.key", "--plaintext", "--force"));

        string Full(string name) => Path.GetFullPath(name, cli.CurrentDirectory);
        Assert.Equal(new KeyExportRequest(cli.CurrentDirectory, Full("b.keybackup"), BackupPassword, Full("a.key"), true), cli.Services.Requests[0]);
        Assert.Equal(new KeyImportRequest(cli.CurrentDirectory, Full("b.keybackup"), BackupPassword, Full("c.key"), true, true),
            cli.Services.Requests[1]);
        Assert.DoesNotContain(BackupPassword, cli.Stdout.ToString() + cli.Stderr);
    }

    [Fact]
    public async Task KeyExport_NoBackupPath_Exit2()
    {
        var cli = new CliHarness();
        cli.Environment[SigningKeyStore.PasswordEnvVar] = BackupPassword;

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("key", "export"));
        Assert.Empty(cli.Services.Requests);
    }

    [Theory]
    [InlineData("export", "--out")]
    [InlineData("import", null)]
    public async Task Key_NoPassword_NonInteractive_Exit2_NamesTheVariable(string command, string? option)
    {
        var cli = new CliHarness();

        string[] args = option is null ? ["key", command, "b.keybackup"] : ["key", command, option, "b.keybackup"];
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));

        Assert.Empty(cli.Services.Requests);
        Assert.Contains(SigningKeyStore.PasswordEnvVar, cli.Stderr.ToString());
    }

    [Fact]
    public async Task KeyExport_Terminal_AsksTwice_ImportAsksOnce()
    {
        var cli = new CliHarness();
        var asked = 0;
        cli.Host = cli.Terminal() with { PromptSecret = (_, _) => { asked++; return BackupPassword; } };

        Assert.Equal(0, await cli.RunAsync("key", "export", "--out", "b.keybackup"));
        Assert.Equal(2, asked);
        Assert.Equal(0, await cli.RunAsync("key", "import", "b.keybackup"));
        Assert.Equal(3, asked);
        Assert.Equal(BackupPassword, ((KeyExportRequest)cli.Services.Requests[0]).Password);
    }

    [Fact]
    public async Task KeyExport_Terminal_PasswordsDiffer_Exit2_NothingWritten()
    {
        var cli = new CliHarness();
        var answers = new Queue<string>([BackupPassword, "correct horse batterz"]);
        cli.Host = cli.Terminal() with { PromptSecret = (_, _) => answers.Dequeue() };

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("key", "export", "--out", "b.keybackup"));

        Assert.Empty(cli.Services.Requests);
        Assert.Contains("do not match", cli.Stderr.ToString());
    }

    #endregion

    #region Player tools

    [Fact]
    public async Task Parse_Patch_RepeatableTrustedKey()
    {
        var cli = new CliHarness();

        await cli.RunAsync("patch", "--url", "https://cdn/prod/", "--install", "game", "--trusted-key", "a.pem", "--trusted-key", "b.pem",
            "--version", "1.0.0", "--multi-range", "--allow-unsigned", "--channel-id", "prod");

        var r = cli.Services.Single<PlayerRequest>();
        Assert.Equal(["a.pem", "b.pem"], r.TrustedKeyFiles);
        Assert.Equal(("https://cdn/prod/", "game", "1.0.0", true, true, false, "prod"),
            (r.Url, r.InstallPath, r.Version, r.MultiRange, r.AllowUnsigned, r.RestoreModified, r.ExpectedChannelId));
    }

    [Fact]
    public async Task Parse_Scan_FailIfOutdated()
    {
        var cli = new CliHarness();

        await cli.RunAsync("scan", "-u", "https://cdn/", "--install", "game", "--fail-if-outdated", "--details");
        await cli.RunAsync("scan", "-u", "https://cdn/", "--install", "game");

        var (first, failIfOutdated) = ((PlayerRequest, bool))cli.Services.Requests[0];
        Assert.Equal("game", first.InstallPath);
        Assert.True(failIfOutdated);
        Assert.False((((PlayerRequest, bool))cli.Services.Requests[1]).Item2);
    }

    [Fact]
    public async Task Parse_Repair_RestoreModified_Verify()
    {
        var cli = new CliHarness();

        await cli.RunAsync("repair", "-u", "https://cdn/", "--install", "game", "--restore-modified");
        await cli.RunAsync("verify", "-u", "https://cdn/", "--install", "game");

        Assert.True(((PlayerRequest)cli.Services.Requests[0]).RestoreModified);
        Assert.False(((PlayerRequest)cli.Services.Requests[1]).RestoreModified);
    }

    [Theory]
    [InlineData("patch", "--install", "game")]
    [InlineData("scan", "--url", "https://cdn/")]
    [InlineData("verify")]
    public async Task Parse_Player_MissingUrlOrInstall_Exit2(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));
        Assert.Empty(cli.Services.Requests);
        Assert.Contains("Missing required option", cli.Stderr.ToString());
    }

    #endregion

    #region Cancellation

    [Fact]
    public async Task Cancellation_Returns130()
    {
        using var cts = new CancellationTokenSource();
        var cli = new CliHarness();
        cli.Services.Respond = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return null;
        };

        Assert.Equal(ExitCodes.Cancelled, await cli.RunWithTokenAsync(["build", "-v", "1.0.0", "--json"], cts.Token));

        using var doc = JsonDocument.Parse(cli.Stdout.ToString());
        Assert.Equal("cancelled", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(ExitCodes.Cancelled, doc.RootElement.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Timeout_CancellationNotRequestedByUser_Exit5_NetworkTimeout()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");

        Assert.Equal(ExitCodes.Network, await cli.RunAsync("publish", "--json"));

        using var doc = JsonDocument.Parse(cli.Stdout.ToString());
        Assert.Equal("network.timeout", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task UnexpectedException_Json_OneEnvelope_Exit1_NoTrace()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => throw new InvalidOperationException("boom");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("status", "--json"));

        var stdout = cli.Stdout.ToString().TrimEnd();
        Assert.DoesNotContain('\n', stdout);
        using var doc = JsonDocument.Parse(stdout);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("internal.unexpected", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("boom", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task UnexpectedException_Human_MessageOnly_TraceWithDebug()
    {
        var plain = new CliHarness();
        plain.Services.Respond = (_, _) => throw new InvalidOperationException("boom");
        var debug = new CliHarness();
        debug.Services.Respond = (_, _) => throw new InvalidOperationException("boom");
        debug.Environment["CHUNKFERRY_DEBUG"] = "1";

        Assert.Equal(ExitCodes.Failure, await plain.RunAsync("files", "add", "x"));
        Assert.Equal(ExitCodes.Failure, await debug.RunAsync("files", "add", "x", "--json"));

        Assert.Contains("error: Unexpected error: boom", plain.Stderr.ToString());
        Assert.DoesNotContain(" at ", plain.Stderr.ToString());
        Assert.Equal("", plain.Stdout.ToString());
        Assert.Contains("System.InvalidOperationException: boom", debug.Stderr.ToString());
        Assert.Contains(" at ", debug.Stderr.ToString());
        using var doc = JsonDocument.Parse(debug.Stdout.ToString());
        Assert.Equal("files add", doc.RootElement.GetProperty("command").GetString());
    }

    [Fact]
    public async Task CtrlC_DuringPrompts_Returns130_NothingSaved()
    {
        using var credentialsCts = new CancellationTokenSource();
        var credentials = new CliHarness();
        credentials.Services.Respond = (r, _) => r is PublishRequest ? Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing") : null;
        credentials.Host = credentials.Terminal() with
        {
            PromptCredentials = ct =>
            {
                credentialsCts.Cancel();
                ct.ThrowIfCancellationRequested();
                return null;
            },
        };
        using var confirmCts = new CancellationTokenSource();
        var confirm = new CliHarness();
        confirm.Services.Respond = (r, _) => r is PublishRequest ? Fail<PublishResult>(ExitCodes.NotConfigured, "credentials.missing") : null;
        confirm.Host = confirm.Terminal() with
        {
            PromptCredentials = _ => new S3Credentials { AccessKey = "AK", SecretKey = "SK" },
            Confirm = (_, _, ct) =>
            {
                confirmCts.Cancel();
                ct.ThrowIfCancellationRequested();
                return true;
            },
        };

        Assert.Equal(ExitCodes.Cancelled, await credentials.RunWithTokenAsync(["publish"], credentialsCts.Token));
        Assert.Equal(ExitCodes.Cancelled, await confirm.RunWithTokenAsync(["publish"], confirmCts.Token));

        Assert.Single(confirm.Services.Requests);
        Assert.Empty(confirm.Services.SavedCredentials);
        Assert.Empty(confirm.Services.SessionCredentials);
        Assert.Contains("error: Cancelled.", confirm.Stderr.ToString());
    }

    [Fact]
    public async Task Cancellation_ServiceCancelledResult_Returns130()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => Fail<PatchOutcome>(ExitCodes.Cancelled, "cancelled");

        Assert.Equal(ExitCodes.Cancelled, await cli.RunAsync("patch", "-u", "https://cdn/", "--install", "game"));
    }

    #endregion
}
