using System.Text.Json.Serialization;

namespace ChunkFerry.Common.Manifest;

/// <summary>
/// Strategy for updating a file.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UpdateStrategy>))]
public enum UpdateStrategy
{
    /// <summary>
    /// Delta-patch from CDC chunks; for large files that change partially.
    /// </summary>
    Delta,

    /// <summary>
    /// Always download the whole compressed file; for media where deltas do not help.
    /// </summary>
    AlwaysCompressed,

    /// <summary>
    /// Download the whole file when its hash differs; for small files.
    /// </summary>
    HashCheck,

    /// <summary>
    /// Create on first install, never overwrite (user-modifiable).
    /// </summary>
    CreateOnly,

    /// <summary>
    /// Delete the file if it exists.
    /// </summary>
    Delete,

    /// <summary>
    /// Update only if the local file still matches BaseHash; user edits are kept.
    /// </summary>
    UpdateIfNotModified
}
