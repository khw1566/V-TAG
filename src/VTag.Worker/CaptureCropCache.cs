using VTag.Media;
using Inference = VTag.Inference;
using Tracking = VTag.Tracking;

namespace VTag.Worker;

/// <summary>
/// Keeps capture crops cut from frames while they are still in memory, so that a segment does not
/// reopen the original video for each capture. Crops keep the original frame reference and box.
/// </summary>
/// <remarks>
/// The tracker requests a capture either from the current frame or, when a track is confirmed, from
/// earlier observations of that track (its first observation and representatives). Crops of
/// unconfirmed tracks are therefore kept until the track is confirmed or can no longer be matched.
/// </remarks>
internal sealed class CaptureCropCache(double paddingFraction, TimeSpan maximumObservationGap)
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);
    private readonly Dictionary<long, PendingTrack> unconfirmed = [];
    private readonly Dictionary<Tracking.CaptureKey, Kept> requested = [];

    internal int PendingCount => unconfirmed.Values.Sum(track => track.Crops.Count);

    internal void Observe(Tracking.TrackingResult update, Inference.VideoFrame frame, TimeSpan elapsed)
    {
        foreach (var capture in update.Captures)
        {
            var crop = IsFrame(capture.Source.Position, frame)
                ? Cut(frame, capture.Source, capture.PaddingFraction)
                : Find(capture);
            if (crop is null)
                requested.Remove(capture.Key);
            else
                requested[capture.Key] = new Kept(capture.Source, crop);
        }

        foreach (var detection in update.Detections)
        {
            long id = detection.Track.Id;
            if (detection.IsConfirmed)
            {
                unconfirmed.Remove(id);
                continue;
            }
            if (!unconfirmed.TryGetValue(id, out var track))
                unconfirmed[id] = track = new PendingTrack();
            track.LastSeen = elapsed;
            if (Cut(frame, detection.Observation, paddingFraction) is { } crop)
                track.Crops.Add(new Kept(detection.Observation, crop));
        }

        foreach (var (id, track) in unconfirmed.ToArray())
        {
            if (elapsed - track.LastSeen > maximumObservationGap + Margin)
                unconfirmed.Remove(id);
        }
    }

    /// <summary>Returns the kept crop for the final request of a slot, or null to read the original.</summary>
    internal VideoFrame? TryTake(Tracking.CaptureRequest capture) =>
        requested.TryGetValue(capture.Key, out var kept) && kept.Source == capture.Source ? kept.Crop : null;

    private VideoFrame? Find(Tracking.CaptureRequest capture)
    {
        if (!unconfirmed.TryGetValue(capture.Key.Track.Id, out var track))
            return null;
        // Captures from unconfirmed observations use the configured padding.
        if (capture.PaddingFraction != paddingFraction)
            return null;
        foreach (var kept in track.Crops)
        {
            if (kept.Source == capture.Source)
                return kept.Crop;
        }
        return null;
    }

    private static bool IsFrame(Tracking.FramePosition position, Inference.VideoFrame frame) =>
        position.Pts == frame.Source.Pts && position.StreamId == frame.Source.StreamIndex &&
        Guid.TryParse(position.MediaId, out var id) && id == frame.Source.MediaId;

    internal static VideoFrame? Cut(Inference.VideoFrame frame, Tracking.Observation source, double padding)
    {
        if (frame.Format != Inference.PixelFormat.Bgr24)
            throw new InvalidOperationException("Capture crops expect BGR24 frames.");
        var position = source.Position;
        var reference = new FrameReference(position.MediaId, position.StreamId, position.Pts,
            new VideoTimeBase(position.TimeBaseNumerator, position.TimeBaseDenominator));
        var box = CpuSegmentResults.Box(source);
        var (left, top, right, bottom) = CaptureCrop.Around(box, padding, frame.Width, frame.Height);
        if (right <= left || bottom <= top)
            return null;
        int stride = checked((right - left) * 3);
        var pixels = new byte[checked(stride * (bottom - top))];
        var span = frame.Pixels.Span;
        for (int row = top; row < bottom; row++)
            span.Slice(row * frame.Stride + left * 3, stride).CopyTo(pixels.AsSpan((row - top) * stride));
        return new VideoFrame(reference, right - left, bottom - top, pixels);
    }

    private sealed record Kept(Tracking.Observation Source, VideoFrame Crop);

    private sealed class PendingTrack
    {
        public TimeSpan LastSeen { get; set; }
        public List<Kept> Crops { get; } = [];
    }
}
