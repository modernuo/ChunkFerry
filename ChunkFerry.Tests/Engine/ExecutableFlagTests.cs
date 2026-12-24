using System.Text;
using ChunkFerry.Common.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>The manifest's <c>executable</c> flag: detected from content by the builder, applied by Unix clients.</summary>
public sealed class ExecutableFlagTests
{
    private const UnixFileMode AnyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static TheoryData<string, string, bool> Heads => new()
    {
        { "elf", "7f454c4602010100", true },
        { "macho64-le", "cffaedfe0c000001", true },
        { "macho32-le", "cefaedfe07000000", true },
        { "macho64-be", "feedfacf0100000c", true },
        { "macho-universal", "cafebabe00000002", true },
        { "java-class", "cafebabe00000041", false }, // same magic; the next word is its class-file version
        { "shebang", "23212f62696e2f7368", true },   // #!/bin/sh
        { "shebang-space", "2321202f62696e2f7368", true },
        { "rust-attribute", "23215b616c6c6f77", false }, // #![allow
        { "windows-exe", "4d5a900003000000", false },
        { "text", "68656c6c6f", false },
        { "short", "7f45", false },
        { "empty", "", false },
    };

    [Theory]
    [MemberData(nameof(Heads))]
    public async Task Build_DetectsExecutablesByContent(string name, string head, bool expected)
    {
        using var fx = new ReleaseFixture();
        fx.Tree.Add(name, Convert.FromHexString(head));

        var file = Assert.Single((await fx.BuildAsync()).Manifest.Files);

        Assert.Equal(expected, file.Executable);
    }

    [Fact]
    public void Json_WritesTheFlagOnlyWhenSet()
    {
        var sha = new string('a', 64);
        string Json(bool executable) => System.Text.Json.JsonSerializer.Serialize(new ReleaseManifest
        {
            SchemaVersion = 1, Version = "1", BuildDate = DateTime.UnixEpoch, Managed = ManagedSet.Exact, Bundles = [],
            Chunking = new ChunkingParameters("fastcdc-v1", 16384, 65536, 262144, 2),
            ChunkTable = new ChunkTableRef(ReleaseLayout.ChunkTableFileName, 1, sha, 0, 1),
            Files = [new ReleaseFile { Path = "a", Size = 1, Sha256 = sha, Executable = executable }],
        }, ReleaseManifestJson.TypeInfo);

        Assert.Contains("\"executable\":true", Json(true));
        Assert.DoesNotContain("executable", Json(false));
    }

    private static async Task<(ReleaseFixture Fx, string Install)> BuildAsync()
    {
        var fx = new ReleaseFixture();
        fx.Tree.Add("bin/client", Encoding.ASCII.GetBytes("#!/bin/sh\necho 1\n"));
        fx.Tree.Add("data.bin", TestTrees.Random(5000, 1));
        await fx.BuildAsync();
        return (fx, Path.Combine(fx.Tree.Root, "install"));
    }

    private static async Task PatchAsync(ReleaseFixture fx, string install, string version = "1.0.0", bool repair = false)
    {
        var release = await SDK.Release.ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix(version), version,
            SDK.Release.UnsignedManifestVerifier.Instance, CancellationToken.None);
        var engine = new SDK.Engine.PatchEngine(fx.Storage, new SDK.Engine.PatchEngineOptions { RequireAuthenticatedRelease = false });
        if (repair) await engine.RepairAsync(install, release, null, null, CancellationToken.None);
        else await engine.PatchAsync(install, release, null, CancellationToken.None);
    }

    private static UnixFileMode Execute(string install, string path) =>
        OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(Path.Combine(install, path)) & AnyExecute;

    [Fact]
    public async Task FreshInstall_MakesOnlyFlaggedFilesExecutable()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        var (fx, install) = await BuildAsync();
        using (fx)
        {
            await PatchAsync(fx, install);

            Assert.True(Execute(install, "bin/client").HasFlag(UnixFileMode.UserExecute));
            Assert.Equal((UnixFileMode)0, Execute(install, "data.bin"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedFile_ThatLostTheBit_GetsItBack(bool repair)
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        var (fx, install) = await BuildAsync();
        using (fx)
        {
            await PatchAsync(fx, install);
            File.SetUnixFileMode(Path.Combine(install, "bin/client"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

            await PatchAsync(fx, install, repair: repair);

            // Execute follows read, as chmod +x under a umask would.
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.Combine(install, "bin/client")));
        }
    }

    [Fact]
    public async Task UnchangedFile_GetsTheBit_WhenOtherFilesAreUpdated()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        var (fx, install) = await BuildAsync();
        using (fx)
        {
            await PatchAsync(fx, install);
            File.SetUnixFileMode(Path.Combine(install, "bin/client"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            fx.Tree.Add("data.bin", TestTrees.Random(5000, 2));
            await fx.BuildAsync("1.1.0");

            await PatchAsync(fx, install, "1.1.0");

            Assert.True(Execute(install, "bin/client").HasFlag(UnixFileMode.UserExecute));
        }
    }
}
