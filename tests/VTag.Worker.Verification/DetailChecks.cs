using System.Diagnostics;
using Microsoft.Data.Sqlite;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;
using VTag.Worker;
using MediaFrame = VTag.Media.FrameReference;

internal static class DetailChecks
{
    internal static async Task VerifyAsync(string root, Func<string, string, string, Task> crash)
    {
        var media = new FfmpegVideoMedia();
        var start = DateTimeOffset.UnixEpoch;
        string input = Path.Combine(root, "detail.mp4");
        var ffmpeg = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in new[] { "-v", "error", "-f", "lavfi", "-i", "color=black:s=64x64:r=2:d=3",
                     "-c:v", "libx264", input })
            ffmpeg.ArgumentList.Add(arg);
        using (var process = Process.Start(ffmpeg)!)
        {
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Check(process.ExitCode == 0, error);
        }
        string model = Path.Combine(root, "detail-crop.onnx");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "detail-crop.onnx"), model);
        var request = new CpuAnalysisRequest(input, model, "gate", start, new TimeRange(start, start.AddSeconds(3)), "detail-fixture")
        {
            ModelWidth = 64, ModelHeight = 64, DetailMode = DetailMode.Immediate
        };
        var job = await CpuAnalysisJob.CreateAsync(media, request);
        var inputData = CpuAnalysisInput.FromRun(job.Options)!;
        var frame = inputData.Recording.StartFrame;
        var source = new MediaFrame(frame.Stream.MediaId, frame.Stream.StreamIndex, frame.Pts,
            new VideoTimeBase(frame.Numerator, frame.Denominator));
        var redMoto = await Png(true, 240, 21, 16);
        var blueMoto = await Png(true, 10, 70, 230);
        var redCar = await Png(false, 240, 21, 16);
        var night = await Png(true, 28, 9, 8);
        var tracks = new[] { "red-moto", "blue-moto", "red-car", "night", "conflict", "missing" };
        var results = tracks.Select(track => new AnalysisResult(track, ResultKind.Appearance, start, start, frame,
            "Car", 0.91, track)).ToArray();
        var box = new SourceBox(0, 0, 64, 64);
        var output = new SegmentOutput(results,
        [
            new("slot-0", tracks[0], frame, box, redMoto), new("slot-0", tracks[1], frame, box, blueMoto),
            new("slot-0", tracks[2], frame, box, redCar), new("slot-0", tracks[3], frame, box, night),
            new("slot-0", tracks[4], frame, box, redMoto), new("slot-1", tracks[4], frame, box, blueMoto),
            new("slot-0", tracks[5], frame, box, ReadOnlyMemory<byte>.Empty)
        ], ReadOnlyMemory<byte>.Empty);
        var baseline = new ProjectStore(Path.Combine(root, "detail-immediate.db"));
        baseline.Enqueue(job);
        await new AnalysisWorker(baseline, new FixtureAnalyzer(output)).RunUntilIdleAsync();
        var expected = baseline.GetDetails(job.JobId, tracks);
        Check(expected[tracks[0]].Result is { Vehicle.Value: DetailVehicle.Motorcycle, Color.Value: DetailColor.Red } &&
            expected[tracks[1]].Result is { Vehicle.Value: DetailVehicle.Motorcycle, Color.Value: DetailColor.Blue } &&
            expected[tracks[2]].Result is { Vehicle.Value: DetailVehicle.Car, Color.Value: DetailColor.Red },
            "CPU ONNX reclassifies the crop and measures body color independently of the base Car class");
        Check(expected[tracks[3]].Result is { Vehicle.Value: DetailVehicle.Motorcycle, Color: null } &&
            expected[tracks[4]].Result is { Vehicle.Value: DetailVehicle.Motorcycle, Color: null } &&
            expected[tracks[5]].Result is { HasCapture: false },
            "Night, conflicting views and no capture produce distinct outcomes");
        Check(expected[tracks[0]].Capture?.Frame == frame &&
            expected[tracks[0]].Result?.Color?.CaptureKey == expected[tracks[0]].Capture?.Key,
            "The result keeps an evidence capture with its exact PTS");

        string path = Path.Combine(root, "detail-deferred.db");
        var store = new ProjectStore(path);
        store.Enqueue(job with { Options = job.Options with { DetailMode = DetailMode.OnSearch } });
        await new AnalysisWorker(store, new FixtureAnalyzer(output)).RunUntilIdleAsync();
        Check(store.GetDetails(job.JobId, tracks).Values.All(item => !item.Queued && item.Result is null),
            "Search mode defers classification");
        store.QueueDetails(job.JobId, tracks);
        store.QueueDetails(job.JobId, tracks);
        int files = Directory.GetFiles(path + ".captures").Length;
        await crash(path, "detail-after", "detail-crash");
        store = new ProjectStore(path);
        Check(store.GetDetails(job.JobId, tracks).Values.Count(item => item.Result is not null) == 1,
            "Exactly one completed object survives forced worker termination");
        using var worker = new DetailWorker(store, media);
        await worker.RunUntilIdleAsync();
        Check(Directory.GetFiles(path + ".captures").Length == files &&
            store.GetDetails(job.JobId, tracks).Values.All(item => item.Result == expected[item.TrackId].Result),
            "Resume completes missing objects and leaves capture files and results unique");
        store.SetDetailReview(job.JobId, tracks[3], new DetailReview(null, DetailColor.Red));
        var reviewed = ProjectStore.OpenReadOnly(path).GetDetails(job.JobId, tracks)[tracks[3]];
        Check(reviewed.Result?.Color is null && reviewed.Review?.Color == DetailColor.Red,
            "Stored user override preserves the classifier's uncertainty");
        MakeVersionFour(path, legacy: true);
        Check(ProjectStore.OpenReadOnly(path).GetDetails(job.JobId, tracks)[tracks[3]].Review == reviewed.Review,
            "Pre-error v4 is readable before migration");
        var upgraded = new ProjectStore(path);
        Check(upgraded.GetDetails(job.JobId, tracks)[tracks[3]] == reviewed &&
            upgraded.ReadResults(new ResultFilter(job.Options.RequestedRange, ResultKind.Appearance)).Count() == tracks.Length,
            "Migration preserves automatic results, appearance rows, capture references, and overrides");
        store.QueueDetails(job.JobId, tracks);
        File.Delete(model);
        using var freshWorker = new DetailWorker(store, media);
        await freshWorker.RunUntilIdleAsync();
        Check(store.GetDetails(job.JobId, tracks).Values.All(item => item.Result is not null),
            "Repeating a search reuses cached results without reopening the model");
        var failing = new ProjectStore(Path.Combine(root, "detail-model-missing.db"));
        failing.Enqueue(job with { Options = job.Options with { DetailMode = DetailMode.OnSearch } });
        await new AnalysisWorker(failing, new FixtureAnalyzer(output)).RunUntilIdleAsync();
        failing.QueueDetails(job.JobId, [tracks[0], tracks[5]]);
        using var isolated = new DetailWorker(failing, media);
        await isolated.RunUntilIdleAsync();
        var failures = failing.GetDetails(job.JobId, [tracks[0], tracks[5]]);
        Check(failures[tracks[0]] is { Error: not null, Result: null } &&
            failures[tracks[5]].Result is { HasCapture: false }, "A detail failure preserves the rest of the queue");
        string failingPath = Path.Combine(root, "detail-model-missing.db");
        MakeVersionFour(failingPath, legacy: false);
        var currentV4 = new ProjectStore(failingPath);
        Check(currentV4.GetDetails(job.JobId, [tracks[0]])[tracks[0]].Error == failures[tracks[0]].Error,
            "Migration retains errors for v4 databases that already have the column");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "detail-crop.onnx"), model);
        failing.RetryDetails(job.JobId, [tracks[0]]);
        await isolated.RunUntilIdleAsync();
        Check(failing.GetDetails(job.JobId, [tracks[0]])[tracks[0]].Result == expected[tracks[0]].Result,
            "The failed object can resume after its model is restored");

        var replaced = new ProjectStore(Path.Combine(root, "detail-replaced.db"));
        var firstRange = new TimeRange(start, start.AddSeconds(1));
        var secondRange = new TimeRange(firstRange.End, start.AddSeconds(3));
        replaced.Enqueue(job with
        {
            Options = job.Options with { DetailMode = DetailMode.OnSearch },
            Segments = [new(frame.Stream, firstRange, firstRange), new(frame.Stream, secondRange, secondRange)]
        });
        using (replaced.AcquireWorker())
            Check(replaced.Commit(replaced.ClaimNext()!, output), "Commit initial captures");
        replaced.QueueDetails(job.JobId, [tracks[0]]);
        using var replacementWorker = new DetailWorker(replaced, media);
        Check(replaced.Pause(job.JobId), "Pause the basic job after its first segment");
        await replacementWorker.RunUntilIdleAsync();
        Check(replaced.GetDetails(job.JobId, [tracks[0]])[tracks[0]] is { Paused: true, Result: null },
            "A paused basic job cannot start a detail object");
        Check(replaced.Resume(job.JobId), "Resume basic and detail stages");
        await replacementWorker.RunUntilIdleAsync();
        replaced.SetDetailReview(job.JobId, tracks[0], new DetailReview(null, DetailColor.Red));
        using (replaced.AcquireWorker())
            Check(replaced.Commit(replaced.ClaimNext()!, new SegmentOutput(
                [], [new("slot-0", tracks[0], frame, box, blueMoto)], default)), "Replace the capture for one track");
        Check(replaced.GetDetails(job.JobId, [tracks[0]])[tracks[0]] is { Queued: true, Result: null },
            "A replaced capture invalidates its cached result");
        Check(replaced.Pause(job.JobId), "Pause detail after basic completion");
        var reopened = new ProjectStore(Path.Combine(root, "detail-replaced.db"));
        Check(reopened.GetJobs().Single() is { State: JobState.Completed, DetailPaused: true },
            "The detail pause survives reopening without changing basic completion");
        await replacementWorker.RunUntilIdleAsync();
        Check(replaced.GetDetails(job.JobId, [tracks[0]])[tracks[0]].Result is null, "Paused object remains queued");
        Check(reopened.Resume(job.JobId), "Resume the detail-only work");
        var lowPriority = job with { JobId = Guid.NewGuid(), Priority = -1,
            Options = job.Options with { RunId = "lower-priority-base", DetailMode = DetailMode.OnSearch } };
        reopened.Enqueue(lowPriority);
        await new AnalysisWorker(reopened, new SchedulingAnalyzer(() =>
            Check(reopened.GetDetails(job.JobId, [tracks[0]])[tracks[0]].Result is not null,
                "Higher-priority detail is scheduled before lower-priority basic work"))).RunUntilIdleAsync();
        Check(replaced.GetDetails(job.JobId, [tracks[0]])[tracks[0]] is
            { Result.Color.Value: DetailColor.Blue, Review.Color: DetailColor.Red },
            "Reclassification reads the new capture and keeps the review");
        Console.WriteLine("PASS crop ONNX detail, color consensus, immediate/search queue, manual review, forced restart and cache.");

        static void MakeVersionFour(string database, bool legacy)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Pooling = false }.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE jobs DROP COLUMN detail_paused;";
            if (legacy)
                command.CommandText += """
                    DROP INDEX detail_pending;
                    ALTER TABLE detail_work DROP COLUMN error;
                    CREATE INDEX detail_pending ON detail_work(job_id, version) WHERE result IS NULL;
                    """;
            command.CommandText += "PRAGMA user_version = 4;";
            command.ExecuteNonQuery();
        }

        async Task<ReadOnlyMemory<byte>> Png(bool motorcycle, byte red, byte green, byte blue)
        {
            var pixels = new byte[64 * 64 * 3];
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                int offset = (y * 64 + x) * 3;
                bool body = x >= 10 && x <= 54 && y >= 29 && y <= 52;
                pixels[offset] = body ? blue : (byte)50;
                pixels[offset + 1] = body ? green : (byte)190;
                pixels[offset + 2] = body ? red : (byte)20;
            }
            pixels[2] = motorcycle ? (byte)255 : (byte)0;
            var png = await media.CreateSnapshotAsync(new VideoFrame(source, 64, 64, pixels));
            return png.Png;
        }
    }

    internal static async Task CrashAsync(string path, string phase)
    {
        var store = new ProjectStore(path);
        using var lease = store.AcquireWorker();
        using var worker = new DetailWorker(store, new FfmpegVideoMedia());
        Check(await worker.ProcessNextAsync(default), "Child classifies one object");
        File.WriteAllText(path + ".marker", phase);
        Process.GetCurrentProcess().Kill();
    }

    private sealed class FixtureAnalyzer(SegmentOutput output) : ISegmentAnalyzer
    {
        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork work, CancellationToken cancellationToken) =>
            ValueTask.FromResult(output);
    }

    private sealed class SchedulingAnalyzer(Action assert) : ISegmentAnalyzer
    {
        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork work, CancellationToken cancellationToken)
        {
            assert();
            return ValueTask.FromResult(new SegmentOutput([], [], default));
        }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok)
            throw new InvalidOperationException(reason);
    }
}
