using Microsoft.Extensions.Logging;
using PalmierPro.Windows.Infrastructure;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class StructuredLoggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-log-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void RedactorRemovesSecretsFromKeysAndMessages()
    {
        var token = new string('a', 64);

        Assert.Equal("[REDACTED]", StructuredLogRedactor.Redact("pairingToken", token));
        Assert.Equal("credential [REDACTED_TOKEN]", StructuredLogRedactor.RedactText($"credential {token}"));
        Assert.Equal("Bearer [REDACTED]", StructuredLogRedactor.RedactText("Bearer private-value"));
    }

    [Fact]
    public void ProviderWritesJsonLinesAndRotatesWithRetention()
    {
        Directory.CreateDirectory(_root);
        using var provider = new JsonFileLoggerProvider(_root, 64 * 1024, 2);
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Information));
        var logger = factory.CreateLogger("test");
        var token = new string('b', 64);

        for (var index = 0; index < 40; index += 1)
        {
            using var scope = logger.BeginScope(new Dictionary<string, object?> { ["correlationId"] = "test-correlation" });
            logger.LogInformation("Entry {Index} {Payload} {PairingToken}", index, new string('x', 4096), token);
        }

        var files = Directory.GetFiles(_root, "service-*.jsonl");
        Assert.InRange(files.Length, 1, 2);
        var contents = string.Concat(files.Select(File.ReadAllText));
        Assert.Contains("test-correlation", contents);
        Assert.Contains("[REDACTED]", contents);
        Assert.DoesNotContain(token, contents);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
