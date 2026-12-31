using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Persistence;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class ExportReceiptTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReservesActivePathsAndPersistsReceiptsAcrossServiceInstances()
    {
        var paths = new LocalPaths(_root);
        var database = new ContextDatabase(paths);
        await database.InitializeAsync(CancellationToken.None);
        var output = Path.Combine(paths.Staging, "cut.mp4");
        Assert.True(await database.TryReserveExportAsync("job1", output, new { mode = "video" }, CancellationToken.None));
        Assert.False(await database.TryReserveExportAsync("job2", output, new { mode = "video" }, CancellationToken.None));
        await database.CompleteExportAsync("job1", "queued", new { status = "queued" }, CancellationToken.None);
        Assert.False(await database.TryReserveExportAsync("job2", output, new { mode = "video" }, CancellationToken.None));
        await File.WriteAllTextAsync(output, "fixture", TestContext.Current.CancellationToken);

        var restarted = new ContextDatabase(paths);
        var job = Assert.Single(await restarted.ListExportsAsync(CancellationToken.None));
        Assert.Equal("job1", job.JobId);
        Assert.Equal("queued", job.Status);
        Assert.True(job.OutputExists);
        await database.CompleteExportAsync("job1", "failed", new { status = "failed" }, CancellationToken.None);
        Assert.True(await database.TryReserveExportAsync("job2", output, new { mode = "video" }, CancellationToken.None));
    }

    [Fact]
    public async Task ListsDurableJobsWhilePremiereIsOffline()
    {
        var paths = new LocalPaths(_root);
        var database = new ContextDatabase(paths);
        await database.InitializeAsync(CancellationToken.None);
        var broker = new ContextBroker(database, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()));
        var bridge = new PremiereBridgeHub(broker, database, NullLogger<PremiereBridgeHub>.Instance);
        using var httpClient = new HttpClient();
        var dispatcher = new CompatibilityToolDispatcher(broker, bridge, paths, database, new MediaAnalysisService(), new LocalProviderService(httpClient), new FrameInspectionService(paths), new ComfyJobService(httpClient), new AssetStager(paths, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()), new ExistingClientFactory(httpClient)));
        await database.TryReserveExportAsync("fixture", Path.Combine(paths.Staging, "cut.fcpxml"), new { mode = "fcpxml" }, CancellationToken.None);
        var result = await dispatcher.CallAsync("manage_exports", JsonSerializer.SerializeToElement(new { action = "list" }), CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("fixture", result.Data.GetProperty("exports")[0].GetProperty("jobId").GetString());
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }

    private sealed class ExistingClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
