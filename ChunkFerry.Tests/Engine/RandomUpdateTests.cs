using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Client;
using ChunkFerry.Tests.Infrastructure;
using World = ChunkFerry.Tests.Engine.RandomReleases.World;
using GameRelease = ChunkFerry.Tests.Engine.RandomReleases.GameRelease;

namespace ChunkFerry.Tests.Engine;

/// <summary>
/// Random releases, random players: every step is compared with <see cref="World"/>, a small model of what the documentation
/// promises for each strategy. The seeds are fixed. More of them: <c>CHUNKFERRY_RANDOM_SEEDS=1-5000</c> (or one number to
/// repeat a failure), with <c>CHUNKFERRY_RANDOM_REPORT=file</c> for the failures and the count of everything that was hit.
/// </summary>
public sealed class RandomUpdateTests
{
    private const string DefaultSeeds = "21-40";

    [Fact]
    public async Task EveryInstallMatchesTheModel()
    {
        var more = Environment.GetEnvironmentVariable("CHUNKFERRY_RANDOM_SEEDS");
        var range = (more ?? DefaultSeeds).Split('-').Select(int.Parse).ToArray();
        var hits = new ConcurrentDictionary<string, int>();
        var failures = new ConcurrentQueue<string>();
        await Parallel.ForEachAsync(Enumerable.Range(range[0], range[^1] - range[0] + 1),
            new ParallelOptions { MaxDegreeOfParallelism = 8 /* mostly waiting for the disk */, CancellationToken = TestContext.Current.CancellationToken },
            async (seed, _) =>
            {
                var trace = new StringBuilder();
                try
                {
                    using var run = new Run(seed, hits, trace);
                    await run.PlayAsync();
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"seed {seed}: {ex.GetType().Name}: {ex.Message}\n{trace}{(ex is Mismatch ? "" : ex.StackTrace)}\n");
                }
            });

        if (Environment.GetEnvironmentVariable("CHUNKFERRY_RANDOM_REPORT") is { } report)
            File.WriteAllText(report, string.Join('\n', failures) + "\n" + string.Join('\n', hits.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key} {h.Value}")) + "\n");
        Assert.True(failures.IsEmpty, $"{failures.Count} seed(s) failed.\n{string.Join('\n', failures.Take(3))}");
        // Without case-sensitive folders on Windows (so also on Linux) the same seeds take other turns.
        if (more is null && hits.ContainsKey("disk.case-sensitive"))
        {
            var missed = Run.Expected.Where(name => !hits.ContainsKey(name)).ToArray();
            Assert.True(missed.Length == 0, $"Never exercised: {string.Join(", ", missed)}");
        }
    }

    private sealed class Mismatch(string message) : Exception(message);

    /// <summary>What may be on disk, plus the update a crash left half-applied and a file the player touched after it.</summary>
    private sealed record State(World World, GameRelease? Pending = null, bool Restore = false, string? Touched = null, byte[]? Content = null)
    {
        /// <summary>The possible worlds once the next run has finished the pending commit.</summary>
        public IEnumerable<World> Recovered()
        {
            if (Pending is null) return [World];
            var plan = World.Update(Pending, Restore);
            if (plan.Conflicts.Count > 0) return [];
            if (Touched is null) return [plan.Next];

            var worlds = new List<World>();
            var live = Pending.Live.GetValueOrDefault(Touched);
            // The touch came before the file was replaced, so the new one is installed over it.
            if (live is not null && (Content is null || !live.IsPlayers)) worlds.Add(plan.Next);
            // Or it came after, or the file is the player's: the touch stays. What counts as installed depends on which it was.
            foreach (var installed in new[] { live?.Content, World.Installed.GetValueOrDefault(Touched) })
            {
                var world = plan.Next.Clone();
                if (Content is null) world.Disk.Remove(Touched);
                else world.Disk[Touched] = Content;
                if (live is not null && installed is not null) world.Installed[Touched] = installed;
                else world.Installed.Remove(Touched);
                worlds.Add(world);
            }
            return worlds;
        }
    }

    private sealed class Run : IDisposable
    {
        private static readonly string[] CrashPoints =
        [
            FaultPoints.LocalCopied, FaultPoints.ChunkDelivered, FaultPoints.Checkpoint, FaultPoints.FileVerified,
            FaultPoints.JournalWritten, FaultPoints.Move, FaultPoints.Delete, FaultPoints.StateSaved, FaultPoints.Cleanup,
        ];

        /// <summary>What the fixed seeds must reach, so that the test cannot pass by doing nothing.</summary>
        public static readonly string[] Expected =
        [
            .. Enum.GetNames<RandomReleases.Edit>().Select(e => "edit." + e),
            .. CrashPoints.Select(p => "crash." + p),
            .. Enum.GetNames<CdnRangeMode>().Select(m => "cdn." + m),
            .. Enum.GetNames<Touch>().Select(t => "player." + t),
            "file.written.Delta", "file.written.CreateOnly", "file.written.UpdateIfNotModified", "file.kept.CreateOnly",
            "file.kept.UpdateIfNotModified", "file.deleted", "file.dropped-kept", "managed.Exact", "managed.Rules", "run.patch",
            "run.repair", "run.repair-restore", "run.recovered", "run.conflict", "run.skipped-versions", "run.download-failed",
            "run.nothing-to-do", "run.cancelled", "staging.damaged", "commit.damaged", "pack.lists", "pack.patches", "pack.missing", "fault.injected",
        ];

        private enum Touch { Edit, FlipByte, Remove, Create, Block, OldContent, ReadOnly, Corrupt, LoseState, DamageCache, DamageSavedRelease }

        private readonly Random _rand;
        private readonly ConcurrentDictionary<string, int> _hits;
        private readonly StringBuilder _trace;
        private readonly TestTrees _tree = new();
        private readonly string _cdnRoot;
        private readonly RandomReleases _releases;
        private int _edits;
        private GameRelease _current = null!; // of the last finished run

        // The current player.
        private string _install = "";
        private StringComparer _names = StringComparer.Ordinal; // of the install's disk
        private List<State> _states = [];
        private FakeCdn _cdn = null!;
        private HttpClient? _http;
        private HttpStorageProvider _storage = null!;
        private bool _honest; // the host answers ranges as the client was told, and never fails
        private bool _usePacks, _dropPackData, _laterClock;

        public Run(int seed, ConcurrentDictionary<string, int> hits, StringBuilder trace)
        {
            _rand = new Random(seed);
            _hits = hits;
            _trace = trace;
            _cdnRoot = Path.Combine(_tree.Root, "cdn");
            File.WriteAllText(Path.Combine(_tree.Root, "secret"), "outside the installs");
            _releases = new RandomReleases(_rand, Hit, Log);
        }

        public void Dispose()
        {
            _http?.Dispose();
            foreach (var file in Directory.EnumerateFiles(_tree.Root, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, FileAttributes.Normal);
            _tree.Dispose();
        }

        private void Hit(string name) => _hits.AddOrUpdate(name, 1, (_, n) => n + 1);
        private void Log(string line) => _trace.Append("  ").AppendLine(line);
        private bool Chance(int percent) => _rand.Next(100) < percent;
        private T Pick<T>(IReadOnlyList<T> from) => from[_rand.Next(from.Count)];
        private static void Check(bool ok, string message) { if (!ok) throw new Mismatch(message); }
        private string Full(string path) => Path.Combine(_install, path.Replace('/', Path.DirectorySeparatorChar));

        public async Task PlayAsync()
        {
            await _releases.BuildAsync(_tree.Root, _cdnRoot);
            var outside = Outside();
            for (var player = 0; player < 3; player++)
            {
                _install = Path.Combine(_tree.Root, "install" + player);
                await PlayOneAsync();
            }
            Check(outside.SequenceEqual(Outside()), "Something outside the installs changed.");
        }

        private List<(string, DateTime)> Outside() =>
            [.. Directory.EnumerateFiles(_tree.Root, "*", SearchOption.AllDirectories)
                .Where(f => !f.StartsWith(Path.Combine(_tree.Root, "install"), StringComparison.Ordinal) && Path.GetFileName(f) != "channel.json")
                .Order(StringComparer.Ordinal).Select(f => (f, File.GetLastWriteTimeUtc(f)))];

        private async Task PlayOneAsync()
        {
            Connect(Pick(Enum.GetValues<CdnRangeMode>()));
            _usePacks = Chance(75);
            _dropPackData = Chance(20);
            _laterClock = Chance(50);
            var otherCase = OperatingSystem.IsWindows() && Chance(25) && RespectsCase();
            _names = !otherCase && (OperatingSystem.IsWindows() || File.Exists(Path.Combine(_tree.Root, "SECRET"))) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (otherCase) Hit("disk.case-sensitive");
            _states = [new State(new World(_names))];
            Log($"player {Path.GetFileName(_install)}: packs {_usePacks}, pack data lost {_dropPackData}, later clock {_laterClock}, case-sensitive disk {_names == StringComparer.Ordinal}");
            if (Chance(20)) TouchFiles(null); // the player's files were there first

            var releases = _releases.All;
            var at = _rand.Next(releases.Count);
            var target = releases[at];
            string? corrupt = null;
            while (true)
            {
                corrupt = await UpdateAsync(target, corrupt);
                target = _current;
                at = target.Number - 1;
                if (corrupt is null && Chance(40)) await NothingToDoAsync(target);
                if (corrupt is not null || Chance(30))
                {
                    corrupt ??= Chance(50) ? TouchFiles(target) : null;
                    await UpdateAsync(target, corrupt, repair: true);
                    corrupt = null;
                }
                if (at == releases.Count - 1) return;
                corrupt = Chance(75) ? TouchFiles(target) : null;
                var next = _rand.Next(at + 1, releases.Count);
                if (next > at + 1) Hit("run.skipped-versions");
                target = releases[at = next];
            }
        }

        /// <summary>Windows can make one folder case-sensitive, as every Linux disk is.</summary>
        private bool RespectsCase()
        {
            Directory.CreateDirectory(_install);
            using var process = Process.Start(new ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", _install, "enable"])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Directory.CreateDirectory(Path.Combine(_install, "probe"));
            File.WriteAllText(Path.Combine(_install, "probe", "a"), "");
            var both = !File.Exists(Path.Combine(_install, "probe", "A")) && !Directory.Exists(Path.Combine(_install, "PROBE"));
            Directory.Delete(Path.Combine(_install, "probe"), recursive: true);
            return both;
        }

        private void Connect(CdnRangeMode mode)
        {
            _http?.Dispose();
            _cdn = new FakeCdn(_cdnRoot, mode);
            _http = new HttpClient(new FakeCdnHandler(_cdn)) { BaseAddress = new Uri("http://cdn.test/") };
            var multi = mode != CdnRangeMode.SingleRange || Chance(30);
            _storage = new HttpStorageProvider(_http, supportsMultiRange: multi);
            var faults = Chance(35);
            _honest = !faults && mode == (multi ? CdnRangeMode.MultiRange : CdnRangeMode.SingleRange);
            var failed = new Dictionary<string, int>();
            var random = new Random(_rand.Next());
            _cdn.Faults = (request, _) =>
            {
                if (_dropPackData && _releases.IsPackData(request.Path)) { Hit("pack.missing"); return new CdnFault.Status(System.Net.HttpStatusCode.NotFound); }
                if (!faults) return null;
                lock (failed)
                {
                    // The client gives up after five tries of one request.
                    var key = request.Path + string.Join(',', request.Ranges);
                    var times = failed.GetValueOrDefault(key);
                    if (times >= 2 || random.Next(4) != 0) return null;
                    failed[key] = times + 1;
                    Hit("fault.injected");
                    // Without a socket nothing notices a short body; only range answers are checked by the client itself.
                    return request.Ranges.Count == 0 || random.Next(2) == 0 ? new CdnFault.Status(System.Net.HttpStatusCode.ServiceUnavailable) : new CdnFault.TruncateAfter(random.Next(2000));
                }
            };
            Hit("cdn." + mode);
            Log($"cdn {mode}, client asks for several ranges: {multi}, faults: {faults}");
        }

        private ChunkFerryClient Client(IPatchFaultHook? hook, bool serial) => new(_storage,
            new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry },
            new PatchEngineOptions
            {
                MaxConcurrency = serial ? 1 : 2,
                Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry, MaxConcurrentRequests = serial ? 1 : 4 },
                FaultHook = hook,
                FreeSpaceProbe = _ => long.MaxValue,
                // Hashes of files written in the last two seconds are not cached; the later clock makes the cache count.
                Time = _laterClock ? new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1)) : TimeProvider.System,
                StagingCheckpointInterval = TimeSpan.FromHours(1),
                StagingCheckpointBytes = serial ? 4096 : 16L << 20,
            });

        private Task<LoadedRelease> LoadAsync(ChunkFerryClient client, GameRelease target)
        {
            _releases.Publish(_cdnRoot, target, _usePacks);
            return client.GetUpdateAsync(_install);
        }

        /// <summary>Runs until the install is at the target or a newer release, through crashes, blocked paths and a bad host.</summary>
        /// <param name="corrupt">A file changed without a trace in its size and date: only a repair must notice.</param>
        /// <returns><paramref name="corrupt"/> while the damage may still be there.</returns>
        private async Task<string?> UpdateAsync(GameRelease target, string? corrupt, bool repair = false)
        {
            var crashes = corrupt is null && Chance(45) ? _rand.Next(1, 4) : 0;
            while (true)
            {
                var restore = repair && Chance(40);
                var run = repair ? restore ? "repair-restore" : "repair" : "patch";
                var crashed = crashes-- > 0;
                var point = Pick(CrashPoints);
                // These are reached once or seldom; the others about once per chunk or file.
                var hit = point is FaultPoints.JournalWritten or FaultPoints.StateSaved or FaultPoints.Cleanup or FaultPoints.Delete ? 1
                    : point is FaultPoints.LocalCopied ? _rand.Next(1, 3) : _rand.Next(1, 4);
                using var cancel = new CancellationTokenSource();
                (string Path, byte[] Content)? during = null;
                IPatchFaultHook? hook = null;
                if (crashed)
                    hook = Chance(85) ? HookAt.Crash(point, hit) : new HookAt(point, hit, cancel.Cancel);
                else if (corrupt is null && !_damaged && Chance(20) && PathToTouch(target) is { } edited)
                {
                    point = Pick(CrashPoints[..4]); // before the last look at the player's files
                    var content = PlayerContent();
                    hook = new HookAt(point, hit, () =>
                    {
                        during = (edited, content);
                        Write(edited, content);
                        Log($"during the update the player writes {edited}");
                    });
                }
                Log($"{run} to {target.Version}{(hook is null ? "" : $", {(crashed ? "crash or cancel" : "edit")} at {point}")}");
                using var client = Client(hook, serial: crashed || Chance(20));

                var before = ReadDisk();
                var pending = _states[0].Pending is not null;
                var worlds = _states.SelectMany(s => s.Recovered()).ToList();
                var release = await LoadAsync(client, target);
                if (release.Patches is not null) Hit("pack.patches");
                else if (release.ManifestJson.Length > 0 && _cdn.Requests[^1].Path.Contains("updates/")) Hit("pack.lists");

                ScanReport? scan = null;
                if (corrupt is null && !repair && !_damaged && Directory.Exists(_install) && Chance(30))
                {
                    try
                    {
                        using var scanner = Client(null, serial: false);
                        scan = await scanner.ScanAsync(_install, release);
                        Check(scan.RecoveredInterruptedCommit == pending, "Scan is wrong about an interrupted commit.");
                    }
                    catch (InstallPathConflictException) when (worlds.Any(w => w.Update(target, false).MayBeRefused)) { }
                    Settle(worlds, "after the scan");
                    before = ReadDisk();
                    pending = false;
                    worlds = [.. _states.Select(s => s.World)];
                }

                var plans = worlds.Select(w => w.Update(target, restore)).ToList();
                if (corrupt is not null && !repair)
                    plans.AddRange(worlds.Select(w => w.WithoutNoticing(corrupt, _corruptWas!, target)));
                var requests = _cdn.Requests.Count;
                try
                {
                    var repaired = repair ? await client.RepairAsync(_install, release, new RepairOptions { RestoreModified = restore }, null, cancel.Token) : null;
                    var result = repaired?.Patch ?? await client.PatchAsync(_install, release, null, cancel.Token);
                    Hit("run." + run);
                    if (during is { } edit)
                    {
                        Hit("player.during-update." + (target.Live.GetValueOrDefault(edit.Path)?.Strategy.ToString() ?? "dropped"));
                        plans = [.. worlds.SelectMany(w => w.EditedDuring(edit.Path, edit.Content, target, restore))];
                    }
                    if (pending) Hit("run.recovered");
                    _current = target;
                    await FinishedAsync(client, release, target, plans, before, pending || during is not null, result, repaired, scan, requests, during is not null || corrupt is not null);
                    _damaged = false;
                    return repair ? null : corrupt;
                }
                catch (Exception ex) when (ex is SimulatedCrash || ex is OperationCanceledException && cancel.IsCancellationRequested)
                {
                    Hit(ex is SimulatedCrash ? "crash." + point : "run.cancelled");
                    Crashed(target, restore, worlds, plans);
                    if (_states[0].Pending is null)
                    {
                        if (Chance(25) && StagedFile() is { } part && Damage(part)) Hit("staging.damaged");
                    }
                    else if (Chance(50))
                    {
                        TouchAfterCrash(target);
                    }
                    else if (_states.All(s => s.Touched is null && !s.Restore && s.Pending == target) && Chance(60) && StagedFile() is { } part && Damage(part))
                    {
                        Hit("commit.damaged");
                        _damaged = true;
                        crashes = 0;
                        if (IgnoresRanges) Connect(CdnRangeMode.SingleRange);
                        continue;
                    }
                    if (corrupt is null && !repair && target.Number < _releases.All.Count && Chance(30))
                    {
                        target = _releases.All[_rand.Next(target.Number, _releases.All.Count)];
                        Log($"the channel moved on to {target.Version}");
                    }
                }
                catch (InstallPathConflictException ex)
                {
                    Hit("run.conflict");
                    Log("blocked: " + ex.Message);
                    Check(!ex.DuringCommit, "A conflict was found only while committing.");
                    Check(plans.Any(p => p.MayBeRefused), $"Refused, but nothing of the player's is in the way: {ex.Message}");
                    Check(!_cdn.Requests.Skip(requests).Any(r => r.Path.Contains("bundles/")), "Downloaded before finding the conflict.");
                    Settle([.. worlds.Where(w => w.Update(target, restore).MayBeRefused)], "after a refused update");
                    var refused = _states[0].World.Update(target, restore);
                    if (refused.Conflicts.Count == 0) Hit("run.conflict-respelled");
                    foreach (var path in refused.Conflicts.Concat(refused.Respelled).Distinct().ToList()) Remove(path);
                }
                catch (PatchDownloadException) when (_cdn.Requests.Count > requests && IgnoresRanges)
                {
                    Hit("run.download-failed");
                    if (during is { } edit)
                        foreach (var world in worlds) world.Disk[edit.Path] = edit.Content;
                    Settle(worlds, "after a failed download");
                    Connect(Pick([CdnRangeMode.SingleRange, CdnRangeMode.MultiRange, CdnRangeMode.MultiRangeCoalescing]));
                }
            }
        }

        private bool _damaged; // a file of a half-applied update; it is downloaded again

        private string? StagedFile()
        {
            var staging = InstallLayout.StagingDir(_install);
            // Mostly the files themselves, sometimes the notes about them.
            return Directory.Exists(staging) && Directory.GetFiles(staging, Chance(80) ? "*.part" : "*") is { Length: > 0 } files ? Pick(files.Order(StringComparer.Ordinal).ToList()) : null;
        }

        private bool IgnoresRanges => _cdn.Mode == CdnRangeMode.IgnoresRanges;

        private async Task FinishedAsync(ChunkFerryClient client, LoadedRelease release, GameRelease target, List<RandomReleases.Plan> plans,
            Snapshot before, bool pending, PatchResult result, RepairResult? repaired, ScanReport? scan, int requests, bool edited)
        {
            var after = ReadDisk();
            var matching = plans.Where(p => p.Conflicts.Count == 0 && after.Same(p.Next)).ToList();
            Check(matching.Count > 0, $"The install is not what {target.Version} promises:{after.Difference(plans[0])}");
            _states = [.. matching.Select(p => new State(p.Next)).DistinctBy(s => s.World.Key)];
            Check(result.Success, "Not successful.");

            // Counts, against the model's.
            Check(_damaged || matching.Any(p => p.Written.Count == result.FilesCommitted && p.Written.Count == result.Summary.FilesToUpdate
                    && p.Deleted.Count + p.OldNames.Count == result.FilesDeleted && p.Kept.Count + p.DroppedKept.Count == result.Summary.FilesSkipped),
                $"Reported {result.FilesCommitted}/{result.Summary.FilesToUpdate} updated, {result.FilesDeleted} deleted, {result.Summary.FilesSkipped} skipped; "
                + $"the model has {matching[0].Written.Count}, {matching[0].Deleted.Count}, {matching[0].Kept.Count + matching[0].DroppedKept.Count}.");
            if (repaired is not null)
            {
                Check(_damaged || matching.Any(p => p.Written.ToHashSet().SetEquals(repaired.Repaired) && p.Kept.ToHashSet().SetEquals(repaired.Kept)
                    && p.Deleted.Count + p.OldNames.Count == repaired.Deleted.Count), "The repair lists other files than it changed.");
                Check(repaired.FilesVerified == target.Live.Count, "FilesVerified is not the number of files.");
            }
            foreach (var path in matching[0].Written) Hit("file.written." + target.Live[path].Strategy);
            foreach (var path in matching[0].Kept) Hit("file.kept." + target.Live[path].Strategy);
            foreach (var _ in matching[0].Deleted) Hit("file.deleted");
            foreach (var _ in matching[0].DroppedKept) Hit("file.dropped-kept");

            // Untouched files are not rewritten, and no folder is left empty.
            if (!pending)
            {
                foreach (var (path, (content, time)) in after.Files)
                    if (!matching.Any(p => p.Written.Contains(path, StringComparer.OrdinalIgnoreCase)))
                        Check(before.Files.TryGetValue(path, out var old) && old.Time == time, $"'{path}' was rewritten although it did not change.");
                Check(after.EmptyFolders.IsSubsetOf(before.EmptyFolders), $"Left empty folders: {string.Join(", ", after.EmptyFolders.Except(before.EmptyFolders))}");
            }
            CheckNoLeftovers();

            // Downloads.
            var made = _cdn.Requests.Skip(requests).ToList();
            Check(made.All(r => r.Path.StartsWith($"versions/{target.Version}/", StringComparison.Ordinal)), "Downloaded from another version.");
            if (_honest) Check(made.Sum(r => r.BytesServed) == result.BytesDownloaded, $"Reported {result.BytesDownloaded} bytes, the host sent {made.Sum(r => r.BytesServed)}.");
            Check(!IgnoresRanges || result.BytesDownloaded == 0, "Accepted an answer that ignored the range.");
            if (scan is not null)
            {
                Check(edited || scan.Summary == result.Summary, $"The scan promised {scan.Summary}, the update did {result.Summary}.");
                if (_honest && !_dropPackData && !edited)
                    Check(scan.Summary.WireBytes == result.BytesDownloaded && scan.Summary.RequestCount == made.Count, "The scan promised another download.");
            }
            if (!pending && !edited && !_releases.UsesPieces && matching[0].Written.Count > 0 && matching[0].Written.All(path => release.Manifest.Files.Any(f =>
                    before.Files.TryGetValue(f.Path, out var old) && old.Content.AsSpan().SequenceEqual(target.Live[path].Content))))
            {
                Hit("run.moved-only");
                Check(result.BytesDownloaded == 0, $"Downloaded {result.BytesDownloaded} bytes that the install already had.");
            }

            // What a launcher would show.
            var installed = await client.GetInstalledAsync(_install);
            Check(installed is { HasPendingCommit: false } && installed.Version == target.Version, "The recorded version is wrong.");
            var verify = await client.VerifyAsync(_install, release);
            var wrong = target.Live.Where(f => !after.Files.TryGetValue(f.Key, out var now) || !now.Content.AsSpan().SequenceEqual(f.Value.Content)).ToList();
            Check(verify.Failed.Select(f => f.Path).ToHashSet().SetEquals(wrong.Where(f => !f.Value.IsPlayers).Select(f => f.Key)), "Verify: Failed is wrong.");
            Check(verify.Allowed.Select(f => f.Path).ToHashSet().SetEquals(wrong.Where(f => f.Value.IsPlayers).Select(f => f.Key)), "Verify: Allowed is wrong.");
            Check(verify.Outdated.Count == 0 && verify.Passed.Count == target.Live.Count - wrong.Count, "Verify: Outdated or Passed is wrong.");
            if (!OperatingSystem.IsWindows())
                foreach (var (path, file) in target.Live)
                    Check(!file.IsProgram || wrong.Any(w => w.Key == path) || (File.GetUnixFileMode(Full(path)) & UnixFileMode.UserExecute) != 0, $"'{path}' is not executable.");
        }

        private async Task NothingToDoAsync(GameRelease target)
        {
            // Not after an edit that the update did not see.
            if (_states.Any(s => s.World.Update(target, false).Written.Count > 0)) return;
            using var client = Client(null, serial: false);
            var before = ReadDisk();
            var requests = _cdn.Requests.Count;
            var release = await LoadAsync(client, target);
            var result = await client.PatchAsync(_install, release);
            Hit("run.nothing-to-do");
            Check(result is { FilesCommitted: 0, FilesDeleted: 0, BytesDownloaded: 0 }, "The second run changed something.");
            Check(!_usePacks || _cdn.Requests.Skip(requests).All(r => r.Path == "channel.json"), "The second run downloaded more than channel.json.");
            Check(ReadDisk().Files.All(f => before.Files[f.Key].Time == f.Value.Time), "The second run rewrote a file.");
            Settle([.. _states.Select(s => s.World)], "after the second run");
            CheckNoLeftovers();
        }

        private void CheckNoLeftovers()
        {
            var left = Directory.EnumerateFileSystemEntries(Path.Combine(_install, ".chunkferry")).Select(Path.GetFileName)
                .Except(["lock", "state.json", "chunkcache.bin", "release.bin"]).ToList();
            Check(left.Count == 0, $"Left in .chunkferry: {string.Join(", ", left)}");
        }

        /// <summary>Keeps the worlds the disk agrees with.</summary>
        private void Settle(IReadOnlyList<World> worlds, string when)
        {
            var disk = ReadDisk();
            Check(!File.Exists(InstallLayout.JournalPath(_install)), $"A commit is pending {when}.");
            _states = [.. worlds.Where(disk.Same).Select(w => new State(w)).DistinctBy(s => s.World.Key)];
            Check(_states.Count > 0, $"The install changed {when}.");
        }

        private void Crashed(GameRelease target, bool restore, List<World> worlds, List<RandomReleases.Plan> plans)
        {
            var disk = ReadDisk();
            var journal = CommitJournalStore.TryRead(_install, out var damaged);
            Check(damaged is null, "The journal is damaged: " + damaged);
            if (journal is null)
            {
                Settle(worlds, "by a crash before the commit");
                return;
            }
            Log($"half-applied: {journal.Version}");
            var states = _states.Where(s => s.Pending?.Version == journal.Version).ToList();
            if (journal.Version == target.Version)
                states.AddRange(worlds.Where((_, i) => plans[i].Conflicts.Count == 0).Select(w => new State(w, target, restore)));
            _states = [.. states.Where(s => s.Recovered().Any(after => disk.IsBetween(s.World, after, s.Touched)))];
            Check(_states.Count > 0, $"A file is neither old nor new after the crash:{(states.Count == 0 ? " (no such update)" : disk.Difference(states[0].World.Update(states[0].Pending!, states[0].Restore)))}");
        }

        /// <summary>A file on disk or in the release, but not one in the way of a folder: that is another story (LayoutChangeTests).</summary>
        private string? PathToTouch(params GameRelease[] releases)
        {
            var disk = ReadDisk().Files.Keys;
            var shipped = releases.SelectMany(r => r.Live.Keys).ToList();
            var paths = shipped.Concat(disk).Distinct(_names)
                .Where(p => !shipped.Concat(disk).Any(l => RandomReleases.Collide(l, p)))
                // Where the disk tells them apart, two spellings of one name are another story too.
                .Where(p => _names.Equals("a", "A") || !shipped.Concat(disk).Any(l => l != p && l.Equals(p, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            // Rather a file that must then be kept.
            var kept = paths.Where(p => releases[^1].Live.TryGetValue(p, out var file) ? file.IsPlayers : releases[^1].Dropped.Contains(p)).ToList();
            return paths.Count == 0 ? null : Pick(kept.Count > 0 && Chance(70) ? kept : paths);
        }

        /// <summary>The player changes one file while an update is half-applied.</summary>
        private void TouchAfterCrash(GameRelease target)
        {
            if (_states[0].Touched is not null) return;
            var pending = _states[0].Pending!;
            var disk = ReadDisk();
            if (PathToTouch(target, pending) is not { } path) return;
            byte[]? content = null;
            if (Chance(25) && disk.Files.ContainsKey(path))
            {
                Delete(path);
            }
            else Write(path, content = PlayerContent());
            Hit("player.after-crash." + (content is null ? "remove" : pending.Live.GetValueOrDefault(path)?.Strategy.ToString() ?? "dropped"));
            Log($"after the crash the player {(content is null ? "removes" : "writes")} {path}");
            _states = [.. _states.Select(s => s with { Touched = path, Content = content })];
        }

        private byte[]? _corruptWas;

        /// <summary>The player changes a few files.</summary>
        /// <returns>The file that was damaged without changing its size and date, if any.</returns>
        private string? TouchFiles(GameRelease? at)
        {
            string? corrupt = null;
            for (var n = _rand.Next(1, 4); n > 0 && corrupt is null; n--)
            {
                var touch = Pick(Enum.GetValues<Touch>());
                var disk = ReadDisk().Files;
                var here = disk.Count == 0 ? null : Pick(disk.Keys.ToList());
                var any = Pick(_releases.All.SelectMany(r => r.Live.Keys).DefaultIfEmpty("a").Distinct().ToList());
                switch (touch)
                {
                    case Touch.Edit when here is not null: Put(here, PlayerContent()); break;
                    case Touch.FlipByte or Touch.Corrupt when here is not null && disk[here].Content.Length > 0:
                        if (touch == Touch.Corrupt && at is null) continue;
                        _corruptWas = disk[here].Content;
                        var changed = (byte[])_corruptWas.Clone();
                        changed[_rand.Next(changed.Length)] ^= 0x55;
                        Put(here, changed);
                        if (touch == Touch.FlipByte) break;
                        File.SetLastWriteTimeUtc(Full(here), disk[here].Time);
                        corrupt = here;
                        break;
                    case Touch.Remove when here is not null: Remove(here); break;
                    case Touch.Create when Chance(50): Put("mine/note" + _rand.Next(3), PlayerContent()); break;
                    case Touch.Create when !disk.Keys.Any(p => p.Equals(any, StringComparison.OrdinalIgnoreCase) || RandomReleases.Collide(p, any)): Put(any, PlayerContent()); break;
                    case Touch.Block when !disk.Keys.Any(p => p.Equals(any, StringComparison.OrdinalIgnoreCase) || RandomReleases.Collide(p, any)):
                        // A folder where a release may want a file, or a file where it may want a folder.
                        Put(any.Contains('/') && Chance(50) && !Directory.Exists(Full(any[..any.LastIndexOf('/')])) ? any[..any.LastIndexOf('/')] : any + "/mine", PlayerContent());
                        break;
                    case Touch.OldContent when here is not null && _releases.All.Select(r => r.Live.GetValueOrDefault(here)?.Content).OfType<byte[]>().ToList() is { Count: > 0 } old:
                        Put(here, Pick(old));
                        break;
                    case Touch.ReadOnly when here is not null: File.SetAttributes(Full(here), FileAttributes.ReadOnly); break;
                    case Touch.LoseState when at is not null && Chance(40) && Directory.Exists(Path.Combine(_install, ".chunkferry")):
                        Directory.Delete(Path.Combine(_install, ".chunkferry"), recursive: true);
                        foreach (var state in _states) state.World.Installed.Clear();
                        break;
                    case Touch.DamageCache when Damage(InstallLayout.ChunkCachePath(_install)): break;
                    case Touch.DamageSavedRelease when Damage(InstallLayout.InstalledReleasePath(_install)): break;
                    default: continue;
                }
                Hit("player." + touch);
                Log($"the player: {touch} {here} / {any}");
            }
            return corrupt;
        }

        /// <summary>Deletes, cuts or overwrites a file as a full disk or a power cut would.</summary>
        private bool Damage(string file)
        {
            if (!File.Exists(file)) return false;
            var bytes = File.ReadAllBytes(file);
            if (Chance(25) || bytes.Length == 0) File.Delete(file);
            else if (Chance(50)) File.WriteAllBytes(file, bytes[.._rand.Next(bytes.Length)]);
            else
            {
                bytes.AsSpan(_rand.Next(bytes.Length)).Fill(0);
                File.WriteAllBytes(file, bytes);
            }
            Log("damaged " + Path.GetFileName(file));
            return true;
        }

        private byte[] PlayerContent() => Encoding.UTF8.GetBytes($"player {++_edits} " + new string('x', _rand.Next(400)));

        private void Put(string path, byte[] content)
        {
            Write(path, content);
            foreach (var state in _states) state.World.Disk[path] = content;
        }

        private void Write(string path, byte[] content)
        {
            var full = Full(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (File.Exists(full)) File.SetAttributes(full, FileAttributes.Normal);
            File.WriteAllBytes(full, content);
            // Always another date, also on disks that keep it coarsely.
            File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddMinutes(-1000 + ++_edits));
        }

        private void Remove(string path)
        {
            Delete(path);
            Log($"the player removes {path}");
            foreach (var state in _states) state.World.Disk.Remove(path);
        }

        /// <summary>With the folders that are then empty: one in the way of a file is refused.</summary>
        private void Delete(string path)
        {
            File.SetAttributes(Full(path), FileAttributes.Normal);
            File.Delete(Full(path));
            for (var folder = Path.GetDirectoryName(Full(path))!; folder != _install && !Directory.EnumerateFileSystemEntries(folder).Any(); folder = Path.GetDirectoryName(folder)!)
                Directory.Delete(folder);
        }

        private Snapshot ReadDisk()
        {
            var snapshot = new Snapshot(new(_names), new(_names));
            if (!Directory.Exists(_install)) return snapshot;
            foreach (var entry in new DirectoryInfo(_install).EnumerateFileSystemInfos("*", SearchOption.AllDirectories).OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                var path = Path.GetRelativePath(_install, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (path == ".chunkferry" || path.StartsWith(".chunkferry/", StringComparison.Ordinal)) continue;
                if (entry is FileInfo) snapshot.Files[path] = (File.ReadAllBytes(entry.FullName), entry.LastWriteTimeUtc);
                else if (!Directory.EnumerateFileSystemEntries(entry.FullName).Any()) snapshot.EmptyFolders.Add(path);
            }
            return snapshot;
        }
    }

    private sealed record Snapshot(Dictionary<string, (byte[] Content, DateTime Time)> Files, HashSet<string> EmptyFolders)
    {
        private bool Holds(string path, byte[]? content) => Files.TryGetValue(path, out var file) ? content is not null && file.Content.AsSpan().SequenceEqual(content) : content is null;

        public bool Same(World world) => Files.Count == world.Disk.Count && world.Disk.All(f => Holds(f.Key, f.Value));

        public bool IsBetween(World before, World after, string? touched) => Files.Keys.Concat(before.Disk.Keys).Concat(after.Disk.Keys)
            .All(p => p == touched || Holds(p, before.Disk.GetValueOrDefault(p)) || Holds(p, after.Disk.GetValueOrDefault(p)));

        public string Difference(RandomReleases.Plan plan) => string.Concat(Files.Keys.Concat(plan.Next.Disk.Keys).Distinct(Files.Comparer).Order()
            .Where(p => !Holds(p, plan.Next.Disk.GetValueOrDefault(p)))
            .Select(p => $"\n    {p}: is {Describe(Files.TryGetValue(p, out var f) ? f.Content : null)}, expected {Describe(plan.Next.Disk.GetValueOrDefault(p))}"));

        private static string Describe(byte[]? content) => content is null ? "missing"
            : content.AsSpan().StartsWith("player "u8) ? "the player's" : $"{content.Length} bytes #{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content))[..6]}";
    }
}
