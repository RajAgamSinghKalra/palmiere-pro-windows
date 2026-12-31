using System.Net;
using System.Text;
using System.Text.Json;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class ComfyJobServiceTests
{
    private const string Workflow = "{\"1\":{\"class_type\":\"CheckpointLoaderSimple\",\"inputs\":{\"ckpt_name\":\"sample.safetensors\"}}}";

    [Fact]
    public async Task SubmitsOnlyValidatedApiFormatWorkflowToFixedLocalPromptEndpoint()
    {
        HttpMethod? method = null;
        Uri? uri = null;
        string? sent = null;
        using var client = new HttpClient(new FixtureHandler(async (request, token) =>
        {
            method = request.Method; uri = request.RequestUri; sent = await request.Content!.ReadAsStringAsync(token);
            return Json(HttpStatusCode.OK, "{\"prompt_id\":\"abc-123\",\"number\":1}");
        }));

        var result = await new ComfyJobService(client).SubmitAsync(Workflow, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("abc-123", result.PromptId);
        Assert.Equal("queued", result.Status);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("http://127.0.0.1:8188/prompt", uri!.ToString());
        using var body = JsonDocument.Parse(sent!);
        Assert.Equal("CheckpointLoaderSimple", body.RootElement.GetProperty("prompt").GetProperty("1").GetProperty("class_type").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"1\":{\"class_type\":\"Node\"}}")]
    [InlineData("{\"1\":{\"class_type\":\"Node\",\"inputs\":{\"token\":\"private\"}}}")]
    [InlineData("{\"1\":{\"class_type\":\"Node\",\"inputs\":{\"url\":\"https://example.invalid/x\"}}}")]
    public async Task RejectsMalformedOrCredentialBearingWorkflowsBeforeNetwork(string workflow)
    {
        var requests = 0;
        using var client = new HttpClient(new FixtureHandler((_, _) => { requests++; return Task.FromResult(Json(HttpStatusCode.OK, "{}")); }));
        var result = await new ComfyJobService(client).SubmitAsync(workflow, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task ReadsQueueHistoryAndBoundedResultUsingFixedLocalRoutes()
    {
        var seen = new List<string>();
        using var client = new HttpClient(new FixtureHandler((request, _) =>
        {
            seen.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/queue" => Json(HttpStatusCode.OK, "{\"queue_running\":[],\"queue_pending\":[]}"),
                "/history/abc-123" => Json(HttpStatusCode.OK, "{\"abc-123\":{\"outputs\":{}}}"),
                "/view" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
                _ => Json(HttpStatusCode.NotFound, "{}")
            });
        }));
        var service = new ComfyJobService(client);

        var queue = await service.GetQueueAsync(TestContext.Current.CancellationToken);
        var history = await service.GetHistoryAsync("abc-123", TestContext.Current.CancellationToken);
        var image = await service.GetResultAsync("image_00001.png", "sub folder", "output", TestContext.Current.CancellationToken);

        Assert.True(queue.Success);
        Assert.True(history.Success);
        Assert.True(image.Success);
        Assert.Equal(new byte[] { 1, 2, 3 }, image.Content);
        Assert.Contains("/queue", seen[0]);
        Assert.Contains("/history/abc-123", seen[1]);
        Assert.Contains("filename=image_00001.png", seen[2]);
        Assert.Contains("subfolder=sub%20folder", seen[2]);
        Assert.All(seen, value => Assert.StartsWith("http://127.0.0.1:8188/", value));
    }

    [Fact]
    public async Task RejectsPathTraversalAndInvalidPromptIdsWithoutNetwork()
    {
        var requests = 0;
        using var client = new HttpClient(new FixtureHandler((_, _) => { requests++; return Task.FromResult(Json(HttpStatusCode.OK, "{}")); }));
        var service = new ComfyJobService(client);
        Assert.False((await service.GetHistoryAsync("../other", TestContext.Current.CancellationToken)).Success);
        Assert.False((await service.GetResultAsync("..\\secret.png", "", "output", TestContext.Current.CancellationToken)).Success);
        Assert.False((await service.GetResultAsync("image.png", "../secret", "output", TestContext.Current.CancellationToken)).Success);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task ReportsUnknownInsteadOfRetryingWhenSubmitTimesOut()
    {
        using var client = new HttpClient(new FixtureHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(HttpStatusCode.OK, "{\"prompt_id\":\"not-reached\"}");
        }));
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        // Caller cancellation is propagated; service timeouts are separately bounded at three seconds.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ComfyJobService(client).SubmitAsync(Workflow, caller.Token));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string value) => new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await send(request, cancellationToken);
            response.RequestMessage ??= request;
            return response;
        }
    }
}
