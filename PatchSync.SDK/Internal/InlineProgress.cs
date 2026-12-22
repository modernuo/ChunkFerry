namespace PatchSync.SDK.Internal;

/// <summary>
/// Progress adapter that invokes its handler synchronously on the reporting thread.
/// Unlike <see cref="Progress{T}"/> it never posts to a SynchronizationContext or the thread pool,
/// so reports are ordered and complete before the reporting operation returns.
/// The caller's own <see cref="IProgress{T}"/> decides its threading.
/// </summary>
internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
