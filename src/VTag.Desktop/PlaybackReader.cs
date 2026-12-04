using System.Windows.Media;
using System.Windows.Media.Imaging;
using VTag.Media;

namespace VTag.Desktop;

internal sealed class PlaybackReader(IVideoMedia media, CancellationToken cancellationToken) : IAsyncDisposable
{
    private IAsyncEnumerator<VideoFrame>? frames;
    private PlaybackLocation? location;
    private VideoFrame? current;
    private VideoFrame? next;
    private PlaybackFrame? rendered;

    internal async Task<PlaybackFrame> ReadAsync(Camera camera, PlaybackLocation input, DateTimeOffset at,
        FrameReference? exact = null, bool transient = false)
    {
        if (exact is { } reference)
        {
            if (rendered?.Source == reference && location == input)
                return rendered;
            await OpenAsync(input, reference.Pts);
            var exactFrame = next?.Reference == reference ? next : null;
            if (transient)
                await ResetAsync();
            return exactFrame is null ? new(camera, at, default, false, Status: "원본 없음")
                : rendered = CreateFrame(camera, input, exactFrame, transient ? 400 : int.MaxValue);
        }

        if (location != input || current is null || input.Time(current.Reference) > at ||
            at - input.Time(current.Reference) > TimeSpan.FromSeconds(3) && next is not null &&
            input.Time(next.Reference) <= at)
            await StartNearAsync(input, at, strictlyBefore: false);

        while (next is not null && input.Time(next.Reference) <= at)
        {
            current = next;
            await ReadNextAsync();
        }

        var frame = current ?? next;
        if (transient)
            await ResetAsync();

        if (frame is null)
            return new(camera, at, default, false);
        if (rendered?.Source == frame.Reference && !transient)
            return rendered;
        return rendered = CreateFrame(camera, input, frame, transient ? 400 : int.MaxValue);
    }

    internal async Task<FrameReference?> StepAsync(PlaybackLocation input, FrameReference from, int direction)
    {
        if (direction > 0)
        {
            long end = input.Segment.Recording.GetPtsBoundary(input.Segment.RecordedRange.End);
            if (from.Pts >= end - 1)
                return null;
            await OpenAsync(input, from.Pts + 1);
            return next?.Reference;
        }

        var at = input.Time(from);
        await StartNearAsync(input, at, strictlyBefore: true);
        while (next is not null && next.Reference.Pts < from.Pts)
        {
            current = next;
            await ReadNextAsync();
        }
        return current?.Reference;
    }

    private async Task StartNearAsync(PlaybackLocation input, DateTimeOffset at, bool strictlyBefore)
    {
        var start = input.Segment.ProjectRange.Start;
        TimeSpan back = TimeSpan.FromSeconds(1);
        while (true)
        {
            var lookBehind = at - start <= back ? start : at - back;
            await OpenAsync(input, input.Boundary(lookBehind));
            if (lookBehind == start || (next is not null &&
                (input.Time(next.Reference) < at || !strictlyBefore && input.Time(next.Reference) == at)))
                return;
            back *= 2;
        }
    }

    private async Task OpenAsync(PlaybackLocation input, long start)
    {
        await ResetAsync();
        location = input;
        frames = media.ReadFramesAsync(input.Source, start,
            input.Segment.Recording.GetPtsBoundary(input.Segment.RecordedRange.End), cancellationToken).GetAsyncEnumerator();
        await ReadNextAsync();
    }

    private async Task ReadNextAsync()
    {
        next = frames is not null && await frames.MoveNextAsync() ? frames.Current : null;
        if (next is null && frames is { } exhausted)
        {
            frames = null;
            await exhausted.DisposeAsync();
        }
    }

    private static PlaybackFrame CreateFrame(Camera camera, PlaybackLocation input, VideoFrame frame, int maxWidth)
    {
        var image = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24,
            null, frame.Pixels.ToArray(), frame.Stride);
        BitmapSource display = frame.Width <= maxWidth ? image : new TransformedBitmap(image,
            new ScaleTransform((double)maxWidth / frame.Width, (double)maxWidth / frame.Width));
        display.Freeze();
        return new(camera, input.Time(frame.Reference), frame.Reference, true, display,
            SourceWidth: frame.Width, SourceHeight: frame.Height);
    }

    private async ValueTask ResetAsync()
    {
        var previous = frames;
        frames = null;
        location = null;
        current = next = null;
        rendered = null;
        if (previous is not null)
            await previous.DisposeAsync();
    }

    public ValueTask DisposeAsync() => ResetAsync();
}
