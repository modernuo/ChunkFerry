using ChunkFerry.Common.Manifest;

namespace ChunkFerry.Tests;

public class ManifestPathTests
{
    [Fact]
    public void IsValid_LimitsTheLength()
    {
        Assert.True(ManifestPath.IsValid(new string('a', ManifestPath.MaxLength), out _));
        Assert.False(ManifestPath.IsValid(new string('a', ManifestPath.MaxLength + 1), out _));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("a/..")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/x")]
    [InlineData("C:x")]
    [InlineData("a\\b")]
    [InlineData("a/b:stream")]
    [InlineData("")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("CON")]
    [InlineData("\\\\server\\x")]
    [InlineData("//server/x")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("nul.txt")]
    [InlineData("x/aux.txt")]
    [InlineData("x/COM1.log")]
    [InlineData("x/lpt9")]
    [InlineData("a/b.")]
    [InlineData("a/b ")]
    [InlineData("a/b\u0000c")]
    [InlineData("a/b\nc")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a%2e%2e/b")]
    [InlineData("%2e%2e/%2e%2e/x")]
    [InlineData("a#b.mul")]
    [InlineData("x/file.pstmp")]
    [InlineData("x/FILE.PSTMP")]
    [InlineData(".chunkferry/state.json")]
    [InlineData(".ChunkFerry/x")]
    [InlineData(".chunkferry")]
    public void IsValid_RejectsHostile(string path)
    {
        Assert.False(ManifestPath.IsValid(path, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Theory]
    [InlineData("a/b.bin")]
    [InlineData("anim/page_0001.bin")]
    [InlineData("game.exe")]
    [InlineData("console/x.txt")]
    [InlineData("a/.hidden")]
    [InlineData("x/.chunkferry/y")]
    [InlineData("my file.bin")]
    public void IsValid_AcceptsNormal(string path)
    {
        Assert.True(ManifestPath.IsValid(path, out var reason));
        Assert.Null(reason);
    }

    [Fact]
    public void Resolve_StaysUnderRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf_root");
        var result = ManifestPath.Resolve(root, "a/b.bin");
        var sep = Path.DirectorySeparatorChar;
        Assert.StartsWith(Path.GetFullPath(root) + sep, Path.GetFullPath(result));
    }

    [Fact]
    public void Resolve_Throws_OnTraversal()
    {
        var ex = Assert.Throws<UnsafeManifestPathException>(() => ManifestPath.Resolve(Path.GetTempPath(), "../x"));
        Assert.Equal("../x", ex.Path);
    }
}
