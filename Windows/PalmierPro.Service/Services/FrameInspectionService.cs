using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PalmierPro.Windows.Infrastructure;

namespace PalmierPro.Windows.Services;

public sealed record InspectedMediaStream(
    string? CodecType,
    string? CodecName,
    int? Width,
    int? Height,
    string? AverageFrameRate,
    double? DurationSeconds);

public sealed record MediaInspectionMetadata(
    string MediaPath,
    double? DurationSeconds,
    string FormatName,
    IReadOnlyList<InspectedMediaStream> Streams);

public sealed record FrameInspectionResult(
    string MediaPath,
    double DurationSeconds,
    double TimestampSeconds,
    string FormatName,
    IReadOnlyList<InspectedMediaStream> Streams,
    int PreviewWidth,
    int PreviewHeight,
    string FramePath);

public sealed class FrameInspectionException(string errorCode, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string ErrorCode { get; } = errorCode;
}

/// <summary>Reads local media metadata and extracts one source frame to the service staging directory.</summary>
public sealed class FrameInspectionService
{
    private const int MaxProcessOutputCharacters = 1024 * 1024;
    private const int MaxPreviewLongEdge = 960;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> SingleFrameImageFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "png_pipe", "jpeg_pipe", "bmp_pipe", "tiff_pipe", "webp_pipe"
    };
    private readonly LocalPaths _paths;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FrameInspectionService(LocalPaths paths, string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _paths = paths;
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath;
    }

    public async Task<FrameInspectionResult> InspectFrameAsync(
        string mediaPath,
        double timestampSeconds,
        CancellationToken cancellationToken = default)
        => await InspectFrameAsync(mediaPath, timestampSeconds, false, "source-frame", cancellationToken);

    public async Task<FrameInspectionResult> InspectSourceFrameAsync(
        string mediaPath,
        double timestampSeconds,
        CancellationToken cancellationToken = default, string name = "source-frame")
        => await InspectFrameAsync(mediaPath, timestampSeconds, true, name, cancellationToken);

    private async Task<FrameInspectionResult> InspectFrameAsync(
        string mediaPath,
        double timestampSeconds,
        bool nativeResolution,
        string name,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
            throw new FrameInspectionException("invalid_timestamp", "timestampSeconds must be finite and non-negative.");

        var metadata = await ProbeMediaAsync(mediaPath, cancellationToken);
        var video = metadata.Streams.FirstOrDefault(stream => string.Equals(stream.CodecType, "video", StringComparison.OrdinalIgnoreCase));
        if (video is null)
            throw new FrameInspectionException("no_video_stream", "The media file does not contain a video stream.");
        var isSingleFrameImage = IsSingleFrameImage(metadata.FormatName);
        double duration;
        if (isSingleFrameImage)
        {
            if (timestampSeconds != 0)
                throw new FrameInspectionException("invalid_timestamp", "Still images can only be inspected at timestamp zero.");
            duration = metadata.DurationSeconds ?? 0;
        }
        else if (metadata.DurationSeconds is { } mediaDuration)
        {
            duration = mediaDuration;
            if (timestampSeconds >= duration)
                throw new FrameInspectionException("invalid_timestamp", "timestampSeconds must fall within the media duration.");
        }
        else
        {
            throw new FrameInspectionException("invalid_media_duration", "FFprobe could not read a valid media duration.");
        }

        var fullPath = metadata.MediaPath;
        var (previewWidth, previewHeight) = nativeResolution
            ? (video.Width ?? 0, video.Height ?? 0)
            : GetPreviewSize(video.Width, video.Height);
        var frameResult = new FrameInspectionResult(fullPath, duration, timestampSeconds, metadata.FormatName,
            metadata.Streams, previewWidth, previewHeight, string.Empty);

        var safeName = string.Concat(name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim().TrimEnd('.');
        if (safeName.Length == 0) safeName = "source-frame";
        if (safeName.Length > 80) safeName = safeName[..80];
        var framePath = Path.Combine(_paths.Staging, $"{Guid.NewGuid():N}-{safeName}.png");
        var existedBefore = File.Exists(framePath);
        var frameArgs = new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "error", "-ss", timestampSeconds.ToString("0.######", CultureInfo.InvariantCulture),
            "-i", fullPath, "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn"
        };
        if (!nativeResolution) frameArgs.AddRange(new[] { "-vf", "scale=w='min(960,iw)':h='min(960,ih)':force_original_aspect_ratio=decrease" });
        frameArgs.AddRange(new[] { "-c:v", "png", "-f", "image2", "-n", framePath });
        try
        {
            await RunBoundedAsync(_ffmpegPath, frameArgs, cancellationToken);
            if (!File.Exists(framePath) || new FileInfo(framePath).Length < 24)
                throw new FrameInspectionException("frame_missing", "FFmpeg did not create the expected PNG frame.");
            var header = new byte[24];
            await using (var stream = File.OpenRead(framePath))
            {
                await stream.ReadExactlyAsync(header, cancellationToken);
                if (!header.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) || !header.AsSpan(12, 4).SequenceEqual("IHDR"u8))
                    throw new FrameInspectionException("invalid_frame_output", "FFmpeg output was not a valid PNG file.");
            }
            return frameResult with { FramePath = framePath, PreviewWidth = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)), PreviewHeight = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)) };
        }
        catch
        {
            if (!existedBefore && File.Exists(framePath))
            {
                try { File.Delete(framePath); } catch (IOException) { }
            }
            throw;
        }
    }

    public async Task<MediaInspectionMetadata> ProbeMediaAsync(string mediaPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !Path.IsPathFullyQualified(mediaPath))
            throw new FrameInspectionException("invalid_media_path", "An absolute local media file path is required.");
        if (!File.Exists(mediaPath)) throw new FrameInspectionException("media_not_found", "The media file does not exist.");

        var fullPath = Path.GetFullPath(mediaPath);
        var probeArgs = new[]
        {
            "-v", "error", "-show_entries",
            "format=duration,format_name:stream=codec_type,codec_name,width,height,avg_frame_rate,duration",
            "-of", "json", fullPath
        };
        var probeOutput = await RunBoundedAsync(_ffprobePath, probeArgs, cancellationToken);
        return ParseMetadata(fullPath, probeOutput);
    }

    private static MediaInspectionMetadata ParseMetadata(string fullPath, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var format = root.TryGetProperty("format", out var formatElement) ? formatElement : default;
            var duration = ReadDouble(format, "duration");
            var formatName = ReadString(format, "format_name") ?? "unknown";
            var streams = new List<InspectedMediaStream>();
            if (root.TryGetProperty("streams", out var streamsElement) && streamsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streamsElement.EnumerateArray())
                {
                    streams.Add(new(
                        ReadString(stream, "codec_type"),
                        ReadString(stream, "codec_name"),
                        ReadInt(stream, "width"),
                        ReadInt(stream, "height"),
                        ReadString(stream, "avg_frame_rate"),
                        ReadDouble(stream, "duration")));
                }
            }
            return new(fullPath, duration is > 0 && double.IsFinite(duration.Value) ? duration : null, formatName, streams);
        }
        catch (JsonException error)
        {
            throw new FrameInspectionException("invalid_media_metadata", "FFprobe returned invalid media metadata.", error);
        }
    }

    private static bool IsSingleFrameImage(string formatName) =>
        formatName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(SingleFrameImageFormats.Contains);

    private static (int Width, int Height) GetPreviewSize(int? sourceWidth, int? sourceHeight)
    {
        if (sourceWidth is not > 0 || sourceHeight is not > 0) return (0, 0);
        var scale = Math.Min(1d, MaxPreviewLongEdge / (double)Math.Max(sourceWidth.Value, sourceHeight.Value));
        return (Math.Max(1, (int)Math.Round(sourceWidth.Value * scale)), Math.Max(1, (int)Math.Round(sourceHeight.Value * scale)));
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ReadDouble(JsonElement element, string propertyName) =>
        double.TryParse(ReadString(element, propertyName), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    private static int? ReadInt(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;

    private static async Task<string> RunBoundedAsync(string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new FrameInspectionException("analysis_process_failed", $"Could not start {Path.GetFileName(executable)}.");
        }
        catch (Win32Exception error)
        {
            throw new FrameInspectionException("dependency_unavailable", $"Required media tool '{Path.GetFileName(executable)}' was not found or could not start.", error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProcessTimeout);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, timeout.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new FrameInspectionException("analysis_failed", string.IsNullOrWhiteSpace(stderr) ? "The media tool failed to inspect this file." : stderr.Trim());
            return stdout;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new FrameInspectionException("analysis_timeout", "Media inspection exceeded the two minute limit.");
        }
        catch (FrameInspectionException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var result = new System.Text.StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) return result.ToString();
            if (result.Length + count > MaxProcessOutputCharacters)
                throw new FrameInspectionException("analysis_output_too_large", "Media tool output exceeded the one megabyte limit.");
            result.Append(buffer, 0, count);
        }
    }
}
