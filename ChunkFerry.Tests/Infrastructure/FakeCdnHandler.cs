namespace ChunkFerry.Tests.Infrastructure;

/// <summary>Routes an <see cref="HttpClient"/> to a <see cref="FakeCdn"/> without sockets.</summary>
public sealed class FakeCdnHandler(FakeCdn cdn) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(cdn.Handle(request));
}
