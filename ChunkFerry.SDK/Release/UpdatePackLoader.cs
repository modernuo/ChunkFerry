using System.Security.Cryptography;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.SDK.Release;

/// <summary>Loads a channel's current release from what the install already has plus an update pack.</summary>
internal static class UpdatePackLoader
{
    /// <summary>
    /// The channel's release, or null when the install has no usable saved release or the channel no pack for it. The result
    /// is the one channel.json pins: its snapshot has <see cref="ChannelInfo.CurrentReleaseSha256"/>.
    /// </summary>
    /// <exception cref="InvalidReleaseException">The pack or the saved release is malformed or does not give the pinned release.</exception>
    public static async Task<LoadedRelease?> TryLoadAsync(IStorageProvider storage, ChannelInfo channel, string installRoot, CancellationToken ct)
    {
        var (state, _) = await InstallState.LoadAsync(installRoot, ct).ConfigureAwait(false);
        var from = state.ManifestSha256?.ToLowerInvariant();
        var current = from == channel.CurrentManifestSha256;
        var pack = current ? null : channel.Updates.FirstOrDefault(u => u.From == from);
        if (!current && pack is null) return null;
        if (InstalledSnapshot.TryLoad(installRoot, from) is not { } installed) return null;

        var prefix = ReleaseLayout.VersionPrefix(channel.CurrentVersion);
        var snapshot = installed;
        byte[] file = [];
        if (pack is not null)
        {
            file = await CappedRead.ReadAsync(storage, prefix + ReleaseLayout.UpdatePackPath(from!), pack.Size, ct).ConfigureAwait(false);
            if (file.Length != pack.Size || Convert.ToHexStringLower(SHA256.HashData(file)) != pack.Sha256)
                throw new InvalidReleaseException("The update pack does not match channel.json (stale CDN cache?)");
            snapshot = UpdatePackFormat.ApplySnapshot(file, installed);
        }
        if (ReleaseSnapshot.Sha256(snapshot) != channel.CurrentReleaseSha256)
            throw new InvalidReleaseException("The release rebuilt from the install does not match channel.json.");

        var (manifest, table) = ReleaseSnapshot.Decode(snapshot);
        ReleaseValidator.Validate(manifest, table);
        if (manifest.Version != channel.CurrentVersion)
            throw new InvalidReleaseException($"The release is version '{manifest.Version}', but channel.json names '{channel.CurrentVersion}'.");

        UpdatePatches? patches = null;
        if (pack is not null)
        {
            var baseTable = ReleaseSnapshot.Decode(installed).Table;
            var (list, dataSize) = UpdatePackFormat.ReadPatches(file, baseTable, table);
            if (list.Count > 0) patches = new UpdatePatches(ReleaseLayout.UpdateDataPath(from!), dataSize, list, baseTable);
        }
        return new LoadedRelease(manifest, table, prefix, channel.CurrentManifestSha256)
        {
            ManifestJson = ReleaseSnapshot.ManifestJson(snapshot).ToArray(),
            Patches = patches,
            IsInstalledSnapshot = pack is null,
            ChannelId = channel.ChannelId,
            ChannelSequence = channel.Sequence,
        };
    }
}
