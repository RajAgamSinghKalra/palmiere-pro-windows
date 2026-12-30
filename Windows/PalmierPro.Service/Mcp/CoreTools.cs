using System.ComponentModel;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Plugins;
using PalmierPro.Windows.Services;

namespace PalmierPro.Windows.Mcp;

[McpServerToolType]
public sealed class CoreTools
{
    [McpServerTool(Name = "get_context", ReadOnly = true, Idempotent = true)]
    [Description("Return the current Premiere project, sequence, playhead, selection, compact timeline digest, and monotonic revision. Call this before timeline mutations.")]
    public static ContextSnapshot GetContext(ContextBroker context) => context.Snapshot;

    [McpServerTool(Name = "get_context_delta", ReadOnly = true, Idempotent = true)]
    [Description("Return only Premiere context changes since a previously observed revision. If requiresSnapshot is true, call get_context.")]
    public static ContextDelta GetContextDelta(
        ContextBroker context,
        [Description("Revision returned by get_context or a previous delta.")] long sinceRevision) =>
        context.GetDelta(sinceRevision);

    [McpServerTool(Name = "apply_timeline_operations", Destructive = true)]
    [Description("Validate or atomically apply revision-checked Premiere timeline operations as one Undo step.")]
    public static Task<MutationResult> ApplyTimelineOperations(
        MutationService mutations,
        [Description("Expected revision, dry-run flag, Undo label, and typed operation list.")] MutationRequest request,
        CancellationToken cancellationToken) => mutations.ApplyAsync(request, cancellationToken);

    [McpServerTool(Name = "get_capabilities", ReadOnly = true, Idempotent = true)]
    [Description("Report the connected Premiere adapter, available core and compatibility tools, local providers, plugins, and resource budget.")]
    public static CapabilityManifest GetCapabilities(
        ContextBroker context,
        PluginRegistry plugins,
        IOptions<PalmierOptions> options)
    {
        var snapshot = context.Snapshot;
        var supported = snapshot.Connected
            ? CompatibilityToolCatalog.Names.Where(tool => tool == "get_timeline" || snapshot.Capabilities.Contains(tool, StringComparer.Ordinal)).ToArray()
            : [];
        return new(
            1,
            typeof(CoreTools).Assembly.GetName().Version?.ToString() ?? "0.1.0",
            snapshot.Connected,
            snapshot.Host,
            ["get_context", "get_context_delta", "apply_timeline_operations", "get_capabilities", "stage_asset", "plugin_search", "plugin_inspect"],
            CompatibilityToolCatalog.Names,
            ["host-agent"],
            plugins.List().Select(plugin => plugin.Manifest.Id).ToArray(),
            options.Value.VramBudgetMb,
            supported,
            CompatibilityToolCatalog.Names.Except(supported, StringComparer.Ordinal).ToArray());
    }

    [McpServerTool(Name = "stage_asset")]
    [Description("Stage a local file or HTTPS artifact for import without sending its bytes through model context.")]
    public static Task<StagedAsset> StageAsset(
        AssetStager stager,
        [Description("Absolute local file path or HTTPS URL.")] string source,
        CancellationToken cancellationToken) => stager.StageAsync(source, cancellationToken);

    [McpServerTool(Name = "plugin_search", ReadOnly = true, Idempotent = true)]
    [Description("List installed Palmier plugins, their capabilities, permissions, enabled state, and signature status.")]
    public static IReadOnlyList<InstalledPlugin> PluginSearch(PluginRegistry plugins) => plugins.List();

    [McpServerTool(Name = "plugin_inspect", ReadOnly = true, Idempotent = true)]
    [Description("Inspect one installed plugin before enabling or changing it.")]
    public static InstalledPlugin? PluginInspect(
        PluginRegistry plugins,
        [Description("Plugin manifest id.")] string id) =>
        plugins.List().FirstOrDefault(plugin => string.Equals(plugin.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));
}
