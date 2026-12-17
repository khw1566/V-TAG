using System.Globalization;
using System.IO;
using System.Text.Json;
using VTag.Media;
using VTag.Timeline;
using VTag.Worker;
using VTag.Tracking;
using VTag.Storage;
using FrameReference = VTag.Media.FrameReference;

namespace VTag.Desktop;

internal sealed record RegisteredVideo(int CameraId, VideoSource Source, DateTimeOffset Start)
{
    internal Recording ToRecording()
    {
        var stream = new MediaStream(Source.MediaId, Source.StreamIndex);
        var anchor = new Timeline.FrameReference(stream, Source.StartPts!.Value,
            Source.TimeBase.Numerator, Source.TimeBase.Denominator);
        long ticks = checked((long)decimal.Ceiling(Source.DurationSeconds!.Value * TimeSpan.TicksPerSecond));
        return new Recording(CameraId.ToString(CultureInfo.InvariantCulture), anchor, new TimeRange(Start, Start.AddTicks(ticks)));
    }
}

internal sealed record SavedTag(FrameReference Source, string Name, string Note, Guid? Id = null);
internal enum CorrectionScope { Camera, File, Period }
internal sealed record ClockEdit(CorrectionScope Scope, int CameraId, string? MediaId, TimeSpan Offset,
    DateTimeOffset? Start = null, DateTimeOffset? End = null);
internal sealed record SavedAnalysis(string Path, Guid JobId, string MediaId, int StreamIndex)
{
    internal MediaStream Stream => new(MediaId, StreamIndex);
}
internal sealed record RecordingCatalog(RegisteredVideo[] Videos, SavedTag[] Tags, ClockEdit[] Corrections,
    SavedAnalysis[]? Analyses = null, int[]? UndoneCorrections = null, SavedReview[]? Reviews = null,
    SavedAnalysis[]? SubmittedJobs = null, MediaStream[]? RemovedVideos = null,
    SavedAnalysis[]? ClearedJobHistory = null, CameraFeatures[]? Features = null, int? CaptureRetentionDays = null);
internal sealed record PlaybackLocation(VideoSource Source, TimelineSegment Segment)
{
    internal long Boundary(DateTimeOffset time) =>
        Segment.Recording.GetPtsBoundary(Segment.GetRecordedTime(time));

    internal DateTimeOffset Time(FrameReference frame) =>
        (Segment.Recording.GetRecordedTime(new Timeline.FrameReference(Segment.Recording.Stream,
            frame.Pts, frame.TimeBase.Numerator, frame.TimeBase.Denominator)) + Segment.Offset)
        .ToOffset(RecordingProject.Offset);
}

internal sealed class RecordingProject : IPlaybackService, IResultsService, IJobService
{
    internal static readonly TimeSpan Offset = TimeSpan.FromHours(9);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("VTag UTC+09", Offset, "UTC+09:00", "UTC+09:00");
    private readonly string catalogPath;
    private readonly Dictionary<DateOnly, AnalysisRange> days = [];
    private byte[]? savedCatalog;
    private RecordingCatalog catalog;
    private HashSet<SavedAnalysis> clearedJobHistory;
    private ProjectTimeline timeline;
    private Dictionary<MediaStream, (RegisteredVideo Video, Recording Recording)> recordings;
    private AnalysisDisplay? analysis;
    private Dictionary<EventIdentity, ReviewState> reviews;

    internal RecordingProject(string catalogPath)
    {
        this.catalogPath = catalogPath;
        savedCatalog = File.Exists(catalogPath) ? File.ReadAllBytes(catalogPath) : null;
        catalog = savedCatalog is not null
            ? JsonSerializer.Deserialize<RecordingCatalog>(savedCatalog)
                ?? throw new InvalidDataException("영상 목록을 읽을 수 없습니다.")
            : new([], [], []);
        (timeline, recordings) = BuildTimeline(catalog);
        clearedJobHistory = (catalog.ClearedJobHistory ?? []).ToHashSet();
        reviews = (catalog.Reviews ?? []).ToDictionary(item => item.Event, item => item.State);
        RecordingDays = timeline.GetRecordingDates();
    }

    public IReadOnlyList<Camera> Cameras { get; } = Enumerable.Range(1, 16)
        .Select(id => new Camera(id, $"카메라 {id:00}")).ToArray();
    public IReadOnlyList<DateOnly> RecordingDays { get; private set; }
    internal string CatalogPath => Path.GetFullPath(catalogPath);
    internal TimeRange? Range => timeline.ProjectRange;
    internal bool CanUndo => catalog.Corrections.Length > (catalog.UndoneCorrections?.Length ?? 0);
    internal bool HasAnalysis => JobBindings().Any(item => recordings.ContainsKey(item.Stream));
    internal string ClockVersion => timeline.Corrections.Version;
    internal int Revision { get; private set; }
    public IReadOnlyList<DemoJob> Jobs => [];
    public void Enqueue(Camera camera) { }
    public void TogglePause(int id) { }
    public void ChangePriority(int id, int delta) { }
    public void ClearCompletedJobs() { }
    public void Advance() { }

    internal static DateTimeOffset StartOfDay(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), Offset);
    private static string Key(Camera camera) => camera.Id.ToString(CultureInfo.InvariantCulture);

    internal void Register(RegisteredVideo video) => RegisterBatch([video]);

    internal bool IsRegistered(VideoSource source) => recordings.ContainsKey(new MediaStream(source.MediaId, source.StreamIndex));

    internal void InitializeCatalog() => Save(catalog);

    internal void RegisterBatch(RegisteredVideo[] videos)
    {
        var streams = videos.Select(video => video.ToRecording().Stream).ToHashSet();
        if (streams.Count != videos.Length || streams.Any(recordings.ContainsKey))
            throw new InvalidOperationException("이미 등록된 영상입니다.");
        if (streams.Count == 0)
            return;
        Update(catalog with
        {
            Videos = [.. catalog.Videos.Where(item => !streams.Contains(item.ToRecording().Stream)), .. videos],
            RemovedVideos = (catalog.RemovedVideos ?? []).Where(item => !streams.Contains(item)).ToArray()
        });
    }

    internal void RemoveVideo(RegisteredVideo video)
    {
        var stream = video.ToRecording().Stream;
        if (recordings.TryGetValue(stream, out var registered) && registered.Video == video)
            Update(catalog with { RemovedVideos = [.. catalog.RemovedVideos ?? [], stream] });
    }

    internal RegisteredVideo? GetVideo(FrameReference frame) =>
        recordings.TryGetValue(ToStream(frame), out var item) ? item.Video : null;

    internal RegisteredVideo[] VideosFor(Camera? camera = null) => recordings.Values.Select(item => item.Video)
        .Where(item => camera is null || item.CameraId == camera.Id)
        .OrderBy(item => item.CameraId).ThenBy(item => item.Start).ToArray();

    internal IEnumerable<TimeRange> RecordingRanges(Camera? camera) => recordings.Values
        .Where(item => camera is null || item.Video.CameraId == camera.Id)
        .SelectMany(item => timeline.Corrections.Project(item.Recording).Select(segment => segment.ProjectRange));

    internal AnalysisFeature[] FeaturesFor(Camera camera) =>
        (catalog.Features ?? []).FirstOrDefault(group => group.CameraId == camera.Id)?.Items ?? [];

    internal void SaveFeatures(Camera camera, AnalysisFeature[] items)
    {
        var updated = catalog with { Features = [.. (catalog.Features ?? []).Where(group => group.CameraId != camera.Id),
            new CameraFeatures(camera.Id, items)] };
        Save(updated);
        catalog = updated;
    }

    internal TrackingOptions TrackingFor(RegisteredVideo video) => AnalysisFeature.ToTracking(
        FeaturesFor(Cameras[video.CameraId - 1]), video.Source.Width, video.Source.Height);

    internal bool HasRecording(Camera camera) => recordings.Values.Any(item => item.Video.CameraId == camera.Id);

    internal TimeRange[] RecordingRanges(Camera camera, DateOnly day) => timeline.GetDateView(day, Key(camera))
        .Select(segment => segment.ProjectRange).ToArray();

    private IEnumerable<SavedAnalysis> JobBindings() =>
        (catalog.Analyses ?? []).Concat(catalog.SubmittedJobs ?? []).Distinct();

    internal bool IsJobHistoryCleared(DeviceJob job) => clearedJobHistory.Any(binding =>
        binding.JobId == job.Id && string.Equals(binding.Path, job.Database, StringComparison.OrdinalIgnoreCase));

    internal void ClearJobHistory(IEnumerable<DeviceJob> jobs)
    {
        var finished = jobs.Where(job => job.CanClearHistory).Select(job => (job.Database, job.Id)).ToHashSet();
        var next = clearedJobHistory.Union(JobBindings()
            .Where(binding => finished.Contains((binding.Path, binding.JobId)))).ToHashSet();
        if (next.Count == clearedJobHistory.Count)
            return;
        var updated = catalog with { ClearedJobHistory = next.ToArray() };
        Save(updated);
        catalog = updated;
        clearedJobHistory = next;
    }

    /// <summary>Days to keep capture images, counted from the recorded time; null keeps them.</summary>
    internal int? CaptureRetentionDays => catalog.CaptureRetentionDays;

    internal void SetCaptureRetention(int? days)
    {
        if (days is <= 0)
            throw new ArgumentOutOfRangeException(nameof(days));
        if (days == catalog.CaptureRetentionDays)
            return;
        var updated = catalog with { CaptureRetentionDays = days };
        Save(updated);
        catalog = updated;
    }

    /// <summary>Every analysis database this project has written to or linked, that still exists.</summary>
    internal string[] AnalysisDatabases => JobBindings().Select(item => Path.GetFullPath(item.Path))
        .Append(DefaultAnalysisDatabase).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();

    internal string DefaultAnalysisDatabase => Path.ChangeExtension(Path.GetFullPath(catalogPath), ".analysis.db");

    internal SavedAnalysis? AnalysisFor(RegisteredVideo video) => (catalog.Analyses ?? [])
        .FirstOrDefault(item => item.Stream == video.ToRecording().Stream);

    internal void AttachSubmittedJob(string database, JobRequest job)
    {
        var stream = job.Segments[0].Stream;
        if (!recordings.ContainsKey(stream))
            throw new InvalidOperationException("등록한 영상이 변경되었습니다. 영상을 다시 등록하세요.");
        var binding = new SavedAnalysis(database, job.JobId, stream.MediaId, stream.StreamIndex);
        var active = (catalog.Analyses ?? []).Where(item => item.Stream != stream);
        Update(catalog with
        {
            Analyses = [.. active, binding],
            SubmittedJobs = (catalog.SubmittedJobs ?? []).Concat(catalog.Analyses ?? []).Append(binding).Distinct().ToArray()
        });
    }

    internal TimeRange GetProjectedRange(RegisteredVideo video)
    {
        var segments = timeline.Corrections.Project(video.ToRecording());
        return new TimeRange(segments.Min(item => item.ProjectRange.Start), segments.Max(item => item.ProjectRange.End));
    }

    internal AnalysisBatchPlan PlanBatch(RegisteredVideo[] videos, TimeRange range, RecurringExclusion[] exclusions)
    {
        var files = new List<PlannedVideo>();
        var coverage = new ProjectTimeline(videos.Select(video => video.ToRecording()), timeline.Corrections, Zone)
            .PlanAnalysis(range, videos.Select(video => video.CameraId.ToString(CultureInfo.InvariantCulture)),
                recurringExclusions: exclusions).Cameras;
        foreach (var video in videos)
        {
            var recording = video.ToRecording();
            var file = new ProjectTimeline([recording], timeline.Corrections, Zone);
            if (file.ProjectRange?.Intersect(range) is not { } fileRange)
                continue;
            var available = file.PlanAnalysis(fileRange, [recording.CameraId]).Cameras.Single();
            if (available.Targets.Count == 0)
                continue;
            var planned = exclusions.Length == 0 ? available :
                file.PlanAnalysis(fileRange, [recording.CameraId], recurringExclusions: exclusions).Cameras.Single();
            if (planned.Targets.Count == 0)
                continue;
            var (bounds, cuts, excluded) = BuildJobPlan(available, planned);
            files.Add(new PlannedVideo(video, bounds, cuts, excluded, planned.TargetDuration));
        }
        return new AnalysisBatchPlan(files.ToArray(),
            TimeSpan.FromTicks(coverage.SelectMany(camera => camera.ExcludedCoverage).Sum(item => item.Duration.Ticks)),
            TimeSpan.FromTicks(coverage.SelectMany(camera => camera.RecordingGaps).Sum(item => item.Duration.Ticks)));
    }

    internal (TimeRange Bounds, TimeRange[] Cuts, TimeRange[] Exclusions) PlanJob(
        RegisteredVideo video, TimeRange range, IReadOnlyList<RecurringExclusion> exclusions)
    {
        var recording = video.ToRecording();
        var file = new ProjectTimeline([recording], timeline.Corrections, Zone);
        var available = file.PlanAnalysis(range, [recording.CameraId]).Cameras.Single();
        var planned = file.PlanAnalysis(range, [recording.CameraId], recurringExclusions: exclusions).Cameras.Single();
        if (planned.Targets.Count == 0)
            throw new ArgumentException("선택 기간에 분석할 영상이 없습니다.");

        return BuildJobPlan(available, planned);
    }

    private static (TimeRange Bounds, TimeRange[] Cuts, TimeRange[] Exclusions) BuildJobPlan(
        CameraAnalysisRange available, CameraAnalysisRange planned)
    {
        var bounds = new TimeRange(available.Targets.Min(item => item.RecordedRange.Start),
            available.Targets.Max(item => item.RecordedRange.End));
        var cuts = new List<TimeRange>();
        DateTimeOffset cursor = bounds.Start;
        foreach (var target in planned.Targets.OrderBy(item => item.RecordedRange.Start))
        {
            if (cursor < target.RecordedRange.Start)
                cuts.Add(new TimeRange(cursor, target.RecordedRange.Start));
            cursor = target.RecordedRange.End;
        }
        if (cursor < bounds.End)
            cuts.Add(new TimeRange(cursor, bounds.End));

        var excluded = available.Targets.SelectMany(item => planned.ExcludedCoverage
            .Select(part => part.Intersect(item.ProjectRange)).OfType<TimeRange>()
            .Select(part => new TimeRange(part.Start - item.Offset, part.End - item.Offset))).ToArray();
        return (bounds, cuts.ToArray(), excluded);
    }

    internal RegisteredVideo AttachAnalysis(string path, StoredAnalysis run, Camera selected)
    {
        var input = run.Input;
        var stream = input.Recording.Stream;
        var binding = new SavedAnalysis(path, run.Job.JobId, stream.MediaId, stream.StreamIndex);
        var analyses = (catalog.Analyses ?? []).Where(item => item.Stream != stream).Append(binding).ToArray();
        if (recordings.TryGetValue(stream, out var existing))
        {
            Update(catalog with { Analyses = analyses, SubmittedJobs = KnownJobs() });
            return existing.Video;
        }
        if (catalog.Videos.FirstOrDefault(item => item.ToRecording().Stream == stream) is { } removed)
        {
            Update(catalog with { Analyses = analyses, SubmittedJobs = KnownJobs(),
                RemovedVideos = (catalog.RemovedVideos ?? []).Where(item => item != stream).ToArray() });
            return removed;
        }

        int cameraId = int.TryParse(run.Job.Options.CameraId, CultureInfo.InvariantCulture, out int mapped) &&
            mapped >= 1 && mapped <= Cameras.Count ? mapped : selected.Id;
        var video = new RegisteredVideo(cameraId, input.Source, input.Recording.RecordedRange.Start);
        bool firstOnCamera = VideosFor(Cameras[cameraId - 1]).Length == 0;
        var corrections = run.Offset == TimeSpan.Zero ? catalog.Corrections : [..catalog.Corrections,
            new ClockEdit(firstOnCamera ? CorrectionScope.Camera : CorrectionScope.File, cameraId, stream.MediaId, run.Offset)];
        Update(catalog with { Videos = [..catalog.Videos, video], Corrections = corrections, Analyses = analyses,
            SubmittedJobs = KnownJobs() });
        return video;

        SavedAnalysis[] KnownJobs() => (catalog.SubmittedJobs ?? []).Concat(catalog.Analyses ?? [])
            .Append(binding).Distinct().ToArray();
    }

    internal AnalysisRequest[] AnalysisRequests(DateOnly date)
    {
        var first = StartOfDay(date);
        var range = new TimeRange(first, first.AddDays(1));
        var active = (catalog.Analyses ?? []).ToHashSet();
        return JobBindings().Where(binding => recordings.ContainsKey(binding.Stream)).Select(binding =>
        {
            var item = recordings[binding.Stream];
            var video = item.Video;
            IEnumerable<AnalysisProjection> targets = active.Contains(binding) ? timeline.Corrections.Project(item.Recording)
                .Select(segment => (Segment: segment, Range: segment.ProjectRange.Intersect(range)))
                .Where(part => part.Range is not null)
                .Select(part => new AnalysisProjection(part.Range!, part.Segment.Offset)) : [];
            return new AnalysisRequest(binding, Cameras[video.CameraId - 1], item.Recording.RecordedRange.Start, targets.ToArray());
        }).ToArray();
    }

    internal void UseAnalysis(AnalysisDisplay snapshot) => analysis = snapshot;
    internal IReadOnlyList<FlowFeature> FlowFeatures(DateOnly date) => analysis?.Day == date ? analysis.Features : [];

    internal DetailCandidate[] DetailCandidates(Camera? camera, DateTimeOffset start, DateTimeOffset end, int score, string? kind)
    {
        var runs = (catalog.Analyses ?? []).GroupBy(item => item.JobId).ToDictionary(group => group.Key, group => group.First().Path);
        return Events(camera, start, end, score).Where(item => item.Review != ReviewState.Excluded)
            .Where(item => item.Evidence is { Action: "Appearance", Identity: not null, TrackId: not null } &&
                ObjectFilterMatch.Includes(kind, item))
            .Select(item => new DetailCandidate(runs[item.Evidence!.Identity!.JobId], item.Evidence.Identity.JobId,
                item.Evidence.TrackId!, item)).ToArray();
    }

    internal DateTimeOffset RecordedTime(FrameReference frame)
    {
        var recording = recordings[ToStream(frame)].Recording;
        return recording.GetRecordedTime(ToTimelineFrame(frame)).ToOffset(Offset);
    }

    public DateTimeOffset OriginalTime(FrameReference frame) =>
        timeline.Corrections.GetProjectTime(recordings[ToStream(frame)].Recording, ToTimelineFrame(frame)).ToOffset(Offset);

    private static MediaStream ToStream(FrameReference frame) => new(frame.MediaId, frame.StreamIndex);

    private static Timeline.FrameReference ToTimelineFrame(FrameReference frame) =>
        new(ToStream(frame), frame.Pts, frame.TimeBase.Numerator, frame.TimeBase.Denominator);

    internal void Correct(ClockEdit edit) => Update(catalog with { Corrections = [..catalog.Corrections, edit] });

    internal DateTimeOffset PreviewCorrection(ClockEdit edit, FrameReference frame)
    {
        var settings = BuildCorrections(catalog with { Corrections = [..catalog.Corrections, edit] });
        return settings.GetProjectTime(recordings[ToStream(frame)].Recording, ToTimelineFrame(frame)).ToOffset(Offset);
    }
    internal void UndoCorrection()
    {
        if (CanUndo)
        {
            int latest = Enumerable.Range(0, catalog.Corrections.Length).Except(catalog.UndoneCorrections ?? []).Last();
            Update(catalog with { UndoneCorrections = [..(catalog.UndoneCorrections ?? []), latest] });
        }
    }

    internal IReadOnlyList<AnalysisSpan> ProgressForDay(Camera camera, DateOnly day)
    {
        var plan = Plan(camera, day);
        var display = analysis?.Day == day ? analysis : null;
        return plan.Targets.SelectMany(segment =>
            display?.Progress(segment) ?? [Span(segment.ProjectRange, AnalysisState.Pending)])
            .Concat(plan.RecordingGaps.Select(range => Span(range, AnalysisState.Missing)))
            .OrderBy(span => span.Start).ToArray();
    }

    internal static AnalysisSpan Span(TimeRange range, AnalysisState state) =>
        new(range.Start.ToOffset(Offset), range.End.ToOffset(Offset), state);

    public IReadOnlyList<AnalysisSpan> Progress(Camera camera, DateOnly day) => ProgressForDay(camera, day);

    internal PlaybackLocation? Locate(Camera camera, DateTimeOffset time, FrameReference? exact = null)
    {
        if (exact is { } reference)
        {
            var item = recordings[ToStream(reference)];
            return new(item.Video.Source, timeline.Corrections.Project(item.Recording)
                .First(segment => segment.RecordedRange.Contains(RecordedTime(reference))));
        }

        var target = Plan(camera, DateOnly.FromDateTime(time.ToOffset(Offset).DateTime)).Targets
            .FirstOrDefault(segment => segment.ProjectRange.Contains(time));
        if (target is null)
            return null;
        var source = recordings[target.Recording.Stream].Video.Source;
        var uncut = timeline.Corrections.Project(target.Recording).First(segment =>
            segment.Offset == target.Offset && segment.ProjectRange.Contains(time));
        return new(source, uncut);
    }

    internal PlaybackLocation LocateForStep(FrameReference frame)
    {
        var item = recordings[ToStream(frame)];
        return new(item.Video.Source, new ClockCorrections("recorded").Project(item.Recording).Single());
    }

    private CameraAnalysisRange Plan(Camera camera, DateOnly day)
    {
        if (!days.TryGetValue(day, out var plan))
        {
            var start = StartOfDay(day);
            days.Add(day, plan = timeline.PlanAnalysis(new TimeRange(start, start.AddDays(1)), Cameras.Select(Key)));
        }
        return plan.Cameras[camera.Id - 1];
    }

    public PlaybackFrame FrameAt(Camera camera, DateTimeOffset time) => new(camera, time, default, false);
    public DateTimeOffset Step(Camera camera, DateTimeOffset time, int direction) => time;

    public IReadOnlyList<TimelineEvent> Events(Camera? camera, DateTimeOffset start, DateTimeOffset end, int minScore) =>
        catalog.Tags.Select((tag, index) => (tag, index)).Where(item => recordings.ContainsKey(ToStream(item.tag.Source))).Select(item =>
        {
            var (tag, index) = item;
            Camera source = Cameras[recordings[ToStream(tag.Source)].Video.CameraId - 1];
            return new TimelineEvent(source, OriginalTime(tag.Source), tag.Source, "수동", tag.Name, tag.Note, null,
                CountsInGraph: false, ManualKey: tag.Id?.ToString("N") ?? $"tag-{index}");
        }).Concat((analysis?.Events ?? []).Select(item => item.Evidence?.Identity is { } key &&
            reviews.TryGetValue(key, out var review) ? item with { Review = review } : item))
        .Where(item => (camera is null || item.Camera == camera) &&
            item.Time >= start && item.Time < end && (item.RawScore is not { } score || score >= minScore / 100d))
        .OrderBy(item => item.Time).ToArray();

    internal void ReviewEvent(EventIdentity key, ReviewState? state)
    {
        var next = new Dictionary<EventIdentity, ReviewState>(reviews);
        if (state is { } value)
            next[key] = value;
        else
            next.Remove(key);
        var updated = catalog with { Reviews = next.Select(item => new SavedReview(item.Key, item.Value)).ToArray() };
        Save(updated);
        catalog = updated;
        reviews = next;
    }

    public void AddTag(PlaybackFrame frame, string name, string note)
    {
        if (frame.HasVideo)
        {
            var updated = catalog with { Tags = [..catalog.Tags, new SavedTag(frame.Source, name, note, Guid.NewGuid())] };
            Save(updated);
            catalog = updated;
        }
    }

    private void Update(RecordingCatalog updated)
    {
        var (nextTimeline, nextRecordings) = BuildTimeline(updated);
        var nextDates = nextTimeline.GetRecordingDates();
        Save(updated);
        catalog = updated;
        timeline = nextTimeline;
        recordings = nextRecordings;
        RecordingDays = nextDates;
        analysis = null;
        Revision++;
        days.Clear();
    }

    private void Save(RecordingCatalog updated)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        using var gate = File.Open(catalogPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        byte[]? diskCatalog = File.Exists(catalogPath) ? File.ReadAllBytes(catalogPath) : null;
        if ((diskCatalog is null) != (savedCatalog is null) ||
            diskCatalog is not null && !diskCatalog.AsSpan().SequenceEqual(savedCatalog))
            throw new InvalidOperationException("다른 창에서 영상 목록을 변경했습니다. 앱을 다시 열어 주세요.");

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(updated);
        string temporary = catalogPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, catalogPath, overwrite: true);
            savedCatalog = bytes;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static (ProjectTimeline, Dictionary<MediaStream, (RegisteredVideo, Recording)>) BuildTimeline(RecordingCatalog data)
    {
        var removed = (data.RemovedVideos ?? []).ToHashSet();
        var inputs = data.Videos.Select(video => (Video: video, Recording: video.ToRecording()))
            .Where(item => !removed.Contains(item.Recording.Stream))
            .ToDictionary(item => item.Recording.Stream);
        return (new ProjectTimeline(inputs.Values.Select(item => item.Recording), BuildCorrections(data), Zone), inputs);
    }

    private static ClockCorrections BuildCorrections(RecordingCatalog data)
    {
        var cameras = new Dictionary<string, TimeSpan>();
        var files = new Dictionary<string, TimeSpan>();
        var periods = new Dictionary<(string Camera, TimeRange Range), TimeSpan>();
        foreach (int index in Enumerable.Range(0, data.Corrections.Length).Except(data.UndoneCorrections ?? []))
        {
            var edit = data.Corrections[index];
            string key = edit.CameraId.ToString(CultureInfo.InvariantCulture);
            switch (edit.Scope)
            {
                case CorrectionScope.Camera: cameras[key] = edit.Offset; break;
                case CorrectionScope.File: files[edit.MediaId!] = edit.Offset; break;
                case CorrectionScope.Period: periods[(key, new TimeRange(edit.Start!.Value, edit.End!.Value))] = edit.Offset; break;
            }
        }
        return new ClockCorrections(
            FormattableString.Invariant($"{data.Corrections.Length}.{data.UndoneCorrections?.Length ?? 0}"),
            cameras, files, periods.Select(item => new PeriodOffset(item.Key.Camera, item.Key.Range, item.Value)));
    }

}
