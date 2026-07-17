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

    public CompatibilityToolDispatcher(ContextBroker context, PremiereBridgeHub bridge)
    {
        _context = context;
        _bridge = bridge;
    }

    public async Task<CompatibilityToolResult> CallAsync(
        string tool,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        if (tool == "get_timeline")
        {
            return new(true, tool, _context.Snapshot.Revision, "Current Premiere context.", null,
                JsonSerializer.SerializeToElement(_context.Snapshot, JsonDefaults.Options));
        }

        var result = await _bridge.SendCommandAsync(
            "compatibility.call",
            _context.Snapshot.Revision,
            new { tool, arguments = arguments ?? JsonDefaults.EmptyObject },
            TimeSpan.FromMinutes(2),
            cancellationToken);

        return new(
            result.Success,
            tool,
            _context.Snapshot.Revision,
            result.Summary ?? (result.Success ? "Completed." : "Premiere could not complete the tool call."),
            result.ErrorCode,
            result.Payload);
    }
}
