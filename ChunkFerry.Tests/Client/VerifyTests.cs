using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Install;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

/// <summary>
/// <see cref="ChunkFerryClient.VerifyAsync"/>: an UpdateIfNotModified file still at its base is Outdated (not allowed),
/// verify holds the install lock, and a pending commit is refused without being replayed.
/// </summary>
public sealed class VerifyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] SettingsV1 = "volume=5"u8.ToArray();
    private static readonly byte[] SettingsV2 = "volume=5\nlang=en"u8.ToArray();

    private readonly ReleaseFixture _fx = new();
    private readonly ChunkFerryClient _client;

    public VerifyTests() =>
        _client = new ChunkFerryClient(_fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });

    public void Dispose() => _fx.Dispose();

    private string Install => _fx.Tree.Output("install");

    private string Full(string path) => Path.Combine(Install, path);

    /// <summary>1.0.0 and 2.0.0, settings.ini UpdateIfNotModified and changed between them; installs 1.0.0.</summary>
    private async Task<(SDK.Release.LoadedRelease V1, SDK.Release.LoadedRelease V2)> InstallV1Async()
    {
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        _fx.Tree.Add("settings.ini", SettingsV1);
        await _fx.BuildAsync("1.0.0", strategyOverrides: [("settings.ini", UpdateStrategy.UpdateIfNotModified)]);
        _fx.Tree.Add("settings.ini", SettingsV2);
        await _fx.BuildAsync("2.0.0", strategyOverrides: [("settings.ini", UpdateStrategy.UpdateIfNotModified)]);
        var v1 = await _client.GetReleaseAsync("1.0.0", ct: Ct);
        var v2 = await _client.GetReleaseAsync("2.0.0", ct: Ct);
        await _client.PatchAsync(Install, v1, ct: Ct);
        return (v1, v2);
    }

    [Fact]
    public async Task UpdateIfNotModified_AtRecordedBase_IsOutdated_NotAllowed()
    {
        var (_, v2) = await InstallV1Async();

        var verify = await _client.VerifyAsync(Install, v2, ct: Ct);

        Assert.False(verify.Success);
        Assert.Empty(verify.Allowed);
        Assert.Empty(verify.Failed);
        Assert.Equal([("settings.ini", FileStatusType.Outdated)], verify.Outdated.Select(f => (f.Path, f.Status)));
        Assert.Equal(["data.bin"], verify.Passed.Select(f => f.Path));
        Assert.Equal(2, verify.TotalFiles);
    }

    [Fact]
    public async Task UpdateIfNotModified_EditedByPlayer_IsAllowed()
    {
        var (v1, v2) = await InstallV1Async();
        File.WriteAllText(Full("settings.ini"), "volume=11");

        var verify = await _client.VerifyAsync(Install, v2, ct: Ct);

        Assert.True(verify.Success);
        Assert.Empty(verify.Outdated);
        Assert.Equal([("settings.ini", FileStatusType.ModifiedAllowed)], verify.Allowed.Select(f => (f.Path, f.Status)));
        Assert.True((await _client.VerifyAsync(Install, v1, ct: Ct)).Success);
    }

    [Fact]
    public async Task Outdated_IsFixedByPatch()
    {
        var (_, v2) = await InstallV1Async();

        await _client.PatchAsync(Install, v2, ct: Ct);

        var verify = await _client.VerifyAsync(Install, v2, ct: Ct);
        Assert.True(verify.Success);
        Assert.Empty(verify.Outdated);
        Assert.Equal(SettingsV2, File.ReadAllBytes(Full("settings.ini")));
    }

    [Fact]
    public async Task LockHeld_ThrowsInstallLocked()
    {
        var (v1, _) = await InstallV1Async();

        using (InstallLock.Acquire(Install))
            await Assert.ThrowsAsync<InstallLockedException>(() => _client.VerifyAsync(Install, v1, ct: Ct));

        Assert.True((await _client.VerifyAsync(Install, v1, ct: Ct)).Success);
    }

    [Fact]
    public async Task PendingJournal_Refused_NotReplayed()
    {
        var (v1, _) = await InstallV1Async();
        var journal = InstallLayout.JournalPath(Install);
        const string content = "{\"not\":\"replayed\"}";
        File.WriteAllText(journal, content);
        var data = File.ReadAllBytes(Full("data.bin"));

        var ex = await Assert.ThrowsAsync<PendingCommitException>(() => _client.VerifyAsync(Install, v1, ct: Ct));

        Assert.Null(ex.InnerException);
        Assert.Contains("half-applied", ex.Message);
        Assert.Equal(content, File.ReadAllText(journal));
        Assert.Equal(data, File.ReadAllBytes(Full("data.bin")));
    }

    [Fact]
    public async Task MissingRoot_ThrowsDirectoryNotFound_CreatesNothing()
    {
        _fx.Tree.Add("data.bin", TestTrees.Random(1_000, 1));
        await _fx.BuildAsync("1.0.0");
        var release = await _client.GetReleaseAsync("1.0.0", ct: Ct);
        var missing = _fx.Tree.Output("no-such-install");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _client.VerifyAsync(missing, release, ct: Ct));

        Assert.False(Directory.Exists(missing));
    }
}
