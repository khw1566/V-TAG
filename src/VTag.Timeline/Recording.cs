namespace VTag.Timeline;

public sealed record MediaStream
{
    public MediaStream(string mediaId, int streamIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaId);
        ArgumentOutOfRangeException.ThrowIfNegative(streamIndex);
        MediaId = mediaId;
        StreamIndex = streamIndex;
    }

    public string MediaId { get; }
    public int StreamIndex { get; }
}

/// <summary>A stable reference to a frame in the original stream. The time base is seconds per PTS unit.</summary>
public sealed record FrameReference
{
    public FrameReference(MediaStream stream, long pts, int numerator, int denominator)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        Stream = stream;
        Pts = pts;
        Numerator = numerator;
        Denominator = denominator;
    }

    public MediaStream Stream { get; }
    public long Pts { get; }
    public int Numerator { get; }
    public int Denominator { get; }
}

/// <summary>The recorded range starts at the supplied source PTS anchor.</summary>
public sealed record Recording
{
    public Recording(string cameraId, FrameReference startFrame, TimeRange recordedRange)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cameraId);
        ArgumentNullException.ThrowIfNull(startFrame);
        ArgumentNullException.ThrowIfNull(recordedRange);
        CameraId = cameraId;
        StartFrame = startFrame;
        RecordedRange = recordedRange;
    }

    public string CameraId { get; }
    public FrameReference StartFrame { get; }
    public MediaStream Stream => StartFrame.Stream;
    public TimeRange RecordedRange { get; }

    public DateTimeOffset GetRecordedTime(FrameReference frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Stream != Stream ||
            (long)frame.Numerator * StartFrame.Denominator != (long)StartFrame.Numerator * frame.Denominator)
            throw new ArgumentException("Frame must use the recording's stream and time base.", nameof(frame));
        if (frame.Pts < StartFrame.Pts)
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame precedes the recording.");

        // Widen before subtracting or multiplying. Floor to the timeline's 100 ns resolution.
        var delta = (Int128)frame.Pts - StartFrame.Pts;
        var ticks = delta * StartFrame.Numerator * TimeSpan.TicksPerSecond / StartFrame.Denominator;
        if (ticks >= RecordedRange.Duration.Ticks)
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame lies outside the recording.");

        return RecordedRange.Start.AddTicks((long)ticks);
    }

    /// <summary>Returns the first PTS unit at or after a boundary. It may not correspond to a decoded frame.</summary>
    public long GetPtsBoundary(DateTimeOffset recordedTime)
    {
        if (recordedTime < RecordedRange.Start || recordedTime > RecordedRange.End)
            throw new ArgumentOutOfRangeException(nameof(recordedTime));

        var units = (Int128)(recordedTime - RecordedRange.Start).Ticks * StartFrame.Denominator;
        var ticksPerUnitNumerator = (long)StartFrame.Numerator * TimeSpan.TicksPerSecond;
        var delta = (units + ticksPerUnitNumerator - 1) / ticksPerUnitNumerator;
        return checked((long)(StartFrame.Pts + delta));
    }
}

public sealed record TimelineSegment
{
    internal TimelineSegment(Recording recording, TimeRange recordedRange, TimeSpan offset)
    {
        Recording = recording;
        RecordedRange = recordedRange;
        Offset = offset;
        ProjectRange = recordedRange.Shift(offset);
    }

    public Recording Recording { get; }
    public TimeRange RecordedRange { get; }
    public TimeRange ProjectRange { get; }
    public TimeSpan Offset { get; }

    public DateTimeOffset GetRecordedTime(DateTimeOffset projectTime)
    {
        if (!ProjectRange.Contains(projectTime))
            throw new ArgumentOutOfRangeException(nameof(projectTime));

        return projectTime.ToUniversalTime() - Offset;
    }

    internal TimelineSegment Clip(TimeRange projectRange) =>
        new(Recording, projectRange.Shift(-Offset), Offset);
}
