using System.IO.Compression;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.Common.Release;

/// <summary>Validates a <see cref="ReleaseManifest"/> (and optionally its chunk table) before use.</summary>
public static class ReleaseValidator
{
    public const string ChunkingAlgorithm = "fastcdc-v1";
    public const int MaxChunkSize = 4 * 1024 * 1024;

    /// <summary>Upper bound for a zstd frame holding <paramref name="length"/> bytes.</summary>
    internal static long MaxCompressedLength(int length) => ChunkCodec.MaxCompressedLength(length);

    public const long MaxChunkTableSize = 512L * 1024 * 1024;

    /// <summary>A version is one manifest path segment: no '/', no '..', not empty (it names the CDN directory).</summary>
    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrEmpty(version) && !version.Contains('/') && ManifestPath.IsValid(version, out _);

    /// <summary>
    /// Largest chunk a file may use: <paramref name="chunkingMaxSize"/> for plain files (FastCDC output), and
    /// <see cref="MaxChunkSize"/> for files with a container <paramref name="format"/>, whose provider may emit
    /// format-aligned chunks larger than the FastCDC maximum.
    /// </summary>
    public static int MaxChunkLength(string? format, int chunkingMaxSize) =>
        format is null ? chunkingMaxSize : MaxChunkSize;

    private static bool IsLowerHex64(string? s)
    {
        if (s is null || s.Length != 64) return false;
        foreach (var ch in s)
            if (!(ch is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    public static void Validate(ReleaseManifest manifest)
    {
        // Hostile JSON can leave "required" members null; report them as invalid, not NullReferenceException.
        if (manifest is null) throw new InvalidReleaseException("Manifest is null.");
        if (manifest.Version is null) throw new InvalidReleaseException("Manifest version is missing.");
        if (manifest.Chunking is null) throw new InvalidReleaseException("Manifest chunking is missing.");
        if (manifest.ChunkTable is null) throw new InvalidReleaseException("Manifest chunkTable is missing.");
        if (manifest.Bundles is null) throw new InvalidReleaseException("Manifest bundles is missing.");
        if (manifest.Files is null) throw new InvalidReleaseException("Manifest files is missing.");
        if (manifest.Managed is null) throw new InvalidReleaseException("Manifest managed is null.");
        foreach (var b in manifest.Bundles)
            if (b is null || b.Path is null) throw new InvalidReleaseException("Manifest has a null bundle or bundle path.");
        foreach (var f in manifest.Files)
        {
            if (f is null || f.Path is null) throw new InvalidReleaseException("Manifest has a null file or file path.");
            if (!IsLowerHex64(f.Sha256))
                throw new InvalidReleaseException($"File '{f.Path}' sha256 must be 64 lowercase hex characters.");
            if (f.BaseHash is not null && !IsLowerHex64(f.BaseHash))
                throw new InvalidReleaseException($"File '{f.Path}' baseHash must be 64 lowercase hex characters.");
            if (!Enum.IsDefined(f.Strategy))
                throw new InvalidReleaseException($"File '{f.Path}' has an undefined strategy.");
        }
        if (manifest.Chunking.Algorithm is null) throw new InvalidReleaseException("chunking.algorithm is missing.");
        if (manifest.ChunkTable.Path is null) throw new InvalidReleaseException("chunkTable.path is missing.");
        if (!IsLowerHex64(manifest.ChunkTable.Sha256))
            throw new InvalidReleaseException("chunkTable.sha256 must be 64 lowercase hex characters.");
        if (manifest.ChunkTable.Size <= 0 || manifest.ChunkTable.Size > MaxChunkTableSize)
            throw new InvalidReleaseException($"chunkTable.size must be in (0, {MaxChunkTableSize}].");

        if (manifest.ChunkTable.RawSize <= 0 || manifest.ChunkTable.RawSize > MaxChunkTableSize)
            throw new InvalidReleaseException($"chunkTable.rawSize must be in (0, {MaxChunkTableSize}].");

        if (manifest.SchemaVersion != ReleaseManifest.CurrentSchemaVersion)
            throw new InvalidReleaseException($"Unsupported schemaVersion {manifest.SchemaVersion} (expected {ReleaseManifest.CurrentSchemaVersion}).");

        if (!ReleaseFeatures.IsValid(manifest.Requires))
            throw new InvalidReleaseException("requires is not a valid list of feature names.");
        if (ReleaseFeatures.Missing(manifest.Requires) is { Count: > 0 } missing)
            throw new InvalidReleaseException($"The release requires features this version does not support: {string.Join(", ", missing)}.");

        var c = manifest.Chunking;
        if (c.Algorithm != ChunkingAlgorithm)
            throw new InvalidReleaseException($"Unknown chunking algorithm '{c.Algorithm}'.");
        if (c.MaxSize > MaxChunkSize)
            throw new InvalidReleaseException($"chunking.maxSize {c.MaxSize} exceeds {MaxChunkSize}.");
        try { c.ToOptions().Validate(); }
        catch (ArgumentException e) { throw new InvalidReleaseException($"Invalid chunking parameters: {e.Message}"); }

        if (!IsValidVersion(manifest.Version))
            throw new InvalidReleaseException($"Invalid version '{manifest.Version}'.");

        if (manifest.ChunkTable.Path != ReleaseLayout.ChunkTableFileName)
            throw new InvalidReleaseException($"chunkTable.path must be '{ReleaseLayout.ChunkTableFileName}'.");
        if (manifest.ChunkTable.ChunkCount < 0 || manifest.ChunkTable.Size < 0)
            throw new InvalidReleaseException("chunkTable has negative size or count.");

        // The release's own bundles are numbered in order; the others are named bundles of earlier releases, each once.
        var own = 0;
        var earlier = new HashSet<(string, string)>();
        for (var i = 0; i < manifest.Bundles.Count; i++)
        {
            var b = manifest.Bundles[i];
            if (b.Version is null)
            {
                if (b.Path != ReleaseLayout.BundlePath(own))
                    throw new InvalidReleaseException($"Bundle {i} path '{b.Path}' must be '{ReleaseLayout.BundlePath(own)}'.");
                own++;
            }
            else
            {
                if (!IsValidVersion(b.Version) || b.Version == manifest.Version)
                    throw new InvalidReleaseException($"Bundle {i} has an invalid version '{b.Version}'.");
                if (!ReleaseLayout.IsBundlePath(b.Path))
                    throw new InvalidReleaseException($"Bundle {i} has an invalid path '{b.Path}'.");
                if (!earlier.Add((b.Version, b.Path)))
                    throw new InvalidReleaseException($"Bundle {i} repeats '{b.Path}' of version '{b.Version}'.");
            }
            if (b.Size < 0) throw new InvalidReleaseException($"Bundle {i} has a negative size.");
        }

        try { ManifestPath.ValidateAll(manifest); }
        catch (UnsafeManifestPathException e) { throw new InvalidReleaseException(e.Message); }

        foreach (var f in manifest.Files)
            if (f.Size < 0) throw new InvalidReleaseException($"File '{f.Path}' has a negative size.");

        // In rules mode every listed file, Delete entries included, must be inside the managed set.
        var scope = ManagedScope.Create(manifest);
        if (scope.Mode == ManagedMode.Rules)
        {
            foreach (var f in manifest.Files)
            {
                if (!scope.Contains(f.Path))
                    throw new InvalidReleaseException(f.Strategy == UpdateStrategy.Delete
                        ? $"Delete entry '{f.Path}' is outside the managed rules."
                        : $"File '{f.Path}' is outside the managed rules.");
            }
        }
    }

    public static void Validate(ReleaseManifest manifest, ChunkTable table)
    {
        Validate(manifest);
        if (table.FileCount != manifest.Files.Count)
            throw new InvalidReleaseException($"Chunk table has {table.FileCount} file lists but manifest has {manifest.Files.Count} files.");

        var hashes = new HashSet<Hash256>(table.Chunks.Count);
        for (var i = 0; i < table.Chunks.Count; i++)
        {
            var ch = table.Chunks[i];
            if (ch.Transform != 0)
                throw new InvalidReleaseException($"Chunk {i} uses unsupported transform {ch.Transform}.");
            if (!hashes.Add(ch.Hash))
                throw new InvalidReleaseException($"Chunk {i} duplicates the hash of an earlier chunk.");
            if (ch.Bundle < 0 || ch.Bundle >= manifest.Bundles.Count)
                throw new InvalidReleaseException($"Chunk {i} references bundle {ch.Bundle} out of range.");
            // Absolute bound here; the per-file bound (chunking.maxSize for plain files) is checked below.
            if (ch.Length < 1 || ch.Length > MaxChunkSize)
                throw new InvalidReleaseException($"Chunk {i} length {ch.Length} is outside [1, {MaxChunkSize}].");
            if (ch.CompressedLength < 1 || ch.CompressedLength > MaxCompressedLength(ch.Length))
                throw new InvalidReleaseException($"Chunk {i} compressedLength {ch.CompressedLength} is out of bounds.");
            if (ch.Offset < 0 || ch.Offset > manifest.Bundles[ch.Bundle].Size - ch.CompressedLength)
                throw new InvalidReleaseException($"Chunk {i} extends beyond bundle {ch.Bundle}.");
        }

        for (var f = 0; f < manifest.Files.Count; f++)
        {
            var file = manifest.Files[f];
            var refs = table.GetFileChunks(f);
            if (file.Strategy == UpdateStrategy.Delete && refs.Length != 0)
                throw new InvalidReleaseException($"Delete entry '{file.Path}' must have no chunks.");
            var max = MaxChunkLength(file.Format, manifest.Chunking.MaxSize);
            long sum = 0;
            foreach (var r in refs)
            {
                var length = table.Chunks[r].Length;
                if (length > max)
                    throw new InvalidReleaseException($"File '{file.Path}' uses chunk {r} of {length} bytes, above its limit {max}.");
                sum += length;
            }
            if (sum != file.Size)
                throw new InvalidReleaseException($"File '{file.Path}' chunk lengths sum to {sum}, expected {file.Size}.");
        }
    }
}
