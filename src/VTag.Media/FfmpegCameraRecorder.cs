using System.Globalization;
using System.Text.RegularExpressions;

namespace VTag.Media;

public sealed record CameraDevice(string Name, string InputName);
public sealed record CameraMode(string Resolution, string FrameRate, string? PixelFormat = null, string? Codec = null);
public sealed record CameraCaptureOptions(string Folder, int IntervalSeconds, CameraMode? Mode = null);
public sealed record CameraClip(string Path, DateTimeOffset Start);

/// <summary>The BGR24 buffer is valid only during the preview callback.</summary>
public delegate void CameraPreviewHandler(byte[] pixels, int width, int height);

public interface ICameraRecorder
{
    Task<CameraDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default);
    Task<CameraMode[]> ListModesAsync(CameraDevice device, CancellationToken cancellationToken = default);
    Task RecordAsync(CameraDevice device, CameraCaptureOptions options, Action<CameraClip> onClip,
        Action<DateTimeOffset> onStarted, CameraPreviewHandler onPreview, CancellationToken stop);
}

/// <summary>Records a DirectShow video input into independently playable MP4 files.</summary>
public sealed class FfmpegCameraRecorder(string ffmpeg = "ffmpeg") : ICameraRecorder
{
    public async Task<CameraDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        var devices = new List<CameraDevice>();
        int pendingVideo = -1;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var tool = ToolProcess.Start(ffmpeg, ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"],
            timeout.Token, line =>
            {
                var device = Regex.Match(line, """\] "(.+)" \((video|audio|none)\)$""");
                if (device.Success)
                {
                    pendingVideo = -1;
                    if (device.Groups[2].Value == "video")
                    {
                        string name = device.Groups[1].Value;
                        pendingVideo = devices.Count;
                        devices.Add(new(name, name));
                    }
                }
                else if (pendingVideo >= 0 && Regex.Match(line, """Alternative name "(.+)"$""") is { Success: true } alias)
                {
                    devices[pendingVideo] = devices[pendingVideo] with { InputName = alias.Groups[1].Value };
                    pendingVideo = -1;
                }
                return false;
            });
        try
        {
            await tool.WaitForExitAsync().ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return devices.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaException(MediaError.InputUnavailable, "카메라 목록을 불러오는 시간이 초과되었습니다.");
        }
    }

    public async Task<CameraMode[]> ListModesAsync(CameraDevice device, CancellationToken cancellationToken = default)
    {
        var modes = new List<CameraMode>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        await using var tool = ToolProcess.Start(ffmpeg,
            ["-hide_banner", "-list_options", "true", "-f", "dshow", "-i", $"video={device.InputName}"],
            timeout.Token, line =>
            {
                modes.AddRange(ParseModes(line));
                return false;
            });
        try
        {
            // DirectShow exits without recording after printing the device capabilities.
            await tool.WaitForExitAsync().ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return modes.Distinct().ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaException(MediaError.InputUnavailable, "카메라 모드를 확인하는 시간이 초과되었습니다.");
        }
    }

    internal static IEnumerable<CameraMode> ParseModes(string line)
    {
        var format = Regex.Match(line, """\b(pixel_format|vcodec)=(\w+)""");
        if (!format.Success)
            yield break;
        bool raw = format.Groups[1].Value == "pixel_format";
        string name = format.Groups[2].Value;
        // Use the advertised endpoints as complete tuples. Avoid inventing intermediate resolutions or rates.
        foreach (Match option in Regex.Matches(line, """\b(?:min|max) s=([1-9]\d*x[1-9]\d*) fps=([0-9]+(?:\.[0-9]+)?(?:/[1-9][0-9]*)?)(?=\s|$)"""))
        {
            string fps = option.Groups[2].Value;
            if (fps == "0")
                continue;
            yield return new CameraMode(option.Groups[1].Value, fps, raw ? name : null, raw ? null : name);
        }
    }

    public async Task RecordAsync(CameraDevice device, CameraCaptureOptions options, Action<CameraClip> onClip,
        Action<DateTimeOffset> onStarted, CameraPreviewHandler onPreview, CancellationToken stop)
    {
        var input = new List<string> { "-f", "dshow", "-rtbufsize", "128M" };
        if (options.Mode is { } mode)
        {
            input.AddRange(["-video_size", mode.Resolution, "-framerate", mode.FrameRate]);
            if (mode.PixelFormat is { } format)
                input.AddRange(["-pixel_format", format]);
            if (mode.Codec is { } codec)
                input.AddRange(["-c:v", codec]);
        }
        input.AddRange(["-i", $"video={device.InputName}"]);
        try
        {
            await RecordInputAsync(input, options, onClip, onStarted, onPreview, stop).ConfigureAwait(false);
        }
        catch (MediaException error) when (options.Mode is not null &&
            error.Message.Contains("Could not set video options", StringComparison.OrdinalIgnoreCase))
        {
            throw new MediaException(MediaError.UnsupportedStream,
                "카메라가 선택한 영상 모드를 열지 못했습니다. 영상 모드를 자동으로 바꾸거나 다른 조합을 선택하세요.", error);
        }
    }

    internal async Task RecordInputAsync(IReadOnlyList<string> input, CameraCaptureOptions options,
        Action<CameraClip> onClip, Action<DateTimeOffset> onStarted, CameraPreviewHandler onPreview, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (options.IntervalSeconds is < 5 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(options), "녹화 간격은 5~3600초여야 합니다.");

        string folder = Path.GetFullPath(options.Folder);
        Directory.CreateDirectory(folder);
        string prefix = $"clip-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        string interval = options.IntervalSeconds.ToString(CultureInfo.InvariantCulture);
        var firstFrame = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        const int previewWidth = 480;
        const int previewHeight = 270;
        int frameBytes = previewWidth * previewHeight * 3;
        string[] args = ["-hide_banner", "-loglevel", "info", "-nostats", .. input,
            "-map", "0:v:0", "-an", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-pix_fmt", "yuv420p",
            "-force_key_frames", $"expr:gte(t,n_forced*{interval})", "-f", "segment",
            "-segment_time", interval, "-reset_timestamps", "1",
            "-segment_list", "pipe:2", "-segment_list_type", "csv", $"{prefix}-%06d.mp4",
            "-map", "0:v:0", "-an", "-vf",
            $"fps=10,scale={previewWidth}:{previewHeight}:force_original_aspect_ratio=decrease,pad={previewWidth}:{previewHeight}:(ow-iw)/2:(oh-ih)/2,format=bgr24",
            "-c:v", "rawvideo", "-threads:v", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"];
        await using var tool = ToolProcess.Start(ffmpeg, args, CancellationToken.None, line =>
        {
            if (line.Contains($"Opening '{prefix}-000000.mp4' for writing", StringComparison.Ordinal))
            {
                var start = DateTimeOffset.UtcNow;
                if (firstFrame.TrySetResult(start))
                    onStarted(start);
            }
            // Completed segment rows share stderr with diagnostics so stdout can carry preview pixels.
            if (!line.StartsWith(prefix + "-", StringComparison.Ordinal))
                return false;
            var fields = line.Split(',');
            if (fields.Length == 3 && Path.GetFileName(fields[0]) == fields[0] &&
                decimal.TryParse(fields[1], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal seconds) &&
                firstFrame.Task.IsCompletedSuccessfully)
            {
                long offset = checked((long)(seconds * TimeSpan.TicksPerSecond));
                onClip(new(Path.Combine(folder, fields[0]), firstFrame.Task.Result.AddTicks(offset)));
                return true;
            }
            return false;
        }, redirectInput: true, workingDirectory: folder);

        using var ended = new CancellationTokenSource();
        Task<bool> stopping = StopWhenRequestedAsync(tool, firstFrame.Task, stop, ended.Token);
        bool startupTimedOut;
        try
        {
            byte[] pixels = new byte[frameBytes];
            while (await tool.Output.ReadAtLeastAsync(pixels, frameBytes, false).ConfigureAwait(false) == frameBytes)
                onPreview(pixels, previewWidth, previewHeight);

            await tool.EnsureSuccessAsync(MediaError.InputUnavailable).ConfigureAwait(false);
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            startupTimedOut = await stopping.ConfigureAwait(false);
        }
        if (startupTimedOut)
            throw new MediaException(MediaError.InputUnavailable, "15초 동안 카메라 영상이 들어오지 않았습니다.");
        if (!stop.IsCancellationRequested)
            throw new MediaException(MediaError.InputUnavailable, firstFrame.Task.IsCompleted
                ? "카메라 입력이 종료되었습니다."
                : "카메라에서 영상을 받지 못했습니다.");
    }

    private static async Task<bool> StopWhenRequestedAsync(ToolProcess tool, Task firstFrame, CancellationToken stop,
        CancellationToken ended)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, ended);
        bool timedOut = false;
        try
        {
            await firstFrame.WaitAsync(TimeSpan.FromSeconds(15), lifetime.Token).ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
        }
        catch (TimeoutException) { timedOut = true; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        if (!ended.IsCancellationRequested)
            await tool.RequestQuitAsync().ConfigureAwait(false);
        return timedOut;
    }
}
