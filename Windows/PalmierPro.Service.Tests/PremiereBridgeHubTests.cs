using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Persistence;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class PremiereBridgeHubTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-bridge-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SnapshotIsAcknowledgedAndReplacementFailsOldPendingCommandWithoutDisconnectingNewSocket()
    {
        var database = new ContextDatabase(new LocalPaths(_root));
        await database.InitializeAsync(CancellationToken.None);
        var context = new ContextBroker(database, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()));
        var hub = new PremiereBridgeHub(context, database, NullLogger<PremiereBridgeHub>.Instance);
        var first = new TestWebSocket();
        var firstLoop = hub.AcceptAsync(first, CancellationToken.None);

        first.EnqueueText("""
            {"type":"hello","id":null,"baseRevision":0,"payload":{"host":{"host":"Premiere Pro","version":"26.3","os":"Windows","adapter":"test","features":[]},"timeline":null,"capabilities":["timeline.validate"]}}
            """);
        var ack = await first.ReadSentAsync();
        using (var ackJson = JsonDocument.Parse(ack))
        {
            Assert.Equal("context.ack", ackJson.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, ackJson.RootElement.GetProperty("payload").GetProperty("revision").GetInt64());
        }
        Assert.True(hub.IsResponsive);
        Assert.NotNull(hub.LastHostContact);
        var revisionAfterSnapshot = context.Snapshot.Revision;
        first.EnqueueText("""{"type":"context.heartbeat","id":null,"baseRevision":1,"payload":{}}""");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(revisionAfterSnapshot, context.Snapshot.Revision);

        var commandTask = hub.SendCommandAsync("timeline.apply", 1, new { dryRun = true }, TimeSpan.FromSeconds(10), CancellationToken.None);
        await first.ReadSentAsync(); // command is now pending on this socket

        var second = new TestWebSocket();
        var secondLoop = hub.AcceptAsync(second, CancellationToken.None);
        Assert.False(hub.IsResponsive); // replacement has not yet reported a valid host message
        second.EnqueueText("""
            {"type":"hello","id":null,"baseRevision":1,"payload":{"host":{"host":"Premiere Pro","version":"26.3","os":"Windows","adapter":"test","features":[]},"timeline":null,"capabilities":["timeline.validate"]}}
            """);
        var secondAck = await second.ReadSentAsync();
        Assert.True(hub.IsResponsive);
        var pendingResult = await commandTask;
        await firstLoop.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.Equal("premiere_connection_replaced", pendingResult.ErrorCode);
        Assert.Contains("context.ack", secondAck);
        Assert.True(context.Snapshot.Connected);

        second.EnqueueClose();
        await secondLoop.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CompatibilityDispatchGuardsProjectDestinationAndImportsStagedInlineMedia()
    {
        var paths = new LocalPaths(_root);
        var database = new ContextDatabase(paths);
        await database.InitializeAsync(CancellationToken.None);
        var options = Microsoft.Extensions.Options.Options.Create(new PalmierOptions());
        var context = new ContextBroker(database, options);
        var hub = new PremiereBridgeHub(context, database, NullLogger<PremiereBridgeHub>.Instance);
        using var client = new HttpClient();
        var dispatcher = new CompatibilityToolDispatcher(context, hub, paths, database, new MediaAnalysisService(), new LocalProviderService(client), new FrameInspectionService(paths), new ComfyJobService(client), new AssetStager(paths, options, new FixtureClientFactory(client)));
        using var socket = new TestWebSocket();
        var loop = hub.AcceptAsync(socket, CancellationToken.None);
        socket.EnqueueText("""
            {"type":"hello","id":null,"baseRevision":0,"payload":{"host":{"host":"Premiere Pro","version":"26.3","os":"Windows","adapter":"test","features":[]},"timeline":null,"capabilities":[]}}
            """);
        await socket.ReadSentAsync();
        try
        {
            var existing = Path.Combine(paths.Staging, "existing.prproj");
            await File.WriteAllTextAsync(existing, "keep", TestContext.Current.CancellationToken);
            var blocked = await dispatcher.CallAsync("manage_project", JsonSerializer.SerializeToElement(new { action = "create", path = existing }), CancellationToken.None);
            Assert.Equal("destination_exists", blocked.ErrorCode);
            Assert.Equal("keep", File.ReadAllText(existing));

            var badCapture = await dispatcher.CallAsync("capture_frame", JsonSerializer.SerializeToElement(new { mediaPath = existing, sourceSeconds = "wrong" }), CancellationToken.None);
            Assert.Equal("invalid_arguments", badCapture.ErrorCode);

            var invalid = await dispatcher.CallAsync("import_media", JsonSerializer.SerializeToElement(new { source = new { bytes = "AQID", mimeType = "image/png", path = existing } }), CancellationToken.None);
            Assert.Equal("invalid_arguments", invalid.ErrorCode);
            var pending = dispatcher.CallAsync("import_media", JsonSerializer.SerializeToElement(new { source = new { bytes = "AQID", mimeType = "image/png" }, name = "Fixture" }), TestContext.Current.CancellationToken);
            using var command = JsonDocument.Parse(await socket.ReadSentAsync());
            var payload = command.RootElement.GetProperty("payload");
            Assert.Equal("import_media", payload.GetProperty("tool").GetString());
            var staged = payload.GetProperty("arguments").GetProperty("paths")[0].GetString()!;
            Assert.StartsWith(paths.Staging, staged, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("-Fixture.png", staged);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(staged));
            socket.EnqueueText(JsonSerializer.Serialize(new { type = "command.result", id = command.RootElement.GetProperty("id").GetString(), baseRevision = 1, payload = new { success = true, summary = "Fixture imported", data = new { mediaRefs = new[] { "fixture-id" } } } }));
            var result = await pending;
            Assert.True(result.Success);
            Assert.Equal("fixture-id", result.Data.GetProperty("mediaRefs")[0].GetString());

            var missingSize = await dispatcher.CallAsync("import_media", JsonSerializer.SerializeToElement(new { source = new { matte = new { hex = "#123456" } } }), CancellationToken.None);
            Assert.Equal("invalid_arguments", missingSize.ErrorCode);
            var matteTask = dispatcher.CallAsync("import_media", JsonSerializer.SerializeToElement(new { source = new { matte = new { hex = "#123456", aspectRatio = "1:1" } }, name = "Matte" }), TestContext.Current.CancellationToken);
            using var matteCommand = JsonDocument.Parse(await socket.ReadSentAsync());
            var mattePayload = matteCommand.RootElement.GetProperty("payload");
            var mattePath = mattePayload.GetProperty("arguments").GetProperty("paths")[0].GetString()!;
            Assert.EndsWith("-Matte.png", mattePath);
            var media = await new FrameInspectionService(paths).ProbeMediaAsync(mattePath, TestContext.Current.CancellationToken);
            Assert.Equal(1080, media.Streams[0].Width);
            Assert.Equal(1080, media.Streams[0].Height);
            socket.EnqueueText(JsonSerializer.Serialize(new { type = "command.result", id = matteCommand.RootElement.GetProperty("id").GetString(), baseRevision = 1, payload = new { success = true, summary = "Matte imported", data = new { mediaRefs = new[] { "matte-id" } } } }));
            Assert.True((await matteTask).Success);
        }
        finally
        {
            socket.EnqueueClose();
            await loop.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
    }

    private sealed class FixtureClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class TestWebSocket : WebSocket
    {
        private readonly System.Threading.Channels.Channel<Inbound> _inbound = System.Threading.Channels.Channel.CreateUnbounded<Inbound>();
        private readonly System.Threading.Channels.Channel<string> _outbound = System.Threading.Channels.Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public void EnqueueText(string text) => _inbound.Writer.TryWrite(new(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text));
        public void EnqueueClose() => _inbound.Writer.TryWrite(new([], WebSocketMessageType.Close));
        public async Task<string> ReadSentAsync() => await _outbound.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _inbound.Writer.TryWrite(new([], WebSocketMessageType.Close));
            _inbound.Writer.TryComplete();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => Abort();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var inbound = await _inbound.Reader.ReadAsync(cancellationToken);
            if (inbound.Type == WebSocketMessageType.Close)
                return new(0, WebSocketMessageType.Close, true, null, null);
            var count = Math.Min(buffer.Count, inbound.Bytes.Length);
            Array.Copy(inbound.Bytes, 0, buffer.Array!, buffer.Offset, count);
            return new(count, inbound.Type, true, null, null);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _outbound.Writer.TryWrite(Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }

        private sealed record Inbound(byte[] Bytes, WebSocketMessageType Type);
    }
}
