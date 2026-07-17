namespace PalmierPro.Windows.Options;

public sealed class PalmierOptions
{
    public const string SectionName = "Palmier";

    public int McpPort { get; init; } = 19789;
    public int BridgePort { get; init; } = 19790;
    public int MaxContextBytes { get; init; } = 2048;
    public int MaxDeltaBytes { get; init; } = 1024;
    public long MaxStagedAssetBytes { get; init; } = 4L * 1024 * 1024 * 1024;
    public int VramBudgetMb { get; init; } = 8192;
}
