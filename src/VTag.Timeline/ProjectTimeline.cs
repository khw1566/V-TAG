namespace VTag.Timeline;

public sealed record CameraAnalysisRange(
    string CameraId,
    IReadOnlyList<TimeRange> RecordedCoverage,
    IReadOnlyList<TimeRange> ExcludedCoverage,
    IReadOnlyList<TimeRange> RecordingGaps,
    IReadOnlyList<TimelineSegment> Targets,
    TimeSpan TargetDuration);

public sealed record AnalysisRange(
    TimeRange RequestedRange,
    string CorrectionVersion,
    IReadOnlyList<CameraAnalysisRange> Cameras,
    TimeSpan TargetDuration)
{
    public bool HasTargets => TargetDuration > TimeSpan.Zero;
}

/// <summary>Read-only projection of a metadata catalog under one clock correction version.</summary>
public sealed class ProjectTimeline
{
    private readonly ILookup<string, TimelineSegment> segmentsByCamera;
    private readonly ProjectCalendar calendar;

    public ProjectTimeline(IEnumerable<Recording> recordings, ClockCorrections corrections, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        ArgumentNullException.ThrowIfNull(corrections);
        ArgumentNullException.ThrowIfNull(timeZone);
        Corrections = corrections;
        TimeZone = timeZone;
        calendar = new ProjectCalendar(timeZone);
        var catalog = recordings.ToArray();
        if (catalog.Select(recording => recording.Stream).Distinct().Count() != catalog.Length)
            throw new ArgumentException("The catalog must contain one recording per media stream.", nameof(recordings));

        var segments = Sort(catalog.SelectMany(corrections.Project)).ToArray();
        segmentsByCamera = segments.ToLookup(segment => segment.Recording.CameraId, StringComparer.Ordinal);
        if (segments.Length > 0)
            ProjectRange = new TimeRange(segments[0].ProjectRange.Start, segments.Max(segment => segment.ProjectRange.End));
    }

    public TimeZoneInfo TimeZone { get; }
    public ClockCorrections Corrections { get; }
    public TimeRange? ProjectRange { get; }

    public IReadOnlyList<TimeRange> GetDateRanges(DateOnly date) =>
        Array.AsReadOnly(TimeRange.Merge(calendar.GetDateRanges(date)).ToArray());

    public IReadOnlyList<TimelineSegment> GetDateView(DateOnly date, string? cameraId = null) =>
        Array.AsReadOnly(Sort(Clip(SelectSegments(cameraId), GetDateRanges(date))).ToArray());

    public IReadOnlyList<DateOnly> GetRecordingDates(string? cameraId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dates = new SortedSet<DateOnly>();
        foreach (var coverage in TimeRange.Merge(SelectSegments(cameraId).Select(segment => segment.ProjectRange)))
        {
            var last = ProjectCalendar.LastCandidateDate(coverage.End).DayNumber;
            for (var day = ProjectCalendar.FirstCandidateDate(coverage.Start).DayNumber; day <= last; day++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var date = DateOnly.FromDayNumber(day);
                if (!dates.Contains(date) && calendar.GetDateRanges(date).Any(range => range.Intersect(coverage) is not null))
                    dates.Add(date);
            }
        }

        return Array.AsReadOnly(dates.ToArray());
    }

    public AnalysisRange PlanAnalysis(
        TimeRange requestedRange,
        IEnumerable<string> cameraIds,
        IEnumerable<TimeRange>? datedExclusions = null,
        IEnumerable<RecurringExclusion>? recurringExclusions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestedRange);
        ArgumentNullException.ThrowIfNull(cameraIds);
        cancellationToken.ThrowIfCancellationRequested();

        var recurring = (recurringExclusions ?? []).Distinct().ToArray();
        var exclusions = (datedExclusions ?? []).Concat(ExpandRecurring(requestedRange, recurring, cancellationToken))
            .Select(range => requestedRange.Intersect(range)).OfType<TimeRange>();
        var cuts = TimeRange.Merge(exclusions).ToArray();

        var cameras = new List<CameraAnalysisRange>();
        foreach (var cameraId in cameraIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(cameraId, nameof(cameraIds));
            var available = Clip(segmentsByCamera[cameraId], [requestedRange]).ToArray();
            var coverage = TimeRange.Merge(available.Select(segment => segment.ProjectRange)).ToArray();
            var excluded = coverage.SelectMany(range => range.Overlaps(cuts).Select(range.Intersect).OfType<TimeRange>()).ToArray();
            var targets = new List<TimelineSegment>();
            foreach (var segment in SelectNonOverlapping(available))
            {
                cancellationToken.ThrowIfCancellationRequested();
                targets.AddRange(segment.ProjectRange.Subtract(cuts).Select(segment.Clip));
            }

            var duration = TimeSpan.FromTicks(targets.Sum(segment => segment.RecordedRange.Duration.Ticks));
            cameras.Add(new CameraAnalysisRange(cameraId, Array.AsReadOnly(coverage), Array.AsReadOnly(excluded),
                Array.AsReadOnly(requestedRange.Subtract(coverage).ToArray()),
                Array.AsReadOnly(Sort(targets).ToArray()), duration));
        }

        return new AnalysisRange(requestedRange, Corrections.Version, cameras.AsReadOnly(),
            TimeSpan.FromTicks(cameras.Sum(camera => camera.TargetDuration.Ticks)));
    }

    private IEnumerable<TimelineSegment> SelectSegments(string? cameraId) =>
        cameraId is null ? segmentsByCamera.SelectMany(group => group) : segmentsByCamera[cameraId];

    private static IEnumerable<TimelineSegment> Clip(IEnumerable<TimelineSegment> segments, IEnumerable<TimeRange> ranges)
    {
        foreach (var range in ranges)
        foreach (var segment in segments)
        {
            var overlap = range.Intersect(segment.ProjectRange);
            if (overlap is not null)
                yield return segment.Clip(overlap);
        }
    }

    // Input is in corrected start order. Earlier sources own a shared portion of the timeline.
    private static IEnumerable<TimelineSegment> SelectNonOverlapping(IEnumerable<TimelineSegment> segments)
    {
        var coveredUntil = DateTimeOffset.MinValue;
        foreach (var segment in segments)
        {
            var range = segment.ProjectRange;
            if (range.End <= coveredUntil)
                continue;

            yield return range.Start < coveredUntil
                ? segment.Clip(new TimeRange(coveredUntil, range.End))
                : segment;
            coveredUntil = range.End;
        }
    }

    private static IOrderedEnumerable<TimelineSegment> Sort(IEnumerable<TimelineSegment> segments) =>
        segments.OrderBy(segment => segment.ProjectRange.Start)
            .ThenBy(segment => segment.Recording.CameraId, StringComparer.Ordinal)
            .ThenBy(segment => segment.Recording.Stream.MediaId, StringComparer.Ordinal)
            .ThenBy(segment => segment.Recording.Stream.StreamIndex)
            .ThenBy(segment => segment.RecordedRange.Start);

    private IEnumerable<TimeRange> ExpandRecurring(
        TimeRange requested, RecurringExclusion[] rules, CancellationToken cancellationToken)
    {
        if (rules.Length == 0)
            yield break;

        var last = ProjectCalendar.LastCandidateDate(requested.End).DayNumber;
        for (var day = ProjectCalendar.FirstCandidateDate(requested.Start).DayNumber; day <= last; day++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var date = DateOnly.FromDayNumber(day);
            foreach (var rule in rules)
            {
                if (rule.StartDay is null || rule.StartDay == date.DayOfWeek)
                {
                    foreach (var range in calendar.Expand(date, rule))
                        yield return range;
                }
            }
        }
    }
}
