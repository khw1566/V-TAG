using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VTag.Desktop;

internal sealed class CameraTile : FrameworkElement
{
    private const double SourceWidth = 640;
    private const double SourceHeight = 360;
    private static readonly Rect FullFrame = new(0, 0, SourceWidth, SourceHeight);
    private DemoFrame? frame;
    private IReadOnlyList<AnalysisSpan> spans = [];
    private DateTimeOffset rangeStart;
    private DateTimeOffset rangeEnd;
    private Point? dragStart;
    private Point dragEnd;
    private bool showDetections;
    private int minScore;
    private string? progressTip;
    internal Camera Camera { get; }
    internal Rect Crop { get; private set; } = FullFrame;
    internal bool IsSelected { get; set; }
    internal event Action<CameraTile>? Selected;
    internal event Action<CameraTile>? OpenSingle;
    internal event Action<CameraTile>? CropChanged;
    internal event Action<CameraTile, DateTimeOffset>? Seek;

    public CameraTile(Camera camera, Rect? crop)
    {
        Camera = camera;
        Crop = crop ?? FullFrame;
        Focusable = true;
        ClipToBounds = true;
        Margin = new Thickness(2);
        AutomationProperties.SetName(this, camera.Name);
        AutomationProperties.SetHelpText(this, "Enter로 단일 보기, Shift+F10으로 빠른 메뉴, Esc로 확대 초기화");
        ToolTip = new ToolTip();
        ToolTipOpening += (_, args) =>
        {
            args.Handled = progressTip is null;
            ((ToolTip)ToolTip).Content = progressTip;
        };
    }

    internal void Update(DemoFrame current, IReadOnlyList<AnalysisSpan> progress, DateTimeOffset start,
        DateTimeOffset end, bool detections, int score)
    {
        frame = current;
        spans = progress;
        rangeStart = start;
        rangeEnd = end;
        showDetections = detections;
        minScore = score;
        InvalidateVisual();
    }

    internal void ResetCrop()
    {
        Crop = FullFrame;
        CropChanged?.Invoke(this);
        InvalidateVisual();
    }

    internal bool IsZoomed => Crop != FullFrame;
    internal FrameReference? CurrentReference => frame?.HasVideo == true ? frame.Source : null;

    internal void DrawCapture(DrawingContext dc, Rect bounds, bool overlays)
    {
        dc.DrawRectangle(Drawing.Brush("Surface"), null, bounds);
        if (frame is null)
            return;

        if (!frame.HasVideo)
        {
            var gap = Drawing.Text(this, "영상 없음", 13, Drawing.Brush("Muted"));
            dc.DrawText(gap, new Point(bounds.X + (bounds.Width - gap.Width) / 2,
                bounds.Y + (bounds.Height - gap.Height) / 2));
        }
        else
        {
            Rect viewport = Fit(bounds, Crop);
            Matrix transform = SourceTransform(viewport);
            dc.PushClip(new RectangleGeometry(viewport));
            dc.PushTransform(new MatrixTransform(transform));
            PaintFrame(dc, frame, overlays);
            dc.Pop();
            dc.Pop();
        }

        if (overlays)
        {
            double font = bounds.Width < 200 ? 10 : 12;
            var name = Drawing.Text(this, Camera.Name, font, Drawing.Brush("Paper"));
            var time = Drawing.Text(this, frame.Time.ToString("HH:mm:ss"), font, Drawing.Brush("Paper"));
            double nameWidth = Math.Min(bounds.Width - 18, name.Width + 12);
            if (nameWidth > 0)
            {
                Rect chip = new(bounds.Left + 8, bounds.Top + 7, nameWidth, name.Height + 6);
                dc.DrawRectangle(Drawing.Brush("Ink"), null, chip);
                dc.PushClip(new RectangleGeometry(chip));
                dc.DrawText(name, chip.TopLeft + new Vector(6, 3));
                dc.Pop();
            }
            if (bounds.Width > nameWidth + time.Width + 35)
            {
                Rect chip = new(bounds.Right - time.Width - 20, bounds.Top + 7, time.Width + 12, time.Height + 6);
                dc.DrawRectangle(Drawing.Brush("Ink"), null, chip);
                dc.DrawText(time, chip.TopLeft + new Vector(6, 3));
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 8 || ActualHeight < 12)
            return;
        DrawCapture(dc, VideoBounds, true);
        if (rangeEnd > rangeStart)
        {
            foreach (AnalysisSpan span in spans)
            {
                double left = X(span.Start);
                double right = X(span.End);
                Drawing.Span(dc, new Rect(left, ActualHeight - 7, right - left, 7), span.State);
            }
            if (frame is not null && frame.Time >= rangeStart && frame.Time < rangeEnd)
            {
                double x = X(frame.Time);
                dc.DrawLine(new Pen(Drawing.Brush("Ink"), 1), new Point(x, ActualHeight - 8), new Point(x, ActualHeight));
            }
        }

        Pen border = new(Drawing.Brush(IsSelected || IsKeyboardFocused ? "Ink" : "Line"),
            IsSelected || IsKeyboardFocused ? 2 : 1);
        if (IsKeyboardFocused)
            border.DashStyle = DashStyles.Dash;
        dc.DrawRectangle(null, border, new Rect(1, 1, ActualWidth - 2, ActualHeight - 2));

        if (dragStart is Point point)
        {
            Pen selection = new(Drawing.Brush("Ink"), 1) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, new Pen(Drawing.Brush("Paper"), 2), new Rect(point, dragEnd));
            dc.DrawRectangle(null, selection, new Rect(point, dragEnd));
        }
    }

    private void PaintFrame(DrawingContext dc, DemoFrame sample, bool overlays)
    {
        // The fixed drawing and moving shapes are synthetic playback inputs.
        int variant = (Camera.Id - 1) % 4;
        SolidColorBrush sky = Shade((byte)(193 + variant * 7));
        dc.DrawRectangle(sky, null, FullFrame);
        dc.DrawRectangle(Shade(133), null, new Rect(0, 110, 640, 250));
        dc.DrawGeometry(Shade(117), null, Geometry.Parse("M0,202 L241,120 365,120 640,214 640,360 0,360 Z"));
        dc.DrawGeometry(Shade(97), null, Geometry.Parse("M280,118 L336,118 624,360 65,360 Z"));
        dc.DrawLine(new Pen(Shade(179), 1.5) { DashStyle = DashStyles.Dash },
            new Point(308, 128), new Point(340, 360));
        for (int i = 0; i < 6; i++)
        {
            int width = 58 + (i * 17 + variant * 9) % 45;
            int height = 23 + (i * 11 + variant * 6) % 43;
            int x = i < 3 ? i * 77 : 411 + (i - 3) * 77;
            dc.DrawRectangle(Shade((byte)(105 + i * 9)), null, new Rect(x, 118 - height, width, height));
            for (int j = 12; j < width - 8; j += 18)
                dc.DrawRectangle(Shade(184), null, new Rect(x + j, 124 - height, 9, 7));
        }
        for (int i = 0; i < 4; i++)
        {
            int x = 25 + i * 45;
            dc.DrawLine(new Pen(Shade(78), 4), new Point(x, 158), new Point(x, 207 - i * 9));
            dc.DrawEllipse(Shade((byte)(94 + i * 9)), null, new Point(x, 151), 18, 24);
        }

        double phase = ((sample.Source.Pts % 700) / 700d + Camera.Id * 0.13) % 1;
        double y = 146 + phase * 155;
        double size = 18 + phase * 37;
        Rect vehicle = new(315 + phase * 52, y, size * 1.45, size);
        dc.DrawRoundedRectangle(Shade(63), null, vehicle, 4, 4);
        dc.DrawRectangle(Shade(159), null, new Rect(vehicle.X + size * .20, y + size * .18, size, size * .36));
        double personX = 227 - phase * 63;
        double personY = 167 + phase * 68;
        Rect person = new(personX - 5, personY - 8, 10, 24);
        dc.DrawEllipse(Shade(202), null, new Point(personX, personY - 4), 4, 4);
        dc.DrawLine(new Pen(Shade(59), 5), new Point(personX, personY), new Point(personX, personY + 11));
        Pen leg = new(Shade(59), 2);
        dc.DrawLine(leg, new Point(personX, personY + 9), new Point(personX - 4, personY + 16));
        dc.DrawLine(leg, new Point(personX, personY + 9), new Point(personX + 3, personY + 16));

        if (overlays && showDetections)
        {
            DrawDetection(dc, vehicle, "차량", 89, "VehicleOverlay");
            DrawDetection(dc, person, "사람", 65, "PersonOverlay");
        }
    }

    private void DrawDetection(DrawingContext dc, Rect box, string label, int score, string key)
    {
        if (score < minScore)
            return;
        Brush brush = Drawing.Brush(key);
        box.Inflate(3, 3);
        dc.DrawRectangle(null, new Pen(brush, 1.5), box);
        dc.DrawText(Drawing.Text(this, $"{label} {score}%", 11, brush), new Point(box.Left, box.Top - 17));
    }

    private static SolidColorBrush Shade(byte level) => new(Color.FromRgb(level, level, level));
    private Rect VideoBounds => new(1, 1, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 8));
    private double X(DateTimeOffset time) => Math.Clamp((time - rangeStart).Ticks /
        (double)(rangeEnd - rangeStart).Ticks, 0, 1) * ActualWidth;

    private static Rect Fit(Rect bounds, Rect source)
    {
        double scale = Math.Min(bounds.Width / source.Width, bounds.Height / source.Height);
        double width = source.Width * scale;
        double height = source.Height * scale;
        return new Rect(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }

    private Matrix SourceTransform(Rect dest)
    {
        double scale = dest.Width / Crop.Width;
        return new Matrix(scale, 0, 0, scale, dest.X - Crop.X * scale, dest.Y - Crop.Y * scale);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        Selected?.Invoke(this);
        Point point = e.GetPosition(this);
        if (point.Y >= ActualHeight - 7 && rangeEnd > rangeStart)
        {
            Seek?.Invoke(this, rangeStart + (rangeEnd - rangeStart) * Math.Clamp(point.X / ActualWidth, 0, .9999999));
        }
        else if (e.ClickCount == 2)
        {
            OpenSingle?.Invoke(this);
        }
        else if (frame?.HasVideo == true && Fit(VideoBounds, Crop).Contains(point))
        {
            dragStart = dragEnd = point;
            CaptureMouse();
        }
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        Selected?.Invoke(this);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point point = e.GetPosition(this);
        if (dragStart is null)
        {
            progressTip = null;
            if (point.Y >= ActualHeight - 7 && rangeEnd > rangeStart && ActualWidth > 0)
            {
                DateTimeOffset time = rangeStart + (rangeEnd - rangeStart) *
                    Math.Clamp(point.X / ActualWidth, 0, .9999999);
                AnalysisSpan? span = spans.FirstOrDefault(item => time >= item.Start && time < item.End);
                if (span is not null)
                    progressTip = $"{Drawing.Label(span.State)}  {span.Start:HH:mm:ss}–{span.End:HH:mm:ss}";
            }
            if (((ToolTip)ToolTip).IsOpen)
                ((ToolTip)ToolTip).Content = progressTip;
            return;
        }
        Rect viewport = Fit(VideoBounds, Crop);
        dragEnd = new Point(Math.Clamp(point.X, viewport.Left, viewport.Right),
            Math.Clamp(point.Y, viewport.Top, viewport.Bottom));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (dragStart is not Point origin)
            return;
        Rect selection = new(origin, dragEnd);
        dragStart = null;
        ReleaseMouseCapture();
        if (selection.Width >= 10 && selection.Height >= 10)
        {
            Matrix inverse = SourceTransform(Fit(VideoBounds, Crop));
            inverse.Invert();
            Rect selected = new(inverse.Transform(selection.TopLeft), inverse.Transform(selection.BottomRight));
            selected.Intersect(Crop);
            if (!selected.IsEmpty && selected.Width >= 4 && selected.Height >= 4)
            {
                Crop = selected;
                CropChanged?.Invoke(this);
            }
        }
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        dragStart = null;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        if (IsKeyboardFocused)
            Selected?.Invoke(this);
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
