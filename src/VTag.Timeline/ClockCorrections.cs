namespace VTag.Timeline;

public sealed record PeriodOffset(string CameraId, TimeRange RecordedRange, TimeSpan Offset);

/// <summary>A snapshot of camera clock settings. Period rules use the recorded UTC timeline.</summary>
public sealed class ClockCorrections
{
    private readonly Dictionary<string, TimeSpan> cameraOffsets;
    private readonly Dictionary<string, TimeSpan> fileOffsets;
    private readonly Dictionary<string, PeriodOffset[]> periodsByCamera;

    public ClockCorrections(
        string version,
        IEnumerable<KeyValuePair<string, TimeSpan>>? cameraOffsets = null,
        IEnumerable<KeyValuePair<string, TimeSpan>>? fileOffsets = null,
        IEnumerable<PeriodOffset>? periodOffsets = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        Version = version;
        this.cameraOffsets = new(cameraOffsets ?? [], StringComparer.Ordinal);
        this.fileOffsets = new(fileOffsets ?? [], StringComparer.Ordinal);
        periodsByCamera = (periodOffsets ?? [])
            .GroupBy(rule => rule.CameraId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(rule => rule.RecordedRange.Start).ToArray(),
                StringComparer.Ordinal);

        foreach (var periods in periodsByCamera.Values)
        {
            for (var index = 1; index < periods.Length; index++)
            {
                if (periods[index - 1].RecordedRange.End > periods[index].RecordedRange.Start)
                    throw new ArgumentException("Period offsets for a camera must not overlap.", nameof(periodOffsets));
            }
        }
    }

    public string Version { get; }

    public static TimeSpan CalculateOffset(DateTimeOffset referenceTime, DateTimeOffset recordedTime) =>
        referenceTime - recordedTime;

    public DateTimeOffset GetProjectTime(Recording recording, FrameReference frame)
    {
        var recordedTime = recording.GetRecordedTime(frame);
        var offset = GetDefaultOffset(recording);
        foreach (var period in GetPeriods(recording.CameraId))
        {
            if (period.RecordedRange.Contains(recordedTime))
                return recordedTime + period.Offset;
            if (period.RecordedRange.Start > recordedTime)
                break;
        }

        return recordedTime + offset;
    }

    public IEnumerable<TimelineSegment> Project(Recording recording)
    {
        var defaultOffset = GetDefaultOffset(recording);
        var cursor = recording.RecordedRange.Start;
        foreach (var period in GetPeriods(recording.CameraId))
        {
            if (period.RecordedRange.Start >= recording.RecordedRange.End)
                break;

            var overlap = period.RecordedRange.Intersect(recording.RecordedRange);
            if (overlap is null)
                continue;

            if (cursor < overlap.Start)
                yield return new TimelineSegment(recording, new TimeRange(cursor, overlap.Start), defaultOffset);
            yield return new TimelineSegment(recording, overlap, period.Offset);
            cursor = overlap.End;
        }

        if (cursor < recording.RecordedRange.End)
            yield return new TimelineSegment(recording, new TimeRange(cursor, recording.RecordedRange.End), defaultOffset);
    }

    private TimeSpan GetDefaultOffset(Recording recording) =>
        fileOffsets.GetValueOrDefault(recording.Stream.MediaId, cameraOffsets.GetValueOrDefault(recording.CameraId));

    private PeriodOffset[] GetPeriods(string cameraId) => periodsByCamera.GetValueOrDefault(cameraId) ?? [];
}
