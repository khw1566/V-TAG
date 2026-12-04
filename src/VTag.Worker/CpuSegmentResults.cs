using System.Globalization;
using VTag.Storage;
using VTag.Timeline;
using VTag.Tracking;

namespace VTag.Worker;

internal sealed class CpuSegmentResults(Recording recording)
{
    private readonly List<AnalysisResult> results = [];
    private readonly Dictionary<TrackKey, AnalysisResult> appearances = [];
    private readonly Dictionary<CaptureKey, CaptureRequest> captures = [];
    private long nextDetection;

    internal IReadOnlyList<AnalysisResult> Results => [.. results, .. appearances.Values];
    internal IEnumerable<CaptureRequest> Captures => captures.Values;

    internal void Add(TrackingResult update)
    {
        foreach (var detection in update.Detections)
        {
            var source = detection.Observation;
            results.Add(Result(FormattableString.Invariant($"detection-{nextDetection++}"), ResultKind.Detection,
                source.Position.ProjectTime, source, detection.Track));
        }
        foreach (var appearance in update.Appearances)
        {
            appearances[appearance.Track] = Result("appearance-" + TrackId(appearance.Track), ResultKind.Appearance,
                appearance.First.Position.ProjectTime, appearance.First, appearance.Track) with
            {
                Appearance = new AppearanceTimes(appearance.ConfirmedAt.Position.ProjectTime,
                    appearance.Last.Position.ProjectTime, appearance.IsClosed)
            };
            if (appearance.IsClosed)
                results.Add(Result("disappearance-" + TrackId(appearance.Track), ResultKind.Event,
                    appearance.Last.Position.ProjectTime, appearance.Last, appearance.Track) with { EventKind = "Disappearance" });
        }
        foreach (var item in update.Events)
        {
            results.Add(Result(EventId(item.Key), ResultKind.Event, item.Time, item.ScoreSource, item.Key.Track) with
            {
                EventKind = item.Kind.ToString(), Direction = item.Direction?.ToString(), RegionId = item.FeatureId,
                Count = item.Kind == TrackingEventKind.Crossing ? 1 : null
            });
        }
        foreach (var dwell in update.Dwells)
        {
            var source = dwell.Exit ?? dwell.LastInside;
            results.Add(Result(EventId(dwell.Key), ResultKind.Event, source.Position.ProjectTime, source, dwell.Key.Track) with
            {
                EventKind = "Dwell", RegionId = dwell.ZoneId,
                Dwell = new DwellTimes(dwell.FirstInside.Position.ProjectTime, dwell.LastInside.Position.ProjectTime,
                    dwell.Entry?.Position.ProjectTime, dwell.Exit?.Position.ProjectTime)
            });
        }
        foreach (var capture in update.Captures)
            captures[capture.Key] = capture;
    }

    private AnalysisResult Result(string key, ResultKind kind, DateTimeOffset projectTime, Observation source,
        TrackKey track)
    {
        var frame = OriginalFrame(source);
        var recordedTime = recording.GetRecordedTime(frame) + (projectTime - source.Position.ProjectTime);
        return new AnalysisResult(key, kind, projectTime, recordedTime, frame,
            source.Detection.ClassLabel, source.Detection.Score, TrackId(track), Box(source));
    }

    internal static FrameReference OriginalFrame(Observation source)
    {
        var position = source.Position;
        return new FrameReference(new MediaStream(position.MediaId, position.StreamId), position.Pts,
            position.TimeBaseNumerator, position.TimeBaseDenominator);
    }

    internal static SourceBox Box(Observation source)
    {
        var box = source.Detection.Box;
        return new SourceBox(box.X, box.Y, box.Width, box.Height);
    }

    internal static string TrackId(TrackKey track) => "track-" + track.Id.ToString(CultureInfo.InvariantCulture);
    internal static string SlotId(int slot) => "slot-" + slot.ToString(CultureInfo.InvariantCulture);
    private static string EventId(TrackResultKey key) => FormattableString.Invariant($"event-{key.Track.Id}-{key.Sequence}");
}
