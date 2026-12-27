using System.Text.Json;
using System.Text.Json.Serialization;
using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Internal;

namespace ChunkFerry.SDK.Install;

/// <summary>Persisted result of the last successful install (<c>.chunkferry/state.json</c>).</summary>
internal sealed record InstallState
{
    internal const int CurrentFormat = 2;

    /// <summary>Upper bound on <c>state.json</c>; a larger file is ignored without being read.</summary>
    internal const long MaxStateBytes = 512L * 1024 * 1024;

    public int Format { get; init; } = CurrentFormat;
    public string? Version { get; init; }
    public string? ManifestSha256 { get; init; }
    public DateTime? UpdatedUtc { get; init; }

    /// <summary>The channel of the last release installed from <c>channel.json</c>.</summary>
    public string? ChannelId { get; init; }

    /// <summary>The highest <c>channel.json</c> sequence installed from <see cref="ChannelId"/>.</summary>
    public long? ChannelSequence { get; init; }

    /// <summary>
    /// The highest sequence installed from each channel this install followed before <see cref="ChannelId"/>, so that
    /// switching away and back does not make an older <c>channel.json</c> acceptable. Null when there is none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, long>? OtherChannels { get; init; }

    /// <summary>The most entries in <see cref="OtherChannels"/>.</summary>
    internal const int MaxOtherChannels = 64;

    public IReadOnlyList<string> ManagedFiles { get; init; } = [];
    public IReadOnlyDictionary<string, string> OriginalHashes { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the state. A missing file gives an empty state. An oversized (<see cref="MaxStateBytes"/>), corrupt, unknown-version or
    /// unsafe-path file is treated as absent and reported through the warning; this never throws for bad content.
    /// A read-time <see cref="IOException"/> (permissions, sharing) propagates on purpose: it is not a content problem.
    /// </summary>
    public static async Task<(InstallState State, string? Warning)> LoadAsync(string installRoot, CancellationToken ct)
    {
        var path = InstallLayout.StatePath(installRoot);
        if (!File.Exists(path)) return (new InstallState(), null);

        InstallState? loaded;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (stream.Length > MaxStateBytes)
                return (new InstallState(), $"Ignoring oversized install state ({stream.Length} bytes).");
            loaded = await JsonSerializer.DeserializeAsync(stream, InstallStateJsonContext.Default.InstallState, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return (new InstallState(), $"Ignoring corrupt install state: {ex.Message}");
        }

        if (loaded is null) return (new InstallState(), "Ignoring empty install state.");
        return TryNormalize(loaded, out var normalized, out var problem)
            ? (normalized, null)
            : (new InstallState(), $"Ignoring install state with {problem}.");
    }

    /// <summary>
    /// Checks a deserialized (untrusted) state: known format, every path valid per <see cref="ManifestPath"/>, no
    /// case-only duplicate hash keys. On success <paramref name="normalized"/> has <see cref="OriginalHashes"/>
    /// rebuilt with the case-insensitive comparer, which deserialization loses.
    /// </summary>
    internal static bool TryNormalize(InstallState loaded, out InstallState normalized, out string? problem)
    {
        normalized = loaded;
        problem = null;
        if (loaded.Format != CurrentFormat)
        {
            problem = $"unknown format {loaded.Format}";
            return false;
        }

        if ((loaded.ChannelId is null) != (loaded.ChannelSequence is null) || loaded.ChannelSequence < 1
            || (loaded.OtherChannels is { } others && (others.Count > MaxOtherChannels || others.Values.Any(s => s < 1))))
        {
            problem = "an invalid channel record";
            return false;
        }

        try
        {
            foreach (var file in loaded.ManagedFiles.Concat(loaded.OriginalHashes.Keys))
            {
                if (!ManifestPath.IsValid(file, out var reason))
                {
                    problem = $"unsafe path '{file}': {reason}";
                    return false;
                }
            }

            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in loaded.OriginalHashes)
            {
                if (value is null || !hashes.TryAdd(key, value))
                {
                    problem = value is null ? $"null hash for '{key}'" : $"duplicate hash key '{key}'";
                    return false;
                }
            }

            normalized = loaded with { OriginalHashes = hashes };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NullReferenceException or InvalidOperationException)
        {
            problem = $"malformed content: {ex.Message}";
            return false;
        }
    }

    /// <summary>Writes atomically: tmp file, flush to disk, then move over the old file.</summary>
    public async Task SaveAsync(string installRoot, CancellationToken ct)
    {
        Directory.CreateDirectory(InstallLayout.StateDir(installRoot));
        var path = InstallLayout.StatePath(installRoot);
        var tmp = path + ".tmp";
        await using (var stream = TempFile.Create(tmp, async: true))
        {
            await JsonSerializer.SerializeAsync(stream, this with { Format = CurrentFormat },
                InstallStateJsonContext.Default.InstallState, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(InstallState))]
internal sealed partial class InstallStateJsonContext : JsonSerializerContext;
