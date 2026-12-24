using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Install;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Commit;

public class CommitJournalFuzzTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-jf-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    /// <summary>Install state built only from its own type, so the fuzz input follows whatever shape Save writes.</summary>
    internal static InstallState SampleState() => new()
    {
        Version = "2.0",
        ManifestSha256 = new string('2', 64),
        ManagedFiles = ["data/a.bin", "b.bin", "old/rm.bin"],
        OriginalHashes = new Dictionary<string, string> { ["b.bin"] = new string('b', 64) },
    };

    private async Task<byte[]> Sample()
    {
        var journal = new CommitJournal(
            CommitJournal.CurrentSchema,
            "2.0",
            new string('2', 64),
            [
                new JournalMove(".chunkferry/staging/f000000.part", "data/a.bin", new string('a', 64)),
                new JournalMove(".chunkferry/staging/f000001.part", "b.bin", new string('c', 64)),
            ],
            ["old/rm.bin", "gone.bin"],
            SampleState(),
            new ManagedSet
            {
                Mode = ManagedMode.Rules,
                Rules = [new ManagedRule(ManagedRuleKind.Include, "**"), new ManagedRule(ManagedRuleKind.Exclude, "*.cfg")],
            });
        await CommitJournalStore.WriteAsync(_root, journal, Ct);
        return File.ReadAllBytes(InstallLayout.JournalPath(_root));
    }

    [Fact]
    public async Task Fuzz_MutatedJournal_DiscardedWithWarning_NeverThrows()
    {
        var sample = await Sample();
        Assert.NotNull(CommitJournalStore.TryRead(_root, out var w));
        Assert.Null(w);
        var path = InstallLayout.JournalPath(_root);
        var rng = new Random(8101);
        var discarded = 0;

        for (var i = 0; i < 1500; i++)
        {
            var file = rng.Next(3) == 0 ? Mutator.Bytes(sample, rng) : Mutator.Json(sample, rng);
            File.WriteAllBytes(path, file);
            CommitJournal? journal = null;
            string? warning = null;
            var ex = Mutator.Catch(() => journal = CommitJournalStore.TryRead(_root, out warning));

            Assert.True(ex is null, $"iteration {i}: {ex}");
            if (journal is null)
            {
                discarded++;
                Assert.False(string.IsNullOrEmpty(warning));
                continue;
            }

            // A journal that survives is fully validated: every path is safe and contained.
            Assert.Null(warning);
            foreach (var move in journal.Moves)
                Assert.StartsWith(Path.GetFullPath(_root), Path.GetFullPath(Path.Combine(_root, move.To)));
            foreach (var delete in journal.Deletes)
                Assert.StartsWith(Path.GetFullPath(_root), Path.GetFullPath(Path.Combine(_root, delete)));
        }

        Assert.InRange(discarded, 500, 1499);
    }
}
