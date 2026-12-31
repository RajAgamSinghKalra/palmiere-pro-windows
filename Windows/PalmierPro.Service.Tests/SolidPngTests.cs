using System.Buffers.Binary;
using System.IO.Compression;
using PalmierPro.Windows.Services;
using Xunit;

namespace PalmierPro.Service.Tests;

public sealed class SolidPngTests
{
    [Fact]
    public async Task WritesBoundedRgbPngWithRequestedDimensions()
    {
        var path = Path.Combine(Path.GetTempPath(), $"matte-{Guid.NewGuid():N}.png");
        try
        {
            await SolidPng.WriteAsync(path, 20, 10, 0x12, 0x34, 0x56, TestContext.Current.CancellationToken);
            var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
            Assert.Equal(20, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)));
            Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
            Assert.Equal((byte)2, bytes[25]);
            Assert.Equal("IEND", System.Text.Encoding.ASCII.GetString(bytes, bytes.Length - 8, 4));
            var compressedLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(33, 4));
            Assert.Equal("IDAT", System.Text.Encoding.ASCII.GetString(bytes, 37, 4));
            using var compressed = new MemoryStream(bytes, 41, compressedLength);
            using var decoded = new ZLibStream(compressed, CompressionMode.Decompress);
            var pixels = new byte[61 * 10];
            await decoded.ReadExactlyAsync(pixels, TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 0, 0x12, 0x34, 0x56 }, pixels[..4]);
            Assert.Equal(new byte[] { 0x12, 0x34, 0x56 }, pixels[^3..]);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
