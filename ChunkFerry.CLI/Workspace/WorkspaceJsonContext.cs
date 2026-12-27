using System.Text.Json;
using System.Text.Json.Serialization;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.Workspace;

/// <summary>Files written before 1.0 can hold the status <c>rolledBack</c>, which no longer exists: it reads as Superseded.</summary>
internal sealed class WorkspaceVersionStatusConverter : JsonConverter<VersionStatus>
{
    private static readonly JsonConverter<VersionStatus> Inner = (JsonConverter<VersionStatus>)
        new CamelCaseEnumConverter<VersionStatus>().CreateConverter(typeof(VersionStatus), JsonSerializerOptions.Default);

    public override VersionStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("rolledBack")
            ? VersionStatus.Superseded
            : Inner.Read(ref reader, typeToConvert, options);

    public override void Write(Utf8JsonWriter writer, VersionStatus value, JsonSerializerOptions options) =>
        Inner.Write(writer, value, options);
}

/// <summary>Source-generated for NativeAOT.</summary>
[JsonSerializable(typeof(WorkspaceConfig))]
[JsonSerializable(typeof(ProjectInfo))]
[JsonSerializable(typeof(BuildDefaults))]
[JsonSerializable(typeof(ChunkingDefaults))]
[JsonSerializable(typeof(ManagedConfig))]
[JsonSerializable(typeof(BoundaryRuleConfig))]
[JsonSerializable(typeof(ManagedRuleConfig))]
[JsonSerializable(typeof(ChannelConfig))]
[JsonSerializable(typeof(ChannelPublishConfig))]
[JsonSerializable(typeof(PublishProfile))]
[JsonSerializable(typeof(CdnConfig))]
[JsonSerializable(typeof(SigningConfig))]
[JsonSerializable(typeof(VersionMetadata))]
[JsonSerializable(typeof(BuildInfo))]
[JsonSerializable(typeof(InputInfo))]
[JsonSerializable(typeof(OutputInfo))]
[JsonSerializable(typeof(ChunkingInfo))]
[JsonSerializable(typeof(PublishInfo))]
[JsonSerializable(typeof(UploadedFile))]
[JsonSerializable(typeof(ComparisonInfo))]
[JsonSerializable(typeof(BasedOnInfo))]
[JsonSerializable(typeof(PromotedFromInfo))]
[JsonSerializable(typeof(FileOverride))]
[JsonSerializable(typeof(Dictionary<string, FileOverride>))]
[JsonSerializable(typeof(ChannelState))]
[JsonSerializable(typeof(CurrentVersionInfo))]
[JsonSerializable(typeof(VersionHistoryEntry))]
[JsonSerializable(typeof(WorkspaceState))]
[JsonSerializable(typeof(ActiveBuildInfo))]
[JsonSerializable(typeof(PendingPublishInfo))]
[JsonSerializable(typeof(RecentOperationInfo))]
[JsonSerializable(typeof(ChannelJson))]
[JsonSerializable(typeof(ChannelVersionInfo))]
[JsonSerializable(typeof(Dictionary<string, ChannelConfig>))]
[JsonSerializable(typeof(Dictionary<string, PublishProfile>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<UploadedFile>))]
[JsonSerializable(typeof(List<ChannelVersionInfo>))]
[JsonSerializable(typeof(List<VersionHistoryEntry>))]
[JsonSerializable(typeof(List<ActiveBuildInfo>))]
[JsonSerializable(typeof(List<PendingPublishInfo>))]
[JsonSerializable(typeof(List<RecentOperationInfo>))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(WorkspaceVersionStatusConverter), typeof(CamelCaseEnumConverter<UpdateStrategy>)])]
public partial class WorkspaceJsonContext : JsonSerializerContext
{
    public static JsonSerializerOptions DefaultOptions => Default.Options;
}
