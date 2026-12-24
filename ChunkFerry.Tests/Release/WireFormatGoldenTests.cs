using System.Text.Json;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

/// <summary>
/// Golden bytes for the release wire formats. A failure here means published releases would change
/// shape: update every reader before touching these literals.
/// </summary>
public sealed class WireFormatGoldenTests
{
    private static Hash256 Bytes(int start) => new(Enumerable.Range(start, 32).Select(i => (byte)i).ToArray());

    [Fact]
    public void ChunksBin_SmallTable_MatchesGoldenBytes()
    {
        ChunkRecord[] chunks =
        [
            new(Bytes(0x00), Bundle: 1, Offset: 0x0102030405, CompressedLength: 0x1234, Length: 0x5678, Transform: 0),
            new(Bytes(0xA0), Bundle: 2, Offset: 0x10, CompressedLength: 7, Length: 9, Transform: 0),
        ];
        int[][] files = [[0, 1], [1]];

        // Header (24): "CFCT", version u16 = 1, flags u16 = 0, chunkCount u32, fileCount u32, totalRefs u32, reserved u32.
        // Record (56): sha256 @0, bundle u32 @32, offset u64 @36, compressedLength u32 @44, length u32 @48,
        //              transform u8 @52, reserved @53..55.
        // File lists: per file, count u32 then that many chunk indices u32. All little-endian.
        const string golden =
            "43464354" + "0100" + "0000" + "02000000" + "02000000" + "03000000" + "00000000" +
            "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f" +
            "01000000" + "0504030201000000" + "34120000" + "78560000" + "00" + "000000" +
            "a0a1a2a3a4a5a6a7a8a9aaabacadaeafb0b1b2b3b4b5b6b7b8b9babbbcbdbebf" +
            "02000000" + "1000000000000000" + "07000000" + "09000000" + "00" + "000000" +
            "02000000" + "00000000" + "01000000" +
            "01000000" + "01000000";

        using var ms = new MemoryStream();
        ChunkTableFormat.Write(ms, chunks, files);
        Assert.Equal(golden, Convert.ToHexStringLower(ms.ToArray()));

        var table = ChunkTableFormat.Read(Convert.FromHexString(golden), 2, 2);
        Assert.Equal(chunks, table.Chunks);
        Assert.Equal([0, 1], table.GetFileChunks(0).ToArray());
        Assert.Equal([1], table.GetFileChunks(1).ToArray());
    }

    [Fact]
    public void ManifestJson_PinsPropertyNamesAndStringEnums()
    {
        var sha = new string('a', 64);
        var manifest = new ReleaseManifest
        {
            SchemaVersion = 1,
            Managed = ManagedSet.Exact,
            Version = "1.2.3",
            BuildDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Chunking = new ChunkingParameters("fastcdc-v1", 16384, 65536, 262144, 2),
            ChunkTable = new ChunkTableRef("chunks.bin.zst", 156, sha, 2, 212),
            Bundles = [new BundleRef("bundles/0000.cfb", 1000), new BundleRef("bundles/0002.cfb", 500, "1.2.2")],
            Files =
            [
                new ReleaseFile { Path = "a.bin", Size = 10, Sha256 = sha },
                new ReleaseFile
                {
                    Path = "Data/art.uop", Size = 20, Sha256 = sha, Strategy = UpdateStrategy.AlwaysCompressed,
                    Format = "uop-v1", BaseHash = sha, IsStrategyOverride = true, Executable = true,
                },
                new ReleaseFile { Path = "old.bin", Size = 0, Sha256 = sha, Strategy = UpdateStrategy.Delete },
            ],
            Metadata = new Dictionary<string, string> { ["k"] = "v" },
        };

        var golden = $$"""
            {
              "schemaVersion": 1,
              "version": "1.2.3",
              "buildDate": "2026-01-02T03:04:05Z",
              "chunking": {
                "algorithm": "fastcdc-v1",
                "minSize": 16384,
                "averageSize": 65536,
                "maxSize": 262144,
                "normalization": 2
              },
              "chunkTable": {
                "path": "chunks.bin.zst",
                "size": 156,
                "sha256": "{{sha}}",
                "chunkCount": 2,
                "rawSize": 212
              },
              "bundles": [
                {
                  "path": "bundles/0000.cfb",
                  "size": 1000
                },
                {
                  "path": "bundles/0002.cfb",
                  "size": 500,
                  "version": "1.2.2"
                }
              ],
              "files": [
                {
                  "path": "a.bin",
                  "size": 10,
                  "sha256": "{{sha}}",
                  "strategy": "Delta",
                  "isStrategyOverride": false
                },
                {
                  "path": "Data/art.uop",
                  "size": 20,
                  "sha256": "{{sha}}",
                  "strategy": "AlwaysCompressed",
                  "format": "uop-v1",
                  "baseHash": "{{sha}}",
                  "isStrategyOverride": true,
                  "executable": true
                },
                {
                  "path": "old.bin",
                  "size": 0,
                  "sha256": "{{sha}}",
                  "strategy": "Delete",
                  "isStrategyOverride": false
                }
              ],
              "managed": {
                "mode": "exact",
                "rules": []
              },
              "metadata": {
                "k": "v"
              }
            }
            """;

        var json = JsonSerializer.Serialize(manifest, ReleaseManifestJsonContext.Default.ReleaseManifest);
        Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(golden)!.ToJsonString(), json); // written compact

        var back = JsonSerializer.Deserialize(golden, ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        ReleaseValidator.Validate(back);
        Assert.Equal(UpdateStrategy.AlwaysCompressed, back.Files[1].Strategy);
        Assert.Equal("uop-v1", back.Files[1].Format);
        Assert.Equal(ManagedMode.Exact, back.Managed.Mode);
    }

    [Fact]
    public void ManifestJson_RulesMode_PinsManagedShape()
    {
        var sha = new string('a', 64);
        var manifest = new ReleaseManifest
        {
            SchemaVersion = 1,
            Version = "2.0.0",
            BuildDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Chunking = new ChunkingParameters("fastcdc-v1", 16384, 65536, 262144, 2),
            ChunkTable = new ChunkTableRef("chunks.bin.zst", 56, sha, 1, 84),
            Bundles = [new BundleRef("bundles/0000.cfb", 100)],
            Files =
            [
                new ReleaseFile { Path = "client.exe", Size = 10, Sha256 = sha },
                new ReleaseFile { Path = "login.cfg", Size = 5, Sha256 = sha, Strategy = UpdateStrategy.CreateOnly },
            ],
            Managed = new ManagedSet
            {
                Mode = ManagedMode.Rules,
                Rules =
                [
                    new ManagedRule(ManagedRuleKind.Include, "**"),
                    new ManagedRule(ManagedRuleKind.Exclude, "Desktop/**"),
                    new ManagedRule(ManagedRuleKind.Include, "/login.cfg", UpdateStrategy.CreateOnly),
                ],
            },
        };

        var golden = $$"""
            {
              "schemaVersion": 1,
              "version": "2.0.0",
              "buildDate": "2026-01-02T03:04:05Z",
              "chunking": {
                "algorithm": "fastcdc-v1",
                "minSize": 16384,
                "averageSize": 65536,
                "maxSize": 262144,
                "normalization": 2
              },
              "chunkTable": {
                "path": "chunks.bin.zst",
                "size": 56,
                "sha256": "{{sha}}",
                "chunkCount": 1,
                "rawSize": 84
              },
              "bundles": [
                {
                  "path": "bundles/0000.cfb",
                  "size": 100
                }
              ],
              "files": [
                {
                  "path": "client.exe",
                  "size": 10,
                  "sha256": "{{sha}}",
                  "strategy": "Delta",
                  "isStrategyOverride": false
                },
                {
                  "path": "login.cfg",
                  "size": 5,
                  "sha256": "{{sha}}",
                  "strategy": "CreateOnly",
                  "isStrategyOverride": false
                }
              ],
              "managed": {
                "mode": "rules",
                "rules": [
                  {
                    "kind": "include",
                    "pattern": "**"
                  },
                  {
                    "kind": "exclude",
                    "pattern": "Desktop/**"
                  },
                  {
                    "kind": "include",
                    "pattern": "/login.cfg",
                    "strategy": "CreateOnly"
                  }
                ]
              }
            }
            """;

        var json = JsonSerializer.Serialize(manifest, ReleaseManifestJsonContext.Default.ReleaseManifest);
        Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(golden)!.ToJsonString(), json); // written compact

        var back = JsonSerializer.Deserialize(golden, ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        ReleaseValidator.Validate(back);
        Assert.Equal(manifest.Managed.Rules, back.Managed.Rules);
        Assert.Equal(ManagedMode.Rules, back.Managed.Mode);
    }
}
