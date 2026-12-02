namespace VTag.Inference;

internal sealed class MotionSelector(MotionOptions options)
{
    private const int GridWidth = 96;
    private const int GridHeight = 54;
    private readonly FrameCadence cadence = new(options.CheckInterval);
    private readonly byte[] previous = new byte[GridWidth * GridHeight];
    private readonly int[] columns = new int[GridWidth];
    private readonly int[] rows = new int[GridHeight];
    private TimeSpan? lastCheck;
    private TimeSpan? lastMotion;
    private TimeSpan baselineTime;
    private TimeSpan streakStart;
    private int streak;
    private int width;
    private int height;

    public bool IsDynamic(TimeSpan elapsed)
    {
        if (lastMotion is not { } motion)
            return false;

        TimeSpan sinceMotion = elapsed - motion;
        return sinceMotion <= options.PostRoll || sinceMotion - options.PostRoll <= options.MergeGap;
    }

    // An unconfirmed streak can still include earlier frames if the next check confirms it.
    public TimeSpan ReadyBefore(TimeSpan elapsed) =>
        (streak > 0 && streak < options.ConsecutiveChecks ? streakStart : elapsed) - options.PreRoll;

    public void Observe(VideoFrame frame, Queue<PendingFrame> pending)
    {
        if (!cadence.Take(frame.Elapsed))
            return;

        bool sizeChanged = frame.Width != width || frame.Height != height;
        bool baseline = lastCheck is null || sizeChanged ||
            frame.Elapsed - lastCheck.Value - options.CheckInterval > options.CheckInterval;
        lastCheck = frame.Elapsed;
        if (sizeChanged)
        {
            width = frame.Width;
            height = frame.Height;
            var region = options.Region;
            SetSamplePositions(columns, width, region.Left, region.Right);
            SetSamplePositions(rows, height, region.Top, region.Bottom);
        }

        int changed = CompareAndUpdate(frame);
        if (baseline)
        {
            baselineTime = frame.Elapsed;
            streak = 0;
            lastMotion = null;
            return;
        }

        if (changed < previous.Length * options.ChangedFraction)
        {
            streak = 0;
            return;
        }

        if (streak == 0)
            streakStart = frame.Elapsed;
        if (streak < options.ConsecutiveChecks)
        {
            streak++;
            if (streak < options.ConsecutiveChecks)
                return;

            TimeSpan start = TimeSpan.FromTicks(Math.Max(baselineTime.Ticks,
                (streakStart - options.PreRoll).Ticks));
            foreach (var sample in pending)
            {
                if (sample.Frame.Elapsed >= start)
                    sample.Dynamic = true;
            }
        }

        lastMotion = frame.Elapsed;
    }

    private int CompareAndUpdate(VideoFrame frame)
    {
        var pixels = frame.Pixels.Span;
        int red = frame.Format == PixelFormat.Rgb24 ? 0 : 2;
        int blue = 2 - red;
        int changed = 0;
        for (int row = 0; row < GridHeight; row++)
        {
            int sourceRow = rows[row] * frame.Stride;
            for (int col = 0; col < GridWidth; col++)
            {
                int source = sourceRow + columns[col] * frame.BytesPerPixel;
                byte gray = (byte)((77 * pixels[source + red] + 150 * pixels[source + 1] +
                    29 * pixels[source + blue] + 128) >> 8);
                int index = row * GridWidth + col;
                if (Math.Abs(gray - previous[index]) >= options.PixelChange)
                    changed++;
                previous[index] = gray;
            }
        }

        return changed;
    }

    private static void SetSamplePositions(Span<int> positions, int sourceLength, double start, double end)
    {
        for (int index = 0; index < positions.Length; index++)
        {
            double fraction = start + (index + 0.5) / positions.Length * (end - start);
            positions[index] = Math.Min((int)(fraction * sourceLength), sourceLength - 1);
        }
    }
}
