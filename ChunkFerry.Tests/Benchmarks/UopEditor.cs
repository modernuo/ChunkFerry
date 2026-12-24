using System.Buffers.Binary;
using System.Security.Cryptography;
using ChunkFerry.Formats.Uop;

namespace ChunkFerry.Tests.Benchmarks;

/// <summary>What <see cref="UopEditor.Edit"/> changed in one container.</summary>
public sealed record UopEditStats(string File, int Entries, int Rewritten, int Grown, int Added);

/// <summary>
/// Makes a synthetic "next version" of a real UOP container by entry-level edits, then rewrites the whole file the way
/// a full-rewrite tool does: tables and entries in their original order, so every byte after the first grown entry
/// moves; added entries go at the end. Used by the UOP benchmark (real files, synthetic edits); the source is only read.
/// </summary>
public static class UopEditor
{
    private sealed class Slot(byte[] raw, byte[]? data)
    {
        public byte[] Raw { get; } = raw;
        public byte[]? Data { get; set; } = data;
    }

    /// <summary>
    /// Writes <paramref name="destination"/>: <paramref name="source"/> with a seeded <paramref name="rewrite"/> share of
    /// entries rewritten in place (a span of their data replaced by bytes from another entry, same length), a
    /// <paramref name="grow"/> share grown by 10–50 % and <paramref name="add"/> × entries new entries (copies of others
    /// with an altered span) in free or new slots. At least one entry is rewritten. The table stays consistent.
    /// </summary>
    public static UopEditStats Edit(string source, string destination, int seed, double rewrite = 0.03, double grow = 0.005,
        double add = 0.005)
    {
        var bytes = File.ReadAllBytes(source);
        using (var ms = new MemoryStream(bytes, writable: false))
            if (!UopLayoutReader.TryRead(ms, out var layout, out var reason) || layout!.Blocks.Count == 0)
                throw new InvalidDataException($"{source}: not a UOP container with blocks ({reason}).");

        var parsed = Parse(bytes);
        var blocks = parsed.Blocks;
        if (!Write(parsed, blocks).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException($"{source}: rewriting without edits does not reproduce the file.");

        var rng = new Random(seed);
        var used = blocks.SelectMany(b => b).Where(s => s.Data is not null).ToList();
        int rewritten = 0, grown = 0;
        foreach (var slot in used)
        {
            var r = rng.NextDouble();
            if (r < rewrite) { RewriteSpan(slot, used, rng); rewritten++; }
            else if (r < rewrite + grow) { Grow(slot, used, rng); grown++; }
        }
        if (rewritten == 0) { RewriteSpan(used[rng.Next(used.Count)], used, rng); rewritten++; }

        var added = Math.Max(1, (int)Math.Round(add * used.Count));
        var capacity = blocks[0].Count;
        for (var i = 0; i < added; i++)
        {
            var donor = used[rng.Next(used.Count)];
            var data = donor.Data!.ToArray();
            var raw = donor.Raw.ToArray();
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(20), (ulong)rng.NextInt64());
            var slot = new Slot(raw, data);
            RewriteSpan(slot, used, rng);
            var free = blocks.SelectMany(b => b).FirstOrDefault(s => s.Data is null);
            if (free is null)
            {
                var block = Enumerable.Range(0, capacity).Select(_ => new Slot(new byte[UopLayoutReader.EntrySize], null)).ToList();
                blocks.Add(block);
                free = block[0];
            }
            raw.CopyTo(free.Raw, 0);
            free.Data = slot.Data;
        }

        File.WriteAllBytes(destination, Write(parsed, blocks));
        return new UopEditStats(Path.GetFileName(source), used.Count, rewritten, grown, added);
    }

    private static int HeaderLength(Slot s) => BinaryPrimitives.ReadInt32LittleEndian(s.Raw.AsSpan(8));

    /// <summary>Replaces a span of the entry's data (after its header) with bytes from another entry.</summary>
    private static void RewriteSpan(Slot slot, List<Slot> donors, Random rng)
    {
        var data = slot.Data!;
        var start = HeaderLength(slot);
        var room = data.Length - start;
        if (room <= 0) return;
        var length = Math.Max(1, rng.Next(Math.Max(1, room / 8), room + 1));
        var at = start + rng.Next(room - length + 1);
        var donor = donors[rng.Next(donors.Count)].Data!;
        for (var i = 0; i < length; i++) data[at + i] = (byte)(donor[(at + i) % donor.Length] ^ 0x5A);
    }

    /// <summary>Appends 10–50 % more bytes (from another entry) to the entry's data.</summary>
    private static void Grow(Slot slot, List<Slot> donors, Random rng)
    {
        var data = slot.Data!;
        var extra = Math.Max(64, data.Length * rng.Next(10, 51) / 100);
        var donor = donors[rng.Next(donors.Count)].Data!;
        var grown = new byte[data.Length + extra];
        data.CopyTo(grown, 0);
        for (var i = 0; i < extra; i++) grown[data.Length + i] = donor[i % donor.Length];
        slot.Data = grown;
    }

    private sealed record Layout(byte[] File, List<long> BlockOffsets, List<List<Slot>> Blocks, Dictionary<Slot, long> Origin);

    private static Layout Parse(byte[] file)
    {
        var first = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(12));
        var offsets = new List<long>();
        var blocks = new List<List<Slot>>();
        var origin = new Dictionary<Slot, long>();
        for (var next = first; next != 0;)
        {
            offsets.Add(next);
            var count = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan((int)next));
            var slots = new List<Slot>(count);
            for (var i = 0; i < count; i++)
            {
                var raw = file.AsSpan((int)next + UopLayoutReader.BlockHeaderSize + UopLayoutReader.EntrySize * i, UopLayoutReader.EntrySize)
                    .ToArray();
                var offset = BinaryPrimitives.ReadInt64LittleEndian(raw);
                var extent = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8)) + BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(12));
                var slot = new Slot(raw, offset == 0 ? null : file.AsSpan((int)offset, extent).ToArray());
                if (offset != 0) origin[slot] = offset;
                slots.Add(slot);
            }
            blocks.Add(slots);
            next = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)next + 4));
        }
        return new Layout(file, offsets, blocks, origin);
    }

    /// <summary>
    /// Writes the container with every table and entry in its original file order (bytes between them copied as they
    /// were), entries with their current data; entries without an original position (added) go at the end. Then every
    /// pointer is fixed up: the header's first block, each block's next block, each slot's offset and sizes.
    /// </summary>
    private static byte[] Write(Layout layout, List<List<Slot>> blocks)
    {
        var file = layout.File;
        var items = new List<(long Start, long End, object Item)>();
        for (var b = 0; b < layout.BlockOffsets.Count; b++)
        {
            var at = layout.BlockOffsets[b];
            items.Add((at, at + UopLayoutReader.BlockHeaderSize + (long)UopLayoutReader.EntrySize * layout.Blocks[b].Count, b));
        }
        var byOrigin = new Dictionary<long, Slot>();
        foreach (var (slot, at) in layout.Origin)
            if (byOrigin.TryAdd(at, slot))
                items.Add((at, at + OriginalExtent(slot), slot));
        items.Sort((a, b) => a.Start.CompareTo(b.Start));

        using var ms = new MemoryStream();
        var position = new Dictionary<object, long>();
        long cursor = 0;
        foreach (var (start, end, item) in items)
        {
            if (start < cursor) throw new InvalidDataException($"structures overlap at {start}");
            ms.Write(file.AsSpan((int)cursor, (int)(start - cursor)));
            position[item] = ms.Position;
            if (item is Slot slot) ms.Write(slot.Data);
            else ms.Write(file.AsSpan((int)start, (int)(end - start)));
            cursor = end;
        }
        ms.Write(file.AsSpan((int)cursor));
        // Added blocks get an empty table at the end; added entries' data follows.
        for (var b = layout.BlockOffsets.Count; b < blocks.Count; b++)
        {
            position[b] = ms.Position;
            ms.Write(new byte[UopLayoutReader.BlockHeaderSize + UopLayoutReader.EntrySize * blocks[b].Count]);
        }
        foreach (var slot in blocks.SelectMany(b => b))
            if (slot.Data is not null && !layout.Origin.ContainsKey(slot) && !position.ContainsKey(slot))
            {
                position[slot] = ms.Position;
                ms.Write(slot.Data);
            }

        var result = ms.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(12), position[0]);
        for (var b = 0; b < blocks.Count; b++)
        {
            var table = result.AsSpan((int)position[b]);
            BinaryPrimitives.WriteInt32LittleEndian(table, blocks[b].Count);
            BinaryPrimitives.WriteInt64LittleEndian(table[4..], b + 1 < blocks.Count ? position[b + 1] : 0);
            for (var i = 0; i < blocks[b].Count; i++)
            {
                var slot = blocks[b][i];
                var raw = table.Slice(UopLayoutReader.BlockHeaderSize + UopLayoutReader.EntrySize * i, UopLayoutReader.EntrySize);
                slot.Raw.CopyTo(raw);
                if (slot.Data is null) continue;
                // Slots sharing one original range point at its single written copy.
                var written = layout.Origin.TryGetValue(slot, out var at) ? byOrigin[at] : slot;
                var data = written.Data!;
                BinaryPrimitives.WriteInt64LittleEndian(raw, position[written]);
                var stored = data.Length - HeaderLength(slot);
                if (BinaryPrimitives.ReadInt32LittleEndian(raw[12..]) != stored)
                {
                    // Grown entry: new sizes and a new content hash (decompressed = stored; only uncompressed files are edited).
                    BinaryPrimitives.WriteInt32LittleEndian(raw[12..], stored);
                    BinaryPrimitives.WriteInt32LittleEndian(raw[16..], stored);
                    BinaryPrimitives.WriteUInt32LittleEndian(raw[28..], BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(data)));
                }
            }
        }
        return result;
    }

    private static long OriginalExtent(Slot slot) =>
        BinaryPrimitives.ReadInt32LittleEndian(slot.Raw.AsSpan(8)) + BinaryPrimitives.ReadInt32LittleEndian(slot.Raw.AsSpan(12));
}
