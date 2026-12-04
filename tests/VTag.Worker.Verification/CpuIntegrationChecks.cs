using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;
using VTag.Tracking;
using VTag.Worker;

internal static class CpuIntegrationChecks
{
    internal static async Task RunAsync(string root, Func<string, string, string, Task> runCrashChild)
    {
        string video = Path.Combine(root, "cpu-sample.mp4");
        await MakeVideoAsync(video);
        var recordedStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var offset = TimeSpan.FromHours(2);
        var start = recordedStart + offset;
        var requested = new TimeRange(start.AddSeconds(1.4), start.AddSeconds(78.75));
        var excluded = new TimeRange(start.AddSeconds(48.5), start.AddSeconds(54));
        var request = new CpuAnalysisRequest(video, Path.Combine(AppContext.BaseDirectory, "cpu-crossing.onnx"),
            "cpu-camera", recordedStart, requested, "synthetic-crossing-v1")
        {
            ClockVersion = "plus-two-hours",
            ClockOffset = offset,
            SegmentDuration = TimeSpan.FromSeconds(30),
            ExcludedRanges = [new TimeRange(excluded.Start, start.AddSeconds(51))],
            RecurringExclusions = [new RecurringExclusion(new TimeOnly(2, 0, 50), new TimeOnly(2, 0, 54))],
            ModelWidth = 32,
            ModelHeight = 32,
            Motion = new MotionOptions
            {
                DynamicInterval = TimeSpan.FromMilliseconds(500), StaticInterval = TimeSpan.FromMilliseconds(500)
            },
            Tracking = new TrackingOptions
            {
                LineRearmDistance = 5,
                Lines = [new CountingLine("gate", new ImagePoint(16, 0), new ImagePoint(16, 32))],
                Zones = [new InterestZone("yard", ZoneKind.Occupancy,
                    [new(18, 15), new(30, 15), new(30, 30), new(18, 30)])]
            }
        };
        var media = new FfmpegVideoMedia();
        var job = await CpuAnalysisJob.CreateAsync(media, request);
        Check(job.Segments.Count == 3 && job.Options.ExcludedRanges.SequenceEqual([excluded]),
            "Half-open requested range, recurring exclusion, and segment splitting");
        string database = Path.Combine(root, "cpu-continuous.db");
        var baseline = new ProjectStore(database);
        baseline.Enqueue(job);
        var cpuTimer = Stopwatch.StartNew();
        await RunWorkerAsync(baseline, media);
        cpuTimer.Stop();
        var detectionFilter = new ResultFilter(requested, ResultKind.Detection);
        var detections = baseline.ReadResults(detectionFilter).Select(item => item.Result).ToArray();
        var expectedTimes = Enumerable.Range(0, 168).Select(index => start.AddSeconds(index * .5))
            .Where(time => requested.Contains(time) && !excluded.Contains(time)).ToArray();
        Check(detections.Select(result => result.ProjectTime).Distinct().SequenceEqual(expectedTimes) &&
            detections.All(result => result.ProjectTime - result.RecordedTime == offset &&
                (decimal)result.Frame.Pts * result.Frame.Numerator / result.Frame.Denominator ==
                (decimal)(result.RecordedTime - recordedStart).Ticks / TimeSpan.TicksPerSecond),
            "Only target frames are analyzed and original source PTS survives clock correction");
        Check(detections.Length == expectedTimes.Length * 3 &&
            detections.Select(item => item.Score).Distinct().Order().SequenceEqual([.30, .65, .70]) &&
            baseline.ReadResults(detectionFilter with { MinimumScore = .70 }).Count() == expectedTimes.Length &&
            baseline.ReadResults(detectionFilter with { MinimumScore = .60 }).Count() == expectedTimes.Length * 2,
            "Inclusive 30%, 65%, and 70% score boundaries");
        var events = baseline.ReadResults(new ResultFilter(requested, ResultKind.Event)).ToArray();
        var crossing = events.Single(item => item.Result.EventKind == "Crossing");
        Check(crossing.Ordinal == 1 && crossing.Result.ProjectTime == start.AddSeconds(31.25) &&
            crossing.Result.Count == 1 && crossing.Result.RegionId == "gate",
            "One delayed crossing across a commit boundary and no inferred crossing across the excluded time");
        var disappearances = events.Where(item => item.Result.EventKind == "Disappearance").Select(item => item.Result).ToArray();
        Check(disappearances.Length == 6 && disappearances.All(item => item.ProjectTime - item.RecordedTime == offset &&
            (decimal)item.Frame.Pts * item.Frame.Numerator / item.Frame.Denominator ==
            (decimal)(item.RecordedTime - recordedStart).Ticks / TimeSpan.TicksPerSecond),
            "Closed tracks keep their original last-observed frames and time in the event feed");
        Check(events.Any(item => item.Result.Dwell is { Entry: not null, Exit: null }),
            "Closing tracking at the exclusion stores incomplete dwell");
        var appearances = baseline.ReadResults(new ResultFilter(requested, ResultKind.Appearance))
            .Select(item => item.Result).ToArray();
        Check(appearances.Length == 6 && appearances.All(item =>
            item.Appearance is { IsClosed: true } times && item.ProjectTime < times.ConfirmedAt &&
            times.ConfirmedAt <= times.LastObservedAt), "Each track keeps one appearance with first, confirmed, and last times");
        Check(appearances.Where(item => item.ObjectClass == "Person").Select(item => item.TrackId).Distinct().Count() == 2,
            "Tracks restart at the exclusion with new IDs");

        var expectedCaptures = ReadCaptures(baseline, job, appearances);
        Check(expectedCaptures.Length >= 6 && expectedCaptures.All(item => item.Width < 32 && item.Height < 32),
            "Cropped PNGs and exact source references are saved");
        var expectedResults = ReadResults(baseline, requested);
        var expectedCheckpoints = ReadCheckpoints(database);
        Check(expectedCheckpoints.Length == 3 && expectedCheckpoints.All(item => item.Length > 0),
            "Every completed segment has a tracking checkpoint");
        foreach (string phase in new[] { "before", "after" })
        {
            database = Path.Combine(root, $"cpu-{phase}.db");
            var recovered = new ProjectStore(database);
            recovered.Enqueue(job);
            await runCrashChild(database, phase, "cpu-crash");
            int committed = phase == "before" ? 1 : 2;
            Check(recovered.GetJobs().Single().CompletedSegments == committed &&
                recovered.ReadResults(new ResultFilter(requested, ResultKind.Event, EventKind: "Crossing")).Count() == committed - 1,
                "Forced termination exposes only committed CPU results");
            using var analyzer = new CpuSegmentAnalyzer(media);
            var observer = new ObservedAnalyzer(analyzer);
            await new AnalysisWorker(recovered, observer).RunUntilIdleAsync();
            Check(observer.Ordinals.SequenceEqual(Enumerable.Range(committed, 3 - committed)),
                "The worker starts at the first incomplete segment");
            Check(recovered.GetJobs().Single() is { State: JobState.Completed, CompletedSegments: 3 } progress &&
                progress.CheckpointTime == requested.End && progress.CompletedDuration == requested.Duration - excluded.Duration,
                "Completion uses target duration and the final checkpoint");
            Check(ReadResults(recovered, requested).SequenceEqual(expectedResults) &&
                ReadCheckpoints(database).SequenceEqual(expectedCheckpoints) &&
                ReadCaptures(recovered, job, appearances).SequenceEqual(expectedCaptures),
                "CPU results, counts, tracking checkpoints, and capture bytes match uninterrupted analysis");
        }
        Console.WriteLine($"PASS CPU MP4 to SQLite: {detections.Length} detections, {events.Length} events, " +
            $"{appearances.Length} appearances, {expectedCaptures.Length} PNGs, and process death before/after commit");

        await GpuIntegrationChecks.RunAsync(root, media, request, expectedResults, cpuTimer.Elapsed);
    }

    internal static async Task CrashAsync(string path, string phase)
    {
        var store = new ProjectStore(path);
        using var analyzer = new CpuSegmentAnalyzer(new FfmpegVideoMedia());
        using var workerLock = store.AcquireWorker();
        var first = store.ClaimNext()!;
        Check(first.Work.Ordinal == 0 && store.Commit(first, await analyzer.AnalyzeAsync(first.Work, default)),
            "CPU child commits the first segment");
        var next = store.ClaimNext()!;
        var output = await analyzer.AnalyzeAsync(next.Work, default);
        void Kill()
        {
            File.WriteAllText(path + ".marker", phase);
            Process.GetCurrentProcess().Kill();
            throw new InvalidOperationException("Could not terminate the CPU verification child.");
        }
        Check(next.Work.Ordinal == 1 && store.Commit(next, output, phase == "before" ? Kill : null),
            "CPU child reaches the second commit");
        Kill();
    }

    private static async Task RunWorkerAsync(ProjectStore store, FfmpegVideoMedia media)
    {
        using var analyzer = new CpuSegmentAnalyzer(media);
        await new AnalysisWorker(store, analyzer).RunUntilIdleAsync();
    }

    internal static (int Ordinal, AnalysisResult Result)[] ReadResults(ProjectStore store, TimeRange range) =>
        Enum.GetValues<ResultKind>().SelectMany(kind => store.ReadResults(new ResultFilter(range, kind, 0)))
            .Select(item => (item.Ordinal, item.Result)).ToArray();

    private static (CaptureReference Reference, string Hash, int Width, int Height)[] ReadCaptures(
        ProjectStore store, JobRequest job, IEnumerable<AnalysisResult> appearances) =>
        appearances.SelectMany(item => store.GetCaptures(job.JobId, item.TrackId!))
            .Select(capture =>
            {
                byte[] png = File.ReadAllBytes(capture.Path!);
                return (capture with { Path = null }, Convert.ToHexString(SHA256.HashData(png)),
                    BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)),
                    BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
            }).ToArray();

    private static string[] ReadCheckpoints(string path)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT hex(tracking) FROM segments ORDER BY ordinal";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result.ToArray();
    }

    private static async Task MakeVideoAsync(string path)
    {
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-v", "error", "-nostdin", "-f", "lavfi", "-i",
                     "color=black:s=32x32:r=2:d=84,format=gbrp,geq=r='if(between(T,31.5,51),255,0)':g=0:b=0",
                     "-c:v", "libx264rgb", "-crf", "0", "-g", "12", path })
            start.ArgumentList.Add(arg);
        using var ffmpeg = Process.Start(start)!;
        string error = await ffmpeg.StandardError.ReadToEndAsync();
        await ffmpeg.WaitForExitAsync();
        Check(ffmpeg.ExitCode == 0, error);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ObservedAnalyzer(CpuSegmentAnalyzer analyzer) : ISegmentAnalyzer
    {
        public List<int> Ordinals { get; } = [];

        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork work, CancellationToken cancellationToken)
        {
            Ordinals.Add(work.Ordinal);
            return analyzer.AnalyzeAsync(work, cancellationToken);
        }
    }
}
