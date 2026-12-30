using System.Text.Json;
using Microsoft.Extensions.Options;
using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Persistence;

namespace PalmierPro.Windows.Services;

public sealed class ContextBroker
{
    private const int DeltaHistoryLimit = 512;
    private readonly Lock _gate = new();
    private readonly LinkedList<ContextDelta> _deltas = [];
    private readonly ContextDatabase _database;
    private readonly PalmierOptions _options;
    private ContextSnapshot _snapshot = EmptySnapshot();

    public ContextBroker(ContextDatabase database, IOptions<PalmierOptions> options)
    {
        _database = database;
        _options = options.Value;
    }

    public ContextSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public ContextDelta GetDelta(long sinceRevision)
    {
        lock (_gate)
        {
            if (sinceRevision == _snapshot.Revision)
            {
                return new(1, sinceRevision, sinceRevision, DateTimeOffset.UtcNow, [], []);
            }

            var available = _deltas.Where(delta => delta.FromRevision >= sinceRevision).ToArray();
            if (available.Length == 0 || available[0].FromRevision != sinceRevision)
            {
                return new(1, sinceRevision, _snapshot.Revision, DateTimeOffset.UtcNow, [], [], true);
            }

            return new(
                1,
                sinceRevision,
                available[^1].ToRevision,
                available[^1].CapturedAt,
                available.SelectMany(delta => delta.Changes).ToArray(),
                available.SelectMany(delta => delta.InvalidatedRanges).ToArray());
        }
    }

    public async Task<ContextSnapshot> ApplySnapshotAsync(
        HostCapabilities host,
        TimelineContext? timeline,
        IReadOnlyList<string> capabilities,
        CancellationToken cancellationToken)
    {
        ContextSnapshot next;
        lock (_gate)
        {
            var previous = _snapshot;
            next = new(1, previous.Revision + 1, DateTimeOffset.UtcNow, true, host, timeline, capabilities);
            var change = new ContextChange("/", "replace", JsonSerializer.SerializeToElement(next, JsonDefaults.Options));
            AddDelta(new(1, previous.Revision, next.Revision, next.CapturedAt, [change], []));
            _snapshot = next;
        }

        await _database.SaveSnapshotAsync(next, cancellationToken);
        return next;
    }

    public async Task<ContextSnapshot> ApplyDeltaAsync(
        IReadOnlyList<ContextChange> changes,
        IReadOnlyList<FrameRange> invalidatedRanges,
        TimelineContext? resultingTimeline,
        CancellationToken cancellationToken)
    {
        ContextSnapshot next;
        lock (_gate)
        {
            var previous = _snapshot;
            next = previous with
            {
                Revision = previous.Revision + 1,
                CapturedAt = DateTimeOffset.UtcNow,
                Timeline = resultingTimeline ?? ApplyTimelineChanges(previous.Timeline, changes)
            };
            AddDelta(new(1, previous.Revision, next.Revision, next.CapturedAt, changes, invalidatedRanges));
            _snapshot = next;
        }

        await _database.SaveSnapshotAsync(next, cancellationToken);
        return next;
    }

    public async Task MarkDisconnectedAsync(CancellationToken cancellationToken)
    {
        ContextSnapshot next;
        lock (_gate)
        {
            if (!_snapshot.Connected) return;
            var previous = _snapshot;
            next = previous with { Revision = previous.Revision + 1, CapturedAt = DateTimeOffset.UtcNow, Connected = false };
            AddDelta(new(1, previous.Revision, next.Revision, next.CapturedAt,
                [new ContextChange("/connected", "replace", JsonSerializer.SerializeToElement(false))], []));
            _snapshot = next;
        }

        await _database.SaveSnapshotAsync(next, cancellationToken);
    }

    public bool IsStale(long baseRevision) => baseRevision != Snapshot.Revision;

    public int GetMaxContextBytes() => _options.MaxContextBytes;
    public int GetMaxDeltaBytes() => _options.MaxDeltaBytes;

    private void AddDelta(ContextDelta delta)
    {
        _deltas.AddLast(delta);
        while (_deltas.Count > DeltaHistoryLimit) _deltas.RemoveFirst();
    }

    private static TimelineContext? ApplyTimelineChanges(TimelineContext? timeline, IReadOnlyList<ContextChange> changes)
    {
        if (timeline is null) return null;
        foreach (var change in changes)
        {
            if (change.Path == "/timeline/playheadTicks" && change.Operation == "replace" &&
                change.Value is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var ticks))
            {
                timeline = timeline with { PlayheadTicks = ticks };
            }
        }
        return timeline;
    }

    private static ContextSnapshot EmptySnapshot() => new(
        1,
        0,
        DateTimeOffset.UtcNow,
        false,
        null,
        null,
        []);
}
