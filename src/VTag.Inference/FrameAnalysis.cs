using System.Buffers;
using System.Runtime.CompilerServices;

namespace VTag.Inference;

public readonly record struct MotionRegion(double Left, double Top, double Right, double Bottom);

public sealed record MotionOptions
{
    public bool Enabled { get; init; } = true;
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan DynamicInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan StaticInterval { get; init; } = TimeSpan.FromSeconds(5);
    public int PixelChange { get; init; } = 18;
    public double ChangedFraction { get; init; } = 0.02;
    public int ConsecutiveChecks { get; init; } = 2;
    public TimeSpan PreRoll { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PostRoll { get; init; } = TimeSpan.FromMilliseconds(750);
    public TimeSpan MergeGap { get; init; } = TimeSpan.FromMilliseconds(250);
    public MotionRegion Region { get; init; } = new(0, 0, 1, 1);
}

public enum FrameSelection
{
    FullRate,
    Dynamic,
    StaticSample,
    Skipped
}

public sealed record FrameAnalysis(FrameReference Source, TimeSpan Elapsed, FrameSelection Selection,
    IReadOnlyList<Detection> Detections)
{
    /// <summary>
    /// The analyzed pixels for a frame that ran the detector. Valid only until the enumerator advances;
    /// copy what must outlive that (for example capture crops).
    /// </summary>
    public VideoFrame? Frame { get; init; }
}

/// <summary>Analyzes one continuous, time-ordered input per call.</summary>
public sealed class FrameAnalyzer
{
    private readonly IFrameDetector detector;
    private readonly MotionOptions options;

    public FrameAnalyzer(IFrameDetector detector, MotionOptions options)
    {
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.DynamicInterval, TimeSpan.Zero);
        if (options.Enabled)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.CheckInterval, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.StaticInterval, options.DynamicInterval);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.PreRoll, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.PostRoll, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.MergeGap, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.ConsecutiveChecks);
            if (options.PixelChange is < 1 or > 255)
                throw new ArgumentOutOfRangeException(nameof(options.PixelChange));
            if (!(options.ChangedFraction is > 0 and <= 1))
                throw new ArgumentOutOfRangeException(nameof(options.ChangedFraction));
            var region = options.Region;
            if (!(region.Left >= 0 && region.Top >= 0 && region.Right <= 1 && region.Bottom <= 1 &&
                region.Left < region.Right && region.Top < region.Bottom))
                throw new ArgumentOutOfRangeException(nameof(options.Region));
        }

        this.detector = detector;
        this.options = options;
    }

    public IAsyncEnumerable<FrameAnalysis> AnalyzeAsync(IAsyncEnumerable<VideoFrame> frames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        return AnalyzeCore(frames, cancellationToken);
    }

    private async IAsyncEnumerable<FrameAnalysis> AnalyzeCore(IAsyncEnumerable<VideoFrame> frames,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new Queue<PendingFrame>();
        var motion = options.Enabled ? new MotionSelector(options) : null;
        var cadence = new FrameCadence(options.DynamicInterval);
        TimeSpan? previousTime = null;
        TimeSpan? lastInference = null;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await foreach (var frame in frames.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (previousTime > frame.Elapsed)
                    throw new ArgumentException("Frame elapsed times must be nondecreasing.", nameof(frames));
                previousTime = frame.Elapsed;

                bool sample = cadence.Take(frame.Elapsed);
                if (motion is null)
                {
                    if (sample)
                        yield return Detect(frame, FrameSelection.FullRate, cancellationToken) with { Frame = frame };
                    continue;
                }

                motion.Observe(frame, pending);
                if (sample)
                    pending.Enqueue(new PendingFrame(frame, motion.IsDynamic(frame.Elapsed)));

                TimeSpan readyBefore = motion.ReadyBefore(frame.Elapsed);
                while (pending.TryPeek(out var next) && next.Frame.Elapsed < readyBefore)
                {
                    // Return the pooled pixels only after the consumer has handled the result.
                    using var owned = pending.Dequeue();
                    yield return Process(owned, ref lastInference, cancellationToken);
                }
            }

            while (pending.TryDequeue(out var next))
            {
                using var owned = next;
                yield return Process(owned, ref lastInference, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            while (pending.TryDequeue(out var next))
                next.Dispose();
        }
    }

    private FrameAnalysis Process(PendingFrame sample, ref TimeSpan? lastInference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frame = sample.Frame;
        FrameSelection selection;
        if (sample.Dynamic)
            selection = FrameSelection.Dynamic;
        else if (lastInference is null || frame.Elapsed - lastInference.Value >= options.StaticInterval)
            selection = FrameSelection.StaticSample;
        else
            return new FrameAnalysis(frame.Source, frame.Elapsed, FrameSelection.Skipped, []);

        var result = Detect(frame, selection, cancellationToken) with { Frame = frame };
        lastInference = frame.Elapsed;
        return result;
    }

    private FrameAnalysis Detect(VideoFrame frame, FrameSelection selection, CancellationToken cancellationToken)
    {
        var detections = detector.Detect(frame, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new FrameAnalysis(frame.Source, frame.Elapsed, selection, detections);
    }
}

internal sealed class PendingFrame : IDisposable
{
    private readonly byte[] buffer;

    public PendingFrame(VideoFrame frame, bool dynamic)
    {
        buffer = ArrayPool<byte>.Shared.Rent(frame.Pixels.Length);
        frame.Pixels.Span.CopyTo(buffer);
        Frame = new VideoFrame(frame.Source, frame.Elapsed, frame.Width, frame.Height,
            frame.Stride, frame.Format, buffer);
        Dynamic = dynamic;
    }

    public VideoFrame Frame { get; }
    public bool Dynamic { get; set; }

    public void Dispose() => ArrayPool<byte>.Shared.Return(buffer);
}

internal sealed class FrameCadence(TimeSpan interval)
{
    private TimeSpan? slot;

    public bool Take(TimeSpan elapsed)
    {
        if (slot is null)
        {
            slot = elapsed;
            return true;
        }

        TimeSpan difference = elapsed - slot.Value;
        if (difference < interval)
            return false;

        // Keep the original cadence when variable-rate input passes one or more slots.
        slot = elapsed - TimeSpan.FromTicks(difference.Ticks % interval.Ticks);
        return true;
    }
}
