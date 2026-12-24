using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.Tests.Formats;

public sealed class FormatRegistryTests
{
    private sealed class FakePlugin(string id, Func<string, byte[], bool> detect) : IFormatPlugin
    {
        public string FormatId => id;
        public int HeadLengthSeen { get; private set; } = -1;

        public bool Detect(string relativePath, ReadOnlySpan<byte> head)
        {
            HeadLengthSeen = head.Length;
            return detect(relativePath, head.ToArray());
        }

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options) => throw new NotSupportedException();
    }

    [Fact]
    public void Registry_Detect_FirstRegisteredWins()
    {
        var never = new FakePlugin("never", (_, _) => false);
        var first = new FakePlugin("first", (_, h) => h.Length > 0 && h[0] == 1);
        var second = new FakePlugin("second", (_, _) => true);
        var registry = FormatRegistry.Empty.Add(never).Add(first).Add(second);

        Assert.Equal(["never", "first", "second"], registry.FormatIds);
        Assert.Same(first, registry.Detect("a.bin", [1, 2, 3]));
        Assert.Same(second, registry.Detect("a.bin", [2]));
        Assert.Null(FormatRegistry.Empty.Detect("a.bin", [1]));
        Assert.True(registry.TryGet("second", out var found));
        Assert.Same(second, found);
        Assert.False(registry.TryGet("SECOND", out _));
    }

    [Fact]
    public void Registry_Detect_PassesAtMostHeadLengthBytes()
    {
        var plugin = new FakePlugin("p", (_, _) => false);
        FormatRegistry.Empty.Add(plugin).Detect("a.bin", new byte[1000]);
        Assert.Equal(FormatRegistry.HeadLength, plugin.HeadLengthSeen);
    }

    [Fact]
    public void Registry_DuplicateId_Throws()
    {
        var registry = FormatRegistry.Empty.Add(new FakePlugin("dup", (_, _) => false));

        Assert.Throws<ArgumentException>(() => registry.Add(new FakePlugin("dup", (_, _) => true)));
        Assert.Single(registry.FormatIds);
        Assert.Empty(FormatRegistry.Empty.FormatIds); // Add returns a new registry
    }
}
