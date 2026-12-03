using System.Text.Json;
using System.Text.Json.Serialization;

namespace Baxy.Contracts;

public sealed record ProtocolHello(
    [property: JsonRequired] string Type,
    [property: JsonRequired] string Protocol,
    [property: JsonRequired] string CoreVersion,
    [property: JsonRequired] int Pid,
    [property: JsonRequired] IReadOnlyList<OperationDescriptor> Capabilities,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ApplicationCatalogSnapshot? ApplicationCatalog = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GameCatalogSnapshot? GameCatalog = null);

public sealed record ApplicationCatalogSnapshot(
    [property: JsonRequired] int Version,
    [property: JsonRequired] bool Verified,
    [property: JsonRequired] bool Complete,
    [property: JsonRequired] IReadOnlyList<string> Names);

/// <summary>
/// Ajuste c3 (humos del 31-10): the installed applications the core read after its hello, when they are not the ones
/// the hello carried; always a verified read.
/// </summary>
public sealed record ApplicationCatalogUpdate(
    [property: JsonRequired] string Type,
    [property: JsonRequired] ApplicationCatalogSnapshot ApplicationCatalog);

public sealed record GameCatalogSnapshot(
    [property: JsonRequired] int Version,
    [property: JsonRequired] bool Verified,
    [property: JsonRequired] bool Complete,
    [property: JsonRequired] IReadOnlyList<GameCatalogEntry> Entries);

public sealed record GameCatalogEntry(
    [property: JsonRequired] string Provider,
    [property: JsonRequired] string AppId,
    [property: JsonRequired] string Name);

public sealed record OperationDescriptor(
    [property: JsonRequired] string Name,
    [property: JsonRequired] JsonElement ArgumentsSchema,
    [property: JsonRequired] string Risk,
    [property: JsonRequired] string VerifierContractId,
    [property: JsonRequired] string Description,
    // The kinds of OperationEffects the operation may have (with some arguments or always); null when none.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Effects = null);

public sealed record OperationRequest(
    [property: JsonRequired] string Type,
    [property: JsonRequired] string RequestId,
    [property: JsonRequired] string MissionId,
    [property: JsonRequired] string InvocationId,
    [property: JsonRequired] string Operation,
    [property: JsonRequired] JsonElement Arguments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ConfirmationToken = null,
    // ING6: the language of BAXY's own words in what the core writes for the model (ProtocolLanguages); left out for
    // Spanish, so a request in Spanish goes on the wire as it always did.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Language = null,
    // Feria 02-12 (causa 5): served only from what is already open, starting no application (the start greeting's reads);
    // left out for any other request, so it goes on the wire as it always did. Never an argument the model sees.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? StartsNothing = null)
{
    public override string ToString() =>
        $"{nameof(OperationRequest)} {{ Type = {Type}, RequestId = {RequestId}, "
        + $"MissionId = {MissionId}, InvocationId = {InvocationId}, Operation = {Operation}, "
        + "Arguments = [REDACTED], ConfirmationToken = [REDACTED] }";
}

public sealed record OperationResponse(
    [property: JsonRequired] string Type,
    [property: JsonRequired] string RequestId,
    [property: JsonRequired] string MissionId,
    [property: JsonRequired] string InvocationId,
    [property: JsonRequired] string Status,
    [property: JsonRequired] string Message,
    [property: JsonRequired] bool Verified,
    [property: JsonRequired] bool Replayed,
    [property: JsonRequired] JsonElement? Result,
    [property: JsonRequired] string? ErrorCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool EffectMayHaveOccurred = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CauseCode = null)
{
    public override string ToString() =>
        $"{nameof(OperationResponse)} {{ Type = {Type}, RequestId = {RequestId}, "
        + $"MissionId = {MissionId}, InvocationId = {InvocationId}, Status = {Status}, "
        + $"Message = [REDACTED], Verified = {Verified}, Replayed = {Replayed}, "
        + $"Result = [REDACTED], ErrorCode = {ErrorCode}, "
        + $"EffectMayHaveOccurred = {EffectMayHaveOccurred}, CauseCode = {CauseCode} }}";
}

public sealed record ProtocolError(
    [property: JsonRequired] string Type,
    [property: JsonRequired] string ErrorCode,
    [property: JsonRequired] string Message);
