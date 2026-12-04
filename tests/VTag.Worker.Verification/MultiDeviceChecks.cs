using System.Collections.Concurrent;
using System.Diagnostics;
using VTag.Storage;
using VTag.Timeline;
using VTag.Worker;

internal static class MultiDeviceChecks
{
    internal static async Task VerifyAsync(string root)
    {
        var store = new ProjectStore(Path.Combine(root, "multi-device.db"));
        var auto = Job("auto", "gate", 100, 3, automatic: true);
        var same = Job("same", "gate", 90, 1, adapter: 1);
        var gpu = Job("gpu", "yard", 50, 3, adapter: 1);
        var cpu = Job("cpu", "parking", 30, 1);
        var other = Job("offline-adapter", "other", 200, 1, adapter: 9);
        foreach (var job in new[] { auto, same, gpu, cpu, other })
            store.Enqueue(job);

        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = new ConcurrentQueue<(int? Lane, SegmentWork Work)>();
        var activeCameras = new ConcurrentDictionary<string, int>();
        int firstThree = 0;
        int factories = 0;
        bool failGpu = true;
        var worker = new MultiDeviceWorker(store, [0, 1], lane =>
        {
            Interlocked.Increment(ref factories);
            return new TestAnalyzer(async (work, token) =>
            {
                Check(activeCameras.TryAdd(work.Options.CameraId, 0), "A camera must have one active claim");
                try
                {
                    entries.Enqueue((lane, work));
                    if (Interlocked.Increment(ref firstThree) <= 3)
                    {
                        if (entries.Count >= 3)
                            initial.TrySetResult();
                        await release.Task.WaitAsync(token);
                    }
                    if (work.JobId == gpu.JobId && work.Ordinal == 1 && lane == 1 && failGpu)
                    {
                        failGpu = false;
                        throw new AnalysisFailureException(AnalysisFailureKind.Gpu, "Injected device failure");
                    }
                    return Output(work, lane);
                }
                finally { activeCameras.TryRemove(work.Options.CameraId, out _); }
            });
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var loop = worker.RunUntilIdleAsync(timeout.Token);
        try
        {
            await initial.Task.WaitAsync(timeout.Token);
            Check(entries.Take(3).Select(entry => (entry.Lane, entry.Work.JobId)).ToHashSet()
                .SetEquals(new (int?, Guid)[] { (0, auto.JobId), (1, gpu.JobId), (null, cpu.JobId) }),
                "Free lanes choose compatible jobs and skip a camera already processing");
            var urgent = Job("urgent", "side", 1, 1, adapter: 0);
            store.Enqueue(urgent);
            Check(store.SetPriority(urgent.JobId, 150), "Priority change while lanes are running");
            release.TrySetResult();
            await loop;
            var order = entries.Where(item => item.Lane == 0).ToArray();
            Check(order[0].Work.JobId == auto.JobId && order[1].Work.JobId == urgent.JobId &&
                order.Skip(2).All(item => item.Work.JobId == auto.JobId), "New priority takes effect on the next free segment");
        }
        finally
        {
            release.TrySetResult();
            await loop;
        }
        Check(factories == 3 && store.GetJobs().Single(job => job.JobId == auto.JobId).Options.AssignedGpuAdapterIndex == 0,
            "One analyzer per lane and persisted automatic GPU affinity");
        Check(store.GetSegments(gpu.JobId).Select(segment => segment.Device?.Provider)
            .SequenceEqual(new[] { "DirectML", "CPU", "CPU" }), "Only the failed job moves to the CPU");
        Check(store.GetJobs().Single(job => job.JobId == other.JobId).State == JobState.Queued &&
            store.GetJobs().Where(job => job.JobId != other.JobId).All(job => job.State == JobState.Completed),
            "Unselected adapters remain queued");
        Check(store.GetDeviceCompletedTicks().Count == 3, "Completion is attributable to the actual device");
        await VerifyCaptureRaceAsync(root);
        Console.WriteLine("PASS independent device lanes, camera exclusion, priority, affinity, and CPU continuation.");
    }

    private static async Task VerifyCaptureRaceAsync(string root)
    {
        var store = new ProjectStore(Path.Combine(root, "parallel-captures.db"));
        var paused = Job("pause", "pause", 10, 1, adapter: 0);
        var writing = Job("capture", "capture", 10, 1, adapter: 1);
        store.Enqueue(paused);
        store.Enqueue(writing);
        using var lease = store.AcquireWorker();
        var claimPaused = store.ClaimNext(new AnalysisLane(0))!;
        var claimWriting = store.ClaimNext(new AnalysisLane(1))!;
        var work = claimWriting.Work;
        var output = Output(work, 1) with
        {
            Captures = [new CaptureDraft("slot-0", "track", new FrameReference(work.Input.Stream, 0, 1, 1),
                new SourceBox(0, 0, 1, 1), Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGNgAAAAAgAB5SfUoAAAAABJRU5ErkJggg=="))]
        };
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCommit = new ManualResetEventSlim();
        var write = Task.Run(() => store.Commit(claimWriting, output, () =>
        {
            published.SetResult();
            Check(allowCommit.Wait(TimeSpan.FromSeconds(10)), "Capture race fixture timed out");
        }));
        await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pause = Task.Run(() =>
        {
            started.SetResult();
            store.Release(claimPaused, SegmentFailure.Pause, "Injected invalid output");
        });
        bool blocked;
        try
        {
            await started.Task;
            await Task.Delay(150);
            blocked = !pause.IsCompleted;
        }
        finally { allowCommit.Set(); }
        Check(await write, "The concurrent capture commit succeeds");
        await pause;
        Check(blocked, "A paused lane waits for the concurrent commit");
        Check(store.GetCaptures(writing.JobId, "track").Single().Path is not null,
            "Reconciliation never deletes another lane's uncommitted capture");
    }

    internal static async Task SoakAsync(string root, Func<string, string, string, Task> crash)
    {
        const int segments = 72 * 60 / 2;
        var jobs = Enumerable.Range(1, 4).Select(index =>
            Job($"long-{index}", $"camera-{index}", 5 - index, segments, automatic: true)).ToArray();

        var timer = Stopwatch.StartNew();
        var baseline = await PrepareAsync("baseline", restart: false);
        var elapsed = timer.Elapsed;
        var recovered = await PrepareAsync("interrupted", restart: true);
        foreach (var job in jobs)
        {
            var expected = Read(baseline, job);
            var actual = Read(recovered, job);
            Check(expected.Length == segments && expected.SequenceEqual(actual) &&
                  actual.Select(row => row.Ordinal).SequenceEqual(Enumerable.Range(0, segments)),
                "Every camera's result and ordinal match uninterrupted processing");
        }
        long completed = recovered.GetJobs().Sum(job => job.CompletedDuration.Ticks);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PASS 4 × 72 simulated camera hours, {segments * jobs.Length} commits, forced restart.");
        Console.WriteLine(FormattableString.Invariant(
            $"Continuous {elapsed.TotalSeconds:F2}s, total {timer.Elapsed.TotalSeconds:F2}s, peak {process.PeakWorkingSet64 / 1048576d:F1} MiB, completed {TimeSpan.FromTicks(completed).TotalHours:F0}h."));

        async Task<ProjectStore> PrepareAsync(string name, bool restart)
        {
            string path = Path.Combine(root, name + ".db");
            var store = new ProjectStore(path);
            foreach (var job in jobs)
                store.Enqueue(job);
            if (restart)
            {
                await crash(path, "multi-before", "multi-crash");
                Check(store.GetJobs().Sum(job => job.CompletedSegments) == 64 &&
                    store.GetJobs().Count(job => job.State == JobState.Running) == 2,
                    "Both device claims survive alongside 64 committed segments");
                store = new ProjectStore(path);
            }

            var worker = new MultiDeviceWorker(store, [0, 1], lane =>
                new TestAnalyzer((work, _) => ValueTask.FromResult(Output(work, lane))));
            await worker.RunUntilIdleAsync();
            Check(store.GetJobs().All(job => job.State == JobState.Completed &&
                job.CompletedDuration == TimeSpan.FromHours(72) && job.CheckpointTime == job.Options.RequestedRange.End),
                "All four long runs complete with exact coverage");
            return store;
        }
    }

    internal static void Crash(string path, string phase)
    {
        var store = new ProjectStore(path);
        using var lease = store.AcquireWorker();
        for (int index = 0; index < 32; index++)
        {
            CommitOne(0);
            CommitOne(1);
        }
        var running = store.ClaimNext(new AnalysisLane(0))!;
        Check(store.ClaimNext(new AnalysisLane(1)) is not null, "Second device is also in flight");
        store.Commit(running, Output(running.Work, 0), () =>
        {
            File.WriteAllText(path + ".marker", phase);
            Process.GetCurrentProcess().Kill();
            throw new InvalidOperationException("The multi-device child survived.");
        });

        void CommitOne(int index)
        {
            var claim = store.ClaimNext(new AnalysisLane(index))!;
            Check(store.Commit(claim, Output(claim.Work, index)), "Commit before simulated interruption");
        }
    }

    private static JobRequest Job(string run, string camera, int priority, int segments, int? adapter = null, bool automatic = false)
    {
        var start = DateTimeOffset.UnixEpoch;
        var stream = new MediaStream(run, 0);
        return new JobRequest(Guid.NewGuid(), new RunOptions(run, camera, "clock", "fixture",
            new TimeRange(start, start.AddMinutes(segments * 2)), [])
        {
            UseAnyGpu = automatic,
            AnalyzerConfiguration = adapter is int index ? FormattableString.Invariant($$"""{"GpuAdapterIndex":{{index}}}""") : null
        }, priority, Enumerable.Range(0, segments).Select(ordinal =>
        {
            var range = new TimeRange(start.AddMinutes(ordinal * 2), start.AddMinutes((ordinal + 1) * 2));
            return new SegmentInput(stream, range, range);
        }).ToArray());
    }

    private static SegmentOutput Output(SegmentWork work, int? lane)
    {
        Check(work.Ordinal == 0 || work.TrackingState is { } state &&
            BitConverter.ToInt32(state.Span) == work.Ordinal - 1, "Only the preceding completed segment provides the checkpoint");
        var instant = work.Input.ProjectRange.Start;
        var result = new AnalysisResult($"crossing-{work.Ordinal}", ResultKind.Event, instant, instant,
            new FrameReference(work.Input.Stream, work.Ordinal * 120L, 1, 1), "Car", .65, EventKind: "Crossing", Count: 1);
        return new SegmentOutput([result], [], BitConverter.GetBytes(work.Ordinal))
        {
            Device = lane is int index ? new InferenceDevice("DirectML", $"Simulated GPU {index}", index) : new("CPU", "CPU")
        };
    }

    private static (int Ordinal, AnalysisResult Result)[] Read(ProjectStore store, JobRequest job) =>
        store.ReadResults(new ResultFilter(job.Options.RequestedRange, ResultKind.Event, RunId: job.Options.RunId))
            .Select(item => (item.Ordinal, item.Result)).ToArray();

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TestAnalyzer(Func<SegmentWork, CancellationToken, ValueTask<SegmentOutput>> run) : ISegmentAnalyzer
    {
        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork work, CancellationToken cancellationToken) =>
            run(work, cancellationToken);
    }
}
