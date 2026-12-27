using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// FileOperationsService: per-file strategy edits within built versions.
/// </summary>
public class FileOperationsServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly WorkspaceManager _workspace;
    private readonly FileOperationsService _service;

    public FileOperationsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chunkferry_fileops_test_{Guid.NewGuid():N}");
        _workspace = ReleaseTestHelper.InitWorkspaceAsync(_tempDir).GetAwaiter().GetResult();
        _service = new FileOperationsService(_workspace);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region ListFilesAsync Tests

    [Fact]
    public async Task ListFilesAsync_ReturnsAllFiles()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("file1.txt", 100, "hash1", UpdateStrategy.Delta),
            ("file2.dll", 5000, "hash2", UpdateStrategy.HashCheck),
            ("data.pak", 100000, "hash3", UpdateStrategy.AlwaysCompressed));

        var files = await _service.ListFilesAsync("prod", "1.0.0", TestContext.Current.CancellationToken);

        Assert.Equal(3, files.Count);
        Assert.Contains(files, f => f.Path == "file1.txt" && f.Strategy == UpdateStrategy.Delta);
        Assert.Contains(files, f => f.Path == "file2.dll" && f.Strategy == UpdateStrategy.HashCheck);
        Assert.Contains(files, f => f.Path == "data.pak" && f.Strategy == UpdateStrategy.AlwaysCompressed);
    }

    [Fact]
    public async Task ListFilesAsync_ReflectsOverrides()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("config.ini", 100, "hash1", UpdateStrategy.Delta));

        await _service.SetStrategyAsync("prod", "1.0.0", "config.ini", UpdateStrategy.CreateOnly, "User setting", TestContext.Current.CancellationToken);

        var files = await _service.ListFilesAsync("prod", "1.0.0", TestContext.Current.CancellationToken);

        var configFile = files.Single(f => f.Path == "config.ini");
        Assert.Equal(UpdateStrategy.CreateOnly, configFile.Strategy);
        Assert.True(configFile.IsOverride);
        Assert.Equal("User setting", configFile.OverrideReason);
    }

    [Fact]
    public async Task ListFilesAsync_ThrowsWhenManifestNotFound()
    {
        _workspace.CreateChannelStructure("prod");
        _workspace.CreateVersionStructure("prod", "1.0.0");
        // Don't create manifest

        await Assert.ThrowsAsync<WorkspaceException>(() =>
            _service.ListFilesAsync("prod", "1.0.0", TestContext.Current.CancellationToken));
    }

    #endregion

    #region SetStrategyAsync Tests

    [Fact]
    public async Task SetStrategy_LeavesRemovedFilesAlone()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("game.exe", 10000, "hash1", UpdateStrategy.Delta), ("old.dat", 0, "hash2", UpdateStrategy.Delete));
        var ct = TestContext.Current.CancellationToken;

        Assert.False((await _service.SetStrategyAsync("prod", "1.0.0", "old.dat", UpdateStrategy.CreateOnly, cancellationToken: ct)).Success);
        var batch = await _service.SetStrategyBatchAsync("prod", "1.0.0", "**", UpdateStrategy.CreateOnly, null, ct);

        Assert.Equal((1, 0), (batch.SuccessCount, batch.FailedCount));
        Assert.Equal(UpdateStrategy.Delete, (await _service.ListFilesAsync("prod", "1.0.0", ct)).Single(f => f.Path == "old.dat").Strategy);
    }

    [Fact]
    public async Task SetStrategy_WhileTheVersionIsPublished_Fails()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0", ("game.exe", 10000, "hash1", UpdateStrategy.Delta));
        using var held = BuildLock.TryAcquire(_workspace.GetVersionPath("prod", "1.0.0"));

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "game.exe", UpdateStrategy.CreateOnly,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task SetStrategyAsync_ChangesStrategy()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("game.exe", 10000, "hash1", UpdateStrategy.Delta));

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "game.exe", UpdateStrategy.AlwaysCompressed, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(UpdateStrategy.Delta, result.PreviousStrategy);
        Assert.Equal(UpdateStrategy.AlwaysCompressed, result.NewStrategy);
    }

    [Fact]
    public async Task SetStrategyAsync_CreatesOverrideInMetadata()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("file.txt", 100, "hash1", UpdateStrategy.Delta));

        await _service.SetStrategyAsync("prod", "1.0.0", "file.txt", UpdateStrategy.HashCheck, "Performance", TestContext.Current.CancellationToken);

        var metadata = await _workspace.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);
        Assert.NotNull(metadata?.FileOverrides);
        Assert.Contains("file.txt", metadata.FileOverrides.Keys);
        Assert.Equal(UpdateStrategy.HashCheck, metadata.FileOverrides["file.txt"].Strategy);
        Assert.Equal("Performance", metadata.FileOverrides["file.txt"].Reason);
    }

    [Fact]
    public async Task FileOperations_SetStrategy_PreservesChunkTableValidity()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("game.exe", 200000, "hash1", UpdateStrategy.Delta),
            ("config.ini", 100, "hash2", UpdateStrategy.HashCheck));
        var versionDir = _workspace.GetVersionPath("prod", "1.0.0");
        var chunkTableBefore = await File.ReadAllBytesAsync(Path.Combine(versionDir, "chunks.bin.zst"), TestContext.Current.CancellationToken);

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "game.exe", UpdateStrategy.AlwaysCompressed, cancellationToken: TestContext.Current.CancellationToken);
        var batch = await _service.SetStrategyBatchAsync("prod", "1.0.0", "*.ini", UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);

        // chunks.bin.zst is untouched, and the edited release still loads and validates
        Assert.True(result.Success);
        Assert.Equal(1, batch.SuccessCount);
        Assert.Equal(chunkTableBefore, await File.ReadAllBytesAsync(Path.Combine(versionDir, "chunks.bin.zst"), TestContext.Current.CancellationToken));
        var loaded = await ReleaseTestHelper.LoadAsync(versionDir);
        var exe = loaded.Manifest.Files.Single(f => f.Path == "game.exe");
        Assert.Equal(UpdateStrategy.AlwaysCompressed, exe.Strategy);
        Assert.True(exe.IsStrategyOverride);
        Assert.Equal(UpdateStrategy.CreateOnly, loaded.Manifest.Files.Single(f => f.Path == "config.ini").Strategy);
    }

    [Fact]
    public async Task SetStrategyAsync_RejectsDelete()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0", ("game.exe", 200000, "hash1", UpdateStrategy.Delta));

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "game.exe", UpdateStrategy.Delete, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        await ReleaseTestHelper.LoadAsync(_workspace.GetVersionPath("prod", "1.0.0"));
    }

    [Fact]
    public async Task SetStrategyAsync_FailsForMissingFile()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("existing.txt", 100, "hash1", UpdateStrategy.Delta));

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "nonexistent.txt", UpdateStrategy.HashCheck, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("not found", result.Message);
    }

    [Fact]
    public async Task SetStrategyAsync_CaseInsensitivePathMatch()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("Data/Config.ini", 100, "hash1", UpdateStrategy.Delta));

        var result = await _service.SetStrategyAsync("prod", "1.0.0", "data/config.ini", UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
    }

    #endregion

    #region SetStrategyBatchAsync Tests

    [Fact]
    public async Task SetStrategyBatchAsync_ChangesMultipleFiles()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("textures/tex1.png", 1000, "hash1", UpdateStrategy.Delta),
            ("textures/tex2.png", 2000, "hash2", UpdateStrategy.Delta),
            ("models/model.obj", 5000, "hash3", UpdateStrategy.Delta));

        var result = await _service.SetStrategyBatchAsync("prod", "1.0.0", "*.png", UpdateStrategy.AlwaysCompressed, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.SuccessCount);
        Assert.Equal(0, result.FailedCount);
    }

    [Fact]
    public async Task SetStrategyBatchAsync_DirectoryPattern()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("textures/tex1.png", 1000, "hash1", UpdateStrategy.Delta),
            ("textures/tex2.jpg", 2000, "hash2", UpdateStrategy.Delta),
            ("models/model.obj", 5000, "hash3", UpdateStrategy.Delta));

        var result = await _service.SetStrategyBatchAsync("prod", "1.0.0", "textures/*", UpdateStrategy.AlwaysCompressed, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.SuccessCount);
    }

    [Fact]
    public async Task FileOperationsService_SetStrategyByPattern_UsesGlobSemantics()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("Data/a.mul", 1000, "hash1", UpdateStrategy.Delta),
            ("Data/sub/a.mul", 1000, "hash2", UpdateStrategy.Delta),
            ("OldData/a.mul", 1000, "hash3", UpdateStrategy.Delta),
            ("uo.cfgx", 100, "hash4", UpdateStrategy.Delta),
            ("UO.CFG", 100, "hash5", UpdateStrategy.Delta));

        var result = await _service.SetStrategyBatchAsync("prod", "1.0.0", "Data/*.mul", UpdateStrategy.AlwaysCompressed, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["Data/a.mul"], result.Results.Select(r => r.Path));

        // A pattern without '/' floats, matches case-insensitively and must consume the whole name (no substring match).
        result = await _service.SetStrategyBatchAsync("prod", "1.0.0", "*.cfg", UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["UO.CFG"], result.Results.Select(r => r.Path));

        var files = await _service.ListFilesAsync("prod", "1.0.0", TestContext.Current.CancellationToken);
        Assert.Equal(UpdateStrategy.Delta, files.Single(f => f.Path == "Data/sub/a.mul").Strategy);
        Assert.Equal(UpdateStrategy.Delta, files.Single(f => f.Path == "OldData/a.mul").Strategy);
    }

    [Theory]
    [InlineData("Data\\*.mul")]
    [InlineData("[ab].mul")]
    [InlineData("!*.mul")]
    [InlineData("Data//*.mul")]
    public async Task SetStrategyBatchAsync_InvalidPattern_FailsWithReason_ManifestUntouched(string pattern)
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0", ("Data/a.mul", 1000, "hash1", UpdateStrategy.Delta));
        var manifestBefore = await File.ReadAllBytesAsync(_workspace.GetManifestPath("prod", "1.0.0"), TestContext.Current.CancellationToken);

        var result = await _service.SetStrategyBatchAsync("prod", "1.0.0", pattern, UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.SuccessCount);
        Assert.Equal(1, result.FailedCount);
        var failure = Assert.Single(result.Results);
        Assert.False(failure.Success);
        Assert.Equal(pattern, failure.Path);
        Assert.Contains("Invalid pattern", failure.Message);
        Assert.Equal(manifestBefore, await File.ReadAllBytesAsync(_workspace.GetManifestPath("prod", "1.0.0"), TestContext.Current.CancellationToken));
    }

    #endregion

    #region RemoveOverrideAsync Tests

    [Fact]
    public async Task RemoveOverrideAsync_RemovesExistingOverride()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("file.txt", 100, "hash1", UpdateStrategy.Delta));
        await _service.SetStrategyAsync("prod", "1.0.0", "file.txt", UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);

        var result = await _service.RemoveOverrideAsync("prod", "1.0.0", "file.txt", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(UpdateStrategy.CreateOnly, result.PreviousStrategy);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("set")]
    [InlineData("remove")]
    public async Task VersionMetadata_UnknownStrategy_FailsCleanly_NamingTheField(string operation)
    {
        // An unknown strategy in a version.json override is a workspace error naming the file and the field.
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("file.txt", 100, "hash1", UpdateStrategy.Delta));
        await _service.SetStrategyAsync("prod", "1.0.0", "file.txt", UpdateStrategy.CreateOnly, cancellationToken: TestContext.Current.CancellationToken);
        var path = _workspace.GetVersionMetadataPath("prod", "1.0.0");
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.Contains("\"createOnly\"", json);
        await File.WriteAllTextAsync(path, json.Replace("\"createOnly\"", "\"Frobnicate\"", StringComparison.Ordinal), TestContext.Current.CancellationToken);

        Task act() => operation switch
        {
            "list" => _service.ListFilesAsync("prod", "1.0.0"),
            "set" => _service.SetStrategyAsync("prod", "1.0.0", "file.txt", UpdateStrategy.HashCheck),
            _ => _service.RemoveOverrideAsync("prod", "1.0.0", "file.txt"),
        };
        var ex = await Assert.ThrowsAsync<WorkspaceException>(act);
        Assert.Contains(WorkspaceManager.VersionMetadataFileName, ex.Message);
        Assert.Contains("strategy", ex.Message);
        Assert.IsType<System.Text.Json.JsonException>(ex.InnerException);
    }

    [Fact]
    public async Task RemoveOverrideAsync_FailsIfNoOverride()
    {
        await SetupVersionWithFilesAsync("prod", "1.0.0",
            ("file.txt", 100, "hash1", UpdateStrategy.Delta));

        var result = await _service.RemoveOverrideAsync("prod", "1.0.0", "file.txt", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("No override", result.Message);
    }

    #endregion

    #region Helper Methods

    // Builds a real release; sizes are honoured, hashes are computed, strategies are pinned as given.
    private async Task SetupVersionWithFilesAsync(
        string channel,
        string version,
        params (string path, long size, string hash, UpdateStrategy strategy)[] files)
    {
        _workspace.CreateChannelStructure(channel);
        await ReleaseTestHelper.BuildVersionAsync(_workspace, channel, version,
            files.Select(f => (f.path, f.size, f.strategy)).ToArray());
    }

    #endregion
}
