using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using VTag.Storage;
using VTag.Timeline;
using VTag.Worker;
using FrameReference = VTag.Media.FrameReference;

namespace VTag.Desktop;

internal sealed record StoredAnalysis(JobProgress Job, CpuAnalysisInput Input, TimeSpan Offset)
{
    public string Display => $"{Job.Options.CameraId}  {Path.GetFileName(Input.Source.Path)}  {Job.CompletedSegments}/{Job.TotalSegments}";
    public string Detail => $"{Input.Source.Path}\n{Job.JobId}\n{Job.Options.ModelVersion} · {Job.Options.RequestedRange.Start.ToOffset(RecordingProject.Offset):g}";
}

internal sealed record AnalysisProjection(TimeRange Range, TimeSpan Offset);
internal sealed record AnalysisRequest(SavedAnalysis Binding, Camera Camera, DateTimeOffset RecordedStart,
    AnalysisProjection[] Projections);
internal sealed record ProjectedState(MediaStream Stream, TimeSpan Offset, TimeRange Range, AnalysisState State);
internal sealed record DetectionSource(string Path, string RunId, MediaStream Stream, TimeSpan RecordedToStored,
    TimeSpan SampleInterval);
internal sealed record DetectionBox(string Kind, double Score, SourceBox Box, string? TrackId, bool Interpolated = false);
internal sealed record DetectionQuery(DetectionSource Source, TimeRange Range);
internal sealed record DetectionFrame(long Pts, DetectionBox[] Boxes);
internal sealed class DetectionBatch(DetectionQuery query, DetectionFrame[] frames)
{
    private readonly long[] timestamps = frames.Select(frame => frame.Pts).ToArray();
    internal DetectionQuery Query => query;

    internal IEnumerable<DetectionBox> BoxesAt(FrameReference frame)
    {
        int index = Array.BinarySearch(timestamps, frame.Pts);
        if (index >= 0)
            return frames[index].Boxes;

        int next = ~index;
        if (next == 0 || next == frames.Length)
            return [];
        var left = frames[next - 1];
        var right = frames[next];
        double ticks = (right.Pts - left.Pts) * (double)frame.TimeBase.Numerator /
            frame.TimeBase.Denominator * TimeSpan.TicksPerSecond;
        if (ticks > query.Source.SampleInterval.Ticks * 1.5)
            return [];

        double fraction = (frame.Pts - left.Pts) / (double)(right.Pts - left.Pts);
        var following = right.Boxes.ToLookup(box => (box.Kind, box.TrackId));
        return left.Boxes.Where(box => box.TrackId is not null).SelectMany(box =>
            following[(box.Kind, box.TrackId)].Take(1).Select(nextBox => box with
            {
                Score = Math.Min(box.Score, nextBox.Score),
                Box = new SourceBox(Lerp(box.Box.X, nextBox.Box.X), Lerp(box.Box.Y, nextBox.Box.Y),
                    Lerp(box.Box.Width, nextBox.Box.Width), Lerp(box.Box.Height, nextBox.Box.Height)),
                Interpolated = true
            }));

        double Lerp(double from, double to) => from + (to - from) * fraction;
    }
}
internal sealed record DeviceJob(Guid Id, string Database, string Camera, VTag.Storage.JobState State,
    TimeSpan Completed, TimeSpan Target, int Priority, bool PauseRequested, bool DetailPaused, int PendingDetails,
    string Assignment, InferenceDevice? LatestDevice, string? Reason, string VideoPath)
{
    internal bool CanClearHistory => !PauseRequested && PendingDetails == 0 && State is
        VTag.Storage.JobState.Completed or VTag.Storage.JobState.CompletedWithGaps or VTag.Storage.JobState.Failed;
}
internal sealed record AnalysisDisplay(DateOnly Day, TimelineEvent[] Events, ProjectedState[] States,
    DetectionSource[] Sources, FlowFeature[] Features, DeviceJob[] Jobs, string? Error)
{
    internal IReadOnlyList<AnalysisSpan> Progress(TimelineSegment segment)
    {
        var range = segment.ProjectRange;
        var cursor = range.Start;
        var spans = new List<AnalysisSpan>();
        foreach (var state in States.Where(state => state.Stream == segment.Recording.Stream && state.Offset == segment.Offset))
        {
            var overlap = range.Intersect(state.Range);
            if (overlap is null || overlap.End <= cursor)
                continue;
            if (cursor < overlap.Start)
                spans.Add(RecordingProject.Span(new TimeRange(cursor, overlap.Start), AnalysisState.Pending));
            spans.Add(RecordingProject.Span(new TimeRange(cursor > overlap.Start ? cursor : overlap.Start, overlap.End), state.State));
            cursor = overlap.End;
        }
        if (cursor < range.End)
            spans.Add(RecordingProject.Span(new TimeRange(cursor, range.End), AnalysisState.Pending));
        return spans;
    }
}

internal sealed class AnalysisReader
{
    private readonly ConcurrentDictionary<string, ProjectStore> stores = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(string Path, Guid JobId, TimeRange Range), DetectionCandidates> detectionCandidates = [];

    internal StoredAnalysis[] ListRuns(string path)
    {
        var store = Store(path);
        return store.GetJobs().Select(job => Run(store, job)).OfType<StoredAnalysis>().ToArray();
    }

    private ProjectStore Store(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("분석 DB를 찾을 수 없습니다.", path);
        return stores.GetOrAdd(path, ProjectStore.OpenReadOnly);
    }

    private static StoredAnalysis? Run(ProjectStore store, JobProgress job)
    {
        if (CpuAnalysisInput.FromRun(job.Options) is not { } input)
            return null;
        var first = store.GetPlaybackSegments(job.JobId)[0].Input;
        return new(job, input, first.ProjectRange.Start - first.RecordedRange.Start);
    }

    internal AnalysisDisplay Read(DateOnly day, AnalysisRequest[] requests)
    {
        var events = new List<TimelineEvent>();
        var states = new List<ProjectedState>();
        var sources = new List<DetectionSource>();
        var features = new List<FlowFeature>();
        var devices = new List<DeviceJob>();
        var currentCandidates = new Dictionary<(string, Guid, TimeRange), DetectionCandidates>();
        string? error = null;
        foreach (var group in requests.GroupBy(request => request.Binding.Path))
        {
            try
            {
                var store = Store(group.Key);
                var jobs = store.GetJobs().ToDictionary(job => job.JobId);
                foreach (var request in group)
                {
                    var binding = request.Binding;
                    if (!jobs.TryGetValue(binding.JobId, out var job) ||
                        CpuAnalysisInput.FromRun(job.Options) is not { } input || input.Recording.Stream != binding.Stream)
                    {
                        error = "연결한 분석 실행을 DB에서 찾을 수 없습니다.";
                        continue;
                    }
                    string assignment = job.Options.CpuFallback is not null ? "CPU 전환"
                        : (job.Options.AssignedGpuAdapterIndex ?? input.GpuAdapterIndex) is int index ? $"GPU {index}"
                        : job.Options.UseAnyGpu ? "GPU 자동" : "CPU";
                    devices.Add(new DeviceJob(job.JobId, binding.Path, AnalysisJobDialog.CameraLabel(request.Camera.Id), job.State,
                        job.CompletedDuration, job.TargetDuration, job.Priority, job.PauseRequested, job.DetailPaused,
                        job.PendingDetails, assignment,
                        store.GetLastInferenceDevice(job.JobId), job.Options.CpuFallback?.Reason ?? job.Reason, input.Source.Path));
                    if (request.Projections.Length == 0)
                        continue;
                    var segments = store.GetPlaybackSegments(binding.JobId);
                    var first = segments[0].Input;
                    var originalOffset = first.ProjectRange.Start - first.RecordedRange.Start;
                    var anchorDelta = request.RecordedStart - input.Recording.RecordedRange.Start;
                    sources.Add(new(binding.Path, job.Options.RunId, binding.Stream, originalOffset - anchorDelta,
                        input.SampleInterval));
                    features.AddRange(input.CountingLines.Select(line => new FlowFeature(request.Camera, line)));
                    var storedStates = segments.Where(item => item.State != SegmentState.Pending)
                        .Select(item => (item.Input.ProjectRange, StateOf(item.State)))
                        .Concat(job.Options.ExcludedRanges.Select(range => (range, AnalysisState.Excluded)))
                        .OrderBy(item => item.Item1.Start).ToArray();
                    foreach (var projection in request.Projections)
                    {
                        var shift = anchorDelta + projection.Offset - originalOffset;
                        var query = Shift(projection.Range, -shift);
                        foreach (var (stored, state) in storedStates)
                            if (query.Intersect(stored) is { } overlap)
                                states.Add(new(binding.Stream, projection.Offset, Shift(overlap, shift), state));
                        var filter = new ResultFilter(query, ResultKind.Event, RunId: job.Options.RunId);
                        var cacheKey = (binding.Path, binding.JobId, query);
                        if (!detectionCandidates.TryGetValue(cacheKey, out var cached) ||
                            cached.CompletedSegments != job.CompletedSegments ||
                            Stopwatch.GetElapsedTime(cached.ReadAt) >= TimeSpan.FromSeconds(30))
                        {
                            cached = new DetectionCandidates(job.CompletedSegments, Stopwatch.GetTimestamp(),
                                store.ReadDetectionCandidates(binding.JobId, query).ToArray());
                        }
                        currentCandidates[cacheKey] = cached;
                        foreach (var row in store.ReadResults(filter)
                            .Concat(store.ReadResults(filter with { Kind = ResultKind.Appearance }))
                            .Concat(cached.Rows))
                        {
                            // A commit observed after reading segment states will appear in the next snapshot.
                            if ((uint)row.Ordinal >= (uint)segments.Count || segments[row.Ordinal].State != SegmentState.Completed)
                                continue;
                            var result = row.Result;
                            if (result.Frame.Stream != binding.Stream)
                                continue;
                            var recorded = (result.RecordedTime + anchorDelta).ToOffset(RecordingProject.Offset);
                            var time = recorded + projection.Offset;
                            if (projection.Range.Contains(time))
                                events.Add(ToEvent(request.Camera, row, time, recorded, input.Source.Path));
                        }
                    }
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                error = ex.Message;
            }
        }
        detectionCandidates = currentCandidates;
        return new AnalysisDisplay(day, events.OrderBy(item => item.Time).ToArray(),
            states.OrderBy(item => item.Range.Start).ToArray(), sources.ToArray(), features.Distinct().ToArray(),
            devices.OrderByDescending(item => item.Priority).ToArray(), error);
    }

    internal DetectionBatch ReadDetections(DetectionQuery query)
    {
        var source = query.Source;
        var padding = source.SampleInterval * 1.5;
        var range = new TimeRange(query.Range.Start - padding, query.Range.End + padding);
        var filter = new ResultFilter(range, ResultKind.Detection, RunId: source.RunId);
        var results = Store(source.Path).ReadResults(filter).Select(row => row.Result)
            .Where(result => result.Frame.Stream == source.Stream).GroupBy(result => result.Frame.Pts)
            .OrderBy(group => group.Key).Select(group => new DetectionFrame(group.Key, group
                .Where(result => result.Review != ReviewState.Excluded && result.Box is not null)
                .Select(result => new DetectionBox(ObjectLabel(result.ObjectClass), result.Score, result.Box!, result.TrackId))
                .ToArray())).ToArray();
        return new(query, results);
    }

    internal static bool IsReadError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or Microsoft.Data.Sqlite.SqliteException
        or System.Text.Json.JsonException;

    private static TimeRange Shift(TimeRange range, TimeSpan delta) => new(range.Start + delta, range.End + delta);

    private static AnalysisState StateOf(SegmentState state) => state switch
    {
        SegmentState.Running => AnalysisState.Processing,
        SegmentState.Completed => AnalysisState.Completed,
        SegmentState.Failed => AnalysisState.Failed,
        _ => AnalysisState.Pending
    };

    private static TimelineEvent ToEvent(Camera camera, StoredResult row, DateTimeOffset time,
        DateTimeOffset recorded, string path)
    {
        var result = row.Result;
        string kind = ObjectLabel(result.ObjectClass);
        string code = result.Kind is ResultKind.Appearance or ResultKind.Detection
            ? result.Kind.ToString() : result.EventKind ?? "";
        string action = EventLabels.Action(code);
        var source = new FrameReference(result.Frame.Stream.MediaId, result.Frame.Stream.StreamIndex,
            result.Frame.Pts, new(result.Frame.Numerator, result.Frame.Denominator));
        var evidence = new EventEvidence(new(row.JobId, row.Ordinal, result.Key), recorded, path, result.ObjectClass,
            code, result.Direction, result.RegionId, result.TrackId, row.Options.RunId, row.Options.ModelVersion,
            row.Options.ClockVersion, result.Count ?? 1);
        return new TimelineEvent(camera, time, source, kind, $"{EventLabels.Object(result.ObjectClass)} {action}", result.RegionId ?? "",
            (int)Math.Round(result.Score * 100), result.Score, code == "Crossing", evidence, result.Review);
    }

    private static string ObjectLabel(string label) =>
        string.Equals(label, "Person", StringComparison.OrdinalIgnoreCase) ? "사람" : "차량";

    private sealed record DetectionCandidates(int CompletedSegments, long ReadAt, StoredResult[] Rows);
}
