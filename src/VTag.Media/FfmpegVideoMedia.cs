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

    public async IAsyncEnumerable<VideoFrame> ReadFramesAsync(VideoSource source, long? startPts = null,
        long? endPts = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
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
            await using var frames = DecodeAsync(source, frameSize, seekSeconds, cancellationToken).GetAsyncEnumerator();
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

        await foreach (VideoFrame frame in DecodeAsync(source, frameSize, 0, cancellationToken).ConfigureAwait(false))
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

    public async Task<VideoSnapshot> CreateSnapshotAsync(VideoFrame frame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        string size = FormattableString.Invariant($"{frame.Width}x{frame.Height}");
        string[] arguments =
        [
            "-hide_banner", "-v", "error", "-nostdin", "-f", "rawvideo", "-pixel_format", "bgr24",
            "-video_size", size, "-i", "pipe:0", "-frames:v", "1", "-c:v", "png", "-threads", "1",
            "-f", "image2pipe", "pipe:1"
        ];

        byte[] png = await RunToolAsync(ffmpegPath, arguments, MediaError.SnapshotFailed,
            cancellationToken, frame.Pixels).ConfigureAwait(false);
        if (png.Length == 0)
            throw new MediaException(MediaError.SnapshotFailed, "FFmpeg returned an empty PNG.");

        return new VideoSnapshot(frame.Reference, png);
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

    private async IAsyncEnumerable<VideoFrame> DecodeAsync(VideoSource source, int frameSize, decimal seekSeconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<string> arguments =
        [
            "-hide_banner", "-nostdin", "-nostats", "-v", "info", "-xerror", "-copyts",
            "-err_detect", "explode", "-threads", "1", "-filter_threads", "1", "-noautorotate",
            "-protocol_whitelist", LocalProtocols, "-format_whitelist", InputFormats
        ];
        if (seekSeconds > 0)
            arguments.AddRange(["-ss", seekSeconds.ToString(CultureInfo.InvariantCulture), "-noaccurate_seek"]);
        arguments.AddRange([
            "-i", source.Path, "-map", $"0:{source.StreamIndex}", "-vf", "format=bgr24,showinfo=checksum=0",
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
