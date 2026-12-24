using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Storage;

namespace MinimalLauncher;

/// <summary>
/// Updates the launcher itself from its own ChunkFerry channel, signed with a separate launcher key that is kept
/// offline. A running program cannot be replaced on Windows, so two folders, <c>a</c> and <c>b</c>, take turns: the
/// update goes into the one that is not current, and the launcher restarts from there.
/// </summary>
public static class LauncherUpdate
{
    /// <summary>The channel id signed into the launcher's <c>channel.json</c>.</summary>
    public const string ChannelId = "launcher";

    /// <summary>
    /// Installs a newer launcher beside the current one and returns its folder, to restart from; null when there is
    /// none. Call it from the current launcher, before the game update. Failures throw as for a game update (see
    /// <see cref="Program.DescribeFailure"/>), and the current launcher keeps working.
    /// </summary>
    /// <param name="launcherKeys">Compiled into the launcher, and never the key that signs the game.</param>
    public static async Task<string?> UpdateAsync(IStorageProvider storage, string root, IReadOnlyList<TrustedKey> launcherKeys,
        CancellationToken ct)
    {
        using var client = new ChunkFerryClient(storage,
            new PatchClientOptions { TrustedKeys = launcherKeys, RequireSignature = true, ExpectedChannelId = ChannelId });

        var current = await FindCurrentAsync(client, root, ct);
        var channel = await client.GetChannelAsync(ct);
        // Compare with the current folder: the other one is older, so its own replay check would let through a launcher
        // that is newer than it but older than the one running.
        if (current is not null && channel.Sequence <= current.Value.Sequence) return null;

        var release = await client.GetChannelReleaseAsync(channel, ct);
        var next = Path.Combine(root, current?.Name == "a" ? "b" : "a");
        await client.PatchAsync(next, release, progress: null, ct);
        return next;
    }

    /// <summary>
    /// The folder to start the launcher from: the newest complete one, or null when there is none. The shortcut players
    /// click runs a small program that only does this.
    /// </summary>
    public static async Task<string?> GetCurrentFolderAsync(string root, IReadOnlyList<TrustedKey> launcherKeys, CancellationToken ct)
    {
        using var client = new ChunkFerryClient(new LocalStorageProvider(root), new PatchClientOptions { TrustedKeys = launcherKeys });
        return await FindCurrentAsync(client, root, ct) is { } current ? Path.Combine(root, current.Name) : null;
    }

    private static async Task<(string Name, long Sequence)?> FindCurrentAsync(ChunkFerryClient client, string root, CancellationToken ct)
    {
        (string Name, long Sequence)? newest = null;
        foreach (var name in new[] { "a", "b" })
        {
            var installed = await client.GetInstalledAsync(Path.Combine(root, name), ct);
            if (installed is { HasPendingCommit: false, ChannelSequence: { } sequence } && (newest is null || sequence > newest.Value.Sequence))
                newest = (name, sequence);
        }
        return newest;
    }
}
