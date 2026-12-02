namespace VTag.Tracking;

internal sealed class TrackingState
{
    public required int Version { get; init; }
    public required TrackingScope Scope { get; init; }
    public required TrackingOptions Options { get; init; }
    public DateTimeOffset? LastFrameTime { get; set; }
    public long NextTrackId { get; set; } = 1;
    public List<TrackState> Tracks { get; init; } = [];
}

internal sealed class TrackState
{
    public required long Id { get; init; }
    public required Observation First { get; init; }
    public required Observation Last { get; set; }
    public Observation? ConfirmedAt { get; set; }
    public int Hits { get; set; }
    public long NextSequence { get; set; } = 1;
    public List<ZoneState> Zones { get; init; } = [];
    public List<LineState> Lines { get; init; } = [];
    public Dictionary<int, Observation> Representatives { get; init; } = [];
    public List<TrackingEvent> PendingEvents { get; init; } = [];
    public List<Dwell> PendingDwells { get; init; } = [];
}

internal sealed class ZoneState
{
    public bool? Inside { get; set; }
    public bool Approached { get; set; }
    public int PendingHits { get; set; }
    public Observation? LastStable { get; set; }
    public Observation? Entry { get; set; }
    public Observation? FirstInside { get; set; }
    public Observation? LastInside { get; set; }
}

internal sealed class LineState
{
    public int Side { get; set; }
    public bool Armed { get; set; }
    public LineIntersection? Pending { get; set; }
}

internal sealed record LineIntersection(DateTimeOffset Time, Observation Before, Observation After,
    Observation ScoreSource);
