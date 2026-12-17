using System.Buffers;
using Microsoft.ML.OnnxRuntime;

namespace VTag.Inference;

public sealed record YoloOptions
{
    public required string ModelVersion { get; init; }
    public int InputWidth { get; init; } = 640;
    public int InputHeight { get; init; } = 640;
    public int CpuThreads { get; init; } = 2;
    public float StorageScore { get; init; } = 0.30f;
    public float NmsIou { get; init; } = 0.45f;

    /// <summary>
    /// Splits each frame into a grid of overlapping tiles and runs the model on each tile. Small, distant
    /// objects keep more pixels at the model input; the cost grows with the number of tiles.
    /// </summary>
    public int TileColumns { get; init; } = 1;

    public int TileRows { get; init; } = 1;

    /// <summary>Overlap added on each side of an inner tile edge, as a fraction of the longer frame side.</summary>
    public float TileOverlap { get; init; } = 1f / 30;
}

/// <summary>Runs a raw COCO YOLO detection model. The public constructor uses the CPU.</summary>
public sealed class CpuYoloDetector : IFrameDetector, IDisposable
{
    private const int ClassCount = 80;
    private const int FeatureCount = 4 + ClassCount;
    private readonly InferenceSession session;
    private readonly YoloOptions options;
    private readonly string inputName;
    private readonly string[] outputNames;
    private readonly long[] inputShape;
    private readonly int tensorLength;

    public CpuYoloDetector(string modelPath, YoloOptions options) : this(modelPath, options, null)
    {
    }

    public static CpuYoloDetector CreateDirectML(string modelPath, YoloOptions options, GpuAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (!adapter.SupportsDirectML)
            throw new ArgumentException("The selected adapter must support Direct3D 12 hardware acceleration.", nameof(adapter));
        return new CpuYoloDetector(modelPath, options, adapter.Index);
    }

    private CpuYoloDetector(string modelPath, YoloOptions options, int? directMlAdapterIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InputWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InputHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.CpuThreads);
        ValidateProbability(options.StorageScore, nameof(options.StorageScore));
        ValidateProbability(options.NmsIou, nameof(options.NmsIou));
        if (options.TileColumns is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(options), "TileColumns must be between 1 and 4.");
        if (options.TileRows is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(options), "TileRows must be between 1 and 4.");
        if (!float.IsFinite(options.TileOverlap) || options.TileOverlap is < 0 or > 0.25f)
            throw new ArgumentOutOfRangeException(nameof(options), "TileOverlap must be between 0 and 0.25.");
        this.options = options;
        inputShape = [1, 3, options.InputHeight, options.InputWidth];
        tensorLength = checked(3 * options.InputHeight * options.InputWidth);

        using var sessionOptions = new SessionOptions
        {
            IntraOpNumThreads = options.CpuThreads,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        if (directMlAdapterIndex is int index)
        {
            sessionOptions.EnableMemoryPattern = false;
            sessionOptions.AppendExecutionProvider_DML(index);
            sessionOptions.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        }
        session = new InferenceSession(modelPath, sessionOptions);
        try
        {
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                throw new InvalidDataException("The model must have one image input and one raw detection output.");

            var input = session.InputMetadata.Single();
            var output = session.OutputMetadata.Single();
            if (!Matches(input.Value, inputShape) || !Matches(output.Value, [1, FeatureCount, -1]))
                throw new InvalidDataException("Expected float32 tensors [1,3,H,W] and [1,84,N].");

            inputName = input.Key;
            outputNames = [output.Key];
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public IReadOnlyList<Detection> Detect(VideoFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.TileColumns == 1 && options.TileRows == 1)
            return Suppress(DetectCandidates(frame, cancellationToken), cancellationToken);

        var candidates = new List<Detection>();
        foreach (var (left, top, right, bottom) in Tiles(frame.Width, frame.Height))
        {
            var tile = new VideoFrame(frame.Source, frame.Elapsed, right - left, bottom - top, frame.Stride,
                frame.Format, frame.Pixels[(top * frame.Stride + left * frame.BytesPerPixel)..]);
            foreach (var detection in DetectCandidates(tile, cancellationToken))
            {
                var box = detection.Box;
                candidates.Add(detection with
                {
                    Box = new PixelBox(box.Left + left, box.Top + top, box.Right + left, box.Bottom + top)
                });
            }
        }
        return Suppress(candidates, cancellationToken);
    }

    internal IEnumerable<(int Left, int Top, int Right, int Bottom)> Tiles(int width, int height)
    {
        int overlap = (int)Math.Round(Math.Max(width, height) * options.TileOverlap);
        for (int row = 0; row < options.TileRows; row++)
        {
            int top = Math.Max(0, (int)((long)height * row / options.TileRows) - overlap);
            int bottom = Math.Min(height, (int)((long)height * (row + 1) / options.TileRows) + overlap);
            for (int column = 0; column < options.TileColumns; column++)
            {
                int left = Math.Max(0, (int)((long)width * column / options.TileColumns) - overlap);
                int right = Math.Min(width, (int)((long)width * (column + 1) / options.TileColumns) + overlap);
                if (right > left && bottom > top)
                    yield return (left, top, right, bottom);
            }
        }
    }

    private List<Detection> DetectCandidates(VideoFrame frame, CancellationToken cancellationToken)
    {
        float[] buffer = ArrayPool<float>.Shared.Rent(tensorLength);
        try
        {
            var memory = buffer.AsMemory(0, tensorLength);
            var letterbox = YoloPreprocessor.Write(frame, options.InputWidth, options.InputHeight,
                memory.Span, cancellationToken);
            using var input = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, memory, inputShape);
            using var runOptions = new RunOptions();
            using var cancellation = cancellationToken.Register(() => runOptions.Terminate = true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var results = session.Run(runOptions, new Dictionary<string, OrtValue> { [inputName] = input },
                    outputNames);
                var output = results.Single();
                var shape = output.GetTensorTypeAndShape().Shape;
                if (shape.Length != 3 || shape[0] != 1 || shape[1] != FeatureCount)
                    throw new InvalidDataException("The model returned an unexpected detection tensor.");

                return Decode(output.GetTensorDataAsSpan<float>(), checked((int)shape[2]), frame,
                    letterbox, cancellationToken);
            }
            catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    public void Dispose() => session.Dispose();

    private List<Detection> Decode(ReadOnlySpan<float> output, int count, VideoFrame frame,
        Letterbox letterbox, CancellationToken cancellationToken)
    {
        var candidates = new List<Detection>();
        for (int index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int winner = -1;
            float score = float.NegativeInfinity;
            for (int classId = 0; classId < ClassCount; classId++)
            {
                float value = output[(classId + 4) * count + index];
                if (value is >= 0 and <= 1 && value > score)
                {
                    winner = classId;
                    score = value;
                }
            }

            if (score < options.StorageScore || ToObjectClass(winner) is not { } objectClass)
                continue;

            float x = output[index];
            float y = output[count + index];
            float width = output[2 * count + index];
            float height = output[3 * count + index];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(width) ||
                !float.IsFinite(height) || width <= 0 || height <= 0)
                continue;

            var box = new PixelBox(
                Math.Clamp((x - width / 2 - letterbox.Left) / letterbox.ScaleX, 0, frame.Width),
                Math.Clamp((y - height / 2 - letterbox.Top) / letterbox.ScaleY, 0, frame.Height),
                Math.Clamp((x + width / 2 - letterbox.Left) / letterbox.ScaleX, 0, frame.Width),
                Math.Clamp((y + height / 2 - letterbox.Top) / letterbox.ScaleY, 0, frame.Height));
            if (box.Area > 0)
                candidates.Add(new Detection(frame.Source, box, objectClass, score, options.ModelVersion));
        }

        return candidates;
    }

    private IReadOnlyList<Detection> Suppress(List<Detection> candidates, CancellationToken cancellationToken)
    {
        var kept = new List<Detection>();
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Score))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!kept.Any(other => Family(other.Class) == Family(candidate.Class) &&
                other.Box.IntersectionOverUnion(candidate.Box) > options.NmsIou))
                kept.Add(candidate);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return kept.AsReadOnly();
    }

    // The COCO model often scores one road vehicle as car, bus and truck at once. Suppressing across these classes
    // keeps the strongest box, so one vehicle is counted once; two-wheelers and people stay separate.
    private static int Family(ObjectClass objectClass) => objectClass switch
    {
        ObjectClass.Car or ObjectClass.Bus or ObjectClass.Truck => -1,
        _ => (int)objectClass
    };

    private static ObjectClass? ToObjectClass(int id) => id switch
    {
        0 => ObjectClass.Person,
        1 => ObjectClass.Bicycle,
        2 => ObjectClass.Car,
        3 => ObjectClass.Motorcycle,
        5 => ObjectClass.Bus,
        7 => ObjectClass.Truck,
        _ => null
    };

    private static bool Matches(NodeMetadata metadata, ReadOnlySpan<long> expected)
    {
        if (!metadata.IsTensor || metadata.ElementType != typeof(float) ||
            metadata.Dimensions.Length != expected.Length)
            return false;

        for (int index = 0; index < expected.Length; index++)
        {
            int actual = metadata.Dimensions[index];
            if (actual == 0 || (actual > 0 && expected[index] > 0 && actual != expected[index]))
                return false;
        }

        return true;
    }

    private static void ValidateProbability(float value, string name)
    {
        if (!float.IsFinite(value) || value is < 0 or > 1)
            throw new ArgumentOutOfRangeException(name);
    }
}
