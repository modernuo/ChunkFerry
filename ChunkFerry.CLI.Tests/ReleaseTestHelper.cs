using System.Text.Json;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// Builds real releases for the CLI tests.
/// </summary>
internal static class ReleaseTestHelper
{
    /// <summary>Writes {channelDir}/channel.json naming <paramref name="version"/>, bound to its manifest.json.zst in {channelDir}/versions/.</summary>
    public static void WriteChannelJson(string channelDir, string channelId, string version, long sequence = 1)
    {
        var manifest = File.ReadAllBytes(Path.Combine(channelDir, "versions", version, ReleaseLayout.ManifestFileName));
        File.WriteAllBytes(Path.Combine(channelDir, "channel.json"), ChannelPublisher.BuildChannelJsonBytes(channelId, version,
            ChannelPublisher.ManifestSha256(manifest), sequence, 0, 0, DateTime.UnixEpoch));
    }

    public static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>A workspace as `chunkferry init` with storage creates it (default config, channels, state, .gitignore).</summary>
    public static async Task<WorkspaceManager> InitWorkspaceAsync(string path, params string[] channels)
    {
        Directory.CreateDirectory(path);
        var manager = WorkspaceManager.ForPath(path);
        manager.CreateDirectoryStructure();
        if (channels.Length == 0) channels = ["prod", "beta"];
        foreach (var channel in channels)
            manager.CreateChannelStructure(channel);
        var config = WorkspaceService.CreateDefaultConfig("Test", "test", channels, null);
        foreach (var channel in channels)
        {
            config.PublishProfiles[$"{channel}-cdn"] = new PublishProfile
            {
                Endpoint = "https://s3.example.test",
                Bucket = "test-bucket",
                PublicUrl = $"https://{channel}.cdn.example.com",
            };
        }
        await manager.SaveConfigAsync(config);
        await manager.SaveStateAsync(new WorkspaceState());
        await manager.CreateGitIgnoreAsync();
        return manager;
    }

    public static string WriteTree(string root, params (string Path, byte[] Data)[] files)
    {
        Directory.CreateDirectory(root);
        foreach (var (path, data) in files)
        {
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, data);
        }
        return root;
    }

    /// <summary>Builds through the CLI service with fast compression.</summary>
    public static Task<WorkspaceBuildOutcome> BuildAsync(
        WorkspaceManager workspace, string channel, string version, string inputPath,
        BasedOnInfo? basedOn = null, BuildComparisonResult? comparison = null) =>
        new WorkspaceBuildService(workspace).BuildAsync(
            new WorkspaceBuildRequest
            {
                Channel = channel,
                Version = version,
                InputPath = inputPath,
                CompressionLevel = 3,
                BasedOn = basedOn,
                Comparison = comparison
            },
            progress: null,
            CancellationToken.None);

    /// <summary>
    /// Publishes through <see cref="ReleaseService"/> with <paramref name="target"/> standing in for the channel's S3 bucket.
    /// </summary>
    public static Task<ServiceResult<PublishResult>> PublishAsync(WorkspaceManager workspace, string channel, string version,
        IUploadTarget target, bool skipChannelJson = false) =>
        new ReleaseService(CredentialStoreFactory.CreateDefault(), null, _ => target).PublishAsync(
            new PublishRequest(workspace.WorkspacePath, channel, version, PublishTarget.ChannelProfile, SkipChannelJson: skipChannelJson),
            null, CancellationToken.None);

    /// <summary>
    /// Builds a version from generated files (sizes honoured, content seeded by path), then pins the
    /// requested strategies in the manifest the way a strategy edit would.
    /// </summary>
    public static async Task<WorkspaceBuildOutcome> BuildVersionAsync(
        WorkspaceManager workspace, string channel, string version,
        params (string Path, long Size, UpdateStrategy Strategy)[] files)
    {
        var input = Path.Combine(Path.GetTempPath(), "chunkferry_src_" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteTree(input, files.Select(f => (f.Path, Random((int)f.Size, f.Path.GetHashCode()))).ToArray());
            var outcome = await BuildAsync(workspace, channel, version, input);

            var manifestPath = workspace.GetManifestPath(channel, version);
            var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(manifestPath));
            var edited = manifest with
            {
                Files = manifest.Files.Select(f =>
                {
                    var want = files.First(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase));
                    return f with { Strategy = want.Strategy };
                }).ToList()
            };
            File.WriteAllBytes(manifestPath,
                ReleaseMetadata.EncodeManifest(edited));
            return outcome;
        }
        finally
        {
            Directory.Delete(input, true);
        }
    }

    /// <summary>
    /// Loads and fully validates a workspace version the way a client would (ManifestLoader over local storage).
    /// The version is the directory name, as in the workspace layout.
    /// </summary>
    public static Task<LoadedRelease> LoadAsync(string versionDirectory) =>
        ManifestLoader.LoadAsync(new LocalStorageProvider(versionDirectory), "",
            Path.GetFileName(Path.TrimEndingDirectorySeparator(versionDirectory)), UnsignedManifestVerifier.Instance, CancellationToken.None);
}
