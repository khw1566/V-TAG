using System.Diagnostics;
using Microsoft.Data.Sqlite;
using VTag.Storage;
using VTag.Timeline;
using VTag.Worker;
using Tracking = VTag.Tracking;

if (args is ["multi-crash", var multiPath, var multiPhase])
{
    MultiDeviceChecks.Crash(multiPath, multiPhase);
    throw new InvalidOperationException("The multi-device crash child survived.");
}

if (args is ["detail-crash", var detailPath, var detailPhase])
{
    await DetailChecks.CrashAsync(detailPath, detailPhase);
    throw new InvalidOperationException("The detail crash child survived.");
}

if (args is ["cpu-crash", var cpuChildPath, var cpuPhase])
{
    await CpuIntegrationChecks.CrashAsync(cpuChildPath, cpuPhase);
    throw new InvalidOperationException("The CPU crash child survived.");
}

if (args is ["crash", var childPath, var phase])
{
    CrashChild(childPath, phase);
    throw new InvalidOperationException("The crash child survived.");
}

var root = Path.Combine(Path.GetTempPath(), "VTag-worker-verification", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    if (args is ["--soak"])
    {
        await MultiDeviceChecks.SoakAsync(root, RunCrashChild);
        return;
    }
    await VerifyCrashRecovery(root);
    await VerifyBoundaryRecovery(root);
    await VerifyCaptureMigration(root);
    await VerifyQueue(root);
    await VerifyFailureStates(root);
    await VerifyCaptureLimit(root);
    await VerifyCaptureRetention(root);
    await StorageBoundaryChecks.RunAsync(root);
    await CpuIntegrationChecks.RunAsync(root, RunCrashChild);
    await DetailChecks.VerifyAsync(root, RunCrashChild);
    await MultiDeviceChecks.VerifyAsync(root);
}
finally
{
    Directory.Delete(root, recursive: true);
}

static async Task VerifyCrashRecovery(string root)
{
    var baseline = new ProjectStore(Path.Combine(root, "continuous.db"));
    var job = CreateJob("main", count: 3);
    baseline.Enqueue(job);
    await new AnalysisWorker(baseline, new FakeAnalyzer()).RunUntilIdleAsync();
    var expected = ReadEvents(baseline, job);
    Require(expected.Length == 3, "Continuous baseline event count");

    foreach (var phase in new[] { "before", "after" })
    {
        var path = Path.Combine(root, phase + ".db");
        var store = new ProjectStore(path);
        store.Enqueue(job);
        await RunCrashChild(path, phase);

        var firstWasCommitted = phase == "after";
        var committedCount = firstWasCommitted ? 1 : 0;
        Require(store.GetJobs().Single().CompletedSegments == committedCount, "Atomic completion survives process death");
        Require(ReadEvents(store, job).Length == committedCount, "No partial result is visible");
        Require(store.GetCaptures(job.JobId, "track-1").Count == committedCount, "No partial capture reference is visible");
        Require(Directory.GetFiles(path + ".captures", "*.png").Length == 1, "Child published a capture before exiting");
        var analyzer = new FakeAnalyzer();
        await new AnalysisWorker(new ProjectStore(path), analyzer).RunUntilIdleAsync();
        Require(analyzer.Calls.Select(work => work.Ordinal).SequenceEqual(Enumerable.Range(committedCount, 3 - committedCount)),
            "Recovery starts at the first uncommitted segment");
        Require(ReadEvents(store, job).SequenceEqual(expected), "Resumed events and tracking match uninterrupted execution");
        Require(store.GetJobs().Single().CheckpointTime == job.Options.RequestedRange.End, "Final checkpoint time");
        Require(store.GetJobs().Single().State == JobState.Completed, "Final job status");
        Require(store.GetCaptures(job.JobId, "track-1").Count == 3, "Exactly one capture reference per segment");
        Require(Directory.GetFiles(path + ".captures", "*.png").Length == 3, "Recovery removes orphaned capture");
        var filter = new ResultFilter(job.Options.RequestedRange, ResultKind.Detection,
            CameraId: job.Options.CameraId, ClockVersion: job.Options.ClockVersion);
        Require(store.ReadResults(filter with { MinimumScore = .70 }).Count() == 0, "70% display filter");
        Require(store.ReadResults(filter with { MinimumScore = .60 }).Count() == 3, "60% display filter");
        Require(store.ReadResults(filter with { MinimumScore = 0 }).Count() == 6, "30% storage floor and inclusive boundary");
    }
    Console.WriteLine("PASS process termination before and after commit, checkpoints, captures, score filters");
}

static void CrashChild(string path, string phase)
{
    bool boundary = phase.StartsWith("boundary-", StringComparison.Ordinal);
    var store = new ProjectStore(path, captureByteLimit: boundary ? BoundaryAnalyzer.Png.Length * 3 : long.MaxValue);
    using var worker = store.AcquireWorker();
    var claim = store.ClaimNext()!;
    var output = boundary
        ? BoundaryAnalyzer.Output(claim.Work)
        : FakeAnalyzer.Output(claim.Work);
    void Kill()
    {
        File.WriteAllText(path + ".marker", phase);
        Process.GetCurrentProcess().Kill();
        throw new InvalidOperationException("Could not terminate the verification child.");
    }
    Require(store.Commit(claim, output, phase.EndsWith("before", StringComparison.Ordinal) ? Kill : null), "Child claim commit");
    Require(!store.Commit(claim, output), "Repeat commit is a no-op");
    Kill();
}

static async Task RunCrashChild(string path, string phase, string command = "crash")
{
    var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        startInfo.ArgumentList.Add(typeof(FakeAnalyzer).Assembly.Location);
    foreach (var arg in new[] { command, path, phase })
        startInfo.ArgumentList.Add(arg);
    using var process = Process.Start(startInfo)!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await process.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException)
    {
        process.Kill();
        await process.WaitForExitAsync();
        throw;
    }
    Require(process.ExitCode != 0 && File.ReadAllText(path + ".marker") == phase, "Child reached requested commit phase");
}

static async Task VerifyBoundaryRecovery(string root)
{
    var job = CreateJob("boundary", 3);
    var adjacentStream = new MediaStream("boundary-adjacent", 0);
    job = job with { Segments = [job.Segments[0], job.Segments[1] with { Stream = adjacentStream },
        job.Segments[2] with { Stream = adjacentStream }] };
    var baseline = new ProjectStore(Path.Combine(root, "boundary-baseline.db"));
    baseline.Enqueue(job);
    var baselineAnalyzer = new BoundaryAnalyzer();
    await new AnalysisWorker(baseline, baselineAnalyzer).RunUntilIdleAsync();
    var expected = ReadEvents(baseline, job).Single();
    Require(expected.ProjectTime == job.Segments[0].ProjectRange.End.AddMilliseconds(-500)
        && expected.Frame.Pts == 59_000 && expected.Frame.Stream == job.Segments[0].Stream,
        "Crossing retains interpolated time and nearest original frame in the preceding segment");
    var firstRange = new ResultFilter(job.Segments[0].ProjectRange, ResultKind.Event);
    Require(baseline.ReadResults(firstRange).Single().Ordinal == 1
        && !baseline.ReadResults(firstRange with { Range = job.Segments[1].ProjectRange }).Any(),
        "Readers use the event time while visibility follows its commit segment");
    var expectedCaptures = baseline.GetCaptures(job.JobId, "track-1").OrderBy(item => item.Key).ToArray();
    Require(expectedCaptures.Select(item => item.Frame.Pts).SequenceEqual(new long[] { 58_000, 61_000, 60_000 }),
        "Capture replacement leaves the three expected slots");

    foreach (var phase in new[] { "boundary-before", "boundary-after" })
    {
        var path = Path.Combine(root, phase + ".db");
        var store = new ProjectStore(path, captureByteLimit: BoundaryAnalyzer.Png.Length * 3);
        store.Enqueue(job);
        using (store.AcquireWorker())
        {
            var first = store.ClaimNext()!;
            Require(store.Commit(first, BoundaryAnalyzer.Output(first.Work)), "Commit first half of crossing");
            var second = store.ClaimNext()!;
            RequireRejected(() => store.Commit(second, new SegmentOutput([expected with
                { Kind = ResultKind.Detection }], [], new byte[] { 0 })), "Reject backdated detection in a continuous range");
            RequireRejected(() => store.Commit(second, new SegmentOutput([expected with
                { ProjectTime = second.Work.Input.ProjectRange.End }], [], new byte[] { 0 })), "Reject future event");
            store.Release(second, SegmentFailure.Retry, null);
        }
        string oldPath = store.GetCaptures(job.JobId, "track-1").Single(item => item.Key == "slot-1").Path!;
        await RunCrashChild(path, phase);
        bool committed = phase == "boundary-after";
        Require(store.GetJobs().Single().CompletedSegments == (committed ? 2 : 1), "Boundary commit is atomic");
        Require(ReadEvents(store, job).Length == (committed ? 1 : 0), "Delayed event is only visible after commit");
        var slot = store.GetCaptures(job.JobId, "track-1").Single(item => item.Key == "slot-1");
        Require(slot.Frame.Pts == (committed ? 61_000 : 59_000) && slot.Path is not null && File.Exists(slot.Path),
            "Reader sees a capture file corresponding to the committed slot");
        Require(File.Exists(oldPath) == !committed, "Old file is retained until commit");
        var resumed = new BoundaryAnalyzer();
        await new AnalysisWorker(store, resumed).RunUntilIdleAsync();
        Require(resumed.Calls.Select(work => work.Ordinal).SequenceEqual(committed ? new[] { 2 } : new[] { 1, 2 }),
            "Restart skips completed segment");
        Require(resumed.Calls.Last().TrackingState!.Value.Span.SequenceEqual(baselineAnalyzer.Calls.Last().TrackingState!.Value.Span),
            "Resumed checkpoint matches the continuous run");
        Require(ReadEvents(store, job).SequenceEqual(new[] { expected }), "Boundary event is present exactly once");
        var actual = store.GetCaptures(job.JobId, "track-1").OrderBy(item => item.Key).ToArray();
        Require(actual.Select(item => item with { Path = null }).SequenceEqual(
            expectedCaptures.Select(item => item with { Path = null })), "Three slot references match the continuous run");
        Require(actual.All(item => item.Path is not null) && Directory.GetFiles(path + ".captures", "*.png").Length == 3,
            "Retry recovers orphan files and leaves three images under the byte limit");
    }

    var gapJob = CreateJob("boundary-gap", 3);
    gapJob = gapJob with { Segments = [gapJob.Segments[0], gapJob.Segments[2]] };
    var gapStore = new ProjectStore(Path.Combine(root, "boundary-gap.db"));
    gapStore.Enqueue(gapJob);
    using (gapStore.AcquireWorker())
    {
        var first = gapStore.ClaimNext()!;
        Require(gapStore.Commit(first, BoundaryAnalyzer.Output(first.Work)), "Commit before gap");
        var after = gapStore.ClaimNext()!;
        Require(!after.Work.TrackingState.HasValue && after.Work.TrackingStateBeforeGap.HasValue, "Preserve IDs across a gap");
        RequireRejected(() => gapStore.Commit(after, new SegmentOutput([expected], [], new byte[] { 0 })),
            "Reject delayed event across a gap");
    }
    Console.WriteLine("PASS cross-segment event, transactional capture replacement, crash recovery and gap validation");
}

static async Task VerifyCaptureMigration(string root)
{
    var path = Path.Combine(root, "capture-migration.db");
    var job = CreateJob("capture-migration", 2);
    var store = new ProjectStore(path);
    store.Enqueue(job);
    await new AnalysisWorker(store, new FakeAnalyzer()).RunUntilIdleAsync();
    var originals = store.GetCaptures(job.JobId, "track-1");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE captures RENAME TO capture_slots_v2;
            CREATE TABLE captures AS SELECT * FROM capture_slots_v2;
            DROP TABLE capture_slots_v2;
            DROP TABLE detail_work;
            DROP TABLE detail_reviews;
            ALTER TABLE jobs DROP COLUMN detail_paused;
            ALTER TABLE segments DROP COLUMN inference_device;
            PRAGMA user_version = 1;
            INSERT INTO captures(job_id, ordinal, capture_key, track_id, file_name, byte_length, payload)
            SELECT job_id, 1, capture_key, track_id, NULL, 0, payload FROM captures WHERE ordinal = 0;
            """;
        command.ExecuteNonQuery();
    }
    store = new ProjectStore(path);
    Require(store.GetCaptures(job.JobId, "track-1").SequenceEqual(originals),
        "Version 1 migration retains the usable file for a duplicate capture slot");
    Require(store.GetSegments(job.JobId).All(segment => segment.Device is null),
        "Legacy segments keep an unknown inference device");
    Console.WriteLine("PASS legacy capture slot and inference device migration");
}

static void RequireRejected(Action action, string message)
{
    try
    {
        action();
    }
    catch (ArgumentException)
    {
        return;
    }
    throw new InvalidOperationException(message);
}

static async Task VerifyQueue(string root)
{
    var path = Path.Combine(root, "queue.db");
    var store = new ProjectStore(path);
    var first = CreateJob("first", count: 3);
    var second = CreateJob("second");
    var third = CreateJob("third");
    store.Enqueue(first);
    store.Enqueue(second);
    store.Enqueue(third);
    var analyzer = new FakeAnalyzer(work =>
    {
        if (work.JobId == first.JobId && work.Ordinal == 0)
            Require(store.SetPriority(third.JobId, 10), "Raise priority during analysis");
        if (work.JobId == first.JobId && work.Ordinal == 1)
        {
            Require(store.Pause(first.JobId), "Pause a running job at its boundary");
            Require(store.GetJobs().Single(job => job.JobId == first.JobId).PauseRequested, "Pause request persisted");
        }
        if (work.JobId == third.JobId)
            Require(store.GetJobs().Single(job => job.JobId == first.JobId).CompletedSegments == 1,
                "Priority switch occurs after segment commit");
    });
    await new AnalysisWorker(store, analyzer).RunUntilIdleAsync();
    Require(analyzer.Calls.Select(work => work.JobId).SequenceEqual(new[] { first.JobId, third.JobId, first.JobId, second.JobId }),
        "Equal priorities use insertion order, then raised priority takes effect");
    var reopened = new ProjectStore(path);
    var paused = reopened.GetJobs().Single(job => job.JobId == first.JobId);
    Require(paused.State == JobState.Paused && paused.CompletedDuration == TimeSpan.FromMinutes(2) &&
        paused.TargetDuration == TimeSpan.FromMinutes(3), "Pause and progress restored");
    Require(reopened.GetJobs().First().JobId == third.JobId, "Priority restored");
    Require(reopened.Resume(first.JobId), "Resume paused job");
    var resumed = new FakeAnalyzer();
    await new AnalysisWorker(reopened, resumed).RunUntilIdleAsync();
    Require(resumed.Calls.Single().Ordinal == 2 && resumed.Calls.Single().TrackingState.HasValue, "Paused job resumes with checkpoint");
    Console.WriteLine("PASS priority, insertion order, pause, persisted progress, resume");
}

static async Task VerifyFailureStates(string root)
{
    var store = new ProjectStore(Path.Combine(root, "failures.db"));
    var job = CreateJob("failures", count: 3);
    store.Enqueue(job);
    await new AnalysisWorker(store, new FakeAnalyzer(_ =>
        throw new AnalysisFailureException(AnalysisFailureKind.InputUnavailable, "Missing sample"))).RunUntilIdleAsync();
    Require(store.GetJobs().Single().State == JobState.WaitingForInput, "Missing input status");
    Require(store.Resume(job.JobId), "Input returned");
    await new AnalysisWorker(store, new FakeAnalyzer(_ =>
        throw new AnalysisFailureException(AnalysisFailureKind.StorageFull, "Simulated full disk"))).RunUntilIdleAsync();
    Require(store.GetJobs().Single().State == JobState.Paused && ReadEvents(store, job).Length == 0,
        "Storage error pauses without publishing results");
    Require(store.Resume(job.JobId), "Space returned");
    var analyzer = new FakeAnalyzer(work =>
    {
        if (work.Ordinal == 1)
            throw new AnalysisFailureException(AnalysisFailureKind.Temporary, "Unreadable sample");
        if (work.Ordinal == 2)
            Require(!work.TrackingState.HasValue && work.TrackingStateBeforeGap.HasValue,
                "Failed segment breaks continuity and retains the earlier ID state");
    });
    await new AnalysisWorker(store, analyzer, maximumAttempts: 2).RunUntilIdleAsync();
    Require(analyzer.Calls.Select(work => work.Ordinal).SequenceEqual(new[] { 0, 1, 1, 2 }), "Bounded retry");
    Require(store.GetJobs().Single().State == JobState.CompletedWithGaps, "Gap status");
    Require(store.GetSegments(job.JobId).Select(segment => segment.State).SequenceEqual(
        new[] { SegmentState.Completed, SegmentState.Failed, SegmentState.Completed }), "Failed segment remains visible");
    Require(ReadEvents(store, job).Length == 2, "Failed segment has no results");
    Console.WriteLine("PASS input wait, simulated disk full, bounded retry, failed range");
}

static async Task VerifyCaptureLimit(string root)
{
    var store = new ProjectStore(Path.Combine(root, "capture-limit.db"), captureByteLimit: 0);
    var job = CreateJob("capture-limit");
    store.Enqueue(job);
    await new AnalysisWorker(store, new FakeAnalyzer()).RunUntilIdleAsync();
    var capture = store.GetCaptures(job.JobId, "track-1").Single();
    Require(capture.Path is null && capture.Frame.Stream.MediaId == "capture-limit", "Capture budget preserves the source link");
    Console.WriteLine("PASS capture budget and original frame reference");
}

static async Task VerifyCaptureRetention(string root)
{
    string path = Path.Combine(root, "capture-retention.db");
    var store = new ProjectStore(path);
    var job = CreateJob("capture-retention", count: 3);
    store.Enqueue(job);
    await new AnalysisWorker(store, new FakeAnalyzer()).RunUntilIdleAsync();
    var before = store.GetCaptureUsage();
    Require(before.Files == 3 && before.Bytes > 0, "Each segment saved one capture file");
    var directory = path + ".captures";
    Require(Directory.GetFiles(directory).Length == 3, "Capture files exist before the purge");

    // Segments end at +1, +2 and +3 minutes; a cutoff at +2 minutes covers the first two.
    var cutoff = job.Options.RequestedRange.Start.AddMinutes(2);
    Require(store.GetCaptureUsage(cutoff).Files == 2, "Expired captures are counted by recorded time");
    var purged = store.PurgeCaptures(cutoff, "retention 2 minutes");
    Require(purged.Files == 2 && Directory.GetFiles(directory).Length == 1, "Expired capture files are deleted");
    Require(store.GetCaptureUsage().Files == 1, "The newest capture is kept");
    Require(ReadEvents(store, job).Length == 3, "Detection results survive a capture purge");
    var kept = store.GetCaptures(job.JobId, "track-1");
    Require(kept.Count == 3 && kept.Count(item => item.Path is not null) == 1 &&
        kept.All(item => item.Frame.Stream.MediaId == "capture-retention"), "Purged captures keep their source frame");

    var all = store.PurgeCaptures(null, "dispose all");
    Require(all.Files == 1 && Directory.GetFiles(directory).Length == 0, "Full disposal removes every capture file");
    var history = store.GetCapturePurges();
    Require(history.Count == 2 && history[0].Reason == "dispose all" && history[0].Cutoff is null &&
        history[1].Files == 2 && history[1].Cutoff == cutoff, "Each purge is recorded with its cutoff and count");
    Console.WriteLine("PASS capture retention, disposal record and kept results");
}

static JobRequest CreateJob(string camera, int count = 1)
{
    var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    var stream = new MediaStream(camera, 0);
    var segments = Enumerable.Range(0, count).Select(index =>
    {
        var range = new TimeRange(start.AddMinutes(index), start.AddMinutes(index + 1));
        return new SegmentInput(stream, range, range);
    }).ToArray();
    return new JobRequest(Guid.NewGuid(), new RunOptions("run-1", camera, "clock-1", "model-1",
        new TimeRange(start, start.AddMinutes(count)), []), 0, segments);
}

static AnalysisResult[] ReadEvents(ProjectStore store, JobRequest job) =>
    store.ReadResults(new ResultFilter(job.Options.RequestedRange, ResultKind.Event, CameraId: job.Options.CameraId))
        .Select(stored => stored.Result).ToArray();

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class FakeAnalyzer(Action<SegmentWork>? onAnalyze = null) : ISegmentAnalyzer
{
    public List<SegmentWork> Calls { get; } = [];
    private static readonly byte[] SamplePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aNCcAAAAASUVORK5CYII=");

    public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(segment);
        onAnalyze?.Invoke(segment);
        return ValueTask.FromResult(Output(segment));
    }

    public static SegmentOutput Output(SegmentWork segment)
    {
        var prior = segment.TrackingState is { } checkpoint ? BitConverter.ToInt32(checkpoint.Span) : 0;
        var count = prior + 1;
        var frame = new FrameReference(segment.Input.Stream, segment.Ordinal * 60_000, 1, 1000);
        var box = new SourceBox(0, 0, 1, 1);
        var result = new AnalysisResult("crossing-" + count, ResultKind.Event, segment.Input.ProjectRange.Start,
            segment.Input.RecordedRange.Start, frame, "person", .65, "track-1", box, "crossing", "in", "gate", count);
        return new SegmentOutput(
            [result, result with { Key = "detection", Kind = ResultKind.Detection },
             result with { Key = "boundary", Kind = ResultKind.Detection, Score = .30 },
             result with { Key = "below-floor", Kind = ResultKind.Detection, Score = .29 }],
            [new CaptureDraft("capture-" + count, "track-1", frame, box, SamplePng)], BitConverter.GetBytes(count));
    }
}

sealed class BoundaryAnalyzer : ISegmentAnalyzer
{
    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aNCcAAAAASUVORK5CYII=");

    public List<SegmentWork> Calls { get; } = [];

    public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(segment);
        return ValueTask.FromResult(Output(segment));
    }

    public static SegmentOutput Output(SegmentWork work)
    {
        var scope = new Tracking.TrackingScope(work.Options.RunId, work.Options.CameraId);
        var tracker = work.TrackingState is { } state
            ? Tracking.CameraTracker.Restore(scope, state.Span)
            : new Tracking.CameraTracker(scope, new Tracking.TrackingOptions
            {
                Lines = [new Tracking.CountingLine("gate", new(50, 0), new(50, 100))]
            });
        (int Seconds, double X, double Width)[] observations = work.Ordinal switch
        {
            0 => [(58, 40, 20), (59, 49, 21)],
            1 => [(60, 51, 22), (61, 56, 24)],
            _ => []
        };
        var results = new List<AnalysisResult>();
        var captures = new List<CaptureDraft>();
        foreach (var (seconds, x, width) in observations)
        {
            var stream = work.Input.Stream;
            var position = new Tracking.FramePosition(stream.MediaId, stream.StreamIndex, seconds * 1_000, 1, 1000,
                work.Options.RequestedRange.Start.AddSeconds(seconds));
            var frame = new Tracking.DetectionFrame(position, [
                new Tracking.Detection(Tracking.ObjectKind.Vehicle, "car", .65, "model-1", new(x - width / 2, 0, width, 20))
            ]);
            var output = tracker.ProcessFrame(frame);
            foreach (var evt in output.Events)
            {
                results.Add(new AnalysisResult($"track-{evt.Key.Track.Id}-event-{evt.Key.Sequence}", ResultKind.Event,
                    evt.Time, evt.Time, OriginalFrame(evt.ScoreSource), evt.ScoreSource.Detection.ClassLabel, evt.Score,
                    $"track-{evt.Key.Track.Id}", Box(evt.ScoreSource), evt.Kind.ToString(), evt.Direction.ToString(),
                    evt.FeatureId));
            }
            foreach (var capture in output.Captures)
            {
                captures.Add(new CaptureDraft($"slot-{capture.Key.Slot}", $"track-{capture.Key.Track.Id}",
                    OriginalFrame(capture.Source), Box(capture.Source), Png));
            }
        }
        if (work.Ordinal == 2)
        {
            var fallbackFrame = new FrameReference(work.Input.Stream, 120_000, 1, 1000);
            captures.Add(new CaptureDraft("slot-1", "track-1", fallbackFrame, new SourceBox(0, 0, 1, 1), ReadOnlyMemory<byte>.Empty));
        }
        return new SegmentOutput(results, captures, tracker.CreateCheckpoint());
    }

    private static FrameReference OriginalFrame(Tracking.Observation observation) => new(
        new MediaStream(observation.Position.MediaId, observation.Position.StreamId), observation.Position.Pts,
        observation.Position.TimeBaseNumerator, observation.Position.TimeBaseDenominator);

    private static SourceBox Box(Tracking.Observation observation)
    {
        var box = observation.Detection.Box;
        return new SourceBox(box.X, box.Y, box.Width, box.Height);
    }
}
