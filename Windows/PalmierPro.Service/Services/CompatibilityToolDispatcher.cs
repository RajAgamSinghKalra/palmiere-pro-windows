using System.Text.Json;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Persistence;

namespace PalmierPro.Windows.Services;

public sealed record CompatibilityToolResult(
    bool Success,
    string Tool,
    long Revision,
    string Summary,
    string? ErrorCode,
    JsonElement Data);

public sealed class CompatibilityToolDispatcher
{
    private readonly ContextBroker _context;
    private readonly PremiereBridgeHub _bridge;
    private readonly LocalPaths _paths;
    private readonly ContextDatabase _database;
    private readonly MediaAnalysisService _analysis;
    private readonly LocalProviderService _providers;
    private readonly FrameInspectionService _frames;
    private readonly ComfyJobService _comfy;
    private readonly AssetStager _assetStager;

    public CompatibilityToolDispatcher(ContextBroker context, PremiereBridgeHub bridge, LocalPaths paths, ContextDatabase database, MediaAnalysisService analysis, LocalProviderService providers, FrameInspectionService frames, ComfyJobService comfy, AssetStager assetStager)
    {
        _context = context;
        _bridge = bridge;
        _paths = paths;
        _database = database;
        _analysis = analysis;
        _providers = providers;
        _frames = frames;
        _comfy = comfy;
        _assetStager = assetStager;
    }

    public async Task<CompatibilityToolResult> CallAsync(
        string tool,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        var snapshot = _context.Snapshot;
        if (arguments is { ValueKind: not JsonValueKind.Object })
            return new(false, tool, snapshot.Revision, "Tool arguments must be a JSON object.", "invalid_arguments", JsonDefaults.EmptyObject);
        var toolArguments = arguments ?? JsonDefaults.EmptyObject;

        if (tool == "list_models")
        {
            var inventory = await _providers.GetInventoryAsync(cancellationToken);
            return new(true, tool, snapshot.Revision, "Queried configured local Ollama and ComfyUI endpoints. Generation support is listed separately from inventory.", null,
                JsonSerializer.SerializeToElement(inventory, JsonDefaults.Options));
        }
        if (tool is "generate_image" or "generate_video" or "generate_audio" or "upscale_media")
            return await RunGenerationAsync(tool, toolArguments, snapshot.Revision, cancellationToken);

        if (tool is "analyze_silence" or "detect_beats")
            return await AnalyzeAudioAsync(tool, toolArguments, snapshot.Revision, cancellationToken);
        if (tool == "inspect_media" && (toolArguments.TryGetProperty("mediaPath", out _) || toolArguments.TryGetProperty("mediaRef", out _)))
            return await InspectMediaAsync(toolArguments, snapshot.Revision, cancellationToken);

        if (tool == "manage_exports")
        {
            var action = ReadString(toolArguments, "action");
            if (action == "list")
            {
                var jobs = await _database.ListExportsAsync(cancellationToken);
                return new(true, tool, snapshot.Revision, "Durable Windows export receipts. AME progress is unavailable.", null,
                    JsonSerializer.SerializeToElement(new { exports = jobs }, JsonDefaults.Options));
            }
            return new(false, tool, snapshot.Revision, "Premiere export cancellation is unavailable. Use action=list to inspect receipts.",
                action == "cancel" ? "capability_unavailable" : "invalid_arguments", JsonDefaults.EmptyObject);
        }
        if (!snapshot.Connected)
            return new(false, tool, snapshot.Revision, "Premiere is not connected.", "premiere_not_connected", JsonDefaults.EmptyObject);
        if (tool == "get_timeline")
        {
            if (snapshot.Timeline?.SequenceId is null)
                return new(false, tool, snapshot.Revision, "Open a Premiere sequence first.", "no_active_sequence", JsonDefaults.EmptyObject);
            return new(true, tool, snapshot.Revision, "Current Premiere context.", null,
                JsonSerializer.SerializeToElement(snapshot, JsonDefaults.Options));
        }

        if (tool == "manage_project" && ReadString(toolArguments, "action") == "create")
        {
            var path = ReadString(toolArguments, "path");
            if (path is null || !Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".prproj", StringComparison.OrdinalIgnoreCase))
                return new(false, tool, snapshot.Revision, "Project destination must be an absolute .prproj file path.", "invalid_arguments", JsonDefaults.EmptyObject);
            if (File.Exists(path) || Directory.Exists(path))
                return new(false, tool, snapshot.Revision, "A file or directory already exists at the project destination.", "destination_exists", JsonDefaults.EmptyObject);
            if (!Directory.Exists(Path.GetDirectoryName(path)))
                return new(false, tool, snapshot.Revision, "The project destination folder must already exist.", "invalid_arguments", JsonDefaults.EmptyObject);
        }

        if (tool == "export_project") return await ExportAsync(toolArguments, snapshot.Revision, cancellationToken);
        if (tool == "inspect_timeline") return await InspectTimelineAsync(toolArguments, snapshot.Revision, cancellationToken);
        if (tool == "capture_frame" && (toolArguments.TryGetProperty("mediaPath", out _) || toolArguments.TryGetProperty("mediaRef", out _) || toolArguments.TryGetProperty("sourceSeconds", out _)))
            return await CaptureSourceFrameAsync(toolArguments, snapshot.Revision, cancellationToken);
        if (tool == "add_texts" && toolArguments.TryGetProperty("templatePath", out _))
        {
            var templatePath = ReadString(toolArguments, "templatePath");
            if (templatePath is null || !Path.IsPathFullyQualified(templatePath) || !File.Exists(templatePath) || !string.Equals(Path.GetExtension(templatePath), ".mogrt", StringComparison.OrdinalIgnoreCase))
                return new(false, tool, snapshot.Revision, "templatePath must be an existing absolute local .mogrt file path.", "invalid_template", JsonDefaults.EmptyObject);
        }
        if (tool == "import_media" && toolArguments.TryGetProperty("source", out var mediaSource) && mediaSource.ValueKind == JsonValueKind.Object &&
            mediaSource.TryGetProperty("matte", out var matteElement))
        {
            if (toolArguments.EnumerateObject().Any(field => field.Name is not ("source" or "name")) ||
                mediaSource.EnumerateObject().Any(field => field.Name != "matte") || matteElement.ValueKind != JsonValueKind.Object ||
                matteElement.EnumerateObject().Any(field => field.Name is not ("hex" or "aspectRatio")) ||
                !matteElement.TryGetProperty("hex", out var hexElement) || hexElement.ValueKind != JsonValueKind.String ||
                (matteElement.TryGetProperty("aspectRatio", out var ratioElement) && ratioElement.ValueKind != JsonValueKind.String))
                return new(false, tool, snapshot.Revision, "source.matte requires hex and optional aspectRatio; only source.matte and optional name are accepted.", "invalid_arguments", JsonDefaults.EmptyObject);
            var hex = hexElement.GetString()!.Trim();
            if (hex.StartsWith('#')) hex = hex[1..];
            if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var rgb))
                return new(false, tool, snapshot.Revision, "source.matte.hex must be a six digit RGB hex color.", "invalid_arguments", JsonDefaults.EmptyObject);
            var ratio = matteElement.TryGetProperty("aspectRatio", out var aspectElement) ? aspectElement.GetString()!.Trim() : "project";
            var dimensions = ratio.ToLowerInvariant() switch
            {
                "16:9" => (1920, 1080), "9:16" => (1080, 1920), "1:1" => (1080, 1080),
                "4:3" => (1440, 1080), "9:14" => (1080, 1680), "2.4:1" => (2016, 840),
                "project" when TrySequenceDimensions(snapshot.Timeline?.TimelineDigest, out var w, out var h) => (w, h),
                "project" => (0, 0), _ => (-1, -1)
            };
            if (dimensions.Item1 <= 0 || dimensions.Item2 <= 0)
                return new(false, tool, snapshot.Revision, dimensions.Item1 == 0 ? "Project matte requires available sequence dimensions." : "Unknown aspectRatio; use project, 16:9, 9:16, 1:1, 4:3, 9:14, or 2.4:1.", "invalid_arguments", JsonDefaults.EmptyObject);
            if (dimensions.Item1 > 4096 || dimensions.Item2 > 4096 || (long)dimensions.Item1 * dimensions.Item2 > 8_388_608)
                return new(false, tool, snapshot.Revision, "Sequence dimensions exceed the matte generation limit.", "invalid_arguments", JsonDefaults.EmptyObject);
            var name = ReadString(toolArguments, "name") ?? "Matte";
            if (string.IsNullOrWhiteSpace(name) || name.Length > 150 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || (toolArguments.TryGetProperty("name", out _) && ReadString(toolArguments, "name") is null))
                return new(false, tool, snapshot.Revision, "name must be a valid Windows filename stem of at most 150 characters.", "invalid_arguments", JsonDefaults.EmptyObject);
            var mattePath = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-{name}.png");
            try
            {
                Directory.CreateDirectory(_paths.Staging);
                await SolidPng.WriteAsync(mattePath, dimensions.Item1, dimensions.Item2, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { return new(false, tool, snapshot.Revision, "Could not create the matte PNG.", "asset_staging_failed", JsonDefaults.EmptyObject); }
            toolArguments = JsonSerializer.SerializeToElement(new { paths = new[] { mattePath } }, JsonDefaults.Options);
        }
        if (tool == "import_media" && toolArguments.TryGetProperty("source", out var stagedSource) && stagedSource.ValueKind == JsonValueKind.Object &&
            (stagedSource.TryGetProperty("url", out _) || stagedSource.TryGetProperty("bytes", out _)))
        {
            var mimeType = ReadString(stagedSource, "mimeType");
            var extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["video/mp4"] = ".mp4", ["video/quicktime"] = ".mov", ["video/x-matroska"] = ".mkv", ["video/webm"] = ".webm",
                ["audio/mpeg"] = ".mp3", ["audio/wav"] = ".wav", ["audio/x-wav"] = ".wav", ["audio/aac"] = ".aac", ["audio/mp4"] = ".m4a", ["audio/aiff"] = ".aiff", ["audio/flac"] = ".flac",
                ["image/png"] = ".png", ["image/jpeg"] = ".jpg", ["image/tiff"] = ".tiff", ["image/webp"] = ".webp", ["image/gif"] = ".gif"
            };
            var hasUrl = stagedSource.TryGetProperty("url", out var urlElement);
            var hasBytes = stagedSource.TryGetProperty("bytes", out var bytesElement);
            if (hasUrl == hasBytes || stagedSource.EnumerateObject().Any(field => field.Name is not ("url" or "bytes" or "mimeType")) || toolArguments.EnumerateObject().Any(field => field.Name is not ("source" or "name")))
                return new(false, tool, snapshot.Revision, "Specify a single URL or inline bytes source, an optional name, and media MIME type. Staged imports currently target the project root.", "invalid_arguments", JsonDefaults.EmptyObject);
            Uri? uri = null;
            if (hasUrl && (urlElement.ValueKind != JsonValueKind.String || !Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)))
                return new(false, tool, snapshot.Revision, "source.url must be an absolute HTTPS URL without embedded credentials.", "invalid_arguments", JsonDefaults.EmptyObject);
            string? extension = null;
            if (mimeType is not null) extensions.TryGetValue(mimeType, out extension);
            else if (uri is not null)
            {
                var candidate = Path.GetExtension(uri.LocalPath);
                if (extensions.Values.Contains(candidate, StringComparer.OrdinalIgnoreCase) || candidate.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || candidate.Equals(".tif", StringComparison.OrdinalIgnoreCase)) extension = candidate;
            }
            if (extension is null || (stagedSource.TryGetProperty("mimeType", out _) && mimeType is null))
                return new(false, tool, snapshot.Revision, "Specify a supported source.mimeType or an HTTPS URL with a recognized media extension.", "invalid_arguments", JsonDefaults.EmptyObject);
            var name = ReadString(toolArguments, "name") ?? (uri is not null ? Path.GetFileNameWithoutExtension(uri.LocalPath) : "Imported media");
            if (string.IsNullOrWhiteSpace(name) || name.Length > 150 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || (toolArguments.TryGetProperty("name", out _) && ReadString(toolArguments, "name") is null))
                return new(false, tool, snapshot.Revision, "name must be a valid Windows filename stem of at most 150 characters.", "invalid_arguments", JsonDefaults.EmptyObject);
            var filename = name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension;
            StagedAsset staged;
            try
            {
                if (uri is not null) staged = await _assetStager.StageUrlAsync(uri, filename, cancellationToken);
                else
                {
                    if (bytesElement.ValueKind != JsonValueKind.String) return new(false, tool, snapshot.Revision, "source.bytes must be a strict base64 string.", "invalid_arguments", JsonDefaults.EmptyObject);
                    staged = await _assetStager.StageBase64Async(bytesElement.GetString()!, filename, cancellationToken);
                }
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or ArgumentException)
            { return new(false, tool, snapshot.Revision, error is HttpRequestException ? "HTTPS asset download failed." : error.Message, "asset_staging_failed", JsonDefaults.EmptyObject); }
            toolArguments = JsonSerializer.SerializeToElement(new { paths = new[] { staged.LocalPath } }, JsonDefaults.Options);
        }
        string? capturePath = null;
        if (tool == "capture_frame")
        {
            var fields = toolArguments.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            if (fields.ContainsKey("capturePath"))
                return new(false, tool, snapshot.Revision, "The capture path is allocated by the Windows service.", "invalid_arguments", JsonDefaults.EmptyObject);
            var name = "Frame";
            if (fields.TryGetValue("name", out var suppliedName))
            {
                if (suppliedName.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(suppliedName.GetString()) || suppliedName.GetString()!.Length > 200)
                    return new(false, tool, snapshot.Revision, "Frame name must be a non-empty string of at most 200 characters.", "invalid_arguments", JsonDefaults.EmptyObject);
                name = string.Concat(suppliedName.GetString()!.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
                name = name.Trim().TrimEnd('.');
                if (name.Length == 0) name = "Frame";
                if (name.Length > 80) name = name[..80];
            }
            capturePath = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-{name}.png");
            fields.Add("capturePath", JsonSerializer.SerializeToElement(capturePath));
            toolArguments = JsonSerializer.SerializeToElement(fields, JsonDefaults.Options);
        }

        var result = await _bridge.SendCommandAsync(
            "compatibility.call",
            snapshot.Revision,
            new { tool, arguments = toolArguments },
            TimeSpan.FromMinutes(2),
            cancellationToken);

        if (result.Success && capturePath is not null && !File.Exists(capturePath))
            return new(false, tool, _context.Snapshot.Revision, "Premiere did not produce the expected PNG file.", "capture_missing", result.Payload);

        return new(
            result.Success,
            tool,
            _context.Snapshot.Revision,
            result.Summary ?? (result.Success ? "Completed." : "Premiere could not complete the tool call."),
            result.ErrorCode,
            result.Payload);
    }

    private async Task<CompatibilityToolResult> ExportAsync(JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        const string tool = "export_project";
        var output = ReadString(arguments, "outputPath");
        if (output is null || !Path.IsPathFullyQualified(output))
            return new(false, tool, revision, "outputPath must be an absolute Windows file path.", "invalid_arguments", JsonDefaults.EmptyObject);
        string fullPath;
        try { fullPath = Path.GetFullPath(output); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(false, tool, revision, "outputPath is invalid.", "invalid_arguments", JsonDefaults.EmptyObject); }
        if (Directory.Exists(fullPath) || !Directory.Exists(Path.GetDirectoryName(fullPath)))
            return new(false, tool, revision, "The output folder must already exist, and outputPath must name a file.", "invalid_output_path", JsonDefaults.EmptyObject);
        if (arguments.TryGetProperty("overwrite", out var overwrite) && overwrite.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return new(false, tool, revision, "overwrite must be a boolean.", "invalid_arguments", JsonDefaults.EmptyObject);
        if (File.Exists(fullPath) && overwrite.ValueKind != JsonValueKind.True)
            return new(false, tool, revision, "The output file already exists. Choose another path or specify overwrite:true.", "output_exists", JsonDefaults.EmptyObject);
        var mode = ReadString(arguments, "mode") ?? "video";
        if (mode == "video")
        {
            var preset = ReadString(arguments, "presetPath");
            if (preset is null || !Path.IsPathFullyQualified(preset) || !File.Exists(preset) || !string.Equals(Path.GetExtension(preset), ".epr", StringComparison.OrdinalIgnoreCase))
                return new(false, tool, revision, "Video export requires an existing absolute Adobe .epr preset path.", "invalid_preset", JsonDefaults.EmptyObject);
        }
        if (mode is not ("video" or "fcpxml"))
            return new(false, tool, revision, "Premiere export supports video preset and FCPXML modes.", "capability_unavailable", JsonDefaults.EmptyObject);
        if (mode == "fcpxml" && !string.Equals(Path.GetExtension(fullPath), ".fcpxml", StringComparison.OrdinalIgnoreCase))
            return new(false, tool, revision, "FCPXML outputPath must end in .fcpxml.", "invalid_arguments", JsonDefaults.EmptyObject);

        var id = Guid.NewGuid().ToString("N");
        var requested = new { mode, outputPath = fullPath, presetPath = ReadString(arguments, "presetPath"), projectId = _context.Snapshot.Timeline?.ProjectId };
        if (!await _database.TryReserveExportAsync(id, fullPath, requested, cancellationToken))
            return new(false, tool, revision, "An export already has an unconfirmed or queued receipt for this output path.", "export_path_reserved", JsonDefaults.EmptyObject);

        var fields = arguments.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
        fields["outputPath"] = JsonSerializer.SerializeToElement(fullPath);
        try
        {
            var result = await _bridge.SendCommandAsync("compatibility.call", revision,
                new { tool, arguments = fields }, TimeSpan.FromMinutes(2), cancellationToken);
            var status = result.Success ? mode == "fcpxml" ? "completed" : "queued"
                : result.ErrorCode is "premiere_timeout" or "premiere_disconnected" or "premiere_connection_replaced" ? "unknown" : "failed";
            var success = result.Success;
            var errorCode = result.ErrorCode;
            var summary = result.Summary ?? "Premiere did not complete the export submission.";
            if (success && mode == "fcpxml" && !File.Exists(fullPath))
            {
                success = false;
                status = "failed";
                errorCode = "export_missing";
                summary = "Premiere reported conversion success but the output file is missing.";
            }
            var data = JsonSerializer.SerializeToElement(new { jobId = id, status, outputPath = fullPath, mode, requested, hostReceipt = result.Payload, outputExists = File.Exists(fullPath) }, JsonDefaults.Options);
            await _database.CompleteExportAsync(id, status, data, CancellationToken.None);
            return new(success, tool, _context.Snapshot.Revision, summary, errorCode, data);
        }
        catch
        {
            await _database.CompleteExportAsync(id, "unknown", requested, CancellationToken.None);
            throw;
        }
    }

    private async Task<CompatibilityToolResult> AnalyzeAudioAsync(string tool, JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        try
        {
            var path = await ResolveMediaPathAsync(arguments, revision, cancellationToken);
            var start = ReadNumber(arguments, "startSeconds", 0)!.Value;
            var end = ReadNumber(arguments, "endSeconds", null);
            if (tool == "analyze_silence")
            {
                var threshold = ReadNumber(arguments, "thresholdDb", -40)!.Value;
                var minimumPause = ReadNumber(arguments, "minimumSilenceSeconds", 0.5)!.Value;
                var analysis = await _analysis.AnalyzeSilenceAsync(path, threshold, minimumPause, start, end, cancellationToken);
                return new(true, tool, revision, "Detected source-media silence ranges without editing the timeline.", null,
                    JsonSerializer.SerializeToElement(analysis, JsonDefaults.Options));
            }
            var onsets = await _analysis.DetectOnsetsAsync(path, start, end, cancellationToken);
            return new(true, tool, revision, "Detected transient onset estimates in source seconds; musical beats, downbeats, and BPM are unavailable.", null,
                JsonSerializer.SerializeToElement(new { method = "amplitude_onsets", analysis = onsets }, JsonDefaults.Options));
        }
        catch (MediaAnalysisException error)
        {
            return new(false, tool, revision, error.Message, error.ErrorCode, JsonDefaults.EmptyObject);
        }
    }

    private async Task<CompatibilityToolResult> RunGenerationAsync(string tool, JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        var action = ReadString(arguments, "action") ?? "submit";
        if (action == "submit")
        {
            if (arguments.EnumerateObject().Any(field => field.Name is not ("action" or "workflow")) ||
                !arguments.TryGetProperty("workflow", out var workflow) || workflow.ValueKind != JsonValueKind.Object)
                return new(false, tool, revision, "Local generation requires an explicit ComfyUI API-format workflow object. Upstream hosted model/prompt settings are unavailable.", "invalid_arguments", JsonDefaults.EmptyObject);
            var submitted = await _comfy.SubmitAsync(workflow.GetRawText(), cancellationToken);
            if (submitted.Success)
                await _database.AppendAuditAsync("generation", $"Submitted {tool} to local ComfyUI", new { submitted.PromptId, submitted.Status }, CancellationToken.None);
            return new(submitted.Success, tool, revision, submitted.Error ?? "ComfyUI accepted the local workflow.", submitted.Success ? null : $"generation_{submitted.Status}",
                JsonSerializer.SerializeToElement(new { submitted.PromptId, submitted.Status, provider = "comfyui" }, JsonDefaults.Options));
        }
        if (action is not ("status" or "fetch") || arguments.EnumerateObject().Any(field => field.Name is not ("action" or "promptId" or "outputIndex")))
            return new(false, tool, revision, "Action must be submit, status, or fetch. Status and fetch require promptId.", "invalid_arguments", JsonDefaults.EmptyObject);
        var promptId = ReadString(arguments, "promptId");
        if (string.IsNullOrWhiteSpace(promptId)) return new(false, tool, revision, "promptId is required.", "invalid_arguments", JsonDefaults.EmptyObject);

        var history = await _comfy.GetHistoryAsync(promptId, cancellationToken);
        if (!history.Success || history.Data.ValueKind != JsonValueKind.Object || !history.Data.TryGetProperty(promptId, out var job))
        {
            var queue = await _comfy.GetQueueAsync(cancellationToken);
            if (!queue.Success)
                return new(false, tool, revision, history.Error ?? queue.Error ?? "ComfyUI job state is unavailable.", "generation_unavailable", JsonDefaults.EmptyObject);
            var state = QueueContains(queue.Data, "queue_running", promptId) ? "running" : QueueContains(queue.Data, "queue_pending", promptId) ? "queued" : "unknown";
            return new(action == "status", tool, revision, $"ComfyUI job status: {state}.", action == "status" ? null : "generation_not_ready",
                JsonSerializer.SerializeToElement(new { promptId, status = state, provider = "comfyui" }, JsonDefaults.Options));
        }

        var outputs = GetComfyOutputs(job);
        var status = "unknown";
        if (job.TryGetProperty("status", out var hostStatus) && hostStatus.ValueKind == JsonValueKind.Object)
        {
            var value = ReadString(hostStatus, "status_str");
            status = value is "success" && hostStatus.TryGetProperty("completed", out var completed) && completed.ValueKind == JsonValueKind.True ? "completed" : value is "error" ? "failed" : "unknown";
        }
        if (action == "status")
            return new(true, tool, revision, $"ComfyUI job status: {status}.", null, JsonSerializer.SerializeToElement(new { promptId, status, outputs, provider = "comfyui" }, JsonDefaults.Options));
        if (status != "completed") return new(false, tool, revision, "The local workflow has not reported successful completion.", "generation_not_ready", JsonDefaults.EmptyObject);
        var index = 0;
        if (arguments.TryGetProperty("outputIndex", out var indexValue) && (indexValue.ValueKind != JsonValueKind.Number || !indexValue.TryGetInt32(out index)))
            return new(false, tool, revision, "outputIndex must be an integer.", "invalid_arguments", JsonDefaults.EmptyObject);
        if (index < 0 || index >= outputs.Count) return new(false, tool, revision, "outputIndex does not identify a completed media output.", "invalid_arguments", JsonDefaults.EmptyObject);
        var selected = outputs[index];
        var extension = Path.GetExtension(selected.FileName).ToLowerInvariant();
        var image = extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif";
        var video = extension is ".mp4" or ".mov" or ".webm" or ".mkv";
        var audio = extension is ".wav" or ".mp3" or ".flac" or ".m4a" or ".ogg" or ".aac";
        if (!(tool == "generate_image" && image || tool == "generate_video" && video || tool == "generate_audio" && audio || tool == "upscale_media" && (image || video)))
            return new(false, tool, revision, "The selected workflow output does not match this media tool's supported format.", "generation_media_mismatch", JsonDefaults.EmptyObject);
        var asset = await _comfy.GetResultAsync(selected.FileName, selected.Subfolder, selected.Type, cancellationToken);
        if (!asset.Success || asset.Content is null || asset.Content.Length == 0)
            return new(false, tool, revision, asset.Error ?? "ComfyUI returned no media bytes.", "generation_result_unavailable", JsonDefaults.EmptyObject);
        var path = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-generated{extension}");
        var created = false;
        var written = false;
        try
        {
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = true;
                await stream.WriteAsync(asset.Content, cancellationToken);
            }
            written = true;
        }
        finally { if (created && !written && File.Exists(path)) File.Delete(path); }
        return new(true, tool, revision, "Staged the completed local workflow output. Use import_media to add it to Premiere.", null,
            JsonSerializer.SerializeToElement(new { promptId, status = "ready", localPath = path, asset.ContentType, bytes = asset.Content.Length, provider = "comfyui" }, JsonDefaults.Options));
    }

    private static bool QueueContains(JsonElement queue, string field, string promptId) => queue.ValueKind == JsonValueKind.Object &&
        queue.TryGetProperty(field, out var items) && items.ValueKind == JsonValueKind.Array && items.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 1 && item[1].ValueKind == JsonValueKind.String && item[1].GetString() == promptId);

    private static List<ComfyOutput> GetComfyOutputs(JsonElement job)
    {
        var outputs = new List<ComfyOutput>();
        if (job.ValueKind != JsonValueKind.Object || !job.TryGetProperty("outputs", out var nodes) || nodes.ValueKind != JsonValueKind.Object) return outputs;
        foreach (var node in nodes.EnumerateObject())
        {
            if (node.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var group in node.Value.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var file in group.Value.EnumerateArray())
                {
                    if (file.ValueKind != JsonValueKind.Object) continue;
                    var name = ReadString(file, "filename");
                    var type = ReadString(file, "type");
                    var folder = ReadString(file, "subfolder");
                    if (!string.IsNullOrWhiteSpace(name) && type is "output" or "temp" && folder is not null)
                        outputs.Add(new(name, folder, type));
                }
            }
        }
        return outputs;
    }

    private sealed record ComfyOutput(string FileName, string Subfolder, string Type);

    private async Task<CompatibilityToolResult> InspectTimelineAsync(JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        const string tool = "inspect_timeline";
        var start = 0;
        var maximum = 6;
        if (arguments.EnumerateObject().Any(field => field.Name is not ("startFrame" or "endFrame" or "maxFrames")) ||
            arguments.TryGetProperty("startFrame", out var startValue) && (startValue.ValueKind != JsonValueKind.Number || !startValue.TryGetInt32(out start) || start < 0) ||
            arguments.TryGetProperty("maxFrames", out var maximumValue) && (maximumValue.ValueKind != JsonValueKind.Number || !maximumValue.TryGetInt32(out maximum) || maximum is < 1 or > 12))
            return new(false, tool, revision, "Provide non-negative startFrame, optional endFrame, and maxFrames between 1 and 12.", "invalid_arguments", JsonDefaults.EmptyObject);
        var requestedFrames = new List<int> { start };
        if (arguments.TryGetProperty("endFrame", out var endValue))
        {
            if (endValue.ValueKind != JsonValueKind.Number || !endValue.TryGetInt32(out var end) || end <= start)
                return new(false, tool, revision, "endFrame must be greater than startFrame.", "invalid_arguments", JsonDefaults.EmptyObject);
            var count = Math.Min(end - start, maximum);
            for (var index = 1; index < count; index++)
                requestedFrames.Add(start + (int)(((long)end - start - 1) * index / (count - 1)));
        }
        var frames = requestedFrames.Select(frame => new { frame, path = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-frame-{frame}.png") }).ToArray();
        var result = await _bridge.SendCommandAsync("compatibility.call", revision,
            new { tool, arguments = new { frames } }, TimeSpan.FromMinutes(2), cancellationToken);
        if (result.Success && frames.Any(frame => !File.Exists(frame.path)))
            return new(false, tool, _context.Snapshot.Revision, "Premiere did not produce all requested timeline frames.", "frame_missing", result.Payload);
        return new(result.Success, tool, _context.Snapshot.Revision, result.Summary ?? "Premiere could not render the requested timeline frames.", result.ErrorCode, result.Payload);
    }

    private async Task<CompatibilityToolResult> InspectMediaAsync(JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        const string tool = "inspect_media";
        if (arguments.EnumerateObject().Any(field => field.Name is not ("mediaPath" or "mediaRef" or "startSeconds" or "endSeconds" or "maxFrames")))
            return new(false, tool, revision, "This adapter supports source metadata and frame sampling; use get_transcript for native source transcripts.", "capability_unavailable", JsonDefaults.EmptyObject);
        var count = 1;
        if (arguments.TryGetProperty("maxFrames", out var countValue) &&
            (countValue.ValueKind != JsonValueKind.Number || !countValue.TryGetInt32(out count) || count is < 1 or > 12))
            return new(false, tool, revision, "maxFrames must be between 1 and 12.", "invalid_arguments", JsonDefaults.EmptyObject);
        try
        {
            var path = await ResolveMediaPathAsync(arguments, revision, cancellationToken);
            var start = ReadNumber(arguments, "startSeconds", 0)!.Value;
            var requestedEnd = ReadNumber(arguments, "endSeconds", null);
            if (requestedEnd is not null && requestedEnd <= start)
                return new(false, tool, revision, "endSeconds must be greater than startSeconds.", "invalid_arguments", JsonDefaults.EmptyObject);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var metadata = await _frames.ProbeMediaAsync(path, timeout.Token);
            if (!metadata.Streams.Any(stream => stream.CodecType == "video"))
            {
                JsonElement? transcript = null;
                var mediaRef = ReadString(arguments, "mediaRef");
                if (mediaRef is not null && _context.Snapshot.Connected)
                {
                    var native = await _bridge.SendCommandAsync("compatibility.call", _context.Snapshot.Revision,
                        new { tool = "get_transcript", arguments = new { mediaRef } }, TimeSpan.FromSeconds(30), timeout.Token);
                    if (native.Success) transcript = native.Payload;
                }
                return new(true, tool, revision, "Inspected source-audio metadata. Existing Premiere transcripts are included when available.", null,
                    JsonSerializer.SerializeToElement(new { metadata, mediaRef, transcript, frames = Array.Empty<object>() }, JsonDefaults.Options));
            }
            var first = await _frames.InspectFrameAsync(path, start, timeout.Token);
            var end = requestedEnd ?? first.DurationSeconds;
            if (end > first.DurationSeconds && first.DurationSeconds > 0)
                return new(false, tool, revision, "endSeconds exceeds the media duration.", "invalid_arguments", JsonDefaults.EmptyObject);
            var samples = new List<FrameInspectionResult> { first };
            if (first.DurationSeconds > 0 && end > start)
            {
                for (var index = 1; index < count; index++)
                    samples.Add(await _frames.InspectFrameAsync(path, start + (end - start) * index / count, timeout.Token));
            }
            var data = new
            {
                mediaPath = first.MediaPath, first.DurationSeconds, first.FormatName, first.Streams,
                mediaRef = ReadString(arguments, "mediaRef"), coordinateGrid = false,
                frames = samples.Select(sample => new { path = sample.FramePath, sample.TimestampSeconds, width = sample.PreviewWidth, height = sample.PreviewHeight, mimeType = "image/png" }).ToArray()
            };
            return new(true, tool, revision, "Inspected source media metadata and extracted requested PNG preview frames.", null, JsonSerializer.SerializeToElement(data, JsonDefaults.Options));
        }
        catch (MediaAnalysisException error)
        {
            return new(false, tool, revision, error.Message, error.ErrorCode, JsonDefaults.EmptyObject);
        }
        catch (FrameInspectionException error)
        {
            return new(false, tool, revision, error.Message, error.ErrorCode, JsonDefaults.EmptyObject);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, tool, revision, "Media inspection exceeded its two-minute budget.", "inspection_timeout", JsonDefaults.EmptyObject);
        }
    }

    private async Task<CompatibilityToolResult> CaptureSourceFrameAsync(JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        const string tool = "capture_frame";
        if (arguments.EnumerateObject().Any(field => field.Name is not ("mediaPath" or "mediaRef" or "sourceSeconds" or "name")))
            return new(false, tool, revision, "Source capture accepts mediaPath or mediaRef, sourceSeconds, and optional name.", "invalid_arguments", JsonDefaults.EmptyObject);
        if (arguments.TryGetProperty("mediaPath", out _) == arguments.TryGetProperty("mediaRef", out _))
            return new(false, tool, revision, "Specify exactly one absolute mediaPath or Premiere mediaRef.", "invalid_arguments", JsonDefaults.EmptyObject);
        try
        {
            var seconds = ReadNumber(arguments, "sourceSeconds", null);
            if (seconds is null || seconds < 0)
                return new(false, tool, revision, "sourceSeconds must be a finite non-negative number.", "invalid_arguments", JsonDefaults.EmptyObject);
            var name = ReadString(arguments, "name") ?? "source-frame";
            if (arguments.TryGetProperty("name", out _) && (ReadString(arguments, "name") is null || string.IsNullOrWhiteSpace(name) || name.Length > 200))
                return new(false, tool, revision, "Frame name must be a non-empty string of at most 200 characters.", "invalid_arguments", JsonDefaults.EmptyObject);
            var path = await ResolveMediaPathAsync(arguments, revision, cancellationToken);
            var frame = await _frames.InspectSourceFrameAsync(path, seconds.Value, cancellationToken, name);
            var imported = await _bridge.SendCommandAsync("compatibility.call", revision,
                new { tool = "import_media", arguments = new { paths = new[] { frame.FramePath } } }, TimeSpan.FromMinutes(2), cancellationToken);
            if (!imported.Success)
                return new(false, tool, _context.Snapshot.Revision, "Source frame was extracted, but Premiere could not import it.", "capture_import_failed",
                    JsonSerializer.SerializeToElement(new { path = frame.FramePath, sourceSeconds = frame.TimestampSeconds }, JsonDefaults.Options));
            string? mediaRef = ReadString(imported.Payload, "mediaRef");
            if (string.IsNullOrWhiteSpace(mediaRef) && imported.Payload.TryGetProperty("mediaRefs", out var refs) && refs.ValueKind == JsonValueKind.Array && refs.GetArrayLength() == 1 && refs[0].ValueKind == JsonValueKind.String)
                mediaRef = refs[0].GetString();
            if (string.IsNullOrWhiteSpace(mediaRef) && imported.Payload.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array && assets.GetArrayLength() == 1)
                mediaRef = ReadString(assets[0], "mediaRef");
            if (string.IsNullOrWhiteSpace(mediaRef))
                return new(false, tool, _context.Snapshot.Revision, "The source frame was imported, but its unique media reference could not be identified.", "capture_media_identity_unverified", imported.Payload);
            return new(true, tool, _context.Snapshot.Revision, "Captured and imported a source frame at native resolution.", null,
                JsonSerializer.SerializeToElement(new { mediaRef, path = frame.FramePath, mimeType = "image/png", width = frame.PreviewWidth, height = frame.PreviewHeight,
                    capturedFrom = new { mediaPath = frame.MediaPath, sourceSeconds = frame.TimestampSeconds }, import = imported.Payload }, JsonDefaults.Options));
        }
        catch (MediaAnalysisException error) { return new(false, tool, revision, error.Message, error.ErrorCode, JsonDefaults.EmptyObject); }
        catch (FrameInspectionException error) { return new(false, tool, revision, error.Message, error.ErrorCode, JsonDefaults.EmptyObject); }
    }

    private async Task<string> ResolveMediaPathAsync(JsonElement arguments, long revision, CancellationToken cancellationToken)
    {
        var path = ReadString(arguments, "mediaPath");
        var mediaRef = ReadString(arguments, "mediaRef");
        if ((path is null) == (mediaRef is null))
            throw new MediaAnalysisException("invalid_arguments", "Specify exactly one absolute mediaPath or Premiere mediaRef.");
        if (mediaRef is not null)
        {
            if (!_context.Snapshot.Connected)
                throw new MediaAnalysisException("premiere_not_connected", "Connect Premiere to resolve a mediaRef, or provide mediaPath.");
            var result = await _bridge.SendCommandAsync("compatibility.call", revision,
                new { tool = "inspect_media", arguments = new { mediaRef } }, TimeSpan.FromSeconds(30), cancellationToken);
            if (!result.Success) throw new MediaAnalysisException(result.ErrorCode ?? "media_not_found", result.Summary ?? "Could not resolve Premiere media.");
            path = ReadString(result.Payload, "path");
        }
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new MediaAnalysisException("invalid_media_path", "The asset must resolve to an absolute local media file path.");
        return path;
    }

    private static double? ReadNumber(JsonElement arguments, string name, double? defaultValue)
    {
        if (!arguments.TryGetProperty(name, out var value)) return defaultValue;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
            throw new MediaAnalysisException("invalid_arguments", $"{name} must be a finite number.");
        return number;
    }

    private static string? ReadString(JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TrySequenceDimensions(JsonElement? digest, out int width, out int height)
    {
        width = height = 0;
        if (digest is not { ValueKind: JsonValueKind.Object } value) return false;
        return (value.TryGetProperty("width", out var w) || value.TryGetProperty("sequenceWidth", out w)) && w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out width) &&
            (value.TryGetProperty("height", out var h) || value.TryGetProperty("sequenceHeight", out h)) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out height) && width > 0 && height > 0;
    }
}
