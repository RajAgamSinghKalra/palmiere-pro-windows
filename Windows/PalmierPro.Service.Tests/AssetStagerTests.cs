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
