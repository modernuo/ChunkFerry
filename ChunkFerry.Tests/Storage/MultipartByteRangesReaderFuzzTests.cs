using System.Text;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Storage;

public class MultipartByteRangesReaderFuzzTests
{
    private const string Boundary = "3d6b6a416f9b5";

    private static byte[] Sample()
    {
        using var ms = new MemoryStream();
        void W(string t) => ms.Write(Encoding.ASCII.GetBytes(t));
        W("\r\n");
        foreach (var (from, length) in new[] { (100L, 40), (0L, 16), (5000L, 200) })
        {
            W($"--{Boundary}\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {from}-{from + length - 1}/10000\r\n\r\n");
            ms.Write(Enumerable.Range(0, length).Select(i => (byte)(i * 7 + from)).ToArray());
            W("\r\n");
        }
        W($"--{Boundary}--\r\n");
        return ms.ToArray();
    }

    /// <summary>Reads every part into a fixed scratch buffer; returns the bytes read.</summary>
    private static async Task<long> Drain(byte[] body, long maxTotal)
    {
        using var stream = new MemoryStream(body, writable: false);
        var scratch = new byte[512];
        long total = 0;
        await foreach (var part in MultipartByteRangesReader.ReadAsync(stream, Boundary, maxTotal))
        {
            Assert.True(part.Offset >= 0 && part.Length > 0);
            int n;
            while ((n = await part.Body.ReadAsync(scratch)) > 0) total += n;
        }
        return total;
    }

    [Fact]
    public async Task Fuzz_MutatedBody_OnlyThrowsRangeNotSatisfied_AllocationBounded()
    {
        var sample = Sample();
        Assert.Equal(256, await Drain(sample, 256));
        var rng = new Random(6101);
        var accepted = 0;

        for (var i = 0; i < 3000; i++)
        {
            var body = Mutator.Bytes(sample, rng);
            var maxTotal = rng.Next(4) == 0 ? rng.Next(1, 300) : 256;
            long read = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var ex = await Mutator.CatchAsync(async () => read = await Drain(body, maxTotal));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Mutator.AssertOnly(ex, i, typeof(RangeNotSatisfiedException));
            Assert.True(allocated < (256 << 10) + 16L * body.Length, $"iteration {i}: {allocated} bytes allocated");
            if (ex is null)
            {
                accepted++;
                Assert.InRange(read, 1, maxTotal);
            }
        }

        Assert.InRange(accepted, 1, 2999);
    }

    [Theory]
    [InlineData("Content-Range: bytes 0-9223372036854775806/9223372036854775807")]
    [InlineData("Content-Range: bytes 0-99999999999999999999/1")]
    [InlineData("Content-Range: bytes 5-4/10")]
    [InlineData("Content-Range: bytes -1-4/10")]
    [InlineData("Content-Range: items 0-4/10")]
    public async Task HugeOrInvalidContentRange_RejectedBeforeReading(string header)
    {
        var body = Encoding.ASCII.GetBytes($"--{Boundary}\r\n{header}\r\n\r\nabcde\r\n--{Boundary}--\r\n");
        var before = GC.GetAllocatedBytesForCurrentThread();
        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => Drain(body, 1 << 20));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 256 << 10);
    }

    [Fact]
    public async Task EndlessHeaderLineOrPreamble_Rejected()
    {
        var longLine = Encoding.ASCII.GetBytes($"--{Boundary}\r\nX-Pad: " + new string('a', 100_000) + "\r\n");
        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => Drain(longLine, 100));

        var preamble = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("junk line\r\n", 10_000)) + $"--{Boundary}--\r\n");
        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => Drain(preamble, 100));
    }
}
