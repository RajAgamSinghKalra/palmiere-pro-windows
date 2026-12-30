using System.Text.Json;
using Microsoft.Extensions.Options;
using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Persistence;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class ContextBrokerTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void CompatibilityCatalogMatchesTheSwiftMcpSurface()
    {
        Assert.Equal(50, CompatibilityToolCatalog.Names.Length);
        Assert.Equal(CompatibilityToolCatalog.Names.Length, CompatibilityToolCatalog.Names.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("manage_project", CompatibilityToolCatalog.Names);
        Assert.Contains("get_timeline", CompatibilityToolCatalog.Names);
        Assert.Contains("generate_video", CompatibilityToolCatalog.Names);
        Assert.Contains("manage_markers", CompatibilityToolCatalog.Names);
    }

    [Fact]
    public async Task SnapshotAndDeltaAdvanceMonotonically()
    {
        var paths = new LocalPaths(_root);
        var database = new ContextDatabase(paths);
        await database.InitializeAsync(CancellationToken.None);
        var broker = new ContextBroker(database, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()));
        var empty = JsonSerializer.SerializeToElement(new { });
        var host = new HostCapabilities("Premiere Pro", "26.3", "Windows 11", "uxp-26.3", ["transactions"]);
        var timeline = new TimelineContext("p1", "Project", "s1", "Sequence", 0, false, empty, empty);

        var first = await broker.ApplySnapshotAsync(host, timeline, ["timeline.read"], CancellationToken.None);
        var second = await broker.ApplyDeltaAsync(
            [new ContextChange("/timeline/playheadTicks", "replace", JsonSerializer.SerializeToElement(1000))],
            [],
            null,
            CancellationToken.None);

        Assert.Equal(1, first.Revision);
        Assert.Equal(2, second.Revision);
        var delta = broker.GetDelta(1);
        Assert.False(delta.RequiresSnapshot);
        Assert.Equal(2, delta.ToRevision);
        Assert.Single(delta.Changes);
        Assert.Equal(1000, broker.Snapshot.Timeline?.PlayheadTicks);
    }

    [Fact]
    public async Task MissingHistoryRequiresSnapshot()
    {
        var paths = new LocalPaths(_root);
        var database = new ContextDatabase(paths);
        await database.InitializeAsync(CancellationToken.None);
        var broker = new ContextBroker(database, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()));

        var delta = broker.GetDelta(-1);

        Assert.True(delta.RequiresSnapshot);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }
}
