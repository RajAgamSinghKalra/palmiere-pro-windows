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

    public async Task<StagedAsset> StageBytesAsync(ReadOnlyMemory<byte> bytes, string fileName, CancellationToken cancellationToken)
    {
        if (bytes.Length == 0) throw new InvalidOperationException("Inline asset must not be empty.");
        if (bytes.Length > _options.MaxStagedAssetBytes) throw new InvalidOperationException("Asset exceeds the configured staging limit.");
        var safeName = SanitizeName(Path.GetFileName(fileName));
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..") throw new ArgumentException("A valid asset filename is required.", nameof(fileName));
        var id = Guid.NewGuid().ToString("N");
        var target = Path.Combine(_paths.Staging, $"{id}-{safeName}");
        var completed = false;
        try
        {
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await output.WriteAsync(bytes, cancellationToken);
            var staged = await DescribeAsync(id, target, cancellationToken);
            completed = true;
            return staged;
        }
        finally { if (!completed && File.Exists(target)) File.Delete(target); }
    }

    public Task<StagedAsset> StageBase64Async(string encoded, string fileName, CancellationToken cancellationToken)
    {
        var maxEncodedLength = Math.Min(15L * 1024 * 1024, ((_options.MaxStagedAssetBytes + 2) / 3) * 4);
        if (encoded.Length == 0 || encoded.Length > maxEncodedLength || encoded.Length % 4 != 0 ||
            encoded.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '=')))
            throw new ArgumentException("Inline asset must be strict padded base64 within the configured staging limit.", nameof(encoded));
        var padding = encoded.IndexOf('=');
        if (padding >= 0 && (padding < encoded.Length - 2 || encoded[padding..].Any(character => character != '=')))
            throw new ArgumentException("Inline asset must be strict padded base64.", nameof(encoded));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ArgumentException("Inline asset must be strict padded base64.", nameof(encoded)); }
        if (Convert.ToBase64String(bytes) != encoded) throw new ArgumentException("Inline asset must use canonical padded base64.", nameof(encoded));
        return StageBytesAsync(bytes, fileName, cancellationToken);
    }

    public async Task<StagedAsset> StageUrlAsync(Uri uri, string fileName, CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) throw new ArgumentException("Asset URL must use HTTPS without embedded credentials.", nameof(uri));
        var safeName = SanitizeName(Path.GetFileName(fileName));
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..") throw new ArgumentException("A valid asset filename is required.", nameof(fileName));
        return await DownloadAsync(uri, cancellationToken, safeName);
    }

    private async Task<StagedAsset> DownloadAsync(Uri uri, CancellationToken cancellationToken, string? fileName = null)
    {
        var client = _httpClientFactory.CreateClient(nameof(AssetStager));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > _options.MaxStagedAssetBytes)
        {
            throw new InvalidOperationException("Asset exceeds the configured staging limit.");
        }

        var id = Guid.NewGuid().ToString("N");
        var name = fileName ?? SanitizeName(Path.GetFileName(uri.LocalPath));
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
