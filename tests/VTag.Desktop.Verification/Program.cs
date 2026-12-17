using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using VTag.Desktop;
using VTag.Inference;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;
using VTag.Tracking;
using VTag.Worker;
using Calendar = System.Windows.Controls.Calendar;
using FrameReference = VTag.Media.FrameReference;

internal static class Program
{
    // An exception no handler expected is logged and shown; the app and its dispatcher keep running.
    private static void VerifyFailureHandling(App app, string root)
    {
        app.InstallFailureHandlers();
        StatusDetailDialog? shown = null;
        bool offersLogs = false;
        var closer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        closer.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<StatusDetailDialog>().FirstOrDefault() is not { IsLoaded: true } dialog)
                return;
            closer.Stop();
            shown = dialog;
            try
            {
                var buttons = Descendants(dialog).OfType<Button>().ToArray();
                var logs = buttons.SingleOrDefault(item => Equals(item.Content, "로그 폴더"));
                offersLogs = logs is { ToolTip: string } && AutomationProperties.GetName(logs) == "로그 폴더 열기";
            }
            finally
            {
                dialog.Close();
            }
        };
        closer.Start();
        bool after = false;
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => throw new InvalidOperationException("injected UI failure"));
        // A timer keeps waking the outer frame; a one-off wake-up can be consumed by the dialog's nested loop.
        var started = Stopwatch.StartNew();
        var finish = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        finish.Tick += (_, _) =>
        {
            bool closed = shown is not null && !Application.Current.Windows.OfType<StatusDetailDialog>().Any();
            if (closed || started.Elapsed > TimeSpan.FromSeconds(15))
            {
                after = closed;
                finish.Stop();
                frame.Continue = false;
            }
        };
        finish.Start();
        Dispatcher.PushFrame(frame);
        closer.Stop();
        app.RemoveFailureHandlers();
        Check(shown is not null && after, "An unexpected UI exception shows details and the dispatcher keeps running");
        Check(offersLogs, "The failure dialog offers the log folder");
        string log = File.ReadAllText(VTag.Media.AppLog.CurrentFile);
        Check(log.Contains("Unhandled UI exception") && log.Contains("injected UI failure") && log.Contains("VerifyFailureHandling"),
            "The failure, its message and stack trace are written to the log file");
        Console.WriteLine("PASS unexpected UI exception keeps the app running and is logged.");

        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var nested in Descendants(child))
                    yield return nested;
            }
        }
    }

    [STAThread]
    private static void Main()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vtag-h-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        // App.xaml opens a start window once the dispatcher runs. Point it at an empty temporary catalog so the
        // checks never open the user's own recordings.
        Environment.SetEnvironmentVariable("VTAG_RECORDING_CATALOG", Path.Combine(root, "startup", "recordings.json"));
        // Failure checks write a log; keep it out of the user's own log folder.
        Environment.SetEnvironmentVariable("VTAG_LOG_DIR", Path.Combine(root, "logs"));
        try
        {
            EventReportChecks.Verify(root);
            Verify(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifyReviewImprovements(string root, VideoSource sample, DateTimeOffset start)
    {
        var project = new RecordingProject(Path.Combine(root, "batch.vtag.json"));
        project.InitializeCatalog();
        var camera = project.Cameras[0];
        var one = new RegisteredVideo(camera.Id, sample with { MediaId = "one", DurationSeconds = 12 }, start);
        var two = new RegisteredVideo(camera.Id, sample with { MediaId = "two", DurationSeconds = 12 }, start.AddSeconds(60));
        project.RegisterBatch([one, two]);
        var features = new[] { new AnalysisFeature("입구", FeatureKind.Line,
            [new ImagePoint(.5, 0), new ImagePoint(.5, 1)], CrossingDirection.NegativeToPositive) };
        project.SaveFeatures(camera, features);
        var reopened = new RecordingProject(project.CatalogPath);
        Check(reopened.VideosFor(camera).Length == 2 && reopened.TrackingFor(one).Lines.Single() is
            { Id: "입구", Direction: CrossingDirection.NegativeToPositive } line && line.Start.X == (sample.Width - 1) / 2d,
            "Batch catalog and camera counting line persist with original-image scaling");
        var analysis = new AnalysisJobDialog([one, two], start, start.AddSeconds(90), reopened.PlanBatch);
        Check(analysis.Selections.Length == 2 && analysis.Selections.Sum(item => item.Plan!.Duration.TotalSeconds) == 24 &&
            reopened.PlanBatch([one, two], new TimeRange(start, start.AddSeconds(90)), []).Gap == TimeSpan.FromSeconds(66),
            "Analysis preview includes both files and reports the uncovered time");
        analysis.Close();

        var field = new TextBox { Text = RecordingDateInput.Format(start) };
        var actions = new RecordingStartInput(field);
        var date = (Calendar)actions.Children.OfType<Popup>().Single().Child;
        date.SelectedDate = start.Date.AddDays(7);
        Check(RecordingDateInput.TryParse(field.Text, out var picked) && picked == start.AddDays(7),
            "Calendar updates only the recording date");
        actions.Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "RecordingStartNow")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(RecordingDateInput.TryParse(field.Text, out var now) && now.Offset == RecordingProject.Offset &&
            (DateTimeOffset.Now - now).Duration() < TimeSpan.FromSeconds(5), "Current time fills the existing editable field");
        if (Environment.GetEnvironmentVariable("VTAG_DATE_PREVIEW") is { Length: > 0 } datePath)
        {
            var dialog = new RecordingStartDialog(camera, sample with { CreationTimeTag = start.ToString("O") });
            dialog.Show();
            try
            {
                SavePreview(dialog, datePath);
                var input = ((DockPanel)dialog.Content).Children.OfType<StackPanel>()
                    .SelectMany(panel => panel.Children.OfType<RecordingStartInput>()).Single();
                var popup = input.Children.OfType<Popup>().Single();
                input.Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(popup.IsOpen, "Calendar icon opens the recording date popup");
                ((Calendar)popup.Child).SelectedDate = start.Date.AddDays(1);
                Check(!popup.IsOpen && dialog.Start == start.AddDays(1), "Selecting a date closes the popup and keeps the typed time");
            }
            finally { dialog.Close(); }
        }

        var demo = new DemoServices();
        var screen = new MainWindow(demo, demo, demo) { Width = 740, Height = 620, ShowInTaskbar = false };
        screen.Show();
        try
        {
            var toggle = (Button)screen.FindName("FeedToggle");
            var tracks = (EventFeedView)screen.FindName("FeedTracks");
            var scroll = (ScrollViewer)screen.FindName("FeedScroll");
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            screen.UpdateLayout();
            var playhead = ((Slider)screen.FindName("FeedPosition")).Value;
            if (Environment.GetEnvironmentVariable("VTAG_FEED_PREVIEW") is { Length: > 0 } path)
                SavePreview(screen, path);
            var panel = (Grid)screen.FindName("FeedPanel");
            Wait(() => tracks.IsVisible && scroll.ViewportHeight > 0 && tracks.ActualHeight > scroll.ViewportHeight,
                $"The narrow feed renders inside a scrollable viewport (visible {tracks.IsVisible}, tracks {tracks.ActualHeight}, viewport {scroll.ViewportHeight}, scroll {scroll.ActualHeight}, panel {panel.ActualHeight}, rows {string.Join(",", panel.RowDefinitions.Select(row => row.ActualHeight))})");
            var fold = (Button)screen.FindName("SidebarToggle");
            var sidebar = (Border)screen.FindName("SidebarPanel");
            Check(sidebar.Visibility == Visibility.Collapsed && fold.IsVisible,
                "A window narrower than the fold width starts with the sidebar folded and the toggle visible");
            fold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(sidebar.Visibility == Visibility.Visible, "The user can open the folded sidebar");
            fold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(sidebar.Visibility == Visibility.Collapsed, "Feed sidebar collapses");
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!tracks.IsVisible && sidebar.Visibility == Visibility.Collapsed &&
                ((Slider)screen.FindName("FeedPosition")).Value == playhead,
                "Returning to video preserves the shared playhead and the user's folded sidebar");
            screen.Width = MainWindow.SidebarAutoFoldWidth + 100;
            screen.UpdateLayout();
            fold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(sidebar.IsVisible, "The sidebar reopens in a wide window");
            screen.Width = 740;
            screen.UpdateLayout();
            Check(sidebar.Visibility == Visibility.Collapsed, "Narrowing the window folds the sidebar again");
        }
        finally
        {
            screen.Close();
        }
        Console.WriteLine("PASS recording date and time controls, batch scope, saved counting line, and narrow feed layout.");

        static void SavePreview(Window window, string path)
        {
            window.UpdateLayout();
            var target = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            target.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var capture = File.Create(path);
            encoder.Save(capture);
        }
    }

    private static void VerifyBatchQueue(string root, VideoSource first, VideoSource second)
    {
        var start = new DateTimeOffset(2026, 12, 2, 11, 0, 0, RecordingProject.Offset);
        var project = new RecordingProject(Path.Combine(root, "queue-batch.vtag.json"));
        var camera = project.Cameras[1];
        var other = project.Cameras[3];
        project.RegisterBatch([new RegisteredVideo(camera.Id, first, start),
            new RegisteredVideo(other.Id, second with { MediaId = CpuAnalysisInput.GetMediaId(second) }, start.AddDays(2))]);
        project.SaveFeatures(camera, [new AnalysisFeature("첫 계수선", FeatureKind.Line,
            [new ImagePoint(.5, 0), new ImagePoint(.5, 1)], null)]);
        project.SaveFeatures(other, [new AnalysisFeature("둘째 계수선", FeatureKind.Line,
            [new ImagePoint(.6, 0), new ImagePoint(.6, 1)], null)]);
        var screen = new MainWindow(project, project, project) { Width = 740, Height = 620, ShowInTaskbar = false };
        screen.Show();
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<AnalysisJobDialog>().FirstOrDefault();
            if (dialog is null)
                return;
            timer.Stop();
            try
            {
                var fields = Descendants(dialog).OfType<FrameworkElement>().ToArray();
                T Control<T>(string id) where T : FrameworkElement =>
                    fields.OfType<T>().Single(field => AutomationProperties.GetAutomationId(field) == id);
                var scope = Control<ComboBox>("AnalysisTarget");
                var files = Control<ListBox>("AnalysisFiles");
                var rows = files.Items.Cast<object>().Select(row => (string)row.GetType().GetProperty("Label")!.GetValue(row)!).ToArray();
                Check(rows.Length == 2 && rows[0].Contains("CAM 02") && rows[1].Contains("CAM 04") &&
                    dialog.Selections.Select(item => item.Video.CameraId).SequenceEqual([2, 4]),
                    "Default batch includes both CAMs and shows each registration number even across recording dates");
                scope.SelectedIndex = 2;
                Check(dialog.Selections.Single().Video.CameraId == other.Id, "A file can be selected by its CAM");
                scope.SelectedIndex = 0;
                Control<TextBox>("AnalysisModel").Text = Path.Combine(AppContext.BaseDirectory, "cpu-crossing.onnx");
                Control<TextBox>("AnalysisInputSize").Text = "32x32";
                Check(dialog.Selections.All(item => item.StartNow), "Batch analysis defaults to starting the worker");
                fields.OfType<Button>().Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            catch (Exception error)
            {
                failure = error;
                dialog.Close();
            }
        };
        try
        {
            var batch = (Button)screen.FindName("BatchAnalysisButton");
            Check(batch.IsEnabled && !((Button)screen.FindName("AnalysisButton")).IsEnabled,
                "Batch analysis is available from a camera without registered files");
            timer.Start();
            batch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (failure is not null)
                throw failure;
            Wait(() =>
            {
                var current = new RecordingProject(project.CatalogPath);
                return current.VideosFor().All(video => current.AnalysisFor(video) is not null);
            }, "Both cameras were attached from the same batch submission", TimeSpan.FromSeconds(20));
            var store = ProjectStore.OpenReadOnly(project.DefaultAnalysisDatabase);
            Wait(() => store.GetJobs().Count(job => job.State == VTag.Storage.JobState.Completed) == 2,
                "The real worker completed both cameras", TimeSpan.FromSeconds(40));
            var runs = new AnalysisReader().ListRuns(project.DefaultAnalysisDatabase);
            var lines = runs.ToDictionary(run => run.Job.Options.CameraId, run => run.Input.CountingLines.Single());
            Check(lines["2"] == "첫 계수선" && lines["4"] == "둘째 계수선",
                "Each file-level job received the counting line for its registered camera");
            Console.WriteLine("PASS cross-day all-CAM batch execution, labels, and per-camera tracking options.");
        }
        finally
        {
            timer.Stop();
            screen.Close();
        }

        static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var descendant in Descendants(child))
                    yield return descendant;
        }
    }

    private static void Verify(string root)
    {
        var start = new DateTimeOffset(2026, 12, 1, 23, 59, 25, RecordingProject.Offset);
        var media = new FfmpegVideoMedia();
        string input = Path.Combine(root, "worker.mp4");
        string second = Path.Combine(root, "variable.mp4");
        string db = Path.Combine(root, "analysis.db");
        string catalog = Path.Combine(root, "recordings.json");
        MakeVideo(input, "color=black:s=32x32:r=2:d=84,format=gbrp,geq=r='if(between(T,31.5,51),255,0)':g=0:b=0",
            ["-c:v", "libx264rgb", "-crf", "0", "-g", "12"]);
        MakeVideo(second, "testsrc2=s=96x54:r=5:d=6",
            ["-vf", "select='eq(n,0)+eq(n,1)+eq(n,5)+gte(n,10)'", "-fps_mode", "vfr", "-c:v", "libx264"]);

        var originalOffset = TimeSpan.FromSeconds(2);
        var requested = new TimeRange(start.AddSeconds(3.4), start.AddSeconds(80.75));
        var excluded = new TimeRange(start.AddSeconds(50.5), start.AddSeconds(56));
        var request = new CpuAnalysisRequest(input, Path.Combine(AppContext.BaseDirectory, "cpu-crossing.onnx"),
            "gate", start, requested, "synthetic-crossing")
        {
            ClockOffset = originalOffset,
            ExcludedRanges = [excluded],
            ModelWidth = 32,
            ModelHeight = 32,
            SegmentDuration = TimeSpan.FromSeconds(30),
            Motion = new MotionOptions { Enabled = false },
            Tracking = new TrackingOptions
            {
                LineRearmDistance = 5,
                Lines = [new CountingLine("gate", new ImagePoint(16, 0), new ImagePoint(16, 32))]
            }
        };
        var store = new ProjectStore(db);
        var job = CpuAnalysisJob.CreateAsync(media, request).GetAwaiter().GetResult();
        store.Enqueue(job);
        using (var analyzer = new CpuSegmentAnalyzer(media))
            new AnalysisWorker(store, analyzer).RunUntilIdleAsync().GetAwaiter().GetResult();
        Check(store.GetJobs().Single().State == VTag.Storage.JobState.Completed, "CPU worker completed");
        var detectionCandidates = store.ReadDetectionCandidates(job.JobId, requested).ToArray();
        Check(detectionCandidates.Length > 0 && detectionCandidates.All(row => row.Result.Kind == ResultKind.Detection) &&
            detectionCandidates.Select(row => (row.Ordinal, row.Result.TrackId, row.Result.ObjectClass)).Distinct().Count()
            == detectionCandidates.Length, "Existing database returns one candidate per track, class, and segment");
        VerifyExistingDatabase(db, root);

        var project = new RecordingProject(catalog);
        var first = project.Cameras[0];
        var other = project.Cameras[1];
        var analysis = new AnalysisReader();
        var binding = analysis.ListRuns(db).Single();
        var attached = project.AttachAnalysis(db, binding, first);
        DateOnly beforeMidnight = DateOnly.FromDateTime(start.DateTime);
        DateOnly afterMidnight = beforeMidnight.AddDays(1);
        var original = ReadDay(beforeMidnight);
        var crossing = original.Events.Single(item => item.CountsInGraph);
        Check(crossing.Kind == "사람" && crossing.Time == start.AddSeconds(33.25), "Actual worker crossing uses camera and occurrence time");
        var expected = project.OriginalTime(crossing.Source);
        var workerEvent = store.ReadResults(new ResultFilter(requested, ResultKind.Event, EventKind: "Crossing")).Single().Result;
        Check(crossing.Source.Pts == workerEvent.Frame.Pts && crossing.Source.MediaId == workerEvent.Frame.Stream.MediaId,
            "Worker event retains its original observation frame");

        var media2 = media.ProbeAsync("preview", second).GetAwaiter().GetResult();
        project.Register(new RegisteredVideo(other.Id, media2 with { MediaId = CpuAnalysisInput.GetMediaId(media2) }, expected));
        var vfr = project.Locate(other, expected.AddMilliseconds(500))!;
        FrameReference prev = Read(vfr, other, expected.AddMilliseconds(500)).Source;
        var next = Task.Run(async () =>
        {
            await using var cursor = new PlaybackReader(media, default);
            return await cursor.StepAsync(vfr, prev, +1);
        }).GetAwaiter().GetResult()!.Value;
        Check(project.OriginalTime(prev) == expected.AddMilliseconds(200) &&
            project.OriginalTime(next) == expected.AddSeconds(1), "VFR seek follows source timestamps");

        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        VerifyFailureHandling(app, root);
        VerifyReviewImprovements(root, attached.Source, start);
        VerifyBatchQueue(root, attached.Source, media2);
        var image = Read(project.Locate(first, expected, crossing.Source)!, first, expected, crossing.Source);
        Check(image is { HasVideo: true, Image.IsFrozen: true } && image.Source == crossing.Source, "Exact event opens original decoded frame");
        project.AddTag(image, "합성 태그", "보정 검증");
        using var png = new MemoryStream();
        MainWindow.WriteCapture(png, [new CameraTile(first, null)], [image], 1, 1, 32, 32, false);
        png.Position = 0;
        var saved = new PngBitmapDecoder(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.Single();
        string reference = FormattableString.Invariant(
            $"{image.Source.MediaId}/{image.Source.StreamIndex}/{image.Source.Pts}/{image.Source.TimeBase.Numerator}:{image.Source.TimeBase.Denominator}");
        Check((saved.Metadata as BitmapMetadata)?.GetQuery("/tEXt/{str=SourceFrames}") as string == reference,
            "PNG metadata and tag share media ID, stream, PTS, and time base");

        project.Correct(new ClockEdit(CorrectionScope.File, first.Id, attached.Source.MediaId, TimeSpan.FromSeconds(10)));
        Check(project.RecordingDays.SequenceEqual([beforeMidnight, afterMidnight]), "Recording dates cover the corrected midnight boundary");
        var shifted = ReadDay(afterMidnight);
        var moved = shifted.Events.Single(item => item.CountsInGraph);
        Check(moved.Source == crossing.Source && moved.Time == crossing.Time.AddSeconds(8), "Stored crossing reprojects without reanalysis");
        var shiftedSpans = project.Progress(first, afterMidnight);
        Check(shiftedSpans.Any(span => span.State == AnalysisState.Excluded && span.Start == excluded.Start.AddSeconds(8)) &&
            shiftedSpans.Any(span => span.State == AnalysisState.Completed) &&
            shiftedSpans.Any(span => span.State == AnalysisState.Missing), "Completion, exclusion and recording gaps stay distinct after correction");
        DateTimeOffset afterStart = RecordingProject.StartOfDay(afterMidnight);
        var crossingReport = EventReport.Create(afterStart, afterStart.AddMinutes(2), shifted.Events,
            new EventFilter("", null, "Crossing", null, ReviewFilter.Included, 70),
            new Dictionary<Camera, IReadOnlyList<AnalysisSpan>> { [first] = shiftedSpans }, shifted.Features);
        using var projectedCsv = new StringWriter();
        EventCsv.WriteEvents(projectedCsv, crossingReport, project.ClockVersion,
            _ => throw new InvalidOperationException("The stored crossing lost its source metadata."));
        Check(crossingReport.Events.Single().Source == crossing.Source &&
            projectedCsv.ToString().Contains(moved.Time.ToString("O"), StringComparison.Ordinal) &&
            projectedCsv.ToString().Contains(workerEvent.RecordedTime.ToOffset(RecordingProject.Offset).ToString("O"),
                StringComparison.Ordinal) &&
            crossingReport.Buckets.Sum(bucket => bucket.People) == 1,
            "The corrected day, graph, and CSV agree without changing the recorded timestamp or source");
        bool stress = Environment.GetEnvironmentVariable("VTAG_VERIFY_MULTI_LOAD") == "1";
        if (stress)
        {
            foreach (var additional in project.Cameras.Skip(2))
                project.Register(new RegisteredVideo(additional.Id, attached.Source with
                {
                    MediaId = Guid.NewGuid().ToString("D")
                }, expected));
        }
        var restored = new RecordingProject(catalog);
        var tag = restored.Events(first, afterStart, afterStart.AddDays(1), 100).Single();
        Check(tag.Source == image.Source && tag.Time == expected.AddSeconds(8), "Persisted tag reopens the same frame after correction");

        var window = new MainWindow(restored, restored, restored)
        {
            Width = 740, Height = 620, ShowInTaskbar = false
        };
        window.Show();
        window.Activate();
        window.UpdateLayout();
        // The 740px window folds the sidebar; open it as a user would to check the side panels.
        if (((Border)window.FindName("SidebarPanel")).Visibility != Visibility.Visible)
            ((Button)window.FindName("SidebarToggle")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        VerifyTimelinePan();
        Console.WriteLine("PASS timeline panning and zooming.");
        var devicePanel = (TabItem)window.FindName("JobsTab");
        var deviceJobs = (ItemsControl)window.FindName("RealJobList");
        devicePanel.IsSelected = true;
        Wait(() => deviceJobs.Items.Count == 1, "Device panel includes the linked real worker run");
        Check(devicePanel.IsVisible && AutomationProperties.GetName(deviceJobs) == "장치별 작업", "Device status is accessible");
        if (Environment.GetEnvironmentVariable("VTAG_DEVICE_PREVIEW") is { Length: > 0 } devicePreview)
        {
            window.UpdateLayout();
            var target = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            target.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var output = File.Create(devicePreview);
            encoder.Save(output);
        }
        ((TabItem)window.FindName("EventsTab")).IsSelected = true;
        var tiles = (UniformGrid)window.FindName("Tiles");
        var timeline = (TimelineView)window.FindName("Timeline");
        Click("SingleLayout");
        Check(AutomationProperties.GetItemStatus(timeline) == first.Name, "Single timeline tracks its visible camera");
        var primary = (CameraTile)tiles.Children[0];
        Wait(() => primary.CurrentReference is not null, "single playback");
        Check(primary.Focus() && AutomationProperties.GetName(primary) == first.Name, "Tile focus and accessible name");
        Click("NextDay");
        Wait(() => ((TextBlock)window.FindName("DayLabel")).Text.StartsWith("2026-12-02", StringComparison.Ordinal) &&
            primary.CurrentReference is not null, "calendar across midnight");
        Click("PlayButton");
        var initial = primary.CurrentReference;
        Wait(() => primary.CurrentReference is { } current && current != initial, "running playback changes frame");
        Click("PlayButton");
        Click("GridLayout");
        Check(tiles.Children.Count == 16 && AutomationProperties.GetItemStatus(timeline).Split(',').Length == 16,
            "The 16-tile timeline includes all visible cameras");
        Console.WriteLine("PASS single and 16-channel timeline scope.");
        CheckTooltips(window, "Main window");
        foreach (var tile in tiles.Children.OfType<CameraTile>().Take(1))
            CheckTooltips(tile.ContextMenu, "Tile menu");
        VerifyFeedControls();
        var preview = (CameraTile)tiles.Children[1];
        var gridPrimary = (CameraTile)tiles.Children[0];
        Wait(() => preview.CurrentReference is not null && gridPrimary.CurrentReference is not null,
            "16-tile secondary preview");
        if (!stress)
            Check(((CameraTile)tiles.Children[2]).PlaybackStatus == "영상 미등록", "An unregistered channel is labeled separately");
        if (Environment.GetEnvironmentVariable("VTAG_GRID_PREVIEW") is { Length: > 0 } gridPreview)
        {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var imageFile = File.Create(gridPreview);
            encoder.Save(imageFile);
        }
        if (stress)
            Wait(() => tiles.Children.Cast<CameraTile>().All(tile => tile.CurrentReference is not null),
                "All sixteen tiles have a decoded feed", TimeSpan.FromSeconds(20));
        FrameReference? still = preview.CurrentReference;
        FrameReference? gridStart = gridPrimary.CurrentReference;
        using (var loadCancellation = new CancellationTokenSource())
        {
            var load = StartAnalysisLoad(loadCancellation.Token);
            try
            {
                if (load is { } parallel)
                    Wait(() => parallel.Store.GetJobs().Any(item => item.State == VTag.Storage.JobState.Running),
                        "Analysis starts while the 16-tile view is open");
                var playbackTimer = Stopwatch.StartNew();
                Click("PlayButton");
                Wait(() => gridPrimary.CurrentReference is { } current && current != gridStart,
                    "16-tile selected playback");
                Click("PlayButton");
                if (load is { } analysisLoad)
                {
                    Check(!analysisLoad.Run.IsCompleted, "An analysis job is still active after the playback frame arrives");
                    Console.WriteLine($"PASS 16-tile selected frame under analysis load in {playbackTimer.Elapsed.TotalMilliseconds:F0} ms.");
                    Wait(() => analysisLoad.Run.IsCompleted, "Analysis finishes while the window remains responsive", TimeSpan.FromSeconds(45));
                    analysisLoad.Run.GetAwaiter().GetResult();
                    Check(analysisLoad.Store.GetJobs().All(item => item.State == VTag.Storage.JobState.Completed),
                        "All four synthetic analysis jobs completed under the playback workload");
                }
            }
            finally
            {
                loadCancellation.Cancel();
                if (load is { } parallel)
                {
                    try { parallel.Run.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (loadCancellation.IsCancellationRequested) { }
                }
            }
        }
        Check(preview.CurrentReference == still, "16-tile secondary preview stays still");
        Click("QuadLayout");
        Check(tiles.Children.Count == 4 && ((Button)window.FindName("CalendarButton")).ActualWidth > 0 &&
            ((Button)window.FindName("AnalysisOpenButton")).ToolTip is string, "Narrow layout, labeled analysis control, and four tiles");
        var quadPrimary = (CameraTile)tiles.Children[0];
        var quadSecondary = (CameraTile)tiles.Children[1];
        Wait(() => quadPrimary.CurrentReference is not null && quadSecondary.CurrentReference is not null,
            "Two real sources in four-tile view");
        DateTimeOffset sharedPosition = DateTimeOffset.ParseExact(
            (string)((TextBlock)window.FindName("Clock")).ToolTip, "yyyy-MM-dd HH:mm:ss.fff zzz",
            System.Globalization.CultureInfo.InvariantCulture);
        Check(new[] { quadPrimary, quadSecondary }.All(tile =>
            sharedPosition - tile.CurrentFrame!.Time is var delta && delta >= TimeSpan.Zero && delta < TimeSpan.FromSeconds(1)),
            "Both tiles follow the same project clock");
        ((Slider)window.FindName("Score")).Value = 30;
        var list = (ListBox)window.FindName("EventList");
        bool IsWorkerCrossing(TimelineEvent item) => item.CountsInGraph && item.Score is not null && item.Source == crossing.Source;
        Wait(() => list.Items.Cast<TimelineEvent>().Any(IsWorkerCrossing), "Worker event appears on the corrected day");
        list.SelectedItem = list.Items.Cast<TimelineEvent>().Single(IsWorkerCrossing);
        Click("EventJump");
        Wait(() => quadPrimary.CurrentReference == crossing.Source, "UI opens the exact stored worker frame");
        var score = (Slider)window.FindName("Score");
        var eventList = (ListBox)window.FindName("EventList");
        var query = (TextBox)window.FindName("EventQuery");
        ((TabItem)window.FindName("EventsTab")).IsSelected = true;
        Wait(() => eventList.Items.Cast<TimelineEvent>().Any(item => item.CountsInGraph), "linked database loaded in event search");
        score.Value = 70;
        Check(!eventList.Items.Cast<TimelineEvent>().Any(item => item.RawScore == .65), "65% candidates hidden at 70%");
        score.Value = 60;
        Check(eventList.Items.Cast<TimelineEvent>().Any(item => item.RawScore == .65), "65% candidates appear from stored results");
        window.Activate();
        Click("EventFilterButton");
        var filterPopup = (Popup)window.FindName("EventFilterPopup");
        var filter = (ComboBox)window.FindName("ObjectFilter");
        window.UpdateLayout();
        Wait(() => filter.IsVisible && filter.ActualWidth > 0, "Search filter popup layout");
        Check(filter.Focus() && AutomationProperties.GetName(filter) == "객체 유형" && filter.ActualWidth > 0,
            "Narrow search layout and filter keyboard focus");
        filterPopup.IsOpen = false;
        window.UpdateLayout();
        var csvButton = (Button)window.FindName("FlowCsvButton");
        Check(eventList.ActualHeight >= 80 && csvButton.IsVisible && csvButton.ToolTip is string,
            "Narrow layout keeps the results and CSV controls visible");
        var eventCamera = (ComboBox)window.FindName("EventCameraFilter");
        eventCamera.SelectedIndex = 3;
        Check(eventList.Items.IsEmpty, "Event camera filter can select a channel independently of playback");
        eventCamera.SelectedIndex = 2;
        filter.SelectedIndex = 1;
        Check(eventList.Items.Cast<TimelineEvent>().Any(item => item.CountsInGraph) &&
            eventList.Items.Cast<TimelineEvent>().All(item => item.Kind == "사람"), "Event person filter");
        filter.SelectedIndex = 2;
        Check(eventList.Items.Cast<TimelineEvent>().All(item => item.Kind == "차량"), "Event vehicle filter combines vehicle classes");
        filter.SelectedIndex = eventCamera.SelectedIndex = 0;
        SetFilterTime("EditEventTime", "04:00", "04:01");
        Check(eventList.Items.IsEmpty && ((Button)window.FindName("ResetEventRange")).IsEnabled,
            "The event time filter applies without moving the timeline");
        Click("ResetEventRange");
        Check(eventList.Items.Cast<TimelineEvent>().Any(item => item.CountsInGraph), "Reset restores the event time range");
        if (Environment.GetEnvironmentVariable("VTAG_EVENT_PREVIEW") is { Length: > 0 } previewPath)
        {
            var target = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            target.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var capture = File.Create(previewPath);
            encoder.Save(capture);
        }
        query.Text = "사람 통과";
        eventList.SelectedItem = eventList.Items.Cast<TimelineEvent>().Single();
        Click("EventJump");
        Wait(() => quadPrimary.CurrentReference == crossing.Source, "Search selection opens the same source PTS after H clock correction");
        Click("EventExclude");
        Check(eventList.Items.IsEmpty, "Excluded event disappears from default search");
        var reviewScope = (ComboBox)window.FindName("ReviewScope");
        reviewScope.SelectedIndex = 4;
        var excludedEvent = eventList.Items.Cast<TimelineEvent>().Single();
        Check(excludedEvent.Review == ReviewState.Excluded, "Review filter can inspect excluded events");
        var reopened = new RecordingProject(catalog);
        reopened.UseAnalysis(shifted);
        Check(reopened.Events(first, afterStart, afterStart.AddDays(1), 30).Single(item => item.CountsInGraph)
            .Review == ReviewState.Excluded && store.ReadResults(new ResultFilter(requested, ResultKind.Event,
                EventKind: "Crossing")).Single().Result.Review == ReviewState.Candidate,
            "User review persists in the catalog and keeps the worker result");
        eventList.SelectedItem = excludedEvent;
        Click("EventConfirm");
        reviewScope.SelectedIndex = 3;
        Check(eventList.Items.Cast<TimelineEvent>().Single().Review == ReviewState.Confirmed, "Confirmed review is filterable");
        query.Clear();
        VerifyDetailSearch();
        VerifyGuiQueue();
        window.Close();
        restored.UndoCorrection();
        Check(restored.OriginalTime(image.Source) == expected, "Rollback restores the prior clock projection");
        bool blocked = false;
        try { project.AddTag(image, "이전 창", ""); }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked, "An older window cannot overwrite a changed catalog");
        VerifyZoomRecovery();
        VerifyConvenienceControls();
        VerifyCameraRecording(root);
        app.Shutdown();
        Console.WriteLine("PASS CPU DB linkage, midnight correction, VFR stepping, persisted tag and PNG source, and WPF playback controls.");

        AnalysisDisplay ReadDay(DateOnly date)
        {
            var snapshot = analysis.Read(date, project.AnalysisRequests(date));
            Check(snapshot.Error is null, snapshot.Error ?? "");
            project.UseAnalysis(snapshot);
            return snapshot;
        }

        PlaybackFrame Read(PlaybackLocation location, Camera camera, DateTimeOffset time, FrameReference? exact = null) =>
            Task.Run(async () =>
            {
                await using var reader = new PlaybackReader(media, default);
                return await reader.ReadAsync(camera, location, time, exact);
            }).GetAwaiter().GetResult();

        void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        void SetFilterTime(string buttonName, string startTime, string endTime)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (_, _) =>
            {
                if (app.Windows.OfType<EventRangeDialog>().SingleOrDefault() is not { IsLoaded: true } dialog)
                    return;
                timer.Stop();
                var fields = ((DockPanel)dialog.Content).Children.OfType<StackPanel>()
                    .SelectMany(panel => panel.Children.OfType<TextBox>()).ToArray();
                fields[0].Text = startTime;
                fields[1].Text = endTime;
                dialog.DialogResult = true;
            };
            timer.Start();
            try { Click(buttonName); }
            finally { timer.Stop(); }
        }

        void VerifyZoomRecovery()
        {
            var demo = new DemoServices();
            var time = DemoServices.StartOfDay(demo.RecordingDays[0]).AddHours(9);
            var crop = new Rect(125, 80, 300, 165);
            var grid = new UniformGrid { Columns = 4, Rows = 4 };
            foreach (var camera in demo.Cameras)
            {
                var tile = new CameraTile(camera, camera.Id <= 2 ? crop : null);
                tile.SetFrame(demo.FrameAt(camera, time), time);
                grid.Children.Add(tile);
            }
            grid.Measure(new Size(382, 160));
            grid.Arrange(new Rect(0, 0, 382, 160));
            var first = (CameraTile)grid.Children[0];
            var second = (CameraTile)grid.Children[1];
            var button = (Button)first.Child;
            var buttonBounds = button.TransformToAncestor(first).TransformBounds(new Rect(button.RenderSize));
            Check(button.Visibility == Visibility.Visible && button.Focusable &&
                AutomationProperties.GetName(button) == CameraTile.ResetAction &&
                buttonBounds.Right <= first.ActualWidth && buttonBounds.Bottom <= first.ActualHeight - 7,
                "A zoomed 16-way tile exposes a focusable reset button above its timeline");
            if (Environment.GetEnvironmentVariable("VTAG_ZOOM_PREVIEW") is { Length: > 0 } path)
            {
                var bitmap = new RenderTargetBitmap(382, 160, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(grid);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(path);
                encoder.Save(output);
            }
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!first.IsZoomed && button.Visibility == Visibility.Collapsed && second.IsZoomed,
                "The button resets only its own tile and hides after reset");
            int opened = 0;
            second.OpenSingle += _ => opened++;
            DoubleClick(second);
            Check(!second.IsZoomed && opened == 0, "Double-click restores a zoomed tile in its current layout");
            DoubleClick(second);
            Check(opened == 1, "Double-click on an unzoomed tile still opens the single view");
            Console.WriteLine("PASS per-tile zoom reset and double-click recovery in a narrow split layout.");

            static void DoubleClick(CameraTile tile)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent
                };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.SetValue(click, 2);
                tile.RaiseEvent(click);
            }
        }

        void VerifyConvenienceControls()
        {
            string controlsCatalog = Path.Combine(root, "controls.json");
            var controls = new RecordingProject(controlsCatalog);
            var completedRun = analysis.ListRuns(db).Single(run => run.Job.JobId != job.JobId);
            var recording = controls.AttachAnalysis(db, completedRun, first);
            var laterStart = afterStart.AddHours(4);
            var screen = new MainWindow(controls, controls, controls) { Width = 740, Height = 620, ShowInTaskbar = false };
            screen.Show();
            screen.UpdateLayout();
            try
            {
                var splitter = (GridSplitter)screen.FindName("SidebarSplitter");
                var sidebar = (ColumnDefinition)screen.FindName("SidebarColumn");
                var main = (ColumnDefinition)screen.FindName("VideoColumn");
                double width = sidebar.ActualWidth;
                splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
                splitter.RaiseEvent(new DragDeltaEventArgs(-300, 0));
                splitter.RaiseEvent(new DragCompletedEventArgs(-300, 0, false));
                screen.UpdateLayout();
                Check(splitter.Focusable && AutomationProperties.GetName(splitter) == "사이드바 너비" &&
                    sidebar.ActualWidth > width && main.ActualWidth >= main.MinWidth,
                    "The sidebar can grow at the minimum window size and keeps the video column usable");

                var nextRecording = (Button)screen.FindName("NextRecording");
                var previousRecording = (Button)screen.FindName("PreviousRecording");
                var clock = (TextBlock)screen.FindName("Clock");
                string firstTime = clock.Text;
                Check(!nextRecording.IsEnabled && !previousRecording.IsEnabled, "A single span at its start has no adjacent recording");
                var tiles = (UniformGrid)screen.FindName("Tiles");
                var tile = tiles.Children.OfType<CameraTile>().First();
                var dropTarget = tiles.Children.OfType<CameraTile>().Single(item => item.Camera == other);
                Check(dropTarget.PlaybackStatus == "영상 미등록", "Empty channel is initially unregistered");
                var menu = tile.ContextMenu.Items.OfType<MenuItem>().ToArray();
                Check(tiles.AllowDrop && menu.Any(item => Equals(item.Header, "영상 등록")),
                    "The video grid accepts file drops and tile menus offer registration");

                var fileDrop = new DataObject(DataFormats.FileDrop, new[] { second });
                // WPF exposes drag event arguments to handlers but reserves construction for its input pipeline.
                var dragConstructor = typeof(DragEventArgs).GetConstructors(System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic).Single();
                var drop = (DragEventArgs)dragConstructor.Invoke([fileDrop, DragDropKeyStates.LeftMouseButton,
                    DragDropEffects.Copy, dropTarget, new Point(10, 10)]);
                drop.RoutedEvent = DragDrop.PreviewDropEvent;
                var dialogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                EventHandler setStart = (_, _) =>
                {
                    if (app.Windows.OfType<RecordingStartDialog>().SingleOrDefault() is { IsLoaded: true } dialog)
                    {
                        var fields = ((DockPanel)dialog.Content).Children.OfType<StackPanel>()
                            .SelectMany(panel => panel.Children.OfType<TextBox>());
                        fields.Single().Text = RecordingDateInput.Format(laterStart);
                        dialog.DialogResult = true;
                    }
                };
                dialogTimer.Tick += setStart;
                dialogTimer.Start();
                try
                {
                    dropTarget.RaiseEvent(drop);
                    Wait(() => controls.VideosFor(other).Length == 1, "A file drop registers on the targeted camera");
                }
                finally
                {
                    dialogTimer.Stop();
                    dialogTimer.Tick -= setStart;
                }

                ((CheckBox)screen.FindName("AllCameras")).IsChecked = true;
                Check(clock.Text == "04:00:00" && !nextRecording.IsEnabled && previousRecording.IsEnabled,
                    "Imported recording opens at the corrected calendar position");
                previousRecording.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(clock.Text == firstTime && nextRecording.IsEnabled, "Previous recording returns to the original camera and span");
                Check(dropTarget.PlaybackStatus == "시간대 공백", "Registered channel with no footage at the cursor is a recording gap");
                nextRecording.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(clock.Text == "04:00:00" && !nextRecording.IsEnabled, "Next recording skips an empty period across midnight");
                var mark = RecordingMark.Create(controls.RecordingRanges(other, afterMidnight), afterStart, afterStart.AddDays(1), 30, 300, 0)
                    .Single();
                Check(RecordingMark.At([mark], mark.Bounds.TopLeft + new Vector(5, 5)) == mark &&
                    mark.SeekTime(afterStart) == laterStart &&
                    RecordingMark.Create([mark.Range], laterStart, laterStart.AddSeconds(10), 30, 300, 0).Length == 0,
                    "A tiny recording has a clickable tag at day zoom and a normal bar when zoomed in");
                previousRecording.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                var clear = (Button)screen.FindName("ClearRealHistory");
                Wait(() => clear.IsEnabled, "A completed job is eligible for bulk removal");
                bool confirmed = false;
                EventHandler acceptClear = (_, _) =>
                {
                    if (app.Windows.OfType<ConfirmDialog>().SingleOrDefault() is { IsLoaded: true } confirmDialog)
                    {
                        dialogTimer.Stop();
                        confirmed = true;
                        confirmDialog.DialogResult = true;
                    }
                };
                dialogTimer.Tick += acceptClear;
                dialogTimer.Start();
                try { clear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
                finally { dialogTimer.Stop(); dialogTimer.Tick -= acceptClear; }
                Check(confirmed, "Bulk history removal asks for confirmation first");
                var reader = new AnalysisReader();
                var reloaded = new RecordingProject(controlsCatalog);
                var snapshot = reader.Read(afterMidnight, reloaded.AnalysisRequests(afterMidnight));
                Check(!clear.IsEnabled && reloaded.IsJobHistoryCleared(snapshot.Jobs.Single()) && snapshot.States.Length > 0 &&
                    store.GetJobs().Any(item => item.JobId == completedRun.Job.JobId),
                    "History removal is persistent and the analysis remains linked and readable");

                dialogTimer.Tick += (_, _) =>
                {
                    if (app.Windows.OfType<RemoveVideoDialog>().SingleOrDefault() is { IsLoaded: true } dialog)
                    {
                        dialogTimer.Stop();
                        dialog.DialogResult = true;
                    }
                };
                dialogTimer.Start();
                try
                {
                    menu.Single(item => Equals(item.Header, "영상 제거"))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                finally { dialogTimer.Stop(); }
                var afterRemoval = new RecordingProject(controlsCatalog);
                Check(afterRemoval.VideosFor(first).Length == 0 && afterRemoval.VideosFor(other).Length == 1 &&
                    afterRemoval.RecordingDays.SequenceEqual([afterMidnight]) &&
                    !afterRemoval.HasAnalysis && File.Exists(recording.Source.Path),
                    "Removal updates the persisted camera and calendar while keeping the input file");
                afterRemoval.Register(recording);
                Check(afterRemoval.HasAnalysis && afterRemoval.VideosFor(first).Length == 1,
                    "Re-registering a removed recording restores its stored analysis link");
                Console.WriteLine("PASS sidebar resizing, recording navigation, bulk history and reversible video removal.");
            }
            finally { screen.Close(); }
        }

        void VerifyFeedControls()
        {
            Click("FeedToggle");
            window.UpdateLayout();
            var feed = (FrameworkElement)window.FindName("FeedTracks");
            var closer = (Button)window.FindName("FeedZoomIn");
            var wider = (Button)window.FindName("FeedZoomOut");
            Wait(() => feed.ActualHeight > 0, "The feed lays out");
            double initial = feed.ActualHeight;
            Click("FeedZoomIn");
            window.UpdateLayout();
            Check(feed.ActualHeight > initial * 1.4, "The zoom in button stretches the feed");
            Click("FeedZoomOut");
            window.UpdateLayout();
            Check(Math.Abs(feed.ActualHeight - initial) < 40, "The zoom out button restores the scale");
            for (int step = 0; step < 20 && wider.IsEnabled; step++)
                Click("FeedZoomOut");
            Check(!wider.IsEnabled && closer.IsEnabled, "Zooming stops at the widest scale");
            Click("FeedFit");
            var label = (TextBlock)window.FindName("FeedDayLabel");
            var previous = (Button)window.FindName("FeedPreviousDay");
            var next = (Button)window.FindName("FeedNextDay");
            Check(previous.IsEnabled == ((Button)window.FindName("PreviousDay")).IsEnabled &&
                next.IsEnabled == ((Button)window.FindName("NextDay")).IsEnabled && (previous.IsEnabled || next.IsEnabled),
                "Feed day buttons follow the recorded days");
            var (go, back) = previous.IsEnabled ? ("FeedPreviousDay", "FeedNextDay") : ("FeedNextDay", "FeedPreviousDay");
            string shown = label.Text;
            Click(go);
            Check(label.Text != shown && ((TextBlock)window.FindName("DayLabel")).Text == label.Text,
                "The feed steps to another recorded day");
            Click(back);
            Check(label.Text == shown, "The feed steps back");
            Click("FeedToggle");
            window.UpdateLayout();
            Console.WriteLine("PASS tooltips, feed zoom buttons and feed day stepping.");
        }

        void VerifyTimelinePan()
        {
            var startLabel = (TextBlock)window.FindName("TimelineStart");
            var endLabel = (TextBlock)window.FindName("TimelineEnd");
            var earlier = (RepeatButton)window.FindName("PanEarlier");
            var later = (RepeatButton)window.FindName("PanLater");
            var timeline = (TimelineView)window.FindName("Timeline");
            var clock = (TextBlock)window.FindName("Clock");
            string initialTime = clock.Text;

            DateTime Read(TextBlock label) =>
                DateTime.ParseExact(label.Text, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None);
            void Pan(RepeatButton arrow) => arrow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            void Zoom(int delta) => timeline.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent
            });

            DateTime firstDay = Read(startLabel);
            Check(firstDay == new DateTime(2026, 12, 1) && Read(endLabel) == firstDay.AddDays(1) &&
                !earlier.IsEnabled && later.IsEnabled, "Timeline labels and buttons show the initial recording day");
            Check(later.ClickMode == ClickMode.Press && later.Delay > later.Interval,
                "Pressing a timeline arrow starts an immediate move followed by repeated moves");
            Pan(later);
            Check(Read(startLabel) == firstDay.AddDays(1) && Read(endLabel) == firstDay.AddDays(2) &&
                earlier.IsEnabled && !later.IsEnabled && clock.Text == initialTime,
                "Panning a full-day view crosses midnight without seeking");
            Pan(earlier);
            Check(Read(startLabel) == firstDay && Read(endLabel) == firstDay.AddDays(1),
                "Panning to an earlier recording day restores the full-day view");

            Zoom(120);
            DateTime zoomedStart = Read(startLabel);
            DateTime zoomedEnd = Read(endLabel);
            Check(zoomedEnd - zoomedStart < TimeSpan.FromDays(1), "Wheel zoom updates the endpoint labels");
            bool canMoveLater = zoomedEnd < firstDay.AddDays(1);
            Pan(canMoveLater ? later : earlier);
            TimeSpan elapsed = Read(endLabel) - zoomedEnd;
            Check((canMoveLater ? elapsed > TimeSpan.Zero : elapsed < TimeSpan.Zero) &&
                (elapsed - (Read(startLabel) - zoomedStart)).Duration() <= TimeSpan.FromSeconds(1) &&
                clock.Text == initialTime, "Panning a zoomed timeline shifts both endpoints equally without seeking");
            Zoom(-120);
            Zoom(-120);
            Check(Read(startLabel) == firstDay && Read(endLabel) == firstDay.AddDays(1),
                "Zooming out updates both labels within the selected day");
        }

        void VerifyGuiQueue()
        {
            Check(((Button)window.FindName("AnalysisButton")).IsEnabled, "Analysis start is enabled for the registered camera");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            Exception? setupError = null;
            timer.Tick += (_, _) =>
            {
                var dialog = Application.Current.Windows.OfType<AnalysisJobDialog>().FirstOrDefault();
                if (dialog is null)
                    return;
                timer.Stop();
                try
                {
                    var fields = Children(dialog).OfType<FrameworkElement>().ToArray();
                    T Field<T>(string id) where T : FrameworkElement =>
                        fields.OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);
                    Check(Field<TextBox>("AnalysisModel").Text == "YOLOX-Nano" &&
                        Field<TextBox>("AnalysisInputSize") is { Text: "416x416", IsReadOnly: true },
                        "New jobs select the bundled YOLOX-Nano model and its input size");
                    Check(dialog.Selections.SingleOrDefault() is { Width: 416, Height: 416 } defaultSelection &&
                        Path.GetFileName(defaultSelection.Model) == "yolox-nano-vtag.onnx" && File.Exists(defaultSelection.Model),
                        "New jobs resolve the bundled model to an existing file");
                    Field<ComboBox>("AnalysisSampling").SelectedIndex = 1;
                    Check(dialog.Selections.SingleOrDefault() is { Motion.Enabled: false } precise &&
                        precise.Motion.DynamicInterval == TimeSpan.FromMilliseconds(100),
                        "Precise analysis bypasses motion gating at 100 ms sampling");
                    Field<TextBox>("AnalysisStart").Text = RecordingDateInput.Format(start.AddSeconds(10));
                    Field<TextBox>("AnalysisEnd").Text = RecordingDateInput.Format(afterStart.AddSeconds(55));
                    Field<TextBox>("AnalysisExclusions").Text = "23:59-00:00";
                    CheckTooltips(dialog, "Analysis dialog");
                    Check(!Field<Expander>("AnalysisAdvanced").IsExpanded, "Advanced analysis settings start folded");
                    var broken = Path.Combine(root, "broken.onnx");
                    File.WriteAllText(broken, "not a model");
                    Check(!dialog.UseModel(broken) && Field<TextBox>("AnalysisModel").Text == "YOLOX-Nano" &&
                        Field<TextBlock>("AnalysisModelNote").Visibility == Visibility.Visible,
                        "An unusable model file is explained and the current model is kept");
                    Check(dialog.UseModel(request.ModelPath) &&
                        Field<TextBox>("AnalysisInputSize") is { Text: "32x32", IsReadOnly: true },
                        "A model with a fixed input fills in its size");
                    Field<ComboBox>("AnalysisPriority").SelectedIndex = 2;
                    Field<ComboBox>("AnalysisDetailMode").SelectedIndex = 1;
                    Field<ComboBox>("AnalysisExecution").SelectedIndex = 1;
                    Check(dialog.Selections.All(item => item.TileGrid == 1), "Fine analysis starts off");
                    Field<ComboBox>("AnalysisTiles").SelectedIndex = 1;
                    Check(dialog.Selections.Length > 0 && dialog.Selections.All(item => item.TileGrid == 2),
                        "Fine analysis selects a 2x2 tile grid");
                    var save = fields.OfType<Button>().Single(item => item.IsDefault);
                    Check(save.IsEnabled && Equals(save.Content, "대기열 추가"), "Valid queue options enable the labeled action");
                    if (Environment.GetEnvironmentVariable("VTAG_QUEUE_PREVIEW") is { Length: > 0 } path)
                    {
                        dialog.UpdateLayout();
                        var target = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96,
                            System.Windows.Media.PixelFormats.Pbgra32);
                        target.Render(dialog);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(target));
                        using var capture = File.Create(path);
                        encoder.Save(capture);
                    }
                    save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                catch (Exception error)
                {
                    setupError = error;
                    dialog.Close();
                }
            };
            timer.Start();
            try { Click("AnalysisButton"); }
            finally { timer.Stop(); }
            if (setupError is not null)
                throw setupError;

            Wait(() => store.GetJobs().Count == 2, "The GUI adds a real job to the same database as the CLI");
            var queued = store.GetJobs().Single(item => item.JobId != job.JobId);
            Check(queued is { Priority: 5, State: VTag.Storage.JobState.Queued, Options.DetailMode: DetailMode.Immediate } &&
                queued.TargetDuration == TimeSpan.FromSeconds(55) &&
                queued.Options.ExcludedRanges.Sum(item => item.Duration.TotalSeconds) == 25,
                "GUI options persist the corrected period, recurring exclusion, priority and detail mode");
            Check(queued.Options.AnalyzerConfiguration is { } configuration &&
                configuration.Contains("\"TileColumns\":2") && configuration.Contains("\"TileRows\":2"),
                "Fine analysis reaches the worker as a 2x2 tile grid");
            var queue = (ListBox)window.FindName("RealJobList");
            var run = (Button)window.FindName("RealJobRun");
            var toggle = (Button)window.FindName("RealJobToggle");
            Wait(() => queue.Items.Count == 2 && run.IsEnabled, "The queue retains previous jobs and selects the new job");
            Click("RealPriorityUp");
            Wait(() => store.GetJobs().Single(item => item.JobId == queued.JobId).Priority == 6, "Priority changes in the database");
            Click("RealJobToggle");
            Wait(() => store.GetJobs().Single(item => item.JobId == queued.JobId) is
                { State: VTag.Storage.JobState.Paused, DetailPaused: true } && AutomationProperties.GetName(toggle) == "재개",
                "GUI pause blocks both stages");
            Click("RealJobToggle");
            Wait(() => store.GetJobs().Single(item => item.JobId == queued.JobId) is
                { State: VTag.Storage.JobState.Completed, PendingDetails: 0 }, "GUI resume starts the real worker");
            Check(store.GetJobs().Single(item => item.JobId == queued.JobId).CompletedDuration == TimeSpan.FromSeconds(55) &&
                store.ReadResults(new ResultFilter(queued.Options.RequestedRange, ResultKind.Detection, RunId: queued.Options.RunId)).Any(),
                "Actual inference and detail processing complete for the queued GUI job");
            Console.WriteLine("PASS real GUI analysis dialog, corrected and excluded periods, shared DB, priority, pause and resume.");

            static IEnumerable<DependencyObject> Children(DependencyObject root)
            {
                yield return root;
                foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                    foreach (var descendant in Children(child))
                        yield return descendant;
            }
        }

        (ProjectStore Store, Task Run)? StartAnalysisLoad(CancellationToken token)
        {
            if (!stress)
                return null;
            var loadedStore = new ProjectStore(Path.Combine(root, "playback-load.db"));
            var run = Task.Run(async () =>
            {
                int[] adapters = Environment.GetEnvironmentVariable("VTAG_VERIFY_DIRECTML") is { } adapter
                    ? [int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture)] : [];
                for (int index = 0; index < 4; index++)
                {
                    var loadRequest = request with { CameraId = $"load-{index}", UseAnyGpu = adapters.Length > 0 && index % 2 == 0 };
                    loadedStore.Enqueue(await CpuAnalysisJob.CreateAsync(media, loadRequest, token));
                }
                await new MultiDeviceWorker(loadedStore, adapters, media).RunUntilIdleAsync(token);
            }, token);
            return (loadedStore, run);
        }

        void VerifyDetailSearch()
        {
            Check(DetailQuery.TryParse("빨간색 오토바이", out var redMotorcycle) &&
                redMotorcycle.Color == DetailColor.Red && redMotorcycle.Vehicle == DetailVehicle.Motorcycle,
                "Korean query parses both detail attributes");
            var red = new DetailAttribute<DetailColor>(DetailColor.Red, .9, "slot-0");
            var blue = new DetailAttribute<DetailColor>(DetailColor.Blue, .9, "slot-0");
            var moto = new DetailAttribute<DetailVehicle>(DetailVehicle.Motorcycle, .9, "slot-0");
            var car = new DetailAttribute<DetailVehicle>(DetailVehicle.Car, .9, "slot-0");
            Check(redMotorcycle!.Match(new("", false, new(moto, red, "slot-0", true, "fixture"), null, null)) == DetailMatch.Match &&
                redMotorcycle.Match(new("", false, new(car, red, "slot-0", true, "fixture"), null, null)) == DetailMatch.Mismatch &&
                redMotorcycle.Match(new("", false, new(moto, blue, "slot-0", true, "fixture"), null, null)) == DetailMatch.Mismatch &&
                redMotorcycle.Match(new("", false, new(moto, null, "slot-0", true, "fixture"), null, null)) == DetailMatch.Uncertain,
                "Search requires color and vehicle on the same track, with separate uncertain results");

            ((TabItem)window.FindName("DetailTab")).IsSelected = true;
            var detailInput = (TextBox)window.FindName("DetailText");
            var detailList = (ListBox)window.FindName("DetailList");
            var detailObjectFilter = (ComboBox)window.FindName("DetailObjectFilter");
            var detailCameraFilter = (ComboBox)window.FindName("DetailCameraFilter");
            var detailStart = (Button)window.FindName("DetailStartButton");
            detailObjectFilter.SelectedIndex = 1;
            Wait(() => detailList.Items.OfType<DetailCard>().Any(item => item.Group == "사람 캡처" && item.CapturePath is not null),
                "Person captures appear in their own group");
            var person = detailList.Items.OfType<DetailCard>().First(item => item.CapturePath is not null);
            detailList.SelectedItem = person;
            Check(((Button)window.FindName("SavePersonButton")).IsEnabled && !detailStart.IsEnabled &&
                store.GetDetails(person.Candidate.JobId, [person.Candidate.TrackId])[person.Candidate.TrackId]
                    is { Queued: false, Result: null }, "People can export their crop without vehicle classification");
            detailCameraFilter.SelectedIndex = 3;
            Wait(() => detailList.Items.IsEmpty, "Detail camera filter is independent");
            detailCameraFilter.SelectedIndex = 2;
            SetFilterTime("EditDetailTime", "04:00", "04:01");
            Wait(() => detailList.Items.IsEmpty && ((Button)window.FindName("ResetDetailRange")).IsEnabled,
                "The detail time filter limits capture results");
            Click("ResetDetailRange");
            detailObjectFilter.SelectedIndex = 2;
            Wait(() => detailStart.IsEnabled, "The start button enables for vehicle captures");
            Click("DetailStartButton");
            Wait(() => detailList.Items.OfType<DetailCard>().Any(item => item.Detail.Result is not null),
                "The detail start button classifies without a text search");
            detailInput.Text = "빨간색 오토바이";
            Click("DetailSearchButton");
            Wait(() => detailList.Items.Cast<DetailCard>().Any(item =>
                item.Match == DetailMatch.Uncertain && item.CapturePath is not null), "Detail UI queues the separate worker");
            var card = detailList.Items.Cast<DetailCard>().First(item =>
                item.Match == DetailMatch.Uncertain && item.CapturePath is not null);
            store.SetDetailReview(card.Candidate.JobId, card.Candidate.TrackId, new DetailReview(DetailVehicle.Motorcycle, DetailColor.Red));
            Wait(() => detailList.Items.Cast<DetailCard>().Any(item => item.Match == DetailMatch.Match),
                "Manual attributes change the search result");
            var match = detailList.Items.Cast<DetailCard>().First(item => item.Match == DetailMatch.Match);
            detailList.SelectedItem = match;
            Click("DetailConfirm");
            Wait(() => store.GetDetails(match.Candidate.JobId, [match.Candidate.TrackId])[match.Candidate.TrackId]
                .Review?.Confirmed == true, "Detail confirmation persists");
            var revert = (Button)window.FindName("DetailRevert");
            Wait(() => revert.Visibility == Visibility.Visible, "A reviewed detail offers the way back to automatic");
            Click("DetailRevert");
            Wait(() => store.GetDetails(match.Candidate.JobId, [match.Candidate.TrackId])[match.Candidate.TrackId]
                .Review?.Confirmed != true && revert.Visibility == Visibility.Collapsed,
                "Reverting removes the confirmation");
            Wait(() => detailList.SelectedItem is DetailCard, "The reverted detail stays selected");
            var exact = match.Detail.Capture!.Frame;
            var target = new FrameReference(exact.Stream.MediaId, exact.Stream.StreamIndex, exact.Pts,
                new(exact.Numerator, exact.Denominator));
            Click("DetailJump");
            Wait(() => quadPrimary.CurrentReference == target, "Detail card opens the representative capture's original PTS");
            window.UpdateLayout();
            Check(detailList.ActualHeight >= 100 && detailInput.Focus() &&
                AutomationProperties.GetName(detailInput) == "상세 검색", "Narrow detail pane, readable results and keyboard focus");
            if (Environment.GetEnvironmentVariable("VTAG_DETAIL_PREVIEW") is { Length: > 0 } detailPreview)
            {
                var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight,
                    96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(window);
                var pngEncoder = new PngBitmapEncoder();
                pngEncoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(detailPreview);
                pngEncoder.Save(output);
            }
            Console.WriteLine("PASS Detail search, background worker, review and original capture playback.");
        }
    }

    private static void VerifyCameraRecording(string root)
    {
        var advertised = FfmpegCameraRecorder.ParseModes(
            "[dshow] vcodec=mjpeg min s=1280x720 fps=29.97 max s=1920x1080 fps=30").ToArray();
        Check(advertised.SequenceEqual(new CameraMode[]
        {
            new("1280x720", "29.97", Codec: "mjpeg"),
            new("1920x1080", "30", Codec: "mjpeg")
        }), "Camera mode parsing keeps each advertised resolution, rate, and codec together");
        string folder = Path.Combine(root, "합성 카메라");
        var project = new RecordingProject(Path.Combine(root, "camera-catalog.json"));
        var window = new MainWindow(project, project, project, new SyntheticCamera()) { Width = 740, Height = 620 };
        var record = (Button)window.FindName("CaptureButton");
        var status = (TextBlock)window.FindName("CameraRecordingState");
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        Exception? settingsError = null;
        var settingsDeadline = Stopwatch.StartNew();
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<CameraRecordingDialog>().FirstOrDefault();
            if (dialog is not null && settingsDeadline.Elapsed > TimeSpan.FromSeconds(8))
            {
                settingsError = new InvalidOperationException("Camera settings did not load");
                timer.Stop();
                dialog.Close();
                return;
            }
            if (dialog is null || dialog.Selection is null)
                return;
            timer.Stop();
            try
            {
                var fields = Children(dialog).OfType<FrameworkElement>().ToArray();
                T Field<T>(string id) where T : FrameworkElement =>
                    fields.OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);
                var save = fields.OfType<Button>().Single(item => Equals(item.Content, "녹화 시작"));
                var modes = Field<ComboBox>("CaptureMode");
                Check(dialog.Selection is { Capture.Mode: null } && modes.Items.Count == 3,
                    "The dialog defaults to automatic and only lists the device's two supported modes");
                modes.SelectedIndex = 2;
                Check(dialog.Selection?.Capture.Mode is { Resolution: "1280x720", FrameRate: "8", PixelFormat: "yuyv422" },
                    "Selecting a camera mode keeps the resolution, frame rate, and format together");
                var channel = Field<ComboBox>("CaptureChannel");
                channel.SelectedIndex = 1;
                Field<TextBox>("CaptureFolder").Text = folder;
                var interval = Field<TextBox>("CaptureInterval");
                interval.Text = "4";
                Check(!save.IsEnabled, "A too-short camera interval blocks recording");
                interval.Text = "5";
                Field<TextBox>("CapturePriority").Text = "8";
                Field<ComboBox>("CaptureDetail").SelectedIndex = 1;
                var auto = Field<CheckBox>("CaptureAutomatic");
                auto.IsChecked = false;
                Check(dialog.Selection is { AutoAnalyze: false } && !Field<TextBox>("CapturePriority").IsEnabled,
                    "Record-only mode disables automatic analysis options");
                auto.IsChecked = true;
                Check(save.IsEnabled && dialog.Selection is { AutoAnalyze: true, Capture.IntervalSeconds: 5, Priority: 8 } &&
                    Field<ComboBox>("CaptureDevice").ToolTip is string &&
                    AutomationProperties.GetLabeledBy(interval) is Label { Content: "구간 초" } &&
                    Field<ComboBox>("CaptureDevice").Focusable,
                    "Camera settings expose labeled, keyboard-accessible controls and valid analysis options");

                if (Environment.GetEnvironmentVariable("VTAG_CAMERA_PREVIEW") is { Length: > 0 } preview)
                {
                    dialog.UpdateLayout();
                    var bitmap = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(dialog);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var output = File.Create(preview);
                    png.Save(output);
                }

                save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            catch (Exception error)
            {
                settingsError = error;
                dialog.Close();
            }
        };

        try
        {
            timer.Start();
            record.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            timer.Stop();
            if (settingsError is not null)
                throw settingsError;

            var target = project.Cameras[1];
            var tiles = (UniformGrid)window.FindName("Tiles");
            CameraTile TargetTile() => tiles.Children.OfType<CameraTile>().Single(tile => tile.Camera == target);
            Wait(() => TargetTile().LiveFrame?.Image is { IsFrozen: true }, "Camera preview appears before clip completion",
                TimeSpan.FromSeconds(5));
            Check(project.VideosFor(target).Length == 0 && TargetTile().CurrentReference is null &&
                AutomationProperties.GetItemStatus(TargetTile()) == "녹화 중" &&
                tiles.Children.OfType<CameraTile>().Count(tile => tile.IsLive) == 1,
                "Live preview occupies only the configured tile and carries no archived frame reference");
            var firstPreview = TargetTile().LiveFrame!.Image;
            Wait(() => !ReferenceEquals(TargetTile().LiveFrame?.Image, firstPreview), "Camera preview receives new frames");
            ((Button)window.FindName("GridLayout")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(tiles.Children.Count == 16 && TargetTile().IsLive, "Preview stays with the channel in 16-split view");
            ((Button)window.FindName("SingleLayout")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(tiles.Children.Count == 1 && TargetTile().IsLive, "Preview stays visible in single view");
            var previewMenu = TargetTile().ContextMenu.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "실시간 보기"));
            previewMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!TargetTile().IsLive, "Live view can be turned off to browse saved video");
            previewMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(TargetTile().IsLive, "Live view resumes without restarting the recorder");
            IReadOnlyList<JobProgress> ReadJobs() => File.Exists(project.DefaultAnalysisDatabase)
                ? ProjectStore.OpenReadOnly(project.DefaultAnalysisDatabase).GetJobs() : [];
            Wait(() => project.VideosFor(target).Any(video => project.AnalysisFor(video) is not null) && ReadJobs().Count > 0,
                "A closed camera segment is registered and queued while recording continues", TimeSpan.FromSeconds(20));
            Check(AutomationProperties.GetName(record) == "녹화 중지" && status.Text == "녹화 중" && record.ActualWidth > 0,
                "The narrow window shows the recording state and stop action");
            Check(ReadJobs().All(job => job.Priority == 8 && job.Options.DetailMode == DetailMode.Immediate),
                "Camera jobs use the selected priority and detail mode");
            var first = project.VideosFor(target)[0];
            Check(first.Source is { StartPts: 0, DurationSeconds: 5 } && project.VideosFor(project.Cameras[0]).Length == 0,
                "The finalized five-second MP4 starts at PTS zero and uses the selected channel");

            // Let the next clip receive frames, then exercise the normal window-close finalization path.
            var delay = Stopwatch.StartNew();
            Wait(() => delay.Elapsed >= TimeSpan.FromSeconds(1), "The last partial clip receives frames");
            window.Close();
            Wait(() => closed, "The window waits for the partial clip to close and register", TimeSpan.FromSeconds(20));
            var clips = project.VideosFor(target);
            Check(clips.Length >= 2 && clips[^1].Source.DurationSeconds is > 0 and < 5 &&
                clips.Zip(clips.Skip(1)).All(pair => pair.Second.Start - pair.First.Start == TimeSpan.FromSeconds(5)) &&
                ReadJobs().Count == clips.Length && Directory.GetFiles(folder, "*.mp4").Length == clips.Length,
                "Closing flushes the partial file and registers exactly one job per finalized MP4 with continuous timestamps");
            Wait(() => ReadJobs().All(job => job.State == VTag.Storage.JobState.Completed), "Camera CPU jobs complete in the worker",
                TimeSpan.FromSeconds(35));
            var reopened = new RecordingProject(Path.Combine(root, "camera-catalog.json"));
            Check(reopened.VideosFor(target).Length == clips.Length && reopened.VideosFor(target).All(v => reopened.AnalysisFor(v) is not null),
                "Camera clips and analysis links survive a project reload");
            Console.WriteLine("PASS camera settings, live segmentation, periodic CPU analysis, final clip, and persisted links.");
        }
        finally
        {
            timer.Stop();
            if (!closed)
            {
                window.Close();
                Wait(() => closed, "Camera verification window closes", TimeSpan.FromSeconds(20));
            }
        }

        static IEnumerable<DependencyObject> Children(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var descendant in Children(child))
                    yield return descendant;
        }
    }

    private sealed class SyntheticCamera : ICameraRecorder
    {
        public Task<CameraDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CameraDevice[]>([new("합성 카메라", "testsrc2")]);

        public Task<CameraMode[]> ListModesAsync(CameraDevice device, CancellationToken cancellationToken = default) =>
            Task.FromResult<CameraMode[]>([new("640x480", "30", "nv12"), new("1280x720", "8", "yuyv422")]);

        public Task RecordAsync(CameraDevice device, CameraCaptureOptions options, Action<CameraClip> onClip,
            Action<DateTimeOffset> onStarted, CameraPreviewHandler onPreview, CancellationToken stop) =>
            new FfmpegCameraRecorder().RecordInputAsync(
                ["-re", "-f", "lavfi", "-i", "testsrc2=size=128x96:rate=5"], options, onClip, onStarted, onPreview, stop);
    }


    private static void VerifyExistingDatabase(string path, string root)
    {
        string legacy = Path.Combine(root, "existing-g.db");
        File.Copy(path, legacy);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = legacy, Pooling = false }.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('segments') WHERE name = 'inference_device'";
            if ((long)command.ExecuteScalar()! != 0)
            {
                command.CommandText = "ALTER TABLE segments DROP COLUMN inference_device";
                command.ExecuteNonQuery();
            }
            command.CommandText = "PRAGMA user_version = 2";
            command.ExecuteNonQuery();
        }
        byte[] before = File.ReadAllBytes(legacy);
        Check(new AnalysisReader().ListRuns(legacy).Length == 1 && File.ReadAllBytes(legacy).SequenceEqual(before),
            "A saved G database opens without a schema upgrade or writes");
    }

    private static void MakeVideo(string path, string source, string[] codec)
    {
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in (string[])["-hide_banner", "-v", "error", "-nostdin", "-f", "lavfi", "-i", source, ..codec, path])
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0, error);
    }

    private static void CheckTooltips(DependencyObject root, string where)
    {
        var missing = new List<string>();
        Visit(root);
        Check(missing.Count == 0, $"{where} controls without a tooltip: {string.Join(", ", missing)}");

        void Visit(DependencyObject node)
        {
            if (node is ButtonBase or ComboBox or ComboBoxItem or TextBox or Slider or MenuItem &&
                node is FrameworkElement { ToolTip: null } element && node is not MenuItem { Header: FrameworkElement })
                missing.Add($"{element.GetType().Name} {element.Name} {(element as ContentControl)?.Content}");
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                Visit(child);
        }
    }

    private static void Wait(Func<bool> condition, string reason, TimeSpan? timeout = null)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < (timeout ?? TimeSpan.FromSeconds(8)))
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        Check(condition(), reason);
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }
}
