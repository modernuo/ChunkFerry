using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>Deterministic seeded mutations of a valid sample, for hostile-input tests.</summary>
internal static class Mutator
{
    private static readonly uint[] HugeCounts =
        [0xFFFFFFFF, 0x7FFFFFFF, 0x80000000, 0x10000000, 0x00FFFFFF, 0x0000FFFF, 1_000_000];

    /// <summary>
    /// One to three of: bit flips, truncation, extension, byte splice, a u16/u32/u64 field set to a huge value.
    /// <paramref name="hotBytes"/> > 0 biases positions toward the first bytes (headers and tables).
    /// </summary>
    public static byte[] Bytes(byte[] source, Random rng, int hotBytes = 0)
    {
        var file = (byte[])source.Clone();
        for (var ops = rng.Next(1, 4); ops > 0; ops--)
        {
            switch (rng.Next(6))
            {
                case 0:
                    for (var f = rng.Next(1, 9); f > 0 && file.Length > 0; f--)
                    {
                        var at = Position(file, rng, hotBytes);
                        file[at] ^= (byte)(1 << rng.Next(8));
                    }
                    break;
                case 1:
                    file = file[..rng.Next(file.Length + 1)];
                    break;
                case 2:
                {
                    var extra = new byte[rng.Next(1, 64)];
                    if (rng.Next(2) == 0) rng.NextBytes(extra);
                    file = [.. file, .. extra];
                    break;
                }
                case 3:
                    if (file.Length > 1)
                    {
                        var from = rng.Next(file.Length);
                        var length = rng.Next(1, Math.Min(64, file.Length - from) + 1);
                        var slice = file.AsSpan(from, length).ToArray();
                        var to = rng.Next(file.Length + 1);
                        file = rng.Next(2) == 0
                            ? [.. file.AsSpan(0, to), .. slice, .. file.AsSpan(to)]
                            : Overwrite(file, to, slice);
                    }
                    break;
                default:
                    InflateField(file, rng, hotBytes);
                    break;
            }
        }
        return file;
    }

    /// <summary>Writes a huge little-endian u16, u32 or u64 at a random (biased) position.</summary>
    public static void InflateField(byte[] file, Random rng, int hotBytes = 0)
    {
        var width = rng.Next(3) switch { 0 => 2, 1 => 4, _ => 8 };
        if (file.Length < width) return;
        var at = Math.Min(Position(file, rng, hotBytes), file.Length - width);
        var value = HugeCounts[rng.Next(HugeCounts.Length)];
        var span = file.AsSpan(at, width);
        switch (width)
        {
            case 2: BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)Math.Min(value, ushort.MaxValue)); break;
            case 4: BinaryPrimitives.WriteUInt32LittleEndian(span, value); break;
            default: BinaryPrimitives.WriteUInt64LittleEndian(span, rng.Next(2) == 0 ? value : ulong.MaxValue - value); break;
        }
    }

    private static readonly string[] JsonReplacements =
    [
        "null", "0", "-1", "1", "2147483647", "2147483648", "-2147483649", "9223372036854775807", "1e400", "1.5",
        "true", "\"\"", "\"x\"", "\"../evil\"", "\"/abs\"", "\"C:\\\\x\"", "\"a\\u0000b\"", "[]", "{}", "[null]", "[{}]",
        "\"0000000000000000000000000000000000000000000000000000000000000000\"", "\"\\ud800\"",
    ];

    /// <summary>
    /// A JSON-aware mutation that usually keeps the document parseable: a value or property name is replaced, a
    /// container is emptied, nulled or duplicated, or a large array is spliced in. Falls back to <see cref="Bytes"/>.
    /// </summary>
    public static byte[] Json(byte[] source, Random rng)
    {
        if (rng.Next(5) == 0) return Bytes(source, rng);
        var spans = TokenSpans(source);
        if (spans.Count == 0) return Bytes(source, rng);

        var doc = source;
        for (var ops = rng.Next(1, 3); ops > 0; ops--)
        {
            spans = TokenSpans(doc);
            if (spans.Count == 0) break;
            var (start, length, isName) = spans[rng.Next(spans.Count)];
            string replacement;
            if (isName)
                replacement = rng.Next(3) == 0 ? "\"zz\"" : $"\"{RandomName(rng)}\"";
            else
                replacement = rng.Next(8) switch
                {
                    0 => Encoding.UTF8.GetString(doc, start, length) is var v && v.Length < 4096 ? $"[{v},{v}]" : "null",
                    1 => "[" + string.Join(',', Enumerable.Repeat(rng.Next(2) == 0 ? "null" : "{}", rng.Next(100, 5000))) + "]",
                    2 or 3 or 4 => SameKind(doc[start], rng),
                    _ => JsonReplacements[rng.Next(JsonReplacements.Length)],
                };
            doc = [.. doc.AsSpan(0, start), .. Encoding.UTF8.GetBytes(replacement), .. doc.AsSpan(start + length)];
        }
        return doc;
    }

    private static readonly string[] NumberReplacements =
        ["0", "-1", "1", "255", "65536", "2147483647", "-2147483648", "4294967296", "9223372036854775807"];

    private static readonly string[] StringReplacements =
    [
        "\"\"", "\"x\"", "\"../evil\"", "\"/abs\"", "\"a/../b\"", "\"C:/x\"", "\"con\"", "\"a\\u0000b\"",
        "\"A.BIN\"", "\"dir\"", "\"**\"", "\"[\"", "\"rules\"", "\"exact\"", "\"exclude\"", "\"Delete\"",
        "\"0000000000000000000000000000000000000000000000000000000000000000\"", "\"2026-01-01T00:00:00Z\"",
    ];

    /// <summary>A replacement of the same JSON kind as the token starting with <paramref name="first"/>.</summary>
    private static string SameKind(byte first, Random rng) => first switch
    {
        (byte)'"' => StringReplacements[rng.Next(StringReplacements.Length)],
        (byte)'-' or (>= (byte)'0' and <= (byte)'9') => NumberReplacements[rng.Next(NumberReplacements.Length)],
        (byte)'[' => rng.Next(2) == 0 ? "[]" : "[null]",
        (byte)'{' => "{}",
        _ => JsonReplacements[rng.Next(JsonReplacements.Length)],
    };

    private static string RandomName(Random rng)
    {
        string[] names = ["schemaVersion", "version", "files", "path", "size", "sha256", "bundles", "chunkTable", "managed",
            "mode", "rules", "kind", "pattern", "strategy", "format", "chunking", "maxSize", "x"];
        return names[rng.Next(names.Length)];
    }

    /// <summary>Byte spans of every value and property name (containers included) of a valid JSON document.</summary>
    public static List<(int Start, int Length, bool IsName)> TokenSpans(byte[] json)
    {
        var spans = new List<(int, int, bool)>();
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 256 });
        try
        {
            while (reader.Read())
            {
                var start = (int)reader.TokenStartIndex;
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    {
                        var copy = reader;
                        copy.Skip();
                        spans.Add((start, (int)copy.BytesConsumed - start, false));
                        break;
                    }
                    case JsonTokenType.PropertyName:
                        spans.Add((start, (int)reader.BytesConsumed - start, true));
                        break;
                    case JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False
                        or JsonTokenType.Null:
                        spans.Add((start, (int)reader.BytesConsumed - start, false));
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // A mutated document can stop being valid JSON; the spans found so far are still usable.
        }

        // A property name's BytesConsumed includes the colon; drop it so the replacement stays a name.
        for (var i = 0; i < spans.Count; i++)
        {
            var (s, l, isName) = spans[i];
            if (isName)
            {
                while (l > 0 && json[s + l - 1] != (byte)'"') l--;
                spans[i] = (s, l, true);
            }
        }
        return spans;
    }

    private static int Position(byte[] file, Random rng, int hotBytes) =>
        hotBytes > 0 && rng.Next(3) != 0 ? rng.Next(Math.Min(file.Length, hotBytes)) : rng.Next(file.Length);

    private static byte[] Overwrite(byte[] file, int at, byte[] slice)
    {
        var copy = (byte[])file.Clone();
        var n = Math.Min(slice.Length, copy.Length - at);
        if (n > 0) slice.AsSpan(0, n).CopyTo(copy.AsSpan(at));
        return copy;
    }

    /// <summary>
    /// Fails unless <paramref name="ex"/> is null or exactly one of <paramref name="allowed"/> (a subclass does not
    /// count, so an <see cref="ArgumentOutOfRangeException"/> is not an <see cref="ArgumentException"/>).
    /// </summary>
    public static void AssertOnly(Exception? ex, int iteration, params Type[] allowed)
    {
        if (ex is null) return;
        Assert.True(allowed.Contains(ex.GetType()), $"iteration {iteration}: unexpected {ex.GetType().Name}: {ex}");
    }

    /// <summary>Runs <paramref name="action"/> and returns what it threw, if anything.</summary>
    public static Exception? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public static async Task<Exception?> CatchAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
