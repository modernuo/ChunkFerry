namespace ChunkFerry.SDK.Install;

/// <summary>Locations of all client-side state, which lives only under <c>{installRoot}/.chunkferry/</c>.</summary>
internal static class InstallLayout
{
    public const string StateDirectory = ".chunkferry";

    public static string StateDir(string root) => Path.Combine(root, StateDirectory);
    public static string LockPath(string root) => Path.Combine(StateDir(root), "lock");
    public static string StatePath(string root) => Path.Combine(StateDir(root), "state.json");
    public static string ChunkCachePath(string root) => Path.Combine(StateDir(root), "chunkcache.bin");
    public static string InstalledReleasePath(string root) => Path.Combine(StateDir(root), "release.bin");
    public static string StagingDir(string root) => Path.Combine(StateDir(root), "staging");
    public static string JournalPath(string root) => Path.Combine(StateDir(root), "journal.json");
}
