using VTag.Timeline;

namespace VTag.Storage;

public enum JobState { Queued, Running, Paused, WaitingForInput, Failed, Completed, CompletedWithGaps }
public enum SegmentState { Pending, Running, Failed, Completed }
public enum ResultKind { Detection, Event, Appearance, Aggregate }
public enum ReviewState { Candidate, Confirmed, Excluded }

public sealed record RunOptions(
    string RunId, string CameraId, string ClockVersion, string ModelVersion, TimeRange RequestedRange,
    IReadOnlyList<TimeRange> ExcludedRanges, double StorageScoreFloor = 0.30)
{
    public string? AnalyzerConfiguration { get; init; }
    public CpuFallback? CpuFallback { get; init; }
    public DetailMode DetailMode { get; init; }
    public bool UseAnyGpu { get; init; }
    public int? AssignedGpuAdapterIndex { get; init; }
}

public sealed record CpuFallback(DateTimeOffset At, int SegmentOrdinal, string Reason);
public sealed record InferenceDevice(string Provider, string Name, int? AdapterIndex = null);

public sealed record SegmentInput(MediaStream Stream, TimeRange RecordedRange, TimeRange ProjectRange);

public sealed record JobRequest(Guid JobId, RunOptions Options, int Priority, IReadOnlyList<SegmentInput> Segments);

public sealed record JobProgress(
    Guid JobId, RunOptions Options, int Priority, JobState State, bool PauseRequested,
    int CompletedSegments, int TotalSegments, TimeSpan CompletedDuration, TimeSpan TargetDuration,
    DateTimeOffset? CheckpointTime, string? Reason)
{
    public bool DetailPaused { get; init; }
    public int PendingDetails { get; init; }
}

public sealed record SegmentProgress(SegmentInput Input, SegmentState State, string? Reason)
{
    public InferenceDevice? Device { get; init; }
}

public sealed record SourceBox(double X, double Y, double Width, double Height);

/// <summary>ProjectTime is the occurrence time used for queries, including for events confirmed in a later segment.</summary>
public sealed record AnalysisResult(
    string Key, ResultKind Kind, DateTimeOffset ProjectTime, DateTimeOffset RecordedTime,
    FrameReference Frame, string ObjectClass, double Score, string? TrackId = null,
    SourceBox? Box = null, string? EventKind = null, string? Direction = null,
    string? RegionId = null, long? Count = null, ReviewState Review = ReviewState.Candidate)
{
    public AppearanceTimes? Appearance { get; init; }
    public DwellTimes? Dwell { get; init; }
}

public sealed record AppearanceTimes(DateTimeOffset ConfirmedAt, DateTimeOffset LastObservedAt, bool IsClosed);
public sealed record DwellTimes(DateTimeOffset FirstInside, DateTimeOffset LastInside,
    DateTimeOffset? Entry, DateTimeOffset? Exit);

/// <summary>Key identifies a stable slot within a track. Emit improved candidates in observation order.</summary>
public sealed record CaptureDraft(
    string Key, string TrackId, FrameReference Frame, SourceBox Box, ReadOnlyMemory<byte> Png);

public sealed record CaptureReference(
    string Key, string TrackId, FrameReference Frame, SourceBox Box, string? Path);

public sealed record SegmentOutput(
    IReadOnlyList<AnalysisResult> Results, IReadOnlyList<CaptureDraft> Captures, ReadOnlyMemory<byte> TrackingState)
{
    public InferenceDevice? Device { get; init; }
}

public sealed record SegmentWork(
    Guid JobId, int Ordinal, RunOptions Options, SegmentInput Input, int PreviousFailures,
    ReadOnlyMemory<byte>? TrackingState)
{
    /// <summary>The previous committed state across a gap, usable only after ending its continuity.</summary>
    public ReadOnlyMemory<byte>? TrackingStateBeforeGap { get; init; }
    public bool EndsContinuity { get; init; }
}

public sealed record ResultFilter(
    TimeRange Range, ResultKind Kind, double MinimumScore = 0.30,
    string? CameraId = null, string? ClockVersion = null, string? RunId = null,
    string? ObjectClass = null, string? EventKind = null, string? Direction = null, ReviewState? Review = null);

/// <summary>Ordinal identifies the segment that committed the result.</summary>
public sealed record StoredResult(Guid JobId, int Ordinal, RunOptions Options, AnalysisResult Result);

internal sealed record SegmentClaim(SegmentWork Work, string Token);
internal sealed record AnalysisLane(int? AdapterIndex, bool AllowUnassignedOnCpu = false);
internal enum SegmentFailure { Retry, Skip, WaitForInput, Pause, FailJob, SwitchToCpu }
