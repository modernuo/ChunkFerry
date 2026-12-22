using System.Text.Json.Serialization;

namespace PatchSync.Common.Manifest;

/// <summary>
/// Strategy for updating a file.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UpdateStrategy>))]
public enum UpdateStrategy
{
    /// <summary>
    /// Use delta patching with CDC signatures.
    /// Best for large files that change partially between versions.
    /// </summary>
    Delta,

    /// <summary>
    /// Always download compressed file (no delta).
    /// Best for compressed media (mp3, ogg, mp4) where delta is useless.
    /// </summary>
    AlwaysCompressed,

    /// <summary>
    /// Download full file if hash doesn't match.
    /// Best for small files where delta overhead isn't worth it.
    /// </summary>
    HashCheck,

    /// <summary>
    /// Never update this file (user-modifiable).
    /// File is created on first install but never overwritten.
    /// </summary>
    CreateOnly,

    /// <summary>
    /// Delete this file if it exists.
    /// Used for removing files from previous versions.
    /// </summary>
    Delete,

    /// <summary>
    /// Update only if the local file matches the original hash from install.
    /// If the user has modified the file (hash differs from BaseHash),
    /// preserve their changes and skip the update.
    /// Requires BaseHash to be set in the ManifestFile.
    /// </summary>
    UpdateIfNotModified
}
