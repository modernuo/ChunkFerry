using System.Text.Json.Serialization;
using PatchSync.Common.Manifest;

namespace PatchSync.Common.Release;

/// <summary>How the managed set (D7) is defined.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ManagedMode>))]
public enum ManagedMode
{
    /// <summary>The managed set is exactly the listed files.</summary>
    [JsonStringEnumMemberName("exact")] Exact,

    /// <summary>Ordered glob rules decide; the last matching rule wins, no match = unmanaged.</summary>
    [JsonStringEnumMemberName("rules")] Rules,
}

[JsonConverter(typeof(JsonStringEnumConverter<ManagedRuleKind>))]
public enum ManagedRuleKind
{
    [JsonStringEnumMemberName("include")] Include,
    [JsonStringEnumMemberName("exclude")] Exclude,
}

/// <summary>
/// One managed-set rule. <paramref name="Pattern"/> is a <see cref="GlobPattern"/>. An <c>include</c> rule may carry
/// the strategy the builder applies to the files it decides; <c>exclude</c> rules carry none, and <c>Delete</c> is
/// never a rule strategy.
/// </summary>
/// <remarks>
/// <c>kind</c> and <c>pattern</c> are required in JSON: a missing <c>kind</c> must not bind to the default
/// (<c>include</c>), which would silently widen the managed set.
/// </remarks>
public sealed record ManagedRule(
    [property: JsonRequired] ManagedRuleKind Kind,
    [property: JsonRequired] string Pattern,
    UpdateStrategy? Strategy = null);

/// <summary>The manifest's <c>managed</c> field. Absent in JSON = <see cref="Exact"/>.</summary>
public sealed record ManagedSet
{
    public ManagedMode Mode { get; init; } = ManagedMode.Exact;
    public IReadOnlyList<ManagedRule> Rules { get; init; } = [];

    /// <summary>Exact mode, no rules: the managed set is the listed files.</summary>
    public static ManagedSet Exact { get; } = new();
}
