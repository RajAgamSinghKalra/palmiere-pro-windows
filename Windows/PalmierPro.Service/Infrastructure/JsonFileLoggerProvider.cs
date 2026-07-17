using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PalmierPro.Windows.Infrastructure;

public sealed class JsonFileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _retainedFiles;
    private readonly Lock _gate = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
    private string? _activePath;

    public JsonFileLoggerProvider(string directory, long maxBytes, int retainedFiles)
    {
        _directory = directory;
        _maxBytes = Math.Max(64 * 1024, maxBytes);
        _retainedFiles = Math.Max(2, retainedFiles);
        Directory.CreateDirectory(_directory);
        Prune();
    }

    public ILogger CreateLogger(string categoryName) => new JsonFileLogger(this, categoryName);
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public void Dispose() { }

    private void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception, object? state)
    {
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        AddState(properties, state);
        _scopes.ForEachScope((scope, target) => AddState(target, scope), properties);

        var entry = new Dictionary<string, object?>
        {
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["level"] = level.ToString(),
            ["category"] = category,
            ["eventId"] = eventId.Id,
            ["eventName"] = eventId.Name,
            ["message"] = StructuredLogRedactor.RedactText(message),
            ["properties"] = properties,
            ["exception"] = exception is null ? null : StructuredLogRedactor.RedactText(exception.ToString())
        };
        try
        {
            var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
            var bytes = Encoding.UTF8.GetByteCount(line);

            lock (_gate)
            {
                var path = SelectPath(bytes);
                File.AppendAllText(path, line, Encoding.UTF8);
                Prune();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (NotSupportedException) { }
    }

    private string SelectPath(int pendingBytes)
    {
        var date = DateTime.UtcNow.ToString("yyyyMMdd");
        if (_activePath is not null && Path.GetFileName(_activePath).StartsWith($"service-{date}-", StringComparison.Ordinal))
        {
            var length = File.Exists(_activePath) ? new FileInfo(_activePath).Length : 0;
            if (length + pendingBytes <= _maxBytes) return _activePath;
        }

        var sequence = 0;
        string candidate;
        do
        {
            candidate = Path.Combine(_directory, $"service-{date}-{sequence:D3}.jsonl");
            sequence += 1;
        } while (File.Exists(candidate) && new FileInfo(candidate).Length + pendingBytes > _maxBytes);

        _activePath = candidate;
        Prune();
        return candidate;
    }

    private void Prune()
    {
        foreach (var file in Directory.EnumerateFiles(_directory, "service-*.jsonl")
                     .Select(path => new FileInfo(path))
                     .OrderByDescending(file => file.LastWriteTimeUtc)
                     .Skip(_retainedFiles))
        {
            try { file.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void AddState(IDictionary<string, object?> properties, object? state)
    {
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs)
            {
                if (pair.Key == "{OriginalFormat}") continue;
                properties[pair.Key] = StructuredLogRedactor.Redact(pair.Key, pair.Value);
            }
            return;
        }
        if (state is not null) properties["scope"] = StructuredLogRedactor.RedactText(state.ToString() ?? "");
    }

    private sealed class JsonFileLogger(JsonFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) provider.Write(category, logLevel, eventId, formatter(state, exception), exception, state);
        }
    }
}
