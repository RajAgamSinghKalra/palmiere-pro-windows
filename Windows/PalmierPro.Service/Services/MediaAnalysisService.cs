using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PalmierPro.Windows.Services;

public sealed record SilenceRange(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}

public sealed record SilenceAnalysisResult(
    string MediaPath,
    double DurationSeconds,
    double ThresholdDb,
    double MinimumSilenceSeconds,
    IReadOnlyList<SilenceRange> Silences);

public sealed record OnsetAnalysisResult(
    string MediaPath,
    double DurationSeconds,
    double StartSeconds,
    double EndSeconds,
    int SampleRate,
    IReadOnlyList<double> OnsetTimesSeconds);

public sealed class MediaAnalysisException(string errorCode, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string ErrorCode { get; } = errorCode;
}

/// <summary>Read-only local media analysis backed by the installed FFmpeg command line tools.</summary>
public sealed class MediaAnalysisService
{
    private const int MaxProcessOutputCharacters = 1024 * 1024;
    private const int OnsetSampleRate = 8000;
    private const int OnsetWindowSamples = 80;
    private const long MaxDecodedPcmBytes = 64L * 1024 * 1024;
    private const double OnsetRmsFloor = 700;
    private const double MinimumOnsetGapSeconds = 0.1;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);
    private static readonly Regex SilenceEventPattern = new(@"(?<kind>silence_start|silence_end):\s*(?<time>-?[0-9.]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public MediaAnalysisService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath;
    }

    public async Task<SilenceAnalysisResult> AnalyzeSilenceAsync(
        string mediaPath,
        double thresholdDb = -40,
        double minimumSilenceSeconds = 0.5,
        double startSeconds = 0,
        double? endSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) throw new MediaAnalysisException("invalid_media_path", "A media file path is required.");
        if (!File.Exists(mediaPath)) throw new MediaAnalysisException("media_not_found", "The media file does not exist.");
        if (!double.IsFinite(thresholdDb) || thresholdDb is < -90 or > -5)
            throw new MediaAnalysisException("invalid_threshold", "thresholdDb must be between -90 and -5 dB.");
        if (!double.IsFinite(minimumSilenceSeconds) || minimumSilenceSeconds is < 0.1 or > 30)
            throw new MediaAnalysisException("invalid_minimum_silence", "minimumSilenceSeconds must be between 0.1 and 30 seconds.");
        if (!double.IsFinite(startSeconds) || startSeconds < 0 || endSeconds is { } requestedEnd && (!double.IsFinite(requestedEnd) || requestedEnd <= startSeconds))
            throw new MediaAnalysisException("invalid_time_range", "The requested time range must be finite, non-negative, and have endSeconds greater than startSeconds.");

        var fullDuration = await ProbeDurationAsync(mediaPath, cancellationToken);
        var end = Math.Min(endSeconds ?? fullDuration, fullDuration);
        if (startSeconds >= end)
            throw new MediaAnalysisException("invalid_time_range", "The requested time range falls outside the media duration.");
        if (!await HasAudioStreamAsync(mediaPath, cancellationToken))
            throw new MediaAnalysisException("no_audio_stream", "The media file does not contain an audio stream.");

        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-v", "info",
            "-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", Path.GetFullPath(mediaPath),
            "-t", (end - startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
            "-af", $"silencedetect=noise={thresholdDb.ToString("0.###", CultureInfo.InvariantCulture)}dB:d={minimumSilenceSeconds.ToString("0.###", CultureInfo.InvariantCulture)}",
            "-f", "null", "-"
        };
        var stderr = await RunBoundedAsync(_ffmpegPath, args, cancellationToken);
        var silences = ParseSilences(stderr, startSeconds, end);
        return new(Path.GetFullPath(mediaPath), fullDuration, thresholdDb, minimumSilenceSeconds, silences);
    }

    /// <summary>Finds sharp increases in 10 ms RMS windows. This is transient onset detection, not beat tracking.</summary>
    public async Task<OnsetAnalysisResult> DetectOnsetsAsync(
        string mediaPath,
        double startSeconds = 0,
        double? endSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) throw new MediaAnalysisException("invalid_media_path", "A media file path is required.");
        if (!File.Exists(mediaPath)) throw new MediaAnalysisException("media_not_found", "The media file does not exist.");
        if (!double.IsFinite(startSeconds) || startSeconds < 0 || endSeconds is { } requestedEnd && (!double.IsFinite(requestedEnd) || requestedEnd <= startSeconds))
            throw new MediaAnalysisException("invalid_time_range", "The requested time range must be finite, non-negative, and have endSeconds greater than startSeconds.");

        var fullDuration = await ProbeDurationAsync(mediaPath, cancellationToken);
        var end = Math.Min(endSeconds ?? fullDuration, fullDuration);
        if (startSeconds >= end)
            throw new MediaAnalysisException("invalid_time_range", "The requested time range falls outside the media duration.");
        if (!await HasAudioStreamAsync(mediaPath, cancellationToken))
            throw new MediaAnalysisException("no_audio_stream", "The media file does not contain an audio stream.");

        var args = new[]
        {
            "-nostdin", "-hide_banner", "-v", "error",
            "-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", Path.GetFullPath(mediaPath),
            "-t", (end - startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
            "-vn", "-sn", "-dn", "-ac", "1", "-ar", OnsetSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1"
        };
        var onsets = await DecodeAndDetectOnsetsAsync(_ffmpegPath, args, startSeconds, cancellationToken);
        return new(Path.GetFullPath(mediaPath), fullDuration, startSeconds, end, OnsetSampleRate, onsets);
    }

    private static async Task<IReadOnlyList<double>> DecodeAndDetectOnsetsAsync(
        string executable, IEnumerable<string> arguments, double offsetSeconds, CancellationToken cancellationToken)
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
            if (!process.Start()) throw new MediaAnalysisException("analysis_process_failed", $"Could not start {Path.GetFileName(executable)}.");
        }
        catch (Win32Exception error)
        {
            throw new MediaAnalysisException("dependency_unavailable", $"Required media tool '{Path.GetFileName(executable)}' was not found or could not start.", error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProcessTimeout);
        var stderrTask = ReadBoundedAsync(process.StandardError, timeout.Token);
        var onsets = new List<double>();
        var bytes = new byte[8192];
        var bytesRead = 0L;
        var pendingByte = -1;
        var samplesInWindow = 0;
        var sumSquares = 0d;
        var previousRms = 0d;
        var lastOnset = double.NegativeInfinity;
        var windowsProcessed = 0L;
        try
        {
            while (true)
            {
                var count = await process.StandardOutput.BaseStream.ReadAsync(bytes.AsMemory(), timeout.Token);
                if (count == 0) break;
                bytesRead += count;
                if (bytesRead > MaxDecodedPcmBytes)
                    throw new MediaAnalysisException("analysis_output_too_large", "Decoded audio exceeded the 64 MiB analysis limit.");
                var index = 0;
                if (pendingByte >= 0 && count > 0)
                {
                    ProcessSample((short)(pendingByte | bytes[0] << 8));
                    pendingByte = -1;
                    index = 1;
                }
                for (; index + 1 < count; index += 2)
                    ProcessSample((short)(bytes[index] | bytes[index + 1] << 8));
                if (index < count) pendingByte = bytes[index];

                void ProcessSample(short sample)
                {
                    sumSquares += (double)sample * sample;
                    samplesInWindow++;
                    if (samplesInWindow < OnsetWindowSamples) return;
                    var rms = Math.Sqrt(sumSquares / OnsetWindowSamples);
                    var time = offsetSeconds + windowsProcessed * (OnsetWindowSamples / (double)OnsetSampleRate);
                    if (rms >= OnsetRmsFloor && rms >= Math.Max(OnsetRmsFloor, previousRms * 1.8) && time - lastOnset >= MinimumOnsetGapSeconds)
                    {
                        onsets.Add(time);
                        lastOnset = time;
                    }
                    previousRms = rms;
                    windowsProcessed++;
                    samplesInWindow = 0;
                    sumSquares = 0;
                }
            }

            await process.WaitForExitAsync(timeout.Token);
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new MediaAnalysisException("analysis_failed", string.IsNullOrWhiteSpace(stderr) ? "The media tool failed to analyze this file." : stderr.Trim());
            return onsets;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new MediaAnalysisException("analysis_timeout", "Media analysis exceeded the two minute limit.");
        }
        catch (MediaAnalysisException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private async Task<double> ProbeDurationAsync(string mediaPath, CancellationToken cancellationToken)
    {
        var args = new[]
        {
            "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", Path.GetFullPath(mediaPath)
        };
        var output = (await RunBoundedAsync(_ffprobePath, args, cancellationToken)).Trim();
        if (!double.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) || !double.IsFinite(duration) || duration <= 0)
            throw new MediaAnalysisException("invalid_media_duration", "FFprobe could not read a valid media duration.");
        return duration;
    }

    private async Task<bool> HasAudioStreamAsync(string mediaPath, CancellationToken cancellationToken)
    {
        var args = new[]
        {
            "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_type", "-of", "csv=p=0", Path.GetFullPath(mediaPath)
        };
        return !string.IsNullOrWhiteSpace(await RunBoundedAsync(_ffprobePath, args, cancellationToken));
    }

    private static IReadOnlyList<SilenceRange> ParseSilences(string stderr, double offsetSeconds, double requestedEnd)
    {
        var ranges = new List<SilenceRange>();
        double? activeStart = null;
        foreach (Match match in SilenceEventPattern.Matches(stderr))
        {
            if (!double.TryParse(match.Groups["time"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var time)) continue;
            var absoluteTime = Math.Clamp(time + offsetSeconds, offsetSeconds, requestedEnd);
            if (match.Groups["kind"].Value == "silence_start") activeStart = absoluteTime;
            else if (activeStart is not null)
            {
                ranges.Add(new(activeStart.Value, Math.Clamp(absoluteTime, activeStart.Value, requestedEnd)));
                activeStart = null;
            }
        }

        if (activeStart is not null && activeStart.Value < requestedEnd)
            ranges.Add(new(activeStart.Value, requestedEnd));
        return ranges;
    }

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
            if (!process.Start()) throw new MediaAnalysisException("analysis_process_failed", $"Could not start {Path.GetFileName(executable)}.");
        }
        catch (Win32Exception error)
        {
            throw new MediaAnalysisException("dependency_unavailable", $"Required media tool '{Path.GetFileName(executable)}' was not found or could not start.", error);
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
                throw new MediaAnalysisException("analysis_failed", string.IsNullOrWhiteSpace(stderr) ? "The media tool failed to analyze this file." : stderr.Trim());
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new MediaAnalysisException("analysis_timeout", "Media analysis exceeded the two minute limit.");
        }
        catch (MediaAnalysisException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var result = new System.Text.StringBuilder();
        var exceededLimit = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0)
            {
                if (exceededLimit) throw new MediaAnalysisException("analysis_output_too_large", "Media tool output exceeded the one megabyte limit.");
                return result.ToString();
            }
            if (result.Length + count > MaxProcessOutputCharacters) exceededLimit = true;
            else if (!exceededLimit) result.Append(buffer, 0, count);
        }
    }
}
