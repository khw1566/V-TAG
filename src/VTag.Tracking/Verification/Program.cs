using System.Text.Json;
using VTag.Tracking;

var scope = new TrackingScope("run-01", "camera-01");
var options = new TrackingOptions
{
    Zones =
    [
        Rectangle("approach", ZoneKind.Approach, 44, 90),
        Rectangle("gate", ZoneKind.Occupancy, 60, 90)
    ],
    Lines =
    [
        new("gate", new(50, 0), new(50, 100)),
        new("outbound", new(50, 0), new(50, 100), CrossingDirection.NegativeToPositive),
        new("short", new(50, 0), new(50, 20))
    ]
};

DetectionFrame[] route =
[
    Frame(0, At(30, 0.30), At(110, 0.299)),
    Frame(1, At(40, 0.70)),
    Frame(2, At(49, 0.65, 21)),
    Frame(4, At(51, 0.70, 22)),
    Frame(5, At(54, 0.80, 23)),
    Frame(6, At(49, 0.65)),
    Frame(7, At(51, 0.75)),
    Frame(8, At(47, 0.75)),
    Frame(9, At(60, 0.70)),
    Frame(10, At(66, 0.71)),
    Frame(11, At(70, 0.72)),
    Frame(12, At(67, 0.73), media: "adjacent-file"),
    Frame(13, At(57, 0.74), media: "adjacent-file"),
    Frame(14, At(45, 0.75), media: "adjacent-file"),
    Frame(15, At(41, 0.76), media: "adjacent-file"),
    Frame(16, At(52, 0.77), media: "adjacent-file"),
    Frame(17, At(64, 0.78), media: "adjacent-file"),
    Frame(18, At(67, 0.79), media: "adjacent-file")
];

TrackingResult[] routeResults = VerifyEveryRestore(route, options);
TrackingEvent[] events = routeResults.SelectMany(result => result.Events).ToArray();
Check(routeResults[0].Detections.Single().Observation.Detection.Score == 0.30, "30% floor is inclusive");
Appearance next = routeResults[1].Appearances.Single();
Check(next.First.Position.Pts == 0 && next.ConfirmedAt.Position.Pts == 1_000, "first and confirmation positions");
Check(routeResults.Take(route.Length).SelectMany(result => result.Appearances).Select(item => item.Track).Distinct().Count() == 1,
    "continuous track crosses an adjacent file");
Check(routeResults[0].ObservedTracks.Count == 0 && routeResults[1].ObservedTracks.Count == 1, "confirmed occupancy only");
Check(routeResults[11].ObservedTracks.Single().OccupiedZoneIds.SequenceEqual(["gate"]), "occupied zone");
Check(routeResults[14].ObservedTracks.Single().OccupiedZoneIds.Count == 0, "exit clears occupancy");

TrackingEvent[] crossings = events.Where(item => item.Kind == TrackingEventKind.Crossing && item.FeatureId == "gate").ToArray();
Check(crossings.Select(item => item.Direction).SequenceEqual([
    CrossingDirection.PositiveToNegative, CrossingDirection.NegativeToPositive, CrossingDirection.PositiveToNegative
]), "crossings rearm and suppress jitter");
Check(crossings[0].Time == Frame(3).Position.ProjectTime
    && crossings[0].Before.Position.Pts == 2_000 && crossings[0].After.Position.Pts == 4_000
    && crossings[0].Score == 0.65 && crossings[0].ScoreSource == crossings[0].Before, "variable cadence and earlier score on a tie");
Check(crossings[1].Score == 0.75 && crossings[1].ScoreSource == crossings[1].After, "nearest score from after crossing");
Check(events.Count(item => item.FeatureId == "outbound") == 1 && events.All(item => item.FeatureId != "short"),
    "line direction and finite endpoints");
Check(events.Count(item => item.Kind == TrackingEventKind.Approach) == 1, "approach only once per track and zone");
Check(events.Count(item => item.Kind == TrackingEventKind.Entry) == 2
    && events.Count(item => item.Kind == TrackingEventKind.Exit) == 1, "debounced zone transitions");

Dwell[] dwells = routeResults.SelectMany(result => result.Dwells).ToArray();
Check(dwells.Length == 2 && dwells[0].Duration == TimeSpan.FromSeconds(3)
    && dwells[1].Entry is not null && dwells[1].Exit is null && dwells[1].Duration is null, "complete and truncated dwell");
Check(events.Select(item => item.Key).Concat(dwells.Select(item => item.Key)).Distinct().Count() == events.Length + dwells.Length,
    "event and dwell keys are unique");

CaptureRequest[] captures = routeResults.SelectMany(result => result.Captures).ToArray();
CaptureRequest[] storedCaptures = captures.GroupBy(item => item.Key).Select(group => group.Last()).ToArray();
Check(storedCaptures.Length == 3 && storedCaptures.Single(item => item.Key.Slot == 0).Source.Position.Pts == 0
    && storedCaptures.Where(item => item.Key.Slot > 0).Select(item => item.Source.Position.Pts).Order().SequenceEqual([4_000L, 5_000L]),
    "first capture and two best replacement slots");

DetectionFrame[] pending =
[
    Frame(0, At(40, 0.3)),
    Frame(1, At(48, 0.7, 25)),
    Frame(2, At(52, 0.65)),
    Frame(3, At(55, 0.8)),
    Frame(4, At(58, 0.75))
];
TrackingResult[] delayed = VerifyEveryRestore(pending, options with { ConfirmationFrames = 5 });
Check(delayed.Take(4).All(result => result.Events.Count == 0 && result.Captures.Count == 0), "tentative track hides events and captures");
Check(delayed[4].Events.Count == 2 && delayed[4].Captures.Single(item => item.Key.Slot == 1).Source.Position.Pts == 1_000,
    "confirmation flushes buffered events and representative");

var interrupted = new CameraTracker(scope, options);
interrupted.ProcessFrame(Frame(0, At(70, 0.70)));
TrackingResult initial = interrupted.ProcessFrame(Frame(1, At(70, 0.75)));
Check(initial.Events.Count == 0 && initial.ObservedTracks.Single().OccupiedZoneIds.Contains("gate"),
    "starts inside without inventing entry");
TrackingResult cut = interrupted.EndContinuity();
Check(cut.Dwells.Single().Entry is null && cut.Dwells.Single().Exit is null && cut.Appearances.Single().IsClosed,
    "gap records incomplete dwell");
interrupted = CameraTracker.Restore(scope, interrupted.CreateCheckpoint());
Check(interrupted.EndContinuity().Dwells.Count == 0, "gap can be replayed without duplicate closure");
interrupted.ProcessFrame(Frame(2, At(70, 0.70)));
TrackingResult fresh = interrupted.ProcessFrame(Frame(3, At(70, 0.75)));
Check(fresh.Appearances.Single().Track.Id == 2, "gap allocates a new track");
TrackingResult expired = interrupted.ProcessFrame(Frame(10));
Check(expired.Dwells.Count == 1 && expired.Appearances.Single().IsClosed, "elapsed time expires a confirmed track");

var missed = new CameraTracker(scope, options);
missed.ProcessFrame(Frame(0, At(70, 0.70)));
missed.ProcessFrame(Frame(1));
Check(missed.ProcessFrame(Frame(2, At(70, 0.70))).Appearances.Count == 0, "miss resets tentative confirmation");
Check(missed.ProcessFrame(Frame(3, At(70, 0.70))).Appearances.Single().Track.Id == 2, "tentative ID is not reused");
missed.ProcessFrame(Frame(4, At(59, 0.70)));
missed.ProcessFrame(Frame(5));
Check(missed.ProcessFrame(Frame(6, At(58, 0.70))).Events.Count == 0, "miss breaks the zone confirmation streak");
Check(missed.ProcessFrame(Frame(7, At(58, 0.70))).Events.Single().Kind == TrackingEventKind.Exit, "zone transition after fresh streak");

var multiple = new CameraTracker(scope, options);
long[] ids = multiple.ProcessFrame(Frame(0, At(40, 0.7), At(53, 0.7))).Detections.Select(item => item.Track.Id).ToArray();
Check(multiple.ProcessFrame(Frame(1, At(51, 0.7), At(42, 0.7))).Detections.Select(item => item.Track.Id)
    .SequenceEqual(ids.Reverse()), "one-to-one association independent of input ordering with distinct distances");

byte[] checkpoint = multiple.CreateCheckpoint();
Expect<ArgumentException>(() => multiple.ProcessFrame(Frame(1)), "rejects replayed frame");
Expect<ArgumentException>(() => multiple.ProcessFrame(Frame(2, At(40, 0.7), At(50, double.NaN))), "rejects malformed frame");
Expect<OperationCanceledException>(() => multiple.ProcessFrame(Frame(2), new CancellationToken(canceled: true)), "cancels at frame boundary");
Expect<ArgumentException>(() => CameraTracker.Restore(scope with { CameraId = "camera-02" }, checkpoint), "rejects other camera checkpoint");
Check(multiple.CreateCheckpoint().SequenceEqual(checkpoint), "rejected operations leave state unchanged");

Console.WriteLine($"Tracking verification passed with {route.Length + pending.Length + 2} checkpoint positions.");

TrackingResult[] VerifyEveryRestore(DetectionFrame[] frames, TrackingOptions settings)
{
    var continuous = new CameraTracker(scope, settings);
    var expected = frames.Select(frame => continuous.ProcessFrame(frame)).ToList();
    expected.Add(continuous.EndContinuity());
    byte[] expectedResult = JsonSerializer.SerializeToUtf8Bytes(expected);
    byte[] expectedCheckpoint = continuous.CreateCheckpoint();
    for (int split = 0; split <= frames.Length; split++)
    {
        var first = new CameraTracker(scope, settings);
        var combined = frames.Take(split).Select(frame => first.ProcessFrame(frame)).ToList();
        var resumed = CameraTracker.Restore(scope, first.CreateCheckpoint());
        combined.AddRange(frames.Skip(split).Select(frame => resumed.ProcessFrame(frame)));
        combined.Add(resumed.EndContinuity());
        Check(JsonSerializer.SerializeToUtf8Bytes(combined).SequenceEqual(expectedResult), $"result equivalence at frame {split}");
        Check(resumed.CreateCheckpoint().SequenceEqual(expectedCheckpoint), $"checkpoint equivalence at frame {split}");
    }

    return expected.ToArray();
}

static InterestZone Rectangle(string id, ZoneKind type, double left, double right) =>
    new(id, type, [new(left, 20), new(right, 20), new(right, 100), new(left, 100)]);

static Detection At(double x, double score, double width = 20) =>
    new(ObjectKind.Vehicle, "car", score, "fixture-v1", new(x - width / 2, 20, width, 30));

static DetectionFrame Frame(int second, Detection? first = null, Detection? secondDetection = null, string media = "first-file")
{
    var time = new DateTimeOffset(2026, 12, 2, 23, 59, 58, TimeSpan.FromHours(9)).AddSeconds(second);
    Detection?[] detections = [first, secondDetection];
    long pts = (second - (media == "adjacent-file" ? 12 : 0)) * 1_000L;
    return new DetectionFrame(new FramePosition(media, 0, pts, 1, 1_000, time), detections.OfType<Detection>().ToArray());
}

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
}

static void Expect<T>(Action action, string description) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }

    throw new InvalidOperationException(description);
}
