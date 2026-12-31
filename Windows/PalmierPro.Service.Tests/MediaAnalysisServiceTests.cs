using PalmierPro.Windows.Services;
using System.Diagnostics;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class MediaAnalysisServiceTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-media-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FfmpegReportsActualLeadingAndTrailingSilenceFromPcmWave()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "silence-tone-silence.wav");
        await WritePcmWaveAsync(path, sampleRate: 8000, segments: [(0.5, 0), (0.8, 440), (0.5, 0)], TestContext.Current.CancellationToken);

        var result = await new MediaAnalysisService().AnalyzeSilenceAsync(path, minimumSilenceSeconds: 0.3, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1.8, result.DurationSeconds, precision: 1);
        Assert.Equal(2, result.Silences.Count);
        Assert.InRange(result.Silences[0].StartSeconds, 0, 0.05);
        Assert.InRange(result.Silences[0].EndSeconds, 0.45, 0.55);
        Assert.InRange(result.Silences[1].StartSeconds, 1.25, 1.35);
        Assert.InRange(result.Silences[1].EndSeconds, 1.75, 1.85);
    }

    [Fact]
    public async Task InvalidRangeIsRejectedBeforeLaunchingMediaTools()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "exists.bin");
        await File.WriteAllBytesAsync(path, [1], TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<MediaAnalysisException>(() =>
            new MediaAnalysisService("tool-that-must-not-run", "tool-that-must-not-run")
                .AnalyzeSilenceAsync(path, startSeconds: -1, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("invalid_time_range", error.ErrorCode);
    }

    [Fact]
    public async Task WindowedSilenceAnalysisReturnsAbsoluteClippedOffsets()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "windowed.wav");
        await WritePcmWaveAsync(path, sampleRate: 8000, segments: [(0.5, 440), (0.8, 0), (0.5, 440)], TestContext.Current.CancellationToken);

        var result = await new MediaAnalysisService().AnalyzeSilenceAsync(
            path, minimumSilenceSeconds: 0.3, startSeconds: 0.6, endSeconds: 1.5,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(result.Silences);
        Assert.InRange(result.Silences[0].StartSeconds, 0.6, 0.66);
        Assert.InRange(result.Silences[0].EndSeconds, 1.25, 1.36);
    }

    [Fact]
    public async Task InvalidMediaReturnsStableAnalysisError()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "not-media.bin");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<MediaAnalysisException>(() =>
            new MediaAnalysisService().AnalyzeSilenceAsync(path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("analysis_failed", error.ErrorCode);
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "cancel.wav");
        await WritePcmWaveAsync(path, sampleRate: 8000, segments: [(0.5, 440), (0.8, 0)], TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MediaAnalysisService().AnalyzeSilenceAsync(path, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task DetectOnsetsFindsSyntheticPercussiveStartsInTimeRange()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "pulses.wav");
        await WritePcmWaveAsync(path, sampleRate: 8000, segments: [(0.25, 0), (0.12, 440), (0.25, 0), (0.12, 440), (0.26, 0)], TestContext.Current.CancellationToken);

        var result = await new MediaAnalysisService().DetectOnsetsAsync(path, startSeconds: 0.1, endSeconds: 0.8, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(8000, result.SampleRate);
        Assert.Equal(2, result.OnsetTimesSeconds.Count);
        Assert.InRange(result.OnsetTimesSeconds[0], 0.24, 0.29);
        Assert.InRange(result.OnsetTimesSeconds[1], 0.60, 0.66);
    }

    [Fact]
    public async Task VideoWithoutAudioHasSpecificError()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "video-only.mp4");
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=16x16:r=1:d=2", "-an", "-c:v", "mpeg4", path })
            startInfo.ArgumentList.Add(argument);
        using (var process = Process.Start(startInfo)!)
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }

        var error = await Assert.ThrowsAsync<MediaAnalysisException>(() =>
            new MediaAnalysisService().AnalyzeSilenceAsync(path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("no_audio_stream", error.ErrorCode);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }

    private static async Task WritePcmWaveAsync(string path, int sampleRate, (double Duration, double Frequency)[] segments, CancellationToken cancellationToken)
    {
        const short bitsPerSample = 16;
        const short channels = 1;
        var sampleCount = segments.Sum(segment => (int)Math.Round(segment.Duration * sampleRate));
        var dataLength = sampleCount * sizeof(short);
        await using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataLength);
        writer.Write("WAVEfmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write("data"u8.ToArray());
        writer.Write(dataLength);
        foreach (var (duration, frequency) in segments)
        {
            var frames = (int)Math.Round(duration * sampleRate);
            for (var frame = 0; frame < frames; frame++)
            {
                var sample = frequency == 0 ? 0 : (short)(Math.Sin(2 * Math.PI * frequency * frame / sampleRate) * short.MaxValue * 0.5);
                writer.Write((short)sample);
            }
        }
        await stream.FlushAsync(cancellationToken);
    }
}
