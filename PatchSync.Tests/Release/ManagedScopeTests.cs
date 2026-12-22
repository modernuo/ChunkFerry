using System.Text.Json;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;

namespace PatchSync.Tests.Release;

public class ManagedScopeTests
{
    private static ManagedRule Include(string p, UpdateStrategy? s = null) => new(ManagedRuleKind.Include, p, s);
    private static ManagedRule Exclude(string p) => new(ManagedRuleKind.Exclude, p);

    private static ManagedScope Rules(params ManagedRule[] rules) =>
        ManagedScope.Create(new ManagedSet { Mode = ManagedMode.Rules, Rules = rules }, []);

    [Fact]
    public void Exact_ContainsOnlyListed_CaseInsensitive()
    {
        var scope = ManagedScope.Create(ManagedSet.Exact, ["Data/art.uop", "client.exe"]);

        Assert.Equal(ManagedMode.Exact, scope.Mode);
        Assert.True(scope.Contains("Data/art.uop"));
        Assert.True(scope.Contains("DATA/ART.UOP"));
        Assert.True(scope.Contains("Client.EXE"));
        Assert.False(scope.Contains("Data/other.uop"));
        Assert.False(scope.Contains("uo.cfg"));
        Assert.Null(scope.DecidingRule("Data/art.uop"));
    }

    [Fact]
    public void Rules_LastMatchWins()
    {
        var scope = Rules(Include("**"), Exclude("*.cfg"), Include("/login.cfg"));

        Assert.Equal(ManagedMode.Rules, scope.Mode);
        Assert.True(scope.Contains("login.cfg"));
        Assert.True(scope.Contains("LOGIN.CFG"));
        Assert.False(scope.Contains("uo.cfg"));
        Assert.False(scope.Contains("a/login.cfg"));
        Assert.True(scope.Contains("a/art.uop"));
    }

    [Fact]
    public void Rules_CaseInsensitiveExclude_ProtectsPlayerFiles()
    {
        var scope = Rules(Include("**"), Exclude("*.cfg"), Exclude("Desktop/**"));

        Assert.False(scope.Contains("uo.CFG"));
        Assert.False(scope.Contains("DESKTOP/macros.txt"));
        Assert.True(scope.Contains("Desktop")); // trailing '**' needs at least one segment
    }

    [Fact]
    public void Rules_NoMatch_IsUnmanaged()
    {
        var scope = Rules(Include("Data/**"));

        Assert.True(scope.Contains("Data/art.uop"));
        Assert.False(scope.Contains("client.exe"));
        Assert.Null(scope.DecidingRule("client.exe"));
    }

    [Fact]
    public void DecidingRule_ReturnsStrategyBearingRule()
    {
        var login = Include("/login.cfg", UpdateStrategy.CreateOnly);
        var scope = Rules(Include("**"), Exclude("*.cfg"), login);

        Assert.Same(login, scope.DecidingRule("login.cfg"));
        Assert.Equal(UpdateStrategy.CreateOnly, scope.DecidingRule("login.cfg")!.Strategy);
        Assert.Equal(ManagedRuleKind.Exclude, scope.DecidingRule("uo.cfg")!.Kind);
        Assert.Equal("**", scope.DecidingRule("x.bin")!.Pattern);
    }

    [Fact]
    public void Create_FromManifest_UsesListedPathsInExactMode()
    {
        var manifest = ManifestWith(ManagedSet.Exact, "a.bin");
        var scope = ManagedScope.Create(manifest);

        Assert.True(scope.Contains("A.BIN"));
        Assert.False(scope.Contains("b.bin"));
    }

    [Fact]
    public void Create_RejectsInvalidPattern() =>
        Assert.Throws<InvalidReleaseException>(() => Rules(Include("a//b")));

    [Fact]
    public void Json_RoundTrips_AndAbsentManagedIsExact()
    {
        var managed = new ManagedSet
        {
            Mode = ManagedMode.Rules,
            Rules = [Include("**"), Exclude("Desktop/**"), Include("/login.cfg", UpdateStrategy.CreateOnly)],
        };
        var json = JsonSerializer.Serialize(ManifestWith(managed, "a.bin"), ReleaseManifestJsonContext.Default.ReleaseManifest);

        Assert.Contains("\"mode\": \"rules\"", json);
        Assert.Contains("\"kind\": \"include\"", json);
        Assert.Contains("\"kind\": \"exclude\"", json);
        Assert.Contains("\"strategy\": \"CreateOnly\"", json);

        var back = JsonSerializer.Deserialize(json, ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        Assert.Equal(ManagedMode.Rules, back.Managed.Mode);
        Assert.Equal(managed.Rules, back.Managed.Rules);

        using var doc = JsonDocument.Parse(json);
        var withoutManaged = new Dictionary<string, JsonElement>();
        foreach (var p in doc.RootElement.EnumerateObject())
            if (p.Name != "managed") withoutManaged[p.Name] = p.Value.Clone();
        var absentJson = JsonSerializer.Serialize(withoutManaged);
        var absent = JsonSerializer.Deserialize(absentJson, ReleaseManifestJsonContext.Default.ReleaseManifest)!;
        Assert.Equal(ManagedMode.Exact, absent.Managed.Mode);
        Assert.Empty(absent.Managed.Rules);
        Assert.Equal(ManagedMode.Exact, ManagedScope.Create(absent).Mode);
    }

    private static ReleaseManifest ManifestWith(ManagedSet managed, params string[] paths) => new()
    {
        SchemaVersion = 2,
        Version = "1.0.0",
        BuildDate = DateTime.UnixEpoch,
        Chunking = new ChunkingParameters("fastcdc-v1", 16 * 1024, 64 * 1024, 256 * 1024, 2),
        ChunkTable = new ChunkTableRef("chunks.bin", 100, new string('0', 64), 1),
        Bundles = [new BundleRef(ReleaseLayout.BundlePath(0), 10_000)],
        Files = paths.Select(p => new ReleaseFile { Path = p, Size = 1, Sha256 = new string('0', 64) }).ToList(),
        Managed = managed,
    };
}
