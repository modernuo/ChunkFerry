using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Internal;

namespace ChunkFerry.SDK.Release;

/// <summary>
/// Turns a directory tree into a release: <c>manifest.json.zst</c>, <c>chunks.bin.zst</c> and
/// <c>bundles/NNNN.cfb</c>, with chunks deduplicated across files and ordered by first use. Applies the managed set
/// (<see cref="ReleaseBuildOptions.Managed"/>) and emits tombstones for paths dropped since
/// <see cref="ReleaseBuildOptions.PreviousManifest"/>. A file that a registered <see cref="IFormatPlugin"/> detects
/// (from its path and first <see cref="FormatRegistry.HeadLength"/> bytes) is chunked by that plugin and records its
/// format id; every other file is chunked by the plain chunker. A detected file the plugin cannot read for a data
/// reason (<see cref="InvalidDataException"/>, <see cref="EndOfStreamException"/>, <see cref="FormatException"/> or
/// <see cref="OverflowException"/>) is built as a plain file with a <see cref="ReleaseBuildWarningCodes.FormatFallback"/>
/// warning; any other plugin exception is a bug and fails the build.
/// </summary>
public sealed class ReleaseBuilder
{
    // Chunks compressed at a time. The byte limit matters only for format plugins and large chunking sizes.
    private const int BatchSize = 256;
    private const long BatchBytes = 64L << 20;

    private static readonly GlobPattern StateDirectory = GlobPattern.Parse(".chunkferry/**");

    private readonly IChunker _chunker;
    private readonly FormatRegistry _formats;

    /// <param name="chunker">The plain chunker (must be <see cref="ReleaseValidator.ChunkingAlgorithm"/>).</param>
    /// <param name="formats">Format plugins tried on every listed file; null means none.</param>
    public ReleaseBuilder(IChunker chunker, FormatRegistry? formats = null)
    {
        _chunker = chunker ?? throw new ArgumentNullException(nameof(chunker));
        _formats = formats ?? FormatRegistry.Empty;
    }

    private sealed class FileWork
    {
        public required string RelativePath { get; init; }
        /// <summary>Null for a tombstone carried from the previous release (no source file).</summary>
        public required string? FullPath { get; init; }
        public long Size;
        public Hash256 Sha256;
        public UpdateStrategy Strategy;
        public bool IsOverride;
        public string? Format;
        public bool Executable;
        public List<ChunkBoundary> Chunks = [];
        public ReleaseBuildWarning? Warning;
    }

    public async Task<ReleaseBuildResult> BuildAsync(
        string sourceDirectory, string outputDirectory, string version, ReleaseBuildOptions options,
        IProgress<ReleaseBuildProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceDirectory);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(version) || version.Contains('/') || !ManifestPath.IsValid(version, out _))
            throw new ArgumentException($"Invalid version '{version}'.", nameof(version));
        options.Chunking.Validate();
        if (options.Chunking.MaxSize > ReleaseValidator.MaxChunkSize)
            throw new ArgumentException($"Chunking.MaxSize exceeds {ReleaseValidator.MaxChunkSize}.", nameof(options));
        if (_chunker.AlgorithmId != ReleaseValidator.ChunkingAlgorithm)
            throw new ArgumentException($"Chunker algorithm '{_chunker.AlgorithmId}' is not '{ReleaseValidator.ChunkingAlgorithm}'.");

        ArgumentNullException.ThrowIfNull(options.ExcludePatterns);
        ArgumentNullException.ThrowIfNull(options.StrategyOverrides);
        ArgumentNullException.ThrowIfNull(options.ExcludePaths);
        var excludes = options.ExcludePatterns.Select(p => ParsePattern(p, nameof(options.ExcludePatterns)))
            .Append(StateDirectory).ToList();
        var overrides = options.StrategyOverrides
            .Select(o => (Glob: ParsePattern(o.Pattern, nameof(options.StrategyOverrides)), o.Strategy)).ToList();
        ManagedScope scope;
        try
        {
            // Rules mode does not depend on the listed paths; exact mode is "everything listed", checked per path below.
            scope = ManagedScope.Create(options.Managed, []);
        }
        catch (InvalidReleaseException e)
        {
            throw new ArgumentException($"Invalid managed set: {e.Message}", nameof(options), e);
        }
        if (options.PreviousManifest is { Files: null })
            throw new ArgumentException("PreviousManifest has no files.", nameof(options));

        // Enumerate and validate before writing anything.
        progress?.Report(new(ReleaseBuildPhase.Scanning, 0, 0, 0, 0, null));
        var files = Enumerate(sourceDirectory, outputDirectory, excludes, options.ExcludePaths, scope);
        foreach (var f in files)
            (f.Strategy, f.IsOverride) = DetermineStrategy(f, overrides, scope);
        if (options.PreviousManifest is { } previous)
        {
            AddTombstones(files, previous, scope);
            CheckCaseCollisions(files.Select(f => f.RelativePath));
        }
        // Delete tombstones are never read, so they do not count toward the byte total.
        var totalBytes = files.Where(f => f.Strategy != UpdateStrategy.Delete).Sum(f => f.Size);

        var filesDone = 0;
        long bytesDone = 0;
        await Parallel.ForEachAsync(files,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrency), CancellationToken = ct },
            (f, token) =>
            {
                ProcessFile(f, options);
                var d = Interlocked.Increment(ref filesDone);
                var b = Interlocked.Add(ref bytesDone, f.Size);
                progress?.Report(new(ReleaseBuildPhase.Chunking, d, files.Count, b, totalBytes, f.RelativePath));
                return ValueTask.CompletedTask;
            });

        // Chunk indices are assigned by first use, in file order.
        var index = new Dictionary<Hash256, int>();
        var firstUse = new List<(int File, long Offset, int Length, Hash256 Hash)>();
        var fileChunks = new int[files.Count][];
        long rawBytes = 0;
        for (var fi = 0; fi < files.Count; fi++)
        {
            var f = files[fi];
            var refs = new int[f.Chunks.Count];
            for (var i = 0; i < refs.Length; i++)
            {
                var c = f.Chunks[i];
                var hash = new Hash256(c.Hash);
                if (!index.TryGetValue(hash, out var id))
                {
                    id = firstUse.Count;
                    index[hash] = id;
                    firstUse.Add((fi, c.Offset, c.Length, hash));
                }
                refs[i] = id;
                rawBytes += c.Length;
            }
            fileChunks[fi] = refs;
            f.Chunks = null!;
        }

        // Clear previous output, then compress and append in index order.
        Directory.CreateDirectory(outputDirectory);
        var bundlesDir = Path.Combine(outputDirectory, ReleaseLayout.BundlesDirectory);
        if (Directory.Exists(bundlesDir)) Directory.Delete(bundlesDir, true);
        foreach (var name in new[] { ReleaseLayout.ChunkTableFileName, ReleaseLayout.ManifestFileName })
        {
            var p = Path.Combine(outputDirectory, name);
            if (File.Exists(p)) File.Delete(p);
        }

        var records = new ChunkRecord[firstUse.Count];
        long uniqueRaw = 0;
        IReadOnlyList<BundleRef> bundles;
        using (var writer = new BundleWriter(bundlesDir, options.TargetBundleSize))
        {
            SafeFileHandle? handle = null;
            var handleFile = -1;
            try
            {
                var raw = new byte[BatchSize][];
                var frames = new byte[BatchSize][];
                for (int start = 0, count; start < firstUse.Count; start += count)
                {
                    ct.ThrowIfCancellationRequested();
                    count = 0;
                    for (long bytes = 0; count < BatchSize && start + count < firstUse.Count; count++)
                    {
                        bytes += firstUse[start + count].Length;
                        if (count > 0 && bytes > BatchBytes) break;
                    }
                    for (var k = 0; k < count; k++)
                    {
                        var u = firstUse[start + k];
                        if (handleFile != u.File)
                        {
                            handle?.Dispose();
                            handle = File.OpenHandle(files[u.File].FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
                            handleFile = u.File;
                        }
                        var buf = new byte[u.Length];
                        if (RandomAccess.Read(handle!, buf, u.Offset) != u.Length)
                            throw new IOException($"'{files[u.File].RelativePath}' changed while building (short read).");
                        raw[k] = buf;
                    }

                    Parallel.For(0, count,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrency), CancellationToken = ct },
                        k =>
                        {
                            var u = firstUse[start + k];
                            if (!new Hash256(SHA256.HashData(raw[k])).Equals(u.Hash))
                                throw new IOException($"'{files[u.File].RelativePath}' changed while building (chunk hash mismatch).");
                            frames[k] = ChunkCodec.Compress(raw[k], options.CompressionLevel);
                        });

                    for (var k = 0; k < count; k++)
                    {
                        var u = firstUse[start + k];
                        var (bundle, offset) = writer.Append(frames[k]);
                        records[start + k] = new ChunkRecord(u.Hash, bundle, offset, frames[k].Length, u.Length, 0);
                        uniqueRaw += u.Length;
                        raw[k] = null!;
                        frames[k] = null!;
                    }
                    progress?.Report(new(ReleaseBuildPhase.Compressing, filesDone, files.Count, uniqueRaw, rawBytes, null));
                }
            }
            finally { handle?.Dispose(); }
            bundles = writer.Complete();
        }
        var stored = bundles.Sum(b => b.Size);

        // chunks.bin.zst, then manifest.json.zst last (tmp + move).
        progress?.Report(new(ReleaseBuildPhase.Writing, filesDone, files.Count, bytesDone, totalBytes, null));
        var tablePath = Path.Combine(outputDirectory, ReleaseLayout.ChunkTableFileName);
        var (tableFile, tablePin) = ReleaseMetadata.EncodeChunkTable(records, fileChunks);
        await ReplaceFileAsync(tablePath, tableFile, ct);

        var manifest = new ReleaseManifest
        {
            SchemaVersion = ReleaseManifest.CurrentSchemaVersion,
            Version = version,
            BuildDate = options.BuildDate ?? DateTime.UtcNow,
            Chunking = ChunkingParameters.From(_chunker.AlgorithmId, options.Chunking),
            ChunkTable = tablePin,
            Bundles = bundles,
            Files = files.Select(f => new ReleaseFile
            {
                Path = f.RelativePath,
                Size = f.Size,
                Sha256 = f.Sha256.ToHexString(),
                Strategy = f.Strategy,
                Format = f.Format,
                IsStrategyOverride = f.IsOverride,
                Executable = f.Executable,
            }).ToList(),
            Managed = options.Managed,
            Metadata = options.Metadata,
        };
        ReleaseValidator.Validate(manifest);

        var manifestPath = Path.Combine(outputDirectory, ReleaseLayout.ManifestFileName);
        await ReplaceFileAsync(manifestPath, ReleaseMetadata.EncodeManifest(manifest), ct);

        progress?.Report(new(ReleaseBuildPhase.Complete, files.Count, files.Count, totalBytes, totalBytes, null));
        return new ReleaseBuildResult(manifest, records.Length, rawBytes, uniqueRaw, stored,
            files.Count(f => f.Strategy == UpdateStrategy.Delete))
        {
            Warnings = [.. files.Where(f => f.Warning is not null).Select(f => f.Warning!)],
        };
    }

    /// <summary>
    /// Turns the built release in <paramref name="releaseDirectory"/> into another version with the same content: a new name,
    /// and delete entries for the files of <paramref name="previous"/> it does not have. Rewrites manifest.json.zst (and the
    /// chunk table when it adds entries) and deletes the manifest's signature. Changes nothing when there is nothing to change.
    /// </summary>
    /// <param name="buildDate">The new version's date; null keeps the old one.</param>
    /// <param name="previous">The release the new version replaces; null adds no delete entries.</param>
    /// <returns>The manifest now in the folder.</returns>
    /// <exception cref="InvalidReleaseException">The release is invalid.</exception>
    /// <exception cref="InvalidOperationException">A file of one release is a folder in the other.</exception>
    public static async Task<ReleaseManifest> RewriteAsync(string releaseDirectory, string version, DateTime? buildDate,
        ReleaseManifest? previous, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(releaseDirectory);
        ArgumentException.ThrowIfNullOrEmpty(version);
        var manifestPath = Path.Combine(releaseDirectory, ReleaseLayout.ManifestFileName);
        var old = ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(manifestPath, ct));
        ReleaseValidator.Validate(old);

        var files = old.Files.Select(f => new FileWork { RelativePath = f.Path, FullPath = null }).ToList();
        if (previous is not null)
        {
            // Its own delete entries come last, as in a build: they must not stand in the way of a newer version's file.
            var deletes = old.Files.Where(f => f.Strategy == UpdateStrategy.Delete).ToList();
            files = old.Files.Except(deletes).Select(f => new FileWork { RelativePath = f.Path, FullPath = null }).ToList();
            AddTombstones(files, previous with { Files = [.. previous.Files, .. deletes] }, ManagedScope.Create(old.Managed, []));
        }
        var manifest = old with { Version = version, BuildDate = buildDate ?? old.BuildDate };
        if (files.Select(f => f.RelativePath).SequenceEqual(old.Files.Select(f => f.Path), StringComparer.Ordinal))
        {
            if (manifest == old) return old;
            ReleaseValidator.Validate(manifest);
        }
        else
        {
            var tablePath = Path.Combine(releaseDirectory, ReleaseLayout.ChunkTableFileName);
            var tableFile = await File.ReadAllBytesAsync(tablePath, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(tableFile)) != old.ChunkTable.Sha256)
                throw new InvalidReleaseException($"{ReleaseLayout.ChunkTableFileName} does not match the manifest.");
            var table = ReleaseMetadata.DecodeChunkTable(tableFile, old.ChunkTable, old.Files.Count);

            // The chunk lists are in file order, so they move with the files.
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < old.Files.Count; i++) index.Add(old.Files[i].Path, i);
            var entries = files.Select(f => index.TryGetValue(f.RelativePath, out var i)
                ? (File: old.Files[i], Chunks: table.GetFileChunks(i).ToArray())
                : (File: new ReleaseFile
                {
                    Path = f.RelativePath,
                    Size = 0,
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData([])),
                    Strategy = UpdateStrategy.Delete,
                }, Chunks: [])).ToList();
            var (newTable, pin) = ReleaseMetadata.EncodeChunkTable(table.Chunks, entries.Select(e => e.Chunks).ToList());
            manifest = manifest with { Files = entries.Select(e => e.File).ToList(), ChunkTable = pin };
            ReleaseValidator.Validate(manifest);
            await ReplaceFileAsync(tablePath, newTable, ct);
        }
        await ReplaceFileAsync(manifestPath, ReleaseMetadata.EncodeManifest(manifest), ct);
        File.Delete(manifestPath + SignatureEnvelope.SignatureSuffix);
        return manifest;
    }

    private static async Task ReplaceFileAsync(string path, byte[] data, CancellationToken ct)
    {
        await File.WriteAllBytesAsync(path + ".tmp", data, ct);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private void ProcessFile(FileWork f, ReleaseBuildOptions options)
    {
        if (f.Strategy == UpdateStrategy.Delete)
        {
            // A Delete entry is a tombstone: no content, so size 0 and the SHA-256 of nothing.
            f.Size = 0;
            f.Sha256 = new Hash256(SHA256.HashData([]));
            return;
        }
        long expected = 0;
        long length = 0;
        var plugin = Detect(f);
        if (SuppliedBoundaries(f, options) is { } supplied) plugin = supplied;
        f.Format = plugin?.FormatId;
        if (plugin is not null)
        {
            // Plugins may seek (e.g. a UOP index at the end), so they get a seekable stream
            // and the file hash comes from a separate sequential pass.
            try
            {
                using var fs = new FileStream(f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
                length = fs.Length;
                expected = CollectChunks(f, plugin.GetChunks(fs, options.Chunking), options);
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException or FormatException or OverflowException)
            {
                // A file that changed under the plugin (e.g. shrank, so a read hit its end) is a build failure, not a
                // format problem.
                if (new FileInfo(f.FullPath!).Length != length)
                    throw new IOException($"'{f.RelativePath}' changed while building.", e);
                // The owner's file is not what the plugin expects: build it plain rather than fail the release.
                f.Warning = new ReleaseBuildWarning(ReleaseBuildWarningCodes.FormatFallback,
                    $"'{f.RelativePath}' looks like {plugin.FormatId} but the plugin could not read it ({e.Message}); it was built as a plain file.",
                    f.RelativePath);
                f.Format = null;
                f.Chunks.Clear();
                plugin = null;
            }
        }
        if (plugin is not null)
        {
            using var hs = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var h = new Sha256ReadStream(hs, leaveOpen: true);
            f.Sha256 = h.FinishHash();
            if (h.BytesRead != length)
                throw new IOException($"'{f.RelativePath}' changed while building.");
        }
        else
        {
            using var fs = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var hashing = new Sha256ReadStream(fs, leaveOpen: true);
            expected = CollectChunks(f, _chunker.Chunk(hashing, options.Chunking), options);
            f.Sha256 = hashing.FinishHash();
            length = hashing.BytesRead;
        }
        if (expected != length)
            throw new InvalidOperationException(
                $"Chunk list for '{f.RelativePath}' covers {expected} of {length} bytes (chunks must tile the file).");
        f.Size = length;
    }

    /// <summary>The owner's boundaries for the file, or null. Wrong ones fail the build: the owner asked for them.</summary>
    private SuppliedPieces? SuppliedBoundaries(FileWork f, ReleaseBuildOptions options)
    {
        if (options.Boundaries is null) return null;
        var size = new FileInfo(f.FullPath!).Length;
        try
        {
            return options.Boundaries(f.RelativePath, size) is { Count: > 0 } starts
                ? new SuppliedPieces(ContentBoundaries.ToUnits(starts, size), _chunker)
                : null;
        }
        catch (InvalidDataException e)
        {
            throw new InvalidOperationException($"The boundaries of '{f.RelativePath}' are not usable: {e.Message}", e);
        }
    }

    private sealed class SuppliedPieces(IReadOnlyList<FormatUnit> units, IChunker chunker) : IFormatPlugin
    {
        public string FormatId => ContentBoundaries.FormatId;
        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => true;
        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options) => UnitTiler.Tile(file, units, options, chunker);
    }

    /// <summary>Reads the file's head once, for its <see cref="FileWork.Executable"/> flag and its format plugin.</summary>
    private IFormatPlugin? Detect(FileWork f)
    {
        Span<byte> head = stackalloc byte[Math.Max(FormatRegistry.HeadLength, ExecutableDetector.HeadLength)];
        var read = 0;
        using (var handle = File.OpenHandle(f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int n;
            while (read < head.Length && (n = RandomAccess.Read(handle, head[read..], read)) > 0)
                read += n;
        }
        f.Executable = ExecutableDetector.IsExecutable(head[..read]);
        return _formats.FormatIds.Count == 0 ? null
            : _formats.Detect(f.RelativePath, head[..Math.Min(read, FormatRegistry.HeadLength)]);
    }

    private static long CollectChunks(FileWork f, IEnumerable<ChunkBoundary> chunks, ReleaseBuildOptions options)
    {
        // Same cap as ReleaseValidator: format files may use larger, format-aligned chunks (up to MaxChunkSize).
        var max = ReleaseValidator.MaxChunkLength(f.Format, options.Chunking.MaxSize);
        long expected = 0;
        foreach (var c in chunks)
        {
            if (c.Offset != expected || c.Length < 1 || c.Length > max || c.Hash is null || c.Hash.Length != 32)
                throw new InvalidOperationException(
                    $"Chunk list for '{f.RelativePath}' is invalid at offset {expected} (chunks must tile the file, 1..{max} bytes each).");
            f.Chunks.Add(c);
            expected = c.End;
        }
        return expected;
    }

    private static List<FileWork> Enumerate(
        string sourceDirectory, string outputDirectory, List<GlobPattern> excludes, IReadOnlyList<string> excludePaths,
        ManagedScope scope)
    {
        var root = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Source directory not found: {root}");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var outRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory)) + Path.DirectorySeparatorChar;
        if ((Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar).StartsWith(outRoot, comparison))
            throw new ArgumentException($"The source directory '{root}' is the output directory or inside it.", nameof(sourceDirectory));
        // Compared by real path too, so that a link in the source cannot bring in an excluded file (such as a signing key).
        var real = new RealPath();
        var excludedPaths = excludePaths.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToList();
        var realExcluded = excludedPaths.Select(real.Resolve).ToList();
        bool IsExcluded(string path, List<string> excluded) => excluded.Any(x => path.Equals(x, comparison)
            || (path.Length > x.Length && path[x.Length] == Path.DirectorySeparatorChar && path.StartsWith(x, comparison)));

        var list = new List<FileWork>();
        foreach (var full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (full.StartsWith(outRoot, comparison)) continue;
            if (IsExcluded(full, excludedPaths)) continue;
            if (realExcluded.Count > 0 && IsExcluded(real.Resolve(full), realExcluded)) continue;
            var rel = Path.GetRelativePath(root, full);
            if (Path.DirectorySeparatorChar == '\\') rel = rel.Replace('\\', '/');
            if (excludes.Any(g => g.IsMatch(rel))) continue;
            // Rules mode: files outside the managed set are never listed (and their names need not be portable).
            if (scope.Mode == ManagedMode.Rules && !scope.Contains(rel)) continue;
            list.Add(new FileWork { RelativePath = rel, FullPath = full });
        }
        list.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));

        var invalid = list.Where(f => !ManifestPath.IsValid(f.RelativePath, out _)).ToList();
        if (invalid.Count > 0)
        {
            var details = invalid.Take(10).Select(f =>
            {
                ManifestPath.IsValid(f.RelativePath, out var reason);
                return $"'{f.RelativePath}' ({reason})";
            });
            throw new InvalidOperationException(
                $"{invalid.Count} file(s) have names that are not portable manifest paths: {string.Join(", ", details)}");
        }

        CheckCaseCollisions(list.Select(f => f.RelativePath));

        foreach (var f in list) f.Size = new FileInfo(f.FullPath).Length;
        return list;
    }

    /// <summary>Throws if two paths differ only by case or Unicode normalization (Windows or macOS installs cannot hold both).</summary>
    internal static void CheckCaseCollisions(IEnumerable<string> relativePaths)
    {
        foreach (var group in relativePaths.GroupBy(p => p, ManifestPath.PortableComparer).Where(g => g.Count() > 1))
        {
            var names = string.Join(" and ", group.Select(p => $"'{p}'"));
            throw new InvalidOperationException(group.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                ? $"Case-insensitive path collision (Windows installs cannot hold both): {names}"
                : $"Path collision (macOS installs cannot hold both, because the names differ only in how their accents are encoded in Unicode; rename one): {names}");
        }
    }

    /// <summary>
    /// Every path the previous release listed (live files and its own tombstones) that is not listed in this one
    /// becomes a tombstone, unless it has left the managed scope (it then belongs to the player). Keeps Ordinal order.
    /// </summary>
    /// <remarks>
    /// A path cannot be a file and a directory in one manifest (<see cref="ManifestPath.ValidateAll"/>, tombstones
    /// included), so changing between the two needs two releases: one that drops the old path, whose tombstone deletes
    /// the file(s), then one that adds the new layout. A previous live file colliding with the new layout therefore
    /// fails the build; a previous tombstone colliding with it is dropped (the release in between deleted it).
    /// <list type="bullet">
    /// <item>File → directory (<c>a</c> → <c>a/x</c>): the middle release deletes <c>a</c>. A client that skips it still
    /// has <c>a</c>; the engine deletes it as a blocking parent when it was managed by the previous install (deletes are
    /// committed before moves), and refuses with <see cref="Planning.InstallPathConflictException"/> otherwise.</item>
    /// <item>Directory → file (<c>a/x</c> → <c>a</c>): the middle release deletes <c>a/x</c> and the commit prunes the
    /// directories that leaves empty; an empty directory left at <c>a</c> anyway is removed before the move. A client
    /// that skips the middle release still has <c>a/x</c>; the engine deletes every file under <c>a</c> (and the commit
    /// prunes the directories) when all of them were managed by the previous install, and refuses with
    /// <see cref="Planning.InstallPathConflictException"/> when any is the player's or the tree holds a link.</item>
    /// </list>
    /// </remarks>
    /// <exception cref="InvalidOperationException">A previous live file collides with the new layout.</exception>
    private static void AddTombstones(List<FileWork> files, ReleaseManifest previous, ManagedScope scope)
    {
        // A path respelled in case or Unicode form gets no tombstone: it could delete the new file. The client removes the
        // old spelling where the disk holds both.
        var listed = new HashSet<string>(files.Select(f => f.RelativePath), ManifestPath.PortableComparer);
        var directories = new Dictionary<string, string>(ManifestPath.PortableComparer);
        foreach (var f in files)
            foreach (var dir in ParentDirectories(f.RelativePath))
                directories.TryAdd(dir, f.RelativePath);
        var added = false;
        foreach (var old in previous.Files)
        {
            var path = old?.Path ?? throw new ArgumentException("PreviousManifest lists a file without a path.", "options");
            if (!ManifestPath.IsValid(path, out var reason))
                throw new ArgumentException($"PreviousManifest lists an invalid path '{path}' ({reason}).", "options");
            if (StateDirectory.IsMatch(path) || listed.Contains(path)) continue;
            if (scope.Mode == ManagedMode.Rules && !scope.Contains(path)) continue;
            var conflict = directories.TryGetValue(path, out var child) ? child
                : ParentDirectories(path).FirstOrDefault(listed.Contains);
            if (conflict is not null)
            {
                if (old.Strategy == UpdateStrategy.Delete) continue;
                throw new InvalidOperationException(
                    $"'{path}' (a file in the previous release) and '{conflict}' cannot both be listed: one is a directory of " +
                    $"the other. Changing between a file and a directory needs two releases: first publish one without " +
                    $"'{path}' and '{conflict}' (its tombstone deletes '{path}'), then add '{conflict}'.");
            }
            listed.Add(path);
            files.Add(new FileWork { RelativePath = path, FullPath = null, Strategy = UpdateStrategy.Delete });
            added = true;
        }
        if (added) files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
    }

    private static IEnumerable<string> ParentDirectories(string path)
    {
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            yield return path[..i];
    }

    private static (UpdateStrategy Strategy, bool IsOverride) DetermineStrategy(
        FileWork f, List<(GlobPattern Glob, UpdateStrategy Strategy)> overrides, ManagedScope scope)
    {
        foreach (var (glob, strategy) in overrides)
            if (glob.IsMatch(f.RelativePath)) return (strategy, true);
        if (scope.DecidingRule(f.RelativePath)?.Strategy is { } ruleStrategy)
            return (ruleStrategy, false);
        return (UpdateStrategy.Delta, false);
    }

    private static GlobPattern ParsePattern(string pattern, string optionName) =>
        GlobPattern.TryParse(pattern, out var glob, out var error)
            ? glob!
            : throw new ArgumentException($"{optionName}: invalid pattern '{pattern}': {error}.", "options");
}
