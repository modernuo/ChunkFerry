using ChunkFerry.SDK.Storage;

namespace ChunkFerry.Tests;

public class LocalStorageProviderTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lsp_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task GetAsync_RejectsSiblingPrefixDirectory()
    {
        var basePath = Path.Combine(_tempDir, "base");
        var sibling = Path.Combine(_tempDir, "base2");
        Directory.CreateDirectory(basePath);
        Directory.CreateDirectory(sibling);
        await File.WriteAllTextAsync(Path.Combine(sibling, "x"), "secret", Ct);

        var provider = new LocalStorageProvider(basePath);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetAsync("../base2/x", Ct));
    }
}
