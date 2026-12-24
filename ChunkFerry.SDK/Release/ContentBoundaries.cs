using System.Collections;
using System.Globalization;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.SDK.Release;

/// <summary>
/// Where the pieces (sprites, models, records) of a file start, as the tool that wrote the file knows it. Give them to
/// <see cref="ReleaseBuildOptions.Boundaries"/> so that a piece keeps its identity when the pieces around it change or move.
/// </summary>
public static class ContentBoundaries
{
    /// <summary>
    /// The manifest format id of a file cut on supplied boundaries. Clients need no plugin for it: they take the cuts from
    /// the release's chunk table.
    /// </summary>
    public const string FormatId = "pieces-v1";

    /// <summary>A file with this name plus <see cref="FileExtension"/> beside an asset lists the asset's boundaries.</summary>
    public const string FileExtension = ".boundaries";

    /// <summary>Pieces of one size: <paramref name="recordSize"/> bytes each after a header of <paramref name="headerSize"/> bytes.</summary>
    /// <param name="fileSize">The file's size; a last, shorter piece is allowed.</param>
    public static IReadOnlyList<long> FixedSize(long fileSize, int recordSize, long headerSize = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(recordSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(headerSize);
        var body = Math.Max(0, fileSize - headerSize);
        var count = body / recordSize + (body % recordSize == 0 ? 0 : 1);
        if (count > int.MaxValue) throw new ArgumentException("The record size gives too many pieces.", nameof(recordSize));
        return new FixedList((int)count, recordSize, headerSize);
    }

    /// <summary>
    /// Reads a boundary file: text, one start offset per line (decimal bytes from the start of the asset), in ascending order.
    /// Blank lines and lines that start with <c>#</c> are ignored.
    /// </summary>
    /// <exception cref="InvalidDataException">A line is not an offset, or is not above the one before.</exception>
    public static IReadOnlyList<long> ReadFile(string path)
    {
        var offsets = new List<long>();
        var number = 0;
        foreach (var line in File.ReadLines(path))
        {
            number++;
            var text = line.AsSpan().Trim();
            if (text.IsEmpty || text[0] == '#') continue;
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                throw new InvalidDataException($"{Path.GetFileName(path)}, line {number}: '{text}' is not a byte offset.");
            if (offsets.Count > 0 && offset <= offsets[^1])
                throw new InvalidDataException($"{Path.GetFileName(path)}, line {number}: offset {offset} is not above the one before ({offsets[^1]}).");
            offsets.Add(offset);
        }
        return offsets;
    }

    /// <summary>The pieces as tiler units: each start up to the next, the last one up to the end of the file.</summary>
    /// <exception cref="InvalidDataException">The offsets are not ascending or lie outside the file.</exception>
    internal static IReadOnlyList<FormatUnit> ToUnits(IReadOnlyList<long> starts, long fileSize)
    {
        long previous = -1;
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            if (start <= previous) throw new InvalidDataException($"Boundary {i} ({start}) is not above the one before ({previous}).");
            if (start >= fileSize) throw new InvalidDataException($"Boundary {i} ({start}) is at or past the end of the file ({fileSize} bytes).");
            previous = start;
        }
        return new UnitList(starts, fileSize);
    }

    private sealed class FixedList(int count, int size, long header) : IReadOnlyList<long>
    {
        public int Count => count;
        public long this[int index] => (uint)index < (uint)count ? header + (long)index * size : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<long> GetEnumerator() { for (var i = 0; i < count; i++) yield return this[i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class UnitList(IReadOnlyList<long> starts, long fileSize) : IReadOnlyList<FormatUnit>
    {
        public int Count => starts.Count;
        public FormatUnit this[int index] =>
            new(starts[index], (index + 1 < starts.Count ? starts[index + 1] : fileSize) - starts[index], Splittable: true);
        public IEnumerator<FormatUnit> GetEnumerator() { for (var i = 0; i < Count; i++) yield return this[i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
