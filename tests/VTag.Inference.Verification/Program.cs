using System.Diagnostics;
using VTag.Inference;

var mediaId = new Guid("8dfafe1d-8dda-4e68-8eaa-4d8a841f7ea4");
var options = new YoloOptions { ModelVersion = "synthetic-v1", InputWidth = 32, InputHeight = 32 };
using var detector = new CpuYoloDetector(Path.Combine(AppContext.BaseDirectory, "synthetic-detector.onnx"), options);
var standalone = Frame(0, 255, new byte[68 * 8]);
var detections = detector.Detect(standalone);
Require(detections.Select(detection => detection.Score).SequenceEqual([0.70f, 0.65f, 0.30f]),
    "Storage floor, raw scores and class-aware suppression");
Require(detections.Select(detection => detection.Class)
    .SequenceEqual([ObjectClass.Person, ObjectClass.Car, ObjectClass.Person]), "Target COCO classes");
Require(detections[0].Box == new PixelBox(2, 2, 6, 6) &&
    detections[2].Box == new PixelBox(0, 0, 1.5f, 1.5f), "Inverse letterbox and clipping");
Require(detections.All(detection => detection.Source == standalone.Source &&
    detection.ModelVersion == options.ModelVersion), "Source PTS, timebase and model version");
Require(detections.Count(detection => detection.Score >= 0.70f) == 1 &&
    detections.Count(detection => detection.Score >= 0.60f) == 2, "Re-filtering stored scores");
foreach (var format in new[] { PixelFormat.Rgb24, PixelFormat.Bgr24 })
{
    int redOffset = format == PixelFormat.Rgb24 ? 0 : 2;
    var pixels = new byte[16 * 8 * 3];
    for (int pixel = redOffset; pixel < pixels.Length; pixel += 3)
        pixels[pixel] = 255;
    var frame = new VideoFrame(standalone.Source, standalone.Elapsed, 16, 8, 48, format, pixels);
    Require(detector.Detect(frame).SequenceEqual(detections), $"{format} channel order");
}

var fullRate = new FrameAnalyzer(detector, new MotionOptions { Enabled = false });
var motion = new FrameAnalyzer(detector, new MotionOptions());
var full = await Run(fullRate);
var selected = await Run(motion);
Require(full.Count == 60 && selected.Count == 60, "Comparable PTS sampling with variable frame spacing");
Require(full.Select(result => result.Source).SequenceEqual(selected.Select(result => result.Source)),
    "Selection preserves source order");
Require(selected.Where(result => result.Selection != FrameSelection.Skipped)
    .All(result => result.Detections.SequenceEqual(full.Single(other => other.Source == result.Source).Detections)),
    "Selected frames have identical detections with a reused input buffer");
Require(selected[0].Selection == FrameSelection.StaticSample &&
    selected[10].Selection == FrameSelection.Dynamic &&
    selected[17].Selection == FrameSelection.Dynamic &&
    selected[18].Selection == FrameSelection.Skipped &&
    selected[37].Selection == FrameSelection.StaticSample, "Static fallback, pre-roll and post-roll");
Require(CarHits(full) == 2 && CarHits(selected) == CarHits(full), "Synthetic vehicle hit frames retained");
Require(Calls(full) == 60 && Calls(selected) == 11, "Model calls with and without motion selection");

var region = new FrameAnalyzer(detector, new MotionOptions { Region = new(0.5, 0, 1, 1) });
var outsideRegion = await Run(region, leftOnly: true);
Require(outsideRegion.All(result => result.Selection != FrameSelection.Dynamic), "Motion outside the ROI");

using (var canceled = new CancellationTokenSource())
{
    await using var enumerator = motion.AnalyzeAsync(Sequence(), canceled.Token).GetAsyncEnumerator();
    Require(await enumerator.MoveNextAsync(), "Analysis supplies a first result");
    canceled.Cancel();
    try
    {
        await enumerator.MoveNextAsync();
        throw new InvalidOperationException("Canceled analysis continued.");
    }
    catch (OperationCanceledException) when (canceled.IsCancellationRequested)
    {
    }
}

const int repetitions = 20;
double fullMs = await Measure(fullRate);
double selectedMs = await Measure(motion);
Console.WriteLine("CPU ONNX, coordinate mapping, score boundaries, motion selection and cancellation passed.");
Console.WriteLine($"Selection off: {Calls(full)}/{full.Count} model calls, {CarHits(full)} vehicle hit frames, {fullMs:F2} ms/run.");
Console.WriteLine($"Selection on:  {Calls(selected)}/{selected.Count} model calls, {CarHits(selected)} vehicle hit frames, {selectedMs:F2} ms/run.");

async Task<double> Measure(FrameAnalyzer analyzer)
{
    var timer = Stopwatch.StartNew();
    for (int index = 0; index < repetitions; index++)
        await Run(analyzer);
    return timer.Elapsed.TotalMilliseconds / repetitions;
}

async Task<List<FrameAnalysis>> Run(FrameAnalyzer analyzer, bool leftOnly = false)
{
    var results = new List<FrameAnalysis>();
    await foreach (var result in analyzer.AnalyzeAsync(Sequence(leftOnly)))
        results.Add(result);
    return results;
}

async IAsyncEnumerable<VideoFrame> Sequence(bool leftOnly = false)
{
    await Task.CompletedTask;
    var buffer = new byte[68 * 8];
    for (int index = 0; index < 60; index++)
    {
        byte red = index switch { 12 => 100, 13 or 14 => 255, _ => 0 };
        yield return Frame(index, red, buffer, leftOnly);
    }
}

VideoFrame Frame(int index, byte red, byte[] buffer, bool leftOnly = false)
{
    long pts = index * 250L + (index % 2) * 30;
    for (int y = 0; y < 8; y++)
    {
        for (int x = 0; x < 16; x++)
        {
            int pixel = y * 68 + x * 4;
            buffer[pixel + 2] = leftOnly && x >= 8 ? (byte)0 : red;
            buffer[pixel + 3] = 255;
        }
    }

    return new VideoFrame(new FrameReference(mediaId, 1, pts - 1200, 1, 1000),
        TimeSpan.FromMilliseconds(pts), 16, 8, 68, PixelFormat.Bgra32, buffer);
}

static int Calls(List<FrameAnalysis> frames) => frames.Count(frame => frame.Selection != FrameSelection.Skipped);
static int CarHits(List<FrameAnalysis> frames) =>
    frames.Count(frame => frame.Detections.Any(detection => detection.Class == ObjectClass.Car));

static void Require(bool condition, string check)
{
    if (!condition)
        throw new InvalidOperationException(check);
}
