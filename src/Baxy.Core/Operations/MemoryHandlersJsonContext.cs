using System.Text.Json.Serialization;

namespace Baxy.Core.Operations;

internal sealed record MemoryConfigurationWireResult(
    int Version,
    bool Enabled,
    bool Replayed,
    bool Changed);

// Renew al máximo (w8): Sensitive (written only when true) says the record is sensitive or secret, so the App never says
// its value back (a memory.correct of a sensitive record echoed the new value in clear to the model and the trace).
internal sealed record MemoryMutationWireResult(
    int Version,
    string RecordId,
    int Revision,
    string Selector,
    bool Replayed,
    bool Changed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Sensitive = false);

// DIAX10B (H-062): Kept (written only for a forget by name that matched nothing, with the memory on) names what is saved,
// as an exact recall that matched nothing shows it; KeptTotal counts every saved memory, sensitive ones included.
internal sealed record MemoryForgetWireResult(
    int Version,
    int DeletedCount,
    bool Replayed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Kept = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? KeptTotal = null);

internal sealed record MemoryExportWireResult(
    int Version,
    string Path,
    int RecordCount,
    string Sha256,
    bool Replayed);

internal sealed record MemoryRecordWireResult(
    string RecordId,
    int Revision,
    string Selector,
    string Label,
    string Value,
    string Kind,
    string Origin,
    string Sensitivity,
    string Retention,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    string? SourceMissionId,
    DateTimeOffset CapturedAtUtc,
    string? SessionId);

// ExactMatch: only an exact recall's, whether its records are the ones it named (al máximo 11.2). Baxy: only a recall's,
// what BAXY knows of itself (BaxyOwnFacts), never one of the records nor counted with them.
internal sealed record MemoryRecordsWireResult(
    int Version,
    IReadOnlyList<MemoryRecordWireResult> Records,
    int Count,
    int TotalCount,
    int Offset,
    int Limit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ExactMatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BaxyFactsWireResult? Baxy = null);

// Repository: only when distribution.json names one.
internal sealed record BaxyFactsWireResult(
    string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Repository,
    string Website,
    string About);

internal sealed record MemoryStatusWireResult(
    int Version,
    bool Enabled,
    int TotalRecords,
    int PersistentRecords,
    int SessionRecords,
    int TemporaryRecords,
    int MaximumRecords);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(MemoryConfigurationWireResult))]
[JsonSerializable(typeof(MemoryMutationWireResult))]
[JsonSerializable(typeof(MemoryForgetWireResult))]
[JsonSerializable(typeof(MemoryExportWireResult))]
[JsonSerializable(typeof(MemoryRecordWireResult))]
[JsonSerializable(typeof(MemoryRecordWireResult[]))]
[JsonSerializable(typeof(MemoryRecordsWireResult))]
[JsonSerializable(typeof(BaxyFactsWireResult))]
[JsonSerializable(typeof(MemoryStatusWireResult))]
internal sealed partial class MemoryHandlersJsonContext : JsonSerializerContext;
