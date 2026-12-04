using System.Diagnostics;
using VTag.Media;

internal static class ProxyProfile
{
    internal static async Task RunAsync(string? suppliedVideo)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("vtag-proxy-profile-");
        try
        {
            string original = suppliedVideo is null ? Path.Combine(root.FullName, "long-gop.mp4") : Path.GetFullPath(suppliedVideo);
            if (suppliedVideo is null)
                await FfmpegAsync(token, "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=12",
                    "-c:v", "libx264", "-threads", "2", "-g", "360", "-sc_threshold", "0", original);
            var media = new FfmpegVideoMedia();
            var source = await media.ProbeAsync("original", original, cancellationToken: token);
            if (source.StartPts is null || source.DurationSeconds is not > 0)
                throw new InvalidOperationException("The sample must have a finite duration and an initial frame.");

            var targets = Enumerable.Range(1, 8).Select(index => source.DurationSeconds.Value * index / 9).ToArray();
            await MeasureAsync(source);
            Console.WriteLine($"{(suppliedVideo is null ? "Synthetic" : "Local")} {source.Width}×{source.Height}, " +
                $"{source.Codec}, {source.DurationSeconds:F2}s; seek points: {targets.Length}.");
            foreach (int fps in new[] { 10, 15, 30 })
            {
                string path = Path.Combine(root.FullName, $"proxy-{fps}.mp4");
                var build = Stopwatch.StartNew();
                // Select original frames at the requested cadence. Preserve timestamps and never duplicate frames.
                string filter = FormattableString.Invariant(
                    $@"select=isnan(prev_selected_t)+gte(t-prev_selected_t+0.000001\,1/{fps}),scale=-2:360");
                await FfmpegAsync(token, "-protocol_whitelist", "file,pipe", "-copyts", "-start_at_zero",
                    "-i", original, "-map", $"0:{source.StreamIndex}", "-vf", filter,
                    "-an", "-c:v", "libx264", "-preset", "veryfast", "-threads", "2", "-crf", "23",
                    "-g", fps.ToString(System.Globalization.CultureInfo.InvariantCulture), "-bf", "0",
                    "-enc_time_base", "demux", "-fps_mode", "passthrough", path);
                build.Stop();
                var proxy = await media.ProbeAsync($"proxy-{fps}", path, cancellationToken: token);
                var directTimes = new List<double>();
                var proxyTimes = new List<double>();
                double maxDifference = 0;
                for (int round = 0; round < 3; round++)
                {
                    var direct = await MeasureAsync(source);
                    var compact = await MeasureAsync(proxy);
                    directTimes.Add(direct.Seconds);
                    proxyTimes.Add(compact.Seconds);
                    maxDifference = Math.Max(maxDifference, direct.Points.Zip(compact.Points)
                        .Max(pair => (double)Math.Abs(pair.First - pair.Second)));
                }
                double baseline = directTimes.Order().ElementAt(1), saved = proxyTimes.Order().ElementAt(1);
                double gain = baseline - saved;
                string breakEven = gain > 0 ? $"{Math.Ceiling(build.Elapsed.TotalSeconds / gain * targets.Length):F0} seeks" : "never";
                Console.WriteLine(FormattableString.Invariant(
                    $"{fps} fps cap: build {build.Elapsed.TotalSeconds:F3}s; bytes {source.FileLength} → {proxy.FileLength}; {targets.Length} seeks {baseline:F3}s → {saved:F3}s; max frame-time difference {maxDifference * 1000:F1}ms; break-even {breakEven}."));
            }

            async Task<(double Seconds, decimal[] Points)> MeasureAsync(VideoSource input)
            {
                long anchor = input.StartPts ?? throw new InvalidOperationException("Source PTS unavailable.");
                var positions = new List<decimal>();
                var timer = Stopwatch.StartNew();
                foreach (decimal offset in targets)
                {
                    var pts = anchor + (long)decimal.Ceiling(offset * input.TimeBase.Denominator / input.TimeBase.Numerator);
                    var decoded = await media.SeekAsync(input, pts, token) ??
                        throw new InvalidOperationException("A sample seek has no frame.");
                    positions.Add(input.TimeBase.ToSeconds(decoded.Reference.Pts - anchor));
                }
                return (timer.Elapsed.TotalSeconds, positions.ToArray());
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task FfmpegAsync(CancellationToken token, params string[] arguments)
    {
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string item in (string[])["-hide_banner", "-v", "error", "-nostdin", ..arguments])
            info.ArgumentList.Add(item);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException(await error);
        await error;
    }
}
