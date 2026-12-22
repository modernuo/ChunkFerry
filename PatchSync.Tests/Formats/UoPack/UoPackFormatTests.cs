using System.Buffers.Binary;
using System.Security.Cryptography;
using PatchSync.Common.Chunking;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Formats;
using PatchSync.Tests.Infrastructure;
using static PatchSync.Tests.Formats.UoPack.UoPackAssert;
using static PatchSync.Tests.Formats.PluginAllocation;

namespace PatchSync.Tests.Formats.UoPack;

public sealed class UoPackFormatTests
{
    private readonly UoPackFormat _plugin = new();

    private static UoPackAnalysis Analyze(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        return UoPackFormat.Analyze(ms);
    }

    private static HashSet<string> Hashes(IEnumerable<ChunkBoundary> chunks) =>
        chunks.Select(c => Convert.ToHexString(c.Hash)).ToHashSet();

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private bool Detect(byte[] file) => _plugin.Detect("x.bin", file.AsSpan(0, Math.Min(64, file.Length)));

    [Fact]
    public void Kind3_UnitsAreFrames_TableIsGap()
    {
        var logical = SyntheticPack.Compressible(new Random(1), 200 * 1024);
        var file = SyntheticPack.Kind3(PackMagic.PPAK, logical, 64 * 1024);
        Assert.Equal("uopack-v1", _plugin.FormatId);
        Assert.True(Detect(file));

        var analysis = Analyze(file);
        Assert.Equal(UoPackLayoutKind.ChunkedZstd, analysis.Kind);
        Assert.Null(analysis.OpaqueReason);
        Assert.Equal(4, analysis.Units.Count);

        var chunks = Chunks(file);
        Tiles(file, chunks);
        const long framesStart = 32 + 4 * 4;
        long offset = framesStart;
        for (var i = 0; i < 4; i++)
        {
            var frame = SyntheticPack.Zstd(logical.AsSpan(i * 65536, Math.Min(65536, logical.Length - i * 65536)), 3);
            Assert.Equal(new FormatUnit(offset, frame.Length, Splittable: false), analysis.Units[i]);
            // Each frame (> MaxSize but atomic) is exactly one chunk.
            Assert.Single(chunks, c => c.Offset == offset && c.Length == frame.Length && Hash(frame) == Convert.ToHexString(c.Hash));
            offset += frame.Length;
        }
        // Header and size table: the gap before frame 0.
        Assert.Contains(chunks, c => c.Offset == 0 && c.End == framesStart);
    }

    [Fact]
    public void Kind3_TrailingBytes_AreAGap()
    {
        var kind3 = SyntheticPack.Kind3(PackMagic.PPAK, SyntheticPack.Compressible(new Random(9), 100_000), 32 * 1024);
        var trailing = SyntheticPack.RandomBytes(new Random(10), 3000);
        var file = (byte[])[.. kind3, .. trailing];

        var chunks = Chunks(file);

        Tiles(file, chunks);
        Assert.Equal(UoPackLayoutKind.ChunkedZstd, Analyze(file).Kind);
        // A chunk ends at the last frame, and the trailing bytes are chunked on their own.
        Assert.Contains(chunks, c => c.End == kind3.Length);
        var tail = chunks.Where(c => c.Offset >= kind3.Length).ToList();
        Assert.Equal(trailing.Length, tail.Sum(c => (long)c.Length));
        Assert.Equal(Plain(trailing).Select(c => Convert.ToHexString(c.Hash)), tail.Select(c => Convert.ToHexString(c.Hash)));
    }

    [Fact]
    public void Kind3_ChangeFrame_OnlyThatChunkAndTableChunkDiffer()
    {
        var v1 = SyntheticPack.Default(5);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.ChangeFrame("art/page_0001.bin", 1));
        var before = SyntheticPack.Bytes(v1["art/page_0001.bin"]);
        var after = SyntheticPack.Bytes(v2["art/page_0001.bin"]);
        var page = (ChunkedPackFile)v2["art/page_0001.bin"];
        var newFrame = SyntheticPack.Zstd(page.Logical.AsSpan(65536, 65536), 3);

        var c1 = Chunks(before);
        var c2 = Chunks(after);

        Tiles(after, c2);
        var added = Hashes(c2);
        added.ExceptWith(Hashes(c1));
        // The header and size table (44 bytes, one gap chunk) and frame 1.
        Assert.Equal(2, added.Count);
        Assert.Contains(Hash(newFrame), added);
        Assert.Contains(Hash(after.AsSpan(0, 32 + 4 * 3)), added);
        // Every other v1 frame is still a chunk in v2.
        Assert.Equal(c1.Count - 2, c1.Count(c => Hashes(c2).Contains(Convert.ToHexString(c.Hash))));
    }

    [Fact]
    public void RecordStore_UnitsAreCompressedPayloads_RawPayloadsAreGaps()
    {
        var rng = new Random(2);
        SyntheticRecord[] records =
        [
            new(SyntheticPack.RandomBytes(rng, 300), 0),
            new(SyntheticPack.Compressible(rng, 9000), 2),
            new([], 0),
            new(SyntheticPack.RandomBytes(rng, 5000), 0),
            new(SyntheticPack.Compressible(rng, 600), 2),
        ];
        var file = SyntheticPack.RecordStore(PackMagic.GUMP, records, slotCount: 6);
        Assert.True(Detect(file));

        var analysis = Analyze(file);
        var chunks = Chunks(file);

        Assert.Equal(UoPackLayoutKind.RecordStore, analysis.Kind);
        Tiles(file, chunks);
        // Only the compressed payloads are units; raw payloads (and the empty record) are chunked with the gaps.
        Assert.Equal(2, analysis.Units.Count);
        long offset = 32 + 8 * 6 + 24 * 5;
        var k = 0;
        foreach (var r in records.Where(r => r.Raw.Length > 0))
        {
            var stored = SyntheticPack.Stored(r);
            if (r.Codec != 0)
            {
                Assert.Equal(new FormatUnit(offset, stored.Length, Splittable: false), analysis.Units[k++]);
                Assert.Single(chunks, c => c.Offset == offset && Hash(stored) == Convert.ToHexString(c.Hash));
            }
            else
            {
                Assert.DoesNotContain(analysis.Units, u => u.Offset == offset);
            }
            offset += stored.Length;
        }
        Assert.Equal(file.Length, offset);
    }

    [Fact]
    public void RecordStore_InsertRecord_OtherLargePayloadChunksKeepHashes()
    {
        // Small chunks, so that many compressed (codec 2) payloads are at least MinSize long.
        var options = Small;
        var v1 = SyntheticPack.Default(6);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.InsertRecord("gumps/gumps.bin", 100));
        var before = SyntheticPack.Bytes(v1["gumps/gumps.bin"]);
        var after = SyntheticPack.Bytes(v2["gumps/gumps.bin"]);

        var units = Analyze(before).Units;
        var c2 = Hashes(Chunks(after, options));
        Tiles(after, Chunks(after, options));

        var large = units.Where(u => u.Length >= options.MinSize).ToList();
        Assert.True(large.Count > 20, $"{large.Count} large payloads");
        foreach (var u in large)
            Assert.Contains(Hash(before.AsSpan((int)u.Offset, (int)u.Length)), c2);
        // The inserted record's payload is a unit of v2.
        var inserted = SyntheticPack.Stored(((StorePackFile)v2["gumps/gumps.bin"]).Records[100]);
        Assert.Contains(Analyze(after).Units, u => after.AsSpan((int)u.Offset, (int)u.Length).SequenceEqual(inserted));
    }

    [Fact]
    public void RecordStore_Aliases_OneUnit()
    {
        var rng = new Random(3);
        var shared = SyntheticPack.Compressible(rng, 4000);
        SyntheticRecord[] records =
        [
            new(SyntheticPack.RandomBytes(rng, 700), 0),
            new(shared, 2),
            new([], 0, AliasOf: 1),
            new([], 0, AliasOf: 1),
            new(SyntheticPack.RandomBytes(rng, 800), 0),
        ];
        var file = SyntheticPack.RecordStore(PackMagic.GUMP, records, slotCount: 5);
        var sharedStored = SyntheticPack.Stored(records[1]);

        // The raw payloads are gaps; the shared compressed payload is one unit for its three ids.
        Assert.Equal(1, Analyze(file).Units.Count);
        Assert.Single(Chunks(file), c => Convert.ToHexString(c.Hash) == Hash(sharedStored));

        // A raw record row with the same payload range as the compressed one (a converter sharing identical content):
        // still one unit, and atomic, since one of the records sharing it is compressed.
        const int recordTable = 32 + 8 * 5;
        file.AsSpan(recordTable + 24, 24).CopyTo(file.AsSpan(recordTable + 48));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(recordTable + 48 + 12), (uint)sharedStored.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(recordTable + 48 + 16), 0);
        var analysis = Analyze(file);
        Assert.Equal(UoPackLayoutKind.RecordStore, analysis.Kind);
        var unit = Assert.Single(analysis.Units);
        Assert.False(unit.Splittable);
        Assert.Equal(sharedStored, file.AsSpan((int)unit.Offset, (int)unit.Length).ToArray());
        Tiles(file, Chunks(file));
    }

    [Fact]
    public void RecordStore_OverlappingPayloads_Opaque()
    {
        var rng = new Random(4);
        var file = SyntheticPack.RecordStore(PackMagic.SNDS,
            [new(SyntheticPack.RandomBytes(rng, 700), 0), new(SyntheticPack.RandomBytes(rng, 900), 0)], slotCount: 2);
        const int recordTable = 32 + 8 * 2;
        // Record 0 grows into record 1 (stored = raw, so codec 0 stays consistent).
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(recordTable + 8), 701);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(recordTable + 12), 701);

        var analysis = Analyze(file);

        Assert.Equal(UoPackLayoutKind.Opaque, analysis.Kind);
        Assert.Contains("overlap", analysis.OpaqueReason);
        EqualsPlain(file);
    }

    [Fact]
    public void RecordStore_RawRecordIsCdcGap_CompressedAboveMaxSizeWhole()
    {
        var options = ChunkingOptions.Default;
        var rng = new Random(5);
        var raw = SyntheticPack.RandomBytes(rng, 200 * 1024);
        var compressed = SyntheticPack.RandomBytes(rng, 100 * 1024); // incompressible: stored > MaxSize
        var huge = SyntheticPack.RandomBytes(rng, (4 << 20) + 300 * 1024); // zstd frame above 4 MiB
        var file = SyntheticPack.RecordStore(PackMagic.MMAP, [new(raw, 0), new(compressed, 2), new(huge, 2)], slotCount: 3);
        var units = Analyze(file).Units;
        // The raw record is no unit.
        Assert.Equal(2, units.Count);

        var chunks = Chunks(file, options);

        Tiles(file, chunks);
        List<ChunkBoundary> Inside(FormatUnit u) => chunks.Where(c => c.Offset >= u.Offset && c.End <= u.Offset + u.Length).ToList();
        // The tables and the raw record before the first unit are one gap, chunked content-defined up to the unit.
        var gap = new FormatUnit(0, units[0].Offset, Splittable: true);
        Assert.True(Inside(gap).Count > 1);
        Assert.Equal(gap.Length, Inside(gap).Sum(c => (long)c.Length));
        Assert.All(Inside(gap), c => Assert.InRange(c.Length, 1, options.MaxSize));
        // The compressed record above MaxSize but within 4 MiB stays one chunk.
        Assert.Single(Inside(units[0]));
        Assert.Equal(units[0].Length, Inside(units[0])[0].Length);
        // A compressed record above 4 MiB is split, every chunk within MaxSize.
        Assert.True(units[1].Length > 4 << 20);
        Assert.True(Inside(units[1]).Count > 1);
        Assert.Equal(units[1].Length, Inside(units[1]).Sum(c => (long)c.Length));
        Assert.All(Inside(units[1]), c => Assert.InRange(c.Length, 1, options.MaxSize));
    }

    [Fact]
    public void RecordStore_RawRecordEdit_ChangesOnlyNearbyGapChunks()
    {
        // compressed C0 | raw R1 (300 KiB) | compressed C2 | raw R3 (300 KiB); 512 bytes inside R1 change in place.
        var options = ChunkingOptions.Default;
        var rng = new Random(12);
        SyntheticRecord[] records =
        [
            new(SyntheticPack.RandomBytes(rng, 20 * 1024), 2),
            new(SyntheticPack.RandomBytes(rng, 300 * 1024), 0),
            new(SyntheticPack.RandomBytes(rng, 24 * 1024), 2),
            new(SyntheticPack.RandomBytes(rng, 300 * 1024), 0),
        ];
        var before = SyntheticPack.RecordStore(PackMagic.SNDS, records, slotCount: 4);
        var units = Analyze(before).Units;
        Assert.Equal(2, units.Count);
        var r1Start = units[0].Offset + units[0].Length;
        var r3Start = units[1].Offset + units[1].Length;
        var edit = r1Start + 150 * 1024;
        var after = before.ToArray();
        rng.NextBytes(after.AsSpan((int)edit, 512));

        var c1 = Chunks(before, options);
        var c2 = Chunks(after, options);
        Tiles(after, c2);
        Assert.Equal(units, Analyze(after).Units);

        var oldHashes = Hashes(c1);
        var changed = c2.Where(c => !oldHashes.Contains(Convert.ToHexString(c.Hash))).ToList();
        Assert.NotEmpty(changed);
        // Every changed chunk lies in R1, within a few MaxSize of the edit (FastCDC resynchronizes after it).
        Assert.All(changed, c =>
        {
            Assert.True(c.Offset >= r1Start && c.End <= units[1].Offset, $"changed chunk at {c.Offset} outside R1");
            Assert.True(c.End > edit - 2 * options.MaxSize && c.Offset < edit + 512 + 2 * options.MaxSize, $"changed chunk at {c.Offset} far from the edit");
        });
        // The compressed records, the start of R1 and all of R3 keep their chunks.
        foreach (var u in units)
            Assert.Contains(c2, c => c.Offset == u.Offset && c.Length == u.Length && oldHashes.Contains(Convert.ToHexString(c.Hash)));
        Assert.All(c2.Where(c => c.Offset >= r3Start || c.End <= r1Start + 64 * 1024), c => Assert.Contains(Convert.ToHexString(c.Hash), oldHashes));
    }

    [Fact]
    public void RecordStore_SmallPayloads_Grouped()
    {
        // 300 adjacent compressed payloads of 40 B to 4 KiB (raw payloads would be gaps between them).
        var rng = new Random(8);
        var records = Enumerable.Range(0, 300)
            .Select(_ => new SyntheticRecord(SyntheticPack.Compressible(rng, (int)(40 * Math.Pow(100, rng.NextDouble()))), 2))
            .ToArray();
        var gumps = SyntheticPack.RecordStore(PackMagic.GUMP, records, slotCount: 300);
        var options = ChunkingOptions.Default;
        var units = Analyze(gumps).Units;
        var small = units.Count(u => u.Length < options.MinSize);
        Assert.True(small > 50, $"{small} small payloads");

        var chunks = Chunks(gumps, options);

        Tiles(gumps, chunks);
        // Small adjacent payloads are grouped: far fewer chunks than units.
        Assert.True(chunks.Count < units.Count - small / 2, $"{chunks.Count} chunks for {units.Count} units ({small} small)");
    }

    [Fact]
    public void Brotli_Kind1And2_NotDetected_AndOpaqueIfForced()
    {
        var junk = SyntheticPack.RandomBytes(new Random(6), 5000);
        var spec = SyntheticPack.Apply(SyntheticPack.Default(6), new PackMutation.ToBrotliEpoch());
        byte[][] files =
        [
            SyntheticPack.Brotli(PackMagic.PPAK, 1, junk),
            SyntheticPack.Brotli(PackMagic.PPAK, 2, junk),
            SyntheticPack.Brotli(PackMagic.UORG, 2, junk),
            SyntheticPack.Bytes(spec["art/page_0000.bin"]),
            SyntheticPack.Bytes(spec["map/0/r_0_0.bin"]),
        ];
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(files[3].AsSpan(6)));
        foreach (var file in files)
        {
            Assert.False(Detect(file));
            var analysis = Analyze(file);
            Assert.Equal(UoPackLayoutKind.Opaque, analysis.Kind);
            Assert.Contains("Brotli", analysis.OpaqueReason);
            EqualsPlain(file);
        }
    }

    [Fact]
    public void RecordCodec1_Opaque_WithReason()
    {
        // F16: a Brotli-era store is Kind 0 with codec-1 records, so it is detected but tiles opaque (plain-equal).
        var spec = SyntheticPack.Apply(SyntheticPack.Default(7), new PackMutation.ToBrotliEpoch());
        var gumps = SyntheticPack.Bytes(spec["gumps/gumps.bin"]);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(gumps.AsSpan(6)));
        Assert.Contains(((StorePackFile)spec["gumps/gumps.bin"]).Records, r => r.Codec == 1);

        Assert.True(Detect(gumps));
        var analysis = Analyze(gumps);

        Assert.Equal(UoPackLayoutKind.Opaque, analysis.Kind);
        Assert.Equal("Brotli record (pre-1.6 pack)", analysis.OpaqueReason);
        EqualsPlain(gumps);
        EqualsPlain(gumps, ChunkingOptions.Default);

        // A store with codec-0 records only is unchanged by the epoch and still structured.
        var sounds = SyntheticPack.Bytes(spec["audio/sounds.bin"]);
        Assert.Equal(UoPackLayoutKind.RecordStore, Analyze(sounds).Kind);
    }

    [Fact]
    public void UnknownMagicKind0_NotDetected()
    {
        var payload = SyntheticPack.RandomBytes(new Random(8), 3000);
        var store = SyntheticPack.RecordStore(PackMagic.GUMP, [new(payload, 0)], 1);
        var kind3 = SyntheticPack.Kind3(PackMagic.PPAK, payload, 1024);
        var hues = BinaryPrimitives.ReadUInt32LittleEndian("HUES"u8);
        byte[] versioned = [.. kind3], reserved = [.. kind3], unknownKind = [.. kind3];
        BinaryPrimitives.WriteUInt16LittleEndian(versioned.AsSpan(4), 2);
        reserved[15] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(unknownKind.AsSpan(6), 4);
        byte[] unknownStore = [.. store];
        BinaryPrimitives.WriteUInt32LittleEndian(unknownStore, 0x12345678);

        byte[][] notDetected =
        [
            SyntheticPack.Kind0(0x12345678, payload), // unknown magic
            SyntheticPack.Kind0(PackMagic.TILE, payload), // known, Kind 0, not a store
            SyntheticPack.Kind0(hues, payload), // retired
            SyntheticPack.Kind3(0x12345678, payload, 1024), // unknown magic, Kind 3
            unknownStore, versioned, reserved, unknownKind,
            "PPAK"u8.ToArray(),
        ];
        foreach (var file in notDetected)
        {
            Assert.False(Detect(file));
            Assert.Equal(UoPackLayoutKind.Opaque, Analyze(file).Kind);
            EqualsPlain(file);
        }
        // Version 0 (pre-1.0 packs, same layout) is accepted.
        BinaryPrimitives.WriteUInt16LittleEndian(versioned.AsSpan(4), 0);
        Assert.True(Detect(versioned));
        Assert.Equal(UoPackLayoutKind.ChunkedZstd, Analyze(versioned).Kind);
        Assert.True(Detect(store));
    }

    [Fact]
    public void Fuzz_AllFixtureFiles_MutatedNeverThrow_AlwaysTile()
    {
        var rng = new Random(2026);
        var fixtures = FuzzFixtures();
        var opaque = 0;
        for (var n = 0; n < 2000; n++)
        {
            var source = fixtures[rng.Next(fixtures.Count)];
            var file = source.ToArray();
            if (rng.Next(4) == 0)
            {
                file = file[..rng.Next(file.Length + 1)];
            }
            else
            {
                // 1–8 flips, mostly in the header and tables where parsing happens.
                for (var f = rng.Next(1, 9); f > 0 && file.Length > 0; f--)
                {
                    var at = rng.Next(2) == 0 ? rng.Next(Math.Min(file.Length, 256)) : rng.Next(file.Length);
                    file[at] ^= (byte)(1 << rng.Next(8));
                }
            }

            using var ms = new MemoryStream(file, writable: false);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var analysis = UoPackFormat.Analyze(ms);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 4 << 20, $"case {n}: {allocated} bytes allocated");
            _plugin.Detect("x.bin", file.AsSpan(0, Math.Min(64, file.Length)));

            var chunks = Chunks(file);
            Tiles(file, chunks);
            GetChunksAllocationBounded(_plugin, file);
            if (analysis.Kind == UoPackLayoutKind.Opaque)
            {
                opaque++;
                var plain = Plain(file);
                Assert.Equal(plain.Select(c => (c.Offset, c.Length, Convert.ToHexString(c.Hash))),
                    chunks.Select(c => (c.Offset, c.Length, Convert.ToHexString(c.Hash))));
            }
        }
        // The corpus exercises both outcomes.
        Assert.InRange(opaque, 100, 1900);
    }

    /// <summary>
    /// A valid store of <paramref name="records"/> raw payloads of <paramref name="payload"/>'s length, each followed by
    /// <paramref name="gap"/> unused bytes. With 1-byte payloads and gaps, every payload and gap would be a chunk.
    /// </summary>
    internal static byte[] GappedStore(int records, int gap = 1, byte[]? payload = null)
    {
        var size = payload?.Length ?? 1;
        var stride = size + gap;
        var payloadStart = 32 + 8L * records + 24L * records;
        var file = new byte[payloadStart + (long)stride * records];
        "GUMP"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), (uint)records);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(20), (uint)records);
        var recordTable = 32 + 8 * records;
        for (var i = 0; i < records; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(32 + 8 * i), (uint)i + 1);
            var at = payloadStart + (long)stride * i;
            var row = file.AsSpan(recordTable + 24 * i, 24);
            BinaryPrimitives.WriteUInt64LittleEndian(row, (ulong)at);
            BinaryPrimitives.WriteUInt32LittleEndian(row[8..], (uint)size);
            BinaryPrimitives.WriteUInt32LittleEndian(row[12..], (uint)size);
            if (payload is null) file[at] = (byte)i;
            else payload.CopyTo(file.AsSpan((int)at));
            if (gap > 0) file[at + size] = (byte)(i >> 8);
        }
        return file;
    }

    [Fact]
    public void GappedStore_IsFragmented_EqualsPlain_ChunkCountAndAllocationBounded()
    {
        // ~3.4 MB, 100,000 one-byte payloads with one-byte gaps between them: tiled by units this would be ~200,000
        // chunks; above the short-piece cap it is chunked like a plain file.
        var file = GappedStore(100_000);
        Assert.Equal(UoPackLayoutKind.RecordStore, Analyze(file).Kind);
        var options = ChunkingOptions.Default;

        var (allocated, count) = GetChunksAllocation(_plugin, file, options);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"GetChunks x2: {allocated} bytes allocated (second pass) for {file.Length} bytes, {count} chunks");
        Assert.True(count <= file.Length / options.MinSize + 2, $"{count} chunks");
        var limit = (4L << 20) + 2L * file.Length + 64L * count;
        Assert.True(allocated < limit, $"GetChunks allocated {allocated} bytes for {file.Length} bytes ({count} chunks; limit {limit})");
        EqualsPlain(file, options);
    }

    [Fact]
    public void ContiguousTinyPayloads_ThatAllCutGroups_AreFragmented_EqualsPlain()
    {
        // Without gaps, tiny payloads are grouped, but a crafted payload whose hash always cuts would still make a
        // group (and a chunk) per payload. Find a 2-byte content that cuts at AverageSize 16 KiB.
        var options = ChunkingOptions.Default;
        byte[]? cutter = null;
        for (var v = 0; v < 65536 && cutter is null; v++)
        {
            byte[] candidate = [(byte)v, (byte)(v >> 8)];
            var h = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(candidate));
            if ((UInt128)h * (ulong)options.AverageSize < (UInt128)2ul << 64) cutter = candidate;
        }
        Assert.NotNull(cutter);
        var file = GappedStore(50_000, gap: 0, payload: cutter);
        Assert.Equal(UoPackLayoutKind.RecordStore, Analyze(file).Kind);

        var (_, count) = GetChunksAllocation(_plugin, file, options);

        Assert.True(count <= file.Length / options.MinSize + 2, $"{count} chunks");
        EqualsPlain(file, options);
    }

    private static List<byte[]> FuzzFixtures()
    {
        var rng = new Random(77);
        var records = new List<SyntheticRecord>();
        for (var i = 0; i < 30; i++)
            records.Add(i % 7 == 6 ? new SyntheticRecord([], 0, AliasOf: i - 3)
                : i % 2 == 0 ? new SyntheticRecord(SyntheticPack.RandomBytes(rng, rng.Next(1, 600)), 0)
                : new SyntheticRecord(SyntheticPack.Compressible(rng, rng.Next(1, 3000)), 2));
        var brotliStore = records.Select(r => r.Codec == 2 ? r with { Codec = 1 } : r).ToList();
        var logical = SyntheticPack.Compressible(rng, 40_000);
        return
        [
            SyntheticPack.Kind3(PackMagic.PPAK, logical, 4096),
            SyntheticPack.Kind3(PackMagic.UORG, logical[..9000], 9000),
            SyntheticPack.RecordStore(PackMagic.GUMP, records, 40),
            SyntheticPack.RecordStore(PackMagic.CLIL, brotliStore, 30),
            SyntheticPack.Kind0(PackMagic.TILE, logical[..2000]),
            SyntheticPack.Brotli(PackMagic.PPAK, 2, logical[..3000]),
        ];
    }

    [Fact]
    public void Deterministic_TwoRunsIdentical()
    {
        using var trees = new TestTrees();
        var spec = SyntheticPack.Apply(SyntheticPack.Default(11), new PackMutation.InsertRecord("gumps/gumps.bin", 3));
        var again = SyntheticPack.Apply(SyntheticPack.Default(11), new PackMutation.InsertRecord("gumps/gumps.bin", 3));
        SyntheticPack.Write(trees.Output("a"), spec);
        SyntheticPack.Write(trees.Output("b"), again);

        var files = Directory.GetFiles(trees.Output("a"), "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(trees.Output("a"), p)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(10, files.Count);
        foreach (var rel in files)
        {
            var a = File.ReadAllBytes(Path.Combine(trees.Output("a"), rel));
            Assert.Equal(a, File.ReadAllBytes(Path.Combine(trees.Output("b"), rel)));
            var first = Chunks(a, ChunkingOptions.Default);
            var second = Chunks(a, ChunkingOptions.Default);
            Assert.Equal(first.Select(c => (c.Offset, c.Length, Convert.ToHexString(c.Hash))),
                second.Select(c => (c.Offset, c.Length, Convert.ToHexString(c.Hash))));
        }
    }

    [Fact]
    public void Default_HasTheDocumentedFilesAndManifest()
    {
        using var trees = new TestTrees();
        var spec = SyntheticPack.Default(12);
        SyntheticPack.Write(trees.Output(), spec);

        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(trees.Output(), "manifest.json")));
        var listed = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(f => (Path: f.GetProperty("path").GetString()!, Size: f.GetProperty("size").GetInt64(), Sha: f.GetProperty("sha256").GetString()!))
            .ToList();
        Assert.Equal(1, manifest.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(
            ["art/page_0000.bin", "art/page_0001.bin", "art/page_0002.bin", "audio/sounds.bin", "gumps/gumps.bin",
             "loose/prof.txt", "map/0/r_0_0.bin", "map/0/r_0_1.bin", "tiledata.bin"],
            listed.Select(f => f.Path));
        foreach (var (path, size, sha) in listed)
        {
            var bytes = File.ReadAllBytes(Path.Combine(trees.Output(), path));
            Assert.Equal(size, bytes.Length);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha);
            var expectDetected = path.StartsWith("art/", StringComparison.Ordinal) || path.StartsWith("map/", StringComparison.Ordinal)
                || path is "gumps/gumps.bin" or "audio/sounds.bin";
            Assert.Equal(expectDetected, Detect(bytes));
            Assert.Equal(expectDetected, Analyze(bytes).Kind != UoPackLayoutKind.Opaque);
        }

        var gumps = (StorePackFile)spec["gumps/gumps.bin"];
        Assert.Equal(300, gumps.Records.Count);
        Assert.Equal(20, gumps.Records.Count(r => r.AliasOf is not null));
        Assert.Contains(gumps.Records, r => r.Codec == 0 && r.AliasOf is null);
        Assert.Contains(gumps.Records, r => r.Codec == 2);
        Assert.All(gumps.Records.Where(r => r.AliasOf is null), r => Assert.InRange(r.Raw.Length, 40, 40 * 1024));
        Assert.All(((StorePackFile)spec["audio/sounds.bin"]).Records, r => Assert.InRange(r.Raw.Length, 20 * 1024, 300 * 1024));
        var region = (ChunkedPackFile)spec["map/0/r_0_0.bin"];
        Assert.Equal(1, region.FrameCount);
    }

    [Fact]
    public void Mutations_ChangeWhatTheySay()
    {
        var v1 = SyntheticPack.Default(13);
        const string page = "art/page_0000.bin";

        var recompressed = SyntheticPack.Apply(v1, new PackMutation.RecompressFrame(page, 2, 19));
        Assert.Equal(((ChunkedPackFile)v1[page]).Logical, ((ChunkedPackFile)recompressed[page]).Logical);
        Assert.NotEqual(SyntheticPack.Bytes(v1[page]), SyntheticPack.Bytes(recompressed[page]));

        var grown = SyntheticPack.Apply(v1, new PackMutation.GrowRecord("audio/sounds.bin", 2));
        Assert.Equal(((StorePackFile)v1["audio/sounds.bin"]).Records[2].Raw.Length + 1024,
            ((StorePackFile)grown["audio/sounds.bin"]).Records[2].Raw.Length);

        var added = SyntheticPack.Apply(v1, new PackMutation.AddPage());
        Assert.Equal(v1.Files.Count + 1, added.Files.Count);
        Assert.True(Detect(SyntheticPack.Bytes(added["art/page_0003.bin"])));

        var inserted = SyntheticPack.Apply(v1, new PackMutation.InsertRecord("gumps/gumps.bin", 10));
        var g1 = (StorePackFile)v1["gumps/gumps.bin"];
        var g2 = (StorePackFile)inserted["gumps/gumps.bin"];
        Assert.Equal(g1.Records.Count + 1, g2.Records.Count);
        // Aliases still point at the same content.
        for (var i = 0; i < g1.Records.Count; i++)
            if (g1.Records[i].AliasOf is { } t)
                Assert.Equal(g1.Records[t].Raw, g2.Records[g2.Records[i < 10 ? i : i + 1].AliasOf!.Value].Raw);
    }

    [Fact]
    public void Plugin_DoesNotReferenceClassicUoOrUoPack()
    {
        var references = typeof(UoPackFormat).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(references, n => n.StartsWith("ClassicUO", StringComparison.OrdinalIgnoreCase)
                                               || n.StartsWith("Uo.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, n => n.StartsWith("PatchSync.Formats.Uop", StringComparison.Ordinal));
        Assert.Contains("PatchSync.SDK", references);
        Assert.True(typeof(IFormatPlugin).IsAssignableFrom(typeof(UoPackFormat)));
    }

    [Fact]
    public void RealPacks_EveryBinFileAnalyzes()
    {
        Assert.SkipWhen(TestData.UoPacksPath is null, "PATCHSYNC_UO_PACKS not set");
        var output = TestContext.Current.TestOutputHelper;
        var versions = Directory.GetDirectories(TestData.UoPacksPath!, "classic-*").Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(versions);
        // The short-piece cap (UnitTiler.Plan) must never make a real pack file fragmented.
        var worst = new Dictionary<string, (double Ratio, string File, long Short, long Cap)>();
        ChunkingOptions[] planOptions = [ChunkingOptions.Default, ChunkingOptions.LargeFiles];
        var planBuffer = new byte[planOptions.Max(o => o.MaxSize)];
        foreach (var version in versions)
        {
            var tally = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in Directory.GetFiles(version, "*.bin", SearchOption.AllDirectories))
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
                var head = new byte[64];
                var n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                var detected = _plugin.Detect(path, head.AsSpan(0, n));
                var analysis = UoPackFormat.Analyze(fs);
                var magic = n >= 4 ? System.Text.Encoding.ASCII.GetString(head, 0, 4) : "?";
                var kind = n >= 8 ? BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6)) : -1;
                var reason = analysis.OpaqueReason is null ? "" : " " + Shorten(analysis.OpaqueReason);
                var key = $"{magic} kind {kind} detected={detected} {analysis.Kind}{reason}";
                tally[key] = tally.GetValueOrDefault(key) + 1;
                // A detected file is structured unless it is a Brotli-era store (F16).
                if (detected && analysis.Kind == UoPackLayoutKind.Opaque)
                    Assert.Equal("Brotli record (pre-1.6 pack)", analysis.OpaqueReason);
                if (Path.GetFileName(version) == "classic-1.6" && detected)
                    Assert.NotEqual(UoPackLayoutKind.Opaque, analysis.Kind);
                if (analysis.Kind != UoPackLayoutKind.Opaque)
                    foreach (var o in planOptions)
                    {
                        var plan = UnitTiler.Plan(fs, analysis.Units, o, planBuffer, stopAtCap: false);
                        Assert.False(plan.Fragmented, $"{path}: {plan.ShortPieces} short pieces > cap {plan.Cap} (MinSize {o.MinSize})");
                        var planKey = $"MinSize {o.MinSize}";
                        var ratio = (double)plan.ShortPieces / plan.Cap;
                        if (!worst.TryGetValue(planKey, out var w) || ratio > w.Ratio)
                            worst[planKey] = (ratio, Path.GetRelativePath(TestData.UoPacksPath!, path), plan.ShortPieces, plan.Cap);
                    }
            }
            output?.WriteLine($"{Path.GetFileName(version)}:");
            foreach (var (key, count) in tally) output?.WriteLine($"  {count,5} × {key}");
        }
        foreach (var (key, w) in worst)
            output?.WriteLine($"Highest short pieces / cap at {key}: {w.Short} / {w.Cap} ({w.Ratio:P1}) in {w.File}");
    }

    [Fact]
    public void RealPacks_Zstd_StructuredFilesTile()
    {
        Assert.SkipWhen(TestData.UoPacksPath is null, "PATCHSYNC_UO_PACKS not set");
        var pack = Path.Combine(TestData.UoPacksPath!, "classic-1.6");
        Assert.SkipUnless(Directory.Exists(pack), "classic-1.6 not present");
        string[] files =
        [
            "art/page_0000.bin", "anim/page_0000.bin", "map/0/r_0_0.bin", "gumps/gumps.bin", "audio/sounds.bin",
            "audio/music.bin", "text/cliloc.bin", "text/unifont.bin", "multimap.bin", "skills.bin",
        ];
        var options = ChunkingOptions.LargeFiles;
        foreach (var rel in files)
        {
            var path = Path.Combine(pack, rel);
            if (!File.Exists(path)) continue;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
            var analysis = UoPackFormat.Analyze(fs);
            Assert.NotEqual(UoPackLayoutKind.Opaque, analysis.Kind);
            var chunks = _plugin.GetChunks(fs, options).ToList();
            long end = 0;
            foreach (var c in chunks)
            {
                Assert.Equal(end, c.Offset);
                Assert.InRange(c.Length, 1, 4 << 20);
                end = c.End;
            }
            Assert.Equal(fs.Length, end);
            if (analysis.Units.Count == 0)
            {
                // A store of raw records only (sounds, music) is structured but has no units: it tiles exactly like a plain file.
                Assert.Equal(UoPackLayoutKind.RecordStore, analysis.Kind);
                fs.Position = 0;
                var plain = new FastCDCChunker().Chunk(fs, options).ToList();
                Assert.Equal(plain.Count, chunks.Count);
                for (var i = 0; i < plain.Count; i++)
                {
                    Assert.Equal(plain[i].Offset, chunks[i].Offset);
                    Assert.Equal(plain[i].Hash, chunks[i].Hash);
                }
                continue;
            }
            var firstUnit = analysis.Units[0].Offset;
            Assert.Contains(chunks, c => c.Offset == firstUnit);
        }
    }

    private static string Shorten(string reason) =>
        reason.StartsWith("Record ", StringComparison.Ordinal) ? "record check failed: " + reason[(reason.IndexOf(':') + 2)..] : reason;
}
