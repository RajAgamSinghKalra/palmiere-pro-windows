using System.Text.Json;

namespace PalmierPro.Windows.Contracts;

public sealed record BridgeMessage(
    string Type,
    string? Id,
    long? BaseRevision,
    JsonElement Payload);

public sealed record BridgeCommand(
    string Type,
    string Id,
    long BaseRevision,
    object Payload);

public sealed record BridgeCommandResult(
    string Id,
    bool Success,
    string? Summary,
    string? ErrorCode,
    JsonElement Payload);
