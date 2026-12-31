using System.Net;
using System.Text.Json;

namespace PalmierPro.Windows.Services;

public sealed record LocalModel(string Name, string Provider, string Kind);

public sealed record LocalProviderStatus(
    string Name,
    string Endpoint,
    string Status,
    bool Reachable,
    IReadOnlyList<LocalModel> Models,
    string? Detail);

public sealed record LocalProviderInventory(
    IReadOnlyList<LocalProviderStatus> Providers,
    IReadOnlyList<LocalModel> Models,
    IReadOnlyList<string> GenerationProviders);

/// <summary>Read-only inventory of local generation services. Only fixed loopback HTTP endpoints are queried.</summary>
public sealed class LocalProviderService(HttpClient httpClient)
{
    private static readonly Uri OllamaTags = new("http://127.0.0.1:11434/api/tags");
    private static readonly Uri ComfyStats = new("http://127.0.0.1:8188/system_stats");
    private static readonly Uri ComfyCheckpoints = new("http://127.0.0.1:8188/models/checkpoints");
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(700);

    public async Task<LocalProviderInventory> GetInventoryAsync(CancellationToken cancellationToken = default)
    {
        var ollamaTask = ProbeOllamaAsync(cancellationToken);
        var comfyTask = ProbeComfyAsync(cancellationToken);
        var providers = await Task.WhenAll(ollamaTask, comfyTask);
        var ordered = providers.OrderBy(provider => provider.Name, StringComparer.Ordinal).ToArray();
        var generation = ordered.Where(provider => provider.Name == "comfyui" && provider.Reachable && provider.Status == "online").Select(provider => provider.Name).ToArray();
        return new(ordered, ordered.SelectMany(provider => provider.Models).ToArray(), generation);
    }

    private async Task<LocalProviderStatus> ProbeOllamaAsync(CancellationToken cancellationToken)
    {
        var endpoint = OllamaTags.ToString();
        try
        {
            using var response = await GetAsync(OllamaTags, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return Offline("ollama", endpoint, $"Local Ollama returned HTTP {(int)response.StatusCode}.");
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("models", out var modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
                return Degraded("ollama", endpoint, "Local Ollama returned an unexpected model inventory.");
            var models = modelsElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                .Select(item => item.GetProperty("name").GetString())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new LocalModel(name!, "ollama", "language"))
                .ToArray();
            return new("ollama", endpoint, "online", true, models, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Offline("ollama", endpoint, "Local Ollama did not respond within 700 ms."); }
        catch (HttpRequestException) { return Offline("ollama", endpoint, "Local Ollama is not reachable."); }
        catch (JsonException) { return Degraded("ollama", endpoint, "Local Ollama returned invalid JSON."); }
    }

    private async Task<LocalProviderStatus> ProbeComfyAsync(CancellationToken cancellationToken)
    {
        var endpoint = ComfyStats.ToString();
        try
        {
            using var response = await GetAsync(ComfyStats, cancellationToken);
            if (!response.IsSuccessStatusCode) return Offline("comfyui", endpoint, $"Local ComfyUI returned HTTP {(int)response.StatusCode}.");
            using var stats = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var models = Array.Empty<LocalModel>();
            using (var checkpointResponse = await GetAsync(ComfyCheckpoints, cancellationToken))
            {
                if (checkpointResponse.IsSuccessStatusCode)
                {
                    using var checkpoints = await JsonDocument.ParseAsync(await checkpointResponse.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                    if (checkpoints.RootElement.ValueKind == JsonValueKind.Array)
                        models = checkpoints.RootElement.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            .Select(item => new LocalModel(item.GetString()!, "comfyui", "checkpoint"))
                            .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                }
            }
            return new("comfyui", endpoint, "online", true, models, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Offline("comfyui", endpoint, "Local ComfyUI did not respond within 700 ms."); }
        catch (HttpRequestException) { return Offline("comfyui", endpoint, "Local ComfyUI is not reachable."); }
        catch (JsonException) { return Degraded("comfyui", endpoint, "Local ComfyUI returned invalid JSON."); }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttp || !IPAddress.TryParse(endpoint.Host, out var address) || !IPAddress.IsLoopback(address))
            throw new InvalidOperationException("Provider probes are restricted to loopback HTTP endpoints.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        return await httpClient.GetAsync(endpoint, HttpCompletionOption.ResponseContentRead, timeout.Token);
    }

    private static LocalProviderStatus Offline(string name, string endpoint, string detail) => new(name, endpoint, "offline", false, [], detail);
    private static LocalProviderStatus Degraded(string name, string endpoint, string detail) => new(name, endpoint, "degraded", true, [], detail);
}
