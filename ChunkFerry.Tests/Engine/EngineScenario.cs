using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>Thrown by test fault hooks; in-process equivalent of killing the process at that point.</summary>
public sealed class SimulatedCrash : Exception;

/// <summary>Runs an action at the k-th hit of a fault point (k = 0: never).</summary>
internal sealed class HookAt(string point, int k, Action action) : IPatchFaultHook
{
    private int _hits;

    public static HookAt Crash(string point, int k) => new(point, k, () => throw new SimulatedCrash());

    public void At(string p)
    {
        if (p == point && Interlocked.Increment(ref _hits) == k) action();
    }
}

/// <summary>Counts hits per fault point.</summary>
internal sealed class CountingHook : IPatchFaultHook
{
    private readonly Dictionary<string, int> _hits = new();

    public int this[string point] { get { lock (_hits) return _hits.GetValueOrDefault(point); } }

    public void At(string point)
    {
        lock (_hits) _hits[point] = _hits.GetValueOrDefault(point) + 1;
    }
}

/// <summary>A clock fixed at a chosen instant (no Microsoft.Extensions.TimeProvider.Testing in this repo).</summary>
internal sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>
/// v1 → v2 delta scenario on a <see cref="ReleaseFixture"/>:
/// keep.bin unchanged, mod.bin edited in the middle, orig.bin renamed to moved/renamed.bin (tombstoned),
/// old.bin deleted (tombstoned), a/b/deep.bin replaced, new.bin added. user.cfg is an unmanaged file in the install.
/// </summary>
internal sealed class EngineScenario : IDisposable
{
    public const string V1 = "1.0.0";
    public const string V2 = "2.0.0";
    public const string V3 = "3.0.0";
    public const string RenamedPath = "moved/renamed.bin";

    public static readonly RetryPolicy NoDelayRetry = new() { Delay = (_, _) => Task.CompletedTask };
    public static readonly byte[] UserCfg = "player=1\n"u8.ToArray();

    private EngineScenario(ReleaseFixture fx) => Fx = fx;

    public ReleaseFixture Fx { get; }
    public string Install => Path.Combine(Fx.Tree.Root, "install");
    public Dictionary<string, byte[]> V1Files { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, byte[]> V2Files { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, byte[]> V3Files { get; } = new(StringComparer.Ordinal);
    public LoadedRelease R1 { get; private set; } = null!;
    public LoadedRelease R2 { get; private set; } = null!;
    public LoadedRelease R3 { get; private set; } = null!;

    public static async Task<EngineScenario> CreateAsync(CdnRangeMode mode = CdnRangeMode.MultiRange, bool withV3 = false)
    {
        var s = new EngineScenario(new ReleaseFixture(mode));
        var orig = TestTrees.Random(200_000, 3);

        s.Put(s.V1Files, "keep.bin", TestTrees.Random(200_000, 1));
        s.Put(s.V1Files, "mod.bin", TestTrees.Random(300_000, 2));
        s.Put(s.V1Files, "orig.bin", orig);
        s.Put(s.V1Files, "old.bin", TestTrees.Random(5_000, 4));
        s.Put(s.V1Files, "a/b/deep.bin", TestTrees.Random(8_000, 6));
        await s.Fx.BuildAsync(V1);

        var mod = TestTrees.Random(300_000, 2);
        TestTrees.Random(2_000, 20).CopyTo(mod, 150_000);
        s.V2Files["keep.bin"] = s.V1Files["keep.bin"];
        s.Put(s.V2Files, "mod.bin", mod);
        s.Put(s.V2Files, RenamedPath, orig);
        s.Put(s.V2Files, "a/b/deep.bin", TestTrees.Random(8_000, 7));
        s.Put(s.V2Files, "new.bin", TestTrees.Random(15_000, 5));
        // orig.bin and old.bin stay in the source as tombstones.
        await s.Fx.BuildAsync(V2, strategyOverrides: [("orig.bin", UpdateStrategy.Delete), ("old.bin", UpdateStrategy.Delete)]);

        if (withV3)
        {
            foreach (var (k, v) in s.V2Files) s.V3Files[k] = v;
            s.Put(s.V3Files, "new.bin", TestTrees.Random(15_000, 8));
            s.Put(s.V3Files, "v3.bin", TestTrees.Random(6_000, 9));
            await s.Fx.BuildAsync(V3, strategyOverrides: [("orig.bin", UpdateStrategy.Delete), ("old.bin", UpdateStrategy.Delete)]);
            s.R3 = await s.LoadAsync(V3);
        }

        s.R1 = await s.LoadAsync(V1);
        s.R2 = await s.LoadAsync(V2);
        return s;
    }

    private void Put(Dictionary<string, byte[]> version, string path, byte[] content)
    {
        version[path] = content;
        Fx.Tree.Add(path, content);
    }

    public Task<LoadedRelease> LoadAsync(string version) =>
        ManifestLoader.LoadAsync(Fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, CancellationToken.None);

    /// <param name="serial">
    /// One local-copy worker, one request in flight and a checkpoint every 4 KiB of written slots: checkpoints happen
    /// mid-download and every fault point's hit count is deterministic (crash tests).
    /// </param>
    public PatchEngine Engine(IPatchFaultHook? hook = null, Func<string, long>? freeSpace = null, TimeProvider? time = null,
        int maxConcurrency = 2, bool serial = false, IStorageProvider? storage = null) =>
        new(storage ?? Fx.Storage, new PatchEngineOptions
        {
            MaxConcurrency = serial ? 1 : maxConcurrency,
            Fetch = new ChunkFetcherOptions { Retry = NoDelayRetry, MaxConcurrentRequests = serial ? 1 : 6 },
            FaultHook = hook,
            FreeSpaceProbe = freeSpace ?? (_ => long.MaxValue),
            Time = time ?? TimeProvider.System,
            // Otherwise only the explicit checkpoints fire, so hit counts are deterministic.
            StagingCheckpointInterval = TimeSpan.FromHours(1),
            StagingCheckpointBytes = serial ? 4096 : 16L * 1024 * 1024,
        });

    /// <summary>Installs v1 from empty and adds the unmanaged user.cfg.</summary>
    public async Task InstallV1Async(string? root = null, TimeProvider? time = null)
    {
        root ??= Install;
        await Engine(time: time).PatchAsync(root, R1, null, CancellationToken.None);
        File.WriteAllBytes(Path.Combine(root, "user.cfg"), UserCfg);
    }

    public int BundleRequests(string version) =>
        Fx.Cdn.Requests.Count(r => r.Path.StartsWith(ReleaseFixture.Prefix(version) + "bundles/", StringComparison.Ordinal));

    public long BundleBytes(string version) => Fx.Cdn.BytesServedUnder(ReleaseFixture.Prefix(version) + "bundles/");

    public string Full(string relative, string? root = null) =>
        Path.Combine(root ?? Install, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The install holds exactly <paramref name="expected"/> plus user.cfg (and .chunkferry/).</summary>
    public void AssertTree(IReadOnlyDictionary<string, byte[]> expected, string? root = null)
    {
        root ??= Install;
        var actual = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(p => !p.StartsWith(InstallLayout.StateDirectory + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected.Keys.Append("user.cfg").Order(StringComparer.Ordinal).ToArray(), actual);
        foreach (var (path, content) in expected)
            Assert.True(content.AsSpan().SequenceEqual(File.ReadAllBytes(Full(path, root))), $"{path} differs");
        Assert.Equal(UserCfg, File.ReadAllBytes(Path.Combine(root, "user.cfg")));
    }

    /// <summary>Every managed path is wholly its v1 or v2 content, or absent where that version lacks it.</summary>
    public void AssertNoMixedFiles(string? root = null)
    {
        foreach (var path in V1Files.Keys.Union(V2Files.Keys))
        {
            var full = Full(path, root);
            var actual = File.Exists(full) ? File.ReadAllBytes(full) : null;
            var v1 = V1Files.GetValueOrDefault(path);
            var v2 = V2Files.GetValueOrDefault(path);
            Assert.True(Same(actual, v1) || Same(actual, v2), $"{path} is neither its v1 nor its v2 content");
        }
        Assert.Equal(UserCfg, File.ReadAllBytes(Path.Combine(root ?? Install, "user.cfg")));
    }

    private static bool Same(byte[]? a, byte[]? b) => a is null || b is null ? a is null && b is null : a.AsSpan().SequenceEqual(b);

    public int FileIndex(LoadedRelease release, string path)
    {
        for (int i = 0; i < release.Manifest.Files.Count; i++)
            if (release.Manifest.Files[i].Path == path) return i;
        throw new ArgumentException(path);
    }

    public void Dispose() => Fx.Dispose();
}
