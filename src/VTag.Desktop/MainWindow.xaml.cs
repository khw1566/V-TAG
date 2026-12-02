using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VTag.Desktop;

public partial class MainWindow : Window
{
    private readonly IPlaybackService playback;
    private readonly IResultsService results;
    private readonly IJobService jobs;
    private readonly DispatcherTimer playbackTimer;
    private readonly DispatcherTimer jobTimer;
    private readonly Dictionary<int, Rect> crops = [];
    private readonly List<CameraTile> cameraTiles = [];
    private Camera selectedCamera;
    private int layout = 4;
    private int? previousLayout;
    private DateOnly day;
    private DateTimeOffset position;
    private DateTimeOffset viewStart;
    private DateTimeOffset viewEnd;
    private long lastPlaybackTick;
    private bool updatingCalendar;
    private bool ready;

    public MainWindow() : this(new DemoServices())
    {
    }

    private MainWindow(DemoServices demo) : this(demo, demo, demo)
    {
    }

    internal MainWindow(IPlaybackService playback, IResultsService results, IJobService jobs)
    {
        this.playback = playback;
        this.results = results;
        this.jobs = jobs;
        selectedCamera = playback.Cameras[0];
        day = playback.RecordingDays[^1];
        position = DemoServices.StartOfDay(day).AddHours(9).AddMinutes(47);
        ResetViewport();
        InitializeComponent();

        playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        playbackTimer.Tick += AdvancePlayback;
        jobTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        jobTimer.Tick += (_, _) =>
        {
            jobs.Advance();
            RefreshJobs();
        };
        Loaded += (_, _) => jobTimer.Start();
        Closed += (_, _) =>
        {
            playbackTimer.Stop();
            jobTimer.Stop();
        };
        Timeline.Seek += SetPosition;
        Timeline.Zoom += ZoomTimeline;
        DayPopup.Opened += (_, _) => CalendarPicker.Focus();
        PopulateLegend();
        SetupCalendar();
        ready = true;
        RebuildTiles();
        RefreshDay();
        RefreshJobs();
    }

    private int MinScore => (int)Score.Value;
    private DateTimeOffset DayStart => DemoServices.StartOfDay(day);
    private DateTimeOffset DayEnd => DayStart.AddDays(1);

    private void SetupCalendar()
    {
        IReadOnlyList<DateOnly> days = playback.RecordingDays;
        CalendarPicker.DisplayDateStart = days[0].ToDateTime(TimeOnly.MinValue);
        CalendarPicker.DisplayDateEnd = days[^1].ToDateTime(TimeOnly.MinValue);
        for (DateOnly date = days[0]; date <= days[^1]; date = date.AddDays(1))
        {
            if (!days.Contains(date))
                CalendarPicker.BlackoutDates.Add(new CalendarDateRange(date.ToDateTime(TimeOnly.MinValue)));
        }
        SyncCalendar();
    }

    private void PopulateLegend()
    {
        foreach (AnalysisState state in Enum.GetValues<AnalysisState>())
        {
            DrawingGroup swatch = new();
            using (DrawingContext dc = swatch.Open())
            {
                Drawing.Span(dc, new Rect(0, 0, 15, 9), state);
                dc.DrawRectangle(null, new Pen(Drawing.Brush("Line"), 0.75), new Rect(0, 0, 15, 9));
            }
            StackPanel item = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 3) };
            item.Children.Add(new Image
            {
                Source = new DrawingImage(swatch), Width = 15, Height = 9, Margin = new Thickness(0, 0, 4, 0)
            });
            item.Children.Add(new TextBlock { Text = Drawing.Label(state), FontSize = 11 });
            Legend.Children.Add(item);
        }

        AddGraphLegend("Pending", "사람");
        AddGraphLegend("Ink", "차량");
    }

    private void AddGraphLegend(string brush, string label)
    {
        StackPanel item = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 3) };
        item.Children.Add(new Border
        {
            Background = Drawing.Brush(brush), Width = 9, Height = 9, Margin = new Thickness(0, 0, 4, 0)
        });
        item.Children.Add(new TextBlock { Text = label, FontSize = 11 });
        Legend.Children.Add(item);
    }

    private void RebuildTiles()
    {
        Tiles.Children.Clear();
        cameraTiles.Clear();
        Tiles.Rows = Tiles.Columns = (int)Math.Sqrt(layout);
        IEnumerable<Camera> cameras = layout switch
        {
            1 => [selectedCamera],
            4 => playback.Cameras.Skip((selectedCamera.Id - 1) / 4 * 4).Take(4),
            _ => playback.Cameras
        };
        foreach (Camera camera in cameras)
        {
            CameraTile tile = new(camera, crops.TryGetValue(camera.Id, out Rect crop) ? crop : null);
            tile.Selected += item => SelectCamera(item.Camera);
            tile.OpenSingle += item => ToggleSingle(item.Camera);
            tile.CropChanged += item => crops[item.Camera.Id] = item.Crop;
            tile.Seek += (item, time) =>
            {
                SelectCamera(item.Camera);
                SetPosition(time);
            };
            tile.ContextMenu = CreateTileMenu(tile);
            cameraTiles.Add(tile);
            Tiles.Children.Add(tile);
        }

        foreach (Button button in new[] { SingleLayout, QuadLayout, GridLayout })
        {
            bool active = ReadNumber(button) == layout;
            button.Background = Drawing.Brush(active ? "Selected" : "Paper");
            AutomationProperties.SetItemStatus(button, active ? "선택" : "");
        }
        RestoreLayout.Visibility = previousLayout.HasValue ? Visibility.Visible : Visibility.Collapsed;
        RefreshScope();
    }

    private static int ReadNumber(Button button) => int.Parse((string)button.Tag, CultureInfo.InvariantCulture);

    private ContextMenu CreateTileMenu(CameraTile tile)
    {
        ContextMenu menu = new();
        menu.Items.Add(MenuCommand("화면 저장", "현재 타일을 PNG로 저장", () => SaveCapture(tile)));
        MenuItem all = MenuCommand("분할 저장", "현재 분할 화면을 PNG 한 장으로 저장", () => SaveCapture(null));
        menu.Items.Add(all);
        MenuItem split = new() { Header = "화면 분할" };
        foreach (int count in new[] { 1, 4, 16 })
        {
            MenuItem item = MenuCommand($"{count}분할", $"{count}분할로 전환", () =>
            {
                SelectCamera(tile.Camera);
                SetLayout(count);
            });
            item.IsCheckable = true;
            item.IsChecked = layout == count;
            split.Items.Add(item);
        }
        menu.Items.Add(split);
        menu.Items.Add(new Separator());
        MenuItem tag = MenuCommand("태그 저장", "현재 원본 프레임에 이름과 메모 저장", () => AddTag(tile));
        MenuItem reset = MenuCommand("확대 초기화", "이 타일의 사각형 확대 해제 (Esc)", tile.ResetCrop);
        menu.Items.Add(tag);
        menu.Items.Add(reset);
        menu.Opened += (_, _) =>
        {
            SelectCamera(tile.Camera);
            all.IsEnabled = layout != 1;
            tag.IsEnabled = playback.FrameAt(tile.Camera, position).HasVideo;
            reset.IsEnabled = tile.IsZoomed;
        };
        menu.Closed += (_, _) =>
        {
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementProperty);
        };
        return menu;
    }

    private static MenuItem MenuCommand(string title, string tip, Action action)
    {
        MenuItem item = new() { Header = title, ToolTip = tip };
        item.Click += (_, _) => action();
        return item;
    }

    private void SelectCamera(Camera camera)
    {
        if (selectedCamera == camera)
            return;
        selectedCamera = camera;
        RefreshScope();
    }

    private void SelectLayout(object sender, RoutedEventArgs e) => SetLayout(ReadNumber((Button)sender));

    private void SetLayout(int count, bool focusCamera = false)
    {
        if (layout == count)
            return;
        previousLayout = count == 1 ? layout : null;
        layout = count;
        RebuildTiles();
        if (focusCamera)
            cameraTiles.First(tile => tile.Camera == selectedCamera).Focus();
    }

    private void ToggleSingle(Camera camera)
    {
        SelectCamera(camera);
        if (layout == 1)
        {
            if (previousLayout is int count)
                SetLayout(count, focusCamera: true);
        }
        else
        {
            SetLayout(1, focusCamera: true);
        }
    }

    private void RestoreView(object sender, RoutedEventArgs e) => ToggleSingle(selectedCamera);

    private void ResetViewport()
    {
        viewStart = DayStart;
        viewEnd = DayEnd;
    }

    private void RefreshDay()
    {
        SyncCalendar();
        DayLabel.Text = $"{day:yyyy-MM-dd}  UTC+09:00";
        int index = Array.IndexOf(playback.RecordingDays.ToArray(), day);
        PreviousDay.IsEnabled = index > 0;
        NextDay.IsEnabled = index >= 0 && index < playback.RecordingDays.Count - 1;
        RefreshScope();
    }

    private void SyncCalendar()
    {
        updatingCalendar = true;
        CalendarPicker.SelectedDate = day.ToDateTime(TimeOnly.MinValue);
        CalendarPicker.DisplayDate = day.ToDateTime(TimeOnly.MinValue);
        updatingCalendar = false;
    }

    private void OpenCalendar(object sender, RoutedEventArgs e) => DayPopup.IsOpen = !DayPopup.IsOpen;

    private void SelectDay(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingCalendar || CalendarPicker.SelectedDate is not DateTime date)
            return;
        DayPopup.IsOpen = false;
        CalendarButton.Focus();
        MoveToDay(DateOnly.FromDateTime(date));
    }

    private void MoveDay(object sender, RoutedEventArgs e)
    {
        var days = playback.RecordingDays.ToArray();
        int index = Array.IndexOf(days, day) + ReadNumber((Button)sender);
        if (index >= 0 && index < days.Length)
            MoveToDay(days[index]);
    }

    private void MoveToDay(DateOnly target)
    {
        DateTimeOffset start = DemoServices.StartOfDay(target);
        AnalysisSpan? earliest = results.Progress(selectedCamera, target).FirstOrDefault(span => span.State != AnalysisState.Missing);
        SetPosition(earliest?.Start ?? start);
    }

    private void SetPosition(DateTimeOffset time)
    {
        DateTimeOffset first = DemoServices.StartOfDay(playback.RecordingDays[0]);
        DateTimeOffset limit = DemoServices.StartOfDay(playback.RecordingDays[^1]).AddDays(1);
        time = time < first ? first : time >= limit ? limit.AddTicks(-1) : time;
        position = time;
        DateOnly target = DateOnly.FromDateTime(time.DateTime);
        if (day != target)
        {
            day = target;
            ResetViewport();
            RefreshDay();
            return;
        }
        if (time < viewStart || time >= viewEnd)
        {
            TimeSpan width = viewEnd - viewStart;
            SetViewport(time - width / 2, width);
            RefreshScope();
            return;
        }
        RefreshPosition();
    }

    private void ZoomTimeline(double anchor, int direction)
    {
        TimeSpan width = viewEnd - viewStart;
        double desired = width.TotalMinutes * (direction > 0 ? 0.60 : 1 / 0.60);
        TimeSpan resized = TimeSpan.FromMinutes(Math.Clamp(desired, 5, 24 * 60));
        SetViewport(viewStart + width * anchor - resized * anchor, resized);
        RefreshScope();
    }

    private void SetViewport(DateTimeOffset preferred, TimeSpan width)
    {
        DateTimeOffset latest = DayEnd - width;
        viewStart = preferred < DayStart ? DayStart : preferred > latest ? latest : preferred;
        viewEnd = viewStart + width;
    }

    private void ScopeChanged(object sender, RoutedEventArgs e)
    {
        if (ready)
            RefreshScope();
    }

    private void RefreshScope()
    {
        SelectedCameraName.Text = selectedCamera.Name;
        SelectedCameraName.ToolTip = selectedCamera.Name;
        ScoreText.Text = $"{MinScore}%";
        IReadOnlyList<AnalysisSpan> spans = results.Progress(selectedCamera, day);
        IReadOnlyList<TimelineEvent> items = results.Events(AllCameras.IsChecked == true ? null : selectedCamera, viewStart, viewEnd, MinScore);
        Timeline.SetData(viewStart, viewEnd, position, spans, items);
        RefreshPosition();
        RefreshEvents();
    }

    private void RefreshPosition()
    {
        Clock.Text = position.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Clock.ToolTip = $"{position:yyyy-MM-dd HH:mm:ss.fff zzz}";
        Timeline.SetPosition(position);
        foreach (CameraTile tile in cameraTiles)
        {
            tile.IsSelected = tile.Camera == selectedCamera;
            DemoFrame frame = playback.FrameAt(tile.Camera, position);
            if (layout == 16 && tile.Camera != selectedCamera && playbackTimer.IsEnabled && frame.HasVideo)
            {
                long pts = frame.Source.Pts / 25 * 25;
                frame = frame with { Source = frame.Source with { Pts = pts } };
            }
            tile.Update(frame, results.Progress(tile.Camera, day), viewStart, viewEnd, Detections.IsChecked == true, MinScore);
        }
        bool video = playback.FrameAt(selectedCamera, position).HasVideo;
        ObjectCounts.Text = !video ? "영상 없음" : $"사람 {(MinScore <= 65 ? 1 : 0)}명 / 차량 {(MinScore <= 89 ? 1 : 0)}대";
    }

    private void TogglePlayback(object sender, RoutedEventArgs e) => SetPlaying(!playbackTimer.IsEnabled);

    private void SetPlaying(bool value)
    {
        if (value)
        {
            lastPlaybackTick = Stopwatch.GetTimestamp();
            playbackTimer.Start();
        }
        else
        {
            playbackTimer.Stop();
        }
        string action = value ? "일시정지" : "재생";
        PlayButton.ToolTip = action;
        PlayGlyph.Data = (Geometry)FindResource(value ? "PauseIcon" : "PlayIcon");
    }

    private void AdvancePlayback(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        var speed = double.Parse((string)((ComboBoxItem)Speed.SelectedItem).Tag, CultureInfo.InvariantCulture);
        SetPosition(position + Stopwatch.GetElapsedTime(lastPlaybackTick, now) * speed);
        lastPlaybackTick = now;
        if (position == DemoServices.StartOfDay(playback.RecordingDays[^1]).AddDays(1).AddTicks(-1))
            SetPlaying(false);
    }

    private void MoveEvent(object sender, RoutedEventArgs e)
    {
        var items = results.Events(selectedCamera, DayStart, DayEnd, MinScore);
        TimelineEvent? item = ReadNumber((Button)sender) < 0
            ? items.LastOrDefault(entry => entry.Time < position)
            : items.FirstOrDefault(entry => entry.Time > position);
        if (item is not null)
            SetPosition(item.Time);
        Status.Text = item is null ? "이벤트 없음" : item.Name;
    }

    private void HandleKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DayPopup.IsOpen)
        {
            DayPopup.IsOpen = false;
            CalendarButton.Focus();
            e.Handled = true;
            return;
        }
        if (e.OriginalSource is CameraTile tile)
        {
            if (e.Key == Key.Enter)
            {
                ToggleSingle(tile.Camera);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                tile.ResetCrop();
                e.Handled = true;
                return;
            }
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Apps || (key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
            {
                tile.ContextMenu.PlacementTarget = tile;
                tile.ContextMenu.Placement = PlacementMode.Center;
                tile.ContextMenu.IsOpen = true;
                e.Handled = true;
                return;
            }
        }

        if (e.OriginalSource is not DependencyObject focused || Speed.IsKeyboardFocusWithin || DayPopup.IsOpen)
            return;
        if (focused is not CameraTile && focused != Timeline && !Transport.IsKeyboardFocusWithin)
            return;
        if (e.Key is not (Key.Left or Key.Right))
            return;

        int direction = e.Key == Key.Left ? -1 : 1;
        bool frameStep = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (!frameStep)
            SetPosition(position.AddSeconds(direction * 5));
        else if (!playbackTimer.IsEnabled && playback.FrameAt(selectedCamera, position).HasVideo)
            SetPosition(playback.Step(selectedCamera, position, direction));
        e.Handled = true;
    }

    private void StartAnalysis(object sender, RoutedEventArgs e)
    {
        jobs.Enqueue(selectedCamera);
        JobsTab.IsSelected = true;
        RefreshJobs(jobs.Jobs.Max(job => job.Id));
        Status.Text = "작업 등록";
    }

    private void RefreshJobs(int? selectedId = null)
    {
        selectedId ??= (Queue.SelectedItem as DemoJob)?.Id;
        IReadOnlyList<DemoJob> items = jobs.Jobs;
        DemoJob? running = items.FirstOrDefault(job => job.State == JobState.Running);
        if (!items.SequenceEqual(Queue.Items.Cast<DemoJob>()))
            Queue.ItemsSource = items;
        Queue.SelectedItem = items.FirstOrDefault(job => job.Id == selectedId) ?? running ?? items.FirstOrDefault();
        DemoJob? summary = running ?? Queue.SelectedItem as DemoJob;
        RunSummary.Text = summary?.StateLabel ?? "대기";
        JobProgress.Value = summary?.Completed ?? 0;
        JobMetrics.Text = summary is null ? "작업 없음" :
            $"{summary.Camera.Name} · {summary.Name}\n영상 {TimeSpan.FromMinutes(summary.Completed):hh\\:mm} / {TimeSpan.FromMinutes(DemoJob.Total):hh\\:mm}\n완료 구간 {summary.Completed}/{DemoJob.Total}";
        UpdateJobButtons();
    }

    private void JobSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready)
            UpdateJobButtons();
    }

    private void UpdateJobButtons()
    {
        DemoJob? selected = Queue.SelectedItem as DemoJob;
        DemoJob? running = jobs.Jobs.FirstOrDefault(job => job.State == JobState.Running);
        string action = selected?.State == JobState.Paused ? "재개" : "일시정지";
        QueuePause.Content = action;
        QueuePause.ToolTip = action;
        QueuePause.IsEnabled = selected?.State is JobState.Running or JobState.Paused or JobState.Waiting;
        PriorityUp.IsEnabled = selected is { Priority: < 9, State: not JobState.Done };
        PriorityDown.IsEnabled = selected is { Priority: > 1, State: not JobState.Done };
        string toolbarAction = running is null ? "재개" : "일시정지";
        ToolbarJob.Content = toolbarAction;
        ToolbarJob.ToolTip = toolbarAction;
        ToolbarJob.IsEnabled = running is not null || jobs.Jobs.Any(job => job.State == JobState.Paused);
    }

    private void ToggleJob(object sender, RoutedEventArgs e)
    {
        DemoJob? job = sender == ToolbarJob
            ? jobs.Jobs.FirstOrDefault(item => item.State == JobState.Running) ??
              jobs.Jobs.FirstOrDefault(item => item.State == JobState.Paused)
            : Queue.SelectedItem as DemoJob;
        if (job is null)
            return;
        jobs.TogglePause(job.Id);
        RefreshJobs(job.Id);
    }

    private void ChangePriority(object sender, RoutedEventArgs e)
    {
        if (Queue.SelectedItem is DemoJob job)
        {
            jobs.ChangePriority(job.Id, ReadNumber((Button)sender));
            RefreshJobs(job.Id);
        }
    }

    private void OpenEvents(object sender, RoutedEventArgs e)
    {
        EventsTab.IsSelected = true;
        EventQuery.Focus();
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        SettingsTab.IsSelected = true;
        Score.Focus();
    }

    private void SearchEvents(object sender, TextChangedEventArgs e)
    {
        if (ready)
            RefreshEvents();
    }

    private void RefreshEvents()
    {
        TimelineEvent? selected = EventList.SelectedItem as TimelineEvent;
        string query = EventQuery.Text.Trim();
        var items = results.Events(selectedCamera, DayStart, DayEnd, MinScore).Where(item =>
            item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            item.Note.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        EventList.ItemsSource = items;
        if (selected is not null && items.Contains(selected))
            EventList.SelectedItem = selected;
        EventCount.Text = $"{items.Length:N0}건";
        EventJump.IsEnabled = EventList.SelectedItem is not null;
    }

    private void ShowEventDetails(object sender, SelectionChangedEventArgs e)
    {
        if (!ready)
            return;
        TimelineEvent? item = EventList.SelectedItem as TimelineEvent;
        EventDetails.Text = item is null ? "" : item.Score is int score ? $"{item.Camera.Name}  {score}%" : item.Note;
        EventJump.IsEnabled = item is not null;
    }

    private void OpenEvent(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(EventList, e.OriginalSource as DependencyObject) is ListBoxItem)
            JumpToSelectedEvent();
    }

    private void OpenEventByKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            JumpToSelectedEvent();
            e.Handled = true;
        }
    }

    private void JumpEvent(object sender, RoutedEventArgs e) => JumpToSelectedEvent();

    private void JumpToSelectedEvent()
    {
        if (EventList.SelectedItem is TimelineEvent item)
        {
            SetPlaying(false);
            SetPosition(playback.OriginalTime(item.Source));
        }
    }

    private void AddTag(CameraTile tile)
    {
        SetPlaying(false);
        DemoFrame frame = playback.FrameAt(tile.Camera, position);
        var dialog = new TagDialog { Owner = this };
        if (frame.HasVideo && dialog.ShowDialog() == true)
        {
            results.AddTag(frame, dialog.TagName, dialog.Note);
            EventsTab.IsSelected = true;
            RefreshScope();
            Status.Text = "태그 저장";
        }
    }

    private void SaveSelected(object sender, RoutedEventArgs e) =>
        SaveCapture(cameraTiles.First(tile => tile.Camera == selectedCamera));

    private void SaveCapture(CameraTile? tile)
    {
        SetPlaying(false);
        var dialog = new CaptureDialog { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        SaveFileDialog path = new()
        {
            Filter = "PNG 이미지 (*.png)|*.png",
            DefaultExt = ".png",
            FileName = $"V-TAG-{(tile is null ? "view" : $"cam{tile.Camera.Id:00}")}-{position:yyyyMMdd-HHmmss}.png"
        };
        if (path.ShowDialog(this) != true)
            return;

        CameraTile[] targets = tile is null ? cameraTiles.ToArray() : [tile];
        int columns = tile is null ? Tiles.Columns : 1;
        int cellWidth = tile is null ? 480 : 960;
        int cellHeight = cellWidth * 9 / 16;
        int rows = (targets.Length + columns - 1) / columns;
        DrawingVisual visual = new();
        using (DrawingContext dc = visual.RenderOpen())
        {
            for (int index = 0; index < targets.Length; index++)
            {
                Rect rect = new(index % columns * cellWidth, index / columns * cellHeight, cellWidth, cellHeight);
                targets[index].DrawCapture(dc, rect, dialog.IncludeOverlays);
            }
        }

        try
        {
            RenderTargetBitmap bitmap = new(columns * cellWidth, rows * cellHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            PngBitmapEncoder encoder = new();
            BitmapMetadata metadata = new("png");
            string references = string.Join(" | ", targets.Select(target => target.CurrentReference is FrameReference source
                ? FormattableString.Invariant($"{source.MediaId}/{source.StreamId}/{source.Pts}/{source.TimeBase}") : "-"));
            metadata.SetQuery("/tEXt/{str=SourceFrames}", references);
            encoder.Frames.Add(BitmapFrame.Create(bitmap, null, metadata, null));
            using FileStream file = File.Create(path.FileName);
            encoder.Save(file);
            Status.Text = "화면 저장";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
