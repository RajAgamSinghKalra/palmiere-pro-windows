using System.Net;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Persistence;
using PalmierPro.Windows.Plugins;
using PalmierPro.Windows.Security;
using PalmierPro.Windows.Services;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = "wwwroot"
});
builder.Configuration.AddEnvironmentVariables("PALMIER_");
builder.Services.Configure<PalmierOptions>(builder.Configuration.GetSection(PalmierOptions.SectionName));

var localPaths = new LocalPaths();
var logMaxBytes = builder.Configuration.GetValue("Logging:File:MaxBytes", 5 * 1024 * 1024L);
var retainedLogFiles = builder.Configuration.GetValue("Logging:File:RetainedFiles", 14);
builder.Logging.AddProvider(new JsonFileLoggerProvider(localPaths.Logs, logMaxBytes, retainedLogFiles));

var configured = builder.Configuration.GetSection(PalmierOptions.SectionName).Get<PalmierOptions>() ?? new();
builder.WebHost.ConfigureKestrel(server =>
{
    server.ListenLocalhost(configured.McpPort);
    if (configured.BridgePort != configured.McpPort) server.ListenLocalhost(configured.BridgePort);
});

builder.Services.AddSingleton(localPaths);
builder.Services.AddSingleton<PairingTokenStore>();
builder.Services.AddSingleton<ContextDatabase>();
builder.Services.AddSingleton<ContextBroker>();
builder.Services.AddSingleton<PremiereBridgeHub>();
builder.Services.AddSingleton<MutationService>();
builder.Services.AddSingleton<CompatibilityToolDispatcher>();
builder.Services.AddSingleton<PluginRegistry>();
builder.Services.AddSingleton<AssetStager>();
builder.Services.AddSingleton(new MediaAnalysisService());
builder.Services.AddSingleton(new FrameInspectionService(localPaths));
builder.Services.AddHttpClient<LocalProviderService>(client =>
{
    client.MaxResponseContentBufferSize = 1024 * 1024;
    client.Timeout = TimeSpan.FromSeconds(2);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddHttpClient<ComfyJobService>(client =>
{
    client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddHttpClient(nameof(AssetStager), client =>
{
    client.Timeout = TimeSpan.FromMinutes(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("PalmierPro-Windows/0.1");
});

builder.Services
    .AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly();

var app = builder.Build();
var serviceLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PalmierPro.Service");
var database = app.Services.GetRequiredService<ContextDatabase>();
await database.InitializeAsync(app.Lifetime.ApplicationStopping);

var tokenStore = app.Services.GetRequiredService<PairingTokenStore>();
if (args.Contains("--print-pairing-token", StringComparer.OrdinalIgnoreCase))
{
    Console.WriteLine(tokenStore.DisplayToken);
    return;
}

app.Use(async (context, next) =>
{
    var suppliedCorrelation = context.Request.Headers["X-Correlation-ID"].FirstOrDefault()
        ?? context.Request.Query["correlationId"].FirstOrDefault();
    var correlationId = suppliedCorrelation is not null && suppliedCorrelation.Length is >= 8 and <= 64 &&
        suppliedCorrelation.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
        ? suppliedCorrelation
        : Guid.NewGuid().ToString("N");
    context.Response.Headers["X-Correlation-ID"] = correlationId;
    using var scope = serviceLogger.BeginScope(new Dictionary<string, object?> { ["correlationId"] = correlationId });
    var stopwatch = Stopwatch.StartNew();
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null || !IPAddress.IsLoopback(remote))
    {
        serviceLogger.LogWarning("Rejected non-loopback request {Method} {Path}", context.Request.Method, context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "loopback_only" });
        return;
    }
    serviceLogger.LogInformation("Request started {Method} {Path}", context.Request.Method, context.Request.Path);
    try
    {
        await next();
        serviceLogger.LogInformation("Request completed {Method} {Path} {StatusCode} in {ElapsedMs} ms",
            context.Request.Method, context.Request.Path, context.Response.StatusCode, stopwatch.Elapsed.TotalMilliseconds);
    }
    catch (Exception error)
    {
        serviceLogger.LogError(error, "Request failed {Method} {Path} after {ElapsedMs} ms",
            context.Request.Method, context.Request.Path, stopwatch.Elapsed.TotalMilliseconds);
        throw;
    }
});

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", (ContextBroker context, PremiereBridgeHub bridge, IOptions<PalmierOptions> options) => Results.Json(new
{
    status = "ok",
    service = "palmier-pro-windows",
    version = typeof(Program).Assembly.GetName().Version?.ToString(),
    premiereConnected = bridge.IsConnected,
    premiereResponsive = bridge.IsResponsive,
    lastHostContact = bridge.LastHostContact,
    revision = context.Snapshot.Revision,
    mcp = $"http://127.0.0.1:{options.Value.McpPort}/mcp",
    bridge = $"ws://127.0.0.1:{options.Value.BridgePort}/bridge",
    pairing = "Run with --print-pairing-token to retrieve the per-user token."
}));

app.Map("/bridge", async (HttpContext context, PairingTokenStore tokens, PremiereBridgeHub bridge) =>
{
    if (context.Connection.LocalPort != configured.BridgePort)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
        return;
    }
    var protocols = context.WebSockets.WebSocketRequestedProtocols;
    if (!protocols.Contains("palmier.v1", StringComparer.Ordinal))
    {
        serviceLogger.LogWarning("Bridge handshake rejected because the required protocol was not offered");
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    var candidate = protocols.FirstOrDefault(protocol => protocol.Length == 64);
    using var socket = await context.WebSockets.AcceptWebSocketAsync("palmier.v1");
    if (!tokens.Validate(candidate))
    {
        serviceLogger.LogWarning("Bridge authentication rejected");
        await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation,
            "Pairing token was rejected", context.RequestAborted);
        return;
    }

    serviceLogger.LogInformation("Bridge authentication accepted");
    await bridge.AcceptAsync(socket, context.RequestAborted);
});

app.MapMcp("/mcp");
await app.RunAsync();
