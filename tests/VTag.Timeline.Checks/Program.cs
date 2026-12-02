using System.Runtime.CompilerServices;
using VTag.Timeline;

Run(FrameTimeAndMidnight);
Run(OffsetScopes);
Run(ExclusionsAndGaps);
Run(CrossMidnightWeekday);
Run(MultipleCamerasAndOverlappingFiles);
Run(DaylightSaving);
Run(EmptyAndInvalidInputs);

static void Run(Action scenario, [CallerArgumentExpression(nameof(scenario))] string name = "")
{
    scenario();
    Console.WriteLine($"PASS {name}");
}

static void FrameTimeAndMidnight()
{
    var start = new DateTimeOffset(2026, 12, 2, 23, 59, 55, TimeSpan.FromHours(9));
    var stream = new MediaStream("file", 2);
    var recording = new Recording("gate", new FrameReference(stream, -900, 1, 90000),
        new TimeRange(start, start.AddSeconds(12)));
    var frame = new FrameReference(stream, 449100, 1, 90000);
    var corrections = new ClockCorrections("v2", cameraOffsets: [KeyValuePair.Create("gate", TimeSpan.FromSeconds(-7))]);
    var timeline = new ProjectTimeline([recording], corrections, TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul"));

    Equal(start.AddSeconds(5), recording.GetRecordedTime(frame));
    Equal(start.AddSeconds(-2), corrections.GetProjectTime(recording, frame));
    Equal(TimeSpan.FromSeconds(-7), ClockCorrections.CalculateOffset(start, start.AddSeconds(7)));
    Equal(449100L, recording.GetPtsBoundary(start.AddSeconds(5)));
    Equal(449101L, recording.GetPtsBoundary(start.AddSeconds(5).AddTicks(1)));
    Equal(-900L, recording.StartFrame.Pts);
    Equal(449100L, frame.Pts);
    Equal(new TimeRange(start.AddSeconds(-7), start.AddSeconds(5)), timeline.ProjectRange);
    Sequence([new DateOnly(2026, 12, 2)], timeline.GetRecordingDates());
    Equal(0, timeline.GetDateView(new DateOnly(2026, 12, 3)).Count);

    var uncorrected = new ProjectTimeline([recording], new ClockCorrections("v1"), timeline.TimeZone);
    var nextDay = uncorrected.GetDateView(new DateOnly(2026, 12, 3)).Single();
    Equal(new TimeRange(start.AddSeconds(5), start.AddSeconds(12)), nextDay.ProjectRange);
    Equal(frame.Pts, nextDay.Recording.GetPtsBoundary(nextDay.GetRecordedTime(nextDay.ProjectRange.Start)));
    Sequence([new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 3)], uncorrected.GetRecordingDates());
}

static void OffsetScopes()
{
    var start = Utc(2, 10);
    var recording = MakeRecording("gate", "a", start, start.AddMinutes(40));
    var other = MakeRecording("gate", "b", start, start.AddMinutes(5));
    var offsets = new ClockCorrections("scope",
        cameraOffsets: [KeyValuePair.Create("gate", TimeSpan.FromMinutes(1))],
        fileOffsets: [KeyValuePair.Create("a", TimeSpan.FromMinutes(2))],
        periodOffsets: [new("gate", new TimeRange(start.AddMinutes(10), start.AddMinutes(20)), TimeSpan.FromMinutes(3))]);

    var segments = offsets.Project(recording).ToArray();
    Sequence([TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(2)],
        segments.Select(segment => segment.Offset));
    Equal(start.AddMinutes(1), offsets.Project(other).Single().ProjectRange.Start);
    Equal(start.AddMinutes(13), offsets.GetProjectTime(recording, new FrameReference(recording.Stream, 600, 1, 1)));
    Equal(start.AddMinutes(22), offsets.GetProjectTime(recording, new FrameReference(recording.Stream, 1200, 1, 1)));
    Equal(start.AddMinutes(10), segments[1].GetRecordedTime(start.AddMinutes(13)));

    var timeline = new ProjectTimeline([recording], offsets, TimeZoneInfo.Utc);
    var plan = timeline.PlanAnalysis(new TimeRange(start.AddMinutes(11), start.AddMinutes(15)), ["gate"],
        [new TimeRange(start.AddMinutes(14), start.AddMinutes(15))]);
    Sequence([new TimeRange(start.AddMinutes(12), start.AddMinutes(13))], plan.Cameras.Single().RecordingGaps);
    Sequence([new TimeRange(start.AddMinutes(9), start.AddMinutes(10)), new(start.AddMinutes(10), start.AddMinutes(11))],
        plan.Cameras.Single().Targets.Select(target => target.RecordedRange));
    Equal(TimeSpan.FromMinutes(2), plan.TargetDuration);
}

static void ExclusionsAndGaps()
{
    var timeline = MakeTimeline(
        MakeRecording("gate", "a", Utc(2, 8), Utc(2, 10)),
        MakeRecording("gate", "b", Utc(2, 11), Utc(2, 13)));
    var plan = timeline.PlanAnalysis(new TimeRange(Utc(2, 9), Utc(2, 13)), ["gate", "gate", "offline"],
        [new(Utc(2, 9, 15), Utc(2, 9, 45)), new(Utc(2, 10, 30), Utc(2, 11, 30))],
        [new(new TimeOnly(9, 30), new TimeOnly(10, 30))]);

    var gate = plan.Cameras[0];
    Equal("initial", plan.CorrectionVersion);
    Sequence([new TimeRange(Utc(2, 10), Utc(2, 11))], gate.RecordingGaps);
    Sequence([new TimeRange(Utc(2, 9, 15), Utc(2, 10)), new(Utc(2, 11), Utc(2, 11, 30))], gate.ExcludedCoverage);
    Sequence([new TimeRange(Utc(2, 9), Utc(2, 9, 15)), new(Utc(2, 11, 30), Utc(2, 13))],
        gate.Targets.Select(target => target.RecordedRange));
    Equal(TimeSpan.FromMinutes(105), plan.TargetDuration);
    Equal(2, plan.Cameras.Count);
    Sequence([plan.RequestedRange], plan.Cameras[1].RecordingGaps);
    Equal(false, gate.Targets[0].ProjectRange.Contains(Utc(2, 9, 15)));
}

static void CrossMidnightWeekday()
{
    var start = Utc(4, 20); // Friday
    var end = Utc(5, 10);
    var timeline = MakeTimeline(MakeRecording("gate", "overnight", start, end));
    var rule = new RecurringExclusion(new TimeOnly(22, 0), new TimeOnly(6, 0), DayOfWeek.Friday);
    var plan = timeline.PlanAnalysis(new TimeRange(Utc(5, 0), end), ["gate"], recurringExclusions: [rule]);
    Sequence([new TimeRange(Utc(5, 6), end)], plan.Cameras.Single().Targets.Select(target => target.ProjectRange));
    Equal(TimeSpan.FromHours(4), plan.TargetDuration);
    Sequence([new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 5)], timeline.GetRecordingDates());
}

static void MultipleCamerasAndOverlappingFiles()
{
    var start = Utc(2, 9);
    var end = Utc(2, 10, 15);
    var timeline = MakeTimeline(
        MakeRecording("gate", "a", start, Utc(2, 10)),
        MakeRecording("gate", "b", start.AddMinutes(45), end),
        MakeRecording("yard", "c", start, end));

    var plan = timeline.PlanAnalysis(new TimeRange(start, end), ["gate", "yard"]);
    Equal(TimeSpan.FromMinutes(150), plan.TargetDuration);
    Sequence([new TimeRange(start, Utc(2, 10)), new(Utc(2, 10), end)],
        plan.Cameras[0].Targets.Select(target => target.ProjectRange));
    Equal(TimeSpan.FromMinutes(75), plan.Cameras[0].RecordedCoverage.Single().Duration);
    Equal(0, plan.Cameras[0].RecordingGaps.Count);
    Equal(2, timeline.GetDateView(new DateOnly(2026, 12, 2), "gate").Count);
}

static void DaylightSaving()
{
    var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    var fold = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
    var gap = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
    var timeline = new ProjectTimeline(
        [MakeRecording("gate", "fold", fold, fold.AddHours(5)), MakeRecording("gate", "gap", gap, gap.AddHours(5))],
        new ClockCorrections("initial"), zone);

    var repeated = timeline.PlanAnalysis(new TimeRange(fold, fold.AddHours(5)), ["gate"],
        recurringExclusions: [new(new TimeOnly(1, 15), new TimeOnly(1, 45))]);
    Sequence([
        new TimeRange(fold.AddMinutes(75), fold.AddMinutes(105)),
        new TimeRange(fold.AddMinutes(135), fold.AddMinutes(165))
    ], repeated.Cameras.Single().ExcludedCoverage);
    Equal(TimeSpan.FromHours(4), repeated.TargetDuration);

    var skipped = timeline.PlanAnalysis(new TimeRange(gap, gap.AddHours(5)), ["gate"],
        recurringExclusions: [new(new TimeOnly(2, 15), new TimeOnly(3, 15))]);
    Sequence([new TimeRange(gap.AddHours(2), gap.AddMinutes(135))], skipped.Cameras.Single().ExcludedCoverage);
    Equal(TimeSpan.FromHours(25), timeline.GetDateRanges(new DateOnly(2026, 11, 1)).Single().Duration);
    Equal(TimeSpan.FromHours(23), timeline.GetDateRanges(new DateOnly(2026, 3, 8)).Single().Duration);
}

static void EmptyAndInvalidInputs()
{
    var start = Utc(2, 10);
    var end = Utc(2, 11);
    var timeline = MakeTimeline(MakeRecording("gate", "a", start, end));
    var plan = timeline.PlanAnalysis(new TimeRange(start, end), ["gate"], [new(start, end)]);
    Equal(false, plan.HasTargets);
    Equal(TimeSpan.Zero, plan.TargetDuration);
    var empty = MakeTimeline();
    Equal<TimeRange?>(null, empty.ProjectRange);
    Equal(0, empty.GetRecordingDates().Count);
    Throws<ArgumentOutOfRangeException>(() => new TimeRange(end, start));
    Throws<ArgumentException>(() => new RecurringExclusion(new TimeOnly(6, 0), new TimeOnly(6, 0)));
    Throws<ArgumentException>(() => new ClockCorrections("invalid", periodOffsets:
        [new("gate", new TimeRange(start, end), TimeSpan.Zero), new("gate", new TimeRange(start, end), TimeSpan.Zero)]));
    Throws<OperationCanceledException>(() =>
        timeline.PlanAnalysis(new TimeRange(start, end), ["gate"], cancellationToken: new CancellationToken(true)));
}

static DateTimeOffset Utc(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

static ProjectTimeline MakeTimeline(params Recording[] recordings) =>
    new(recordings, new ClockCorrections("initial"), TimeZoneInfo.Utc);

static Recording MakeRecording(string camera, string media, DateTimeOffset start, DateTimeOffset end) =>
    new(camera, new FrameReference(new MediaStream(media, 0), 0, 1, 1), new TimeRange(start, end));

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; got {actual}");
}

static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual)
{
    var values = actual.ToArray();
    if (!expected.SequenceEqual(values))
        throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}]; got [{string.Join(", ", values)}]");
}

static void Throws<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}
