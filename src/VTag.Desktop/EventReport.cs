using System.Globalization;
using System.IO;
using System.Text;
using VTag.Storage;

namespace VTag.Desktop;

internal sealed record EventIdentity(Guid JobId, int Segment, string Key);
internal sealed record SavedReview(EventIdentity Event, ReviewState State);
internal sealed record EventEvidence(EventIdentity? Identity, DateTimeOffset RecordedTime, string Path,
    string ObjectClass, string Action, string? Direction, string? Feature, string? TrackId, string RunId,
    string ModelVersion, string ClockVersion, long Count = 1);

internal static class EventLabels
{
    internal static string Object(string code) => code switch
    {
        "Person" => "사람", "Bicycle" => "자전거", "Car" => "자동차",
        "Motorcycle" => "오토바이", "Bus" => "버스", "Truck" => "트럭", _ => code
    };

    internal static string Action(string code) => code switch
    {
        "Crossing" => "통과", "Approach" => "접근", "Entry" => "진입", "Exit" => "이탈",
        "Dwell" => "체류", "Appearance" => "출현", "Disappearance" => "사라짐",
        "Detection" => "탐지", "Manual" => "수동", _ => "탐지"
    };

    internal static string Direction(string? code) => code switch
    {
        "NegativeToPositive" => "음→양", "PositiveToNegative" => "양→음", _ => code ?? ""
    };

    internal static string Review(ReviewState state) => state switch
    {
        ReviewState.Confirmed => "확인", ReviewState.Excluded => "제외", _ => "검토 전"
    };
}

internal enum ReviewFilter { Included, All, Candidate, Confirmed, Excluded }

internal static class ObjectFilterMatch
{
    internal static bool Includes(string? filter, TimelineEvent item) => filter switch
    {
        null => true,
        "Vehicle" => item.Kind == "차량",
        _ => filter.Equals(item.Evidence?.ObjectClass ?? "Manual", StringComparison.OrdinalIgnoreCase)
    };
}

internal sealed record EventFilter(string Query, string? ObjectClass, string? Action, string? Direction,
    ReviewFilter Review, int MinimumScore)
{
    internal bool Includes(TimelineEvent item)
    {
        var evidence = item.Evidence;
        if ((item.RawScore ?? item.Score / 100d) < MinimumScore / 100d ||
            !ObjectFilterMatch.Includes(ObjectClass, item) ||
            (Action is not null && Action != (evidence?.Action ?? "Manual")) ||
            (Direction is not null && Direction != evidence?.Direction))
            return false;

        bool review = Review switch
        {
            ReviewFilter.Included => item.Review != ReviewState.Excluded,
            ReviewFilter.All => true,
            ReviewFilter.Candidate => evidence is not null && item.Review == ReviewState.Candidate,
            ReviewFilter.Confirmed => evidence is not null && item.Review == ReviewState.Confirmed,
            ReviewFilter.Excluded => evidence is not null && item.Review == ReviewState.Excluded,
            _ => false
        };
        return review && (item.Name.Contains(Query, StringComparison.CurrentCultureIgnoreCase) ||
            item.Note.Contains(Query, StringComparison.CurrentCultureIgnoreCase));
    }
}

internal sealed record FlowLine(string? Feature, long People, long Vehicles);
internal sealed record FlowFeature(Camera Camera, string Name);
internal sealed record CameraFlow(Camera Camera, TimeSpan Analyzed, IReadOnlyList<FlowLine> Lines);
internal sealed record FlowBucket(DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<CameraFlow> Cameras)
{
    internal long People { get; } = Cameras.Sum(camera => camera.Lines.Sum(line => line.People));
    internal long Vehicles { get; } = Cameras.Sum(camera => camera.Lines.Sum(line => line.Vehicles));
    internal TimeSpan Analyzed { get; } = TimeSpan.FromTicks(Cameras.Sum(camera => camera.Analyzed.Ticks));
    internal TimeSpan Missing => (End - Start) * Cameras.Count - Analyzed;
}

internal sealed record EventReport(TimelineEvent[] Events, FlowBucket[] Buckets)
{
    internal static EventReport Create(DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<TimelineEvent> candidates, EventFilter filter,
        IReadOnlyDictionary<Camera, IReadOnlyList<AnalysisSpan>> progress, IReadOnlyList<FlowFeature>? configured = null)
    {
        var filtered = candidates.Where(item => item.Time >= start && item.Time < end && filter.Includes(item)).ToArray();
        var appearances = filtered.Where(item => item.Evidence?.Action == "Appearance").Select(Track).ToHashSet();
        var detections = filtered.Where(item => item.Evidence?.Action == "Detection" && !appearances.Contains(Track(item)))
            .GroupBy(Track).Select(group => group.MaxBy(item => item.RawScore)!).ToHashSet();
        var selected = filtered.Where(item => item.Evidence?.Action != "Detection" || detections.Contains(item)).ToArray();
        var knownFeatures = candidates.Where(IsCrossing).Select(item => (item.Camera, Name: item.Evidence?.Feature))
            .Concat((configured ?? []).Select(item => (item.Camera, Name: (string?)item.Name)))
            .ToLookup(item => item.Camera, item => item.Name);
        var features = progress.Keys.ToDictionary(camera => camera, camera => knownFeatures[camera]
            .Distinct().Order(StringComparer.Ordinal).DefaultIfEmpty(null).ToArray());
        var width = TimeSpan.FromMinutes((end - start).TotalHours <= 4 ? 1 : 60).Ticks;
        var counts = selected.Where(IsCrossing).ToLookup(item => (item.Camera, BucketStart(item.Time)));
        var buckets = new List<FlowBucket>();
        for (var cursor = new DateTimeOffset(BucketStart(start), start.Offset); cursor < end; cursor = cursor.AddTicks(width))
        {
            var from = cursor < start ? start : cursor;
            var to = cursor.AddTicks(width) > end ? end : cursor.AddTicks(width);
            var cameras = new List<CameraFlow>();
            foreach (var (camera, spans) in progress)
            {
                var rows = counts[(camera, cursor.Ticks)].ToLookup(item => item.Evidence?.Feature);
                var lines = features[camera].Select(feature => new FlowLine(feature,
                        rows[feature].Where(item => item.Kind == "사람").Sum(Count),
                        rows[feature].Where(item => item.Kind == "차량").Sum(Count))).ToArray();
                cameras.Add(new CameraFlow(camera, Analyzed(spans, from, to), lines));
            }
            buckets.Add(new FlowBucket(from, to, cameras));
        }
        return new EventReport(selected, buckets.ToArray());

        long BucketStart(DateTimeOffset time) => time.ToOffset(start.Offset).Ticks / width * width;
        static bool IsCrossing(TimelineEvent item) => item.Score.HasValue && item.CountsInGraph;
        static long Count(TimelineEvent item) => item.Evidence?.Count ?? 1;
        static (Camera, string?, string?, string?) Track(TimelineEvent item) =>
            (item.Camera, item.Evidence?.RunId, item.Evidence?.TrackId, item.Evidence?.ObjectClass);
    }

    private static TimeSpan Analyzed(IEnumerable<AnalysisSpan> spans, DateTimeOffset start, DateTimeOffset end)
    {
        var covered = TimeSpan.Zero;
        var cursor = start;
        foreach (var span in spans.Where(item => item.State is AnalysisState.Completed or AnalysisState.Static)
                     .Where(item => item.Start < end && item.End > start).OrderBy(item => item.Start))
        {
            var from = span.Start > cursor ? span.Start : cursor;
            var to = span.End < end ? span.End : end;
            if (to <= from)
                continue;
            covered += to - from;
            cursor = to;
        }
        return covered;
    }
}

internal static class EventCsv
{
    internal static void WriteEvents(TextWriter writer, EventReport report, string clockVersion,
        Func<TimelineEvent, (DateTimeOffset Recorded, string Path)> manualSource)
    {
        Row(writer, "카메라", "촬영 시각", "보정 시각", "시간대", "원본 파일", "영상 ID", "스트림", "PTS",
            "타임베이스 분자", "타임베이스 분모", "객체", "추적 ID", "이벤트", "방향", "구역·계수선", "원점수",
            "검토", "실행 ID", "모델 버전", "실행 보정 버전", "표시 보정 버전", "태그", "메모");
        foreach (var item in report.Events)
        {
            var meta = item.Evidence;
            var (recorded, path) = meta is null ? manualSource(item) : (meta.RecordedTime, meta.Path);
            var source = item.Source;
            Row(writer, item.Camera.Name, Date(recorded), Date(item.Time),
                item.Time.ToString("zzz", CultureInfo.InvariantCulture), path, source.MediaId, Number(source.StreamIndex),
                Number(source.Pts), Number(source.TimeBase.Numerator), Number(source.TimeBase.Denominator),
                meta?.ObjectClass ?? item.Kind, meta?.TrackId, EventLabels.Action(meta?.Action ?? "Manual"),
                EventLabels.Direction(meta?.Direction), meta?.Feature,
                (item.RawScore ?? item.Score / 100d)?.ToString("R", CultureInfo.InvariantCulture),
                meta is null ? "" : EventLabels.Review(item.Review), meta?.RunId, meta?.ModelVersion, meta?.ClockVersion,
                clockVersion, item.Name, item.Note);
        }
    }

    internal static void WriteFlow(TextWriter writer, EventReport report)
    {
        Row(writer, "시작", "종료", "카메라", "구역·계수선", "사람", "차량", "분석 완료(초)", "미집계(초)");
        foreach (var bucket in report.Buckets)
        foreach (var camera in bucket.Cameras)
        foreach (var line in camera.Lines)
            Row(writer, Date(bucket.Start), Date(bucket.End), camera.Camera.Name, line.Feature,
                Number(line.People), Number(line.Vehicles), Seconds(camera.Analyzed),
                Seconds(bucket.End - bucket.Start - camera.Analyzed));
    }

    internal static void Save(string path, Action<TextWriter> write)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
            {
                NewLine = "\r\n"
            })
                write(writer);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string Date(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Seconds(TimeSpan duration) =>
        ((decimal)duration.Ticks / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture);

    private static void Row(TextWriter writer, params string?[] cells) =>
        writer.WriteLine(string.Join(",", cells.Select(cell => $"\"{cell?.Replace("\"", "\"\"")}\"")));
}
