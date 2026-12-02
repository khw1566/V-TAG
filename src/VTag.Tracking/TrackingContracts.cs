namespace VTag.Tracking;

public sealed record TrackingScope(string RunId, string CameraId);

public readonly record struct ImagePoint(double X, double Y);

public readonly record struct ObjectBox(double X, double Y, double Width, double Height)
{
    internal ImagePoint Foot => new(X + Width / 2, Y + Height);
    internal double Area => Width * Height;
}

public sealed record FramePosition(
    string MediaId, int StreamId, long Pts, int TimeBaseNumerator, int TimeBaseDenominator,
    DateTimeOffset ProjectTime);

public enum ObjectKind { Person, Vehicle, Unknown }
public enum ZoneKind { Approach, Occupancy }
public enum CrossingDirection { NegativeToPositive, PositiveToNegative }
public enum TrackingEventKind { Approach, Entry, Exit, Crossing }

public sealed record Detection(
    ObjectKind Kind, string ClassLabel, double Score, string ModelVersion, ObjectBox Box,
    double? Sharpness = null, double? Occlusion = null);

public sealed record DetectionFrame(FramePosition Position, IReadOnlyList<Detection> Detections);
public sealed record Observation(FramePosition Position, Detection Detection);

public sealed record InterestZone(string Id, ZoneKind Kind, IReadOnlyList<ImagePoint> Vertices);
public sealed record CountingLine(
    string Id, ImagePoint Start, ImagePoint End, CrossingDirection? Direction = null);

public sealed record TrackingOptions
{
    public int ConfirmationFrames { get; init; } = 2;
    public int ZoneConfirmationFrames { get; init; } = 2;
    public TimeSpan MaximumObservationGap { get; init; } = TimeSpan.FromSeconds(6);
    public double MinimumScore { get; init; } = 0.30;
    public double MaximumAssociationDistance { get; init; } = 1.25;
    public double LineDeadband { get; init; } = 2;
    public double LineRearmDistance { get; init; } = 8;
    public double CropPaddingFraction { get; init; } = 0.10;
    public IReadOnlyList<InterestZone> Zones { get; init; } = [];
    public IReadOnlyList<CountingLine> Lines { get; init; } = [];
}

public sealed record TrackKey(TrackingScope Scope, long Id);
public sealed record TrackResultKey(TrackKey Track, long Sequence);
public sealed record CaptureKey(TrackKey Track, int Slot);

public sealed record TrackedDetection(Observation Observation, TrackKey Track, bool IsConfirmed);
public sealed record Appearance(TrackKey Track, Observation First, Observation ConfirmedAt,
    Observation Last, bool IsClosed);
public sealed record CaptureRequest(CaptureKey Key, Observation Source, double PaddingFraction);
public sealed record TrackingEvent(
    TrackResultKey Key, TrackingEventKind Kind, string FeatureId, DateTimeOffset Time,
    Observation Before, Observation After, Observation ScoreSource, CrossingDirection? Direction = null)
{
    public double Score => ScoreSource.Detection.Score;
}

public sealed record Dwell(
    TrackResultKey Key, string ZoneId, Observation? Entry, Observation? Exit,
    Observation FirstInside, Observation LastInside)
{
    public TimeSpan? Duration => Entry is null || Exit is null
        ? null
        : Exit.Position.ProjectTime - Entry.Position.ProjectTime;
}

public sealed record ObservedTrack(TrackKey Track, Observation Observation, IReadOnlyList<string> OccupiedZoneIds);

public sealed class TrackingResult
{
    public IReadOnlyList<TrackedDetection> Detections { get; init; } = [];
    public IReadOnlyList<ObservedTrack> ObservedTracks { get; init; } = [];
    public IReadOnlyList<Appearance> Appearances { get; init; } = [];
    public IReadOnlyList<CaptureRequest> Captures { get; init; } = [];
    public IReadOnlyList<TrackingEvent> Events { get; init; } = [];
    public IReadOnlyList<Dwell> Dwells { get; init; } = [];
}
