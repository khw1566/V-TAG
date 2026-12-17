using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using VTag.Worker;

if (!(args is ["adapters"] || (args.Length == 4 && args[0] == "priority") ||
      (args.Length == 3 && args[0] is "enqueue" or "pause" or "resume" or "segments" or "run-multi") ||
      (args.Length == 2 && args[0] is "run" or "status" or "detail" or "run-multi")))
{
    Console.Error.WriteLine("Usage: VTag.Worker adapters | enqueue <db> <request.json> | run <db> | run-multi <db> [adapter,adapter] | detail <db> | status <db> | segments <db> <job-id> | pause/resume <db> <job-id> | priority <db> <job-id> <value>");
    return 2;
}

AppLog.Initialize("worker");
AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
    AppLog.Error($"Unhandled worker exception: {string.Join(' ', args)}", (Exception)eventArgs.ExceptionObject);
TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
{
    AppLog.Error("Unobserved worker task exception", eventArgs.Exception);
    eventArgs.SetObserved();
};

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    if (args is ["adapters"])
    {
        foreach (var adapter in GpuAdapters.List())
            Console.WriteLine($"[{adapter.Index}] {adapter.Name} " +
                (adapter.IsIntelIntegrated ? "(Intel iGPU)" : adapter.SupportsDirectML ? "(Direct3D 12)" : "(unavailable)"));
        return 0;
    }
    var store = new ProjectStore(args[1]);
    var media = new FfmpegVideoMedia();
    switch (args[0])
    {
        case "enqueue":
            var requestPath = Path.GetFullPath(args[2]);
            var json = await File.ReadAllTextAsync(requestPath, cancellation.Token);
            var request = JsonSerializer.Deserialize<CpuAnalysisRequest>(json, JsonSerializerOptions.Web)
                ?? throw new ArgumentException("The request is empty.");
            var directory = Path.GetDirectoryName(requestPath)!;
            request = request with
            {
                VideoPath = Path.GetFullPath(request.VideoPath, directory),
                ModelPath = Path.GetFullPath(request.ModelPath, directory)
            };
            var job = await CpuAnalysisJob.CreateAsync(media, request, cancellation.Token);
            store.Enqueue(job);
            Console.WriteLine(job.JobId);
            break;
        case "run":
            using (var analyzer = new CpuSegmentAnalyzer(media))
                await new AnalysisWorker(store, analyzer).RunUntilIdleAsync(cancellation.Token);
            break;
        case "run-multi":
            var available = GpuAdapters.List().Where(adapter => adapter.SupportsDirectML).ToArray();
            var indices = args.Length == 2 ? available.Select(adapter => adapter.Index).ToArray()
                : args[2].Split(',', StringSplitOptions.TrimEntries).Select(value =>
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                        ? index : throw new ArgumentException($"Invalid GPU adapter index: {value}")).ToArray();
            foreach (int index in indices)
                Console.WriteLine($"GPU [{index}] {available.SingleOrDefault(adapter => adapter.Index == index)?.Name ??
                    throw new ArgumentException($"No supported hardware adapter at index {index}.")}");
            var before = store.GetDeviceCompletedTicks();
            var timer = Stopwatch.StartNew();
            await new MultiDeviceWorker(store, indices, media).RunUntilIdleAsync(cancellation.Token);
            timer.Stop();
            foreach (var (device, ticks) in store.GetDeviceCompletedTicks())
            {
                long delta = ticks - before.GetValueOrDefault(device);
                if (delta > 0)
                {
                    string name = device.AdapterIndex is int index
                        ? $"{device.Provider} [{index}] {device.Name}" : device.Name;
                    Console.WriteLine(FormattableString.Invariant(
                        $"{name}: {TimeSpan.FromTicks(delta):c}, {delta / (double)timer.Elapsed.Ticks:F2}x"));
                }
            }
            Console.WriteLine(FormattableString.Invariant($"Wall time: {timer.Elapsed.TotalSeconds:F3}s"));
            using (var process = Process.GetCurrentProcess())
                Console.WriteLine(FormattableString.Invariant($"Peak worker memory: {process.PeakWorkingSet64 / 1048576d:F1} MiB"));
            if (store.GetJobs().Any(job => job.State == JobState.Queued))
                Console.Error.WriteLine("Queued jobs remain. Check the selected adapter indices with status.");
            break;
        case "detail":
            using (var details = new DetailWorker(store, media))
                await details.RunUntilIdleAsync(cancellation.Token);
            break;
        case "status":
            foreach (var progress in store.GetJobs())
            {
                Console.WriteLine($"{progress.JobId} {progress.State} {progress.CompletedSegments}/{progress.TotalSegments} " +
                    $"{progress.CompletedDuration:c}/{progress.TargetDuration:c} model={progress.Options.ModelVersion} {progress.Reason}");
                Console.WriteLine($"  camera={progress.Options.CameraId} assignedGPU={progress.Options.AssignedGpuAdapterIndex}" +
                    $" detailPending={progress.PendingDetails} detailPaused={progress.DetailPaused}");
                if (progress.Options.CpuFallback is { } fallback)
                    Console.WriteLine($"  CPU fallback {fallback.At:O} segment={fallback.SegmentOrdinal}: {fallback.Reason}");
            }
            break;
        case "segments":
            if (!Guid.TryParse(args[2], out var jobId))
                throw new ArgumentException("Invalid job ID.");
            int ordinal = 0;
            foreach (var segment in store.GetSegments(jobId))
                Console.WriteLine($"{ordinal++} {segment.State} {segment.Input.ProjectRange.Start:O} " +
                    $"{segment.Input.ProjectRange.End:O} {segment.Device?.Provider} {segment.Device?.AdapterIndex} " +
                    $"{segment.Device?.Name} {segment.Reason}");
            break;
        case "resume":
            if (!Guid.TryParse(args[2], out var id) || !store.Resume(id))
                throw new ArgumentException("No paused or input-waiting job matches that ID.");
            break;
        case "pause":
            if (!Guid.TryParse(args[2], out var paused) || !store.Pause(paused))
                throw new ArgumentException("No active job matches that ID.");
            break;
        case "priority":
            if (!Guid.TryParse(args[2], out var prioritized) ||
                !int.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int priority) ||
                !store.SetPriority(prioritized, priority))
                throw new ArgumentException("A queued or active job ID and an integer priority are required.");
            break;
    }
    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    return 130;
}
catch (IOException error) when (args[0] == "run" && error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
{
    return 3;
}
catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or
    InvalidDataException or JsonException or OnnxRuntimeException or Microsoft.Data.Sqlite.SqliteException or
    TimeZoneNotFoundException or System.Runtime.InteropServices.ExternalException)
{
    AppLog.Error($"Worker command failed: {string.Join(' ', args)}", error);
    Console.Error.WriteLine(error.Message);
    return 1;
}
