using System.Diagnostics;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class FrameInspectionServiceTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-frame-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReadsFfprobeMetadataAndExtractsPngToStaging()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateVideoFixtureAsync();

        var result = await new FrameInspectionService(paths).InspectFrameAsync(mediaPath, 0.6, TestContext.Current.CancellationToken);

        Assert.Equal(Path.GetFullPath(mediaPath), result.MediaPath);
        Assert.InRange(result.DurationSeconds, 1.9, 2.1);
        Assert.Equal(0.6, result.TimestampSeconds);
        Assert.Contains("mp4", result.FormatName);
        var video = Assert.Single(result.Streams, stream => stream.CodecType == "video");
        Assert.Equal(64, video.Width);
        Assert.Equal(48, video.Height);
        Assert.StartsWith(paths.Staging, result.FramePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(result.FramePath));
        AssertPng(result.FramePath);
    }

    [Fact]
    public async Task EachInspectionUsesDistinctOutputWithoutReplacingPriorFrame()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateVideoFixtureAsync();
        var service = new FrameInspectionService(paths);

        var first = await service.InspectFrameAsync(mediaPath, 0.2, TestContext.Current.CancellationToken);
        var firstBytes = await File.ReadAllBytesAsync(first.FramePath, TestContext.Current.CancellationToken);
        var second = await service.InspectFrameAsync(mediaPath, 1.2, TestContext.Current.CancellationToken);

        Assert.NotEqual(first.FramePath, second.FramePath);
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(first.FramePath, TestContext.Current.CancellationToken));
        AssertPng(second.FramePath);
    }

    [Fact]
    public async Task TimestampAtDurationIsRejected()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateVideoFixtureAsync();

        var error = await Assert.ThrowsAsync<FrameInspectionException>(() =>
            new FrameInspectionService(paths).InspectFrameAsync(mediaPath, 2.0, TestContext.Current.CancellationToken));

        Assert.Equal("invalid_timestamp", error.ErrorCode);
        Assert.Empty(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateVideoFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FrameInspectionService(paths).InspectFrameAsync(mediaPath, 0.3, cancellation.Token));
        Assert.Empty(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task StillImageAtZeroHasUnknownDurationAndScaledPreview()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateStillFixtureAsync();

        var result = await new FrameInspectionService(paths).InspectFrameAsync(mediaPath, 0, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.DurationSeconds);
        var sourceVideo = Assert.Single(result.Streams, stream => stream.CodecType == "video");
        Assert.Equal(1920, sourceVideo.Width);
        Assert.Equal(1080, sourceVideo.Height);
        Assert.Equal(960, result.PreviewWidth);
        Assert.Equal(540, result.PreviewHeight);
        AssertPng(result.FramePath);
        var size = await ProbeImageSizeAsync(result.FramePath);
        Assert.Equal("960x540", size);
    }

    [Fact]
    public async Task StillImageRejectsNonzeroTimestamp()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateStillFixtureAsync();

        var error = await Assert.ThrowsAsync<FrameInspectionException>(() =>
            new FrameInspectionService(paths).InspectFrameAsync(mediaPath, 0.001, TestContext.Current.CancellationToken));

        Assert.Equal("invalid_timestamp", error.ErrorCode);
        Assert.Empty(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task SourceFrameCapturePreservesNativeResolution()
    {
        var paths = new LocalPaths(_root);
        var mediaPath = await CreateStillFixtureAsync();

        var result = await new FrameInspectionService(paths).InspectSourceFrameAsync(mediaPath, 0, TestContext.Current.CancellationToken);

        Assert.Equal(1920, result.PreviewWidth);
        Assert.Equal(1080, result.PreviewHeight);
        Assert.Equal("1920x1080", await ProbeImageSizeAsync(result.FramePath));
    }

    [Fact]
    public async Task ProbeMediaReturnsRealAudioMetadataWithoutExtractingFrame()
    {
        var paths = new LocalPaths(_root);
        Directory.CreateDirectory(_root);
        var mediaPath = Path.Combine(_root, "audio.wav");
        await RunFfmpegAsync(new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1.2", "-c:a", "pcm_s16le", mediaPath });

        var result = await new FrameInspectionService(paths).ProbeMediaAsync(mediaPath, TestContext.Current.CancellationToken);

        Assert.InRange(result.DurationSeconds!.Value, 1.19, 1.21);
        Assert.Contains("wav", result.FormatName);
        Assert.Contains(result.Streams, stream => stream.CodecType == "audio" && stream.CodecName == "pcm_s16le");
        Assert.DoesNotContain(result.Streams, stream => stream.CodecType == "video");
        Assert.Empty(Directory.GetFiles(paths.Staging));
    }

    private async Task<string> CreateVideoFixtureAsync()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "fixture.mp4");
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
        {
            "-y", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=5:duration=2",
            "-an", "-c:v", "mpeg4", "-pix_fmt", "yuv420p", path
        }) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start FFmpeg for the fixture.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var stderr = await stderrTask;
        _ = await stdoutTask;
        Assert.True(process.ExitCode == 0, stderr);
        return path;
    }

    private async Task<string> CreateStillFixtureAsync()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "still.png");
        await RunFfmpegAsync(new[] { "-y", "-v", "error", "-f", "lavfi", "-i", "color=c=blue:s=1920x1080", "-frames:v", "1", path });
        return path;
    }

    private static async Task<string> ProbeImageSizeAsync(string path)
    {
        var startInfo = new ProcessStartInfo("ffprobe")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=s=x:p=0", path })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start FFprobe for the fixture.");
        var outputTask = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, error);
        return (await outputTask).Trim();
    }

    private static async Task RunFfmpegAsync(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start FFmpeg for the fixture.");
        var outputTask = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var error = await errorTask;
        _ = await outputTask;
        Assert.True(process.ExitCode == 0, error);
    }

    private static void AssertPng(string path)
    {
        Assert.True(File.Exists(path));
        Span<byte> signature = stackalloc byte[8];
        using var stream = File.OpenRead(path);
        Assert.Equal(8, stream.Read(signature));
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, signature.ToArray());
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }
}
