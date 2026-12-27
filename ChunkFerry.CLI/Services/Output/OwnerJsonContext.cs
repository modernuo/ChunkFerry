using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Planning;

namespace ChunkFerry.CLI.Services.Output;

/// <summary>
/// The <c>--json</c> document every command writes: exactly one object on stdout. Property order is the wire order.
/// </summary>
public sealed record OwnerEnvelope<T>(
    string Command,
    bool Ok,
    int ExitCode,
    T? Data,
    ServiceError? Error,
    IReadOnlyList<ServiceWarning> Warnings);

/// <summary>
/// Source-generated (NativeAOT) serialization for <see cref="OwnerEnvelope{T}"/>. Every <c>data</c> type a command
/// returns needs its closed envelope registered here, e.g. <c>[JsonSerializable(typeof(OwnerEnvelope&lt;StatusResult&gt;))]</c>;
/// <see cref="ResultWriter"/> fails loudly for an unregistered one.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    // Every enum an envelope can carry (OwnerJsonWireTests walks the metadata and fails on one missing here).
    Converters =
    [
        typeof(CamelCaseEnumConverter<VersionStatus>), typeof(CamelCaseEnumConverter<UpdateStrategy>),
        typeof(CamelCaseEnumConverter<FileStatusType>), typeof(CamelCaseEnumConverter<FileDecision>),
        typeof(CamelCaseEnumConverter<ManagedMode>),
    ])]
[JsonSerializable(typeof(OwnerEnvelope<string>))]
[JsonSerializable(typeof(OwnerEnvelope<InitResult>))]
[JsonSerializable(typeof(OwnerEnvelope<StatusResult>))]
[JsonSerializable(typeof(OwnerEnvelope<BuildResult>))]
[JsonSerializable(typeof(OwnerEnvelope<AnalyzeResult>))]
[JsonSerializable(typeof(OwnerEnvelope<PublishResult>))]
[JsonSerializable(typeof(OwnerEnvelope<PromoteResult>))]
[JsonSerializable(typeof(OwnerEnvelope<RepublishResult>))]
[JsonSerializable(typeof(OwnerEnvelope<KeygenResult>))]
[JsonSerializable(typeof(OwnerEnvelope<KeyBackupResult>))]
[JsonSerializable(typeof(OwnerEnvelope<SignResult>))]
[JsonSerializable(typeof(OwnerEnvelope<PatchOutcome>))]
[JsonSerializable(typeof(OwnerEnvelope<RepairOutcome>))]
[JsonSerializable(typeof(OwnerEnvelope<ScanOutcome>))]
[JsonSerializable(typeof(OwnerEnvelope<VerifyOutcome>))]
[JsonSerializable(typeof(OwnerEnvelope<QuickstartResult>))]
[JsonSerializable(typeof(OwnerEnvelope<FileStrategyResult>))]
[JsonSerializable(typeof(OwnerEnvelope<ManagedRulesResult>))]
[JsonSerializable(typeof(OwnerEnvelope<VersionsCleanupResult>))]
[JsonSerializable(typeof(OwnerEnvelope<CredentialsClearResult>))]
internal sealed partial class OwnerJsonContext : JsonSerializerContext
{
    /// <summary>
    /// The options every envelope is written with: <see cref="Default"/>'s source-generated metadata, plus an encoder
    /// that leaves apostrophes, <c>&lt;&gt;&amp;</c> and non-ASCII text readable (stdout is UTF-8, and the envelope is
    /// never embedded in HTML). Control characters, quotes and backslashes are still escaped.
    /// </summary>
    internal static JsonSerializerOptions WireOptions => field ??= new JsonSerializerOptions(Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
