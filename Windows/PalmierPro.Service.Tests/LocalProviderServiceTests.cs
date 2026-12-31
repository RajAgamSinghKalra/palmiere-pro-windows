using System.Net;
using System.Text;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class LocalProviderServiceTests
{
    [Fact]
    public async Task ReportsLoopbackProviderModelInventoriesAndReachableWorkflowProvider()
    {
        var seen = new List<Uri>();
        using var client = new HttpClient(new FixtureHandler((request, _) =>
        {
            seen.Add(request.RequestUri!);
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/api/tags" => "{\"models\":[{\"name\":\"llama3.2:latest\"},{\"name\":\"qwen2.5-coder:7b\"}]}",
                "/system_stats" => "{\"system\":{\"os\":\"Windows\"},\"devices\":[]}",
                "/models/checkpoints" => "[\"sdxl_base.safetensors\",\"flux_dev.safetensors\"]",
                _ => throw new InvalidOperationException("Unexpected provider endpoint.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }));

        var inventory = await new LocalProviderService(client).GetInventoryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, inventory.Providers.Count);
        Assert.All(inventory.Providers, provider => Assert.Equal("online", provider.Status));
        Assert.Equal(new[] { "flux_dev.safetensors", "sdxl_base.safetensors" }, inventory.Models.Where(model => model.Provider == "comfyui").Select(model => model.Name).Order().ToArray());
        Assert.Equal(new[] { "llama3.2:latest", "qwen2.5-coder:7b" }, inventory.Models.Where(model => model.Provider == "ollama").Select(model => model.Name).Order().ToArray());
        Assert.Equal(new[] { "comfyui" }, inventory.GenerationProviders);
        Assert.All(seen, uri => Assert.Equal(IPAddress.Loopback, IPAddress.Parse(uri.Host)));
        Assert.All(seen, uri => Assert.Equal("http", uri.Scheme));
    }

    [Fact]
    public async Task ReportsOfflineProvidersWithoutInventingModels()
    {
        using var client = new HttpClient(new FixtureHandler((_, _) => throw new HttpRequestException("connection refused")));
        var inventory = await new LocalProviderService(client).GetInventoryAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, inventory.Providers.Count);
        Assert.All(inventory.Providers, provider => Assert.Equal("offline", provider.Status));
        Assert.All(inventory.Providers, provider => Assert.False(provider.Reachable));
        Assert.Empty(inventory.Models);
    }

    [Fact]
    public async Task MarksMalformedInventoryDegradedAndReturnsNoGuessedNames()
    {
        using var client = new HttpClient(new FixtureHandler((request, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/tags" ? "{\"models\":\"wrong\"}" : "{}", Encoding.UTF8, "application/json") })));
        var inventory = await new LocalProviderService(client).GetInventoryAsync(TestContext.Current.CancellationToken);
        Assert.Equal("degraded", inventory.Providers.Single(provider => provider.Name == "ollama").Status);
        Assert.Empty(inventory.Providers.Single(provider => provider.Name == "ollama").Models);
        Assert.Equal("online", inventory.Providers.Single(provider => provider.Name == "comfyui").Status);
        Assert.Empty(inventory.Models);
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
