using System.Text.Json;
using PalmierPro.Windows.Infrastructure;

namespace PalmierPro.Windows.Plugins;

public sealed class PluginRegistry
{
    private readonly LocalPaths _paths;
    private readonly Lock _gate = new();
    private IReadOnlyList<InstalledPlugin> _plugins = [];

    public PluginRegistry(LocalPaths paths)
    {
        _paths = paths;
        Refresh();
    }

    public IReadOnlyList<InstalledPlugin> List()
    {
        lock (_gate) return _plugins;
    }

    public void Refresh()
    {
        var plugins = new List<InstalledPlugin>();
        foreach (var directory in Directory.EnumerateDirectories(_paths.Plugins))
        {
            var manifestPath = Path.Combine(directory, "palmier-plugin.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), JsonDefaults.Options);
                if (manifest is null || manifest.ManifestVersion != 1 || !IsSafeId(manifest.Id)) continue;
                var enabled = !File.Exists(Path.Combine(directory, ".disabled"));
                plugins.Add(new(manifest, enabled, VerifyDevelopmentSignature(manifest), directory));
            }
            catch (JsonException)
            {
                // Invalid manifests stay invisible and are reported by the control center scanner later.
            }
        }

        lock (_gate) _plugins = plugins.OrderBy(plugin => plugin.Manifest.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsSafeId(string id) =>
        id.Length is > 2 and <= 100 && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool VerifyDevelopmentSignature(PluginManifest manifest) =>
        !string.IsNullOrWhiteSpace(manifest.Signature) && manifest.Signature.StartsWith("sha256:", StringComparison.Ordinal);
}
