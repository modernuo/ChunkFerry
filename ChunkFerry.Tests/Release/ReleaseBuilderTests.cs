using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class ReleaseBuilderTests : IDisposable
{
    private readonly TestTrees _tree = new();

    public void Dispose() => _tree.Dispose();

    private static ReleaseBuildOptions Opts(long bundle = 64L << 20, DateTime? date = null, IReadOnlyList<string>? exclude = null,
        IReadOnlyList<string>? excludePaths = null) => new()
    {
        Chunking = new ChunkingOptions { MinSize = 256, AverageSize = 512, MaxSize = 1024 },
        CompressionLevel = 3,
        TargetBundleSize = bundle,
        BuildDate = date ?? new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        MaxConcurrency = 4,
        ExcludePatterns = exclude ?? ["*.log"],
        ExcludePaths = excludePaths ?? [],
    };

    private Task<ReleaseBuildResult> Build(ReleaseBuildOptions o, string out_ = "out",
        FormatRegistry? formats = null) =>
        new ReleaseBuilder(new FastCDCChunker(), formats)
            .BuildAsync(_tree.Source, _tree.Output(out_), "1.0.0", o, null, CancellationToken.None);

    private ChunkTable ReadTable(ReleaseBuildResult r, string out_ = "out") =>
        ReleaseMetadata.DecodeChunkTable(File.ReadAllBytes(Path.Combine(_tree.Output(out_), "chunks.bin.zst")),
            r.Manifest.ChunkTable, r.Manifest.Files.Count);

    [Fact]
    public async Task Build_ProducesLayout()
    {
        _tree.Add("a.bin", TestTrees.Random(5000, 1));
        _tree.Add("sub/b.bin", TestTrees.Random(3000, 2));
        var r = await Build(Opts());
        var o = _tree.Output();
        Assert.True(File.Exists(Path.Combine(o, "manifest.json.zst")));
        Assert.True(File.Exists(Path.Combine(o, "chunks.bin.zst")));
        Assert.True(File.Exists(Path.Combine(o, "bundles", "0000.cfb")));
        ReleaseValidator.Validate(r.Manifest, ReadTable(r));
        Assert.Equal(["a.bin", "sub/b.bin"], r.Manifest.Files.Select(f => f.Path));
        Assert.Empty(Directory.GetFiles(o, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("")]
    [InlineData("game")]
    public async Task Build_SourceIsOrIsInsideTheOutput_Refused_AndDeletesNothing(string below)
    {
        _tree.Add("game/bundles/a.bin", TestTrees.Random(5000, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => new ReleaseBuilder(new FastCDCChunker())
            .BuildAsync(Path.Combine(_tree.Source, below), _tree.Source, "1.0.0", Opts(), null, CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(_tree.Source, "game", "bundles", "a.bin")));
    }

    [Fact]
    public async Task Build_LinkToAnExcludedFolder_IsNotReleased()
    {
        _tree.Add("a.bin", TestTrees.Random(5000, 1));
        var outside = Directory.CreateTempSubdirectory("cf-keys-").FullName;
        var link = Path.Combine(_tree.Source, "linked");
        try
        {
            File.WriteAllText(Path.Combine(outside, "release.key"), "secret");
            File.WriteAllText(Path.Combine(outside, "shared.bin"), "content");
            if (!TestLinks.TryDirectoryLink(link, outside)) Assert.Skip("Cannot create a directory link here (no privilege).");

            var r = await Build(Opts(excludePaths: [Path.Combine(outside, "release.key")]));

            Assert.Equal(["a.bin", "linked/shared.bin"], r.Manifest.Files.Select(f => f.Path));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task Build_DedupsAcrossFiles()
    {
        var data = TestTrees.Random(20_000, 3);
        _tree.Add("one.bin", data);
        _tree.Add("two.bin", data);
        var r = await Build(Opts());
        Assert.Equal(20_000, r.UniqueRawBytes);
        Assert.Equal(40_000, r.RawBytes);
        var t = ReadTable(r);
        Assert.Equal(t.GetFileChunks(0).ToArray(), t.GetFileChunks(1).ToArray());
        Assert.Equal(r.Manifest.Files[0].Sha256, r.Manifest.Files[1].Sha256);
    }

    [Fact]
    public async Task Build_OrdersChunksByFirstUse()
    {
        _tree.Add("a.bin", TestTrees.Random(10_000, 4));
        _tree.Add("b.bin", TestTrees.Random(10_000, 5));
        var r = await Build(Opts(bundle: 4096));
        var t = ReadTable(r);
        var a = t.GetFileChunks(0).ToArray();
        Assert.Equal(Enumerable.Range(0, a.Length), a);
        var b = t.GetFileChunks(1).ToArray();
        Assert.Equal(Enumerable.Range(a.Length, b.Length), b);
        for (var i = 1; i < t.Chunks.Count; i++)
        {
            var p = t.Chunks[i - 1]; var c = t.Chunks[i];
            Assert.True(c.Bundle > p.Bundle || (c.Bundle == p.Bundle && c.Offset == p.Offset + p.CompressedLength));
        }
    }

    [Fact]
    public async Task Build_RepeatedChunkFile_StoresOnce()
    {
        var block = TestTrees.Random(1024, 6);
        _tree.Add("rep.bin", Enumerable.Range(0, 100).SelectMany(_ => block).ToArray());
        var r = await Build(Opts());
        // 101 chunks; the two content-defined lead-in chunks, the repeated max-size chunk and the tail are the only distinct ones.
        Assert.Equal(101, ReadTable(r).GetFileChunks(0).Length);
        Assert.True(r.UniqueChunks <= 4, $"UniqueChunks={r.UniqueChunks}");
        ReleaseValidator.Validate(r.Manifest, ReadTable(r));
    }

    [Fact]
    public async Task Build_EmptyAndTinyFiles()
    {
        _tree.Add("empty.bin", []);
        _tree.Add("tiny.bin", TestTrees.Random(10, 7));
        var r = await Build(Opts());
        var t = ReadTable(r);
        Assert.Equal(0, t.GetFileChunks(0).Length);
        var tiny = t.GetFileChunks(1).ToArray();
        Assert.Single(tiny);
        Assert.Equal(10, t.Chunks[tiny[0]].Length);
        ReleaseValidator.Validate(r.Manifest, t);
    }

    [Fact]
    public async Task Build_IsDeterministic()
    {
        _tree.Add("z.bin", TestTrees.Random(30_000, 8));
        _tree.Add("a/x.bin", TestTrees.Random(9_000, 9));
        _tree.Add("a/y.bin", TestTrees.Random(9_000, 9));
        await Build(Opts(bundle: 8192), "o1");
        await Build(Opts(bundle: 8192), "o2");
        var f1 = Directory.GetFiles(_tree.Output("o1"), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_tree.Output("o1"), p)).Order().ToList();
        var f2 = Directory.GetFiles(_tree.Output("o2"), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_tree.Output("o2"), p)).Order().ToList();
        Assert.Equal(f1, f2);
        Assert.True(f1.Count >= 4);
        foreach (var f in f1)
            Assert.Equal(File.ReadAllBytes(Path.Combine(_tree.Output("o1"), f)), File.ReadAllBytes(Path.Combine(_tree.Output("o2"), f)));
    }

    [Fact]
    public async Task Build_LargeChunks_AreCompressedInBoundedBatches_WithTheSameBytes()
    {
        const int max = ReleaseValidator.MaxChunkSize;
        var data = TestTrees.Random(18 * max + 12_345, 7);
        _tree.Add("big.bin", data);
        var options = new ReleaseBuildOptions
        {
            Chunking = new ChunkingOptions { MinSize = max - 64, AverageSize = max - 64, MaxSize = max },
            CompressionLevel = 1, MaxConcurrency = 2, BuildDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        };
        var steps = new List<long> { 0 };
        var result = await new ReleaseBuilder(new FastCDCChunker()).BuildAsync(_tree.Source, _tree.Output("out"), "1.0.0", options,
            new SyncProgress<ReleaseBuildProgress>(p => { if (p.Phase == ReleaseBuildPhase.Compressing) steps.Add(p.BytesDone); }), CancellationToken.None);

        // The bundles are the chunks' frames back to back, whatever the batches were.
        var frames = new MemoryStream();
        long offset = 0;
        foreach (var chunk in ReadTable(result).Chunks)
        {
            var frame = ChunkCodec.Compress(data.AsSpan((int)offset, chunk.Length).ToArray(), options.CompressionLevel);
            Assert.Equal(frame.Length, chunk.CompressedLength);
            frames.Write(frame);
            offset += chunk.Length;
        }
        Assert.Equal(data.Length, offset);
        var bundles = result.Manifest.Bundles.SelectMany(b => File.ReadAllBytes(Path.Combine(_tree.Output("out"), b.Path))).ToArray();
        Assert.True(frames.ToArray().AsSpan().SequenceEqual(bundles));

        Assert.Equal(data.Length, steps[^1]);
        Assert.All(steps.Zip(steps.Skip(1), (a, b) => b - a), size => Assert.InRange(size, 1, 64L << 20));
    }

    [Fact]
    public async Task Build_RollsBundles()
    {
        _tree.Add("a.bin", TestTrees.Random(20_000, 10));
        var r = await Build(Opts(bundle: 4096));
        Assert.True(r.Manifest.Bundles.Count > 1);
        var t = ReadTable(r);
        var maxFrame = t.Chunks.Max(c => c.CompressedLength);
        foreach (var b in r.Manifest.Bundles.SkipLast(1)) Assert.True(b.Size <= 4096 + maxFrame);
        foreach (var b in r.Manifest.Bundles)
            Assert.Equal(b.Size, new FileInfo(Path.Combine(_tree.Output(), b.Path)).Length);
        ReleaseValidator.Validate(r.Manifest, t);
    }

    [Fact]
    public async Task Build_RejectsCaseCollision()
    {
        _tree.Add("A.bin", [1, 2, 3]);
        var lower = Path.Combine(_tree.Source, "a.bin");
        if (File.Exists(lower)) Assert.Skip("Case-insensitive file system.");
        _tree.Add("a.bin", [4, 5, 6]);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(Opts()));
        Assert.Contains("A.bin", ex.Message);
        Assert.Contains("a.bin", ex.Message);
        Assert.False(Directory.Exists(_tree.Output()));
    }

    [Fact]
    public async Task Build_RejectsNonPortableName_BeforeWritingOutput()
    {
        _tree.Add("ok.bin", [1]);
        _tree.Add("100%.png", [2]);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(Opts()));
        Assert.Contains("100%.png", ex.Message);
        Assert.False(Directory.Exists(_tree.Output()));
    }

    /// <summary>Claims every <c>.uop</c> file and cuts it into fixed-size units (no detection by content).</summary>
    private sealed class FixedUnitPlugin(int unit, bool skipByte = false) : IFormatPlugin
    {
        public string FormatId => "test-uop";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => relativePath.EndsWith(".uop", StringComparison.Ordinal);

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
        {
            using var ms = new MemoryStream();
            file.CopyTo(ms);
            var data = ms.ToArray();
            for (var off = 0; off < data.Length; off += unit)
            {
                var start = off + (skipByte && off > 0 ? 1 : 0);
                var len = Math.Min(unit, data.Length - off);
                yield return new ChunkBoundary(start, len - (start - off), System.Security.Cryptography.SHA256.HashData(data.AsSpan(start, len - (start - off))));
            }
        }
    }

    private static FormatRegistry Formats(IFormatPlugin plugin) => FormatRegistry.Empty.Add(plugin);

    [Fact]
    public async Task Build_DetectsFormatByHead_RecordsFormat()
    {
        // Units of MinSize or more are one chunk each (2000 > MaxSize stays whole); the 20-byte header is a gap.
        _tree.Add("units.bin", TestUnitsFormat.Create([TestTrees.Random(300, 11), TestTrees.Random(2000, 12), TestTrees.Random(700, 13)]));
        _tree.Add("plain.bin", TestTrees.Random(1000, 14));
        _tree.Add("tiny.bin", TestUnitsFormat.Create([])); // head shorter than 64 bytes
        var r = await Build(Opts(), formats: Formats(new TestUnitsFormat()));
        Assert.Equal(["plain.bin", "tiny.bin", "units.bin"], r.Manifest.Files.Select(f => f.Path));
        Assert.Null(r.Manifest.Files[0].Format);
        Assert.Equal(TestUnitsFormat.Id, r.Manifest.Files[1].Format);
        Assert.Equal(TestUnitsFormat.Id, r.Manifest.Files[2].Format);
        var t = ReadTable(r);
        Assert.Equal([20, 300, 2000, 700], t.GetFileChunks(2).ToArray().Select(i => t.Chunks[i].Length));
        ReleaseValidator.Validate(r.Manifest, t);
    }

    [Fact]
    public async Task Build_WithoutRegisteredPlugin_FormatFileIsPlain()
    {
        _tree.Add("units.bin", TestUnitsFormat.Create([TestTrees.Random(2000, 15)]));
        var r = await Build(Opts());
        Assert.Null(Assert.Single(r.Manifest.Files).Format);
        var t = ReadTable(r);
        Assert.All(t.GetFileChunks(0).ToArray(), i => Assert.True(t.Chunks[i].Length <= 1024));
    }

    [Fact]
    public async Task Build_FormatFileWith1MiBChunk_BuildsAndValidates()
    {
        // Chunking.MaxSize is 1 KiB here; a format plugin may still emit chunks up to ReleaseValidator.MaxChunkSize.
        _tree.Add("art.uop", TestTrees.Random(1 << 20, 21));
        var r = await Build(Opts(), formats: Formats(new FixedUnitPlugin(1 << 20)));
        var t = ReadTable(r);
        Assert.Equal(1 << 20, t.Chunks[Assert.Single(t.GetFileChunks(0).ToArray())].Length);
        ReleaseValidator.Validate(r.Manifest, t);
    }

    [Fact]
    public async Task Build_FormatChunkAbove4MiB_IsRejected()
    {
        _tree.Add("art.uop", TestTrees.Random(ReleaseValidator.MaxChunkSize + 1, 22));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Build(Opts(), formats: Formats(new FixedUnitPlugin(ReleaseValidator.MaxChunkSize + 1))));
    }

    [Fact]
    public async Task Build_RejectsPluginThatDoesNotTile()
    {
        _tree.Add("art.uop", TestTrees.Random(1000, 13));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Build(Opts(), formats: Formats(new FixedUnitPlugin(300, skipByte: true))));
    }

    /// <summary>Claims every <c>.uop</c> file, yields one chunk, then throws <paramref name="error"/> mid-enumeration.</summary>
    private sealed class ThrowingPlugin(Func<Exception> error) : IFormatPlugin
    {
        public string FormatId => "test-throw";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => relativePath.EndsWith(".uop", StringComparison.Ordinal);

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
        {
            var first = new byte[100];
            file.ReadExactly(first);
            yield return new ChunkBoundary(0, 100, System.Security.Cryptography.SHA256.HashData(first));
            throw error();
        }
    }

    public static TheoryData<string> DataErrors => ["InvalidData", "EndOfStream", "Format", "Overflow"];

    [Theory]
    [MemberData(nameof(DataErrors))]
    public async Task Build_PluginDataFailure_FileBuiltPlain_WithWarning(string kind)
    {
        Func<Exception> error = kind switch
        {
            "InvalidData" => () => new InvalidDataException("bad table"),
            "EndOfStream" => () => new EndOfStreamException("short"),
            "Format" => () => new FormatException("bad field"),
            _ => () => new OverflowException("huge"),
        };
        var data = TestTrees.Random(5000, 30);
        _tree.Add("art.uop", data);
        _tree.Add("plain.bin", TestTrees.Random(2000, 31));

        var r = await Build(Opts(), formats: Formats(new ThrowingPlugin(error)));

        var file = r.Manifest.Files.Single(f => f.Path == "art.uop");
        Assert.Null(file.Format);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)), file.Sha256);
        var t = ReadTable(r);
        // Exactly the plain chunker's cut.
        using var ms = new MemoryStream(data);
        var plain = new FastCDCChunker().Chunk(ms, Opts().Chunking).Select(c => c.Length).ToArray();
        Assert.Equal(plain, t.GetFileChunks(0).ToArray().Select(i => t.Chunks[i].Length));
        ReleaseValidator.Validate(r.Manifest, t);
        var warning = Assert.Single(r.Warnings);
        Assert.Equal(ReleaseBuildWarningCodes.FormatFallback, warning.Code);
        Assert.Equal("build.formatFallback", warning.Code);
        Assert.Equal("art.uop", warning.Path);
        Assert.Contains("art.uop", warning.Message);
        Assert.Contains("test-throw", warning.Message);
    }

    /// <summary>Truncates the file it reads, then hits its end, as a source file shrinking mid-build would.</summary>
    private sealed class ShrinkingPlugin(string fullPath) : IFormatPlugin
    {
        public string FormatId => "test-shrink";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => relativePath.EndsWith(".uop", StringComparison.Ordinal);

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
        {
            using (var w = new FileStream(fullPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                w.SetLength(100);
            throw new EndOfStreamException("the file ended");
        }
    }

    [Fact]
    public async Task Build_SourceShrinksUnderPlugin_FailsAsChanged()
    {
        // Windows share modes stop a writer while the builder holds the file, so the race only exists elsewhere.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a file open for reading cannot be truncated on Windows");
        var path = _tree.Add("art.uop", TestTrees.Random(5000, 34));
        var ex = await Assert.ThrowsAsync<IOException>(() => Build(Opts(), formats: Formats(new ShrinkingPlugin(path))));
        Assert.Contains("changed while building", ex.Message);
    }

    [Fact]
    public async Task Build_PluginBug_FailsBuild()
    {
        _tree.Add("art.uop", TestTrees.Random(5000, 32));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Build(Opts(), formats: Formats(new ThrowingPlugin(() => new NotSupportedException("bug")))));
    }

    /// <summary>Throws a data exception from <see cref="Detect"/>: unlike GetChunks, that is never a plain fallback.</summary>
    private sealed class ThrowingDetectPlugin : IFormatPlugin
    {
        public string FormatId => "test-detect-throw";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => throw new InvalidDataException("bad head");

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options) => throw new System.Diagnostics.UnreachableException();
    }

    [Fact]
    public async Task Build_DetectDataException_FailsBuild()
    {
        _tree.Add("art.uop", TestTrees.Random(5000, 35));
        await Assert.ThrowsAsync<InvalidDataException>(() => Build(Opts(), formats: Formats(new ThrowingDetectPlugin())));
    }

    [Fact]
    public async Task Build_NoPluginFailure_NoWarnings()
    {
        _tree.Add("units.bin", TestUnitsFormat.Create([TestTrees.Random(2000, 33)]));
        var r = await Build(Opts(), formats: Formats(new TestUnitsFormat()));
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public async Task Build_ExcludesChunkFerryDirectoryAndPatterns()
    {
        _tree.Add("a.bin", [1, 2, 3]);
        _tree.Add(".chunkferry/state.json", [9]);
        _tree.Add("x/debug.log", [9]);
        var r = await Build(Opts());
        Assert.Equal(["a.bin"], r.Manifest.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Build_StrategyOverrideAndDelete()
    {
        _tree.Add("keep.cfg", [1, 2, 3]);
        _tree.Add("old.bin", TestTrees.Random(2000, 14));
        var o = new ReleaseBuildOptions
        {
            Chunking = new ChunkingOptions { MinSize = 256, AverageSize = 512, MaxSize = 1024 },
            CompressionLevel = 3,
            StrategyOverrides = [("*.cfg", UpdateStrategy.CreateOnly), ("old.bin", UpdateStrategy.Delete)],
        };
        var r = await Build(o);
        Assert.Equal(UpdateStrategy.Delete, r.Manifest.Files[1].Strategy);
        Assert.Equal(UpdateStrategy.CreateOnly, r.Manifest.Files[0].Strategy);
        Assert.True(r.Manifest.Files[0].IsStrategyOverride);
        Assert.Equal(0, ReadTable(r).GetFileChunks(1).Length);
        ReleaseValidator.Validate(r.Manifest, ReadTable(r));
    }

    private sealed class SeekingPlugin : IFormatPlugin
    {
        public string FormatId => "test-seek";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => relativePath.EndsWith(".uop", StringComparison.Ordinal);

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
        {
            Assert.True(file.CanSeek);
            Assert.Equal(0, file.Position);
            file.Seek(-4, SeekOrigin.End);
            var trailer = new byte[4];
            file.ReadExactly(trailer);
            Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], trailer);
            file.Position = 0;
            var data = new byte[file.Length];
            file.ReadExactly(data);
            for (var off = 0; off < data.Length; off += 500)
            {
                var len = Math.Min(500, data.Length - off);
                yield return new ChunkBoundary(off, len, System.Security.Cryptography.SHA256.HashData(data.AsSpan(off, len)));
            }
        }
    }

    [Fact]
    public async Task Build_SeekablePlugin_GetsSeekableStream_AndCorrectFileHash()
    {
        var data = TestTrees.Random(1996, 20).Concat(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }).ToArray();
        _tree.Add("c.uop", data);
        var r = await Build(Opts(), formats: Formats(new SeekingPlugin()));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant(), r.Manifest.Files[0].Sha256);
        Assert.Equal("test-seek", r.Manifest.Files[0].Format);
        ReleaseValidator.Validate(r.Manifest, ReadTable(r));
    }

    [Fact]
    public void CheckCaseCollisions_ThrowsNamingBoth()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ReleaseBuilder.CheckCaseCollisions(["Data/Art.uop", "data/art.uop"]));
        Assert.Contains("Data/Art.uop", ex.Message);
        Assert.Contains("data/art.uop", ex.Message);
        Assert.Throws<InvalidOperationException>(() => ReleaseBuilder.CheckCaseCollisions(["caf\u00E9.dat", "cafe\u0301.dat"]));
        ReleaseBuilder.CheckCaseCollisions(["a.bin", "b.bin"]);
    }

    [Fact]
    public async Task Build_Progress_ExcludesDeleteTombstones()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 21));
        _tree.Add("old.bin", TestTrees.Random(2000, 22));
        var reports = new List<ReleaseBuildProgress>();
        var o = new ReleaseBuildOptions
        {
            Chunking = new ChunkingOptions { MinSize = 256, AverageSize = 512, MaxSize = 1024 },
            CompressionLevel = 3,
            StrategyOverrides = [("old.bin", UpdateStrategy.Delete)],
        };
        await new ReleaseBuilder(new FastCDCChunker()).BuildAsync(_tree.Source, _tree.Output(), "1.0.0", o,
            new SyncProgress<ReleaseBuildProgress>(reports.Add), CancellationToken.None);
        var chunking = reports.Where(p => p.Phase == ReleaseBuildPhase.Chunking).ToList();
        Assert.All(chunking, p => Assert.Equal(3000, p.BytesTotal));
        Assert.Equal(3000, chunking.Max(p => p.BytesDone));
        var last = reports[^1];
        Assert.Equal(ReleaseBuildPhase.Complete, last.Phase);
        Assert.Equal(last.BytesTotal, last.BytesDone);
    }

    private sealed class SyncProgress<T>(Action<T> a) : IProgress<T>
    {
        public void Report(T value) { lock (this) a(value); }
    }
}
