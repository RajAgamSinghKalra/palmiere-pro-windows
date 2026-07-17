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
    private readonly ContextBroker _context;
    private readonly ContextDatabase _database;
    private readonly ILogger<PremiereBridgeHub> _logger;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BridgeCommandResult>> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Lock _socketGate = new();
    private WebSocket? _socket;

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

    public async Task AcceptAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        WebSocket? replaced;
        lock (_socketGate)
        {
            replaced = _socket;
            _socket = socket;
        }

        if (replaced is not null && replaced.State == WebSocketState.Open)
        {
            await replaced.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Replaced by a newer Premiere connection", cancellationToken);
        }

        await _database.AppendAuditAsync("bridge", "Premiere connected", null, cancellationToken);
        _logger.LogInformation("Premiere bridge connected");

        try
        {
            await ReceiveLoopAsync(socket, cancellationToken);
        }
        finally
        {
            lock (_socketGate)
            {
                if (ReferenceEquals(_socket, socket)) _socket = null;
            }
            await _context.MarkDisconnectedAsync(CancellationToken.None);
            await _database.AppendAuditAsync("bridge", "Premiere disconnected", null, CancellationToken.None);
            _logger.LogInformation("Premiere bridge disconnected");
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
        if (!_pending.TryAdd(id, completion)) throw new InvalidOperationException("Unable to allocate bridge command.");

        try
        {
            using var scope = _logger.BeginScope(new Dictionary<string, object?> { ["commandId"] = id });
            _logger.LogInformation("Sending bridge command {CommandType} at revision {BaseRevision}", type, baseRevision);
            var command = new BridgeCommand(type, id, baseRevision, payload);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(command, JsonDefaults.Options);
            await _sendGate.WaitAsync(cancellationToken);
            try
            {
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
            if (result.MessageType == WebSocketMessageType.Close)
            {
                _logger.LogInformation("Premiere requested bridge close with status {CloseStatus}", result.CloseStatus);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellationToken);
                break;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Text)
            {
                try
                {
                    var envelope = JsonSerializer.Deserialize<BridgeMessage>(message.ToArray(), JsonDefaults.Options);
                    if (envelope is not null) await HandleMessageAsync(envelope, cancellationToken);
                }
                catch (JsonException error)
                {
                    _logger.LogWarning(error, "Ignored malformed Premiere bridge message");
                }
            }
            message.SetLength(0);
        }
    }

    private async Task HandleMessageAsync(BridgeMessage message, CancellationToken cancellationToken)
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
                    await _context.ApplySnapshotAsync(payload.Host, payload.Timeline, payload.Capabilities, cancellationToken);
                }
                break;
            }
            case "context.delta":
            {
                var payload = message.Payload.Deserialize<DeltaPayload>(JsonDefaults.Options);
                if (payload is not null)
                {
                    await _context.ApplyDeltaAsync(payload.Changes, payload.InvalidatedRanges, payload.Timeline, cancellationToken);
                }
                break;
            }
            case "command.result":
            {
                if (message.Id is null || !_pending.TryGetValue(message.Id, out var completion)) break;
                var payload = message.Payload.Deserialize<CommandResultPayload>(JsonDefaults.Options);
                completion.TrySetResult(new(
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
}
