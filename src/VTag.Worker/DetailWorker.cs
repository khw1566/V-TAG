using System.Text.Json;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using OnnxRuntimeException = Microsoft.ML.OnnxRuntime.OnnxRuntimeException;

namespace VTag.Worker;

public sealed class DetailWorker(ProjectStore store, FfmpegVideoMedia media) : IDisposable
{
    private string? loadedConfiguration;
    private CpuYoloDetector? detector;

    public async Task RunUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        IDisposable lease;
        try
        {
            lease = store.AcquireWorker();
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            // The active project worker also consumes the detail queue.
            return;
        }
        using (lease)
            while (await ProcessNextAsync(cancellationToken).ConfigureAwait(false))
            {
            }
    }

    internal async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var work = store.NextDetail();
        if (work is null)
            return false;

        DetailResult? result = null;
        string? failure = null;
        try
        {
            result = await ClassifyAsync(work, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or OnnxRuntimeException or FormatException)
        {
            failure = error.Message;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!store.CompleteDetail(work, result, failure))
            throw new InvalidOperationException("The detail job changed before the result could be saved.");
        return true;
    }

    private async Task<DetailResult> ClassifyAsync(DetailWork work, CancellationToken cancellationToken)
    {
        var captures = store.GetCaptures(work.JobId, work.TrackId).Where(item => item.Path is not null).ToArray();
        var types = new List<DetailAttribute<DetailVehicle>>();
        var colors = new List<DetailAttribute<DetailColor>>();
        string? usable = null;
        if (captures.Length > 0)
        {
            string json = work.Options.AnalyzerConfiguration ??
                throw new InvalidDataException("The analysis run has no crop and model configuration.");
            var settings = JsonSerializer.Deserialize<CpuAnalysisConfiguration>(json) ??
                throw new InvalidDataException("Invalid crop and model configuration.");
            if (loadedConfiguration != json)
            {
                var hash = await CpuAnalysisJob.HashModelAsync(settings.ModelPath, cancellationToken).ConfigureAwait(false);
                if (hash != settings.ModelHash)
                    throw new InvalidDataException("The registered model has changed since analysis.");
                Dispose();
                detector = new CpuYoloDetector(settings.ModelPath, settings.Yolo);
                loadedConfiguration = json;
            }

            var classifier = new VehicleDetailClassifier(detector!);
            foreach (var capture in captures)
            {
                var original = capture.Frame;
                var reference = new VTag.Media.FrameReference(original.Stream.MediaId, original.Stream.StreamIndex,
                    original.Pts, new VideoTimeBase(original.Numerator, original.Denominator));
                VTag.Media.VideoFrame frame;
                try
                {
                    frame = await media.DecodeCaptureAsync(capture.Path!, reference, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException ||
                    error is MediaException { Error: MediaError.DecodeFailed })
                {
                    continue;
                }

                usable ??= capture.Key;
                var crop = CaptureCrop.Around(capture.Box, settings.Tracking.CropPaddingFraction,
                    settings.Source.Width, settings.Source.Height);
                if (frame.Width != crop.Right - crop.Left || frame.Height != crop.Bottom - crop.Top)
                    continue;
                var local = capture.Box with { X = capture.Box.X - crop.Left, Y = capture.Box.Y - crop.Top };
                var (vehicle, color) = classifier.Classify(frame, local, capture.Key, cancellationToken);
                if (vehicle is not null)
                    types.Add(vehicle);
                if (color is not null)
                    colors.Add(color);
            }
        }

        var bestType = Agree(types);
        var bestColor = Agree(colors);
        return new DetailResult(bestType, bestColor, bestColor?.CaptureKey ?? bestType?.CaptureKey ?? usable,
            usable is not null, work.Options.ModelVersion);
    }

    private static DetailAttribute<T>? Agree<T>(List<DetailAttribute<T>> observations) where T : struct, Enum =>
        observations.Select(item => item.Value).Distinct().Count() == 1
            ? observations.MaxBy(item => item.Confidence) : null;

    public void Dispose()
    {
        detector?.Dispose();
        detector = null;
        loadedConfiguration = null;
    }
}
