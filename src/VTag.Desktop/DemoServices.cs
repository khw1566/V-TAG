using System.Windows.Media.Imaging;
using VTag.Media;
using VTag.Storage;

namespace VTag.Desktop;

internal record Camera(int Id, string Name);
internal record PlaybackFrame(Camera Camera, DateTimeOffset Time, FrameReference Source, bool HasVideo,
    BitmapSource? Image = null, string? Status = null, int SourceWidth = 0, int SourceHeight = 0);
internal record TimelineEvent(Camera Camera, DateTimeOffset Time, FrameReference Source,
    string Kind, string Name, string Note, int? Score, double? RawScore = null, bool CountsInGraph = true,
    EventEvidence? Evidence = null, ReviewState Review = ReviewState.Candidate, string? ManualKey = null)
{
    internal bool SameEvent(TimelineEvent other) => Camera == other.Camera && (Evidence?.Identity is { } key
        ? other.Evidence?.Identity == key : ManualKey is { } manual ? other.ManualKey == manual : this == other);
    public string Display => $"{Time:HH:mm:ss}  {Camera.Name}  {Name}";
}
internal record AnalysisSpan(DateTimeOffset Start, DateTimeOffset End, AnalysisState State);
internal enum AnalysisState { Completed, Static, Processing, Pending, Excluded, Missing, Failed }
internal enum JobState { Running, Waiting, Paused, Done }

internal record DemoJob(int Id, Camera Camera, string Name, JobState State, int Priority, int Completed)
{
    public const int Total = 120;
    public string StateLabel => State switch
    {
        JobState.Running => "처리 중",
        JobState.Waiting => "대기",
        JobState.Paused => "일시정지",
        _ => "완료"
    };
    public string Display => $"{Camera.Name}  {StateLabel}  {Completed * 100 / Total}%  (P{Priority})";
}

internal interface IPlaybackService
{
    IReadOnlyList<Camera> Cameras { get; }
    IReadOnlyList<DateOnly> RecordingDays { get; }
    PlaybackFrame FrameAt(Camera camera, DateTimeOffset time);
    DateTimeOffset OriginalTime(FrameReference frame);
    DateTimeOffset Step(Camera camera, DateTimeOffset time, int direction);
}

internal interface IResultsService
{
    IReadOnlyList<AnalysisSpan> Progress(Camera camera, DateOnly day);
    IReadOnlyList<TimelineEvent> Events(Camera? camera, DateTimeOffset start, DateTimeOffset end, int minScore);
    void AddTag(PlaybackFrame frame, string name, string note);
}

internal interface IJobService
{
    IReadOnlyList<DemoJob> Jobs { get; }
    void Enqueue(Camera camera);
    void TogglePause(int id);
    void ChangePriority(int id, int delta);
    void ClearCompletedJobs();
    void Advance();
}

internal sealed class DemoServices : IPlaybackService, IResultsService, IJobService
{
    internal static readonly TimeSpan ProjectOffset = TimeSpan.FromHours(9);
    private static readonly DateOnly FirstDay = new(2026, 12, 1);
    private readonly List<TimelineEvent> events = [];
    private readonly List<DemoJob> jobs = [];
    private int nextJob = 1;

    public IReadOnlyList<Camera> Cameras { get; } = Enumerable.Range(1, 16)
        .Select(id => new Camera(id, id switch
        {
            1 => "정문", 2 => "주차장", 3 => "동쪽 진입로", 4 => "후문", _ => $"카메라 {id:00}"
        })).ToArray();
    public IReadOnlyList<DateOnly> RecordingDays { get; } = [FirstDay, FirstDay.AddDays(1)];
    public IReadOnlyList<DemoJob> Jobs => jobs.OrderByDescending(job => job.Priority).ThenBy(job => job.Id).ToArray();

    public DemoServices()
    {
        jobs.Add(new DemoJob(nextJob++, Cameras[0], "기본 분석", JobState.Running, 5, 73));
        jobs.Add(new DemoJob(nextJob++, Cameras[1], "기본 분석", JobState.Waiting, 3, 0));

        foreach (DateOnly day in RecordingDays)
        foreach (Camera camera in Cameras)
        {
            DateTimeOffset start = StartOfDay(day);
            foreach (AnalysisSpan span in Progress(camera, day).Where(span =>
                         span.State is AnalysisState.Completed or AnalysisState.Static))
            {
                int count = Math.Clamp((int)(span.End - span.Start).TotalMinutes / 2, 1, 60);
                for (int i = 0; i < count; i++)
                {
                    DateTimeOffset time = span.Start + (span.End - span.Start) * ((i + 0.5) / count);
                    PlaybackFrame frame = FrameAt(camera, time);
                    string kind = (camera.Id + i) % 3 == 0 ? "사람" : "차량";
                    int score = new[] { 30, 65, 70, 89, 96 }[(camera.Id + i) % 5];
                    events.Add(new TimelineEvent(camera, time, frame.Source, kind, $"{kind} 통과", "", score, score / 100d,
                        Evidence: new EventEvidence(null, time, "", kind == "사람" ? "Person" : "Car",
                            "Crossing", i % 2 == 0 ? "NegativeToPositive" : "PositiveToNegative", "계수선", null,
                            "demo", "demo", "demo")));
                }
            }
        }
    }

    public static DateTimeOffset StartOfDay(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), ProjectOffset);

    public PlaybackFrame FrameAt(Camera camera, DateTimeOffset time)
    {
        DateTimeOffset projectTime = time.ToOffset(ProjectOffset);
        DateOnly day = DateOnly.FromDateTime(projectTime.DateTime);
        bool hasVideo = Progress(camera, day).Any(span =>
            span.State != AnalysisState.Missing && time >= span.Start && time < span.End);
        return new PlaybackFrame(camera, time,
            new FrameReference($"demo-{camera.Id:00}", 0, time.ToUnixTimeMilliseconds() / 40, new(1, 25)), hasVideo);
    }

    public DateTimeOffset OriginalTime(FrameReference frame) =>
        DateTimeOffset.FromUnixTimeMilliseconds(frame.Pts * 40).ToOffset(ProjectOffset);

    public DateTimeOffset Step(Camera camera, DateTimeOffset time, int direction)
    {
        FrameReference source = FrameAt(camera, time).Source;
        DateTimeOffset frameTime = OriginalTime(source);
        long frameOffset = direction < 0 && frameTime < time ? 0 : direction;
        return OriginalTime(source with { Pts = source.Pts + frameOffset });
    }

    public IReadOnlyList<AnalysisSpan> Progress(Camera camera, DateOnly day)
    {
        DateTimeOffset start = StartOfDay(day);
        if (!RecordingDays.Contains(day))
            return [new(start, start.AddDays(1), AnalysisState.Missing)];

        double shift = (camera.Id - 1) % 4 * 0.15;
        (double End, AnalysisState State)[] segments = day == FirstDay
            ? [(6, AnalysisState.Missing), (8 + shift, AnalysisState.Pending), (11, AnalysisState.Completed),
               (15, AnalysisState.Missing), (21, AnalysisState.Static), (22.5, AnalysisState.Excluded),
               (24, AnalysisState.Completed)]
            : [(0.75 + shift, AnalysisState.Completed), (2, AnalysisState.Missing), (6, AnalysisState.Excluded),
               (8 + shift, AnalysisState.Pending), (9.8 + shift, AnalysisState.Completed),
               (10.1 + shift, AnalysisState.Static), (10.6 + shift, AnalysisState.Processing),
               (12 + shift, AnalysisState.Pending), (12.22 + shift, AnalysisState.Failed),
               (14, AnalysisState.Pending), (16, AnalysisState.Missing),
               (21, AnalysisState.Pending), (24, AnalysisState.Excluded)];

        List<AnalysisSpan> spans = [];
        DateTimeOffset cursor = start;
        foreach (var (endHour, state) in segments)
        {
            DateTimeOffset end = start.AddHours(endHour);
            spans.Add(new AnalysisSpan(cursor, end, state));
            cursor = end;
        }
        return spans;
    }

    public IReadOnlyList<TimelineEvent> Events(Camera? camera, DateTimeOffset start, DateTimeOffset end, int minScore) =>
        events.Where(item => (camera is null || camera == item.Camera) && item.Time >= start && item.Time < end &&
                            (item.Score is null || item.Score >= minScore)).OrderBy(item => item.Time).ToArray();

    public void AddTag(PlaybackFrame frame, string name, string note)
    {
        if (!frame.HasVideo)
            return;

        events.Add(new TimelineEvent(frame.Camera, OriginalTime(frame.Source), frame.Source, "수동", name, note, null,
            CountsInGraph: false));
    }

    public void Enqueue(Camera camera)
    {
        jobs.Add(new DemoJob(nextJob++, camera, "기본 분석", JobState.Waiting, 3, 0));
        Schedule();
    }

    public void TogglePause(int id)
    {
        int index = jobs.FindIndex(job => job.Id == id);
        if (index < 0 || jobs[index].State == JobState.Done)
            return;

        DemoJob job = jobs[index];
        jobs[index] = job with { State = job.State == JobState.Paused ? JobState.Waiting : JobState.Paused };
        Schedule();
    }

    public void ChangePriority(int id, int delta)
    {
        int index = jobs.FindIndex(job => job.Id == id);
        if (index >= 0)
            jobs[index] = jobs[index] with { Priority = Math.Clamp(jobs[index].Priority + delta, 1, 9) };
    }

    public void Advance()
    {
        int index = jobs.FindIndex(job => job.State == JobState.Running);
        if (index >= 0)
        {
            DemoJob job = jobs[index];
            int completed = job.Completed + 1;
            jobs[index] = job with { Completed = completed, State = completed == DemoJob.Total ? JobState.Done : JobState.Waiting };
        }
        Schedule();
    }

    public void ClearCompletedJobs() => jobs.RemoveAll(job => job.State == JobState.Done);

    private void Schedule()
    {
        if (jobs.Any(job => job.State == JobState.Running))
            return;
        DemoJob? next = Jobs.FirstOrDefault(job => job.State == JobState.Waiting);
        if (next is not null)
            jobs[jobs.FindIndex(job => job.Id == next.Id)] = next with { State = JobState.Running };
    }
}
