using System.Security.Cryptography;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

public class ChunkCodecTests
{
    private static ChunkRecord RecordFor(byte[] raw, byte transform = 0, bool corruptHash = false)
    {
        var h = SHA256.HashData(raw);
        if (corruptHash) h[0] ^= 1;
        return new ChunkRecord(new Hash256(h), 0, 0, 1, raw.Length, transform);
    }

    private static byte[] Random(int n)
    {
        var b = new byte[n];
        new Random(42).NextBytes(b);
        return b;
    }

    [Theory]
    [InlineData(100 * 1024, true)]
    [InlineData(256 * 1024, false)]
    public void Compress_ThenDecode_RoundTrips(int size, bool random)
    {
        var raw = random ? Random(size) : new byte[size];
        var frame = ChunkCodec.Compress(raw, 3);
        var dest = new byte[size];
        ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, frame, dest);
        Assert.Equal(raw, dest);
    }

    [Fact]
    public void Compress_IsDeterministic()
    {
        var raw = Random(50_000);
        Assert.Equal(ChunkCodec.Compress(raw, 19), ChunkCodec.Compress(raw, 19));
    }

    [Fact]
    public void Compress_FitsWithinMaxCompressedLength()
    {
        var raw = Random(64 * 1024);
        Assert.True(ChunkCodec.Compress(raw, 3).Length <= ChunkCodec.MaxCompressedLength(raw.Length));
    }

    [Fact]
    public void Decode_Throws_OnHashMismatch()
    {
        var raw = Random(10_000);
        var frame = ChunkCodec.Compress(raw, 3);
        var ex = Assert.Throws<ChunkIntegrityException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw, corruptHash: true), 7, frame, new byte[raw.Length]));
        Assert.Equal(7, ex.ChunkIndex);
    }

    [Fact]
    public void Decode_Throws_OnTrailingBytesAfterFrame()
    {
        var raw = Random(10_000);
        var frame = ChunkCodec.Compress(raw, 3).Append((byte)0).ToArray();
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, frame, new byte[raw.Length]));
    }

    [Fact]
    public void Decode_Throws_OnTruncatedFrame()
    {
        var raw = Random(10_000);
        var frame = ChunkCodec.Compress(raw, 3);
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, frame.AsSpan(0, frame.Length - 5), new byte[raw.Length]));
    }

    [Fact]
    public void Decode_Throws_WhenFrameDecodesShorterThanLength()
    {
        var small = Random(1000);
        var frame = ChunkCodec.Compress(small, 3);
        var claimed = new byte[2000];
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(claimed), 0, frame, claimed));
    }

    [Fact]
    public void Decode_Throws_WhenFrameDecodesLongerThanLength()
    {
        var bomb = ChunkCodec.Compress(new byte[4 * 1024 * 1024], 3);
        const int claimed = 64 * 1024;
        var buffer = new byte[claimed + 16];
        Array.Fill(buffer, (byte)0xAB);
        var record = RecordFor(new byte[claimed]);
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(record, 0, bomb, buffer.AsSpan(0, claimed)));
        Assert.All(buffer.Skip(claimed), b => Assert.Equal(0xAB, b));
    }

    [Fact]
    public void Decode_Throws_OnGarbageFrame()
    {
        var raw = Random(100);
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, Random(200), new byte[raw.Length]));
    }

    [Fact]
    public void Decode_Throws_OnTransformNonZero()
    {
        var raw = Random(100);
        var frame = ChunkCodec.Compress(raw, 3);
        Assert.Throws<NotSupportedException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw, transform: 1), 0, frame, new byte[raw.Length]));
    }

    [Fact]
    public void Decode_Throws_OnWrongDestinationLength()
    {
        var raw = Random(100);
        var frame = ChunkCodec.Compress(raw, 3);
        Assert.Throws<ArgumentException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, frame, new byte[99]));
    }

    [Fact]
    public void DecodeAndVerify_RejectsFrameWithWindowAboveCap()
    {
        var raw = Random(8 * 1024 * 1024);
        var buffer = new byte[System.IO.Compression.ZstandardEncoder.GetMaxCompressedLength(raw.Length)];
        using (var enc = new System.IO.Compression.ZstandardEncoder(3, 25))
        {
            var written = 0;
            var half = raw.Length / 2;
            var st1 = enc.Compress(raw.AsSpan(0, half), buffer, out _, out var w1, false);
            Assert.Equal(System.Buffers.OperationStatus.Done, st1);
            written = w1;
            var st2 = enc.Compress(raw.AsSpan(half), buffer.AsSpan(written), out _, out var w2, true);
            Assert.Equal(System.Buffers.OperationStatus.Done, st2);
            written += w2;
            buffer = buffer.AsSpan(0, written).ToArray();
        }
        Assert.Throws<InvalidDataException>(
            () => ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, buffer, new byte[raw.Length]));
    }

    [Fact]
    public void Compress_Level19_4MiBChunk_RoundTrips()
    {
        var raw = Random(4 * 1024 * 1024);
        var frame = ChunkCodec.Compress(raw, 19);
        var dest = new byte[raw.Length];
        ChunkCodec.DecodeAndVerify(RecordFor(raw), 0, frame, dest);
        Assert.Equal(raw, dest);
    }

    [Fact]
    public void BundleFrames_DecodeIndependently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cfb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var a = Random(5000);
            var b = new byte[7000];
            new Random(9).NextBytes(b);
            var fa = ChunkCodec.Compress(a, 3);
            var fb = ChunkCodec.Compress(b, 3);
            using (var w = new BundleWriter(dir, 1 << 20))
            {
                w.Append(fa);
                var (bundle, offset) = w.Append(fb);
                Assert.Equal(0, bundle);
                Assert.Equal(fa.Length, offset);
                w.Complete();
            }
            var file = File.ReadAllBytes(Path.Combine(dir, "0000.cfb"));
            var dest = new byte[b.Length];
            ChunkCodec.DecodeAndVerify(RecordFor(b), 1, file.AsSpan(fa.Length, fb.Length), dest);
            Assert.Equal(b, dest);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
