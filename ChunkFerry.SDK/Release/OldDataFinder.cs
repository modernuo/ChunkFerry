using System.Numerics;
using ChunkFerry.Common.Release;

namespace ChunkFerry.SDK.Release;

/// <summary>
/// Finds which parts of an old release share data with a new chunk, wherever they are. A rolling hash over 32 bytes
/// picks sample places by content, so the same data gives the same samples at any position. Build-time only: nothing here
/// is part of a format, so it may change freely.
/// </summary>
internal sealed class OldDataFinder
{
    private const int MinSampleBits = 9; // a sample every 512 bytes on average
    private const int MaxExpectedSamples = 1 << 24; // larger releases are sampled more thinly, to bound memory
    private const int SampleGap = 32;
    private const int UnitBits = 13; // chunks are at most 4 MiB
    private static readonly ulong[] Gear = CreateGear();

    private readonly int _shift;
    private readonly int _mask;
    // Open addressing: a sample's tag, and its first place in the old release plus one (0 = empty slot).
    private readonly uint[] _tags;
    private readonly long[] _places;
    private readonly Lock _gate = new();
    private int _used;

    public OldDataFinder(long totalBytes)
    {
        var bits = MinSampleBits;
        while (totalBytes >> bits > MaxExpectedSamples) bits++;
        _shift = 64 - bits;
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1024, (totalBytes >> bits) * 2));
        _mask = size - 1;
        _tags = new uint[size];
        _places = new long[size];
    }

    /// <summary>Adds an old chunk. Thread-safe; the result does not depend on the order.</summary>
    public void Add(int chunk, ReadOnlySpan<byte> data)
    {
        var samples = new List<(ulong Sample, int At)>();
        Sample(data, samples);
        lock (_gate)
        {
            foreach (var (sample, at) in samples)
            {
                var slot = Slot(sample);
                if (_places[slot] != 0)
                {
                    _places[slot] = Math.Min(_places[slot], Place(chunk, at) + 1);
                }
                else if (_used < _mask - (_mask >> 3))
                {
                    _tags[slot] = (uint)sample;
                    _places[slot] = Place(chunk, at) + 1;
                    _used++;
                }
            }
        }
    }

    /// <summary>A place: the old chunk and the <see cref="UpdatePackFormat.BaseUnit"/> within it.</summary>
    public static long Place(int chunk, int offset) => ((long)chunk << UnitBits) + offset / UpdatePackFormat.BaseUnit;

    public static (int Chunk, int Unit) Split(long place) => ((int)(place >> UnitBits), (int)(place & ((1 << UnitBits) - 1)));

    /// <summary>
    /// Places that share samples with <paramref name="data"/>, those in the most shared chunks first. Call after every
    /// <see cref="Add"/>.
    /// </summary>
    public List<long> Find(ReadOnlySpan<byte> data)
    {
        var samples = new List<(ulong Sample, int At)>();
        Sample(data, samples);
        var places = new List<long>();
        foreach (var (sample, _) in samples)
            if (_places[Slot(sample)] is > 0 and var place)
                places.Add(place - 1);
        return [.. places.GroupBy(p => p >> UnitBits).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).SelectMany(g => g.Distinct().Order())];
    }

    private int Slot(ulong sample)
    {
        var slot = (int)(sample >> 32) & _mask;
        while (_places[slot] != 0 && _tags[slot] != (uint)sample) slot = (slot + 1) & _mask;
        return slot;
    }

    private void Sample(ReadOnlySpan<byte> data, List<(ulong Sample, int At)> samples)
    {
        ulong hash = 0;
        var last = -SampleGap;
        for (var i = 0; i < data.Length; i++)
        {
            hash = (hash << 2) + Gear[data[i]]; // two bits a byte: only the last 32 bytes count
            if (hash >> _shift != 0 || i < 31 || i - last < SampleGap) continue;
            last = i;
            samples.Add((BitOperations.RotateLeft(hash * 0x9E3779B97F4A7C15, 32) ^ hash, i));
        }
    }

    private static ulong[] CreateGear()
    {
        var table = new ulong[256];
        ulong state = 0x43464750; // splitmix64
        for (var i = 0; i < table.Length; i++)
        {
            var z = state += 0x9E3779B97F4A7C15;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            table[i] = z ^ (z >> 31);
        }
        return table;
    }
}
