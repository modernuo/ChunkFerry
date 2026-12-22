using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PatchSync.CLI.Storage;

/// <summary>
/// Client for Cloudflare Cache Purge API.
/// Requires an API token with Zone.Cache Purge permission.
/// </summary>
public sealed class CloudflarePurgeClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _zoneId;
    private const string BaseUrl = "https://api.cloudflare.com/client/v4";

    /// <summary>Most URLs Cloudflare accepts in one purge request on non-Enterprise plans.</summary>
    internal const int MaxUrlsPerRequest = 30;

    public CloudflarePurgeClient(string zoneId, string apiToken) : this(zoneId, apiToken, null) { }

    /// <summary>Test seam: sends through <paramref name="handler"/> instead of the network.</summary>
    internal CloudflarePurgeClient(string zoneId, string apiToken, HttpMessageHandler? handler)
    {
        if (string.IsNullOrEmpty(zoneId))
            throw new ArgumentNullException(nameof(zoneId));
        if (string.IsNullOrEmpty(apiToken))
            throw new ArgumentNullException(nameof(apiToken));

        _zoneId = Uri.EscapeDataString(zoneId);
        _httpClient = new HttpClient(handler ?? new HttpClientHandler())
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiToken);
    }

    private string PurgeUrl => $"{BaseUrl}/zones/{_zoneId}/purge_cache";

    /// <summary>
    /// Purges specific URLs from Cloudflare cache, <see cref="MaxUrlsPerRequest"/> per request. Failed batches are
    /// reported in <see cref="PurgeResult.Errors"/>; only cancellation throws.
    /// </summary>
    public async Task<PurgeResult> PurgeUrlsAsync(
        IEnumerable<string> urls,
        CancellationToken cancellationToken = default)
    {
        var urlList = urls.ToList();
        if (urlList.Count == 0)
            return new PurgeResult { Success = true, PurgedCount = 0 };

        var totalPurged = 0;
        var errors = new List<string>();

        foreach (var batch in urlList.Chunk(MaxUrlsPerRequest))
        {
            var json = JsonSerializer.Serialize(new CloudflarePurgeRequest { Files = batch },
                CloudflareJsonContext.Default.CloudflarePurgeRequest);
            var (_, error) = await PostAsync(json, cancellationToken);
            if (error is null) totalPurged += batch.Length;
            else errors.Add(error);
        }

        return new PurgeResult
        {
            Success = errors.Count == 0,
            PurgedCount = totalPurged,
            Errors = errors
        };
    }

    /// <summary>
    /// Purges all content with a URL prefix (Enterprise only).
    /// </summary>
    public async Task<PurgeResult> PurgeByPrefixAsync(
        string urlPrefix,
        CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(new CloudflarePrefixPurgeRequest { Prefixes = [urlPrefix] },
            CloudflareJsonContext.Default.CloudflarePrefixPurgeRequest);
        var (result, error) = await PostAsync(json, cancellationToken);
        if (error is null)
            return new PurgeResult { Success = true, PurgedCount = 1, Message = $"Purged prefix: {urlPrefix}" };

        // 1019: the feature is not available on this plan.
        if (result?.Errors?.FirstOrDefault()?.Code == 1019)
            error = "Prefix purge requires Cloudflare Enterprise. Use specific URL purge instead.";
        return new PurgeResult { Success = false, Errors = [error] };
    }

    /// <summary>
    /// Purges everything in the zone. Use sparingly as it clears all cached content.
    /// </summary>
    public async Task<PurgeResult> PurgeEverythingAsync(CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(new CloudflarePurgeEverythingRequest { PurgeEverything = true },
            CloudflareJsonContext.Default.CloudflarePurgeEverythingRequest);
        var (_, error) = await PostAsync(json, cancellationToken);
        return error is null
            ? new PurgeResult { Success = true, Message = "Purged all cached content" }
            : new PurgeResult { Success = false, Errors = [error] };
    }

    /// <summary>
    /// Verifies the API token has correct permissions.
    /// </summary>
    public async Task<bool> VerifyTokenAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync(
                $"{BaseUrl}/zones/{_zoneId}",
                cancellationToken);

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Posts a purge body. Returns the parsed response and, unless Cloudflare reported success, an error: Cloudflare's
    /// messages, else the HTTP status. Transport failures and non-JSON bodies are errors, not exceptions.
    /// </summary>
    private async Task<(CloudflareApiResponse? Result, string? Error)> PostAsync(string json, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(PurgeUrl, content, ct);
            CloudflareApiResponse? result = null;
            try
            {
                result = await response.Content.ReadFromJsonAsync(CloudflareJsonContext.Default.CloudflareApiResponse, ct);
            }
            catch (JsonException)
            {
            }

            if (result?.Success == true && response.IsSuccessStatusCode) return (result, null);
            var messages = result?.Errors?.Select(e => e?.Message).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
            return (result, messages is { Count: > 0 }
                ? string.Join("; ", messages)
                : $"Cloudflare returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (null, ex is TaskCanceledException ? "The Cloudflare request timed out." : ex.Message);
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

/// <summary>
/// Result of a cache purge operation
/// </summary>
public sealed class PurgeResult
{
    public bool Success { get; init; }
    public int PurgedCount { get; init; }
    public string? Message { get; init; }
    public List<string> Errors { get; init; } = [];
}

// JSON serialization types for Cloudflare API

internal sealed class CloudflarePurgeRequest
{
    [JsonPropertyName("files")]
    public string[] Files { get; set; } = [];
}

internal sealed class CloudflarePrefixPurgeRequest
{
    [JsonPropertyName("prefixes")]
    public string[] Prefixes { get; set; } = [];
}

internal sealed class CloudflarePurgeEverythingRequest
{
    [JsonPropertyName("purge_everything")]
    public bool PurgeEverything { get; set; }
}

internal sealed class CloudflareApiResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("errors")]
    public List<CloudflareError>? Errors { get; set; }
}

internal sealed class CloudflareError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";
}

/// <summary>
/// JSON serialization context for Cloudflare API types (AOT-compatible)
/// </summary>
[JsonSerializable(typeof(CloudflarePurgeRequest))]
[JsonSerializable(typeof(CloudflarePrefixPurgeRequest))]
[JsonSerializable(typeof(CloudflarePurgeEverythingRequest))]
[JsonSerializable(typeof(CloudflareApiResponse))]
[JsonSerializable(typeof(CloudflareError))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
internal partial class CloudflareJsonContext : JsonSerializerContext
{
}
