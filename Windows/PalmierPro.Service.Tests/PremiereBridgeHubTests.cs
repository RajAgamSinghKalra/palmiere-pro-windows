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

        var commandTask = hub.SendCommandAsync("timeline.apply", 1, new { dryRun = true }, TimeSpan.FromSeconds(10), CancellationToken.None);
        await first.ReadSentAsync(); // command is now pending on this socket

        var second = new TestWebSocket();
        var secondLoop = hub.AcceptAsync(second, CancellationToken.None);
        second.EnqueueText("""
            {"type":"hello","id":null,"baseRevision":1,"payload":{"host":{"host":"Premiere Pro","version":"26.3","os":"Windows","adapter":"test","features":[]},"timeline":null,"capabilities":["timeline.validate"]}}
            """);
        var secondAck = await second.ReadSentAsync();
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
