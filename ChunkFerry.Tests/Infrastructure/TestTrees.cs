namespace ChunkFerry.Tests.Infrastructure;

/// <summary>Deterministic synthetic file trees for builder tests.</summary>
public sealed class TestTrees : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "pstree-" + Guid.NewGuid().ToString("N"));
    public string Source => Path.Combine(Root, "src");
    public string Output(string name = "out") => Path.Combine(Root, name);

    public TestTrees() => Directory.CreateDirectory(Source);

    public static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public string Add(string relativePath, byte[] content)
    {
        var path = Path.Combine(Source, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}
