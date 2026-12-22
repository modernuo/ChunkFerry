using System.Buffers.Binary;
using System.Security.Cryptography;
using PatchSync.Common.Chunking;
using PatchSync.Common.Release;

namespace PatchSync.SDK.Formats;

/// <summary>
/// Turns a plugin's unit ranges into a chunk list that tiles the file (P6 decision e). The output for a given file,
/// unit list and options is a wire format: the builder and every client must produce it identically.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Bytes outside units (headers, tables, gaps) are chunked by <c>gapChunker</c> (FastCDC), each gap on its own.</item>
/// <item>A unit longer than <see cref="ReleaseValidator.MaxChunkSize"/>, or a <see cref="FormatUnit.Splittable"/> unit
/// longer than <see cref="ChunkingOptions.MaxSize"/>, is chunked by <c>gapChunker</c> inside its range.</item>
/// <item>Any other unit of at least <see cref="ChunkingOptions.MinSize"/> is one chunk (up to 4 MiB).</item>
/// <item>Runs of adjacent units shorter than <see cref="ChunkingOptions.MinSize"/> are grouped content-defined: after
/// each unit the group is cut with probability <c>Length / AverageSize</c>, decided by the first 8 bytes of the unit's
/// SHA-256, and a unit that would push the group past <see cref="ChunkingOptions.MaxSize"/> starts a new group.</item>
/// <item>A layout with more than <c>4 × (length / MinSize) + 1</c> short pieces is fragmented: the whole file is chunked
/// by <c>gapChunker</c>, exactly as <see cref="Opaque"/> does, so a crafted file cannot make a chunk every byte or two.
/// Short pieces are the gaps between two units that are shorter than <see cref="ChunkingOptions.MinSize"/> (the gap
/// before the first unit and the gap after the last are not counted), and the groups shorter than it that a content
/// cut ended before the run's last unit.</item>
/// </list>
/// </remarks>
public static class UnitTiler
{
    /// <summary>Chunks <paramref name="file"/> on <paramref name="units"/>' boundaries.</summary>
    /// <param name="file">A readable, seekable stream; the tiler repositions it.</param>
    /// <param name="units">Sorted, non-overlapping, non-empty ranges inside <c>[0, file.Length]</c>.</param>
    /// <exception cref="InvalidDataException">
    /// Thrown by this call itself (before enumeration) when the units are unsorted, overlapping, empty or outside the
    /// file; a plugin catches it and returns <see cref="Opaque"/>.
    /// </exception>
    public static IEnumerable<ChunkBoundary> Tile(
        Stream file, IReadOnlyList<FormatUnit> units, ChunkingOptions options, IChunker gapChunker)
    {
        CheckArguments(file, options, gapChunker);
        ArgumentNullException.ThrowIfNull(units);
        var length = file.Length;
        long end = 0;
        for (var i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.Length <= 0)
                throw new InvalidDataException($"Unit {i} is empty.");
            if (u.Offset < end)
                throw new InvalidDataException($"Unit {i} at offset {u.Offset} is out of order or overlaps the previous unit.");
            if (u.Offset > length - u.Length)
                throw new InvalidDataException($"Unit {i} ({u.Offset}+{u.Length}) ends past the file ({length} bytes).");
            end = u.Offset + u.Length;
        }
        return TileCore(file, units, length, options, gapChunker);
    }

    /// <summary>The whole file chunked by <paramref name="gapChunker"/>: the output for a file without units.</summary>
    public static IEnumerable<ChunkBoundary> Opaque(Stream file, ChunkingOptions options, IChunker gapChunker)
    {
        CheckArguments(file, options, gapChunker);
        return Cdc(file, 0, file.Length, options, gapChunker);
    }

    private static void CheckArguments(Stream file, ChunkingOptions options, IChunker gapChunker)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(gapChunker);
        if (!file.CanRead || !file.CanSeek)
            throw new ArgumentException("The file stream must be readable and seekable.", nameof(file));
        options.Validate();
    }

    private static IEnumerable<ChunkBoundary> TileCore(
        Stream file, IReadOnlyList<FormatUnit> units, long length, ChunkingOptions options, IChunker gapChunker)
    {
        // One working buffer for the whole call (gaps, atomic units and groups), so the allocation does not grow with
        // the number of ranges: a crafted file with a unit or gap every other byte must not allocate per range.
        var scratch = new Scratch(options);
        var plan = Plan(file, units, options, scratch.Get(options.MaxSize), stopAtCap: true);
        if (plan.Fragmented)
        {
            // Too many pieces shorter than MinSize: the file is chunked exactly like a plain file.
            foreach (var c in Range(file, 0, length, options, gapChunker, scratch))
                yield return c;
            yield break;
        }

        var groups = plan.Groups;
        var g = 0;
        long pos = 0;
        var i = 0;
        while (i < units.Count)
        {
            var u = units[i];
            if (u.Offset > pos)
                foreach (var c in Range(file, pos, u.Offset - pos, options, gapChunker, scratch))
                    yield return c;

            if (u.Length > ReleaseValidator.MaxChunkSize || (u.Splittable && u.Length > options.MaxSize))
            {
                foreach (var c in Gap(file, u.Offset, u.Length, options, gapChunker, scratch))
                    yield return c;
                pos = u.Offset + u.Length;
                i++;
            }
            else if (u.Length >= options.MinSize)
            {
                yield return Whole(file, u.Offset, (int)u.Length, scratch);
                pos = u.Offset + u.Length;
                i++;
            }
            else
            {
                // A run of small units: its groups were cut by the plan, in order.
                var last = RunEnd(units, i, options);
                pos = units[last].Offset + units[last].Length;
                while (g < groups.Count && groups[g].Offset < pos)
                {
                    var (offset, len) = groups[g++];
                    yield return Whole(file, offset, len, scratch);
                }
                i = last + 1;
            }
        }
        if (pos < length)
            foreach (var c in Range(file, pos, length - pos, options, gapChunker, scratch))
                yield return c;
    }

    /// <summary>The last unit of the maximal run of adjacent units shorter than MinSize that starts at <paramref name="first"/>.</summary>
    private static int RunEnd(IReadOnlyList<FormatUnit> units, int first, ChunkingOptions options)
    {
        var last = first;
        while (last + 1 < units.Count && units[last + 1].Length < options.MinSize
               && units[last + 1].Offset == units[last].Offset + units[last].Length)
            last++;
        return last;
    }

    /// <summary>
    /// The most short pieces a file may have before it is fragmented: <c>4 × (length / MinSize) + 1</c>. Real content
    /// has short content-cut groups too (vanilla tileart.uop repeats identical tiny entries whose hash cuts: 446 at
    /// MinSize 16 KiB, above <c>length / MinSize</c> = 347), so the cap allows four per <c>MinSize</c> bytes; a crafted
    /// file with a piece every few bytes is far above it.
    /// </summary>
    internal static long ShortPieceCap(long length, ChunkingOptions options) => 4 * (length / options.MinSize) + 1;

    /// <summary>The group cuts of every small-unit run, and how many pieces shorter than MinSize the tiling has.</summary>
    /// <param name="Groups">Every group, in file order.</param>
    /// <param name="ShortPieces">
    /// Gaps between units shorter than MinSize, plus groups shorter than MinSize that a content cut ended before the
    /// run's last unit (counted up to just past the cap when stopping).
    /// </param>
    /// <param name="Cap">The most short pieces allowed: <see cref="ShortPieceCap"/>.</param>
    /// <param name="Fragmented">ShortPieces is above Cap, so the file is tiled like a plain file.</param>
    internal readonly record struct TilePlan(List<(long Offset, int Length)> Groups, long ShortPieces, long Cap, bool Fragmented);

    /// <summary>
    /// Walks the units once, cutting the small-unit groups (decision e, rule 4) and counting the short pieces: gaps
    /// between units shorter than <c>MinSize</c>, and groups shorter than <c>MinSize</c> ended by a content cut before
    /// the run's last unit (a crafted unit whose hash always cuts). Each becomes its own chunk, so a crafted layout of them would make a chunk every byte or two:
    /// more than <see cref="ShortPieceCap"/> makes the file fragmented. Every other chunk is at least <c>MinSize</c>
    /// long or ends at a gap, a large unit or the end of the file, so the chunk count stays O(length / MinSize). The cap
    /// depends only on the units and the file bytes, so the builder and every client agree.
    /// </summary>
    internal static TilePlan Plan(Stream file, IReadOnlyList<FormatUnit> units, ChunkingOptions options, byte[] buffer, bool stopAtCap)
    {
        var length = file.Length;
        var cap = ShortPieceCap(length, options);
        var groups = new List<(long Offset, int Length)>();
        long shortPieces = 0;
        long pos = 0;
        var i = 0;
        Span<byte> unitHash = stackalloc byte[32];
        while (i < units.Count)
        {
            var u = units[i];
            // The gaps before the first unit and after the last are not counted: there are only two of them.
            if (i > 0 && u.Offset > pos && u.Offset - pos < options.MinSize) shortPieces++;
            if (u.Length >= options.MinSize)
            {
                pos = u.Offset + u.Length;
                i++;
            }
            else
            {
                var last = RunEnd(units, i, options);
                // Content-defined groups: every unit is shorter than MinSize < MaxSize, so a group fits in MaxSize bytes.
                var groupStart = u.Offset;
                var groupLength = 0;
                for (var k = i; k <= last; k++)
                {
                    var unit = units[k];
                    var len = (int)unit.Length;
                    if (groupLength > 0 && groupLength + len > options.MaxSize)
                    {
                        AddGroup(groupStart, groupLength, cut: false);
                        groupStart = unit.Offset;
                        groupLength = 0;
                    }
                    ReadAt(file, unit.Offset, buffer, 0, len);
                    SHA256.HashData(buffer.AsSpan(0, len), unitHash);
                    var h = BinaryPrimitives.ReadUInt64LittleEndian(unitHash);
                    groupLength += len;
                    // Cut with probability Length / AverageSize: h / 2^64 < len / AverageSize.
                    if ((UInt128)h * (ulong)options.AverageSize < (UInt128)(ulong)len << 64)
                    {
                        // A cut after the run's last unit ends the group exactly where the run's end would.
                        AddGroup(groupStart, groupLength, cut: k < last);
                        groupStart = unit.Offset + unit.Length;
                        groupLength = 0;
                    }
                    if (stopAtCap && shortPieces > cap) return new TilePlan([], shortPieces, cap, Fragmented: true);
                }
                if (groupLength > 0) AddGroup(groupStart, groupLength, cut: false);
                pos = units[last].Offset + units[last].Length;
                i = last + 1;
            }
            if (stopAtCap && shortPieces > cap) return new TilePlan([], shortPieces, cap, Fragmented: true);
        }
        return new TilePlan(groups, shortPieces, cap, shortPieces > cap);

        void AddGroup(long offset, int len, bool cut)
        {
            groups.Add((offset, len));
            // A group ended by the run's end or by MaxSize is bounded by the structures around it; only content cuts
            // can be forced arbitrarily often.
            if (cut && len < options.MinSize) shortPieces++;
        }
    }

    /// <summary>A gap or other range outside atomic units: one chunk when FastCDC would cut it as one, else <see cref="Gap"/>.</summary>
    private static IEnumerable<ChunkBoundary> Range(
        Stream file, long start, long length, ChunkingOptions options, IChunker gapChunker, Scratch scratch)
    {
        if (IsOneChunk(length, options, gapChunker))
        {
            yield return Whole(file, start, (int)length, scratch);
            yield break;
        }
        foreach (var c in Gap(file, start, length, options, gapChunker, scratch))
            yield return c;
    }

    /// <summary>
    /// True when <paramref name="chunker"/> is FastCDC and the range is at most <c>MinSize</c> bytes: FastCDC cuts such a
    /// range as one chunk, so the tiler makes that chunk itself without running the chunker (same output).
    /// </summary>
    private static bool IsOneChunk(long length, ChunkingOptions options, IChunker chunker) =>
        length <= options.MinSize && chunker is FastCDCChunker;

    /// <summary><c>[start, start + length)</c> as one chunk.</summary>
    private static ChunkBoundary Whole(Stream file, long start, int length, Scratch scratch)
    {
        var buffer = scratch.Get(length);
        ReadAt(file, start, buffer, 0, length);
        return new ChunkBoundary(start, length, SHA256.HashData(buffer.AsSpan(0, length)));
    }

    /// <summary>
    /// <c>[start, start + length)</c> chunked by <paramref name="chunker"/> as if it were a stream of its own; FastCDC
    /// runs on the shared buffer.
    /// </summary>
    private static IEnumerable<ChunkBoundary> Gap(
        Stream file, long start, long length, ChunkingOptions options, IChunker chunker, Scratch scratch) =>
        chunker is FastCDCChunker fastCdc
            ? Shift(fastCdc.Chunk(new Window(file, start, length), options, scratch.Get(2 * options.MaxSize)), start)
            : Cdc(file, start, length, options, chunker);

    private static IEnumerable<ChunkBoundary> Cdc(Stream file, long start, long length, ChunkingOptions options, IChunker chunker) =>
        Shift(chunker.Chunk(new Window(file, start, length), options), start);

    private static IEnumerable<ChunkBoundary> Shift(IEnumerable<ChunkBoundary> chunks, long start)
    {
        foreach (var c in chunks)
            yield return c with { Offset = c.Offset + start };
    }

    /// <summary>
    /// The tiler's working buffer: grown on demand (to at most <c>max(2 × MaxSize, 4 MiB)</c>), never shrunk. Callers
    /// use it strictly in sequence: a gap's FastCDC enumeration completes before the next range reads into it.
    /// </summary>
    private sealed class Scratch(ChunkingOptions options)
    {
        private byte[] _buffer = new byte[Math.Min(2 * options.MaxSize, 1 << 16)];

        public byte[] Get(int length)
        {
            if (_buffer.Length < length)
                _buffer = new byte[Math.Max(length, Math.Min(2 * _buffer.Length, Math.Max(2 * options.MaxSize, ReleaseValidator.MaxChunkSize)))];
            return _buffer;
        }
    }

    private static void ReadAt(Stream file, long offset, byte[] buffer, int index, int count)
    {
        file.Position = offset;
        file.ReadExactly(buffer, index, count);
    }

    /// <summary>
    /// A read-only view of <c>[start, start + length)</c> of a seekable stream. It repositions the inner stream on every
    /// read, so other readers of the same stream between reads do not disturb it.
    /// </summary>
    private sealed class Window(Stream inner, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = length - _position;
            if (remaining <= 0 || buffer.IsEmpty) return 0;
            if (buffer.Length > remaining) buffer = buffer[..(int)remaining];
            inner.Position = start + _position;
            var n = inner.Read(buffer);
            if (n == 0) throw new EndOfStreamException("The file ended inside a chunked range.");
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
