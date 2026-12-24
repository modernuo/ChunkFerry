using ChunkFerry.Common.Storage;

namespace ChunkFerry.Tests.Infrastructure;

internal static class RangePartCollector
{
    /// <summary>Reads every part fully as it arrives (bodies die when the enumerator advances).</summary>
    public static async Task<List<(long Offset, byte[] Data)>> CollectAsync(IAsyncEnumerable<RangePart> parts)
    {
        var result = new List<(long, byte[])>();
        await foreach (var part in parts)
        {
            using var ms = new MemoryStream();
            await part.Body.CopyToAsync(ms);
            Assert.Equal(part.Length, ms.Length);
            result.Add((part.Offset, ms.ToArray()));
        }
        return result;
    }

    /// <summary>Asserts the bytes at every requested range, taken from absolute offsets, equal the source.</summary>
    public static void AssertCovers(IEnumerable<ByteRange> requested, List<(long Offset, byte[] Data)> parts, byte[] source)
    {
        foreach (var r in requested)
        {
            for (var o = r.Offset; o < r.End; o++)
            {
                var part = parts.Single(p => o >= p.Offset && o < p.Offset + p.Data.Length);
                Assert.Equal(source[o], part.Data[o - part.Offset]);
            }
        }
    }
}
