using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace VTag.Media;

public sealed partial class FfmpegVideoMedia(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    : IVideoMedia
{
    private const string LocalProtocols = "file,pipe";
    private const string InputFormats = "mov,matroska,webm";
    // Frame-threaded decoding; the analysis worker previously decoded on one core.
    private static readonly string DecodeThreads =
        Math.Clamp(Environment.ProcessorCount / 2, 1, 4).ToString(CultureInfo.InvariantCulture);
    private static readonly Regex TimeBaseLog = new(@"config in time_base:\s*(\d+)/(\d+)");
    private static readonly Regex FrameLog = new(
        @"\bn:\s*\d+\s+pts:\s*(-?\d+)\s+pts_time:.*?\bfmt:bgr24\s+.*?\bs:(\d+)x(\d+)\b");

    public async Task<VideoSource> ProbeAsync(string mediaId, string path, int? streamIndex = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaId);
        path = Path.GetFullPath(path);
        var stamp = ReadFileStamp(path);
        string[] arguments =
        [
            "-v", "error", "-protocol_whitelist", LocalProtocols, "-format_whitelist", InputFormats,
            "-show_format", "-show_streams", "-of", "json", "-i", path
        ];
        byte[] json = await RunToolAsync(ffprobePath, arguments, MediaError.InvalidMedia, cancellationToken).ConfigureAwait(false);
        VideoSource source = ParseProbe(json, mediaId, path, streamIndex, stamp);
        await using var frames = ReadFramesAsync(source, cancellationToken: cancellationToken).GetAsyncEnumerator();
        if (!await frames.MoveNextAsync().ConfigureAwait(false))
            throw new MediaException(MediaError.InvalidMedia, "The video stream contains no decodable frames.");

        return source with { StartPts = source.StartPts ?? frames.Current.Reference.Pts };
    }

    public IAsyncEnumerable<VideoFrame> ReadFramesAsync(VideoSource source, long? startPts = null,
        long? endPts = null, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(source, startPts, endPts, null, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<VideoFrame> ReadSampledFramesAsync(VideoSource source, long? startPts, long? endPts,
        TimeSpan sampleInterval, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleInterval, TimeSpan.Zero);
        return ReadCoreAsync(source, startPts, endPts, SampleFilter(source, startPts, sampleInterval), cancellationToken);
    }

    private async IAsyncEnumerable<VideoFrame> ReadCoreAsync(VideoSource source, long? startPts, long? endPts,
        string? sampleFilter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        if (startPts > endPts)
            throw new ArgumentException("The start PTS must precede or equal the end PTS.", nameof(startPts));
        if (startPts.HasValue && startPts == endPts)
            yield break;

        if (ReadFileStamp(source.Path) != (source.FileLength, source.LastWriteTimeUtc))
            throw new MediaException(MediaError.InputChanged, "The input file has changed since registration.");

        int frameSize = GetFrameSize(source.Width, source.Height);
        // Seek relative to the container start. Round down before filtering on exact source PTS.
        decimal seekSeconds = startPts is { } start && source.ContainerStartSeconds is { } origin
            ? decimal.Floor(source.TimeBase.ToSeconds(start) - origin) : 0;

        // If the demuxer lands after the requested boundary, retry from the beginning.
        if (seekSeconds > 0)
        {
            await using var frames = DecodeAsync(source, frameSize, seekSeconds, sampleFilter, cancellationToken).GetAsyncEnumerator();
            if (await frames.MoveNextAsync().ConfigureAwait(false) && frames.Current.Reference.Pts <= startPts)
            {
                do
                {
                    long pts = frames.Current.Reference.Pts;
                    if (pts >= endPts)
                        yield break;
                    if (pts >= startPts)
                        yield return frames.Current;
                } while (await frames.MoveNextAsync().ConfigureAwait(false));
                yield break;
            }
        }

        await foreach (VideoFrame frame in DecodeAsync(source, frameSize, 0, sampleFilter, cancellationToken).ConfigureAwait(false))
        {
            long pts = frame.Reference.Pts;
            if (pts >= endPts)
                yield break;
            if (!(pts < startPts))
                yield return frame;
        }
    }

    public async Task<VideoFrame?> SeekAsync(VideoSource source, long targetPts,
        CancellationToken cancellationToken = default)
    {
        await foreach (VideoFrame frame in ReadFramesAsync(source, targetPts, cancellationToken: cancellationToken).ConfigureAwait(false))
            return frame;

        return null;
    }

    public Task<VideoSnapshot> CreateSnapshotAsync(VideoFrame frame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        // Encode in process: starting FFmpeg for each capture dominated analysis time.
        byte[] png = PngEncoder.EncodeBgr24(frame.Pixels.Span, frame.Width, frame.Height, frame.Stride);
        return Task.FromResult(new VideoSnapshot(frame.Reference, png));
    }

    public async Task<VideoSnapshot?> CreateSnapshotAsync(VideoSource source, FrameReference reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (reference.MediaId != source.MediaId || reference.StreamIndex != source.StreamIndex ||
            reference.TimeBase != source.TimeBase)
            throw new ArgumentException("The frame reference does not belong to this source.", nameof(reference));

        VideoFrame? frame = await SeekAsync(source, reference.Pts, cancellationToken).ConfigureAwait(false);
        if (frame is null || frame.Reference != reference)
            return null;

        return await CreateSnapshotAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a select filter that keeps, for every k, the first frame at or after
    /// anchor + k * interval, where the anchor is the first frame at or after <paramref name="startPts"/>.
    /// The first decoded frame always passes so that the caller can verify where the demuxer landed.
    /// A frame within two 100 ns ticks of a cadence edge is kept together with the next frame, so a
    /// consumer that floors times to ticks always finds the frame it samples.
    /// </summary>
    private static string SampleFilter(VideoSource source, long? startPts, TimeSpan interval)
    {
        // position = (pts - anchor) * num * 1e7 / (den * intervalTicks), in cadence intervals
        string numerator = ((long)source.TimeBase.Numerator * TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture);
        string denominator = ((long)source.TimeBase.Denominator * interval.Ticks).ToString(CultureInfo.InvariantCulture);
        string epsilon = (2.0 / interval.Ticks).ToString("0.0###################", CultureInfo.InvariantCulture);
        string position = $"(pts-ld(1))*{numerator}/{denominator}";
        // var0: anchored, var1: anchor PTS, var2: last cadence interval known to be sampled.
        string sampled = $"if(ld(0),if(gt(floor({position}+{epsilon}),ld(2)),1+0*st(2,floor({position}-{epsilon})),0)," +
            "1+0*st(0,1)+0*st(1,pts)+0*st(2,0))";
        string expression = startPts is { } start
            ? $"if(lt(pts,{start.ToString(CultureInfo.InvariantCulture)}),eq(n,0),{sampled})"
            : sampled;
        return $"select='{expression}',";
    }

    private async IAsyncEnumerable<VideoFrame> DecodeAsync(VideoSource source, int frameSize, decimal seekSeconds,
        string? sampleFilter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<string> arguments =
        [
            "-hide_banner", "-nostdin", "-nostats", "-v", "info", "-xerror", "-copyts",
            "-err_detect", "explode", "-threads", DecodeThreads, "-filter_threads", "1", "-noautorotate",
            "-protocol_whitelist", LocalProtocols, "-format_whitelist", InputFormats
        ];
        if (seekSeconds > 0)
            arguments.AddRange(["-ss", seekSeconds.ToString(CultureInfo.InvariantCulture), "-noaccurate_seek"]);
        arguments.AddRange([
            "-i", source.Path, "-map", $"0:{source.StreamIndex}", "-vf", sampleFilter + "format=bgr24,showinfo=checksum=0",
            "-fps_mode", "passthrough", "-noautoscale", "-c:v", "rawvideo", "-threads", "1",
            "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1"
        ]);

        var metadata = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
        await using var tool = ToolProcess.Start(ffmpegPath, arguments, cancellationToken, line =>
        {
            if (!line.StartsWith("[Parsed_showinfo_", StringComparison.Ordinal))
                return false;

            if (line.Contains("config in time_base:", StringComparison.Ordinal) ||
                line.Contains(" pts:", StringComparison.Ordinal))
                metadata.Writer.TryWrite(line);
            return true;
        });
        _ = CompleteMetadataAsync(tool.LogCompletion, metadata.Writer);

        bool hasTimeBase = false;
        long? previousPts = null;
        await foreach (string line in metadata.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Match configuration = TimeBaseLog.Match(line);
            if (configuration.Success)
            {
                hasTimeBase = int.TryParse(configuration.Groups[1].Value, out int numerator)
                    && int.TryParse(configuration.Groups[2].Value, out int denominator)
                    && (long)numerator * source.TimeBase.Denominator == (long)denominator * source.TimeBase.Numerator
                    && numerator > 0 && denominator > 0;
                if (!hasTimeBase)
                    throw new MediaException(MediaError.DecodeFailed, "FFmpeg changed the source time base.");
                continue;
            }

            Match info = FrameLog.Match(line);
            if (!hasTimeBase || !info.Success || !long.TryParse(info.Groups[1].Value, out long pts) ||
                !int.TryParse(info.Groups[2].Value, out int width) ||
                !int.TryParse(info.Groups[3].Value, out int height) || width != source.Width ||
                height != source.Height || pts <= previousPts)
                throw new MediaException(MediaError.DecodeFailed, "Unexpected frame timestamps, dimensions or pixel format.");

            byte[] pixels = GC.AllocateUninitializedArray<byte>(frameSize);
            try
            {
                await tool.Output.ReadExactlyAsync(pixels, cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException ex)
            {
                await tool.EnsureSuccessAsync(MediaError.DecodeFailed).ConfigureAwait(false);
                throw new MediaException(MediaError.DecodeFailed, "The decoded frame was incomplete.", ex);
            }
            catch (IOException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new MediaException(MediaError.DecodeFailed, "Cannot read the decoded frame.", ex);
            }

            cancellationToken.ThrowIfCancellationRequested();
            previousPts = pts;
            yield return new VideoFrame(new FrameReference(source.MediaId, source.StreamIndex, pts, source.TimeBase),
                width, height, pixels);
        }

        // A byte without showinfo metadata cannot be associated with a source frame.
        if (await tool.Output.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            throw new MediaException(MediaError.DecodeFailed, "Decoded pixels have no source timestamp.");
        await tool.EnsureSuccessAsync(MediaError.DecodeFailed).ConfigureAwait(false);
    }

    private static async Task CompleteMetadataAsync(Task logs, ChannelWriter<string> writer)
    {
        try
        {
            await logs.ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static async Task<byte[]> RunToolAsync(string executable, IEnumerable<string> arguments, MediaError error,
        CancellationToken cancellationToken, ReadOnlyMemory<byte>? input = null)
    {
        await using var tool = ToolProcess.Start(executable, arguments, cancellationToken, redirectInput: input.HasValue);
        using var output = new MemoryStream();
        Task read = tool.Output.CopyToAsync(output, cancellationToken);
        IOException? writeError = null;
        if (input is { } data)
        {
            try
            {
                using Stream pipe = tool.Input;
                await pipe.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                writeError = ex;
            }
        }
        try
        {
            await read.ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new MediaException(error, "FFmpeg tool I/O failed.", ex);
        }

        await tool.EnsureSuccessAsync(error).ConfigureAwait(false);
        if (writeError is not null)
            throw new MediaException(error, "Could not supply pixels to FFmpeg.", writeError);
        return output.ToArray();
    }

    private static (long Length, DateTime LastWriteTimeUtc) ReadFileStamp(string path)
    {
        try
        {
            using FileStream file = File.OpenRead(path);
            return (file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MediaException(MediaError.InputUnavailable, $"Cannot read the input file: {path}", ex);
        }
    }

    private static int GetFrameSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 3)
            throw new MediaException(MediaError.UnsupportedStream, "The video frame dimensions cannot be represented.");

        return width * height * 3;
    }
}
