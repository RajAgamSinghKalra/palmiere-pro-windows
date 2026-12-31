using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Windows.Tests;

public sealed class AssetStagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "palmier-asset-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DownloadsAndHashesAfterClosingExclusiveOutput()
    {
        var paths = new LocalPaths(_root);
        byte[] data = [1, 2, 3, 4];
        using var client = new HttpClient(new SyntheticHandler(() => new ByteArrayContent(data)));
        var stager = new AssetStager(paths, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()), new ClientFactory(client));
        var asset = await stager.StageAsync("https://fixture.invalid/test.bin", CancellationToken.None);
        Assert.Equal(data, File.ReadAllBytes(asset.LocalPath));
        Assert.Equal(4, asset.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), asset.Sha256);
        Assert.Single(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task OversizedStreamWithoutLengthLeavesNoPartialFile()
    {
        var paths = new LocalPaths(_root);
        using var client = new HttpClient(new SyntheticHandler(() => new StreamContent(new SmallChunkStream([1, 2, 3, 4, 5]))));
        var stager = new AssetStager(paths, Microsoft.Extensions.Options.Options.Create(new PalmierOptions { MaxStagedAssetBytes = 3 }), new ClientFactory(client));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stager.StageAsync("https://fixture.invalid/test.bin", CancellationToken.None));
        Assert.Empty(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task StagesInlineBase64WithExplicitFilenameAndRejectsNonCanonicalOrOversizedData()
    {
        var paths = new LocalPaths(_root);
        using var client = new HttpClient(new SyntheticHandler(() => new ByteArrayContent([])));
        var stager = new AssetStager(paths, Microsoft.Extensions.Options.Options.Create(new PalmierOptions { MaxStagedAssetBytes = 3 }), new ClientFactory(client));
        var asset = await stager.StageBase64Async("AQID", "clip.mp4", CancellationToken.None);
        Assert.Equal("clip.mp4", asset.FileName[(asset.FileName.IndexOf('-') + 1)..]);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(asset.LocalPath));
        await Assert.ThrowsAsync<ArgumentException>(() => stager.StageBase64Async("AQI=\n", "clip.mp4", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => stager.StageBase64Async("AQIDBA==", "clip.mp4", CancellationToken.None));
        Assert.Single(Directory.GetFiles(paths.Staging));
    }

    [Fact]
    public async Task UrlImportRequiresHttpsAndKeepsExplicitFilename()
    {
        var paths = new LocalPaths(_root);
        using var client = new HttpClient(new SyntheticHandler(() => new ByteArrayContent([5, 6])));
        var stager = new AssetStager(paths, Microsoft.Extensions.Options.Options.Create(new PalmierOptions()), new ClientFactory(client));
        var asset = await stager.StageUrlAsync(new Uri("https://fixture.invalid/ignored.bin"), "chosen.mov", CancellationToken.None);
        Assert.EndsWith("-chosen.mov", asset.FileName);
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(asset.LocalPath));
        await Assert.ThrowsAsync<ArgumentException>(() => stager.StageUrlAsync(new Uri("http://fixture.invalid/file.mov"), "file.mov", CancellationToken.None));
    }

    private sealed class SyntheticHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class SmallChunkStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
