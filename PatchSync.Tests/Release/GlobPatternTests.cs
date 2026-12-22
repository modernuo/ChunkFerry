using System.Diagnostics;
using PatchSync.Common.Release;

namespace PatchSync.Tests.Release;

public sealed class GlobPatternTests
{
    [Theory]
    [InlineData("*.cfg", "uo.cfg", true)]
    [InlineData("*.cfg", "Desktop/A/x.CFG", true)]
    [InlineData("*.cfg", "uo.cfg.bak", false)]
    [InlineData("Desktop/**", "Desktop/a.txt", true)]
    [InlineData("Desktop/**", "desktop/A/B/c", true)]
    [InlineData("Desktop/**", "Desktop", false)]
    [InlineData("Desktop/**", "MyDesktop/a", false)]
    [InlineData("Desktop/**", "Desktop2/a", false)]
    [InlineData("/login.cfg", "login.cfg", true)]
    [InlineData("/login.cfg", "a/login.cfg", false)]
    [InlineData("Data/*.mul", "Data/map0.mul", true)]
    [InlineData("Data/*.mul", "Data/sub/map0.mul", false)]
    [InlineData("Data/*.mul", "OldData/map0.mul", false)]
    [InlineData("a/**/b", "a/b", true)]
    [InlineData("a/**/b", "a/x/y/b", true)]
    [InlineData("a/**/b", "a/x/b/c", false)]
    [InlineData("**", "x", true)]
    [InlineData("**", "a/b/c", true)]
    [InlineData("art?.uop", "art1.uop", true)]
    [InlineData("art?.uop", "art12.uop", false)]
    [InlineData("art?.uop", "art/.uop", false)]
    // Rows carried over from the old ReleaseBuilder.Glob_Semantics test.
    [InlineData("*.log", "a.log", true)]
    [InlineData("*.log", "x/y/A.LOG", true)]
    [InlineData("*.log", "x/a.logx", false)]
    [InlineData("data/*.bin", "data/a.bin", true)]
    [InlineData("data/*.bin", "x/data/a.bin", false)]
    [InlineData("data/*.bin", "data/sub/a.bin", false)]
    [InlineData("**/x", "x", true)]
    [InlineData("**/x", "a/b/x", true)]
    [InlineData("**/x", "ax", false)]
    [InlineData("dir/**", "dir/a", true)]
    [InlineData("dir/**", "dir/a/b", true)]
    [InlineData("dir/**", "other/dir/a", false)]
    public void IsMatch_Table(string pattern, string path, bool expected) =>
        Assert.Equal(expected, GlobPattern.Parse(pattern).IsMatch(path));

    [Theory]
    [InlineData("/**", "a", true)]
    [InlineData("/**", "a/b/c", true)]
    [InlineData("**/**/x", "x", true)]
    [InlineData("a/**/**", "a/b", true)]
    [InlineData("a/**/**", "a", false)]
    [InlineData("𐐨.txt", "𐐀.TXT", true)]
    [InlineData("?.txt", "𐐀.txt", true)]
    [InlineData("??.txt", "𐐀.txt", false)]
    [InlineData("*.txt", "𐐀.txt", true)]
    public void IsMatch_MoreCases(string pattern, string path, bool expected) =>
        Assert.Equal(expected, GlobPattern.Parse(pattern).IsMatch(path));

    [Fact]
    public void IsMatch_VeryLongPath_IsFast()
    {
        var glob = GlobPattern.Parse("**/**/**/x");
        var path = string.Join('/', Enumerable.Repeat("a", 5000));
        var sw = Stopwatch.StartNew();
        Assert.False(glob.IsMatch(path));
        Assert.True(glob.IsMatch(path + "/x"));
        Assert.False(GlobPattern.Parse("a/**/**/**/x").IsMatch(path + "/y"));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData("a**b")]
    [InlineData("x/a**b/y")]
    [InlineData("***")]
    public void Parse_RejectsDoubleStarInSegment(string pattern) =>
        Assert.Throws<FormatException>(() => GlobPattern.Parse(pattern));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a\\b")]
    [InlineData("C:/x")]
    [InlineData("[ab].mul")]
    [InlineData("{a,b}")]
    [InlineData("!x")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("../x")]
    [InlineData("a/./b")]
    [InlineData("a**/b")]
    public void Parse_Rejects(string pattern)
    {
        var ex = Assert.Throws<FormatException>(() => GlobPattern.Parse(pattern));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.False(GlobPattern.TryParse(pattern, out var glob, out var error));
        Assert.Null(glob);
        Assert.Equal(ex.Message, error);
    }

    [Fact]
    public void Parse_RejectsTooLong_AndNamesRule()
    {
        var ex = Assert.Throws<FormatException>(() => GlobPattern.Parse(new string('a', 261)));
        Assert.Contains("260", ex.Message);
        Assert.Equal(260, GlobPattern.Parse(new string('a', 260)).Pattern.Length);
    }

    [Fact]
    public void Parse_RejectsTooManySegments_AndNamesRule()
    {
        var ex = Assert.Throws<FormatException>(() => GlobPattern.Parse(string.Join('/', Enumerable.Repeat("a", 33))));
        Assert.Contains("32", ex.Message);
        GlobPattern.Parse(string.Join('/', Enumerable.Repeat("a", 32)));
    }

    [Fact]
    public void IsMatch_PathologicalPattern_IsFast()
    {
        var glob = GlobPattern.Parse("**/**/**/**/*a*a*a*a*b");
        var path = string.Join('/', Enumerable.Repeat(new string('a', 20), 32));
        var sw = Stopwatch.StartNew();
        var result = glob.IsMatch(path);
        sw.Stop();
        Assert.False(result);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }
}
