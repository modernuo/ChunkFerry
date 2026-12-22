using PatchSync.Common.Release;

namespace PatchSync.Formats.Uop;

/// <summary>Managed sets (D7) for vanilla Ultima Online client installs. Plain data: no engine code depends on them.</summary>
public static class UopPresets
{
    /// <summary>
    /// A vanilla client folder: everything except player state. <c>Data/Profiles/**</c> and <c>settings.json</c>
    /// are ClassicUO player state.
    /// </summary>
    public static ManagedSet VanillaUo { get; } = new()
    {
        Mode = ManagedMode.Rules,
        Rules =
        [
            new(ManagedRuleKind.Include, "**"),
            new(ManagedRuleKind.Exclude, "Desktop/**"),
            new(ManagedRuleKind.Exclude, "*.cfg"),
            new(ManagedRuleKind.Exclude, "*.log"),
            new(ManagedRuleKind.Exclude, "Logs/**"),
            new(ManagedRuleKind.Exclude, "Screenshots/**"),
            new(ManagedRuleKind.Exclude, "Data/Profiles/**"),
            new(ManagedRuleKind.Exclude, "settings.json"),
        ],
    };
}
