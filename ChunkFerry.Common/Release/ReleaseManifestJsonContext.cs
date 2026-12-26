using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ChunkFerry.Common.Release;

/// <summary>Source-generated JSON context for <see cref="ReleaseManifest"/> (AOT-safe).</summary>
[JsonSerializable(typeof(ReleaseManifest))]
[JsonSerializable(typeof(ReleaseManifestHeader))]
[JsonSerializable(typeof(ManagedSet))]
[JsonSerializable(typeof(ManagedRule))]
[JsonSerializable(typeof(ManagedMode))]
[JsonSerializable(typeof(ManagedRuleKind))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class ReleaseManifestJsonContext : JsonSerializerContext;

/// <summary>
/// The manifest fields every format version keeps, so an old client can tell a newer release from a damaged one.
/// </summary>
internal sealed class ReleaseManifestHeader
{
    public int SchemaVersion { get; set; }
    public JsonElement Version { get; set; }
    public JsonElement Requires { get; set; }
}

/// <summary>
/// AOT-safe JSON metadata for the JSON inside <c>manifest.json.zst</c>: pass <see cref="TypeInfo"/> to <see cref="System.Text.Json.JsonSerializer"/>
/// to read or write a <see cref="ReleaseManifest"/> exactly as the SDK does (camelCase, compact, nulls omitted). For the file itself use <see cref="ReleaseMetadata"/>.
/// </summary>
public static class ReleaseManifestJson
{
    /// <summary>Serialization metadata for <see cref="ReleaseManifest"/>.</summary>
    public static JsonTypeInfo<ReleaseManifest> TypeInfo => ReleaseManifestJsonContext.Default.ReleaseManifest;
}
