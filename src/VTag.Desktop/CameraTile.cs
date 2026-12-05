using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VTag.Media;

namespace VTag.Desktop;

internal sealed class CameraTile : Decorator
{
    private const double SourceWidth = 640;
    private const double SourceHeight = 360;
    private const double ResetWidth = 28;
    private const double ResetHeight = 26;
    private const double ResetMargin = 4;
    internal const string ResetAction = "확대 초기화";
    private static readonly Rect FullFrame = new(0, 0, SourceWidth, SourceHeight);
    private readonly Button resetButton;
    private readonly System.Windows.Shapes.Path resetIcon;
    private bool showingImport;
    private PlaybackFrame? frame;
    private PlaybackFrame? liveFrame;
    private PlaybackFrame? DisplayFrame => liveFrame ?? frame;
    private DateTimeOffset position;
    private IReadOnlyList<AnalysisSpan> spans = [];
    private RecordingLane? recordingLane;
    private DateTimeOffset rangeStart;
    private DateTimeOffset rangeEnd;
    private Point? dragStart;
    private Point dragEnd;
    private bool showDetections;
    private AnalysisFeature[] features = [];
    private int minScore;
    private IReadOnlyList<DetectionBox> detections = [];
    private FrameReference? detectionFrame;
    private string? progressTip;
    internal Camera Camera { get; }
    internal Rect Crop { get; private set; } = FullFrame;
    internal bool IsSelected { get; set; }
    internal event Action<CameraTile>? Selected;
    internal event Action<CameraTile>? OpenSingle;
    internal event Action<CameraTile>? CropChanged;
    internal event Action<CameraTile>? Import;
    internal event Action<CameraTile, DateTimeOffset>? Seek;

    public CameraTile(Camera camera, Rect? crop)
    {
        Camera = camera;
        Crop = crop ?? FullFrame;
        Focusable = true;
        ClipToBounds = true;
        Margin = new Thickness(2);
        AutomationProperties.SetName(this, camera.Name);
        AutomationProperties.SetHelpText(this, "더블클릭 또는 Esc로 확대 초기화, Enter로 단일 보기, Shift+F10으로 빠른 메뉴");
        resetIcon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("Icon"), Data = (Geometry)FindResource("ReturnIcon")
        };
        resetButton = new Button
        {
            Style = (Style)FindResource("IconButton"), Width = ResetWidth, Height = ResetHeight, MinHeight = ResetHeight,
            ToolTip = $"{ResetAction} · 클릭, 더블클릭 또는 Esc로 원래 화면 복귀",
            Visibility = IsZoomed ? Visibility.Visible : Visibility.Collapsed,
            Content = resetIcon
        };
        AutomationProperties.SetName(resetButton, ResetAction);
        resetButton.Click += (_, _) =>
        {
            if (showingImport)
                Import?.Invoke(this);
            else
                ResetCrop();
        };
        resetButton.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                ResetCrop();
                e.Handled = true;
            }
        };
        Child = resetButton;
        ToolTip = new ToolTip();
        ToolTipOpening += (_, args) =>
        {
            if (args.OriginalSource != this)
                return;
            args.Handled = progressTip is null;
            ((ToolTip)ToolTip).Content = progressTip;
        };
    }

    internal void SetProgress(RecordingLane lane, DateTimeOffset start,
        DateTimeOffset end, bool detections, int score)
    {
        recordingLane = lane;
        UpdateTileButton();
        spans = lane.Progress;
        rangeStart = start;
        rangeEnd = end;
        showDetections = detections;
        minScore = score;
        UpdateAccessibleStatus();
        InvalidateVisual();
    }

    internal void SetFrame(PlaybackFrame? current, DateTimeOffset playhead)
    {
        frame = current;
        position = playhead;
        UpdateAccessibleStatus();
        InvalidateVisual();
    }

    internal void SetLiveFrame(PlaybackFrame? current)
    {
        if (liveFrame == current)
            return;
        liveFrame = current;
        UpdateTileButton();
        UpdateAccessibleStatus();
        InvalidateVisual();
    }

    internal void ResetCrop()
    {
        if (resetButton.IsKeyboardFocusWithin)
            Focus();
        SetCrop(FullFrame);
    }

    private void SetCrop(Rect crop)
    {
        if (Crop == crop)
            return;
        Crop = crop;
        resetButton.Visibility = showingImport || IsZoomed ? Visibility.Visible : Visibility.Collapsed;
        CropChanged?.Invoke(this);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        resetButton.Measure(showingImport ? new Size(88, 28) : new Size(ResetWidth, ResetHeight));
        return default;
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (showingImport)
        {
            // Small tiles keep the action as an icon instead of losing it.
            double width = size.Width >= 88 && size.Height >= 68 ? 88 : ResetWidth;
            resetButton.Visibility = size.Width >= ResetWidth && size.Height >= 28 ? Visibility.Visible : Visibility.Hidden;
            resetButton.Arrange(new Rect(Math.Max(0, (size.Width - width) / 2), Math.Max(0, size.Height / 2 - 14), width, 28));
            return size;
        }
        resetButton.Arrange(new Rect(Math.Max(0, size.Width - ResetWidth - ResetMargin),
            Math.Max(0, size.Height - ResetHeight - ResetMargin - 7), ResetWidth, ResetHeight));
        return size;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (showingImport)
            ApplyImportShape();
    }

    private void ApplyImportShape()
    {
        bool compact = ActualWidth > 0 && (ActualWidth < 92 || ActualHeight < 72);
        if (compact == (resetButton.Content is System.Windows.Shapes.Path) && resetButton.Content is not null &&
            (compact || resetButton.Content is string))
            return;
        resetButton.Content = compact ? new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("Icon"), Data = (Geometry)FindResource("ImportVideoIcon")
        } : "영상 등록";
        resetButton.Style = (Style)FindResource(compact ? "IconButton" : typeof(Button));
        resetButton.Width = compact ? ResetWidth : 88;
        resetButton.Height = resetButton.MinHeight = 28;
        AutomationProperties.SetName(resetButton, "영상 등록");
    }

    private void UpdateTileButton()
    {
        bool import = !IsLive && recordingLane is { Registered: false } && Import is not null;
        if (showingImport == import)
            return;
        showingImport = import;
        resetButton.Content = import ? "영상 등록" : resetIcon;
        resetButton.Style = (Style)FindResource(import ? typeof(Button) : "IconButton");
        resetButton.Width = import ? 88 : ResetWidth;
        resetButton.Height = resetButton.MinHeight = import ? 28 : ResetHeight;
        resetButton.Visibility = import || IsZoomed ? Visibility.Visible : Visibility.Collapsed;
        resetButton.ToolTip = import ? $"영상 등록 · {Camera.Name}에 녹화 파일을 등록합니다." : $"{ResetAction} · 클릭, 더블클릭 또는 Esc로 원래 화면 복귀";
        AutomationProperties.SetName(resetButton, import ? "영상 등록" : ResetAction);
        if (import)
            ApplyImportShape();
        InvalidateMeasure();
    }

    internal bool IsZoomed => Crop != FullFrame;
    internal FrameReference? CurrentReference => CurrentFrame is { HasVideo: true } current ? current.Source : null;
    internal PlaybackFrame? CurrentFrame => IsLive ? null : frame;
    internal PlaybackFrame? LiveFrame => liveFrame;
    internal bool IsLive => liveFrame is not null;
    internal string PlaybackStatus => EmptyStatus(frame);

    private string EmptyStatus(PlaybackFrame? sample) => sample?.Status ??
        (recordingLane is { Registered: false } ? "영상 미등록" : "시간대 공백");

    private void UpdateAccessibleStatus()
    {
        string status = IsLive ? "녹화 중" : frame?.HasVideo == true ? "영상 재생" : PlaybackStatus;
        if (AutomationProperties.GetItemStatus(this) != status)
            AutomationProperties.SetItemStatus(this, status);
    }
    internal void SetFeatures(AnalysisFeature[] items)
    {
        features = items;
        InvalidateVisual();
    }

    internal void SetDetections(FrameReference? source, IReadOnlyList<DetectionBox> boxes)
    {
        detectionFrame = source;
        detections = boxes;
        InvalidateVisual();
    }

    internal void DrawCapture(DrawingContext dc, Rect bounds, bool overlays, PlaybackFrame? sample, double rightInset = 0,
        bool hideEmptyLabel = false)
    {
        dc.DrawRectangle(Drawing.Brush("Surface"), null, bounds);
        if (sample?.HasVideo != true)
        {
            if (overlays && bounds.Height < 45)
            {
                DrawCompactStatus(dc, bounds, EmptyStatus(sample), rightInset);
                return;
            }
            var gap = Drawing.Text(this, EmptyStatus(sample), bounds.Width < 110 ? 10 : 13, Drawing.Brush("Muted"));
            double gapTop = bounds.Y + (bounds.Height - gap.Height) / 2;
            if (overlays)
                gapTop = Math.Min(bounds.Bottom - gap.Height, Math.Max(gapTop, bounds.Top + 27));
            if (!hideEmptyLabel)
                dc.DrawText(gap, new Point(bounds.X + (bounds.Width - gap.Width) / 2, gapTop));
        }
        else
        {
            Rect viewport = Fit(bounds, Crop, sample);
            Matrix transform = SourceTransform(viewport);
            dc.PushClip(new RectangleGeometry(viewport));
            dc.PushTransform(new MatrixTransform(transform));
            if (sample.Image is { } image)
            {
                dc.DrawImage(image, FullFrame);
                if (overlays && showDetections && sample != liveFrame && detectionFrame == sample.Source)
                {
                    double x = SourceWidth / sample.SourceWidth;
                    double y = SourceHeight / sample.SourceHeight;
                    foreach (var detection in detections.Where(item => item.Score >= minScore / 100d))
                    {
                        var box = detection.Box;
                        DrawDetection(dc, new Rect(x * box.X, y * box.Y, x * box.Width, y * box.Height),
                            detection.Kind, (int)Math.Round(detection.Score * 100),
                            detection.Kind == "사람" ? "PersonOverlay" : "VehicleOverlay", detection.Interpolated);
                    }
                }
            }
            else
                PaintFrame(dc, sample, overlays);
            if (overlays)
                foreach (var feature in features)
                    feature.Draw(dc, FullFrame, 1.6);
            dc.Pop();
            dc.Pop();
        }

        if (overlays)
        {
            double font = bounds.Width < 200 ? 10 : 12;
            bool live = sample is not null && sample == liveFrame;
            string nameText = live && bounds.Width < 145
                ? Camera.Id.ToString("00", System.Globalization.CultureInfo.InvariantCulture) : Camera.Name;
            var name = Drawing.Text(this, nameText, font, Drawing.Brush("Paper"));
            var time = Drawing.Text(this, live ? "녹화 중" : (sample?.Time ?? position).ToString("HH:mm:ss"),
                font, Drawing.Brush("Paper"));
            double labelWidth = bounds.Width - rightInset;
            double nameWidth = Math.Min(labelWidth - 18, name.Width + 12);
            if (nameWidth > 0)
            {
                Rect chip = new(bounds.Left + 8, bounds.Top + 7, nameWidth, name.Height + 6);
                dc.DrawRectangle(Drawing.Brush("Ink"), null, chip);
                dc.PushClip(new RectangleGeometry(chip));
                dc.DrawText(name, chip.TopLeft + new Vector(6, 3));
                dc.Pop();
            }
            if (labelWidth > nameWidth + time.Width + (live ? 25 : 35))
            {
                Rect chip = new(bounds.Right - rightInset - time.Width - 20, bounds.Top + 7, time.Width + 12, time.Height + 6);
                dc.DrawRectangle(Drawing.Brush("Ink"), null, chip);
                dc.DrawText(time, chip.TopLeft + new Vector(6, 3));
            }
        }
    }

    private void DrawCompactStatus(DrawingContext context, Rect bounds, string status, double rightInset)
    {
        var channel = Drawing.Text(this, Camera.Id.ToString("00", System.Globalization.CultureInfo.InvariantCulture),
            9, Drawing.Brush("Paper"));
        var message = Drawing.Text(this, status, 9, Drawing.Brush("Muted"));
        double middle = bounds.Top + bounds.Height / 2;
        var chip = new Rect(bounds.Left + 3, middle - channel.Height / 2 - 1, channel.Width + 6, channel.Height + 2);
        context.DrawRectangle(Drawing.Brush("Ink"), null, chip);
        context.DrawText(channel, chip.TopLeft + new Vector(3, 1));
        double left = chip.Right + 5;
        var area = new Rect(left, bounds.Top, Math.Max(0, bounds.Right - rightInset - left - 2), bounds.Height);
        context.PushClip(new RectangleGeometry(area));
        context.DrawText(message, new Point(left, middle - message.Height / 2));
        context.Pop();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 8 || ActualHeight < 12)
            return;
        double rightInset = IsZoomed && VideoBounds.Height < 60 ? ResetWidth : 0;
        DrawCapture(dc, VideoBounds, true, DisplayFrame, rightInset,
            hideEmptyLabel: showingImport && resetButton.Visibility == Visibility.Visible);
        if (rangeEnd > rangeStart)
        {
            if (recordingLane is { Registered: false })
                dc.DrawRectangle(Drawing.Brush("Surface"), null, new Rect(0, ActualHeight - 7, ActualWidth, 7));
            else
            {
                foreach (AnalysisSpan span in spans)
                {
                    double left = X(span.Start);
                    double right = X(span.End);
                    Drawing.Span(dc, new Rect(left, ActualHeight - 7, right - left, 7), span.State);
                }
            }
            if (recordingLane is not { Registered: false } && position >= rangeStart && position < rangeEnd)
            {
                double x = X(position);
                dc.DrawLine(new Pen(Drawing.Brush("Ink"), 1), new Point(x, ActualHeight - 8), new Point(x, ActualHeight));
            }
        }
        foreach (var mark in Marks())
            mark.Draw(dc);

        if (IsKeyboardFocused)
        {
            dc.DrawRectangle(null, new Pen(Drawing.Brush("Ink"), 3), new Rect(1.5, 1.5, ActualWidth - 3, ActualHeight - 3));
            dc.DrawRectangle(null, new Pen(Drawing.Brush("Paper"), 2), new Rect(4, 4, ActualWidth - 8, ActualHeight - 8));
        }
        else
        {
            dc.DrawRectangle(null, new Pen(Drawing.Brush(IsSelected ? "Ink" : "Line"), IsSelected ? 2 : 1),
                new Rect(1, 1, ActualWidth - 2, ActualHeight - 2));
        }

        if (dragStart is Point point)
        {
            Pen selection = new(Drawing.Brush("Ink"), 1) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, new Pen(Drawing.Brush("Paper"), 2), new Rect(point, dragEnd));
            dc.DrawRectangle(null, selection, new Rect(point, dragEnd));
        }
    }

    private void PaintFrame(DrawingContext dc, PlaybackFrame sample, bool overlays)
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

    private void DrawDetection(DrawingContext dc, Rect box, string label, int score, string key, bool interpolated = false)
    {
        if (score < minScore)
            return;
        Brush brush = Drawing.Brush(key);
        box.Inflate(3, 3);
        var pen = new Pen(brush, 1.5) { DashStyle = interpolated ? DashStyles.Dash : DashStyles.Solid };
        dc.DrawRectangle(null, pen, box);
        dc.DrawText(Drawing.Text(this, $"{label} {score}%", 11, brush), new Point(box.Left, box.Top - 17));
    }

    private static SolidColorBrush Shade(byte level) => new(Color.FromRgb(level, level, level));
    private Rect VideoBounds => new(1, 1, Math.Max(0, ActualWidth - 2), Math.Max(0, ActualHeight - 8));
    private double X(DateTimeOffset time) => Math.Clamp((time - rangeStart).Ticks /
        (double)(rangeEnd - rangeStart).Ticks, 0, 1) * ActualWidth;

    private RecordingMark[] Marks() => recordingLane is { } lane
        ? RecordingMark.Create(lane.Recordings, rangeStart, rangeEnd, 0, ActualWidth, Math.Max(0, ActualHeight - 17))
        : [];

    private static Rect Fit(Rect bounds, Rect source, PlaybackFrame? sample)
    {
        double aspect = sample?.Image is { } image
            ? (double)image.PixelWidth / image.PixelHeight / (SourceWidth / SourceHeight) : 1;
        double scale = Math.Min(bounds.Width / (source.Width * aspect), bounds.Height / source.Height);
        double width = source.Width * scale * aspect;
        double height = source.Height * scale;
        return new Rect(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }

    private Matrix SourceTransform(Rect dest)
    {
        double scaleX = dest.Width / Crop.Width;
        double scaleY = dest.Height / Crop.Height;
        return new Matrix(scaleX, 0, 0, scaleY, dest.X - Crop.X * scaleX, dest.Y - Crop.Y * scaleY);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.OriginalSource != this)
            return;
        Focus();
        Selected?.Invoke(this);
        Point point = e.GetPosition(this);
        if (RecordingMark.At(Marks(), point) is { } mark)
        {
            Seek?.Invoke(this, mark.SeekTime(rangeStart));
        }
        else if (point.Y >= ActualHeight - 7 && rangeEnd > rangeStart)
        {
            Seek?.Invoke(this, rangeStart + (rangeEnd - rangeStart) * Math.Clamp(point.X / ActualWidth, 0, .9999999));
        }
        else if (e.ClickCount == 2)
        {
            if (IsZoomed)
                ResetCrop();
            else
                OpenSingle?.Invoke(this);
        }
        else if (DisplayFrame?.HasVideo == true && Fit(VideoBounds, Crop, DisplayFrame).Contains(point))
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
            progressTip = RecordingMark.At(Marks(), point)?.Description;
            if (progressTip is null && point.Y >= ActualHeight - 7 && rangeEnd > rangeStart && ActualWidth > 0)
            {
                DateTimeOffset time = rangeStart + (rangeEnd - rangeStart) *
                    Math.Clamp(point.X / ActualWidth, 0, .9999999);
                AnalysisSpan? span = spans.FirstOrDefault(item => time >= item.Start && time < item.End);
                if (recordingLane is { Registered: false })
                    progressTip = "영상 미등록";
                else if (span is not null)
                    progressTip = $"{Drawing.Label(span.State)}  {span.Start:HH:mm:ss}–{span.End:HH:mm:ss}";
            }
            if (((ToolTip)ToolTip).IsOpen)
                ((ToolTip)ToolTip).Content = progressTip;
            return;
        }
        Rect viewport = Fit(VideoBounds, Crop, DisplayFrame);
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
            Matrix inverse = SourceTransform(Fit(VideoBounds, Crop, DisplayFrame));
            inverse.Invert();
            Rect selected = new(inverse.Transform(selection.TopLeft), inverse.Transform(selection.BottomRight));
            selected.Intersect(Crop);
            if (!selected.IsEmpty && selected.Width >= 4 && selected.Height >= 4)
                SetCrop(selected);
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
