using PatchSync.CLI.Build;
using PatchSync.CLI.Services;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;

namespace PatchSync.CLI.Tests.Services;

/// <summary>
/// <see cref="WorkspaceService"/> maintenance (P7 T8 fix round, R-32): <c>files set-strategy</c>, <c>files add</c> /
/// <c>files remove</c> and <c>versions cleanup</c>.
/// </summary>
public sealed class WorkspaceMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "patchsync_maint_" + Guid.NewGuid().ToString("N"));
    private readonly WorkspaceService _service = new();

    public WorkspaceMaintenanceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Workspace => Path.Combine(_root, "ws");

    private async Task<WorkspaceManager> BuiltAsync(params string[] versions)
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");
        var seed = 0;
        foreach (var version in versions)
        {
            var source = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src" + ++seed),
                ("client.exe", ReleaseTestHelper.Random(50_000, seed)),
                ("data/a.uop", ReleaseTestHelper.Random(20_000, seed + 100)),
                ("data/b.uop", ReleaseTestHelper.Random(20_000, seed + 200)));
            await ReleaseTestHelper.BuildAsync(manager, "prod", version, source);
        }
        return manager;
    }

    private static async Task SetStatusAsync(WorkspaceManager manager, string version, VersionStatus status, DateTime at)
    {
        var metadata = (await manager.LoadVersionMetadataAsync("prod", version, Ct))!;
        metadata.Status = status;
        metadata.Build.BuiltAt = at;
        await manager.SaveVersionMetadataAsync("prod", version, metadata, Ct);
    }

    // ---- files set-strategy ----

    [Fact]
    public async Task SetFileStrategy_DefaultsToNewestBuilt_ChangesMatchingFiles()
    {
        var manager = await BuiltAsync("1.0.0", "1.0.1");
        await SetStatusAsync(manager, "1.0.0", VersionStatus.Superseded, DateTime.UtcNow.AddDays(-1));

        var result = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, "*.uop", UpdateStrategy.AlwaysCompressed), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("1.0.1", result.Data!.Version);
        Assert.Equal(["data/a.uop", "data/b.uop"], result.Data.Changed.Select(c => c.Path).Order());
        Assert.All(result.Data.Changed, c => Assert.Equal(UpdateStrategy.AlwaysCompressed, c.Strategy));
        Assert.Contains(result.Warnings, w => w.Code == "files.republish");
        var files = await new FileOperationsService(manager).ListFilesAsync("prod", "1.0.1", Ct);
        Assert.Equal(UpdateStrategy.AlwaysCompressed, files.Single(f => f.Path == "data/a.uop").Strategy);
        Assert.NotEqual(UpdateStrategy.AlwaysCompressed, files.Single(f => f.Path == "client.exe").Strategy);
    }

    [Theory]
    [InlineData("data/../x", "files.invalidPattern")]
    [InlineData("[ab].uop", "files.invalidPattern")]
    public async Task SetFileStrategy_InvalidPattern_Usage(string pattern, string code)
    {
        await BuiltAsync("1.0.0");

        var result = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, pattern, UpdateStrategy.Delta), Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal(code, result.Error!.Code);
    }

    [Fact]
    public async Task SetFileStrategy_Delete_NoMatch_UnknownVersion_Fail()
    {
        await BuiltAsync("1.0.0");

        var delete = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, "*.uop", UpdateStrategy.Delete), Ct);
        var noMatch = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, "*.nothing", UpdateStrategy.Delta), Ct);
        var unknown = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, "*.uop", UpdateStrategy.Delta, Version: "9.9.9"), Ct);
        var traversal = await _service.SetFileStrategyAsync(new FileStrategyRequest(Workspace, "*.uop", UpdateStrategy.Delta, Version: ".."), Ct);

        Assert.Equal("files.invalidStrategy", delete.Error!.Code);
        Assert.Equal("files.noMatch", noMatch.Error!.Code);
        Assert.Equal("files.versionNotFound", unknown.Error!.Code);
        Assert.Equal("files.versionNotFound", traversal.Error!.Code);
    }

    /// <summary>
    /// An invalid <c>version.json</c> is <c>workspace.corrupt</c> (exit 3) naming the file, like <c>status --files</c>,
    /// not an unexpected error.
    /// </summary>
    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"schemaVersion":1,"version":"1.0.0","status":"NoSuchStatus"}""")]
    public async Task SetFileStrategy_InvalidVersionJson_WorkspaceCorrupt(string content)
    {
        var manager = await BuiltAsync("1.0.0");
        var path = manager.GetVersionMetadataPath("prod", "1.0.0");
        await File.WriteAllTextAsync(path, content, Ct);

        foreach (var version in new[] { "1.0.0", null })
        {
            var result = await _service.SetFileStrategyAsync(
                new FileStrategyRequest(Workspace, "*.uop", UpdateStrategy.AlwaysCompressed, Version: version), Ct);

            Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
            Assert.Equal("workspace.corrupt", result.Error!.Code);
            Assert.Contains(path, result.Error.Message);
            Assert.Contains("build the version again", result.Error.Hint);
        }
    }

    // ---- files add / remove ----

    [Fact]
    public async Task EditManagedRules_AddThenRemove_WritesConfig()
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");

        var add = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "Data/**", true, UpdateStrategy.AlwaysCompressed), Ct);
        Assert.True(add.Ok, add.Error?.Message);
        Assert.True(add.Data!.Changed);
        Assert.Contains(add.Warnings, w => w.Code == "files.rulesMode" && w.Message.Contains("'**'")
                                           && w.Message.Contains("deleted from players' machines"));
        var managed = (await manager.LoadConfigAsync(Ct)).Defaults!.Managed!;
        Assert.Equal([("include", "**", (UpdateStrategy?)null), ("include", "Data/**", UpdateStrategy.AlwaysCompressed)],
            managed.Rules!.Select(x => (x.Kind, x.Pattern, x.Strategy)));
        Assert.Equal(ManagedMode.Rules, managed.ToManagedSet().Mode);

        var again = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "data/**", true, UpdateStrategy.AlwaysCompressed), Ct);
        Assert.False(again.Data!.Changed);
        Assert.DoesNotContain(again.Warnings, w => w.Code == "files.rulesMode");

        var remove = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "Data/**", false), Ct);
        Assert.True(remove.Ok, remove.Error?.Message);
        // An exclude makes the paths unmanaged: nothing is deleted on players' machines.
        var unmanaged = Assert.Single(remove.Warnings);
        Assert.Equal("files.unmanaged", unmanaged.Code);
        Assert.Contains("stay on players' machines", unmanaged.Message);
        managed = (await manager.LoadConfigAsync(Ct)).Defaults!.Managed!;
        Assert.Equal("**", Assert.Single(managed.Rules!).Pattern);
        Assert.Equal(["Data/**"], managed.Exclude!);

        // Removing the last include rule leaves rules mode without one: rejected by the config validation.
        var lastInclude = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "**", false), Ct);
        Assert.Equal("files.invalidRule", lastInclude.Error!.Code);

        // Adding it back drops the exclusion.
        await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "Data/**", true), Ct);
        managed = (await manager.LoadConfigAsync(Ct)).Defaults!.Managed!;
        Assert.Null(managed.Exclude);
        Assert.Equal(2, managed.Rules!.Count);
    }

    [Fact]
    public async Task EditManagedRules_InvalidPattern_Usage_ConfigUntouched()
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");
        var before = await File.ReadAllTextAsync(manager.ConfigPath, Ct);

        var result = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "C:/x", true), Ct);
        var strategyOnExclude = await _service.EditManagedRulesAsync(
            new ManagedRuleEditRequest(Workspace, "a/**", false, UpdateStrategy.Delta), Ct);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal("files.invalidPattern", result.Error!.Code);
        Assert.Equal("files.invalidStrategy", strategyOnExclude.Error!.Code);
        Assert.Equal(before, await File.ReadAllTextAsync(manager.ConfigPath, Ct));
    }

    [Fact]
    public async Task EditManagedRules_ExplicitExactMode_ConvertsToRulesWithAllFiles()
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");
        var config = await manager.LoadConfigAsync(Ct);
        config.Defaults ??= new BuildDefaults();
        config.Defaults.Managed = new ManagedConfig { Mode = "exact" };
        await manager.SaveConfigAsync(config, Ct);

        var result = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "logs/**", false), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["files.rulesMode", "files.unmanaged"], result.Warnings.Select(w => w.Code));
        var managed = (await manager.LoadConfigAsync(Ct)).Defaults!.Managed!;
        Assert.Equal("rules", managed.Mode);
        Assert.Equal("**", Assert.Single(managed.Rules!).Pattern);
        Assert.Equal(["logs/**"], managed.Exclude!);
    }

    // ---- the next build after files add / remove on an exact workspace ----

    private string GameSource() => ReleaseTestHelper.WriteTree(Path.Combine(_root, "game"),
        ("client.exe", ReleaseTestHelper.Random(30_000, 1)),
        ("uo.cfg", ReleaseTestHelper.Random(1_000, 2)),
        ("Data/a.uop", ReleaseTestHelper.Random(20_000, 3)),
        ("Data/settings/b.cfg", ReleaseTestHelper.Random(1_000, 4)),
        ("logs/today.txt", ReleaseTestHelper.Random(1_000, 5)),
        ("logs/old/1.txt", ReleaseTestHelper.Random(1_000, 6)));

    private async Task<List<VersionFileInfo>> BuildFilesAsync(WorkspaceManager manager, string source, string version)
    {
        var build = await new ReleaseService(new NoCredentials()).BuildAsync(
            new BuildRequest(Workspace, source, version, "prod", CompressionLevel: 3), null, Ct);
        Assert.True(build.Ok, build.Error?.Message);
        return await new FileOperationsService(manager).ListFilesAsync("prod", version, Ct);
    }

    [Fact]
    public async Task ExactWorkspace_FilesAdd_NextBuildKeepsEveryFile_WithTheNewStrategy()
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");
        var source = GameSource();
        var exact = await BuildFilesAsync(manager, source, "1.0.0");

        var add = await _service.EditManagedRulesAsync(
            new ManagedRuleEditRequest(Workspace, "*.cfg", true, UpdateStrategy.UpdateIfNotModified), Ct);
        Assert.True(add.Ok, add.Error?.Message);
        var rules = await BuildFilesAsync(manager, source, "1.0.1");

        Assert.Equal(6, exact.Count);
        Assert.Equal(exact.Select(f => f.Path).Order(), rules.Select(f => f.Path).Order());
        Assert.All(rules.Where(f => f.Path.EndsWith(".cfg")), f => Assert.Equal(UpdateStrategy.UpdateIfNotModified, f.Strategy));
        Assert.All(rules.Where(f => !f.Path.EndsWith(".cfg")),
            f => Assert.Equal(exact.Single(e => e.Path == f.Path).Strategy, f.Strategy));
    }

    [Fact]
    public async Task ExactWorkspace_FilesRemove_NextBuildExcludesOnlyThePattern()
    {
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(Workspace, "prod");
        var source = GameSource();
        var exact = await BuildFilesAsync(manager, source, "1.0.0");

        var remove = await _service.EditManagedRulesAsync(new ManagedRuleEditRequest(Workspace, "logs/**", false), Ct);
        Assert.True(remove.Ok, remove.Error?.Message);
        var rules = await BuildFilesAsync(manager, source, "1.0.1");

        Assert.Equal(exact.Select(f => f.Path).Where(p => !p.StartsWith("logs/")).Order(), rules.Select(f => f.Path).Order());
        Assert.Equal(4, rules.Count);
    }

    private sealed class NoCredentials : PatchSync.CLI.Services.Credentials.ICredentialStore
    {
        public PatchSync.CLI.Services.Credentials.CredentialLoad Load() => PatchSync.CLI.Services.Credentials.CredentialLoad.Failed("none");
        public IReadOnlyList<string> Save(PatchSync.CLI.Services.Credentials.S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }

    // ---- versions cleanup ----

    [Fact]
    public async Task Cleanup_KeepsNewestAndProtected_DryRunDeletesNothing()
    {
        var manager = await BuiltAsync("1", "2", "3", "4", "5");
        var t = DateTime.UtcNow.AddDays(-10);
        await SetStatusAsync(manager, "1", VersionStatus.Superseded, t.AddDays(1));
        await SetStatusAsync(manager, "2", VersionStatus.Live, t.AddDays(2));
        await SetStatusAsync(manager, "3", VersionStatus.Superseded, t.AddDays(3));
        await SetStatusAsync(manager, "4", VersionStatus.Superseded, t.AddDays(4));
        await SetStatusAsync(manager, "5", VersionStatus.Staged, t.AddDays(5));

        var dry = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 2, DryRun: true), Ct);

        Assert.True(dry.Ok, dry.Error?.Message);
        Assert.Equal(["1", "3"], dry.Data!.Deleted.Select(v => v.Version));
        Assert.Equal("2", Assert.Single(dry.Data.Protected).Version);
        Assert.True(dry.Data.BytesFreed > 0);
        Assert.Equal(5, manager.GetVersions("prod").Count());

        var real = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 2), Ct);

        Assert.True(real.Ok, real.Error?.Message);
        Assert.Equal(["1", "3"], real.Data!.Deleted.Select(v => v.Version));
        Assert.Equal(["2", "4", "5"], manager.GetVersions("prod").Order());
    }

    private static async Task SetChannelStateAsync(WorkspaceManager manager, string? current, params string[] liveInHistory)
    {
        var state = await manager.LoadChannelStateAsync("prod", Ct) ?? new ChannelState { ChannelId = "prod", DisplayName = "prod" };
        state.Current = current is null ? null : new CurrentVersionInfo { Version = current };
        foreach (var version in liveInHistory)
        {
            state.History.RemoveAll(h => h.Version == version);
            state.History.Add(new VersionHistoryEntry { Version = version, Status = VersionStatus.Live });
        }
        await manager.SaveChannelStateAsync("prod", state, Ct);
    }

    [Fact]
    public async Task Cleanup_NeverDeletesTheCurrentOrAHistoryLiveVersion_WhateverVersionJsonSays()
    {
        var manager = await BuiltAsync("1", "2", "3", "4");
        var t = DateTime.UtcNow.AddDays(-10);
        for (var i = 1; i <= 4; i++) await SetStatusAsync(manager, i.ToString(), VersionStatus.Superseded, t.AddDays(i));
        await SetChannelStateAsync(manager, current: "1", liveInHistory: "2");

        var result = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 1), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["3"], result.Data!.Deleted.Select(v => v.Version));
        Assert.Equal(["1", "2"], result.Data.Protected.Select(v => v.Version).Order());
        Assert.Equal(["1", "2", "4"], manager.GetVersions("prod").Order());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    public async Task Cleanup_MissingOrCorruptVersionJson_IsProtected(string damage)
    {
        var manager = await BuiltAsync("1", "2", "3");
        var t = DateTime.UtcNow.AddDays(-10);
        for (var i = 1; i <= 3; i++) await SetStatusAsync(manager, i.ToString(), VersionStatus.Superseded, t.AddDays(i));
        var metadataPath = manager.GetVersionMetadataPath("prod", "1");
        if (damage == "missing") File.Delete(metadataPath);
        else await File.WriteAllTextAsync(metadataPath, "{ not json", Ct);

        var result = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 1), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["2"], result.Data!.Deleted.Select(v => v.Version));
        var kept = Assert.Single(result.Data.Protected);
        Assert.Equal("1", kept.Version);
        Assert.Null(kept.Status);
        Assert.True(manager.VersionExists("prod", "1"));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("Publishing")]
    [InlineData("Building")]
    public async Task Cleanup_LockedPublishingOrBuilding_IsProtected(string kind)
    {
        var manager = await BuiltAsync("1", "2", "3");
        var t = DateTime.UtcNow.AddDays(-10);
        for (var i = 1; i <= 3; i++) await SetStatusAsync(manager, i.ToString(), VersionStatus.Superseded, t.AddDays(i));
        if (kind != "locked") await SetStatusAsync(manager, "1", Enum.Parse<VersionStatus>(kind), t.AddDays(1));
        using var held = kind == "locked" ? BuildLock.TryAcquire(manager.GetVersionPath("prod", "1")) : null;

        var result = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 1), Ct);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal(["2"], result.Data!.Deleted.Select(v => v.Version));
        Assert.Equal("1", Assert.Single(result.Data.Protected).Version);
        Assert.True(manager.VersionExists("prod", "1"));
    }

    [Fact]
    public async Task Cleanup_CorruptChannelState_DeletesNothing()
    {
        var manager = await BuiltAsync("1", "2");
        await SetStatusAsync(manager, "1", VersionStatus.Superseded, DateTime.UtcNow.AddDays(-2));
        await File.WriteAllTextAsync(manager.GetChannelStatePath("prod"), "{ not json", Ct);

        var result = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 1), Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("workspace.corrupt", result.Error!.Code);
        Assert.Equal(2, manager.GetVersions("prod").Count());
    }

    [Fact]
    public async Task Cleanup_KeepZero_UnknownChannel_Usage()
    {
        await BuiltAsync("1");

        var zero = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, Keep: 0), Ct);
        var channel = await _service.CleanupVersionsAsync(new VersionsCleanupRequest(Workspace, "nope"), Ct);

        Assert.Equal("versions.invalidKeep", zero.Error!.Code);
        Assert.Equal(ExitCodes.Usage, channel.ExitCode);
        Assert.Equal("workspace.channelNotFound", channel.Error!.Code);
    }
}
