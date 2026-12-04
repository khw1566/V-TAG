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

    private IReadOnlyList<Detection> Decode(ReadOnlySpan<float> output, int count, VideoFrame frame,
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

        var kept = new List<Detection>();
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Score))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!kept.Any(other => other.Class == candidate.Class &&
                other.Box.IntersectionOverUnion(candidate.Box) > options.NmsIou))
                kept.Add(candidate);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return kept.AsReadOnly();
    }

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
