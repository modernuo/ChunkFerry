using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChunkFerry.CLI.Services.Output;

/// <summary>
/// A camelCase string enum converter (AOT-safe: closed per enum) for the CLI's own JSON: the <c>--json</c> envelope
/// and the workspace files. Registered per enum in a context's options, so it wins over a PascalCase
/// <c>[JsonConverter]</c> on the enum type (the release manifest keeps its own casing).
/// </summary>
internal sealed class CamelCaseEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.CamelCase)
    where TEnum : struct, Enum;
