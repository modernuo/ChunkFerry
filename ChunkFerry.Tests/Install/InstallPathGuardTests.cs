using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Install;

public sealed class InstallPathGuardTests : IDisposable
{
    private static readonly string Hash = new('a', 64);

    private readonly string _base = Path.Combine(Path.GetTempPath(), "cf-guard-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _links = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Root => Path.Combine(_base, "install");
    private string Outside => Path.Combine(_base, "outside");
    private string Full(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public InstallPathGuardTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Outside);
    }

    public void Dispose()
    {
        foreach (var link in _links) TestLinks.RemoveLink(link);
        try { Directory.Delete(_base, true); } catch (IOException) { }
    }

    private void DirectoryLink(string relative)
    {
        var link = Full(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!TestLinks.TryDirectoryLink(link, Outside)) Assert.Skip("Cannot create a directory link here (no privilege).");
        _links.Add(link);
        Assert.True(InstallPathGuard.IsLink(link), $"{link} was created but is not a link");
    }

    private void Write(string fullPath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    [Fact]
    public void EnsureNoLinkInParents_RegularOrMissingComponents_Passes()
    {
        Write(Full("Data/sub/x.bin"), "x");
        InstallPathGuard.EnsureNoLinkInParents(Root, "Data/sub/x.bin");
        InstallPathGuard.EnsureNoLinkInParents(Root, "Data/new/deeper/y.bin"); // not created yet
        InstallPathGuard.EnsureNoLinkInParents(Root, "top.bin");
        Assert.False(InstallPathGuard.IsLink(Full("Data")));
        Assert.False(InstallPathGuard.IsLink(Full("Data/sub/x.bin")));
        Assert.False(InstallPathGuard.IsLink(Full("missing")));
    }

    [Fact]
    public void EnsureNoLinkInParents_LinkedParent_Throws()
    {
        DirectoryLink("Data/linked");

        var ex = Assert.Throws<UnsafeInstallPathException>(() => InstallPathGuard.EnsureNoLinkInParents(Root, "Data/linked/a/x.bin"));
        Assert.Equal("Data/linked/a/x.bin", ex.RelativePath);
        Assert.Equal("Data/linked", ex.LinkPath);
        // The leaf itself may be a link (commit replaces the entry): only parents are refused.
        InstallPathGuard.EnsureNoLinkInParents(Root, "Data/linked");
    }

    [Fact]
    public void InstallRootItselfALink_Allowed()
    {
        var linkedRoot = Path.Combine(_base, "root-link");
        if (!TestLinks.TryDirectoryLink(linkedRoot, Root)) Assert.Skip("Cannot create a directory link here (no privilege).");
        _links.Add(linkedRoot);
        Assert.True(InstallPathGuard.IsLink(linkedRoot));
        Write(Full("Data/x.bin"), "x");

        InstallPathGuard.EnsureNoLinkInParents(linkedRoot, "Data/x.bin");
    }

    [Fact]
    public void Lock_StateDirectoryIsLink_Refused()
    {
        DirectoryLink(".chunkferry");

        var ex = Assert.Throws<UnsafeInstallPathException>(() => InstallLock.Acquire(Root));
        Assert.Equal(".chunkferry", ex.LinkPath);
        Assert.Empty(Directory.GetFileSystemEntries(Outside)); // no lock file written through the link
    }

    private static CommitJournal Journal(IReadOnlyList<JournalMove> moves, IReadOnlyList<string> deletes, ManagedSet? managed = null) =>
        new(CommitJournal.CurrentSchema, "2.0", new string('2', 64), moves, deletes,
            new InstallState { Version = "2.0", ManifestSha256 = new string('2', 64), ManagedFiles = [.. moves.Select(m => m.To)] },
            managed ?? ManagedSet.Exact);

    [Fact]
    public async Task Replay_LinkAppearedBeforeReplay_MoveSkippedAsInconsistent()
    {
        Write(Full("keep.bin"), "old");
        Directory.CreateDirectory(InstallLayout.StagingDir(Root));
        File.WriteAllText(Path.Combine(InstallLayout.StagingDir(Root), "f000000.part"), "new x");
        File.WriteAllText(Path.Combine(InstallLayout.StagingDir(Root), "f000001.part"), "new keep");
        Write(Path.Combine(Outside, "old.bin"), "outside");
        var journal = Journal(
            [new JournalMove(".chunkferry/staging/f000000.part", "Data/x.bin", Hash),
             new JournalMove(".chunkferry/staging/f000001.part", "keep.bin",
                 Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("new keep"u8)))],
            ["Data/old.bin"]);
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        DirectoryLink("Data"); // appeared after the preflight, before the replay

        var warnings = new List<PatchWarning>();
        var result = await JournalReplayer.ReplayIfPresentAsync(Root, cache: null, warnings);

        Assert.NotNull(result);
        Assert.Equal(["Data/x.bin"], result.Inconsistent);
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Deleted);
        Assert.Equal("new keep", File.ReadAllText(Full("keep.bin")));
        Assert.Equal([Path.Combine(Outside, "old.bin")], Directory.GetFileSystemEntries(Outside)); // nothing written or deleted there
        Assert.Equal("outside", File.ReadAllText(Path.Combine(Outside, "old.bin")));
        Assert.Equal(2, warnings.Count(w => w.Code == PatchWarningCodes.LinkInPath));
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.Null((await InstallState.LoadAsync(Root, Ct)).State.Version); // forces a re-check
    }

    [Fact]
    public async Task Replay_DeleteOutsideManagedRules_RejectedJournalKept()
    {
        Write(Full("uo.cfg"), "player");
        await new InstallState { Version = "1.0", ManagedFiles = ["art.uop"] }.SaveAsync(Root, Ct);
        await CommitJournalStore.WriteAsync(Root, Journal([], ["uo.cfg"], UopPresets.VanillaUo), Ct);

        var ex = await Assert.ThrowsAsync<UnsafeCommitJournalException>(() =>
            JournalReplayer.ReplayIfPresentAsync(Root, cache: null, new List<PatchWarning>()));

        Assert.Equal("uo.cfg", ex.Path);
        Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.Equal("player", File.ReadAllText(Full("uo.cfg")));
        Assert.Equal("1.0", (await InstallState.LoadAsync(Root, Ct)).State.Version);
    }

    [Fact]
    public async Task Replay_DeletePreviouslyManagedOrInRules_Applied()
    {
        // uo.cfg is out of the rules but was managed by the previous install; gone.bin is inside the rules.
        Write(Full("uo.cfg"), "v1");
        Write(Full("gone.bin"), "v1");
        await new InstallState { Version = "1.0", ManagedFiles = ["uo.cfg"] }.SaveAsync(Root, Ct);
        var journal = Journal([], ["uo.cfg", "gone.bin"], UopPresets.VanillaUo);
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        Assert.Equal(UopPresets.VanillaUo.Rules, CommitJournalStore.TryRead(Root, out _)!.Managed!.Rules);

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, cache: null, new List<PatchWarning>());

        Assert.Equal(2, result!.Deleted);
        Assert.False(File.Exists(Full("uo.cfg")));
        Assert.False(File.Exists(Full("gone.bin")));
    }

    [Fact]
    public async Task Journal_InvalidManagedSet_Refused()
    {
        var journal = Journal([], ["gone.bin"], new ManagedSet { Mode = ManagedMode.Rules, Rules = [] });
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => CommitJournalStore.WriteAsync(Root, journal, Ct));
        Assert.Contains("managed", ex.Message);
    }
}
