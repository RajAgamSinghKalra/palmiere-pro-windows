using System.Text.Json;

namespace PalmierPro.Windows.Contracts;

public sealed record HostCapabilities(
    string Host,
    string Version,
    string Os,
    string Adapter,
    IReadOnlyList<string> Features);

public sealed record TimelineContext(
    string? ProjectId,
    string? ProjectName,
    string? SequenceId,
    string? SequenceName,
    long PlayheadTicks,
    bool IsPlaying,
    JsonElement Selection,
    JsonElement TimelineDigest);

public sealed record ContextSnapshot(
    int SchemaVersion,
    long Revision,
    DateTimeOffset CapturedAt,
    bool Connected,
    HostCapabilities? Host,
    TimelineContext? Timeline,
    IReadOnlyList<string> Capabilities);

public sealed record ContextChange(string Path, string Operation, JsonElement? Value);

public sealed record ContextDelta(
    int SchemaVersion,
    long FromRevision,
    long ToRevision,
    DateTimeOffset CapturedAt,
    IReadOnlyList<ContextChange> Changes,
    IReadOnlyList<FrameRange> InvalidatedRanges,
    bool RequiresSnapshot = false);

public sealed record FrameRange(long StartFrame, long EndFrame);

public sealed record TimelineOperation(string Type, JsonElement Arguments);

public sealed record MutationRequest(
    long BaseRevision,
    bool DryRun,
    string UndoLabel,
    IReadOnlyList<TimelineOperation> Operations);

public sealed record MutationResult(
    bool Success,
    long Revision,
    bool DryRun,
    string Summary,
    IReadOnlyList<ContextChange> Changes,
    IReadOnlyList<string> Warnings,
    string? ErrorCode = null);

public sealed record CapabilityManifest(
    int SchemaVersion,
    string ServiceVersion,
    bool PremiereConnected,
    HostCapabilities? Host,
    IReadOnlyList<string> CoreTools,
    IReadOnlyList<string> CompatibilityTools,
    IReadOnlyList<string> Providers,
    IReadOnlyList<string> Plugins,
    int VramBudgetMb,
    IReadOnlyList<string> SupportedCompatibilityTools,
    IReadOnlyList<string> UnavailableCompatibilityTools);
