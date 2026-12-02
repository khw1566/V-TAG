namespace VTag.Inference;

public sealed record FrameReference
{
    public FrameReference(Guid mediaId, int streamIndex, long pts, int timeBaseNumerator, int timeBaseDenominator)
    {
        if (mediaId == Guid.Empty)
            throw new ArgumentException("A media ID is required.", nameof(mediaId));
        ArgumentOutOfRangeException.ThrowIfNegative(streamIndex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeBaseNumerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeBaseDenominator);
        MediaId = mediaId;
        StreamIndex = streamIndex;
        Pts = pts;
        TimeBaseNumerator = timeBaseNumerator;
        TimeBaseDenominator = timeBaseDenominator;
    }

    public Guid MediaId { get; }
    public int StreamIndex { get; }
    public long Pts { get; }
    public int TimeBaseNumerator { get; }
    public int TimeBaseDenominator { get; }
}

public enum PixelFormat
{
    Rgb24,
    Bgr24,
    Bgra32
}

public sealed class VideoFrame
{
    public VideoFrame(FrameReference source, TimeSpan elapsed, int width, int height, int stride,
        PixelFormat format, ReadOnlyMemory<byte> pixels)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (format is not (PixelFormat.Rgb24 or PixelFormat.Bgr24 or PixelFormat.Bgra32))
            throw new ArgumentOutOfRangeException(nameof(format));

        int bytesPerPixel = format == PixelFormat.Bgra32 ? 4 : 3;
        ArgumentOutOfRangeException.ThrowIfLessThan((long)stride, (long)width * bytesPerPixel);
        long length = (long)(height - 1) * stride + (long)width * bytesPerPixel;
        if (length > pixels.Length)
            throw new ArgumentException("The buffer does not contain all frame rows.", nameof(pixels));

        Source = source;
        Elapsed = elapsed;
        Width = width;
        Height = height;
        Stride = stride;
        BytesPerPixel = bytesPerPixel;
        Format = format;
        Pixels = pixels[..(int)length];
    }

    public FrameReference Source { get; }
    public TimeSpan Elapsed { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public PixelFormat Format { get; }
    public ReadOnlyMemory<byte> Pixels { get; }

    internal int BytesPerPixel { get; }
}

public readonly record struct PixelBox(float Left, float Top, float Right, float Bottom)
{
    internal float Area => (Right - Left) * (Bottom - Top);

    internal float IntersectionOverUnion(PixelBox other)
    {
        float width = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left));
        float height = Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
        float intersection = width * height;
        return intersection / (Area + other.Area - intersection);
    }
}

public enum ObjectClass
{
    Person,
    Bicycle,
    Car,
    Motorcycle,
    Bus,
    Truck
}

public sealed record Detection(FrameReference Source, PixelBox Box, ObjectClass Class, float Score,
    string ModelVersion);

public interface IFrameDetector
{
    IReadOnlyList<Detection> Detect(VideoFrame frame, CancellationToken cancellationToken = default);
}
