using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Client;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>A random chain of releases for <see cref="RandomUpdateTests"/>, and the model of what installing one must do.</summary>
internal sealed class RandomReleases(Random rand, Action<string> hit, Action<string> log)
{
    public enum Edit
    {
        Insert, Cut, Overwrite, Scatter, Append, Truncate, Empty, Replace, Add, Delete, AddBack, OldVersion, Rename, Move, Swap, Duplicate,
        CaseRename, FolderCaseRename, FileToFolder, FolderToFile, Strategy, Program,
    }

    public sealed record Entry(byte[] Content, UpdateStrategy Strategy)
    {
        public bool IsPlayers => Strategy is UpdateStrategy.CreateOnly or UpdateStrategy.UpdateIfNotModified;
        public bool IsProgram => Content.AsSpan().StartsWith("#!/"u8);
    }

    /// <param name="Live">What the release ships.</param>
    /// <param name="Dropped">What earlier releases shipped, this one does not, and is still managed.</param>
    /// <param name="Unmanaged">Excluded top folders; null when the managed set is exact.</param>
    public sealed record GameRelease(int Number, Dictionary<string, Entry> Live, HashSet<string> Dropped, string[]? Unmanaged)
    {
        public string Version => $"1.0.{Number}";
        public bool Manages(string path) => Unmanaged is null || !Unmanaged.Any(u => path.StartsWith(u + "/", StringComparison.OrdinalIgnoreCase));
        public string Directory { get; set; } = "";
        public Dictionary<bool, string> Channel { get; } = [];
    }

    private static readonly string[] Folders = ["", "", "data/", "data/sub/", "maps/", "mods/"];
    private static readonly string[] Names = ["a", "b.bin", "core.dat", "map0.mul", "settings.cfg", "sub", "tool"];
    private static readonly int[] Sizes = [0, 1, 255, 256, 257, 1024, 1025, 3000, 9000, 20_000];

    private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Path, byte[] Content)> _later = []; // the second half of a file <-> folder change
    private readonly List<(string Path, byte[] Content)> _history = [];

    public List<GameRelease> All { get; } = [];
    public bool UsesPieces { get; private set; }

    /// <summary>One path is a folder on the way to the other.</summary>
    public static bool Collide(string a, string b) =>
        a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);

    public bool IsPackData(string path) => path.Contains("/updates/", StringComparison.Ordinal) && path.EndsWith(".cfb", StringComparison.Ordinal);

    private bool Chance(int percent) => rand.Next(100) < percent;
    private byte[] Bytes(int length) { var bytes = new byte[length]; rand.NextBytes(bytes); return bytes; }
    private byte[] NewContent() => Bytes(Sizes[rand.Next(Sizes.Length)]);

    public async Task BuildAsync(string root, string cdnRoot)
    {
        for (var n = rand.Next(3, 9); n > 0; n--) Add(NewPath(), NewContent());
        var rules = Chance(50);
        UsesPieces = Chance(25);
        var excluded = Array.Empty<string>();
        for (int number = 1, count = rand.Next(3, 7); number <= count; number++)
        {
            log($"release 1.0.{number}");
            if (number > 1)
            {
                foreach (var (path, content) in _later) Add(path, content);
                _later.Clear();
                for (var n = rand.Next(1, 7); n > 0; n--) Change();
                if (Chance(10)) rules = !rules;
            }
            if (rules && Chance(40)) excluded = [.. new[] { "mods", "maps", "data" }.Where(_ => Chance(30))];
            await BuildOneAsync(number, root, cdnRoot, rules ? excluded : null);
        }
    }

    private async Task BuildOneAsync(int number, string root, string cdnRoot, string[]? excluded)
    {
        var previous = All.LastOrDefault();
        var release = new GameRelease(number, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), excluded)
        { Directory = Path.Combine(cdnRoot, "versions", $"1.0.{number}") };
        foreach (var (path, file) in _files)
        {
            if (!release.Manages(path)) continue;
            if (file.Strategy == UpdateStrategy.Delete) release.Dropped.Add(path);
            else release.Live.Add(path, file);
        }
        // Delete entries are carried forward, so that skipping versions still removes dropped files.
        if (previous is not null)
            release.Dropped.UnionWith(previous.Live.Keys.Concat(previous.Dropped).Where(p => !release.Live.ContainsKey(p) && release.Manages(p)));
        // A path cannot be a delete entry and a folder in one release, and an entry left out for that is not carried on. The
        // client still deletes the file: it knows that it installed it.
        release.Dropped.RemoveWhere(p => _files.Keys.Any(f => release.Manages(f) && Collide(f, p)));
        hit(excluded is null ? "managed.Exact" : "managed.Rules");
        if (previous is not null && !(previous.Unmanaged ?? ["-"]).SequenceEqual(excluded ?? ["-"])) hit("managed.changed");

        var source = Path.Combine(root, "src" + number);
        foreach (var (path, file) in _files)
        {
            var full = Path.Combine(source, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, file.Content);
        }
        Directory.CreateDirectory(source);
        var special = _files.Where(f => f.Value.Strategy != UpdateStrategy.Delta).ToList();
        var byRule = excluded is not null && Chance(50);
        var options = new ReleaseBuildOptions
        {
            Chunking = ReleaseFixture.SmallChunks,
            CompressionLevel = 1,
            MaxConcurrency = 1,
            ExcludePatterns = [],
            StrategyOverrides = [.. special.Where(f => !byRule || f.Value.Strategy == UpdateStrategy.Delete).Select(f => ("/" + f.Key, f.Value.Strategy))],
            Managed = excluded is null ? ManagedSet.Exact : new ManagedSet { Mode = ManagedMode.Rules, Rules =
            [
                new ManagedRule(ManagedRuleKind.Include, "**"),
                .. special.Where(f => byRule && f.Value.Strategy != UpdateStrategy.Delete).Select(f => new ManagedRule(ManagedRuleKind.Include, "/" + f.Key, f.Value.Strategy)),
                .. excluded.Select(e => new ManagedRule(ManagedRuleKind.Exclude, e + "/**")),
            ] },
            PreviousManifest = previous is null ? null : _manifest,
            Boundaries = UsesPieces ? (path, size) => size > 0 && path.Contains('a') ? ContentBoundaries.FixedSize(size, 700 + path.Length) : null : null,
        };
        _manifest = (await new ReleaseBuilder(new FastCDCChunker()).BuildAsync(source, release.Directory, release.Version, options, null, CancellationToken.None)).Manifest;
        CheckManifest(release, _manifest);

        var packs = new List<UpdatePack>();
        foreach (var old in All.TakeLast(3))
            if (await UpdatePackBuilder.BuildAsync(old.Directory, release.Directory, new UpdatePackOptions { CompressionLevel = 1, MaxParallelism = 1 }) is { } pack)
                packs.Add(pack);
        var json = ChannelTests.Channel(release.Version, ChannelTests.ManifestSha(release.Directory), number);
        var updates = string.Join(',', packs.Select(p => $$"""{"from":"{{p.From}}","size":{{p.IndexSize}},"sha256":"{{p.IndexSha256}}"}"""));
        release.Channel[false] = json;
        release.Channel[true] = json.Replace("},\"available\"",
            $$""","releaseSha256":"{{UpdatePackBuilder.GetReleaseSha256(release.Directory)}}","updates":[{{updates}}]},"available" """.TrimEnd());
        _history.AddRange(release.Live.Select(f => (f.Key, f.Value.Content)));
        All.Add(release);
    }

    private ReleaseManifest? _manifest;

    private static void CheckManifest(GameRelease release, ReleaseManifest manifest)
    {
        var shipped = manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete).ToList();
        if (!shipped.Select(f => f.Path).Order(StringComparer.Ordinal).SequenceEqual(release.Live.Keys.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException($"{release.Version} ships {string.Join(", ", shipped.Select(f => f.Path))}");
        foreach (var file in shipped)
            if (file.Strategy != release.Live[file.Path].Strategy || file.Executable != release.Live[file.Path].IsProgram || file.Size != release.Live[file.Path].Content.Length)
                throw new InvalidOperationException($"{release.Version} describes {file.Path} wrongly");
    }

    public void Publish(string cdnRoot, GameRelease release, bool withPacks) =>
        File.WriteAllText(Path.Combine(cdnRoot, "channel.json"), release.Channel[withPacks]);

    private string NewPath() => Folders[rand.Next(Folders.Length)] + Names[rand.Next(Names.Length)];

    /// <summary>Adds a file unless its path is taken, or is a folder on this side or in the last release (that takes two releases).</summary>
    private bool Add(string path, byte[] content, UpdateStrategy? strategy = null)
    {
        // A folder keeps the spelling it has.
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            if (_files.Keys.FirstOrDefault(p => p.StartsWith(path[..(i + 1)], StringComparison.OrdinalIgnoreCase)) is { } sibling)
                path = sibling[..(i + 1)] + path[(i + 1)..];
        if (_files.ContainsKey(path) || _files.Keys.Concat(All.Count == 0 ? [] : All[^1].Live.Keys).Any(p => Collide(p, path))) return false;
        _files[path] = new Entry(content, strategy ?? NewStrategy());
        log($"  + {path} {content.Length} {_files[path].Strategy}");
        return true;
    }

    private UpdateStrategy NewStrategy() => rand.Next(20) switch
    {
        < 10 => UpdateStrategy.Delta,
        < 13 => UpdateStrategy.CreateOnly,
        < 17 => UpdateStrategy.UpdateIfNotModified,
        17 => UpdateStrategy.AlwaysCompressed,
        18 => UpdateStrategy.HashCheck,
        _ => UpdateStrategy.Delete,
    };

    private void Change()
    {
        var edit = Enum.GetValues<Edit>()[rand.Next(Enum.GetValues<Edit>().Length)];
        if (_files.Count == 0) edit = Edit.Add;
        var path = _files.Count == 0 ? "" : _files.Keys.ElementAt(rand.Next(_files.Count));
        if (!Apply(edit, path)) return;
        hit("edit." + edit);
        log($"  {edit} {path}");
    }

    private bool Apply(Edit edit, string path)
    {
        var file = _files.GetValueOrDefault(path);
        var data = file?.Content ?? [];
        var at = rand.Next(data.Length + 1);
        var length = rand.Next(data.Length - at + 1);
        switch (edit)
        {
            case Edit.Insert: return Set([.. data[..at], .. Bytes(rand.Next(1, 3000)), .. data[at..]]);
            case Edit.Cut: return length > 0 && Set([.. data[..at], .. data[(at + length)..]]);
            case Edit.Overwrite: return length > 0 && Set([.. data[..at], .. Bytes(length), .. data[(at + length)..]]);
            case Edit.Scatter:
                if (data.Length < 600) return false;
                var scattered = (byte[])data.Clone();
                for (var i = rand.Next(500); i < data.Length; i += 500) scattered[i]++;
                return Set(scattered);
            case Edit.Append: return Set([.. data, .. Bytes(rand.Next(1, 3000))]);
            case Edit.Truncate: return at < data.Length && Set(data[..at]);
            case Edit.Empty: return data.Length > 0 && Set([]);
            case Edit.Replace: return Set(NewContent());
            case Edit.Program: return Set([.. "#!/bin/sh\n"u8, .. data]);
            case Edit.Add: return Add(NewPath(), NewContent());
            case Edit.Delete: return _files.Remove(path);
            case Edit.AddBack:
                var gone = _history.Where(h => !_files.ContainsKey(h.Path)).ToList();
                return gone.Count > 0 && gone[rand.Next(gone.Count)] is var back && Add(back.Path, Chance(50) ? back.Content : NewContent());
            case Edit.OldVersion:
                var old = _history.Where(h => h.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && !h.Content.AsSpan().SequenceEqual(data)).ToList();
                return old.Count > 0 && Set(old[rand.Next(old.Count)].Content);
            case Edit.Rename: return MoveTo((path.LastIndexOf('/') is >= 0 and var slash ? path[..(slash + 1)] : "") + Names[rand.Next(Names.Length)]);
            case Edit.Move: return MoveTo(Folders[rand.Next(Folders.Length)] + path[(path.LastIndexOf('/') + 1)..]);
            case Edit.Duplicate: return Add(NewPath(), data);
            case Edit.Swap:
                var other = _files.Keys.ElementAt(rand.Next(_files.Count));
                if (other == path || _files[other].Content.AsSpan().SequenceEqual(data)) return false;
                Set(_files[other].Content);
                _files[other] = _files[other] with { Content = data };
                return true;
            case Edit.CaseRename:
                _files.Remove(path);
                var name = path.LastIndexOf('/') + 1;
                _files[path[..name] + Respell(path[name..])] = file!;
                return true;
            case Edit.FolderCaseRename:
                if (!path.Contains('/')) return false;
                var folder = path[..path.IndexOf('/')];
                foreach (var inside in _files.Keys.Where(p => p.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _files.Remove(inside, out var moved);
                    _files[Respell(folder) + inside[folder.Length..]] = moved!;
                }
                return true;
            case Edit.FileToFolder:
                _files.Remove(path);
                _later.Add((path + "/" + Names[rand.Next(Names.Length)], Chance(50) ? data : NewContent()));
                return true;
            case Edit.FolderToFile:
                if (!path.Contains('/')) return false;
                var top = path[..path.IndexOf('/')];
                foreach (var inside in _files.Keys.Where(p => p.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase)).ToList()) _files.Remove(inside);
                _later.Add((top, Chance(50) ? data : NewContent()));
                return true;
            case Edit.Strategy:
                var strategy = NewStrategy();
                if (strategy == file!.Strategy) return false;
                _files[path] = file with { Strategy = strategy };
                log($"  {path} is now {strategy}");
                return true;
            default: throw new InvalidOperationException(edit.ToString());
        }

        bool Set(byte[] content)
        {
            _files[path] = file! with { Content = content };
            return true;
        }

        bool MoveTo(string target)
        {
            if (_files.ContainsKey(target)) return false;
            _files.Remove(path);
            if (Add(target, data, file!.Strategy)) return true;
            _files[path] = file!;
            return false;
        }
    }

    private static string Respell(string name) => name == name.ToLowerInvariant() ? name.ToUpperInvariant() : name.ToLowerInvariant();

    /// <summary>What an update does to one install.</summary>
    /// <param name="OldNames">Deleted because the release spells the name in another case and this disk holds both.</param>
    /// <param name="Conflicts">Files that are not ours to delete but in the way: the update is refused.</param>
    /// <param name="Respelled">Files in the way that are ours, but which the release or the disk spells in another case. The
    /// client may refuse then too: it compares names exactly before it deletes.</param>
    public sealed record Plan(World Next, List<string> Written, List<string> Deleted, List<string> OldNames, List<string> Kept, List<string> DroppedKept,
        List<string> Conflicts, List<string> Respelled)
    {
        public bool MayBeRefused => Conflicts.Count + Respelled.Count > 0;
    }

    /// <summary>An install: the files on disk, and the content that the client itself installed for each file of its release.</summary>
    public sealed class World(StringComparer names)
    {
        public Dictionary<string, byte[]> Disk { get; private init; } = new(names);
        public Dictionary<string, byte[]> Installed { get; private init; } = new(StringComparer.OrdinalIgnoreCase);

        public World Clone() => new(names) { Disk = new(Disk, names), Installed = new(Installed, StringComparer.OrdinalIgnoreCase) };

        public string Key => string.Join('|', new[] { Disk, Installed }.Select(files => string.Join(',',
            files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => f.Key + Convert.ToHexString(SHA256.HashData(f.Value))))));

        /// <summary>The path with its folders as the disk already spells them.</summary>
        private string SpelledOnDisk(string path)
        {
            if (!names.Equals("a", "A")) return path;
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                if (Disk.Keys.FirstOrDefault(p => p.StartsWith(path[..(i + 1)], StringComparison.OrdinalIgnoreCase)) is { } sibling)
                    path = sibling[..(i + 1)] + path[(i + 1)..];
            return path;
        }

        private bool IsAsInstalled(string path) =>
            Disk.TryGetValue(path, out var now) && Installed.TryGetValue(path, out var installed) && now.AsSpan().SequenceEqual(installed);

        /// <summary>
        /// The promises of docs/cli-reference.md (managed rules, strategies) and docs/sdk-integration.md (repair): Delta files
        /// become the release's; an existing CreateOnly file never changes; UpdateIfNotModified files change only while they
        /// are what the client installed; dropped files, and files where a folder must be (or the other way round), are
        /// deleted only while they are what the client installed; nothing else is touched.
        /// </summary>
        public Plan Update(GameRelease release, bool restore)
        {
            var next = Clone();
            var plan = new Plan(next, [], [], [], [], [], [], []);
            var comparison = names.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            var dropped = new HashSet<string>(release.Dropped, StringComparer.OrdinalIgnoreCase);
            dropped.UnionWith(Installed.Keys.Where(p => !release.Live.ContainsKey(p) && release.Manages(p)));
            foreach (var path in dropped.Where(next.Disk.ContainsKey))
            {
                if (IsAsInstalled(path)) plan.Deleted.Add(path);
                else if (Installed.ContainsKey(path)) plan.DroppedKept.Add(path);
            }
            foreach (var target in release.Live.Keys.Where(p => !next.Disk.ContainsKey(p)))
                foreach (var path in next.Disk.Keys.Where(p => p.StartsWith(target + "/", comparison) || target.StartsWith(p + "/", comparison)))
                {
                    if (release.Live.ContainsKey(path) || !release.Manages(path) || !IsAsInstalled(path)) plan.Conflicts.Add(path);
                    else
                    {
                        if (!plan.Deleted.Contains(path, names)) plan.Deleted.Add(path);
                        if (!Installed.Keys.Contains(path, StringComparer.Ordinal) || !path.StartsWith(target + "/", StringComparison.Ordinal) && !target.StartsWith(path + "/", StringComparison.Ordinal))
                            plan.Respelled.Add(path);
                    }
                }
            if (comparison == StringComparison.Ordinal)
                plan.OldNames.AddRange(Installed.Keys.Where(old => release.Live.Keys.Concat(release.Dropped).Any(p => p != old && p.Equals(old, StringComparison.OrdinalIgnoreCase)) && IsAsInstalled(old)));
            foreach (var path in plan.Deleted.Concat(plan.OldNames)) next.Disk.Remove(path);

            next.Installed.Clear();
            foreach (var (path, file) in release.Live)
            {
                var exists = Disk.TryGetValue(path, out var now);
                if (exists && now.AsSpan().SequenceEqual(file.Content))
                {
                    next.Installed[path] = file.Content;
                }
                else if (exists && (file.Strategy == UpdateStrategy.CreateOnly
                    || file.Strategy == UpdateStrategy.UpdateIfNotModified && !restore && !IsAsInstalled(path)))
                {
                    plan.Kept.Add(path);
                    if (Installed.TryGetValue(path, out var installed)) next.Installed[path] = installed;
                }
                else
                {
                    plan.Written.Add(path);
                    next.Disk[next.SpelledOnDisk(path)] = next.Installed[path] = file.Content;
                }
            }
            return plan;
        }

        /// <summary>
        /// The same when the player writes a file while the update runs: a player's file is kept as if it had been there before,
        /// any other is replaced only if the update had already decided to.
        /// </summary>
        public IEnumerable<Plan> EditedDuring(string path, byte[] content, GameRelease release, bool restore)
        {
            var sooner = Clone();
            sooner.Disk[path] = content;
            yield return sooner.Update(release, restore);
            var later = Update(release, restore);
            if (later.Written.Contains(path, names))
            {
                if (release.Live[path].IsPlayers && !restore) yield break;
            }
            else
            {
                if (later.Deleted.Contains(path, names)) yield break;
                later.Next.Disk[path] = content;
            }
            yield return later;
        }

        /// <summary>The same for an update that trusts the size and date of a file that was damaged without changing them.</summary>
        public Plan WithoutNoticing(string path, byte[] was, GameRelease release)
        {
            if (!Disk.TryGetValue(path, out var now)) return Update(release, false);
            var trusting = Clone();
            trusting.Disk[path] = was;
            var plan = trusting.Update(release, false);
            // Before a file is deleted or a player's file replaced, it is read again.
            if (plan.Deleted.Contains(path, names) || plan.Written.Contains(path, names) && release.Live[path].IsPlayers) return Update(release, false);
            if (!plan.Written.Contains(path, names)) plan.Next.Disk[path] = now;
            return plan;
        }
    }
}
