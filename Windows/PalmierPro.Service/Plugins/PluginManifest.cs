namespace PalmierPro.Windows.Plugins;

public sealed record PluginManifest(
    int ManifestVersion,
    string Id,
    string Name,
    string Version,
    string Publisher,
    string? Description,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Capabilities,
    string? Signature,
    string? EntryPoint);

public sealed record InstalledPlugin(
    PluginManifest Manifest,
    bool Enabled,
    bool SignatureValid,
    string Path);
