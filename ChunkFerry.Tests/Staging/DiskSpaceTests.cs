using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Staging;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Staging;

public sealed class DiskSpaceTests : IDisposable
{
    private const long Margin = 64L * 1024 * 1024;

    private readonly ReleaseFixture _fx = new();
    private readonly string _install;

    public DiskSpaceTests()
    {
        _install = Path.Combine(_fx.Tree.Root, "install");
        Directory.CreateDirectory(_install);
    }

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(LoadedRelease Release, PatchPlan Plan)> FreshInstall()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(20_000, 1));
        _fx.Tree.Add("d/b.bin", TestTrees.Random(7_000, 2));
        await _fx.BuildAsync();
        var release = await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0",
            UnsignedManifestVerifier.Instance, Ct);
        var state = new InstallState();
        var cache = ChunkCache.Load(Path.Combine(_fx.Tree.Root, "cc.bin"), release.Manifest.Chunking, out _);
        var local = await LocalChunkIndex.BuildAsync(_install, IndexScope.ComputeSources(release.Manifest, ManagedScope.Create(release.Manifest), state),
            release.Manifest.Chunking, new FastCDCChunker(), FormatRegistry.Empty, cache, 2, null, Ct);
        return (release, PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions()));
    }

    [Fact]
    public void Preflight_Throws_WhenFreeBelowRequiredPlus64MiB()
    {
        const long required = 123_456;
        var ex = Assert.Throws<InsufficientDiskSpaceException>(() =>
            DiskSpace.EnsureAvailable(_install, required, _ => required + Margin - 1));
        Assert.Equal(required + Margin, ex.Required);
        Assert.Equal(required + Margin - 1, ex.Available);
        Assert.IsAssignableFrom<IOException>(ex);

        DiskSpace.EnsureAvailable(_install, required, _ => required + Margin);
    }

    [Fact]
    public void Preflight_ProbesTheInstallRoot()
    {
        string? probed = null;
        DiskSpace.EnsureAvailable(_install, 0, p => { probed = p; return long.MaxValue; });
        Assert.Equal(Path.GetFullPath(_install), probed);
    }

    [Fact]
    public void Preflight_DefaultProbe_ReportsSomeSpace()
    {
        // The OS probe answers for the temp volume: a real, positive number (not the "unknown" sentinel), and the
        // preflight accepts a zero-byte requirement against it.
        var free = DiskSpace.FreeBytes(_install);
        Assert.InRange(free, DiskSpace.SafetyMargin, long.MaxValue - 1);
        DiskSpace.EnsureAvailable(_install, 0);
    }

    [Fact]
    public async Task Preflight_SubtractsAlreadyAllocatedParts()
    {
        var (release, plan) = await FreshInstall();
        long total = plan.Staged.Sum(f => f.File.Size);

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        Assert.Equal(total, DiskSpace.RequiredBytes(plan, area));

        var first = plan.Staged[0];
        File.WriteAllBytes(area.GetStagedPath(first.FileIndex), new byte[first.File.Size / 2]);
        Assert.Equal(total - first.File.Size / 2, DiskSpace.RequiredBytes(plan, area));

        // A .part longer than its file counts as fully allocated, never negative.
        File.WriteAllBytes(area.GetStagedPath(first.FileIndex), new byte[first.File.Size + 50]);
        Assert.Equal(total - first.File.Size, DiskSpace.RequiredBytes(plan, area));

        await area.PrepareAsync(plan, Ct);
        Assert.Equal(0, DiskSpace.RequiredBytes(plan, area));
    }

    [Fact]
    public async Task Preflight_DirectoryAtTargetPath_Throws()
    {
        var (_, plan) = await FreshInstall();
        Directory.CreateDirectory(Path.Combine(_install, "a.bin"));
        DiskSpace.EnsureTargetPathsUsable(_install, plan); // an empty directory is removed by the commit
        File.WriteAllText(Path.Combine(_install, "a.bin", "player.txt"), "x");

        var ex = Assert.Throws<InstallPathConflictException>(() => DiskSpace.EnsureTargetPathsUsable(_install, plan));
        Assert.Equal("a.bin", ex.Path);
    }

    [Fact]
    public async Task Preflight_FileAtParentComponent_Throws()
    {
        var (_, plan) = await FreshInstall();
        File.WriteAllText(Path.Combine(_install, OperatingSystem.IsWindows() ? "D" : "d"), "unmanaged blocker");

        var ex = Assert.Throws<InstallPathConflictException>(() => DiskSpace.EnsureTargetPathsUsable(_install, plan));
        Assert.Equal("d/b.bin", ex.Path);
        Assert.Equal("d", ex.Existing);
    }

    [Fact]
    public async Task Preflight_ExistingFileAtTarget_IsFine()
    {
        var (_, plan) = await FreshInstall();
        Directory.CreateDirectory(Path.Combine(_install, "d"));
        File.WriteAllText(Path.Combine(_install, "d", "b.bin"), "old");
        DiskSpace.EnsureTargetPathsUsable(_install, plan);
    }

    [Fact]
    public async Task Preflight_SparsePart_CountsOnlyVerifiedSlots()
    {
        var (release, plan) = await FreshInstall();
        long total = plan.Staged.Sum(f => f.File.Size);
        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        var file = plan.Staged.MaxBy(f => f.Slots.Length)!;
        using (var part = File.OpenHandle(area.GetStagedPath(file.FileIndex), FileMode.CreateNew, FileAccess.ReadWrite))
        {
            if (OperatingSystem.IsWindows()) SetSparse(part);
            RandomAccess.SetLength(part, file.File.Size);
        }

        Assert.Equal(total, DiskSpace.RequiredBytes(plan, area));

        // Verified bytes need no more space, whatever a compressing file system reports.
        file.Slots[0] = file.Slots[0] with { Source = SlotSource.Staged };
        Assert.Equal(total - file.Slots[0].Length, DiskSpace.RequiredBytes(plan, area));
    }

    private static void SetSparse(SafeFileHandle handle)
    {
        const uint fsctlSetSparse = 0x900C4;
        if (!DeviceIoControl(handle, fsctlSetSparse, 0, 0, 0, 0, out _, 0))
            Assert.Skip("The file system has no sparse files.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, uint inputSize, nint output,
        uint outputSize, out uint returned, nint overlapped);
}
