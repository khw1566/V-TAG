using System.Globalization;
using System.Windows;
using System.Windows.Automation;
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
        AnalysisState.Missing => "시간대 공백",
        _ => "처리 오류"
    };

    public static void Span(DrawingContext dc, Rect rect, AnalysisState state)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        dc.DrawRectangle(Brush(state.ToString()), null, rect);
        // Light fills fall below 3:1 against the white track, so their edges carry the contrast.
        if (state is AnalysisState.Static or AnalysisState.Pending or AnalysisState.Excluded or AnalysisState.Missing &&
            rect.Width >= 2 && rect.Height >= 3)
            dc.DrawRectangle(null, new Pen(Brush("StateOutline"), 1),
                new Rect(rect.Left + 0.5, rect.Top + 0.5, rect.Width - 1, rect.Height - 1));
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
    private const double LabelWidth = 30;
    private const double RightInset = 14;
    private const double ProgressTop = 22;
    private DateTimeOffset start;
    private DateTimeOffset end;
    private DateTimeOffset position;
    private IReadOnlyList<RecordingLane> lanes = [];
    private Camera? selected;
    private IReadOnlyList<TimelineEvent> events = [];
    private IReadOnlyList<FlowBucket> buckets = [];
    private DrawingGroup? chart;
    private Size chartSize;
    private string? hover;
    private double ChartWidth => Math.Max(1, ActualWidth - LabelWidth - RightInset);
    private double LaneHeight => lanes.Count > 4 ? 10 : 18;
    // Thin 16 camera lanes give the bar most of their height so the state patterns stay readable.
    private double BarHeight => lanes.Count > 4 ? 7 : 5;
    private double BarOffset => lanes.Count > 4 ? 8 : 6;
    private double LanesEnd => ProgressTop + lanes.Count * LaneHeight;
    private double MarkerY => LanesEnd + 7;
    private double GraphTop => LanesEnd + 15;
    internal event Action<DateTimeOffset>? Seek;
    internal event Action<Camera, DateTimeOffset>? SeekRecording;
    internal event Action<TimelineEvent>? OpenMarker;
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
        IReadOnlyList<RecordingLane> progress, Camera activeCamera, EventReport report)
    {
        start = from;
        end = to;
        position = cursor;
        lanes = progress;
        selected = activeCamera;
        events = report.Events.Where(item => item.Time >= from && item.Time < to).ToArray();
        buckets = report.Buckets.Where(bucket => bucket.Start < to && bucket.End > from).ToArray();
        Height = Math.Max(146, GraphTop + 37);
        chart = null;
        AutomationProperties.SetItemStatus(this, string.Join(", ", lanes.Select(lane => lane.Camera.Name)));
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
        if (chart is null || chartSize != RenderSize)
        {
            chart = new DrawingGroup();
            chartSize = RenderSize;
            using DrawingContext content = chart.Open();
            DrawChart(content, chartBottom);
        }
        dc.DrawDrawing(chart);

        if (position >= start && position < end)
        {
            double x = X(position);
            Pen head = new(Drawing.Brush("Ink"), 1.5);
            dc.DrawLine(head, new Point(x, 16), new Point(x, chartBottom + 3));
        }

        if (IsKeyboardFocused)
        {
            dc.DrawRectangle(null, new Pen(Drawing.Brush("Ink"), 2), new Rect(1, 1, ActualWidth - 2, ActualHeight - 2));
        }
    }

    private void DrawChart(DrawingContext dc, double chartBottom)
    {
        Pen rule = new(Drawing.Brush("Line"), 1);
        DrawRuler(dc, chartBottom, rule);
        for (int index = 0; index < lanes.Count; index++)
        {
            var lane = lanes[index];
            double top = ProgressTop + index * LaneHeight;
            if (lane.Camera == selected)
                dc.DrawRectangle(Drawing.Brush("Selected"), null, new Rect(1, top, LabelWidth - 2, LaneHeight));
            var label = Drawing.Text(this, lane.Camera.Id.ToString("00", CultureInfo.InvariantCulture),
                lanes.Count > 4 ? 8 : 11, Drawing.Brush(lane.Registered ? "Ink" : "Muted"));
            dc.DrawText(label, new Point((LabelWidth - label.Width) / 2, top + (LaneHeight - label.Height) / 2));
            if (!lane.Registered)
            {
                dc.DrawRectangle(Drawing.Brush("Surface"), null,
                    new Rect(LabelWidth, top + LaneHeight - BarOffset, ChartWidth, BarHeight));
            }
            else
            {
                foreach (var span in lane.Progress)
                {
                    double left = X(span.Start);
                    double right = X(span.End);
                    Drawing.Span(dc, new Rect(left, top + LaneHeight - BarOffset, right - left, BarHeight), span.State);
                }
            }
            foreach (var mark in Marks(lane, index))
                mark.Draw(dc);
        }

        DrawCounts(dc, chartBottom, rule);

        foreach (TimelineEvent item in events.Where(item => item.Score is null || (end - start).TotalHours <= 4))
        {
            double x = X(item.Time);
            Brush ink = Drawing.Brush(item.Score is null ? "Ink" : "Muted");
            dc.DrawEllipse(ink, null, new Point(x, MarkerY), item.Score is null ? 3 : 1.5, item.Score is null ? 3 : 1.5);
        }

    }

    private void DrawRuler(DrawingContext dc, double chartBottom, Pen rule)
    {
        var channelLabel = Drawing.Text(this, "카메라", 9, Drawing.Brush("Muted"));
        dc.DrawText(channelLabel, new Point((LabelWidth - channelLabel.Width) / 2, 2));
        double duration = (end - start).TotalSeconds;
        int tickSeconds = new[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200 }
            .First(value => value >= duration / Math.Max(2, ChartWidth / 72));
        long ticks = TimeSpan.FromSeconds(tickSeconds).Ticks;
        long first = (start.Ticks + ticks - 1) / ticks * ticks;
        for (DateTimeOffset tick = new(first, start.Offset); tick < end; tick = tick.AddSeconds(tickSeconds))
        {
            double x = X(tick);
            dc.DrawLine(rule, new Point(x, 19), new Point(x, chartBottom));
            var text = Drawing.Text(this, tick.ToString(tickSeconds < 60 ? "HH:mm:ss" : "HH:mm"), 10, Drawing.Brush("Muted"));
            if (x + text.Width <= ActualWidth)
                dc.DrawText(text, new Point(x, 1));
        }
    }

    private void DrawCounts(DrawingContext dc, double bottom, Pen rule)
    {
        double top = GraphTop;
        long peak = Math.Max(1, buckets.Select(bin => bin.People + bin.Vehicles).DefaultIfEmpty().Max());
        dc.DrawLine(rule, new Point(LabelWidth, top), new Point(ActualWidth - RightInset, top));
        dc.DrawLine(rule, new Point(LabelWidth, bottom), new Point(ActualWidth - RightInset, bottom));

        foreach (var bin in buckets.Where(bin => bin.People > 0 || bin.Vehicles > 0))
        {
            double left = X(bin.Start);
            double right = X(bin.End);
            double width = Math.Max(0.5, right - left - 2);
            double people = (bottom - top) * bin.People / peak;
            double vehicles = (bottom - top) * bin.Vehicles / peak;
            dc.DrawRectangle(Drawing.Brush("Ink"), null, new Rect(left, bottom - vehicles, width, vehicles));
            dc.DrawRectangle(Drawing.Brush("Pending"), null, new Rect(left, bottom - vehicles - people, width, people));
        }
    }

    private double Ratio(double x) => Math.Clamp((x - LabelWidth) / ChartWidth, 0, 1);
    private double X(DateTimeOffset time) => LabelWidth +
        Math.Clamp((time - start).Ticks / (double)(end - start).Ticks, 0, 1) * ChartWidth;
    private DateTimeOffset TimeAt(double x) => start + (end - start) * Math.Min(0.9999999, Ratio(x));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        Point point = e.GetPosition(this);
        if (end > start)
        {
            if (LaneAt(point) is { } index)
            {
                var lane = lanes[index];
                var mark = RecordingMark.At(Marks(lane, index), point);
                if (point.X >= LabelWidth)
                    SeekRecording?.Invoke(lane.Camera, mark?.SeekTime(start) ?? TimeAt(point.X));
            }
            else if (FindMarker(point) is { } marker)
                OpenMarker?.Invoke(marker);
            else
                Seek?.Invoke(TimeAt(point.X));
        }
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            return;
        Zoom?.Invoke(Ratio(e.GetPosition(this).X), e.Delta);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (end <= start)
            return;
        Point point = e.GetPosition(this);
        DateTimeOffset time = TimeAt(point.X);
        TimelineEvent? marker = FindMarker(point);
        string text;
        if (marker is not null)
        {
            text = $"{marker.Time:HH:mm:ss}  {marker.Name}";
        }
        else if (LaneAt(point) is { } index)
        {
            var lane = lanes[index];
            var shortVideo = RecordingMark.At(Marks(lane, index), point);
            var span = lane.Progress.FirstOrDefault(item => time >= item.Start && time < item.End);
            text = $"{lane.Camera.Name}  " + (shortVideo?.Description ?? (!lane.Registered ? "영상 미등록" :
                point.X < LabelWidth ? "녹화 시간" : span is null ? $"{time:HH:mm:ss}" :
                    $"{Drawing.Label(span.State)}  {span.Start:HH:mm:ss}–{span.End:HH:mm:ss}"));
        }
        else if (point.Y >= GraphTop)
        {
            var bucket = buckets.FirstOrDefault(item => time >= item.Start && time < item.End);
            text = bucket is null ? $"{time:HH:mm:ss}  집계 없음" : bucket.Analyzed > TimeSpan.Zero || bucket.People + bucket.Vehicles > 0
                ? $"{bucket.Start:HH:mm:ss}–{bucket.End:HH:mm:ss}  사람 {bucket.People}건 / 차량 {bucket.Vehicles}건"
                : $"{bucket.Start:HH:mm:ss}–{bucket.End:HH:mm:ss}  집계 없음";
            if (bucket is not null && bucket.Analyzed > TimeSpan.Zero && bucket.Missing > TimeSpan.Zero)
                text += $"  (분석 {bucket.Analyzed:g})";
        }
        else
        {
            text = $"{time:HH:mm:ss}";
        }
        hover = text;
        if (((System.Windows.Controls.ToolTip)ToolTip).IsOpen)
            ((System.Windows.Controls.ToolTip)ToolTip).Content = text;
    }

    private int? LaneAt(Point point) => point.Y >= ProgressTop && point.Y < LanesEnd
        ? (int)((point.Y - ProgressTop) / LaneHeight) : null;

    private RecordingMark[] Marks(RecordingLane lane, int index) => RecordingMark.Create(lane.Recordings,
        start, end, LabelWidth, ChartWidth, ProgressTop + index * LaneHeight + Math.Max(0, LaneHeight - RecordingMark.Size - 4));

    private TimelineEvent? FindMarker(Point point) => Math.Abs(point.Y - MarkerY) <= 5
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
