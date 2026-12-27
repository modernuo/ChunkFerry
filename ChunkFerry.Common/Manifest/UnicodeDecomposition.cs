using System.Text;

namespace ChunkFerry.Common.Manifest;

/// <summary>
/// Canonical decomposition (NFD) from a fixed Unicode version. <see cref="string.Normalize()"/> returns its input
/// unchanged with InvariantGlobalization (the CLI), and otherwise depends on the ICU version of the machine.
/// </summary>
internal static partial class UnicodeDecomposition
{
    private const int HangulBase = 0xAC00, HangulCount = 11172, LBase = 0x1100, VBase = 0x1161, TBase = 0x11A7, VCount = 21, TCount = 28;

    // In a nested class so that ASCII paths never build it.
    private static class Tables
    {
        public static readonly Dictionary<int, (int First, int Second)> Decompositions = [];
        public static readonly Dictionary<int, int> CombiningClasses = [];

        static Tables()
        {
            foreach (var (composed, first, second) in Triples(Mappings)) Decompositions[composed] = (first, second);
            foreach (var (from, to, value) in Triples(Classes))
                for (var c = from; c <= to; c++) CombiningClasses[c] = value;
        }

        private static IEnumerable<(int, int, int)> Triples(string data)
        {
            var runes = data.EnumerateRunes().Select(r => r.Value).ToArray();
            for (var i = 0; i < runes.Length; i += 3) yield return (runes[i], runes[i + 1], runes[i + 2]);
        }
    }

    /// <summary>The NFD form of <paramref name="text"/>. Never throws: an unpaired surrogate becomes U+FFFD, as in JSON.</summary>
    public static string Decompose(string text)
    {
        if (Ascii.IsValid(text)) return text;
        var result = new List<(int Rune, int Class)>(text.Length + 8);
        foreach (var rune in text.EnumerateRunes()) Append(result, rune.Value);
        var builder = new StringBuilder(result.Count);
        Span<char> utf16 = stackalloc char[2];
        foreach (var (rune, _) in result) builder.Append(utf16[..new Rune(rune).EncodeToUtf16(utf16)]);
        return builder.ToString();
    }

    private static void Append(List<(int Rune, int Class)> result, int rune)
    {
        var hangul = rune - HangulBase;
        if (hangul is >= 0 and < HangulCount)
        {
            result.Add((LBase + hangul / (VCount * TCount), 0));
            result.Add((VBase + hangul % (VCount * TCount) / TCount, 0));
            if (hangul % TCount != 0) result.Add((TBase + hangul % TCount, 0));
            return;
        }
        if (Tables.Decompositions.TryGetValue(rune, out var parts))
        {
            Append(result, parts.First);
            if (parts.Second != 0) Append(result, parts.Second);
            return;
        }
        // Canonical order: marks are sorted by class, and equal classes keep their order.
        var combining = Tables.CombiningClasses.GetValueOrDefault(rune);
        var at = result.Count;
        if (combining != 0)
            while (at > 0 && result[at - 1].Class > combining) at--;
        result.Insert(at, (rune, combining));
    }
}
