using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;
using MinimalLauncher;

namespace ChunkFerry.Tests.Client;

/// <summary>
/// A launcher shipped through its own ChunkFerry channel (samples/MinimalLauncher/LauncherUpdate.cs), signed with a key
/// other than the game's: two folders take turns, so the running one is never written to.
/// </summary>
public sealed class LauncherChannelTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _launcherKey = SigningKey.Generate();
    private readonly SigningKey _gameKey = SigningKey.Generate();
    private readonly string _root;

    public LauncherChannelTests() => _root = Path.Combine(_fx.Tree.Root, "launcher");

    public void Dispose()
    {
        _launcherKey.Dispose();
        _gameKey.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ChannelFile => Path.Combine(_fx.CdnRoot, "channel.json");

    private static byte[] Exe(int version) => TestTrees.Random(5000, version);

    private async Task PublishAsync(string version, int content, long sequence, SigningKey key, string channelId = "launcher")
    {
        _fx.Tree.Add("launcher.exe", Exe(content));
        await _fx.BuildAsync(version);
        var manifest = Path.Combine(_fx.VersionDirectory(version), "manifest.json.zst");
        File.WriteAllText(ChannelFile,
            ChannelTests.Channel(version, ChannelTests.ManifestSha(_fx.VersionDirectory(version)), sequence, channelId));
        Sign(manifest, key);
        Sign(ChannelFile, key);
    }

    private static void Sign(string path, SigningKey key) =>
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), key)]));

    private Task<string?> UpdateAsync() =>
        LauncherUpdate.UpdateAsync(new LocalStorageProvider(_fx.CdnRoot), _root, [_launcherKey.PublicKey], Ct);

    private Task<string?> CurrentAsync() => LauncherUpdate.GetCurrentFolderAsync(_root, [_launcherKey.PublicKey], Ct);

    [Fact]
    public async Task Updates_TakeTurnsBetweenTwoFolders_NeverTouchingTheRunningOne()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey);
        var first = await UpdateAsync();
        Assert.Equal(Exe(1), File.ReadAllBytes(Path.Combine(first!, "launcher.exe")));
        Assert.Equal(first, await CurrentAsync());

        await PublishAsync("1.1.0", 2, 2, _launcherKey);
        string? second;
        // The first launcher is running: nothing may open its program for writing.
        using (new FileStream(Path.Combine(first!, "launcher.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            second = await UpdateAsync();

        Assert.NotEqual(first, second);
        Assert.Equal(Exe(1), File.ReadAllBytes(Path.Combine(first!, "launcher.exe")));
        Assert.Equal(Exe(2), File.ReadAllBytes(Path.Combine(second!, "launcher.exe")));
        Assert.Equal(second, await CurrentAsync());

        await PublishAsync("1.2.0", 3, 3, _launcherKey);
        Assert.Equal(first, await UpdateAsync());
        Assert.Equal(Exe(3), File.ReadAllBytes(Path.Combine(first!, "launcher.exe")));
        Assert.Equal(first, await CurrentAsync());
    }

    [Fact]
    public async Task UpToDate_ReturnsNull()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey);
        await UpdateAsync();

        Assert.Null(await UpdateAsync());
    }

    [Fact]
    public async Task SignedWithTheGameKey_Refused()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey);
        var current = await UpdateAsync();
        await PublishAsync("6.6.6", 6, 2, _gameKey);

        await Assert.ThrowsAsync<ManifestSignatureException>(UpdateAsync);

        Assert.Equal(current, await CurrentAsync());
    }

    [Fact]
    public async Task AnotherChannelOfTheLauncherKey_Refused()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey, channelId: "launcher-beta");

        await Assert.ThrowsAsync<ChannelMismatchException>(UpdateAsync);
    }

    [Fact]
    public async Task ReplayedOlderLauncher_NotInstalled_EvenIntoTheOlderFolder()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey);
        await UpdateAsync();
        await PublishAsync("1.1.0", 2, 5, _launcherKey);
        var (channel, signature) = (File.ReadAllBytes(ChannelFile), File.ReadAllBytes(ChannelFile + ".sig"));
        await PublishAsync("1.2.0", 3, 9, _launcherKey);
        var current = await UpdateAsync();

        // Sequence 5 is newer than what the idle folder holds (1), but older than the running launcher (9).
        File.WriteAllBytes(ChannelFile, channel);
        File.WriteAllBytes(ChannelFile + ".sig", signature);

        Assert.Null(await UpdateAsync());
        Assert.Equal(current, await CurrentAsync());
    }

    [Fact]
    public async Task FolderWithAHalfAppliedUpdate_IsNotStarted()
    {
        await PublishAsync("1.0.0", 1, 1, _launcherKey);
        var first = await UpdateAsync();
        await PublishAsync("1.1.0", 2, 2, _launcherKey);
        var second = await UpdateAsync();
        File.WriteAllText(InstallLayout.JournalPath(second!), "{}");

        Assert.Equal(first, await CurrentAsync());
    }

    [Fact]
    public async Task NothingInstalled_HasNoCurrentFolder() => Assert.Null(await CurrentAsync());
}
