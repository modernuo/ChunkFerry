using System.Text.Json.Serialization;

namespace ChunkFerry.CLI.Services.Credentials;

/// <summary>
/// S3 credentials as stored by the credential store; kept apart from the workspace config so secrets never land in it.
/// Where to publish comes from the publish profile alone.
/// </summary>
public sealed class S3Credentials
{
    /// <summary>Used only when the publish profile names no region.</summary>
    public string? Region { get; set; }
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }

    /// <summary>Only for temporary credentials (an assumed role, SSO). As secret as <see cref="SecretKey"/>.</summary>
    public string? SessionToken { get; set; }

    public string? CloudflareToken { get; set; }
}

/// <summary>Source-generated for NativeAOT; the camelCase, unindented shape is the stored format.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(S3Credentials))]
internal partial class CredentialJsonContext : JsonSerializerContext;
