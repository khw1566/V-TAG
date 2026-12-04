using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using VTag.Worker;
using static CpuIntegrationChecks;

internal static class GpuIntegrationChecks
{
    internal static async Task RunAsync(string root, IVideoMedia media, CpuAnalysisRequest request,
        (int Ordinal, AnalysisResult Result)[] expected, TimeSpan cpuElapsed)
    {
        var adapter = new GpuAdapter(7, "Simulated Intel iGPU", 0x8086, true);
        string? realIndex = Environment.GetEnvironmentVariable("VTAG_VERIFY_DIRECTML");
        if (realIndex is not null)
        {
            adapter = GpuAdapters.List().Single(item => item.Index == int.Parse(realIndex) && item.IsIntelIntegrated);
        }
        var job = await CpuAnalysisJob.CreateAsync(media, request with { GpuAdapterIndex = adapter.Index });
        var initial = new ProjectStore(Path.Combine(root, "gpu-init-failure.db"));
        string initFailure = Path.Combine(root, "injected-init-failure.onnx");
        initial.Enqueue(job);
        using (var analyzer = new CpuSegmentAnalyzer(media, () => [adapter], (path, options, gpu) => gpu is null
                   ? new CpuYoloDetector(path, options)
                   : TriggerOrtFailure(initFailure)))
        {
            await new AnalysisWorker(initial, analyzer).RunUntilIdleAsync();
        }
        Check(initial.GetJobs().Single().Options.CpuFallback is { SegmentOrdinal: 0 } init &&
            init.Reason.Contains(adapter.Name, StringComparison.Ordinal) &&
            initial.GetSegments(job.JobId).All(segment => segment is
                { State: SegmentState.Completed, Device.Provider: "CPU" }) &&
            ReadResults(initial, request.RequestedRange).SequenceEqual(expected),
            "GPU initialization failure completes on CPU with the correct fallback record");

        string recoveryPath = Path.Combine(root, "gpu-runtime-failure.db");
        string runtimeFailure = Path.Combine(root, "injected-runtime-failure.onnx");
        var recovery = new ProjectStore(recoveryPath);
        recovery.Enqueue(job);
        using (var cancellation = new CancellationTokenSource())
        using (var analyzer = new CpuSegmentAnalyzer(media, () => [adapter], (path, options, gpu) =>
                   gpu is null ? throw new InvalidOperationException("CPU was opened before restart")
                       : new FaultingDetector(realIndex is null
                           ? new CpuYoloDetector(path, options)
                           : CpuYoloDetector.CreateDirectML(path, options, gpu), runtimeFailure)))
        {
            try
            {
                await new AnalysisWorker(recovery, new StopBeforeCpu(analyzer, cancellation))
                    .RunUntilIdleAsync(cancellation.Token);
                throw new InvalidOperationException("The test worker did not reach the CPU retry.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
        recovery = new ProjectStore(recoveryPath);
        var progress = recovery.GetJobs().Single();
        var segments = recovery.GetSegments(job.JobId);
        Check(progress.Options.CpuFallback is { SegmentOrdinal: 1 } fallback &&
            fallback.At > DateTimeOffset.UnixEpoch &&
            fallback.Reason.Contains(Path.GetFileName(runtimeFailure), StringComparison.Ordinal) &&
            progress.CompletedSegments == 1 && progress.CheckpointTime == job.Segments[0].ProjectRange.End &&
            segments[0].Device == new InferenceDevice("DirectML", adapter.Name, adapter.Index) &&
            segments.Skip(1).All(segment => segment is { State: SegmentState.Pending, Device: null }) &&
            ReadResults(recovery, request.RequestedRange).Select(item => item.Ordinal).Distinct().SequenceEqual([0]),
            "Failed GPU work is discarded and the CPU transition is durable before retry");
        using (var analyzer = new CpuSegmentAnalyzer(media,
                   () => throw new InvalidOperationException("The resumed job probed the failed GPU"),
                   (path, options, gpu) => new CpuYoloDetector(path, options)))
        {
            await new AnalysisWorker(recovery, analyzer).RunUntilIdleAsync();
        }
        Check(recovery.GetJobs().Single() is { State: JobState.Completed, CompletedSegments: 3 } resumed &&
            resumed.Options.CpuFallback == progress.Options.CpuFallback &&
            recovery.GetSegments(job.JobId).Select(segment => segment.Device?.Provider)
                .SequenceEqual(["DirectML", "CPU", "CPU"]) &&
            ReadResults(recovery, request.RequestedRange).SequenceEqual(expected),
            "The mixed run keeps the committed GPU segment and reproduces the reference results");
        Console.WriteLine("PASS DirectML initialization failure, partial-segment rollback and durable CPU continuation.");

        if (realIndex is null)
            return;

        var gpuRun = new ProjectStore(Path.Combine(root, "directml-hardware.db"));
        gpuRun.Enqueue(job);
        using var actual = new CpuSegmentAnalyzer(media);
        var timer = Stopwatch.StartNew();
        await new AnalysisWorker(gpuRun, actual).RunUntilIdleAsync();
        timer.Stop();
        var actualProgress = gpuRun.GetJobs().Single();
        Check(actualProgress.State == JobState.Completed && actualProgress.Options.CpuFallback is null &&
            gpuRun.GetSegments(job.JobId).All(segment => segment.Device ==
                new InferenceDevice("DirectML", adapter.Name, adapter.Index)),
            $"The run must use the real DirectML adapter throughout. {actualProgress.Options.CpuFallback?.Reason}");
        var gpuResults = ReadResults(gpuRun, request.RequestedRange);
        Check(gpuResults.SequenceEqual(expected), "All GPU results match the labeled synthetic CPU run");
        double seconds = actualProgress.CompletedDuration.TotalSeconds;
        Console.WriteLine($"DirectML [{adapter.Index}] {adapter.Name}: {gpuResults.Length} result rows match.");
        Console.WriteLine($"End to end, {seconds:F2}s target: CPU {cpuElapsed.TotalSeconds:F3}s " +
            $"({seconds / cpuElapsed.TotalSeconds:F2}x), DirectML {timer.Elapsed.TotalSeconds:F3}s " +
            $"({seconds / timer.Elapsed.TotalSeconds:F2}x).");

        var parallel = new ProjectStore(Path.Combine(root, "directml-mixed-hardware.db"));
        var auto = await CpuAnalysisJob.CreateAsync(media, request with { UseAnyGpu = true });
        var cpu = await CpuAnalysisJob.CreateAsync(media, request with { CameraId = "cpu-second-camera" });
        parallel.Enqueue(auto);
        parallel.Enqueue(cpu);
        await new MultiDeviceWorker(parallel, [adapter.Index], media).RunUntilIdleAsync();
        Check(parallel.GetSegments(auto.JobId).All(segment => segment.Device ==
            new InferenceDevice("DirectML", adapter.Name, adapter.Index)) &&
            parallel.GetSegments(cpu.JobId).All(segment => segment.Device?.Provider == "CPU"),
            "Parallel scheduler uses actual DirectML and CPU lanes");
        foreach (var scheduled in new[] { auto, cpu })
            Check(parallel.ReadResults(new ResultFilter(request.RequestedRange, ResultKind.Event, RunId: scheduled.Options.RunId))
                .Select(item => (item.Ordinal, item.Result)).SequenceEqual(expected.Where(item => item.Result.Kind == ResultKind.Event)),
                "Each real lane produces the reference crossing and dwell events");
        Console.WriteLine($"PASS actual DirectML [{adapter.Index}] and CPU lanes, exact events for two cameras.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static IFrameDetector TriggerOrtFailure(string missingModel)
    {
        using var session = new InferenceSession(missingModel);
        throw new InvalidOperationException("The test expected an ONNX Runtime exception.");
    }

    private sealed class FaultingDetector(CpuYoloDetector detector, string failurePath) : IFrameDetector, IDisposable
    {
        public IReadOnlyList<Detection> Detect(VTag.Inference.VideoFrame frame, CancellationToken cancellationToken = default)
        {
            if (frame.Elapsed >= TimeSpan.FromSeconds(33))
                TriggerOrtFailure(failurePath);
            return detector.Detect(frame, cancellationToken);
        }

        public void Dispose() => detector.Dispose();
    }

    private sealed class StopBeforeCpu(CpuSegmentAnalyzer analyzer, CancellationTokenSource cancellation) : ISegmentAnalyzer
    {
        public ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork work, CancellationToken cancellationToken)
        {
            if (work.Options.CpuFallback is not null)
                cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return analyzer.AnalyzeAsync(work, cancellationToken);
        }
    }
}
