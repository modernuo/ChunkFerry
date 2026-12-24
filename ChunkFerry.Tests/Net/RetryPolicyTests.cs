using System.Net;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.Tests.Net;

public sealed class RetryPolicyTests
{
    [Fact]
    public void GetDelay_DoublesAndCapsAt30s()
    {
        var policy = new RetryPolicy { Jitter = () => 1.0 };
        Assert.Equal(TimeSpan.FromMilliseconds(500), policy.GetDelay(1, null));
        Assert.Equal(TimeSpan.FromSeconds(1), policy.GetDelay(2, null));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetDelay(3, null));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetDelay(4, null));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.GetDelay(5, null));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetDelay(10, null));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetDelay(5000, null));
    }

    [Fact]
    public void GetDelay_FullJitter_ScalesFromZero()
    {
        var policy = new RetryPolicy { Jitter = () => 0.5 };
        Assert.Equal(TimeSpan.FromSeconds(1), policy.GetDelay(3, null));
        Assert.Equal(TimeSpan.Zero, new RetryPolicy { Jitter = () => 0 }.GetDelay(3, null));
    }

    [Fact]
    public void GetDelay_HonoursRetryAfterCapped()
    {
        var policy = new RetryPolicy { Jitter = () => 0.1 };
        Assert.Equal(TimeSpan.FromSeconds(7), policy.GetDelay(1, TimeSpan.FromSeconds(7)));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetDelay(1, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void GetDelay_NegativeRetryAfter_ClampsToZero() =>
        Assert.Equal(TimeSpan.Zero, new RetryPolicy().GetDelay(1, TimeSpan.FromSeconds(-5)));

    private sealed class StubHandler(Action<HttpResponseMessage> configure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new ByteArrayContent([]) };
            configure(response);
            return Task.FromResult(response);
        }
    }

    private static async Task<TransientHttpException> RetryAfterOf(Action<HttpResponseMessage> configure)
    {
        using var client = new HttpClient(new StubHandler(configure)) { BaseAddress = new Uri("http://cdn.test/") };
        using var provider = new HttpStorageProvider(client, supportsMultiRange: false);
        return await Assert.ThrowsAsync<TransientHttpException>(() => provider.GetAsync("a.bin"));
    }

    [Fact]
    public async Task RetryAfter_HttpDate_BecomesPositiveDelta()
    {
        var ex = await RetryAfterOf(r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(60)));
        Assert.InRange(ex.RetryAfter!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(61));
    }

    [Fact]
    public async Task RetryAfter_PastHttpDate_IsZero()
    {
        var ex = await RetryAfterOf(r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-5)));
        Assert.Equal(TimeSpan.Zero, ex.RetryAfter);
    }

    [Fact]
    public async Task RetryAfter_NoHeader_IsNull()
    {
        var ex = await RetryAfterOf(_ => { });
        Assert.Null(ex.RetryAfter);
    }

    public static TheoryData<string, bool> Cases => new()
    {
        { "503", true }, { "500", true }, { "429", true }, { "408", true },
        { "404", false }, { "403", false },
        { "network", true }, { "timeout", true }, { "user-cancel", false },
        { "integrity", true }, { "invaliddata", true }, { "rangenotsatisfied", true },
        { "io", true }, { "other", false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void IsTransient_Classification(string kind, bool expected)
    {
        using var cts = new CancellationTokenSource();
        Exception ex;
        switch (kind)
        {
            case "user-cancel":
                cts.Cancel();
                ex = new OperationCanceledException(cts.Token);
                break;
            case "timeout": ex = new TaskCanceledException("timeout"); break;
            case "network": ex = new HttpRequestException("reset"); break;
            case "integrity": ex = new ChunkIntegrityException(3, "bad"); break;
            case "invaliddata": ex = new InvalidDataException("bad frame"); break;
            case "rangenotsatisfied": ex = new RangeNotSatisfiedException("200"); break;
            case "io": ex = new IOException("truncated"); break;
            case "other": ex = new InvalidOperationException(); break;
            default:
                var status = (HttpStatusCode)int.Parse(kind);
                ex = RetryPolicy.IsTransientStatus(status)
                    ? new TransientHttpException(status, null)
                    : new HttpRequestException("x", null, status);
                break;
        }
        Assert.Equal(expected, RetryPolicy.IsTransient(ex, cts.Token));
    }

    [Fact]
    public void TransientHttpException_KeepsStatusCode()
    {
        var ex = new TransientHttpException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), ex.RetryAfter);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesTransient_ThenSucceeds()
    {
        var delays = new List<TimeSpan>();
        var policy = new RetryPolicy { Jitter = () => 1, Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; } };
        int calls = 0;
        var result = await policy.ExecuteAsync(_ =>
            ++calls < 3 ? throw new TransientHttpException(HttpStatusCode.ServiceUnavailable, null) : Task.FromResult(42),
            CancellationToken.None);
        Assert.Equal(42, result);
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)], delays);
    }

    [Fact]
    public async Task ExecuteAsync_FiveAttemptsThenThrows_NonTransientImmediately()
    {
        var policy = new RetryPolicy { Delay = (_, _) => Task.CompletedTask };
        int calls = 0;
        await Assert.ThrowsAsync<TransientHttpException>(() => policy.ExecuteAsync<int>(
            _ => { calls++; throw new TransientHttpException(HttpStatusCode.BadGateway, null); }, CancellationToken.None));
        Assert.Equal(5, calls);

        calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.ExecuteAsync<int>(
            _ => { calls++; throw new HttpRequestException("nf", null, HttpStatusCode.NotFound); }, CancellationToken.None));
        Assert.Equal(1, calls);
    }
}
