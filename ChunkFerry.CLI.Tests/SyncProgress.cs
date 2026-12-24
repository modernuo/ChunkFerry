namespace ChunkFerry.CLI.Tests;

/// <summary>
/// Synchronous IProgress implementation. Progress&lt;T&gt; posts to the thread pool when no
/// SynchronizationContext is present (xUnit v3), which makes reports arrive late and unordered.
/// </summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
