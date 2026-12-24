namespace ChunkFerry.Tests.Infrastructure;

/// <summary>
/// Disposing a loopback host while its accept is pending must never throw: closing the listener can surface as a
/// <see cref="System.Net.Sockets.SocketException"/> instead of a cancellation, depending on which wins the race.
/// </summary>
public class LoopbackHostDisposeTests
{
    [Fact]
    public async Task LoopbackCdnHost_DisposeRacingAccept_DoesNotThrow()
    {
        for (var i = 0; i < 1000; i++)
        {
            var host = new LoopbackCdnHost(new FakeCdn(AppContext.BaseDirectory, CdnRangeMode.SingleRange));
            if (i % 2 == 0) await Task.Yield();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task ScriptedHttpServer_DisposeRacingAccept_DoesNotThrow()
    {
        for (var i = 0; i < 1000; i++)
        {
            var server = new ScriptedHttpServer((_, _) => throw new InvalidOperationException("no request expected"));
            if (i % 2 == 0) await Task.Yield();
            await server.DisposeAsync();
        }
    }
}
