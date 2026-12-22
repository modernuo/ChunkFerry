using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using PatchSync.Common.Hashing;
using PatchSync.Common.Manifest;
using PatchSync.Formats.UoPack;

namespace PatchSync.Tests.Benchmarks;

/// <summary>
/// The D9 diagnostics of one pack upgrade, over the pack files (a known <c>FileHeader</c> magic) among the compared paths.
/// "The old file" is the file at the same path in the old version.
/// </summary>
/// <param name="Units">Units of the new files that <see cref="UoPackFormat.Analyze"/> structures (Kind 3 frames, distinct compressed record payloads).</param>
/// <param name="UnitsReused">Of those, units whose stored SHA-256 is in the old file's stored set (copied verbatim by the client).</param>
/// <param name="DecodedSameStoredDifferent">
/// D9.3 violations: new units whose decoded SHA-256 is in the old file's decoded set but whose stored SHA-256 is not in
/// its stored set (same content, different encoding, so fetched although unchanged).
/// </param>
/// <param name="FilesWithFrameCascade">
/// D9.2 violations: Kind 3 files where every frame after the first changed frame also changed (compared by position,
/// decoded), with at least two such frames.
/// </param>
/// <param name="OpaqueFiles">Pack files whose new or old version is opaque (no units to compare).</param>
/// <param name="OpaqueReasons">Each distinct reason, prefixed with the side (<c>new:</c>/<c>old:</c>), with its file count.</param>
public sealed record UnitDiff(
    int Units, int UnitsReused, int DecodedSameStoredDifferent, int FilesWithFrameCascade, int OpaqueFiles,
    IReadOnlyList<string> OpaqueReasons);

/// <summary>
/// Compares the units of two pack versions (P6 T7, D9). Decodes Kind 3 frames and codec-2 records with
/// <see cref="ZstandardDecoder"/> to get the decoded identity, which the plugin itself never computes (decision b).
/// Test-only: it trusts the pack (a frame that fails to decode simply has no decoded identity).
/// </summary>
public static class UnitDiagnostics
{
    private const int MaxWindowLog = 31;

    public static UnitDiff Compare(string oldDir, string newDir, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var results = new ConcurrentBag<FileResult>();
        Parallel.ForEach(paths, path =>
        {
            if (ManifestPath.IsValid(path, out _)) results.Add(CompareFile(ManifestPath.Resolve(oldDir, path), ManifestPath.Resolve(newDir, path)));
        });

        int units = 0, reused = 0, decodedSame = 0, cascades = 0, opaque = 0;
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (!r.IsPack) continue;
            units += r.Units;
            reused += r.Reused;
            decodedSame += r.DecodedSame;
            if (r.Cascade) cascades++;
            if (r.OpaqueReason is null) continue;
            opaque++;
            reasons[r.OpaqueReason] = reasons.GetValueOrDefault(r.OpaqueReason) + 1;
        }
        var list = reasons.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key} ({kv.Value:N0} {(kv.Value == 1 ? "file" : "files")})").ToArray();
        return new UnitDiff(units, reused, decodedSame, cascades, opaque, list);
    }

    private sealed record FileResult(bool IsPack, int Units = 0, int Reused = 0, int DecodedSame = 0, bool Cascade = false,
        string? OpaqueReason = null);

    /// <summary>A unit's identities; <see cref="Decoded"/> is null when it could not be decoded.</summary>
    private readonly record struct UnitHashes(Hash256 Stored, Hash256? Decoded);

    private sealed record FileUnits(UoPackLayoutKind Kind, UnitHashes[] Units, string? OpaqueReason);

    private static FileResult CompareFile(string oldFull, string newFull)
    {
        var next = Read(newFull);
        if (next is null) return new FileResult(false);
        if (next.Kind == UoPackLayoutKind.Opaque) return new FileResult(true, OpaqueReason: "new: " + next.OpaqueReason);

        var old = Read(oldFull);
        string? reason = old is { Kind: UoPackLayoutKind.Opaque } ? "old: " + old.OpaqueReason : null;
        var comparable = old is not null && old.Kind == next.Kind ? old.Units : [];
        var stored = comparable.Select(u => u.Stored).ToHashSet();
        var decoded = comparable.Where(u => u.Decoded is not null).Select(u => u.Decoded!.Value).ToHashSet();

        int reused = 0, decodedSame = 0;
        foreach (var u in next.Units)
        {
            if (stored.Contains(u.Stored)) reused++;
            else if (u.Decoded is { } d && decoded.Contains(d)) decodedSame++;
        }
        var cascade = next.Kind == UoPackLayoutKind.ChunkedZstd && comparable.Length > 0 && HasCascade(comparable, next.Units);
        return new FileResult(true, next.Units.Length, reused, decodedSame, cascade, reason);
    }

    /// <summary>D9.2: from the first frame whose decoded bytes changed, every later frame (by position) changed too, and there are at least two of them.</summary>
    private static bool HasCascade(UnitHashes[] old, UnitHashes[] next)
    {
        var common = Math.Min(old.Length, next.Length);
        var first = -1;
        for (var i = 0; i < common; i++)
        {
            if (!SameDecoded(old[i], next[i]))
            {
                first = i;
                break;
            }
        }
        if (first < 0 || common - first - 1 < 2) return false;
        for (var i = first + 1; i < common; i++)
            if (SameDecoded(old[i], next[i])) return false;
        return true;
    }

    private static bool SameDecoded(UnitHashes a, UnitHashes b) =>
        a.Stored == b.Stored || (a.Decoded is { } x && b.Decoded is { } y && x == y);

    /// <summary>The units of a pack file, or null when the file is missing or not a pack file (no known magic).</summary>
    private static FileUnits? Read(string full)
    {
        if (!File.Exists(full)) return null;
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
        Span<byte> head = stackalloc byte[PackFileHeader.Size];
        if (fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length
            || !PackFileHeader.TryRead(head, out var header) || !PackMagic.IsKnown(header.Magic))
            return null;

        var analysis = UoPackFormat.Analyze(fs);
        switch (analysis.Kind)
        {
            case UoPackLayoutKind.ChunkedZstd:
            {
                if (!ChunkedFileTable.TryRead(fs, out var table, out var reason)) return new FileUnits(UoPackLayoutKind.Opaque, [], reason);
                var units = new UnitHashes[table!.FrameSizes.Length];
                for (var i = 0; i < units.Length; i++)
                {
                    var rawLength = (int)Math.Min(table.ChunkBytes, table.LogicalBytes - (ulong)i * table.ChunkBytes);
                    units[i] = Hash(fs, table.FrameOffsets[i], (int)table.FrameSizes[i], compressed: true, rawLength);
                }
                return new FileUnits(analysis.Kind, units, null);
            }
            case UoPackLayoutKind.RecordStore:
            {
                if (!RecordStoreTable.TryRead(fs, out var table, out var reason)) return new FileUnits(UoPackLayoutKind.Opaque, [], reason);
                // The plugin's units: distinct non-empty compressed payloads (records sharing one are one unit; raw
                // payloads are chunked as gaps, so they are not units).
                var units = table!.Records.Where(r => r.StoredBytes > 0 && r.Codec != 0)
                    .DistinctBy(r => (r.Offset, r.StoredBytes))
                    .OrderBy(r => r.Offset)
                    .Select(r => Hash(fs, (long)r.Offset, (int)r.StoredBytes, compressed: r.Codec == 2, (int)r.RawBytes))
                    .ToArray();
                return new FileUnits(analysis.Kind, units, null);
            }
            default:
                return new FileUnits(UoPackLayoutKind.Opaque, [], analysis.OpaqueReason);
        }
    }

    private static UnitHashes Hash(FileStream fs, long offset, int length, bool compressed, int rawLength)
    {
        var stored = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            RandomAccess.Read(fs.SafeFileHandle, stored.AsSpan(0, length), offset);
            var storedHash = new Hash256(SHA256.HashData(stored.AsSpan(0, length)));
            if (!compressed) return new UnitHashes(storedHash, storedHash);
            return new UnitHashes(storedHash, Decode(stored.AsSpan(0, length), rawLength));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(stored);
        }
    }

    private static Hash256? Decode(ReadOnlySpan<byte> frame, int rawLength)
    {
        var raw = ArrayPool<byte>.Shared.Rent(Math.Max(1, rawLength));
        try
        {
            using var decoder = new ZstandardDecoder(MaxWindowLog);
            var status = decoder.Decompress(frame, raw.AsSpan(0, rawLength), out var consumed, out var written);
            if (status != OperationStatus.Done || consumed != frame.Length || written != rawLength) return null;
            return new Hash256(SHA256.HashData(raw.AsSpan(0, rawLength)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }
}
