using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

public class ReleaseValidatorTests
{
    private static readonly string Zero = new('0', 64);

    private static ReleaseManifest Manifest(
        IEnumerable<ReleaseFile>? files = null, int schema = ReleaseManifest.CurrentSchemaVersion, string algorithm = "fastcdc-v1",
        int maxSize = 256 * 1024, string version = "1.0.0", long bundleSize = 10_000, ManagedSet? managed = null) => new()
    {
        SchemaVersion = schema,
        Version = version,
        BuildDate = DateTime.UnixEpoch,
        Chunking = new ChunkingParameters(algorithm, 16 * 1024, 64 * 1024, maxSize, 2),
        ChunkTable = new ChunkTableRef("chunks.bin.zst", 100, Zero, 1, 200),
        Bundles = [new BundleRef(ReleaseLayout.BundlePath(0), bundleSize)],
        Files = (files ?? [File("a.bin", 100)]).ToList(),
        Managed = managed ?? ManagedSet.Exact,
    };

    private static ReleaseFile File(string path, long size, UpdateStrategy s = UpdateStrategy.Delta, string? format = null) =>
        new() { Path = path, Size = size, Sha256 = Zero, Strategy = s, Format = format };

    private static ChunkRecord Chunk(int length = 100, int bundle = 0, long offset = 0, int compressed = 50, byte transform = 0, byte id = 0)
    {
        var hash = new byte[32];
        hash[0] = id;
        return new(new Hash256(hash), bundle, offset, compressed, length, transform);
    }

    private static ChunkTable Table(ChunkRecord[] chunks, params int[][] files)
    {
        using var ms = new MemoryStream();
        ChunkTableFormat.Write(ms, chunks, files);
        return ChunkTableFormat.Read(ms.ToArray(), chunks.Length, files.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Rejects_OtherSchemaVersions(int v) =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(schema: v)));

    [Fact]
    public void Rejects_UnknownAlgorithm() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(algorithm: "buzhash")));

    [Fact]
    public void Rejects_MaxSizeOver4MiB() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(maxSize: 4 * 1024 * 1024 + 1)));

    [Fact]
    public void Rejects_CaseInsensitiveDuplicatePaths() =>
        Assert.Throws<InvalidReleaseException>(() =>
            ReleaseValidator.Validate(Manifest([File("Data/Art.uop", 1), File("data/art.uop", 1)])));

    [Theory]
    [InlineData(".chunkferry/x")]
    [InlineData(".ChunkFerry/x")]
    public void Rejects_ChunkFerryStatePath(string path)
    {
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest([File(path, 1)])));
        Assert.Throws<UnsafeManifestPathException>(() => ManifestPath.ValidateAll(Manifest([File(path, 1)])));
    }

    [Theory]
    [InlineData("1/2")]
    [InlineData("..")]
    [InlineData("a/../b")]
    public void Rejects_VersionWithSlashOrDotDot(string v) =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(version: v)));

    [Fact]
    public void Rejects_BundleOffsetBeyondBundleSize() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(bundleSize: 100), Table([Chunk(offset: 51)], [0])));

    [Fact]
    public void Rejects_FileChunkLengthsNotSummingToSize() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a", 99)]), Table([Chunk(100)], [0])));

    [Fact]
    public void Rejects_TransformNonZero() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(), Table([Chunk(transform: 1)], [0])));

    [Fact]
    public void Rejects_DuplicateChunkHashes()
    {
        var ex = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a", 200)]), Table([Chunk(id: 7), Chunk(offset: 50, id: 7)], [0, 1])));
        Assert.Contains("duplicates", ex.Message);
        ReleaseValidator.Validate(Manifest([File("a", 200)]), Table([Chunk(id: 7), Chunk(offset: 50, id: 8)], [0, 1]));
    }

    [Fact]
    public void Accepts_FormatFileWith1MiBChunk()
    {
        const int mib = 1 << 20;
        ReleaseValidator.Validate(
            Manifest([File("art.uop", mib, format: "uop-v1")], bundleSize: 1_000_000), Table([Chunk(mib)], [0]));
    }

    [Fact]
    public void Rejects_PlainFileReferencingFormatSizedChunk()
    {
        // The same 1 MiB chunk is fine for the format file but over chunking.maxSize for the plain one.
        const int mib = 1 << 20;
        var ex = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("art.uop", mib, format: "uop-v1"), File("plain.bin", mib)], bundleSize: 1_000_000),
            Table([Chunk(mib)], [0], [0])));
        Assert.Contains("plain.bin", ex.Message);
    }

    [Fact]
    public void Rejects_FormatChunkAbove4MiB() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("art.uop", ReleaseValidator.MaxChunkSize + 1, format: "uop-v1")], bundleSize: 1_000_000),
            Table([Chunk(ReleaseValidator.MaxChunkSize + 1)], [0])));

    [Theory]
    [InlineData("a", "a/b")]
    [InlineData("a/b", "A")]
    [InlineData("Data/x", "data/x/y.bin")]
    public void Rejects_FileAlsoUsedAsDirectory(string first, string second)
    {
        var m = Manifest([File(first, 0), File(second, 0)]);
        Assert.Throws<UnsafeManifestPathException>(() => ManifestPath.ValidateAll(m));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(m));
    }

    [Theory]
    [InlineData("caf\u00E9.dat", "cafe\u0301.dat")]
    [InlineData("CAF\u00C9.dat", "cafe\u0301.dat")]
    [InlineData("\uD55C.dat", "\u1112\u1161\u11AB.dat")] // Hangul
    [InlineData("q\u0323\u0307", "q\u0307\u0323")] // the same marks in another order
    [InlineData("caf\u00E9", "cafe\u0301/x")] // a file and a directory
    public void Rejects_PathsThatDifferOnlyInUnicodeNormalization(string first, string second)
    {
        var m = Manifest([File(first, 0), File(second, 0)]);
        Assert.Throws<UnsafeManifestPathException>(() => ManifestPath.ValidateAll(m));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(m));
    }

    [Fact]
    public void Accepts_DecomposedNames() => ManifestPath.ValidateAll(Manifest(
        [File("cafe\u0301.dat", 0), File("cafe.dat", 0), File("e\u0301/a", 0), File("e\u0301/b", 0), File("\u1112\u1161", 0)]));

    [Fact]
    public void Accepts_SiblingsSharingAPrefix() =>
        ManifestPath.ValidateAll(Manifest([File("a", 0), File("ab/c", 0), File("a.bin", 0), File("a.d/x", 0)]));

    [Fact]
    public void Rejects_CompressedLengthAboveBound() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(bundleSize: 1_000_000), Table([Chunk(compressed: 100_000)], [0])));

    [Fact]
    public void Rejects_ChunkLengthAboveMaxSize() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a", 256 * 1024 + 1)]), Table([Chunk(256 * 1024 + 1)], [0])));

    [Fact]
    public void Accepts_ValidRelease() =>
        ReleaseValidator.Validate(Manifest(), Table([Chunk()], [0]));

    [Fact]
    public void Accepts_EmptyFileWithNoChunks() =>
        ReleaseValidator.Validate(Manifest([File("empty", 0)]), Table([], Array.Empty<int>()));

    [Fact]
    public void Accepts_DeleteStrategyWithZeroSizeAndNoChunks() =>
        ReleaseValidator.Validate(Manifest([File("old", 0, UpdateStrategy.Delete)]), Table([], Array.Empty<int>()));

    [Fact]
    public void Rejects_OffsetOverflow() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(), Table([Chunk(offset: long.MaxValue, compressed: 1)], [0])));

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"version\":\"1\",\"buildDate\":\"2026-01-01T00:00:00Z\",\"files\":null}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"1\",\"buildDate\":\"2026-01-01T00:00:00Z\",\"chunkTable\":null,\"files\":[],\"bundles\":[],\"chunking\":{\"algorithm\":\"fastcdc-v1\",\"minSize\":16384,\"averageSize\":65536,\"maxSize\":262144,\"normalization\":2}}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"1\",\"buildDate\":\"2026-01-01T00:00:00Z\",\"chunking\":null,\"chunkTable\":null,\"bundles\":null,\"files\":[null]}")]
    public void Rejects_HostileNullsInJson(string json)
    {
        ReleaseManifest? m = null;
        try { m = System.Text.Json.JsonSerializer.Deserialize(json, ReleaseManifestJsonContext.Default.ReleaseManifest); }
        catch (System.Text.Json.JsonException) { return; } // rejected at parse: also acceptable
        Assert.NotNull(m);
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(m));
    }

    [Fact]
    public void Json_RoundTrip_UsesCamelCase_AndOtherSchemaIsRejected()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Manifest(), ReleaseManifestJsonContext.Default.ReleaseManifest);
        Assert.Contains("\"schemaVersion\":1", json);
        Assert.Contains("\"chunkTable\"", json);
        Assert.Contains("\"buildDate\"", json);
        Assert.DoesNotContain("\"metadata\"", json);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        ReleaseValidator.Validate(back);
        Assert.Equal("a.bin", back.Files[0].Path);

        var other = System.Text.Json.JsonSerializer.Deserialize(
            json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(other));
    }

    [Fact]
    public void Rejects_ChunkTablePathMismatch() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest() with { ChunkTable = new ChunkTableRef("other.bin", 100, Zero, 1, 200) }));

    [Theory]
    [InlineData(0L)]
    [InlineData(512L * 1024 * 1024 + 1)]
    public void Rejects_ChunkTableSizeOutOfRange(long size) =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest() with { ChunkTable = new ChunkTableRef("chunks.bin.zst", size, Zero, 1, 200) }));

    [Theory]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("abc")]
    public void Rejects_BadSha256(string sha)
    {
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([new ReleaseFile { Path = "a", Size = 0, Sha256 = sha }])));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([new ReleaseFile { Path = "a", Size = 0, Sha256 = Zero, BaseHash = sha }])));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest() with { ChunkTable = new ChunkTableRef("chunks.bin.zst", 100, sha, 1, 200) }));
    }

    [Fact]
    public void Rejects_UndefinedStrategy() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a", 0, (UpdateStrategy)999)])));

    private static ManagedSet RulesSet(params ManagedRule[] rules) => new() { Mode = ManagedMode.Rules, Rules = rules };
    private static ManagedRule Include(string p, UpdateStrategy? s = null) => new(ManagedRuleKind.Include, p, s);
    private static ManagedRule Exclude(string p, UpdateStrategy? s = null) => new(ManagedRuleKind.Exclude, p, s);

    [Fact]
    public void Rejects_ListedFileOutsideRules()
    {
        var e = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a.bin", 1), File("UO.CFG", 1)], managed: RulesSet(Include("**"), Exclude("*.cfg")))));
        Assert.Contains("UO.CFG", e.Message);
    }

    [Fact]
    public void Rejects_DeleteEntryOutsideRules()
    {
        var e = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([File("a.bin", 1), File("Desktop/macros.txt", 0, UpdateStrategy.Delete)],
                managed: RulesSet(Include("**"), Exclude("Desktop/**")))));
        Assert.Contains("Desktop/macros.txt", e.Message);
    }

    [Theory]
    [InlineData("a//b", "empty segment")]
    [InlineData("C:/x", "unsupported character")]
    [InlineData("!x", "negation")]
    [InlineData("a/../b", "'..' segment")]
    [InlineData("a**", "combines '**'")]
    public void Rejects_InvalidPattern(string pattern, string reason)
    {
        var e = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**"), Exclude(pattern)))));
        Assert.Contains(reason, e.Message);
        Assert.Contains("rule 1", e.Message);
    }

    [Fact]
    public void Rejects_OverCapPatterns()
    {
        var tooLong = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**"), Exclude(new string('a', GlobPattern.MaxLength + 1))))));
        Assert.Contains("longer than", tooLong.Message);

        var tooDeep = string.Join('/', Enumerable.Repeat("a", GlobPattern.MaxSegments + 1));
        var deep = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**"), Exclude(tooDeep)))));
        Assert.Contains("segments", deep.Message);
    }

    [Fact]
    public void Rejects_ExactModeWithRules() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: new ManagedSet { Mode = ManagedMode.Exact, Rules = [Include("**")] })));

    [Fact]
    public void Rejects_RulesModeWithoutInclude()
    {
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest([], managed: RulesSet(Exclude("*.cfg")))));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest([], managed: RulesSet())));
    }

    [Fact]
    public void Rejects_StrategyOnExcludeRule() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**"), Exclude("*.cfg", UpdateStrategy.CreateOnly)))));

    [Fact]
    public void Rejects_DeleteStrategyOnRule() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**", UpdateStrategy.Delete)))));

    [Fact]
    public void Rejects_UndefinedModeKindOrStrategy()
    {
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: new ManagedSet { Mode = (ManagedMode)7 })));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**"), new ManagedRule((ManagedRuleKind)7, "x")))));
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(
            Manifest(managed: RulesSet(Include("**", (UpdateStrategy)99)))));
    }

    [Fact]
    public void Rejects_MoreThan256Rules()
    {
        var rules = Enumerable.Range(0, ManagedScope.MaxRules + 1).Select(_ => Include("**")).ToArray();
        var e = Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(managed: RulesSet(rules))));
        Assert.Contains("256", e.Message);

        ReleaseValidator.Validate(Manifest(managed: RulesSet(rules[..ManagedScope.MaxRules])));
    }

    [Fact]
    public void Accepts_RulesManifestWithAllFilesInScope() =>
        ReleaseValidator.Validate(Manifest(
            [File("client.exe", 1), File("Data/art.uop", 1), File("login.cfg", 1, UpdateStrategy.CreateOnly),
             File("Data/old.uop", 0, UpdateStrategy.Delete)],
            managed: RulesSet(Include("**"), Exclude("*.cfg"), Exclude("Desktop/**"),
                Include("/login.cfg", UpdateStrategy.CreateOnly))));

    [Fact]
    public void Accepts_ExactModeWithAnyListedFiles() =>
        ReleaseValidator.Validate(Manifest([File("uo.cfg", 1), File("Desktop/x", 1)], managed: ManagedSet.Exact));

    [Theory]
    [InlineData("null")]
    [InlineData("{\"mode\":\"rules\",\"rules\":null}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[null]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":\"include\",\"pattern\":null}]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":\"include\"}]}")]
    // A missing kind must not default to include (that would silently widen the scope).
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"pattern\":\"**\"}]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":\"include\",\"pattern\":\"Data/**\"},{\"knid\":\"exclude\",\"pattern\":\"**\"}]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":null,\"pattern\":\"**\"}]}")]
    [InlineData("{\"mode\":\"exact\",\"rules\":null}")]
    [InlineData("{\"mode\":\"bogus\",\"rules\":[]}")]
    [InlineData("{\"mode\":5,\"rules\":[]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":9,\"pattern\":\"**\"}]}")]
    [InlineData("{\"mode\":\"rules\",\"rules\":[{\"kind\":\"include\",\"pattern\":\"**\",\"strategy\":\"Nope\"}]}")]
    public void Rejects_HostileManagedJson(string managedJson)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(Manifest(), ReleaseManifestJsonContext.Default.ReleaseManifest))!;
        node["managed"] = System.Text.Json.Nodes.JsonNode.Parse(managedJson);
        ReleaseManifest? m;
        try { m = System.Text.Json.JsonSerializer.Deserialize(node.ToJsonString(), ReleaseManifestJsonContext.Default.ReleaseManifest); }
        catch (System.Text.Json.JsonException) { return; } // rejected at parse: also acceptable
        Assert.NotNull(m);
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(m));
    }

    [Fact]
    public void Rejects_MissingManaged()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(Manifest(), ReleaseManifestJsonContext.Default.ReleaseManifest))!.AsObject();
        node.Remove("managed");
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize(node.ToJsonString(), ReleaseManifestJsonContext.Default.ReleaseManifest));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"mode\":\"exact\"}")]
    public void Accepts_ManagedWithMissingFieldsAsExact(string managedJson)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(Manifest(), ReleaseManifestJsonContext.Default.ReleaseManifest))!.AsObject();
        node["managed"] = System.Text.Json.Nodes.JsonNode.Parse(managedJson);
        var m = System.Text.Json.JsonSerializer.Deserialize(node.ToJsonString(), ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        ReleaseValidator.Validate(m);
        Assert.Equal(ManagedMode.Exact, m.Managed.Mode);
    }
}
