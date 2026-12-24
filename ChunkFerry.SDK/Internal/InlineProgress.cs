namespace ChunkFerry.SDK.Internal;

/// <summary>
/// Invokes its handler synchronously on the reporting thread; unlike <see cref="Progress{T}"/> it never posts, so
/// reports complete before the operation returns.
/// </summary>
internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
