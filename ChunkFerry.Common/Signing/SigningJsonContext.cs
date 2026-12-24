using System.Text.Json.Serialization;

namespace ChunkFerry.Common.Signing;

/// <summary>Source-generated JSON context for the signature envelope (AOT-safe).</summary>
[JsonSerializable(typeof(SignatureEntry[]))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SigningJsonContext : JsonSerializerContext;
