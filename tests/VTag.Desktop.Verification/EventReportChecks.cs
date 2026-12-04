using System.Globalization;
using System.IO;
using Microsoft.VisualBasic.FileIO;
using VTag.Desktop;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;
using FrameReference = VTag.Media.FrameReference;

internal static class EventReportChecks
{
    internal static void Verify(string root)
    {
        var zero = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(9));
        var start = zero.AddSeconds(15);
        var end = zero.AddSeconds(135);
        var gate = new Camera(1, "정문");
        var exit = new Camera(2, "후문");
        var source = new FrameReference("media-1", 0, 301, new(1, 25));
        var data = new[]
        {
            Make(1, 20, .70, gate, "Person"),
            Make(2, 32, .65, gate, "Car"),
            Make(3, 35, .6999, gate, "Car"),
            Make(4, 42, .30, gate, "Car", "양→음"),
            Make(5, 55, .90, gate, "Car") with { Review = ReviewState.Excluded },
            Make(6, 77, .89, exit, "Car"),
            Make(7, 135, .95, gate, "Person"),
            new TimelineEvent(gate, zero.AddSeconds(100), source, "수동", "태그, \"메모\"", "첫 줄\n둘째 줄", null)
        };
        var spans = new Dictionary<Camera, IReadOnlyList<AnalysisSpan>>
        {
            [gate] = [new(start, zero.AddSeconds(50), AnalysisState.Completed),
                new(zero.AddSeconds(30), zero.AddSeconds(70), AnalysisState.Completed)],
            [exit] = [new(zero.AddSeconds(65), zero.AddSeconds(95), AnalysisState.Static)]
        };
        var basic = new EventFilter("", null, null, null, ReviewFilter.Included, 70);
        var personAppearance = Observation(8, 21, .35, "Person", "Appearance");
        var personDetection = Observation(9, 22, .75, "Person");
        var carDetection = Observation(10, 23, .80, "Car");
        var carDuplicate = Observation(11, 24, .73, "Car");
        var observations = new[] { personAppearance, personDetection, carDetection, carDuplicate };
        var atHighScore = EventReport.Create(start, end, observations, basic, spans);
        var atLowScore = EventReport.Create(start, end, observations, basic with { MinimumScore = 30 }, spans);
        Check(atHighScore.Events.SequenceEqual([personDetection, carDetection]) &&
            atLowScore.Events.SequenceEqual([personAppearance, carDetection]) &&
            atLowScore.Buckets.All(bucket => bucket.People + bucket.Vehicles == 0),
            "Single detections and stronger later observations appear once without inflating crossing counts");
        var detectionSource = new DetectionSource("run.db", "run", new MediaStream("media-1", 0),
            TimeSpan.Zero, TimeSpan.FromMilliseconds(250));
        var search = new DetectionQuery(detectionSource, new TimeRange(start, end));
        var person = new DetectionBox("사람", .80, new SourceBox(0, 20, 20, 30), "person");
        var car = new DetectionBox("차량", .75, new SourceBox(20, 0, 40, 30), "car");
        var batch = new DetectionBatch(search,
        [
            new(300, [person, car]),
            new(306, [person with { Box = person.Box with { X = 12 } }, car with { Score = .70 }]),
            new(326, [person, car])
        ]);
        var between = batch.BoxesAt(source with { Pts = 303 }).ToArray();
        Check(between.Length == 2 && between.All(box => box.Interpolated) && between[0].Box.X == 6 &&
            between[1].Score == .70 && batch.BoxesAt(source with { Pts = 300 }).All(box => !box.Interpolated) &&
            !batch.BoxesAt(source with { Pts = 316 }).Any(), "Playback fills only short gaps of the same tracked object");
        EventReport Report(EventFilter filter) => EventReport.Create(start, end, data, filter, spans,
            [new(gate, "통과 없음")]);

        var at70 = Report(basic);
        var at60 = Report(basic with { MinimumScore = 60 });
        var at30 = Report(basic with { MinimumScore = 30 });
        Check(at70.Events.Length == 3 && at60.Events.Length == 5 && at30.Events.Length == 6,
            "30, 65, 69.99 and 70 boundaries use the raw score; an exact end-boundary event is omitted");
        Check(at70.Buckets.Sum(item => item.People + item.Vehicles) == 2 &&
            at60.Buckets.Sum(item => item.People + item.Vehicles) == 4 &&
            at30.Buckets.Sum(item => item.People + item.Vehicles) == 5, "Graph total matches filtered crossings");
        Check(at60.Buckets.Length == 3 && at60.Buckets[0].Start == start && at60.Buckets[^1].End == end &&
            at60.Buckets.Select(item => item.Analyzed.TotalSeconds).SequenceEqual([45d, 40d, 0d]) &&
            at60.Buckets.Select(item => item.Missing.TotalSeconds).SequenceEqual([45d, 80d, 30d]),
            "Minute boundaries clip to the range and coverage merges overlapping spans only within each camera");
        Check(at60.Buckets[0].Cameras[0].Lines.Single(line => line.Feature == "통과 없음").Vehicles == 0 &&
            at60.Buckets.Last().Cameras.All(item => item.Analyzed == TimeSpan.Zero),
            "A configured line can have zero counts and absent data stays distinct");
        Check(Report(basic with { MinimumScore = 30, ObjectClass = "Car", Action = "Crossing",
            Direction = "PositiveToNegative" }).Events.Single().RawScore == .30 &&
            Report(basic with { Review = ReviewFilter.Excluded }).Events.Single().RawScore == .90 &&
            Report(basic with { Query = "둘째 줄" }).Events.Single().Score is null,
            "Class, action, direction, review and manual search share the report filter");
        var hourly = EventReport.Create(zero, zero.AddHours(5), data, basic, spans);
        Check(hourly.Buckets.Length == 5 && hourly.Buckets[0].End - hourly.Buckets[0].Start == TimeSpan.FromHours(1),
            "Wide timeline uses hour buckets for both chart and export");

        string events = Path.Combine(root, "events.csv");
        EventCsv.Save(events, writer => EventCsv.WriteEvents(writer, at60, "display-v2",
            item => (item.Time.AddSeconds(-10), "recorded, manual.mp4")));
        var rows = Parse(events);
        Check(File.ReadAllBytes(events).Take(3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }) &&
            rows.Length == at60.Events.Length + 1 && rows[2][15] == "0.65" &&
            rows[2][7] == "301" && rows[2][18] == "model" && rows[2][20] == "display-v2" &&
            rows[^1][21] == "태그, \"메모\"" && rows[^1][22] == "첫 줄\n둘째 줄",
            "Event CSV preserves source, raw score, versions and quoted multiline text");
        string flow = Path.Combine(root, "flow.csv");
        EventCsv.Save(flow, writer => EventCsv.WriteFlow(writer, at60));
        var flowRows = Parse(flow).Skip(1).ToArray();
        Check(flowRows.Sum(row => int.Parse(row[4], CultureInfo.InvariantCulture) + int.Parse(row[5], CultureInfo.InvariantCulture)) ==
            at60.Buckets.Sum(item => item.People + item.Vehicles) &&
            flowRows.Any(row => row[3] == "통과 없음" && row[4] == "0" && row[5] == "0" && row[6] == "45") &&
            flowRows.Any(row => row[6] == "0" && row[7] == "15"), "Flow CSV values match the chart and separate zero from missing");
        Console.WriteLine("PASS event filters, score boundaries, shared graph/CSV counts, coverage and CSV round-trip.");

        TimelineEvent Observation(int key, int seconds, double score, string type, string action = "Detection")
        {
            var item = Make(key, seconds, score, gate, type);
            return item with { CountsInGraph = false, Evidence = item.Evidence! with { Action = action, Direction = null } };
        }

        TimelineEvent Make(int key, int seconds, double score, Camera camera, string type, string direction = "음→양")
        {
            var time = zero.AddSeconds(seconds);
            var kind = type == "Person" ? "사람" : "차량";
            return new TimelineEvent(camera, time, source, kind, $"{kind} 통과", "정문, 계수선",
                (int)Math.Round(score * 100), score, Evidence: new(new EventIdentity(Guid.Empty, 0, key.ToString()),
                time.AddSeconds(-10), "recorded.mp4", type, "Crossing",
                direction == "음→양" ? "NegativeToPositive" : "PositiveToNegative", "계수선", "track",
                "run", "model", "source-v1"));
        }
    }

    private static string[][] Parse(string file)
    {
        using var parser = new TextFieldParser(file);
        parser.SetDelimiters(",");
        parser.TrimWhiteSpace = false;
        var rows = new List<string[]>();
        while (!parser.EndOfData)
            rows.Add(parser.ReadFields()!);
        return rows.ToArray();
    }

    private static void Check(bool valid, string message)
    {
        if (!valid)
            throw new InvalidOperationException(message);
    }
}
