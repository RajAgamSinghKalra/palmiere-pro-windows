using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Persistence;

namespace PalmierPro.Windows.Services;

public sealed class MutationService
{
    private readonly ContextBroker _context;
    private readonly PremiereBridgeHub _bridge;
    private readonly ContextDatabase _database;

    public MutationService(ContextBroker context, PremiereBridgeHub bridge, ContextDatabase database)
    {
        _context = context;
        _bridge = bridge;
        _database = database;
    }

    public async Task<MutationResult> ApplyAsync(MutationRequest request, CancellationToken cancellationToken)
    {
        if (_context.IsStale(request.BaseRevision))
        {
            return new(false, _context.Snapshot.Revision, request.DryRun, "Timeline changed since it was read.", [], [], "stale_revision");
        }

        if (request.Operations.Count == 0)
        {
            return new(false, _context.Snapshot.Revision, request.DryRun, "No timeline operations were supplied.", [], [], "empty_operations");
        }

        if (request.DryRun && !_context.Snapshot.Capabilities.Contains("timeline.validate", StringComparer.Ordinal))
            return new(false, _context.Snapshot.Revision, true, "The connected Premiere panel does not support safe validation. Reload the current panel.", [], [], "capability_unavailable");

        var result = await _bridge.SendCommandAsync(
            "timeline.apply",
            request.BaseRevision,
            request,
            TimeSpan.FromSeconds(30),
            cancellationToken);

        if (!result.Success)
        {
            return new(false, _context.Snapshot.Revision, request.DryRun, result.Summary ?? "Premiere rejected the mutation.", [], [], result.ErrorCode);
        }

        if (!request.DryRun) await _database.AppendAuditAsync("mutation", request.UndoLabel, request, cancellationToken);
        return new(true, _context.Snapshot.Revision, request.DryRun, result.Summary ?? $"Validated {request.Operations.Count} operation(s).", [], []);
    }
}
