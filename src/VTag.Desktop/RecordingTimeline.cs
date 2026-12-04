using System.Windows;
using System.Windows.Media;
using VTag.Timeline;

namespace VTag.Desktop;

internal sealed record RecordingLane(Camera Camera, IReadOnlyList<AnalysisSpan> Progress,
    IReadOnlyList<TimeRange> Recordings, bool Registered)
{
    internal static IReadOnlyList<TimeRange> DemoRanges(IReadOnlyList<AnalysisSpan> spans)
    {
        var ranges = new List<TimeRange>();
        foreach (var span in spans.Where(span => span.State != AnalysisState.Missing))
        {
            if (ranges.Count > 0 && ranges[^1].End == span.Start)
                ranges[^1] = new TimeRange(ranges[^1].Start, span.End);
            else
                ranges.Add(new TimeRange(span.Start, span.End));
        }
        return ranges;
    }
}

internal sealed record RecordingMark(TimeRange Range, Rect Bounds, double Anchor)
{
    internal const double Size = 10;
    private const double NarrowWidth = 8;

    internal static RecordingMark[] Create(IReadOnlyList<TimeRange> recordings, DateTimeOffset start,
        DateTimeOffset end, double left, double width, double top)
    {
        if (end <= start || width < Size)
            return [];
        var result = new List<RecordingMark>();
        foreach (var range in recordings)
        {
            if (range.End <= start || range.Start >= end)
                continue;
            double from = X(range.Start);
            double to = X(range.End);
            if (to - from >= NarrowWidth)
                continue;
            double anchor = (from + to) / 2;
            double iconLeft = Math.Clamp(anchor - Size / 2, left, left + width - Size);
            result.Add(new RecordingMark(range, new Rect(iconLeft, top, Size, Size), anchor));
        }
        return result.ToArray();

        double X(DateTimeOffset time) => left + width * Math.Clamp((time - start).Ticks / (double)(end - start).Ticks, 0, 1);
    }

    internal static RecordingMark? At(IEnumerable<RecordingMark> marks, Point point) =>
        marks.Where(mark => mark.Bounds.Contains(point)).MinBy(mark => Math.Abs(mark.Anchor - point.X));

    internal DateTimeOffset SeekTime(DateTimeOffset from) => (Range.Start < from ? from : Range.Start).ToOffset(RecordingProject.Offset);

    internal string Description => $"짧은 녹화  {Range.Start.ToOffset(RecordingProject.Offset):HH:mm:ss.fff} ~ " +
        $"{Range.End.ToOffset(RecordingProject.Offset):HH:mm:ss.fff}";

    internal void Draw(DrawingContext context)
    {
        var icon = (Geometry)Application.Current.FindResource("RecordingTagIcon");
        context.PushTransform(new TranslateTransform(Bounds.X, Bounds.Y));
        context.DrawGeometry(Drawing.Brush("Paper"), new Pen(Drawing.Brush("Ink"), 1), icon);
        context.Pop();
    }
}
