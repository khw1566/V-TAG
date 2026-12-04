using System.Security.Cryptography;
using System.Text.Json;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;
using VTag.Tracking;

namespace VTag.Worker;

public sealed record CpuAnalysisRequest(
    string VideoPath, string ModelPath, string CameraId, DateTimeOffset RecordedStart,
    TimeRange RequestedRange, string ModelVersion)
{
    public string ClockVersion { get; init; } = "original";
    public TimeSpan ClockOffset { get; init; }
    public string TimeZoneId { get; init; } = TimeZoneInfo.Utc.Id;
    public int? StreamIndex { get; init; }
    public int Priority { get; init; }
    public TimeSpan SegmentDuration { get; init; } = TimeSpan.FromSeconds(60);
    public IReadOnlyList<TimeRange> ExcludedRanges { get; init; } = [];
    public IReadOnlyList<RecurringExclusion> RecurringExclusions { get; init; } = [];
    public int ModelWidth { get; init; } = 640;
    public int ModelHeight { get; init; } = 640;
    // With decoding and detection overlapped, 4 threads gained at most 25% on low-resolution input and
    // nothing on 1080p while using 50% more CPU (2026-12-04 bench), so 2 leaves room for other jobs.
    public int CpuThreads { get; init; } = 2;
    /// <summary>Tile grid for small, distant objects, e.g. 2 x 2. Each tile costs one model run.</summary>
    public int TileColumns { get; init; } = 1;
    public int TileRows { get; init; } = 1;
    public int? GpuAdapterIndex { get; init; }
    public bool UseAnyGpu { get; init; }
    public DetailMode DetailMode { get; init; }
    public MotionOptions Motion { get; init; } = new();
    public TrackingOptions Tracking { get; init; } = new();
}

internal sealed record CpuAnalysisConfiguration(
    VideoSource Source, Recording Recording, string ModelPath, string ModelHash,
    YoloOptions Yolo, MotionOptions Motion, TrackingOptions Tracking, int? GpuAdapterIndex = null);

public static class CpuAnalysisJob
{
    public static async Task<JobRequest> CreateAsync(IVideoMedia media, CpuAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(request);
        if (request.SegmentDuration < TimeSpan.FromSeconds(30) || request.SegmentDuration > TimeSpan.FromSeconds(120))
            throw new ArgumentOutOfRangeException(nameof(request), "Segment duration must be between 30 and 120 seconds.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ModelVersion);
        if (request.GpuAdapterIndex is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The GPU adapter index must be nonnegative.");
        if (request.UseAnyGpu && request.GpuAdapterIndex is not null)
            throw new ArgumentException("Choose either automatic GPU assignment or a fixed GPU index.", nameof(request));
        if (!Enum.IsDefined(request.DetailMode))
            throw new ArgumentOutOfRangeException(nameof(request), "Unsupported detail analysis mode.");
        var id = Guid.NewGuid();
        var source = await media.ProbeAsync(id.ToString("D"), request.VideoPath, request.StreamIndex, cancellationToken)
            .ConfigureAwait(false);
        if (source.StartPts is not { } start || source.DurationSeconds is not > 0)
            throw new ArgumentException("The video stream must have a start PTS and a positive duration.", nameof(request));

        // Reanalyzing the same registered input retains its original frame identity.
        source = source with { MediaId = CpuAnalysisInput.GetMediaId(source) };
        var stream = new MediaStream(source.MediaId, source.StreamIndex);
        var anchor = new Timeline.FrameReference(stream, start, source.TimeBase.Numerator, source.TimeBase.Denominator);
        long durationTicks = checked((long)decimal.Ceiling(source.DurationSeconds.Value * TimeSpan.TicksPerSecond));
        var recording = new Recording(request.CameraId, anchor,
            new TimeRange(request.RecordedStart, request.RecordedStart.AddTicks(durationTicks)));
        var corrections = new ClockCorrections(request.ClockVersion,
            [new KeyValuePair<string, TimeSpan>(request.CameraId, request.ClockOffset)]);
        var timeline = new ProjectTimeline([recording], corrections, TimeZoneInfo.FindSystemTimeZoneById(request.TimeZoneId));
        var plan = timeline.PlanAnalysis(request.RequestedRange, [request.CameraId],
            request.ExcludedRanges, request.RecurringExclusions, cancellationToken);
        var camera = plan.Cameras.Single();
        if (!plan.HasTargets)
            throw new ArgumentException("No recorded video remains in the requested analysis range.", nameof(request));

        string modelPath = Path.GetFullPath(request.ModelPath);
        string modelHash = await HashModelAsync(modelPath, cancellationToken).ConfigureAwait(false);
        var yolo = new YoloOptions
        {
            ModelVersion = request.ModelVersion, InputWidth = request.ModelWidth, InputHeight = request.ModelHeight,
            CpuThreads = request.CpuThreads, TileColumns = request.TileColumns, TileRows = request.TileRows
        };
        var configuration = new CpuAnalysisConfiguration(source, recording, modelPath, modelHash,
            yolo, request.Motion, request.Tracking with { MinimumScore = 0.30 }, request.GpuAdapterIndex);
        var scope = new TrackingScope(id.ToString("D"), request.CameraId);
        _ = new CameraTracker(scope, configuration.Tracking);
        using var detector = new CpuYoloDetector(modelPath, yolo);
        _ = new FrameAnalyzer(detector, configuration.Motion);
        var options = new RunOptions(scope.RunId, scope.CameraId, plan.CorrectionVersion, yolo.ModelVersion,
            plan.RequestedRange, camera.ExcludedCoverage)
        {
            AnalyzerConfiguration = JsonSerializer.Serialize(configuration),
            DetailMode = request.DetailMode,
            UseAnyGpu = request.UseAnyGpu
        };
        return new JobRequest(id, options, request.Priority, Split(camera.Targets, request.SegmentDuration).ToArray());
    }

    internal static async Task<string> HashModelAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static IEnumerable<SegmentInput> Split(IEnumerable<TimelineSegment> targets, TimeSpan segmentDuration)
    {
        foreach (var target in targets)
        {
            var remaining = target.RecordedRange.Duration;
            var start = target.RecordedRange.Start;
            while (remaining > TimeSpan.Zero)
            {
                var duration = remaining < segmentDuration ? remaining : segmentDuration;
                var end = start + duration;
                yield return new SegmentInput(target.Recording.Stream, new TimeRange(start, end),
                    new TimeRange(start + target.Offset, end + target.Offset));
                start = end;
                remaining -= duration;
            }
        }
    }
}
