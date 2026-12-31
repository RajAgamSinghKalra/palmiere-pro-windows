using System.Buffers.Binary;
using System.IO.Compression;

namespace PalmierPro.Windows.Services;

public static class SolidPng
{
    public static async Task WriteAsync(string path, int width, int height, byte red, byte green, byte blue, CancellationToken cancellationToken)
    {
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || (long)width * height > 8_388_608)
            throw new ArgumentOutOfRangeException(nameof(width), "Matte dimensions exceed the PNG generation limit.");
        var created = false;
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            created = true;
            await output.WriteAsync(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, cancellationToken);
            var header = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
            header[8] = 8;
            header[9] = 2;
            await Chunk(output, "IHDR", header, cancellationToken);
            await using var compressed = new MemoryStream();
            await using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true))
            {
                var row = new byte[checked(width * 3 + 1)];
                for (var x = 1; x < row.Length; x += 3)
                {
                    row[x] = red;
                    row[x + 1] = green;
                    row[x + 2] = blue;
                }
                for (var y = 0; y < height; y++) await zlib.WriteAsync(row, cancellationToken);
            }
            await Chunk(output, "IDAT", compressed.ToArray(), cancellationToken);
            await Chunk(output, "IEND", [], cancellationToken);
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }

    private static async Task Chunk(Stream output, string type, byte[] data, CancellationToken token)
    {
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        await output.WriteAsync(length, token);
        await output.WriteAsync(typeBytes, token);
        await output.WriteAsync(data, token);
        var crc = 0xffffffffu;
        foreach (var value in typeBytes.Concat(data))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        var checksum = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, ~crc);
        await output.WriteAsync(checksum, token);
    }
}
