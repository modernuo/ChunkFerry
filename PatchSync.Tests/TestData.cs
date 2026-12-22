namespace PatchSync.Tests;

/// <summary>
/// Locations of optional real-world test data, supplied through environment variables.
/// Tests that need them skip when the variables are unset.
/// </summary>
public static class TestData
{
    /// <summary>Current Ultima Online client directory (PATCHSYNC_UO_CLIENT).</summary>
    public static string? UoClientPath { get; } = FromEnv("PATCHSYNC_UO_CLIENT");

    /// <summary>Older Ultima Online client directory (PATCHSYNC_UO_CLIENT_OLD).</summary>
    public static string? UoClientOldPath { get; } = FromEnv("PATCHSYNC_UO_CLIENT_OLD");

    /// <summary>Ultima Online pack files directory (PATCHSYNC_UO_PACKS).</summary>
    public static string? UoPacksPath { get; } = FromEnv("PATCHSYNC_UO_PACKS");

    private static string? FromEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
