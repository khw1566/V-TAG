namespace VTag.Tracking;

public sealed partial class CameraTracker
{
    private void ObserveZones(TrackState track, Observation current, ResultBuilder result)
    {
        for (int index = 0; index < track.Zones.Count; index++)
        {
            InterestZone zone = state.Options.Zones[index];
            ZoneState status = track.Zones[index];
            bool? inside = TrackingGeometry.Contains(zone, current.Detection.Box.Foot);
            if (inside is null)
            {
                status.PendingHits = 0;
                continue;
            }

            if (status.Inside is null || status.Inside == inside)
            {
                status.Inside = inside;
                status.LastStable = current;
                status.PendingHits = 0;
                if (inside == true)
                {
                    status.FirstInside ??= current;
                    status.LastInside = current;
                }
                continue;
            }

            if (++status.PendingHits < state.Options.ZoneConfirmationFrames)
                continue;

            Observation before = status.LastStable!;
            status.Inside = inside;
            status.LastStable = current;
            status.PendingHits = 0;
            if (zone.Kind == ZoneKind.Approach)
            {
                if (inside == true && !status.Approached)
                {
                    status.Approached = true;
                    RecordEvent(track, result, TrackingEventKind.Approach, zone.Id, current.Position.ProjectTime,
                        before, current, current);
                }
                continue;
            }

            if (inside == true)
            {
                status.Entry = current;
                status.FirstInside = current;
                status.LastInside = current;
                RecordEvent(track, result, TrackingEventKind.Entry, zone.Id, current.Position.ProjectTime,
                    before, current, current);
            }
            else
            {
                RecordEvent(track, result, TrackingEventKind.Exit, zone.Id, current.Position.ProjectTime,
                    before, current, current);
                RecordDwell(track, result, zone.Id, status, current);
                status.Entry = null;
                status.FirstInside = null;
                status.LastInside = null;
            }
        }
    }

    private void ObserveLines(TrackState track, Observation current, ResultBuilder result)
    {
        for (int index = 0; index < track.Lines.Count; index++)
        {
            CountingLine line = state.Options.Lines[index];
            LineState status = track.Lines[index];
            double distance = TrackingGeometry.SignedDistance(line, current.Detection.Box.Foot);
            int side = Math.Sign(distance);
            if (status.Side != 0)
            {
                double previousDistance = TrackingGeometry.SignedDistance(line, track.Last.Detection.Box.Foot);
                if (side == status.Side)
                    status.Pending = null;
                else if (side != 0 && (Math.Sign(previousDistance) == status.Side || previousDistance == 0))
                    status.Pending = FindIntersection(line, track.Last, current, previousDistance, distance);
            }

            if (Math.Abs(distance) <= state.Options.LineDeadband)
                continue;

            if (status.Side == -side)
            {
                CrossingDirection direction = side > 0
                    ? CrossingDirection.NegativeToPositive
                    : CrossingDirection.PositiveToNegative;
                if (status.Armed && status.Pending is { } crossing && (line.Direction is null || line.Direction == direction))
                {
                    RecordEvent(track, result, TrackingEventKind.Crossing, line.Id, crossing.Time,
                        crossing.Before, crossing.After, crossing.ScoreSource, direction);
                }

                status.Armed = false;
                status.Pending = null;
            }

            status.Side = side;
            status.Armed |= Math.Abs(distance) >= state.Options.LineRearmDistance;
        }
    }

    private static LineIntersection? FindIntersection(
        CountingLine line, Observation before, Observation after, double previousDistance, double distance)
    {
        double fraction = previousDistance / (previousDistance - distance);
        if (!TrackingGeometry.IntersectsSegment(line, before.Detection.Box.Foot, after.Detection.Box.Foot, fraction))
            return null;

        TimeSpan interval = after.Position.ProjectTime - before.Position.ProjectTime;
        long ticks = (long)Math.Round(interval.Ticks * fraction);
        var time = before.Position.ProjectTime.AddTicks(ticks);
        return new LineIntersection(time, before, after, fraction <= 0.5 ? before : after);
    }

    private void CloseTrack(TrackState track, ResultBuilder result)
    {
        if (track.ConfirmedAt is not { } confirmation)
            return;

        for (int index = 0; index < track.Zones.Count; index++)
        {
            InterestZone zone = state.Options.Zones[index];
            ZoneState status = track.Zones[index];
            if (zone.Kind == ZoneKind.Occupancy && status.Inside == true)
                RecordDwell(track, result, zone.Id, status, exit: null);
        }

        result.Appearances.Add(new Appearance(new TrackKey(Scope, track.Id), track.First, confirmation, track.Last, IsClosed: true));
    }

    private void RecordEvent(TrackState track, ResultBuilder result, TrackingEventKind kind, string featureId,
        DateTimeOffset time, Observation before, Observation after, Observation scoreSource,
        CrossingDirection? direction = null)
    {
        var key = new TrackResultKey(new TrackKey(Scope, track.Id), track.NextSequence++);
        var trackingEvent = new TrackingEvent(key, kind, featureId, time, before, after, scoreSource, direction);
        (track.ConfirmedAt is null ? track.PendingEvents : result.Events).Add(trackingEvent);
    }

    private void RecordDwell(TrackState track, ResultBuilder result, string zoneId, ZoneState status, Observation? exit)
    {
        var key = new TrackResultKey(new TrackKey(Scope, track.Id), track.NextSequence++);
        var dwell = new Dwell(key, zoneId, status.Entry, exit, status.FirstInside!, status.LastInside!);
        (track.ConfirmedAt is null ? track.PendingDwells : result.Dwells).Add(dwell);
    }
}
