using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using PatchSync.Common.Hashing;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Index;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Install;
using PatchSync.SDK.Internal;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using FaultPoints = PatchSync.SDK.Engine.FaultPoints;
using IPatchFaultHook = PatchSync.SDK.Engine.IPatchFaultHook;

namespace PatchSync.SDK.Staging;

/// <summary>
/// The resumable staging area <c>.patchsync/staging/</c> for one release:
/// <list type="bullet">
/// <item><c>staging.json</c>: <c>{manifestSha256, version}</c>. Missing, corrupt or for another manifest → the
/// directory is wiped on open.</item>
/// <item><c>f{fileIndex:D6}.part</c>: one per staged file, preallocated to its final size and filled slot by slot
/// (slot <c>i</c> = entry <c>i</c> of the file's chunk list).</item>
/// <item><c>slots.log</c>: append-only 8-byte records <c>(fileIndex u32 LE, slotIndex u32 LE)</c>, appended at
/// checkpoints only after the dirty <c>.part</c> files were flushed to disk. A record is a claim, not a proof: on
/// open every claimed slot is re-hashed and only matching slots count; a torn tail is ignored.</item>
/// </list>
/// Every byte written to a <c>.part</c> comes from a SHA-256-verified chunk (fetched chunks are verified by the
/// fetcher, local copies are re-hashed here). The caller holds the install lock. <see cref="WriteSlotAsync"/> and
/// the sink may run concurrently; the other members are called between phases.
/// </summary>
internal sealed class StagingArea : IAsyncDisposable
{
    private const string MarkerFileName = "staging.json";
    private const string LogFileName = "slots.log";
    private const int RecordSize = 8;
    private const int MaxMarkerBytes = 64 * 1024;

    private readonly string _dir;
    private readonly LoadedRelease _release;
    private readonly StagedHandleCache _handles = new();
    private readonly ConcurrentDictionary<int, long[]> _layouts = new();
    private readonly SafeFileHandle _log;
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);

    private readonly Lock _gate = new();
    private List<SlotRecord> _pending = [];
    private readonly HashSet<int> _dirty = [];
    private long _pendingBytes;
    private long _lastCheckpoint = Stopwatch.GetTimestamp();

    private long _logLength; // record-aligned; guarded by _checkpointGate
    private int _disposed;

    private StagingArea(string dir, LoadedRelease release, SafeFileHandle log, long logLength, IPatchFaultHook? hook)
    {
        _dir = dir;
        _release = release;
        _log = log;
        _logLength = logLength;
        Hook = hook;
    }

    internal IPatchFaultHook? Hook { get; }

    /// <summary>Pending claimed bytes that trigger a checkpoint from the sink or local copy (16 MiB).</summary>
    internal long CheckpointBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>Time since the last checkpoint that triggers one from the sink or local copy (2 s).</summary>
    internal TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Opens (creating if needed) the staging area for <paramref name="release"/>. When <c>staging.json</c> is
    /// missing, corrupt or names another manifest, the whole staging directory is wiped first. Internal: it changes
    /// the install, so only the engine calls it, under the install lock.
    /// </summary>
    internal static Task<StagingArea> OpenAsync(string installRoot, LoadedRelease release, CancellationToken ct) =>
        OpenAsync(installRoot, release, null, ct);

    internal static async Task<StagingArea> OpenAsync(string installRoot, LoadedRelease release, IPatchFaultHook? hook, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(release);
        var dir = StagingDirectory(installRoot);
        ct.ThrowIfCancellationRequested();

        var marker = Directory.Exists(dir) ? await ReadMarkerAsync(dir, ct).ConfigureAwait(false) : null;
        if (marker is null || !string.Equals(marker.ManifestSha256, release.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
            await WriteMarkerAsync(dir, new StagingMarker(release.ManifestSha256, release.Manifest.Version), ct).ConfigureAwait(false);
        }

        var log = File.OpenHandle(Path.Combine(dir, LogFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var length = RandomAccess.GetLength(log);
        // A torn tail is never read and the next append overwrites it, so records stay aligned.
        return new StagingArea(dir, release, log, length - length % RecordSize, hook);
    }

    /// <summary>
    /// Read-only snapshot for scans: never creates, wipes or writes anything under <c>.patchsync/</c>. Absent,
    /// corrupt, foreign or unreadable staging gives <see cref="StagingSnapshot.Empty"/>, and an interrupted run's
    /// staging survives.
    /// </summary>
    public static async Task<StagingSnapshot> ReadSnapshotAsync(string installRoot, LoadedRelease release, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(release);
        var dir = StagingDirectory(installRoot);
        if (!Directory.Exists(dir)) return StagingSnapshot.Empty;
        var marker = await ReadMarkerAsync(dir, ct).ConfigureAwait(false);
        if (marker is null || !string.Equals(marker.ManifestSha256, release.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            return StagingSnapshot.Empty;

        try
        {
            using var log = File.OpenHandle(Path.Combine(dir, LogFileName), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = RandomAccess.GetLength(log);
            var (claims, _) = await ReadClaimsAsync(log, length - length % RecordSize, release.Chunks, ct).ConfigureAwait(false);
            var (snapshot, _) = await VerifyClaimsAsync(dir, release.Chunks, claims, ct).ConfigureAwait(false);
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A scan is an estimate: staging that cannot be read (in use, permissions) counts as nothing staged.
            return StagingSnapshot.Empty;
        }
    }

    /// <summary>
    /// Re-hashes every slot claimed in <c>slots.log</c> and returns the ones whose bytes match. The log is then
    /// rewritten to hold exactly those claims (dropping failed, duplicate, out-of-range and torn records).
    /// </summary>
    public async Task<StagingSnapshot> VerifyExistingAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        await _checkpointGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (claims, records) = await ReadClaimsAsync(_log, _logLength, _release.Chunks, ct).ConfigureAwait(false);
            var (snapshot, verified) = await VerifyClaimsAsync(_dir, _release.Chunks, claims, ct).ConfigureAwait(false);
            if (verified.Count != records || _logLength != RandomAccess.GetLength(_log))
            {
                // Rewritten in place: a crash mid-way leaves a mix of old and new records, all of which are re-hashed anyway.
                var bytes = Encode(verified);
                RandomAccess.Write(_log, bytes, 0);
                RandomAccess.SetLength(_log, bytes.Length);
                RandomAccess.FlushToDisk(_log);
                _logLength = bytes.Length;
            }
            return snapshot;
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    /// <summary>
    /// Creates each staged file's <c>.part</c> (preallocated) or sets its length to the final size, keeping the
    /// bytes already there, and deletes every <c>.part</c> the plan does not stage.
    /// </summary>
    public Task PrepareAsync(PatchPlan plan, CancellationToken ct)
    {
        ThrowIfDisposed();
        CheckPlan(plan);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Staged)
        {
            ct.ThrowIfCancellationRequested();
            var path = GetStagedPath(file.FileIndex);
            wanted.Add(Path.GetFileName(path));
            var size = file.File.Size;
            if (File.Exists(path))
            {
                if (new FileInfo(path).Length == size) continue;
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                RandomAccess.SetLength(handle, size);
            }
            else
            {
                using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.None, preallocationSize: size);
                RandomAccess.SetLength(handle, size);
            }
        }

        foreach (var path in Directory.EnumerateFiles(_dir, "f*.part"))
        {
            if (wanted.Contains(Path.GetFileName(path))) continue;
            _handles.Close(path);
            File.Delete(path);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Unix only: gives each <c>.part</c> the permissions of the file it will replace, since the commit renames it over
    /// that file. Done before the slots are written, so the checkpoints that make the bytes durable cover the mode too.
    /// </summary>
    /// <remarks>Setuid, setgid and sticky are dropped (the content changes); the owner always keeps read and write.</remarks>
    public void CopyTargetModes(PatchPlan plan, string installRoot, IList<PatchWarning> warnings)
    {
        ThrowIfDisposed();
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode permissions = (UnixFileMode)0b111_111_111;
        foreach (var file in plan.Staged)
        {
            var target = ManifestPath.Resolve(installRoot, file.File.Path);
            if (!File.Exists(target) || InstallPathGuard.IsLink(target)) continue;
            try
            {
                var mode = (File.GetUnixFileMode(target) & permissions) | UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var staged = GetStagedPath(file.FileIndex);
                if (File.GetUnixFileMode(staged) != mode) File.SetUnixFileMode(staged, mode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // E.g. a filesystem without Unix permissions: not a reason to refuse the update.
                warnings.Add(new PatchWarning(file.File.Path, $"Could not keep the file's permissions: {ex.Message}"));
            }
        }
    }

    /// <summary>
    /// Writes the bytes of one slot (a verified chunk) and records a pending claim, made durable by the next
    /// checkpoint. Thread-safe. <paramref name="offset"/> and the data length must match the slot's chunk-list entry.
    /// </summary>
    public async ValueTask WriteSlotAsync(int fileIndex, int slotIndex, long offset, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        ThrowIfDisposed();
        var offsets = Layout(fileIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(slotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slotIndex, offsets.Length - 1);
        if (offset != offsets[slotIndex])
            throw new ArgumentException($"Slot {slotIndex} of file {fileIndex} starts at {offsets[slotIndex]}, not {offset}.", nameof(offset));
        if (data.Length != offsets[slotIndex + 1] - offsets[slotIndex])
            throw new ArgumentException($"Slot {slotIndex} of file {fileIndex} is {offsets[slotIndex + 1] - offsets[slotIndex]} bytes, not {data.Length}.", nameof(data));

        using (var lease = _handles.Rent(GetStagedPath(fileIndex)))
            await RandomAccess.WriteAsync(lease.Handle, data, offset, ct).ConfigureAwait(false);

        lock (_gate)
        {
            _pending.Add(new SlotRecord(fileIndex, slotIndex));
            _dirty.Add(fileIndex);
            _pendingBytes += data.Length;
        }
    }

    /// <summary>
    /// Copies every <see cref="SlotSource.Local"/> slot of the plan from its local file, re-hashing the bytes it
    /// reads. A slot whose bytes no longer match (the file changed after indexing) or whose file vanished or cannot
    /// be read is not written and is returned for <see cref="PatchPlanner.Replan"/>.
    /// </summary>
    public async Task<IReadOnlyList<(int FileIndex, int SlotIndex)>> CopyLocalSlotsAsync(
        PatchPlan plan, LocalChunkIndex local, int maxConcurrency, CancellationToken ct)
    {
        ThrowIfDisposed();
        CheckPlan(plan);
        ArgumentNullException.ThrowIfNull(local);

        var groups = plan.Staged
            .SelectMany(f => f.Slots.Select((slot, i) => new LocalWork(f.FileIndex, i, slot)))
            .Where(w => w.Slot.Source == SlotSource.Local)
            .GroupBy(w => w.Slot.Local.FileId)
            .Select(g => (FileId: g.Key, Items: g.OrderBy(w => w.Slot.Local.Offset).ToArray()))
            .ToArray();

        var demoted = new ConcurrentBag<(int FileIndex, int SlotIndex)>();
        await Parallel.ForEachAsync(groups,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxConcurrency), CancellationToken = ct },
            (group, token) => new ValueTask(CopyFromSourceAsync(plan, local, group.FileId, group.Items, demoted, token)))
            .ConfigureAwait(false);

        return demoted.OrderBy(d => d.FileIndex).ThenBy(d => d.SlotIndex).ToList();
    }

    private async Task CopyFromSourceAsync(PatchPlan plan, LocalChunkIndex local, int fileId, LocalWork[] items,
        ConcurrentBag<(int, int)> demoted, CancellationToken ct)
    {
        if ((uint)fileId >= (uint)local.Files.Count)
            throw new ArgumentException($"Local file {fileId} is not in the index.", nameof(local));

        SafeFileHandle source;
        try
        {
            source = File.OpenHandle(local.Files[fileId].FullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var w in items) demoted.Add((w.FileIndex, w.SlotIndex));
            return;
        }

        using (source)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(items.Max(w => w.Slot.Length));
            try
            {
                foreach (var w in items)
                {
                    ct.ThrowIfCancellationRequested();
                    var record = plan.Release.Chunks.Chunks[w.Slot.ChunkIndex];
                    var data = buffer.AsMemory(0, w.Slot.Length);
                    bool matches;
                    try
                    {
                        matches = record.Length == w.Slot.Length
                            && await ReadFullyAsync(source, data, w.Slot.Local.Offset, ct).ConfigureAwait(false) == data.Length
                            && HashMatches(data.Span, record.Hash);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        matches = false; // read side only; write failures (disk full) propagate below
                    }

                    if (!matches)
                    {
                        demoted.Add((w.FileIndex, w.SlotIndex));
                        continue;
                    }

                    await WriteSlotAsync(w.FileIndex, w.SlotIndex, w.Slot.TargetOffset, data, ct).ConfigureAwait(false);
                    Hook?.At(FaultPoints.LocalCopied);
                    await MaybeCheckpointAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Makes the pending claims durable: <see cref="RandomAccess.FlushToDisk"/> every dirty <c>.part</c>, append
    /// the pending records to <c>slots.log</c>, then flush the log. On failure the claims stay pending.
    /// </summary>
    public async Task CheckpointAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        await _checkpointGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CheckpointCore();
        }
        finally
        {
            _checkpointGate.Release();
        }
        Hook?.At(FaultPoints.Checkpoint);
    }

    /// <summary>Checkpoints when 16 MiB of claims are pending or 2 s have passed; skips if one is already running.</summary>
    internal ValueTask MaybeCheckpointAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_pending.Count == 0) return ValueTask.CompletedTask;
            if (_pendingBytes < CheckpointBytes && Stopwatch.GetElapsedTime(_lastCheckpoint) < CheckpointInterval)
                return ValueTask.CompletedTask;
        }
        if (!_checkpointGate.Wait(0)) return ValueTask.CompletedTask;
        try
        {
            CheckpointCore();
        }
        finally
        {
            _checkpointGate.Release();
        }
        Hook?.At(FaultPoints.Checkpoint);
        return ValueTask.CompletedTask;
    }

    /// <summary>Caller holds <see cref="_checkpointGate"/>.</summary>
    private void CheckpointCore()
    {
        List<SlotRecord> records;
        int[] dirty;
        long bytes;
        lock (_gate)
        {
            records = _pending;
            _pending = [];
            dirty = [.. _dirty];
            _dirty.Clear();
            bytes = _pendingBytes;
            _pendingBytes = 0;
            _lastCheckpoint = Stopwatch.GetTimestamp();
        }

        try
        {
            // Every record taken here was added after its write completed, and its file is in this dirty set.
            foreach (var fileIndex in dirty)
            {
                using var lease = _handles.Rent(GetStagedPath(fileIndex));
                RandomAccess.FlushToDisk(lease.Handle);
            }

            if (records.Count > 0)
            {
                var buffer = Encode(records);
                // Positional at the last good aligned length: a failed (torn) append is overwritten by the next one.
                RandomAccess.Write(_log, buffer, _logLength);
                RandomAccess.FlushToDisk(_log);
                _logLength += buffer.Length;
            }
        }
        catch
        {
            lock (_gate)
            {
                _pending.InsertRange(0, records);
                _dirty.UnionWith(dirty);
                _pendingBytes += bytes;
            }
            throw;
        }
    }

    /// <summary>Hashes the whole <c>.part</c> and compares it with the file's SHA-256 (and size).</summary>
    public async Task<bool> VerifyFileAsync(FilePlan file, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(file);
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(GetStagedPath(file.FileIndex), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        using (handle)
        {
            var size = file.File.Size;
            if (RandomAccess.GetLength(handle) != size) return false;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                long position = 0;
                while (position < size)
                {
                    var want = (int)Math.Min(buffer.Length, size - position);
                    var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, want), position, ct).ConfigureAwait(false);
                    if (read == 0) return false;
                    sha.AppendData(buffer, 0, read);
                    position += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return new Hash256(sha.GetHashAndReset()) == Hash256.FromHexString(file.File.Sha256);
        }
    }

    /// <summary>
    /// Distrusts everything staged for a file (after it failed <see cref="VerifyFileAsync"/>): drops its pending
    /// claims and zero-fills its <c>.part</c> in place (truncated to 0, then set back to the final size), so claims
    /// already in the log no longer verify. Not concurrent with writes to that file.
    /// </summary>
    public void InvalidateFile(int fileIndex)
    {
        ThrowIfDisposed();
        var offsets = Layout(fileIndex);
        var size = offsets[^1];
        lock (_gate)
        {
            foreach (var r in _pending)
            {
                if (r.FileIndex == fileIndex) _pendingBytes -= offsets[r.SlotIndex + 1] - offsets[r.SlotIndex];
            }
            _pending.RemoveAll(r => r.FileIndex == fileIndex);
            _dirty.Remove(fileIndex);
        }

        // In place: no window in which the .part is missing, and no CreateNew race with a leftover file.
        var path = GetStagedPath(fileIndex);
        _handles.Close(path);
        using var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        RandomAccess.SetLength(handle, 0);
        RandomAccess.SetLength(handle, size);
    }

    /// <summary>Full path of the <c>.part</c> for file <paramref name="fileIndex"/>.</summary>
    public string GetStagedPath(int fileIndex) => Path.Combine(_dir, PartName(fileIndex));

    /// <summary>Install-root-relative path of the <c>.part</c>, e.g. <c>.patchsync/staging/f000012.part</c>.</summary>
    public string GetStagedRelativePath(int fileIndex) => $"{InstallLayout.StateDirectory}/staging/{PartName(fileIndex)}";

    /// <summary>Bytes already allocated for a staged file: its <c>.part</c> length, at most <paramref name="size"/>.</summary>
    internal long GetAllocatedBytes(int fileIndex, long size)
    {
        var info = new FileInfo(GetStagedPath(fileIndex));
        return info.Exists ? Math.Clamp(info.Length, 0, size) : 0;
    }

    /// <summary>Closes all handles and deletes the staging directory. The area cannot be used afterwards.</summary>
    public Task DeleteAllAsync()
    {
        Close();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>Closes all handles. Pending (un-checkpointed) claims are dropped, as in a crash.</summary>
    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _handles.Dispose();
        _log.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void CheckPlan(PatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!string.Equals(plan.Release.ManifestSha256, _release.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The plan is for another release than this staging area.", nameof(plan));
    }

    private long[] Layout(int fileIndex)
    {
        if ((uint)fileIndex >= (uint)_release.Chunks.FileCount)
            throw new ArgumentOutOfRangeException(nameof(fileIndex), fileIndex, "No such file in the release.");
        return _layouts.GetOrAdd(fileIndex, static (i, chunks) => SlotOffsets(chunks, i), _release.Chunks);
    }

    private static string PartName(int fileIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileIndex);
        return $"f{fileIndex:D6}.part";
    }

    private static string StagingDirectory(string installRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        return Path.GetFullPath(InstallLayout.StagingDir(Path.GetFullPath(installRoot)));
    }

    /// <summary>Slot start offsets of a file plus its total size at the end (length = slot count + 1).</summary>
    private static long[] SlotOffsets(ChunkTable chunks, int fileIndex)
    {
        var refs = chunks.GetFileChunks(fileIndex);
        var offsets = new long[refs.Length + 1];
        for (int i = 0; i < refs.Length; i++)
            offsets[i + 1] = offsets[i] + chunks.Chunks[refs[i]].Length;
        return offsets;
    }

    private static byte[] Encode(IReadOnlyList<SlotRecord> records)
    {
        var buffer = new byte[records.Count * RecordSize];
        for (int i = 0; i < records.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(i * RecordSize), (uint)records[i].FileIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(i * RecordSize + 4), (uint)records[i].SlotIndex);
        }
        return buffer;
    }

    /// <summary>
    /// Streams the log's first <paramref name="length"/> bytes (record-aligned). Records naming a file or slot the
    /// release does not have are dropped, so the claim set is bounded by the release's chunk lists.
    /// </summary>
    private static async Task<(Dictionary<int, SortedSet<int>> Claims, long Records)> ReadClaimsAsync(
        SafeFileHandle log, long length, ChunkTable chunks, CancellationToken ct)
    {
        var claims = new Dictionary<int, SortedSet<int>>();
        var slotCounts = new Dictionary<int, int>();
        var buffer = new byte[64 * 1024];
        long position = 0;
        while (position < length)
        {
            var want = (int)Math.Min(buffer.Length, length - position);
            var read = await ReadFullyAsync(log, buffer.AsMemory(0, want), position, ct).ConfigureAwait(false);
            read -= read % RecordSize;
            if (read == 0) break;
            for (int i = 0; i < read; i += RecordSize)
            {
                var file = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i));
                var slot = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i + 4));
                if (file >= (uint)chunks.FileCount) continue;
                if (!slotCounts.TryGetValue((int)file, out var count))
                    slotCounts[(int)file] = count = chunks.GetFileChunks((int)file).Length;
                if (slot >= (uint)count) continue;
                if (!claims.TryGetValue((int)file, out var set)) claims[(int)file] = set = [];
                set.Add((int)slot);
            }
            position += read;
        }
        return (claims, position / RecordSize);
    }

    /// <summary>Re-hashes every claimed slot in its <c>.part</c>; returns the verified ones as a snapshot and as records.</summary>
    private static async Task<(StagingSnapshot Snapshot, List<SlotRecord> Verified)> VerifyClaimsAsync(
        string dir, ChunkTable chunks, Dictionary<int, SortedSet<int>> claims, CancellationToken ct)
    {
        var results = new ConcurrentDictionary<int, (BitArray Bits, long Bytes)>();
        await Parallel.ForEachAsync(claims,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
            async (claim, token) =>
            {
                var result = await VerifyFileClaimsAsync(Path.Combine(dir, PartName(claim.Key)), chunks, claim.Key, claim.Value, token)
                    .ConfigureAwait(false);
                if (result.Bytes > 0) results[claim.Key] = result;
            }).ConfigureAwait(false);

        var verified = new List<SlotRecord>();
        foreach (var (file, (bits, _)) in results.OrderBy(r => r.Key))
        {
            for (int s = 0; s < bits.Length; s++)
            {
                if (bits[s]) verified.Add(new SlotRecord(file, s));
            }
        }
        var snapshot = new StagingSnapshot(results.ToDictionary(r => r.Key, r => r.Value.Bits))
        {
            VerifiedBytes = results.Values.Sum(r => r.Bytes),
        };
        return (snapshot, verified);
    }

    private static async Task<(BitArray Bits, long Bytes)> VerifyFileClaimsAsync(
        string partPath, ChunkTable chunks, int fileIndex, SortedSet<int> slots, CancellationToken ct)
    {
        var offsets = SlotOffsets(chunks, fileIndex);
        var refs = chunks.GetFileChunks(fileIndex).ToArray();
        var bits = new BitArray(refs.Length);
        long bytes = 0;

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (bits, 0);
        }

        using (handle)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(slots.Max(s => chunks.Chunks[refs[s]].Length));
            try
            {
                foreach (var slot in slots)
                {
                    var record = chunks.Chunks[refs[slot]];
                    var data = buffer.AsMemory(0, record.Length);
                    var read = await ReadFullyAsync(handle, data, offsets[slot], ct).ConfigureAwait(false);
                    if (read == record.Length && HashMatches(data.Span, record.Hash))
                    {
                        bits[slot] = true;
                        bytes += record.Length;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        return (bits, bytes);
    }

    private static bool HashMatches(ReadOnlySpan<byte> data, Hash256 expected)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return new Hash256(hash) == expected;
    }

    /// <summary>Reads until <paramref name="buffer"/> is full or end of file; returns the bytes read.</summary>
    private static async ValueTask<int> ReadFullyAsync(SafeFileHandle handle, Memory<byte> buffer, long offset, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer[total..], offset + total, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static async Task<StagingMarker?> ReadMarkerAsync(string dir, CancellationToken ct)
    {
        var path = Path.Combine(dir, MarkerFileName);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxMarkerBytes) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var marker = JsonSerializer.Deserialize(bytes, StagingJsonContext.Default.StagingMarker);
            return marker is { ManifestSha256.Length: > 0 } ? marker : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone, in use or not readable: treated like a missing marker (OpenAsync then rebuilds staging).
            return null;
        }
    }

    private static async Task WriteMarkerAsync(string dir, StagingMarker marker, CancellationToken ct)
    {
        var path = Path.Combine(dir, MarkerFileName);
        var tmp = path + ".tmp";
        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        {
            await JsonSerializer.SerializeAsync(stream, marker, StagingJsonContext.Default.StagingMarker, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
        DirectorySync.Flush(dir);
    }

    private readonly record struct SlotRecord(int FileIndex, int SlotIndex);

    private readonly record struct LocalWork(int FileIndex, int SlotIndex, Slot Slot);
}

internal sealed record StagingMarker(string ManifestSha256, string Version);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(StagingMarker))]
internal sealed partial class StagingJsonContext : JsonSerializerContext;
