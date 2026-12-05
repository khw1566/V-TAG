using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VTag.Desktop;

internal sealed record FeedLane(Camera Camera, IReadOnlyList<AnalysisSpan> Progress);

internal sealed class EventFeedView : FrameworkElement
{
    internal const double Ruler = 62;
    internal const double MarginY = 12;
    internal const double MinimumScale = 140;
    internal const double MaximumScale = 90_000;
    private const double GroupHeight = 19;
    private readonly record struct EventGroup(DateTimeOffset Time, int Start, int Count);
    private sealed record Mark(Rect Area, TimelineEvent[] Source, int Start, int Count)
    {
        internal TimelineEvent First => Source[Start];
    }
    private DateTimeOffset day;
    private DateTimeOffset playhead;
    private FeedLane[] lanes = [];
    private TimelineEvent[][] events = [];
    private EventGroup[][] groups = [];
    private readonly List<Mark> marks = [];
    private TimelineEvent? selection;
    private double offset;
    private double viewport;
    private double horizontalOffset;
    private int focusedLane;
    internal double Scale { get; private set; } = 2100;

    internal event Action<TimelineEvent>? Pick;
    internal event Action<TimelineEvent>? Open;
    internal event Action<Camera, DateTimeOffset>? Seek;

    public EventFeedView()
    {
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetHelpText(this, "위아래 키로 같은 카메라 이벤트 탐색. 좌우 키로 카메라 이동. Enter로 원본 열기. Ctrl과 휠 또는 Ctrl과 더하기·빼기로 확대·축소.");
        var tooltip = new ToolTip();
        ToolTip = tooltip;
        ToolTipOpening += (_, args) =>
        {
            var point = Mouse.GetPosition(this);
            var mark = point.X >= horizontalOffset + Ruler ? marks.LastOrDefault(item => item.Area.Contains(point)) : null;
            if (mark is not null)
            {
                tooltip.Content = mark.Count == 1 ? Describe(mark.First) : $"{mark.Count:N0}개 이벤트 · 클릭하여 목록 열기";
                return;
            }
            if (point.X >= horizontalOffset + Ruler && lanes.Length > 0 && ActualWidth > Ruler)
            {
                int lane = LaneAt(point.X);
                var time = TimeAt(point.Y);
                var part = lanes[lane].Progress.FirstOrDefault(span => span.Start <= time && time < span.End);
                if (part is not null)
                {
                    tooltip.Content = $"{lanes[lane].Camera.Name} · {Drawing.Label(part.State)}\n{part.Start:HH:mm:ss} ~ {part.End:HH:mm:ss}";
                    return;
                }
            }
            args.Handled = true;
        };
    }

    internal void SetData(DateTimeOffset start, FeedLane[] channels, TimelineEvent[] source)
    {
        day = start;
        lanes = channels;
        focusedLane = Math.Clamp(focusedLane, 0, Math.Max(0, lanes.Length - 1));
        var byCamera = source.ToLookup(item => item.Camera);
        events = lanes.Select(lane => byCamera[lane.Camera].OrderBy(item => item.Time).ToArray()).ToArray();
        GroupEvents();
        InvalidateVisual();
    }

    internal void SelectEvent(TimelineEvent? item)
    {
        selection = item;
        if (item is not null && Array.FindIndex(lanes, lane => lane.Camera == item.Camera) is int index && index >= 0)
            focusedLane = index;
        AutomationProperties.SetItemStatus(this, item is null ? "" : Describe(item));
        InvalidateVisual();
    }

    internal void SetScale(double height)
    {
        Scale = Math.Clamp(height, MinimumScale, MaximumScale);
        GroupEvents();
        InvalidateMeasure();
        InvalidateVisual();
    }

    internal void SetViewport(double scroll, double height, double horizontal)
    {
        offset = scroll;
        viewport = height;
        horizontalOffset = horizontal;
        InvalidateVisual();
    }

    internal void SetPlayhead(DateTimeOffset time)
    {
        playhead = time;
        InvalidateVisual();
    }

    internal double Y(DateTimeOffset time) => MarginY + Math.Clamp((time - day).TotalDays, 0, 1) * Scale;
    internal DateTimeOffset TimeAt(double y) => day.AddSeconds(Math.Clamp((y - MarginY) / Scale * 86400, 0, 86399.999));
    protected override Size MeasureOverride(Size availableSize) => new(double.IsFinite(availableSize.Width) ? availableSize.Width : 620, Scale + MarginY * 2);

    protected override void OnRender(DrawingContext context)
    {
        marks.Clear();
        if (lanes.Length == 0 || ActualWidth <= Ruler || viewport <= 0)
            return;
        double width = (ActualWidth - Ruler) / lanes.Length;
        double top = Math.Max(0, offset);
        double bottom = Math.Min(ActualHeight, offset + viewport);
        context.DrawRectangle(Drawing.Brush("Paper"), null, new Rect(0, top, ActualWidth, Math.Max(0, bottom - top)));
        var rule = new Pen(Drawing.Brush("Line"), 1);
        double firstMinute = (TimeAt(top) - day).TotalMinutes;
        double lastMinute = (TimeAt(bottom) - day).TotalMinutes;
        int step = new[] { 1, 5, 15, 30, 60, 120, 240, 480 }.First(value => value * Scale / 1440 >= 17 || value == 480);
        var ticks = new List<(double Y, string Text)>();
        for (int minute = (int)(firstMinute / step) * step; minute <= Math.Ceiling(lastMinute); minute += step)
        {
            double y = Y(day.AddMinutes(minute));
            if (y < top || y > bottom)
                continue;
            context.DrawLine(rule, new Point(Ruler, y), new Point(ActualWidth, y));
            ticks.Add((y, day.AddMinutes(minute).ToString("HH:mm", CultureInfo.InvariantCulture)));
        }
        double head = Y(playhead);
        if (head >= top && head <= bottom)
            context.DrawLine(new Pen(Drawing.Brush("Ink"), 1.2), new Point(Ruler, head), new Point(ActualWidth, head));
        for (int lane = 0; lane < lanes.Length; lane++)
        {
            double left = Ruler + lane * width;
            context.DrawLine(rule, new Point(left, top), new Point(left, bottom));
            foreach (var part in lanes[lane].Progress)
            {
                double start = Math.Max(top, Y(part.Start)), end = Math.Min(bottom, Y(part.End));
                if (end > start)
                    DrawProgress(context, new Rect(left + 2, start, 7, end - start), part.State);
            }
            var source = events[lane];
            int selectedIndex = selection is { } itemSelected && itemSelected.Camera == lanes[lane].Camera
                ? FindEvent(source, itemSelected) : -1;
            var visible = groups[lane];
            int firstVisible = Array.BinarySearch(visible, new EventGroup(TimeAt(top - GroupHeight), 0, 0), TimeOrder);
            for (int groupIndex = firstVisible < 0 ? ~firstVisible : firstVisible; groupIndex < visible.Length; groupIndex++)
            {
                var (time, first, count) = visible[groupIndex];
                double y = Y(time);
                if (y > bottom + GroupHeight)
                    break;
                bool selected = selectedIndex >= first && selectedIndex < first + count;
                var box = new Rect(left + 11, y - 8, Math.Max(1, width - 15), 17);
                if (selected)
                    context.DrawRectangle(Drawing.Brush("Selected"), rule, box);
                var item = source[first];
                string content = count > 1 ? $"{item.Time:HH:mm:ss}  {count:N0}건"
                    : $"{item.Time:HH:mm:ss}  {EventLabels.Action(item.Evidence?.Action ?? "Manual")}";
                context.PushClip(new RectangleGeometry(box));
                DrawGlyph(context, new Point(box.Left + 7, y), item.Evidence?.Action, count > 1);
                Label(content, box.Left + 15, y - 7, 10, "Ink");
                context.Pop();
                marks.Add(new Mark(box, source, first, count));
            }
        }
        if (IsKeyboardFocused)
            context.DrawRectangle(null, new Pen(Drawing.Brush("Muted"), 1) { DashStyle = DashStyles.Dot },
                new Rect(Ruler + focusedLane * width + 1, top + 1, Math.Max(0, width - 2), Math.Max(0, bottom - top - 2)));

        context.DrawRectangle(Drawing.Brush("Paper"), null, new Rect(horizontalOffset, top, Ruler, Math.Max(0, bottom - top)));
        context.DrawLine(rule, new Point(horizontalOffset + Ruler, top), new Point(horizontalOffset + Ruler, bottom));
        foreach (var tick in ticks)
            Label(tick.Text, horizontalOffset + 5, tick.Y - 7, 10, "Muted");

        void Label(string value, double x, double y, double size, string brush) =>
            context.DrawText(Drawing.Text(this, value, size, Drawing.Brush(brush)), new Point(x, y));
    }

    private static void DrawProgress(DrawingContext context, Rect rect, AnalysisState state)
    {
        context.PushClip(new RectangleGeometry(rect));
        // The common progress painter draws horizontal patterns. Rotate its coordinate system for a vertical track.
        context.PushTransform(new MatrixTransform(new Matrix(0, 1, -1, 0, rect.Right, rect.Top)));
        Drawing.Span(context, new Rect(0, 0, rect.Height, rect.Width), state);
        context.Pop();
        context.Pop();
    }

    private static void DrawGlyph(DrawingContext context, Point point, string? action, bool grouped)
    {
        var ink = Drawing.Brush("Ink");
        var pen = new Pen(ink, 1.2);
        if (grouped || action is null or "Manual")
            context.DrawRectangle(grouped ? ink : null, pen, new Rect(point.X - 3, point.Y - 3, 6, 6));
        else if (action is "Entry" or "Exit" or "Crossing")
        {
            double delta = action == "Exit" ? -3 : 3;
            context.DrawLine(pen, point - new Vector(delta, 0), point + new Vector(delta, 0));
            context.DrawLine(pen, point - new Vector(0, 3), point + new Vector(delta, 0));
            context.DrawLine(pen, point + new Vector(0, 3), point + new Vector(delta, 0));
        }
        else
            context.DrawEllipse(action == "Appearance" ? ink : null, pen, point, 3, 3);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        if (lanes.Length == 0 || ActualWidth <= Ruler)
            return;
        Focus();
        var point = args.GetPosition(this);
        if (point.X < horizontalOffset + Ruler)
        {
            Seek?.Invoke(lanes[focusedLane].Camera, TimeAt(point.Y));
            args.Handled = true;
            return;
        }
        var mark = marks.LastOrDefault(item => item.Area.Contains(point));
        focusedLane = LaneAt(point.X);
        if (mark is null)
            Seek?.Invoke(lanes[focusedLane].Camera, TimeAt(point.Y));
        else if (mark.Count > 1)
            OpenGroup(mark.Source.Skip(mark.Start).Take(mark.Count));
        else
        {
            Pick?.Invoke(mark.First);
            if (args.ClickCount > 1)
                Open?.Invoke(mark.First);
        }
        args.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        if (lanes.Length == 0)
            return;
        var at = selection?.Time ?? playhead;
        TimelineEvent? next = null;
        switch (args.Key)
        {
            case Key.Enter when selection is not null:
                Open?.Invoke(selection);
                break;
            case Key.Left:
            case Key.Right:
                focusedLane = Math.Clamp(focusedLane + (args.Key == Key.Left ? -1 : 1), 0, lanes.Length - 1);
                var lane = events[focusedLane];
                int index = LowerBound(lane, at);
                if (index > 0 && (index == lane.Length || at - lane[index - 1].Time <= lane[index].Time - at))
                    index--;
                next = lane.ElementAtOrDefault(index);
                break;
            case Key.Up:
            case Key.Down:
                var source = events[focusedLane];
                int chosen = selection is null ? -1 : FindEvent(source, selection);
                int target = chosen >= 0 ? chosen + (args.Key == Key.Up ? -1 : 1) :
                    LowerBound(source, at) - (args.Key == Key.Up ? 1 : 0);
                next = source.ElementAtOrDefault(target);
                break;
            default:
                return;
        }
        if (next is not null)
        {
            Pick?.Invoke(next);
            double y = Y(next.Time);
            if (y < offset || y >= offset + viewport)
                BringIntoView(new Rect(0, y, 1, 20));
        }
        InvalidateVisual();
        args.Handled = true;
    }

    private void OpenGroup(IEnumerable<TimelineEvent> group)
    {
        var list = new ListBox { ItemsSource = group.ToArray(), DisplayMemberPath = nameof(TimelineEvent.Display), MinWidth = 235, MaxHeight = 275,
            ItemContainerStyle = Tips.FromBinding(nameof(TimelineEvent.Display)) };
        var open = new Button { Content = "장면 이동", ToolTip = "선택 이벤트의 원본 시점 열기", IsEnabled = false, Margin = new Thickness(0, 5, 0, 0) };
        var stack = new StackPanel { Margin = new Thickness(6), Children = { list, open } };
        var menu = new ContextMenu { PlacementTarget = this,
            Items = { new MenuItem { Header = stack, StaysOpenOnClick = true, Focusable = false } } };
        list.SelectionChanged += (_, _) =>
        {
            open.IsEnabled = list.SelectedItem is TimelineEvent;
            if (list.SelectedItem is TimelineEvent item)
                Pick?.Invoke(item);
        };
        open.Click += (_, _) => OpenSelection();
        list.MouseDoubleClick += (_, _) => OpenSelection();
        list.KeyDown += (_, args) => { if (args.Key == Key.Enter) { OpenSelection(); args.Handled = true; } };
        menu.Opened += (_, _) => list.Focus();
        menu.Closed += (_, _) => Focus();
        menu.IsOpen = true;

        void OpenSelection()
        {
            if (list.SelectedItem is TimelineEvent item)
            {
                menu.IsOpen = false;
                Open?.Invoke(item);
            }
        }
    }

    private static readonly IComparer<EventGroup> TimeOrder = Comparer<EventGroup>.Create((left, right) => left.Time.CompareTo(right.Time));

    private void GroupEvents()
    {
        groups = events.Select(source =>
        {
            var result = new List<EventGroup>();
            for (int start = 0; start < source.Length;)
            {
                var time = source[start].Time;
                double end = Y(time) + GroupHeight;
                int next = end >= Y(day.AddDays(1)) ? source.Length : Math.Max(start + 1, LowerBound(source, TimeAt(end)));
                result.Add(new EventGroup(time, start, next - start));
                start = next;
            }
            return result.ToArray();
        }).ToArray();
    }

    private int LaneAt(double x) => Math.Clamp((int)((x - Ruler) * lanes.Length / (ActualWidth - Ruler)), 0, lanes.Length - 1);

    private static int FindEvent(TimelineEvent[] source, TimelineEvent item)
    {
        for (int index = LowerBound(source, item.Time); index < source.Length && source[index].Time == item.Time; index++)
            if (item.SameEvent(source[index]))
                return index;
        return -1;
    }

    private static int LowerBound(TimelineEvent[] source, DateTimeOffset time)
    {
        int first = 0, last = source.Length;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            if (source[middle].Time < time)
                first = middle + 1;
            else
                last = middle;
        }
        return first;
    }

    private static string Describe(TimelineEvent item) =>
        $"{item.Camera.Name} · {item.Time:HH:mm:ss.fff} · {item.Name} · {item.Note}";
}
