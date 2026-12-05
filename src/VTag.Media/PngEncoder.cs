using System.Buffers.Binary;
using System.IO.Compression;

namespace VTag.Media;

/// <summary>Encodes packed BGR24 pixels as an 8-bit RGB PNG in process.</summary>
/// <remarks>Replaces a per-capture FFmpeg process. Each row uses the Paeth filter.</remarks>
public static class PngEncoder
{
    private static readonly uint[] CrcTable = CreateCrcTable();

    public static byte[] EncodeBgr24(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        int rowBytes = checked(width * 3);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, rowBytes);
        if ((long)(height - 1) * stride + rowBytes > pixels.Length)
            throw new ArgumentException("The buffer does not contain all frame rows.", nameof(pixels));

        using var output = new MemoryStream(rowBytes * height / 2 + 64);
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; // bit depth
        header[9] = 2; // truecolor RGB
        WriteChunk(output, "IHDR"u8, header);

        using var compressed = new MemoryStream(rowBytes * height / 2 + 64);
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var previous = new byte[rowBytes];
            var current = new byte[rowBytes];
            var filtered = new byte[rowBytes + 1];
            filtered[0] = 4; // Paeth
            for (int y = 0; y < height; y++)
            {
                var row = pixels.Slice(y * stride, rowBytes);
                for (int x = 0; x < rowBytes; x += 3)
                {
                    current[x] = row[x + 2];
                    current[x + 1] = row[x + 1];
                    current[x + 2] = row[x];
                }
                for (int i = 0; i < rowBytes; i++)
                {
                    int a = i >= 3 ? current[i - 3] : 0;
                    int b = previous[i];
                    int c = i >= 3 ? previous[i - 3] : 0;
                    filtered[i + 1] = (byte)(current[i] - Paeth(a, b, c));
                }
                zlib.Write(filtered);
                (previous, current) = (current, previous);
            }
        }
        WriteChunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        uint crc = Update(Update(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        output.Write(word);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
