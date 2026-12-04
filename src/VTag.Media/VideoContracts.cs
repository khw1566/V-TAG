namespace VTag.Media;

public readonly record struct VideoTimeBase
{
    [System.Text.Json.Serialization.JsonConstructor]
    public VideoTimeBase(int numerator, int denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        Numerator = numerator;
        Denominator = denominator;
    }

    public int Numerator { get; }
    public int Denominator { get; }

    public decimal ToSeconds(long pts) => (decimal)pts * Numerator / Denominator;
}

public readonly record struct FrameReference(
    string MediaId, int StreamIndex, long Pts, VideoTimeBase TimeBase);

public sealed record VideoSource(
    string MediaId,
    string Path,
    int StreamIndex,
    string Codec,
    string Container,
    int Width,
    int Height,
    VideoTimeBase TimeBase,
    long? StartPts,
    decimal? ContainerStartSeconds,
    decimal? DurationSeconds,
    string? CreationTimeTag,
    long FileLength,
    DateTime LastWriteTimeUtc);

public sealed class VideoFrame
{
    /// <summary>The caller transfers ownership of the packed BGR24 buffer.</summary>
    public VideoFrame(FrameReference reference, int width, int height, byte[] pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != checked(width * 3 * height))
            throw new ArgumentException("Expected packed BGR24 pixels.", nameof(pixels));

        Reference = reference;
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public FrameReference Reference { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 3;
    public ReadOnlyMemory<byte> Pixels { get; }
}

public sealed record VideoSnapshot(FrameReference Reference, ReadOnlyMemory<byte> Png);

public enum MediaError
{
    InputUnavailable,
    InputChanged,
    ToolUnavailable,
    InvalidMedia,
    UnsupportedStream,
    DecodeFailed,
    SnapshotFailed
}

public sealed class MediaException(MediaError error, string message, Exception? innerException = null)
    : IOException(message, innerException)
{
    public MediaError Error { get; } = error;
}

public interface IVideoMedia
{
    /// <summary>Probes a local file and checks that the selected video stream decodes a frame.</summary>
    Task<VideoSource> ProbeAsync(string mediaId, string path, int? streamIndex = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reads frames in source presentation order within [startPts, endPts).</summary>
    IAsyncEnumerable<VideoFrame> ReadFramesAsync(VideoSource source, long? startPts = null,
        long? endPts = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads frames like <see cref="ReadFramesAsync"/> but may drop frames that a consumer sampling every
    /// <paramref name="sampleInterval"/> does not need. For every k it keeps the first frame at or after
    /// first + k * interval, where first is the first returned frame. Frames keep their source PTS.
    /// </summary>
    IAsyncEnumerable<VideoFrame> ReadSampledFramesAsync(VideoSource source, long? startPts, long? endPts,
        TimeSpan sampleInterval, CancellationToken cancellationToken = default) =>
        ReadFramesAsync(source, startPts, endPts, cancellationToken);

    /// <summary>Returns the first frame at or after the requested source PTS, or null at EOF.</summary>
    Task<VideoFrame?> SeekAsync(VideoSource source, long targetPts,
        CancellationToken cancellationToken = default);

    /// <summary>Encodes the supplied source frame as a PNG and retains its reference.</summary>
    Task<VideoSnapshot> CreateSnapshotAsync(VideoFrame frame, CancellationToken cancellationToken = default);

    /// <summary>Returns a PNG only if the exact source frame is still available.</summary>
    Task<VideoSnapshot?> CreateSnapshotAsync(VideoSource source, FrameReference reference,
        CancellationToken cancellationToken = default);
}
