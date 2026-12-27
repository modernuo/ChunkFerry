using System.Text.Json.Serialization;

namespace ChunkFerry.Common.Manifest;

/// <summary>
/// Strategy for updating a file.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UpdateStrategy>))]
public enum UpdateStrategy
{
    /// <summary>
    /// Update the file whenever it differs, downloading only the chunks the player does not have. The default.
    /// </summary>
    Delta,

    /// <summary>
    /// Same as <see cref="Delta"/>. Kept so that manifests and settings that name it stay valid.
    /// </summary>
    AlwaysCompressed,

    /// <summary>
    /// Same as <see cref="Delta"/>. Kept so that manifests and settings that name it stay valid.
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
