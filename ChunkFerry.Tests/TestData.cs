namespace ChunkFerry.Tests;

/// <summary>
/// Locations of optional real-world test data, supplied through environment variables.
/// Tests that need them skip when the variables are unset.
/// </summary>
public static class TestData
{
    /// <summary>Current Ultima Online client directory (CHUNKFERRY_UO_CLIENT).</summary>
    public static string? UoClientPath { get; } = FromEnv("CHUNKFERRY_UO_CLIENT");

    /// <summary>Older Ultima Online client directory (CHUNKFERRY_UO_CLIENT_OLD).</summary>
    public static string? UoClientOldPath { get; } = FromEnv("CHUNKFERRY_UO_CLIENT_OLD");

    /// <summary>Ultima Online pack files directory (CHUNKFERRY_UO_PACKS).</summary>
    public static string? UoPacksPath { get; } = FromEnv("CHUNKFERRY_UO_PACKS");

    /// <summary>The pack folders under <see cref="UoPacksPath"/> in the current (zstd) format, oldest first.</summary>
    public static IReadOnlyList<string> CurrentPackVersions { get; } = ["classic-1.6", "classic-1.7", "classic-1.7.1"];

    /// <summary>The newest pack folder under <see cref="UoPacksPath"/>.</summary>
    public static string LatestPackVersion => CurrentPackVersions[^1];

    private static string? FromEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
