namespace ChunkFerry.Common.Chunking;

/// <summary>
/// Registry of chunking algorithms by id; a manifest names the algorithm its chunks were cut with.
/// </summary>
public interface IChunkerRegistry
{
    /// <summary>
    /// Algorithm ids this registry supports.
    /// </summary>
    IReadOnlyList<string> SupportedAlgorithms { get; }

    /// <summary>
    /// Looks up a chunker by algorithm id (e.g. "fastcdc-v1").
    /// </summary>
    bool TryGetChunker(string algorithmId, out IChunker? chunker);
}

/// <summary>
/// Default <see cref="IChunkerRegistry"/>; static registration, no reflection (AOT-safe).
/// </summary>
public sealed class ChunkerRegistry : IChunkerRegistry
{
    private readonly Dictionary<string, Func<IChunker>> _factories;

    /// <summary>
    /// Registry with the built-in algorithms.
    /// </summary>
    public static ChunkerRegistry Default { get; } = new();

    /// <summary>
    /// Creates a registry with the built-in algorithms.
    /// </summary>
    public ChunkerRegistry() : this(GetDefaultFactories())
    {
    }

    /// <summary>
    /// Creates a registry from algorithm-id to factory mappings.
    /// </summary>
    public ChunkerRegistry(Dictionary<string, Func<IChunker>> factories)
    {
        _factories = factories ?? throw new ArgumentNullException(nameof(factories));
    }

    /// <inheritdoc />
    public IReadOnlyList<string> SupportedAlgorithms => _factories.Keys.ToList();

    /// <inheritdoc />
    public bool TryGetChunker(string algorithmId, out IChunker? chunker)
    {
        if (_factories.TryGetValue(algorithmId, out var factory))
        {
            chunker = factory();
            return true;
        }
        chunker = null;
        return false;
    }

    /// <summary>
    /// Registers or replaces a chunker factory.
    /// </summary>
    public void Register(string algorithmId, Func<IChunker> factory)
    {
        _factories[algorithmId] = factory;
    }

    private static Dictionary<string, Func<IChunker>> GetDefaultFactories()
    {
        return new Dictionary<string, Func<IChunker>>
        {
            ["fastcdc-v1"] = static () => new FastCDCChunker(),
        };
    }
}
