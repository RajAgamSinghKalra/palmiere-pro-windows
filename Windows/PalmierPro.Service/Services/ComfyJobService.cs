using System.Net;
using System.Text;
using System.Text.Json;

namespace PalmierPro.Windows.Services;

public sealed record ComfySubmitResult(bool Success, string? PromptId, string Status, string? Error);
public sealed record ComfyQueueResult(bool Success, string Status, JsonElement Data, string? Error);
public sealed record ComfyHistoryResult(bool Success, string PromptId, JsonElement Data, string? Error);
public sealed record ComfyResultAsset(bool Success, string FileName, string ContentType, byte[]? Content, string? Error);

/// <summary>Explicit-workflow ComfyUI HTTP client restricted to its fixed loopback API.</summary>
public sealed class ComfyJobService(HttpClient httpClient)
{
    private static readonly Uri BaseUri = new("http://127.0.0.1:8188/");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    private const int MaxWorkflowBytes = 1024 * 1024;
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxResultBytes = 16 * 1024 * 1024;
    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    { "authorization", "api_key", "apikey", "token", "access_token", "refresh_token", "password", "secret", "credential", "credentials" };

    public async Task<ComfySubmitResult> SubmitAsync(string workflowJson, CancellationToken cancellationToken = default)
    {
        if (!TryWorkflow(workflowJson, out var prompt, out var error)) return new(false, null, "rejected", error);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "prompt"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new { prompt }), Encoding.UTF8, "application/json")
            };
            using var timed = await SendAsync(request, MaxResponseBytes, cancellationToken);
            var response = timed.Response;
            if (!response.IsSuccessStatusCode) return new(false, null, "rejected", $"ComfyUI returned HTTP {(int)response.StatusCode}.");
            using var document = await ReadJsonAsync(response, timed.Token);
            if (document.RootElement.TryGetProperty("error", out _))
                return new(false, null, "rejected", SafeText());
            if (!document.RootElement.TryGetProperty("prompt_id", out var id) || id.ValueKind != JsonValueKind.String || !ValidPromptId(id.GetString()))
                return new(false, null, "unverified", "ComfyUI did not return a valid prompt_id.");
            return new(true, id.GetString(), "queued", null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, null, "unknown", "ComfyUI submit timed out; check queue before retrying."); }
        catch (HttpRequestException) { return new(false, null, "unavailable", "ComfyUI loopback API is not reachable."); }
        catch (InvalidDataException) { return new(false, null, "unverified", "ComfyUI response exceeded the allowed size."); }
        catch (JsonException) { return new(false, null, "unverified", "ComfyUI returned invalid JSON."); }
    }

    public async Task<ComfyQueueResult> GetQueueAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, "queue"));
            using var timed = await SendAsync(request, MaxResponseBytes, cancellationToken);
            var response = timed.Response;
            if (!response.IsSuccessStatusCode) return new(false, "unavailable", default, $"ComfyUI returned HTTP {(int)response.StatusCode}.");
            using var document = await ReadJsonAsync(response, timed.Token);
            return new(true, "available", document.RootElement.Clone(), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, "timeout", default, "ComfyUI queue request timed out."); }
        catch (HttpRequestException) { return new(false, "unavailable", default, "ComfyUI loopback API is not reachable."); }
        catch (InvalidDataException) { return new(false, "unverified", default, "ComfyUI response exceeded the allowed size."); }
        catch (JsonException) { return new(false, "unverified", default, "ComfyUI returned invalid JSON."); }
    }

    public async Task<ComfyHistoryResult> GetHistoryAsync(string promptId, CancellationToken cancellationToken = default)
    {
        if (!ValidPromptId(promptId)) return new(false, promptId ?? "", default, "promptId must contain only letters, digits, hyphens, or underscores.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, $"history/{promptId}"));
            using var timed = await SendAsync(request, MaxResponseBytes, cancellationToken);
            var response = timed.Response;
            if (response.StatusCode == HttpStatusCode.NotFound) return new(false, promptId, default, "ComfyUI has no history for this promptId.");
            if (!response.IsSuccessStatusCode) return new(false, promptId, default, $"ComfyUI returned HTTP {(int)response.StatusCode}.");
            using var document = await ReadJsonAsync(response, timed.Token);
            return new(true, promptId, document.RootElement.Clone(), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, promptId, default, "ComfyUI history request timed out."); }
        catch (HttpRequestException) { return new(false, promptId, default, "ComfyUI loopback API is not reachable."); }
        catch (InvalidDataException) { return new(false, promptId, default, "ComfyUI response exceeded the allowed size."); }
        catch (JsonException) { return new(false, promptId, default, "ComfyUI returned invalid JSON."); }
    }

    public async Task<ComfyResultAsset> GetResultAsync(string fileName, string subfolder, string type, CancellationToken cancellationToken = default)
    {
        if (!ValidFilePart(fileName, allowSeparators: false)) return new(false, "", "", null, "fileName is invalid.");
        if (!ValidFilePart(subfolder, allowSeparators: true)) return new(false, fileName, "", null, "subfolder is invalid.");
        if (type is not ("output" or "temp" or "input")) return new(false, fileName, "", null, "type must be output, temp, or input.");
        var query = $"filename={Uri.EscapeDataString(fileName)}&subfolder={Uri.EscapeDataString(subfolder)}&type={type}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, $"view?{query}"));
            using var timed = await SendAsync(request, MaxResultBytes, cancellationToken);
            var response = timed.Response;
            if (!response.IsSuccessStatusCode) return new(false, fileName, "", null, $"ComfyUI returned HTTP {(int)response.StatusCode} for the result.");
            var content = await ReadBoundedAsync(response.Content, MaxResultBytes, timed.Token);
            return new(true, fileName, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream", content, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, fileName, "", null, "ComfyUI result request timed out."); }
        catch (InvalidDataException error) { return new(false, fileName, "", null, error.Message); }
        catch (HttpRequestException) { return new(false, fileName, "", null, "ComfyUI loopback API is not reachable."); }
    }

    private async Task<TimedResponse> SendAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        if (uri is null || uri.Scheme != Uri.UriSchemeHttp || !IPAddress.TryParse(uri.Host, out var address) || !IPAddress.IsLoopback(address) || uri.Port != BaseUri.Port)
            throw new InvalidOperationException("ComfyUI requests are restricted to 127.0.0.1:8188 HTTP endpoints.");
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try { response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
        catch { timeout.Dispose(); throw; }
        if (response.RequestMessage?.RequestUri is not { } finalUri || finalUri.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(finalUri.Host, out var finalAddress) || !IPAddress.IsLoopback(finalAddress) || finalUri.Port != BaseUri.Port)
        {
            response.Dispose();
            timeout.Dispose();
            throw new HttpRequestException("ComfyUI redirected outside the allowed loopback endpoint.");
        }
        if (response.Content.Headers.ContentLength is > 0 and var length && length > maxBytes)
        {
            response.Dispose();
            timeout.Dispose();
            throw new InvalidDataException("ComfyUI response exceeded the allowed size.");
        }
        return new TimedResponse(response, timeout);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > maxBytes) throw new InvalidDataException("ComfyUI response exceeded the allowed size.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static bool TryWorkflow(string? workflowJson, out JsonElement prompt, out string? error)
    {
        prompt = default;
        error = null;
        if (string.IsNullOrWhiteSpace(workflowJson) || Encoding.UTF8.GetByteCount(workflowJson) > MaxWorkflowBytes)
        { error = "workflowJson must be a non-empty API-format workflow of at most 1 MiB."; return false; }
        try
        {
            using var document = JsonDocument.Parse(workflowJson, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Count() is < 1 or > 1000)
            { error = "workflowJson must be a JSON object with 1 to 1000 API-format nodes."; return false; }
            foreach (var node in document.RootElement.EnumerateObject())
            {
                if (node.Value.ValueKind != JsonValueKind.Object || !node.Value.TryGetProperty("class_type", out var classType) || classType.ValueKind != JsonValueKind.String ||
                    !node.Value.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Object)
                { error = "Each workflow node must contain class_type and inputs objects."; return false; }
                if (ContainsForbidden(node.Value)) { error = "Workflow contains a credential or URL field; only a local credential-free workflow is accepted."; return false; }
            }
            prompt = document.RootElement.Clone();
            return true;
        }
        catch (JsonException) { error = "workflowJson is invalid JSON or exceeds the maximum nesting depth."; return false; }
    }

    private static bool ContainsForbidden(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
                if (SensitiveKeys.Contains(property.Name) || ContainsForbidden(property.Value)) return true;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in value.EnumerateArray()) if (ContainsForbidden(child)) return true;
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool ValidPromptId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool ValidFilePart(string? value, bool allowSeparators)
    {
        if (allowSeparators && value == "") return true;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Contains('\\') || value.StartsWith('/') || value.Contains(':')) return false;
        if (!allowSeparators && value.Contains('/')) return false;
        return value.Split('/').All(part => part.Length > 0 && part is not ("." or "..") && part.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' '));
    }

    private sealed class TimedResponse(HttpResponseMessage response, CancellationTokenSource timeout) : IDisposable
    {
        public HttpResponseMessage Response { get; } = response;
        public CancellationToken Token => timeout.Token;
        public void Dispose() { Response.Dispose(); timeout.Dispose(); }
    }

    private static string SafeText() => "ComfyUI rejected the workflow; provider details were withheld.";
}
