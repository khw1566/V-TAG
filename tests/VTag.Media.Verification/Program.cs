using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VTag.Media;

if (args is ["--proxy-profile"] or ["--proxy-profile", _])
{
    await ProxyProfile.RunAsync(args.ElementAtOrDefault(1));
    return;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
CancellationToken ct = timeout.Token;
string ffmpeg = args.ElementAtOrDefault(0) ?? "ffmpeg";
string ffprobe = args.ElementAtOrDefault(1) ?? "ffprobe";
IVideoMedia media = new FfmpegVideoMedia(ffmpeg, ffprobe);
DirectoryInfo temp = Directory.CreateTempSubdirectory("vtag-media-");

try
{
    string mp4 = Path.Combine(temp.FullName, "합성 영상.mp4");
    await RunAsync(ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=96x64:rate=10:duration=7",
        "-vf", @"select=not(eq(mod(n\,5)\,2))*not(eq(mod(n\,7)\,4))",
        "-fps_mode", "vfr", "-c:v", "libx264", "-threads", "1", "-g", "10", "-bf", "2",
        "-video_track_timescale", "1000", "-output_ts_offset", "2",
        "-metadata", "creation_time=2026-12-01T14:59:59Z", mp4);

    VideoSource source = await media.ProbeAsync("mp4", mp4, cancellationToken: ct);
    Check(source is { Width: 96, Height: 64, Codec: "h264", StreamIndex: 0, StartPts: 2000 }
        && source.TimeBase == new VideoTimeBase(1, 1000)
        && source.DurationSeconds > 6 && source.CreationTimeTag?.StartsWith("2026-12-01T14:59:59") == true,
        "MP4 metadata");

    long[] expectedPts = Enumerable.Range(0, 70)
        .Where(n => n % 5 != 2 && n % 7 != 4)
        .Select(n => 2000L + n * 100)
        .ToArray();
    List<VideoFrame> frames = await CollectAsync(source);
    Check(frames.Select(f => f.Reference.Pts).SequenceEqual(expectedPts), "All VFR PTS values");
    Check(frames.All(f => f.Reference is { MediaId: "mp4", StreamIndex: 0 } &&
        f.Reference.TimeBase == source.TimeBase && f.Stride == 288 && f.Pixels.Length == 18432),
        "Frame references and packed BGR24");

    foreach (long target in new long[] { 1800, 2050, 3300, 5120, 6100, 7999, 8700, 8799, 10000 })
        EqualFrame(await media.SeekAsync(source, target, ct), frames.FirstOrDefault(f => f.Reference.Pts >= target));

    const long split = 5500;
    const long end = 7100;
    List<VideoFrame> left = await CollectAsync(source, 5150, split);
    List<VideoFrame> right = await CollectAsync(source, split, end);
    VideoFrame[] expectedRange = frames.Where(f => f.Reference.Pts >= 5150 && f.Reference.Pts < end).ToArray();
    Check(left.Concat(right).Select(f => f.Reference).SequenceEqual(expectedRange.Select(f => f.Reference)),
        "Half-open ranges and resumed references");
    foreach (var pair in left.Concat(right).Zip(expectedRange))
        EqualFrame(pair.First, pair.Second);
    Check((await CollectAsync(source, split, split)).Count == 0, "Empty range");

    foreach (var (from, to, milliseconds) in new (long?, long?, int)[]
             { (null, null, 250), (5150, 7100, 250), (3000, null, 300), (2050, 4000, 100) })
    {
        var sampled = new List<VideoFrame>();
        await foreach (VideoFrame frame in media.ReadSampledFramesAsync(source, from, to,
                           TimeSpan.FromMilliseconds(milliseconds), ct))
            sampled.Add(frame);
        VideoFrame[] range = frames.Where(f => (from is null || f.Reference.Pts >= from) &&
            (to is null || f.Reference.Pts < to)).ToArray();
        long first = range[0].Reference.Pts;
        var needed = new HashSet<long>();
        for (long edge = first; edge <= range[^1].Reference.Pts; edge += milliseconds)
            needed.Add(range.First(f => f.Reference.Pts >= edge).Reference.Pts);
        var kept = sampled.Select(f => f.Reference.Pts).ToHashSet();
        Check(sampled.Count < range.Length || milliseconds <= 100, $"Sampling drops frames at {milliseconds} ms");
        Check(needed.IsSubsetOf(kept) && sampled[0].Reference.Pts == first, $"Sampling keeps every cadence frame from {from}: kept {string.Join(",", kept)} needed {string.Join(",", needed)}");
        foreach (VideoFrame frame in sampled)
            EqualFrame(frame, range.Single(f => f.Reference.Pts == frame.Reference.Pts));
    }

    VideoFrame original = frames.First(f => f.Reference.Pts > 5000);
    VideoSnapshot snapshot = await media.CreateSnapshotAsync(source, original.Reference, ct)
        ?? throw new InvalidOperationException("Exact PNG lookup failed.");
    Check(snapshot.Reference == original.Reference, "Snapshot reference");
    string pngPath = Path.Combine(temp.FullName, "snapshot.png");
    await File.WriteAllBytesAsync(pngPath, snapshot.Png.ToArray(), ct);
    byte[] pngPixels = await RunAsync(ffmpeg, "-v", "error", "-i", pngPath, "-frames:v", "1",
        "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1");
    Check(pngPixels.AsSpan().SequenceEqual(original.Pixels.Span), "Lossless PNG pixel round trip");
    Check(await media.CreateSnapshotAsync(source, original.Reference with { Pts = original.Reference.Pts + 1 }, ct)
        is null, "A missing exact timestamp does not return the next frame");

    string mkv = Path.Combine(temp.FullName, "two streams.mkv");
    await RunAsync(ffmpeg, "-v", "error", "-i", mp4, "-i", mp4, "-map", "0:v", "-map", "1:v",
        "-c", "copy", mkv);
    VideoSource second = await media.ProbeAsync("mkv", mkv, 1, ct);
    List<VideoFrame> secondFrames = await CollectAsync(second);
    Check(secondFrames.Count == frames.Count && secondFrames.All(f => f.Reference.StreamIndex == 1),
        "MKV secondary video stream");
    EqualFrame(await media.SeekAsync(second, secondFrames[28].Reference.Pts, ct), secondFrames[28]);
    await ExpectErrorAsync(MediaError.UnsupportedStream,
        () => media.ProbeAsync("mkv", mkv, 10, ct));

    string invalid = Path.Combine(temp.FullName, "invalid.mp4");
    await File.WriteAllTextAsync(invalid, "not a video", ct);
    await ExpectErrorAsync(MediaError.InvalidMedia, () => media.ProbeAsync("invalid", invalid, cancellationToken: ct));
    await ExpectErrorAsync(MediaError.InputUnavailable,
        () => media.ProbeAsync("missing", invalid + ".missing", cancellationToken: ct));
    await ExpectErrorAsync(MediaError.ToolUnavailable,
        () => new FfmpegVideoMedia(ffmpeg, invalid + ".exe").ProbeAsync("missing-tool", mp4, cancellationToken: ct));

    string damaged = Path.Combine(temp.FullName, "damaged.mp4");
    byte[] damagedBytes = await File.ReadAllBytesAsync(mp4, ct);
    using (var packets = JsonDocument.Parse(await RunAsync(ffprobe, "-v", "error", "-select_streams", "v:0",
        "-show_entries", "packet=pos,size", "-of", "json", mp4)))
    {
        JsonElement packet = packets.RootElement.GetProperty("packets")[12];
        int pos = int.Parse(packet.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture);
        int size = int.Parse(packet.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
        damagedBytes.AsSpan(pos, size).Clear();
    }
    await File.WriteAllBytesAsync(damaged, damagedBytes, ct);
    VideoSource damagedSource = await media.ProbeAsync("damaged", damaged, cancellationToken: ct);
    await ExpectErrorAsync(MediaError.DecodeFailed, () => CollectAsync(damagedSource));

    using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
    await using (var enumerator = media.ReadFramesAsync(source, cancellationToken: stop.Token).GetAsyncEnumerator())
    {
        Check(await enumerator.MoveNextAsync(), "First frame before cancellation");
        await stop.CancelAsync();
        try
        {
            await enumerator.MoveNextAsync();
            throw new InvalidOperationException("Cancellation was ignored.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    File.SetLastWriteTimeUtc(mp4, source.LastWriteTimeUtc.AddSeconds(5));
    await ExpectErrorAsync(MediaError.InputChanged, () => media.SeekAsync(source, split, ct));
    File.Delete(mkv);
    await ExpectErrorAsync(MediaError.InputUnavailable, () => media.SeekAsync(second, 0, ct));
    Console.WriteLine("PASS: MP4/H.264 VFR, MKV stream selection, PTS seeking and segment resume, PNG, failure and cancellation.");
}
finally
{
    temp.Delete(recursive: true);
}

async Task<List<VideoFrame>> CollectAsync(VideoSource source, long? start = null, long? end = null)
{
    var result = new List<VideoFrame>();
    await foreach (VideoFrame frame in media.ReadFramesAsync(source, start, end, ct))
        result.Add(frame);
    return result;
}

static async Task ExpectErrorAsync(MediaError expected, Func<Task> operation)
{
    try
    {
        await operation();
    }
    catch (MediaException ex) when (ex.Error == expected)
    {
        return;
    }
    throw new InvalidOperationException($"Expected error: {expected}");
}

static void EqualFrame(VideoFrame? actual, VideoFrame? expected)
{
    Check(actual?.Reference == expected?.Reference, $"Seek reference at {expected?.Reference.Pts}");
    if (expected is not null)
        Check(actual!.Pixels.Span.SequenceEqual(expected.Pixels.Span), $"Seek pixels at {expected.Reference.Pts}");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

async Task<byte[]> RunAsync(string executable, params string[] arguments)
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
    };
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    using Process process = Process.Start(start)!;
    using var output = new MemoryStream();
    using var stop = ct.Register(() => { if (!process.HasExited) process.Kill(); });
    Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
    await process.StandardOutput.BaseStream.CopyToAsync(output, ct);
    await process.WaitForExitAsync(ct);
    string message = await stderr;
    Check(process.ExitCode == 0, $"{executable}: {message}");
    return output.ToArray();
}
