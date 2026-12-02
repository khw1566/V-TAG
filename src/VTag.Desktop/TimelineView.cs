using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace VTag.Desktop;

internal static class Drawing
{
    public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    public static FormattedText Text(Visual visual, string value, double size, Brush brush) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Malgun Gothic"),
            size, brush, VisualTreeHelper.GetDpi(visual).PixelsPerDip);

    public static string Label(AnalysisState state) => state switch
    {
        AnalysisState.Completed => "분석 완료",
        AnalysisState.Static => "정적 완료",
        AnalysisState.Processing => "처리 중",
        AnalysisState.Pending => "미처리",
        AnalysisState.Excluded => "분석 제외",
        AnalysisState.Missing => "영상 없음",
        _ => "처리 오류"
    };

    public static void Span(DrawingContext dc, Rect rect, AnalysisState state)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        dc.DrawRectangle(Brush(state.ToString()), null, rect);
        if (state == AnalysisState.Pending)
            return;

        Brush ink = state is AnalysisState.Completed or AnalysisState.Processing or AnalysisState.Failed
            ? Brushes.White : Brush("Muted");
        Pen pen = new(ink, 0.75);
        dc.PushClip(new RectangleGeometry(rect));
        if (state == AnalysisState.Completed)
        {
            dc.DrawLine(pen, new Point(rect.Left, rect.Top + 2), new Point(rect.Right, rect.Top + 2));
        }
        else
        {
            for (double x = rect.Left - rect.Height; x < rect.Right + rect.Height; x += 7)
            {
                if (state == AnalysisState.Static)
                {
                    dc.DrawEllipse(ink, null, new Point(x, rect.Top + rect.Height / 2), 0.8, 0.8);
                    continue;
                }

                if (state != AnalysisState.Processing)
                    dc.DrawLine(pen, new Point(x, rect.Bottom), new Point(x + rect.Height, rect.Top));
                if (state is AnalysisState.Processing or AnalysisState.Failed)
                    dc.DrawLine(pen, new Point(x, rect.Top), new Point(x + rect.Height, rect.Bottom));
                if (state == AnalysisState.Missing)
                    dc.DrawLine(pen, new Point(x, rect.Bottom - 2), new Point(x + rect.Height, rect.Top - 2));
            }
        }
        dc.Pop();
    }
}

public sealed class TimelineView : FrameworkElement
{
    internal const double ChartInset = 14;
    private const double ProgressTop = 22;
    private const double ProgressHeight = 10;
    private DateTimeOffset start;
    private DateTimeOffset end;
    private DateTimeOffset position;
    private IReadOnlyList<AnalysisSpan> spans = [];
    private IReadOnlyList<TimelineEvent> events = [];
    private string? hover;
    private double ChartWidth => Math.Max(1, ActualWidth - ChartInset * 2);
    internal event Action<DateTimeOffset>? Seek;
    internal event Action<double, int>? Zoom;

    public TimelineView()
    {
        Focusable = true;
        ClipToBounds = true;
        ToolTip = new System.Windows.Controls.ToolTip();
        ToolTipOpening += (_, args) =>
        {
            if (hover is null)
            {
                args.Handled = true;
                return;
            }
            ((System.Windows.Controls.ToolTip)ToolTip).Content = hover;
        };
    }

    internal void SetData(DateTimeOffset from, DateTimeOffset to, DateTimeOffset cursor,
        IReadOnlyList<AnalysisSpan> progress, IReadOnlyList<TimelineEvent> results)
    {
        start = from;
        end = to;
        position = cursor;
        spans = progress;
        events = results;
        InvalidateVisual();
    }

    internal void SetPosition(DateTimeOffset cursor)
    {
        position = cursor;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Drawing.Brush("Paper"), null, new Rect(RenderSize));
        if (end <= start || ActualHeight < 68)
            return;

        double chartBottom = ActualHeight - 10;
        Pen rule = new(Drawing.Brush("Line"), 1);
        DrawRuler(dc, chartBottom, rule);
        foreach (AnalysisSpan span in spans)
        {
            double left = X(span.Start);
            double right = X(span.End);
            Drawing.Span(dc, new Rect(left, ProgressTop, Math.Max(0, right - left), ProgressHeight), span.State);
        }

        DrawCounts(dc, chartBottom, rule);

        foreach (TimelineEvent item in events.Where(item => item.Score is null || (end - start).TotalHours <= 4))
        {
            double x = X(item.Time);
            Brush ink = Drawing.Brush(item.Score is null ? "Ink" : "Muted");
            dc.DrawEllipse(ink, null, new Point(x, 39), item.Score is null ? 3 : 1.5, item.Score is null ? 3 : 1.5);
        }

        if (position >= start && position < end)
        {
            double x = X(position);
            Pen head = new(Drawing.Brush("Ink"), 1.5);
            dc.DrawLine(head, new Point(x, 16), new Point(x, chartBottom + 3));
        }

        if (IsKeyboardFocused)
        {
            Pen focus = new(Drawing.Brush("Ink"), 1) { DashStyle = DashStyles.Dot };
            dc.DrawRectangle(null, focus, new Rect(2, 2, ActualWidth - 4, ActualHeight - 4));
        }
    }

    private void DrawRuler(DrawingContext dc, double chartBottom, Pen rule)
    {
        double duration = (end - start).TotalMinutes;
        int tickMinutes = new[] { 1, 2, 5, 10, 15, 30, 60, 120, 180, 360, 720 }
            .First(value => value >= duration / Math.Max(2, ChartWidth / 72));
        long ticks = TimeSpan.FromMinutes(tickMinutes).Ticks;
        long first = (start.Ticks + ticks - 1) / ticks * ticks;
        for (DateTimeOffset tick = new(first, start.Offset); tick < end; tick = tick.AddMinutes(tickMinutes))
        {
            double x = X(tick);
            dc.DrawLine(rule, new Point(x, 19), new Point(x, chartBottom));
            var text = Drawing.Text(this, tick.ToString("HH:mm"), 10, Drawing.Brush("Muted"));
            if (x + text.Width <= ActualWidth)
                dc.DrawText(text, new Point(x, 1));
        }
    }

    private void DrawCounts(DrawingContext dc, double bottom, Pen rule)
    {
        const double top = 48;
        int minutes = (end - start).TotalHours <= 4 ? 1 : 60;
        long ticks = TimeSpan.FromMinutes(minutes).Ticks;
        var bins = events.Where(item => item.Score is not null)
            .GroupBy(item => item.Time.Ticks / ticks * ticks)
            .Select(group => (Time: new DateTimeOffset(group.Key, start.Offset),
                People: group.Count(item => item.Kind == "사람"), Vehicles: group.Count(item => item.Kind == "차량")))
            .ToArray();
        int peak = Math.Max(1, bins.Select(bin => bin.People + bin.Vehicles).DefaultIfEmpty().Max());
        dc.DrawLine(rule, new Point(ChartInset, top), new Point(ActualWidth - ChartInset, top));
        dc.DrawLine(rule, new Point(ChartInset, bottom), new Point(ActualWidth - ChartInset, bottom));

        foreach (var bin in bins)
        {
            double left = X(bin.Time);
            double right = X(bin.Time.AddMinutes(minutes));
            double width = Math.Max(0.5, right - left - 2);
            double people = (bottom - top) * bin.People / peak;
            double vehicles = (bottom - top) * bin.Vehicles / peak;
            dc.DrawRectangle(Drawing.Brush("Ink"), null, new Rect(left, bottom - vehicles, width, vehicles));
            dc.DrawRectangle(Drawing.Brush("Pending"), null, new Rect(left, bottom - vehicles - people, width, people));
        }
    }

    private double Ratio(double x) => Math.Clamp((x - ChartInset) / ChartWidth, 0, 1);
    private double X(DateTimeOffset time) => ChartInset +
        Math.Clamp((time - start).Ticks / (double)(end - start).Ticks, 0, 1) * ChartWidth;
    private DateTimeOffset TimeAt(double x) => start + (end - start) * Math.Min(0.9999999, Ratio(x));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        Point point = e.GetPosition(this);
        if (end > start)
            Seek?.Invoke(FindMarker(point)?.Time ?? TimeAt(point.X));
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Zoom?.Invoke(Ratio(e.GetPosition(this).X), e.Delta);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (end <= start)
            return;
        Point point = e.GetPosition(this);
        DateTimeOffset time = TimeAt(point.X);
        AnalysisSpan? span = spans.FirstOrDefault(item => time >= item.Start && time < item.End);
        TimelineEvent? marker = FindMarker(point);
        string text;
        if (marker is not null)
        {
            text = $"{marker.Time:HH:mm:ss}  {marker.Name}";
        }
        else if (point.Y >= 44)
        {
            int minutes = (end - start).TotalHours <= 4 ? 1 : 60;
            long ticks = TimeSpan.FromMinutes(minutes).Ticks;
            DateTimeOffset bucket = new(time.Ticks / ticks * ticks, start.Offset);
            DateTimeOffset limit = bucket.AddMinutes(minutes);
            DateTimeOffset visibleBucket = bucket < start ? start : bucket;
            DateTimeOffset visibleLimit = limit > end ? end : limit;
            var counts = events.Where(item => item.Score is not null && item.Time >= bucket && item.Time < limit).ToArray();
            double covered = spans.Where(item => item.State is AnalysisState.Completed or AnalysisState.Static)
                .Sum(item => Math.Max(0, ((item.End < visibleLimit ? item.End : visibleLimit) -
                    (item.Start > visibleBucket ? item.Start : visibleBucket)).TotalSeconds));
            text = covered > 0 || counts.Length > 0
                ? $"{visibleBucket:HH:mm}–{visibleLimit:HH:mm}  사람 {counts.Count(item => item.Kind == "사람")}건 / 차량 {counts.Count(item => item.Kind == "차량")}건"
                : $"{visibleBucket:HH:mm}–{visibleLimit:HH:mm}  집계 없음";
            if (covered > 0 && covered < (visibleLimit - visibleBucket).TotalSeconds)
                text += $"  (분석 {TimeSpan.FromSeconds(covered):g})";
        }
        else
        {
            text = span is null ? $"{time:HH:mm:ss}" :
                $"{Drawing.Label(span.State)}  {span.Start:HH:mm:ss}–{span.End:HH:mm:ss}";
        }
        hover = text;
        if (((System.Windows.Controls.ToolTip)ToolTip).IsOpen)
            ((System.Windows.Controls.ToolTip)ToolTip).Content = text;
    }

    private TimelineEvent? FindMarker(Point point) => Math.Abs(point.Y - 39) <= 5
        ? events.Where(item => (item.Score is null || (end - start).TotalHours <= 4) &&
                               Math.Abs(X(item.Time) - point.X) <= 5)
            .OrderBy(item => Math.Abs(X(item.Time) - point.X)).FirstOrDefault()
        : null;

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
