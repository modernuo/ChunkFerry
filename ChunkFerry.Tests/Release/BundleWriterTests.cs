using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

public sealed class BundleWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfb-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void BundleWriter_RollsOverAtTarget()
    {
        using var w = new BundleWriter(_dir, 1000);
        var frame = new byte[400];
        Assert.Equal((0, 0L), w.Append(frame));
        Assert.Equal((0, 400L), w.Append(frame));
        Assert.Equal((1, 0L), w.Append(frame));
        var bundles = w.Complete();

        Assert.Equal([800L, 400L], bundles.Select(b => b.Size));
        Assert.Equal([ReleaseLayout.BundlePath(0), ReleaseLayout.BundlePath(1)], bundles.Select(b => b.Path));
        Assert.Equal(800, new FileInfo(Path.Combine(_dir, "0000.cfb")).Length);
        Assert.Equal(400, new FileInfo(Path.Combine(_dir, "0001.cfb")).Length);
    }

    [Fact]
    public void BundleWriter_OversizeFrame_GoesAloneInBundle()
    {
        using var w = new BundleWriter(_dir, 1000);
        Assert.Equal((0, 0L), w.Append(new byte[300]));
        Assert.Equal((1, 0L), w.Append(new byte[2000]));
        Assert.Equal((2, 0L), w.Append(new byte[10]));
        Assert.Equal([300L, 2000L, 10L], w.Complete().Select(b => b.Size));
    }

    [Fact]
    public void BundleWriter_OversizeFirstFrame_StaysInFirstBundle()
    {
        using var w = new BundleWriter(_dir, 1000);
        Assert.Equal((0, 0L), w.Append(new byte[2000]));
        Assert.Equal([2000L], w.Complete().Select(b => b.Size));
    }

    [Fact]
    public void BundleWriter_NoFrames_CompletesEmpty()
    {
        using var w = new BundleWriter(_dir, 1000);
        Assert.Empty(w.Complete());
    }

    [Fact]
    public void BundleWriter_PreservesFrameBytes()
    {
        using var w = new BundleWriter(_dir, 1000);
        w.Append([1, 2, 3]);
        w.Append([4, 5]);
        w.Complete();
        Assert.Equal([1, 2, 3, 4, 5], File.ReadAllBytes(Path.Combine(_dir, "0000.cfb")));
    }
}
