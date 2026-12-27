using System.Text;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.Tests.Release;

public class UnicodeDecompositionTests
{
    private static IEnumerable<char> Bmp() => Enumerable.Range(0, 0xFFFE).Select(c => (char)c).Where(c => !char.IsSurrogate(c) && c is < '\uFDD0' or > '\uFDEF');

    [Fact]
    public void Decompose_EveryBmpCharacter_MatchesThePlatform()
    {
        var wrong = Bmp().Where(c => UnicodeDecomposition.Decompose(c.ToString()) != c.ToString().Normalize(NormalizationForm.FormD));
        Assert.Empty(wrong.Select(c => $"U+{(int)c:X4}"));
    }

    [Fact]
    public void Decompose_MarkOrder_MatchesThePlatform()
    {
        for (var a = '\u0300'; a <= '\u036F'; a++)
            for (var b = '\u0300'; b <= '\u036F'; b++)
            {
                var text = $"\u00E9{a}{b}x{b}";
                Assert.Equal(text.Normalize(NormalizationForm.FormD), UnicodeDecomposition.Decompose(text));
            }
    }

    [Fact]
    public void PortableComparer_StillEqualsEveryCaseVariant()
    {
        Assert.All(Bmp().Where(c => char.ToUpperInvariant(c) != c), c =>
        {
            string lower = $"a{c}", upper = $"A{char.ToUpperInvariant(c)}";
            Assert.True(ManifestPath.PortableComparer.Equals(lower, upper), $"U+{(int)c:X4}");
            Assert.Equal(ManifestPath.PortableComparer.GetHashCode(lower), ManifestPath.PortableComparer.GetHashCode(upper));
        });
    }

    [Fact]
    public void Decompose_SupplementaryAndUnpairedSurrogates()
    {
        Assert.Equal("\U00011131\U00011127", UnicodeDecomposition.Decompose("\U0001112E"));
        Assert.Equal("a\uFFFD", UnicodeDecomposition.Decompose("a\uD800"));
    }
}
