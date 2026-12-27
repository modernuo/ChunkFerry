using ChunkFerry.Common.Chunking;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests;

/// <summary>FastCDC cut points depend only on the bytes: not on read sizes, and not on the caller's buffer.</summary>
public sealed class FastCDCReadPatternTests
{
    private static readonly FastCDCChunker Chunker = new();

    public static TheoryData<int, int, int> Options => new()
    {
        { 4096, 16384, 65536 },
        { 256, 512, 1024 },
        { 16 * 1024, 64 * 1024, 256 * 1024 },
    };

    private static List<(long, int, string)> Shape(IEnumerable<ChunkBoundary> chunks) =>
        chunks.Select(c => (c.Offset, c.Length, Convert.ToHexString(c.Hash))).ToList();

    [Theory]
    [MemberData(nameof(Options))]
    public void ShortReads_ChunkLikeMemoryStream(int min, int avg, int max)
    {
        var options = new ChunkingOptions { MinSize = min, AverageSize = avg, MaxSize = max };
        var data = TestTrees.Random(5 * max + 777, max);
        var expected = Shape(Chunker.Chunk(new MemoryStream(data), options));
        Assert.True(expected.Count > 3);

        Assert.Equal(expected, Shape(Chunker.Chunk(new ShortReadStream(data, seed: 1), options)));
        Assert.Equal(expected, Shape(Chunker.Chunk(new ShortReadStream(data, seed: 2), options, new byte[2 * max])));
    }

    [Fact]
    public void BufferOverload_OversizedJunkBuffer_SameOutput()
    {
        var options = ChunkingOptions.Default;
        var data = TestTrees.Random(400_000, 3);
        var buffer = TestTrees.Random(3 * options.MaxSize + 123, 4);

        var expected = Shape(Chunker.Chunk(new MemoryStream(data), options));

        Assert.Equal(expected, Shape(Chunker.Chunk(new MemoryStream(data), options, buffer)));
        // Reused for a second, different input after junk was left in it.
        var other = TestTrees.Random(90_000, 5);
        Assert.Equal(Shape(Chunker.Chunk(new MemoryStream(other), options)), Shape(Chunker.Chunk(new MemoryStream(other), options, buffer)));
        Assert.Throws<ArgumentException>(() => Chunker.Chunk(new MemoryStream(data), options, new byte[2 * options.MaxSize - 1]));
    }

    [Fact]
    public void MaxSize_WhoseDoubleDoesNotFitAnArray_IsRejected()
    {
        static ChunkingOptions WithMax(int max) => new() { MaxSize = max };
        WithMax(Array.MaxLength / 2).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => WithMax(Array.MaxLength / 2 + 1).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => WithMax(1 << 30).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Chunker.Chunk(new MemoryStream(), WithMax(1 << 30), []));
    }

    /// <summary>A read-only stream that returns 1–7 bytes per Read.</summary>
    private sealed class ShortReadStream(byte[] data, int seed) : Stream
    {
        private readonly Random _rng = new(seed);
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, _rng.Next(1, 8)), data.Length - _position);
            if (n <= 0) return 0;
            data.AsSpan(_position, n).CopyTo(buffer.AsSpan(offset, n));
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
