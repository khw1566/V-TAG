using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VTag.Timeline;

namespace VTag.Desktop;

public partial class MainWindow
{
    private sealed record FeedHeader(ComboBox Camera, Image Image, TextBlock Status);
    private readonly List<FeedHeader> feedHeaders = [];
    private Camera[] feedCameras = [];
    private CancellationTokenSource? feedPreview;
    private long lastFeedPreview;
    private bool syncingFeedPosition;
    private bool changingFeedHeaders;
    private DateOnly feedDay;
    private GridLength? expandedSidebar;
    private const double FeedLaneWidth = 136;
    private const double FeedZoomStep = 1.6;

    private void ConfigureFeed()
    {
        FeedTracks.Pick += item =>
        {
            if (expandedSidebar is not null)
                RestoreFeedSidebar();
            EventsTab.IsSelected = true;
            EventList.SelectedItem = item;
            EventList.ScrollIntoView(item);
        };
        FeedTracks.Open += item => OpenTimelineMarker(item);
        FeedTracks.Seek += (camera, time) =>
        {
            SetPlaying(false);
            if (camera != selectedCamera)
                SelectCamera(camera);
            SetPosition(time);
        };
        FeedPanel.SizeChanged += (_, _) => SizeFeed();
        FeedHeaderBox.SizeChanged += (_, _) => SizeFeed();
        FeedControls.SizeChanged += (_, _) => SizeFeed();
        PreviewKeyDown += HandleFeedKeys;
        UpdateFeedZoomButtons();
        Closed += (_, _) => feedPreview?.Cancel();
    }

    private void ToggleFeed(object sender, RoutedEventArgs args)
    {
        bool show = FeedPanel.Visibility != Visibility.Visible;
        FeedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Tiles.Visibility = VideoTimelineControls.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SingleLayout.Visibility = QuadLayout.Visibility = GridLayout.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        RestoreLayout.Visibility = !show && previousLayout.HasValue ? Visibility.Visible : Visibility.Collapsed;
        CancelReads();
        if (show)
            IconContent.SetIcon(FeedToggle, "QuadIcon", "영상", "영상 분할 화면으로 돌아갑니다.");
        else
            IconContent.SetIcon(FeedToggle, "FeedIcon", "피드", "카메라별 이벤트 피드를 엽니다.");
        if (!show)
        {
            if (!sidebarCollapsedByWidth && !sidebarCollapsedByUser)
                RestoreFeedSidebar();
            feedPreview?.Cancel();
            RefreshPosition();
            return;
        }

        EventsTab.IsSelected = true;
        if (feedCameras.Length == 0 || !feedCameras.Contains(selectedCamera))
        {
            feedCameras = playback.Cameras.Skip((selectedCamera.Id - 1) / 4 * 4).Take(4).ToArray();
            CreateFeedHeaders();
        }
        SizeFeed();
        RefreshFeedReport();
        UpdateEventDetails();
        lastFeedPreview = 0;
        RefreshPosition();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (FeedPanel.Visibility == Visibility.Visible)
                RevealFeedTime();
        });
        FeedTracks.Focus();
    }

    private void ToggleFeedSidebar(object sender, RoutedEventArgs args)
    {
        if (expandedSidebar is not null)
        {
            RestoreFeedSidebar();
            return;
        }

        expandedSidebar = SidebarColumn.Width;
        SidebarPanel.Visibility = SidebarSplitter.Visibility = Visibility.Collapsed;
        SidebarColumn.MinWidth = SplitterColumn.MinWidth = 0;
        SidebarColumn.Width = SplitterColumn.Width = new GridLength(0);
        IconContent.SetIcon(SidebarToggle, "PanelOpenIcon", "패널 열기", "세부 패널을 다시 펼칩니다.");
    }

    private void RestoreFeedSidebar()
    {
        if (expandedSidebar is not { } width)
            return;
        SidebarColumn.MinWidth = 218;
        SidebarColumn.Width = width;
        SplitterColumn.Width = new GridLength(8);
        SidebarPanel.Visibility = SidebarSplitter.Visibility = Visibility.Visible;
        IconContent.SetIcon(SidebarToggle, "PanelCloseIcon", "패널 접기", "세부 패널을 접습니다. 좁은 창에서는 자동으로 접힙니다.");
        expandedSidebar = null;
        sidebarCollapsedByWidth = sidebarCollapsedByUser = false;
    }

    private void CreateFeedHeaders()
    {
        feedHeaders.Clear();
        FeedHeaders.Children.Clear();
        FeedHeaders.Columns = feedCameras.Length;
        for (int slot = 0; slot < feedCameras.Length; slot++)
        {
            int index = slot;
            var picker = new ComboBox { ItemsSource = playback.Cameras, DisplayMemberPath = nameof(Camera.Name),
                SelectedItem = feedCameras[slot], Margin = new Thickness(0, 0, 0, 3),
                ToolTip = "이 열에 표시할 카메라. 여러 카메라 이벤트를 비교하려면 전체 합계를 켜세요.",
                ItemContainerStyle = Tips.FromBinding(nameof(Camera.Name)) };
            AutomationProperties.SetName(picker, $"피드 카메라 {slot + 1}");
            var image = new Image { Stretch = System.Windows.Media.Stretch.Uniform };
            var status = new TextBlock { Text = "영상 없음", ToolTip = "현재 재생 시각의 미리 보기", HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Foreground = Drawing.Brush("Muted") };
            var preview = new Grid { Height = 48, Background = Drawing.Brush("Surface"), Children = { image, status } };
            var stack = new StackPanel { Margin = new Thickness(3, 0, 3, 3), Children = { picker, preview } };
            feedHeaders.Add(new FeedHeader(picker, image, status));
            FeedHeaders.Children.Add(stack);
            picker.SelectionChanged += (_, _) =>
            {
                if (changingFeedHeaders || picker.SelectedItem is not Camera camera)
                    return;
                changingFeedHeaders = true;
                int duplicate = Array.IndexOf(feedCameras, camera);
                if (duplicate >= 0 && duplicate != index)
                {
                    feedCameras[duplicate] = feedCameras[index];
                    feedHeaders[duplicate].Camera.SelectedItem = feedCameras[duplicate];
                }
                feedCameras[index] = camera;
                changingFeedHeaders = false;
                RefreshFeedReport();
                RefreshFeedPosition(forcePreview: true);
            };
        }
    }

    private void SizeFeed()
    {
        if (FeedPanel.Visibility != Visibility.Visible || feedCameras.Length == 0)
            return;
        double width = Math.Max(FeedLaneWidth * feedCameras.Length + EventFeedView.Ruler,
            FeedPanel.ActualWidth - SystemParameters.VerticalScrollBarWidth - 2);
        FeedTracks.Width = width;
        FeedHeaders.Width = width - EventFeedView.Ruler;
        double height = FeedPanel.ActualHeight - FeedToolbar.ActualHeight - FeedToolbar.Margin.Bottom -
            FeedHeaderBox.ActualHeight - FeedControls.ActualHeight - 4;
        if (height > 0)
            FeedScroll.MaxHeight = height;
    }

    private void RefreshFeedReport()
    {
        if (FeedPanel.Visibility != Visibility.Visible || currentReport is not { } report)
            return;
        if (feedDay != day)
        {
            feedDay = day;
            FeedScroll.ScrollToTop();
        }
        var lanes = feedCameras.Select(camera => new FeedLane(camera, results.Progress(camera, day))).ToArray();
        FeedTracks.SetData(DayStart, lanes, report.Events);
    }

    private void RefreshFeedPosition(bool forcePreview = false)
    {
        if (FeedPanel?.Visibility != Visibility.Visible)
            return;
        syncingFeedPosition = true;
        FeedPosition.Value = (position - DayStart).TotalSeconds;
        syncingFeedPosition = false;
        FeedTracks.SetPlayhead(position);
        if (forcePreview || lastFeedPreview == 0 || Stopwatch.GetElapsedTime(lastFeedPreview) > TimeSpan.FromMilliseconds(850))
        {
            lastFeedPreview = Stopwatch.GetTimestamp();
            _ = RefreshFeedPreviewsAsync();
        }
    }

    private async Task RefreshFeedPreviewsAsync()
    {
        feedPreview?.Cancel();
        using var cancel = new CancellationTokenSource();
        feedPreview = cancel;
        var at = position;
        try
        {
            var requests = feedCameras.Select((camera, index) => ReadHeaderAsync(camera, feedHeaders[index])).ToArray();
            await Task.WhenAll(requests);
        }
        finally
        {
            if (feedPreview == cancel)
                feedPreview = null;
        }

        async Task ReadHeaderAsync(Camera camera, FeedHeader header)
        {
            try
            {
                var exact = exactFrame is { } reference && realProject?.GetVideo(reference)?.CameraId == camera.Id
                    ? exactFrame : null;
                var location = realProject?.Locate(camera, at, exact);
                var frame = realProject is null ? playback.FrameAt(camera, at)
                    : cameraTiles.FirstOrDefault(tile => tile.Camera == camera)?.CurrentFrame;
                if (location is null && realProject is not null)
                    frame = null;
                else if (location is not null && (frame?.Image is null || exact.HasValue && frame.Source != exact ||
                    Math.Abs((frame.Time - at).TotalSeconds) > 0.35))
                {
                    frame = await Task.Run(async () =>
                    {
                        await previewSlots.WaitAsync(cancel.Token);
                        try
                        {
                            await using var reader = new PlaybackReader(media, cancel.Token);
                            return await reader.ReadAsync(camera, location, at, exact, transient: true);
                        }
                        finally { previewSlots.Release(); }
                    }, cancel.Token);
                }
                if (cancel.IsCancellationRequested || windowClosed)
                    return;
                header.Image.Source = frame?.Image ?? (realProject is null && frame is { HasVideo: true }
                    ? RenderDemoPreview(camera, frame) : null);
                header.Status.ToolTip = "현재 재생 시각의 미리 보기";
                header.Status.Text = frame?.HasVideo == true ? at.ToString("HH:mm:ss") : frame?.Status ?? "영상 없음";
                header.Status.Visibility = header.Image.Source is null ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error) when (IsProjectError(error))
            {
                if (!cancel.IsCancellationRequested && !windowClosed)
                {
                    header.Image.Source = null;
                    header.Status.Text = "원본 없음";
                    header.Status.ToolTip = error.Message;
                    header.Status.Visibility = Visibility.Visible;
                }
            }
        }
    }

    private static BitmapSource RenderDemoPreview(Camera camera, PlaybackFrame frame)
    {
        var visual = new DrawingVisual();
        var tile = new CameraTile(camera, null);
        using (var context = visual.RenderOpen())
            tile.DrawCapture(context, new Rect(0, 0, 160, 90), false, frame);
        var image = new RenderTargetBitmap(160, 90, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    private void FeedScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        FeedHeaderOffset.X = -FeedScroll.HorizontalOffset;
        FeedTracks.SetViewport(FeedScroll.VerticalOffset, FeedScroll.ViewportHeight, FeedScroll.HorizontalOffset);
    }

    private void MoveFeedPosition(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (!ready || syncingFeedPosition || FeedPanel.Visibility != Visibility.Visible)
            return;
        SetPlaying(false);
        SetPosition(DayStart.AddSeconds(Math.Min(args.NewValue, 86399.999)));
        RevealFeedTime();
    }

    private void RevealFeedTime() =>
        FeedScroll.ScrollToVerticalOffset(Math.Max(0, FeedTracks.Y(position) - FeedScroll.ViewportHeight / 2));

    private void FeedWheel(object sender, MouseWheelEventArgs args)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return;
        ScaleFeed(args.Delta > 0 ? FeedZoomStep : 1 / FeedZoomStep, args.GetPosition(FeedScroll).Y);
        args.Handled = true;
    }

    private void ZoomFeed(object sender, RoutedEventArgs args) =>
        ZoomFeedAroundView(ReadNumber((Button)sender) > 0);

    // Buttons and keys keep the playhead in place while it is on screen, otherwise the middle of the view.
    private void ZoomFeedAroundView(bool closer)
    {
        double playheadAt = FeedTracks.Y(position) - FeedScroll.VerticalOffset;
        double anchor = playheadAt >= 0 && playheadAt <= FeedScroll.ViewportHeight ? playheadAt : FeedScroll.ViewportHeight / 2;
        ScaleFeed(closer ? FeedZoomStep : 1 / FeedZoomStep, anchor);
    }

    private void ScaleFeed(double factor, double anchor)
    {
        var time = FeedTracks.TimeAt(FeedScroll.VerticalOffset + anchor);
        FeedTracks.SetScale(FeedTracks.Scale * factor);
        FeedScroll.UpdateLayout();
        FeedScroll.ScrollToVerticalOffset(Math.Max(0, FeedTracks.Y(time) - anchor));
        UpdateFeedZoomButtons();
    }

    private void UpdateFeedZoomButtons()
    {
        FeedZoomIn.IsEnabled = FeedTracks.Scale < EventFeedView.MaximumScale;
        FeedZoomOut.IsEnabled = FeedTracks.Scale > EventFeedView.MinimumScale;
    }

    private void HandleFeedKeys(object sender, KeyEventArgs args)
    {
        if (FeedPanel.Visibility != Visibility.Visible || Keyboard.Modifiers is not (ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift)))
            return;
        if (args.Key is Key.OemPlus or Key.Add)
            ZoomFeedAroundView(true);
        else if (args.Key is Key.OemMinus or Key.Subtract)
            ZoomFeedAroundView(false);
        else if (args.Key is Key.D0 or Key.NumPad0)
            FitFeedDay(this, new RoutedEventArgs());
        else if (args.Key == Key.PageUp && FeedPreviousDay.IsEnabled)
            MoveDay(FeedPreviousDay, new RoutedEventArgs());
        else if (args.Key == Key.PageDown && FeedNextDay.IsEnabled)
            MoveDay(FeedNextDay, new RoutedEventArgs());
        else
            return;
        args.Handled = true;
    }

    private void CompareFeedChannels(object sender, RoutedEventArgs args) => EventCameraFilter.SelectedIndex = 1;

    private void FitFeedDay(object sender, RoutedEventArgs args)
    {
        // The track adds a margin above and below the day, so leave room for it.
        FeedTracks.SetScale(Math.Max(1, FeedScroll.ViewportHeight - 2 * EventFeedView.MarginY));
        FeedScroll.ScrollToTop();
        UpdateFeedZoomButtons();
    }
}
