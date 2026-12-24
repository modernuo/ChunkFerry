using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;

namespace ChunkFerry.CLI.Formats;

/// <summary>
/// The managed-set preset names the CLI accepts (<c>--managed</c>, workspace <c>managed.preset</c>). The sets themselves
/// are plain data owned by the format packages; the SDK has no preset or game-specific code.
/// </summary>
public static class ManagedPresets
{
    /// <summary>The preset names <see cref="TryGet"/> accepts.</summary>
    public static IReadOnlyList<string> Names { get; } = ["uo-pack", "vanilla-uo"];

    /// <summary>Looks up a preset by name: <c>uo-pack</c> or <c>vanilla-uo</c> (case-insensitive).</summary>
    public static bool TryGet(string? name, out ManagedSet set)
    {
        switch (name?.ToLowerInvariant())
        {
            case "uo-pack": set = UoPackPresets.Pack; return true;
            case "vanilla-uo": set = UopPresets.VanillaUo; return true;
            default: set = null!; return false;
        }
    }
}
