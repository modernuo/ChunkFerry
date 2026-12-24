using System.Buffers.Binary;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

public class ChunkTableFormatTests
{
    private static ChunkRecord Rec(byte seed) =>
        new(new Hash256(Enumerable.Repeat(seed, 32).ToArray()), seed, seed * 1000L, 100 + seed, 200 + seed, 0);

    private static byte[] Build(out ChunkRecord[] chunks)
    {
        chunks = [Rec(1), Rec(2), Rec(3)];
        using var ms = new MemoryStream();
        ChunkTableFormat.Write(ms, chunks, [[0, 1], [], [2, 0, 0]]);
        return ms.ToArray();
    }

    private static void AssertInvalid(byte[] data, int chunks = 3, int files = 3) =>
        Assert.Throws<InvalidReleaseException>(() => ChunkTableFormat.Read(data, chunks, files));

    [Fact]
    public void RoundTrip_PreservesRecordsAndFileLists()
    {
        var data = Build(out var chunks);
        var table = ChunkTableFormat.Read(data, 3, 3);
        Assert.Equal(chunks, table.Chunks);
        Assert.Equal(3, table.FileCount);
        Assert.Equal([0, 1], table.GetFileChunks(0).ToArray());
        Assert.Empty(table.GetFileChunks(1).ToArray());
        Assert.Equal([2, 0, 0], table.GetFileChunks(2).ToArray());
        Assert.Equal(24 + 3 * ChunkTableFormat.RecordSize + 4 * 3 + 4 * 5, data.Length);
    }

    [Fact]
    public void Write_HeaderBytes_ArePinned()
    {
        var data = Build(out _);
        byte[] expected =
        [
            (byte)'C', (byte)'F', (byte)'C', (byte)'T', 1, 0, 0, 0,
            3, 0, 0, 0, 3, 0, 0, 0, 5, 0, 0, 0, 0, 0, 0, 0,
        ];
        Assert.Equal(expected, data[..24]);
    }

    [Fact] public void Read_RejectsBadMagic() { var d = Build(out _); d[0] = (byte)'X'; AssertInvalid(d); }
    [Fact] public void Read_RejectsVersion2() { var d = Build(out _); d[4] = 2; AssertInvalid(d); }

    [Theory]
    [InlineData(6)]   // flags
    [InlineData(20)]  // header reserved
    [InlineData(24 + 53)] // record reserved
    public void Read_RejectsNonZeroFlagsOrReserved(int index)
    {
        var d = Build(out _);
        d[index] = 1;
        AssertInvalid(d);
    }

    [Fact] public void Read_RejectsTrailingBytes() => AssertInvalid([.. Build(out _), 0]);
    [Fact] public void Read_RejectsTruncatedFileList() { var d = Build(out _); AssertInvalid(d[..^2]); }

    [Fact]
    public void Read_RejectsRefOutOfRange()
    {
        var d = Build(out _);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(d.Length - 4), 3);
        AssertInvalid(d);
    }

    [Fact]
    public void Read_RejectsCountMismatch()
    {
        var d = Build(out _);
        AssertInvalid(d, chunks: 2);
        AssertInvalid(d, files: 4);
    }

    [Fact]
    public void Read_RejectsHugeCountsWithoutAllocating()
    {
        var d = new byte[24];
        "CFCT"u8.CopyTo(d);
        d[4] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), int.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), int.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(16), uint.MaxValue);
        Assert.Throws<InvalidReleaseException>(() => ChunkTableFormat.Read(d, int.MaxValue, int.MaxValue));
    }

    [Fact]
    public void Read_RejectsTotalRefsExceedingRemainingBytes()
    {
        var d = Build(out _);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(16), 1000);
        AssertInvalid(d);
    }
}
