// Runs VTag.Inference.CpuYoloDetector on raw BGR24 frames from stdin and prints detections as JSON lines.
// stdin: repeated [int32 width][int32 height][width*height*3 BGR bytes]. Used by evaluate_cs.py.
// args: model.onnx tileColumns tileRows [threads] [scoreFloor]
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VTag.Inference;

var options = new YoloOptions
{
    ModelVersion = "harness", InputWidth = 416, InputHeight = 416,
    TileColumns = int.Parse(args[1], CultureInfo.InvariantCulture),
    TileRows = int.Parse(args[2], CultureInfo.InvariantCulture),
    CpuThreads = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 4,
    StorageScore = args.Length > 4 ? float.Parse(args[4], CultureInfo.InvariantCulture) : 0.05f
};
using var detector = new CpuYoloDetector(args[0], options);
using var input = Console.OpenStandardInput();
using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
var header = new byte[8];
var id = Guid.NewGuid();
while (true)
{
    try { input.ReadExactly(header); }
    catch (EndOfStreamException) { break; }
    int width = BitConverter.ToInt32(header, 0), height = BitConverter.ToInt32(header, 4);
    var pixels = new byte[width * height * 3];
    input.ReadExactly(pixels);
    var frame = new VideoFrame(new FrameReference(id, 0, 0, 1, 1), TimeSpan.Zero, width, height, width * 3,
        PixelFormat.Bgr24, pixels);
    var clock = Stopwatch.StartNew();
    var detections = detector.Detect(frame);
    double ms = clock.Elapsed.TotalMilliseconds;
    output.WriteLine(JsonSerializer.Serialize(new
    {
        ms,
        d = detections.Select(x => new object[] { x.Score, x.Class.ToString().ToLowerInvariant(),
            x.Box.Left, x.Box.Top, x.Box.Right, x.Box.Bottom })
    }));
}
