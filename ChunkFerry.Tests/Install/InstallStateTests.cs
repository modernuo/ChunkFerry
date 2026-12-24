using ChunkFerry.SDK.Install;

namespace ChunkFerry.Tests.Install;

public class InstallStateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-state-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static InstallState Sample() => new()
    {
        Version = "1.2.3",
        ManifestSha256 = new string('a', 64),
        UpdatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        ChannelId = "prod",
        ChannelSequence = 12,
        ManagedFiles = ["Data/a.mul", "b.uop"],
        OriginalHashes = new Dictionary<string, string> { ["b.uop"] = new string('b', 64) },
    };

    [Fact]
    public async Task State_RoundTrips()
    {
        var s = Sample();
        await s.SaveAsync(_root, Ct);
        var (loaded, warning) = await InstallState.LoadAsync(_root, Ct);
        Assert.Null(warning);
        Assert.Equal(s.Version, loaded.Version);
        Assert.Equal(s.ManifestSha256, loaded.ManifestSha256);
        Assert.Equal(s.UpdatedUtc, loaded.UpdatedUtc);
        Assert.Equal(("prod", (long?)12), (loaded.ChannelId, loaded.ChannelSequence));
        Assert.Equal(s.ManagedFiles, loaded.ManagedFiles);
        Assert.Equal(s.OriginalHashes["b.uop"], loaded.OriginalHashes["B.UOP"]);
    }

    [Theory]
    [InlineData("{ \"Format\": 2, \"Version\": \"1.0.0\", \"ManifestSha256\": \"abc\", \"UpdatedUtc\": \"2026-01-02T03:04:05Z\", \"ManagedFiles\": [\"Data/a.mul\", \"b.uop\"] }")]
    [InlineData("{\"Format\":2,\"Version\":\"1.0.0\",\"ManagedFiles\":[\"b.uop\"],\"OriginalHashes\":{}}")]
    public async Task State_WithoutOriginalHashes_LoadsWithEmptyBases(string content)
    {
        Directory.CreateDirectory(InstallLayout.StateDir(_root));
        await File.WriteAllTextAsync(InstallLayout.StatePath(_root), content, Ct);

        var (state, warning) = await InstallState.LoadAsync(_root, Ct);

        Assert.Null(warning);
        Assert.Equal("1.0.0", state.Version);
        Assert.Contains("b.uop", state.ManagedFiles);
        Assert.Empty(state.OriginalHashes);
        Assert.False(state.OriginalHashes.ContainsKey("b.uop"));
    }

    [Fact]
    public async Task State_Missing_ReturnsEmpty()
    {
        var (state, warning) = await InstallState.LoadAsync(_root, Ct);
        Assert.Null(warning);
        Assert.Null(state.Version);
        Assert.Empty(state.ManagedFiles);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"Format\":99,\"Version\":\"x\"}")]
    [InlineData("{\"Format\":1,\"Version\":\"x\"}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"ChannelId\":\"prod\"}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"ChannelSequence\":3}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"ChannelId\":\"prod\",\"ChannelSequence\":0}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"ManagedFiles\":[\"../evil\"]}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"OriginalHashes\":{\"/abs\":\"h\"}}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"ManagedFiles\":null}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"OriginalHashes\":null}")]
    [InlineData("{\"Format\":2,\"Version\":\"x\",\"OriginalHashes\":{\"A\":\"h\",\"a\":\"h\"}}")]
    public async Task State_Corrupt_ReturnsEmptyWithWarning(string content)
    {
        Directory.CreateDirectory(InstallLayout.StateDir(_root));
        await File.WriteAllTextAsync(InstallLayout.StatePath(_root), content, Ct);
        var (state, warning) = await InstallState.LoadAsync(_root, Ct);
        Assert.NotNull(warning);
        Assert.Null(state.Version);
        Assert.Empty(state.ManagedFiles);
    }

    [Fact]
    public async Task State_NullHashValue_DiscardsWholeStateWithWarning()
    {
        Directory.CreateDirectory(InstallLayout.StateDir(_root));
        await File.WriteAllTextAsync(InstallLayout.StatePath(_root),
            "{\"Format\":2,\"Version\":\"x\",\"ManagedFiles\":[\"a.bin\",\"b.ini\"],\"OriginalHashes\":{\"b.ini\":null}}", Ct);

        var (state, warning) = await InstallState.LoadAsync(_root, Ct);

        Assert.NotNull(warning);
        Assert.Null(state.Version);
        Assert.Empty(state.ManagedFiles);
        Assert.Empty(state.OriginalHashes);
    }

    [Fact]
    public async Task State_Oversized_IgnoredWithoutReading()
    {
        Directory.CreateDirectory(InstallLayout.StateDir(_root));
        await using (var fs = new FileStream(InstallLayout.StatePath(_root), FileMode.Create))
        {
            fs.WriteByte((byte)'{');
            fs.SetLength(InstallState.MaxStateBytes + 1);
        }

        var (state, warning) = await InstallState.LoadAsync(_root, Ct);

        Assert.Contains("oversized", warning);
        Assert.Null(state.Version);
    }

    [Fact]
    public async Task State_Save_IsAtomic()
    {
        Directory.CreateDirectory(InstallLayout.StateDir(_root));
        var tmp = InstallLayout.StatePath(_root) + ".tmp";
        await File.WriteAllTextAsync(tmp, "{ half written", Ct);

        var (before, w1) = await InstallState.LoadAsync(_root, Ct);
        Assert.Null(w1);
        Assert.Null(before.Version);

        await Sample().SaveAsync(_root, Ct);
        Assert.False(File.Exists(tmp));
        var (after, w2) = await InstallState.LoadAsync(_root, Ct);
        Assert.Null(w2);
        Assert.Equal("1.2.3", after.Version);

        await (Sample() with { Version = "2" }).SaveAsync(_root, Ct);
        Assert.Equal("2", (await InstallState.LoadAsync(_root, Ct)).State.Version);
    }
}
