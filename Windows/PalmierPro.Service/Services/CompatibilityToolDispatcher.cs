using System.Text.Json;
using PalmierPro.Windows.Infrastructure;

namespace PalmierPro.Windows.Services;

public sealed record CompatibilityToolResult(
    bool Success,
    string Tool,
    long Revision,
    string Summary,
    string? ErrorCode,
    JsonElement Data);

public sealed class CompatibilityToolDispatcher
{
    private readonly ContextBroker _context;
    private readonly PremiereBridgeHub _bridge;
    private readonly LocalPaths _paths;

    public CompatibilityToolDispatcher(ContextBroker context, PremiereBridgeHub bridge, LocalPaths paths)
    {
        _context = context;
        _bridge = bridge;
        _paths = paths;
    }

    public async Task<CompatibilityToolResult> CallAsync(
        string tool,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        var snapshot = _context.Snapshot;
        if (!snapshot.Connected)
            return new(false, tool, snapshot.Revision, "Premiere is not connected.", "premiere_not_connected", JsonDefaults.EmptyObject);
        if (tool == "get_timeline")
        {
            if (snapshot.Timeline?.SequenceId is null)
                return new(false, tool, snapshot.Revision, "Open a Premiere sequence first.", "no_active_sequence", JsonDefaults.EmptyObject);
            return new(true, tool, snapshot.Revision, "Current Premiere context.", null,
                JsonSerializer.SerializeToElement(snapshot, JsonDefaults.Options));
        }

        if (arguments is { ValueKind: not JsonValueKind.Object })
            return new(false, tool, snapshot.Revision, "Tool arguments must be a JSON object.", "invalid_arguments", JsonDefaults.EmptyObject);

        var toolArguments = arguments ?? JsonDefaults.EmptyObject;
        string? capturePath = null;
        if (tool == "capture_frame")
        {
            var fields = toolArguments.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            if (fields.ContainsKey("capturePath"))
                return new(false, tool, snapshot.Revision, "The capture path is allocated by the Windows service.", "invalid_arguments", JsonDefaults.EmptyObject);
            var name = "Frame";
            if (fields.TryGetValue("name", out var suppliedName))
            {
                if (suppliedName.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(suppliedName.GetString()) || suppliedName.GetString()!.Length > 200)
                    return new(false, tool, snapshot.Revision, "Frame name must be a non-empty string of at most 200 characters.", "invalid_arguments", JsonDefaults.EmptyObject);
                name = string.Concat(suppliedName.GetString()!.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
                name = name.Trim().TrimEnd('.');
                if (name.Length == 0) name = "Frame";
                if (name.Length > 80) name = name[..80];
            }
            capturePath = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-{name}.png");
            fields.Add("capturePath", JsonSerializer.SerializeToElement(capturePath));
            toolArguments = JsonSerializer.SerializeToElement(fields, JsonDefaults.Options);
        }

        var result = await _bridge.SendCommandAsync(
            "compatibility.call",
            snapshot.Revision,
            new { tool, arguments = toolArguments },
            TimeSpan.FromMinutes(2),
            cancellationToken);

        if (result.Success && capturePath is not null && !File.Exists(capturePath))
            return new(false, tool, _context.Snapshot.Revision, "Premiere did not produce the expected PNG file.", "capture_missing", result.Payload);

        return new(
            result.Success,
            tool,
            _context.Snapshot.Revision,
            result.Summary ?? (result.Success ? "Completed." : "Premiere could not complete the tool call."),
            result.ErrorCode,
            result.Payload);
    }
}
