using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PalmierPro.Windows.Contracts;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Persistence;

namespace PalmierPro.Windows.Services;

public sealed class PremiereBridgeHub
{
    private const int MaxMessageBytes = 1024 * 1024;
    private readonly ContextBroker _context;
    private readonly ContextDatabase _database;
    private readonly ILogger<PremiereBridgeHub> _logger;
    private readonly ConcurrentDictionary<string, PendingCommand> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Lock _socketGate = new();
    private WebSocket? _socket;
    private DateTimeOffset? _lastHostContact;
    private static readonly TimeSpan HostStaleAfter = TimeSpan.FromSeconds(20);

    public PremiereBridgeHub(ContextBroker context, ContextDatabase database, ILogger<PremiereBridgeHub> logger)
    {
        _context = context;
        _database = database;
        _logger = logger;
    }

    public bool IsConnected
    {
        get { lock (_socketGate) return _socket?.State == WebSocketState.Open; }
    }

    public DateTimeOffset? LastHostContact
    {
        get { lock (_socketGate) return _lastHostContact; }
    }

    public bool IsResponsive
    {
        get { lock (_socketGate) return _socket?.State == WebSocketState.Open && _lastHostContact is { } contact && DateTimeOffset.UtcNow - contact <= HostStaleAfter; }
    }

    public async Task AcceptAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        WebSocket? replaced;
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            lock (_socketGate)
            {
                replaced = _socket;
                _socket = socket;
                _lastHostContact = null;
            }
        }
        finally { _lifecycleGate.Release(); }

        if (replaced is not null) FailPending(replaced, "premiere_connection_replaced");

        if (replaced is not null && replaced.State == WebSocketState.Open)
        {
            // Abort terminates the old receive loop without waiting for the peer's close handshake.
            try { replaced.Abort(); }
            catch (ObjectDisposedException) { }
        }

        await _database.AppendAuditAsync("bridge", "Premiere connected", null, cancellationToken);
        _logger.LogInformation("Premiere bridge connected");

        try
        {
            await ReceiveLoopAsync(socket, cancellationToken);
        }
        finally
        {
            var wasCurrent = false;
            await _lifecycleGate.WaitAsync(CancellationToken.None);
            try
            {
                lock (_socketGate)
                {
                    if (ReferenceEquals(_socket, socket)) { _socket = null; _lastHostContact = null; wasCurrent = true; }
                }
                FailPending(socket, "premiere_disconnected");
                if (wasCurrent)
                    await _context.MarkDisconnectedAsync(CancellationToken.None);
            }
            finally { _lifecycleGate.Release(); }
            if (wasCurrent)
            {
                await _database.AppendAuditAsync("bridge", "Premiere disconnected", null, CancellationToken.None);
                _logger.LogInformation("Premiere bridge disconnected");
            }
        }
    }

    public async Task<BridgeCommandResult> SendCommandAsync(
        string type,
        long baseRevision,
        object payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        WebSocket? socket;
        lock (_socketGate) socket = _socket;
        if (socket?.State != WebSocketState.Open)
        {
            _logger.LogWarning("Bridge command {CommandType} rejected because Premiere is offline", type);
            return new("", false, null, "premiere_not_connected", JsonDefaults.EmptyObject);
        }

        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<BridgeCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingCommand(socket, completion);
        if (!_pending.TryAdd(id, pending)) throw new InvalidOperationException("Unable to allocate bridge command.");

        try
        {
            using var scope = _logger.BeginScope(new Dictionary<string, object?> { ["commandId"] = id });
            _logger.LogInformation("Sending bridge command {CommandType} at revision {BaseRevision}", type, baseRevision);
            var command = new BridgeCommand(type, id, baseRevision, payload);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(command, JsonDefaults.Options);
            await _sendGate.WaitAsync(cancellationToken);
            try
            {
                if (!IsCurrentOpenSocket(socket)) return new(id, false, null, "premiere_connection_replaced", JsonDefaults.EmptyObject);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            }
            finally
            {
                _sendGate.Release();
            }

            var result = await completion.Task.WaitAsync(timeout, cancellationToken);
            _logger.LogInformation("Bridge command {CommandType} completed with success {Success} and error {ErrorCode}",
                type, result.Success, result.ErrorCode);
            return result;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Bridge command {CommandType} timed out", type);
            return new(id, false, null, "premiere_timeout", JsonDefaults.EmptyObject);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (!IsCurrentOpenSocket(socket)) break;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                _logger.LogInformation("Premiere requested bridge close with status {CloseStatus}", result.CloseStatus);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellationToken);
                break;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                message.SetLength(0);
                if (!result.EndOfMessage) await DrainMessageAsync(socket, result, buffer, cancellationToken);
                continue;
            }
            if (message.Length + result.Count > MaxMessageBytes)
            {
                _logger.LogWarning("Closed oversized Premiere bridge message");
                await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Bridge message exceeds limit", cancellationToken);
                break;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Text)
            {
                try
                {
                    var envelope = JsonSerializer.Deserialize<BridgeMessage>(message.ToArray(), JsonDefaults.Options);
                    if (envelope is not null && IsCurrentOpenSocket(socket)) await HandleMessageAsync(socket, envelope, cancellationToken);
                }
                catch (JsonException error)
                {
                    _logger.LogWarning(error, "Ignored malformed Premiere bridge message");
                }
            }
            message.SetLength(0);
        }
    }

    private async Task HandleMessageAsync(WebSocket socket, BridgeMessage message, CancellationToken cancellationToken)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?> { ["messageId"] = message.Id });
        _logger.LogDebug("Received Premiere bridge message {MessageType}", message.Type);
        switch (message.Type)
        {
            case "hello":
            case "context.snapshot":
            {
                var payload = message.Payload.Deserialize<SnapshotPayload>(JsonDefaults.Options);
                if (payload is not null)
                {
                    ContextSnapshot? snapshot = null;
                    await _lifecycleGate.WaitAsync(cancellationToken);
                    try
                    {
                        if (IsCurrentOpenSocket(socket))
                        {
                            RecordHostContact(socket);
                            snapshot = await _context.ApplySnapshotAsync(payload.Host, payload.Timeline, payload.Capabilities, cancellationToken);
                        }
                    }
                    finally { _lifecycleGate.Release(); }
                    if (snapshot is not null) await SendContextAckAsync(socket, snapshot.Revision, cancellationToken);
                }
                break;
            }
            case "context.heartbeat":
                if (message.Payload.ValueKind == JsonValueKind.Object && IsCurrentOpenSocket(socket)) RecordHostContact(socket);
                break;
            case "context.delta":
            {
                var payload = message.Payload.Deserialize<DeltaPayload>(JsonDefaults.Options);
                if (payload is not null)
                {
                    ContextSnapshot? snapshot = null;
                    await _lifecycleGate.WaitAsync(cancellationToken);
                    try
                    {
                        if (IsCurrentOpenSocket(socket))
                        {
                            RecordHostContact(socket);
                            snapshot = await _context.ApplyDeltaAsync(payload.Changes, payload.InvalidatedRanges, payload.Timeline, cancellationToken);
                        }
                    }
                    finally { _lifecycleGate.Release(); }
                    if (snapshot is not null) await SendContextAckAsync(socket, snapshot.Revision, cancellationToken);
                }
                break;
            }
            case "command.result":
            {
                if (message.Id is null || !_pending.TryGetValue(message.Id, out var pending) || !ReferenceEquals(pending.Socket, socket)) break;
                var payload = message.Payload.Deserialize<CommandResultPayload>(JsonDefaults.Options);
                if (payload is null) break;
                RecordHostContact(socket);
                pending.Completion.TrySetResult(new(
                    message.Id,
                    payload?.Success ?? false,
                    payload?.Summary,
                    payload?.ErrorCode,
                    payload?.Data ?? JsonDefaults.EmptyObject));
                break;
            }
            default:
                _logger.LogWarning("Ignored unknown Premiere bridge message {MessageType}", message.Type);
                break;
        }
    }

    private sealed record SnapshotPayload(HostCapabilities Host, TimelineContext? Timeline, IReadOnlyList<string> Capabilities);
    private sealed record DeltaPayload(IReadOnlyList<ContextChange> Changes, IReadOnlyList<FrameRange> InvalidatedRanges, TimelineContext? Timeline);
    private sealed record CommandResultPayload(bool Success, string? Summary, string? ErrorCode, JsonElement Data);
    private sealed record PendingCommand(WebSocket Socket, TaskCompletionSource<BridgeCommandResult> Completion);

    private async Task SendContextAckAsync(WebSocket socket, long revision, CancellationToken cancellationToken)
    {
        if (!IsCurrentOpenSocket(socket)) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "context.ack", id = (string?)null, baseRevision = revision, payload = new { revision }
        }, JsonDefaults.Options);
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            if (IsCurrentOpenSocket(socket)) await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally { _sendGate.Release(); }
    }

    private bool IsCurrentOpenSocket(WebSocket socket)
    {
        lock (_socketGate) return ReferenceEquals(_socket, socket) && socket.State == WebSocketState.Open;
    }

    private void RecordHostContact(WebSocket socket)
    {
        lock (_socketGate)
            if (ReferenceEquals(_socket, socket) && socket.State == WebSocketState.Open)
                _lastHostContact = DateTimeOffset.UtcNow;
    }

    private void FailPending(WebSocket socket, string errorCode)
    {
        foreach (var (id, pending) in _pending)
        {
            if (ReferenceEquals(pending.Socket, socket) && _pending.TryRemove(id, out _))
                pending.Completion.TrySetResult(new(id, false, null, errorCode, JsonDefaults.EmptyObject));
        }
    }

    private static async Task DrainMessageAsync(WebSocket socket, WebSocketReceiveResult first, byte[] buffer, CancellationToken cancellationToken)
    {
        while (!first.EndOfMessage) first = await socket.ReceiveAsync(buffer, cancellationToken);
    }
}
