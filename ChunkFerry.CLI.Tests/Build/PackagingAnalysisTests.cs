using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Tests.Commands;

namespace ChunkFerry.CLI.Tests.Build;

/// <summary><c>analyze</c> and the packaging warnings of <c>build</c>.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class PackagingAnalysisTests : IDisposable
{
    private const int MiB = 1 << 20;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_analyze_" + Guid.NewGuid().ToString("N"));

    public PackagingAnalysisTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string New => Path.Combine(_root, "new");
    private string Old => Path.Combine(_root, "old");

    /// <summary>Data that compresses to about half.</summary>
    private static byte[] Asset(int size, int seed)
    {
        var data = ReleaseTestHelper.Random(size, seed);
        for (var i = 0; i < size; i++) data[i] &= 0x0F;
        return data;
    }

    private static byte[] Gzip(byte[] data)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest)) gzip.Write(data);
        return output.ToArray();
    }

    private static byte[] Zstd(byte[] data) => ChunkFerry.Common.Release.ReleaseMetadata.Compress(data);

    private string? Detect(byte[] data)
    {
        var path = Path.Combine(_root, "probe.bin");
        File.WriteAllBytes(path, data);
        return CompressedStreamDetector.Detect(path);
    }

    /// <summary>A Unity bundle whose block table is stored as <paramref name="tableMethod"/> and whose data blocks use <paramref name="dataMethod"/>.</summary>
    private static byte[] Unity(int tableMethod, int dataMethod, bool tableAtEnd = false, uint version = 7)
    {
        var table = new byte[20 + 2 * 10 + 4];
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), 2);
        for (var i = 0; i < 2; i++) BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(20 + i * 10 + 8), (ushort)(0x40 | dataMethod));
        // An LZ4 block of literals only: 15 in the token, the rest in one length byte.
        byte[] stored = tableMethod == 0 ? table : [0xF0, (byte)(table.Length - 15), .. table];

        var head = new MemoryStream();
        head.Write("UnityFS\0"u8);
        Span<byte> number = stackalloc byte[8];
        void U32(uint v, Span<byte> n) { BinaryPrimitives.WriteUInt32BigEndian(n, v); head.Write(n[..4]); }
        U32(version, number);
        head.Write(Encoding.ASCII.GetBytes("5.x.x\0" + "2022.3.1f1\0"));
        BinaryPrimitives.WriteInt64BigEndian(number, 0);
        head.Write(number);
        U32((uint)stored.Length, number);
        U32((uint)table.Length, number);
        U32((uint)(0x40 | tableMethod | (tableAtEnd ? 0x80 : 0)), number);
        while (version >= 7 && head.Length % 16 != 0) head.WriteByte(0);
        var data = ReleaseTestHelper.Random(1000, 1);
        return tableAtEnd ? [.. head.ToArray(), .. data, .. stored] : [.. head.ToArray(), .. stored, .. data];
    }

    [Fact]
    public void Detect_KnownStreams()
    {
        var data = Asset(300_000, 1);
        Assert.Equal("gzip", Detect(Gzip(data)));
        Assert.Equal("zstd", Detect(Zstd(data)));
        Assert.Equal("zstd", Detect(Zstd(new byte[300_000]))); // RLE blocks
        Assert.Equal("zstd", Detect(Zstd(ReleaseTestHelper.Random(300_000, 2)))); // raw blocks
        Assert.Equal("xz", Detect([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0, 0, 0]));
        Assert.Equal("7z", Detect([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0]));
    }

    [Fact]
    public void Detect_IgnoresFilesOfManyFrames_AndPlainOrDamagedData()
    {
        var data = Asset(100_000, 1);
        Assert.Null(Detect([.. Zstd(data), .. Zstd(data)]));
        Assert.Null(Detect(Zstd(data)[..^1]));
        Assert.Null(Detect([]));
        Assert.Null(Detect(ReleaseTestHelper.Random(5000, 3)));
    }

    [Theory]
    [InlineData(0, false, 7u)]
    [InlineData(3, false, 7u)]
    [InlineData(2, true, 7u)]
    [InlineData(3, false, 6u)]
    public void Detect_UnityBundle_OnlyWhenTheDataIsLzma(int tableMethod, bool atEnd, uint version)
    {
        Assert.Equal("Unity LZMA", Detect(Unity(tableMethod, 1, atEnd, version)));
        Assert.Null(Detect(Unity(tableMethod, 3, atEnd, version)));
        Assert.Null(Detect(Unity(tableMethod, 0, atEnd, version)));
    }

    [Fact]
    public void Detect_DamagedFiles_NeverThrow()
    {
        var random = new Random(7);
        foreach (var good in new[] { Unity(3, 1), Unity(0, 1), Zstd(Asset(2000, 1)) })
        {
            for (var length = 0; length < Math.Min(good.Length, 200); length++) Detect(good[..length]);
            for (var i = 0; i < 1000; i++)
            {
                var bad = (byte[])good.Clone();
                for (var k = 0; k < 3; k++) bad[random.Next(Math.Min(bad.Length, 160))] = (byte)random.Next(256);
                Detect(bad);
            }
        }
    }

    [Fact]
    public void Lz4_DecodesMatches_AndRefusesBadInput()
    {
        // "ab", then a match of 8 at distance 2, then the literal "c".
        byte[] block = [0x24, (byte)'a', (byte)'b', 2, 0, 0x10, (byte)'c'];
        var output = new byte[11];
        Assert.True(CompressedStreamDetector.TryDecodeLz4(block, output));
        Assert.Equal("abababababc", Encoding.ASCII.GetString(output));

        Assert.False(CompressedStreamDetector.TryDecodeLz4(block, new byte[10]));
        Assert.False(CompressedStreamDetector.TryDecodeLz4(block, new byte[12]));
        Assert.False(CompressedStreamDetector.TryDecodeLz4([0x24, 1, 2, 3, 0, 0x10, 1], output)); // distance before the start
        Assert.False(CompressedStreamDetector.TryDecodeLz4([.. Enumerable.Repeat((byte)255, 1000)], output));
    }

    private Task<ServiceResult<AnalyzeResult>> AnalyzeAsync(bool withOld = true, int top = 20) =>
        new AnalyzeService().AnalyzeAsync(new AnalyzeRequest(New, withOld ? Old : null, top), null, Ct);

    [Fact]
    public async Task Analyze_FlagsTheSolidFile_NotTheSameAssetsCompressedOneByOne()
    {
        // 40 assets of 128 KiB; the second one changes.
        var before = Enumerable.Range(0, 40).Select(i => Asset(128 * 1024, i)).ToList();
        var after = before.ToList();
        after[1] = Asset(128 * 1024, 99);
        static byte[] OneByOne(List<byte[]> assets) => [.. assets.SelectMany(Zstd)];
        static byte[] Solid(List<byte[]> assets) => Gzip([.. assets.SelectMany(a => a)]);
        ReleaseTestHelper.WriteTree(Old, ("assets.pak", OneByOne(before)), ("solid.gz", Solid(before)), ("same.bin", Asset(MiB, 5)));
        ReleaseTestHelper.WriteTree(New, ("assets.pak", OneByOne(after)), ("solid.gz", Solid(after)), ("same.bin", Asset(MiB, 5)));

        var result = await AnalyzeAsync();

        Assert.True(result.Ok, result.Error?.Message);
        var solid = result.Data!.TopFiles.Single(f => f.Path == "solid.gz");
        var pak = result.Data.TopFiles.Single(f => f.Path == "assets.pak");
        Assert.Equal("compressed as one stream (gzip)", solid.Cause);
        Assert.Null(pak.Cause);
        Assert.True(pak.NewShare < 0.2, $"{pak.NewShare}");
        Assert.DoesNotContain(result.Data.TopFiles, f => f.Path == "same.bin");
        Assert.Equal((3, 2, 0), (result.Data.Files, result.Data.ChangedFiles, result.Data.AddedFiles));
        Assert.Equal(result.Data.TopFiles.Sum(f => f.Download), result.Data.EstimatedDownload);
        Assert.Equal(["build.compressedAsOne"], result.Warnings.Select(w => w.Code));
    }

    [Fact]
    public async Task Analyze_MostlyChanged_NeedsAnEarlierFileAtThatPath_AndSkipsMediaAndCompressibleData()
    {
        byte[] Noise(int seed) => ReleaseTestHelper.Random(9 * MiB, seed);
        ReleaseTestHelper.WriteTree(Old, ("a.pak", Noise(1)), ("b.ogg", Noise(2)), ("c.txt", Asset(9 * MiB, 3)));
        ReleaseTestHelper.WriteTree(New, ("a.pak", Noise(4)), ("b.ogg", Noise(5)), ("c.txt", Asset(9 * MiB, 6)), ("new.pak", Noise(7)));

        var result = await AnalyzeAsync();

        Assert.Equal(("build.mostlyChanged", "a.pak"), (Assert.Single(result.Warnings).Code, result.Warnings[0].Path));
        Assert.True(result.Data!.TopFiles.Single(f => f.Path == "new.pak").Added);
    }

    [Fact]
    public async Task Analyze_MovedFile_CostsNothing_AndNothingIsWritten()
    {
        ReleaseTestHelper.WriteTree(Old, ("a.bin", Asset(2 * MiB, 1)));
        ReleaseTestHelper.WriteTree(New, ("moved/b.bin", Asset(2 * MiB, 1)), ("debug.pdb", Asset(1000, 2)));

        var result = await AnalyzeAsync();

        Assert.Equal((1, 0L, 1), (result.Data!.Files, result.Data.EstimatedDownload, result.Data.AddedFiles));
        Assert.Empty(result.Data.TopFiles);
        Assert.Equal(3, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task Analyze_UsesBoundaryFiles_AndReportsBadOnes()
    {
        var a = Asset(40_000, 1);
        var b = Asset(40_000, 2);
        ReleaseTestHelper.WriteTree(Old, ("art.bin", [.. a, .. b]), ("art.bin.boundaries", "0\n40000\n"u8.ToArray()));
        ReleaseTestHelper.WriteTree(New, ("art.bin", [.. b, .. a]), ("art.bin.boundaries", "0\n40000\n"u8.ToArray()));
        var swapped = await AnalyzeAsync();
        Assert.Equal((1, 0L, 1), (swapped.Data!.Files, swapped.Data.EstimatedDownload, swapped.Data.ChangedFiles));

        File.WriteAllText(Path.Combine(New, "art.bin.boundaries"), "0\n90000\n");
        var bad = await AnalyzeAsync();
        Assert.Equal((ExitCodes.Failure, "analyze.failed"), (bad.ExitCode, bad.Error?.Code));
    }

    [Fact]
    public async Task Analyze_OneFolder_ListsOnlyCertainFiles_UpToTop()
    {
        byte[] Packed(int seed) => Gzip(ReleaseTestHelper.Random(MiB + seed * 1000, seed));
        ReleaseTestHelper.WriteTree(New, ("1.gz", Packed(1)), ("2.gz", Packed(2)), ("3.gz", Packed(3)),
            ("small.gz", Gzip(Asset(1000, 1))), ("noise.pak", ReleaseTestHelper.Random(9 * MiB, 9)));

        var result = await AnalyzeAsync(withOld: false, top: 2);

        Assert.Null(result.Data!.EstimatedDownload);
        Assert.Equal(["3.gz", "2.gz"], result.Data.TopFiles.Select(f => f.Path));
        Assert.Equal(2, result.Warnings.Count);
        Assert.Contains("1 more files", result.Warnings[1].Message);
    }

    [Fact]
    public async Task Analyze_BadArguments()
    {
        Directory.CreateDirectory(New);
        Assert.Equal("analyze.folderNotFound", (await AnalyzeAsync()).Error?.Code);
        Assert.Equal((ExitCodes.Usage, "analyze.topInvalid"), await AnalyzeAsync(false, 0) is var r ? (r.ExitCode, r.Error?.Code) : default);
        Assert.True((await AnalyzeAsync(false)).Ok); // an empty folder
    }

    [Fact]
    public async Task Command_MapsArguments_AndPrintsBothForms()
    {
        var cli = new CliHarness();
        Assert.Equal(ExitCodes.Success, await cli.RunAsync("analyze", "n", "o", "--top", "3"));
        Assert.Equal(new AnalyzeRequest("n", "o", 3), cli.Services.Single<AnalyzeRequest>());
        Assert.Contains("a.bin", cli.Stdout.ToString());

        var json = new CliHarness();
        Assert.Equal(ExitCodes.Success, await json.RunAsync("analyze", "n", "--json"));
        Assert.Equal(new AnalyzeRequest("n", null), json.Services.Single<AnalyzeRequest>());
        Assert.Contains("\"estimatedDownload\":5", json.Stdout.ToString());
    }

    [Fact]
    public async Task Build_WarnsAtMostFiveTimes_AndTheSettingTurnsItOff()
    {
        var workspace = Path.Combine(_root, "ws");
        await ReleaseTestHelper.InitWorkspaceAsync(workspace, "prod");
        var service = new ReleaseService(new NoCredentials());
        async Task<List<ServiceWarning>> BuildAsync(string version)
        {
            var build = await service.BuildAsync(new BuildRequest(workspace, New, version, "prod", CompressionLevel: 1), null, Ct);
            Assert.True(build.Ok, build.Error?.Message);
            return [.. build.Warnings.Where(w => w.Code != "signing.unsigned")];
        }

        ReleaseTestHelper.WriteTree(New, ("data.pak", ReleaseTestHelper.Random(9 * MiB, 1)));
        Assert.Empty(await BuildAsync("1.0.0")); // nothing to compare with, and nothing certain
        ReleaseTestHelper.WriteTree(New, ("data.pak", ReleaseTestHelper.Random(9 * MiB, 2)));
        var changed = Assert.Single(await BuildAsync("1.0.1"));
        Assert.Equal(("build.mostlyChanged", "data.pak"), (changed.Code, changed.Path));

        ReleaseTestHelper.WriteTree(New, [.. Enumerable.Range(1, 7).Select(i => ($"{i}.gz", Gzip(ReleaseTestHelper.Random(MiB + i, i))))]);
        var many = await BuildAsync("1.0.2");
        Assert.Equal(PackagingAdvice.MaxBuildWarnings, many.Count);
        Assert.Contains("2 more files", many[^1].Message);

        var config = Path.Combine(workspace, "chunkferry.workspace.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))!;
        json["defaults"] ??= new System.Text.Json.Nodes.JsonObject();
        json["defaults"]!["packagingWarnings"] = false;
        File.WriteAllText(config, json.ToJsonString());
        Assert.Empty(await BuildAsync("1.0.3"));
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("unused");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
