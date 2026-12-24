using System.Diagnostics.CodeAnalysis;

namespace ChunkFerry.SDK.Formats;

/// <summary>
/// An immutable set of <see cref="IFormatPlugin"/>s, keyed by format id. Detection asks the plugins in registration
/// order and the first that accepts the file wins. Plugins are registered statically (the CLI is NativeAOT).
/// </summary>
public sealed class FormatRegistry
{
    /// <summary>Number of leading bytes passed to <see cref="IFormatPlugin.Detect"/>.</summary>
    public const int HeadLength = 64;

    private readonly IFormatPlugin[] _plugins;

    private FormatRegistry(IFormatPlugin[] plugins)
    {
        _plugins = plugins;
        FormatIds = Array.AsReadOnly(Array.ConvertAll(plugins, p => p.FormatId));
    }

    public static FormatRegistry Empty { get; } = new([]);

    /// <summary>Registered format ids, in registration order.</summary>
    public IReadOnlyList<string> FormatIds { get; }

    /// <summary>Returns a new registry with <paramref name="plugin"/> added last.</summary>
    /// <exception cref="ArgumentException">The format id is empty or already registered.</exception>
    public FormatRegistry Add(IFormatPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var id = plugin.FormatId;
        if (string.IsNullOrEmpty(id))
            throw new ArgumentException("A format plugin needs a non-empty FormatId.", nameof(plugin));
        if (TryGet(id, out _))
            throw new ArgumentException($"Format '{id}' is already registered.", nameof(plugin));
        return new FormatRegistry([.. _plugins, plugin]);
    }

    /// <summary>
    /// The first registered plugin that accepts the file, or null (plain). Only the first <see cref="HeadLength"/>
    /// bytes of <paramref name="head"/> are passed on.
    /// </summary>
    public IFormatPlugin? Detect(string relativePath, ReadOnlySpan<byte> head)
    {
        if (head.Length > HeadLength) head = head[..HeadLength];
        foreach (var plugin in _plugins)
            if (plugin.Detect(relativePath, head))
                return plugin;
        return null;
    }

    /// <summary>Looks up a plugin by its format id (ordinal).</summary>
    public bool TryGet(string formatId, [MaybeNullWhen(false)] out IFormatPlugin plugin)
    {
        foreach (var p in _plugins)
        {
            if (string.Equals(p.FormatId, formatId, StringComparison.Ordinal))
            {
                plugin = p;
                return true;
            }
        }
        plugin = null;
        return false;
    }
}
