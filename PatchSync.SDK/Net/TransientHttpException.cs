using System.Net;

namespace PatchSync.SDK.Net;

/// <summary>
/// An HTTP response worth retrying (408, 429 or 5xx). <see cref="HttpRequestException.StatusCode"/> carries the
/// status; <see cref="RetryAfter"/> is the server's requested wait, if it sent one.
/// </summary>
public sealed class TransientHttpException(HttpStatusCode? status, TimeSpan? retryAfter)
    : HttpRequestException($"The server answered {(status is { } s ? $"{(int)s} {s}" : "with a transient error")}.", null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
