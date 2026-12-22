using PatchSync.Common.Release;

namespace PatchSync.Formats.UoPack;

/// <summary>Managed sets (D7) for ModernUO client-pack installs. Plain data: no engine code depends on them.</summary>
public static class UoPackPresets
{
    /// <summary>
    /// A pack install: exactly the files the release lists. Every pack file is listed; overrides and player state live
    /// elsewhere and are never touched.
    /// </summary>
    public static ManagedSet Pack => ManagedSet.Exact;
}
