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
using VTag.Media;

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
    private RecordingLane[] visibleLanes = [];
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

    public MainWindow() : this(CreateServices())
    {
    }

    private MainWindow((IPlaybackService Playback, IResultsService Results, IJobService Jobs, string? Error) services)
        : this(services.Playback, services.Results, services.Jobs)
    {
        if (services.Error is not null)
            Loaded += (_, _) => MessageBox.Show(this, services.Error, "목록 오류", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    internal MainWindow(IPlaybackService playback, IResultsService results, IJobService jobs,
        ICameraRecorder? cameraRecorder = null)
    {
        this.playback = playback;
        this.results = results;
        this.jobs = jobs;
        this.cameraRecorder = cameraRecorder ?? new FfmpegCameraRecorder();
        selectedCamera = playback.Cameras[0];
        realProject = playback as RecordingProject;
        position = realProject is null
            ? DayStartFor(playback.RecordingDays[^1]).AddHours(9).AddMinutes(47)
            : realProject.Range?.Start.ToOffset(RecordingProject.Offset) ?? DateTimeOffset.Now.ToOffset(RecordingProject.Offset);
        day = DateOnly.FromDateTime(position.DateTime);
        ResetViewport();
        InitializeComponent();
        HeaderLogo.Source = BrandLogo.Image;

        playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        playbackTimer.Tick += AdvancePlayback;
        jobTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        jobTimer.Tick += (_, _) =>
        {
            if (realProject is not null)
            {
                RequestAnalysisRefresh();
                RequestDetailRefresh();
                return;
            }
            jobs.Advance();
            RefreshJobs();
        };
        Loaded += (_, _) =>
        {
            jobTimer.Start();
            if (realProject is not null)
            {
                RefreshPosition();
                StartCaptureRetention();
            }
            RequestAnalysisRefresh();
        };
        Closing += FinishRecordingBeforeClose;
        Closed += (_, _) =>
        {
            playbackTimer.Stop();
            jobTimer.Stop();
            retentionTimer?.Stop();
            windowClosed = true;
            CancelReads();
        };
        Timeline.Seek += SetPosition;
        Timeline.SeekRecording += (camera, time) =>
        {
            SetPlaying(false);
            SelectCamera(camera);
            SetPosition(time);
        };
        Timeline.OpenMarker += OpenTimelineMarker;
        Timeline.Zoom += ZoomTimeline;
        ConfigureFeed();
        InitializeUiFeedback();
        DayPopup.Opened += (_, _) => CalendarPicker.Focus();
        PopulateLegend();
        ConfigureProjectControls();
        SetupSidebarFilters();
        SetupCalendar();
        ready = true;
        RebuildTiles();
        RefreshDay();
        RefreshJobs();
    }

    private int MinScore => (int)Score.Value;
    private static DateTimeOffset DayStartFor(DateOnly day) => RecordingProject.StartOfDay(day);
    private DateTimeOffset DayStart => DayStartFor(day);
    private DateTimeOffset DayEnd => DayStart.AddDays(1);

    private void SetupCalendar()
    {
        IReadOnlyList<DateOnly> days = playback.RecordingDays;
        updatingCalendar = true;
        CalendarPicker.SelectedDate = null;
        CalendarPicker.BlackoutDates.Clear();
        CalendarPicker.DisplayDateStart = CalendarPicker.DisplayDateEnd = null;
        CalendarButton.IsEnabled = days.Count > 0;
        if (days.Count == 0)
        {
            updatingCalendar = false;
            return;
        }
        CalendarPicker.DisplayDateStart = days[0].ToDateTime(TimeOnly.MinValue);
        CalendarPicker.DisplayDateEnd = days[^1].ToDateTime(TimeOnly.MinValue);
        for (int index = 1; index < days.Count; index++)
        {
            DateOnly first = days[index - 1].AddDays(1);
            DateOnly last = days[index].AddDays(-1);
            if (first <= last)
                CalendarPicker.BlackoutDates.Add(new CalendarDateRange(first.ToDateTime(TimeOnly.MinValue), last.ToDateTime(TimeOnly.MinValue)));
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
            AddLegendItem(item, Drawing.Label(state));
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
        AddLegendItem(item, label);
    }

    private void RebuildTiles()
    {
        CancelReads();
        TimelineScroll.ScrollToTop();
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
            if (realProject is not null)
                tile.Import += async item => await BrowseVideosAsync(item.Camera);
            tile.OpenSingle += item => ToggleSingle(item.Camera);
            tile.CropChanged += item => crops[item.Camera.Id] = item.Crop;
            tile.Seek += (item, time) =>
            {
                SelectCamera(item.Camera);
                SetPosition(time);
            };
            if (showCameraPreview && cameraPreview?.Camera == camera)
                tile.SetLiveFrame(cameraPreview);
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
        RestoreLayout.Visibility = previousLayout.HasValue && FeedPanel.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshScope();
    }

    private static int ReadNumber(Button button) => int.Parse((string)button.Tag, CultureInfo.InvariantCulture);

    private void ResizeSidebarBounds(object sender, SizeChangedEventArgs e)
    {
        SidebarColumn.MaxWidth = Math.Clamp(e.NewSize.Width - VideoColumn.MinWidth - SplitterColumn.Width.Value,
            SidebarColumn.MinWidth, 520);
        if (TimelineScroll is not null)
            TimelineScroll.MaxHeight = Math.Clamp(e.NewSize.Height - 395, 146, 235);
    }

    private ContextMenu CreateTileMenu(CameraTile tile)
    {
        ContextMenu menu = new();
        var liveView = MenuCommand("실시간 보기", "녹화 화면과 저장 영상 사이를 전환합니다.", () =>
        {
            showCameraPreview = !showCameraPreview;
            UpdateLiveTile();
        });
        liveView.IsCheckable = true;
        liveView.Visibility = Visibility.Collapsed;
        menu.Items.Add(liveView);
        menu.Opened += (_, _) =>
        {
            liveView.Visibility = IsRecordingCamera(tile.Camera) ? Visibility.Visible : Visibility.Collapsed;
            liveView.IsChecked = showCameraPreview;
        };
        var save = MenuCommand("화면 저장", "현재 타일을 PNG로 저장", () => SaveCapture(tile));
        menu.Items.Add(save);
        MenuItem all = MenuCommand("분할 저장", "현재 분할 화면을 PNG 한 장으로 저장", () => SaveCapture(null));
        menu.Items.Add(all);
        MenuItem split = new() { Header = "화면 분할", ToolTip = "1·4·16분할 선택" };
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
        MenuItem reset = MenuCommand(CameraTile.ResetAction, "이 타일의 사각형 확대 해제 (더블클릭 또는 Esc)", tile.ResetCrop);
        menu.Items.Add(tag);
        menu.Items.Add(reset);
        if (realProject is { } project)
        {
            MenuItem register = new() { Header = "영상 등록", ToolTip = "이 카메라에 녹화 파일 추가" };
            register.Click += async (_, _) => await BrowseVideosAsync(tile.Camera);
            var remove = MenuCommand("영상 제거", "이 카메라에서 제거할 등록 영상 선택", () => RemoveVideo(tile));
            menu.Items.Insert(0, new Separator());
            menu.Items.Insert(0, remove);
            menu.Items.Insert(0, register);
            menu.Opened += (_, _) =>
            {
                register.IsEnabled = !importing;
                remove.IsEnabled = !importing && !submittingJob && project.VideosFor(tile.Camera).Length > 0;
            };
        }
        menu.Opened += (_, _) =>
        {
            SelectCamera(tile.Camera);
            all.IsEnabled = layout != 1;
            save.IsEnabled = tile.CurrentReference is not null;
            tag.IsEnabled = tile.CurrentReference is not null;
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
        if (realProject is not null && layout == 16)
            CancelReads(clearFrames: false);
        if (cameraTiles.Any(tile => tile.Camera == camera))
            RefreshScope();
        else
            RebuildTiles();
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
        DayLabel.Text = $"{day:yyyy-MM-dd}";
        DayLabel.ToolTip = "화면의 날짜와 시각은 UTC+09:00 기준입니다.";
        PreviousDay.IsEnabled = playback.RecordingDays.Any(date => date < day);
        NextDay.IsEnabled = playback.RecordingDays.Any(date => date > day);
        FeedPreviousDay.IsEnabled = PreviousDay.IsEnabled;
        FeedNextDay.IsEnabled = NextDay.IsEnabled;
        FeedDayLabel.Text = $"{day:yyyy-MM-dd}";
        RefreshScope();
        RequestAnalysisRefresh();
    }

    private void SyncCalendar()
    {
        updatingCalendar = true;
        CalendarPicker.SelectedDate = playback.RecordingDays.Contains(day) ? day.ToDateTime(TimeOnly.MinValue) : null;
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
        var candidates = ReadNumber((Button)sender) < 0 ? days.Reverse().Where(date => date < day) : days.Where(date => date > day);
        DateOnly date = candidates.FirstOrDefault();
        if (date != default)
        {
            MoveToDay(date);
            // In the feed, jump to the first recording of the new day instead of leaving it at midnight.
            if (FeedPanel.Visibility == Visibility.Visible)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RevealFeedTime);
        }
    }

    private void MoveToDay(DateOnly target)
    {
        DateTimeOffset start = DayStartFor(target);
        AnalysisSpan? earliest = results.Progress(selectedCamera, target).FirstOrDefault(span => span.State != AnalysisState.Missing);
        if (earliest is null && realProject is not null)
            earliest = playback.Cameras.SelectMany(camera => results.Progress(camera, target))
                .Where(span => span.State != AnalysisState.Missing).OrderBy(span => span.Start).FirstOrDefault();
        SetPosition(earliest?.Start ?? start);
    }

    private void SetPosition(DateTimeOffset time) => SetPosition(time, continuous: false);

    private void SetPosition(DateTimeOffset time, bool continuous, FrameReference? exact = null)
    {
        if (playback.RecordingDays.Count == 0)
            return;
        if (!continuous && FeedPanel.Visibility == Visibility.Visible)
            lastFeedPreview = 0;
        if (!continuous && realProject is not null)
        {
            CancelReads();
            exactFrame = exact;
        }
        time = time.ToOffset(RecordingProject.Offset);
        DateTimeOffset first = DayStartFor(playback.RecordingDays[0]);
        DateTimeOffset limit = DayStartFor(playback.RecordingDays[^1]).AddDays(1);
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
        double desired = width.TotalSeconds * (direction > 0 ? 0.60 : 1 / 0.60);
        TimeSpan resized = TimeSpan.FromSeconds(Math.Clamp(desired, 5, TimeSpan.FromDays(1).TotalSeconds));
        SetViewport(viewStart + width * anchor - resized * anchor, resized);
        RefreshScope();
    }

    private void SetViewport(DateTimeOffset preferred, TimeSpan width)
    {
        DateTimeOffset latest = DayEnd - width;
        viewStart = preferred < DayStart ? DayStart : preferred > latest ? latest : preferred;
        viewEnd = viewStart + width;
    }

    private void PanTimeline(object sender, RoutedEventArgs e)
    {
        if (playback.RecordingDays.Count == 0)
            return;

        bool earlier = sender == PanEarlier;
        TimeSpan width = viewEnd - viewStart;
        if (earlier ? viewStart <= DayStart : viewEnd >= DayEnd)
        {
            var days = playback.RecordingDays;
            DateOnly adjacent = earlier ? days.LastOrDefault(date => date < day) : days.FirstOrDefault(date => date > day);
            if (adjacent == default)
                return;

            SetPlaying(false);
            day = adjacent;
            SetViewport(earlier ? DayEnd - width : DayStart, width);
            RefreshDay();
            return;
        }

        SetPlaying(false);
        SetViewport(viewStart + width * (earlier ? -0.125 : 0.125), width);
        RefreshViewport();
    }

    private void ScopeChanged(object sender, RoutedEventArgs e)
    {
        if (ready)
            RefreshScope();
    }

    private void RefreshScope()
    {
        RefreshJobAvailability();
        SelectedCameraName.Text = selectedCamera.Name;
        SelectedCameraName.ToolTip = selectedCamera.Name;
        ScoreText.Text = $"{MinScore}%";
        RefreshViewport();
        RefreshPosition();
    }

    private void RefreshViewport()
    {
        // Seconds appear only when the visible range needs them; the tooltip keeps full precision.
        string endpoint = viewStart.Second == 0 && viewEnd.Second == 0 ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd HH:mm:ss";
        TimelineStart.Text = viewStart.ToString(endpoint, CultureInfo.InvariantCulture);
        TimelineEnd.Text = viewEnd.ToString(endpoint, CultureInfo.InvariantCulture);
        TimelineStart.ToolTip = $"시작 {viewStart:yyyy-MM-dd HH:mm:ss.fff zzz}";
        TimelineEnd.ToolTip = $"끝 {viewEnd:yyyy-MM-dd HH:mm:ss.fff zzz}";
        bool hasRecordings = playback.RecordingDays.Count > 0;
        PanEarlier.IsEnabled = hasRecordings && (viewStart > DayStart || PreviousDay.IsEnabled);
        PanLater.IsEnabled = hasRecordings && (viewEnd < DayEnd || NextDay.IsEnabled);
        visibleLanes = cameraTiles.Select(tile =>
        {
            var spans = results.Progress(tile.Camera, day);
            return new RecordingLane(tile.Camera, spans,
                realProject?.RecordingRanges(tile.Camera, day) ?? RecordingLane.DemoRanges(spans),
                realProject?.HasRecording(tile.Camera) ?? true);
        }).ToArray();
        RefreshReport();
        UpdateTimeFilterButtons();
        RequestDetailRefresh();
        EditFeaturesButton.IsEnabled = realProject?.HasRecording(selectedCamera) == true;
        for (int index = 0; index < cameraTiles.Count; index++)
        {
            var tile = cameraTiles[index];
            tile.SetProgress(visibleLanes[index], viewStart, viewEnd, Detections.IsChecked == true, MinScore);
            tile.SetFeatures(FeatureOverlay.IsChecked == true ? realProject?.FeaturesFor(tile.Camera) ?? [] : []);
        }
    }

    private void RefreshPosition()
    {
        Clock.Text = position.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Clock.ToolTip = $"{position:yyyy-MM-dd HH:mm:ss.fff zzz}";
        Timeline.SetPosition(position);
        RefreshFeedPosition();
        RefreshRecordingNavigation();
        if (realProject is not null)
        {
            if (IsLoaded)
                RefreshRealFrames();
            return;
        }
        foreach (CameraTile tile in cameraTiles)
        {
            tile.IsSelected = tile.Camera == selectedCamera;
            PlaybackFrame frame = playback.FrameAt(tile.Camera, position);
            if (layout == 16 && tile.Camera != selectedCamera && playbackTimer.IsEnabled && frame.HasVideo)
            {
                long pts = frame.Source.Pts / 25 * 25;
                frame = frame with { Source = frame.Source with { Pts = pts } };
            }
            tile.SetFrame(frame, position);
        }
        bool video = playback.FrameAt(selectedCamera, position).HasVideo;
        ObjectCounts.Text = !video ? "시간대 공백" : $"사람 {(MinScore <= 65 ? 1 : 0)}명 / 차량 {(MinScore <= 89 ? 1 : 0)}대";
    }

    private void TogglePlayback(object sender, RoutedEventArgs e) => SetPlaying(!playbackTimer.IsEnabled);

    private void SetPlaying(bool value)
    {
        if (value)
        {
            if (realProject is not null && realProject.Range is null)
                return;
            if (realProject?.Range is { } range && (position < range.Start || position >= range.End.AddTicks(-1)))
                SetPosition(range.Start);
            exactFrame = null;
            lastPlaybackTick = Stopwatch.GetTimestamp();
            playbackTimer.Start();
        }
        else
        {
            playbackTimer.Stop();
        }
        string action = value ? "일시정지" : "재생";
        PlayButton.ToolTip = $"{action} (Space)";
        AutomationProperties.SetName(PlayButton, action);
        PlayGlyph.Data = (Geometry)FindResource(value ? "PauseIcon" : "PlayIcon");
    }

    private void AdvancePlayback(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        var speed = double.Parse((string)((ComboBoxItem)Speed.SelectedItem).Tag, CultureInfo.InvariantCulture);
        DateTimeOffset end = realProject?.Range?.End ?? DayStartFor(playback.RecordingDays[^1]).AddDays(1);
        DateTimeOffset target = position + Stopwatch.GetElapsedTime(lastPlaybackTick, now) * speed;
        SetPosition(target >= end ? end.AddTicks(-1) : target, continuous: true);
        lastPlaybackTick = now;
        if (target >= end)
            SetPlaying(false);
    }

    private void MoveEvent(object sender, RoutedEventArgs e)
    {
        var items = currentReport?.Events ?? [];
        TimelineEvent? item = ReadNumber((Button)sender) < 0
            ? items.LastOrDefault(entry => entry.Time < position)
            : items.FirstOrDefault(entry => entry.Time > position);
        if (item is not null)
        {
            SetPlaying(false);
            OpenTimelineMarker(item);
        }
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
        else if (!playbackTimer.IsEnabled)
        {
            if (realProject is null && playback.FrameAt(selectedCamera, position).HasVideo)
                SetPosition(playback.Step(selectedCamera, position, direction));
            else if (realProject is not null)
                StepRealFrame(direction);
        }
        e.Handled = true;
    }

    private async void StartAnalysis(object sender, RoutedEventArgs e)
    {
        if (realProject is not null)
        {
            await OpenAnalysisJobAsync();
            return;
        }
        jobs.Enqueue(selectedCamera);
        JobsTab.IsSelected = true;
        RefreshJobs(jobs.Jobs.Max(job => job.Id));
        Status.Text = "작업 1건 등록";
    }

    private void RefreshJobs(int? selectedId = null)
    {
        if (realProject is not null)
            return;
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
        IconContent.SetIcon(QueuePause, action == "재개" ? "PlayIcon" : "PauseIcon", action, "선택 작업을 일시정지하거나 재개");
        QueuePause.IsEnabled = selected?.State is JobState.Running or JobState.Paused or JobState.Waiting;
        PriorityUp.IsEnabled = selected is { Priority: < 9, State: not JobState.Done };
        PriorityDown.IsEnabled = selected is { Priority: > 1, State: not JobState.Done };
        ClearDemoHistory.IsEnabled = jobs.Jobs.Any(job => job.State == JobState.Done);
        SetToolbarJobAction(running is null);
        ToolbarJob.IsEnabled = running is not null || jobs.Jobs.Any(job => job.State == JobState.Paused);
    }

    private void SetToolbarJobAction(bool resume, string? description = null)
    {
        string action = resume ? "작업 재개" : "작업 정지";
        AutomationProperties.SetName(ToolbarJob, action);
        ToolbarJobText.Text = action;
        string scope = resume ? "멈춘 분석 작업을 이어서 처리합니다." : "분석 작업을 멈춥니다. 영상 재생과는 별개입니다.";
        ToolbarJob.ToolTip = description is null ? scope : $"{scope}\n{description}";
        ToolbarJobGlyph.Data = (Geometry)FindResource(resume ? "PlayIcon" : "PauseIcon");
    }

    private void ToggleJob(object sender, RoutedEventArgs e)
    {
        if (realProject is not null)
        {
            ChangeRealJob(sender, e);
            return;
        }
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
        RestoreFeedSidebar();
        EventsTab.IsSelected = true;
        EventQuery.Focus();
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        RestoreFeedSidebar();
        SettingsTab.IsSelected = true;
        Score.Focus();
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
            OpenTimelineMarker(item);
    }

    private void OpenTimelineMarker(TimelineEvent item)
    {
        SetPlaying(false);
        SelectCamera(item.Camera);
        SetPosition(playback.OriginalTime(item.Source), continuous: false, exact: item.Source);
    }

    private void AddTag(CameraTile tile)
    {
        SetPlaying(false);
        PlaybackFrame? frame = tile.CurrentFrame;
        var dialog = new TagDialog { Owner = this };
        if (frame?.HasVideo == true && dialog.ShowDialog() == true)
        {
            RunProjectChange(() =>
            {
                results.AddTag(frame, dialog.TagName, dialog.Note);
                EventsTab.IsSelected = true;
                RefreshScope();
                Status.Text = "태그 1건 저장";
            });
        }
    }

    private void TagSelected(object sender, RoutedEventArgs e)
    {
        var tile = cameraTiles.First(tile => tile.Camera == selectedCamera);
        if (tile.CurrentFrame?.HasVideo != true)
        {
            Status.Text = "영상 없음";
            Status.ToolTip = "태그는 영상이 보이는 시점에 저장합니다. 녹화가 있는 시각으로 이동하세요.";
            return;
        }
        AddTag(tile);
    }

    private void SaveSelected(object sender, RoutedEventArgs e) =>
        SaveCapture(cameraTiles.First(tile => tile.Camera == selectedCamera));

    private void SaveCapture(CameraTile? tile)
    {
        SetPlaying(false);
        if (tile is not null && tile.CurrentReference is null)
        {
            Status.Text = "영상 없음";
            return;
        }
        CameraTile[] targets = tile is null ? cameraTiles.ToArray() : [tile];
        var frames = targets.Select(target => target.CurrentFrame).ToArray();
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

        int columns = tile is null ? Tiles.Columns : 1;
        int cellWidth = tile is null ? 480 : frames[0] is { SourceWidth: > 0 } source ? source.SourceWidth : 960;
        int cellHeight = tile is null ? 270 : frames[0] is { SourceHeight: > 0 } sized ? sized.SourceHeight : 540;
        int rows = tile is null ? Tiles.Rows : 1;
        try
        {
            using FileStream file = File.Create(path.FileName);
            WriteCapture(file, targets, frames, columns, rows, cellWidth, cellHeight, dialog.IncludeOverlays);
            Status.Text = "화면 저장됨";
            Status.ToolTip = path.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, ErrorText.Describe(ex), "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static void WriteCapture(Stream output, CameraTile[] targets, PlaybackFrame?[] frames, int columns, int rows,
        int cellWidth, int cellHeight, bool overlays)
    {
        DrawingVisual visual = new();
        using (DrawingContext dc = visual.RenderOpen())
        {
            for (int index = 0; index < targets.Length; index++)
            {
                Rect rect = new(index % columns * cellWidth, index / columns * cellHeight, cellWidth, cellHeight);
                targets[index].DrawCapture(dc, rect, overlays, frames[index]);
            }
        }

        RenderTargetBitmap bitmap = new(columns * cellWidth, rows * cellHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        PngBitmapEncoder encoder = new();
        BitmapMetadata metadata = new("png");
        string references = string.Join(" | ", frames.Select(frame => frame is { HasVideo: true }
            ? FormatReference(frame.Source) : "-"));
        metadata.SetQuery("/tEXt/{str=SourceFrames}", references);
        encoder.Frames.Add(BitmapFrame.Create(bitmap, null, metadata, null));
        encoder.Save(output);
    }
}
