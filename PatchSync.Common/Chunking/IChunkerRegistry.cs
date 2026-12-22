namespace PatchSync.Common.Chunking;

/// <summary>
/// Registry of chunking algorithms by id; a manifest names the algorithm its chunks were cut with.
/// </summary>
public interface IChunkerRegistry
{
    /// <summary>
    /// List of algorithm IDs supported by this registry.
    /// </summary>
    IReadOnlyList<string> SupportedAlgorithms { get; }

    /// <summary>
    /// Attempts to get a chunker by its algorithm ID.
    /// </summary>
    /// <param name="algorithmId">The algorithm identifier (e.g., "fastcdc-v1").</param>
    /// <param name="chunker">The chunker instance if found.</param>
    /// <returns>True if the algorithm is supported; false otherwise.</returns>
    bool TryGetChunker(string algorithmId, out IChunker? chunker);
}

/// <summary>
/// Default implementation of <see cref="IChunkerRegistry"/>.
/// AOT-compatible: uses static registration, no reflection.
/// </summary>
public sealed class ChunkerRegistry : IChunkerRegistry
{
    private readonly Dictionary<string, Func<IChunker>> _factories;

    /// <summary>
    /// Default registry with all built-in chunking algorithms.
    /// </summary>
    public static ChunkerRegistry Default { get; } = new();

    /// <summary>
    /// Creates a registry with the default set of chunkers.
    /// </summary>
    public ChunkerRegistry() : this(GetDefaultFactories())
    {
    }

    /// <summary>
    /// Creates a registry with custom chunker factories.
    /// </summary>
    /// <param name="factories">Dictionary mapping algorithm IDs to factory functions.</param>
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
    /// Registers an additional chunker factory.
    /// </summary>
    /// <param name="algorithmId">The algorithm identifier.</param>
    /// <param name="factory">Factory function to create the chunker.</param>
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
