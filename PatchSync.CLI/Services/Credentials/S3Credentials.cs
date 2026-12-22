using System.Text.Json.Serialization;

namespace PatchSync.CLI.Services.Credentials;

/// <summary>
/// S3 credentials for secure storage.
/// Separate from S3Config to avoid accidentally serializing secrets to plaintext config.
/// </summary>
public sealed class S3Credentials
{
    public string? Endpoint { get; set; }
    public string? Bucket { get; set; }
    public string? Region { get; set; }
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public string? Prefix { get; set; }
    public string? PublicUrl { get; set; }

    /// <summary>Cloudflare API token for cache purging</summary>
    public string? CloudflareToken { get; set; }
}

/// <summary>
/// AOT-compatible JSON context for credentials. The camelCase, unindented shape is the stored format: the DPAPI blob
/// written before P7 holds exactly this JSON, so it must not change.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(S3Credentials))]
internal partial class CredentialJsonContext : JsonSerializerContext;
