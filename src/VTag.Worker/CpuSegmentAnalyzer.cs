using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using VTag.Media;
using VTag.Storage;
using Inference = VTag.Inference;
using OnnxRuntimeException = Microsoft.ML.OnnxRuntime.OnnxRuntimeException;
using Timeline = VTag.Timeline;
using Tracking = VTag.Tracking;

namespace VTag.Worker;

public sealed class CpuSegmentAnalyzer : ISegmentAnalyzer, IDisposable
{
    private readonly IVideoMedia media;
    private readonly Func<IReadOnlyList<Inference.GpuAdapter>> listAdapters;
    private readonly Func<string, Inference.YoloOptions, Inference.GpuAdapter?, Inference.IFrameDetector> createDetector;
    private string? loadedConfiguration;
    private SessionIdentity? loadedModel;
    private CpuAnalysisConfiguration? configuration;
    private Inference.IFrameDetector? detector;
    private Inference.FrameAnalyzer? frameAnalyzer;
    private InferenceDevice? device;

    public CpuSegmentAnalyzer(IVideoMedia media) : this(media, Inference.GpuAdapters.List,
        (path, options, adapter) => adapter is null
            ? new Inference.CpuYoloDetector(path, options)
            : Inference.CpuYoloDetector.CreateDirectML(path, options, adapter))
    {
    }

    internal CpuSegmentAnalyzer(IVideoMedia media, Func<IReadOnlyList<Inference.GpuAdapter>> listAdapters,
        Func<string, Inference.YoloOptions, Inference.GpuAdapter?, Inference.IFrameDetector> createDetector)
    {
        this.media = media;
        this.listAdapters = listAdapters;
        this.createDetector = createDetector;
    }

    public async ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await LoadAsync(segment.Options, cancellationToken).ConfigureAwait(false);
            try
            {
                return await AnalyzeAsync(segment, settings, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when ((error is OnnxRuntimeException or InvalidDataException) &&
                device?.AdapterIndex is int index &&
                !cancellationToken.IsCancellationRequested)
            {
                var failure = GpuFailure(index, device.Name, error);
                Dispose();
                throw failure;
            }
        }
        catch (MediaException error)
        {
            var kind = error.Error switch
            {
                MediaError.InputUnavailable => AnalysisFailureKind.InputUnavailable,
                MediaError.InputChanged => AnalysisFailureKind.InputChanged,
                MediaError.ToolUnavailable => AnalysisFailureKind.Configuration,
                MediaError.InvalidMedia or MediaError.UnsupportedStream => AnalysisFailureKind.DamagedSegment,
                _ => AnalysisFailureKind.Temporary
            };
            throw new AnalysisFailureException(kind, error.Message, error);
        }
        catch (Exception error) when (error is OnnxRuntimeException or InvalidDataException or JsonException)
        {
            throw new AnalysisFailureException(AnalysisFailureKind.Configuration, error.Message, error);
        }
    }

    private async Task<CpuAnalysisConfiguration> LoadAsync(RunOptions options, CancellationToken cancellationToken)
    {
        string json = options.AnalyzerConfiguration ??
            throw new AnalysisFailureException(AnalysisFailureKind.Configuration, "The job has no CPU analysis configuration.");
        var settings = loadedConfiguration == json ? configuration! :
            JsonSerializer.Deserialize<CpuAnalysisConfiguration>(json) ??
                throw new AnalysisFailureException(AnalysisFailureKind.Configuration, "The CPU configuration is empty.");
        int? adapterIndex = options.CpuFallback is null
            ? options.AssignedGpuAdapterIndex ?? settings.GpuAdapterIndex
            : null;
        if (loadedConfiguration == json && loadedModel?.AdapterIndex == adapterIndex)
            return configuration!;

        string hash;
        try
        {
            hash = await CpuAnalysisJob.HashModelAsync(settings.ModelPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AnalysisFailureException(AnalysisFailureKind.InputUnavailable, error.Message, error);
        }
        if (hash != settings.ModelHash)
            throw new AnalysisFailureException(AnalysisFailureKind.InputChanged, "The ONNX model has changed since registration.");

        var model = new SessionIdentity(settings.ModelPath, settings.ModelHash, settings.Yolo, adapterIndex);
        if (model != loadedModel)
        {
            Dispose();
            OpenSession(settings, adapterIndex, cancellationToken);
            loadedModel = model;
        }
        frameAnalyzer = new Inference.FrameAnalyzer(detector!, settings.Motion);
        configuration = settings;
        loadedConfiguration = json;
        return settings;
    }

    private void OpenSession(CpuAnalysisConfiguration settings, int? adapterIndex, CancellationToken cancellationToken)
    {
        Inference.GpuAdapter? adapter = null;
        if (adapterIndex is int index)
        {
            try
            {
                adapter = listAdapters().SingleOrDefault(item => item.Index == index);
                if (adapter is not { SupportsDirectML: true })
                    throw new NotSupportedException("No Direct3D 12 hardware adapter at the requested index.");
                detector = createDetector(settings.ModelPath, settings.Yolo, adapter);
            }
            catch (Exception error) when (error is OnnxRuntimeException or
                ExternalException or DllNotFoundException or EntryPointNotFoundException or
                BadImageFormatException or InvalidDataException or NotSupportedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw GpuFailure(index, adapter?.Name, error);
            }
        }
        else
        {
            detector = createDetector(settings.ModelPath, settings.Yolo, null);
        }
        device = adapter is null ? new InferenceDevice("CPU", "CPU")
            : new InferenceDevice("DirectML", adapter.Name, adapter.Index);
    }

    private async Task<SegmentOutput> AnalyzeAsync(SegmentWork segment, CpuAnalysisConfiguration settings,
        CancellationToken cancellationToken)
    {
        var scope = new Tracking.TrackingScope(segment.Options.RunId, segment.Options.CameraId);
        var checkpoint = segment.TrackingState ?? segment.TrackingStateBeforeGap;
        var tracker = checkpoint is { } saved
            ? Tracking.CameraTracker.Restore(scope, saved.Span)
            : new Tracking.CameraTracker(scope, settings.Tracking);
        var output = new CpuSegmentResults(settings.Recording);
        if (segment.TrackingStateBeforeGap.HasValue)
            output.Add(tracker.EndContinuity(cancellationToken));

        TimeSpan offset = segment.Input.ProjectRange.Start - segment.Input.RecordedRange.Start;
        var crops = new CaptureCropCache(settings.Tracking.CropPaddingFraction, settings.Tracking.MaximumObservationGap);
        await foreach (var analysis in frameAnalyzer!.AnalyzeAsync(ReadFramesAsync(segment, settings, cancellationToken),
                           cancellationToken).ConfigureAwait(false))
        {
            if (analysis.Selection == Inference.FrameSelection.Skipped)
                continue;

            var source = analysis.Source;
            var position = new Tracking.FramePosition(settings.Source.MediaId, source.StreamIndex, source.Pts,
                source.TimeBaseNumerator, source.TimeBaseDenominator,
                settings.Recording.RecordedRange.Start + analysis.Elapsed + offset);
            var detections = analysis.Detections.Select(ToTrackingDetection).ToArray();
            var update = tracker.ProcessFrame(new Tracking.DetectionFrame(position, detections), cancellationToken);
            output.Add(update);
            if (analysis.Frame is { } frame)
                crops.Observe(update, frame, analysis.Elapsed);
        }
        if (segment.EndsContinuity)
            output.Add(tracker.EndContinuity(cancellationToken));

        // Crops kept from analyzed frames encode in parallel. Only captures whose frame was not analyzed
        // in this segment (for example a track restored from the previous checkpoint) seek the original.
        var requests = output.Captures.ToArray();
        var captures = await Task.WhenAll(requests.Select(capture => crops.TryTake(capture) is { } crop
            ? Task.Run(() => CreateCaptureAsync(capture, crop, cancellationToken), cancellationToken)
            : Task.FromResult<CaptureDraft?>(null))).ConfigureAwait(false);
        for (int index = 0; index < requests.Length; index++)
            captures[index] ??= await CreateCaptureAsync(settings.Source, requests[index], cancellationToken).ConfigureAwait(false);
        return new SegmentOutput(output.Results, captures!, tracker.CreateCheckpoint()) { Device = device };
    }

    private async IAsyncEnumerable<Inference.VideoFrame> ReadFramesAsync(SegmentWork segment,
        CpuAnalysisConfiguration settings, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var recording = settings.Recording;
        var range = segment.Input.RecordedRange;
        long start = recording.GetPtsBoundary(range.Start);
        long end = recording.GetPtsBoundary(range.End);
        var id = Guid.Parse(settings.Source.MediaId);
        long? previousPts = null;
        var frames = media.ReadSampledFramesAsync(settings.Source, start, end, SampleInterval(settings.Motion), cancellationToken);
        await foreach (var frame in PrefetchAsync(frames, 6, cancellationToken).ConfigureAwait(false))
        {
            var reference = frame.Reference;
            if (reference.Pts == previousPts)
                continue;
            previousPts = reference.Pts;
            var original = new Timeline.FrameReference(segment.Input.Stream, reference.Pts,
                reference.TimeBase.Numerator, reference.TimeBase.Denominator);
            var elapsed = recording.GetRecordedTime(original) - recording.RecordedRange.Start;
            var source = new Inference.FrameReference(id, reference.StreamIndex, reference.Pts,
                original.Numerator, original.Denominator);
            yield return new Inference.VideoFrame(source, elapsed, frame.Width, frame.Height, frame.Stride,
                Inference.PixelFormat.Bgr24, frame.Pixels);
        }
    }

    /// <summary>The coarsest frame cadence that still feeds every motion check and detector sample.</summary>
    internal static TimeSpan SampleInterval(Inference.MotionOptions motion)
    {
        long ticks = motion.DynamicInterval.Ticks;
        if (motion.Enabled)
            ticks = Gcd(ticks, motion.CheckInterval.Ticks);
        return TimeSpan.FromTicks(ticks);

        static long Gcd(long a, long b) => b == 0 ? a : Gcd(b, a % b);
    }

    /// <summary>Decodes ahead on another thread so FFmpeg keeps working while the detector runs.</summary>
    internal static async IAsyncEnumerable<T> PrefetchAsync<T>(IAsyncEnumerable<T> source, int capacity,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? failure = null;
        var producer = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in source.WithCancellation(stop.Token).ConfigureAwait(false))
                    await channel.Writer.WriteAsync(item, stop.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);
        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var item))
                    yield return item;
            }
            await producer.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);
        }
        finally
        {
            stop.Cancel();
            await producer.ConfigureAwait(false);
        }
    }

    private static Tracking.Detection ToTrackingDetection(Inference.Detection detection)
    {
        var box = detection.Box;
        // Widen via the shortest round-trippable decimal so 0.70f still meets a stored 70% filter.
        double score = double.Parse(detection.Score.ToString("R", CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);
        return new Tracking.Detection(
            detection.Class == Inference.ObjectClass.Person ? Tracking.ObjectKind.Person : Tracking.ObjectKind.Vehicle,
            detection.Class.ToString(), score, detection.ModelVersion,
            new Tracking.ObjectBox(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top));
    }

    private async Task<CaptureDraft?> CreateCaptureAsync(Tracking.CaptureRequest capture, VideoFrame crop,
        CancellationToken cancellationToken)
    {
        var snapshot = await media.CreateSnapshotAsync(crop, cancellationToken).ConfigureAwait(false);
        return new CaptureDraft(CpuSegmentResults.SlotId(capture.Key.Slot), CpuSegmentResults.TrackId(capture.Key.Track),
            CpuSegmentResults.OriginalFrame(capture.Source), CpuSegmentResults.Box(capture.Source), snapshot.Png);
    }

    private async Task<CaptureDraft> CreateCaptureAsync(VideoSource source, Tracking.CaptureRequest capture,
        CancellationToken cancellationToken)
    {
        var position = capture.Source.Position;
        var reference = new FrameReference(position.MediaId, position.StreamId, position.Pts,
            new VideoTimeBase(position.TimeBaseNumerator, position.TimeBaseDenominator));
        var box = CpuSegmentResults.Box(capture.Source);
        var frame = await media.SeekAsync(source, reference.Pts, cancellationToken).ConfigureAwait(false);
        if (frame is null || frame.Reference != reference)
            throw new AnalysisFailureException(AnalysisFailureKind.Temporary, "The original capture frame could not be decoded.");

        var (left, top, right, bottom) = CaptureCrop.Around(box, capture.PaddingFraction, frame.Width, frame.Height);
        int stride = checked((right - left) * 3);
        var pixels = new byte[checked(stride * (bottom - top))];
        for (int row = top; row < bottom; row++)
            frame.Pixels.Span.Slice(row * frame.Stride + left * 3, stride).CopyTo(pixels.AsSpan((row - top) * stride));
        var crop = new VideoFrame(reference, right - left, bottom - top, pixels);
        var snapshot = await media.CreateSnapshotAsync(crop, cancellationToken).ConfigureAwait(false);
        return new CaptureDraft(CpuSegmentResults.SlotId(capture.Key.Slot), CpuSegmentResults.TrackId(capture.Key.Track),
            CpuSegmentResults.OriginalFrame(capture.Source), box, snapshot.Png);
    }

    private static AnalysisFailureException GpuFailure(int index, string? name, Exception error) =>
        new(AnalysisFailureKind.Gpu, $"DirectML [{index}] {name ?? "unavailable"}: {error.Message}", error);

    public void Dispose()
    {
        (detector as IDisposable)?.Dispose();
        detector = null;
        frameAnalyzer = null;
        device = null;
        configuration = null;
        loadedConfiguration = null;
        loadedModel = null;
    }

    private sealed record SessionIdentity(string Path, string Hash, Inference.YoloOptions Options, int? AdapterIndex);
}
