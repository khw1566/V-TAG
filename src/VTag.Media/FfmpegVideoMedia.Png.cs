using System.Buffers.Binary;

namespace VTag.Media;

public sealed partial class FfmpegVideoMedia
{
    public async Task<VideoFrame> DecodeCaptureAsync(string path, FrameReference reference,
        CancellationToken cancellationToken = default)
    {
        await using var file = File.OpenRead(path);
        if (file.Length is < 24 or > 64 * 1024 * 1024)
            throw new InvalidDataException("Unsupported capture size.");
        var png = new byte[(int)file.Length];
        await file.ReadExactlyAsync(png, cancellationToken).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("The capture is not a PNG.");
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        if (width <= 0 || height <= 0 || (long)width * height > 16_777_216)
            throw new InvalidDataException("Unsupported capture dimensions.");

        string[] arguments = ["-v", "error", "-nostdin", "-protocol_whitelist", "pipe", "-f", "image2pipe",
            "-c:v", "png", "-threads", "1", "-i", "pipe:0", "-frames:v", "1", "-pix_fmt", "bgr24",
            "-threads", "1", "-f", "rawvideo", "pipe:1"];
        byte[] pixels = await RunToolAsync(ffmpegPath, arguments, MediaError.DecodeFailed, cancellationToken, png)
            .ConfigureAwait(false);
        if (pixels.Length != width * height * 3)
            throw new InvalidDataException("The capture dimensions do not match its header.");
        return new VideoFrame(reference, width, height, pixels);
    }
}
