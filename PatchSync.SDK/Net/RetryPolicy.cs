using System.Net;
using PatchSync.Common.Release;
using PatchSync.SDK.Storage;

namespace PatchSync.SDK.Net;

/// <summary>
/// Bounded exponential backoff with full jitter (D10): <see cref="MaxAttempts"/> attempts, base
/// <see cref="BaseDelay"/>, capped at <see cref="MaxDelay"/>. A server's Retry-After is honoured up to the cap.
/// <see cref="Delay"/> and <see cref="Jitter"/> are seams so tests never sleep.
/// </summary>
public sealed class RetryPolicy
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public Func<double> Jitter { get; init; } = Random.Shared.NextDouble;

    /// <summary>The wait after attempt <paramref name="failedAttempt"/> (1-based) failed.</summary>
    public TimeSpan GetDelay(int failedAttempt, TimeSpan? retryAfter)
    {
        if (retryAfter is { } r) return r < TimeSpan.Zero ? TimeSpan.Zero : r < MaxDelay ? r : MaxDelay;
        var exponential = BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, failedAttempt - 1));
        var capped = Math.Min(MaxDelay.TotalMilliseconds, exponential);
        return TimeSpan.FromMilliseconds(capped * Jitter());
    }

    /// <summary>
    /// Whether retrying could help. Caller cancellation is never transient; an <see cref="OperationCanceledException"/>
    /// while <paramref name="ct"/> is not cancelled is a timeout (HttpClient's, or the storage provider's idle timeout).
    /// </summary>
    internal static bool IsTransient(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case OperationCanceledException:
                return !ct.IsCancellationRequested;
            case TransientHttpException:
                return true;
            case RedirectRefusedException:
                return false;
            case HttpRequestException http:
                return http.StatusCode is null || IsTransientStatus(http.StatusCode.Value);
            case RangeNotSatisfiedException:
            case ChunkIntegrityException:
            case InvalidDataException:
                return true;
            case FileNotFoundException:
            case DirectoryNotFoundException:
                return false;
            case IOException:
                return true;
            default:
                return false;
        }
    }

    internal static bool IsTransientStatus(HttpStatusCode status) =>
        status == HttpStatusCode.RequestTimeout || status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>Runs <paramref name="action"/>, retrying transient failures up to <see cref="MaxAttempts"/> attempts.</summary>
    internal async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await action(ct);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex, ct))
            {
                await Delay(GetDelay(attempt, (ex as TransientHttpException)?.RetryAfter), ct);
            }
        }
    }
}
