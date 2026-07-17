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

        if (request.DryRun)
        {
            return new(true, request.BaseRevision, true, $"Validated {request.Operations.Count} operation(s).", [], []);
        }

        var result = await _bridge.SendCommandAsync(
            "timeline.apply",
            request.BaseRevision,
            request,
            TimeSpan.FromSeconds(30),
            cancellationToken);

        if (!result.Success)
        {
            return new(false, _context.Snapshot.Revision, false, result.Summary ?? "Premiere rejected the mutation.", [], [], result.ErrorCode);
        }

        await _database.AppendAuditAsync("mutation", request.UndoLabel, request, cancellationToken);
        return new(true, _context.Snapshot.Revision, false, result.Summary ?? "Timeline updated.", [], []);
    }
}
