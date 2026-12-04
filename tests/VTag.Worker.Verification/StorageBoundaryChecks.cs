using VTag.Storage;
using VTag.Timeline;
using VTag.Worker;

internal static class StorageBoundaryChecks
{
    internal static async Task RunAsync(string root)
    {
        var path = Path.Combine(root, "boundary-and-slots.db");
        var store = new ProjectStore(path);
        var job = Job();
        var occurrence = job.Options.RequestedRange.Start.AddSeconds(59);
        store.Enqueue(job);
        using (store.AcquireWorker())
        {
            var first = store.ClaimNext()!;
            Check(store.Commit(first, Output(first.Work, occurrence)), "First segment commits");
            var initial = store.GetCaptures(job.JobId, "car").Single();
            Check(initial.Frame.Pts == 12 && Directory.GetFiles(path + ".captures").Length == 2,
                "Only the final candidate in each track's slot is written");
            Check(store.GetCaptures(job.JobId, "person").Single().Frame.Pts == 13,
                "Two tracks can use the same slot key");

        }

        await new AnalysisWorker(store, new Analyzer(work => Output(work, occurrence))).RunUntilIdleAsync();
        var eventFilter = new ResultFilter(job.Segments[0].ProjectRange, ResultKind.Event);
        var stored = store.ReadResults(eventFilter).Single();
        Check(stored.Ordinal == 1 && stored.Result.ProjectTime == occurrence && stored.Result.Frame.Pts == 59,
            "The event is queried at 59s with its original frame and is owned by the 60s segment");
        Check(!store.ReadResults(eventFilter with { Range = job.Segments[1].ProjectRange }).Any(),
            "An event does not appear at its commit segment's start time");
        Check(store.GetCaptures(job.JobId, "car").Single().Frame.Pts == 60 &&
            Directory.GetFiles(path + ".captures").Length == 2, "Replacing a slot preserves a single file for it");
        Check(store.GetJobs().Single().State == JobState.Completed, "Boundary case completes");

        var rejected = new ProjectStore(Path.Combine(root, "invalid-result.db"));
        var invalidRange = job with { Priority = 2 };
        var duplicate = job with { JobId = Guid.NewGuid(), Priority = 1, Options = job.Options with { RunId = "duplicate" } };
        var valid = job with { JobId = Guid.NewGuid(), Options = job.Options with { RunId = "valid" } };
        rejected.Enqueue(invalidRange);
        rejected.Enqueue(duplicate);
        rejected.Enqueue(valid);
        await new AnalysisWorker(rejected, new Analyzer(work =>
        {
            var result = Crossing(work, work.Input.ProjectRange.Start);
            if (work.JobId == invalidRange.JobId)
                return new SegmentOutput([result, result with { Key = "invalid", Kind = ResultKind.Detection,
                    ProjectTime = work.Input.ProjectRange.End }], [], ReadOnlyMemory<byte>.Empty);
            if (work.JobId == duplicate.JobId)
                return new SegmentOutput([result, result], [], ReadOnlyMemory<byte>.Empty);
            return Output(work, occurrence);
        })).RunUntilIdleAsync();
        foreach (var invalid in new[] { invalidRange, duplicate })
        {
            Check(rejected.GetJobs().Single(item => item.JobId == invalid.JobId) is { State: JobState.Paused, Reason: not null } &&
                rejected.GetSegments(invalid.JobId).All(segment => segment.State == SegmentState.Pending) &&
                !rejected.ReadResults(eventFilter with { RunId = invalid.Options.RunId }).Any(),
                "A rejected commit rolls back its results and leaves a resumable job");
        }
        Check(rejected.GetJobs().Single(item => item.JobId == valid.JobId).State == JobState.Completed &&
            rejected.ReadResults(eventFilter with { RunId = valid.Options.RunId }).Count() == 1,
            "The same worker completes the next valid job after both rejected commits");
        Console.WriteLine("PASS delayed event ownership, per-track slots, rejected commit isolation and queue continuation");
    }

    private static JobRequest Job()
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var all = new TimeRange(start, start.AddMinutes(2));
        var first = new TimeRange(start, start.AddMinutes(1));
        var second = new TimeRange(first.End, all.End);
        var stream = new MediaStream("camera-video", 0);
        return new JobRequest(Guid.NewGuid(), new RunOptions("run", "camera", "clock", "model", all, []),
            0, [new SegmentInput(stream, first, first), new SegmentInput(stream, second, second)]);
    }

    private static SegmentOutput Output(SegmentWork work, DateTimeOffset occurrence) => work.Ordinal == 0
        ? new SegmentOutput([], [Capture(work, "car", 11), Capture(work, "car", 12), Capture(work, "person", 13)], new byte[] { 1 })
        : new SegmentOutput([Crossing(work, occurrence)], [Capture(work, "car", 60)], new byte[] { 2 });

    private static AnalysisResult Crossing(SegmentWork work, DateTimeOffset time) =>
        new("crossing", ResultKind.Event, time, time, new FrameReference(work.Input.Stream, 59, 1, 1),
            "car", .9, EventKind: "crossing");

    private static CaptureDraft Capture(SegmentWork work, string track, long pts) =>
        new("representative", track, new FrameReference(work.Input.Stream, pts, 1, 1), new SourceBox(0, 0, 1, 1),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aNCcAAAAASUVORK5CYII="));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Analyzer(Func<SegmentWork, SegmentOutput> analyze) : ISegmentAnalyzer
    {
        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken) =>
            ValueTask.FromResult(analyze(segment));
    }
}
