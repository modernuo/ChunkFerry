namespace PatchSync.Tests.Infrastructure;

/// <summary>
/// Unmanaged files inside an install (player config, overrides) and one file outside it, for criterion 3/4 proofs
/// (plan decision i): <see cref="LockAll"/> holds every sentinel open with <see cref="FileShare.None"/>, so any open by
/// the engine fails, and <see cref="AssertUnchanged"/> proves no write (existence, bytes, last write time).
/// </summary>
public sealed class SentinelTree
{
    public static readonly string[] InsideRelative =
        ["uo.cfg", "Desktop/Acct/Shard/Char/macros.txt", "files_override/art.uop", "settings.json"];

    private readonly Dictionary<string, (byte[] Bytes, DateTime LastWriteUtc)> _expected = new(StringComparer.Ordinal);

    private SentinelTree(IReadOnlyList<string> inside, IReadOnlyList<string> outside)
    {
        InsidePaths = inside;
        OutsidePaths = outside;
    }

    /// <summary>Full paths of the sentinels inside the install root.</summary>
    public IReadOnlyList<string> InsidePaths { get; }

    /// <summary>Full paths of the sentinels outside the install root (<c>{outsideRoot}/secret.txt</c>).</summary>
    public IReadOnlyList<string> OutsidePaths { get; }

    public static SentinelTree Create(string installRoot, string outsideRoot)
    {
        var inside = InsideRelative
            .Select(r => Path.Combine(installRoot, r.Replace('/', Path.DirectorySeparatorChar))).ToList();
        var outside = new List<string> { Path.Combine(outsideRoot, "secret.txt") };
        var tree = new SentinelTree(inside, outside);
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var seed = 100;
        foreach (var path in inside.Concat(outside))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = TestTrees.Random(64 + seed, seed++);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
            tree._expected[path] = (bytes, stamp);
        }
        return tree;
    }

    /// <summary>Opens every sentinel exclusively until disposed.</summary>
    public IDisposable LockAll()
    {
        var streams = _expected.Keys
            .Select(p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None))
            .ToList();
        return new Locks(streams);
    }

    public void AssertUnchanged()
    {
        foreach (var (path, (bytes, stamp)) in _expected)
        {
            Assert.True(File.Exists(path), $"{path} is missing");
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{path} was modified");
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        }
    }

    private sealed class Locks(List<FileStream> streams) : IDisposable
    {
        public void Dispose()
        {
            foreach (var s in streams) s.Dispose();
        }
    }
}
