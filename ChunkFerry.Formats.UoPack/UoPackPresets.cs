using ChunkFerry.Common.Release;

namespace ChunkFerry.Formats.UoPack;

/// <summary>Managed sets for ModernUO client-pack installs. Plain data: no engine code depends on them.</summary>
public static class UoPackPresets
{
    /// <summary>
    /// Exactly the files the release lists; overrides and player state live elsewhere and are never touched.
    /// </summary>
    public static ManagedSet Pack => ManagedSet.Exact;
}
