using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

/// <summary>Updating an install through an update pack, from the build to the patched files.</summary>
public sealed class UpdatePackTests : IDisposable
{
    private const string V1 = "1.0.0", V2 = "2.0.0";
    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();
    private readonly string _install;
    private long _sequence;
    private int _seen; // requests before the part a test is about

    public UpdatePackTests() => _install = Path.Combine(_fx.Tree.Root, "install");

    public void Dispose()
    {
        _key.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Dir(string version) => _fx.VersionDirectory(version);
    private string Sha(string version) => ChannelTests.ManifestSha(Dir(version));
    private string DataFile => Path.Combine(Dir(V2), ReleaseLayout.UpdateDataPath(Sha(V1)));
    private string IndexFile => Path.Combine(Dir(V2), ReleaseLayout.UpdatePackPath(Sha(V1)));

    private ChunkFerryClient Client(bool signed = true, IManifestVerifier? verifier = null) => new(_fx.Storage, new PatchClientOptions
    {
        RequireSignature = signed, TrustedKeys = signed ? [_key.PublicKey] : [], ManifestVerifier = verifier,
        Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2,
    });

    private void Sign(string path) =>
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), _key)]));

    private void Publish(string version, params UpdatePack[] packs)
    {
        Sign(Path.Combine(Dir(version), "manifest.json.zst"));
        var updates = string.Join(',', packs.Select(p => $$"""{"from":"{{p.From}}","size":{{p.IndexSize}},"sha256":"{{p.IndexSha256}}"}"""));
        var json = ChannelTests.Channel(version, Sha(version), ++_sequence).Replace("},\"available\"",
            $$""","releaseSha256":"{{UpdatePackBuilder.GetReleaseSha256(Dir(version))}}","updates":[{{updates}}]},"available" """.TrimEnd());
        var path = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(path, json);
        Sign(path);
    }

    /// <summary>v1 installed; v2 edits, shuffles, adds and drops files, and is published with a pack.</summary>
    private async Task<UpdatePack> PrepareAsync()
    {
        _fx.Tree.Add("same.bin", TestTrees.Random(60_000, 1));
        _fx.Tree.Add("edit.bin", TestTrees.Random(200_000, 2));
        _fx.Tree.Add("sprites.bin", Sprites(false));
        _fx.Tree.Add("gone.bin", TestTrees.Random(5_000, 4));
        await _fx.BuildAsync(V1);
        Publish(V1);
        await PatchAsync();

        var edit = TestTrees.Random(200_000, 2);
        for (var i = 0; i < edit.Length; i += 700) edit[i]++; // every chunk changes
        _fx.Tree.Add("edit.bin", edit);
        _fx.Tree.Add("sprites.bin", Sprites(true));
        _fx.Tree.Add("moved/copy.bin", edit);
        _fx.Tree.Add("new.bin", TestTrees.Random(3_000, 5));
        File.Delete(Path.Combine(_fx.Tree.Source, "gone.bin"));
        await _fx.BuildAsync(V2);
        var pack = await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), new UpdatePackOptions { MaxParallelism = 2, CompressionLevel = 3 }, ct: Ct);
        Publish(V2, pack!);
        return pack!;
    }

    private static byte[] Sprites(bool reversed)
    {
        var all = Enumerable.Range(0, 60).Select(i => TestTrees.Random(1500, 100 + i));
        return [.. (reversed ? all.Reverse() : all).SelectMany(s => s)];
    }

    private async Task<PatchResult> PatchAsync(bool signed = true)
    {
        using var client = Client(signed);
        return await client.PatchAsync(_install, await client.GetUpdateAsync(_install, Ct), null, Ct);
    }

    private void AssertInstalled()
    {
        foreach (var file in Directory.EnumerateFiles(_fx.Tree.Source, "*", SearchOption.AllDirectories))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(_install, Path.GetRelativePath(_fx.Tree.Source, file))));
    }

    private long Requests(string part) => _fx.Cdn.Requests.Skip(_seen).Count(r => r.Path.Contains(part));

    [Fact]
    public async Task Update_UsesThePack_AndNeverTheListsOrWholeChunks()
    {
        var pack = await PrepareAsync();
        Assert.True(pack.Patches > 100);
        _seen = _fx.Cdn.Requests.Count;

        var result = await PatchAsync();

        AssertInstalled();
        Assert.Equal(0, Requests("manifest.json.zst"));
        Assert.Equal(0, Requests("chunks.bin.zst"));
        Assert.InRange(result.BytesDownloaded, 3_000, 40_000); // whole chunks would be 290 KB
    }

    [Fact]
    public async Task AfterAnUpdate_TheChannelAloneIsEnough_AndTheNextPackApplies()
    {
        await PrepareAsync();
        await PatchAsync();
        _seen = _fx.Cdn.Requests.Count;
        Assert.True((await PatchAsync()).BytesDownloaded == 0);
        Assert.Equal(0, Requests("versions/"));

        _fx.Tree.Add("same.bin", TestTrees.Random(60_000, 9));
        await _fx.BuildAsync("3.0.0");
        Publish("3.0.0", (await UpdatePackBuilder.BuildAsync(Dir(V2), Dir("3.0.0"), ct: Ct))!);
        await PatchAsync();
        AssertInstalled();
        Assert.Equal(0, Requests("manifest.json.zst"));
    }

    [Fact]
    public async Task DamagedInstalledFile_FetchesWholeChunksForIt()
    {
        await PrepareAsync();
        var path = Path.Combine(_install, "edit.bin");
        var bytes = File.ReadAllBytes(path);
        bytes[50_000]++;
        File.WriteAllBytes(path, bytes);
        await PatchAsync();
        AssertInstalled();
    }

    public static TheoryData<string> Broken => ["index missing", "index damaged", "data missing", "data damaged", "saved release damaged", "saved release missing"];

    [Theory, MemberData(nameof(Broken))]
    public async Task AnythingWrongWithThePack_StillUpdates(string what)
    {
        await PrepareAsync();
        var saved = Path.Combine(_install, ".chunkferry", "release.bin");
        static void Damage(string path)
        {
            var b = File.ReadAllBytes(path);
            for (var i = b.Length / 3; i < b.Length; i += 97) b[i] ^= 0x55;
            File.WriteAllBytes(path, b);
        }
        switch (what)
        {
            case "index missing": File.Delete(IndexFile); break;
            case "index damaged": Damage(IndexFile); break;
            case "data missing": File.Delete(DataFile); break;
            case "data damaged": Damage(DataFile); break;
            case "saved release damaged": Damage(saved); break;
            default: File.Delete(saved); break;
        }
        await PatchAsync();
        AssertInstalled();
    }

    [Fact]
    public async Task UnusablePatches_AreFetchedOnce_ThenWholeChunksAreUsed()
    {
        await PrepareAsync();
        var size = new FileInfo(DataFile).Length;
        // The game file changes while the update downloads, after it was indexed.
        var path = Path.Combine(_install, "edit.bin");
        var changed = 0;
        _fx.Cdn.Faults = (request, _) =>
        {
            if (request.Path.EndsWith(".cfb") && request.Path.Contains("/updates/") && Interlocked.Exchange(ref changed, 1) == 0)
                File.WriteAllBytes(path, new byte[200_000]);
            return null;
        };
        _seen = _fx.Cdn.Requests.Count;
        await PatchAsync();
        AssertInstalled();
        var served = _fx.Cdn.Requests.Skip(_seen).Where(r => r.Path.Contains("/updates/") && r.Path.EndsWith(".cfb")).Sum(r => r.BytesServed);
        Assert.InRange(served, 1, size * 3 / 2);
    }

    [Fact]
    public async Task FileWithNoRunOf32BytesLeft_IsStillPatched_FromTheSamePath()
    {
        var data = TestTrees.Random(100_000, 1);
        _fx.Tree.Add("dense.bin", data);
        await _fx.BuildAsync(V1);
        var changed = data.ToArray();
        for (var i = 0; i < changed.Length; i += 24) changed[i]++;
        _fx.Tree.Add("dense.bin", changed);
        await _fx.BuildAsync(V2);

        var pack = await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), new UpdatePackOptions { MaxParallelism = 2, CompressionLevel = 19 }, ct: Ct);

        Assert.InRange(pack!.DataSize, 1, 60_000);
    }

    [Fact]
    public async Task RenamedAndChangedFile_IsPatchedFromItsOldName()
    {
        var data = TestTrees.Random(200_000, 1);
        _fx.Tree.Add("assets_1111.bundle", data);
        var v1 = await _fx.BuildAsync(V1);
        Publish(V1);
        await PatchAsync();
        File.Delete(Path.Combine(_fx.Tree.Source, "assets_1111.bundle"));
        for (var i = 0; i < data.Length; i += 700) data[i]++; // every chunk changes
        _fx.Tree.Add("assets_2222.bundle", data);
        await _fx.BuildAsync(V2, previous: v1.Manifest);
        var pack = await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), new UpdatePackOptions { MaxParallelism = 2, CompressionLevel = 3 }, ct: Ct);
        Publish(V2, pack!);

        var result = await PatchAsync();

        Assert.Equal(pack!.DataSize, result.BytesDownloaded);
        Assert.InRange(result.BytesDownloaded, 1, 60_000);
        AssertInstalled();
        Assert.False(File.Exists(Path.Combine(_install, "assets_1111.bundle")));
    }

    [Fact]
    public async Task DamagedSavedRelease_IsWrittenAgain()
    {
        await PrepareAsync();
        await PatchAsync();
        var saved = Path.Combine(_install, ".chunkferry", "release.bin");
        var good = File.ReadAllBytes(saved);
        var bad = good.ToArray();
        for (var i = 80; i < bad.Length; i += 50) bad[i] ^= 0x55;
        File.WriteAllBytes(saved, bad);
        await PatchAsync();
        Assert.Equal(good, File.ReadAllBytes(saved));
    }

    [Fact]
    public async Task TamperedSavedRelease_IsNotTrusted()
    {
        await PrepareAsync();
        await PatchAsync();
        var saved = Path.Combine(_install, ".chunkferry", "release.bin");
        // Same version, one digit of the build date changed: only the hash in channel.json tells.
        var file = File.ReadAllBytes(saved);
        var snapshot = ReleaseSnapshot.Decompress(file.AsSpan(68));
        var date = snapshot.AsSpan().IndexOf("2026-01-02"u8);
        snapshot[date + 3] = (byte)'5';
        File.WriteAllBytes(saved, [.. file[..68], .. ReleaseSnapshot.Compress(snapshot)]);

        using var client = Client();
        Assert.Equal(2026, (await client.GetUpdateAsync(_install, Ct)).Manifest.BuildDate.Year);
    }

    [Fact]
    public async Task ChannelFromAnotherClientWithTheSameTrustedKeys_UsesThePack()
    {
        await PrepareAsync();
        using var first = Client();
        var channel = await first.GetChannelAsync(Ct);
        _seen = _fx.Cdn.Requests.Count;
        using var client = Client();
        var release = await client.GetChannelUpdateAsync(channel, _install, Ct);
        Assert.Equal((V2, true), (release.Manifest.Version, release.Authenticated));
        Assert.Equal(0, Requests("manifest.json.zst"));
    }

    [Fact]
    public async Task SnapshotsTooLargeForAPack_AreFoundBeforeTheOldDataIsRead()
    {
        var chunking = ReleaseFixture.SmallChunks;
        // Two manifests just under their limit, plus chunk lists, are over the 128 MiB window.
        var metadata = new Dictionary<string, string> { ["padding"] = new('a', (int)ReleaseMetadata.MaxManifestSize - 4096) };
        for (var v = 0; v < 2; v++)
        {
            _fx.Tree.Add("a.bin", TestTrees.Random(300_000, v));
            var version = v == 0 ? V1 : V2;
            await new ReleaseBuilder(new Common.Chunking.FastCDCChunker()).BuildAsync(_fx.Tree.Source, Dir(version), version,
                new ReleaseBuildOptions { Chunking = chunking, CompressionLevel = 1, Metadata = metadata }, null, Ct);
        }
        Directory.Delete(Path.Combine(Dir(V1), ReleaseLayout.BundlesDirectory), true);

        Assert.Null(await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), ct: Ct));
        Assert.False(Directory.Exists(Path.GetDirectoryName(DataFile)));
    }

    [Fact]
    public async Task CustomVerifier_AlwaysSeesTheManifest()
    {
        await PrepareAsync();
        _seen = _fx.Cdn.Requests.Count;
        using var client = Client(verifier: new SDK.Signing.SignatureManifestVerifier([_key.PublicKey]));
        await client.GetUpdateAsync(_install, Ct);
        Assert.Equal(1, Requests("manifest.json.zst.sig"));
    }

    [Fact]
    public async Task UnsignedChannel_UsesPacksToo()
    {
        await PrepareAsync();
        _seen = _fx.Cdn.Requests.Count;
        await PatchAsync(signed: false);
        AssertInstalled();
        Assert.Equal(0, Requests("manifest.json.zst"));
    }

    [Fact]
    public async Task Build_ReusesACompletePack_AndRebuildsABrokenOne()
    {
        var pack = await PrepareAsync();
        var again = await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), ct: Ct);
        Assert.Equal(pack with { Reused = true }, again);
        Assert.Equal([again!], UpdatePackBuilder.Find(Dir(V2), [Dir(V1)]));

        File.Delete(DataFile);
        Assert.Empty(UpdatePackBuilder.Find(Dir(V2), [Dir(V1)]));
        Assert.Equal(pack, await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), new UpdatePackOptions { CompressionLevel = 3 }, ct: Ct)); // and builds are deterministic
        Assert.Null(await UpdatePackBuilder.BuildAsync(Dir(V2), Dir(V2), ct: Ct));
    }

    [Fact]
    public async Task Build_RebuildsAPackWhoseDataIsDamaged()
    {
        var pack = await PrepareAsync();
        var good = File.ReadAllBytes(DataFile);
        var bad = good.ToArray();
        bad[bad.Length / 2] ^= 0x40;
        File.WriteAllBytes(DataFile, bad);

        Assert.Equal(pack, await UpdatePackBuilder.BuildAsync(Dir(V1), Dir(V2), new UpdatePackOptions { CompressionLevel = 3 }, ct: Ct));
        Assert.Equal(good, File.ReadAllBytes(DataFile));
    }

    [Fact]
    public async Task InvalidUpdatesInTheChannel_AreRejected()
    {
        await PrepareAsync();
        var path = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"from\":\"", "\"from\":\"XX"));
        Sign(path);
        using var client = Client();
        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetChannelAsync(Ct));
    }
}
