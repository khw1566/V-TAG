using System.Text.Json;

namespace VTag.Tracking;

public sealed partial class CameraTracker
{
    private const int CheckpointVersion = 1;
    private readonly TrackingState state;

    public TrackingScope Scope => state.Scope;

    public CameraTracker(TrackingScope scope, TrackingOptions? options = null)
    {
        ValidateScope(scope);
        options ??= new TrackingOptions();
        ValidateOptions(options);
        state = new TrackingState
        {
            Version = CheckpointVersion,
            Scope = scope,
            Options = options with
            {
                Zones = options.Zones.Select(zone => zone with { Vertices = zone.Vertices.ToArray() }).ToArray(),
                Lines = options.Lines.ToArray()
            }
        };
    }

    private CameraTracker(TrackingState state) => this.state = state;

    public byte[] CreateCheckpoint() => JsonSerializer.SerializeToUtf8Bytes(state);

    public static CameraTracker Restore(TrackingScope scope, ReadOnlySpan<byte> checkpoint)
    {
        ValidateScope(scope);
        TrackingState? restored = JsonSerializer.Deserialize<TrackingState>(checkpoint);
        if (restored is null || restored.Version != CheckpointVersion || restored.Scope != scope)
            throw new ArgumentException("Checkpoint version or tracking scope does not match.", nameof(checkpoint));

        ValidateOptions(restored.Options);
        return new CameraTracker(restored);
    }

    public TrackingResult ProcessFrame(DetectionFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Observation[] observations = ValidateFrame(frame);
        var result = new ResultBuilder();
        ExpireTracks(frame.Position.ProjectTime, result);

        TrackState?[] matches = Associate(observations);
        var matched = matches.OfType<TrackState>().ToHashSet();
        foreach (TrackState track in state.Tracks)
        {
            if (matched.Contains(track))
                continue;

            track.Hits = 0;
            foreach (ZoneState zone in track.Zones)
                zone.PendingHits = 0;
        }
        state.Tracks.RemoveAll(track => track.ConfirmedAt is null && !matched.Contains(track));

        for (int index = 0; index < observations.Length; index++)
        {
            Observation observation = observations[index];
            TrackState track = matches[index] ?? StartTrack(observation);
            Observe(track, observation, result);
        }

        state.LastFrameTime = frame.Position.ProjectTime;
        return result.Build();
    }

    public TrackingResult EndContinuity(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new ResultBuilder();
        foreach (TrackState track in state.Tracks)
            CloseTrack(track, result);

        state.Tracks.Clear();
        return result.Build();
    }

    private Observation[] ValidateFrame(DetectionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(frame.Position);
        ArgumentNullException.ThrowIfNull(frame.Detections);
        FramePosition position = frame.Position;
        ArgumentException.ThrowIfNullOrWhiteSpace(position.MediaId);
        if (position.StreamId < 0 || position.TimeBaseNumerator <= 0 || position.TimeBaseDenominator <= 0
            || position.ProjectTime <= state.LastFrameTime)
            throw new ArgumentException("Frame must have a valid source and follow the last processed frame.", nameof(frame));

        var observations = new List<Observation>();
        foreach (Detection detection in frame.Detections)
        {
            ArgumentNullException.ThrowIfNull(detection);
            ArgumentException.ThrowIfNullOrWhiteSpace(detection.ClassLabel);
            ArgumentException.ThrowIfNullOrWhiteSpace(detection.ModelVersion);
            ObjectBox box = detection.Box;
            if (!Enum.IsDefined(detection.Kind) || !IsUnit(detection.Score)
                || detection.Sharpness is double sharpness && !IsUnit(sharpness)
                || detection.Occlusion is double occlusion && !IsUnit(occlusion)
                || !IsImageCoordinate(box.X) || !IsImageCoordinate(box.Y)
                || !IsImageCoordinate(box.X + box.Width) || !IsImageCoordinate(box.Y + box.Height)
                || box.Width <= 0 || box.Height <= 0 || box.Area <= 0)
                throw new ArgumentException("Detection has invalid coordinates, class, or scores.", nameof(frame));

            if (detection.Score >= state.Options.MinimumScore)
                observations.Add(new Observation(position, detection));
        }

        return observations.ToArray();
    }

    private void ExpireTracks(DateTimeOffset currentTime, ResultBuilder result)
    {
        state.Tracks.RemoveAll(track =>
        {
            if (currentTime - track.Last.Position.ProjectTime <= state.Options.MaximumObservationGap)
                return false;

            CloseTrack(track, result);
            return true;
        });
    }

    private TrackState?[] Associate(Observation[] observations)
    {
        var candidates = new List<(TrackState Track, int Index, double Cost)>();
        foreach (TrackState track in state.Tracks)
        {
            Detection previous = track.Last.Detection;
            for (int index = 0; index < observations.Length; index++)
            {
                Detection current = observations[index].Detection;
                if (previous.Kind != current.Kind)
                    continue;

                double distance = TrackingGeometry.AssociationDistance(previous.Box, current.Box);
                if (distance <= state.Options.MaximumAssociationDistance)
                {
                    double overlap = TrackingGeometry.IntersectionOverUnion(previous.Box, current.Box);
                    candidates.Add((track, index, distance + 1 - overlap));
                }
            }
        }

        var matches = new TrackState?[observations.Length];
        var assigned = new HashSet<long>();
        foreach (var candidate in candidates.OrderBy(item => item.Cost)
                     .ThenBy(item => item.Track.Id).ThenBy(item => item.Index))
        {
            if (matches[candidate.Index] is null && assigned.Add(candidate.Track.Id))
                matches[candidate.Index] = candidate.Track;
        }

        return matches;
    }

    private TrackState StartTrack(Observation observation)
    {
        var track = new TrackState
        {
            Id = state.NextTrackId++,
            First = observation,
            Last = observation
        };
        foreach (InterestZone _ in state.Options.Zones)
            track.Zones.Add(new ZoneState());
        foreach (CountingLine _ in state.Options.Lines)
            track.Lines.Add(new LineState());

        state.Tracks.Add(track);
        return track;
    }

    private void Observe(TrackState track, Observation current, ResultBuilder result)
    {
        TrackKey key = new(Scope, track.Id);
        ObserveZones(track, current, result);
        ObserveLines(track, current, result);
        track.Last = current;
        RecordRepresentative(track, key, current, result);

        if (track.ConfirmedAt is null && ++track.Hits >= state.Options.ConfirmationFrames)
        {
            track.ConfirmedAt = current;
            result.Events.AddRange(track.PendingEvents);
            result.Dwells.AddRange(track.PendingDwells);
            track.PendingEvents.Clear();
            track.PendingDwells.Clear();
            result.Captures.Add(new CaptureRequest(new CaptureKey(key, 0), track.First, state.Options.CropPaddingFraction));
            foreach (var representative in track.Representatives.OrderBy(pair => pair.Key))
                result.Captures.Add(new CaptureRequest(new CaptureKey(key, representative.Key),
                    representative.Value, state.Options.CropPaddingFraction));
        }

        bool confirmed = track.ConfirmedAt is not null;
        result.Detections.Add(new TrackedDetection(current, key, confirmed));
        if (track.ConfirmedAt is { } confirmation)
        {
            result.Appearances.Add(new Appearance(key, track.First, confirmation, current, IsClosed: false));
            var occupied = new List<string>();
            for (int index = 0; index < track.Zones.Count; index++)
            {
                InterestZone zone = state.Options.Zones[index];
                if (zone.Kind == ZoneKind.Occupancy && track.Zones[index].Inside == true)
                    occupied.Add(zone.Id);
            }

            result.ObservedTracks.Add(new ObservedTrack(key, current, occupied));
        }
    }

    private void RecordRepresentative(TrackState track, TrackKey key, Observation current, ResultBuilder result)
    {
        double quality = CaptureQuality(current);
        if (quality <= CaptureQuality(track.First))
            return;

        int slot = track.Representatives.Count + 1;
        if (track.Representatives.Count == 2)
        {
            slot = track.Representatives.OrderBy(pair => CaptureQuality(pair.Value)).ThenBy(pair => pair.Key).First().Key;
            if (quality <= CaptureQuality(track.Representatives[slot]))
                return;
        }

        track.Representatives[slot] = current;
        if (track.ConfirmedAt is not null)
            result.Captures.Add(new CaptureRequest(new CaptureKey(key, slot), current, state.Options.CropPaddingFraction));
    }

    private static double CaptureQuality(Observation observation)
    {
        Detection detection = observation.Detection;
        return Math.Sqrt(detection.Box.Area) * (0.5 + (detection.Sharpness ?? 0.5))
            * (1.5 - (detection.Occlusion ?? 0.5));
    }

    private sealed class ResultBuilder
    {
        public List<TrackedDetection> Detections { get; } = [];
        public List<ObservedTrack> ObservedTracks { get; } = [];
        public List<Appearance> Appearances { get; } = [];
        public List<CaptureRequest> Captures { get; } = [];
        public List<TrackingEvent> Events { get; } = [];
        public List<Dwell> Dwells { get; } = [];

        public TrackingResult Build() => new()
        {
            Detections = Detections,
            ObservedTracks = ObservedTracks,
            Appearances = Appearances,
            Captures = Captures,
            Events = Events,
            Dwells = Dwells
        };
    }
}
