using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using PalmierPro.Windows.Infrastructure;
using PalmierPro.Windows.Options;

namespace PalmierPro.Windows.Services;

public sealed record StagedAsset(string Id, string FileName, string LocalPath, long SizeBytes, string Sha256);

public sealed class AssetStager
{
    private readonly LocalPaths _paths;
    private readonly PalmierOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;

    public AssetStager(LocalPaths paths, IOptions<PalmierOptions> options, IHttpClientFactory httpClientFactory)
    {
        _paths = paths;
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<StagedAsset> StageAsync(string source, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "https")
        {
            return await DownloadAsync(uri, cancellationToken);
        }

        var fullPath = Path.GetFullPath(source);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("Asset not found.", fullPath);
        if (info.Length > _options.MaxStagedAssetBytes) throw new InvalidOperationException("Asset exceeds the configured staging limit.");

        var id = Guid.NewGuid().ToString("N");
        var target = Path.Combine(_paths.Staging, $"{id}-{SanitizeName(info.Name)}");
        var completed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(fullPath, target, false);
            var staged = await DescribeAsync(id, target, cancellationToken);
            completed = true;
            return staged;
        }
        finally
        {
            if (!completed && File.Exists(target)) File.Delete(target);
        }
    }

    private async Task<StagedAsset> DownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(nameof(AssetStager));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > _options.MaxStagedAssetBytes)
        {
            throw new InvalidOperationException("Asset exceeds the configured staging limit.");
        }

        var id = Guid.NewGuid().ToString("N");
        var name = SanitizeName(Path.GetFileName(uri.LocalPath));
        if (string.IsNullOrWhiteSpace(name)) name = "asset.bin";
        var target = Path.Combine(_paths.Staging, $"{id}-{name}");
        var completed = false;
        try
        {
            // Dispose the exclusive output handle before opening it for hashing.
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                var buffer = new byte[1024 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    total += read;
                    if (total > _options.MaxStagedAssetBytes)
                    {
                        throw new InvalidOperationException("Asset exceeds the configured staging limit.");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            var staged = await DescribeAsync(id, target, cancellationToken);
            completed = true;
            return staged;
        }
        finally
        {
            if (!completed && File.Exists(target)) File.Delete(target);
        }
    }

    private static async Task<StagedAsset> DescribeAsync(string id, string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        var info = new FileInfo(path);
        return new(id, info.Name, path, info.Length, Convert.ToHexString(hash).ToLowerInvariant());
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Where(character => !invalid.Contains(character)).ToArray());
    }
}
