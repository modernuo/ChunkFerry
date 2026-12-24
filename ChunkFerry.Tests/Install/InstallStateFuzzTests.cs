using ChunkFerry.SDK.Install;
using ChunkFerry.Tests.Commit;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Install;

public class InstallStateFuzzTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-sf-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public async Task Fuzz_MutatedState_TreatedAsAbsentWithWarning_NeverThrows()
    {
        // The sample is whatever SaveAsync writes, so the test follows the state's current JSON shape.
        await CommitJournalFuzzTests.SampleState().SaveAsync(_root, Ct);
        var path = InstallLayout.StatePath(_root);
        var sample = File.ReadAllBytes(path);
        var (_, w) = await InstallState.LoadAsync(_root, Ct);
        Assert.Null(w);
        var empty = new InstallState();
        var rng = new Random(9101);
        var ignored = 0;

        for (var i = 0; i < 1500; i++)
        {
            var file = rng.Next(3) == 0 ? Mutator.Bytes(sample, rng) : Mutator.Json(sample, rng);
            File.WriteAllBytes(path, file);
            (InstallState State, string? Warning) result = default;
            var ex = await Mutator.CatchAsync(async () => result = await InstallState.LoadAsync(_root, Ct));

            Assert.True(ex is null, $"iteration {i}: {ex}");
            Assert.NotNull(result.State);
            if (result.Warning is not null)
            {
                ignored++;
                Assert.Equal(empty.Version, result.State.Version);
                Assert.Empty(result.State.ManagedFiles);
            }
        }

        Assert.InRange(ignored, 300, 1499);
    }
}
